using NAudio.Wave;

namespace PhoneLink;

/// <summary>
/// 自适应延迟播放缓冲（漂移校正算法参考 Owlmic）：
/// ① 启动闸门：缓冲攒到目标才起播；运行中欠载 → 尾部渐出 → 静音 → 重新对闸（缺口不爆音）。
/// ② 漂移校正 = 连续变速重采样：播放速率按缓冲深度误差连续调制，深度取 ~0.5s 滑动平均
///    （瞬时深度会让高频发颤），±0.2% 钳制；每个输出帧经 Catmull-Rom 4 点插值产出——
///    全程不增删样本、无波形断裂。
/// ③ 超限安全网：缓冲 > 目标+余量 → 丢最旧回 ceiling（积压永不累积）。
/// ④ soft clip：峰值圆滑过渡不削平。
/// 自适应目标：currentTarget ∈ [AudioFloorMs(config), TargetMs(=config 初值/上限)]——真欠载
/// 快速放宽（+12ms/次，1s 冷却），连续干净 10s 起每秒 −2ms 慢收敛；下限=目标时缓冲钉死
/// （固定延迟）。目标被钳到 ≥64ms 时实际延迟=钳制值（与设置值不符，调用方应校验入参）。
/// 诊断：欠载/裁剪/漂移激活三组计数器，每 30s 有增量才输出"音频缓冲统计"行。
/// 44100Hz / 16bit / 单声道。
/// </summary>
public sealed class PlayoutBuffer : IWaveProvider
{
    readonly object _lock = new();
    readonly byte[] _ring;
    int _read, _write, _buffered;          // 字节
    int _targetMs;                         // 自适应当前目标（config 初值=上限）
    readonly int _excessBytes;
    readonly int _initialTargetMs;
    readonly int _floorMs;                 // 收敛下限（config AudioFloorMs；=目标时钉死固定延迟）
    bool _playing;

    // —— 漂移校正播放态（全部 _lock 内使用） ——
    double _phase;                         // 输出帧在队头两样本间的分数位置（样本单位）
    short _prev;                           // 队头前一样本（Catmull-Rom 第 4 点；跨闸保留保连续）
    float _depthAvg;                       // 缓冲深度滑动平均（样本数；漂移转向信号）
    int _fadeIn;                           // 起播渐入剩余帧数

    // 漂移校正常量（44.1k 换算）
    const float MaxDriftRatio = 0.002f;    // ±0.2% 最大速率调制
    const float DriftGain = 0.004f;        // 深度误差→速率增益（半目标误差时到顶）
    const float DepthAvgFrames = 22050f;   // ~0.5s @44.1k 深度平均窗口
    const int FadeFrames = 100;            // ~2.3ms 渐入渐出（缺口不爆音）
    const float SoftClipKnee = 0.95f;

    // 自适应步进
    const int RelaxMs = 12;
    const int TightenMs = 2;
    const int CleanSecToTighten = 10;
    bool _underrunThisSec;
    int _cleanSec;
    long _lastRelaxTick;
    long _lastAdaptSec = -1;

    // 诊断计数器（欠载事件 / 裁剪丢帧 / 漂移校正激活时长）
    long _underrunEvents, _clipSkipFrames, _driftActiveMs;
    long _lastStatUnderruns, _lastStatClip, _lastStatDrift;
    long _lastStatSec = -1;

    public WaveFormat WaveFormat { get; } = new(44100, 16, 1);

    /// <summary>当前缓冲毫秒数（状态展示/诊断）。</summary>
    public int BufferedMs
    {
        get { lock (_lock) return (int)((long)_buffered * 1000 / (44100 * 2)); }
    }

    /// <summary>自适应目标变化通知（诊断日志用，AudioPlayer 订阅）。</summary>
    public event Action<int>? AdaptiveChanged;

    public PlayoutBuffer(int targetMs = 100, int excessMs = 150, int capacityMs = 2000, int floorMs = 64)
    {
        int bytesPerMs = 44100 * 2 / 1000;   // 88（0.2% 量化误差无碍）
        _ring = new byte[bytesPerMs * capacityMs];
        _floorMs = Math.Max(64, floorMs);
        _initialTargetMs = Math.Max(targetMs, _floorMs);
        _targetMs = _initialTargetMs;
        _excessBytes = bytesPerMs * excessMs;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            int frames = count / 2;   // mono PCM16：1 帧 = 2 字节
            if (!_playing)
            {
                int t = MsToBytes(_targetMs);
                if (_buffered < t) { Zero(buffer, offset, count); return count; }   // 启动闸门（自适应目标）
                int trim = _buffered - t;   // 起播裁剪：丢最旧到正好目标
                if (trim > 0) { Skip(trim); _clipSkipFrames += trim / 2; }
                StartPlayout();
            }

            // 超限安全网（超带跳跃）：目标+余量之上丢最旧回 ceiling（大尖峰，不归漂移校正管）
            int ceiling = MsToBytes(_targetMs) + _excessBytes;
            if (_buffered > ceiling)
            {
                int clip = _buffered - ceiling;
                Skip(clip);
                _clipSkipFrames += clip / 2;
            }

            // 漂移校正：深度滑动平均 → 误差 → ±0.2% 速率调制。
            // 滑动平均按本回调帧数渐进收敛（~0.5s 尺度），瞬时包级跳动不进入转向信号。
            float smoothing = Math.Min(1f, frames / DepthAvgFrames);
            _depthAvg += (_buffered / 2f - _depthAvg) * smoothing;
            float targetSamples = MsToBytes(_targetMs) / 2f;
            float error = (_depthAvg - targetSamples) / Math.Max(1f, targetSamples);
            float speed = Math.Clamp(error * DriftGain, -MaxDriftRatio, MaxDriftRatio);
            double rate = 1.0 + speed;
            if (Math.Abs(speed) > 0.0004f) _driftActiveMs += frames * 1000L / 44100;

            // 欠载渐出规划：本回调内将耗尽 → 从 fadeOutFrom 帧起线性渐出（替代硬切静音，不爆音）
            int playable = (int)Math.Ceiling((_buffered / 2f - _phase) / rate);
            int fadeOutFrom = playable < frames ? Math.Max(0, playable - FadeFrames) : int.MaxValue;

            bool underrun = false;
            for (int i = 0; i < frames; i++)
            {
                if (_buffered == 0)
                {
                    underrun = true;
                    Zero(buffer, offset + i * 2, (frames - i) * 2);
                    break;
                }
                float level = 1f;
                if (_fadeIn > 0) { level *= 1f - _fadeIn / (float)FadeFrames; _fadeIn--; }
                if (i >= fadeOutFrom)
                {
                    int remain = Math.Max(0, playable - i);
                    level *= remain / (float)FadeFrames;
                }
                float v = Cubic(_prev, PeekShort(0), PeekShort(1), PeekShort(2), (float)_phase) * level;
                v = SoftClip(v / 32768f) * 32767f;
                short out16 = (short)Math.Clamp((int)Math.Round(v), short.MinValue, short.MaxValue);
                buffer[offset + i * 2] = (byte)out16;
                buffer[offset + i * 2 + 1] = (byte)(out16 >> 8);

                _phase += rate;
                while (_phase >= 1.0 && _buffered > 0)
                {
                    _prev = PopSample();
                    _phase -= 1.0;
                }
            }
            if (underrun)
            {
                _playing = false;   // 停播 → 缓冲回目标后重新对闸
                _underrunEvents++;
                OnUnderrun();
            }
            AdaptiveStep();
            return count;
        }
    }

    /// <summary>网络线程写入；容量不足时丢弃最旧数据（对应生产者侧丢帧）。</summary>
    public void Write(byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (count > _ring.Length)
            {
                offset += count - _ring.Length;
                count = _ring.Length;
            }
            int free = _ring.Length - _buffered;
            if (count > free) Skip(count - free);
            WriteInto(buffer, offset, count);
        }
    }

    /// <summary>清空并重新对闸（音频通道重连时调用）。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _read = _write = _buffered = 0;
            _playing = false;
            _phase = 0.0;
            _prev = 0;
            _depthAvg = 0f;
            _fadeIn = 0;
        }
    }

    // ---- 内部原语（均在 _lock 内调用） ----

    void StartPlayout()
    {
        _playing = true;
        _phase = 0.0;
        _fadeIn = FadeFrames;
        _depthAvg = _buffered / 2f;
    }

    static int MsToBytes(int ms) => ms * (44100 * 2 / 1000);

    void OnUnderrun()
    {
        _underrunThisSec = true;
        _cleanSec = 0;
        long now = Environment.TickCount64;
        if (now - _lastRelaxTick < 1000) return;   // 1s 冷却
        _lastRelaxTick = now;
        if (_targetMs < _initialTargetMs)
        {
            _targetMs = Math.Min(_initialTargetMs, _targetMs + RelaxMs);   // 快放宽
            var t = _targetMs;
            Task.Run(() => AdaptiveChanged?.Invoke(t));
        }
    }

    /// <summary>每秒步进（Read 端时钟）：连续干净 10s 起每秒 −2ms 慢收敛；欠载重置计数。
    /// 目标变化在锁内记快照、锁外触发订阅者（订阅方做日志 IO，不得占着播放锁）。</summary>
    void AdaptiveStep()
    {
        long sec = Environment.TickCount64 / 1000;
        if (sec == _lastAdaptSec) return;
        _lastAdaptSec = sec;
        MaybeLogStats(sec);
        int newTarget = -1;
        if (_underrunThisSec) { _underrunThisSec = false; return; }   // 欠载秒：OnUnderrun 已重置 _cleanSec
        _cleanSec++;
        if (_cleanSec >= CleanSecToTighten && _targetMs > _floorMs)
        {
            _targetMs -= TightenMs;
            newTarget = _targetMs;
        }
        if (newTarget > 0)
        {
            var t = newTarget;
            Task.Run(() => AdaptiveChanged?.Invoke(t));
        }
    }

    /// <summary>每 30s 检查一次计数器增量，窗口内有异常才输出一行统计（零异常保持安静）。</summary>
    void MaybeLogStats(long sec)
    {
        if (_lastStatSec < 0) { _lastStatSec = sec; return; }
        if (sec - _lastStatSec < 30) return;
        _lastStatSec = sec;
        if (_underrunEvents == _lastStatUnderruns && _clipSkipFrames == _lastStatClip &&
            _driftActiveMs == _lastStatDrift) return;
        Log.Info($"音频缓冲统计: 欠载{_underrunEvents}次（+{_underrunEvents - _lastStatUnderruns}） " +
                 $"裁剪丢帧{_clipSkipFrames}（+{_clipSkipFrames - _lastStatClip}） " +
                 $"漂移校正{_driftActiveMs}ms（+{_driftActiveMs - _lastStatDrift}） 目标{_targetMs}ms");
        _lastStatUnderruns = _underrunEvents;
        _lastStatClip = _clipSkipFrames;
        _lastStatDrift = _driftActiveMs;
    }

    // ---- 环形缓冲与采样原语（均在 _lock 内调用） ----

    void Skip(int bytes)
    {
        bytes = Math.Min(bytes, _buffered);
        _read = (_read + bytes) % _ring.Length;
        _buffered -= bytes;
    }

    /// <summary>窥视队头第 logicalIndex 个样本（0=队头）；越界钳到最后有效样本。</summary>
    short PeekShort(int logicalIndex)
    {
        int byteIdx = logicalIndex * 2;
        if (byteIdx >= _buffered) byteIdx = _buffered - 2;
        if (byteIdx < 0) return 0;
        int pos = (_read + byteIdx) % _ring.Length;
        return (short)(_ring[pos] | (_ring[(pos + 1) % _ring.Length] << 8));
    }

    /// <summary>弹出队头一个样本（消费 2 字节）。_buffered 为奇数（畸形流）时不出负。</summary>
    short PopSample()
    {
        if (_buffered < 2) return 0;
        short s = (short)(_ring[_read] | (_ring[(_read + 1) % _ring.Length] << 8));
        _read = (_read + 2) % _ring.Length;
        _buffered -= 2;
        return s;
    }

    void WriteInto(byte[] src, int srcOffset, int count)
    {
        int first = Math.Min(count, _ring.Length - _write);
        Array.Copy(src, srcOffset, _ring, _write, first);
        if (count > first) Array.Copy(src, srcOffset + first, _ring, 0, count - first);
        _write = (_write + count) % _ring.Length;
        _buffered += count;
    }

    static void Zero(byte[] buf, int offset, int count) => Array.Clear(buf, offset, count);

    // ---- 漂移校正信号处理 ----

    /// <summary>4 点 Catmull-Rom 插值：直线插值会随 t 变化 dull 高频（"s/t"音发颤），三次曲线消除。</summary>
    static float Cubic(float xm1, float x0, float x1, float x2, float t)
    {
        float c1 = 0.5f * (x1 - xm1);
        float c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
        float c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
        return ((c3 * t + c2) * t + c1) * t + x0;
    }

    /// <summary>峰值超过 knee 后圆滑压向满幅，不削平（削平会 crackle）。</summary>
    static float SoftClip(float x)
    {
        float over = Math.Abs(x) - SoftClipKnee;
        if (over <= 0f) return x;
        float room = 1f - SoftClipKnee;
        return (x >= 0f ? 1f : -1f) * (SoftClipKnee + room * MathF.Tanh(over / room));
    }
}
