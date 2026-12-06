using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace PhoneLink;

/// <summary>
/// PC→手机喇叭通道（54349 forward）：PC 连接手机 54349 监听（forward 方向），
/// 采集 PC 输出设备环回 → 重采样 48k/双声道/PCM16 → 帧协议推给手机外放。
/// 帧协议：[4B 大端长度][1B 类型=4][8B 大端 PTS 微秒][载荷]；握手 手机回 "PhoneLink6"。
/// 生命周期完全由 Desired 驱动（会话代数令牌防快速关-开双线程）：Desired=false 时整个通道
/// 停止（不拨号无噪音，旧手机端无监听）。通道开/关瞬间其他隧道会抖，状态显示用持续状态。
/// </summary>
public sealed class SpeakerChannel : IDisposable
{
    const string HandshakeOut = "PhoneLink5";
    const string HandshakeIn = "PhoneLink6";
    const int TargetRate = 48000;

    // 低延迟调度 P/Invoke：1ms 系统时钟粒度 + MMCSS Pro Audio 线程提权（失败均静默降级）
    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint uPeriod);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll", SetLastError = true)]
    static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    Thread? _worker;
    volatile bool _running;
    volatile bool _desired;
    int _generation;              // 会话代数：SetDesired 每次自增，旧代数线程见到代数不符即退出
    Socket? _sock;
    volatile bool _connected;
    int _retryCount;   // 重连失败限流：首条+每 10 条记日志（旧手机端无监听时开着开关不刷屏）
    long _ptsBaseTimestamp;                 // Stopwatch 原始刻度基准（PTS 微秒换算用）

    public int Port { get; set; } = 54349;
    public bool Connected => _connected;
    public bool Desired => _desired;

    /// <summary>外放采集来源的显式选择（设置页喇叭输出设备；空=自动优先级链）。
    /// 存全名，PickRenderEndpoint 按 精确→包含 匹配活动端点；LinkCore.ApplyConfig 写入，
    /// 会话活动中变更由其先停后启重建采集链。</summary>
    public string CaptureDeviceName { get; set; } = "";

    /// <summary>自动优先级链的匹配关键字：CABLE-B=VB-Cable A+B 第二根线（与麦克风线物理隔离，
    /// 装了即最先选用）→ Steam Streaming Speakers=Steam 客户端虚拟扬声器（本机不响且与
    /// CABLE 麦克风完全隔离）。二者都不在才落默认输出（实体音箱会跟着响）。</summary>
    static readonly string[] AutoChainKeywords = { "CABLE-B", "Steam Streaming Speakers" };

    public event Action<string>? OnLog;

    readonly MMDeviceEnumerator _enumerator = new();

    /// <summary>设定期望：true 启动连接+采集循环，false 整体停止。幂等。</summary>
    readonly object _lifecycleLock = new();

    public void SetDesired(bool on)
    {
        // 生命周期锁：SetDesired 可从 UI 线程与控制读线程并发到达（同 ScreenChannel 疑点）
        lock (_lifecycleLock)
        {
            SetDesiredLocked(on);
        }
    }

    private void SetDesiredLocked(bool on)
    {
        if (_desired == on) return;
        _desired = on;
        _generation++;   // 任何切换都换代：旧代数线程在下一轮检查点退出
        if (on)
        {
            if (_running) return;
            _running = true;
            _worker = new Thread(RunLoop) { IsBackground = true, Name = "SpeakerChannel", Priority = ThreadPriority.Highest };
            _worker.Start();
            OnLog?.Invoke($"喇叭通道：启动（{Port}）");
        }
        else
        {
            _running = false;
            try { _sock?.Close(); } catch { }   // close 解开阻塞中的 socket.Send
            _worker?.Interrupt();
            _worker?.Join(2000);
            _worker = null;
            OnLog?.Invoke("喇叭通道：停止");
        }
    }

    void RunLoop()
    {
        int gen = _generation;   // 本会话代数：换代即退出
        while (_running && _desired && gen == _generation)
        {
            Socket? socket = null;
            try
            {
                socket = ConnectAndHandshake();
                if (gen != _generation) { try { socket.Close(); } catch { } return; }   // 换代：握手成果作废
                _sock = socket;
                _connected = true;
                _retryCount = 0;
                OnLog?.Invoke("喇叭通道：已连接手机");
                PumpAudio(socket);   // 阻塞推送直到断开/停止
            }
            catch (Exception e)
            {
                _retryCount++;
                if (_running && _desired && gen == _generation && (_retryCount == 1 || _retryCount % 10 == 0))
                    OnLog?.Invoke($"喇叭通道：{e.Message}（已重试 {_retryCount} 次）");
            }
            finally
            {
                // _connected 与 _sock 同守卫：旧代数线程不得覆写新一代的连接态
                if (gen == _generation) _connected = false;
                if (ReferenceEquals(_sock, socket)) _sock = null;
                try { socket?.Close(); } catch { }
            }
            if (_running && _desired && gen == _generation)
            {
                try { Thread.Sleep(3000); } catch (ThreadInterruptedException) { break; }
            }
        }
        if (gen == _generation) _connected = false;
    }

    Socket ConnectAndHandshake()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        socket.Connect("127.0.0.1", Port);
        socket.SendTimeout = 5000;   // 手机端停读时防发送线程永久阻塞（_connected 恒 true 假在线）
        socket.Send(System.Text.Encoding.ASCII.GetBytes(HandshakeOut));
        var expect = System.Text.Encoding.ASCII.GetBytes(HandshakeIn);
        var got = new byte[expect.Length];
        int read = 0;
        socket.ReceiveTimeout = 2000;
        while (read < expect.Length)
        {
            int n = socket.Receive(got, read, got.Length - read, SocketFlags.None);
            if (n <= 0) throw new IOException($"手机端未握手（{Port} 无监听或旧手机端）");
            read += n;
        }
        if (!got.AsSpan().SequenceEqual(expect)) throw new IOException("喇叭握手回执不符");
        socket.ReceiveTimeout = 0;   // 本通道几乎只发不收，转纯阻塞
        return socket;
    }

    /// <summary>选环回采集端点：显式选择优先（设置页喇叭输出设备，FriendlyName 精确→包含匹配；
    /// 不在场记日志落回自动链），自动链=CABLE-B → Steam Streaming Speakers → 系统默认输出 →
    /// 第一个非 CABLE 活动输出。CABLE 主线（麦克风落地线）任何分支都不选，否则声音回环。</summary>
    MMDevice? PickRenderEndpoint()
    {
        try
        {
            var actives = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var picked = CaptureDeviceName;
            if (picked.Length > 0)
            {
                var hit = actives.FirstOrDefault(d => d.FriendlyName == picked)
                       ?? actives.FirstOrDefault(d => d.FriendlyName.Contains(picked, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
                OnLog?.Invoke($"喇叭采集：所选设备不在场（{picked}），落回自动优先级链");
            }
            foreach (var kw in AutoChainKeywords)
            {
                var auto = actives.FirstOrDefault(d => d.FriendlyName.Contains(kw, StringComparison.OrdinalIgnoreCase));
                if (auto != null) return auto;
            }
            OnLog?.Invoke("喇叭采集：无虚拟隔离端点（CABLE-B/Steam），回退默认输出（实体音箱会同时发声）");
        }
        catch (Exception ex) { OnLog?.Invoke($"喇叭采集来源枚举失败，回退默认输出: {ex.Message}"); }
        try { return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console); }
        catch { }
        try
        {
            return _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .FirstOrDefault(d => !d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase));
        }
        catch { }
        return null;
    }

    /// <summary>采集链：变体轮换 V0=NAudio-CABLE / V1=NAudio-Realtek / V2=裸WASAPI轮询-CABLE /
    /// V3=裸WASAPI轮询-Realtek，失聪重建轮换/粘滞；下游链路不变：BufferedWaveProvider →
    /// ToSampleProvider(float) → [≠48k 重采样] → 手工 float→PCM16LE 双声道打包。</summary>
    void PumpAudio(Socket socket)
    {
        const int HeaderLen = 13;       // 4B 长度 + 1B 类型 + 8B PTS
        const int MaxChunkFrames = 480; // 10ms @48k，压低单包打包延迟
        var sendBuf = new byte[HeaderLen + MaxChunkFrames * 4];   // header+pcm 同缓冲一次 Send，免两次 syscall
        sendBuf[4] = 4;                 // 帧类型 =4（喇叭 PCM）
        _ptsBaseTimestamp = Stopwatch.GetTimestamp();
        // 每次新会话恒从 V2（低延迟裸 WASAPI 轮询，10ms 粒度）起跑，避免开关两次喇叭误轮换进 NAudio 50ms 大包变体；
        // 仅当当前变体真失聪时才在会话内轮换兜底。
        int probeVariant = 2;
        var chain = CreateCaptureChain(probeVariant++);
        long windowSent = 0;
        long windowStart = Stopwatch.GetTimestamp();
        int stickyVariant = -1;   // 最近一个供数健康的变体：证明健康后重建锁死它，不再轮换
        // 1ms 时钟粒度 + MMCSS Pro Audio：把空等 Sleep 抖动从 Windows 默认 15.6ms 压到 2ms
        bool timerBoosted = false;
        IntPtr mmcssHandle = IntPtr.Zero;
        try
        {
            try { timerBoosted = timeBeginPeriod(1) == 0; } catch { }
            try { uint idx = 0; mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref idx); } catch { }

            int lowStreak = 0;   // 观察区连续计数
            while (_running && _desired)
            {
                chain.Poll();   // 轮询变体：手动取包入缓冲（事件变体空操作）
                long now = Stopwatch.GetTimestamp();
                long dtMs = (now - windowStart) * 1000 / Stopwatch.Frequency;
                if (dtMs >= 3000)
                {
                    long cap = Interlocked.Exchange(ref chain.WindowCapture, 0);
                    // 3 秒窗口阈值 = 每秒字节数 × 3（拿 3 秒捕获量比 1 秒阈值会把
                    // 供数速率仅 1/3 的半失聪变体误判健康并粘滞锁死）
                    long floor = (long)chain.Fmt.SampleRate * chain.Fmt.Channels * 4 * dtMs / 1000;
                    // 三层判定：WASAPI loopback 实测供数天然有
                    // 2-3% 时钟/包边界损耗（1125/1152≈97.7%），拿 100% 理论线当健康线会把
                    // 健康变体每窗口误判失聪反复拆建=每 3 秒供数中断一次=手机喇叭周期卡顿。
                    // ≥90% 健康（锁死+清计数）；<50% 真死立即重建；50-90% 观察区连续 2 次才动手。
                    double ratio = floor > 0 ? (double)cap / floor : 1.0;
                    OnLog?.Invoke($"喇叭采集窗口[{chain.VariantName}]：捕获 {cap / 1000}KB / 发送 {windowSent / 1000}KB（{dtMs / 1000} 秒阈值 {floor / 1000}KB，供数 {ratio * 100:F0}%）");
                    windowSent = 0;
                    windowStart = now;
                    if (ratio >= 0.90)
                    {
                        stickyVariant = chain.VariantNumber;   // 供数健康：锁死该变体
                        lowStreak = 0;
                    }
                    else if (ratio < 0.50 || ++lowStreak >= 2)
                    {
                        // 真失聪（近零）或观察区连续两窗劣化：有粘滞变体就重建它（自愈），否则轮换下一变体继续找
                        lowStreak = 0;
                        OnLog?.Invoke($"喇叭采集：[{chain.VariantName}] 供数 {ratio * 100:F0}%，重建{(stickyVariant >= 0 ? $"粘滞变体 V{stickyVariant}" : "换下一变体")}");
                        chain.Dispose();
                        chain = CreateCaptureChain(stickyVariant >= 0 ? stickyVariant : probeVariant++);
                    }
                }
                // 供数门禁：BufferedWaveProvider.Read 会把不足 count 的部分零填满
                // （真实音频被稀释成卡顿）——按实际缓冲字节定长读取即可避免。
                int availBytes = chain.Buffered.BufferedBytes;
                int frameBytes = chain.Fmt.Channels * 4;
                if (availBytes < frameBytes)
                { Thread.Sleep(2); continue; }
                int floatsToRead = Math.Min(availBytes / 4, chain.FloatBuf.Length);
                int n = chain.Samples.Read(chain.FloatBuf, 0, floatsToRead);   // n = float 样本数（交错）
                if (n < chain.SrcChannels) { Thread.Sleep(2); continue; }
                int frames = n / chain.SrcChannels;

                // float32 → PCM16LE 双声道打包（多通道取前两路；单声道复制到两路）
                float volume = chain.VolumeScalar;   // Windows 音量标量（音量关联，每次读取 ~µs 级）
                for (int f = 0; f < frames; f++)
                {
                    for (int ch = 0; ch < 2; ch++)
                    {
                        float v = chain.Mono ? chain.FloatBuf[f] : chain.FloatBuf[f * chain.SrcChannels + Math.Min(ch, chain.SrcChannels - 1)];
                        v *= volume;
                        v = SoftLimit(v);   // 软限幅：环回混音热信号超 ±1.0 时渐进压缩，替代硬削波破音
                        short s = (short)Math.Clamp(v * 32767f, short.MinValue, short.MaxValue);
                        int o = HeaderLen + (f * 2 + ch) * 2;
                        sendBuf[o] = (byte)s;
                        sendBuf[o + 1] = (byte)(s >> 8);
                    }
                }
                int bytes = frames * 4;
                windowSent += bytes;

                // 先除后乘（double 中转）：长会话 ticks*1e6 会在 ~10.7 天溢出 Int64
                long pts = (long)((Stopwatch.GetTimestamp() - _ptsBaseTimestamp) * (1_000_000.0 / Stopwatch.Frequency));
                sendBuf[0] = (byte)((9 + bytes) >> 24); sendBuf[1] = (byte)((9 + bytes) >> 16);
                sendBuf[2] = (byte)((9 + bytes) >> 8); sendBuf[3] = (byte)(9 + bytes);
                for (int i = 0; i < 8; i++) sendBuf[12 - i] = (byte)(pts >> (i * 8));   // 大端 PTS
                socket.Send(sendBuf, 0, HeaderLen + bytes, SocketFlags.None);
            }
        }
        finally
        {
            if (mmcssHandle != IntPtr.Zero) { try { AvRevertMmThreadCharacteristics(mmcssHandle); } catch { } }
            if (timerBoosted) { try { timeEndPeriod(1); } catch { } }
            chain.Dispose();
        }
    }

    /// <summary>软限幅：±0.9 线性膝点，超出部分 tanh 渐进压缩至 ±1（膝点斜率连续无爆点，
    /// 小信号严格直通）。环回采的是混音后信号，多会话叠加可超 ±1.0——硬 Clamp 即削波破音。</summary>
    static float SoftLimit(float v)
    {
        float a = Math.Abs(v);
        if (a <= 0.9f) return v;
        var lim = 0.9f + 0.1f * MathF.Tanh((a - 0.9f) / 0.1f);
        return Math.Sign(v) * lim;
    }

    /// <summary>真实扬声器端点（第一个非 CABLE 的活动输出；变体 V1/V3 用）。</summary>
    MMDevice? PickRealtekEndpoint()
    {
        try
        {
            return _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .FirstOrDefault(d => !d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    CaptureChain CreateCaptureChain(int variant)
    {
        // 变体矩阵：V0/V2=锁定主选端点，V1/V3=真实扬声器；V2/V3=裸 WASAPI 轮询（无事件）
        int v = variant % 4;
        MMDevice device = (v == 1 || v == 3)
            ? (PickRealtekEndpoint() ?? PickRenderEndpoint()) ?? throw new IOException("无活动输出设备可环回")
            : PickRenderEndpoint() ?? throw new IOException("无活动输出设备可环回");
        CaptureChain chain;
        try
        {
            chain = new CaptureChain(device, v, m => OnLog?.Invoke(m));
        }
        catch
        {
            device.Dispose();   // 链构造失败：已取到的端点不能随异常泄漏
            throw;
        }
        // 显式记录实际采集端点与变体（排障"实际无声"先核对这里选到了什么）
        OnLog?.Invoke($"喇叭采集端点：{device.FriendlyName}（{chain.Fmt.SampleRate}Hz {chain.Fmt.Channels}ch→48k 环回，变体 {chain.VariantName}）");
        return chain;
    }

    /// <summary>一条可整体重建的采集链（端点+环回客户端+缓冲+采样适配）。WindowCapture=本链
    /// 捕获字节计数（3 秒窗口由 PumpAudio 读取清零）；失聪客户端特征=窗口字节近零。
    /// 变体：0=NAudio 事件驱动-主选；1=NAudio-真实扬声器；2=裸 WASAPI 轮询-主选；3=轮询-真实扬声器。</summary>
    sealed class CaptureChain : IDisposable
    {
        public readonly MMDevice Device;
        public readonly string VariantName;
        public readonly bool PollMode;
        public readonly WasapiLoopbackCapture? Capture;   // 事件变体专用；轮询变体为 null
        readonly AudioClient? _rawClient;                 // 轮询变体专用
        readonly AudioCaptureClient? _rawCaptureClient;
        public readonly WaveFormat Fmt;
        byte[] _pollScratch = new byte[19200];   // 100ms @48k/2ch float
        public readonly BufferedWaveProvider Buffered;
        public readonly ISampleProvider Samples;
        public readonly int SrcChannels;
        public readonly bool Mono;
        public readonly float[] FloatBuf;
        public readonly int VariantNumber;
        public long WindowCapture;

        /// <summary>Windows 端点音量标量（0..1）：外放声音跟随 Windows 音量滑杆——虚拟端点的
        /// loopback 采集不受其主音量影响，须读标量手动乘入。同步直读属性，~µs 级。</summary>
        public float VolumeScalar
        {
            get { try { return Device.AudioEndpointVolume.MasterVolumeLevelScalar; } catch { return 1f; } }
        }

        public CaptureChain(MMDevice device, int variant, Action<string> onLog)
        {
            Device = device;
            VariantNumber = variant;
            bool realtek = variant == 1 || variant == 3;
            PollMode = variant == 2 || variant == 3;
            VariantName = $"V{variant} {(PollMode ? "轮询" : "NAudio")}-{(realtek ? "备选" : "主选")}";

            if (!PollMode)
            {
                Capture = new WasapiLoopbackCapture(device);
                Buffered = new BufferedWaveProvider(Capture.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true,   // 消费不掉丢最旧（外放容忍，绝不积压延迟）
                };
                Capture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        var first = Interlocked.Read(ref WindowCapture) == 0;
                        Interlocked.Add(ref WindowCapture, e.BytesRecorded);
                        if (first) onLog($"喇叭采集：首字节到达（{e.BytesRecorded}B）");
                        Buffered.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    }
                };
                // NAudio 在采集线程内吞掉异常（只触发 RecordingStopped）——不订阅=客户端死亡完全不可见
                Capture.RecordingStopped += (_, e) => onLog($"喇叭环回客户端停止：{e.Exception?.GetType().Name ?? "无异常"} {e.Exception?.Message}");
                Fmt = Capture.WaveFormat;
                var sp = Buffered.ToSampleProvider();   // float32 交错样本
                if (sp.WaveFormat.SampleRate != TargetRate)
                    sp = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(sp, TargetRate);   // 设备混音率≠48k 才重采样
                Samples = sp;
                Capture.StartRecording();   // NAudio 事件变体构造后必须显式启动，缺它=该变体零捕获
            }
            else
            {
                // 裸 WASAPI 轮询：绕开 NAudio 的事件等待——区分"引擎无数据"与"事件未投递"。
                // AudioClient getter 每次 Activate 新 COM 实例：只取一次并复用。
                _rawClient = device.AudioClient;
                Fmt = _rawClient.MixFormat;
                // MixFormat 是 WAVE_FORMAT_EXTENSIBLE——ToSampleProvider 不认 Extensible 编码；
                // 须归一化为 IeeeFloat 标签。WaveFormat(rate,32,ch) 会打 Pcm 标签，
                // ToSampleProvider 据此选 Pcm32BitToSampleProvider 把 float 位型当 int32 读
                // （0.25→0.488，动态范围塌缩），绝不能用。
                if (Fmt.Encoding == WaveFormatEncoding.Extensible && Fmt.BitsPerSample == 32)
                    Fmt = WaveFormat.CreateIeeeFloatWaveFormat(Fmt.SampleRate, Fmt.Channels);
                try
                {
                    _rawClient.Initialize(
                        AudioClientShareMode.Shared,
                        AudioClientStreamFlags.Loopback,   // 轮询模式不设 EventCallback
                        400_000, 0, Fmt, Guid.Empty);      // 40ms 共享缓冲（优先低延迟；个别驱动拒收则回退 200ms）
                }
                catch
                {
                    _rawClient.Initialize(
                        AudioClientShareMode.Shared,
                        AudioClientStreamFlags.Loopback,
                        2_000_000, 0, Fmt, Guid.Empty);
                }
                _rawCaptureClient = _rawClient.AudioCaptureClient;
                _rawClient.Start();
                Buffered = new BufferedWaveProvider(Fmt)
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true,
                };
                var sp = Buffered.ToSampleProvider();
                if (sp.WaveFormat.SampleRate != TargetRate)
                    sp = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(sp, TargetRate);
                Samples = sp;
            }
            SrcChannels = Samples.WaveFormat.Channels;
            Mono = SrcChannels == 1;
            FloatBuf = new float[480 * SrcChannels];   // 10ms @48k（对齐 PumpAudio MaxChunkFrames）
        }

        /// <summary>轮询变体：手动取包入缓冲（事件变体空操作）。由 PumpAudio 每次迭代调用。</summary>
        public void Poll()
        {
            if (!PollMode) return;
            var cc = _rawCaptureClient!;
            int next = cc.GetNextPacketSize();
            while (next > 0)
            {
                IntPtr data = cc.GetBuffer(out int frames, out AudioClientBufferFlags flags);   // 返回原生数据指针
                int bytes = frames * Fmt.Channels * 4;   // IEEE float 32bit
                if (bytes > _pollScratch.Length) _pollScratch = new byte[bytes];
                if (bytes > 0)
                {
                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                    {
                        // WASAPI 规范：SILENT 包的数据指针内容未定义——零填充当静音
                        Array.Clear(_pollScratch, 0, bytes);
                    }
                    else
                    {
                        System.Runtime.InteropServices.Marshal.Copy(data, _pollScratch, 0, bytes);
                    }
                    Buffered.AddSamples(_pollScratch, 0, bytes);
                    WindowCapture += bytes;
                }
                cc.ReleaseBuffer(frames);
                next = cc.GetNextPacketSize();
            }
        }

        public void Dispose()
        {
            try { Capture?.StopRecording(); } catch { }
            try { Capture?.Dispose(); } catch { }
            try { _rawClient?.Stop(); } catch { }
            try { _rawClient?.Dispose(); } catch { }
            try { Device.Dispose(); } catch { }
        }
    }

    public void Dispose() => SetDesired(false);
}
