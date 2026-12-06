using System.IO;
using System.Text.Json;

namespace PhoneLink;

/// <summary>
/// 应用配置：%AppData%\PhoneLink\config.json。
/// 内核在各自的重建周期（accept 循环重建监听、音频流重建、看门狗 tick）读取这些值，
/// 因此多数修改保存后无需重启软件即生效。
/// 注意：端口须与手机端编译期常量一致（手机端 54346-54350 硬编码），改动即断链。
/// </summary>
public sealed class AppConfig
{
    /// <summary>多设备时的目标 serial（空=自动按 USB>无线>模拟器 优先级）。</summary>
    public string PreferredSerial { get; set; } = "";
    /// <summary>音/视频/控制 reverse 端口与喇叭 forward 端口（须与手机端编译值一致）。</summary>
    public int AudioPort { get; set; } = 54346;
    public int VideoPort { get; set; } = 54347;
    /// <summary>控制通道 reverse 端口（手机端 ControlChannel 拨入，换行分隔 JSON 协议）。</summary>
    public int ControlPort { get; set; } = 54348;
    /// <summary>PC→手机喇叭通道 forward 端口（PC 连手机监听，握手 PhoneLink5/6）。</summary>
    public int SpeakerPort { get; set; } = 54349;

    // —— 手机控制期望状态（持久化；手机端连上后自动同步） ——
    /// <summary>摄像头期望开关（关=手机端释放摄像头，输出黑帧/预览黑屏）。</summary>
    public bool CameraOn { get; set; } = false;
    /// <summary>麦克风期望开关（关=手机端彻底停采，隐私指示灯灭）。</summary>
    public bool MicOn { get; set; } = false;
    /// <summary>闪光灯期望开关（独立手电模式，可不依赖摄像头）。</summary>
    public bool TorchOn { get; set; } = false;
    /// <summary>镜头期望（镜头 id 或 front/back）。</summary>
    public string LensId { get; set; } = "back";
    /// <summary>旋转期望（90° 量化 0/90/180/270，手机端按镜头持久化，此为当前镜头的同步值）。</summary>
    public int RotateDegrees { get; set; } = 0;
    /// <summary>PC 音频外放到手机喇叭（54349；默认关——旧手机端无监听，避免连接失败噪音）。
    /// 与麦克风可共存：回声由手机端治理栈兜底（通信模式 + 残留回声压制）。
    /// 手机端回声消除常开（无设置项）。</summary>
    public bool SpeakerOn { get; set; } = false;
    /// <summary>喇叭外放的采集来源（播放端点 FriendlyName 全名；空=自动优先级链：CABLE-B →
    /// Steam → 默认输出 → 第一个非 CABLE 输出）。所选设备不在场时自动落回链条。</summary>
    public string SpeakerDeviceName { get; set; } = "";
    /// <summary>副屏会话开关（期望状态，持久化；PC 重启后经 hello 重发 screen.start 恢复）。</summary>
    public bool ScreenOn { get; set; } = false;
    /// <summary>副屏捕获的目标显示器下标（ListDisplays 枚举顺序）；-1 = 自动（每次会话新鲜解析虚拟屏，拓扑切换跟随），显式下拉选择=固定索引。</summary>
    public int ScreenDisplayIndex { get; set; } = -1;
    /// <summary>目标延迟（经验值 200ms 稳；低于 ~150ms 在 USB 抖动时容易欠载）。</summary>
    public int LatencyTargetMs { get; set; } = 200;
    public int LatencyExcessMs { get; set; } = 150;
    /// <summary>音频缓冲收敛下限 ms（自适应目标只在 [此值, LatencyTargetMs] 内浮动；
    /// 设为 200=固定 200ms）。</summary>
    public int AudioFloorMs { get; set; } = 64;
    /// <summary>解码限帧上限（手机端只有 ~20fps，默认 30 是宽松上限）。</summary>
    public int MaxVideoFps { get; set; } = 30;
    /// <summary>外观主题：system=跟随系统 / dark / light（亮色=纸灰）；视频面恒暗不随动。</summary>
    public string Theme { get; set; } = "dark";
    public bool WatchdogEnabled { get; set; } = true;
    public int WatchdogTimeoutSec { get; set; } = 6;

    public string HotkeyScreenshot { get; set; } = "Ctrl+Alt+S";
    public string HotkeyToggleWindow { get; set; } = "Ctrl+Alt+H";
    public string HotkeyRestartApp { get; set; } = "Ctrl+Alt+R";
    /// <summary>启动时最小化到托盘（不弹主窗口）。默认 false=打开主界面；
    /// 开机自启注册表项附加 --minimized 参数让托盘启动不依赖此项。</summary>
    public bool StartMinimized { get; set; } = false;
    /// <summary>标题栏 × 的行为：0=每次询问，1=最小化到托盘，2=直接退出。确认弹窗勾选"记住"时写入。</summary>
    public int CloseAction { get; set; } = 0;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PhoneLink", "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppConfig();
            // 所有加载路径统一过 Sanitize：手改越界值收进合法区间
            return Sanitize(JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath)) ?? new AppConfig());
        }
        catch (Exception ex)
        {
            Log.Warn($"配置读取失败，使用默认值: {ex.Message}");
            try
            {
                // 损坏的配置留档备查，避免静默吞掉用户排障线索
                var bad = FilePath + ".bad";
                if (File.Exists(FilePath)) File.Copy(FilePath, bad, overwrite: true);
            }
            catch { }
        }
        return Sanitize(new AppConfig());
    }

    /// <summary>手改 JSON 兜底：所有数值字段收进合法区间（例如 WatchdogTimeoutSec=0 会让看门狗进重启死循环）。</summary>
    static AppConfig Sanitize(AppConfig c)
    {
        c.AudioPort = Math.Clamp(c.AudioPort, 1, 65535);
        c.VideoPort = Math.Clamp(c.VideoPort, 1, 65535);
        c.ControlPort = Math.Clamp(c.ControlPort, 1, 65535);
        c.SpeakerPort = Math.Clamp(c.SpeakerPort, 1, 65535);
        c.LatencyTargetMs = Math.Clamp(c.LatencyTargetMs, 20, 1000);
        c.LatencyExcessMs = Math.Clamp(c.LatencyExcessMs, 20, 2000);
        c.AudioFloorMs = Math.Clamp(c.AudioFloorMs, 64, 1000);
        c.WatchdogTimeoutSec = Math.Clamp(c.WatchdogTimeoutSec, 3, 300);
        c.MaxVideoFps = Math.Clamp(c.MaxVideoFps, 1, 60);
        c.LensId = string.IsNullOrWhiteSpace(c.LensId) ? "back" : c.LensId;
        c.SpeakerDeviceName = c.SpeakerDeviceName?.Trim() ?? "";
        return c;
    }

    static readonly object _saveLock = new();

    public void Save()
    {
        // Save 从 UI 线程与控制读线程并发调用（SetDesired*/AdoptHelloSnapshot），加锁防
        // 两线程写同一 .tmp 文件抛 IOException 丢保存。
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                // 原子写：先落临时文件再替换，崩溃/断电不会留下半截 JSON
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp,
                    System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex) { Log.Error($"配置保存失败: {ex.Message}"); }
        }
    }
}
