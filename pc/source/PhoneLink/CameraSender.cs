using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PhoneLink;

/// <summary>
/// UnityCapture 虚拟摄像头推送器（MIT，schellingb/UnityCapture）。
/// 通过其 native 插件（UnityCapturePlugin.dll）把 D3D11 纹理送进注册过的
/// DirectShow 滤镜（UnityCaptureFilter64.dll，"Unity Video Capture" 设备）。
/// 本进程内创建 D3D11 设备与纹理，插件可直接经指针读取。
/// 输入是调用方（VideoDecoder）解码好并预分配好的 RGBA 缓冲，本类稳态零分配。
/// </summary>
public sealed class CameraSender : IDisposable
{
    const string Plugin = "UnityCapturePlugin";

    [DllImport(Plugin)] static extern IntPtr CaptureCreateInstance(int capNum);
    [DllImport(Plugin)] static extern void CaptureDeleteInstance(IntPtr instance);

    // 返回值：0=SUCCESS 1=FRAMESKIP 2=CAPTURE_INACTIVE（无人读，正常）>=100=错误
    [DllImport(Plugin)] static extern int CaptureSendTexture(IntPtr instance, IntPtr nativeTexture,
        int timeoutMs, bool doubleBuffering, int resizeMode, int mirrorMode, bool isLinearColorSpace);

    // 插件靠 Unity 生命周期拿 D3D11 设备；独立进程里我们自己注入：
    // deviceType kUnityGfxRendererD3D11=2，eventType kUnityGfxDeviceEventInitialize=0
    [DllImport(Plugin)] static extern void UnitySetGraphicsDevice(IntPtr device, int deviceType, int eventType);

    IntPtr _instance;
    Vortice.Direct3D11.ID3D11Device? _device;
    Vortice.Direct3D11.ID3D11Texture2D? _texture;
    int _width, _height;
    byte[]? _black;                       // 黑帧缓冲（期望关/断流时替代末帧心跳）
    byte[]? _flipRow;                     // 垂直翻转用暂存行（按行距按需扩容，稳态零分配）
    volatile bool _disposed;              // Dispose 与心跳/解码线程在途调用的竞态闸门
    string _lastError = "";               // 仅供 SetError 对重复错误去重
    DateTime _lastSendUtc = DateTime.MinValue;

    // ---------------- 解码与 vcam 推送解耦 ----------------
    // SendRgba 只做槽位投放（最新帧覆盖旧帧，memcpy ~1ms 永不阻塞接收/解码），专职推送线程
    // 取最新帧上传+发送（1000ms 超时=消费端停读期间等待，暂停结束后立即供最新帧、无突发无跳变）。
    // 接收/解码线程永不被 vcam 阻塞；推送等待期间的新帧覆盖旧帧（过期帧丢弃计数）。
    readonly object _slotLock = new();
    readonly object _bufLock = new();
    readonly Queue<byte[]> _freeBufs = new();
    byte[]? _slotBuf;
    int _slotW, _slotH;
    volatile bool _slotFresh;
    AutoResetEvent _slotSignal = new(false);
    Thread? _pushThread;
    long _droppedFrames;
    System.Threading.Timer? _heartbeat;
    /// <summary>插件无内部锁：Send（解码线程）与心跳 ResendLast 必须串行，
    /// 否则并发重建 staging 纹理会产出垃圾帧（绿屏/花屏）。</summary>
    readonly object _sendLock = new();

    /// <summary>外部源接管（桌面共享）：置位后 SendBlackFrame 在入口直接返回（桌面帧不得被
    /// 黑帧覆盖）；相机帧的拦截在 VideoDecoder.DecodeAndPush 调用处守卫（不能设在 SendRgba 入口，
    /// 否则桌面帧会被一并拦死）。</summary>
    public bool ExternalSourceActive
    {
        get => _externalSource;
        set => _externalSource = value;
    }
    volatile bool _externalSource;

    /// <summary>秒级统计的"发送偏少"门槛（帧/秒）——只影响是否打 vcam 秒级 日志。
    /// 相机流按 DefaultMinSentPerSec 判；外部源（桌面共享帧率低得多）接管时由 DesktopVcamSource
    /// 调低，否则每一秒都被当成异常秒打一行日志。</summary>
    public const int DefaultMinSentPerSec = 15;
    public int MinSentPerSec { get; set; } = DefaultMinSentPerSec;

    public bool Available => _instance != IntPtr.Zero;

    public CameraSender(int captureDeviceIndex = 0)
    {
        try
        {
            _instance = CaptureCreateInstance(captureDeviceIndex);
        }
        catch (DllNotFoundException)
        {
            _instance = IntPtr.Zero;
            SetError("UnityCapturePlugin.dll 未找到");
        }
        catch (Exception ex)
        {
            // BadImageFormat/EntryPointNotFound 等也兜住，不让构造期异常炸掉启动
            _instance = IntPtr.Zero;
            SetError($"插件加载失败: {ex.Message}");
        }
        // 心跳：滤镜 ~1 秒收不到帧就画绿屏。解码线程可能被 GC/调度卡住或空闲模式挂起，
        // 心跳必须独立于它——只要进程活着，滤镜就永远有帧收（上游 Unity 依靠渲染循环
        // 60fps 不断流来保证这一点，我们用重发上一帧等效实现）。
        if (Available)
        {
            _heartbeat = new System.Threading.Timer(_ =>
            {
                if ((DateTime.UtcNow - _lastSendUtc).TotalMilliseconds > 250) ResendLast();
            }, null, 200, 150);
            _pushThread = new Thread(VcamPushLoop) { IsBackground = true, Name = "VcamPush" };
            _pushThread.Start();
        }
    }

    /// <summary>心跳：纹理里始终保留着上一帧内容，直接重发即可。滤镜超过约1秒
    /// 收不到新帧会画绿屏（EDC_UnitySendingStopped），心跳保证它永远看不到空窗。
    /// 超时与解码路径一致用 1000ms：滤镜线程繁忙时 100ms 交接会间歇超时，
    /// 间歇失败累积过 1s = 滤镜饥饿 = 绿屏闪烁。</summary>
    public bool ResendLast()
    {
        if (_disposed || _instance == IntPtr.Zero || _texture == null) return false;
        lock (_sendLock)
        try
        {
            if (_disposed || _texture == null) return false;   // 锁内复查：Dispose 可能在排队期间完成
            int r = CaptureSendTexture(_instance, _texture.NativePointer, 1000, false, 1, 0, false);
            if (r >= 100) { SetError($"CaptureSendTexture 错误码 {r}"); return false; }
            _lastSendUtc = DateTime.UtcNow;
            return true;
        }
        catch { return false; }
    }

    /// <summary>错误留痕：变化时记日志（排障看日志）。</summary>
    void SetError(string msg)
    {
        if (_lastError == msg) return;
        _lastError = msg;
        Log.Info($"虚拟摄像头: {msg}");
    }

    /// <summary>直传一帧 RGBA8（调用方 WIC 解码输出）。只做槽位投放——拷入空闲缓冲
    /// （双缓冲轮换，稳态零分配）、覆盖槽位、唤醒推送线程，立即返回；镜像/翻转/纹理上传/滤镜发送
    /// 全部由 VcamPush 线程执行，接收/解码线程永不被 vcam 阻塞。
    /// 推送等待期间的新帧覆盖旧帧（实时语义，过期帧丢弃计数）。</summary>
    public void SendRgba(byte[] rgba, int width, int height)
    {
        if (_disposed || _instance == IntPtr.Zero) return;
        if (rgba.Length < width * height * 4) { SetError("RGBA 缓冲过小"); return; }
        int need = width * height * 4;
        byte[] dst;
        lock (_bufLock)
        {
            dst = _freeBufs.Count > 0 ? _freeBufs.Dequeue() : null!;
            if (dst == null || dst.Length != need) dst = new byte[need];   // 分辨率切换时旧尺寸直接弃（GC）
        }
        Buffer.BlockCopy(rgba, 0, dst, 0, need);
        var old = (byte[]?)null;
        lock (_slotLock)
        {
            old = _slotBuf;
            _slotBuf = dst; _slotW = width; _slotH = height;
            if (_slotFresh) { Interlocked.Increment(ref _droppedFrames); }   // 推送线程上一帧还没取走：过期帧覆盖丢弃（实时语义）
            _slotFresh = true;
        }
        if (old != null) lock (_bufLock) { _freeBufs.Enqueue(old); }
        _slotSignal.Set();
    }

    /// <summary>专职推送线程：取槽位最新帧 → 镜像/翻转/纹理上传 → CaptureSendTexture（1000ms
    /// 超时语义保留）。此线程被消费端阻塞的代价=槽位新帧覆盖旧帧（丢弃计数），接收/解码永不阻塞。</summary>
    void VcamPushLoop()
    {
        long wSent = 0, wSkip = 0, wFail = 0, wInactive = 0;
        var statStart = DateTime.UtcNow;
        while (!_disposed)
        {
            _slotSignal.WaitOne(200);
            if (_disposed) break;
            byte[] buf = null!; int w = 0, h = 0;
            lock (_slotLock)
            {
                if (!_slotFresh) continue;
                buf = _slotBuf!; w = _slotW; h = _slotH;
                _slotBuf = null; _slotFresh = false;
            }
            try
            {
                lock (_sendLock)
                {
                    if (_disposed) return;
                    FlipVerticallyInPlace(buf, w, h);
                    EnsureTexture(w, h);
                    if (_texture == null) { Recycle(buf); continue; }
                    unsafe
                    {
                        fixed (byte* p = buf)
                            _device!.ImmediateContext.UpdateSubresource(
                                _texture, 0, null, (IntPtr)p, (uint)(w * 4), 0);
                    }
                    // resizeMode: 1=LinearResize（自动缩放适配消费端请求的分辨率）
                    int r = CaptureSendTexture(_instance, _texture.NativePointer, 1000, false, 1, 0, false);
                    if (r >= 100) { SetError($"CaptureSendTexture 错误码 {r}"); wFail++; }
                    else
                    {
                        // 活动语义：FRAMESKIP 也算发送活动并刷新 _lastSendUtc（否则心跳误判空闲、
                        // 每 150ms 醒来持 _sendLock 等 1000ms，把推送线程堵死）
                        _lastSendUtc = DateTime.UtcNow;
                        // r==2 CAPTUREINACTIVE：滤镜无人读（消费端未拉流）——计入独立统计，
                        // 不得混入 sent（否则"微信没在读"被伪装成健康推送，花屏排障被误导）
                        if (r == 1) { Interlocked.Increment(ref _droppedFrames); wSkip++; }   // FRAMESKIP=消费端没取走上一帧（忙碌期正常）
                        else if (r == 2) wInactive++;
                        else wSent++;
                    }
                }
            }
            catch (Exception ex) { SetError(ex.Message); }
            Recycle(buf);

            // 1 秒窗口 vcam 供给统计（只打异常秒；2 秒卡顿=个别秒 sent=0，10 秒均值看不见它）
            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - statStart).TotalMilliseconds >= 1_000)
            {
                if (wSent < MinSentPerSec || wSkip > 2 || wFail > 0 || wInactive > 0)   // inactive>0：滤镜无人读，显式暴露
                    Log.Info($"vcam 秒级: sent={wSent} frameskip={wSkip} inactive={wInactive} overwrite={Interlocked.Read(ref _droppedFrames)} fail={wFail}");
                wSent = 0; wSkip = 0; wFail = 0; wInactive = 0;
                Interlocked.Exchange(ref _droppedFrames, 0);
                statStart = nowUtc;
            }
        }
    }

    void Recycle(byte[] buf)
    {
        lock (_bufLock) { if (_freeBufs.Count < 3) _freeBufs.Enqueue(buf); }
    }

    /// <summary>推一帧纯黑：期望关或断流时替代"末帧心跳"，微信不再看到冻结画面。
    /// 之后心跳自然重发黑帧；恢复推流后第一帧真实画面自动覆盖。无已知尺寸时用 1280x720。</summary>
    public void SendBlackFrame()
    {
        if (_externalSource || _disposed || _instance == IntPtr.Zero) return;   // 桌面共享接管期间黑帧不下
        int w = _width > 0 ? _width : 1280, h = _height > 0 ? _height : 720;
        lock (_sendLock)
        {
            if (_disposed) return;
            if (_black == null || _black.Length != w * h * 4)
                _black = new byte[w * h * 4];   // 全零 = 透明黑，滤镜渲染为纯黑
            try
            {
                EnsureTexture(w, h);
                if (_texture == null) return;
                unsafe
                {
                    fixed (byte* p = _black)
                        _device!.ImmediateContext.UpdateSubresource(
                            _texture, 0, null, (IntPtr)p, (uint)(w * 4), 0);
                }
                int r = CaptureSendTexture(_instance, _texture.NativePointer, 1000, false, 1, 0, false);
                if (r >= 100) { SetError($"黑帧推送错误码 {r}"); return; }
                _lastSendUtc = DateTime.UtcNow;
            }
            catch (Exception ex) { _lastError = ex.Message; }
        }
    }

    /// <summary>垂直翻转（行序颠倒）：DirectShow RGB 正 biHeight 声明的是 bottom-up
    /// （媒体样本缓冲首行=图像最底行），而 UnityCapture 插件 CopyResource+Map 后按行原样
    /// 直送、滤镜直写不翻转——它假设发送方纹理遵循 Unity 的 Y 轴朝上（自底向上）约定。
    /// 本类喂的是标准 D3D11 自顶向下缓冲，严格按媒体类型渲染的消费端（微信实测）就会
    /// 上下颠倒。上传前就地把行序翻成 bottom-up 对齐约定（缓冲为解码器独有、下一帧整体
    /// 覆写，就地改写安全）。</summary>
    void FlipVerticallyInPlace(byte[] rgba, int width, int height)
    {
        int stride = width * 4;
        if (_flipRow == null || _flipRow.Length < stride) _flipRow = new byte[stride];
        unsafe
        {
            fixed (byte* pBuf = rgba, pRow = _flipRow)
            {
                byte* top = pBuf, bottom = pBuf + (height - 1) * stride;
                for (int y = 0; y < height >> 1; y++, top += stride, bottom -= stride)
                {
                    Buffer.MemoryCopy(top, pRow, stride, stride);
                    Buffer.MemoryCopy(bottom, top, stride, stride);
                    Buffer.MemoryCopy(pRow, bottom, stride, stride);
                }
            }
        }
    }

    void EnsureTexture(int width, int height)
    {
        if (_texture != null && _width == width && _height == height) return;
        _texture?.Dispose();
        _texture = null;
        if (_device == null)
        {
            var hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
                (IntPtr)0,
                Vortice.Direct3D.DriverType.Hardware,
                Vortice.Direct3D11.DeviceCreationFlags.BgraSupport,
                null,
                out _device);
            if (hr.Failure || _device == null)
            {
                SetError($"D3D11 设备创建失败: {hr.Code}");
                return;
            }
            // 伪装 Unity 图形设备初始化事件，把设备塞给插件（否则 CaptureSendTexture 恒报 100）
            UnitySetGraphicsDevice(_device.NativePointer, 2, 0);
        }
        _width = width; _height = height;
        _texture = _device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.R8G8B8A8_UNorm,   // 插件只认 RGBA8
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
            Usage = Vortice.Direct3D11.ResourceUsage.Default,
            BindFlags = Vortice.Direct3D11.BindFlags.ShaderResource,
            CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.None,
            MiscFlags = Vortice.Direct3D11.ResourceOptionFlags.None,
        });
    }

    public void Dispose()
    {
        _disposed = true;   // 先竖闸门：在途心跳/解码/推送调用进锁后即返回
        _slotSignal.Set();   // 唤醒推送线程退出（循环检查 _disposed）
        try { _pushThread?.Join(1500); } catch { }   // 在途 CaptureSendTexture 1000ms 内自然返回
        // Timer.Dispose 不等待在途回调——用重载联结回调完成，再进锁清理
        using var heartbeatDone = new ManualResetEvent(false);
        if (_heartbeat != null) _heartbeat.Dispose(heartbeatDone);
        heartbeatDone.WaitOne(300);
        lock (_sendLock)
        {
            _texture?.Dispose();
            _texture = null;
            _device?.Dispose();
            _device = null;
            if (_instance != IntPtr.Zero) CaptureDeleteInstance(_instance);
            _instance = IntPtr.Zero;
        }
    }
}
