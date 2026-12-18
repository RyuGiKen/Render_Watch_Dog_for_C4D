using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using RenderServerGui.Models;
using RenderServerGui.Services;

namespace RenderServerGui.UI
{
    /// <summary>
    /// 主窗体：模式切换、参数编辑、启动/停止、日志与进度显示、配置持久化。
    /// 判定/渲染逻辑在 TeamRenderController 与 FrameRenderController（分块/逐帧游标）中，本文件只做界面与调度编排。
    /// </summary>
    public partial class MainForm : Form
    {
        /// <summary>内存中的整体配置（三模式参数 + 当前模式）。</summary>
        private AppConfig _cfg;
        /// <summary>当前运行中的控制器实例。</summary>
        private IRenderController _controller;
        /// <summary>UI 是否已就绪（就绪前忽略模式/语言切换事件以免覆盖初值）。</summary>
        private bool _uiReady;
        /// <summary>语言下拉对应的语言码（与 Items 同序）。</summary>
        private readonly List<string> _langCodes = new List<string>();
        /// <summary>最近一次运行状态，切换语言时据此刷新状态文字。</summary>
        private RunnerStatus _lastStatus = RunnerStatus.Stopped;

        /// <summary>当前帧模式的任务列表引用（直接操作 profile.Tasks）。</summary>
        private List<RenderTask> _tasks;
        /// <summary>是否正在程序性刷新 ListBox（抑制 SelectedIndexChanged 回写）。</summary>
        private bool _suppressTaskSelect;

        // ---------- 硬件占用探针（本轮仅采集 + UI 实时显示，不做判定）----------
        /// <summary>硬件占用探针实例（PDH + DXGI + 进程 API），运行期复用。</summary>
        private HardwareProbe _probe;
        /// <summary>探针采样定时器（1 秒），驱动顶栏读数刷新。</summary>
        private System.Windows.Forms.Timer _probeTimer;

        /// <summary>初始化窗体：装配语言与数值范围、事件，载入配置并应用界面语言。</summary>
        public MainForm()
        {
            InitializeComponent();
            ConfigureNumericRanges();
            BuildLanguageMenu();
            WireEvents();
            InitProbe();
            LoadConfigIntoUi();

            // 应用持久化语言
            int li = _langCodes.IndexOf(_cfg.Language);
            if (li < 0) li = 0;
            string code = _langCodes.Count > 0 ? _langCodes[li] : Localizer.DefaultLang;
            Localizer.SetLanguage(code);
            cmbLang.SelectedIndex = li;
            ApplyLanguage();

            _uiReady = true;
            ApplyFrameMode();   // 初始化置灰状态：默认帧范围模式
        }

        // ---------- 初始化 ----------

        /// <summary>设置各数字输入框的取值范围。</summary>
        private void ConfigureNumericRanges()
        {
            SetRange(numTrPort, 1, 65535);
            SetRange(numTrInterval, 1, 86400);
            SetRange(numTrHang, 1, 999);
            SetRange(numTrWork, 1, 1440);
            SetRange(numTrRest, 0, 1440);

            SetRange(numFrStart, 0, 999999);
            SetRange(numFrEnd, 0, 999999);
            SetRange(numFrCooldown, 0, 86400);
            SetRange(numFrTimeout, 0, 86400);   // 0=不检测无进展超时
            SetRange(numFrInterval, 1, 86400);
            SetRange(numFrRetry, 1, 999);
            SetRange(numFrFail, 1, 999);
            SetRange(numMaxChunk, 1, 1000000);
        }

        /// <summary>设置单个 NumericUpDown 的最小/最大值，整数、无千分位。</summary>
        private static void SetRange(NumericUpDown num, int min, int max)
        {
            num.Minimum = min;
            num.Maximum = max;
            num.DecimalPlaces = 0;
            num.ThousandsSeparator = false;
        }

        // ---------- 硬件占用探针（仅采集 + 顶栏显示，判定下一轮接入）----------

        /// <summary>初始化探针与 1 秒采样定时器。探针本身零依赖、只读，随时可采。</summary>
        private void InitProbe()
        {
            _probe = new HardwareProbe();
            _probeTimer = new System.Windows.Forms.Timer();
            _probeTimer.Interval = 1000;
            _probeTimer.Tick += OnProbeTick;
            _probeTimer.Start();
        }

        /// <summary>
        /// 每秒采样一次：读**设备级**占用率（整机 CPU / 主 GPU 卡 / 主卡显存）刷新顶栏读数。
        /// 不依赖任何目标进程，C4D 开没开都显示。本轮只显示，不做任何判定。
        /// </summary>
        private void OnProbeTick(object sender, EventArgs e)
        {
            try
            {
                if (_probe == null || IsDisposed) return;

                var s = _probe.TakeSample();

                lblProbe.Text = "CPU " + FmtProbe(s.CpuPercent)
                              + "  GPU " + FmtProbe(s.GpuPercent)
                              + "  VRAM " + FmtProbe(s.MemPercent);
            }
            catch (Exception ex)
            {
                FileLogger.Exception("probe-tick", ex);
            }
        }

        /// <summary>占用率格式化：读不到显示 "--%"（不伪造 0，避免与真实的 0% 混淆）。</summary>
        private static string FmtProbe(double? v)
        {
            return v.HasValue ? v.Value.ToString("0") + "%" : "--%";
        }

        /// <summary>释放探针资源（关窗/退出时调用）。</summary>
        private void ShutdownProbe()
        {
            try { if (_probeTimer != null) { _probeTimer.Stop(); _probeTimer.Dispose(); _probeTimer = null; } } catch { }
            try { if (_probe != null) { _probe.Dispose(); _probe = null; } } catch { }
        }

        /// <summary>集中订阅界面事件。</summary>
        private void WireEvents()
        {
            cmbMode.SelectedIndexChanged += (s, e) => OnModeChanged();
            btnStart.Click += (s, e) => StartCurrent();
            btnStop.Click += (s, e) => StopCurrent();
            btnClearLog.Click += (s, e) => rtbLog.Clear();

            btnTrExe.Click += (s, e) => BrowseExe(txtTrExe);
            btnFrExe.Click += (s, e) => BrowseExe(txtFrExe);
            btnTrReport.Click += (s, e) => BrowseReport(txtTrReport);
            btnFrReport.Click += (s, e) => BrowseReport(txtFrReport);
            btnTrCache.Click += (s, e) => BrowseFolder(txtTrCache);
            btnFrScene.Click += (s, e) => BrowseScene(txtFrScene);
            btnFrOutput.Click += (s, e) => BrowseOutputFolder();
            btnFrPreview.Click += (s, e) => OnPreviewOutput();

            numFrStart.ValueChanged += (s, e) => UpdateRangeCount();
            numFrEnd.ValueChanged += (s, e) => UpdateRangeCount();
            txtFrameSpec.TextChanged += (s, e) => UpdateRangeCount();
            chkFrameSpec.CheckedChanged += (s, e) => ApplyFrameMode();
            cmbLang.SelectedIndexChanged += (s, e) => OnLanguageChanged();
            chkKeepAwake.CheckedChanged += (s, e) => OnKeepAwakeChanged();

            // 编辑区任一参数变化：写回配置并即时刷新列表项显示
            txtFrScene.TextChanged += (s, e) => OnTaskEditChanged();
            txtFrOutput.TextChanged += (s, e) => OnTaskEditChanged();
            numFrStart.ValueChanged += (s, e) => OnTaskEditChanged();
            numFrEnd.ValueChanged += (s, e) => OnTaskEditChanged();
            txtFrameSpec.TextChanged += (s, e) => OnTaskEditChanged();
            chkFrameSpec.CheckedChanged += (s, e) => OnTaskEditChanged();
            numMaxChunk.ValueChanged += (s, e) => OnTaskEditChanged();
            numFrTimeout.ValueChanged += (s, e) => OnTaskEditChanged();

            // 任务队列按钮
            btnTaskAdd.Click += (s, e) => OnTaskAdd();
            btnTaskRemove.Click += (s, e) => OnTaskRemove();
            btnTaskUp.Click += (s, e) => OnTaskMove(-1);
            btnTaskDown.Click += (s, e) => OnTaskMove(1);
            lstTasks.SelectedIndexChanged += (s, e) => OnTaskSelected();

            FormClosing += OnFormClosingHandler;
        }

        /// <summary>
        /// 应用帧模式界面：帧串模式启用时，帧范围两个数值框置灰、帧串输入框可用；
        /// 否则相反。后置灰的控件值仍保留，切回来时不丢（兼容旧数据）。
        /// </summary>
        private void ApplyFrameMode()
        {
            bool specMode = chkFrameSpec.Checked;
            numFrStart.Enabled = !specMode;
            numFrEnd.Enabled = !specMode;
            txtFrameSpec.Enabled = specMode;
            UpdateRangeCount();
        }

        /// <summary>
        /// 刷新帧计数与帧串预览。帧范围模式下显示起止区间帧数；
        /// 帧串模式下 lblRangeCount 显示帧串总帧数，lblSpecActual 显示实际渲染的帧。
        /// </summary>
        private void UpdateRangeCount()
        {
            bool specMode = chkFrameSpec.Checked;
            if (specMode)
            {
                var frames = RenderServerGui.Services.FrameSpec.Parse(
                    txtFrameSpec.Text.Trim(), (int)numFrStart.Value, (int)numFrEnd.Value);
                lblRangeCount.Text = Localizer.Tf("ui.count", "共 {0} 帧", frames.Count);
                // 实际渲染哪些帧：用规范帧串（与输入框/任务存储一致，无乘号）
                string preview = frames.Count == 0
                    ? Localizer.T("ui.specEmpty", "(无有效帧)")
                    : RenderServerGui.Services.FrameSpec.Format(frames);
                lblSpecActual.Text = Localizer.Tf("ui.specActual", "实际渲染：{0}", preview);
            }
            else
            {
                long n = (long)numFrEnd.Value - (long)numFrStart.Value + 1;
                if (n < 0) n = 0;
                lblRangeCount.Text = Localizer.Tf("ui.count", "共 {0} 帧", n);
                lblSpecActual.Text = string.Empty;
            }
        }

        // ---------- 多语言 ----------

        /// <summary>用扫描到的语言填充下拉。</summary>
        private void BuildLanguageMenu()
        {
            _langCodes.Clear();
            cmbLang.Items.Clear();
            var langs = Localizer.Languages;
            if (langs == null || langs.Count == 0)
            {
                _langCodes.Add(Localizer.DefaultLang);
                cmbLang.Items.Add("简体中文");
                return;
            }
            foreach (var kv in langs)
            {
                _langCodes.Add(kv.Key);
                cmbLang.Items.Add(kv.Value);
            }
        }

        /// <summary>语言下拉切换。</summary>
        private void OnLanguageChanged()
        {
            if (!_uiReady) return;
            int i = cmbLang.SelectedIndex;
            if (i < 0 || i >= _langCodes.Count) return;
            string code = _langCodes[i];
            Localizer.SetLanguage(code);
            _cfg.Language = code;
            _cfg.Save(out _);
            ApplyLanguage();
        }

        /// <summary>阻止睡眠开关切换：持久化配置；渲染运行中立即生效/解除。</summary>
        private void OnKeepAwakeChanged()
        {
            if (!_uiReady) return;
            _cfg.DisableKeepAwake = !chkKeepAwake.Checked;
            _cfg.Save(out _);
            if (_controller != null && _controller.IsRunning)
            {
                if (chkKeepAwake.Checked) KeepAwake.Enable();
                else KeepAwake.Disable();
            }
            else if (!chkKeepAwake.Checked)
            {
                KeepAwake.Disable(); // 未运行时关开关，确保无残留置位
            }
        }

        /// <summary>把界面所有可见文字按当前语言重设。</summary>
        private void ApplyLanguage()
        {
            Text = Localizer.T("ui.title", "Render Server GUI");
            lblMode.Text = Localizer.T("ui.mode", "模式");
            RebuildCombo(cmbMode, new[]
            {
                Localizer.T("ui.mode.team", "Team Render（看门狗）"),
                Localizer.T("ui.mode.c4d", "Cinema 4D（单帧）"),
                Localizer.T("ui.mode.cl", "Commandline（单帧）")
            });
            btnStart.Text = Localizer.T("ui.start", "启动");
            btnStop.Text = Localizer.T("ui.stop", "停止");
            chkKeepAwake.Text = Localizer.T("ui.keepAwake", "阻止睡眠");
            lblLang.Text = Localizer.T("ui.lang", "语言");

            // Team Render 分组
            grpTeamRender.Text = Localizer.T("ui.trGroup", "Team Render 参数");
            lblTrExe.Text = Localizer.T("ui.exe", "主程序路径");
            lblTrProc.Text = Localizer.T("ui.proc", "进程名称");
            lblTrReport.Text = Localizer.T("ui.report", "异常记录文件");
            lblTrCache.Text = Localizer.T("ui.cache", "缓存目录");
            lblTrPort.Text = Localizer.T("ui.port", "端口");
            lblTrInterval.Text = Localizer.T("ui.checkInterval", "检查间隔(秒)");
            lblTrHang.Text = Localizer.T("ui.maxHang", "最大挂起次数");
            lblTrWork.Text = Localizer.T("ui.workMin", "连续工作(分)");
            lblTrRest.Text = Localizer.T("ui.restMin", "休息时长(分)");
            chkTrClearCache.Text = Localizer.T("ui.clearCache", "启动前清空缓存目录");

            // 单帧分组 - 全局
            grpFrame.Text = Localizer.T("ui.frGroup", "单帧调度参数");
            lblFrExe.Text = Localizer.T("ui.exe", "主程序路径");
            lblFrProc.Text = Localizer.T("ui.proc", "进程名称");
            lblFrReport.Text = Localizer.T("ui.report", "异常记录文件");
            lblFrCooldown.Text = Localizer.T("ui.cooldown", "帧间冷却(秒)");
            lblFrInterval.Text = Localizer.T("ui.checkInterval", "检查间隔(秒)");
            lblFrRetry.Text = Localizer.T("ui.maxAbnormal", "最大异常次数");
            lblFrFail.Text = Localizer.T("ui.maxFail", "帧最大失败");
            lblFrOnFail.Text = Localizer.T("ui.onFail", "失败时");
            RebuildCombo(cmbFrOnFail, new[]
            {
                Localizer.T("ui.onFailStop", "停止并告警"),
                Localizer.T("ui.onFailSkip", "跳过继续")
            });

            // 单帧分组 - 任务
            lblTaskList.Text = Localizer.T("ui.taskList", "任务队列");
            btnTaskAdd.Text = Localizer.T("ui.taskAdd", "+");
            btnTaskRemove.Text = Localizer.T("ui.taskRemove", "-");
            lblTaskDetail.Text = Localizer.T("ui.taskDetail", "选中任务参数");
            lblFrScene.Text = Localizer.T("ui.scene", "工程文件");
            lblFrOutput.Text = Localizer.T("ui.output", "输出模板");
            lblFrStart.Text = Localizer.T("ui.range", "帧范围(起~止)");
            chkFrameSpec.Text = Localizer.T("ui.useFrameSpec", "使用帧串");
            lblFrameSpec.Text = Localizer.T("ui.frameSpec", "帧串");
            lblMaxChunk.Text = Localizer.T("ui.maxChunk", "最大分块长度");
            lblFrTimeout.Text = Localizer.T("ui.noProgressTimeout", "无进展超时(秒)");
            btnFrPreview.Text = Localizer.T("ui.preview", "预览输出文件名并校验目录");
            lblLogTitle.Text = Localizer.T("ui.logTitle", "运行日志");
            btnClearLog.Text = Localizer.T("ui.clearLog", "清空日志");

            SetStatusText();
            UpdateRangeCount();
            CommitTaskFromUi(); // 语言切换会重建列表，先把编辑中的参数写回，避免旧值回显
            RefreshTaskList();
        }

        /// <summary>按当前语言与最近状态刷新状态文字。</summary>
        private void SetStatusText()
        {
            switch (_lastStatus)
            {
                case RunnerStatus.Running: lblStatusText.Text = Localizer.T("ui.statusRunning", "运行中"); break;
                case RunnerStatus.Stopping: lblStatusText.Text = Localizer.T("ui.statusStopping", "停止中"); break;
                case RunnerStatus.Error: lblStatusText.Text = Localizer.T("ui.statusError", "异常"); break;
                default: lblStatusText.Text = Localizer.T("ui.statusStopped", "已停止"); break;
            }
        }

        /// <summary>用新文本重填下拉项并尽量保留当前选择索引。</summary>
        private static void RebuildCombo(ComboBox cmb, string[] items)
        {
            int sel = cmb.SelectedIndex;
            cmb.BeginUpdate();
            cmb.Items.Clear();
            foreach (var it in items) cmb.Items.Add(it);
            if (sel >= 0 && sel < cmb.Items.Count) cmb.SelectedIndex = sel;
            cmb.EndUpdate();
        }

        // ---------- 模式 <-> 索引 ----------

        private static int ModeToIndex(RenderMode mode)
        {
            switch (mode)
            {
                case RenderMode.TeamRender: return 0;
                case RenderMode.Cinema4D: return 1;
                default: return 2;
            }
        }

        private static RenderMode IndexToMode(int index)
        {
            switch (index)
            {
                case 0: return RenderMode.TeamRender;
                case 1: return RenderMode.Cinema4D;
                default: return RenderMode.Commandline;
            }
        }

        private static bool IsFrameMode(RenderMode mode)
            => mode == RenderMode.Cinema4D || mode == RenderMode.Commandline;

        // ---------- 配置 <-> UI ----------

        private void LoadConfigIntoUi()
        {
            FileLogger.Diag("config", "开始加载配置，路径=" + AppConfig.SettingsFilePath
                + "  存在=" + File.Exists(AppConfig.SettingsFilePath));
            _cfg = AppConfig.Load();
            FileLogger.Diag("config", "配置加载完成：模式=" + _cfg.Mode + "  语言=" + _cfg.Language
                + "  任务数=" + (_cfg.SharedTasks?.Count ?? 0));
            RefreshAllProfilesPaths();   // 启动时统一校正三套路径的版本漂移（旧版卸载后整组跟着换）
            chkKeepAwake.Checked = !_cfg.DisableKeepAwake;
            cmbMode.SelectedIndex = ModeToIndex(_cfg.Mode);
            ApplyModeToUi(_cfg.Mode);
        }

        private void OnModeChanged()
        {
            if (!_uiReady) return;
            CommitAll();
            _cfg.Mode = IndexToMode(cmbMode.SelectedIndex);
            ApplyModeToUi(_cfg.Mode);
        }

        /// <summary>
        /// 主程序/异常记录/缓存路径的自动探测与版本联动（只读、不需管理员）。
        /// ① 主程序为空/失效 → 重新定位；一旦确认主程序版本发生变化，把该模式的
        ///    进程名、异常记录、缓存路径整组按新版本重建（用户手填但已随旧版失效的值也要跟着换）。
        /// ② 主程序没变时，仅对仍为空/失效的单项做兜底补齐，不覆盖有效值。
        /// ③ 探测不到保持空，由"…"浏览手动选择，绝不猜错路径。
        /// </summary>
        private void EnsurePathsAuto(RenderMode mode, ModeProfile p)
        {
            if (p == null) return;

            FileLogger.Diag("paths", "[" + mode + "] 路径检查：exe=" + p.ExePath
                + "  exe存在=" + (!string.IsNullOrWhiteSpace(p.ExePath) && File.Exists(p.ExePath))
                + "  report=" + p.ReportPath
                + "  cache=" + p.CachePath);

            // 主程序：为空或指向已不存在的文件（旧版本被卸载）才重新定位
            if (string.IsNullOrWhiteSpace(p.ExePath) || !File.Exists(p.ExePath))
            {
                string exe = C4dPathLocator.FindExePath(mode);
                FileLogger.Diag("paths", "[" + mode + "] 主程序失效，探测结果=" + (exe ?? "<未找到>"));
                if (exe != null)
                {
                    // 只有"旧路径非空且与新路径不同"才算版本切换（真的换了版本）；
                    // 旧路径为空只是首次定位，此时不整组重建，避免覆盖用户手填的有效路径。
                    bool versionChanged = !string.IsNullOrWhiteSpace(p.ExePath)
                        && !string.Equals(p.ExePath, exe, StringComparison.OrdinalIgnoreCase);
                    FileLogger.Diag("paths", "[" + mode + "] 判定版本变化=" + versionChanged
                        + "  旧=" + p.ExePath + "  新=" + exe);
                    p.ExePath = exe;
                    AppendLog(new LogEntry(LogLevel.Info, Localizer.Tf("log.fr.autoDetectExe", "已自动定位主程序：{0}", exe)));
                    if (versionChanged)
                    {
                        // 版本切换：整组路径一起重建，避免"exe 是新版、报告和缓存还是旧版"
                        RelinkPathsToExe(mode, p, exe);
                    }
                }
            }

            // 进程名：主程序已定位却仍为空时，按 exe 文件名补齐
            if (string.IsNullOrWhiteSpace(p.ProcessName) && !string.IsNullOrWhiteSpace(p.ExePath))
                p.ProcessName = Path.GetFileNameWithoutExtension(p.ExePath);

            // 异常记录：为空或其目录不存在才补齐。按命名规则推导的预期路径即使 _bugreports
            // 目录尚未生成（新装未崩溃过）也算有效，不因目录缺失被反复覆盖或重复记日志。
            // 优先用"锚定在 p.ExePath 上"的预期路径——FindBugReportPath 锚定的是最高年份的安装目录，
            // 多版本共存时可能指向与当前 exe 不同的版本。
            C4dPathLocator.TryGetExpectedPaths(mode, p.ExePath, out _, out string expected, out _);
            bool alreadyExpected = !string.IsNullOrWhiteSpace(expected) &&
                                   string.Equals(p.ReportPath, expected, StringComparison.OrdinalIgnoreCase);
            if (!alreadyExpected &&
                (string.IsNullOrWhiteSpace(p.ReportPath) || !Directory.Exists(Path.GetDirectoryName(p.ReportPath))))
            {
                string rep = expected ?? C4dPathLocator.FindBugReportPath(mode);
                FileLogger.Diag("paths", "[" + mode + "] 异常记录需补齐：现值=" + p.ReportPath
                    + "  目录存在=" + (!string.IsNullOrWhiteSpace(p.ReportPath) && Directory.Exists(Path.GetDirectoryName(p.ReportPath)))
                    + "  探测结果=" + (rep ?? "<未找到>")
                    + "  预期路径=" + (expected ?? "<无>"));
                if (rep != null)
                {
                    p.ReportPath = rep;
                    AppendLog(new LogEntry(LogLevel.Info, Localizer.Tf("log.fr.autoDetectReport", "已自动定位异常记录：{0}", rep)));
                }
            }

            FileLogger.Diag("paths", "[" + mode + "] 路径最终值：exe=" + p.ExePath
                + "  proc=" + p.ProcessName + "  report=" + p.ReportPath + "  cache=" + p.CachePath);
        }

        /// <summary>
        /// 主程序版本变化时，按新 exe 的年份 + %APPDATA%\Maxon 里的版本哈希，
        /// 把进程名、异常记录、Team Render 缓存路径整组重建为预期路径（不要求目标目录已存在）。
        /// 哈希推导不出来时只更新进程名，其余保持原值交回兜底逻辑，绝不猜错路径。
        /// </summary>
        private void RelinkPathsToExe(RenderMode mode, ModeProfile p, string exe)
        {
            if (C4dPathLocator.TryGetExpectedPaths(mode, exe,
                out string proc, out string report, out string cache))
            {
                FileLogger.Diag("paths", "[" + mode + "] 联动重建前：proc=" + p.ProcessName
                    + "  report=" + p.ReportPath + "  cache=" + p.CachePath);
                p.ProcessName = proc;
                p.ReportPath = report;
                if (mode == RenderMode.TeamRender && !string.IsNullOrWhiteSpace(cache))
                    p.CachePath = cache;
                FileLogger.Diag("paths", "[" + mode + "] 联动重建后：proc=" + p.ProcessName
                    + "  report=" + p.ReportPath + "  cache=" + p.CachePath);
                AppendLog(new LogEntry(LogLevel.Info,
                    Localizer.Tf("log.fr.pathRelink", "主程序版本已变更，进程名/异常记录/缓存路径已一并更新。")));
            }
            else
            {
                FileLogger.Diag("paths", "[" + mode + "] 联动重建失败（哈希/年份推导不出），仅更新进程名，exe=" + exe);
                p.ProcessName = Path.GetFileNameWithoutExtension(exe);
            }
        }

        /// <summary>
        /// 启动时遍历三种模式做一次版本漂移检测：若某模式保存的主程序路径指向已卸载的旧版本，
        /// 或异常记录路径的年份与主程序不一致，则按新版本整组重建。避免只有当前可见模式被刷新、
        /// 其它两个模式仍停留在旧版本路径（切换过去才渲染失败）。
        /// </summary>
        private void RefreshAllProfilesPaths()
        {
            foreach (RenderMode m in new[] { RenderMode.TeamRender, RenderMode.Cinema4D, RenderMode.Commandline })
            {
                ModeProfile p = _cfg.ProfileOf(m);
                if (p == null) continue;

                int exeYear = C4dPathLocator.ExeYear(p.ExePath);
                int reportYear = C4dPathLocator.VersionYearOf(p.ReportPath);
                int cacheYear = C4dPathLocator.VersionYearOf(p.CachePath);

                // exe 缺失或为空都算"需要处理"：空的走探测补齐，失效的走重新定位
                bool exeMissing = string.IsNullOrWhiteSpace(p.ExePath) || !File.Exists(p.ExePath);
                bool reportDrift = reportYear > 0 && exeYear > 0 && reportYear != exeYear;
                bool cacheDrift = m == RenderMode.TeamRender && cacheYear > 0 && exeYear > 0 && cacheYear != exeYear;

                FileLogger.Diag("paths", "[启动巡检 " + m + "] exe缺失=" + exeMissing
                    + "  exe年份=" + exeYear + "  report年份=" + reportYear + "  cache年份=" + cacheYear
                    + "  report漂移=" + reportDrift + "  cache漂移=" + cacheDrift);

                if (!exeMissing && !reportDrift && !cacheDrift) continue;

                // 复用同一套重定位 + 联动逻辑：失效的 exe 会被重新定位并触发整组重建；
                // exe 仍有效但报告/缓存年份漂移时，直接按 exe 重建整组。
                if (exeMissing)
                {
                    EnsurePathsAuto(m, p);
                }
                else
                {
                    RelinkPathsToExe(m, p, p.ExePath);
                }
            }
        }

        /// <summary>按模式切换分组可见性，并把该模式已存参数灌入控件。</summary>
        private void ApplyModeToUi(RenderMode mode)
        {
            bool frame = IsFrameMode(mode);
            grpTeamRender.Visible = !frame;
            grpFrame.Visible = frame;
            progressBar.Visible = frame;

            ModeProfile p = _cfg.ProfileOf(mode);
            EnsurePathsAuto(mode, p);   // 路径为空/失效时自动探测（只读、无管理员），找不到留空让用户浏览
            if (frame)
            {
                // 全局参数
                txtFrExe.Text = p.ExePath;
                txtFrProc.Text = p.ProcessName;
                txtFrReport.Text = p.ReportPath;
                numFrCooldown.Value = Clamp(p.CooldownSeconds, numFrCooldown);
                numFrInterval.Value = Clamp(p.FrameCheckIntervalSeconds, numFrInterval);
                numFrRetry.Value = Clamp(p.MaxAbnormalCount, numFrRetry);
                numFrFail.Value = Clamp(p.MaxFrameFailCount, numFrFail);
                cmbFrOnFail.SelectedIndex = p.OnFail == OnFailBehaviour.Stop ? 0 : 1;

                // 任务列表
                _tasks = p.Tasks;
                if (_tasks == null) { _tasks = new List<RenderTask>(); p.Tasks = _tasks; }
                RefreshTaskList();
                if (lstTasks.Items.Count > 0)
                {
                    _suppressTaskSelect = true;
                    lstTasks.SelectedIndex = 0;
                    _suppressTaskSelect = false;
                    LoadTaskToUi(0);
                }
                else
                {
                    SetTaskDetailEnabled(false);
                }
            }
            else
            {
                txtTrExe.Text = p.ExePath;
                txtTrProc.Text = p.ProcessName;
                numTrPort.Value = Clamp(p.Port, numTrPort);
                numTrInterval.Value = Clamp(p.CheckIntervalSeconds, numTrInterval);
                numTrHang.Value = Clamp(p.MaxHangCount, numTrHang);
                numTrWork.Value = Clamp(p.WorkingMinutes, numTrWork);
                numTrRest.Value = Clamp(p.RestMinutes, numTrRest);
                txtTrReport.Text = p.ReportPath;
                txtTrCache.Text = p.CachePath;
                chkTrClearCache.Checked = p.ClearCache;
            }
        }

        private static decimal Clamp(int v, NumericUpDown num)
        {
            if (v < (int)num.Minimum) return num.Minimum;
            if (v > (int)num.Maximum) return num.Maximum;
            return v;
        }

        // ---------- 任务队列 UI ----------

        /// <summary>刷新 ListBox 显示内容并保留选中。</summary>
        private void RefreshTaskList()
        {
            if (_tasks == null) return;
            int sel = lstTasks.SelectedIndex;
            _suppressTaskSelect = true;
            lstTasks.BeginUpdate();
            lstTasks.Items.Clear();
            for (int i = 0; i < _tasks.Count; i++)
                lstTasks.Items.Add($"{i + 1}.{_tasks[i].DisplayLabel}");
            if (sel >= 0 && sel < lstTasks.Items.Count) lstTasks.SelectedIndex = sel;
            else if (lstTasks.Items.Count > 0) lstTasks.SelectedIndex = 0;
            lstTasks.EndUpdate();
            _suppressTaskSelect = false;
            UpdateTaskButtons();
        }

        /// <summary>按选中状态启用/禁用任务操作按钮。</summary>
        private void UpdateTaskButtons()
        {
            int sel = lstTasks.SelectedIndex;
            bool has = sel >= 0;
            btnTaskRemove.Enabled = has;
            btnTaskUp.Enabled = has && sel > 0;
            btnTaskDown.Enabled = has && sel < lstTasks.Items.Count - 1;
            SetTaskDetailEnabled(has);
        }

        /// <summary>启用/禁用选中任务编辑区控件。</summary>
        private void SetTaskDetailEnabled(bool enabled)
        {
            txtFrScene.Enabled = enabled;
            btnFrScene.Enabled = enabled;
            txtFrOutput.Enabled = enabled;
            btnFrOutput.Enabled = enabled;
            numFrStart.Enabled = enabled;
            numFrEnd.Enabled = enabled;
            numMaxChunk.Enabled = enabled;
            numFrTimeout.Enabled = enabled;
            btnFrPreview.Enabled = enabled;
        }

        /// <summary>ListBox 选中变化：先提交旧选中项编辑，再加载新选中项。</summary>
        private void OnTaskSelected()
        {
            if (_suppressTaskSelect || !_uiReady) return;
            // 提交前一个任务的编辑（通过 Tag 记住上次选中）
            CommitTaskFromUi();
            int idx = lstTasks.SelectedIndex;
            if (idx >= 0 && idx < _tasks.Count)
                LoadTaskToUi(idx);
            UpdateTaskButtons();
        }

        /// <summary>把指定索引的任务参数加载到 UI 控件。</summary>
        private void LoadTaskToUi(int idx)
        {
            if (_tasks == null || idx < 0 || idx >= _tasks.Count) return;
            var t = _tasks[idx];
            _suppressTaskSelect = true;
            txtFrScene.Text = t.SceneFile ?? string.Empty;
            txtFrOutput.Text = t.OutputTemplate ?? string.Empty;
            numFrStart.Value = Clamp(t.StartFrame, numFrStart);
            numFrEnd.Value = Clamp(t.EndFrame, numFrEnd);
            string spec = t.FrameSpec ?? string.Empty;
            txtFrameSpec.Text = spec;
            chkFrameSpec.Checked = spec.Trim().Length > 0;   // 旧数据 FrameSpec 为空 => 帧范围模式
            ApplyFrameMode();
            numMaxChunk.Value = Clamp(t.MaxChunkLength, numMaxChunk);
            numFrTimeout.Value = Clamp(t.FrameTimeoutSeconds, numFrTimeout);
            _suppressTaskSelect = false;
            UpdateRangeCount();
            lstTasks.Tag = idx; // 记住当前加载的索引
        }

        /// <summary>把 UI 控件值写回当前选中的任务对象。</summary>
        private void CommitTaskFromUi()
        {
            if (_tasks == null) return;
            int idx = lstTasks.Tag is int ti ? ti : lstTasks.SelectedIndex;
            if (idx < 0 || idx >= _tasks.Count) return;
            var t = _tasks[idx];
            t.SceneFile = txtFrScene.Text.Trim();
            t.OutputTemplate = txtFrOutput.Text.Trim();
            t.StartFrame = (int)numFrStart.Value;
            t.EndFrame = (int)numFrEnd.Value;
            // 仅帧串模式写入帧串；关闭时清空，回退到起止帧（兼容旧数据与两种模式切换）
            t.FrameSpec = chkFrameSpec.Checked ? txtFrameSpec.Text.Trim() : string.Empty;
            t.MaxChunkLength = (int)numMaxChunk.Value;
            t.FrameTimeoutSeconds = (int)numFrTimeout.Value;
        }

        /// <summary>任务数上限：列表与启动校验共用（到达后拒绝添加/启动并弹窗提示）。</summary>
        private const int MaxTaskCount = 99;

        /// <summary>
        /// 编辑区参数变化：立即写回当前选中任务（内存配置），并同步刷新列表项显示。
        /// 程序性赋值（LoadTaskToUi 等）经 _suppressTaskSelect 抑制，不触发。
        /// </summary>
        private void OnTaskEditChanged()
        {
            if (_suppressTaskSelect || !_uiReady) return;
            CommitTaskFromUi();
            int idx = lstTasks.Tag is int ti ? ti : lstTasks.SelectedIndex;
            if (_tasks == null || idx < 0 || idx >= _tasks.Count) return;
            _suppressTaskSelect = true;
            lstTasks.Items[idx] = $"{idx + 1}.{_tasks[idx].DisplayLabel}";
            _suppressTaskSelect = false;
        }

        /// <summary>添加任务：复制当前选中项（或空白）追加到末尾并选中；主键=现有最大值+1（删除不回收）。
        /// 任务数达上限（99）或主键达 int 上限时拒绝添加并弹窗提示（防护，正常使用到不了）。</summary>
        private void OnTaskAdd()
        {
            if (_tasks == null) return;
            if (_tasks.Count >= MaxTaskCount)
            {
                MessageBox.Show(this,
                    Localizer.Tf("msg.taskLimit", "任务数已达上限 {0} 个，无法继续添加。", MaxTaskCount),
                    Localizer.T("msg.limitTitle", "无法添加"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            CommitTaskFromUi();
            RenderTask newTask;
            int sel = lstTasks.SelectedIndex;
            if (sel >= 0 && sel < _tasks.Count)
                newTask = _tasks[sel].Clone();
            else
                newTask = RenderTask.CreateDefault();
            int maxId = 0;
            foreach (var t in _tasks) { if (t.TaskId > maxId) maxId = t.TaskId; }
            if (maxId >= int.MaxValue)
            {
                MessageBox.Show(this,
                    Localizer.T("msg.taskIdLimit", "任务编号已达 int 上限（2147483647），无法继续添加。"),
                    Localizer.T("msg.limitTitle", "无法添加"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            newTask.TaskId = maxId + 1;
            _tasks.Add(newTask);
            int newIdx = _tasks.Count - 1;
            LoadTaskToUi(newIdx);   // 先同步编辑区与 Tag，再改选中，防错位提交
            RefreshTaskList();
            lstTasks.SelectedIndex = newIdx;
            UpdateTaskButtons();
        }

        /// <summary>删除选中任务。</summary>
        private void OnTaskRemove()
        {
            if (_tasks == null) return;
            int sel = lstTasks.SelectedIndex;
            if (sel < 0 || sel >= _tasks.Count) return;
            lstTasks.Tag = -1; // 编辑区数据即将失效，抑制结构性操作期间的错位提交
            _tasks.RemoveAt(sel);
            RefreshTaskList();
            if (_tasks.Count > 0)
            {
                int newSel = Math.Min(sel, _tasks.Count - 1);
                LoadTaskToUi(newSel);
                lstTasks.SelectedIndex = newSel;
            }
            else
            {
                SetTaskDetailEnabled(false);
            }
            UpdateTaskButtons();
        }

        /// <summary>上移/下移选中任务。delta=-1 上移，+1 下移。</summary>
        private void OnTaskMove(int delta)
        {
            if (_tasks == null) return;
            int sel = lstTasks.SelectedIndex;
            int target = sel + delta;
            if (sel < 0 || target < 0 || target >= _tasks.Count) return;
            CommitTaskFromUi();
            var tmp = _tasks[sel];
            _tasks[sel] = _tasks[target];
            _tasks[target] = tmp;
            LoadTaskToUi(target);   // 先同步编辑区与 Tag 到新位置，防错位提交
            RefreshTaskList();
            lstTasks.SelectedIndex = target;
            UpdateTaskButtons();
        }

        // ---------- 提交与校验 ----------

        /// <summary>提交当前模式的全部编辑（全局+任务）到配置对象。</summary>
        private void CommitAll()
        {
            CommitGlobalProfile();
            if (IsFrameMode(_cfg.Mode))
                CommitTaskFromUi();
        }

        /// <summary>把全局参数控件值写回当前模式的 ModeProfile。</summary>
        private void CommitGlobalProfile()
        {
            RenderMode mode = _cfg.Mode;
            ModeProfile p = _cfg.ProfileOf(mode) ?? ModeProfile.ForPreset(mode);

            if (IsFrameMode(mode))
            {
                p.ExePath = txtFrExe.Text.Trim();
                p.ProcessName = txtFrProc.Text.Trim();
                p.ReportPath = txtFrReport.Text.Trim();
                p.CooldownSeconds = (int)numFrCooldown.Value;
                p.FrameCheckIntervalSeconds = (int)numFrInterval.Value;
                p.MaxAbnormalCount = (int)numFrRetry.Value;
                p.MaxFrameFailCount = (int)numFrFail.Value;
                p.OnFail = cmbFrOnFail.SelectedIndex == 1 ? OnFailBehaviour.Skip : OnFailBehaviour.Stop;
                // 同步任务列表引用
                if (_tasks != null) p.Tasks = _tasks;
            }
            else
            {
                p.ExePath = txtTrExe.Text.Trim();
                p.ProcessName = txtTrProc.Text.Trim();
                p.Port = (int)numTrPort.Value;
                p.CheckIntervalSeconds = (int)numTrInterval.Value;
                p.MaxHangCount = (int)numTrHang.Value;
                p.WorkingMinutes = (int)numTrWork.Value;
                p.RestMinutes = (int)numTrRest.Value;
                p.ReportPath = txtTrReport.Text.Trim();
                p.CachePath = txtTrCache.Text.Trim();
                p.ClearCache = chkTrClearCache.Checked;
            }

            _cfg.SetProfile(mode, p);
        }

        // ---------- 启动 / 停止 ----------

        /// <summary>启动：提交并校验参数、落盘、按模式建控制器并启动。</summary>
        private void StartCurrent()
        {
            CommitAll();

            ModeProfile p = _cfg.ProfileOf(_cfg.Mode);
            FileLogger.Diag("start", "点击启动：模式=" + _cfg.Mode
                + "  exe=" + p?.ExePath + "  proc=" + p?.ProcessName + "  report=" + p?.ReportPath);

            if (!ValidateProfile(p, out string err))
            {
                FileLogger.Diag("start", "参数校验未通过：" + err);
                AppendLog(new LogEntry(LogLevel.Error, Localizer.T("msg.badPrefix", "参数校验未通过：") + err));
                MessageBox.Show(err, Localizer.T("msg.cantStartTitle", "无法启动"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool saved = _cfg.Save(out string saveErr);
            FileLogger.Diag("start", "配置落盘：" + (saved ? "成功" : "失败 " + saveErr));

            _controller = IsFrameMode(_cfg.Mode)
                ? (IRenderController)new FrameRenderController()
                : new TeamRenderController();
            if (_controller is FrameRenderController frc)
            {
                frc.PreexistingHandler = AskPreexisting;
                // 窗口类信号（无响应/无窗口卡死）只对 Cinema 4D.exe 有意义；Commandline 无界面，不做窗口检测
                frc.GuiMode = _cfg.Mode == RenderMode.Cinema4D;
            }
            _controller.Log += OnControllerLog;
            _controller.StatusChanged += OnControllerStatus;
            _controller.FrameProgressChanged += OnControllerProgress;

            SetRunningUi(true);
            try
            {
                _controller.Start(p);
                FileLogger.Diag("start", "控制器已启动：" + _controller.GetType().Name);
            }
            catch (Exception ex)
            {
                FileLogger.Exception("start", ex);
                throw;
            }
        }

        /// <summary>
        /// 发现非本工具启动的同名进程：UI 线程弹窗询问「照杀 / 停止队列」，
        /// 带 10 分钟倒计时，到点无操作默认照杀（C4D 单例限制，不杀就无法继续渲染）。
        /// </summary>
        private PreexistingChoice AskPreexisting(int foreignCount)
        {
            if (InvokeRequired)
                return (PreexistingChoice)Invoke(new Func<int, PreexistingChoice>(AskPreexisting), foreignCount);

            string name = _cfg.ProfileOf(_cfg.Mode)?.ProcessName ?? "渲染";
            const int timeoutSec = 600; // 10 分钟

            using (var dlg = new Form())
            {
                dlg.Text = Localizer.T("dlg.foreignTitle", "发现非本工具启动的渲染进程");
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ClientSize = new Size(460, 200);
                dlg.ShowInTaskbar = false;

                var lbl = new Label
                {
                    AutoSize = false,
                    Bounds = new Rectangle(16, 16, 428, 110),
                    Text = Localizer.Tf("dlg.foreignBody",
                        "检测到 {0} 个非本工具启动的「{1}」进程。\n\nC4D 有单例限制，必须先结束它们才能继续渲染。\n\n点「照杀」＝结束这些进程并继续队列；\n点「停止队列」＝停止调度，不动这些进程。",
                        foreignCount, name)
                };
                var lblCountdown = new Label
                {
                    AutoSize = false,
                    Bounds = new Rectangle(16, 130, 428, 22),
                    ForeColor = Color.DarkOrange,
                    Text = Localizer.Tf("dlg.foreignTimeout", "{0} 秒后若无操作，将自动照杀。", timeoutSec)
                };
                var btnKill = new Button
                {
                    Text = Localizer.T("dlg.foreignKill", "照杀"),
                    Bounds = new Rectangle(244, 160, 96, 28),
                    DialogResult = DialogResult.Yes
                };
                var btnAbort = new Button
                {
                    Text = Localizer.T("dlg.foreignAbort", "停止队列"),
                    Bounds = new Rectangle(348, 160, 96, 28),
                    DialogResult = DialogResult.No
                };
                dlg.Controls.Add(lbl);
                dlg.Controls.Add(lblCountdown);
                dlg.Controls.Add(btnKill);
                dlg.Controls.Add(btnAbort);
                dlg.AcceptButton = btnKill;
                dlg.CancelButton = btnAbort;

                int left = timeoutSec;
                using (var timer = new System.Windows.Forms.Timer { Interval = 1000 })
                {
                    timer.Tick += (s, e) =>
                    {
                        left--;
                        if (left <= 0)
                        {
                            timer.Stop();
                            FileLogger.Diag("ui", "非本工具进程询问超时（10 分钟无操作），自动照杀");
                            dlg.DialogResult = DialogResult.Yes;
                            dlg.Close();
                        }
                        else
                        {
                            lblCountdown.Text = Localizer.Tf("dlg.foreignTimeout", "{0} 秒后若无操作，将自动照杀。", left);
                        }
                    };
                    timer.Start();
                    var r = dlg.ShowDialog(this);
                    timer.Stop();

                    // Esc / 关窗会得到 Cancel，按"停止队列"处理（保守不动别人进程）
                    if (r == DialogResult.Yes) return PreexistingChoice.KillAndStart;
                    return PreexistingChoice.Abort;
                }
            }
        }

        private void StopCurrent()
        {
            FileLogger.Diag("stop", "点击停止：控制器运行中=" + (_controller != null && _controller.IsRunning));
            if (_controller != null && _controller.IsRunning)
                _controller.Stop();
        }

        /// <summary>校验参数是否可启动。</summary>
        private bool ValidateProfile(ModeProfile p, out string error)
        {
            error = null;
            if (p == null) { error = Localizer.T("msg.badNull", "未选择模式。"); return false; }
            if (string.IsNullOrWhiteSpace(p.ExePath)) { error = Localizer.T("msg.badExe", "主程序路径为空。"); return false; }
            if (string.IsNullOrWhiteSpace(p.ProcessName)) { error = Localizer.T("msg.badProc", "进程名称为空。"); return false; }
            if (string.IsNullOrWhiteSpace(p.ReportPath)) { error = Localizer.T("msg.badReport", "异常记录文件路径为空。"); return false; }

            if (IsFrameMode(_cfg.Mode))
            {
                if (p.Tasks == null || p.Tasks.Count == 0)
                {
                    error = Localizer.T("msg.noTasks", "任务队列为空，请至少添加一个任务。");
                    return false;
                }
                if (p.Tasks.Count > MaxTaskCount)
                {
                    error = Localizer.Tf("msg.tooManyTasks", "任务数超过上限 {0} 个。", MaxTaskCount);
                    return false;
                }
                for (int i = 0; i < p.Tasks.Count; i++)
                {
                    var t = p.Tasks[i];
                    string prefix = Localizer.Tf("msg.taskN", "任务 {0}: ", i + 1);
                    if (string.IsNullOrWhiteSpace(t.SceneFile)) { error = prefix + Localizer.T("msg.badScene", "工程文件为空。"); return false; }
                    if (string.IsNullOrWhiteSpace(t.FrameSpec))
                    {
                        if (t.StartFrame > t.EndFrame) { error = prefix + Localizer.T("msg.badRange", "起始帧不能大于结束帧。"); return false; }
                    }
                    else if (t.GetFrames().Count == 0)
                    {
                        error = prefix + Localizer.T("msg.badFrameSpec", "帧串无有效帧号。"); return false;
                    }
                    if (string.IsNullOrWhiteSpace(t.OutputTemplate)) { error = prefix + Localizer.T("msg.templateEmpty", "输出模板为空。"); return false; }
                    if (!HasFrameToken(t.OutputTemplate)) { error = prefix + Localizer.T("msg.templateNoToken", "输出模板缺少帧号占位符，应形如 Image_****.png。"); return false; }
                }
            }
            return true;
        }

        private static bool HasFrameToken(string template)
            => System.Text.RegularExpressions.Regex.IsMatch(template, @"\*+");

        /// <summary>运行中禁用参数编辑与模式切换，停止后恢复。</summary>
        private void SetRunningUi(bool running)
        {
            btnStart.Enabled = !running;
            btnStop.Enabled = running;
            cmbMode.Enabled = !running;
            grpTeamRender.Enabled = !running;
            grpFrame.Enabled = !running;
        }

        // ---------- 控制器事件 ----------

        private void OnControllerLog(object sender, LogEntry entry)
        {
            if (IsDisposed) return;
            try { BeginInvoke(new Action(() => AppendLog(entry))); } catch { }
        }

        private void OnControllerStatus(object sender, RunnerStatus status)
        {
            if (IsDisposed) return;
            try { BeginInvoke(new Action(() => ApplyStatus(status))); } catch { }
        }

        private void OnControllerProgress(object sender, FrameProgressInfo info)
        {
            if (IsDisposed) return;
            try { BeginInvoke(new Action(() => ApplyProgress(info))); } catch { }
        }

        private void AppendLog(LogEntry entry)
        {
            // 先落盘再上界面：界面可能被裁剪（TrimLog）或因异常未能刷新，文件日志是排查依据
            FileLogger.Write(entry.Level, entry.Message);

            Color color = entry.Level == LogLevel.Error ? Color.Firebrick
                        : entry.Level == LogLevel.Warn ? Color.DarkOrange
                        : Color.Black;
            rtbLog.SelectionStart = rtbLog.TextLength;
            rtbLog.SelectionLength = 0;
            rtbLog.SelectionColor = color;
            rtbLog.AppendText($"[{entry.Time:HH:mm:ss}] {entry.Message}\n");
            rtbLog.SelectionColor = Color.Black;
            rtbLog.ScrollToCaret();
            TrimLog();
        }

        private const int MaxLogLines = 1500;
        private const int MaxLogChars = 150000;
        private const int LogTrimKeep = 1000;

        private void TrimLog()
        {
            if (rtbLog.Lines.Length <= MaxLogLines && rtbLog.TextLength <= MaxLogChars) return;
            int lines = rtbLog.Lines.Length;
            int keep = Math.Min(LogTrimKeep, lines / 2);
            int drop = lines - keep;
            if (drop <= 0) return;
            int cutIndex = rtbLog.GetFirstCharIndexFromLine(drop);
            if (cutIndex <= 0) return;
            rtbLog.Select(0, cutIndex);
            rtbLog.SelectedText = string.Empty;
            rtbLog.Select(rtbLog.TextLength, 0);
        }

        private void ApplyStatus(RunnerStatus status)
        {
            _lastStatus = status;
            switch (status)
            {
                case RunnerStatus.Running:
                    lblStatusDot.BackColor = Color.ForestGreen;
                    if (chkKeepAwake.Checked) KeepAwake.Enable();
                    break;
                case RunnerStatus.Stopping:
                    lblStatusDot.BackColor = Color.DarkOrange;
                    break;
                case RunnerStatus.Error:
                    lblStatusDot.BackColor = Color.Firebrick;
                    KeepAwake.Disable();
                    SetRunningUi(false);
                    break;
                default:
                    lblStatusDot.BackColor = Color.Gray;
                    KeepAwake.Disable();
                    SetRunningUi(false);
                    break;
            }
            SetStatusText();
        }

        private void ApplyProgress(FrameProgressInfo info)
        {
            if (info.Total <= 0) return;
            progressBar.Maximum = info.Total;
            progressBar.Value = Math.Min(info.Completed, info.Total);
        }

        // ---------- 输出名预览/校验 ----------

        private void OnPreviewOutput()
        {
            if (!IsFrameMode(_cfg.Mode))
            {
                MessageBox.Show(this, Localizer.T("msg.needFrameMode", "工程文件与输出模板用于单帧/分块模式，请先切到 Cinema 4D 或 Commandline 模式。"),
                    Localizer.T("msg.previewTitleShort", "预览输出名"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            CommitTaskFromUi();
            int idx = lstTasks.SelectedIndex;
            if (idx < 0 || _tasks == null || idx >= _tasks.Count)
            {
                MessageBox.Show(this, Localizer.T("msg.noTaskSelected", "请先选中一个任务。"),
                    Localizer.T("msg.previewTitleShort", "预览输出名"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var task = _tasks[idx];

            if (string.IsNullOrWhiteSpace(task.OutputTemplate))
            {
                MessageBox.Show(this, Localizer.T("msg.templateEmpty", "输出模板为空。"),
                    Localizer.T("msg.previewTitleShort", "预览输出名"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!HasFrameToken(task.OutputTemplate))
            {
                MessageBox.Show(this, Localizer.T("msg.templateNoToken", "输出模板缺少帧号占位符，应形如 Image_****.png（星号个数=补零位数）。"),
                    Localizer.T("msg.previewTitleShort", "预览输出名"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string startPath = FrameScanner.FramePath(task.OutputTemplate, task.StartFrame);
            string endPath = FrameScanner.FramePath(task.OutputTemplate, task.EndFrame);
            var sb = new StringBuilder();
            sb.AppendLine(Localizer.Tf("dlg.preStartFrame", "起始帧 {0} → {1}", task.StartFrame, startPath));
            sb.AppendLine(Localizer.Tf("dlg.preEndFrame", "结束帧 {0} → {1}", task.EndFrame, endPath));
            sb.AppendLine();

            string dir = Path.GetDirectoryName(startPath);
            bool dirOk = !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
            if (!dirOk)
            {
                sb.AppendLine(Localizer.T("dlg.preDirNotExist", "输出目录尚不存在："));
                sb.AppendLine("  " + dir);
                sb.AppendLine(Localizer.T("dlg.preWillCreate", "（开始渲染时会自动创建，属正常情况）"));
            }
            else
            {
                sb.AppendLine(Localizer.Tf("dlg.preDir", "输出目录：{0}", dir));
                var frames = FrameScanner.EnumerateRenderedFrames(task.OutputTemplate);
                if (frames.Count == 0)
                {
                    sb.AppendLine(CountFiles(dir) > 0
                        ? Localizer.T("dlg.preNoMatchWarn", "⚠ 目录里有文件，但没有匹配命名规则的帧号：多半前缀/补零位数/扩展名与工程内实际输出名不一致，请对照修正模板。")
                        : Localizer.T("dlg.preEmpty", "（输出目录为空——全新任务属正常）"));
                }
                else
                {
                    string segs = BuildFrameRanges(Path.GetFileName(task.OutputTemplate), frames);
                    sb.AppendLine(Localizer.Tf("dlg.preCount", "{0} 等 {1} 个文件", segs, frames.Count));
                }
            }

            MessageBox.Show(this, sb.ToString(), Localizer.T("dlg.previewTitle", "输出文件预览 / 校验"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------- 浏览对话框 ----------

        private void BrowseExe(TextBox target)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = Localizer.T("dlg.pickExe", "选择主程序");
                dlg.Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                dlg.CheckFileExists = false;
                TryFill(target, dlg, initialDirOf(target.Text));
            }
        }

        private void BrowseReport(TextBox target)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = Localizer.T("dlg.pickReport", "选择异常记录文件");
                dlg.Filter = "BugReport (_BugReport.txt)|_BugReport.txt|所有文件 (*.*)|*.*";
                dlg.CheckFileExists = false;
                TryFill(target, dlg, initialDirOf(target.Text));
            }
        }

        private void BrowseScene(TextBox target)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = Localizer.T("dlg.pickScene", "选择工程文件");
                dlg.Filter = "Cinema 4D 工程 (*.c4d)|*.c4d|所有文件 (*.*)|*.*";
                dlg.CheckFileExists = false;
                // 取消对话框时不触发加载，避免用旧路径重复解析并覆盖用户已填参数
                if (!TryFill(target, dlg, initialDirOf(target.Text))) return;
            }
            // 选中工程后，直接从 .c4d 二进制读取输出路径与帧范围（不启动 C4D、不依赖 Python）
            TryAutoFillFromScene();
            // 列表显示由 txtFrScene.TextChanged → OnTaskEditChanged 即时接手
        }

        /// <summary>是否正在后台读取工程文件（防止选文件过程中重复触发）。</summary>
        private bool _sceneLoading;

        /// <summary>
        /// 工程文件「…」加载后：在后台线程解析 .c4d 渲染设置，期间显示进度提示，
        /// 读完后回到 UI 线程自动填入输出模板与帧范围。大文件不会卡住界面。
        /// 只在确实读到有效值时覆盖；失败只写日志，不打断选择流程。
        /// </summary>
        private void TryAutoFillFromScene()
        {
            string scene = txtFrScene.Text.Trim();
            if (scene.Length == 0) return;
            if (_sceneLoading) return;

            if (!File.Exists(scene))
            {
                AppendLog(new LogEntry(LogLevel.Warn,
                    Localizer.Tf("log.sceneAutoMissing", "工程文件不存在，跳过渲染设置读取：{0}", scene)));
                return;
            }

            _sceneLoading = true;
            string hint = Localizer.T("log.sceneLoading", "正在读取工程渲染设置，请稍候…");
            using (var dlg = new LoadingDialog(hint))
            {
                var worker = new System.ComponentModel.BackgroundWorker();
                worker.DoWork += (sender, e) =>
                {
                    // 后台线程：只读文件、解析二进制，不触碰任何 UI 控件
                    e.Result = C4dRenderSettingsReader.ReadAll(scene);
                };
                worker.RunWorkerCompleted += (sender, e) =>
                {
                    try
                    {
                        if (e.Error != null)
                            AppendLog(new LogEntry(LogLevel.Warn,
                                Localizer.Tf("log.sceneAutoFail", "读取工程渲染设置失败：{0}", e.Error.Message)));
                        else
                            ApplySceneInfo((List<C4dSceneRenderInfo>)e.Result, scene);
                    }
                    finally
                    {
                        _sceneLoading = false;
                        dlg.Close();   // 结束 ShowDialog 的模态消息循环
                    }
                };
                // 等 dialog 真正显示后再启动后台任务：确保 RunWorkerCompleted 里的
                // dlg.Close() 一定发生在 ShowDialog 的消息循环内，避免极快读取时的关闭竞态。
                dlg.Shown += (sender2, e2) => worker.RunWorkerAsync();
                dlg.ShowDialog(this);   // 模态阻塞至读取完成，用户无法重复操作
                worker.Dispose();
            }
        }

        /// <summary>把后台读到的渲染设置回填到界面（只在 UI 线程调用）。</summary>
        private void ApplySceneInfo(List<C4dSceneRenderInfo> all, string scene)
        {
            try
            {
                C4dSceneRenderInfo info = C4dRenderSettingsReader.PickActive(all);
                bool changed = false;

                if (!string.IsNullOrEmpty(info.OutputTemplate))
                {
                    txtFrOutput.Text = info.OutputTemplate;
                    changed = true;
                }

                if (info.FrameRangeKnown)
                {
                    // 先设结束再设起始，避免中间状态出现「起 > 止」
                    numFrEnd.Value = Clamp(info.EndFrame, numFrEnd);
                    numFrStart.Value = Clamp(info.StartFrame, numFrStart);
                    string spec = info.FrameSpec ?? string.Empty;
                    txtFrameSpec.Text = spec;
                    chkFrameSpec.Checked = spec.Trim().Length > 0;   // 读到不连续帧/步进时切到帧串模式
                    ApplyFrameMode();
                    changed = true;
                }

                if (changed)
                {
                    string output = string.IsNullOrEmpty(info.OutputTemplate)
                        ? Localizer.T("log.sceneAutoNoOutput", "(工程内未设置输出路径)")
                        : info.OutputTemplate;
                    string frames = !string.IsNullOrWhiteSpace(info.FrameSpec)
                        ? info.FrameSpec
                        : (info.FrameRangeKnown
                            ? string.Format("{0}-{1}", info.StartFrame, info.EndFrame)
                            : Localizer.T("log.sceneAutoDynamic", "由 C4D 动态解析，保留手填范围"));
                    AppendLog(new LogEntry(LogLevel.Info,
                        Localizer.Tf("log.sceneAuto", "已读取工程渲染设置（第 {0} 组）：输出 {1}，帧 {2}",
                                      info.BlockIndex + 1, output, frames)));
                }

                if (!string.IsNullOrEmpty(info.Note))
                {
                    LogLevel lv = (info.Truncated || !info.FrameRangeKnown) ? LogLevel.Warn : LogLevel.Info;
                    string text = string.IsNullOrEmpty(info.NoteKey)
                        ? info.Note
                        : Localizer.Tf(info.NoteKey, info.Note, info.NoteArgs ?? new object[0]);
                    AppendLog(new LogEntry(lv, text));
                }

                // 活动组帧范围由 C4D 动态解析时，列出工程内其它「可离线确定」的范围供参考；
                // 不自动跨组拼数据，避免输出路径与帧范围来自不同设置。
                if (!info.FrameRangeKnown)
                {
                    var hints = new List<string>();
                    foreach (var other in all)
                    {
                        if (!ReferenceEquals(other, info) && other.FrameRangeKnown)
                            hints.Add(string.Format("{0}-{1}", other.StartFrame, other.EndFrame));
                    }
                    if (hints.Count > 0)
                        AppendLog(new LogEntry(LogLevel.Info,
                            Localizer.Tf("log.sceneAutoOtherRanges",
                                "工程内另有可离线读取的帧范围：{0}（如需使用，请在 C4D 中设为活动渲染设置后重新加载）",
                                string.Join(", ", hints.ToArray()))));
                }

                // 显式写回：不依赖 TextChanged/ValueChanged（事件可能因 _suppressTaskSelect 被抑制）
                CommitTaskFromUi();
            }
            catch (Exception ex)
            {
                AppendLog(new LogEntry(LogLevel.Warn,
                    Localizer.Tf("log.sceneAutoFail", "读取工程渲染设置失败：{0}", ex.Message)));
            }
        }

        private void BrowseFolder(TextBox target)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                if (Directory.Exists(target.Text)) dlg.SelectedPath = target.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    target.Text = dlg.SelectedPath;
            }
        }

        private void BrowseOutputFolder()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                string dir = initialDirOf(txtFrOutput.Text);
                if (dir != null && Directory.Exists(dir)) dlg.SelectedPath = dir;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string file = Path.GetFileName(txtFrOutput.Text.Trim());
                if (string.IsNullOrEmpty(file)) file = "Image_****.png";
                txtFrOutput.Text = Path.Combine(dlg.SelectedPath, file);
            }
        }

        private static string initialDirOf(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Path.GetDirectoryName(path); } catch { return null; }
        }

        private static int CountFiles(string dir)
        {
            try { return Directory.GetFiles(dir).Length; }
            catch { return 0; }
        }

        private static string BuildFrameRanges(string template, List<int> sortedFrames)
        {
            var parts = new List<string>();
            int runStart = sortedFrames[0], runPrev = sortedFrames[0];
            for (int i = 1; i <= sortedFrames.Count; i++)
            {
                bool continues = i < sortedFrames.Count && sortedFrames[i] == runPrev + 1;
                if (continues) { runPrev = sortedFrames[i]; continue; }
                string rep = runStart == runPrev ? $"[{runStart}]" : $"[{runStart},{runPrev}]";
                parts.Add(new System.Text.RegularExpressions.Regex(@"\*+").Replace(template, rep, 1));
                if (i < sortedFrames.Count) { runStart = sortedFrames[i]; runPrev = sortedFrames[i]; }
            }
            return string.Join("，", parts);
        }

        /// <summary>显示文件对话框；返回是否真正选择了文件（取消返回 false，不改动原值）。</summary>
        private bool TryFill(TextBox target, OpenFileDialog dlg, string initialDir)
        {
            if (initialDir != null && Directory.Exists(initialDir)) dlg.InitialDirectory = initialDir;
            if (dlg.ShowDialog(this) != DialogResult.OK) return false;
            target.Text = dlg.FileName;
            return true;
        }

        // ---------- 关闭 ----------

        private void OnFormClosingHandler(object sender, FormClosingEventArgs e)
        {
            _uiReady = false;
            ShutdownProbe(); // 停采样定时器并释放 PDH 句柄
            if (_controller != null && _controller.IsRunning)
            {
                _controller.Stop();
                System.Threading.Thread.Sleep(200);
            }
            KeepAwake.Disable(); // 关窗即解除防睡眠置位（进程退出系统也会自动回收）
            CommitAll();
            _cfg.Save(out _);
        }
    }
}
