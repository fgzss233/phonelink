using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json.Nodes;

namespace PhoneLink;

/// <summary>
/// 内核协调器：持有 AdbLink + MergeClient + ControlClient + 喇叭/副屏通道，1 秒一拍——
/// ① 看门狗（按通道分治）：视频断流仅在"期望摄像头开"时判定、音频同理；双通道齐断 = App
///    死了 → 重启手机 App（指数退避 6→12→24→48→60s 封顶、永不放弃）；单通道断 = 先发恢复
///    命令（老手机端无命令支持时无回执、无害），连续 2 个退避窗口未恢复才升级重启。
///    期望=关的通道不参与判定——用户的"关闭"命令不会被自愈机制吃掉。
/// ② 期望状态模型：desired 持久化于 AppConfig（CameraOn/MicOn/TorchOn/LensId/RotateDegrees），
///    手机端 hello 后立即 sync 全量期望状态；收敛语义：重连时 hello.state 非脏字段按守卫
///    采纳手机端实际值、脏字段（断连期 PC 改过的）仍以 PC 收敛；在线期 user 事件即时同步、
///    state 持续不一致（5s 窗）兜底采纳 + 周期探针补丢包。
/// ③ 只读状态快照供 UI 轮询。UI 永远不进入数据路径。
/// </summary>
public sealed class LinkCore : IDisposable
{
    readonly AppConfig _cfg;
    public AdbLink Adb { get; } = new();
    public MergeClient Client { get; } = new();
    public ControlClient Control { get; } = new();
    /// <summary>PC→手机喇叭通道：生命周期由 SpeakerOn 期望驱动。</summary>
    public SpeakerChannel Speaker { get; } = new();
    /// <summary>副屏通道（54350）：PC 屏 → 手机硬解渲染（仅显示）。</summary>
    public ScreenChannel Screen { get; } = new();
    /// <summary>桌面共享源：抓 PC 主显示器（可框选区域）喂虚拟摄像头。构造器里初始化
    /// （字段初始化器不能引用实例成员 Client）。</summary>
    public DesktopVcamSource DesktopVcam { get; }
    readonly System.Threading.Timer _watchdog;
    DateTime _nextRestartUtc = DateTime.MinValue;
    int _backoffSec = 6;
    int _singleEsc;                       // 单通道恢复命令连续未生效次数
    DateTime _healGraceUtc = DateTime.MinValue;   // 意图辨别等待窗：窗内抑制该通道隧道治愈
    string _healGracePort = "";
    // 状态-期望持续不一致追踪：手机端本地改动且 user 事件被隧道换线竞态吞掉时，
    // 状态事件（应用健康才有）持续与期望相反——持续超过采纳窗口即采纳实际状态
    // （镜头切换空窗有守卫）。
    const int AdoptWindowSec = 5;
    DateTime _camMismatchUtc = DateTime.MinValue;
    bool _camMismatchActual;
    DateTime _micMismatchUtc = DateTime.MinValue;
    bool _micMismatchActual;
    DateTime _torchMismatchUtc = DateTime.MinValue;
    bool _torchMismatchActual;
    DateTime _rotMismatchUtc = DateTime.MinValue;
    int _rotMismatchActual;
    DateTime _lensMismatchUtc = DateTime.MinValue;
    string _lensMismatchActual = "";
    DateTime _lastLensChangeUtc = DateTime.MinValue;
    // 脏字段豁免：PC 断连期间改过的期望（Control 未连接时的 SetDesired*），
    // 重连快照优先采纳时跳过这些字段、仍以 PC 收敛
    readonly HashSet<string> _dirtyFields = new();
    // 周期状态探针：torch.set 同值 no-op，手机端无条件回全量快照（user 事件），
    // 隧道丢 user/state 事件时五字段+健康仍能周期性比对收敛
    const int ProbeIntervalSec = 5;
    int _probeTick;
    volatile bool _blackFrameActive;    // 黑帧已推（期望关/断流），恢复后自动被真实帧覆盖（看门狗线程读写；桌面共享关闭时 UI 线程复位）
    volatile bool _blackAfterDesktopShare;   // 桌面共享刚关闭：下一拍无条件压黑（见 UpdateBlackFrame）
    // 相机参数控制自门控（params.get 探针 ack ok=true 才置位；断连自动复位）
    public bool CameraControlSupported { get; private set; }
    int _paramProbeId = -1;
    bool _paramProbePending;
    DateTime _paramProbeSentUtc = DateTime.MinValue;
    // 采纳窗 defer 上限：镜头守卫等阻塞采纳的异常情况下，超过上限即放行恢复命令，避免看门狗无限顺延
    int _mismatchDefers;
    int? _battery;
    string _thermal = "";
    int _tempC = -1;   // 电池温度 °C（手机端随 battery 对象上报；-1=未上报/不可得）
    volatile int _manualBusy;             // 手动重连防重入

    // 手机端上报的实际状态（state 事件刷新；未上报时 UI 以期望值显示）
    string _lensListJson = "[]";

    /// <summary>截图保存目录（热键截图=排障取证工具）。</summary>
    public static string ShotDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhoneLink");

    /// <summary>手机端 hello 的镜头能力数组 JSON（UI 订阅刷新镜头卡文案）。</summary>
    public event Action<string>? LensesChanged;

    /// <summary>params.get 快照回包（zoom/exposure/focus_distance/resolution/fps/rotate），
    /// UI 订阅回填滑条初值。字段语义以手机端实现为协议权威。</summary>
    public event Action<System.Text.Json.Nodes.JsonObject>? ParamsReceived;

    public LinkCore(AppConfig cfg)
    {
        _cfg = cfg;
        DesktopVcam = new DesktopVcamSource(Client.Camera);   // 须在 Client 就绪后构造（共用其相机槽位）
        // 启动复位规则：PC 每次启动所有服务期望状态一律复位为关闭——配置文件里遗留的
        // 开关位不作为断电恢复源；复位后 ApplyConfig 全部按关执行，设备在线后 sync 亦
        // 全量下发关闭。用户手动开启后照常持久化，仅启动瞬间复位。
        _cfg.CameraOn = false;
        _cfg.MicOn = false;
        _cfg.SpeakerOn = false;
        _cfg.ScreenOn = false;
        _cfg.TorchOn = false;
        _cfg.Save();
        ApplyConfig(cfg);
        // 启动摘除上次会话崩溃残留的虚拟屏（拓扑里挂着但副屏期望=关）——先补快照
        // （快照=下次开启副屏的恢复源）再摘除。
        Task.Run(() =>
        {
            try
            {
                if (Screen.Desired) return;   // 竞态防护：自愈派发期间用户已开副屏则不摘
                DisplayTopology.SnapshotIfVirtualPresent(Log.Info);
                DisplayTopology.DetachVirtualIfPresent(Log.Info, stillWanted: () => Screen.Desired);
            }
            catch (Exception ex) { Log.Warn($"启动自愈失败: {ex.Message}"); }
        });
        Adb.OnLog += Log.Info;
        Client.OnLog += Log.Info;
        Control.OnLog += Log.Info;
        Control.OnHello += OnControlHello;
        Control.OnMessage += OnControlMessage;
        Control.AckReceived += OnControlAck;
        Speaker.OnLog += Log.Info;
        Screen.OnLog += Log.Info;
        ScreenChannel.OnLogStatic += Log.Info;   // 静态日志订阅：EnsureVirtualResolution 失败可见
        // 半死隧道治愈按端口/方向判定：仅该通道未连接时才允许 remove+re-add，
        // 避免治愈音频时误杀正在直播的视频通道（forward 与 reverse 各自接线）。
        Adb.ShouldHealPort = port => {
            // 意图辨别等待窗内不治愈该端口：手机端用户关闭通道会立刻断 TCP，此时治愈的
            // remove+re-add 会震断控制通道、吞掉同窗发出的 user 事件
            if (DateTime.UtcNow < _healGraceUtc && port == _healGracePort) return false;
            return port == _cfg.AudioPort.ToString() ? !Client.AudioConnected
                : port == _cfg.VideoPort.ToString() ? !Client.VideoConnected
                : !Control.Connected;
        };
        Adb.ShouldHealForwardPort = port => {
            if (DateTime.UtcNow < _healGraceUtc && port == _healGracePort) return false;
            return port == _cfg.SpeakerPort.ToString() ? !Speaker.Connected
                : !Screen.Connected;
        };
        _watchdog = new System.Threading.Timer(_ => WatchdogTick(), null, 1000, 1000);
        // 启动宽限 15s：等待手机端重连出帧，防看门狗首拍误杀健康 App
        _nextRestartUtc = DateTime.UtcNow.AddSeconds(15);
    }

    public void Start()
    {
        Client.Start();
        Control.Start();   // 手机端未部署时无连接，静默等待
        Speaker.SetDesired(_cfg.SpeakerOn);   // 期望关时零动作（旧 APK 无监听）
    }

    /// <summary>把配置写入内核（构造时与设置保存后调用）。监听端口、延迟参数、
    /// 设备匹配在各自重建周期生效；增益/镜像/限帧立即生效；已连接的控制通道全量重同步。</summary>
    public void ApplyConfig(AppConfig cfg)
    {
        Adb.PreferredSerial = string.IsNullOrWhiteSpace(cfg.PreferredSerial) ? null : cfg.PreferredSerial.Trim();
        Adb.MergePorts = new[] { cfg.AudioPort.ToString(), cfg.VideoPort.ToString(), cfg.ControlPort.ToString() };
        // 喇叭通道期望驱动一切（on→连接循环+forward 维护；off→整体停止无噪音）；
        // 采集来源=设置页喇叭输出设备（空=自动优先级链 CABLE-B→Steam→默认输出）。
        // 会话活动中换源：先停后启（换代重建采集链，新链按新源建端点）
        string spkDevBefore = Speaker.CaptureDeviceName;
        Speaker.CaptureDeviceName = string.IsNullOrWhiteSpace(cfg.SpeakerDeviceName) ? "" : cfg.SpeakerDeviceName.Trim();
        Speaker.Port = cfg.SpeakerPort;
        if (cfg.SpeakerOn && spkDevBefore != Speaker.CaptureDeviceName)
            Speaker.SetDesired(false);
        Speaker.SetDesired(cfg.SpeakerOn);
        // 副屏通道期望驱动（54350 forward 由 AdbLink.ForwardPorts 维护）
        Screen.DisplayIndex = cfg.ScreenDisplayIndex;   // -1=自动（每次会话新鲜解析虚拟屏，拓扑切换跟随）
        Screen.SetDesired(cfg.ScreenOn);
        Adb.ForwardPorts = (cfg.SpeakerOn || cfg.ScreenOn)
            ? new[] { cfg.SpeakerPort.ToString(), ScreenChannel.Port.ToString() }
            : Array.Empty<string>();
        Client.AudioPort = cfg.AudioPort;
        Client.VideoPort = cfg.VideoPort;
        Control.Port = cfg.ControlPort;
        Client.MaxVideoFps = cfg.MaxVideoFps;
        if (Client.Decoder is { } dec) dec.MaxVideoFps = cfg.MaxVideoFps;
        Client.Audio.TargetMs = cfg.LatencyTargetMs;
        Client.Audio.ExcessMs = cfg.LatencyExcessMs;
        Client.Audio.FloorMs = cfg.AudioFloorMs;
        Client.Audio.DeviceMatch = AudioPlayer.LockedDeviceMatch;   // 锁定 CABLE Input（直通 CABLE Output）
        Client.Audio.Gain = AudioPlayer.LockedMicGain;              // 锁定 2.0 倍增益
        SendSync();   // 设置保存后全量重同步（未连接时为无害空操作）
    }

    // ---------------- 期望状态（UI 调用；持久化 + 即时下发） ----------------

    /// <summary>摄像头生效值（空闲模式强制覆盖为关）。UI 预览黑屏/渲染门卫以此为准——
    /// 期望关=手机端硬件已释放，预览不得再显示任何帧。</summary>
    public bool CameraEffectiveOn => _cfg.CameraOn;

    public void SetDesiredCamera(bool on)
    {
        if (_cfg.CameraOn == on) return;
        // 互斥：摄像头与桌面共享不同时开——虚拟摄像头画面源只能有一个（开相机自动关共享）
        if (on && _desktopVcamOn) SetDesktopVcam(false);
        _cfg.CameraOn = on;
        MarkDirtyIfDisconnected("camera");
        _cfg.Save();
        Log.Info($"期望状态：摄像头{(on ? "开" : "关（手机端释放摄像头，预览直接黑屏）")}");
        SendSync();
    }

    public void SetDesiredMic(bool on)
    {
        if (_cfg.MicOn == on) return;
        // 麦克风与喇叭可共存：声学回环由手机端治理栈兜底（通信模式 + 残留回声压制），PC 侧不互踢。
        // 麦克风关=彻底停采（手机端已无音频流）→ 释放 PC 播放链；开时下次音频帧自动重建
        if (!on) Client.Audio.Reset();
        _cfg.MicOn = on;
        MarkDirtyIfDisconnected("mic");
        _cfg.Save();
        Log.Info($"期望状态：麦克风{(on ? "开" : "关（手机端彻底停采）")}");
        SendSync();
    }

    public void SetDesiredTorch(bool on)
    {
        if (_cfg.TorchOn == on) return;
        _cfg.TorchOn = on;
        MarkDirtyIfDisconnected("torch");
        _cfg.Save();
        Log.Info($"期望状态：闪光灯{(on ? "亮" : "灭")}");
        SendSync();
    }

    public void SetDesiredLens(string id)
    {
        id = string.IsNullOrWhiteSpace(id) ? "back" : id.Trim();
        if (_cfg.LensId == id) return;   // 等值先返回：仅真实镜头变更才武装空窗守卫
        _lastLensChangeUtc = DateTime.UtcNow;   // 镜头切换空窗守卫：状态=停的瞬态不得触发意图采纳
        _cfg.LensId = id;
        MarkDirtyIfDisconnected("lens");
        _cfg.Save();
        Log.Info($"期望状态：镜头切换为 {id}");
        SendSync();
    }

    /// <summary>全量同步期望状态（生效值）给手机端（camera/mic/speaker/torch/lens/rotate）。</summary>
    void SendSync()
    {
        var msg = new JsonObject
        {
            ["v"] = 1,
            ["cmd"] = "sync",
            ["camera"] = _cfg.CameraOn,
            ["mic"] = _cfg.MicOn,
            ["speaker"] = _cfg.SpeakerOn,
            ["torch"] = _cfg.TorchOn,
            ["lens"] = string.IsNullOrWhiteSpace(_cfg.LensId) ? "back" : _cfg.LensId,
            ["rotate"] = NormalizeRotate(_cfg.RotateDegrees),
        };
        Control.Send(msg);
    }

    void OnControlHello(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node?["hello"] is not JsonObject hello) return;
            // PC 启动默认副屏关——清除手机端可能残留的上一会话 DisplayActivity
            if (!_cfg.ScreenOn)
                Control.Send(new JsonObject { ["v"] = 1, ["cmd"] = "screen.stop" });
            if (hello["lens"] is JsonArray arr)
            {
                _lensListJson = arr.ToJsonString();
                Log.Info($"控制通道能力上报：{arr.Count} 个镜头");
                LensesChanged?.Invoke(_lensListJson);
            }

            // hello.state：手机端接入瞬间的全量快照。快照优先：非脏字段按守卫采纳
            // 手机端实际值；断连期 PC 改过的期望（脏字段）不采纳、仍以 PC 收敛。
            // 随后 SendSync 全量对齐。
            if (hello["state"] is JsonObject st)
            {
                AdoptHelloSnapshot(st);
            }

            SendSync();   // 手机端每次接入即对齐全量期望状态（状态收敛）
            // 副屏期望开但手机端会话不在（App 重启/断线）→ 重发 screen.start 恢复（幂等）
            if (Screen.Desired)
                SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = "screen.start" });
        }
        catch (Exception ex) { Log.Warn($"hello 解析失败: {ex.Message}"); }
    }

    /// <summary>JSON 字段安全解析：对 JsonObject 做 (bool?)/(int?) 强转会对非同型值抛
    /// InvalidOperationException，被外层 catch 吞掉后整条事件/整个 hello 处理被丢弃——
    /// 统一按真实类型取值，坏字段仅作 null 跳过。</summary>
    static bool? JBool(JsonNode? n) => n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    static int? JInt(JsonNode? n) => n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
    static string? JStr(JsonNode? n) => n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>重连快照优先：hello.state 与 PC 期望不一致时按守卫采纳手机端实际值——
    /// 脏字段（断连期 PC 改过的期望）豁免；镜头字段沿用 15s 切换守卫。麦/喇共存合法，
    /// 快照双开不做互斥规整；清空脏字段集合。</summary>
    void AdoptHelloSnapshot(JsonObject st)
    {
        var hc = JBool(st["camera"]);
        var hm = JBool(st["mic"]);
        var ht = JBool(st["torch"]);
        var hl = JStr(st["lens"]);
        var hr = JInt(st["rotate"]);
        Log.Info($"手机端接入状态：摄像头{(hc == true ? "开" : "关")} 麦克风{(hm == true ? "开" : "关")} " +
                 $"闪光灯{(ht == true ? "亮" : "灭")}{(hl != null ? $" 镜头{hl}" : "")}" +
                 $"{(hr.HasValue ? $" 旋转{NormalizeRotate(hr.Value)}°" : "")}");
        bool lensGuard = (DateTime.UtcNow - _lastLensChangeUtc).TotalSeconds <= 15;
        int adopted = 0;
        bool dirtyKept = false;
        bool micBefore = _cfg.MicOn;
        if (hc.HasValue && hc.Value != _cfg.CameraOn)
        {
            if (IsDirty("camera")) dirtyKept = true;
            else { _cfg.CameraOn = hc.Value; adopted++; Log.Info($"快照优先：摄像头采纳手机端实际值（{(hc.Value ? "开" : "关")}）"); }
        }
        if (hm.HasValue && hm.Value != _cfg.MicOn)
        {
            if (IsDirty("mic")) dirtyKept = true;
            else { _cfg.MicOn = hm.Value; adopted++; Log.Info($"快照优先：麦克风采纳手机端实际值（{(hm.Value ? "开" : "关")}）"); }
        }
        if (ht.HasValue && ht.Value != _cfg.TorchOn)
        {
            if (IsDirty("torch")) dirtyKept = true;
            else { _cfg.TorchOn = ht.Value; adopted++; Log.Info($"快照优先：闪光灯采纳手机端实际值（{(ht.Value ? "亮" : "灭")}）"); }
        }
        if (hl != null && !LensEquivalent(_cfg.LensId, hl))
        {
            if (IsDirty("lens") || lensGuard) dirtyKept = true;
            else
            {
                _cfg.LensId = hl.Trim();
                _lastLensChangeUtc = DateTime.UtcNow;   // 采纳即镜头变更：重新武装空窗守卫
                adopted++;
                Log.Info($"快照优先：镜头采纳手机端实际值（{hl}）");
            }
        }
        if (hr.HasValue && NormalizeRotate(hr.Value) != _cfg.RotateDegrees)
        {
            if (IsDirty("rotate")) dirtyKept = true;
            else { _cfg.RotateDegrees = NormalizeRotate(hr.Value); adopted++; Log.Info($"快照优先：旋转采纳手机端实际值（{NormalizeRotate(hr.Value)}°）"); }
        }
        if (dirtyKept) Log.Info("断连期 PC 改过的期望不采纳快照，仍以 PC 收敛");
        // 麦/喇共存合法：快照即使双开也不规整。快照不含 speaker 字段，
        // 喇叭期望恒由 PC 收敛。
        // 快照把麦克风从开采成关：对齐 SetDesiredMic(false) 的播放链释放语义
        if (_cfg.MicOn == false && micBefore == true) Client.Audio.Reset();
        if (adopted > 0) _cfg.Save();
        lock (_dirtyFields) _dirtyFields.Clear();
    }

    void OnControlMessage(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            var evt = JStr(node?["event"]);
            var camera = JBool(node?["camera"]);
            var mic = JBool(node?["mic"]);
            var torch = JBool(node?["torch"]);
            var lens = JStr(node?["lens"]);
            var rotate = JInt(node?["rotate"]);
            // 手机健康：battery={level:int,charging:bool} 对象（兼容旧手机端的 int 形态）、
            // thermal=int 枚举。
            // 缺字段保持现值（params 事件不带 battery，无条件写会把电量清成"—"闪烁）
            System.Text.Json.Nodes.JsonNode? bNode = node?["battery"] is System.Text.Json.Nodes.JsonObject bo2
                ? bo2["level"] : node?["battery"];
            if (JInt(bNode) is { } bVal) _battery = bVal;
            // 电池温度 °C（随 battery 对象携带；旧手机端缺失时保持 -1 走"温度 —"兜底）
            if (node?["battery"] is System.Text.Json.Nodes.JsonObject bo3 && JInt(bo3["tempC"]) is { } tc) _tempC = tc;
            if (JInt(node?["thermal"]) is { } t)
            {
                _thermal = t switch
                {
                    1 => "LIGHT", 2 => "MODERATE", 3 => "SEVERE", 4 => "CRITICAL", 5 => "EMERGENCY", 6 => "SHUTDOWN",
                    _ => "NONE",
                };
            }

            // params.get 快照回包（滑条初值回填；到达即证明 cam.param 支持）
            if (evt == "params")
            {
                if (node?["params"] is JsonObject p)
                {
                    if (!CameraControlSupported)
                    {
                        CameraControlSupported = true;
                        Log.Info("手机端相机参数控制已就绪（cam.param）");
                    }
                    ParamsReceived?.Invoke(p);
                }
                return;
            }

            // 手机端用户主动改动（原生按钮）：全量快照 → 更新期望状态。
            // SetDesired* 幂等（值相同即无操作），手机执行 PC 命令后的 user 回声不会再触发 sync，无循环。
            if (evt == "user")
            {
                var spkUser = JBool(node?["speaker"]);
                // 麦/喇共存合法：手机端可同时上报 mic=true+speaker=true，如实采纳
                bool changed = (camera.HasValue && _cfg.CameraOn != camera.Value)
                            || (mic.HasValue && _cfg.MicOn != mic.Value)
                            || (spkUser.HasValue && _cfg.SpeakerOn != spkUser.Value)
                            || (torch.HasValue && _cfg.TorchOn != torch.Value)
                            || (lens != null && !LensEquivalent(_cfg.LensId, lens))
                            || (rotate.HasValue && NormalizeRotate(rotate.Value) != _cfg.RotateDegrees);
                if (changed)
                {
                    Log.Info($"手机端用户改动：摄像头{(camera == true ? "开" : "关")} 麦克风{(mic == true ? "开" : "关")} " +
                             $"喇叭{(spkUser == true ? "开" : "关")} " +
                             $"闪光灯{(torch == true ? "亮" : "灭")}{(lens != null ? $" 镜头{lens}" : "")}" +
                             $"{(rotate.HasValue ? $" 旋转{NormalizeRotate(rotate.Value)}°" : "")}");
                    // 镜头切换重启空窗守卫：手机端切镜头时相机重启 1-2s，期间全量快照如实报
                    // camera=false——该窗口内的 user 事件 camera 字段（含周期探针的回包）
                    // 不得采纳，否则周期探针会在空窗内把"重启中"翻转成期望"关"、误停推流。
                    // 空窗后若仍不一致由 state 不一致采纳路径（5s 窗）收敛。
                    bool lensRestartGuard = (DateTime.UtcNow - _lastLensChangeUtc).TotalSeconds <= 15;
                    if (camera.HasValue && !lensRestartGuard) SetDesiredCamera(camera.Value);
                    if (mic.HasValue) SetDesiredMic(mic.Value);
                    if (torch.HasValue) SetDesiredTorch(torch.Value);
                    if (!string.IsNullOrWhiteSpace(lens)) SetDesiredLens(lens);
                    if (rotate.HasValue) SetDesiredRotate(rotate.Value);
                    if (spkUser.HasValue) SetDesiredSpeaker(spkUser.Value);   // 喇叭双向同步
                }
                // 副屏/控制手机不参与 changed 门：changed 是六项快照差集（camera/mic/speaker/torch/
                // lens/rotate），不含 screen/scrcpy——嵌在里面时静息态（六项全一致）整块跳过，
                // 手机端点副屏必须 PC 再点一次才出画面、"控制手机"卡恒失效。
                // 各自带相等守卫幂等无回声：PC 命令路径手机 userInitiated=false 不回发 user 事件，
                // PC 主动路径回声 screen:true==ScreenOn 被守卫挡；scrcpy 仅"控制手机"卡单字段事件携带。
                if (JBool(node?["screen"]) is { } scrUser && _cfg.ScreenOn != scrUser)
                {
                    Log.Info("手机端用户改动：副屏模式 " + (scrUser ? "开" : "关"));
                    SetDesiredScreen(scrUser);   // 副屏双向同步
                }
                if (JBool(node?["scrcpy"]) == true)
                {
                    Log.Info("手机端请求：控制手机（拉起 scrcpy）");
                    ScrcpyLauncher.Launch(Adb.Serial, m => Log.Info(m));
                }
                return;
            }

            // state 事件：正常仅显示。但若实际状态与期望持续相反（超过采纳窗 5s），说明是
            // 手机端本地改动且 user 事件已在隧道竞态中丢失——此刻以实际状态修正期望（镜头切换的
            // 瞬态 gap 由 _lastLensChangeUtc 守卫排除，不会污染 desired）
            if (evt == "state")
            {
                Log.Info($"手机端状态：摄像头{(camera == true ? "运行" : "停")} 麦克风{(mic == true ? "采集中" : "停")} " +
                         $"闪光灯{(torch == true ? "亮" : "灭")}{(lens != null ? $" 镜头{lens}" : "")}" +
                         $"{(rotate.HasValue ? $" 旋转{NormalizeRotate(rotate.Value)}°" : "")}");
                if (rotate.HasValue && NormalizeRotate(rotate.Value) != _cfg.RotateDegrees)
                {
                    if (_rotMismatchUtc == DateTime.MinValue || _rotMismatchActual != NormalizeRotate(rotate.Value))
                    {
                        _rotMismatchUtc = DateTime.UtcNow;
                        _rotMismatchActual = NormalizeRotate(rotate.Value);
                    }
                }
                else _rotMismatchUtc = DateTime.MinValue;
                if (camera.HasValue)
                {
                    if (camera.Value == _cfg.CameraOn) _camMismatchUtc = DateTime.MinValue;
                    else if (_camMismatchUtc == DateTime.MinValue || _camMismatchActual != camera.Value)
                    {
                        _camMismatchUtc = DateTime.UtcNow;
                        _camMismatchActual = camera.Value;
                    }
                }
                if (mic.HasValue)
                {
                    if (mic.Value == _cfg.MicOn) _micMismatchUtc = DateTime.MinValue;
                    else if (_micMismatchUtc == DateTime.MinValue || _micMismatchActual != mic.Value)
                    {
                        _micMismatchUtc = DateTime.UtcNow;
                        _micMismatchActual = mic.Value;
                    }
                }
                if (torch.HasValue)
                {
                    if (torch.Value == _cfg.TorchOn) _torchMismatchUtc = DateTime.MinValue;
                    else if (_torchMismatchUtc == DateTime.MinValue || _torchMismatchActual != torch.Value)
                    {
                        _torchMismatchUtc = DateTime.UtcNow;
                        _torchMismatchActual = torch.Value;
                    }
                }
                if (lens != null)
                {
                    if (LensEquivalent(_cfg.LensId, lens)) _lensMismatchUtc = DateTime.MinValue;
                    else if (_lensMismatchUtc == DateTime.MinValue || !LensEquivalent(_lensMismatchActual, lens))
                    {
                        _lensMismatchUtc = DateTime.UtcNow;
                        _lensMismatchActual = lens;
                    }
                }
            }
        }
        catch (Exception ex) { Log.Warn($"事件解析失败: {ex.Message}"); /* 不影响链路 */ }
    }

    /// <summary>长按旋转卡：把手机端当前角度存为默认角度（换镜头/推流启动回到此角度；点按旋转
    /// 为临时调整）。命令不带角度——以手机端当前实际角度为准（防 PC 期望漂移）；
    /// 反馈=手机 toast + PC 通知条（通知由调用方弹，此处只发命令+留痕）。</summary>
    public void SendRotateDefault()
    {
        SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = "rotate.default" });
        Log.Info($"已请求将手机端当前角度设为默认（PC 期望 {NormalizeRotate(_cfg.RotateDegrees)}°）");
    }

    /// <summary>换镜头动作卡：按 hello.lens 顺序循环切换（2 镜头=前后切换）；
    /// 列表未就绪时按 facing 兜底翻转。</summary>
    public void CycleLens()
    {
        try
        {
            var arr = System.Text.Json.JsonSerializer.Deserialize<LensEntry[]>(_lensListJson);
            if (arr is { Length: >= 2 })
            {
                int idx = Array.FindIndex(arr, e => LensEquivalent(_cfg.LensId, e.id) ||
                    string.Equals(_cfg.LensId, e.facing, StringComparison.OrdinalIgnoreCase));
                // idx=-1（列表里找不到当前镜头）时取第 2 项：取第 1 项会在多镜头机型上
                // 反复跳回第一颗打转
                var next = arr[idx < 0 ? 1 % arr.Length : (idx + 1) % arr.Length];
                SetDesiredLens(string.IsNullOrWhiteSpace(next.id) ? next.facing ?? "back" : next.id);
                return;
            }
        }
        catch { /* 列表未就绪或损坏按兜底 */ }
        SetDesiredLens(IsFrontDesired() ? "back" : "front");
    }

    /// <summary>换镜头卡状态字：当前镜头的朝向短名（前置/后置；列表未就绪回退 facing 解析）。</summary>
    public string LensStateLabel()
    {
        try
        {
            var arr = System.Text.Json.JsonSerializer.Deserialize<LensEntry[]>(_lensListJson);
            var hit = arr?.FirstOrDefault(e => LensEquivalent(_cfg.LensId, e.id) ||
                string.Equals(_cfg.LensId, e.facing, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                return string.Equals(hit.facing, "front", StringComparison.OrdinalIgnoreCase) ? "前置" : "后置";
        }
        catch { }
        return IsFrontDesired() ? "前置" : "后置";
    }

    bool IsFrontDesired()
    {
        try
        {
            var arr = System.Text.Json.JsonSerializer.Deserialize<LensEntry[]>(_lensListJson);
            var hit = arr?.FirstOrDefault(e => LensEquivalent(_cfg.LensId, e.id) ||
                string.Equals(_cfg.LensId, e.facing, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                return string.Equals(hit.facing, "front", StringComparison.OrdinalIgnoreCase);
        }
        catch { }
        return string.Equals(_cfg.LensId?.Trim(), "front", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>设置旋转期望（90° 量化）。手机端同步字段支持后即生效；当前 PC 端仅接收/展示。</summary>
    public void SetDesiredRotate(int degrees)
    {
        var norm = NormalizeRotate(degrees);
        if (_cfg.RotateDegrees == norm) return;
        _cfg.RotateDegrees = norm;
        MarkDirtyIfDisconnected("rotate");
        _cfg.Save();
        Log.Info($"期望状态：旋转 {norm}°");
        SendSync();
    }

    /// <summary>断连期间的改动记为脏字段：重连时手机快照不覆盖 PC 的这项期望。
    /// UI 线程写、控制读线程读清，须同锁。</summary>
    void MarkDirtyIfDisconnected(string field)
    {
        if (Control.Connected) return;
        lock (_dirtyFields) _dirtyFields.Add(field);
    }

    bool IsDirty(string field)
    {
        lock (_dirtyFields) return _dirtyFields.Contains(field);
    }

    /// <summary>归一到 0/90/180/270（AwayFromZero：225°→270° 而非银行家舍入的 180°）。</summary>
    static int NormalizeRotate(int degrees)
    {
        var norm = ((degrees % 360) + 360) % 360;
        return (int)(Math.Round(norm / 90.0, MidpointRounding.AwayFromZero) * 90) % 360;
    }

    // ---------------- toast ----------------

    /// <summary>截图成功后通知手机端（toast.show；旧手机端无此命令时静默放弃）。</summary>
    public void SendToast(string text)
    {
        SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = "toast.show", ["text"] = text });
    }

    void OnControlAck(int id, bool ok)
    {
        // params.get 探针回执 = 手机端支持 cam.param，启用参数面板
        if (id == _paramProbeId)
        {
            _paramProbePending = false;
            if (ok && !CameraControlSupported)
            {
                CameraControlSupported = true;
                Log.Info("手机端相机参数控制已就绪（cam.param）");
            }
        }
    }

    /// <summary>控制通道接入时调用——发 params.get 探针，回执 ok 即启用参数面板。</summary>
    public void ProbeCameraParams()
    {
        if (_paramProbePending || CameraControlSupported) return;
        _paramProbePending = true;
        _paramProbeSentUtc = DateTime.UtcNow;
        _paramProbeId = SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = "params.get" });
    }

    /// <summary>PC 音频外放到手机喇叭（独立 forward 通道，不依赖控制通道）。
    /// 统一走 ApplyConfig：Speaker.SetDesired + ForwardPorts 注入一次完成。</summary>
    public void SetDesiredSpeaker(bool on)
    {
        if (_cfg.SpeakerOn == on) return;
        // 麦/喇共存合法——回声治理见 SetDesiredMic 注释
        _cfg.SpeakerOn = on;
        MarkDirtyIfDisconnected("speaker");
        _cfg.Save();
        ApplyConfig(_cfg);
        Log.Info($"喇叭通道：{(on ? "开启（PC 声音外放到手机喇叭）" : "关闭")}");
    }

    /// <summary>副屏会话开关（期望状态持久化；on→下发 screen.start 拉起手机端 DisplayActivity
    /// 并启动 54350 推流；off→screen.stop 关闭）。控制通道断线时由 OnControlHello 重发恢复。</summary>
    public void SetDesiredScreen(bool on)
    {
        if (_cfg.ScreenOn == on) return;
        _cfg.ScreenOn = on;
        _cfg.Save();
        ApplyConfig(_cfg);
        Adb.RefreshNow();   // 54350 隧道立即建立（不等 3s tick，压副屏黑屏窗口期；后台执行）
        SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = on ? "screen.start" : "screen.stop" });
        Log.Info($"副屏：{(on ? "开启（手机屏作为延伸画面，仅显示）" : "关闭")}");
    }

    // ---------------- 桌面共享（PC 本地，会话级） ----------------

    bool _desktopVcamOn;   // 会话级：不持久化、启动恒关——对外画面变更不随重启自动复活

    /// <summary>桌面共享是否正接管虚拟摄像头（UI 卡片亮态回同步）。</summary>
    public bool DesktopVcamOn => _desktopVcamOn;

    /// <summary>桌面共享开关：on→抓屏线程接管虚拟摄像头（微信对方看到 PC 桌面/所选区域）；
    /// off→恢复手机相机画面。纯 PC 本地动作，无手机端命令、无协议变更。
    /// 与摄像头互斥：开启时自动关闭摄像头期望。</summary>
    public void SetDesktopVcam(bool on)
    {
        if (_desktopVcamOn == on) return;
        if (on && !Client.Camera.Available)
        {
            Log.Warn("桌面共享：虚拟摄像头不可用（UnityCapture 插件未加载/未注册），忽略开启");
            return;
        }
        // 互斥：开桌面共享自动关摄像头（与 SetDesiredCamera 对称；两边均有相等守卫无递归）
        if (on && _cfg.CameraOn) SetDesiredCamera(false);
        if (!on)
        {
            // 共享接管期间纹理里是桌面帧、心跳持续重发——关闭后必须压黑，否则对方一直看着最后一帧
            // 桌面。先置状态再停线程：停线程期间看门狗若先到，也只会压这一次。
            _blackFrameActive = false;
            _blackAfterDesktopShare = true;
        }
        _desktopVcamOn = on;
        DesktopVcam.SetDesired(on);
        Log.Info($"桌面共享：{(on ? "开启（微信对方将看到 PC 桌面/所选区域）" : "关闭（恢复手机相机画面）")}");
    }

    /// <summary>相机参数下发（cam.param {key,value}；未就绪时静默忽略）。</summary>
    public void SendCameraParam(string key, double value)
    {
        if (!CameraControlSupported) return;
        SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = "cam.param", ["key"] = key, ["value"] = value });
    }

    /// <summary>字符串型参数（分辨率/限帧）。</summary>
    public void SendCameraParam(string key, string value)
    {
        if (!CameraControlSupported) return;
        SendCommand(new JsonObject { ["v"] = 1, ["cmd"] = "cam.param", ["key"] = key, ["value"] = value });
    }

    /// <summary>黑帧维护：期望关、断流（连接在但超 2s 无帧）或通道断开（曾有流）时推一帧
    /// 纯黑替代冻结画面——微信对持续相同的冻结帧会反复重启采集图（绿屏闪烁的触发源之一）；
    /// 恢复推流后第一帧真实画面自动覆盖。状态翻转时只推一次。断流阈值独立 2s，
    /// 与看门狗超时解耦（黑帧求快、重启判定求稳）。预览窗同步黑屏（UpdateStatus 清空 Source）。</summary>
    void UpdateBlackFrame()
    {
        // 桌面共享接管期间挂起（SendBlackFrame 入口同闸）：此时纹理里是桌面帧
        if (Client.Camera.ExternalSourceActive) return;
        const int BlackFrameStallSec = 2;
        bool stalled = _cfg.CameraOn &&
            Client.VideoDataUtc != DateTime.MinValue &&
            (DateTime.UtcNow - Client.VideoDataUtc).TotalSeconds > BlackFrameStallSec;
        // VideoFrames 仅在重连握手时清零：断开期间保留上会话计数 = "曾有流"
        bool disconnected = Client.VideoFrames > 0 && !Client.VideoConnected;
        // 桌面共享刚关闭：无论相机通道状态如何都要压黑（心跳会一直重发最后一帧桌面）
        bool want = _blackAfterDesktopShare ||
                    ((Client.VideoConnected || disconnected) && (!_cfg.CameraOn || stalled || disconnected));
        if (want && !_blackFrameActive)
        {
            Client.Camera.SendBlackFrame();
            _blackFrameActive = true;
            Log.Info(_blackAfterDesktopShare ? "桌面共享已关闭：已推黑帧替代末帧桌面"
                : _cfg.CameraOn
                    ? (disconnected ? "视频通道断开：已推黑帧（虚拟摄像头输出黑屏，预览黑屏）"
                                    : "视频断流：已推黑帧替代冻结画面")
                    : "摄像头期望关：已推黑帧");
            _blackAfterDesktopShare = false;
        }
        else if (!want) _blackFrameActive = false;
    }

    // —— 镜头标识容忍：手机端上报可能是 "front"/"back"/裸物理 id/"1:3"，
    //    用 hello.lens 列表把两种表示归一到同一条目再比较，避免回声被误判为改动 ——

    sealed record LensEntry(string? id, string? facing);

    bool LensEquivalent(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        a = a.Trim(); b = b.Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(CanonicalLens(a), CanonicalLens(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把 "back"/"front"/裸 id 统一解析成 hello.lens 里的规范 id；列表未就绪或不匹配时原样返回。</summary>
    string CanonicalLens(string s)
    {
        try
        {
            var arr = System.Text.Json.JsonSerializer.Deserialize<LensEntry[]>(_lensListJson);
            if (arr != null)
                foreach (var e in arr)
                    if (e.id == s || string.Equals(e.facing, s, StringComparison.OrdinalIgnoreCase))
                        return e.id ?? s;
        }
        catch { /* 列表未就绪或损坏时按原串比较 */ }
        return s;
    }

    public StatusSnapshot Snapshot() => new()
    {
        DeviceOnline = Adb.DeviceOnline,
        AudioConnected = Client.AudioConnected,
        VideoConnected = Client.VideoConnected,
        VideoFps = Client.VideoFps,
        CameraAvailable = Client.Camera.Available,
        ControlConnected = Control.Connected,
        CameraOn = _cfg.CameraOn,
        MicOn = _cfg.MicOn,
        TorchOn = _cfg.TorchOn,
        Battery = _battery,
        Thermal = _thermal,
        TempC = _tempC,
    };

    void WatchdogTick()
    {
        try
        {
            UpdateBlackFrame();   // 期望关/断流时黑帧替代末帧
            // 控制通道断开 → 参数面板复位（重连后重新探针）
            // 同时清空 mismatch 追踪器：断连期间以旧实际值采纳会把断连前的状态标成脏字段，
            // 重连快照反而被拒绝——手机离线期的真实改动被永久吃掉。
            if (!Control.Connected)
            {
                CameraControlSupported = false;
                _paramProbePending = false;
                _camMismatchUtc = _micMismatchUtc = _torchMismatchUtc = DateTime.MinValue;
                _rotMismatchUtc = DateTime.MinValue;
                _lensMismatchUtc = DateTime.MinValue;
            }
            // 探针超时兜底：ack 丢失时复位 pending，允许下一轮重新探针（否则参数面板整连接期不可用）
            if (_paramProbePending && (DateTime.UtcNow - _paramProbeSentUtc).TotalSeconds > 5)
            {
                _paramProbePending = false;
                Log.Info("params.get 探针超时未回执，复位重试门");
            }
            AdoptPersistentMismatch(); Watchdog();
            // 周期状态探针——torch.set 同值 no-op，手机端对该命令无条件回全量快照，
            // 隧道丢 user/state 事件时五字段+健康仍可周期性比对。节流：断连不发。
            if (Control.Connected && ++_probeTick >= ProbeIntervalSec)
            {
                _probeTick = 0;
                SendCommand("torch.set", _cfg.TorchOn, warnOnNoAck: false);
            }
        }
        catch (Exception ex) { Log.Error($"内核: {ex.Message}"); }
    }

    /// <summary>状态-期望持续相反超过采纳窗口（且非镜头切换空窗）：手机端本地改动、
    /// user 事件已在隧道竞态中丢失——以手机实际状态修正期望。瞬态（镜头 gap）坚持
    /// 不到 5 秒不会误采纳。</summary>
    void AdoptPersistentMismatch()
    {
        if (!Control.Connected) return;   // 断连期不采纳（追踪器已随断连复位）
        var now = DateTime.UtcNow;
        bool lensGuard = (now - _lastLensChangeUtc).TotalSeconds <= 15;
        if (_camMismatchUtc != DateTime.MinValue && !lensGuard &&
            (now - _camMismatchUtc).TotalSeconds > AdoptWindowSec)
        {
            _camMismatchUtc = DateTime.MinValue;
            Log.Info($"手机端持续上报摄像头{(_camMismatchActual ? "开" : "停")}与期望不一致：采纳手机端实际状态");
            SetDesiredCamera(_camMismatchActual);
        }
        if (_micMismatchUtc != DateTime.MinValue &&
            (now - _micMismatchUtc).TotalSeconds > AdoptWindowSec)
        {
            _micMismatchUtc = DateTime.MinValue;
            Log.Info($"手机端持续上报麦克风{(_micMismatchActual ? "开" : "关")}与期望不一致：采纳手机端实际状态");
            SetDesiredMic(_micMismatchActual);
        }
        if (_torchMismatchUtc != DateTime.MinValue &&
            (now - _torchMismatchUtc).TotalSeconds > AdoptWindowSec)
        {
            _torchMismatchUtc = DateTime.MinValue;
            Log.Info($"手机端持续上报闪光灯{(_torchMismatchActual ? "亮" : "灭")}与期望不一致：采纳手机端实际状态");
            SetDesiredTorch(_torchMismatchActual);
        }
        if (_rotMismatchUtc != DateTime.MinValue &&
            (now - _rotMismatchUtc).TotalSeconds > AdoptWindowSec)
        {
            _rotMismatchUtc = DateTime.MinValue;
            Log.Info($"手机端持续上报旋转{_rotMismatchActual}°与期望不一致：采纳手机端实际状态");
            SetDesiredRotate(_rotMismatchActual);
        }
        if (_lensMismatchUtc != DateTime.MinValue && !lensGuard &&
            (now - _lensMismatchUtc).TotalSeconds > AdoptWindowSec)
        {
            _lensMismatchUtc = DateTime.MinValue;
            Log.Info($"手机端持续上报镜头{_lensMismatchActual}与期望不一致：采纳手机端实际状态");
            SetDesiredLens(_lensMismatchActual);
        }
    }

    /// <summary>某通道自其数据时间戳起是否断流超阈值（从未收到过数据也算断流）。</summary>
    bool StalledSince(DateTime utc) =>
        utc == DateTime.MinValue || (DateTime.UtcNow - utc).TotalSeconds > _cfg.WatchdogTimeoutSec;

    /// <summary>手动"立即重连"：重启手机 App。立即返回——adb 调用移交后台线程，
    /// UI（按钮/托盘/热键三入口）不被阻塞；看门狗门槛先立，防重叠 tick 再杀一次。</summary>
    public void ManualReconnect()
    {
        if (Interlocked.CompareExchange(ref _manualBusy, 1, 0) != 0) return;
        Log.Info("手动重连：重启手机端 App");
        _singleEsc = 0;
        _mismatchDefers = 0;
        _backoffSec = 6;
        _nextRestartUtc = DateTime.UtcNow.AddSeconds(6);
        _ = Task.Run(() =>
        {
            try { Adb.RestartPhoneApp(); }
            catch (Exception ex) { Log.Error($"手动重连失败: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _manualBusy, 0); }
        });
    }

    void Watchdog()
    {
        var now = DateTime.UtcNow;
        // 期望=关的通道不参与判定——用户的"关闭"命令不能被自愈机制吃掉
        bool videoStalled = _cfg.CameraOn && StalledSince(Client.VideoDataUtc);
        bool audioStalled = _cfg.MicOn && StalledSince(Client.AudioDataUtc);
        if (!videoStalled && !audioStalled)
        {
            _backoffSec = 6;
            _nextRestartUtc = DateTime.MinValue;
            _singleEsc = 0;
            _mismatchDefers = 0;
            return;
        }
        // 刚启动（尚无任何数据）也走这条路：自动亮屏拉起手机 App
        if (!_cfg.WatchdogEnabled) return;
        if (!Adb.DeviceOnline) return;
        if (now < _nextRestartUtc) return;

        if (videoStalled && audioStalled)
        {
            // 双通道齐断 = App 死了：重启（指数退避）。
            // 门槛必须先立再动手：RestartPhoneApp 阻塞 ~2s，Threading.Timer 回调可重入，
            // 事后设门槛的话重叠 tick 会在重启进行中再杀一次 App。
            Log.Info($"数据断流超 {_cfg.WatchdogTimeoutSec}s（视频/音频均无），重启手机 App（下次退避 {_backoffSec}s）");
            _nextRestartUtc = now.AddSeconds(_backoffSec);
            _backoffSec = Math.Min(_backoffSec * 2, 60);
            _singleEsc = 0;
            _mismatchDefers = 0;
            Adb.RestartPhoneApp();
        }
        else
        {
            // 单通道断流。控制通道在线的第一窗只等待：用户在手机端的关闭操作以 user 事件
            // （全量快照）先到、desired 随之翻转后本方法直接走健康路径；盲发恢复命令会与
            // 用户意图竞态——恢复命令已在途、user 事件随后才把 desired 改掉，手机端被强行
            // 拉回、PC 开关回跳。连续两窗仍断流才判定真故障恢复；
            // 控制通道不可用（旧手机端）走即时恢复节奏。
            bool controlLive = Control.Connected;
            if (controlLive && _singleEsc == 0)
            {
                Log.Info("单通道断流（控制通道在线）：先等一窗辨别用户操作还是真故障");
                _singleEsc = 1;
                _healGraceUtc = now.AddSeconds(_backoffSec);
                _healGracePort = videoStalled ? _cfg.VideoPort.ToString() : _cfg.AudioPort.ToString();
                _nextRestartUtc = now.AddSeconds(_backoffSec);
                return;
            }
            if (controlLive && _singleEsc == 1)
            {
                // 第二窗：发"状态探针"而非恢复命令。手机端对 torch.set 一律回全量快照
                // （notifyStreamState(userInitiated=true)，同值 no-op 也上报），快照携带的
                // camera/mic 实际值能把被隧道换线竞态吞掉的 user 事件意图补回来：
                // 若快照显示摄像头=关（用户关的），desired 翻转、健康路径接管，摄像头保持关；
                // 若显示=开（真故障），下一窗正常下发恢复命令。
                Log.Info("单通道断流：发状态探针（torch.set 同值），等手机端回全量快照辨别意图");
                SendCommand("torch.set", _cfg.TorchOn);
                _singleEsc = 2;
                _nextRestartUtc = now.AddSeconds(_backoffSec);
                return;
            }
            // 探针已回、状态-期望不一致正在累积：采纳将在 5 秒内发生，继续等待不恢复；
            // defer 设上限（镜头守卫等异常阻塞采纳时防看门狗无限顺延，超限放行恢复命令）
            bool mismatchPending = (videoStalled && _camMismatchUtc != DateTime.MinValue)
                                || (audioStalled && _micMismatchUtc != DateTime.MinValue);
            if (controlLive && mismatchPending && _mismatchDefers < 5)
            {
                _mismatchDefers++;
                _nextRestartUtc = now.AddSeconds(_backoffSec);
                return;
            }
            if (mismatchPending) Log.Info("采纳窗 defer 达上限，放行恢复命令");
            _mismatchDefers = 0;
            if (videoStalled) { Log.Info("视频断流（音频正常）：下发摄像头恢复命令"); SendCommand("camera.set", true); }
            if (audioStalled) { Log.Info("音频断流（视频正常）：下发麦克风恢复命令"); SendCommand("mic.set", true); }
            _singleEsc++;
            _nextRestartUtc = now.AddSeconds(_backoffSec);
            var escalateAt = controlLive ? 4 : 2;   // 在线时：等待窗+探针窗过后才恢复，再一窗未生效才重启
            if (_singleEsc >= escalateAt)
            {
                _singleEsc = 0;
                Log.Info("单通道恢复命令未生效，升级重启手机 App");
                _backoffSec = Math.Min(_backoffSec * 2, 60);
                _nextRestartUtc = now.AddSeconds(_backoffSec);
                Adb.RestartPhoneApp();
            }
        }
    }

    /// <summary>通用命令发送，返回命令 id（-1=未连接）。</summary>
    int SendCommand(JsonObject msg) => Control.Send(msg);

    void SendCommand(string cmd, bool on) => SendCommand(cmd, on, warnOnNoAck: true);

    /// <summary>warnOnNoAck=false 用于周期探针（同值 no-op，无回执属预期，不刷日志）。</summary>
    void SendCommand(string cmd, bool on, bool warnOnNoAck)
    {
        var msg = new JsonObject { ["v"] = 1, ["cmd"] = cmd, ["on"] = on };
        Control.Send(msg, warnOnNoAck);
    }

    /// <summary>截图：取最新一帧 JPEG，按当前镜像设置翻转后存入 图片\PhoneLink\。
    /// 返回文件路径；无可用帧返回 null。</summary>
    public string? SaveScreenshot()
    {
        // 32MB 缓冲按需分配+用完即释（截图低频操作，不常驻 LOH）
        var buf = new byte[32_000_000];
        if (!VideoDecoder.TryCopyLatestJpeg(buf, out var len)) return null;
        Directory.CreateDirectory(ShotDir);
        var path = Path.Combine(ShotDir, $"{DateTime.Now:yyyyMMdd_HHmmss}.jpg");
        using var ms = new MemoryStream(buf, 0, len, writable: false);
        using var bmp = new Bitmap(ms);
        var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, 90L);
        bmp.Save(path, enc, ep);
        Log.Info($"截图已保存: {path}");
        return path;
    }

    public void Dispose()
    {
        // 等待在途 watchdog 回调收尾（回调里可能还在跑阻塞的 adb 调用），最多 2.5s
        using var done = new ManualResetEvent(false);
        _watchdog.Dispose(done);
        done.WaitOne(2500);
        DesktopVcam.Dispose();   // 其抓屏线程使用 Client.Camera：必须先于 Client.Dispose 停线程
        Screen.Dispose();   // 停推流线程 + 解绑 DisplaySettingsChanged + 摘除虚拟屏（缺它=虚拟屏残留的根源）
        Control.Dispose();
        Speaker.Dispose();
        Client.Dispose();
        Adb.Dispose();
        ScreenChannel.OnLogStatic -= Log.Info;
    }
}
