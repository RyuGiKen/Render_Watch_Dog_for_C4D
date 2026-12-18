using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RenderServerGui.Services
{
    /// <summary>
    /// 硬件占用探针：读取**设备级** CPU / GPU / 显存占用率（各折算为 0~100%，与任务管理器同口径）。
    ///
    /// 折算口径（实测校准，勿改）：
    ///   CPU  = PDH \Processor Information(_Total)\% Processor Utility   ← 任务管理器自 Win8 起显示的就是这支
    ///                                                                   （含睿频/功耗态折算，可超 100%，clamp）
    ///   GPU  = 主卡按"引擎类型"分组求和后取最大值                        ← 任务管理器算法；简单求和会虚高
    ///   显存 = PDH GPU Adapter Memory(*) 主卡已用 ÷ DXGI 专用容量        ← 整卡口径，clamp 0~100
    ///   主卡 = PDH 实例中出现、且 DXGI 专用容量最大的那块（影子适配器不出现在 PDH 实例里，天然被排除）
    ///
    /// 实测踩坑（2026-12-18，勿回退）：
    ///   ① 每轮采样必须重新 PdhCollectQueryData——速率型计数器（% Processor Utility / GPU 引擎利用率）
    ///      PDH 需要两次采集才能算出百分比；只采一次读不到值；
    ///   ② PdhGetFormattedCounterArray 缓冲区里的实例名是 ANSI 字符串，按 UTF-16 解会乱码、LUID 解析失败；
    ///   ③ DXGI_ADAPTER_DESC1 必须标 CharSet=Unicode，否则 .NET 按 ANSI 封送，容量/LUID 全读成 0；
    ///   ④ GPU Adapter Utilization 计数器不存在（添加返回 0xC0000BB8），整卡 GPU 利用率只能由
    ///      GPU Engine(*) 实例聚合；
    ///   ⑤ GPU 利用率不是所有实例简单求和（3D+Copy 并行引擎会重复叠加，实测虚高 1~10 个点），
    ///      正确算法 = 按(适配器, 引擎类型)分组求和后取最大值；CPU 不能用 % Processor Time（时间口径），
    ///      任务管理器用 % Processor Utility（工作量口径，含睿频），实测两者可差近一倍。
    ///
    /// 依赖：PDH（pdh.dll）+ DXGI（dxgi.dll），全部系统自带，零 NuGet、零管理员。
    /// 本类只采集折算，**不含任何判定逻辑**；某路读不到时返回 null（= Unavailable，调用方不参与判定）。
    /// </summary>
    public sealed class HardwareProbe : IDisposable
    {
        // ──────────────────────────── PDH interop ────────────────────────────

        private const uint PDH_FMT_DOUBLE = 0x00000200;
        private const uint PDH_MORE_DATA = 0x800007D2;

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string szDataSource, IntPtr dwUserData, out IntPtr phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr hQuery);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterArray(IntPtr hCounter, uint dwFormat, ref uint pcBufferSize, ref uint pcBufferItemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhRemoveCounter(IntPtr hCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr hQuery);

        /// <summary>PDH 格式化计数值（PDH_FMT_DOUBLE 用 DoubleValue 槽位）。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtValue
        {
            public uint CStatus;
            public double DoubleValue;
        }

        /// <summary>PDH 格式化计数数组元素：名称指针 + 数值（x64 下 24 字节，已实测）。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtItem
        {
            public IntPtr SzName;
            public PdhFmtValue Value;
        }

        // ──────────────────────────── DXGI interop（仅取显存容量）────────────────────────────

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiAdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public ulong DedicatedVideoMemory;
            public ulong DedicatedSystemMemory;
            public ulong SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int MakeWindowAssociation(IntPtr hwnd, uint flags);
            [PreserveSig] int GetWindowAssociation(out IntPtr hwnd);
            [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
            [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
            [PreserveSig] int EnumAdapters(uint index, out IntPtr adapter);
            [PreserveSig] int EnumAdapters1(uint index, out IntPtr adapter);
            [PreserveSig] int IsCurrent();
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
            [PreserveSig] int GetDesc(IntPtr pDesc);
            [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
            [PreserveSig] int GetDesc1(IntPtr pDesc);
        }

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

        // ──────────────────────────── 采样结果 ────────────────────────────

        /// <summary>单次采样结果（设备级：整机 CPU / 主 GPU 卡 / 主卡显存）。字段为 null 表示该路不可用。</summary>
        public sealed class Sample
        {
            /// <summary>整机 CPU 占用率 0~100（任务管理器"性能"页同款口径：% Processor Utility，clamp）。</summary>
            public double? CpuPercent;
            /// <summary>主 GPU 卡占用率 0~100（按引擎类型分组求和后取最大值，任务管理器算法）。</summary>
            public double? GpuPercent;
            /// <summary>主 GPU 卡显存占用率 0~100（整卡专用显存已用 ÷ 专用容量）。</summary>
            public double? MemPercent;
            /// <summary>主卡专用显存已用（字节）。</summary>
            public long? MemBytes;
            /// <summary>主卡专用显存容量（字节）。</summary>
            public long? MemCapacityBytes;
            /// <summary>诊断说明。</summary>
            public string Note = "";
        }

        // ──────────────────────────── 实例状态 ────────────────────────────

        private IntPtr _query = IntPtr.Zero;
        private IntPtr _ctrCpu = IntPtr.Zero;   // \Processor Information(_Total)\% Processor Utility（整机，任务管理器口径）
        private IntPtr _ctrGpu = IntPtr.Zero;   // \GPU Engine(*)\Utilization Percentage（全部实例，按引擎类型分组聚合）
        private IntPtr _ctrMem = IntPtr.Zero;   // \GPU Adapter Memory(*)\Dedicated Usage（整卡已用）
        private bool _primed;                   // 是否已完成首次采集（PDH 速率型计数器需两次采集）

        // DXGI 容量缓存：LUID → 专用显存字节；以及主卡 LUID（专用容量最大的物理卡）。
        // 静态共享：UI 采样线程与渲染工作线程可能各持一个探针实例，初始化加锁防并发重建。
        private static readonly object _capLock = new object();
        private static Dictionary<long, ulong> _capByLuid;
        private static bool _capLoaded;
        private static long _primaryLuid;

        // ──────────────────────────── 公开接口 ────────────────────────────

        /// <summary>采集一次（设备级，不依赖任何目标进程）。首次调用仅有基线，CPU/GPU 返回 null。</summary>
        public Sample TakeSample()
        {
            var s = new Sample();
            EnsureCounters();

            // 每轮必须重新采集：速率型计数器（% Processor Utility / GPU Engine 利用率）
            // PDH 需要两次采集才能算出百分比；只采一次会永远读不到有效值。
            if (_query != IntPtr.Zero) PdhCollectQueryData(_query);

            // ── ① CPU：整机占用率（PDH 单实例计数器，首次需丢弃基线）──
            if (_ctrCpu != IntPtr.Zero)
            {
                var items = ReadCounterArray(_ctrCpu);
                if (items != null && items.Count > 0)
                {
                    if (_primed) s.CpuPercent = Clamp(items[0].Value);
                }
                else s.Note += " cpu=n/a;";
            }
            else s.Note += " cpu=off;";

            // ── ② ③ GPU 利用率与显存：先读两个数组、确定主卡 LUID，再分别聚合 ──
            var gpuItems = _ctrGpu != IntPtr.Zero ? ReadCounterArray(_ctrGpu) : null;
            var memItems = _ctrMem != IntPtr.Zero ? ReadCounterArray(_ctrMem) : null;

            // 主卡 = PDH 实例中出现、且 DXGI 专用容量最大的那块。
            // 不用"DXGI 枚举顺序的第一个大卡"：影子适配器（同容量重复 LUID）可能排在真卡前面，
            // 而影子 LUID 在 PDH 实例里根本不出现，选中它会导致 GPU/显存永远读不到。
            var seenLuids = new List<long>();
            if (gpuItems != null) foreach (var kv in gpuItems) { long l = ParseLuidFromName(kv.Key); if (l != 0 && !seenLuids.Contains(l)) seenLuids.Add(l); }
            if (memItems != null) foreach (var kv in memItems) { long l = ParseLuidFromName(kv.Key); if (l != 0 && !seenLuids.Contains(l)) seenLuids.Add(l); }
            _primaryLuid = ResolvePrimaryLuid(seenLuids);

            // ── ② GPU：主卡按"引擎类型"分组求和后取最大（任务管理器算法）──
            if (_ctrGpu != IntPtr.Zero)
            {
                if (gpuItems != null)
                {
                    if (_primaryLuid == 0) s.Note += " gpu=no-primary;";
                    else
                    {
                        // (引擎类型 → 该类型在主卡上的利用率合计)；3D 76% + Copy 5% 取 76，不是 81
                        var byType = new Dictionary<string, double>();
                        foreach (var kv in gpuItems)
                        {
                            if (ParseLuidFromName(kv.Key) != _primaryLuid) continue;
                            string engType = ParseEngineType(kv.Key);
                            double cur; byType.TryGetValue(engType, out cur); byType[engType] = cur + kv.Value;
                        }
                        if (byType.Count > 0)
                        {
                            double best = 0;
                            foreach (var kv in byType) if (kv.Value > best) best = kv.Value;
                            if (_primed) s.GpuPercent = Clamp(best);
                        }
                        else s.Note += " gpu=no-primary;";
                    }
                }
                else s.Note += " gpu=n/a;";
            }
            else s.Note += " gpu=off;";

            // ── ③ 显存：主卡整卡专用显存已用 ÷ 专用容量 ──
            if (_ctrMem != IntPtr.Zero)
            {
                if (memItems != null && _primaryLuid != 0)
                {
                    LoadCapacitiesOnce();
                    ulong cap;
                    if (_capByLuid != null && _capByLuid.TryGetValue(_primaryLuid, out cap) && cap > 0)
                    {
                        foreach (var kv in memItems)
                        {
                            if (ParseLuidFromName(kv.Key) != _primaryLuid) continue;
                            s.MemBytes = (long)kv.Value;
                            s.MemCapacityBytes = (long)cap;
                            s.MemPercent = Clamp(kv.Value / cap * 100.0);
                        }
                    }
                    if (s.MemPercent == null) s.Note += " mem=n/a;";
                }
                else s.Note += " mem=n/a;";
            }
            else s.Note += " mem=off;";

            _primed = true;
            return s;
        }

        /// <summary>释放 PDH 资源。</summary>
        public void Dispose()
        {
            if (_ctrCpu != IntPtr.Zero) { try { PdhRemoveCounter(_ctrCpu); } catch { } _ctrCpu = IntPtr.Zero; }
            if (_ctrGpu != IntPtr.Zero) { try { PdhRemoveCounter(_ctrGpu); } catch { } _ctrGpu = IntPtr.Zero; }
            if (_ctrMem != IntPtr.Zero) { try { PdhRemoveCounter(_ctrMem); } catch { } _ctrMem = IntPtr.Zero; }
            if (_query != IntPtr.Zero) { try { PdhCloseQuery(_query); } catch { } _query = IntPtr.Zero; }
            _primed = false;
        }

        // ──────────────────────────── 内部实现 ────────────────────────────

        /// <summary>建立设备级 PDH 计数器（只做一次）。任一计数器添加失败则对应路停用（返回 null）。</summary>
        private void EnsureCounters()
        {
            if (_query != IntPtr.Zero) return;
            if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) return;

            // 整机 CPU：任务管理器自 Win8 起显示 % Processor Utility（工作量口径，含睿频/功耗态），
            // 不是 % Processor Time（时间口径）。Utility 可超 100%（睿频），读出后 clamp。
            if (PdhAddEnglishCounter(_query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _ctrCpu) != 0) _ctrCpu = IntPtr.Zero;
            // GPU 利用率：全部实例，读取时按 (主卡 LUID, 引擎类型) 分组求和取最大（通配符在读取时解析，无需重建）
            if (PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _ctrGpu) != 0) _ctrGpu = IntPtr.Zero;
            // 整卡显存已用：全部实例，按 LUID 归属主卡
            if (PdhAddEnglishCounter(_query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _ctrMem) != 0) _ctrMem = IntPtr.Zero;

            PdhCollectQueryData(_query);   // 预热一次建立基线（首次采样丢弃）
        }

        /// <summary>读取通配符计数器的全部实例值：实例名 → 数值。无实例或失败返回 null。</summary>
        private static List<KeyValuePair<string, double>> ReadCounterArray(IntPtr counter)
        {
            if (counter == IntPtr.Zero) return null;
            uint bufLen = 16384, count = 0;
            IntPtr buf = Marshal.AllocHGlobal((int)bufLen);
            try
            {
                uint st = PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE, ref bufLen, ref count, buf);
                if (st == PDH_MORE_DATA)
                {
                    // 缓冲区不够：PDH 已把所需字节数写回 bufLen，重新分配后重试一次
                    Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
                    if (bufLen == 0) return null;
                    buf = Marshal.AllocHGlobal((int)bufLen);
                    st = PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE, ref bufLen, ref count, buf);
                }
                if (st != 0) return null;

                var list = new List<KeyValuePair<string, double>>();
                int itemSize = Marshal.SizeOf(typeof(PdhFmtItem));
                for (int i = 0; i < count; i++)
                {
                    IntPtr ip = new IntPtr(buf.ToInt64() + (long)i * itemSize);
                    var item = (PdhFmtItem)Marshal.PtrToStructure(ip, typeof(PdhFmtItem));
                    if (item.Value.CStatus != 0) continue;   // 跳过无效项（如刚建的实例还没有第二个采样点）
                    string name = ReadInstanceName(item.SzName);
                    if (name != null) list.Add(new KeyValuePair<string, double>(name, item.Value.DoubleValue));
                }
                return list;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
        }

        /// <summary>
        /// 读取 PDH 返回的实例名。实测：PdhGetFormattedCounterArray 缓冲区里的名字是 ANSI 单字节字符串，
        /// 直接按 UTF-16 解会得到乱码、导致 LUID 解析失败；这里按字节形态自适应两种编码。
        /// </summary>
        private static string ReadInstanceName(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            byte b0 = Marshal.ReadByte(p, 0);
            if (b0 == 0) return null;
            bool unicode = Marshal.ReadByte(p, 1) == 0;   // "p\0i\0…" 形态即 UTF-16LE
            var sb = new System.Text.StringBuilder(64);
            if (unicode)
            {
                for (int i = 0; i < 256; i++)
                {
                    ushort ch = (ushort)(Marshal.ReadByte(p, i * 2) | (Marshal.ReadByte(p, i * 2 + 1) << 8));
                    if (ch == 0) break;
                    sb.Append((char)ch);
                }
            }
            else
            {
                for (int i = 0; i < 512; i++)
                {
                    byte b = Marshal.ReadByte(p, i);
                    if (b == 0) break;
                    sb.Append((char)b);
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>从 PDH 实例名解析 LUID（格式 luid_0x{high}_0x{low}），返回 64 位键；解析失败返回 0。</summary>
        private static long ParseLuidFromName(string instanceName)
        {
            if (string.IsNullOrEmpty(instanceName)) return 0;
            int i = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return 0;
            string rest = instanceName.Substring(i + 5);
            string[] parts = rest.Split('_');
            if (parts.Length < 2) return 0;
            uint high, low;
            if (!uint.TryParse(parts[0].Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out high)) return 0;
            if (!uint.TryParse(parts[1].Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out low)) return 0;
            return ((long)high << 32) | low;
        }

        /// <summary>从 GPU Engine 实例名解析引擎类型（engtype_ 之后的部分，如 3D / Copy / VideoDecode）；无则返回空串。</summary>
        private static string ParseEngineType(string instanceName)
        {
            if (string.IsNullOrEmpty(instanceName)) return "";
            int i = instanceName.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
            return i < 0 ? "" : instanceName.Substring(i + 8);
        }

        /// <summary>
        /// 从 PDH 实例中出现的 LUID 里确定主卡：专用显存容量最大者（容量来自 DXGI）。
        /// 影子适配器不出现在 PDH 实例里，因此天然被排除；都读不到容量时退化为第一个。
        /// </summary>
        private static long ResolvePrimaryLuid(List<long> visibleLuids)
        {
            if (visibleLuids == null || visibleLuids.Count == 0) return _primaryLuid;
            LoadCapacitiesOnce();
            long best = 0;
            ulong bestCap = 0;
            foreach (long l in visibleLuids)
            {
                ulong cap = 0;
                if (_capByLuid != null) _capByLuid.TryGetValue(l, out cap);
                if (best == 0 || cap > bestCap) { best = l; bestCap = cap; }
            }
            return best != 0 ? best : _primaryLuid;
        }

        /// <summary>一次性加载全部显卡的专用显存容量（LUID → 字节），并确定主卡 LUID（专用容量最大的物理卡）。</summary>
        private static void LoadCapacitiesOnce()
        {
            lock (_capLock)
            {
                if (_capLoaded) return;
                _capLoaded = true;
                _capByLuid = new Dictionary<long, ulong>();
                try
                {
                    var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                    IntPtr factoryPtr;
                    if (CreateDXGIFactory1(ref iid, out factoryPtr) != 0 || factoryPtr == IntPtr.Zero) return;
                    var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
                    int descSize = Marshal.SizeOf(typeof(DxgiAdapterDesc1));
                    for (uint i = 0; ; i++)
                    {
                        IntPtr ap;
                        if (factory.EnumAdapters1(i, out ap) != 0 || ap == IntPtr.Zero) break;
                        var adapter = (IDXGIAdapter1)Marshal.GetObjectForIUnknown(ap);
                        IntPtr dp = Marshal.AllocHGlobal(descSize);
                        try
                        {
                            if (adapter.GetDesc1(dp) == 0)
                            {
                                var d = (DxgiAdapterDesc1)Marshal.PtrToStructure(dp, typeof(DxgiAdapterDesc1));
                                if (d.DedicatedVideoMemory > 0)
                                {
                                    _capByLuid[d.AdapterLuid] = d.DedicatedVideoMemory;
                                    // 仅作兜底主卡（PDH 实例一个都看不到时才用到）；正常路径由 ResolvePrimaryLuid 决定
                                    if (_primaryLuid == 0 || d.DedicatedVideoMemory > _capByLuid[_primaryLuid])
                                        _primaryLuid = d.AdapterLuid;
                                }
                            }
                        }
                        finally { Marshal.FreeHGlobal(dp); }
                        Marshal.ReleaseComObject(adapter);
                        Marshal.Release(ap);
                    }
                    Marshal.ReleaseComObject(factory);
                    Marshal.Release(factoryPtr);
                }
                catch
                {
                    // DXGI 不可用 → _capByLuid 为空、主卡 LUID=0，GPU/显存路返回 null
                }
            }
        }

        private static double Clamp(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0;
            return v < 0 ? 0 : (v > 100 ? 100 : v);
        }
    }
}
