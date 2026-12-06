using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.CoreAudioApi;

namespace PhoneLink;

/// <summary>
/// 前台主窗口：56px 图标侧栏（仪表盘/设置/日志）；
/// 主页=视频舞台（flex 1.6）+右栏 332px 控制卡（2 列 5 行 9 卡：开关×6+动作×3）；
/// 设置页=单列全分区滚动行卡表单（连接/音频/相机/应用/关于五分区）。
/// 关闭=缩到托盘；状态经 0.5s 轮询快照。
/// 视觉令牌在 UI/Theme.xaml；此处仅保留状态语义色。
/// </summary>
public partial class MainWindow : Window
{
    readonly AppConfig _cfg;
    readonly DispatcherTimer _statusTimer;
    WriteableBitmap? _previewBmp;      // 预览帧画布（WritePixels 零分配贴图，媒体帧率）
    int _previewFailStreak;            // 预览渲染连续失败计数（洪泛保护）
    volatile bool _previewSuspended;   // 渲染失败熔断：本会话暂停贴帧（相机关时复位，下次会话重试）
    string? _lastPreviewWarnMsg;
    DateTime _lastPreviewWarnUtc = DateTime.MinValue;
    DateTime _lastBatteryWarnUtc = DateTime.MinValue;   // 告警 10s 限流
    DateTime _lastThermalWarnUtc = DateTime.MinValue;
    int _page;   // 当前主页导航页（主题切换后重刷 chrome 前景用）
    Action? _themeAppliedHandler;   // 主题切换 chrome 重刷（命名委托：Closed 对称退订）

    // 语义色单一真相在 Theme.xaml：属性化按 key 每次取当前实例（主题切换=替换字典条目）
    static SolidColorBrush DimBrush => Res("Ink2Brush");
    static SolidColorBrush Ink3Dim => Res("Ink3Brush");
    static SolidColorBrush AccentBrush => Res("AccentBrush");
    // 视频面/日志面恒定色：压在暗底画面/控制台上，亮色主题下不翻转
    static SolidColorBrush VpInk => Res("VpInkBrush");
    static SolidColorBrush VpInk2 => Res("VpInk2Brush");
    static SolidColorBrush VpOk => Res("VpOkBrush");
    static SolidColorBrush VpWarn => Res("VpWarnBrush");
    static SolidColorBrush VpErr => Res("VpErrBrush");
    static SolidColorBrush VpOkBg => Res("VpOkBgBrush");
    static SolidColorBrush VpWarnBg => Res("VpWarnBgBrush");
    static SolidColorBrush VpErrBg => Res("VpErrBgBrush");

    static SolidColorBrush Res(string key) => (SolidColorBrush)App.Current.FindResource(key);

    public MainWindow()
    {
        InitializeComponent();
        _cfg = App.Config;

        LoadSettings();

        // —— 侧栏导航 ——
        NavDash.Click += (_, _) => ShowPage(0);
        NavSet.Click += (_, _) => ShowPage(1);
        NavLog.Click += (_, _) => ShowPage(2);
        // 窗口从隐藏转可见时补发排队通知
        IsVisibleChanged += (_, _) => { if (IsVisible) FlushNotifyQueue(); };
        // —— 标题栏窗口钮 ——
        BtnMinimize.Click += (_, _) => WindowState = WindowState.Minimized;
        BtnMaximize.Click += (_, _) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        BtnClose.Click += (_, _) => ShowCloseDecision();   // 询问最小化/退出（记住选择后静默执行）
        // —— 日志页 ——
        BtnSaveLog.Click += (_, _) => SaveLog();
        BtnClearLog.Click += (_, _) =>
        {
            lock (_logGate) _logRing.Clear();
            LogBox.Document.Blocks.Clear();
        };

        // —— 设置页·关于：版本取程序集（csproj Version 单一来源）；主页链接走系统默认浏览器 ——
        AboutVersion.Text = "v" + (typeof(App).Assembly.GetName().Version?.ToString(2) ?? "1.0");
        AboutRepoLink.RequestNavigate += (_, e) =>
        {
            try { Process.Start(new ProcessStartInfo(e.Uri.ToString()) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warn($"打开项目主页失败：{ex.Message}"); }
            e.Handled = true;
        };
        // 特别鸣谢链接：统一走系统默认浏览器
        void OpenThanksLink(object _, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(e.Uri.ToString()) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warn($"打开鸣谢链接失败：{ex.Message}"); }
            e.Handled = true;
        }
        foreach (var link in new[] { AboutThanksOwlmic, AboutThanksIpCam, AboutThanksScrcpy,
                                     AboutThanksUnityCapture, AboutThanksVdd, AboutThanksNefcon,
                                     AboutThanksVbcable })
            link.RequestNavigate += OpenThanksLink;

        // —— 快捷操作 ——
        BtnReconnect.Click += (_, _) => App.Core.ManualReconnect();
        BtnRefreshAdb.Click += (_, _) => RefreshDeviceList();
        // 换镜头动作卡：点按循环镜头（前置/后置）
        BtnLensCard.Click += (_, _) => App.Core.CycleLens();
        // 旋转动作卡：点按=+90；长按=将当前角度设为默认角度（PC 通知 + 手机 toast）
        BtnRotateCard.Click += (_, _) =>
        {
            if (_rotateLongPressFired) { _rotateLongPressFired = false; return; }
            App.Core.SetDesiredRotate(App.Config.RotateDegrees + 90);
        };
        WireRotateLongPress();

        // —— 手机控制卡：期望状态切换（LinkCore 持久化并经控制通道下发） ——
        CamToggle.Click += (_, _) =>
        {
            // 互斥通知：开摄像头联动关桌面共享（联动在 LinkCore，此处只提示用户）
            if (CamToggle.IsChecked == true && App.Core.DesktopVcamOn)
                App.Notify("桌面共享已关闭", "摄像头与桌面共享互斥，已自动切换为手机相机画面");
            App.Core.SetDesiredCamera(CamToggle.IsChecked == true);
        };
        MicToggle.Click += (_, _) =>
        {
            // VB-Cable 缺失守卫：无落地设备开麦克风=手机声从 PC 音箱外放，拦截并转引导
            if (MicToggle.IsChecked == true && !CableSetup.IsInstalled())
            {
                _syncingUi = true;
                MicToggle.IsChecked = false;
                _syncingUi = false;
                CableSetupDialog.Show(this, onInstalled: () => App.Core.SetDesiredMic(true));
                return;
            }
            App.Core.SetDesiredMic(MicToggle.IsChecked == true);
        };
        TorchToggle.Click += (_, _) => App.Core.SetDesiredTorch(TorchToggle.IsChecked == true);
        // scrcpy 一键控制手机（DeviceOnline 由 Launcher 内部再守卫）
        BtnControlPhoneCard.Click += (_, _) =>
            ScrcpyLauncher.Launch(App.Core.Adb.Serial, m => Log.Info(m));
        // 喇叭外放开关（本地开关永不随控制通道禁用；期望驱动通道生命周期）
        // 麦/喇共存合法：同开时回声由手机端治理栈兜底
        SpeakerToggle.Click += (_, _) =>
            App.Core.SetDesiredSpeaker(SpeakerToggle.IsChecked == true);
        // 主页预览恒开：预览随窗口可见性自动启停
        // 设置全即时化：控件变更直接应用+持久化（无保存按钮）
        AudioPortBox.LostFocus += (_, _) => ApplySettings();
        VideoPortBox.LostFocus += (_, _) => ApplySettings();
        ControlPortBox.LostFocus += (_, _) => ApplySettings();

        // 相机参数滑条（拖拽结束/失焦提交；面板未启用时 SendCameraParam 静默忽略）
        WireCamParam(ZoomSlider, ZoomVal, "0.#", "zoom");
        WireCamParam(ExposureSlider, ExposureVal, "0", "exposure");
        WireCamParam(FocusSlider, FocusVal, "0", "focus_distance");
        // 分辨率下拉：对齐手机端 camera_resolution 值域（high=720p/medium=960x720/low=800x600）
        ResolutionCombo.Items.Add("high");
        ResolutionCombo.Items.Add("medium");
        ResolutionCombo.Items.Add("low");
        ResolutionCombo.SelectedIndex = 0;   // XAML 里 SelectedIndex 先于选项赋值是空操作，须在此设
        ResolutionCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncingUi && ResolutionCombo.SelectedItem is string r) App.Core.SendCameraParam("resolution", r);
        };
        // 帧率唯一入口=相机参数·限帧（FpsCombo，手机端采集 fps）
        FpsCombo.Items.Add("30");
        FpsCombo.Items.Add("20");
        FpsCombo.Items.Add("15");
        FpsCombo.SelectedIndex = 0;
        FpsCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncingUi && FpsCombo.SelectedItem is string f) App.Core.SendCameraParam("fps", f);
        };
        // params.get 快照回包 → 滑条/下拉初值回填
        App.Core.ParamsReceived += OnParamsReceived;
        // 副屏模式：主页会话开关钮（期望状态持久化，重连自动恢复；目标显示器=自动解析虚拟屏）
        BtnScreenCard.Click += (_, _) =>
        {
            if (BtnScreenCard.IsChecked == true)
            {
                // 存在虚拟显示器时校正其分辨率——手机成为真正的 2 号扩展屏（config -1=自动新鲜解析）
                var vidx = ScreenChannel.FindVirtualDisplayIndex();
                if (vidx >= 0) ScreenChannel.EnsureVirtualResolution(vidx, 1920, 1080);
            }
            App.Core.SetDesiredScreen(BtnScreenCard.IsChecked == true);
        };
        // 桌面共享：开启前弹确认（对外可见内容变更须显式确认）；关闭直接生效。
        // 会话级开关（内核内存态，不持久化、启动恒关），0.5s 轮询按 DesktopVcamOn 回同步卡片
        BtnDesktopCard.Click += (_, _) =>
        {
            if (BtnDesktopCard.IsChecked == true)
            {
                // BigSwitch 点击已先行置亮：先回弹，确认弹窗允许后才真的开
                _syncingUi = true;
                BtnDesktopCard.IsChecked = false;
                _syncingUi = false;
                ShowDesktopShareConfirm();
            }
            else App.Core.SetDesktopVcam(false);
        };
        // 关闭按钮行为（0 询问 / 1 最小化 / 2 退出；弹窗"记住"也会写此值）。
        // 选项须先于 LoadSettings 回填：空 Selector 上设 SelectedIndex 是空操作
        CloseActionCombo.Items.Add("每次询问");
        CloseActionCombo.Items.Add("最小化到托盘");
        CloseActionCombo.Items.Add("直接退出");
        CloseActionCombo.SelectedIndex = Math.Clamp(_cfg.CloseAction, 0, 2);
        CloseActionCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi || CloseActionCombo.SelectedIndex < 0) return;
            _cfg.CloseAction = CloseActionCombo.SelectedIndex;
            _cfg.Save();
        };
        // 外观主题：跟随系统/暗色/明色（亮=纸灰）；选择即生效并持久化
        ThemeCombo.Items.Add("跟随系统");
        ThemeCombo.Items.Add("暗色");
        ThemeCombo.Items.Add("明色");
        ThemeCombo.SelectedIndex = _cfg.Theme switch { "dark" => 1, "light" => 2, _ => 0 };
        ThemeCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi || ThemeCombo.SelectedIndex < 0) return;
            _cfg.Theme = ThemeCombo.SelectedIndex switch { 1 => "dark", 2 => "light", _ => "system" };
            _cfg.Save();
            ThemeManager.Apply(ThemeManager.Resolve(_cfg.Theme));
        };
        // 相机参数重置（变焦 1.0 / 曝光 0 / 对焦自动；显式下发，滑条值同步）
        BtnCamReset.Click += (_, _) =>
        {
            ZoomSlider.Value = 1;
            ExposureSlider.Value = 0;
            FocusSlider.Value = 0;
            App.Core.SendCameraParam("zoom", 1.0);
            App.Core.SendCameraParam("exposure", 0);
            App.Core.SendCameraParam("focus_distance", 0);
        };
        // 设备下拉选择即时持久化（刷新回填不弹回）
        DeviceCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _cfg.PreferredSerial = (DeviceCombo.SelectedItem as DeviceOption)?.Serial ?? "";
            _cfg.Save();
            App.Core.ApplyConfig(_cfg);
        };
        // 喇叭输出设备（0=自动优先级链 CABLE-B→Steam→默认输出；CABLE 系已从列表剔除防回环）。
        // 即时落盘+ApplyConfig：内核对活动中会话先停后启重建采集链；实际生效设备看日志页
        SpeakerDeviceCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi || SpeakerDeviceCombo.SelectedIndex < 0) return;
            _cfg.SpeakerDeviceName = SpeakerDeviceCombo.SelectedIndex == 0 ? "" : (string)SpeakerDeviceCombo.SelectedItem;
            _cfg.Save();
            App.Core.ApplyConfig(_cfg);
        };

        App.Core.LensesChanged += OnLensesChanged;
        // hello 可能早于本订阅到达（_core.Start() 在窗口构造之前）：拉取内核已缓存的镜头列表刷新换镜头卡
        RefreshLensCard();

        Log.OnEntry += OnLogEntry;
        // 主题切换后重刷代码赋色的 chrome（导航钮前景/设置导航钮；其余 chrome 走 DynamicResource 自愈）
        _themeAppliedHandler = () => Dispatcher.BeginInvoke(RefreshThemeChrome);
        ThemeManager.ThemeApplied += _themeAppliedHandler;

        FilterInfo.Checked += (_, _) => RebuildLogView();
        FilterInfo.Unchecked += (_, _) => RebuildLogView();
        FilterWarn.Checked += (_, _) => RebuildLogView();
        FilterWarn.Unchecked += (_, _) => RebuildLogView();
        FilterErr.Checked += (_, _) => RebuildLogView();
        FilterErr.Unchecked += (_, _) => RebuildLogView();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _statusTimer.Tick += (_, _) => UpdateStatus();
        _statusTimer.Start();

        // 预览：解码线程按媒体帧率（~21fps）推送 BGRA 帧，UI 线程 WritePixels 贴图
        if (App.Core.Client.Decoder is { } decAtCtor) decAtCtor.PreviewFrame += OnPreviewFrame;
        // 桌面共享预览：共享开启期间桌面帧接管预览画布（相机帧被 CameraEffectiveOn 守卫拒绘）
        App.Core.DesktopVcam.PreviewFrame += OnDesktopPreviewFrame;

        // 引导检测走空闲优先级：托盘启动路径 Show+Hide 后 IsVisible 已回 false，不弹窗打扰
        Loaded += (_, _) =>
        {
            App.ApplyHotkeys();
            ShowPage(0);
            Dispatcher.BeginInvoke(PromptCableSetupIfMissing,
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };
        Closing += (_, e) =>
        {
            if (App.Exiting) return;
            e.Cancel = true;   // 关闭=缩到托盘，服务常驻
            Hide();
            App.TrimWorkingSet();   // 隐藏时修剪工作集
        };
        Closed += (_, _) =>
        {
            _statusTimer.Stop();
            _notifySweeper?.Stop();
            Log.OnEntry -= OnLogEntry;
            App.Core.LensesChanged -= OnLensesChanged;
            App.Core.ParamsReceived -= OnParamsReceived;
            if (_themeAppliedHandler != null) ThemeManager.ThemeApplied -= _themeAppliedHandler;
            if (App.Core.Client.Decoder is { } decAtClose) decAtClose.PreviewFrame -= OnPreviewFrame;
            App.Core.DesktopVcam.PreviewFrame -= OnDesktopPreviewFrame;
        };
        StateChanged += (_, _) =>
        {
            UpdateMaximizeGlyph();
            // 最小化恢复不触发 IsVisibleChanged：此处补发排队通知
            if (IsVisible && WindowState != WindowState.Minimized) FlushNotifyQueue();
        };
        UpdateMaximizeGlyph();
    }

    // ---------- 页面导航 ----------

    void ShowPage(int page)
    {
        _page = page;
        PageDash.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageSet.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        NavDash.Foreground = page == 0 ? AccentBrush : Ink3Dim;
        NavSet.Foreground = page == 1 ? AccentBrush : Ink3Dim;
        NavLog.Foreground = page == 2 ? AccentBrush : Ink3Dim;
        if (page == 1)
        {
            RefreshDeviceList();      // 进设置页即刷新 adb 设备
            RefreshSpeakerDevices();  // 播放端点热插拔同理
        }
    }

    /// <summary>主题切换后重刷 chrome（其余 chrome 由 DynamicResource 自愈）。</summary>
    void RefreshThemeChrome()
    {
        ShowPage(_page);
    }

    // ---------- 状态轮询（0.5s；UI 永不进数据路径） ----------

    void UpdateStatus()
    {
        var s = App.Core.Snapshot();
        // 最小化到任务栏时也停预览副本（IsVisible 在 Minimized 时仍为 true）；主页预览恒开
        if (App.Core.Client.Decoder is { } dec)
            dec.PreviewEnabled = IsVisible && WindowState != WindowState.Minimized;
        // 桌面共享预览联动（共享开启才有帧源；窗口隐藏时不做 BGRA 副本）
        bool dskOn = App.Core.DesktopVcamOn;
        App.Core.DesktopVcam.PreviewEnabled =
            dskOn && IsVisible && WindowState != WindowState.Minimized;

        // 状态聚合：舞台左上 pill 为唯一状态表达
        bool video = s.VideoConnected, audio = s.AudioConnected, control = s.ControlConnected, vcam = s.CameraAvailable;
        int n = (video ? 1 : 0) + (audio ? 1 : 0) + (control ? 1 : 0) + (vcam ? 1 : 0);   // 托盘灯/侧灯：接入服务计数
        // VideoFrames 仅在重连握手时清零：断开期间保留上会话计数 = "曾有流"；
        // 断流判定用视频到达时间（解码线程驱动，与预览开关/窗口可见性无关）
        bool hadVideo = App.Core.Client.VideoFrames > 0 || video;
        bool vStale = hadVideo && App.Core.Client.VideoDataUtc != DateTime.MinValue &&
                      (DateTime.UtcNow - App.Core.Client.VideoDataUtc).TotalSeconds > 1.2;
        // 摄像头生效值=关 且桌面共享未开 → 清空画布黑屏；共享开启时画布归桌面帧（RenderDesktopPreviewFrame 接管）
        if (!s.CameraOn && !dskOn)
        {
            _previewSuspended = false;   // 新会话重试渲染（渲染失败熔断复位）
            if (PreviewImage.Source != null) PreviewImage.Source = null;
        }
        string pillText; SolidColorBrush pillDot, pillBg;
        // 视频 pill 用 Vp* 恒定色（压暗底，不随主题翻转）
        // 桌面共享是纯 PC 本地功能、不依赖手机，其状态排在手机连接态之前
        bool dskCap = dskOn && App.Core.DesktopVcam.Capturing;
        if (dskCap) { pillText = "桌面共享中 · 传输区域框内画面"; pillDot = VpOk; pillBg = VpOkBg; }
        else if (dskOn) { pillText = "桌面共享等待中 · 主显示器暂不可抓取"; pillDot = VpWarn; pillBg = VpWarnBg; }
        else if (!s.DeviceOnline) { pillText = "手机未连接 · 检查 USB"; pillDot = VpErr; pillBg = VpErrBg; }
        else if (!s.CameraOn) { pillText = video ? "摄像头已关闭 · 虚拟摄像头输出黑屏" : "摄像头已关闭 · 未推流"; pillDot = VpWarn; pillBg = VpWarnBg; }
        else if (video && vStale) { pillText = "信号中断 · 画面已冻结"; pillDot = VpErr; pillBg = VpErrBg; }
        else if (!video && hadVideo) { pillText = "信号中断 · 画面已冻结"; pillDot = VpErr; pillBg = VpErrBg; }
        else if (!video) { pillText = "等待视频流…"; pillDot = VpWarn; pillBg = VpWarnBg; }
        else if (n == 4) { pillText = $"推流中 · {s.VideoFps:F0} fps"; pillDot = VpOk; pillBg = VpOkBg; }
        else { pillText = $"推流中 · {s.VideoFps:F0} fps · 通道不全"; pillDot = VpWarn; pillBg = VpWarnBg; }
        if (StagePillText.Text != pillText) StagePillText.Text = pillText;
        SetFill(StageDot, pillDot);
        SetBackground(StagePill, pillBg);
        // 托盘 tooltip 跟随（与窗口可见性无关）；三色灯语义不变
        if (dskOn) App.SetTrayStatus(dskCap ? "桌面共享中" : "桌面共享等待中");
        else App.SetTrayStatus(!s.DeviceOnline ? "手机未连接"
            : !video ? "视频未推流"
            : $"推流中 {s.VideoFps:F0}fps");
        if (dskCap) App.Tray.SetLamp("ok", 95, 195, 156);
        else if (dskOn) App.Tray.SetLamp("warn", 229, 169, 59);   // 共享开着但没抓到画面
        else if (!s.DeviceOnline) App.Tray.SetLamp("off", 229, 86, 111);
        else if (n == 4) App.Tray.SetLamp("ok", 95, 195, 156);
        else App.Tray.SetLamp("warn", 229, 169, 59);   // 琥珀=Theme WarningBrush #E5A93B

        // 电量/温度 chips（缺失=—）
        SetText(ChipBatteryText, s.Battery is { } bat ? $"电量 {bat}%" : "电量 —");
        ChipBatteryText.Foreground = s.Battery is { } b2 && b2 < 20 ? VpErr : VpInk2;
        // 温度 chip：电池温度 °C 优先（手机端上报真值）；无温度时热状态枚举兜底
        // （NONE=未过热的正常态，按缺失处理显示"—"）；都缺失="温度 —"
        SetText(ChipThermalText,
            s.TempC > 0 ? $"温度 {s.TempC}°C"
            : !string.IsNullOrEmpty(s.Thermal) && s.Thermal != "NONE" ? s.Thermal
            : "温度 —");

        // 电量/过热告警（10s 限流；走窗口内通知条）
        if (s.Battery is { } b3 && b3 < 20 && (DateTime.UtcNow - _lastBatteryWarnUtc).TotalSeconds > 10)
        {
            _lastBatteryWarnUtc = DateTime.UtcNow;
            App.Notify("手机电量低", $"手机电量 {b3}%，请及时充电", warning: true);
        }
        if (s.Thermal.Length > 0 && (s.Thermal.Contains("SEVERE") || s.Thermal.Contains("CRITICAL")) &&
            (DateTime.UtcNow - _lastThermalWarnUtc).TotalSeconds > 10)
        {
            _lastThermalWarnUtc = DateTime.UtcNow;
            App.Notify("手机过热", $"手机热状态：{s.Thermal}", warning: true);
        }


        // 控制卡（生效状态轮询；期望值由大卡点击即时下发并持久化）
        // 接入态文案用用户语言（"手机已接入"）
        SetText(ControlStatus, control ? "手机已接入" : "等待手机端");
        // 按卡控制禁用态：本地开关喇叭永不进禁用区
        CamToggle.IsEnabled = control;
        MicToggle.IsEnabled = control;
        SpeakerToggle.IsEnabled = true;
        _syncingUi = true;
        if (CamToggle.IsChecked != s.CameraOn) CamToggle.IsChecked = s.CameraOn;
        if (MicToggle.IsChecked != s.MicOn) MicToggle.IsChecked = s.MicOn;
        if (TorchToggle.IsChecked != s.TorchOn) TorchToggle.IsChecked = s.TorchOn;
        _syncingUi = false;
        SetText(CamCardState, s.CameraOn ? "开" : "关");
        SetText(MicCardState, s.MicOn ? "开" : "关");
        SetText(TorchCardState, s.TorchOn ? "亮" : "灭");
        // 前置镜头无闪光单元——闪光灯卡置灰（手机端 torch.set 亦拒绝）；控制通道在线才保留朝向置灰
        TorchToggle.IsEnabled = control && !App.Core.LensStateLabel().Contains("前");
        // 喇叭卡片亮态回同步：PC/手机任一侧改了 Desired 后卡片必须跟上（否则 UI 开关态与底层
        // 反向、下次点击语义反转——点一次被吞）
        if (SpeakerToggle.IsChecked != App.Core.Speaker.Desired)
        {
            _syncingUi = true;
            SpeakerToggle.IsChecked = App.Core.Speaker.Desired;
            _syncingUi = false;
        }
        // 喇叭三态：关闭 / 已接入 / 等待连接
        SetText(SpeakerCardState, !App.Core.Speaker.Desired ? "关闭"
            : App.Core.Speaker.Connected ? "已接入" : "等待连接");

        // 换镜头/旋转动作卡：镜头朝向状态字；旋转卡无常驻态（按压亮态由样式承载，度数不上卡）
        SetText(LensCardState, App.Core.LensStateLabel());
        // 副屏模式：期望驱动 → 卡片亮态+状态字
        if (App.Core.Screen.Desired)
        {
            var m = App.Core.Screen.ModeText;   // 扩展中/镜像中（Windows 复制设置）
            SetText(ScreenCardState, m == "镜像" ? "镜像中" : m == "扩展" ? "扩展中" : "开启");
        }
        else SetText(ScreenCardState, "关闭");
        if (BtnScreenCard.IsChecked != _cfg.ScreenOn)
        {
            _syncingUi = true;
            BtnScreenCard.IsChecked = _cfg.ScreenOn;
            _syncingUi = false;
        }

        // 桌面共享：会话级开关 → 卡片亮态+状态字（与副屏卡同一回同步模式）；抓不到画面时如实提示
        SetText(DesktopCardState, dskOn ? (App.Core.DesktopVcam.Capturing ? "共享中" : "等待屏幕") : "关闭");
        if (BtnDesktopCard.IsChecked != dskOn)
        {
            _syncingUi = true;
            BtnDesktopCard.IsChecked = dskOn;
            _syncingUi = false;
        }
        if (!dskOn) CloseRegionOverlay();   // 共享关闭→区域框随之收起（幂等）

        // 相机参数面板自门控（接入即探针，ack/params 回包才启用；断连复位由内核 tick 处理）
        if (control && !_paramProbed)
        {
            _paramProbed = true;
            App.Core.ProbeCameraParams();
        }
        if (!control) _paramProbed = false;
        CamParamPanel.IsEnabled = App.Core.CameraControlSupported;
        CamParamPanel.Opacity = App.Core.CameraControlSupported ? 1.0 : 0.5;   // 未就绪整栏置灰
    }

    static void SetText(TextBlock tb, string s)
    {
        if (tb.Text != s) tb.Text = s;
    }

    static void SetFill(System.Windows.Shapes.Shape el, System.Windows.Media.Brush b)
    {
        if (!Equals(el.Fill, b)) el.Fill = b;
    }

    static void SetBackground(Border b, System.Windows.Media.Brush brush)
    {
        if (!Equals(b.Background, brush)) b.Background = brush;
    }

    // ---------- 预览与截图 ----------

    void OnPreviewFrame(byte[] buf, int width, int height, int stride) =>
        Dispatcher.BeginInvoke(() => RenderPreviewFrame(buf, width, height, stride));

    void OnDesktopPreviewFrame(byte[] buf, int width, int height) =>
        Dispatcher.BeginInvoke(() => RenderDesktopPreviewFrame(buf, width, height));

    void OnLensesChanged(string json) => Dispatcher.BeginInvoke(RefreshLensCard);

    /// <summary>换镜头卡状态字刷新（镜头列表到达/变更时；朝向短名解析在内核）。</summary>
    void RefreshLensCard() => SetText(LensCardState, App.Core.LensStateLabel());

    bool _rotateLongPressFired;   // 长按已触发：抑制随后的 Click（MouseUp 在卡内仍会触发 Click）

    /// <summary>旋转卡长按（600ms）= 将当前角度设为默认角度（与手机端长按语义对称）。</summary>
    void WireRotateLongPress()
    {
        DispatcherTimer? t = null;
        BtnRotateCard.PreviewMouseLeftButtonDown += (_, _) =>
        {
            _rotateLongPressFired = false;
            t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                _rotateLongPressFired = true;
                App.Core.SendRotateDefault();
                App.Notify("默认角度已保存",
                    $"当前角度 {App.Config.RotateDegrees}° 已设为默认；换镜头与推流启动将回到此角度");
            };
            t.Start();
        };
        BtnRotateCard.PreviewMouseLeftButtonUp += (_, _) => t?.Stop();
        BtnRotateCard.MouseLeave += (_, _) => t?.Stop();
    }

    /// <summary>清空预览画布（露出舞台深色底=黑屏）。预览开关关闭时立即调用，不等下一帧。</summary>
    void ClearPreview() => PreviewImage.Source = null;

    /// <summary>把解码线程推来的 BGRA 帧贴进预览画布（WritePixels 零分配，媒体帧率 ~21fps）。
    /// 摄像头生效值=关（含空闲）时拒绘：手机端硬件已释放，残留的最后一帧不得再上屏，
    /// 黑屏由 UpdateStatus 清空 Source 兜底。</summary>
    void RenderPreviewFrame(byte[] buf, int width, int height, int stride)
    {
        if (_previewSuspended || !IsVisible || WindowState == WindowState.Minimized) return;
        if (!App.Core.CameraEffectiveOn) return;
        try
        {
            if (_previewBmp == null || _previewBmp.PixelWidth != width || _previewBmp.PixelHeight != height)
            {
                _previewBmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                PreviewImage.Source = _previewBmp;
            }
            else if (PreviewImage.Source != _previewBmp)
            {
                // 相机关期间 Source 已被 UpdateStatus 清空（黑屏）：恢复推流后首帧重挂画布
                PreviewImage.Source = _previewBmp;
            }
            _previewBmp.WritePixels(new Int32Rect(0, 0, width, height), buf, stride, 0);
            _previewFailStreak = 0;
        }
        catch (Exception ex)
        {
            _previewFailStreak++;
            if (_previewFailStreak >= 120)   // >=：二次故障（相机重开后仍失败）也要再次触发保护
            {
                _previewFailStreak = 0;
                _previewSuspended = true;   // 运行时暂停本会话渲染（无配置项）；相机关时复位，下次会话重试
                ClearPreview();
                Log.Warn($"预览渲染连续失败已暂停（相机关闭后自动恢复尝试）: {ex.Message}");
                return;
            }
            if (ex.Message != _lastPreviewWarnMsg || (DateTime.UtcNow - _lastPreviewWarnUtc).TotalSeconds > 10)
            {
                _lastPreviewWarnMsg = ex.Message;
                _lastPreviewWarnUtc = DateTime.UtcNow;
                Log.Warn($"预览渲染: {ex.Message}");
            }
        }
    }

    void UpdateMaximizeGlyph()
    {
        bool max = WindowState == WindowState.Maximized;
        MaxGlyph.Data = max
            ? Geometry.Parse("M5,6.5 H10.5 V12 H5 Z M6.8,5 H12 V10.5")   // 双框=还原
            : Geometry.Parse("M4.5,4.5 H11.5 V11.5 H4.5 Z");
    }

    /// <summary>桌面共享预览：桌面帧（BGRA）贴进预览画布。共享期间相机帧被 CameraEffectiveOn
    /// 守卫拒绘，本路径接管画布；关闭后 UpdateStatus 清屏、相机流恢复自动重挂。桌面帧不镜像。</summary>
    void RenderDesktopPreviewFrame(byte[] buf, int width, int height)
    {
        if (!App.Core.DesktopVcamOn) return;
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        try
        {
            if (_previewBmp == null || _previewBmp.PixelWidth != width || _previewBmp.PixelHeight != height)
            {
                _previewBmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                PreviewImage.Source = _previewBmp;
            }
            else if (PreviewImage.Source != _previewBmp)
            {
                PreviewImage.Source = _previewBmp;
            }
            _previewBmp.WritePixels(new Int32Rect(0, 0, width, height), buf, width * 4, 0);
        }
        catch (Exception ex) { Log.Warn($"桌面预览: {ex.Message}"); }
    }

    public void Screenshot()
    {
        try
        {
            var path = App.Core.SaveScreenshot();
            if (path == null)
            {
                Log.Warn("拍照失败：当前没有视频帧");
                App.Notify("拍照失败", "当前没有视频帧", warning: true);
                return;
            }
            App.Notify("拍照已保存", path);
            App.Core.SendToast($"拍照已保存：{System.IO.Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Log.Error($"拍照失败: {ex.Message}");
            App.Notify("拍照失败", ex.Message, warning: true);
        }
    }

    // ---------- 设置 ----------

    void LoadSettings()
    {
        AudioPortBox.Text = _cfg.AudioPort.ToString();
        VideoPortBox.Text = _cfg.VideoPort.ToString();
        ControlPortBox.Text = _cfg.ControlPort.ToString();
        BtnScreenCard.IsChecked = _cfg.ScreenOn;
        RefreshDeviceList();
    }

    // 目标设备下拉（adb devices 全 serial + 自动项；AdbLink 每 tick 刷新 Devices）
    void RefreshDeviceList()
    {
        try
        {
            var opts = new List<DeviceOption> { new("", "自动（USB 优先）") };
            foreach (var d in App.Core.Adb.Devices) opts.Add(new(d, d));
            _syncingUi = true;   // 选择已即时持久化（SelectionChanged），回填只做同步不触发回写
            DeviceCombo.ItemsSource = opts;
            DeviceCombo.SelectedItem =
                opts.FirstOrDefault(o => o.Serial == _cfg.PreferredSerial) ?? opts[0];
            _syncingUi = false;
        }
        catch (Exception ex) { Log.Warn($"枚举 adb 设备失败: {ex.Message}"); }
    }

    // 喇叭输出设备下拉（活动播放端点；剔除 CABLE 系=麦克风落地线，选它必回环；0 号=自动优先级链）
    void RefreshSpeakerDevices()
    {
        try
        {
            var opts = new List<string> { "自动（推荐）" };
            foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                if (!d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                    opts.Add(d.FriendlyName);
            _syncingUi = true;   // 回填不触发回写（选择即时持久化在 SelectionChanged）
            SpeakerDeviceCombo.ItemsSource = opts;
            var want = _cfg.SpeakerDeviceName;
            // 已存选择不在场（拔了 USB 声卡等）→ 显示自动但不动配置：设备回来仍按原选择生效；
            // 实际采集来源以状态行为准（内核按自动链回退）
            SpeakerDeviceCombo.SelectedIndex = want.Length == 0 ? 0 : Math.Max(0, opts.FindIndex(o => o == want));
            _syncingUi = false;
        }
        catch (Exception ex) { Log.Warn($"枚举播放设备失败: {ex.Message}"); }
    }

    /// <summary>设置全部即时生效：控件变更直接走本方法。带变更门——零变更早退（防任意
    /// 文本框失焦触发全量 ApplyConfig+音频重建+写盘刷屏）；音频重建只在音频相关参数真变时
    /// 做；副屏开关不在此回写（生命周期在 BtnScreenCard.Click/SetDesiredScreen，回写会在
    /// 手机端刚关副屏的窗口期复活副屏）。</summary>
    void ApplySettings()
    {
        var c = _cfg;
        int audioPortBefore = c.AudioPort, videoPortBefore = c.VideoPort, controlPortBefore = c.ControlPort;
        string serialBefore = c.PreferredSerial;
        int closeBefore = c.CloseAction;

        c.AudioPort = PortOr(AudioPortBox, c.AudioPort);
        c.VideoPort = PortOr(VideoPortBox, c.VideoPort);
        c.ControlPort = PortOr(ControlPortBox, c.ControlPort);
        // 目标设备 serial（空=自动）；null 回退保持旧值
        c.PreferredSerial = (DeviceCombo.SelectedItem as DeviceOption)?.Serial ?? c.PreferredSerial;
        c.CloseAction = Math.Clamp(CloseActionCombo.SelectedIndex, 0, 2);

        bool changed =
            c.AudioPort != audioPortBefore || c.VideoPort != videoPortBefore || c.ControlPort != controlPortBefore ||
            c.PreferredSerial != serialBefore ||
            c.CloseAction != closeBefore;
        if (!changed)
        {
            // 非法输入被解析回退（如端口 "abc"→旧值）：零变更也要回填，用户所见=生效值
            SyncSettingsBoxes();
            return;
        }

        App.Core.ApplyConfig(c);
        // 音频端口变化时重建输出链
        if (c.AudioPort != audioPortBefore)
            App.Core.Client.Audio.Reset();
        if (c.ControlPort != controlPortBefore)
            App.Core.Control.RestartListening();   // 控制端口改了才重建监听，避免白踢已连接的控制通道
        if (c.AudioPort != audioPortBefore || c.VideoPort != videoPortBefore)
            App.Core.Client.RestartListening();   // 音/视频端口改了同样重建监听（手机端须同步改才可连）
        c.Save();
        SyncSettingsBoxes();
        Log.Info("设置已应用（全部即时生效）");
    }

    /// <summary>解析回退/钳制后的实际值回填文本框：输入非法值静默回退时用户所见=实际生效值。</summary>
    void SyncSettingsBoxes()
    {
        AudioPortBox.Text = _cfg.AudioPort.ToString();
        VideoPortBox.Text = _cfg.VideoPort.ToString();
        ControlPortBox.Text = _cfg.ControlPort.ToString();
    }

    // ---------- 最大化钳制到工作区（WM_GETMINMAXINFO） ----------
    // WindowChrome + 缩放显示（≠100%）下 WPF 最大化尺寸会越过工作区盖住任务栏——经典缺陷。
    // 钩 WM_GETMINMAXINFO，把最大化位置/尺寸钳制到所在显示器的工作区（物理像素→DIP 换算，
    // 多显示器各取最近屏）。

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        (PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
        var dpi = (PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource)
            ?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
        // 窗口消息坐标为物理像素，直接填写
        mmi.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
        mmi.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
        mmi.ptMaxSize.X = info.rcWork.Right - info.rcMonitor.Left;
        mmi.ptMaxSize.Y = info.rcWork.Bottom - info.rcMonitor.Top;
        // 最小尺寸回填：handled=true 短路了 WPF 默认处理，而 MinWidth/MinHeight 正是在
        // 默认处理里写入 ptMinTrackSize——不回填则窗口可缩到 OS 缺省直接挤压裁切。
        mmi.ptMinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.M11);
        mmi.ptMinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.M22);
        System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
    const uint MONITOR_DEFAULTTONEAREST = 2;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    // ---------- 关闭确认 ----------

    /// <summary>标题栏 ×：按 CloseAction 分派（记住选择后静默），未记住时弹三选确认。
    /// 视觉：同款深底/圆角/单 accent；推荐路径（最小化）持 accent 为主按钮；Esc=取消、Enter=主按钮。</summary>
    void ShowCloseDecision()
    {
        if (_cfg.CloseAction == 1) { Hide(); return; }
        if (_cfg.CloseAction == 2) { System.Windows.Application.Current.Shutdown(); return; }

        var remember = new System.Windows.Controls.CheckBox
        {
            Content = "记住我的选择",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)FindResource("Ink2Brush"),
            Margin = new System.Windows.Thickness(0, 14, 0, 0)
        };
        System.Windows.Controls.Button MakeBtn(string text, string style, bool isDefault, System.Windows.RoutedEventHandler onClick)
        {
            var b = new System.Windows.Controls.Button
            {
                Content = text,
                Style = (Style)FindResource(style),
                IsDefault = isDefault,
                IsCancel = !isDefault && text == "取消",
                MinWidth = 96,
                Margin = new System.Windows.Thickness(8, 0, 0, 0)
            };
            b.Click += onClick;
            return b;
        }
        var btns = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new System.Windows.Thickness(0, 18, 0, 0)
        };
        var dlg = new Window
        {
            Width = 460,
            SizeToContent = System.Windows.SizeToContent.Height,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen,
            WindowStyle = System.Windows.WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ResizeMode = System.Windows.ResizeMode.NoResize,
            ShowInTaskbar = false,
            Owner = this,
        };
        void SyncCombo()
        {
            _syncingUi = true;
            CloseActionCombo.SelectedIndex = _cfg.CloseAction;
            _syncingUi = false;
        }
        void Minimize()
        {
            if (remember.IsChecked == true) { _cfg.CloseAction = 1; _cfg.Save(); SyncCombo(); }
            dlg.Close();
            Hide();
        }
        void Exit()
        {
            if (remember.IsChecked == true) { _cfg.CloseAction = 2; _cfg.Save(); SyncCombo(); }
            dlg.Close();
            System.Windows.Application.Current.Shutdown();
        }
        btns.Children.Add(MakeBtn("取消", "Btn", false, (_, _) => dlg.Close()));
        btns.Children.Add(MakeBtn("退出程序", "Btn", false, (_, _) => Exit()));
        btns.Children.Add(MakeBtn("最小化到托盘", "HotBtn", true, (_, _) => Minimize()));

        // 头部：小图标圆片 + 标题（accent 细节只此一处，信息层级靠字重与留白）
        var iconDot = new System.Windows.Controls.Border
        {
            Width = 34, Height = 34, CornerRadius = new System.Windows.CornerRadius(10),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1E, 0x4A, 0x8A, 0xD6)),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = "?", FontSize = 16, FontWeight = System.Windows.FontWeights.Bold,
                Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            }
        };
        var head = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        head.Children.Add(iconDot);
        head.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "要退出 PhoneLink 吗？",
            FontSize = 15,
            FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("InkBrush"),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new System.Windows.Thickness(11, 0, 0, 0)
        });
        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(remember);
        panel.Children.Add(btns);
        // 投影外沿：透明窗口内留 16px 边距，避免阴影被窗口边界裁切
        var card = new System.Windows.Controls.Border
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("RuleBrush"),
            BorderThickness = new System.Windows.Thickness(1),
            CornerRadius = new System.Windows.CornerRadius(14),
            Padding = new System.Windows.Thickness(22, 18, 22, 18),
            Margin = new System.Windows.Thickness(16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 22, ShadowDepth = 2, Direction = 270, Opacity = 0.5
            }
        };
        card.Child = panel;
        dlg.Content = card;
        dlg.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) dlg.Close(); };
        dlg.Loaded += (_, _) => btns.Children.OfType<System.Windows.Controls.Button>()
            .Last(b => b.IsDefault).Focus();
        dlg.ShowDialog();
    }

    /// <summary>桌面共享开启前确认（对外可见内容变更须显式确认）。视觉与 ShowCloseDecision 同款。</summary>
    void ShowDesktopShareConfirm()
    {
        System.Windows.Controls.Button MakeBtn(string text, string style, bool isDefault, System.Windows.RoutedEventHandler onClick)
        {
            var b = new System.Windows.Controls.Button
            {
                Content = text,
                Style = (Style)FindResource(style),
                IsDefault = isDefault,
                IsCancel = !isDefault && text == "取消",
                MinWidth = 96,
                Margin = new System.Windows.Thickness(8, 0, 0, 0)
            };
            b.Click += onClick;
            return b;
        }
        var btns = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new System.Windows.Thickness(0, 18, 0, 0)
        };
        var dlg = new Window
        {
            Width = 460,
            SizeToContent = System.Windows.SizeToContent.Height,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen,
            WindowStyle = System.Windows.WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ResizeMode = System.Windows.ResizeMode.NoResize,
            ShowInTaskbar = false,
            Owner = this,
        };
        void Confirm()
        {
            dlg.Close();
            bool camWasOn = _cfg.CameraOn;
            App.Core.SetDesktopVcam(true);
            if (!App.Core.DesktopVcamOn)
            {
                App.Notify("桌面共享未开启", "虚拟摄像头不可用（UnityCapture 插件未加载或未注册）", warning: true);
                return;
            }
            if (camWasOn)
                App.Notify("摄像头已关闭", "桌面共享与摄像头互斥，手机相机已自动停止推流");
            App.Notify("桌面共享已开启",
                "只传输桌面区域框内的画面：拖动顶条移动，拖动边线缩放，框内可照常操作");
            _syncingUi = true;
            BtnDesktopCard.IsChecked = true;
            _syncingUi = false;
            ShowRegionOverlay();   // 运行时区域框：框内画面即传输内容
        }
        btns.Children.Add(MakeBtn("取消", "Btn", false, (_, _) => dlg.Close()));
        btns.Children.Add(MakeBtn("开启共享", "HotBtn", true, (_, _) => Confirm()));

        var iconDot = new System.Windows.Controls.Border
        {
            Width = 34, Height = 34, CornerRadius = new System.Windows.CornerRadius(10),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1E, 0x4A, 0x8A, 0xD6)),
            Child = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(
                    "M3,6.8 H13 A0.9,0.9 0 0 1 13.9,7.7 V12.1 A0.9,0.9 0 0 1 13,13 H3 A0.9,0.9 0 0 1 2.1,12.1 V7.7 A0.9,0.9 0 0 1 3,6.8 Z M6.3,15 H9.7 M8,13 V15 M8,5 V1.6 M6.2,3.4 L8,1.6 L9.8,3.4"),
                Stroke = (System.Windows.Media.Brush)FindResource("AccentBrush"),
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 16, Height = 16,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            }
        };
        var head = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        head.Children.Add(iconDot);
        head.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "开启桌面共享？",
            FontSize = 15,
            FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("InkBrush"),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new System.Windows.Thickness(11, 0, 0, 0)
        });
        var body = new System.Windows.Controls.TextBlock
        {
            Text = "开启后，微信视频通话中对方看到的将是这台电脑上「区域框内」的画面（框可拖动、缩放，框外内容不会被传输）；手机相机画面暂停，关闭共享后自动恢复。音频不受影响。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
            Foreground = (System.Windows.Media.Brush)FindResource("Ink2Brush"),
            Margin = new System.Windows.Thickness(45, 12, 4, 0)
        };
        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(body);
        panel.Children.Add(btns);
        var card = new System.Windows.Controls.Border
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("RuleBrush"),
            BorderThickness = new System.Windows.Thickness(1),
            CornerRadius = new System.Windows.CornerRadius(14),
            Padding = new System.Windows.Thickness(22, 18, 22, 18),
            Margin = new System.Windows.Thickness(16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 22, ShadowDepth = 2, Direction = 270, Opacity = 0.5
            }
        };
        card.Child = panel;
        dlg.Content = card;
        dlg.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) dlg.Close(); };
        dlg.Loaded += (_, _) => btns.Children.OfType<System.Windows.Controls.Button>()
            .Last(b => b.IsDefault).Focus();
        dlg.ShowDialog();
    }

    // ---------- 桌面共享区域（运行时框） ----------

    RegionOverlayWindow? _regionOverlay;

    /// <summary>开启共享后弹出可移动区域框。每次都是默认框（与画布 1:1、主屏居中），不记忆上次的位置和大小。</summary>
    void ShowRegionOverlay()
    {
        if (_regionOverlay != null) return;
        double dpi = (PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource)
            ?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        var overlay = new RegionOverlayWindow(dpi,
            onRegionChanged: r =>
            {
                App.Core.DesktopVcam.Region = r;   // volatile 引用替换，采样线程下一帧生效
            });
        // 区域框被关闭（✕）= 结束共享（与卡片/互斥联动关闭路径幂等汇合）
        overlay.Closed += (_, _) =>
        {
            _regionOverlay = null;
            if (App.Core.DesktopVcamOn) App.Core.SetDesktopVcam(false);
        };
        _regionOverlay = overlay;
        overlay.Show();
    }

    void CloseRegionOverlay()
    {
        var o = _regionOverlay;
        if (o == null) return;
        _regionOverlay = null;   // 先清字段：Closed 处理器里 SetDesktopVcam 已在关路径上，防重入
        try { o.Close(); } catch { }
    }

    static int PortOr(System.Windows.Controls.TextBox box, int fallback) =>
        int.TryParse(box.Text.Trim(), out var v) && v is >= 1 and <= 65535 ? v : fallback;

    // ---------- 日志 ----------

    // 内存环形缓冲：过滤器变化可重建视图，"保存日志"导出全量而非过滤残集
    sealed record LogEntry(string Line, int Level);   // 0=信息 1=警告 2=错误
    readonly object _logGate = new();
    readonly List<LogEntry> _logRing = new();
    const int LogRingCap = 3000;

    void OnLogEntry(string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => AppendLog(line)); return; }
        AppendLog(line);
    }

    void AppendLog(string line)
    {
        int level = line.Contains("[错误]") ? 2 : line.Contains("[警告]") ? 1 : 0;
        lock (_logGate)
        {
            _logRing.Add(new LogEntry(line, level));
            if (_logRing.Count > LogRingCap) _logRing.RemoveRange(0, _logRing.Count - LogRingCap);
        }
        if (LevelShown(level)) AppendLogLine(line, level);
    }

    bool LevelShown(int level) => level switch
    {
        1 => FilterWarn.IsChecked == true,
        2 => FilterErr.IsChecked == true,
        _ => FilterInfo.IsChecked == true,
    };

    void AppendLogLine(string line, int level)
    {
        var para = new Paragraph { Margin = new Thickness(0) };
        // 时间戳（前 12 字符）弱化；正文按严重级着色
        int tsEnd = line.IndexOf(' ');
        if (tsEnd > 0 && tsEnd <= 14)
        {
            para.Inlines.Add(new Run(line[..tsEnd] + " ") { Foreground = VpInk2 });
            para.Inlines.Add(new Run(line[(tsEnd + 1)..]) { Foreground = LevelBrush(line) });
        }
        else
        {
            para.Inlines.Add(new Run(line) { Foreground = LevelBrush(line) });
        }
        LogBox.Document.Blocks.Add(para);
        if (LogBox.Document.Blocks.Count > LogRingCap)
        {
            LogBox.Document.Blocks.Clear();
            lock (_logGate)
                foreach (var e in _logRing)
                    if (LevelShown(e.Level)) AppendLogLine(e.Line, e.Level);
        }
        LogBox.ScrollToEnd();
    }

    void RebuildLogView()
    {
        LogBox.Document.Blocks.Clear();
        lock (_logGate)
            foreach (var e in _logRing)
                if (LevelShown(e.Level)) AppendLogLine(e.Line, e.Level);
        LogBox.ScrollToEnd();
    }

    // 日志控制台底恒暗（PreviewBg）：级别色用 Vp* 恒定色
    static SolidColorBrush LevelBrush(string line) =>
        line.Contains("[错误]") ? VpErr
        : line.Contains("[警告]") ? VpWarn
        : VpInk;

    void SaveLog()
    {
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "日志|*.log|文本|*.txt",
                FileName = $"phonelink-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            };
            if (dlg.ShowDialog(this) == true)
            {
                List<string> lines;
                lock (_logGate) lines = _logRing.Select(e => e.Line).ToList();
                File.WriteAllLines(dlg.FileName, lines);
                Log.Info($"日志已保存: {dlg.FileName}（{_logRing.Count} 条）");
            }
        }
        catch (Exception ex) { Log.Error($"日志保存失败: {ex.Message}"); }
    }

    // ---------- 手机控制 ----------

    bool _syncingUi;   // 程序性更新开关/下拉时抑制事件回环
    bool _paramProbed; // 本轮控制通道连接是否已发过 params.get 探针

    // ---------- VB-Cable 首启引导 ----------

    bool _cablePromptShown;   // 每会话只自动弹一次（「稍后」后不重复打扰；麦克风开关另有守卫）

    /// <summary>主窗口可见且 VB-Cable 缺失时弹引导（托盘隐藏启动不弹，等 ShowMain 再查）。</summary>
    public void PromptCableSetupIfMissing()
    {
        if (!IsVisible || _cablePromptShown || CableSetup.IsInstalled()) return;
        _cablePromptShown = true;
        CableSetupDialog.Show(this);
    }

    // 滑条值变化更新数值标签；拖拽结束/失焦时提交 cam.param（拖拽中不刷屏）
    void WireCamParam(Slider slider, System.Windows.Controls.TextBlock label, string fmt, string key)
    {
        slider.ValueChanged += (_, e) => label.Text = e.NewValue.ToString(fmt);
        void Commit() => App.Core.SendCameraParam(key, slider.Value);
        slider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
            (System.Windows.Controls.Primitives.DragCompletedEventHandler)((_, _) => Commit()));
        slider.LostKeyboardFocus += (_, _) => Commit();
        slider.PreviewMouseLeftButtonUp += (_, _) => Commit();
    }

    // params.get 快照回包 → 滑条/下拉初值回填。手机端值为字符串（协议权威）；
    // focus_distance "-1"=自动挡 → 滑条 0。回填全程 _syncingUi 抑制 SelectionChanged 回环。
    void OnParamsReceived(System.Text.Json.Nodes.JsonObject p)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _syncingUi = true;
            try
            {
                if (JStr(p, "zoom") is { } z && double.TryParse(z, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var zv))
                    ZoomSlider.Value = Math.Clamp(zv, ZoomSlider.Minimum, ZoomSlider.Maximum);
                if (JStr(p, "exposure") is { } e && double.TryParse(e, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var ev2))
                    ExposureSlider.Value = Math.Clamp(ev2, ExposureSlider.Minimum, ExposureSlider.Maximum);
                if (JStr(p, "focus_distance") is { } f && double.TryParse(f, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var fv))
                    FocusSlider.Value = Math.Clamp(fv < 0 ? 0 : fv, FocusSlider.Minimum, FocusSlider.Maximum);
                if (JStr(p, "resolution") is { } r && ResolutionCombo.Items.Contains(r)) ResolutionCombo.SelectedItem = r;
                if (JStr(p, "fps") is { } fp && FpsCombo.Items.Contains(fp)) FpsCombo.SelectedItem = fp;
                Log.Info("相机参数快照已回填（params.get）");
            }
            finally { _syncingUi = false; }
        });
    }

    static string? JStr(System.Text.Json.Nodes.JsonObject o, string key)
    {
        try { return (o[key] as System.Text.Json.Nodes.JsonValue)?.GetValue<string>(); }
        catch { return null; }
    }

    /// <summary>目标设备下拉项（Serial=adb serial，空=自动）。</summary>
    sealed record DeviceOption(string Serial, string Name)
    {
        public override string ToString() => Name;
    }

    // ---------- 窗口内通知条 ----------

    sealed record NotifyItem(string Title, string Message, bool Warning);
    readonly List<NotifyItem> _notifyQueue = new();              // 窗口隐藏期排队
    readonly List<(Border card, DateTime expire)> _notifyCards = new();
    const int NotifyQueueCap = 8;        // 隐藏期最多缓存 8 条（最旧丢弃）
    const int NotifyCardMax = 4;         // 同屏最多 4 张（超出撤最旧）
    static readonly TimeSpan NotifyLife = TimeSpan.FromSeconds(6);
    DispatcherTimer? _notifySweeper;

    /// <summary>App.Notify 入口（任意线程安全；窗口隐藏/最小化时排队，IsVisibleChanged 补发）。</summary>
    public void PushNotify(string title, string message, bool warning = false)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // 最小化时 IsVisible 仍为 true——画进不可见窗口=通知静默过期，一并排队
            if (!IsVisible || WindowState == WindowState.Minimized)
            {
                _notifyQueue.Add(new NotifyItem(title, message, warning));
                if (_notifyQueue.Count > NotifyQueueCap) _notifyQueue.RemoveAt(0);
                return;
            }
            ShowNotifyCard(title, message, warning);
        });
    }

    void FlushNotifyQueue()
    {
        if (_notifyQueue.Count == 0) return;
        foreach (var n in _notifyQueue) ShowNotifyCard(n.Title, n.Message, n.Warning);
        _notifyQueue.Clear();
    }

    void ShowNotifyCard(string title, string message, bool warning)
    {
        var card = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource(warning ? "WarningBrush" : "AccentBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 8),
            MinWidth = 260,
            MaxWidth = 380,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Effect = (System.Windows.Media.Effects.Effect)FindResource("CardShadow"),
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = (System.Windows.Media.Brush)FindResource("InkBrush"),
        });
        if (!string.IsNullOrEmpty(message))
        {
            sp.Children.Add(new TextBlock
            {
                Text = message,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("Ink2Brush"),
            });
        }
        card.Child = sp;
        NotifyPanel.Children.Add(card);
        _notifyCards.Add((card, DateTime.UtcNow + NotifyLife));
        while (_notifyCards.Count > NotifyCardMax)
        {
            var old = _notifyCards[0];
            _notifyCards.RemoveAt(0);
            NotifyPanel.Children.Remove(old.card);
        }
        if (_notifySweeper == null)
        {
            _notifySweeper = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _notifySweeper.Tick += (_, _) =>
            {
                var now = DateTime.UtcNow;
                for (int i = _notifyCards.Count - 1; i >= 0; i--)
                {
                    if (now >= _notifyCards[i].expire)
                    {
                        NotifyPanel.Children.Remove(_notifyCards[i].card);
                        _notifyCards.RemoveAt(i);
                    }
                }
                if (_notifyCards.Count == 0) { _notifySweeper?.Stop(); _notifySweeper = null; }
            };
            _notifySweeper.Start();
        }
    }
}
