using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneLink;

/// <summary>
/// 音频播放：手机 PCM（44100/单声道/16bit）→ 增益 → 固定延迟播放缓冲 → 输出设备。
/// 延迟由 PlayoutBuffer 钉死在目标附近，网络积压/停顿不会累积延迟。
/// 参数为可设置属性：LinkCore.ApplyConfig 在设置保存后注入，配合 Reset() 重建生效。
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    PlayoutBuffer? _playout;
    IWavePlayer? _output;
    /// <summary>状态锁：Feed（音频网络线程）与 Reset（设置应用）/EnsureStarted 串行，
    /// 防"Active=true 且 _playout=null"的半初始化静默态（该态下所有音频帧无日志丢弃）。</summary>
    readonly object _stateLock = new();
    public string DeviceName { get; private set; } = "";
    public bool Active { get; private set; }
    long _lastStartFailMs = -10_000;   // 启动失败退避（设备缺失时防每帧重试刷日志+反复 COM 枚举）
    bool _disposed;                    // Dispose 后在途 Feed 不得复活输出链（MergeClient.Dispose 不 join 接收线程）

    /// <summary>目标延迟 ms（默认 200ms；设置页可改，保存后 Reset 重建生效）。</summary>
    public int TargetMs { get; set; } = 200;
    /// <summary>自适应收敛下限 ms（AppConfig.AudioFloorMs；≥目标时缓冲钉死在目标不收敛）。</summary>
    public int FloorMs { get; set; } = 64;
    /// <summary>积压余量 ms：缓冲超过 目标+余量 就跳回目标（积压永不累积）。</summary>
    public int ExcessMs { get; set; } = 150;
    /// <summary>锁定的麦克风落地设备名（VB-Cable 渲染入口）。
    /// "CABLE In" 同时覆盖两种命名：老装机 "CABLE Input (VB-Audio Virtual Cable)"、
    /// 全新装机 INF 直装 "CABLE In 16 Ch (VB-Audio Virtual Cable)"（16 通道形态）。
    /// 找不到时回退系统默认输出（手机声音会外放），故匹配串必须宁短勿漏。</summary>
    public const string LockedDeviceMatch = "CABLE In";
    /// <summary>锁定的麦克风默认增益（2.0x）。</summary>
    public const double LockedMicGain = 2.0;

    /// <summary>输出设备名匹配串（已锁定为 CABLE Input）。</summary>
    public string DeviceMatch { get; set; } = LockedDeviceMatch;
    /// <summary>麦克风增益（已锁定 2.0 倍）。</summary>
    public double Gain { get; set; } = LockedMicGain;

    public void EnsureStarted()
    {
        lock (_stateLock)
        {
            if (Active || _disposed) return;
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .FirstOrDefault(d => d.FriendlyName.Contains(DeviceMatch, StringComparison.OrdinalIgnoreCase))
                ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            DeviceName = device.FriendlyName;

            // 积压余量收口：target+excess 不得超过环容量（2000ms），否则跳回永不触发、积压钉死在容量上
            var excess = Math.Clamp(ExcessMs, 20, Math.Max(20, 2000 - TargetMs));
            _playout = new PlayoutBuffer(targetMs: TargetMs, excessMs: excess, capacityMs: 2000,
                floorMs: Math.Min(FloorMs, TargetMs));
            _playout.AdaptiveChanged += t => Log.Info($"音频自适应目标 → {t}ms（欠载放宽/稳态收敛）");
            _output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
            _output.Init(_playout);
            _output.Play();
            Active = true;
            Log.Info($"音频输出: {DeviceName}（目标延迟{TargetMs}ms 下限{Math.Min(FloorMs, TargetMs)}ms，固定延迟缓冲，50ms拉取，增益{Gain:0.##}x）");
        }
    }

    public void Feed(byte[] buffer, int offset, int count)
    {
        // 增益就地缩放 PCM16（缓冲是复用的网络帧，只有这一个消费者，改写安全；零分配）
        if (Math.Abs(Gain - 1.0) > 0.01)
        {
            for (int i = offset; i + 1 < offset + count; i += 2)
            {
                short s = (short)(buffer[i] | (buffer[i + 1] << 8));
                s = (short)Math.Clamp((int)Math.Round(s * Gain), short.MinValue, short.MaxValue);
                buffer[i] = (byte)s;
                buffer[i + 1] = (byte)(s >> 8);
            }
        }

        lock (_stateLock)
        {
            // 设备被拔/重装后 WasapiOut 会静默停止——检测到不在播放就整体重建
            if (Active && _output?.PlaybackState != NAudio.Wave.PlaybackState.Playing)
            {
                Log.Info("音频输出异常停止，重建…");
                Reset();
            }
            if (!Active)
            {
                // 启动失败退避 3s：设备缺失时每帧重试会按帧率刷日志+反复 COM 枚举
                if (Environment.TickCount64 - _lastStartFailMs < 3000) return;
                try { EnsureStarted(); }
                catch (Exception ex) { _lastStartFailMs = Environment.TickCount64; Log.Info($"音频启动失败: {ex.Message}"); return; }
            }
            _playout?.Write(buffer, offset, count);
        }
    }

    /// <summary>整体重建音频输出（改延迟/设备/增益后立即生效）：下次 Feed 按新参数重建。</summary>
    public void Reset()
    {
        lock (_stateLock)
        {
            try { _output?.Dispose(); } catch { }
            _output = null;
            _playout = null;
            Active = false;
        }
    }

    public void Flush() => _playout?.Clear();

    public void Dispose()
    {
        lock (_stateLock)
        {
            _disposed = true;
            // Stop 与 Dispose 分开兜底：Stop 抛异常不能跳过 Dispose（漏释放 COM 资源）
            try { _output?.Stop(); } catch { }
            try { _output?.Dispose(); } catch { }
            Active = false;
        }
    }
}
