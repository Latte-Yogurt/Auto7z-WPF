using System;
using System.Collections.Generic;
using System.IO;

namespace Auto7z_WPF.Services
{
    #region 命令结果模型
    /// <summary>
    /// 单次 7z.exe 调用的结局。**五态**，而不是一个 bool。
    ///
    /// 为什么需要这个枚举（2026-11-23 加）：
    /// 早先只有一个 <c>Succeeded</c>，它同时回答了两个不同的问题 ——
    /// 「7-Zip 跑完了吗」和「是不是完全成功」。退出码 1（有警告但产物已出）
    /// 让这两个答案分道扬镳：任务**完成**了，但不是**完全成功**。
    /// 一个 bool 装不下，于是靠调用方各自去看 <c>HasWarning</c> 补偿 ——
    /// 这种「字段 + 约定」的写法，漏看一处就会把部分成功报成完全成功。
    ///
    /// 现在把结论显式化。调用方读 <see cref="CommandResult.Outcome"/> 即可，
    /// 不需要自己去拼 <c>Succeeded</c> / <c>HasWarning</c> / <c>Cancelled</c> / <c>TimedOut</c>。
    /// </summary>
    public enum CommandOutcome
    {
        /// <summary>还没跑（初始值）。</summary>
        Unknown = 0,

        /// <summary>完全成功：退出码 0，无警告。</summary>
        Success = 1,

        /// <summary>
        /// 部分成功：退出码 1，7-Zip 报有警告但产物已经产出
        /// （典型情形是部分文件被跳过）。
        ///
        /// **这一态必须与 Success 分开**：界面上它应当着黄色、命令行退出码应当是 1。
        /// 把它并进 Success 就是「部分文件被跳过却看起来一切正常」。
        /// </summary>
        Partial = 2,

        /// <summary>完全失败：严重错误、命令行错误、内存不足等。</summary>
        Failed = 3,

        /// <summary>用户取消。</summary>
        Cancelled = 4,

        /// <summary>超时（进程未在预算内退出）。</summary>
        TimedOut = 5,
    }

    /// <summary>
    /// 单次 7z.exe 调用的结果快照，调用方据此区分成功、取消、超时与密码错误。
    /// </summary>
    public sealed class CommandResult
    {
        /// <summary>
        /// 命令执行成功标记，包括退出码 1 的警告情形；不证明已交付产物。
        ///
        /// **注意语义**：它回答的是「有没有正常结束」，不是「是不是完全成功」。
        /// 判命令是否完全成功请看 <see cref="Outcome"/> 是否为 <see cref="CommandOutcome.Success"/>。
        /// <see cref="HasWarning"/> 只检查退出码是否为 1，不能单独判断成败。
        /// 警告不必然阻止后续处理，但产物须另行判定，
        /// 不能仅凭该标记决定交付或生成校验清单。
        /// </summary>
        public bool Succeeded { get; set; }

        public bool Cancelled { get; set; }
        public bool TimedOut { get; set; }

        public int ExitCode { get; set; } = -1;

        public string StandardOutput { get; set; } = string.Empty;
        public string StandardError { get; set; } = string.Empty;
        public Exception Error { get; set; }

        /// <summary>
        /// 输出是否可能截断。true 表示排空超时，`StandardOutput` / `StandardError`
        /// 可能是截断的。
        ///
        /// 为什么不能只看退出码：进程已经退出、退出码也拿到了，
        /// 但异步读取回调可能还没把管道里的数据全部交出来。
        /// 此时如果照常返回，调用方会拿一份**看起来正常但内容缺失**的输出，
        /// 而 `FindErrorLine` 之类的解析正是在这份输出上做的 —— 会得到错误结论。
        ///
        /// 2026-11-23 新增。原先 `outputDrained.Wait(...)` 的返回值被直接丢弃。
        /// </summary>
        public bool OutputTruncated { get; set; }

        /// <summary>
        /// 本次调用的结局。**这是调用方唯一需要读的字段。**
        ///
        /// 判据顺序有讲究：取消 → 超时 → 失败 → 部分 → 成功。
        /// 取消与超时优先于退出码，因为这两种情况下退出码没有意义
        /// （进程可能是被我们杀掉的，退出码取决于杀法）。
        /// </summary>
        public CommandOutcome Outcome
        {
            get
            {
                if (Cancelled) return CommandOutcome.Cancelled;
                if (TimedOut) return CommandOutcome.TimedOut;
                if (!Succeeded) return CommandOutcome.Failed;

                // 命令已标记成功，再按退出码区分正常与警告。
                return ExitCode == 1 ? CommandOutcome.Partial : CommandOutcome.Success;
            }
        }

        // 仅表示取得警告退出码，不代表归档已经产出。
        public bool HasWarning => ExitCode == 1;

        // 7-Zip 的密码提示可能落在任一路。本地化消息不由 -sccUTF-8 决定。
        private static readonly string[] _passwordPrompts =
        {
            "Enter password", "Enter password (will not be echoed)", "输入密码", "请输入密码", "輸入密碼", "請輸入密碼"
        };

        private static readonly string[] _wrongPasswords =
        {
            "Wrong password", "密码错误", "错误的密码", "密码不正确", "密码不对", "密碼錯誤", "錯誤的密碼", "密碼不正確", "密碼不對",
            "Data Error in encrypted file. Wrong password", "CRC Failed in encrypted file. Wrong password",
            "Cannot open encrypted archive. Wrong password", "Can not open encrypted archive. Wrong password",
            "Cannot open encrypted file. Wrong password", "Can not open encrypted file. Wrong password"
        };

        public bool RequiresPassword => HasDiagnostic(_passwordPrompts);
        public bool IsWrongPassword => HasDiagnostic(_wrongPasswords);

        private bool HasDiagnostic(string[] markers)
        {
            foreach (string line in DiagnosticLines(StandardOutput))
                if (MatchesDiagnostic(line, markers)) return true;
            foreach (string line in DiagnosticLines(StandardError))
                if (MatchesDiagnostic(line, markers)) return true;
            return false;
        }

        internal static bool IsPasswordDiagnostic(string line) =>
            MatchesDiagnostic(line, _passwordPrompts) || MatchesDiagnostic(line, _wrongPasswords);

        private static readonly string[] _errorPrefixes = { "Open ERROR", "ERROR", "System ERROR" };

        // 解压和无口令复核使用同一行首规则。只剥消息头，不在进度、路径或冒号后的文件名中搜索。
        internal static IEnumerable<string> DiagnosticLines(string text)
        {
            if (string.IsNullOrEmpty(text)) yield break;
            using (var reader = new StringReader(text))
            {
                string raw;
                while ((raw = reader.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || char.IsDigit(line[0])) continue;
                    foreach (string prefix in _errorPrefixes)
                    {
                        if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        int i = prefix.Length;
                        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
                        if (i == line.Length || line[i] != ':') continue;
                        line = line.Substring(i + 1).TrimStart();
                        break;
                    }
                    yield return line;
                }
            }
        }

        // 已知短语后只接受句末或诊断分隔符；不能把 Wrong password.txt、Data Error\x 等当成诊断。
        internal static bool MatchesDiagnostic(string line, params string[] markers)
        {
            foreach (string marker in markers)
            {
                if (!line.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;
                int i = marker.Length;
                if (i < line.Length && "?!。！？.".IndexOf(line[i]) >= 0)
                {
                    // 英文问号也可直接引出被测条目，不一定带冒号。
                    if (line[i] == '?' && i + 1 < line.Length && char.IsWhiteSpace(line[i + 1])) return true;
                    i++;
                }
                while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
                if (i == line.Length || line[i] == ':' || line[i] == '：') return true;
            }
            return false;
        }

        /// <summary>
        /// 日志、提示框与控制台共用的摘要。可含固定提示、诊断分类、异常类型名和数值，不直接回显
        /// 进程输出、异常 Message 或「错误行」中的文件名、路径和命令参数。
        /// 原始两路输出仍供密码重试等业务判断使用。
        /// </summary>
        public string GetFailureDetail()
        {
            if (Error is TimeoutException)
                return EnumText.GetErrorText("Err_ProcessNotExited", "7-Zip 进程未能在取消后退出");
            if (TimedOut) return EnumText.GetErrorText("Err_SevenZipTimeout", "7-Zip: timeout");
            if (Error is FileNotFoundException)
                return EnumText.GetErrorText("Err_SevenZipExeMissing", "未找到 7z.exe：{0}", "[path]");
            if (Error != null) return $"7-Zip: {Error.GetType().Name} (0x{Error.HResult:X8})";

            // 裸 ERROR: 后常常是路径，真正的原因在下一行或另一路输出。
            string heading = null;
            string reason = FindErrorLine(StandardError, ref heading) ?? FindErrorLine(StandardOutput, ref heading);
            if (reason == null && heading == null && ExitCode == -1) return string.Empty;
            return $"{reason ?? heading ?? "7-Zip"} (exit={ExitCode})";
        }

        // 按行首而非包含关系识别：进度里的「+ Data Error.txt」并不是诊断。
        // 顺序要让更具体的复合诊断优先；返回的是表中的常量，绝不是匹配到的原文。
        private static readonly string[] _diagnoses =
        {
            "Data Error in encrypted file. Wrong password", "Can not open encrypted archive. Wrong password",
            "Cannot open encrypted archive. Wrong password", "Cannot open encrypted file. Wrong password",
            "Can not open encrypted file. Wrong password", "Cannot open encrypted archive", "Can not open encrypted archive",
            "Cannot open encrypted file", "Can not open encrypted file", "密码不正确", "密码不对", "密碼不正確", "密碼不對",
            "Wrong password", "密码错误", "错误的密码", "密碼錯誤", "Enter password", "请输入密码",
            "Data Error", "CRC Failed", "CRC Error", "Headers Error", "Unexpected end of archive",
            "Unexpected end of data", "Is not archive", "Unsupported Method", "Unsupported archive",
            "Cannot open the file as [7z] archive", "Can not open the file as [7z] archive",
            "Cannot open the file as archive", "Can not open the file as archive",
            "Cannot open", "Can not open", "Cannot find", "Can not find", "Cannot create", "Can not create",
            "Access is denied", "Access denied", "拒绝访问", "The process cannot access the file",
            "The file is locked", "being used by another process", "进程无法访问", "文件被锁定",
            "另一个程序正在使用此文件", "The system cannot find the file specified", "系统找不到指定的文件",
            "There is not enough space on the disk", "磁盘空间不足", "Not enough memory", "Out of memory",
            "Command Line Error", "There are data after the end of archive", "Archive is corrupted"
        };

        private static readonly string[] _headings = { "System ERROR", "Open ERROR", "ERROR", "WARNING" };

        private static string FindErrorLine(string text, ref string heading)
        {
            if (string.IsNullOrEmpty(text)) return null;
            using (var reader = new StringReader(text))
            {
                string raw;
                while ((raw = reader.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || char.IsDigit(line[0])) continue;
                    foreach (string marker in _headings)
                    {
                        if (!line.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;
                        string rest = line.Substring(marker.Length).TrimStart();
                        if (rest.Length > 0 && rest[0] != ':') continue;
                        if (heading == null || marker == "System ERROR") heading = marker;
                        line = rest.TrimStart(':', ' ', '\t');
                        break;
                    }
                    foreach (string reason in _diagnoses)
                    {
                        if (line.StartsWith(reason, StringComparison.OrdinalIgnoreCase)
                            && (line.Length == reason.Length || !char.IsLetterOrDigit(line[reason.Length])))
                            return reason;
                    }
                }
            }
            return null;
        }
    }
    #endregion
}
