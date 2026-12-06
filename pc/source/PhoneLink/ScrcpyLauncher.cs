using System.Diagnostics;
using System.IO;

namespace PhoneLink;

/// <summary>
/// scrcpy 一键控制手机：拉起现成 scrcpy（PC 控手机需要 shell 特权注入触摸，
/// 自研进普通 APK 不可行）。进程生命周期 PhoneLink 托管：单实例防重复拉起、
/// PhoneLink 退出顺带关闭（App.OnExit 调 CloseIfRunning；USB 断开由 scrcpy 自行退出）。
/// ⚠️ adb 版本守卫：scrcpy 自带 adb 与 PhoneLink 的 adb 版本不一致时，scrcpy 启动会
/// 杀掉对方拉起的 5037 server（三条隧道全断）——版本不符时用 PhoneLink 的 adb 覆盖。
/// </summary>
public static class ScrcpyLauncher
{
    static Process? _process;
    static readonly object _launchLock = new();
    static volatile bool _launching;

    public static bool IsRunning => _process is { HasExited: false } || _launching;

    /// <summary>scrcpy.exe 固化解析（无设置项）：随应用安装目录自动关联，打包后零配置。
    /// 打包布局 &lt;install&gt;\tools\scrcpy\ 直接命中；开发布局（release\ 与 tools\ 平级）回退 ..\tools\。
    /// 每次启动新鲜解析，目录整体挪动不用改任何配置。</summary>
    public static string ResolveExePath()
    {
        var fallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy", "scrcpy.exe"));
        foreach (var root in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "..") })
        {
            var p = Path.GetFullPath(Path.Combine(root, "tools", "scrcpy", "scrcpy.exe"));
            if (File.Exists(p)) return p;
        }
        return fallback;
    }

    /// <summary>启动 scrcpy（已运行则只记日志）。serial 取当前在线手机。
    /// 整个启动流程在后台线程执行：adb 版本查询与唤屏各可阻塞数秒，不能卡 UI/控制读线程。</summary>
    public static void Launch(string serial, Action<string> log)
    {
        lock (_launchLock)
        {
            // _launching 与 _process 互补：检查点与 _process 赋值之间有数秒窗口，仅查 IsRunning 会双开
            if (IsRunning || _launching) { log("scrcpy 已在运行（单实例）"); return; }
            string exe = ResolveExePath();
            if (!File.Exists(exe))
            {
                log($"scrcpy 不存在: {exe}");
                App.Notify("控制手机失败", $"scrcpy 不存在：{exe}", warning: true);
                return;
            }
            _launching = true;
        }
        _ = Task.Run(() =>
        {
            try { StartCore(ResolveExePath(), serial, log); }
            finally { lock (_launchLock) _launching = false; }
        });
    }

    static void StartCore(string exe, string serial, Action<string> log)
    {
        EnsureAdbVersionMatch(exe, log);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,   // 提前退出时抓真实报错
        };
        // --turn-screen-on 已在 scrcpy 3.0 移除（未知参数=秒退 code=1），唤屏由 WakeScreen() 承担；
        // --stay-awake 为 best-effort（部分 ROM 拒绝写设置，非致命）；
        // --no-audio 避免 scrcpy 自带音频转发与 PhoneLink 麦/喇叭链路重复放音（Android 10 本就自动禁）。
        foreach (var a in new[] { "-s", serial, "--video-codec=h264", "--stay-awake", "--max-fps=60", "--no-audio" })
            psi.ArgumentList.Add(a);
        App.Core?.Adb.WakeScreen();   // 亮屏后再镜像
        try
        {
            var proc = Process.Start(psi);
            if (proc == null) { log("scrcpy 启动失败：Process.Start 返回 null"); return; }
            _process = proc;
            log($"scrcpy 已启动（{serial}）");
            WatchEarlyExit(proc, log);
        }
        catch (Exception ex) { log($"scrcpy 启动失败: {ex.Message}"); }
    }

    /// <summary>退出时关闭 scrcpy（生命周期托管）。Kill 失败保留引用并告警：
    /// 吞掉异常后置 null 会让单实例判定失真、下次 Launch 再拉一个孤儿进程。</summary>
    public static void CloseIfRunning(Action<string>? log = null)
    {
        Process? proc;
        lock (_launchLock) proc = _process;
        if (proc is not { HasExited: false }) { lock (_launchLock) _process = null; return; }
        try
        {
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(3000);
            log?.Invoke("scrcpy 已关闭（程序退出）");
        }
        catch (Exception ex) { log?.Invoke($"scrcpy 关闭失败: {ex.Message}"); return; }
        proc.Dispose();
        lock (_launchLock) if (ReferenceEquals(_process, proc)) _process = null;
    }

    /// <summary>版本守卫：两份 adb 版本不一致时，用 PhoneLink 的 adb 覆盖 scrcpy 目录自带那份
    /// （scrcpy 对 adb 无版本敏感依赖；不一致共存会互杀 5037 server，三条隧道全断）。</summary>
    static void EnsureAdbVersionMatch(string scrcpyExe, Action<string> log)
    {
        try
        {
            var scrcpyDir = Path.GetDirectoryName(scrcpyExe);
            if (string.IsNullOrEmpty(scrcpyDir)) return;
            var scrcpyAdb = Path.Combine(scrcpyDir, "adb.exe");
            var phoneAdb = AdbLink.ResolveExePath();
            if (!File.Exists(phoneAdb)) return;
            if (!File.Exists(scrcpyAdb))
            {
                File.Copy(phoneAdb, scrcpyAdb);
                log("scrcpy 目录无 adb，已复制 PhoneLink adb");
                return;
            }
            var v1 = QueryAdbVersion(phoneAdb);
            var v2 = QueryAdbVersion(scrcpyAdb);
            if (v1.Length > 0 && v2.Length > 0 && v1 != v2)
            {
                File.Copy(phoneAdb, scrcpyAdb, overwrite: true);
                log($"adb 版本不一致（PhoneLink {v1} / scrcpy {v2}），已统一为 PhoneLink 版本");
            }
        }
        catch (Exception ex) { log($"adb 版本守卫失败（继续启动）: {ex.Message}"); }
    }

    static string QueryAdbVersion(string adbPath)
    {
        try
        {
            var psi = new ProcessStartInfo { FileName = adbPath, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("version");
            using var p = Process.Start(psi)!;
            // 先异步启动读取再等退出：adb 半死时同步 ReadLine 会无限阻塞调用线程（UI 路径）
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }
            try { return stdout.Result.Split('\n').FirstOrDefault()?.TrimEnd('\r') ?? ""; }
            catch { return ""; }   // 首行含 "Android Debug Bridge version x.y.z"
        }
        catch { return ""; }
    }

    /// <summary>8s 内退出=启动失败——带退出码 + stderr 首行真实报错留痕并通知。</summary>
    static void WatchEarlyExit(Process? proc, Action<string> log)
    {
        if (proc == null) return;
        _ = Task.Run(() =>
        {
            try
            {
                var errTask = proc.StandardError.ReadToEndAsync();   // 持续抽干防 stderr 缓冲填满
                if (proc.WaitForExit(8000))
                {
                    if (proc.ExitCode == 0) { log("scrcpy 已退出"); }
                    else
                    {
                        var detail = "";
                        try { detail = errTask.GetAwaiter().GetResult().Trim(); } catch { }
                        var first = detail.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
                        var msg = $"scrcpy 提前退出（code={proc.ExitCode}）{(first.Length > 0 ? $": {first}" : "：无 stderr 输出")}";
                        log(msg);
                        App.Notify("控制手机失败", msg, warning: true);
                    }
                    proc.Dispose();
                    lock (_launchLock) if (ReferenceEquals(_process, proc)) _process = null;
                }
            }
            catch { }
        });
    }
}
