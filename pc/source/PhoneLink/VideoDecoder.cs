using System.Diagnostics;
using System.IO;
using Vortice.WIC;

namespace PhoneLink;

/// <summary>
/// 视频解码线程：JPEG → WIC 直接解码成 RGBA（插件要的 R8G8B8A8 内存序）→ 直传虚拟摄像头。
/// 稳态零分配——每帧只有几个小型托管包装对象（MemoryStream/COM RCW）走 gen0，
/// 像素缓冲按分辨率预分配。静态槽位保留最新 JPEG 原文，UI 预览/截图经 TryCopyLatestJpeg 取出。
/// 信号驱动：MergeClient.Post 后 Set，无新帧时挂起。
/// </summary>
public sealed class VideoDecoder : IDisposable
{
    /// <summary>解码限帧上限（GC/解码长停顿会触发滤镜绿屏图案，压帧率也压 CPU）。</summary>
    public int MaxVideoFps { get; set; } = 30;
    /// <summary>UI 预览开关（主窗口可见且预览启用时置 true；false 时不产生 BGRA 副本省 CPU）。</summary>
    public volatile bool PreviewEnabled;
    /// <summary>预览帧推送（BGRA 缓冲/宽/高/行距）。缓冲为双缓冲乒乓、解码线程所有，
    /// 订阅方应立即消费（UI 线程 WritePixels），极端 UI 停顿时可能个别帧撕裂（仅预览可接受）。</summary>
    public event Action<byte[], int, int, int>? PreviewFrame;
    volatile bool _stopped;

    static readonly object SlotLock = new();
    static byte[]? _jpeg;      // 最新帧原文槽位（写入侧复用；解码与 UI 预览/截图共享）
    static int _jpegLen;
    static bool _hasFrame;

    readonly CameraSender _camera;
    readonly AutoResetEvent _signal = new(false);
    readonly ManualResetEventSlim _exited = new(false);   // 解码线程已退出（Dispose 等它再关句柄）
    byte[]? _snapshot;         // 解码自有快照：锁内拷贝、锁外解码，避免写入侧覆写撕裂
    byte[]? _rgba;             // WIC 解码输出（插件要的 RGBA），按分辨率预分配
    readonly byte[]?[] _uiBufs = new byte[]?[2];   // UI 预览 BGRA 双缓冲（乒乓，零分配）
    int _uiIdx;
    long _lastPushTicks;
    IWICImagingFactory? _wic;
    bool _pending;             // 有新帧待解码（消费型；与 _hasFrame 分开——_hasFrame 表示槽位里有可用帧，
                               // 一旦收到帧就永远为 true，否则截图在"解码已取走、下一帧未到"的间隙必然失败）

    public VideoDecoder(CameraSender camera) => _camera = camera;

    /// <summary>网络线程投递新帧：写入静态槽位并唤醒解码线程。</summary>
    public void Post(byte[] body, int offset, int count)
    {
        lock (SlotLock)
        {
            // 扩容带余量（2 倍上冲）：分辨率/JPEG 尺寸在阈值附近抖动时避免反复 LOH 分配
            if (_jpeg == null || _jpeg.Length < count)
                _jpeg = new byte[Math.Max(count, (_jpeg?.Length ?? 0) * 2)];
            Array.Copy(body, offset, _jpeg, 0, count);
            _jpegLen = count;
            _hasFrame = true;
            _pending = true;
        }
        _signal.Set();
    }

    /// <summary>取最新 JPEG 原文（截图用）。槽位里的帧在被解码取走后依然保留，
    /// 任意时刻调用都有效；缓冲不足时返回 false 并带出所需长度。</summary>
    public static bool TryCopyLatestJpeg(byte[] dst, out int len)
    {
        lock (SlotLock)
        {
            len = _hasFrame ? _jpegLen : 0;
            if (!_hasFrame || _jpeg == null) return false;
            if (dst.Length < _jpegLen) return false;
            Array.Copy(_jpeg, dst, _jpegLen);
            return true;
        }
    }

    public void Run()
    {
        try
        {
            while (!_stopped)
            {
                // Dispose 关闭句柄的竞态窗口：句柄已关时直接退出（异常外逃会杀进程）
                try { _signal.WaitOne(); }
                catch (ObjectDisposedException) { break; }
                if (_stopped) continue;
                // 预览关闭时释放 UI 双缓冲（~25MB），下次开启按需重分配
                if (!PreviewEnabled && _uiBufs[0] != null)
                {
                    _uiBufs[0] = null;
                    _uiBufs[1] = null;
                }

                byte[] src; int srcLen;
                lock (SlotLock)
                {
                    if (!_pending) continue;
                    // 扩容带余量（2 倍上冲），避免分辨率抖动反复 LOH 分配
                    if (_snapshot == null || _snapshot.Length < _jpegLen)
                        _snapshot = new byte[Math.Max(_jpegLen, (_snapshot?.Length ?? 0) * 2)];
                    src = _snapshot;
                    Array.Copy(_jpeg!, src, _jpegLen);
                    srcLen = _jpegLen;
                    _pending = false;
                }

                try
                {
                    var sw = Stopwatch.StartNew();
                    DecodeAndPush(src, srcLen);
                    sw.Stop();
                    var sinceLast = _lastPushTicks == 0 ? 0
                        : (DateTime.UtcNow.Ticks - _lastPushTicks) / TimeSpan.TicksPerMillisecond;
                    if (sw.ElapsedMilliseconds > 150 || sinceLast is > 400 and < 10_000)
                        Log.Info($"诊断: 解码+推送 {sw.ElapsedMilliseconds}ms，距上次推送 {sinceLast}ms");
                }
                catch (Exception ex)
                {
                    Log.Info($"解码: {ex.Message}");
                    Thread.Sleep(100);
                }

                var minIntervalMs = 1000.0 / Math.Max(1, MaxVideoFps);
                if (_lastPushTicks != 0)
                {
                    var elapsed = (DateTime.UtcNow.Ticks - _lastPushTicks) / TimeSpan.TicksPerMillisecond;
                    if (elapsed < minIntervalMs) Thread.Sleep((int)(minIntervalMs - elapsed));
                }
                _lastPushTicks = DateTime.UtcNow.Ticks;
            }
        }
        finally
        {
            _exited.Set();   // Dispose 等本线程退出后再关句柄/释放资源
        }
    }

    void DecodeAndPush(byte[] src, int srcLen)
    {
        _wic ??= new IWICImagingFactory();
        // MemoryStream 包装现有缓冲：零拷贝，只有 ~80B 的包装对象走 gen0
        using var stream = new MemoryStream(src, 0, srcLen, writable: false);
        using var decoder = _wic.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
        using var frame = decoder.GetFrame(0);
        int w = (int)frame.Size.Width, h = (int)frame.Size.Height;
        int need = w * h * 4;
        // 扩容带余量（2 倍上冲）
        if (_rgba == null || _rgba.Length < need)
            _rgba = new byte[Math.Max(need, (_rgba?.Length ?? 0) * 2)];
        using var conv = _wic.CreateFormatConverter();
        conv.Initialize(frame, PixelFormat.Format32bppRGBA, BitmapDitherType.None, null, 0.0, BitmapPaletteType.Custom);
        conv.CopyPixels((uint)(w * 4), _rgba);
        // 桌面共享接管期间相机帧不进 vcam 槽位（闸在调用方：SendRgba 入口闸会连桌面帧一起拦死）；
        // 解码与预览照常，共享关闭后此处自动恢复投放
        if (!_camera.ExternalSourceActive) _camera.SendRgba(_rgba, w, h);

        // UI 预览：BGRA 副本（WPF Bgra32 字节序）进双缓冲，按媒体帧率推给 UI。
        // 仅在主窗口订阅且可见时才产生副本（推送式，无轮询、无每帧分配）。
        if (PreviewEnabled && PreviewFrame != null)
        {
            if (_uiBufs[0] == null || _uiBufs[0]!.Length < need)
            {
                var uiSize = Math.Max(need, (_uiBufs[0]?.Length ?? 0) * 2);
                _uiBufs[0] = new byte[uiSize];
                _uiBufs[1] = new byte[uiSize];
            }
            _uiIdx ^= 1;
            var ui = _uiBufs[_uiIdx]!;
            // 必须用全新的转换器实例：复用已 Initialize 成 RGBA 的实例再转 BGRA 会被
            // WIC 静默忽略（第二次 CopyPixels 仍输出 RGBA 字节 → 预览红蓝交换、肤色蓝青）。
            using var uiConv = _wic.CreateFormatConverter();
            uiConv.Initialize(frame, PixelFormat.Format32bppBGRA, BitmapDitherType.None, null, 0.0, BitmapPaletteType.Custom);
            uiConv.CopyPixels((uint)(w * 4), ui);
            PreviewFrame.Invoke(ui, w, h, w * 4);
        }
    }

    public void Dispose()
    {
        _stopped = true;
        try { _signal.Set(); } catch { }
        // 等解码线程退出再关句柄：有线程阻塞在事件上时关闭句柄是未定义行为，
        // 且 WaitOne 的 ObjectDisposedException 在后台线程外逃会直接杀进程
        _exited.Wait(2000);
        _signal.Dispose();
        try { _wic?.Dispose(); _wic = null; } catch { }   // WIC COM 工厂随解码线程退出后释放
    }
}
