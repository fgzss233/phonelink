using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using NAudio.CoreAudioApi;

namespace PhoneLink;

/// <summary>
/// VB-Cable 虚拟声卡首启引导：检测 / 拉起官方安装器（许可合规路线）。
/// 不整合、不解包——官方 VBCABLE_Setup_x64.exe 原封捆绑（VB-Cable EULA 允许 AS IS
/// 转分发，但禁止整合进他方安装流程），安装动作由用户在官方窗口亲自点击，
/// 本类只负责检测缺失、提权拉起 install-cable.ps1（拉起+等待+端点改名）并回传结果。
/// </summary>
public enum CableInstallResult
{
    /// <summary>设备已到场（安装成功）。</summary>
    Installed,
    /// <summary>流程走完但设备仍未到场（官方窗口被取消/关闭未装）。</summary>
    StillMissing,
    /// <summary>用户在 UAC 提权弹窗点了取消。</summary>
    CancelledUac,
    /// <summary>找不到辅助脚本（install-cable.ps1，随包在 tools\vbcable）。</summary>
    ScriptMissing,
}

public static class CableSetup
{
    /// <summary>采集端点名匹配：原始 "CABLE Output" 或改名后 "PhoneLink Mic"。
    /// DeviceState.All 把禁用端点也算在场——装没装是事实问题，禁不禁用由用户。</summary>
    public static bool IsInstalled()
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            bool capture = e.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.All)
                .Any(d => d.FriendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
                       || d.FriendlyName.Contains("PhoneLink Mic", StringComparison.OrdinalIgnoreCase));
            bool render = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.All)
                .Any(d => d.FriendlyName.Contains("CABLE In", StringComparison.OrdinalIgnoreCase));
            return capture && render;
        }
        catch (Exception ex)
        {
            // 端点枚举失败（COM/音频服务异常）按已装处理：不因检测故障反过来骚扰用户装驱动
            Log.Warn($"VB-Cable 检测失败（按已装处理）: {ex.Message}");
            return true;
        }
    }

    /// <summary>辅助脚本固化解析（与 ScrcpyLauncher.ResolveExePath 同款布局约定）：
    /// 打包布局 &lt;install&gt;\tools\vbcable\ 直接命中；开发布局（release\ 与 tools\ 平级）回退 ..\tools\。</summary>
    public static string ResolveScriptPath()
    {
        var fallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "tools", "vbcable", "install-cable.ps1"));
        foreach (var root in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "..") })
        {
            var p = Path.GetFullPath(Path.Combine(root, "tools", "vbcable", "install-cable.ps1"));
            if (File.Exists(p)) return p;
        }
        return fallback;
    }

    /// <summary>提权拉起辅助脚本（一次 UAC；脚本隐藏窗口，官方 Setup GUI 可见，用户亲自点装）。
    /// 后台等脚本退出后复查端点，经 done 回传（线程池线程）。done 在 UAC 即时取消时同步回调。</summary>
    public static void LaunchInstaller(Action<CableInstallResult> done)
    {
        var script = ResolveScriptPath();
        if (!File.Exists(script))
        {
            Log.Warn($"VB-Cable 引导：辅助脚本缺失 {script}");
            done(CableInstallResult.ScriptMissing);
            return;
        }
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (Win32Exception ex)
        {
            // 用户在 UAC 点取消（ERROR_CANCELLED）或其他启动失败
            Log.Info($"VB-Cable 引导：提权未启动 ({ex.NativeErrorCode})");
            done(CableInstallResult.CancelledUac);
            return;
        }
        if (p == null) { done(CableInstallResult.StillMissing); return; }
        Log.Info($"VB-Cable 引导：已拉起官方安装器（pid={p.Id}）");
        Task.Run(() =>
        {
            try { p.WaitForExit(); } catch { /* 句柄失效按已退出处理 */ }
            bool ok = IsInstalled();
            Log.Info($"VB-Cable 引导：脚本退出 exit={SafeExitCode(p)} 设备到场={ok}");
            done(ok ? CableInstallResult.Installed : CableInstallResult.StillMissing);
        });
    }

    static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }
}
