using System.Diagnostics;
using System.IO;

namespace PhoneLink;

/// <summary>
/// adb 隧道守护：每 3 秒维护 forward（喇叭/副屏）与 reverse（音频/视频/控制）隧道。
/// USB 重插后旧表项会"半死"（手机→PC 通、PC→手机黑洞），须周期性重跑 adb reverse/forward
/// 让 adbd 重建表项；治愈仅在对应通道未连接时进行（回调判定），且最多 10 秒一次。
/// 参数为可设置属性：LinkCore.ApplyConfig 在设置保存后注入，下一 tick 生效。
/// </summary>
public sealed class AdbLink : IDisposable
{
    readonly object _gate = new();
    readonly string _adb;
    string[] _mergePorts;
    System.Threading.Timer _timer;
    bool _busy;
    DateTime _lastHealUtc = DateTime.MinValue;
    bool _adbWarned;

    /// <summary>adb.exe 固化解析（无设置项）：随应用安装目录自动关联，打包后零配置。
    /// 打包布局 &lt;install&gt;\tools\adb\ 直接命中；开发布局（release\ 与 tools\ 平级）回退 ..\tools\。
    /// 每次启动新鲜解析，目录整体挪动不用改任何配置。</summary>
    public static string ResolveExePath()
    {
        var fallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "tools", "adb", "adb.exe"));
        foreach (var root in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "..") })
        {
            var p = Path.GetFullPath(Path.Combine(root, "tools", "adb", "adb.exe"));
            if (File.Exists(p)) return p;
        }
        return fallback;
    }

    /// <summary>多设备时的目标 serial（null/空=自动按优先级选择）。</summary>
    public string? PreferredSerial { get; set; }
    /// <summary>最近一次 adb devices 解析出的全部在线 serial（设置页设备下拉用）。</summary>
    public string[] Devices { get; private set; } = Array.Empty<string>();
    /// <summary>reverse 端口对 [音频, 视频, 控制]。</summary>
    public string[] MergePorts { get => _mergePorts; set => _mergePorts = value; }
    /// <summary>手机端整合版包名（看门狗/手动重连启停 App 用）。</summary>
    public string PhonePackage { get; set; } = "com.phonelink.app";
    /// <summary>手机端主 Activity（拉起 App 用）。</summary>
    public string PhoneActivity { get; set; } = "com.github.digitallyrefined.androidipcamera.activities.MainActivity";
    public string Serial { get; private set; } = "";
    public bool DeviceOnline { get; private set; }
    public string LastAction { get; private set; } = "";
    /// <summary>按端口判定是否治愈（参数=端口号）：某通道未连接时才允许 remove+re-add
    /// 该通道的 reverse——治愈音频时不误杀正在直播的视频通道。</summary>
    public Func<string, bool> ShouldHealPort { get; set; } = _ => true;
    /// <summary>PC→手机方向（forward）端口列表（如 54349 喇叭），随 Tick 周期维护。</summary>
    public string[] ForwardPorts { get; set; } = Array.Empty<string>();
    /// <summary>forward 端口治愈判定（参数=端口号）：返回 true 才允许 remove+re-add。
    /// adbd 对已存在 forward 表项重复 add 不刷新（同 reverse 坑），按通道粒度治愈。</summary>
    public Func<string, bool> ShouldHealForwardPort { get; set; } = _ => true;

    public event Action<string>? OnLog;

    public AdbLink()
    {
        _adb = ResolveExePath();
        _mergePorts = new[] { "54346", "54347" };
        _timer = new System.Threading.Timer(_ => Tick(), null, 500, 3000);
    }

    void Run(params string[] args)
    {
        // ArgumentList 传参：参数不经命令行字符串二次解析。
        var psi = new ProcessStartInfo(_adb)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        // 先异步排空再等待：重定向了却不读，输出超过管道容量子进程即阻塞，每次调用退化为 8s 超时
        _ = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        // 超时不 Kill 会留下僵尸 adb（服务器卡死期每 tick 累积）
        if (!p.WaitForExit(8000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
        }
    }

    void Tick()
    {
        if (_busy) return;
        lock (_gate)
        {
            if (_busy) return;
            _busy = true;
        }
        try
        {
            if (!_adbWarned && !File.Exists(_adb))
            {
                _adbWarned = true;   // 订阅 OnLog 之前构造器里发警告必然丢失，挪到首个 tick
                OnLog?.Invoke($"警告: adb 不存在: {_adb}（安装目录 tools\\adb\\ 缺文件）");
            }
            string devices = Capture("devices");
            var candidates = devices.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.EndsWith("\tdevice") || l.EndsWith("\tdevice\r"))
                .Select(l => l.Split('\t')[0].Trim())
                .ToList();
            // 设备优先级：USB 真机 > 无线真机(127.0.0.1:port) > 模拟器(emulator-*)。
            // 注意模拟器序列号（emulator-5554）不含冒号——USB 判定必须排除 emulator- 前缀。
            var usb = candidates.FirstOrDefault(s => !s.Contains(':') && !s.StartsWith("emulator-"));
            var wireless = candidates.FirstOrDefault(s => s.StartsWith("127.0.0.1:"));
            Devices = candidates.ToArray();   // 设备下拉数据源（每 tick 刷新）
            var preferred = !string.IsNullOrWhiteSpace(PreferredSerial)
                ? candidates.FirstOrDefault(s => s == PreferredSerial.Trim()) : null;
            var line = preferred ?? usb ?? wireless
                     ?? candidates.FirstOrDefault(s => s.StartsWith("emulator-"))
                     ?? candidates.FirstOrDefault();
            DeviceOnline = line != null;
            if (!DeviceOnline)
            {
                if (Serial != "" && LastAction != "offline")
                {
                    OnLog?.Invoke("设备离线");
                    LastAction = "offline";
                }
                return;
            }
            Serial = line!.Split('\t')[0];
            // 治愈半死隧道最多 10 秒一次（remove 有约 50ms 空窗，与手机重拨相撞会放大黑洞碰撞）；
            // 闸门由任何方向的 remove 推进（forward/reverse 任一治愈都刷新）。
            var healGate = (DateTime.UtcNow - _lastHealUtc).TotalSeconds >= 10;
            var healedAny = false;
            // PC→手机方向端口（如 54349 喇叭）：forward 建立 + 半死治愈（adbd 重复 add 不刷新，同 reverse 坑）。
            // 命令带 -s：多设备在线时无 -s 会报 "more than one device" 使隧道维护整体失效。
            foreach (var port in ForwardPorts)
            {
                if (healGate && ShouldHealForwardPort(port))
                {
                    Run("-s", Serial, "forward", "--remove", $"tcp:{port}");
                    healedAny = true;
                }
                Run("-s", Serial, "forward", $"tcp:{port}", $"tcp:{port}");
            }
            foreach (var port in _mergePorts)
            {
                if (healGate && ShouldHealPort(port))
                {
                    // 治愈半死隧道：仅在无活动流时安全（流中移除 reverse 会拆掉连接）
                    Run("-s", Serial, "reverse", "--remove", $"tcp:{port}");
                    healedAny = true;
                }
                Run("-s", Serial, "reverse", $"tcp:{port}", $"tcp:{port}");
            }
            // 只在确实发生过 remove 时推进闸门：判定回调是活回调，二次求值可能与循环内不一致
            if (healedAny) _lastHealUtc = DateTime.UtcNow;
            if (LastAction != "online")
            {
                OnLog?.Invoke($"设备在线 ({Serial})，隧道已重建");
                LastAction = "online";
            }
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"AdbLink: {ex.Message}");
        }
        finally
        {
            lock (_gate) { _busy = false; }
        }
    }

    string Capture(params string[] args)
    {
        var psi = new ProcessStartInfo(_adb)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        // 先异步启动读取再等退出：超时（adb 服务器卡死）后同步 ReadToEnd 会永久阻塞，
        // 把守护线程连同 _busy 一起挂死；超时则 Kill 整棵进程树
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(8000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
        }
        try { return stdout.Result; }
        catch { return ""; }
    }

    /// <summary>force-stop 手机端整合版（正常退出时顺带停 App）。</summary>
    public void StopPhoneApp()
    {
        if (!DeviceOnline) return;
        try { Run("-s", Serial, "shell", "am", "force-stop", PhonePackage); }
        catch (Exception ex) { OnLog?.Invoke($"停 App 失败: {ex.Message}"); }
    }

    /// <summary>仅亮屏（scrcpy 启动前用；不拉起任何 App）。</summary>
    public void WakeScreen()
    {
        if (!DeviceOnline) return;
        try { Run("-s", Serial, "shell", "input", "keyevent", "KEYCODE_WAKEUP"); }
        catch (Exception ex) { OnLog?.Invoke($"唤屏失败: {ex.Message}"); }
    }

    /// <summary>看门狗自愈：重启手机端 App（ColorOS 冻结 / 编码线程假死 / 断流）。</summary>
    public void RestartPhoneApp()
    {
        if (!DeviceOnline) return;
        try
        {
            OnLog?.Invoke("看门狗：重启手机端 App…");
            Run("-s", Serial, "shell", "am", "force-stop", PhonePackage);
            Thread.Sleep(500);
            Run("-s", Serial, "shell", "input", "keyevent", "KEYCODE_WAKEUP");
            Run("-s", Serial, "shell", "am", "start", "-n", $"{PhonePackage}/{PhoneActivity}");
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"看门狗失败: {ex.Message}");
        }
    }

    /// <summary>立即执行一次隧道维护（副屏/喇叭开启时不等 3s tick）。后台执行：
    /// Tick 串行多个 adb 子进程（各 8s 超时），同步调用会冻结 UI/控制读线程；
    /// 复用 _busy/_gate 重入保护，设备离线时静默跳过。</summary>
    public void RefreshNow()
    {
        if (!DeviceOnline) return;
        Task.Run(Tick);
    }

    public void Dispose() => _timer?.Dispose();
}
