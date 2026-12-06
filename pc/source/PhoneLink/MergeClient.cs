using System.IO;
using System.Net;
using System.Net.Sockets;

namespace PhoneLink;

/// <summary>
/// 合并流客户端：音频/视频各一条连接（分通道设计，音频互不背视频队头阻塞）。
/// 帧格式：[4B长度][1B类型][8B PTS][载荷]，类型 1=JPEG 2=PCM；
/// 未知类型整帧跳过（为后续 PC→手机控制通道留兼容）。
/// 看门狗按通道分别以各自数据时间戳判定断流。
/// </summary>
public sealed class MergeClient : IDisposable
{
    /// <summary>单帧上限（异常流防护；1080p JPEG 约 2MB 绰绰有余）。</summary>
    const int MaxFrameBytes = 8 * 1024 * 1024;

    TcpListener? _audioListener;
    TcpListener? _videoListener;
    volatile bool _running;
    readonly byte[] _token = "PhoneLink1"u8.ToArray();
    readonly byte[] _reply = "PhoneLink2"u8.ToArray();
    VideoDecoder? _decoder;
    Thread? _decodeThread;
    string _lastAcceptError = "";             // 监听异常去重（端口被占时避免 1 条/秒刷屏）

    public readonly AudioPlayer Audio;
    public readonly CameraSender Camera;
    /// <summary>视频解码器（Start 前为 null）。</summary>
    public VideoDecoder? Decoder => _decoder;
    public bool AudioConnected { get; private set; }
    public bool VideoConnected { get; private set; }
    public DateTime AudioDataUtc { get; private set; } = DateTime.MinValue;
    public DateTime VideoDataUtc { get; private set; } = DateTime.MinValue;
    public long VideoFrames { get; private set; }
    public double VideoFps { get; private set; }
    DateTime _lastVideoArrival = DateTime.MinValue;

    public event Action<string>? OnLog;

    /// <summary>监听端口（设置页可改；音/视频端口改动经 MainWindow 调 RestartListening() 重建监听）。
    /// 注意手机端端口为编译期常量——改端口须两端同步，否则断链。</summary>
    public int AudioPort { get; set; } = 54346;
    public int VideoPort { get; set; } = 54347;
    /// <summary>解码限帧上限（经 LinkCore.ApplyConfig 注入）。</summary>
    public int MaxVideoFps { get; set; } = 30;

    public MergeClient()
    {
        Audio = new AudioPlayer();
        Camera = new CameraSender(0);
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _decoder = new VideoDecoder(Camera) { MaxVideoFps = MaxVideoFps };
        new Thread(AcceptLoopAudio) { IsBackground = true, Name = "MergeAudio" }.Start();
        new Thread(AcceptLoopVideo) { IsBackground = true, Name = "MergeVideo" }.Start();
        _decodeThread = new Thread(_decoder.Run) { IsBackground = true, Name = "VideoDecode" };
        _decodeThread.Start();
    }

    void AcceptLoopAudio()
    {
        while (_running)
        {
            try
            {
                _audioListener = new TcpListener(IPAddress.Loopback, AudioPort);
                _audioListener.Start();
                while (_running)
                {
                    using var client = _audioListener.AcceptTcpClient();
                    HandleAudio(client);
                }
            }
            catch (Exception ex)
            {
                // Dispose 关闭监听会中断阻塞中的 Accept——正常退出路径，不可外逃
                if (_running)
                {
                    if (ex.Message != _lastAcceptError) { _lastAcceptError = ex.Message; OnLog?.Invoke($"Audio accept: {ex.Message}"); }
                    Thread.Sleep(1000);
                }
            }
            finally { try { _audioListener?.Stop(); } catch { } }
        }
    }

    void AcceptLoopVideo()
    {
        while (_running)
        {
            try
            {
                _videoListener = new TcpListener(IPAddress.Loopback, VideoPort);
                _videoListener.Start();
                while (_running)
                {
                    using var client = _videoListener.AcceptTcpClient();
                    HandleVideo(client);
                }
            }
            catch (Exception ex)
            {
                // Dispose 关闭监听会中断阻塞中的 Accept——正常退出路径，不可外逃
                if (_running)
                {
                    if (ex.Message != _lastAcceptError) { _lastAcceptError = ex.Message; OnLog?.Invoke($"Video accept: {ex.Message}"); }
                    Thread.Sleep(1000);
                }
            }
            finally { try { _videoListener?.Stop(); } catch { } }
        }
    }

    void HandleAudio(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var token = new byte[_token.Length];
            if (!ReadExact(stream, token)) return;
            if (!token.AsSpan().SequenceEqual(_token)) { OnLog?.Invoke("音频握手令牌不符"); return; }
            stream.Write(_reply); stream.Flush();

            AudioConnected = true;
            OnLog?.Invoke("手机音频通道已接入");
            try { ParseRecords(stream, isAudio: true); }
            finally
            {
                AudioConnected = false;
                Audio.Flush();
                OnLog?.Invoke("手机音频通道断开");
            }
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"音频客户端: {ex.Message}");
            AudioConnected = false;
        }
    }

    void HandleVideo(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var token = new byte[_token.Length];
            if (!ReadExact(stream, token)) return;
            if (!token.AsSpan().SequenceEqual(_token)) { OnLog?.Invoke("视频握手令牌不符"); return; }
            stream.Write(_reply); stream.Flush();

            VideoConnected = true;
            VideoFrames = 0;
            _framesAtMark = 0;   // 重连清零基准，防 (VideoFrames-framesAtMark) 短暂为负
            OnLog?.Invoke("手机视频通道已接入");
            try { ParseRecords(stream, isAudio: false); }
            finally
            {
                VideoConnected = false;
                OnLog?.Invoke("手机视频通道断开");
            }
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"视频客户端: {ex.Message}");
            VideoConnected = false;
        }
    }

    long _framesAtMark;

    static bool ReadExact(NetworkStream s, byte[] buf, int count)
    {
        int off = 0;
        while (off < count)
        {
            int n = s.Read(buf, off, count - off);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    static bool ReadExact(NetworkStream s, byte[] buf) => ReadExact(s, buf, buf.Length);

    void ParseRecords(NetworkStream stream, bool isAudio)
    {
        var header = new byte[4];
        var lastFpsAt = DateTime.UtcNow;
        var warnedTypes = new HashSet<byte>();   // 未知类型只提示一次
        // 复用缓冲：动态画面时帧可达 100KB+，每帧 new 会打进大对象堆（LOH），
        // 堆积引发阻塞式 GC 秒级暂停 → 所有线程冻结 → 滤镜画绿屏。零分配是硬要求。
        var body = new byte[262144];
        while (_running)
        {
            if (!ReadExact(stream, header)) return;
            int total = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (total is < 9 or > MaxFrameBytes) throw new IOException($"非法帧长 {total}");
            if (body.Length < total) body = new byte[total];
            if (!ReadExact(stream, body, total)) return;
            int payload = total - 9;

            switch (body[0])
            {
                case 1 when !isAudio:
                {
                    var arrival = DateTime.UtcNow;
                    var gapMs = (arrival - _lastVideoArrival).TotalMilliseconds;
                    if (_lastVideoArrival != DateTime.MinValue && gapMs > 400)
                        Log.Info($"诊断: 视频到达间隔 {gapMs:F0}ms（网络/手机侧停顿）");
                    _lastVideoArrival = arrival;
                    _decoder?.Post(body, 9, payload);
                    VideoFrames++;
                    VideoDataUtc = arrival;
                    var now = DateTime.UtcNow;
                    if ((now - lastFpsAt).TotalMilliseconds >= 1000)
                    {
                        VideoFps = (VideoFrames - _framesAtMark) / (now - lastFpsAt).TotalSeconds;
                        _framesAtMark = VideoFrames;
                        lastFpsAt = now;
                    }
                    break;
                }
                case 2 when isAudio:
                    Audio.Feed(body, 9, payload);
                    AudioDataUtc = DateTime.UtcNow;
                    break;
                default:
                    if (warnedTypes.Add(body[0]))
                        OnLog?.Invoke($"忽略未知帧类型 {body[0]}（{(isAudio ? "音频" : "视频")}通道，可能来自更新版手机端）");
                    break;
            }
        }
    }

    /// <summary>重建监听与音频输出（音/视频/控制端口或延迟参数变更后调用）：
    /// Stop 中断 Accept，循环用新端口重建；已建立连接断开后手机端 1-3 秒内自动重连。</summary>
    public void RestartListening()
    {
        try { _audioListener?.Stop(); } catch { }
        try { _videoListener?.Stop(); } catch { }
        Audio.Reset();
        Log.Info("音/视频监听已重建（新端口/延迟参数生效）");
    }

    public void Dispose()
    {
        _running = false;
        // 先停监听与接收线程再释放解码器：ParseRecords 在途调用 _decoder.Post 触发
        // ObjectDisposedException 的窗口（解码器先亡=信号句柄已 Dispose）
        try { _audioListener?.Stop(); _videoListener?.Stop(); } catch { }
        _decodeThread?.Join(2000);
        _decoder?.Dispose();
        Audio.Dispose();
        Camera.Dispose();
    }
}
