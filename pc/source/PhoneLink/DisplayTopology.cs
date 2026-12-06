using System.IO;
using System.Runtime.InteropServices;

namespace PhoneLink;

/// <summary>
/// Windows 显示拓扑（CCD API）封装：副屏"真拔线"。
/// MTT1337 等 VDD 的假显示器常驻扩展桌面 → 副屏关闭后幽灵屏残留，鼠标可滑入空屏区。
/// 本类把虚拟屏路径从活动拓扑剔除（=拔掉显示器，桌面收回物理屏）；开启时恢复最近一次
/// 含虚拟屏的拓扑快照（QueryDisplayConfig 全量 PATHS+MODES 原样回放）。
/// 行为基准（MTT1337/Win10 19045）：摘除/恢复 rc=0；摘除后 6s 内驱动不自动重插；
/// 切换 ~1s，物理屏闪黑一次。
/// </summary>
internal static class DisplayTopology
{
    // ---------------- P/Invoke（值取自本机 SDK 10.0.26100.0 wingdi.h，勿凭记忆改动） ----------------

    const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
    const uint QDC_ALL_PATHS = 0x1;
    const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x20;
    const uint SDC_APPLY = 0x80;
    const uint SDC_SAVE_TO_DATABASE = 0x200;
    const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
    const uint DISPLAYCONFIG_ROTATION_IDENTITY = 1;
    const uint DISPLAYCONFIG_SCALING_IDENTITY = 1;
    const uint DISPLAYCONFIG_PIXELFORMAT_32BPP = 1;
    const uint INVALID_IDX = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_2DREGION { public uint cx; public uint cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct POINTL { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_PATH_SOURCE_INFO
    { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId; public uint id; public uint modeInfoIdx;
        public uint outputTechnology; public uint rotation; public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate; public uint scanLineOrdering;
        public int targetMirrored; public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_PATH_INFO
    { public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo; public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo; public uint flags; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_SOURCE_MODE
    { public uint width; public uint height; public uint pixelFormat; public POINTL position; public uint inSize; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_TARGET_MODE
    {
        public ulong pixelRate; public DISPLAYCONFIG_RATIONAL hSyncFreq; public DISPLAYCONFIG_RATIONAL vSyncFreq;
        public DISPLAYCONFIG_2DREGION activeSize; public DISPLAYCONFIG_2DREGION totalSize;
        public uint videoStandard; public uint scanLineOrdering;
    }

    // 注意：本结构无 modeInfoIdx 字段（多写 4 字节即写入错位、校验必败），union 在 offset 16，sizeof=64
    [StructLayout(LayoutKind.Explicit, Pack = 4)]
    struct DISPLAYCONFIG_MODE_INFO
    {
        [FieldOffset(0)] public uint infoType;
        [FieldOffset(4)] public uint id;
        [FieldOffset(8)] public LUID adapterId;
        [FieldOffset(16)] public DISPLAYCONFIG_TARGET_MODE targetMode;
        [FieldOffset(16)] public DISPLAYCONFIG_SOURCE_MODE sourceMode;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    { public uint type; public uint size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string monitorDevicePath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)] public string edidManufactureId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)] public string edidProductCodeId;
    }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    // topologyId 实参必须 IntPtr.Zero：Win10 19045 实测非空指针在 ONLY_ACTIVE 查询下返回 87
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [In, Out] DISPLAYCONFIG_PATH_INFO[] paths, ref uint numModes, [In, Out] DISPLAYCONFIG_MODE_INFO[] modes, IntPtr topologyId);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint numPaths, [In] DISPLAYCONFIG_PATH_INFO[] paths, uint numModes, [In] DISPLAYCONFIG_MODE_INFO[] modes, uint flags);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME request);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME request);

    // ---------------- 状态 ----------------

    /// <summary>最近一次含虚拟屏的活动拓扑快照（恢复源）。跨多次开合复用；ON 时刷新。
    /// 同步落盘 %AppData%（内存态随进程生死——应用重启后靠磁盘快照回放；摘除会把 VDD
    /// 路径从拓扑数据库剪掉，从零挂载找不到非活动路径，快照回放是唯一恢复通道）。</summary>
    static DISPLAYCONFIG_PATH_INFO[]? _snapPaths;
    static DISPLAYCONFIG_MODE_INFO[]? _snapModes;
    static readonly object _lock = new();

    static readonly string SnapshotPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PhoneLink", "display-snapshot.bin");

    /// <summary>快照写盘（调用方已持 _lock 且刚更新内存快照）。尽力而为：失败只影响
    /// 应用重启后的首次恢复（回落从零挂载），不影响本次会话。</summary>
    static void PersistSnapshot()
    {
        try
        {
            var paths = _snapPaths!; var modes = _snapModes!;
            Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
            using var bw = new BinaryWriter(new FileStream(SnapshotPath, FileMode.Create, FileAccess.Write));
            bw.Write(paths.Length); bw.Write(modes.Length);
            bw.Write(StructsToBytes(paths)); bw.Write(StructsToBytes(modes));
        }
        catch { }
    }

    /// <summary>内存无快照时从磁盘读回。结构尺寸校验不过/读失败=false（调用方走从零挂载）。</summary>
    static bool TryLoadSnapshot(out DISPLAYCONFIG_PATH_INFO[]? paths, out DISPLAYCONFIG_MODE_INFO[]? modes)
    {
        paths = null; modes = null;
        try
        {
            if (!File.Exists(SnapshotPath)) return false;
            using var br = new BinaryReader(new FileStream(SnapshotPath, FileMode.Open, FileAccess.Read));
            int np = br.ReadInt32(), nm = br.ReadInt32();
            if (np <= 0 || nm <= 0 || np > 16 || nm > 64) return false;
            paths = BytesToStructs<DISPLAYCONFIG_PATH_INFO>(br.ReadBytes(np * Marshal.SizeOf<DISPLAYCONFIG_PATH_INFO>()));
            modes = BytesToStructs<DISPLAYCONFIG_MODE_INFO>(br.ReadBytes(nm * Marshal.SizeOf<DISPLAYCONFIG_MODE_INFO>()));
            return paths.Length == np && modes.Length == nm;
        }
        catch { paths = null; modes = null; return false; }
    }

    static byte[] StructsToBytes<T>(T[] arr) where T : struct
    {
        int sz = Marshal.SizeOf<T>();
        var bytes = new byte[sz * arr.Length];
        IntPtr p = Marshal.AllocHGlobal(sz);
        try
        {
            for (int i = 0; i < arr.Length; i++)
            {
                Marshal.StructureToPtr(arr[i], p, false);
                Marshal.Copy(p, bytes, i * sz, sz);
            }
        }
        finally { Marshal.FreeHGlobal(p); }
        return bytes;
    }

    static T[] BytesToStructs<T>(byte[] bytes) where T : struct
    {
        int sz = Marshal.SizeOf<T>();
        if (bytes.Length == 0 || bytes.Length % sz != 0) throw new IOException("快照尺寸不符");
        var arr = new T[bytes.Length / sz];
        IntPtr p = Marshal.AllocHGlobal(sz);
        try
        {
            for (int i = 0; i < arr.Length; i++)
            {
                Marshal.Copy(bytes, i * sz, p, sz);
                arr[i] = Marshal.PtrToStructure<T>(p)!;
            }
        }
        finally { Marshal.FreeHGlobal(p); }
        return arr;
    }

    const uint ApplyFlags = SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_SAVE_TO_DATABASE;

    // ---------------- 对外入口（ScreenChannel.SetDesired / 启动自愈调用） ----------------

    /// <summary>虚拟屏当前是否在活动拓扑里。查询失败按"不在"处理（返回 false）。</summary>
    public static bool VirtualPresent()
    {
        try
        {
            var (nP, _, paths, _) = QueryActive();
            for (int i = 0; i < nP; i++)
                if (ScreenChannel.IsVirtualGdiDisplay(GdiName(paths[i]))) return true;
        }
        catch { }
        return false;
    }

    /// <summary>副屏拓扑模式。</summary>
    public enum TopoMode { Unknown, Extend, Clone }

    /// <summary>读当前拓扑模式：扩展（VDD 独立桌面区域）或复制（VDD 镜像主屏）。
    /// 复制判定=targetMirrored 非零，或两个不同显示器 source 坐标与尺寸完全重合
    /// （跨适配器克隆在 CCD 的表现形态；扩展模式下各 source 占据互不重叠的桌面区域）。
    /// 虚拟屏不在场/查询失败=Unknown。</summary>
    public static TopoMode ReadMode()
    {
        try
        {
            var (nP, nM, paths, modes) = QueryActive();
            bool hasVirtual = false;
            for (int i = 0; i < nP; i++)
                if (ScreenChannel.IsVirtualGdiDisplay(GdiName(paths[i]))) { hasVirtual = true; break; }
            if (!hasVirtual) return TopoMode.Unknown;

            // 形态 1：target 镜像标志（同适配器克隆）
            for (int i = 0; i < nP; i++)
                if (paths[i].targetInfo.targetMirrored != 0) return TopoMode.Clone;

            // 形态 2：两个不同 GDI 显示器的 source 桌面坐标+尺寸完全重合（跨适配器克隆）。
            // 仅当重合对中含虚拟屏时才算克隆——两块真实屏被用户叠放在同位置属合法扩展配置，
            // 误判会无谓改写用户布局。
            var seen = new List<(string name, int x, int y, uint w, uint h, bool virt)>();
            for (int i = 0; i < nP; i++)
            {
                if (paths[i].sourceInfo.modeInfoIdx == INVALID_IDX) continue;
                var sm = modes[paths[i].sourceInfo.modeInfoIdx].sourceMode;
                string name;
                try { name = GdiName(paths[i]); } catch { continue; }
                bool virt = ScreenChannel.IsVirtualGdiDisplay(name);
                for (int j = 0; j < seen.Count; j++)
                    if (seen[j].name != name && seen[j].x == sm.position.x && seen[j].y == sm.position.y
                        && seen[j].w == sm.width && seen[j].h == sm.height
                        && (seen[j].virt || virt))
                        return TopoMode.Clone;
                seen.Add((name, sm.position.x, sm.position.y, sm.width, sm.height, virt));
            }
            return TopoMode.Extend;
        }
        catch { return TopoMode.Unknown; }
    }

    /// <summary>虚拟屏在场时保存当前活动拓扑快照（幂等，~毫秒级）。摘除前必须先调——
    /// 恢复全靠它；无快照的摘除会让虚拟屏再也无法回归。</summary>
    public static void SnapshotIfVirtualPresent(Action<string>? log)
    {
        try
        {
            var (nP, nM, paths, modes) = QueryActive();
            bool hasVirtual = false;
            for (int i = 0; i < nP; i++)
                if (ScreenChannel.IsVirtualGdiDisplay(GdiName(paths[i]))) { hasVirtual = true; break; }
            if (!hasVirtual) return;
            lock (_lock)
            {
                _snapPaths = paths[..(int)nP];
                _snapModes = modes[..(int)nM];
                PersistSnapshot();
            }
            log?.Invoke($"副屏: 拓扑快照已保存（{nP} 路径/{nM} 模式）");
        }
        catch (Exception ex)
        {
            log?.Invoke($"副屏: 拓扑快照失败 {ex.Message}");
        }
    }

    /// <summary>把虚拟屏路径从活动拓扑剔除（真拔线）。不在场=no-op。后台线程调用
    /// （拓扑应用伴随物理屏闪黑 ~1s）。失败仅记日志——退化为旧行为（幽灵屏残留），无副作用。
    /// stillWanted：锁内执行（SetDisplayConfig 前最后复查）；返回 true=期望已翻转回开，放弃摘除
    /// （堵死"检查通过→执行瞬间用户重开→刚恢复的虚拟屏被拔掉"的竞态窗）。</summary>
    public static void DetachVirtualIfPresent(Action<string>? log, Func<bool>? stillWanted = null)
    {
        lock (_lock)
        {
            try
            {
                var (nP, nM, paths, modes) = QueryActive();

                // 摘除前先补快照（启动自愈路径没有 ON 时点，恢复全靠这次快照）
                bool hasVirtual = false;
                for (int i = 0; i < nP; i++)
                    if (ScreenChannel.IsVirtualGdiDisplay(GdiName(paths[i]))) { hasVirtual = true; break; }
                if (!hasVirtual) return;
                if (stillWanted?.Invoke() == true)
                {
                    log?.Invoke("副屏: 期望已翻转回开，跳过虚拟屏摘除");
                    return;
                }
                _snapPaths = paths[..(int)nP];
                _snapModes = modes[..(int)nM];
                PersistSnapshot();

                // 过滤虚拟屏路径 + 重指 modeInfoIdx 到压缩后的模式数组
                var keptPaths = new List<DISPLAYCONFIG_PATH_INFO>();
                var keptModes = new List<DISPLAYCONFIG_MODE_INFO>();
                var remap = new Dictionary<uint, uint>();
                for (int i = 0; i < nP; i++)
                {
                    if (ScreenChannel.IsVirtualGdiDisplay(GdiName(paths[i]))) continue;
                    foreach (var idx in new[] { paths[i].sourceInfo.modeInfoIdx, paths[i].targetInfo.modeInfoIdx })
                        if (idx != INVALID_IDX && !remap.ContainsKey(idx))
                        {
                            remap[idx] = (uint)keptModes.Count;
                            keptModes.Add(modes[idx]);
                        }
                    keptPaths.Add(paths[i]);
                }
                var rebased = keptPaths.ToArray();
                for (int i = 0; i < rebased.Length; i++)
                {
                    if (rebased[i].sourceInfo.modeInfoIdx != INVALID_IDX)
                        rebased[i].sourceInfo.modeInfoIdx = remap[rebased[i].sourceInfo.modeInfoIdx];
                    if (rebased[i].targetInfo.modeInfoIdx != INVALID_IDX)
                        rebased[i].targetInfo.modeInfoIdx = remap[rebased[i].targetInfo.modeInfoIdx];
                }

                int rc = SetDisplayConfig((uint)rebased.Length, rebased, (uint)keptModes.Count, keptModes.ToArray(), ApplyFlags);
                if (rc == 0)
                {
                    ScreenChannel.InvalidateVirtualGdiCache();   // 拓扑变更后 \\.\DISPLAYn 重编号，缓存必须失效
                    log?.Invoke($"副屏: 虚拟屏已从桌面摘除（{rebased.Length} 路径保留，鼠标不再出界）");
                }
                else
                {
                    log?.Invoke($"副屏: 虚拟屏摘除失败 rc={rc}（保持旧拓扑）");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"副屏: 虚拟屏摘除异常 {ex.Message}");
            }
        }
    }

    /// <summary>镜像（Windows 新接显示器默认"复制"）→ 扩展：保留全部活动路径，把虚拟屏
    /// source 挪到桌面右缘、清 targetMirrored（镜像下副屏=纯观看，扩展才有独立画面），
    /// 副屏开启路径检测到 Clone 时调用。失败仅记日志（保持镜像语义，下次拓扑变更再试）。</summary>
    public static void ConvertCloneToExtendIfPresent(Action<string>? log)
    {
        lock (_lock)
        {
            try
            {
                var (nP, nM, paths, modes) = QueryActive();
                int vi = -1;
                int right = 0;
                for (int i = 0; i < nP; i++)
                {
                    if (paths[i].sourceInfo.modeInfoIdx == INVALID_IDX) continue;
                    var sm = modes[paths[i].sourceInfo.modeInfoIdx].sourceMode;
                    bool virt = ScreenChannel.IsVirtualGdiDisplay(GdiName(paths[i]));
                    if (virt) vi = i;
                    else right = Math.Max(right, sm.position.x + (int)sm.width);
                }
                if (vi < 0) { log?.Invoke("副屏: 镜像纠正跳过（虚拟路径不在活动拓扑）"); return; }

                if (paths[vi].sourceInfo.modeInfoIdx != INVALID_IDX)
                    modes[paths[vi].sourceInfo.modeInfoIdx].sourceMode.position = new POINTL { x = right, y = 0 };
                paths[vi].targetInfo.targetMirrored = 0;
                paths[vi].targetInfo.rotation = DISPLAYCONFIG_ROTATION_IDENTITY;
                paths[vi].targetInfo.scaling = DISPLAYCONFIG_SCALING_IDENTITY;

                int rc = SetDisplayConfig(nP, paths, nM, modes, ApplyFlags);
                if (rc == 0)
                {
                    ScreenChannel.InvalidateVirtualGdiCache();
                    log?.Invoke("副屏: 镜像拓扑已自动改为扩展（虚拟屏移至桌面右缘）");
                }
                else
                {
                    log?.Invoke($"副屏: 镜像→扩展失败 rc={rc}（保持镜像语义）");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"副屏: 镜像纠正异常 {ex.Message}");
            }
        }
    }

    /// <summary>恢复虚拟屏到拓扑（副屏开启路径）。已在场=no-op；有快照先回放（保留用户
    /// 上次的布局），无快照/回放跳过/回放失败一律走**从零挂载**兜底——快照是内存态，
    /// 重启即失，新装/重启后首次开副屏必须能不靠快照激活 VDD。同步调用（SetDisplayConfig 即时返回）。</summary>
    public static void EnsureVirtualAttached(Action<string>? log)
    {
        lock (_lock)
        {
            if (VirtualPresent()) return;
            bool attached = false;
            if (_snapPaths == null || _snapModes == null)
            {
                // 内存快照随进程死：应用重启（含覆盖安装后重开）后从磁盘回读。
                // 摘除已把 VDD 路径剪出拓扑数据库，从零挂载找不到非活动路径——
                // 磁盘快照回放是重启后唯一的恢复通道（同次开机内 source/target id 稳定）。
                if (TryLoadSnapshot(out var lp, out var lm))
                {
                    _snapPaths = lp; _snapModes = lm;
                    log?.Invoke($"副屏: 已从磁盘恢复拓扑快照（{lp!.Length} 路径）");
                }
            }
            if (_snapPaths != null && _snapModes != null)
                attached = ReplaySnapshot(log);
            if (!attached)
                AttachVirtualFromScratch(log);
        }
    }

    /// <summary>快照回放（全量 SetDisplayConfig，写库）。返回 true=已挂回。
    /// 副屏关闭期间用户新插的显示器不在快照里，当前路径数多于快照=拓扑已生长，
    /// 放弃回放（返回 false 转从零挂载——从零路径天然兼容拓扑生长）。</summary>
    static bool ReplaySnapshot(Action<string>? log)
    {
        try
        {
            var (nP, _, _, _) = QueryActive();
            if (nP > _snapPaths!.Length)
            {
                log?.Invoke($"副屏: 当前拓扑 {nP} 路径多于快照 {_snapPaths.Length}（副屏关闭期间拓扑有变更），转从零挂载");
                return false;
            }
            int rc = SetDisplayConfig((uint)_snapPaths.Length, _snapPaths, (uint)_snapModes!.Length, _snapModes, ApplyFlags);
            if (rc == 0)
            {
                ScreenChannel.InvalidateVirtualGdiCache();
                log?.Invoke("副屏: 虚拟屏已恢复到桌面（快照回放）");
                return true;
            }
            log?.Invoke($"副屏: 虚拟屏恢复失败 rc={rc}（转从零挂载）");
            return false;
        }
        catch (Exception ex)
        {
            log?.Invoke($"副屏: 虚拟屏恢复异常 {ex.Message}（转从零挂载）");
            return false;
        }
    }

    /// <summary>从零挂载：QDC_ALL_PATHS 全量枚举找到 VDD 的**非活动** target（监视器
    /// 设备路径含 EDID PnP ID "MTT1337"，与 ScreenChannel 在场判定同源），把它置活动并
    /// 以 contain 姿态接到现有桌面右缘（模式取驱动数据库首选，vdd_settings 1080p）。
    /// 现有活动路径原样保留——拓扑生长/快照丢失/新装机全兼容。</summary>
    static bool AttachVirtualFromScratch(Action<string>? log)
    {
        try
        {
            int r0 = GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out uint nAP, out uint nAM);
            if (r0 != 0) { log?.Invoke($"副屏: 全量拓扑查询失败 {r0}"); return false; }
            var allPaths = new DISPLAYCONFIG_PATH_INFO[nAP];
            var allModes = new DISPLAYCONFIG_MODE_INFO[nAM];
            uint ap = nAP, am = nAM;
            int rq = QueryDisplayConfig(QDC_ALL_PATHS, ref ap, allPaths, ref am, allModes, IntPtr.Zero);
            if (rq != 0) { log?.Invoke($"副屏: 全量拓扑查询失败 {rq}"); return false; }

            int vi = -1;
            for (int i = 0; i < ap; i++)
            {
                if (allPaths[i].sourceInfo.modeInfoIdx != INVALID_IDX) continue;   // 已活动路径
                try
                {
                    if (TargetMonitorPath(allPaths[i]).Contains("MTT1337", StringComparison.OrdinalIgnoreCase)) { vi = i; break; }
                }
                catch { }
            }
            if (vi < 0)
            {
                log?.Invoke("副屏: 全量拓扑未见 VDD 非活动路径（驱动未装/被禁用/EDID 不符）");
                return false;
            }

            var (nP, nM, actPaths, actModes) = QueryActive();

            // 现有桌面右缘：所有 source 的 x+width 最大值
            int right = 0;
            for (int i = 0; i < nP; i++)
            {
                if (actPaths[i].sourceInfo.modeInfoIdx == INVALID_IDX) continue;
                var sm = actModes[actPaths[i].sourceInfo.modeInfoIdx].sourceMode;
                right = Math.Max(right, sm.position.x + (int)sm.width);
            }

            var vsrc = allPaths[vi].sourceInfo;
            var vtgt = allPaths[vi].targetInfo;
            var tmode = vtgt.modeInfoIdx != INVALID_IDX ? allModes[vtgt.modeInfoIdx] : default;
            uint w = tmode.targetMode.activeSize.cx;
            uint h = tmode.targetMode.activeSize.cy;
            if (w == 0 || h == 0) { w = 1920; h = 1080; }

            var newPaths = new List<DISPLAYCONFIG_PATH_INFO>(actPaths);
            var newModes = new List<DISPLAYCONFIG_MODE_INFO>(actModes[..(int)nM]);

            uint srcIdx = (uint)newModes.Count;
            newModes.Add(new DISPLAYCONFIG_MODE_INFO
            {
                infoType = 1,   // DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE
                id = vsrc.id,
                adapterId = vtgt.adapterId,
                sourceMode = new DISPLAYCONFIG_SOURCE_MODE
                {
                    width = w,
                    height = h,
                    pixelFormat = DISPLAYCONFIG_PIXELFORMAT_32BPP,
                    position = new POINTL { x = right, y = 0 },
                },
            });
            uint tgtIdx = (uint)newModes.Count;
            newModes.Add(new DISPLAYCONFIG_MODE_INFO
            {
                infoType = 2,   // DISPLAYCONFIG_MODE_INFO_TYPE_TARGET
                id = vtgt.id,
                adapterId = vtgt.adapterId,
                targetMode = tmode.targetMode,
            });

            var vp = allPaths[vi];
            vp.sourceInfo = new DISPLAYCONFIG_PATH_SOURCE_INFO
            { adapterId = vtgt.adapterId, id = vsrc.id, modeInfoIdx = srcIdx, statusFlags = 0 };
            vp.targetInfo.modeInfoIdx = tgtIdx;
            vp.targetInfo.rotation = DISPLAYCONFIG_ROTATION_IDENTITY;
            vp.targetInfo.scaling = DISPLAYCONFIG_SCALING_IDENTITY;
            vp.targetInfo.targetMirrored = 0;
            vp.flags = 0;
            newPaths.Add(vp);

            int rc = SetDisplayConfig((uint)newPaths.Count, newPaths.ToArray(), (uint)newModes.Count, newModes.ToArray(), ApplyFlags);
            if (rc == 0)
            {
                ScreenChannel.InvalidateVirtualGdiCache();
                log?.Invoke($"副屏: 虚拟屏已现场激活（从零挂载 {w}×{h}，桌面右缘扩展）");
                return true;
            }
            log?.Invoke($"副屏: 从零挂载失败 rc={rc}");
            return false;
        }
        catch (Exception ex)
        {
            log?.Invoke($"副屏: 从零挂载异常 {ex.Message}");
            return false;
        }
    }

    // ---------------- 内部 ----------------

    static (uint nP, uint nM, DISPLAYCONFIG_PATH_INFO[] paths, DISPLAYCONFIG_MODE_INFO[] modes) QueryActive()
    {
        int r = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint nP, out uint nM);
        if (r != 0) throw new Exception($"GetDisplayConfigBufferSizes={r}");
        var paths = new DISPLAYCONFIG_PATH_INFO[nP];
        var modes = new DISPLAYCONFIG_MODE_INFO[nM];
        uint p = nP, m = nM;
        r = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref p, paths, ref m, modes, IntPtr.Zero);
        if (r != 0) throw new Exception($"QueryDisplayConfig={r}");
        return (p, m, paths, modes);
    }

    static string GdiName(DISPLAYCONFIG_PATH_INFO path)
    {
        var req = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
        req.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
        req.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>();
        req.header.adapterId = path.sourceInfo.adapterId;
        req.header.id = path.sourceInfo.id;
        int r = DisplayConfigGetDeviceInfo(ref req);
        if (r != 0) throw new Exception($"DisplayConfigGetDeviceInfo={r}");
        return req.viewGdiDeviceName;
    }

    /// <summary>target 的监视器设备路径（非活动 target 也有值，含 EDID 派生的 PnP 串，
    /// 如 "…DISPLAY#MTT1337#…"——从零挂载按它找到 VDD）。</summary>
    static string TargetMonitorPath(DISPLAYCONFIG_PATH_INFO path)
    {
        var req = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
        req.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
        req.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>();
        req.header.adapterId = path.targetInfo.adapterId;
        req.header.id = path.targetInfo.id;
        int r = DisplayConfigGetDeviceInfo(ref req);
        if (r != 0) throw new Exception($"TargetDeviceName={r}");
        return req.monitorDevicePath ?? "";
    }
}
