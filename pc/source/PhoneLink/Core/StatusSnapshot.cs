namespace PhoneLink;

/// <summary>链路状态只读快照：UI 定时拉取（0.5s），避免事件轰炸 UI 线程。
/// 字段集合=UI 实际消费集；详细数据（帧计数/缓冲水位等）由 UI 直读对应通道。</summary>
public sealed class StatusSnapshot
{
    public bool DeviceOnline { get; init; }
    public bool AudioConnected { get; init; }
    public bool VideoConnected { get; init; }
    public double VideoFps { get; init; }
    public bool CameraAvailable { get; init; }

    // —— 手机控制（生效值） ——
    public bool ControlConnected { get; init; }
    public bool CameraOn { get; init; }
    public bool MicOn { get; init; }
    public bool TorchOn { get; init; }
    // —— 手机健康（缺失时 null/空） ——
    public int? Battery { get; init; }
    public string Thermal { get; init; } = "";
    /// <summary>电池温度 °C（手机端上报；-1=未上报/不可得）。</summary>
    public int TempC { get; init; } = -1;
}
