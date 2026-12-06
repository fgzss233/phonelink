using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace PhoneLink;

public partial class App : System.Windows.Application
{
    static Mutex? _mutex;
    static TrayIcon? _tray;
    static MainWindow? _mainWindow;
    static LinkCore? _core;
    bool _trayApplied;

    public static AppConfig Config { get; private set; } = new();
    public static LinkCore Core => _core!;
    public static HotkeyManager Hotkeys { get; } = new();
    /// <summary>托盘图标（气泡/状态灯访问入口）。</summary>
    public static TrayIcon Tray => _tray!;
    /// <summary>主窗口 Closing 据此区分"缩到托盘"与"真退出"。</summary>
    public static bool Exiting { get; private set; }

    // WER 崩溃自启（注册后进程崩溃时由 Windows 拉起，注册 60s 后生效）
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool RegisterApplicationRestart(string? commandLineArgs, int flags);

    // 托盘隐藏时修剪工作集（观感件：任务管理器可降 200-400MB）
    [DllImport("kernel32.dll")]
    static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    public static void TrimWorkingSet()
    {
        try { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 解码线程对 GC 停顿敏感（停顿>1s 会触发滤镜绿屏图案）
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        // 后台线程异常也留痕（否则进程静默死亡）
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
            Log.Error($"致命异常: {ev.ExceptionObject}");
        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Error($"UI异常: {ev.Exception.Message}");
            ev.Handled = true;
        };
        System.Windows.Forms.Application.ThreadException += (_, ev) =>
            Log.Error($"线程异常: {ev.Exception.Message}");
        System.Windows.Forms.Application.SetUnhandledExceptionMode(
            System.Windows.Forms.UnhandledExceptionMode.CatchException);

        _mutex = new Mutex(true, @"Local\PhoneLink.SingleInstance", out var first);
        if (!first)
        {
            System.Windows.MessageBox.Show("PhoneLink 已在运行（见系统托盘）", "PhoneLink");
            Shutdown();
            return;
        }

        // 关机/注销放行：Closing 的"缩到托盘"拦截不得阻止系统会话结束
        SessionEnding += (_, _) => Exiting = true;

        Log.Info("PhoneLink 启动 (WPF)");
        Config = AppConfig.Load();
        // --minimized 仅作为手动配置自启时的托盘启动参数；双击/快捷方式启动不带参数 → 显示主界面
        bool startMinimized = Config.StartMinimized
            || e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        // 外观主题：窗口创建前先把主题画刷替换到位（dark/light/system）
        ThemeManager.Apply(ThemeManager.Resolve(Config.Theme));
        // 跟随系统实时联动：Windows 明暗切换即刷（事件可能在后台线程，封送 UI 线程；
        // 仅 Theme=system 时生效，解析结果与当前不同才重刷，防无关偏好变更空转）
        SystemEvents.UserPreferenceChanged += (_, _) =>
        {
            if (Config.Theme != "system") return;
            var t = ThemeManager.Resolve("system");
            if (t != ThemeManager.Current)
                Dispatcher.BeginInvoke(() => ThemeManager.Apply(t));
        };
        _core = new LinkCore(Config);
        _core.Start();

        // 崩溃自启注册（注册 60s 后的崩溃才会被 Windows 拉起）
        try { RegisterApplicationRestart("/restart", 0); } catch { }

        // 托盘构造纳入保护：失败时给出明确提示并退出（否则留"无窗口无托盘"僵尸进程）
        try
        {
            _tray = new TrayIcon(
                open: ShowMain,
                reconnect: () => { Log.Info("手动重连"); _core.ManualReconnect(); },
                exit: Shutdown,
                controlPhone: () =>
                {
                    if (!_core.Adb.DeviceOnline) { Log.Warn("控制手机：手机未连接"); return; }
                    ScrcpyLauncher.Launch(_core.Adb.Serial, m => Log.Info(m));
                });
        }
        catch (Exception trayEx)
        {
            Log.Error($"托盘初始化失败: {trayEx}");
            System.Windows.MessageBox.Show($"托盘初始化失败，程序即将退出：{trayEx.Message}", "PhoneLink");
            Shutdown();
            return;
        }

        _trayApplied = true;

        try
        {
            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            if (startMinimized)
            {
                // 启动即入托盘。Show+Hide 让 Loaded/SourceInitialized 正常触发
                // （热键依赖），随后隐藏——代价是任务栏闪现一帧
                _mainWindow.WindowState = WindowState.Minimized;
                _mainWindow.Show();
                _mainWindow.Hide();
                TrimWorkingSet();
            }
            else
            {
                _mainWindow.Show();
            }
        }
        catch (Exception ex)
        {
            // 窗口创建失败若被全局 handler 吞掉会留下"无窗口僵尸托盘态"（进程常驻却打不开主界面）
            Log.Error($"主窗口创建失败: {ex}");
            System.Windows.MessageBox.Show($"主窗口创建失败，程序即将退出：{ex.Message}", "PhoneLink");
            Shutdown();
        }
    }

    public static void ShowMain()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        // 托盘启动时被跳过的 VB-Cable 缺失检测，在用户打开主界面时补做
        _mainWindow.PromptCableSetupIfMissing();
    }

    /// <summary>按当前配置注册全部全局热键（窗口句柄就绪后调用）。
    /// 必须先 Hook：不挂 WndProc 的话热键注册成功也无人接收 WM_HOTKEY。</summary>
    public static void ApplyHotkeys()
    {
        if (_mainWindow == null || _core == null) return;
        Hotkeys.Hook(_mainWindow);
        var hwnd = new System.Windows.Interop.WindowInteropHelper(_mainWindow).Handle;
        Hotkeys.ReRegisterAll(hwnd,
        [
            (Config.HotkeyScreenshot, "截图", () => ((MainWindow)_mainWindow).Screenshot()),
            (Config.HotkeyToggleWindow, "显示窗口", ShowMain),
            (Config.HotkeyRestartApp, "重启手机App", () => _core.ManualReconnect()),
        ]);
    }

    public static void SetTrayStatus(string text) => _tray?.SetStatus(text);

    /// <summary>窗口内通知条。窗口隐藏时在 MainWindow 排队、显示时补发；
    /// 线程安全（内部 Dispatcher 封送）。warning=true 琥珀描边。</summary>
    public static void Notify(string title, string message, bool warning = false) =>
        _mainWindow?.PushNotify(title, message, warning);

    protected override void OnExit(ExitEventArgs e)
    {
        Exiting = true;
        Hotkeys.Dispose();
        if (_trayApplied) _tray?.Dispose();
        // 退出托管 scrcpy（单实例/孤儿进程防线）
        try { ScrcpyLauncher.CloseIfRunning(m => Log.Info(m)); } catch { }
        // 正常退出顺带停手机 App（崩溃路径管不到）
        try { _core?.Adb.StopPhoneApp(); } catch { }
        _core?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
