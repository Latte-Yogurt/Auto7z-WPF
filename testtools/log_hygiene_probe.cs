// Standalone .NET Framework probe, built only by run_log_hygiene.py in a fresh private copy.
using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using Auto7z_WPF;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;
using Level = Auto7z_WPF.Services.LogService.ErrorLevel;

internal static class LogHygieneProbe
{
    private const string Canary = "隐私哨兵";
    private const string Synthetic = @"C:\Users\Synthetic User\隐私哨兵\Data Error.txt";
    private const string Network = @"\\network\share\中文 目录\[path]\a.b.7z";
    private const string RawCommand = "7z.exe x -pTEST_ONLY_CANARY";
    private static string Issue { get { return Read(LogService.IssueLogFilePath); } }
    private static string Normal { get { return Read(LogService.LogFilePath); } }
    private static string Read(string path)
    {
        if (!File.Exists(path)) return "";
        string text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
        if (text.Length == 0 || text.Contains("\uFEFF")) throw new InvalidDataException();
        return text;
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine("CHECK|" + name + "|" + (ok ? "PASS" : "FAIL"));
        if (!ok) throw new InvalidOperationException(name);
    }

    // Only for command diagnostics and other records with no legitimate task path.
    private static bool Safe(string text)
    {
        return !Regex.IsMatch(text, @"[a-zA-Z]:[\\/]|[\\/]{2}|\d+\s*%|Copyright|Scanning the drive|Creating archive|Synthetic User|隐私哨兵|\.txt|\.bin|\.7z|forged|TEST_ONLY_CANARY|7z\.exe x", RegexOptions.IgnoreCase)
            && text.IndexOf(Environment.UserName, StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static bool Records(string text, params string[] expected)
    {
        string pattern = @"\A";
        foreach (string body in expected)
            pattern += @"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d " + Regex.Escape(body) + @"\r?\n";
        return Regex.IsMatch(text, pattern + @"\z");
    }

    private static object Call(object instance, string name, params object[] args)
    {
        Type type = instance == null ? typeof(TaskStateService) : instance.GetType();
        return type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Invoke(instance, args);
    }

    private sealed class BrokenInput : TextReader
    {
        public override string ReadLine() { throw new IOException(Synthetic); }
    }

    private static void Details()
    {
        string noise = RawCommand + "\r7-Zip Copyright\rScanning the drive:\r\n 18% 1 + " + Synthetic + "\rCreating archive: " + Synthetic;
        var result = new CommandResult { StandardOutput = noise, StandardError = "", ExitCode = 2 };
        Check("stdout_noise", result.GetFailureDetail().Contains("exit=2") && Safe(result.GetFailureDetail()) && !result.GetFailureDetail().Contains("Data Error"));
        result.StandardError = noise;
        result.StandardOutput = "";
        Check("stderr_noise", Safe(result.GetFailureDetail()) && result.GetFailureDetail().Contains("exit=2"));
        string[] reasons = { "Wrong password", "Data Error", "CRC Failed", "Headers Error", "Cannot open", "Can not open",
            "Unexpected end of archive", "密码错误", "Is not archive", "Archive is corrupted", "Access is denied" };
        for (int i = 0; i < reasons.Length; i++)
        {
            result.StandardError = "ERROR: " + Synthetic;
            result.StandardOutput = noise + "\rERROR: " + reasons[i] + " : " + Synthetic;
            string detail = result.GetFailureDetail();
            Check("reason_" + i, detail.Contains(reasons[i]) && detail.Contains("exit=2") && Safe(detail));
        }
        result.StandardError = "System ERROR:\n" + Synthetic;
        result.StandardOutput = null;
        Check("system_heading", result.GetFailureDetail().Contains("System ERROR") && Safe(result.GetFailureDetail()));
        result.StandardError = "ERROR: Data Error in encrypted file. Wrong password? : " + Synthetic;
        Check("encrypted", result.GetFailureDetail().Contains("Wrong password") && Safe(result.GetFailureDetail()));
        result.StandardError = "ERROR: Cannot open encrypted archive. Wrong password? " + Synthetic;
        Check("header_password", result.GetFailureDetail().Contains("Wrong password") && Safe(result.GetFailureDetail()));
        result.Error = new IOException(RawCommand + Synthetic + "\nforged");
        Check("exception", result.GetFailureDetail().Contains("IOException") && Safe(result.GetFailureDetail()));
        result.Error = new FileNotFoundException(RawCommand + "\nforged", Synthetic);
        Check("missing_detail", result.GetFailureDetail().Contains("7z.exe") && Safe(result.GetFailureDetail()));
    }

    private static void Configure(Level level)
    {
        // Only after Main has verified a fresh private root. No mutable logger threshold.
        if (!new ConfigService().Save(new AppConfig { ErrorLevel = level }))
            throw new InvalidOperationException("config save");
        LogService.ResetLogFiles();
        if (LogService.MinLogLevel != level || Path.GetDirectoryName(LogService.LogFilePath) != AppPaths.LogDirectory
            || Path.GetDirectoryName(LogService.IssueLogFilePath) != AppPaths.LogDirectory)
            throw new InvalidOperationException("config binding");
    }

    private static bool StandardApi()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var guard = typeof(LogService).Assembly.GetType("Auto7z_WPF.Services.DataFileGuard", true);
        foreach (Type type in new[] { typeof(LogService), typeof(TaskStateService), guard })
            foreach (string name in new[] { "WriteRecoveryAudit", "WriteDiagnostic", "AppendLogLine", "OpenLog", "SummarizeTaskDetail", "_sensitiveTail" })
                if (type.GetMember(name, all).Length != 0) return false;
        return typeof(SevenZipService).GetMember("TryPrepareCompressOutput", all).Length == 0
            && typeof(SevenZipService).GetMember("TryPrepareExtractOutput", all).Length == 0
            && typeof(SevenZipService).GetMember("TryPreparePlannedOutput", all).Length != 0
            && typeof(SevenZipService).GetMember("TryPrepareExtractOutputForTask", all).Length != 0
            && !typeof(LogService).GetProperty("MinLogLevel", all).CanWrite
            && typeof(LogService).GetMember("WriteLog", all).Length == 1
            && typeof(LogService).GetMethod("WriteLog", new[] { typeof(string), typeof(Level) }) != null;
    }

    private static void Levels(Auto7zViewModel vm)
    {
        Check("standard_api", StandardApi());
        LogService.ResetLogFiles();
        var log = new LogService();
        log.WriteLog("filtered", Level.Info);
        Check("default_filter", Normal == "" && Issue == "" && LogService.MinLogLevel == Level.Warning);
        log.WriteLog("task-start " + Synthetic, Level.Info);
        Check("important_warning", Normal == "" && Issue == "");
        Configure(Level.Info);
        log.WriteLog("invalid", (Level)99);
        log.WriteLog("invalid", (Level)(-1));
        log.WriteLog(" \t", Level.Error);
        Check("invalid_no_files", !File.Exists(LogService.LogFilePath) && !File.Exists(LogService.IssueLogFilePath));
        log.WriteLog("normal " + Synthetic, Level.Info);
        log.WriteLog("warning " + Network, Level.Warning);
        log.WriteLog("problem\r\nforged", Level.Error);
        Check("routing", Records(Normal, "[INFO]：normal " + Synthetic)
            && Records(Issue, "[WARNING]：warning " + Network, @"[ERROR]：problem\r\nforged"));
        string before = Issue, regular = Normal;
        log.WriteLog("explicit " + Network + "; D:/a [b]/中文.7z", Level.Info);
        log.WriteLog("newline\r\nforged", Level.Info);
        log.WriteLog("a\u0085b\u2028c\u2029d\v\f\u001c\u001d\u001e", Level.Info);
        string context = Normal.Substring(regular.Length);
        Check("important_info", Issue == before && Normal.StartsWith(regular, StringComparison.Ordinal)
            && Records(context, "[INFO]：explicit " + Network + "; D:/a [b]/中文.7z", @"[INFO]：newline\r\nforged",
                @"[INFO]：a\u0085b\u2028c\u2029d\v\f\u001c\u001d\u001e"));
        before = Issue;
        regular = Normal;
        Configure(Level.Error);
        log.WriteLog("silent", Level.Info);
        log.WriteLog("task-end", Level.Info);
        Check("important_error", Issue == before && Normal == regular);
        log.WriteLog("filtered", Level.Warning);
        Check("error_filter", Issue == before && Normal == regular);
        log.WriteLog("error-only " + Synthetic, Level.Error);
        Check("error_issue", Normal == regular && Issue.StartsWith(before, StringComparison.Ordinal)
            && Records(Issue.Substring(before.Length), "[ERROR]：error-only " + Synthetic));
        before = Issue;
        Configure(Level.Info);
        Action<ProgressInfo> report = delegate { };
        Call(vm, "FailFromCommand", new CommandResult { Cancelled = true }, report, true);
        Check("ordinary_cancel", Issue == before && Normal.Contains("任务已取消"));
        Configure(Level.Warning);
        regular = Normal;
        log.WriteLog("silent", Level.Info);
        log.WriteLog("warn-only", Level.Warning);
        log.WriteLog("issue-only", Level.Error);
        Check("warning_issues", Normal == regular && Issue.StartsWith(before, StringComparison.Ordinal)
            && Regex.IsMatch(Issue.Substring(before.Length), @"\A[^\r\n]+ \[WARNING\]：warn-only\r?\n[^\r\n]+ \[ERROR\]：issue-only\r?\n\z"));
        before = Issue;
        Call(vm, "FailWithError", new IOException(Synthetic + "\r\nforged"), report);
        Check("business_error", Records(Issue.Substring(before.Length), "[ERROR]：Error: " + Synthetic + @"\r\nforged"));
        before = Issue;
        var missing = new CommandResult { Error = new FileNotFoundException(RawCommand, SevenZipService.SevenZipExePath) };
        Call(vm, "FailFromCommand", missing, report, false);
        Check("missing_exe_log", Records(Issue.Substring(before.Length), "[ERROR]：Error: 未找到 7z.exe：" + SevenZipService.SevenZipExePath));
        int diagnostics = Issue.Length;
        missing.Error = new FileNotFoundException(RawCommand, Synthetic);
        Call(vm, "LogSevenZipWarning", missing);
        Check("unknown_missing_log", Issue.Substring(diagnostics).Contains("7z.exe") && Safe(Issue.Substring(diagnostics)));
        before = Issue;
        Call(vm, "LogSevenZipWarning", new CommandResult { ExitCode = 1, StandardOutput = RawCommand,
            StandardError = "ERROR: Wrong password : " + Synthetic + "\r\n" + RawCommand });
        Check("password_boundary", Issue.Substring(before.Length).Contains("Wrong password") && Safe(Issue.Substring(before.Length)));
        before = Issue;
        Call(vm, "FailFromCommand", new CommandResult { Cancelled = true, OutputTruncated = true, StandardOutput = Synthetic }, report, true);
        Check("truncated_cancel", Issue.Substring(before.Length).Contains("[WARNING]") && Issue.Contains("输出未读全"));
        before = Issue;
        Call(vm, "FailFromCommand", new CommandResult { Cancelled = true, Error = new IOException(Synthetic) }, report, true);
        Check("exception_cancel", Issue.Substring(before.Length).Contains("IOException"));
        TextReader oldInput = Console.In;
        try
        {
            Console.SetIn(new BrokenInput());
            Call(vm, "TryReadConsoleAnswer", false);
        }
        finally { Console.SetIn(oldInput); }
        Check("input_warning", Issue.Contains("[WARNING]：读取打包选项失败"));
        string expired = Path.Combine(AppPaths.LogDirectory, "Auto7z_Issue_2000-01-01.log");
        using (File.Open(expired, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) LogService.CleanupOldLogs();
        Check("retention_warning", File.Exists(expired) && Issue.Contains("[WARNING]：过期问题日志未能删除"));
        LogService.CleanupOldLogs();
        Check("retention_retry", !File.Exists(expired));
        string job = Path.Combine(AppPaths.DataDirectory, "job.lock");
        using (File.Open(job, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) Call(null, "TryDeleteLock");
        Check("lock_warning", File.Exists(job) && Issue.Contains("[WARNING]：任务锁删除失败"));
        Call(null, "TryDeleteLock");
        Check("lock_retry", !File.Exists(job) && Normal == regular && Safe(Issue.Substring(diagnostics)));
    }

    private static void Commands(string root)
    {
        var seven = new SevenZipService();
        Exception error;
        Check("components", seven.EnsureComponents(out error) && File.Exists(SevenZipService.SevenZipExePath));
        string folder = Directory.CreateDirectory(Path.Combine(root, Canary + " 中文 多文件")).FullName;
        var random = new Random(33);
        byte[] bytes = new byte[262144];
        for (int i = 0; i < 4; i++)
        {
            random.NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(folder, Canary + i + ".bin"), bytes);
        }
        string archive = Path.Combine(root, Canary + ".7z");
        string command = "a -t7z -bsp1 -bb1 -sccUTF-8 \"" + archive + "\" \"" + folder + "\" \"" + root + "\\" + Canary + "missing.txt\"";
        var result = seven.ExecuteCommand(command, null, CancellationToken.None, TimeSpan.FromSeconds(30));
        Check("real_compression_exit1", result.ExitCode == 1 && result.Succeeded && File.Exists(archive));
        Check("real_raw_files", result.StandardOutput.Contains(Canary + "0.bin") && result.StandardOutput.Contains(Canary + "3.bin") && result.StandardOutput.Contains(root));
        var vm = new Auto7zViewModel();
        string prior = Issue;
        Call(vm, "LogSevenZipWarning", result);
        string warning = Issue.Substring(prior.Length);
        Check("real_warning", warning.Contains("[WARNING]") && warning.Contains("exit=1") && Safe(warning) && warning.Trim().Split('\n').Length == 1);
        // Full product compression, not just the result consumer: exclusively held input is skipped.
        prior = Issue;
        var pack = new Auto7zViewModel { GenerateSHA256 = false, OutputPath = root };
        pack.SetPendingFiles(new[] { folder });
        using (File.Open(Path.Combine(folder, Canary + "2.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            pack.RunCompressAndWait();
        string packed = Issue.Substring(prior.Length);
        Check("vm_compression", pack.IsResultWarning && packed.Contains("[WARNING]") && packed.Contains("exit=1") && Safe(packed));
        Check("archive_test", seven.ExecuteCommand("t \"" + archive + "\"", null, CancellationToken.None, TimeSpan.FromSeconds(30)).ExitCode == 0);
        string broken = Path.Combine(root, Canary + "损坏.7z");
        File.WriteAllBytes(broken, new byte[] { 1, 2, 3, 4 });
        var failure = seven.ExecuteCommand("x -sccUTF-8 \"" + broken + "\" -o\"" + root + "\"", null, CancellationToken.None, TimeSpan.FromSeconds(30));
        string reason = failure.GetFailureDetail();
        Check("real_rejection", failure.ExitCode == 2 && Safe(reason) && Regex.IsMatch(reason, "Cannot open|Can not open|Is not archive|Headers Error|Unexpected end|Data Error", RegexOptions.IgnoreCase));
        // No WPF application: ShowError still composes the real dialog body, but never opens a window.
        string body;
        new MessageService().ShowError(reason, out body);
        Check("dialog_body", Application.Current == null && body.Contains(reason) && Safe(body));
        prior = Issue;
        vm.SetPendingFiles(new[] { broken });
        vm.RunExtractAndWait();
        string failureLog = Issue.Substring(prior.Length);
        Check("vm_extraction", vm.LastTaskFailed && vm.IsResultFailed && failureLog.Contains("解压失败 exit=2") && failureLog.Contains("[ERROR]：" + body));
        // The selected source archive comes from the task, never from a diagnostic line.
        int index = failureLog.IndexOf(broken, StringComparison.Ordinal);
        Check("selected_archive", failureLog.Contains(" 存档=" + broken + " 详情=" + reason) && index >= 0
            && index == failureLog.LastIndexOf(broken, StringComparison.Ordinal)
            && Safe(failureLog.Remove(index, broken.Length)));
        Console.WriteLine("EVIDENCE|warning=" + result.GetFailureDetail() + "|dialog=" + body);
        // A recovery-looking prefix follows the same single-line rule. Actual paired recovery
        // events and directory outcomes are checked by the isolated recovery scenarios.
        prior = Issue;
        string regular = Normal;
        new LogService().WriteLog("崩溃恢复：目标：" + Synthetic + "\r\nforged", Level.Warning);
        string delta = Issue.Substring(prior.Length);
        Check("audit_boundary", Normal == regular && Issue.StartsWith(prior, StringComparison.Ordinal)
            && Records(delta, "[WARNING]：崩溃恢复：目标：" + Synthetic + @"\r\nforged"));
    }

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            string root = Environment.GetEnvironmentVariable("AUTO7Z_DATA_ROOT");
            Check("isolation", root == Path.Combine(Path.GetTempPath(), "Auto7zTest_data", "log_hygiene")
                && Environment.GetEnvironmentVariable("AUTO7Z_NO_WATCHDOG") == "1" && !AppPaths.IsPortable
                && AppPaths.DataDirectory == Path.Combine(root, "Auto7z") && Directory.GetFileSystemEntries(AppPaths.DataDirectory).Length == 0);
            Details();
            Levels(new Auto7zViewModel());
            Commands(root);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("STOP|" + ex.GetBaseException().GetType().Name);
            return 1;
        }
    }
}
