using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using DMapFlags = Vortice.Direct3D11.MapFlags;

namespace PhoneLink;

/// <summary>
/// 桌面共享源（Unity Capture 承载）：DXGI Desktop Duplication 抓主显示器 → 区域裁切（区域框选定的
/// 矩形）→ 盒式降采样 + 顺时针旋转 90° + BGRA→RGBA → CameraSender.SendRgba。
/// 输出 OutW×OutH 竖屏帧（内容旋转 90°：对方竖屏拿手机满屏看完整画面，顶部朝左横持转正）。
/// 微信上行码率随内容自适应（实测滚动文字 ~1Mbps、静止 ~0.25Mbps），区域越小文字在画布上越大越可读
/// （放大率=min(OutH/区域宽,OutW/区域高)）。静止画面恒定重发（与相机流同构——只靠心跳独撑会致
/// 滤镜饥饿绿条纹）。开启期间 ExternalSourceActive=true，相机帧在 VideoDecoder 调用处被闸
/// （SendRgba 入口闸会连桌面帧一起拦死，故闸设在调用处）。纯 PC 本地：无手机端命令、无协议变更。
/// 只抓共享区域、没有"全屏"模式：区域未就位时不抓屏、压黑喂帧，屏幕内容不会在区域框之外外泄。
/// </summary>
public sealed class DesktopVcamSource : IDisposable
{
    const int TargetFps = 6;   // 帧率换画质：微信上行码率有限，6fps=每帧分得码率更多（讲解/阅读场景够用）
    /// <summary>输出画布（竖屏，内容已旋转 90°）。public：区域框用它换算放大率提示。
    /// 360×640：画布越小每个像素分到的比特越多；代价是同一共享区域在画布上更小——
    /// 区域框顶条的「放大率」以本画布为基数，1.0×=屏幕像素 1:1。</summary>
    public const int OutW = 360, OutH = 640;
    /// <summary>传输区域下限（物理像素）：区域框缩放钳制与此处采样钳制共用。</summary>
    public const int MinRegionW = 160, MinRegionH = 120;

    // DXGI 结果码（winerror.h）：ACCESS_LOST=会话失效需重建；WAIT_TIMEOUT=画面无变化；
    // NOT_CURRENTLY_AVAILABLE=该显示器的 Duplication 已被占用（每路输出仅允许一个）
    const int DxgiAccessLost = unchecked((int)0x887A0026);
    const int DxgiWaitTimeout = unchecked((int)0x887A0027);
    const int DxgiNotAvailable = unchecked((int)0x887A0022);

    readonly CameraSender _camera;
    readonly object _lifecycleLock = new();
    volatile bool _desired;
    volatile bool _disposed;
    Thread? _thread;
    bool _unavailLogged;                 // 主显示器不可抓的退避只记一次（抓到画面后才再记）

    // 共享区域（主屏物理坐标 [x,y,w,h]；null=未就位）。区域框在 UI 线程写、采样线程读：
    // 用 int[] 引用替换保证快照一致（读侧拿到引用后不再受写侧影响）。
    volatile int[]? _region;
    /// <summary>设置共享区域（长度 4 的 [x,y,w,h]；其它=未就位，不抓屏）。UI 线程调用，采样线程下一帧生效。</summary>
    public int[]? Region { set => _region = value is { Length: 4 } ? value : null; }
    int[]? _lastRgn;                     // 采样线程已应用的区域（引用比较检测变更）
    bool _rgnDirty;                      // 区域刚变更：下一拍即便桌面无新帧也按新区域重采样
    bool _hasFrame;                      // 本会话是否已抓到过桌面帧（staging 内容有效）
    long _lastRgnLogMs;                  // 区域变更日志限流（拖动/缩放期间每帧都是新引用）

    /// <summary>是否正在抓到画面。false=共享开着但主显示器暂不可抓（被占用/无输出）或区域未就位，
    /// 此时虚拟摄像头输出的是黑帧——UI 据此显示"等待屏幕"而不是"共享中"。</summary>
    public volatile bool Capturing;

    /// <summary>UI 预览开关（主窗口可见且预览启用且共享开启时置 true；false 时不做 BGRA 副本省 CPU）。</summary>
    public volatile bool PreviewEnabled;
    /// <summary>桌面帧预览推送（BGRA 缓冲/宽/高，stride=w*4）。双缓冲乒乓、采样线程所有，
    /// 订阅方应立即拷走（UI 线程经 Dispatcher 异步 WritePixels，乒乓保证其消费期间不被下一帧覆写）。
    /// 仅新帧推送、静止时不重发（与 vcam 流的恒定重发不同：预览末帧留在 UI 即可）。</summary>
    public event Action<byte[], int, int>? PreviewFrame;
    readonly byte[][] _uiBufs = { new byte[OutW * OutH * 4], new byte[OutW * OutH * 4] };   // 预览 BGRA 双缓冲
    int _uiIdx;

    // DDA 会话（采样线程独占，无锁）：ACCESS_LOST / 占用冲突时整体重建
    ID3D11Device? _device;
    ID3D11DeviceContext? _ctx;
    IDXGIOutputDuplication? _dup;
    ID3D11Texture2D? _staging;
    int _srcW, _srcH;                    // 捕获分辨率
    int _stripW, _stripH, _offX, _offY;  // 旋转 contain 条带几何（条带外=黑边，ClearBars 每帧写黑）
    readonly byte[] _buf = new byte[OutW * OutH * 4];     // 采样输出（线程自有，稳态零分配）
    readonly byte[] _black = new byte[OutW * OutH * 4];   // 区域未就位时的压黑喂帧（全零=滤镜渲染纯黑）

    public DesktopVcamSource(CameraSender camera) => _camera = camera;

    public void SetDesired(bool on)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _desired == on) return;
            _desired = on;
            if (on)
            {
                // 先闸相机帧再起线程（闸必须在 VideoDecoder 调用处，原因见类头）
                _camera.ExternalSourceActive = true;
                _camera.MinSentPerSec = TargetFps / 2;   // 秒级统计的"发送偏少"门槛跟随本源帧率
                _thread = new Thread(RunLoop) { IsBackground = true, Name = "DesktopVcam" };
                _thread.Start();
                Log.Info("桌面共享: 抓屏线程启动（虚拟摄像头画面 = PC 桌面）");
            }
            else
            {
                _thread?.Interrupt();   // 打断退避 Sleep，缩短 Join 等待
                _thread?.Join(2000);
                _thread = null;
                _camera.ExternalSourceActive = false;   // 线程已停，放行相机帧
                _camera.MinSentPerSec = CameraSender.DefaultMinSentPerSec;
                Log.Info("桌面共享: 抓屏线程已停止");
            }
        }
    }

    void RunLoop()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            long nextDue = 0;
            long intervalUs = 1_000_000 / TargetFps;
            while (_desired && !_disposed)
            {
                try
                {
                    // 先除后乘防 ticks 溢出；不积压（卡顿后追平）
                    long nowUs = (long)(sw.ElapsedTicks * (1_000_000.0 / Stopwatch.Frequency));
                    if (nowUs < nextDue)
                    {
                        int ms = (int)Math.Min((nextDue - nowUs) / 1000, 8);
                        if (ms > 0) Thread.Sleep(ms);
                        continue;
                    }
                    nextDue = Math.Max(nextDue + intervalUs, nowUs);

                    // 共享区域未就位（区域框尚未弹出/已失效）：不抓屏，压黑喂帧——绝不把整屏送出去
                    var curRgn = _region;
                    if (curRgn is null)
                    {
                        if (_lastRgn is not null)
                        {
                            _lastRgn = null;
                            TeardownSession();
                            Log.Info("桌面共享: 共享区域已清除，暂停抓屏");
                        }
                        _camera.SendRgba(_black, OutW, OutH);
                        continue;
                    }
                    // 区域运行期变更（区域框拖动/缩放）：引用比较检测并置脏——下一拍即便桌面无新帧
                    // 也按新区域重采样（staging 里留着上一帧桌面）
                    if (!ReferenceEquals(curRgn, _lastRgn))
                    {
                        _lastRgn = curRgn;
                        _rgnDirty = true;
                        long nowMs = Environment.TickCount64;
                        if (nowMs - _lastRgnLogMs > 2000)   // 拖动/缩放期间每帧都是新引用：限流防刷日志
                        {
                            _lastRgnLogMs = nowMs;
                            Log.Info($"桌面共享: 共享区域 ({curRgn[0]},{curRgn[1]}) {curRgn[2]}×{curRgn[3]}（放大 {Math.Min((double)OutH / curRgn[2], (double)OutW / curRgn[3]):F2}×）");
                        }
                    }

                    if (!EnsureSession())
                    {
                        if (!_unavailLogged)
                        {
                            _unavailLogged = true;
                            Log.Info("桌面共享: 主显示器暂不可抓（被其它进程占用/无输出）——3s 退避重试");
                        }
                        Thread.Sleep(3000);
                        continue;
                    }
                    _unavailLogged = false;
                    Capturing = true;

                    Result acq = _dup!.AcquireNextFrame(0, out _, out IDXGIResource? resource);
                    if (acq.Code == DxgiAccessLost)
                    {
                        Log.Info("桌面共享: Duplication ACCESS_LOST（睡眠/锁屏/分辨率切换）——重建抓屏会话");
                        TeardownSession();
                        Thread.Sleep(300);
                        continue;
                    }
                    bool newFrame = false;
                    if (acq.Success && resource != null)
                    {
                        using (var tex = resource.QueryInterface<ID3D11Texture2D>())
                            _ctx!.CopyResource(_staging!, tex);
                        resource.Dispose();
                        newFrame = true;
                    }
                    if (acq.Success) _dup.ReleaseFrame();
                    bool screenStatic = !newFrame && acq.Code == DxgiWaitTimeout;
                    if (!acq.Success && !screenStatic)
                    {
                        TeardownSession();
                        Thread.Sleep(500);
                        continue;
                    }
                    if (newFrame) _hasFrame = true;
                    if (!newFrame && !(_rgnDirty && _hasFrame))
                    {
                        // 静止画面：恒定重发上一帧——只靠 CameraSender 心跳独撑会致滤镜
                        // 饥饿（绿条纹），与相机流"静止仍恒出帧"同构
                        _camera.SendRgba(_buf, OutW, OutH);
                        continue;
                    }
                    _rgnDirty = false;
                    SampleAndSend(curRgn);
                }
                catch (ThreadInterruptedException) { throw; }
                catch (Exception ex)
                {
                    if (_desired && !_disposed) Log.Info($"桌面共享: {ex.Message}——1s 后重建会话");
                    TeardownSession();
                    Thread.Sleep(1000);
                }
            }
        }
        catch (ThreadInterruptedException) { /* 停止打断：直接收尾 */ }
        finally { TeardownSession(); }
    }

    /// <summary>建立/复用抓屏会话（主显示器=桌面坐标含 (0,0) 的在用输出）。
    /// 返回 false=暂不可抓（无主显示器输出，或该输出的 Duplication 已被占用）。</summary>
    bool EnsureSession()
    {
        if (_dup != null) return true;
        IDXGIAdapter1? pickAdapter = null;
        IDXGIOutput? pickOutput = null;
        int capW = 0, capH = 0;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
            {
                if (adapter == null) continue;
                bool adapterPicked = false;
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                {
                    if (output == null) continue;
                    if (!output.Description.AttachedToDesktop) { output.Dispose(); continue; }
                    var dc = output.Description.DesktopCoordinates;
                    if (dc.Left == 0 && dc.Top == 0)
                    {
                        capW = dc.Right - dc.Left;
                        capH = dc.Bottom - dc.Top;
                        pickAdapter = adapter;
                        pickOutput = output;
                        adapterPicked = true;
                        break;
                    }
                    output.Dispose();
                }
                if (adapterPicked) break;
                adapter.Dispose();
            }
        }
        catch
        {
            pickOutput?.Dispose();
            pickOutput = null;
            pickAdapter?.Dispose();
            pickAdapter = null;
        }
        if (pickOutput == null || pickAdapter == null || capW <= 0 || capH <= 0)
        {
            pickOutput?.Dispose();
            pickAdapter?.Dispose();
            return false;
        }
        IDXGIAdapter1 capAdapter = pickAdapter;
        IDXGIOutput capOutput = pickOutput;
        try
        {
            D3D11.D3D11CreateDevice(capAdapter.NativePointer, DriverType.Unknown,
                DeviceCreationFlags.BgraSupport, null, out ID3D11Device? dev).CheckError();
            _device = dev!;
            using var output1 = capOutput.QueryInterface<IDXGIOutput1>();
            _dup = output1.DuplicateOutput(_device);
            _staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)capW, Height = (uint)capH, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
            });
            _ctx = _device.ImmediateContext;
            _srcW = capW;
            _srcH = capH;
            Log.Info($"桌面共享: 捕获主显示器 {capW}×{capH}，旋转装进 {OutW}×{OutH} 竖屏帧");
            return true;
        }
        catch (SharpGenException ex) when (ex.ResultCode.Code == DxgiNotAvailable)
        {
            TeardownSession();
            return false;
        }
        catch
        {
            TeardownSession();
            throw;
        }
        finally { capOutput.Dispose(); capAdapter.Dispose(); }
    }

    /// <summary>采样用区域矩形（物理像素，钳制进屏并保底最小尺寸）。</summary>
    void RegionRect(int[] rgn, out int x, out int y, out int w, out int h)
    {
        w = Math.Clamp(rgn[2], MinRegionW, _srcW);
        h = Math.Clamp(rgn[3], MinRegionH, _srcH);
        x = Math.Clamp(rgn[0], 0, _srcW - w);
        y = Math.Clamp(rgn[1], 0, _srcH - h);
    }

    /// <summary>算旋转 contain 几何：区域（w×h）旋转 90° 后宽=区域高、高=区域宽，contain 进竖帧得条带；
    /// 16:9 区域恰为全幅零黑边。只算几何不清缓冲——整帧清黑会经静止分支推出一帧黑画面
    /// （区域变更瞬间闪黑），黑边由 ClearBars 每帧覆盖写黑。</summary>
    void FillLetterbox(int w, int h)
    {
        double scale = Math.Min((double)OutW / h, (double)OutH / w);
        _stripW = Math.Min(OutW, Math.Max(1, (int)Math.Round(h * scale)));   // 旋转后宽（映射区域 Y 向）
        _stripH = Math.Min(OutH, Math.Max(1, (int)Math.Round(w * scale)));   // 旋转后高（映射区域 X 向）
        _offX = (OutW - _stripW) / 2;
        _offY = (OutH - _stripH) / 2;
    }

    /// <summary>黑边（区域宽高比≠16:9 时 contain 留出的边）写黑。区域变更后条带可能缩小，
    /// 旧条带残影只能靠覆盖清除——有黑边时每帧执行（全幅条带零开销）。</summary>
    void ClearBars()
    {
        if (_offX <= 0 && _offY <= 0) return;
        int stride = OutW * 4;
        if (_offY > 0) Array.Clear(_buf, 0, _offY * stride);
        if (_offY + _stripH < OutH) Array.Clear(_buf, (_offY + _stripH) * stride, (OutH - _offY - _stripH) * stride);
        if (_offX > 0)
        {
            for (int y = _offY; y < _offY + _stripH; y++)
            {
                Array.Clear(_buf, y * stride, _offX * 4);
                Array.Clear(_buf, (y * OutW + _offX + _stripW) * 4, (OutW - _offX - _stripW) * 4);
            }
        }
    }

    /// <summary>staging BGRA → 区域裁切 + 顺时针旋转 90° + 盒式降采样 + 通道重排 RGBA。
    /// 旋转映射（帧 (dx,dy) ← 区域）：区域 X 盒 ∝ dy（帧顶行=区域左列），区域 Y 盒 ∝ (stripW-1-dx)
    /// （帧左列=区域底行）；末行/列扩到区域边界保证覆盖全区域。区域缩小时每个输出像素只取
    /// 一个源像素（最近邻放大），区域放大时为盒式平均。
    /// rgn=调用方已判非空的区域快照——采样范围与条带几何用同一份，恒一致。</summary>
    unsafe void SampleAndSend(int[] rgn)
    {
        RegionRect(rgn, out int zx, out int zy, out int zw, out int zh);
        FillLetterbox(zw, zh);
        var mapped = _ctx!.Map(_staging!, 0u, MapMode.Read, DMapFlags.None);
        try
        {
            byte* src = (byte*)mapped.DataPointer;
            int srcStride = (int)mapped.RowPitch;
            double sxm = (double)zw / _stripH;   // 区域 X / 旋转高
            double sym = (double)zh / _stripW;   // 区域 Y / 旋转宽
            fixed (byte* dst = _buf)
            {
                for (int dy = 0; dy < _stripH; dy++)
                {
                    int sx0 = zx + (int)(dy * sxm);
                    int sx1 = dy == _stripH - 1 ? zx + zw : Math.Max(sx0 + 1, Math.Min(zx + (int)((dy + 1) * sxm), zx + zw));
                    byte* dRow = dst + (nint)(dy + _offY) * OutW * 4 + _offX * 4;
                    for (int dx = 0; dx < _stripW; dx++)
                    {
                        int sy0 = zy + (int)((_stripW - 1 - dx) * sym);
                        int sy1 = dx == 0 ? zy + zh : Math.Max(sy0 + 1, Math.Min(zy + (int)((_stripW - dx) * sym), zy + zh));
                        long rs = 0, gs = 0, bs = 0, cnt = 0;
                        for (int yy = sy0; yy < sy1; yy++)
                        {
                            byte* row = src + (nint)yy * srcStride;
                            for (int xx = sx0; xx < sx1; xx++)
                            {
                                byte* p = row + (nint)xx * 4;
                                bs += p[0]; gs += p[1]; rs += p[2];   // BGRA→RGBA：写入时 R/G/B 换位
                                cnt++;
                            }
                        }
                        if (cnt == 0) cnt = 1;
                        byte* d = dRow + (nint)dx * 4;
                        d[0] = (byte)(rs / cnt);
                        d[1] = (byte)(gs / cnt);
                        d[2] = (byte)(bs / cnt);
                        d[3] = 255;
                    }
                }
            }
        }
        finally { _ctx!.Unmap(_staging!, 0u); }
        ClearBars();
        _camera.SendRgba(_buf, OutW, OutH);   // 垂直翻转由 VcamPush 线程统一执行
        PushPreview();
    }

    /// <summary>预览副本：RGBA→BGRA（WPF Bgra32 字节序）进双缓冲，按新帧频率推给 UI。</summary>
    void PushPreview()
    {
        if (!PreviewEnabled || PreviewFrame == null) return;
        _uiIdx ^= 1;
        var ui = _uiBufs[_uiIdx];
        unsafe
        {
            fixed (byte* pSrc = _buf, pDst = ui)
            {
                for (int i = 0; i < _buf.Length; i += 4)
                {
                    pDst[i] = pSrc[i + 2];
                    pDst[i + 1] = pSrc[i + 1];
                    pDst[i + 2] = pSrc[i];
                    pDst[i + 3] = 255;
                }
            }
        }
        PreviewFrame.Invoke(ui, OutW, OutH);
    }

    void TeardownSession()
    {
        try { _dup?.Dispose(); } catch { }
        try { _staging?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
        _dup = null;
        _staging = null;
        _device = null;
        _ctx = null;
        _hasFrame = false;   // 新会话的 staging 在抓到首帧前内容未定义
        Capturing = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lifecycleLock)
        {
            _desired = false;
            try { _thread?.Interrupt(); } catch { }
            try { _thread?.Join(1000); } catch { }
            _thread = null;
            TeardownSession();
        }
    }
}
