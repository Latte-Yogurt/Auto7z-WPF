using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 按天分文件的文本日志：Info 写入常规日志，Warning 和 Error 共用问题日志。
    /// </summary>
    public class LogService
    {
        #region 日志文件路径
        // 问题日志的文件名前缀，清理时按同一前缀匹配，避免误删其他日志。
        private static readonly string _appName = "Auto7z";

        // 多个线程可能同时写同一个文件，路径计算与写入都放在这把锁里串行化。
        private static readonly object _writeLock = new object();

        // 不写 BOM，外部脚本按行合并日志时不会在文件中间混入 BOM 字节。
        private static readonly System.Text.Encoding _utf8NoBom = new System.Text.UTF8Encoding(false);

        // 问题日志与常规日志都保留一周，覆盖用户反馈周期，又不至于无限增长。
        private const int IssueLogRetentionDays = 7;
        private const int NormalLogRetentionDays = 7;

        // 路径按当天日期生成后缓存；进程跨天运行仍写同一文件，避免一次会话的日志被拆成两份。
        // 两个字段只在 _writeLock 内访问。
        private static string _normalLogFile;

        private static string _issueLogFile;

        // 全进程共用当前数据根和等级。外部既不能传入门槛，也不能选择目标文件。
        private static string _dataDirectory;
        private static bool _initialDirectoryMissing;
        private static ErrorLevel _minimum = ErrorLevel.Warning;
        public static ErrorLevel MinLogLevel { get { lock (_writeLock) return _minimum; } }
        private static string LogDirectory => AppPaths.LogDirectory;

        // 启动先定根，迁移在独占闸内提交新根。这里只读，不建目录，不调用配置事务。
        public static void ResetLogFiles()
        {
            lock (_writeLock)
            {
                _normalLogFile = null;
                _issueLogFile = null;
                RefreshUnderLock();
            }
        }

        internal static void RefreshConfiguration()
        {
            lock (_writeLock) RefreshUnderLock();
        }

        private static void RefreshUnderLock()
        {
            try
            {
                string root = AppPaths.DataDirectory;
                if (!string.Equals(_dataDirectory, root, StringComparison.OrdinalIgnoreCase))
                {
                    _normalLogFile = null;
                    _issueLogFile = null;
                    _initialDirectoryMissing = !Directory.Exists(root);
                    _dataDirectory = root;
                }
                else if (Directory.Exists(root)) _initialDirectoryMissing = false;
                _minimum = ConfigFileReader.ReadMinimum();
            }
            catch
            {
                _minimum = ErrorLevel.Warning;
                _dataDirectory = null;
            }
        }

        public static string LogFilePath { get { lock (_writeLock) return Destination(ErrorLevel.Info); } }
        public static string IssueLogFilePath { get { lock (_writeLock) return Destination(ErrorLevel.Warning); } }

        // 调用者持有写锁；两类路径各自按本会话首次使用日缓存。
        private static string Destination(ErrorLevel level)
        {
            if (level == ErrorLevel.Info)
                return _normalLogFile ?? (_normalLogFile = BuildLogFilePath(_appName, DateTime.Now));
            return _issueLogFile ?? (_issueLogFile = BuildLogFilePath(_appName + "_Issue", DateTime.Now));
        }

        #endregion
        #region 日志级别与写入
        // 数值大小用于级别过滤，新增级别必须插在合适的位置，否则过滤结果会错。
        public enum ErrorLevel
        {
            Info = 0,
            Warning = 1,
            Error = 2
        }

        // 保留路径和后续诊断；只转义分行符，防止消息伪造下一条记录。
        private static string SingleLine(string text) => text.Replace("\r", @"\r").Replace("\n", @"\n")
            .Replace("\v", @"\v").Replace("\f", @"\f").Replace("\u001c", @"\u001c")
            .Replace("\u001d", @"\u001d").Replace("\u001e", @"\u001e")
            .Replace("\u0085", @"\u0085").Replace("\u2028", @"\u2028").Replace("\u2029", @"\u2029");

        // 业务唯一写入口。所有消息同门槛、同闸门、同格式、同落盘策略。
        public void WriteLog(string message, ErrorLevel level)
        {
            if (string.IsNullOrWhiteSpace(message) || level < ErrorLevel.Info || level > ErrorLevel.Error
                || _reportingFailure) return;

            try
            {
                // 迁移闸先于写锁，持有到文件关闭；独占迁移期间不等待自己、不重放。
                if (!MigrationGate.TryEnterWrite()) return;
                try
                {
                    lock (_writeLock)
                    {
                        string root = AppPaths.DataDirectory;
                        if (!string.Equals(root, _dataDirectory, StringComparison.OrdinalIgnoreCase))
                            RefreshUnderLock();
                        if (_dataDirectory == null || level < _minimum) return;
                        string logs = Path.Combine(root, "Logs");

                        // 已绑定的根消失后不能复建；首启缺目录时也不允许重建已撤销的便携标识。
                        using (var pin = _initialDirectoryMissing
                            ? (AppPaths.IsPortable ? DataFileGuard.PinExistingDirectory(AppPaths.GetPortableRootDirectory()) : null)
                            : DataFileGuard.PinExistingDirectory(root))
                        using (DataFileGuard.PinDirectory(root, logs))
                        {
                            _initialDirectoryMissing = false;
                            using (var stream = OpenDestination(level))
                            {
                                stream.Seek(0, SeekOrigin.End);
                                string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                                using (var writer = new StreamWriter(stream, _utf8NoBom))
                                    writer.WriteLine($"{now} [{level.ToString().ToUpperInvariant()}]：{SingleLine(message)}");
                            }
                        }
                    }
                }
                finally { MigrationGate.ExitWrite(); }
            }
            catch (Exception ex) { ReportFailure(FailureStage.Write, ex); }
        }

        // OPEN_ALWAYS 不截断、不跟随末端重解析点。只对打开阶段的共享冲突有界重试，
        // 不重放可能已写入的行。句柄在核实单链接及身份前不得写入。
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        private static FileStream OpenDestination(ErrorLevel level)
        {
            string path = Destination(level);
            string logs = Path.Combine(_dataDirectory, "Logs");
            if (!string.Equals(Path.GetDirectoryName(path), logs, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException();
            DataFileGuard.CheckPath(path, logs);
            const uint genericWrite = 0x40000000;
            for (int attempt = 0; ; attempt++)
            {
                var handle = CreateFile(path, genericWrite, FileShare.Read, IntPtr.Zero,
                    FileMode.OpenOrCreate, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    if (error != 32 || attempt >= 3)
                        throw new IOException("Log open failed.", unchecked((int)0x80070000) | error);
                    System.Threading.Thread.Sleep(5);
                    continue;
                }
                try
                {
                    DataFileGuard.CheckFile(path, logs, handle);
                    return new FileStream(handle, FileAccess.Write);
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
        }

        private enum FailureStage { Write, Cleanup }
        [ThreadStatic] private static bool _reportingFailure;

        // 只报告日志器自身的固定故障元数据，不向监听器转发正文、路径或异常消息。
        private static void ReportFailure(FailureStage stage, Exception error)
        {
            if (_reportingFailure) return;
            _reportingFailure = true;
            try
            {
                string diagnostic = $"Auto7z log {stage} failed: {error.GetType().Name} (0x{error.HResult:X8})";
                foreach (TraceListener listener in Trace.Listeners) listener.WriteLine(diagnostic);
            }
            catch { /* 监听器故障不能反过来中断主流程。 */ }
            finally { _reportingFailure = false; }
        }

        #endregion
        #region 日志清理与命名
        // 按文件名里的日期清理两类日志；日期解析不出的文件一律不动。
        // Issue 的既有 7 天策略保持不变，常规 Info 日志同样按 7 天回收，防止无限增长。
        public static void CleanupOldLogs()
        {
            try
            {
                if (!Directory.Exists(LogDirectory)) return;

                int issueRetained = 0;
                int normalRetained = 0;
                DateTime issueThreshold = DateTime.Now.Date.AddDays(-IssueLogRetentionDays);
                DateTime normalThreshold = DateTime.Now.Date.AddDays(-NormalLogRetentionDays);

                foreach (string file in Directory.GetFiles(LogDirectory, _appName + "_Issue_*.log"))
                {
                    TryDeleteExpiredLog(file, _appName + "_Issue_", issueThreshold, ref issueRetained);
                }

                foreach (string file in Directory.GetFiles(LogDirectory, _appName + "_????-??-??.log"))
                {
                    // 此模式只匹配常规日志，不会把 Auto7z_Issue_*.log 纳入第二轮。
                    TryDeleteExpiredLog(file, _appName + "_", normalThreshold, ref normalRetained);
                }

                if (issueRetained > 0)
                    new LogService().WriteLog($"过期问题日志未能删除，留待下次清理：{issueRetained}", ErrorLevel.Warning);
                if (normalRetained > 0)
                    new LogService().WriteLog($"过期常规日志未能删除，留待下次清理：{normalRetained}", ErrorLevel.Warning);
            }
            catch (Exception ex)
            {
                // 目录自身不可读时不能指望同一目录可写；走独立诊断，不递归写日志。
                ReportFailure(FailureStage.Cleanup, ex);
            }
        }

        private static bool TryDeleteExpiredLog(string file, string prefix, DateTime threshold, ref int retained)
        {
            // 枚举通配符只筛候选；不能仅凭最后一个下划线后的日期删除带额外字段的文件。
            const string dateFormat = "yyyy-MM-dd";
            const string suffix = ".log";
            string name = Path.GetFileName(file);
            if (name.Length != prefix.Length + dateFormat.Length + suffix.Length
                || !name.StartsWith(prefix, StringComparison.Ordinal)
                || !name.EndsWith(suffix, StringComparison.Ordinal)) return false;

            string dateText = name.Substring(prefix.Length, dateFormat.Length);
            DateTime logDate;
            if (!DateTime.TryParseExact(dateText, dateFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out logDate))
            {
                return false;
            }

            // 旧版本曾用当前区域日历命名。早于 Windows 文件时间纪元的年份
            // 无法可靠解释成真实日志日期（如回历 1448），保留待人工确认。
            if (logDate.Year < 1601 || logDate.Date >= threshold) return false;

            // 边界校验：只能删「确认在日志目录之内、且路径上没有重解析点」的文件。
            // 删除不可逆，宁可在这一层多问一句，避免日志目录被改道后越界删除。
            if (!FileSystemHelper.IsWithinFilesystemBoundary(file, LogDirectory)) return false;

            try
            {
                File.Delete(file);
            }
            catch
            {
                // 文件被占用时保留，等下次启动再清理；同一轮只报告一次。
                retained++;
            }
            return true;
        }
        private static string BuildLogFilePath(string prefix, DateTime date)
        {
            return Path.Combine(LogDirectory, prefix + "_" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        }
        #endregion
    }

    // 完整配置事务与无副作用引导共用同样的打开、身份校验和严格解码。
    // 不获取配置事务锁，不写文件，也不调用任何日志入口。
    internal static class ConfigFileReader
    {
        internal const string BackupSuffix = ".bak";

        internal static FileStream OpenIfPresent(string path, bool allowReplace = true)
        {
            string root = AppPaths.DataDirectory;
            string primary = Path.Combine(root, AppPaths.ConfigFileName);
            if (!string.Equals(path, primary, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(path, primary + BackupSuffix, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException();
            DataFileGuard.CheckPath(path, root);
            FileStream stream;
            try
            {
                var share = allowReplace ? FileShare.Read | FileShare.Delete : FileShare.Read;
                stream = File.Open(path, FileMode.Open, FileAccess.Read, share);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }

            try
            {
                DataFileGuard.CheckFile(path, root, stream.SafeFileHandle);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal static JsonConfig.Document ReadValues(FileStream source, out string text)
        {
            text = null;
            if (source == null) return null;
            try
            {
                text = JsonConfig.ReadText(source);
                return JsonConfig.ParseDocument(text);
            }
            catch (DecoderFallbackException)
            {
                return null; // 格式损坏；留证必须复制原字节。
            }
        }

        // 只在主件确实存在但格式损坏时查备份。未知键、缺件或 I/O 失败不扩大权限。
        internal static LogService.ErrorLevel ReadMinimum()
        {
            try
            {
                string path = AppPaths.ConfigFilePath;
                using (var source = OpenIfPresent(path))
                {
                    if (source == null) return LogService.ErrorLevel.Warning;
                    var values = ReadValues(source, out _);
                    if (values == null)
                    {
                        using (var backup = OpenIfPresent(path + BackupSuffix, allowReplace: false))
                            values = ReadValues(backup, out _);
                    }
                    if (values != null && values.TryGetValue("ErrorLevel", out string text))
                        return ParseErrorLevel(text);
                }
            }
            catch { /* 引导只读，不触发写回、回滚或递归诊断。 */ }
            return LogService.ErrorLevel.Warning;
        }

        internal static LogService.ErrorLevel ParseErrorLevel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return LogService.ErrorLevel.Warning;

            switch (text.Trim().ToLowerInvariant())
            {
                case "info": return LogService.ErrorLevel.Info;
                case "warning": return LogService.ErrorLevel.Warning;
                case "error": return LogService.ErrorLevel.Error;
            }

            return LogService.ErrorLevel.Warning;
        }
    }

    // 配置和日志的落盘守卫。按层固定目录直到操作结束；文件用不跟随末端重解析点的
    // 句柄取身份，验证前不得截断、追加或删除。调用方负责迁移许可和根的来源。
    internal static class DataFileGuard
    {
        private const uint Traverse = 0x20;
        private const uint ReadAttributes = 0x80;
        private const uint BackupSemantics = 0x02000000;
        private const uint DeleteAccess = 0x10000;

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfo
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte value, uint length);

        private static IOException FileError()
        {
            int error = Marshal.GetLastWin32Error();
            return new IOException("Data file operation failed.", unchecked((int)0x80070000) | error);
        }

        private static SafeFileHandle Open(string path, uint access, FileShare share,
            FileMode mode = FileMode.Open, uint flags = 0)
        {
            var handle = CreateFileW(path, access, share, IntPtr.Zero, mode,
                FileSystemHelper.FileFlagOpenReparsePoint | flags, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            var error = FileError();
            handle.Dispose();
            throw error;
        }

        private sealed class DirectoryPins : IDisposable
        {
            internal readonly Stack<SafeFileHandle> Handles = new Stack<SafeFileHandle>();
            public void Dispose()
            {
                while (Handles.Count > 0) Handles.Pop().Dispose();
            }
        }

        private static bool IsAbsolute(string path)
        {
            // IsPathRooted 还接受驱动器相对或当前盘根路径，不能作为明确授权根。
            return !string.IsNullOrWhiteSpace(path) && Path.GetPathRoot(path).Length >= 3;
        }

        internal static IDisposable PinExistingDirectory(string directory)
        {
            return PinDirectories(directory, directory, false);
        }

        internal static IDisposable PinDirectory(string dataRoot, string directory)
        {
            return PinDirectories(dataRoot, directory, true);
        }

        private static IDisposable PinDirectories(string dataRoot, string directory, bool create)
        {
            if (!IsAbsolute(dataRoot) || !IsAbsolute(directory)
                || !FileSystemHelper.IsWithinFilesystemBoundary(directory, dataRoot))
                throw new UnauthorizedAccessException();

            var pins = new DirectoryPins();
            try
            {
                var pending = new Stack<string>();
                for (var d = new DirectoryInfo(directory); d != null; d = d.Parent) pending.Push(d.FullName);
                while (pending.Count > 0)
                {
                    // 先固定父级，再逐层创建缺失目录。禁止在持有期间删除或改名。
                    string path = pending.Pop();
                    if (FileSystemHelper.ExistsAsReparsePoint(path)) throw new UnauthorizedAccessException();
                    if (create && !Directory.Exists(path)) Directory.CreateDirectory(path);
                    // 仅 READ_ATTRIBUTES 不参与共享访问检查，不能阻止目录在写入途中被改名。
                    // 允许子文件 Move / Replace 打开目标目录写入，但不共享 DELETE。
                    var handle = Open(path, Traverse | ReadAttributes, FileShare.ReadWrite, FileMode.Open, BackupSemantics);
                    pins.Handles.Push(handle);
                    if (!GetFileInformationByHandle(handle, out FileInfo info)) throw FileError();
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new UnauthorizedAccessException();
                }
                return pins;
            }
            catch
            {
                pins.Dispose();
                throw;
            }
        }

        private static FileInfo Verify(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandle(handle, out FileInfo info)) throw FileError();
            if (info.Links != 1 || (info.IndexHigh | info.IndexLow) == 0
                || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new UnauthorizedAccessException();
            return info;
        }

        private static void Match(SafeFileHandle first, SafeFileHandle second)
        {
            FileInfo a = Verify(first), b = Verify(second);
            if (a.Volume != b.Volume || a.IndexHigh != b.IndexHigh || a.IndexLow != b.IndexLow)
                throw new UnauthorizedAccessException();
        }

        internal static void CheckPath(string path, string root)
        {
            if (!IsAbsolute(root) || !IsAbsolute(path) || path.IndexOf(':', Path.GetPathRoot(path).Length) >= 0
                || !FileSystemHelper.IsWithinFilesystemBoundary(path, root)
                || Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new UnauthorizedAccessException();
        }

        // 零访问句柄固定对象身份但不阻挡 Replace。重开时需与原句柄互证，不能只比较路径。
        internal static SafeFileHandle PinFile(string path, string root, SafeFileHandle original)
        {
            CheckPath(path, root);
            var handle = Open(path, 0, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                Match(original, handle);
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static void CheckFile(string path, string root, SafeFileHandle original)
        {
            using (PinFile(path, root, original)) { }
        }

        internal static void DeleteUnpublished(string path, string root, SafeFileHandle original)
        {
            CheckPath(path, root);
            using (var handle = Open(path, ReadAttributes | DeleteAccess, FileShare.None))
            {
                Match(original, handle);
                CheckPath(path, root);
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, FileSystemHelper.FileDispositionInfo, ref delete, 1))
                    throw FileError();
            }
        }
    }
}
