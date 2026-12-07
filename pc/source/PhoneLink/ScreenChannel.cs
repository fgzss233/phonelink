using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using DMapFlags = Vortice.Direct3D11.MapFlags;

namespace PhoneLink;

/// <summary>
/// 副屏通道（54350 forward）：PC 拨入手机 DisplayChannel（PhoneLink7→8 握手），
/// 把选定显示器以低延迟 H.264 推给手机硬解渲染（DisplayActivity 全屏 SurfaceView），
/// 手机屏即 PC 的延伸画面（仅显示）。
/// 帧格式与媒体通道一致：[4B totalLen][1B type=5][8B ptsUs][payload=Annex-B 访问单元]。
/// 管线（单线程串行，30fps）：DXGI Desktop Duplication 抓屏（有新帧才转换/编码；静止画面
/// 且光标未动才复用解码端残留帧）→ CPU BGRA→NV12（超 1080p 盒式降采样）→ MF H.264 编码 MFT
/// （同步型优先以规避异步 MFT 事件协议）→ 逐访问单元发送；光标=win32 GetCursorInfo 每拍
/// 比对状态强制重绘（不依赖 Duplication 指针事件——IddCx 虚拟屏不投递仅指针帧）。
/// 生命周期对齐 SpeakerChannel：Desired 驱动连接循环（会话代数令牌防快速关-开双线程）；
/// screen.start/stop 命令由 LinkCore 经控制通道下发；断开自动重拨。
/// </summary>
public sealed class ScreenChannel : IDisposable
{
    const string HandshakeOut = "PhoneLink7";
    const string HandshakeIn = "PhoneLink8";
    const int TargetFps = 30;
    const int MaxWidth = 2560, MaxHeight = 1600;   // 编码上限=平板原生 2560x1600
    public const int Port = 54350;
    /// <summary>MFVideoFormat_NV12（FourCC "NV12"；Vortice 未收录该 subtype）。</summary>
    static readonly Guid GuidNv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    Thread? _worker;
    volatile bool _running;
    volatile bool _desired;
    int _generation;              // 会话代数：SetDesired 每次自增，旧代数线程见到代数不符即退出
    Socket? _sock;
    volatile bool _connected;
    int _retryCount;
    bool _notifiedPending;   // 连接失败提示去重（每次 SetDesired(false)/连接成功 复位）

    public int DisplayIndex { get; set; } = 0;
    public bool Desired => _desired;
    public bool Connected => _connected;
    public event Action<string>? OnLog;

    // ---------------- 拓扑模式跟随（跟随 Windows 扩展/复制设置） ----------------

    /// <summary>当前拓扑模式文案（""=副屏未开；"扩展"/"镜像"）。镜像=Windows 复制设置下的跟随态。</summary>
    public string ModeText { get; private set; } = "";

    public ScreenChannel()
    {
        // Win+P 切换扩展/复制时 Windows 广播显示设置变更 → 实时跟随
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // 拓扑变更（含虚拟屏挂载/摘除）都会走这里；模式未变时 RefreshMode 内部去重
        try { RefreshMode("Windows 显示设置变更"); } catch { }
        // 拓扑变更后拉平枚举顺序会重排：缓存的虚拟屏索引可能指向主屏。自动模式（-1）在
        // 重连时新鲜解析；这里掐断当前连接让 RunLoop 重连重建（画面闪断 ~1-2s）。2s 防抖。
        if (!_desired) return;
        long now = Environment.TickCount64;
        if (now - _lastTopologyKick < 2000) return;
        _lastTopologyKick = now;
        OnLog?.Invoke("副屏: 拓扑变更，重连以重新选择捕获显示器");
        try { _sock?.Close(); } catch { }
    }
    long _lastTopologyKick;

    /// <summary>重读拓扑模式并更新 ModeText（幂等，变化才打日志）。</summary>
    void RefreshMode(string reason)
    {
        string mode;
        if (!_desired) { mode = ""; }
        else
        {
            var m = DisplayTopology.ReadMode();
            if (m == DisplayTopology.TopoMode.Clone)
            {
                // Windows 新接显示器默认"复制"→镜像下副屏不独立。自动纠正为扩展
                //（虚拟屏挪到桌面右缘），纠正后再读一次模式；纠正失败保持镜像语义。
                DisplayTopology.ConvertCloneToExtendIfPresent(OnLog);
                m = DisplayTopology.ReadMode();
            }
            if (m == DisplayTopology.TopoMode.Clone) { mode = "镜像"; }
            else if (m == DisplayTopology.TopoMode.Extend) { mode = "扩展"; }
            else return;   // Unknown（查询失败/VDD 不在场）：保持现值，等下次变更
        }
        if (mode == ModeText) return;
        ModeText = mode;
        OnLog?.Invoke(mode == ""
            ? "副屏: 模式 → 关闭"
            : $"副屏: 模式 {reason} → {mode}");
    }

    // ---------------- 显示器枚举（UI 下拉数据源） ----------------

    // 拉平枚举所有适配器的所有在用输出。虚拟显示器驱动（VDD/IddCx）会把输出挂在
    // 自己的适配器上——只扫 0 号适配器永远看不到它们。
    sealed class OutputEnumeration : IDisposable
    {
        public sealed record Entry(IDXGIOutput Output, IDXGIAdapter1 Adapter, uint AdapterIdx, string AdapterDesc, bool Virtual);
        public List<Entry> Entries { get; } = new();
        public void Dispose()
        {
            foreach (var e in Entries) { e.Output.Dispose(); e.Adapter.Dispose(); }
            Entries.Clear();
        }
    }

    static bool IsVirtualAdapter(string desc) =>
        desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("Idd", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("MTT", StringComparison.OrdinalIgnoreCase);

    // 虚拟屏判定：VDD（MTT1337）的假显示器经 EDID PnP ID 暴露——按 GDI 设备名查其显示器
    // 的 DeviceID（DISPLAY\MTT1337\...）。适配器描述不可靠：IddCx 间接屏挂在渲染适配器上，
    // 描述里没有 Virtual 字样。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    static readonly Dictionary<string, bool> _virtualGdiCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>拓扑变更（DisplayTopology 摘除/恢复虚拟屏）后 \\.\DISPLAYn 会重新编号，
    /// 按 GDI 名缓存的虚拟判定全部过期——必须整体作废，下次判定重新查注册表。</summary>
    internal static void InvalidateVirtualGdiCache()
    {
        lock (_virtualGdiCache) _virtualGdiCache.Clear();
    }

    internal static bool IsVirtualGdiDisplay(string gdiDeviceName)
    {
        lock (_virtualGdiCache)
        {
            if (_virtualGdiCache.TryGetValue(gdiDeviceName, out var cached)) return cached;
            bool virt = false;
            try
            {
                var dd = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
                if (EnumDisplayDevicesW(gdiDeviceName, 0u, ref dd, 1 /*EDD_GET_DEVICE_INTERFACE_NAME*/))
                    virt = dd.DeviceID.Contains("MTT1337", StringComparison.OrdinalIgnoreCase)
                        || dd.DeviceID.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                        || dd.DeviceID.Contains("Idd", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            _virtualGdiCache[gdiDeviceName] = virt;
            return virt;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevicesW(string lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    static OutputEnumeration EnumerateOutputs()
    {
        var result = new OutputEnumeration();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();   // 释放：否则每次枚举泄漏一个 COM 工厂
        try
        {
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
            {
                if (adapter == null) continue;
                var desc = adapter.Description.Description;
                bool adapterLooksVirtual = IsVirtualAdapter(desc);
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                {
                    if (output == null) continue;
                    if (!output.Description.AttachedToDesktop) { output.Dispose(); continue; }
                    // 虚拟判定以显示器 EDID 为准（IddCx 间接屏挂在渲染适配器上，适配器描述无特征）
                    bool virtual_ = adapterLooksVirtual || IsVirtualGdiDisplay(output.Description.DeviceName);
                    result.Entries.Add(new OutputEnumeration.Entry(output, adapter, a, desc, virtual_));   // 所有权移交枚举容器
                }
                // adapter 不在此释放：Entry 持有它（CreateDevice/DuplicateOutput 生命周期内要用）
            }
        }
        catch { foreach (var e in result.Entries) { e.Output.Dispose(); e.Adapter.Dispose(); } result.Entries.Clear(); }
        return result;
    }

    public static List<string> ListDisplays()
    {
        var list = new List<string>();
        try
        {
            using var outputs = EnumerateOutputs();
            for (int i = 0; i < outputs.Entries.Count; i++)
            {
                var e = outputs.Entries[i];
                var rc = MonitorRectOf(e.Output.Description.Monitor);
                if (rc.Width > 0)
                    list.Add($"显示器 {i + 1} · {rc.Width}×{rc.Height}{(rc.Primary ? "（主屏）" : "")}{(e.Virtual ? "（虚拟）" : "")}");
            }
        }
        catch (Exception ex) { Log.Info($"副屏: 枚举显示器失败 {ex.Message}"); }
        return list;
    }

    /// <summary>虚拟显示器（如 Virtual Display Driver）的拉平下标；无则 -1。
    /// 副屏开启时自动选中它 = 手机成为真正的 2 号扩展屏。</summary>
    public static int FindVirtualDisplayIndex()
    {
        try
        {
            using var outputs = EnumerateOutputs();
            return outputs.Entries.FindIndex(e => e.Virtual);
        }
        catch { return -1; }
    }

    /// <summary>校正指定显示器的分辨率（虚拟屏默认 800×600，需拉到可用分辨率）。
    /// 非 admin 进程对次屏调分辨率通常被允许；返回 true 表示分辨率确实发生切换（需要重连刷新抓屏），
    /// 已在目标分辨率或驱动不支持该模式（如 -2 DISP_CHANGE_BADMODE）均返回 false，不阻断流式推屏。</summary>
    public static bool EnsureVirtualResolution(int flatIndex, int w, int h)
    {
        try
        {
            using var outputs = EnumerateOutputs();
            if (flatIndex < 0 || flatIndex >= outputs.Entries.Count) return false;
            var entry = outputs.Entries[flatIndex];
            if (!entry.Virtual) return false;
            var rc = MonitorRectOf(entry.Output.Description.Monitor);
            if (rc.Width == w && rc.Height == h) return false;
            var dm = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(rc.DeviceName, -1, ref dm)) return false;
            dm.dmPelsWidth = (uint)w;
            dm.dmPelsHeight = (uint)h;
            dm.dmFields |= 0x00080000u | 0x00100000u;   // DM_PELSWIDTH | DM_PELSHEIGHT
            // ChangeDisplaySettingsW 只作用于默认显示设备；按 dmDeviceName 定位目标屏必须用 ExW。
            var res = ChangeDisplaySettingsExW(rc.DeviceName, ref dm, IntPtr.Zero, 0 /* 无特殊标志 */, IntPtr.Zero);
            OnLogStatic?.Invoke($"副屏: 虚拟屏分辨率 {rc.Width}×{rc.Height} → {w}×{h}（{(res == 0 ? "成功" : "不支持 ChangeDisplaySettingsEx=" + res + "，保持当前分辨率")}）");
            return res == 0;
        }
        catch (Exception ex) { OnLogStatic?.Invoke($"副屏: 虚拟屏分辨率设置失败 {ex.Message}"); return false; }
    }

    public static event Action<string>? OnLogStatic;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion; public short dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODEW dm);
    // 原生签名 LONG ChangeDisplaySettingsExW(LPCWSTR lpszDeviceName, LPDEVMODEW, HWND, DWORD, LPVOID)。
    // ENUM_CURRENT_SETTINGS = -1；DM_PELSWIDTH = 0x80000，DM_PELSHEIGHT = 0x100000（上面的或值）
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string? deviceName, ref DEVMODEW dm, IntPtr hwnd, uint flags, IntPtr lParam);

    readonly record struct MonitorRect(int Left, int Top, int Width, int Height, bool Primary, string DeviceName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEXW
    {
        public int cbSize;
        public RawRect rcMonitor;
        public RawRect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    struct RawRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW info);

    static MonitorRect MonitorRectOf(IntPtr hMonitor)
    {
        var info = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>(), szDevice = "" };
        if (GetMonitorInfoW(hMonitor, ref info))
        {
            var r = info.rcMonitor;
            return new MonitorRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, (info.dwFlags & 1) != 0, info.szDevice);
        }
        return new MonitorRect(0, 0, 1920, 1080, true, "");
    }

    // ---------------- 期望状态（SpeakerChannel 模式） ----------------

    readonly object _lifecycleLock = new();

    public void SetDesired(bool on)
    {
        // 生命周期锁：SetDesired 可从 UI 线程与控制读线程并发到达（ApplyConfig/user 事件），
        // 无锁交错（A 检查 desired 前 B 已换代）可造出"期望开但无线程"死态
        lock (_lifecycleLock)
        {
            SetDesiredLocked(on);
        }
    }

    private void SetDesiredLocked(bool on)
    {
        if (_desired == on) return;
        _desired = on;
        _generation++;   // 任何切换都换代：旧代数线程在下一轮检查点退出（防快速关-开双 RunLoop）
        if (on)
        {
            if (_running) return;
            // 先把虚拟屏恢复回桌面再起推流——StreamScreen 枚举时虚拟屏必须已在场，
            // 否则 pick 错位会把主屏画面推给手机。恢复伴随物理屏闪黑 ~1s（同步调用不冻 UI）。
            DisplayTopology.SnapshotIfVirtualPresent(OnLog);
            DisplayTopology.EnsureVirtualAttached(OnLog);
            RefreshMode("副屏开启");   // VDD 挂回桌面后读拓扑（扩展/镜像）
            _running = true;
            _worker = new Thread(RunLoop) { IsBackground = true, Name = "ScreenChannel" };
            _worker.Start();
            OnLog?.Invoke($"副屏通道：启动（{Port}）");
        }
        else
        {
            _running = false;
            try { _sock?.Close(); } catch { }
            _worker?.Interrupt();   // 打断重试 Sleep，缩短 Join 等待
            _worker?.Join(2000);
            _worker = null;
            _notifiedPending = false;
            ModeText = "";   // 副屏关=模式态清零
            OnLog?.Invoke("副屏通道：停止");
            // 推流已停（Duplication 释放完毕）→ 后台摘除虚拟屏路径（真拔线）。
            // 后台执行：摘除伴随闪黑，且不能反堵 SetDesired 调用方（UI/状态收敛路径）。
            var log = OnLog;
            Task.Run(() =>
            {
                // 竞态守卫：派发期间/执行瞬间用户又开了副屏则不摘（否则掐断刚建立的会话）。
                // 检查-执行间仍有毫秒级窗口，摘除动作在 DisplayTopology._lock 内串行，
                // 重开路径的 EnsureVirtualAttached 在其后执行时可恢复。
                if (_desired) return;
                DisplayTopology.SnapshotIfVirtualPresent(m => log?.Invoke(m));   // 摘除前必须有快照（恢复源）
                // stillWanted 在 DisplayTopology._lock 内最后复查，堵死检查-执行竞态窗
                DisplayTopology.DetachVirtualIfPresent(m => log?.Invoke(m), stillWanted: () => _desired);
            });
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
                _notifiedPending = false;   // 连接成功即复位提示去重（同一次 ON 会话内再次断流可再提示）
                OnLog?.Invoke("副屏通道：已连接手机");
                StreamScreen(socket);
            }
            catch (Exception e)
            {
                _retryCount++;
                if (_running && _desired && gen == _generation && (_retryCount == 1 || _retryCount % 10 == 0))
                    OnLog?.Invoke($"副屏通道：{e.Message}（已重试 {_retryCount} 次）");
                // 手机端副屏未就绪（DisplayActivity 未启动/授权缺失）→ 一次性可行动提示
                if (_running && _desired && gen == _generation && _retryCount == 3 && !_notifiedPending)
                {
                    _notifiedPending = true;
                    App.Notify("副屏等待手机端", "手机端副屏未就绪：请解锁手机（亮屏）并确认 PhoneLink 已授予“显示在其他应用上层”权限", warning: true);
                }
            }
            finally
            {
                // _connected 与 _sock 同守卫：旧代数线程不得覆写新一代的连接态
                //（误判未连接 → forward 治愈 remove 拆掉活跃会话）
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
            if (n <= 0) throw new IOException($"手机端未握手（{Port} 无监听或副屏未开启）");
            read += n;
        }
        if (!got.AsSpan().SequenceEqual(expect)) throw new IOException("副屏握手回执不符");
        socket.ReceiveTimeout = 0;
        return socket;
    }

    // ---------------- 推流主循环 ----------------

    void StreamScreen(Socket socket)
    {
        MediaFactory.MFStartup(true);
        try
        {
            StreamScreenInner(socket);
        }
        finally
        {
            MediaFactory.MFShutdown();   // 与 MFStartup 配对（引用计数式，不配对=重连计数只增）
        }
    }

    void StreamScreenInner(Socket socket)
    {
        // 选定显示器（全适配器拉平枚举——虚拟显示器驱动挂在独立适配器上，必须跨适配器找）
        using var outputs = EnumerateOutputs();
        if (outputs.Entries.Count == 0) throw new IOException("未找到可捕获的显示器");
        // 自动模式（-1）：每次会话新鲜解析虚拟屏索引（拓扑切换后枚举顺序会重排）；
        // 显式选择=固定索引
        int pick = DisplayIndex < 0 ? FindVirtualDisplayIndex() : DisplayIndex;
        if (pick < 0 || pick >= outputs.Entries.Count) pick = 0;
        var chosenEntry = outputs.Entries[pick];
        var chosen = chosenEntry.Output;
        var adapter = chosenEntry.Adapter;
        OnLog?.Invoke($"副屏: 目标=显示器 {pick + 1}（适配器 {chosenEntry.AdapterIdx} {chosenEntry.AdapterDesc}{(chosenEntry.Virtual ? "，虚拟" : "")}）");
        // 消费端屏幕分辨率上报：手机/平板握手后发 "SCREEN WxH" 行，
        // 与 VDD 当前分辨率不同 → 调整虚拟屏并抛出重连（重连后抓新分辨率）。旧 APK 不发
        // 此行 → ReceiveTimeout 兜底视为无上报（默认 1080p 校正逻辑不变）。
        try
        {
            socket.ReceiveTimeout = 4000;
            var line = new System.Text.StringBuilder();
            var one = new byte[1];
            while (true)
            {
                int c = socket.Receive(one);
                if (c <= 0) break;
                char ch = (char)one[0];
                if (ch == '\n') break;
                if (ch != '\r') line.Append(ch);
            }
            var m2 = System.Text.RegularExpressions.Regex.Match(line.ToString(), @"SCREEN (\d+)x(\d+)");
            if (m2.Success && chosenEntry.Virtual)
            {
                int sw2 = Math.Min(int.Parse(m2.Groups[1].Value), MaxWidth);
                int sh2 = Math.Min(int.Parse(m2.Groups[2].Value), MaxHeight);
                var vrc = MonitorRectOf(chosenEntry.Output.Description.Monitor);
                if (vrc.Width > 0 && (vrc.Width != sw2 || vrc.Height != sh2))
                {
                    // 仅当虚拟屏确实切换成功才抛出重连刷新抓屏；驱动不支持该定制分辨率（如 -2）时
                    // 直接按当前虚拟屏分辨率开推，避免陷入 3 秒死循环重连。
                    if (EnsureVirtualResolution(pick, sw2, sh2))
                        throw new IOException($"VDD 分辨率已对齐消费端屏幕 {sw2}x{sh2}（重连生效）");
                }
            }
        }
        catch (SocketException) { }   // 读取超时=旧 APK 无上报行
        catch (IOException ex) when (ex.Message.Contains("重连")) { throw; }
        catch { }
        finally { try { socket.ReceiveTimeout = 0; } catch { } }   // 帧流读取无超时语义，必须清回
        // dup 可重建（ACCESS_LOST 自愈）：睡眠唤醒/锁屏/改分辨率/GPU 重置都会使 duplication 失效。
        IDXGIOutputDuplication? dup = null;
        try
        {
            var outDesc = chosen.Description;
            var monRect = MonitorRectOf(outDesc.Monitor);
            // 桌面坐标 = Duplication 输出分辨率。尺寸行必须在握手后立即发送——编码器初始化
            // 可达数秒，晚发会让手机端尺寸读取超时、误入帧解析断连。
            var dc = outDesc.DesktopCoordinates;
            int capW = dc.Right - dc.Left, capH = dc.Bottom - dc.Top;
            if (capW <= 0 || capH <= 0) throw new IOException("显示器分辨率读取失败");
            int encW = Math.Min(capW, MaxWidth) & ~1;
            int encH = Math.Min(capH, MaxHeight) & ~1;
            // 码率两档：≤1080p 40M；1440p+/平板原生分辨率 60M
            int bitrate = (encW * encH > 1920 * 1200) ? 60_000_000 : 40_000_000;
            OnLog?.Invoke($"副屏: 捕获显示器（{monRect.Width}×{monRect.Height}，编码 {encW}×{encH}，{bitrate / 1_000_000}Mbps）");
            socket.Send(System.Text.Encoding.ASCII.GetBytes($"{encW}x{encH}\n"));   // 尺寸行（\n 终止）

            using var device = CreateDevice(adapter);
            using var output1 = chosen.QueryInterface<IDXGIOutput1>();
            dup = output1.DuplicateOutput(device);
            double sx = (double)capW / encW, sy = (double)capH / encH;

            using var mft = CreateEncoderMFT();
            using var outType = ConfigureEncoder(mft, encW, encH, bitrate);
            using var evg = mft.QueryInterface<IMFMediaEventGenerator>();
            bool needInput = false, haveOutput = false;

            using var staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)capW, Height = (uint)capH, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read | CpuAccessFlags.Write,   // Read=转换采样，Write=光标合成
                BindFlags = BindFlags.None,
            });
            // 无光标底图（GPU 侧，随真实帧同步）：仅指针帧时 staging 从这里整帧还原——
            // 上一帧画进 staging 的光标必须先擦掉，否则连续移动会在画面上残留多枚指针。
            using var clean = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)capW, Height = (uint)capH, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.None,
            });
            var ctx = device.ImmediateContext;
            int inSize = encW * encH * 3 / 2;            // NV12 = Y(W*H) + UV(W*H/2)
            var nv12 = new byte[inSize];                  // 编码输入（复用；喂帧时拷入新 MF buffer）

            // 上一编码帧的光标状态（判"真静止"用）：无新内容且光标状态一致 → 跳过转换/编码。
            // 光标渲染不依赖 Duplication 指针事件——IddCx 虚拟屏（VDD）的 duplication 可能
            // 根本不投递仅指针帧，事件驱动重绘在那类输出上等于永不触发。
            bool frameHasCursor = false;
            int frameCurX = 0, frameCurY = 0;
            IntPtr frameCurHandle = IntPtr.Zero;
            int diagTick = 0;
            bool cursorDrawLogged = false;

            var frame = new OutduplFrameInfo();
            var sw = Stopwatch.StartNew();
            long nextDue = 0;
            long intervalUs = 1_000_000 / TargetFps;

            while (_running && _desired)
            {
                // 先除后乘（double 中转）：长会话 ticks*1e6 会在 ~10.7 天溢出 Int64
                long nowUs = (long)(sw.ElapsedTicks * (1_000_000.0 / Stopwatch.Frequency));
                if (nowUs < nextDue)
                {
                    int ms = (int)Math.Min((nextDue - nowUs) / 1000, 8);
                    if (ms > 0) Thread.Sleep(ms);
                    continue;
                }
                nextDue = Math.Max(nextDue + intervalUs, nowUs);   // 不积压（卡顿后追平）

                // 抓屏（非阻塞；成功则拷贝到 staging）。dup 非 null 不变量：
                // 进入循环前已创建，ACCESS_LOST 重建失败会抛出走重连，continue 时必已重生
                Result acq = dup!.AcquireNextFrame(0, out frame, out IDXGIResource? resource);
                if (acq.Code == unchecked((int)0x887A0026u))   // DXGI_ERROR_ACCESS_LOST
                {
                    OnLog?.Invoke("副屏: Duplication ACCESS_LOST（睡眠/锁屏/拓扑/驱动事件）——重建抓屏会话");
                    try { dup.Dispose(); } catch { }
                    dup = null;
                    bool reborn = false;
                    for (int retry = 0; retry < 10 && _running && _desired; retry++)
                    {
                        Thread.Sleep(300);
                        try { dup = output1.DuplicateOutput(device); reborn = true; break; }
                        catch { /* 系统切换未完成，退避重试 */ }
                    }
                    if (!reborn) throw new IOException("Duplication 重建失败（连续 10 次）");
                    continue;
                }
                bool contentChanged = false;
                if (acq.Success && resource != null)
                {
                    using (var tex = resource.QueryInterface<ID3D11Texture2D>())
                    {
                        ctx.CopyResource(staging, tex);
                        ctx.CopyResource(clean, tex);   // 同步无光标底图（供"内容静止光标动"还原）
                    }
                    resource.Dispose();
                    contentChanged = true;
                }
                if (acq.Success) dup.ReleaseFrame();   // 仅指针帧（resource=null）同样要释放
                // WAIT_TIMEOUT/仅指针帧=内容未变：是否重绘由下面的光标状态比对决定

                // 光标状态每拍读取（一次 P/Invoke；形状变更才重提取位图）。任一与上一编码帧
                // 不同即"动了"；不在本输出内时不比较位置/句柄——主屏动鼠标不得拖累本屏
                // 满帧转换+重编码。
                UpdateCursorInfo(dc.Left, dc.Top);
                bool show = _cursorVisible && CursorIntersects(capW, capH);
                bool cursorMoved = show != frameHasCursor
                    || (show && (_cursorX != frameCurX || _cursorY != frameCurY || _ci.hCursor != frameCurHandle));

                // 真静止 → 跳过 Map/转换/喂帧：解码端残留上一帧=静止画面，省去全屏像素
                // 转换与重编码（30fps 的主要 CPU 代价点）
                if (!contentChanged && !cursorMoved)
                {
                    PumpTransformEvents(evg, ref needInput, ref haveOutput);
                    if (haveOutput)
                    {
                        haveOutput = false;
                        DrainOutput(mft, evg, ref needInput, ref haveOutput, socket, nowUs, outType);
                    }
                    continue;
                }

                // 光标诊断（约每 10s 一行；首次入画单独一行）：GetCursorInfo 在应用进程内的真实读数
                if (++diagTick % 300 == 1 && _desired)
                    OnLog?.Invoke($"副屏: 光标诊断 flags=0x{_ci.flags:X} 句柄=0x{_ci.hCursor:X} 全局=({_ci.ptScreenPos.X},{_ci.ptScreenPos.Y}) 本地=({_cursorX},{_cursorY}) 显示={show} 形状={_cursorBitmap?.Width ?? 0}x{_cursorBitmap?.Height ?? 0}");
                if (show && !cursorDrawLogged)
                {
                    cursorDrawLogged = true;
                    OnLog?.Invoke($"副屏: 光标首次入画 本地=({_cursorX},{_cursorY}) 热点=({_cursorBitmap!.HotX},{_cursorBitmap!.HotY})");
                }

                // 内容没变但光标动了 → 从 clean 还原无光标底图（擦掉上一帧画进 staging 的
                // 旧光标）再画新位置；内容变了 → staging 已被新帧覆盖（旧光标随之消失）。
                if (!contentChanged) ctx.CopyResource(staging, clean);
                if (show) DrawCursor(staging, ctx, capW, capH);
                frameHasCursor = show; frameCurX = _cursorX; frameCurY = _cursorY; frameCurHandle = _ci.hCursor;

                // 转换 → 事件泵驱动编码（needInput 时喂帧、haveOutput 时收取）
                ConvertBgraToNv12(staging, ctx, capW, capH, encW, encH, sx, sy, nv12);
                PumpTransformEvents(evg, ref needInput, ref haveOutput);
                if (needInput)
                {
                    needInput = false;
                    unsafe
                    {
                        fixed (byte* p = nv12)
                        using (var buf = MediaFactory.MFCreateMemoryBuffer(inSize))
                        using (var sample = MediaFactory.MFCreateSample())
                        {
                            buf.Lock(out IntPtr dst, out _, out _);
                            try { Buffer.MemoryCopy((void*)p, (void*)dst, (nuint)inSize, (nuint)inSize); }
                            finally { buf.Unlock(); }
                            buf.CurrentLength = inSize;
                            sample.AddBuffer(buf);
                            sample.SampleTime = nowUs * 10;
                            sample.SampleDuration = intervalUs * 10;
                            try { mft.ProcessInput(0, sample, 0); }
                            catch (Exception pinEx) { Log.Info($"副屏: ProcessInput 抛错 {pinEx.Message}"); }
                        }
                    }
                }
                if (haveOutput)
                {
                    haveOutput = false;
                    DrainOutput(mft, evg, ref needInput, ref haveOutput, socket, nowUs, outType);
                }
            }

            try { mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { }
        }
        finally { try { dup?.Dispose(); } catch { } }   // dup 可重建（ACCESS_LOST 自愈），退出时统一释放
    }

    /// <summary>收取编码器输出并逐访问单元发送（drain 循环：HaveOutput 可连续多个）。</summary>
    void DrainOutput(IMFTransform mft, IMFMediaEventGenerator evg, ref bool needInput, ref bool haveOutput,
        Socket socket, long nowUs, IMFMediaType outType)
    {
        int streamChanges = 0;
        bool draining = true;
        while (draining && _running && _desired)
        {
            draining = false;
            var ob = new OutputDataBuffer { StreamID = 0, Sample = null };
            Result st = mft.ProcessOutput((ProcessOutputFlags)0, 1, ref ob, out _);
            if (st.Failure)
            {
                if (st.Code == unchecked((int)0xC00D6D61))   // MF_E_TRANSFORM_STREAM_CHANGE
                {
                    // 输出类型被 MFT 变更，必须重设后 ProcessOutput 才会恢复出帧。部分核显
                    // 硬编 MFT 首次输出必发一次（主流桌面独显编码器不发，所以桌面机从未暴露）；
                    // 不处理=永不出帧，手机端停在"等待"。重设后立即重试；仍变更则由泵重新
                    // 事件驱动收敛（重协商可能清空输入队列、重新发 NeedInput）。
                    if (++streamChanges > 5) throw new IOException("输出格式反复变更（重设无效）");
                    mft.SetOutputType(0, outType, 0);
                    OnLog?.Invoke($"副屏: 输出格式变更→重设输出类型（{streamChanges}）");
                    PumpTransformEvents(evg, ref needInput, ref haveOutput);
                    draining = true;
                    continue;
                }
                if (st.Code != unchecked((int)0xC00D6D72))   // MF_E_TRANSFORM_NEED_MORE_INPUT 属常态
                    Log.Info($"副屏: ProcessOutput {st.Code:X8}");
                break;
            }
            using var outSample = ob.Sample;
            var au = outSample == null ? null : CollectSampleBytes(outSample);
            if (au != null && au.Length > 0)
                SendFrame(socket, nowUs, au);
            PumpTransformEvents(evg, ref needInput, ref haveOutput);
            draining = haveOutput;
        }
    }

    static ID3D11Device CreateDevice(IDXGIAdapter1 adapter)
    {
        D3D11.D3D11CreateDevice(adapter.NativePointer, DriverType.Unknown,
            DeviceCreationFlags.BgraSupport, null, out ID3D11Device? dev).CheckError();
        return dev!;
    }

    static string EncoderFriendlyName(IMFActivate act)
    {
        try { return act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute); }
        catch { return "unknown"; }
    }

    /// <summary>枚举全部 H.264 编码器 MFT：优先同步型（规避异步事件协议），无同步才取异步
    /// （异步需先解锁 TransformAsyncUnlock 再走 NeedInput/HaveOutput 事件泵）。</summary>
    IMFTransform CreateEncoderMFT()
    {
        var inReg = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = GuidNv12 };
        var outReg = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
        uint flags = (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagHardware |
                            EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagSortandfilter);
        MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, flags, inReg, outReg, out IntPtr buf, out uint count);
        if (count == 0 || buf == IntPtr.Zero) throw new IOException("本机无 H.264 编码器 MFT");
        try
        {
            IMFTransform? asyncPick = null;
            string asyncName = "";
            for (uint i = 0; i < count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(buf, (int)(i * IntPtr.Size));
                if (p == IntPtr.Zero) continue;
                using var act = new IMFActivate(p);
                string name = EncoderFriendlyName(act);
                bool isAsync = false;
                try { act.GetUInt32(TransformAttributeKeys.TransformAsync, out uint a); isAsync = a != 0; } catch { }
                OnLog?.Invoke($"副屏: 候选[{i}] {name}（{(isAsync ? "异步" : "同步")}）");
                var mft = act.ActivateObject<IMFTransform>();
                if (mft == null) continue;
                if (!isAsync)
                {
                    asyncPick?.Dispose();   // 命中同步型：已激活的异步候选先释放
                    return mft;
                }
                if (asyncPick == null) { asyncPick = mft; asyncName = name; }
                else mft.Dispose();
            }
            if (asyncPick != null)
            {
                OnLog?.Invoke($"副屏: 仅异步编码器可用（{asyncName}），解锁走事件协议");
                return asyncPick;
            }
            throw new IOException("H.264 编码器激活失败");
        }
        finally { Marshal.FreeCoTaskMem(buf); }
    }

    /// <summary>配置编码器（异步解锁+输出先于输入+流消息），返回已设置的输出类型——
    /// 存活期须覆盖整个编码会话：STREAM_CHANGE 重设输出类型时要用它。</summary>
    IMFMediaType ConfigureEncoder(IMFTransform mft, int w, int h, int bitrateBps)
    {
        OnLog?.Invoke("副屏: 编码器配置开始");
        // MS H264 Encoder MFT 是异步 MFT：必须解锁后走事件协议（NeedInput/HaveOutput），
        // 同步轮询模式会让输入队列卡死（MF_E_NOTACCEPTING 每帧抛、永无输出=手机端黑屏）
        try { mft.Attributes?.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u); }
        catch (Exception ex) { OnLog?.Invoke($"副屏: 异步解锁失败 {ex.Message}"); }
        // MS H264 Encoder MFT 怪癖：输出类型必须先于输入类型（输出未定时 SetInputType 抛 TYPE_NOT_SET）
        var outType = MediaFactory.MFCreateMediaType();
        try
        {
            outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrateBps);
            outType.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)w << 32) | (uint)h);
            outType.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)TargetFps << 32) | 1u);
            outType.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
            mft.SetOutputType(0, outType, 0);
        }
        catch { outType.Dispose(); throw; }
        OnLog?.Invoke("副屏: 输出类型(H264)已设置");
        using (var inType = MediaFactory.MFCreateMediaType())
        {
            inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            inType.Set(MediaTypeAttributeKeys.Subtype, GuidNv12);
            inType.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)w << 32) | (uint)h);
            inType.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)TargetFps << 32) | 1u);
            inType.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);   // Progressive（uint，int 会隐式转 double 非法）
            mft.SetInputType(0, inType, 0);
            OnLog?.Invoke("副屏: 输入类型(NV12)已设置");
        }
        mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        return outType;
    }

    /// <summary>收集一个输出样本的全部字节为一条 Annex-B 访问单元（MF H264 输出即 Annex-B）。</summary>
    static byte[]? CollectSampleBytes(IMFSample sample)
    {
        try
        {
            using IMFMediaBuffer? cont = sample.ConvertToContiguousBuffer();
            if (cont == null) return null;
            cont.Lock(out IntPtr p, out _, out int len);
            try
            {
                if (len <= 0) return null;
                var arr = new byte[len];
                Marshal.Copy(p, arr, 0, len);
                return arr;
            }
            finally { cont.Unlock(); }
        }
        catch { return null; }
    }

    byte[]? _sendBuf;   // 发送缓冲复用（25Mbps@24fps 平均 AU ~130KB，每帧 new 会打进 LOH）

    // ---------------- 光标合成（win32 GetCursorInfo → ARGB 缓存 → staging 直绘） ----------------
    // 不用 Duplication 指针元数据（Vortice 包装不可用+Acquire 窗口约束）：GetCursorInfo
    // 给全局屏幕坐标，减去本输出原点即局部坐标；指针位图经 Icon.ToBitmap 提取（GDI+ 自动
    // 处理 AND/XOR 掩码），按句柄缓存（形状变更才重取）。mono 反色光栅（I-beam）GDI+ 偶发
    // 退化纯黑——可接受（可见性优先于形状保真）。

    sealed record CursorBitmap(int Width, int Height, int HotX, int HotY, byte[] Argb);
    CursorBitmap? _cursorBitmap;          // 当前光标 ARGB（按句柄缓存，形状变更才重取）
    IntPtr _cachedCursorHandle;           // 已缓存位图的光标句柄
    bool _cursorVisible;                  // CURSOR_SHOWING 且在本输出范围内才绘
    int _cursorX, _cursorY;               // 光标在本输出内的局部坐标

    const uint CURSOR_SHOWING = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct CURSORINFO
    { public uint cbSize; public uint flags; public IntPtr hCursor; public System.Drawing.Point ptScreenPos; }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO
    { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    [DllImport("user32.dll", SetLastError = true)] static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr hCursor, out ICONINFO info);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
    // 输入桌面重绑（GetCursorInfo 中途恒败的修复，开源同款：锁屏/UAC 安全体/远程会话切换后
    // 线程仍挂在旧桌面句柄上，查询光标恒 false；重绑到当前输入桌面即恢复）
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr hDesktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr hDesktop);
    const uint DESKTOP_READOBJECTS = 0x0001;
    bool _cursorFailLogged;   // GetCursorInfo 失败只告警一次（每拍 30 次调用不能刷屏），恢复时记一行

    CURSORINFO _ci = new() { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };

    /// <summary>刷新光标可见性/局部坐标/位图缓存（每帧调用，热路径仅一次 P/Invoke+比较）。
    /// 读取可能中途开始恒败（线程挂旧桌面句柄的经典症状）先重绑输入桌面重试一次，仍败才放弃本拍。</summary>
    void UpdateCursorInfo(int originX, int originY)
    {
        // 本机 user32 的 GetCursorInfo 成功后会把 cbSize 清零——若只在字段初始化时设一次，
        // 第 2 次调用起恒 err=87（INVALID_PARAMETER）。cbSize 必须每次调用前重置。
        _ci.cbSize = (uint)Marshal.SizeOf<CURSORINFO>();
        if (!GetCursorInfo(ref _ci))
        {
            int err = Marshal.GetLastWin32Error();
            TryRebindInputDesktop();
            if (!GetCursorInfo(ref _ci))
            {
                if (!_cursorFailLogged)
                {
                    _cursorFailLogged = true;
                    OnLog?.Invoke($"副屏: 光标读取失败 err={err}（已试重绑输入桌面；恢复后自动继续）");
                }
                _cursorVisible = false;
                return;
            }
            if (_cursorFailLogged)
            {
                _cursorFailLogged = false;
                OnLog?.Invoke("副屏: 光标读取已恢复");
            }
        }
        _cursorVisible = (_ci.flags & CURSOR_SHOWING) != 0;
        _cursorX = _ci.ptScreenPos.X - originX;
        _cursorY = _ci.ptScreenPos.Y - originY;
        if (_ci.hCursor == _cachedCursorHandle && _cursorBitmap != null) return;
        _cachedCursorHandle = _ci.hCursor;
        _cursorBitmap = null;
        try
        {
            if (!GetIconInfo(_ci.hCursor, out var info)) return;
            try
            {
                using var icon = System.Drawing.Icon.FromHandle(_ci.hCursor);
                using var bmp = icon.ToBitmap();
                int w = bmp.Width, h = bmp.Height;
                var bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    var argb = new byte[w * h * 4];
                    Marshal.Copy(bd.Scan0, argb, 0, argb.Length);
                    _cursorBitmap = new CursorBitmap(w, h, info.xHotspot, info.yHotspot, argb);
                }
                finally { bmp.UnlockBits(bd); }
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
            }
        }
        catch { _cursorVisible = false; }
    }

    /// <summary>把当前线程重绑到输入桌面（GetCursorInfo/GetCursorPos 恒败时的修复动作）。
    /// 句柄即用即关——SetThreadDesktop 绑定的是桌面对象不是句柄存活。</summary>
    static void TryRebindInputDesktop()
    {
        try
        {
            var h = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (h == IntPtr.Zero) return;
            try { SetThreadDesktop(h); } finally { CloseDesktop(h); }
        }
        catch { }
    }

    /// <summary>光标图（含热点）是否与本输出相交。ptScreenPos 是热点位置而非图像左上角，
    /// 实际绘制区域要按热点偏移后判定；完全在界外时整帧可按静止跳过。</summary>
    bool CursorIntersects(int capW, int capH)
    {
        var bm = _cursorBitmap;
        if (bm == null) return false;
        int orgX = _cursorX - bm.HotX, orgY = _cursorY - bm.HotY;
        return orgX < capW && orgY < capH && orgX + bm.Width > 0 && orgY + bm.Height > 0;
    }

    /// <summary>把缓存的光标画进 staging。GDI+ LockBits 的 32bppArgb 内存字节序就是
    /// [B,G,R,A]（小端惯例，勿被格式名里的"Argb"骗）；目的 B8G8R8A8 纹理同为
    /// [B,G,R,A]，通道一一直接映射。成对换序会把 alpha 读到蓝色位——黑色箭头被当全透明
    /// 跳过、只剩白描边不可见。alpha 混合，越界行列裁剪。</summary>
    unsafe void DrawCursor(ID3D11Texture2D staging, ID3D11DeviceContext ctx, int capW, int capH)
    {
        var bm = _cursorBitmap!;
        var mapped = ctx.Map(staging, 0u, MapMode.ReadWrite, DMapFlags.None);
        try
        {
            fixed (byte* srcAll = bm.Argb)
            {
                byte* basePtr = (byte*)mapped.DataPointer;
                int stride = (int)mapped.RowPitch;
                int orgX = _cursorX - bm.HotX, orgY = _cursorY - bm.HotY;
                for (int row = 0; row < bm.Height; row++)
                {
                    int dy = orgY + row;
                    if (dy < 0 || dy >= capH) continue;
                    byte* dRow = basePtr + (nint)dy * stride;
                    for (int col = 0; col < bm.Width; col++)
                    {
                        int dx = orgX + col;
                        if (dx < 0 || dx >= capW) continue;
                        byte* s = srcAll + (nint)(row * bm.Width + col) * 4;
                        byte* d = dRow + (nint)dx * 4;
                        int a = s[3];   // 源与目的同为 [B,G,R,A]，直映射
                        if (a == 0) continue;
                        if (a >= 255) { d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; }
                        else
                        {
                            d[0] = (byte)((s[0] * a + d[0] * (255 - a) + 127) / 255);
                            d[1] = (byte)((s[1] * a + d[1] * (255 - a) + 127) / 255);
                            d[2] = (byte)((s[2] * a + d[2] * (255 - a) + 127) / 255);
                        }
                        d[3] = 255;
                    }
                }
            }
        }
        finally { ctx.Unmap(staging, 0u); }
    }

    void SendFrame(Socket socket, long ptsUs, byte[] au)
    {
        int total = 9 + au.Length;
        int len = 13 + au.Length;
        if (_sendBuf == null || _sendBuf.Length < len) _sendBuf = new byte[Math.Max(len, 1 << 20)];
        var buf = _sendBuf;
        buf[0] = (byte)(total >> 24); buf[1] = (byte)(total >> 16); buf[2] = (byte)(total >> 8); buf[3] = (byte)total;
        buf[4] = 5;   // type = 副屏 H.264
        for (int i = 0; i < 8; i++) buf[5 + i] = (byte)(ptsUs >> ((7 - i) * 8));
        au.CopyTo(buf, 13);
        socket.Send(buf, len, SocketFlags.None);
    }

    /// <summary>BGRA（staging Map）→ NV12：超 1080p 盒式降采样一步完成（BT.601 全范围整数系数）。</summary>
    unsafe void ConvertBgraToNv12(ID3D11Texture2D staging, ID3D11DeviceContext ctx,
        int capW, int capH, int W, int H, double sx, double sy, byte[] nv12)
    {
        var mapped = ctx.Map(staging, 0u, MapMode.Read, DMapFlags.None);
        try
        {
            fixed (byte* dst = nv12)
            {
                byte* yPlane = dst;
                byte* uvPlane = dst + (nint)W * H;
                byte* src = (byte*)mapped.DataPointer;
                int srcStride = (int)mapped.RowPitch;
                for (int y = 0; y < H; y++)
                {
                    int sy0 = (int)(y * sy);
                    int sy1 = Math.Max(sy0 + 1, Math.Min((int)((y + 1) * sy), capH));
                    byte* yRow = yPlane + (nint)y * W;
                    byte* uvRow = uvPlane + (nint)(y >> 1) * W;
                    bool evenRow = (y & 1) == 0;
                    for (int x = 0; x < W; x++)
                    {
                        int sx0 = (int)(x * sx);
                        int sx1 = Math.Max(sx0 + 1, Math.Min((int)((x + 1) * sx), capW));
                        long rs = 0, gs = 0, bs = 0, cnt = 0;
                        for (int yy = sy0; yy < sy1; yy++)
                        {
                            byte* row = src + (nint)yy * srcStride;
                            for (int xx = sx0; xx < sx1; xx++)
                            {
                                byte* p = row + (nint)xx * 4;
                                bs += p[0]; gs += p[1]; rs += p[2];
                                cnt++;
                            }
                        }
                        if (cnt == 0) cnt = 1;
                        int r = (int)(rs / cnt), g = (int)(gs / cnt), b = (int)(bs / cnt);
                        yRow[x] = (byte)((77 * r + 151 * g + 28 * b) >> 8);   // BT.601 全范围
                        if (evenRow && (x & 1) == 0)
                        {
                            uvRow[x] = (byte)(128 + ((-43 * r - 85 * g + 128 * b) >> 8));
                            uvRow[x + 1] = (byte)(128 + ((128 * r - 107 * g - 21 * b) >> 8));
                        }
                    }
                }
            }
        }
        finally { ctx.Unmap(staging, 0u); }
    }

    /// <summary>非阻塞泵异步 MFT 事件：NeedInput→可喂帧、HaveOutput→可收输出。
    /// GetEvent(1)=NO_WAIT；无事件（MF_E_NO_EVENTS_AVAILABLE 0xC00D3E80）静默返回；
    /// 其它异常上抛触发重连（吞掉=泵死后主循环静默空转、画面冻结但显示"已连接"）。</summary>
    void PumpTransformEvents(IMFMediaEventGenerator evg, ref bool needInput, ref bool haveOutput)
    {
        while (true)
        {
            IMFMediaEvent evt;
            try { evt = evg.GetEvent(1); }
            catch (SharpGenException ex) when (ex.ResultCode == unchecked((int)0xC00D3E80)) { return; }
            catch (Exception ex) { throw new IOException($"MFT 事件泵错误: {ex.Message}"); }
            using (evt)
            {
                var t = evt.EventType;
                if (t == MediaEventTypes.TransformNeedInput) needInput = true;
                else if (t == MediaEventTypes.TransformHaveOutput) haveOutput = true;
            }
        }
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SetDesired(false);
    }
}
