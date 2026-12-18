using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RenderServerGui.Models;

namespace RenderServerGui.Services
{
    /// <summary>发现非本工具启动的同名渲染进程时的处理选择。</summary>
    public enum PreexistingChoice
    {
        /// <summary>停止本次调度，不动已有进程。</summary>
        Abort,
        /// <summary>杀掉这些进程树后再继续渲染。</summary>
        KillAndStart
    }

    /// <summary>
    /// 单帧/分块调度控制器，Cinema 4D 与 Commandline 严格共用同一段代码（差异只在 exe 与崩溃记录路径）。
    ///
    /// 分块模型（N=MaxChunkLength，≥1，执行时夹到任务范围；N=1 即单帧）：
    ///  · 任务启动时（无渲染进程、机器空载）一次目录枚举建立 FrameStateMap（0=范围外/1=未落定/2=已落定），
    ///    落定口径：存在·非空·距写入≥帧间冷却（沿用 CooldownSeconds，防孤儿进程写出的半成品被误认）。
    ///    运行期游标推进与块尾限位只查内存，不再逐帧 stat。
    ///  · 外层 WorkerLoop：单调游标 cursor 只前进。每轮先跳过表中"已落定"的帧，取块
    ///    [a,b]=[a, 下一个已落定帧之前，且 ≤ min(a+N-1,末)]。块尾收缩是必需的：C4D 的 -frame a b 1
    ///    是连续区间，越过已落定帧会覆盖重渲（浪费算力且可能损坏已有成品）。
    ///    成功→cursor=b+1 并整块置 2；失败→按块内实际产物结算状态表，再取块内首个未落定帧 newFirst：
    ///      newFirst>a 视为有进展，cursor=newFirst（重置焦点失败计数）；
    ///      newFirst==a 原地卡起点，焦点失败+1，达帧最大失败次数则跳过起点帧 cursor=a+1；
    ///    连续多块都"原地卡起点即失败"→ 熔断跳过当前任务、继续队列下一个。
    ///  · 内层 RunBlock：只观察这一个进程。启动后每"检查间隔"做一次块内目录枚举，
    ///    同时得到"存在且非空"帧数 written 与块内最新写入时刻：
    ///    written 齐且进程已退出→成功；written 齐、进程仍在且写入已静默≥帧间冷却→杀进程计成功；
    ///    written 齐但仍在写→继续轮询；已退出且只写了部分→有进展失败；
    ///    无进展判定：written 增加或块内产物 mtime 前进都会重置计时；
    ///    进程活着但持续无任何产物写入、超过"无进展超时"→ 首现记录、下一轮复查仍超时即杀；
    ///    已退出无产物/崩溃报告在时窗→异常计数+1，达"最大异常次数"→杀进程判异常失败；纯无响应只提示、异常清零、不杀。
    ///  · 任务收尾：复核表中"已落定"帧在磁盘上是否仍有有效产物，缺失只记告警（下次启动重新扫描并补渲）。
    ///
    /// 时间参数：轮询=检查间隔；"块结束→下次启动"之间按结束原因插入空载冷却：
    ///   自杀成功1s / 自然退出→帧间冷却+检查间隔(默认60+30=90s，散热，不得缩短) / 有进展→30s /
    ///   秒退·崩溃·无进展异常或跳帧→60s / 清残留→3s。此间无渲染进程，是真降温。
    ///   帧间冷却另用于启动扫描的历史产物判定与 SuccessKilled 写入静默期；无进展超时/崩溃时窗独立。
    /// 全部帧号/块端点均夹到 [StartFrame,EndFrame]。
    /// </summary>
    public class FrameRenderController : IRenderController
    {
        /// <summary>单块结束原因，用于决定"杀进程→下次启动"的空载间隔。</summary>
        private enum BlockOutcome
        {
            /// <summary>全落定且进程被我杀。</summary>
            SuccessKilled,
            /// <summary>全落定且进程已正常退出。</summary>
            SuccessExited,
            /// <summary>进程退出但仅部分落定（有前进）。</summary>
            FailedProgress,
            /// <summary>秒退/崩溃达最大异常被杀，或无进展超时复查后被杀。</summary>
            FailedAbnormal,
            /// <summary>用户停止或进程起不来。</summary>
            Abort
        }

        /// <summary>连续多少块"原地卡起点即失败"判为全局问题并熔断。</summary>
        private const int CircuitBreakerBlocks = 3;
        /// <summary>
        /// 强杀进程后到下次启动的空载秒数。C4D 2027 渲完不退出、只能强杀，强杀后实例清理
        /// 与单实例互斥释放需要几秒；实测间隔 1~2s 时约 1/3 概率下一个实例不建窗口不渲染，
        /// 放宽到 10s 后应大幅降低。
        /// </summary>
        private const int PostKillIdleSeconds = 10;
        /// <summary>清理残留进程后到首次启动的等待秒数。</summary>
        private const int PreexistingKillSeconds = 3;
        /// <summary>
        /// GUI 模式下进程启动后仍无主窗口的容忍秒数：C4D 正常启动约 30s 内建窗口（建窗口即开始渲染），
        /// 超过此时长仍无窗口 = 未进入渲染状态（被单实例吞掉/卡在初始化），直接判失败重试，
        /// 不用干等无进展超时。仅 Cinema 4D 模式使用；Commandline 无窗口，不适用。
        /// </summary>
        private const int NoWindowGraceSeconds = 90;

        /// <summary>
        /// 硬件判活阈值（%）：设备级 CPU/GPU/显存三路占用率都低于此值才算"未进入渲染状态"。
        /// 实测三态基线（渲染机）：CPU 渲 87% / GPU 渲 GPU 76%+显存 70% / 空载≈0~20%，50% 落在中间。
        /// </summary>
        private const int NoRenderThresholdPercent = 50;
        /// <summary>
        /// 硬件判活的进程活性门槛：采样间隔内进程 CPU 时间增量折算到"单核占比"低于此值才可能判空挂。
        /// 场景加载/建 BVH 期间进程在忙，但设备级占用在多线程机器上可能仍 &lt;50%（24 线程机上 4 线程加载=17%），
        /// 靠这条把"慢加载"从空挂里摘出去；卡在弹窗/授权框时进程 CPU 时间几乎不动（&lt;0.1% 单核）。
        /// </summary>
        private const double NoRenderProcBusyCoreFraction = 0.01;
        /// <summary>
        /// 硬件判活的启动宽限期（秒）：进程启动后这段时间内不做硬件判活，覆盖建窗与场景加载。
        /// 按约定必须大于 Max(帧间冷却, 检查间隔×2)，这里再补一个检查间隔余量（默认 60+30=90s，与无窗口宽限一致）。
        /// </summary>
        private static int NoRenderGraceSeconds(ModeProfile p)
        {
            return Math.Max(p.CooldownSeconds, p.FrameCheckIntervalSeconds * 2) + p.FrameCheckIntervalSeconds;
        }

        /// <summary>后台调度线程。</summary>
        private Thread _worker;
        /// <summary>停止请求标志，令所有可中断等待尽快返回。</summary>
        private volatile bool _stopRequested;
        /// <summary>本次运行的模式参数快照（全局参数）。</summary>
        private ModeProfile _p;
        /// <summary>当前正在执行的任务（逐帧参数从这里读）。</summary>
        private RenderTask _currentTask;
        /// <summary>当前任务的帧状态表（任务启动时建，运行期只查内存，块结束后增量更新）。</summary>
        private FrameStateMap _frameMap;

        /// <summary>控制器是否正在运行。</summary>
        public bool IsRunning { get; private set; }

        /// <summary>产生一条日志时触发。</summary>
        public event EventHandler<LogEntry> Log;
        /// <summary>运行状态变化时触发。</summary>
        public event EventHandler<RunnerStatus> StatusChanged;
        /// <summary>进度更新时触发。</summary>
        public event EventHandler<FrameProgressInfo> FrameProgressChanged;

        /// <summary>
        /// 发现非本工具启动的同名进程时回调 UI 询问（传入数量）。返回 Abort=停止队列 /
        /// KillAndStart=照杀并继续。UI 层应带 10 分钟倒计时，超时默认 KillAndStart；
        /// 为 null 时按"无回应"处理直接照杀（C4D 单例限制，不杀就无法渲染）。
        /// </summary>
        public Func<int, PreexistingChoice> PreexistingHandler { get; set; }

        /// <summary>
        /// 是否为带主窗口的 GUI 渲染（Cinema 4D.exe）。窗口类信号（无响应 / 无窗口卡死）
        /// 只对本模式生效；Commandline.exe 无界面、天生无窗口，一律不做窗口检测。
        /// </summary>
        public bool GuiMode { get; set; } = true;

        /// <summary>
        /// 本控制器启动过的渲染进程：PID → 启动时刻。单例清扫靠它区分"自己人/外人"。
        /// 必须连启动时刻一起记——PID 会被系统复用，只认 PID 会把用户后来开的同名
        /// 进程误判成我们的残留而误杀。进程退出后由清扫侧移出字典。
        /// </summary>
        private readonly Dictionary<int, DateTime> _launchedPids = new Dictionary<int, DateTime>();
        private readonly object _pidLock = new object();

        /// <summary>启动分块调度：打印参数概览并拉起后台线程。</summary>
        public void Start(ModeProfile profile)
        {
            if (IsRunning) return;

            _p = profile;
            _stopRequested = false;
            IsRunning = true;
            RaiseStatus(RunnerStatus.Running);

            var tasks = _p.Tasks;
            if (tasks == null || tasks.Count == 0)
            {
                LogError(Localizer.T("log.fr.noTasks", "任务列表为空，无法启动。"));
                Finish(RunnerStatus.Error);
                return;
            }

            LogInfo(Localizer.Tf("log.fr.startCmd", "分块渲染启动：{0}  共 {1} 个任务", _p.ExePath, tasks.Count));
            for (int i = 0; i < tasks.Count; i++)
            {
                var t = tasks[i];
                string timeoutText = t.FrameTimeoutSeconds > 0
                    ? t.FrameTimeoutSeconds + "s"
                    : Localizer.T("log.fr.timeoutOff", "不检测");
                LogInfo(Localizer.Tf("log.fr.taskBrief", "  {2}（{0}/{1}）分块≤{3}  超时{4}",
                    i + 1, tasks.Count, t.DisplayLabel, t.MaxChunkLength, timeoutText));
            }
            LogInfo(Localizer.Tf("log.fr.params", "全局：检查间隔 {0}s，帧间冷却 {1}s，最大异常 {2}，帧最大失败 {3}，失败{4}",
                _p.FrameCheckIntervalSeconds, _p.CooldownSeconds, _p.MaxAbnormalCount, _p.MaxFrameFailCount,
                _p.OnFail == OnFailBehaviour.Skip ? Localizer.T("log.fr.failSkip", "跳过") : Localizer.T("log.fr.failStop", "停止")));

            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "FrameRenderController" };
            _worker.Start();
        }

        /// <summary>请求停止调度（结束当前渲染进程后收尾）。</summary>
        public void Stop()
        {
            if (!IsRunning) return;
            _stopRequested = true;
            RaiseStatus(RunnerStatus.Stopping);
            LogInfo(Localizer.T("log.fr.stopping", "正在停止…（将结束当前渲染进程）"));
        }

        // ================= 外层：游标 + 分块推进 =================

        /// <summary>外层主循环：遍历任务列表，每个任务内单调游标逐块推进。</summary>
        private void WorkerLoop()
        {
            var tasks = _p.Tasks;
            int taskCount = tasks.Count;

            // 队列启动前：C4D 单例限制，确保无其他实例（非本工具的会弹窗询问，10 分钟超时默认照杀）
            if (!SweepAllLeftovers())
            {
                LogWarn(Localizer.T("log.fr.userStop", "用户选择停止，未启动渲染。"));
                Finish(RunnerStatus.Stopped);
                return;
            }

            RunnerStatus final = RunnerStatus.Stopped;

            try
            {
                for (int ti = 0; ti < taskCount && !_stopRequested; ti++)
                {
                    _currentTask = tasks[ti];

                    // 启动进程前：工程文件必须存在。路径错误/文件丢失/误删除时 C4D 会打开空工程
                    // 卡在非渲染状态（CPU/GPU 均低、显存不涨），此处直接跳过该任务并记日志
                    if (string.IsNullOrWhiteSpace(_currentTask.SceneFile) || !File.Exists(_currentTask.SceneFile))
                    {
                        LogWarn(Localizer.Tf("log.fr.sceneMissing", "工程文件不存在，跳过 {0}：{1}", _currentTask.DisplayLabel, _currentTask.SceneFile));
                        continue;
                    }

                    // 任务间冷却（第一个任务前不等待）
                    if (ti > 0 && _p.CooldownSeconds > 0)
                    {
                        LogInfo(Localizer.Tf("log.fr.taskCooldown", "任务间冷却 {0}s…", _p.CooldownSeconds));
                        if (!SleepIdle(_p.CooldownSeconds)) break;
                    }

                    LogInfo(Localizer.Tf("log.fr.taskStart", "═══ {0}（{1}/{2}）═══", _currentTask.DisplayLabel, ti + 1, taskCount));
                    bool taskOk = RunSingleTask(ti, taskCount);
                    if (!taskOk && final != RunnerStatus.Error)
                    {
                        // 熔断跳过当前任务，继续下一个
                        LogWarn(Localizer.Tf("log.fr.taskSkipped", "{0} 被跳过（熔断）。", _currentTask.DisplayLabel));
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Exception("worker", ex);
                LogError(Localizer.Tf("log.fr.exception", "调度异常终止: {0}", ex.Message));
                final = RunnerStatus.Error;
            }

            if (final != RunnerStatus.Error)
                LogInfo(Localizer.Tf("log.fr.allDone", "全部 {0} 个任务处理完毕。", taskCount));
            Finish(final);
        }

        /// <summary>
        /// 执行单个任务的分块渲染循环。返回 true=正常完成，false=熔断跳过。
        /// 支持不连续多帧：任务帧列表拆成若干连续段，段内按索引推进，
        /// 每个块映射回帧号后交给 C4D 的 -frame 参数（含 step）。
        /// </summary>
        private bool RunSingleTask(int taskIndex, int taskCount)
        {
            List<int> frames = _currentTask.GetFrames();
            int total = frames.Count;
            if (total <= 0)
            {
                LogError(Localizer.T("log.fr.noFrames", "结束帧小于起始帧，无帧可渲染。"));
                return true; // 不算熔断，直接跳过
            }

            // 任务启动、渲染进程尚未拉起、机器空载：一次目录枚举建立帧状态表（索引=帧列表位置）。
            _frameMap = new FrameStateMap(frames);
            _frameMap.Load(FrameScanner.ScanSettledStatesByFrames(_currentTask.OutputTemplate, frames, _p.CooldownSeconds));
            int settledAtStart = _frameMap.CountSettledAt(0, total - 1);
            FileLogger.Diag("task", "任务启动：" + _currentTask.DisplayLabel
                + "  工程=" + _currentTask.SceneFile
                + "  工程存在=" + File.Exists(_currentTask.SceneFile)
                + "  输出模板=" + _currentTask.OutputTemplate
                + "  输出目录存在=" + Directory.Exists(Path.GetDirectoryName(_currentTask.OutputTemplate))
                + "  帧数=" + total
                + "  分块=" + _currentTask.MaxChunkLength
                + "  超时=" + _currentTask.FrameTimeoutSeconds
                + "  已落定=" + settledAtStart);
            LogInfo(Localizer.Tf("log.fr.stateScan", "帧状态扫描：{0}/{1} 帧已落定，{2} 帧待渲。",
                settledAtStart, total, total - settledAtStart));

            int N = Math.Max(1, _currentTask.MaxChunkLength);
            int cursor = 0;                 // 帧列表索引
            int consecStall = 0;
            int preIdle = 0;

            while (cursor < total && !_stopRequested)
            {
                while (cursor < total && _frameMap.IsSettledAt(cursor)) cursor++;
                if (cursor >= total) break;

                int fa = cursor;
                // 块尾停在下一个已落定帧之前，避免覆盖重渲已有成品。
                int hi = Math.Min(total - 1, fa + N - 1);
                int fb = fa;
                while (fb < hi && !_frameMap.IsSettledAt(fb + 1)) fb++;
                int focusFail = 0;

                while (true)
                {
                    if (_stopRequested) break;
                    if (preIdle > 0 && !SleepIdle(preIdle)) break;

                    BlockOutcome oc = RunBlock(fa, fb);
                    ApplyBlockResult(fa, fb, oc);
                    FileLogger.Diag("loop", "块结束：索引[" + fa + "," + fb + "] 帧[" + _frameMap.FrameAt(fa) + "," + _frameMap.FrameAt(fb) + "]"
                        + "  结果=" + oc
                        + "  块内首个未落定索引=" + _frameMap.FirstUnsettledAt(fa, fb)
                        + "  焦点失败计数=" + focusFail
                        + "  连续卡起点=" + consecStall);
                    if (oc == BlockOutcome.Abort) { _stopRequested = true; break; }

                    if (oc == BlockOutcome.SuccessKilled)
                    {
                        consecStall = 0; preIdle = PostKillIdleSeconds; cursor = fb + 1; break;
                    }
                    if (oc == BlockOutcome.SuccessExited)
                    {
                        consecStall = 0;
                        preIdle = _p.CooldownSeconds + _p.FrameCheckIntervalSeconds;
                        cursor = fb + 1; break;
                    }

                    int newFirst = _frameMap.FirstUnsettledAt(fa, fb);
                    if (newFirst < 0) { consecStall = 0; preIdle = _p.FrameCheckIntervalSeconds; cursor = fb + 1; break; }

                    if (newFirst > fa)
                    {
                        consecStall = 0;
                        cursor = newFirst;
                        preIdle = oc == BlockOutcome.FailedProgress ? _p.FrameCheckIntervalSeconds : _p.CooldownSeconds;
                        break;
                    }

                    preIdle = _p.CooldownSeconds;
                    focusFail++;
                    if (focusFail >= _p.MaxFrameFailCount)
                    {
                        if (_p.OnFail == OnFailBehaviour.Stop)
                        {
                            int stopFrame = _frameMap.FrameAt(fa);
                            LogWarn(Localizer.Tf("log.fr.frameStop", "帧 {0} 连续 {1} 次尝试无进展，按策略停止当前任务。", stopFrame, focusFail));
                            cursor = total;
                            break;
                        }
                        consecStall++;
                        int skipFrame = _frameMap.FrameAt(fa);
                        LogWarn(Localizer.Tf("log.fr.frameSkip", "帧 {0} 连续 {1} 次尝试无进展，跳过该帧。", skipFrame, focusFail));
                        cursor = fa + 1;
                        break;
                    }
                    int retryFrame = _frameMap.FrameAt(fa);
                    LogWarn(Localizer.Tf("log.fr.frameRetry", "帧 {0} 第 {1}/{2} 次尝试无进展，重启本块。", retryFrame, focusFail, _p.MaxFrameFailCount));
                }

                int accounted = Clamp(cursor, 0, total);
                int progressFrame = cursor < total ? _frameMap.FrameAt(cursor) : (frames.Count > 0 ? frames[frames.Count - 1] : 0);
                RaiseProgress(accounted, total, progressFrame,
                    Localizer.Tf("log.fr.taskProgress", "任务 {0}/{1}", taskIndex + 1, taskCount));

                if (_stopRequested) break;
                if (consecStall >= CircuitBreakerBlocks)
                {
                    FileLogger.Diag("loop", "触发熔断：连续 " + consecStall + " 块原地卡起点，跳过任务 " + _currentTask.DisplayLabel);
                    LogError(Localizer.Tf("log.fr.circuitBreak", "连续 {0} 块都在起点即失败、毫无进展，疑似资产缺失/未烘缓存/授权等全局问题，跳过当前任务。", consecStall));
                    return false;
                }
            }

            VerifyFinishedFrames(frames);

            LogInfo(Localizer.Tf("log.fr.taskDone", "{0} 完成：已推进 {1}/{2} 帧。",
                _currentTask.DisplayLabel, Clamp(cursor, 0, total), total));
            return true;
        }

        // ================= 内层：一个进程渲 [a,b] 的观察 =================

        /// <summary>内层：启动一个进程渲块 [fa,fb]（帧列表索引），按检查间隔轮询，返回细分结束原因。无进展按产物写入活动判定；秒退/崩溃报告保留异常计数去抖。</summary>
        private BlockOutcome RunBlock(int fa, int fb)
        {
            Process process = null;
            ProcessStartInfo psi = null;   // 提升到 try 外，便于异常时把实际启动参数落盘
            HardwareProbe probe = null;    // 硬件探针（设备级）：块内判"未进入渲染状态"用，块结束随 process 一起释放
            // fa/fb 是帧列表索引；a/b 为对应绝对帧号，供命令行与日志使用
            int a = _frameMap.FrameAt(fa);
            int b = _frameMap.FrameAt(fb);
            try
            {
                if (a < 0 || b < a)
                {
                    FileLogger.Diag("block", "块参数非法，终止：索引[" + fa + "," + fb + "] 帧[" + a + "," + b + "]");
                    return BlockOutcome.Abort;
                }
                psi = new ProcessStartInfo
                {
                    FileName = _p.ExePath,
                    Arguments = BuildArguments(fa, fb),
                    UseShellExecute = false
                };
                try { psi.WorkingDirectory = Path.GetDirectoryName(_p.ExePath); } catch { }

                // 启动前把"将要执行什么"完整落盘：排查"第二次没开始渲染"时，这是最关键的一条
                FileLogger.Diag("block", "准备启动 块[" + a + "," + b + "]  exe=" + psi.FileName
                    + "  exe存在=" + File.Exists(psi.FileName)
                    + "  工作目录=" + psi.WorkingDirectory
                    + "  参数=" + psi.Arguments
                    + "  工程存在=" + File.Exists(_currentTask.SceneFile));

                try
                {
                    string outDir = Path.GetDirectoryName(FrameScanner.FramePath(_currentTask.OutputTemplate, a));
                    if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                }
                catch (Exception ex)
                {
                    FileLogger.Exception("block", ex);
                }

                // 块启动前单例清扫：C4D 不能开多份，必须先保证无其他实例。
                // 本工具遗留的直接清；非本工具的弹窗询问（10 分钟超时默认照杀）。
                if (!SweepAllLeftovers())
                {
                    FileLogger.Diag("block", "块启动前清扫时用户选择停止队列，不启动本块");
                    return BlockOutcome.Abort;
                }

                process = Process.Start(psi);
                if (process != null)
                {
                    // 记入"本工具启动"名单（PID+启动时刻），清扫靠它区分自己人/外人
                    DateTime t0;
                    try { t0 = process.StartTime; } catch { t0 = DateTime.Now; }
                    lock (_pidLock) _launchedPids[process.Id] = t0;
                }
                LogInfo(Localizer.Tf("log.fr.blockStart", "启动渲染 块[{0},{1}] PID {2}  参数: {3}", a, b, process.Id, psi.Arguments));

                var startT = DateTime.Now;
                var crashWindow = TimeSpan.FromSeconds(_p.FrameCheckIntervalSeconds * (_p.MaxAbnormalCount + 1.5));

                int abnormal = 0;
                int lastWritten = 0;
                var lastProgress = startT;
                var lastWriteUtc = DateTime.MinValue;   // 块内产物最近见到的写入时刻；mtime 前进 = 渲染在正常产出
                DateTime? noProgressSince = null;       // 无进展超时首现时刻（下一轮复查仍超时才杀）
                DateTime? noRenderSince = null;         // 硬件判"未进入渲染状态"首现时刻（下一轮复查仍成立才杀，同思路去抖）
                TimeSpan prevProcCpu = TimeSpan.Zero;   // 上一轮进程累计 CPU 时间，差值=进程是否真在干活（挡慢加载误杀）
                bool prevProcCpuValid = false;
                bool loggedNoResp = false;
                int blockLen = fb - fa + 1;

                try { probe = new HardwareProbe(); } catch { probe = null; }   // 探针不可用时整段判据停用（维持旧模式）

                while (true)
                {
                    if (_stopRequested) { KillTree(process); return BlockOutcome.Abort; }

                    // 一次块内目录枚举，同时得到"存在且非空"的帧数与块内最新写入时刻，
                    // 替代原来的逐帧 CountSettled + 全目录 GetLatestWriteTimeUtc 两次扫描。
                    var scan = FrameScanner.ScanBlockByFrames(_currentTask.OutputTemplate, _frameMap.Frames, fa, fb);
                    int written = scan.NonEmptyCount;
                    bool allWritten = written >= blockLen;
                    bool exited = SafeExited(process);
                    // 静默期：块内产物最近一次写入距今 ≥ 帧间冷却，用于确认进程被杀时写入确已停止。
                    bool quiet = scan.LatestWriteUtc > DateTime.MinValue &&
                                 (DateTime.UtcNow - scan.LatestWriteUtc).TotalSeconds >= _p.CooldownSeconds;

                    // 每轮轮询都落一条状态快照：进程是否还活着、产物有没有在长、距上次写入多久
                    FileLogger.Diag("poll", "块[" + a + "," + b + "] 轮询：已写=" + written + "/" + blockLen
                        + "  进程已退出=" + exited
                        + (exited ? "  退出码=" + SafeExitCode(process) : "")
                        + "  最新写入UTC=" + (scan.LatestWriteUtc > DateTime.MinValue ? scan.LatestWriteUtc.ToString("HH:mm:ss") : "无")
                        + "  静默=" + quiet
                        + "  已运行=" + ((DateTime.Now - startT).TotalSeconds).ToString("F0") + "s"
                        + "  距上次进展=" + ((DateTime.Now - lastProgress).TotalSeconds).ToString("F0") + "s");

                    if (allWritten && exited)
                    {
                        LogInfo(Localizer.Tf("log.fr.doneExit", "块[{0},{1}] 渲染完成（退出码 {2}）。", a, b, SafeExitCode(process)));
                        return BlockOutcome.SuccessExited;
                    }
                    if (allWritten && !exited && quiet)
                    {
                        LogInfo(Localizer.Tf("log.fr.doneKilled", "块[{0},{1}] 全部产出且写入已停止，但进程未退出，结束进程并计成功。", a, b));
                        KillTree(process);
                        return BlockOutcome.SuccessKilled;
                    }
                    // allWritten 但进程仍在写（!quiet）：继续轮询，不杀、也不算完成

                    // 进展判定：非空产物数增加，或块内产物 mtime 前进（正在写盘也算正常产出），二者任一即重置无进展计时
                    if (written > lastWritten) { lastWritten = written; lastProgress = DateTime.Now; }
                    if (scan.LatestWriteUtc > lastWriteUtc) { lastWriteUtc = scan.LatestWriteUtc; lastProgress = DateTime.Now; }

                    // FrameTimeoutSeconds=0 表示禁用无进展检测（永不判挂起杀进程）
                    bool noProgress = _currentTask.FrameTimeoutSeconds > 0 &&
                                      (DateTime.Now - lastProgress).TotalSeconds > _currentTask.FrameTimeoutSeconds;
                    bool crash = ProcessHealth.IsBugReportRecent(_p.ReportPath, crashWindow);

                    // 窗口类信号只对 GUI 模式（Cinema 4D.exe）有意义；Commandline 无窗口，整段跳过
                    bool unresponsive = false;
                    bool noWindow = false;
                    if (!exited && GuiMode)
                    {
                        try { process.Refresh(); } catch { }
                        noWindow = process.MainWindowHandle == IntPtr.Zero;
                        unresponsive = !noWindow && !ProcessHealth.IsResponding(process);
                    }

                    FileLogger.Diag("poll", "块[" + a + "," + b + "] 判定：无进展超时=" + noProgress
                        + "(阈值" + _currentTask.FrameTimeoutSeconds + "s)"
                        + "  崩溃报告在时窗=" + crash
                        + "  时窗=" + crashWindow.TotalSeconds.ToString("F0") + "s"
                        + "  报告路径=" + _p.ReportPath
                        + "  报告文件存在=" + File.Exists(_p.ReportPath)
                        + (GuiMode ? "  无窗口=" + noWindow + "  无响应=" + unresponsive : "  (Commandline 无窗口，跳过窗口检测)"));

                    // GUI 模式：启动后长时间不建窗口 = 未进入渲染状态（被单实例吞掉/卡初始化），
                    // 不必等无进展超时，直接判失败重试。Commandline 无窗口，不参与此判定。
                    if (GuiMode && !exited && noWindow && written == 0 &&
                        (DateTime.Now - startT).TotalSeconds > NoWindowGraceSeconds)
                    {
                        LogWarn(Localizer.Tf("log.fr.noWindow", "块[{0},{1}] 启动 {2}s 仍无渲染窗口且无产出，判未进入渲染状态，结束进程重试。", a, b, NoWindowGraceSeconds));
                        KillTree(process);
                        return BlockOutcome.FailedAbnormal;
                    }

                    // 硬件判活（设备级三路占用率）：过启动宽限期仍"三路都低"且块内无任何产物 = 空挂，未进入渲染状态。
                    // 与 noWindow 互补——不看窗口：Commandline 模式可用；GUI 卡在授权框/弹窗（有窗口但没算图）也归它管。
                    // 只在 written==0 时生效：块内一旦有产物本判据退场，中途卡死仍走既有无进展超时，
                    // 渲染完成判定依旧按产物 + 原有冷却（不因结束而提前退出，本轮不改那条链路）。
                    if (!exited && written == 0 && probe != null)
                    {
                        HardwareProbe.Sample hs = null;
                        try { hs = probe.TakeSample(); }
                        catch (Exception ex)
                        {
                            // 探针故障（PDH/DXGI 异常）只停用本判据、维持旧模式，
                            // 绝不能让探针异常冒泡到 RunBlock 的 catch 把整场渲染 Abort 掉。
                            FileLogger.Exception("probe", ex);
                            try { probe.Dispose(); } catch { }
                            probe = null;
                            noRenderSince = null;
                        }

                        if (hs != null)
                        {
                            bool beyondGrace = (DateTime.Now - startT).TotalSeconds >= NoRenderGraceSeconds(_p);
                            bool hwIdle = HardwareSaysIdle(hs, NoRenderThresholdPercent);

                            // 进程活性：累计 CPU 时间增量折算单核占比，在忙（加载/渲染）就不判空挂。
                            // 场景加载期设备级占用在多线程机器上可能仍 <50%，但进程在忙，杀就是误杀——这里豁免；
                            // 卡在弹窗/授权框时进程 CPU 时间几乎不动。读不到按"在忙"处理：宁可漏判也不误杀。
                            bool procBusy = true;
                            try
                            {
                                process.Refresh();
                                TimeSpan nowCpu = process.TotalProcessorTime;
                                if (prevProcCpuValid && nowCpu > TimeSpan.Zero && nowCpu >= prevProcCpu)
                                    procBusy = (nowCpu - prevProcCpu).TotalSeconds > _p.FrameCheckIntervalSeconds * NoRenderProcBusyCoreFraction;
                                if (nowCpu > TimeSpan.Zero) { prevProcCpu = nowCpu; prevProcCpuValid = true; }
                            }
                            catch { prevProcCpuValid = false; }

                            FileLogger.Diag("poll", "块[" + a + "," + b + "] 硬件判活：宽限内=" + !beyondGrace
                                + "  cpu=" + (hs.CpuPercent.HasValue ? hs.CpuPercent.Value.ToString("F0") + "%" : "--")
                                + "  gpu=" + (hs.GpuPercent.HasValue ? hs.GpuPercent.Value.ToString("F0") + "%" : "--")
                                + "  vram=" + (hs.MemPercent.HasValue ? hs.MemPercent.Value.ToString("F0") + "%" : "--")
                                + "  三路低于" + NoRenderThresholdPercent + "%=" + hwIdle
                                + "  进程在忙=" + procBusy
                                + "  首现=" + (noRenderSince != null));

                            if (beyondGrace && hwIdle && !procBusy)
                            {
                                if (noRenderSince == null)
                                {
                                    // 首现先记录，下一轮复查仍成立才杀（与无进展超时同一套去抖，防采样撞上换帧间隙）
                                    noRenderSince = DateTime.Now;
                                    LogWarn(Localizer.Tf("log.fr.noRenderFirst", "块[{0},{1}] 启动 {2}s 硬件占用率均低于 {3}% 且无产出，疑未进入渲染状态，下一轮复查。", a, b, NoRenderGraceSeconds(_p), NoRenderThresholdPercent));
                                }
                                else
                                {
                                    LogWarn(Localizer.Tf("log.fr.noRenderKill", "块[{0},{1}] 复查确认未进入渲染状态（三路占用率持续低于 {2}% 且无产出），结束进程并按机制间隔重试。", a, b, NoRenderThresholdPercent));
                                    KillTree(process);
                                    return BlockOutcome.FailedAbnormal;
                                }
                            }
                            else noRenderSince = null;   // 出现渲染活动 / 进程在忙 / 回到宽限内，撤回首现
                        }
                    }
                    else
                    {
                        noRenderSince = null;        // 已有产物、进程已退出或探针不可用：本判据不参与
                    }

                    // 已退出且已有部分产物：终态且能续，立即判尝试失败（让外层前进到缺口）
                    if (exited && written > 0 && !allWritten)
                    {
                        LogWarn(Localizer.Tf("log.fr.exitedPartial", "块[{0},{1}] 进程退出、已完成 {2}/{3} 帧，判本次尝试失败，外层从缺口续渲。", a, b, written, blockLen));
                        return BlockOutcome.FailedProgress;
                    }

                    // 无进展超时：进程活着但持续无任何产物写入活动 → 下轮复查仍超时即杀（不走异常去抖）
                    if (noProgress && noProgressSince == null)
                    {
                        noProgressSince = DateTime.Now;
                        LogWarn(Localizer.Tf("log.fr.noProgressFirst", "块[{0},{1}] 无进展超时首现（{2}s 内无产物写入），下一轮复查。", a, b, _currentTask.FrameTimeoutSeconds));
                    }
                    else if (noProgress && noProgressSince != null)
                    {
                        LogWarn(Localizer.Tf("log.fr.noProgressKill", "块[{0},{1}] 复查仍无产物写入，按无进展超时（{2}s）结束进程重试。", a, b, _currentTask.FrameTimeoutSeconds));
                        KillTree(process);
                        return BlockOutcome.FailedAbnormal;
                    }
                    else if (!noProgress)
                    {
                        noProgressSince = null; // 出现写入活动，恢复计时
                    }

                    // 秒退/崩溃报告属瞬时信号，保留异常计数去抖
                    string badReason = null;
                    if (exited && written == 0) badReason = Localizer.T("log.fr.reasonSnappy", "已退出无产物(秒退)");
                    else if (crash) badReason = Localizer.T("log.fr.reasonCrash", "崩溃报告在时窗内");

                    if (badReason != null)
                    {
                        abnormal++;
                        FileLogger.Diag("poll", "块[" + a + "," + b + "] 异常计数 " + abnormal + "/" + _p.MaxAbnormalCount
                            + "  原因=" + badReason);
                        LogWarn(Localizer.Tf("log.fr.abnCount", "块[{0},{1}] {2}，异常计数 {3}/{4}。", a, b, badReason, abnormal, _p.MaxAbnormalCount));
                        if (abnormal >= _p.MaxAbnormalCount)
                        {
                            LogWarn(Localizer.Tf("log.fr.abnMax", "块[{0},{1}] 连续异常达 {2} 次，结束进程，判本次尝试失败。", a, b, _p.MaxAbnormalCount));
                            KillTree(process);
                            return BlockOutcome.FailedAbnormal;
                        }
                    }
                    else
                    {
                        if (abnormal > 0) { abnormal = 0; LogInfo(Localizer.Tf("log.fr.recovered", "块[{0},{1}] 恢复正常，异常计数清零。", a, b)); }
                        if (unresponsive)
                        {
                            if (!loggedNoResp)
                            {
                                LogInfo(Localizer.Tf("log.fr.noRespInfo", "块[{0},{1}] 当前无响应（高负载常态），不单独处理，持续至无进展超时再判（本块已运行 {2}s）。", a, b, (DateTime.Now - startT).TotalSeconds.ToString("F0")));
                                loggedNoResp = true;
                            }
                        }
                        else loggedNoResp = false;
                    }

                    if (!SleepIdle(_p.FrameCheckIntervalSeconds)) { KillTree(process); return BlockOutcome.Abort; }
                }
            }
            catch (Exception ex)
            {
                // 启动/监控阶段抛异常是最需要留痕的路径（例如 exe 起不来、权限、参数错误）
                FileLogger.Exception("block", ex);
                FileLogger.Diag("block", "块[" + a + "," + b + "] 异常终止：exe=" + _p.ExePath
                    + "  exe存在=" + File.Exists(_p.ExePath)
                    + "  参数=" + (psi?.Arguments ?? "<未构造>")
                    + "  进程已启动=" + (process != null));
                LogError(Localizer.Tf("log.fr.launchErr", "启动/监控 块[{0},{1}] 出错: {2}", a, b, ex.Message));
                try { if (process != null && !process.HasExited) KillTree(process); } catch { }
                return BlockOutcome.Abort;
            }
            finally
            {
                try { probe?.Dispose(); } catch { }
                try { process?.Dispose(); } catch { }
            }
        }

        // ---------- 帧状态表（任务级唯一真值） ----------

        /// <summary>
        /// 块结束后把实际产物写回帧状态表。
        /// 成功（进程已退出，或静默期确认写入已停止）→ 整块置已落定；
        /// 失败 → 一次块内枚举，首个"不存在或为空"之前的帧置已落定，其余保持未落定待重渲。
        /// 结算口径用"存在且非空"而非冷却：进程已退出即写入完成，冷却只用于启动扫描与 SuccessKilled 静默期。
        /// </summary>
        private void ApplyBlockResult(int fa, int fb, BlockOutcome oc)
        {
            if (oc == BlockOutcome.Abort || _frameMap == null) return;

            if (oc == BlockOutcome.SuccessExited || oc == BlockOutcome.SuccessKilled)
            {
                _frameMap.MarkAt(fa, fb, FrameStateMap.Settled);
                return;
            }

            var scan = FrameScanner.ScanBlockByFrames(_currentTask.OutputTemplate, _frameMap.Frames, fa, fb);
            int first = scan.FirstMissing();
            if (first < 0) _frameMap.MarkAt(fa, fb, FrameStateMap.Settled);
            else
            {
                _frameMap.MarkAt(fa, first - 1, FrameStateMap.Settled);
                _frameMap.MarkAt(first, fb, FrameStateMap.Missing);
            }
        }

        /// <summary>
        /// 任务收尾：复核表中已落定帧在磁盘上是否仍有有效产物。
        /// 渲染中被外部删除或改成 0 字节时状态表不感知，这里把静默缺帧变成可见告警；
        /// 不自愈（回退 cursor 需改循环结构），下次启动会重新扫描并补渲。
        /// 复核用 minAge=0，只核存在与大小，与时间无关。
        /// </summary>
        private void VerifyFinishedFrames(List<int> frames)
        {
            if (_frameMap == null) return;
            byte[] actual = FrameScanner.ScanSettledStatesByFrames(_currentTask.OutputTemplate, frames, 0);
            var missing = new List<int>();
            for (int i = 0; i < frames.Count && i < actual.Length; i++)
                if (_frameMap.IsSettledAt(i) && actual[i] != FrameStateMap.Settled) missing.Add(frames[i]);
            if (missing.Count == 0) return;

            int shown = Math.Min(50, missing.Count);
            var parts = new string[shown];
            for (int i = 0; i < shown; i++) parts[i] = missing[i].ToString();
            string list = string.Join(", ", parts);
            if (missing.Count > shown) list += " …";
            LogWarn(Localizer.Tf("log.fr.missingOnFinish",
                "任务完成但检测到 {0} 帧产物缺失/为空（表中已落定、磁盘无有效文件）：{1}；下次启动会重新识别并补渲。",
                missing.Count, list));
        }

        /// <summary>把 v 夹到 [lo,hi]。</summary>
        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        // ---------- 进程与参数 ----------

        /// <summary>
        /// 构造渲染参数：fa/fb 为帧列表索引，映射回绝对帧号。
        /// 段内等差时生成 `-frame a b step`（C4D 支持步进），单帧用 `-frame a`。
        /// </summary>
        private string BuildArguments(int fa, int fb)
        {
            string scene = (_currentTask.SceneFile ?? string.Empty).Trim();
            string head = scene.Length > 0 ? $"-render \"{scene}\"" : "-render";
            int a = _frameMap.FrameAt(fa);
            int b = _frameMap.FrameAt(fb);
            if (a < 0) return head;
            if (a == b) return $"{head} -frame {a}";

            // 由帧列表推算本段步进（相邻帧差）；不连续处已被拆成不同块，块内必等差
            int step = 1;
            if (fb > fa)
            {
                int stepCandidate = _frameMap.FrameAt(fa + 1) - a;
                if (stepCandidate > 1) step = stepCandidate;
            }
            return $"{head} -frame {a} {b} {step}";
        }

        /// <summary>
        /// 硬件判活：设备级三路占用率全部低于阈值 = 未进入渲染状态（三路 AND，一路高即在干活）。
        /// 读不到的路跳过不参与判定（Unavailable ≠ 0）；有效路不足 2 路时无法判定，返回 false 维持旧模式。
        /// </summary>
        private static bool HardwareSaysIdle(HardwareProbe.Sample s, int thresholdPercent)
        {
            if (s == null) return false;
            int valid = 0, below = 0;
            if (s.CpuPercent.HasValue) { valid++; if (s.CpuPercent.Value < thresholdPercent) below++; }
            if (s.GpuPercent.HasValue) { valid++; if (s.GpuPercent.Value < thresholdPercent) below++; }
            if (s.MemPercent.HasValue) { valid++; if (s.MemPercent.Value < thresholdPercent) below++; }
            return valid >= 2 && below == valid;
        }

        /// <summary>杀整棵进程树。杀后立即返回，由游标推进/重试决定下一步；不做额外空载等待。</summary>
        private void KillTree(Process proc)
        {
            int pid = 0;
            try { if (proc != null) pid = proc.Id; } catch { }

            if (pid > 0) RunTaskKill($"/F /T /PID {pid}");
            try { if (proc != null && !proc.HasExited) { proc.Kill(); proc.WaitForExit(5000); } } catch { }
            if (pid > 0) RunTaskKill($"/F /T /PID {pid}");
        }

        /// <summary>
        /// 单例清扫（队列启动前 + 每块启动前都调）：C4D 有单例限制、开不了多份，必须先确保
        /// 没有其他实例才能起下一个。分两类处理——
        ///   · 本工具启动过的（_launchedPids）：直接清，不询问；
        ///   · 非本工具启动的：弹窗询问「照杀 / 停止队列」，UI 层 10 分钟无操作默认照杀。
        /// 返回 false = 用户选择停止队列（本块/整场都不启动）。
        /// PID 被系统复用时按进程名校验兜底，名字不符视为已退出并移出名单。
        /// </summary>
        private bool SweepAllLeftovers()
        {
            Process[] all;
            try { all = Process.GetProcessesByName(_p.ProcessName); }
            catch (Exception ex) { FileLogger.Exception("sweep", ex); return true; }

            if (all == null || all.Length == 0) return true;

            var owned = new List<Process>();
            var foreign = new List<Process>();
            var stale = new List<int>();
            lock (_pidLock)
            {
                foreach (var p in all)
                {
                    bool mine = false;
                    if (_launchedPids.TryGetValue(p.Id, out DateTime t0))
                    {
                        // PID 可能被系统复用：启动时刻仍吻合才认定是我们的
                        try { mine = (p.StartTime - t0).Duration() < TimeSpan.FromSeconds(5); }
                        catch { mine = false; }
                    }
                    if (mine) owned.Add(p); else foreign.Add(p);
                }
                // 顺手清掉已不存在的 PID，避免字典无限增长
                foreach (var kv in _launchedPids)
                {
                    bool stillThere = false;
                    foreach (var p in all) if (p.Id == kv.Key) { stillThere = true; break; }
                    if (!stillThere) stale.Add(kv.Key);
                }
                foreach (int pid in stale) _launchedPids.Remove(pid);
            }

            FileLogger.Diag("sweep", "单例清扫：同名进程=" + all.Length
                + "  本工具=" + owned.Count + "  非本工具=" + foreign.Count);

            // 1) 非本工具的先问用户；10 分钟无回应（含无 UI 回调）默认照杀
            if (foreign.Count > 0)
            {
                LogWarn(Localizer.Tf("log.fr.foreignFound",
                    "发现 {0} 个非本工具启动的 {1} 进程，弹窗询问（10 分钟超时默认照杀）。",
                    foreign.Count, _p.ProcessName));
                PreexistingChoice choice = PreexistingHandler != null
                    ? PreexistingHandler(foreign.Count)
                    : PreexistingChoice.KillAndStart; // 无 UI 回调视同无回应 → 照杀

                if (choice == PreexistingChoice.Abort)
                {
                    FileLogger.Diag("sweep", "用户选择停止队列，未动非本工具进程，数量=" + foreign.Count);
                    LogWarn(Localizer.Tf("log.fr.foreignAbort",
                        "用户选择停止队列，未动 {0} 个非本工具进程。", foreign.Count));
                    foreach (var p in foreign) { try { p.Dispose(); } catch { } }
                    foreach (var p in owned) { try { p.Dispose(); } catch { } }
                    return false;
                }

                FileLogger.Diag("sweep", "按用户选择（或超时默认）结束非本工具进程，数量=" + foreign.Count);
                LogWarn(Localizer.Tf("log.fr.foreignKill",
                    "结束 {0} 个非本工具的 {1} 进程，继续队列。", foreign.Count, _p.ProcessName));
                foreach (var p in foreign)
                {
                    try { KillTree(p); }
                    finally { try { p.Dispose(); } catch { } }
                }
            }

            // 2) 本工具遗留的直接清
            if (owned.Count > 0)
            {
                FileLogger.Diag("sweep", "清理本工具遗留 PID：" + string.Join(",", owned.ConvertAll(x => x.Id.ToString())));
                LogWarn(Localizer.Tf("log.fr.sweepOwn",
                    "清理 {0} 个本工具遗留的 {1} 进程。", owned.Count, _p.ProcessName));
                foreach (var p in owned)
                {
                    try { KillTree(p); }
                    finally { try { p.Dispose(); } catch { } }
                }
            }

            if (owned.Count > 0 || foreign.Count > 0)
                SleepIdle(PreexistingKillSeconds); // 稍候确保句柄释放
            return true;
        }

        /// <summary>调用 taskkill 执行参数（.NET Framework 无进程树 Kill 的兜底）。</summary>
        private void RunTaskKill(string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo("taskkill")
                {
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var pr = Process.Start(psi)) { pr?.WaitForExit(8000); }
            }
            catch (Exception ex) { LogWarn(Localizer.Tf("log.taskkillFail", "taskkill 执行失败({0}): {1}", arguments, ex.Message)); }
        }

        /// <summary>安全读取进程是否已退出（异常按已退出处理）。</summary>
        private static bool SafeExited(Process p)
        {
            try { return p == null || p.HasExited; } catch { return true; }
        }

        /// <summary>安全读取退出码（读不到返回 int.MinValue）。</summary>
        private static int SafeExitCode(Process p)
        {
            try { return p.ExitCode; } catch { return int.MinValue; }
        }

        /// <summary>可中断等待；返回 false 表示期间收到停止请求。</summary>
        private bool SleepIdle(double seconds)
        {
            if (seconds <= 0) return !_stopRequested;
            var until = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < until)
            {
                if (_stopRequested) return false;
                int chunk = (int)Math.Min(200, (until - DateTime.Now).TotalMilliseconds);
                Thread.Sleep(chunk < 0 ? 0 : chunk);
            }
            return !_stopRequested;
        }

        /// <summary>结束运行：置运行标志、抛最终状态并记一条收尾日志。</summary>
        private void Finish(RunnerStatus status)
        {
            IsRunning = false;
            RaiseStatus(status);
            LogInfo(status == RunnerStatus.Error ? Localizer.T("log.fr.errStop", "调度已因错误停止。") : Localizer.T("log.fr.stopped", "调度已停止。"));
        }

        /// <summary>抛出一帧进度更新。</summary>
        private void RaiseProgress(int completed, int total, int frame, string stage)
            => FrameProgressChanged?.Invoke(this,
                new FrameProgressInfo { Completed = completed, Total = total, CurrentFrame = frame, Stage = stage });

        /// <summary>抛出一条 Info 日志。</summary>
        private void LogInfo(string m) => Log?.Invoke(this, new LogEntry(LogLevel.Info, m));
        /// <summary>抛出一条 Warn 日志。</summary>
        private void LogWarn(string m) => Log?.Invoke(this, new LogEntry(LogLevel.Warn, m));
        /// <summary>抛出一条 Error 日志。</summary>
        private void LogError(string m) => Log?.Invoke(this, new LogEntry(LogLevel.Error, m));
        /// <summary>抛出运行状态变化事件。</summary>
        private void RaiseStatus(RunnerStatus s) => StatusChanged?.Invoke(this, s);
    }
}
