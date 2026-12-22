# Render Server GUI

Cinema 4D 渲染看门狗与多任务逐帧/分块调度器（Windows 桌面 GUI）  
A Cinema 4D watchdog + multi-task per-frame/chunk render scheduler (Windows desktop GUI)

---

## 模式 / Modes

| 模式 / Mode | 说明 / Description |
|---|---|
| **Team Render（看门狗）** | 常驻监控 `Cinema 4D Team Render Client.exe`，无响应/端口断开/崩溃报告连续达上限即杀并重启；含过热自动休息。Keeps the Team Render client alive; auto-restarts on hangs or crash reports. |
| **Cinema 4D.exe（多任务队列）** | GUI 进程按任务队列串行逐帧/分块渲染，异常自动接续。GUI process, queued per-frame/chunk rendering with auto-resume. |
| **Commandline.exe（多任务队列）** | 与上一模式同一段代码。Same code as above. |

## 关键特性 / Key Features

- **多任务队列** / Task queue  
  C4D / Commandline 各支持最多 99 个任务串行执行；每任务独立设置工程文件、输出模板、帧范围、最大分块与无进展超时，冷却/检查间隔/异常次数等全局共用；非首个任务启动前先等一次帧间冷却。  
  Up to 99 tasks per frame mode run in order; each task has its own project file, output template, frame range, chunk size and no-progress timeout, while cooldowns, intervals and failure limits are global; an inter-task cooldown precedes every start but the first.
- **任务主键** / Task IDs  
  列表显示「序号.任务NNN  工程名 [起-止]」；主键添加时按现有最大值+1 分配、删除不回收（号可不连续），不可编辑，仅作存档标识。  
  Items show "No.TaskNNN  scene [start-end]"; IDs auto-increment on add, are never reused after delete, are read-only, and serve as archive keys only.
- **单帧/分块 N** / Per-frame == chunk with N=1  
  最大分块长度 N≥1（自动夹到任务范围），N=5 时一个进程连渲 5 帧。  
  Max chunk length N≥1 (clamped to the task range); N=5 renders 5 frames per process.
- **帧状态表与块尾限位** / Frame state table & chunk-tail clamp  
  任务启动、渲染进程未拉起时一次目录枚举建表，运行期游标推进与块尾判定只查内存；块尾停在下一个已落定帧之前，避免 `-frame a b 1` 连续区间覆盖重渲已有成品。  
  At each task start (no render process running) one directory enumeration builds a frame state table; cursor and chunk-tail checks are in-memory only. The chunk tail stops before the next settled frame so the continuous `-frame a b 1` range never overwrites finished output.
- **进度判定** / Progress detection  
  历史产物须"存在·非空·距写入≥帧间冷却"才算落定；块结算以"进程已退出 + 产物存在且非空"为准（句柄已关即写入完成），据此续渲与跳过已完成帧。  
  Historical output is settled only if it exists, is non-empty and hasn't been written for the cooldown; block results use "process exited + output exists and is non-empty" instead.
- **收尾复核** / Finish verification  
  任务结束时复核表中已落定帧在磁盘上是否仍有有效产物；被外部删除或改坏时记告警并列出帧号（不自愈，下次启动重新扫描补渲）。  
  On task finish, settled frames are re-checked on disk; externally deleted or damaged ones are reported (no in-run repair; next start re-scans).
- **异常去抖** / Debounced abnormal counting  
  崩溃报告按时间窗计数：命中+1、达上限才杀、出窗清零。  
  Crash reports are counted within a time window: +1 on hit, kill only at the limit, clear when out of window.
- **挂起=无进展超时** / Hang = no-progress timeout  
  GUI 高负载"无响应"不杀进程；只要产物仍有写入活动（新帧落定或文件更新中）就持续重置计时，块内逐帧产出不空等；超过无进展超时且完全无产物写入才杀进程重试（首现记录、下一轮复查确认）。超时设为 0 即关闭无进展检测（永不因挂起杀进程）。  
  Under heavy load "not responding" is normal; any output write activity (a settled frame or a file being written) keeps resetting the timer, so multi-frame chunks never idle-wait. The process is killed only after the no-progress timeout with zero output writes (first seen, then re-checked next round). Setting the timeout to 0 disables no-progress detection entirely (never kills for hanging).
- **顶栏实时占用率** / Real-time usage in top bar  
  语言下拉右侧常驻显示设备级 `CPU x%  GPU x%  VRAM x%`（PDH + DXGI，零依赖），读不到显示 `--%`。  
  A live `CPU x%  GPU x%  VRAM x%` readout sits in the top bar (PDH + DXGI, zero dependency); unavailable paths show `--%`.
- **块间散热** / Inter-chunk cooldown  
  无渲染进程的空载等待按结果插入 10 / 30 / 60s；自然退出后为「帧间冷却 + 检查间隔」= 60+30=90s，兼顾满载散热。块内 N 帧连渲不插入冷却。  
  Idle waits with no render process: 10 / 30 / 60 s by outcome; after a normal exit it is cooldown + check interval = 60+30 = 90 s. No idle wait inside a chunk.
- **熔断跳任务** / Circuit breaker skips the task  
  连续多块在起点即失败且无进展 → 判全局问题（资产缺失/未烘缓存/授权），跳过当前任务继续下一个，不再终止整场。  
  Consecutive no-progress chunk starts indicate a global issue (missing asset / unbaked cache / license); the current task is skipped and the queue continues.
- **启动前清扫** / Pre-launch sweep  
  队列启动前与每块启动前都扫描同名渲染进程：本工具遗留的直接清；非本工具启动的弹窗询问「照杀 / 停止队列」，10 分钟无操作默认照杀（C4D 单例限制，不杀就起不来）。  
  Before the queue and every block, same-name render processes are swept: tool-owned leftovers are killed directly; foreign ones trigger a dialog (kill / abort queue) with a 10-minute default-to-kill countdown (C4D single-instance limit).
- **多语言** / Localization  
  简体中文/繁體中文/English，界面与后续日志一并切换。  
  zh-CN / zh-HK / en-US, switching UI and subsequent logs together.
- **配置持久化** / Persistent settings  
  所有参数存 `settings.xml`，重启恢复。  
  All parameters are saved to `settings.xml` and restored on restart.
- **渲染时防睡眠与熄屏** / Prevent sleep & display-off during render  
  运行期间置系统执行状态阻止睡眠并保持显示器点亮（避免熄屏后 C4D 2027 启动卡在启动画面）；屏幕保护程序保留不干预。顶部"阻止睡眠"复选框可随时开关，停止/异常/关窗即恢复。  
  While running, the app asserts the system execution state to block sleep and keep the display on (prevents C4D 2027 from stalling on the splash screen after screen-off); the screen saver is left untouched. A top "Prevent sleep" checkbox toggles it live, and stopping / error / closing releases it.
- **单实例** / Single instance  
  同一 exe 只允许运行一份，重复启动会静默退出。  
  Only one instance of the exe may run; duplicate launches exit silently.
- **路径自动定位** / Path auto-detection  
  主程序/异常记录路径为空或失效时，按「.c4d 文件关联 → 注册表卸载项 → Program Files 通配」只读探测（不需管理员）自动填充；异常记录按 exe 版本年份在 `%APPDATA%\Maxon` 匹配对应目录。探测不到则留空由用户浏览选择，绝不猜错路径。  
  When the executable / crash-report path is empty or invalid, it is auto-detected read-only via .c4d file association → uninstall registry → Program Files glob (no admin); the report path is matched under %APPDATA%\Maxon by the exe's version year. If not found it stays blank for manual browse — never a guessed path.
- **路径版本联动** / Version-linked paths  
  主程序版本变化（如 2026 卸载、装上 2027）时，进程名、异常记录、Team Render 缓存路径整组按新版本重建，不再只换 exe、其余仍指向旧版本目录；启动时巡检三个模式，切换过去才发现路径已失效。  
  When the executable version changes (e.g. 2026 uninstalled, 2027 installed), the process name, crash-report and Team Render cache paths are rebuilt as a group for the new version — no more "new exe but paths still on the old version"; all three modes are checked at startup.
- **落盘日志** / File logging  
  每次启动新建一份日志（`logs/render_<时间戳>.log`），界面日志被裁剪也不丢；单份超 20MB 自动轮转，历史最多保留 9 份更旧的自动清理。除常规日志外另有只进文件的诊断埋点（配置加载、路径探测、每次进程启动、每轮轮询状态、块结果与熔断判定、异常堆栈），用于事后排查渲染中断。  
  A new log file is created on every launch (`logs/render_<timestamp>.log`); entries survive UI trimming. Each file rotates past 20MB and at most 9 files are kept. Besides regular logs, file-only diagnostic markers record config load, path detection, every process launch, every polling round, block outcomes and circuit-breaker decisions, plus exception stack traces — for post-mortem troubleshooting.

## 多语言 / Localization

- 翻译在 `i18n/*.txt`：文件名=语言码，每行 `key=value`，首行 `#name=` 显示名。  
  Translations live in `i18n/*.txt`: filename = language code, `key=value` per line, `#name=` display name.
- 加语言=放一个新文件，下拉自动出现。  
  Adding a language = drop in a new file.
- 取词处保留中文备用词，缺键/丢文件自动回退简体中文。  
  Every call site keeps a Chinese fallback; missing keys or files fall back to Simplified Chinese without errors.
- 切换后整套 UI 与后续日志生效，已输出旧日志不变。  
  Switching refreshes the whole UI and subsequent logs; older log lines are left as-is.

## 使用 / Quick Start

1. 在渲染机完成 C4D 授权登录，并手动命令行渲一帧确认出图。  
Log in to C4D once and confirm a manual command-line render works.
2. 选模式，填主程序/进程名/异常记录路径；单帧模式点"+"添加任务。工程文件点「…」选中 `.c4d` 后会自动填入输出模板与帧范围（后台读取，大文件有进度提示），再按需微调分块与无进展超时（设 0 = 不检测）；需要不连续/步进帧时勾选「使用帧串」输入如 `1-3,10`；可继续"+"复制更多任务。  
Pick a mode and fill paths; in frame modes, add tasks with "+". Clicking "…" on the project file auto-fills the output template and frame range from the `.c4d` (background read with a progress dialog for large files) — then tweak chunk size and timeout (0 = disabled); tick "use frame list" for non-consecutive/step frames such as `1-3,10`; "+" duplicates the selected task.
3. 点"预览输出文件名并校验目录"核对命名规则与工程实际输出一致。  
Use "Preview" to confirm the naming rule matches the project's real output.
4. 设全局时间参数后"启动"，队列按顺序执行；每个任务启动时自动扫描全范围识别缺帧，块尾会避开已有成品，无需手工拆分范围。  
Set global timing and Start; the queue runs in order. Each task scans its full range at startup to detect gaps and chunk tails avoid finished frames — no manual range splitting needed.

## 注意 / Caveats

- 输出必须为图片序列，勿用视频格式。  
Output image sequences, not video containers.
- 未烘焙的动力学/布料/粒子缓存会导致中间帧起渲出错画面，先烘焙。  
Unbaked simulations render wrong pixels from mid-range, bake first.
- 分块省冷启动但块内连渲无冷却，N 取小值并保留块间冷却。  
Chunking saves cold starts but renders back-to-back; keep N modest.
- 任务队列上限 99 个；主键达 int 上限同样拒绝添加（防护，正常到不了）。  
The queue holds at most 99 tasks; IDs are also capped at the int limit (safety guard only).
- 每个任务启动进程前检测工程文件是否存在，缺失（路径改动/丢失/误删）则跳过该任务并记日志——否则 C4D 会打开空工程卡在非渲染状态。  
Each task's project file is checked before launch; a missing one (renamed/lost/deleted) skips the task with a log line — otherwise C4D opens an empty scene and stalls.

## 目录 / Layout

```
Render Server GUI/
├─ Program.cs                  入口 + 单例 + 全局异常兜底 / entry + single-instance + exception handler
├─ app.manifest                PerMonitorV2 DPI 感知声明 / high-DPI awareness manifest
├─ App.config                  运行时框架版本 / target framework runtime config
├─ Render Server GUI.csproj    工程文件 / legacy csproj
├─ Models/                     参数与配置 / parameters & config
│  ├─ RenderMode.cs            模式枚举 / mode enum
│  ├─ RenderTask.cs            单条渲染任务（工程/模板/范围/分块/超时）/ one render task
│  ├─ ModeProfile.cs           模式参数集（含任务队列）/ per-mode params incl. task queue
│  └─ AppConfig.cs             settings.xml 持久化 / settings persistence
├─ Properties/
│  └─ AssemblyInfo.cs          程序集信息 / assembly metadata
├─ Services/
│  ├─ IRenderController.cs     控制器契约 / controller contract
│  ├─ TeamRenderController.cs  ① 看门狗 / watchdog
│  ├─ FrameRenderController.cs ②③ 任务队列 + 单帧/分块引擎 / task queue + per-frame & chunk engine
│  ├─ FrameScanner.cs          命名展开、落定判定、目录快照 / naming, settle checks, directory scans
│  ├─ FrameStateMap.cs         任务级帧状态表 / per-task frame state table
│  ├─ C4dPathLocator.cs        主程序与异常记录路径自动定位 / exe & bug-report path auto-detection
│  ├─ C4dRenderSettingsReader.cs 读取 .c4d 二进制渲染设置（输出/帧范围，内存映射单趟块扫描）/ read render settings from .c4d binary
│  ├─ FileLogger.cs            落盘日志与诊断埋点 / file logging & diagnostics
│  ├─ FrameSpec.cs             帧串解析与连续段拆分 / frame-list parsing & arithmetic-run split
│  ├─ ProcessHealth.cs         健康信号 / health signals
│  ├─ HardwareProbe.cs         设备级 CPU/GPU/显存占用率探针（PDH + DXGI）/ device-level usage probe
│  ├─ KeepAwake.cs             渲染时阻止系统睡眠与熄屏 / prevent sleep & display-off during render
│  └─ Localizer.cs             多语言 / i18n
├─ UI/MainForm.cs(+Designer)   界面（自适应布局）/ UI (adaptive layout)
├─ UI/LoadingDialog.cs         读取工程时的异步进度提示 / async progress dialog for project loading
├─ i18n/                       zh-CN / zh-HK / en-US
└─ 逐帧渲染调度流程图.html       流程图 / flowchart
```
