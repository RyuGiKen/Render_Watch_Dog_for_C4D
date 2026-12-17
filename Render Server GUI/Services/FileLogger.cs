using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace RenderServerGui.Services
{
    /// <summary>
    /// 落盘日志，用于事后分析异常。界面日志会被裁剪（1500 行/15 万字符）且不落盘，
    /// 长时间连续渲染出问题时光靠界面无法回溯，这里补齐这一环。
    ///
    /// 策略：
    ///  · 每次启动工具新建一份（文件名带启动时间戳，字典序即时间序）。
    ///  · 单份超过上限（默认 20MB）自动轮转新建一份，长时间连续运行也不会把单文件撑爆。
    ///  · 历史最多保留 9 份，更旧的自动删除（含轮转后的新文件一并计入配额）。
    ///  · 每条立即落盘（AutoFlush），保证进程被强杀/崩溃前已写的内容不丢。
    ///  · 线程安全：UI 线程与多个后台调度线程并发写，统一加锁。
    ///  · 任何 IO 失败都静默降级为"不再写文件"，绝不因日志功能抛异常影响渲染调度。
    ///
    /// 两条写入通道：
    ///  · Write(LogLevel,...)  —— 与界面日志同源的常规日志，由 MainForm.AppendLog 统一转发。
    ///  · Diag(category,...)   —— 诊断埋点，只进文件不刷界面，用于记录"每一步实际发生了什么"。
    /// </summary>
    public static class FileLogger
    {
        /// <summary>日志目录名（exe 同目录下的子目录）。</summary>
        private const string DirName = "logs";
        /// <summary>日志文件名前缀。</summary>
        private const string FilePrefix = "render_";
        /// <summary>日志文件扩展名。</summary>
        private const string FileExt = ".log";
        /// <summary>历史最多保留的份数，更旧的自动删除。</summary>
        private const int MaxKeep = 9;
        /// <summary>单份大小上限（字节），超过即轮转新建一份。</summary>
        private const long MaxFileBytes = 20L * 1024L * 1024L;

        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private static StreamWriter _writer;
        private static string _dir;
        private static string _currentPath;
        private static long _written;
        private static bool _disabled;
        private static int _rotations;

        /// <summary>当前正在写入的日志文件完整路径（未启用时为 null）。</summary>
        public static string CurrentPath { get { lock (Gate) { return _currentPath; } } }

        /// <summary>文件日志是否可用（初始化成功且未被禁用）。</summary>
        public static bool Enabled { get { lock (Gate) { return !_disabled && _writer != null; } } }

        /// <summary>
        /// 初始化并新建一份日志。应在程序入口最早期调用，使启动阶段的记录也能落盘。
        /// 重复调用不会重复建文件；失败则静默禁用，绝不影响主流程。
        /// </summary>
        public static void Init()
        {
            lock (Gate)
            {
                if (_writer != null || _disabled) return;
                try
                {
                    _dir = ResolveDir();
                    Directory.CreateDirectory(_dir);
                    OpenNewNoLock();
                    CleanupNoLock();
                    WriteLineNoLock("INFO ", "startup", "==== 日志会话开始 ====");
                }
                catch (Exception ex)
                {
                    _disabled = true;
                    _writer = null;
                    _currentPath = null;
                    // 日志自身不可用时无处落盘，只能退到控制台，避免二次异常
                    try { Console.WriteLine("FileLogger init failed: " + ex.Message); } catch { }
                }
            }
        }

        /// <summary>写一条与界面日志同源的常规日志。</summary>
        public static void Write(LogLevel level, string message)
        {
            string tag = level == LogLevel.Error ? "ERROR"
                       : level == LogLevel.Warn ? "WARN "
                       : "INFO ";
            Append(tag, "app", message);
        }

        /// <summary>写一条诊断埋点（只进文件、不刷界面）。category 用于标识来源环节，便于检索。</summary>
        public static void Diag(string category, string message)
        {
            Append("DIAG ", category, message);
        }

        /// <summary>记录异常详情（类型/消息/堆栈/内部异常），用于定位崩溃点。</summary>
        public static void Exception(string category, Exception ex)
        {
            if (ex == null) { Append("ERROR", category, "异常对象为 null"); return; }

            var sb = new StringBuilder();
            sb.Append(ex.GetType().FullName).Append(": ").Append(ex.Message);
            if (!string.IsNullOrEmpty(ex.StackTrace)) sb.Append(Environment.NewLine).Append(ex.StackTrace);
            var inner = ex.InnerException;
            int depth = 0;
            while (inner != null && depth < 5)
            {
                sb.Append(Environment.NewLine).Append("---> inner[").Append(depth).Append("] ")
                  .Append(inner.GetType().FullName).Append(": ").Append(inner.Message);
                if (!string.IsNullOrEmpty(inner.StackTrace)) sb.Append(Environment.NewLine).Append(inner.StackTrace);
                inner = inner.InnerException;
                depth++;
            }
            Append("ERROR", category, sb.ToString());
        }

        /// <summary>正常收尾：写入结束标记并释放文件句柄。</summary>
        public static void Close()
        {
            lock (Gate)
            {
                if (_writer == null) return;
                try { WriteLineNoLock("INFO ", "shutdown", "==== 日志会话结束 ===="); } catch { }
                try { _writer.Flush(); _writer.Dispose(); } catch { }
                _writer = null;
            }
        }

        // ---------- 内部实现（调用方须已持有 Gate） ----------

        private static void Append(string level, string category, string message)
        {
            if (message == null) return;
            lock (Gate)
            {
                if (_disabled || _writer == null) return;
                try
                {
                    WriteLineNoLock(level, category, message);

                    // 单份超上限 → 轮转新建，并重新按配额清理
                    if (_written >= MaxFileBytes)
                    {
                        string old = _currentPath;
                        CloseWriterNoLock();
                        OpenNewNoLock();
                        CleanupNoLock();
                        _rotations++;
                        WriteLineNoLock("INFO ", "rotate",
                            "==== 单份超上限已轮转（上一份 " + old + "，本次会话累计轮转 " + _rotations + " 次） ====");
                    }
                }
                catch
                {
                    // 写入中途失败：直接停用文件日志，保证调度不受影响
                    _disabled = true;
                    try { _writer?.Dispose(); } catch { }
                    _writer = null;
                }
            }
        }

        private static void WriteLineNoLock(string level, string category, string message)
        {
            string thread = Thread.CurrentThread.Name;
            if (string.IsNullOrEmpty(thread))
                thread = "T" + Thread.CurrentThread.ManagedThreadId.ToString(CultureInfo.InvariantCulture);

            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                        + " [" + level + "] [" + thread + "] [" + (category ?? "") + "] "
                        + message;

            _writer.WriteLine(line);
            _written += Utf8NoBom.GetByteCount(line) + Environment.NewLine.Length;
        }

        /// <summary>
        /// 定位日志目录：优先 exe 同目录 logs/；若该处不可写（例如装在 Program Files 且无权限），
        /// 退到 %LOCALAPPDATA%\RenderServerGui\logs\，保证日志功能仍可用。
        /// </summary>
        private static string ResolveDir()
        {
            try
            {
                string d = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, DirName);
                Directory.CreateDirectory(d);
                string probe = Path.Combine(d, ".write_probe");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return d;
            }
            catch { }

            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RenderServerGui", DirName);
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        /// <summary>新建一份日志文件（时间戳命名，重名自动加序号）。</summary>
        private static void OpenNewNoLock()
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string path = Path.Combine(_dir, FilePrefix + stamp + FileExt);
            int n = 1;
            while (File.Exists(path))
            {
                path = Path.Combine(_dir, FilePrefix + stamp + "_" + n.ToString(CultureInfo.InvariantCulture) + FileExt);
                n++;
            }

            // FileShare.Read：允许用户用编辑器/其他进程同时读取正在写的日志
            var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(fs, Utf8NoBom) { AutoFlush = true };
            _currentPath = path;
            _written = 0;
        }

        private static void CloseWriterNoLock()
        {
            try { _writer?.Flush(); _writer?.Dispose(); } catch { }
            _writer = null;
        }

        /// <summary>按文件名（时间戳）排序，删除超出配额的最旧文件。</summary>
        private static void CleanupNoLock()
        {
            try
            {
                var files = new List<string>(Directory.GetFiles(_dir, FilePrefix + "*" + FileExt));
                files.Sort(StringComparer.OrdinalIgnoreCase);
                int over = files.Count - MaxKeep;
                for (int i = 0; i < over; i++)
                {
                    try { File.Delete(files[i]); } catch { /* 被占用则跳过，下轮再清 */ }
                }
            }
            catch { }
        }
    }
}
