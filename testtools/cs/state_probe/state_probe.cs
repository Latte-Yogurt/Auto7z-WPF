// C# 5, framework-only. Isolated synthetic fixtures; no GUI or registry.
// Usage: state_probe.exe <absolute Auto7z.exe> <absolute new/empty data root>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

internal static class StateProbe
{
    private static Type service;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static int failures, total;

    private static void Check(string label, bool ok)
    {
        total++;
        if (!ok) failures++;
        Console.WriteLine("CHECK|" + label + (ok ? "|PASS" : "|FAIL"));
    }

    private static object Call(string method, params object[] args)
    {
        MethodInfo m = service.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (m == null) throw new MissingMethodException(method);
        return m.Invoke(null, args);
    }

    private static string Absolute(string value)
    {
        if (String.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value))
            throw new ArgumentException("An absolute path is required");
        string path = Path.GetFullPath(value);
        if (!String.Equals(path.TrimEnd('\\', '/'), value.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a normalized absolute path");
        return path;
    }

    private static void CheckRegistration(string root, string data, string label, string initial)
    {
        string state = Path.Combine(data, "TaskState.json");
        string jobLock = Path.Combine(data, "job.lock");
        string output = Path.Combine(root, "output-" + label);
        string marker = Path.Combine(output, ".auto7z-owner");
        // Only create a job on the no-lock path.
        if (File.Exists(jobLock) || Directory.Exists(output)) throw new IOException("Unexpected fixture collision");
        File.WriteAllText(state, initial, Utf8);
        DateTime before = DateTime.UtcNow;
        bool started = (bool)Call("TryMarkTaskStartedWithFormat", output, "SevenZip", "Compress");
        Check(label + "_start", started);
        if (started)
        {
            try
            {
                string[] lines = File.ReadAllLines(jobLock, Utf8);
                string[] owner = File.ReadAllLines(marker, Utf8);
                Check(label + "_owner", lines.Length == 4 && owner.Length > 0 && lines[0].Length > 0
                    && lines[0] == owner[0] && File.ReadAllText(state, Utf8).Contains(lines[0]));
                DateTime taskStart;
                using (var self = Process.GetCurrentProcess())
                {
                    Check(label + "_task_identity", lines.Length == 4 && lines[1] == self.Id.ToString(CultureInfo.InvariantCulture)
                        && DateTime.TryParseExact(lines[2], "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out taskStart)
                        && taskStart.Kind == DateTimeKind.Utc && before <= taskStart && taskStart <= DateTime.UtcNow);
                    Check(label + "_process_start", lines.Length == 4 && (string)Call("ReadLockStartTime") == lines[3]
                        && lines[3] == self.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                }
            }
            finally { Call("MarkTaskFinished"); }
        }
        Check(label + "_released", !File.Exists(marker) && !File.Exists(jobLock));
    }

    private static void CheckCandidates(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "names")).FullName;
        string[] excluded = { ".auto7z-owner", "normal.7z.002", ".git.7z.002", "sample.7z.001.tmp",
            "sample.tar.zst.sha256", "other.tmp", "note.001.tmp", "user.txt" };
        foreach (string name in excluded) File.WriteAllText(Path.Combine(dir, name), "fixture", Utf8);
        Check("no_candidate", !(bool)Call("HasArchiveCandidate", dir));
        string[] dotted = { ".git.7z", ".cache.ZIP", ".config.7z.001", ".docs.tar.zst" };
        foreach (string name in dotted) File.WriteAllText(Path.Combine(dir, name), "name only", Utf8);
        Check("dotted_fast_path", (bool)Call("HasArchiveCandidate", dir));
        string[] normal = { "normal.7z", "other.zip", "sample.TAR", "split.7z.001", "legacy.001" };
        foreach (string name in normal) File.WriteAllText(Path.Combine(dir, name), "name only", Utf8);
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in (IEnumerable<string>)Call("FindArchiveCandidates", dir)) actual.Add(Path.GetFileName(path));
        foreach (string name in dotted) Check("candidate_" + name, actual.Contains(name));
        foreach (string name in normal) Check("candidate_" + name, actual.Contains(name));
        Check("exclude_sidecars_and_later_volumes", !actual.Overlaps(excluded));
    }

    private static bool Witness(Type service, string dir, string job, string plan, bool holdFiles)
    {
        Type receipt = service.Assembly.GetType("Auto7z_WPF.Services.ArchiveReceipt");
        if (receipt == null) throw new TypeLoadException("ArchiveReceipt");
        var streams = new System.Collections.Generic.List<FileStream>();
        try
        {
            if (holdFiles)
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    if (Path.GetFileName(file) != ".auto7z-owner")
                        streams.Add(new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete));
                }
            }
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object record = Activator.CreateInstance(receipt, flags, null, new object[] { Path.Combine(dir, ".auto7z-owner"), job, plan }, null);
            using (var writer = System.Diagnostics.Process.GetCurrentProcess())
                receipt.GetMethod("Observe", flags).Invoke(record, new object[] { writer });
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
        string[] lines = File.ReadAllLines(Path.Combine(dir, ".auto7z-owner"));
        return lines.Length == 4 && lines[3].StartsWith("files-v1:", StringComparison.Ordinal);
    }

    private static bool Absent(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static string NewOutput(string root, string name)
    {
        string path = Path.Combine(root, name + "_压缩文件_1234567890abcdef");
        var helper = service.Assembly.GetType("Auto7z_WPF.Services.FileSystemHelper", true);
        if (!Absent(path) || !(bool)helper.GetMethod("IsGeneratedFolderName").Invoke(null, new object[] { Path.GetFileName(path) }))
            throw new IOException("Invalid output fixture: " + name);
        return Directory.CreateDirectory(path).FullName;
    }

    private static void Seed(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(Utf8.GetBytes("keep"), 0, 4);
        if (!Kept(path)) throw new IOException("Incomplete fixture: " + name);
    }

    // DL-13: top-level fallback only. DL-12: matching owner permits recursive
    // loss of unrelated files. This helper test does not establish eligibility
    // for recovery, nor does it model an inaccessible or occupied output.
    private static void CheckOrphanRules(string root)
    {
        const string job = "job123";
        string[] remove = { "report.001.tmp", "project.data.002.tmp", "game.7z.002", "game.7z.003.tmp",
            ".game.ZIP.001.TMP", "item.tar.zst.tmp", "zero.7z.000" };
        string[] keep = { "plain.tmp", "report.001", "good.7z", "long.7z.1000", "wide.7z.００１" };
        string dir = NewOutput(root, "unmarked");
        foreach (string name in remove) Seed(dir, name);
        foreach (string name in keep) Seed(dir, name);
        string nested = Directory.CreateDirectory(Path.Combine(dir, "notes")).FullName;
        Seed(nested, remove[0]);
        string result = Call("DeleteOutputDirectory", dir, job).ToString();
        Check("unmarked_retained", result == "RetainedSafely" && Directory.Exists(dir));
        foreach (string name in remove) Check("unmarked_removed_" + name, Absent(Path.Combine(dir, name)));
        foreach (string name in keep) Check("unmarked_" + name, Kept(Path.Combine(dir, name)));
        Check("unmarked_nested_kept", Kept(Path.Combine(nested, remove[0])));

        dir = NewOutput(root, "mixed");
        foreach (string name in remove) Seed(dir, name);
        foreach (string name in keep) Seed(dir, name);
        nested = Directory.CreateDirectory(Path.Combine(dir, "notes")).FullName;
        Seed(nested, "user.txt");
        string marker = Path.Combine(dir, ".auto7z-owner");
        File.WriteAllText(marker, job + "\n2026-12-01T00:00:00Z\narchive:game.7z\n", Utf8);
        if (File.ReadAllLines(marker)[0] != job) throw new IOException("Invalid owner");
        result = Call("DeleteOutputDirectory", dir, job).ToString();
        Check("mixed_deleted", result == "Deleted" && Absent(marker) && Absent(dir));
        Check("mixed_nested_deleted", Absent(Path.Combine(nested, "user.txt")));
        foreach (string name in remove) Check("mixed_" + name, Absent(Path.Combine(dir, name)));
        foreach (string name in keep) Check("mixed_" + name, Absent(Path.Combine(dir, name)));

        dir = NewOutput(root, "foreign");
        Seed(dir, remove[0]);
        Seed(dir, ".auto7z-owner");
        result = Call("DeleteOutputDirectory", dir, job).ToString();
        Check("foreign_no_fallback", result == "RetainedSafely" && Kept(Path.Combine(dir, remove[0]))
            && Kept(Path.Combine(dir, ".auto7z-owner")));

        dir = NewOutput(root, "marker_directory");
        Seed(dir, remove[0]);
        marker = Directory.CreateDirectory(Path.Combine(dir, ".auto7z-owner")).FullName;
        result = Call("DeleteOutputDirectory", dir, job).ToString();
        Check("unverifiable_marker_no_fallback", result == "RetainedSafely" && Directory.Exists(marker)
            && Kept(Path.Combine(dir, remove[0])));
    }

    // CALL-015 / DL-11..13: the directory owner is NOT a receipt for each file.
    // These are post-verdict helper calls, not claims about archive integrity.
    private static void ExpectOwnedDeletion(string label, string dir, string job)
    {
        string marker = Path.Combine(dir, ".auto7z-owner");
        Check(label + "_owner", File.ReadAllLines(marker, Utf8)[0] == job);
        string result = Call("DeleteOutputDirectory", dir, job).ToString();
        Check(label, result == "Deleted" && Absent(marker) && Absent(dir));
    }

    // Historical file-set component only. A strict DeleteSet refusal says nothing
    // about whether TaskStateService may remove the owned directory today.
    private static bool DeleteReceiptSet(string marker, string job, string plan)
    {
        Type receipt = service.Assembly.GetType("Auto7z_WPF.Services.ArchiveReceipt", true);
        MethodInfo delete = receipt.GetMethod("DeleteSet", BindingFlags.NonPublic | BindingFlags.Static);
        return (bool)delete.Invoke(null, new object[] { marker, job, plan, 0 });
    }

    // Run each scenario on two disjoint fixture trees. Never call a second
    // cleanup on the residue of the first one.
    private static void CheckFileSets(string root, bool receiptOnly)
    {
        const string job = "job123";
        const string plan = "game.7z";
        const string planned = job + "\n2026-12-01T00:00:00Z\narchive:game.7z\n";
        string dir = NewOutput(root, "legacy");
        string marker = Path.Combine(dir, ".auto7z-owner");
        File.WriteAllText(marker, job + "\n2026-12-01T00:00:00Z\n", Utf8);
        Seed(dir, "legacy.7z.002");
        if (receiptOnly)
            Check("legacy_without_plan", !DeleteReceiptSet(marker, job, null)
                && Kept(Path.Combine(dir, "legacy.7z.002")) && File.Exists(marker));
        else ExpectOwnedDeletion("owned_without_plan", dir, job);

        string[] fragments = { "game.7z.002", "game.7z.003.tmp", "game.7z.tmp" };
        foreach (string part in fragments)
        {
            dir = NewOutput(root, "foreign" + total);
            marker = Path.Combine(dir, ".auto7z-owner");
            File.WriteAllText(marker, planned, Utf8);
            Seed(dir, part);
            if (receiptOnly)
            {
                Check("unobserved_" + part, !Witness(service, dir, job, plan, false));
                Check("external_matching_" + part, !DeleteReceiptSet(marker, job, plan)
                    && Kept(Path.Combine(dir, part)) && File.ReadAllText(marker, Utf8) == planned);
            }
            else ExpectOwnedDeletion("owned_unobserved_" + part, dir, job);
        }

        foreach (string action in new[] { "replace", "rewrite", "add", "tamper" })
        {
            dir = NewOutput(root, action);
            marker = Path.Combine(dir, ".auto7z-owner");
            File.WriteAllText(marker, planned, Utf8);
            string first = Path.Combine(dir, "game.7z.002");
            string last = Path.Combine(dir, "game.7z.003.tmp");
            File.WriteAllText(first, "part", Utf8);
            File.WriteAllText(last, "orig", Utf8);
            Check((receiptOnly ? "witness_" : "owned_witness_") + action, Witness(service, dir, job, plan, true));
            DateTime created = File.GetCreationTimeUtc(last);
            DateTime modified = File.GetLastWriteTimeUtc(last);
            bool changed = action == "replace" || action == "rewrite";
            if (changed)
            {
                if (action == "replace") File.Move(last, Path.Combine(root, "original.tmp"));
                File.WriteAllText(last, "keep", Utf8);
                File.SetCreationTimeUtc(last, created);
                File.SetLastWriteTimeUtc(last, modified);
            }
            if (action == "add") Seed(dir, "game.7z.004");
            if (action == "tamper") File.AppendAllText(marker, "broken", Utf8);
            if (receiptOnly)
                Check("protect_set_" + action, !DeleteReceiptSet(marker, job, plan) && File.Exists(marker)
                    && File.ReadAllText(first, Utf8) == "part" && File.ReadAllText(last, Utf8) == (changed ? "keep" : "orig")
                    && (action != "add" || Kept(Path.Combine(dir, "game.7z.004"))));
            else ExpectOwnedDeletion("owned_changed_set_" + action, dir, job);
        }

        dir = NewOutput(root, "planned");
        marker = Path.Combine(dir, ".auto7z-owner");
        File.WriteAllText(marker, planned, Utf8);
        foreach (string name in fragments) File.WriteAllText(Path.Combine(dir, name), "fragment", Utf8);
        Check(receiptOnly ? "writer_receipt" : "owned_writer_receipt", Witness(service, dir, job, plan, true));
        if (receiptOnly)
            Check("receipt_commit", DeleteReceiptSet(marker, job, plan) && Absent(marker)
                && Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0);
        else ExpectOwnedDeletion("planned_directory_deleted", dir, job);
        foreach (string name in fragments)
            Check((receiptOnly ? "receipt_removed_" : "remove_planned_") + name, Absent(Path.Combine(dir, name)));
    }

    private static void CheckCleanupScope()
    {
        Type origin = service.GetNestedType("CleanupOrigin", BindingFlags.NonPublic);
        foreach (string name in new[] { "Ordinary", "Crash" })
        {
            object source = Enum.Parse(origin, name);
            Check(name + "_matched", Call("SelectCleanupScope", source, true, true).ToString() == "OwnedDirectory");
            Check(name + "_mismatch", Call("SelectCleanupScope", source, true, false).ToString() == "Keep");
            // Also covers loss of the marker after earlier successful ordinary ownership checks.
            Check(name + "_missing_at_delete", Call("SelectCleanupScope", source, false, false).ToString()
                == (name == "Crash" ? "TopLevel" : "Keep"));
        }
    }

    private static void CheckFailedCommands(string root, string jobLock)
    {
        foreach (string mode in new[] { "matching", "missing", "mismatch" })
        {
            string dir = Path.Combine(root, mode + "_压缩文件_1234567890abcdef");
            if (!(bool)Call("TryRegisterTask", dir, "7z", "Compress", "game.7z"))
                throw new IOException("Registration failed");
            string marker = Path.Combine(dir, ".auto7z-owner");
            string userFile = Path.Combine(dir, "game.7z.002");
            try
            {
                Seed(dir, "game.7z.002");
                Check(mode + "_initial_owner", File.ReadAllLines(marker, Utf8)[0] == File.ReadAllLines(jobLock, Utf8)[0]);
                Check(mode + "_no_candidate", !(bool)Call("HasArchiveCandidate", dir));
                if (mode == "missing") File.Delete(marker);
                if (mode == "mismatch") File.WriteAllText(marker, "keep", Utf8);
                Call("CleanupFailedCompression", dir);
                if (mode == "matching")
                    Check("failed_command_owned_deleted", Absent(dir) && Absent(userFile));
                else
                    Check("failed_command_retains_external_" + mode, Kept(userFile)
                        && (mode == "missing" ? Absent(marker) : Kept(marker)));
            }
            finally { Call("MarkTaskFinished"); }
            Check(mode + "_release", Absent(jobLock) && (mode == "matching" ? Absent(dir) : Kept(userFile)));
        }
    }

    private static bool Kept(string path)
    {
        return File.Exists(path) && File.ReadAllText(path, Utf8) == "keep";
    }

    private static void CheckRecovery(string root, string data)
    {
        string jobLock = Path.Combine(data, "job.lock");
        string state = Path.Combine(data, "TaskState.json");
        string dir = Path.Combine(root, "unknown_压缩文件_1234567890abcdef");
        if (!(bool)Call("TryMarkTaskStartedWithFormat", dir, "SevenZip", "Compress"))
            throw new IOException("Registration failed");
        string marker = Path.Combine(dir, ".auto7z-owner");
        string item = Path.Combine(dir, "unknown.7z.002");
        File.WriteAllText(item, "keep", Utf8);
        string[] lines = File.ReadAllLines(jobLock, Utf8);
        lines[3] = "not-a-timestamp";
        File.WriteAllLines(jobLock, lines, Utf8);
        Call("CleanupStaleTask");
        Check("malformed_time_live_pid_keeps_lock", File.Exists(jobLock) && File.ReadAllText(state).Contains(lines[0]));
        Check("malformed_time_not_dead", Kept(item) && File.Exists(marker));
        string blocked = Path.Combine(root, "blocked_压缩文件_1234567890abcdef");
        Check("malformed_time_refuse_second_job", !(bool)Call("TryMarkTaskStartedWithFormat", blocked, "7z", "Compress")
            && !Directory.Exists(blocked) && File.ReadAllText(jobLock).Contains(lines[0]));
        lines[1] = "2147483647";
        File.WriteAllLines(jobLock, lines, Utf8);
        Call("CleanupStaleTask");
        Check("malformed_time_stale_pid_releases_only_lock", !File.Exists(jobLock) && Kept(item) && File.Exists(marker));
        Call("MarkTaskFinished");

        dir = Path.Combine(root, "retained_压缩文件_1234567890abcdef");
        if (!(bool)Call("TryMarkTaskStartedWithFormat", dir, "SevenZip", "Compress"))
            throw new IOException("Registration failed");
        marker = Path.Combine(dir, ".auto7z-owner");
        item = Path.Combine(dir, "user.txt");
        File.WriteAllText(item, "keep", Utf8);
        lines = File.ReadAllLines(jobLock, Utf8);
        lines[1] = "2147483647";
        File.WriteAllLines(jobLock, lines, Utf8);
        Call("CleanupStaleTask");
        Check("stale_owner_kept", Kept(item) && File.Exists(marker));
        Check("stale_done_released", !File.Exists(jobLock) && File.ReadAllText(state).Contains("\"done\""));
        Call("MarkTaskFinished");

        CheckFailedCommands(root, jobLock);

        dir = Path.Combine(root, "replaced_压缩文件_1234567890abcdef");
        if (!(bool)Call("TryMarkTaskStartedWithFormat", dir, "SevenZip", "Compress"))
            throw new IOException("Registration failed");
        marker = Path.Combine(dir, ".auto7z-owner");
        File.WriteAllText(marker, "keep", Utf8);
        Call("MarkTaskFinished");
        Check("normal_finish_foreign_marker", Kept(marker) && !File.Exists(jobLock));
    }

    private static void FinishWithReader(string root, string data)
    {
        string path = Path.Combine(data, "job.lock");
        string dir = Path.Combine(root, "reader_压缩文件_1234567890abcdef");
        string next = Path.Combine(root, "next_压缩文件_1234567890abcdef");
        if (!(bool)Call("TryMarkTaskStartedWithFormat", dir, "SevenZip", "Compress"))
            throw new IOException("Registration failed");
        string item = Path.Combine(dir, "delivered.txt");
        File.WriteAllText(item, "keep", Utf8);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Call("MarkTaskFinished");
            Check("done_while_read_locked", File.Exists(path) && File.ReadAllText(Path.Combine(data, "TaskState.json")).Contains("\"done\""));
            Check("busy_lock_blocks_new_task", !(bool)Call("TryMarkTaskStartedWithFormat", next, "SevenZip", "Compress"));
        }
        string[] original = File.ReadAllLines(path, Utf8);
        string[] other = (string[])original.Clone();
        other[0] = Guid.NewGuid().ToString("N");
        File.WriteAllLines(path, other, Utf8);
        Call("CleanupStaleTask");
        Check("foreign_live_lock_preserved", File.Exists(path) && File.ReadAllLines(path)[0] == other[0]);
        File.WriteAllLines(path, original, Utf8);
        bool started = (bool)Call("TryMarkTaskStartedWithFormat", next, "SevenZip", "Compress");
        Check("restart_after_lock_release", started && Kept(item) && File.ReadAllLines(path)[0] != original[0]);
        if (started) Call("MarkTaskFinished");
        Check("finish_retry_keeps_output", Kept(item) && !File.Exists(path));
    }

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2) throw new ArgumentException("Expected absolute product path and fresh data root");
            string exe = Absolute(args[0]);
            string root = Absolute(args[1]);
            if (!File.Exists(exe)) throw new FileNotFoundException("Product not found", exe);
            for (DirectoryInfo current = new DirectoryInfo(root); current != null; current = current.Parent)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Refusing a redirected data root");
            }
            Directory.CreateDirectory(root);
            if (Directory.GetFileSystemEntries(root).Length != 0) throw new IOException("Data root must be empty");
            Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", root);
            Environment.SetEnvironmentVariable("AUTO7Z_NO_WATCHDOG", "1");
            Assembly product = Assembly.LoadFrom(exe);
            Type paths = product.GetType("Auto7z_WPF.Services.AppPaths", true);
            paths.GetProperty("IsPortable").SetValue(null, false, null);
            string data = Path.Combine(root, "Auto7z");
            if (!String.Equals(data, (string)paths.GetProperty("DataDirectory").GetValue(null, null),
                              StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected data root");
            Directory.CreateDirectory(data);
            service = product.GetType("Auto7z_WPF.Services.TaskStateService", true);
            CheckRegistration(root, data, "empty", "{}");
            CheckRegistration(root, data, "done_without_id", "{\"JobState\":\"done\"}");
            CheckRegistration(root, data, "missing_state", "{\"JobOutputDir\":\"\"}");
            CheckRegistration(root, data, "active_without_lock", "{\"JobState\":\"active\"}");
            CheckRegistration(root, data, "old_format", "{\"JobId\":\"\",\"JobState\":\"done\"}");
            CheckCandidates(root);
            CheckCleanupScope();
            CheckOrphanRules(root);
            CheckFileSets(Directory.CreateDirectory(Path.Combine(root, "current")).FullName, false);
            CheckFileSets(Directory.CreateDirectory(Path.Combine(root, "receipt")).FullName, true);
            CheckRecovery(root, data);
            // 旧锁解析用例只读，移除夹具后再验证临时占用。
            string jobLock = Path.Combine(data, "job.lock");
            if (File.Exists(jobLock)) throw new IOException("Unexpected lock");
            File.WriteAllText(jobLock, "sample\n0\n2020-01-01T00:00:00Z\n", Utf8);
            Check("legacy_start", (string)Call("ReadLockStartTime") == String.Empty);
            File.Delete(jobLock);
            FinishWithReader(root, data);
            Console.WriteLine("TOTAL=" + total + " FAIL=" + failures);
            return failures == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException());
            return 2;
        }
    }
}
