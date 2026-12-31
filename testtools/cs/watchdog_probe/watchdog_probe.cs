// C# 5, framework-only. Usage: watchdog_probe.exe <absolute Auto7z.exe> <fresh work dir>
// No process launch/kill, recovery, registry, UI, or system hooks. All files
// are synthetic fixtures under the supplied work directory.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

internal static class WatchdogProbe
{
    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int failures;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine("CHECK|" + name + "|" + (ok ? "PASS" : "FAIL"));
        if (!ok) failures++;
    }

    private static string Absolute(string value)
    {
        if (String.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value))
            throw new ArgumentException("absolute path required");
        string full = Path.GetFullPath(value);
        if (!String.Equals(full.TrimEnd('\\', '/'), value.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("normalized path required");
        return full;
    }

    private static string ReadArgument(string commandLine, string name)
    {
        string marker = name + " ";
        int start = commandLine.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;
        if (start >= commandLine.Length || commandLine[start] != '"') return null;
        int end = commandLine.IndexOf('"', start + 1);
        return end < 0 ? null : commandLine.Substring(start + 1, end - start - 1);
    }

    private static void WriteLock(string directory, string jobId, int pid, string processStart)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "job.lock"),
            jobId + "\n" + pid + "\n2026-12-26T00:00:00.0000000Z\n" + processStart + "\n",
            new UTF8Encoding(false));
    }

    private static object NewOptions(Type runner, string current, string local, string portable,
        int pid, string start)
    {
        Type options = runner.GetNestedType("Options", BindingFlags.NonPublic);
        if (options == null) throw new MissingMemberException("WatchdogRunner.Options");
        object value = Activator.CreateInstance(options);
        options.GetField("DataDirectory", InstanceFields)
            .SetValue(value, current);
        options.GetField("LocalDataDirectory", InstanceFields)
            .SetValue(value, local);
        options.GetField("PortableDataDirectory", InstanceFields)
            .SetValue(value, portable);
        options.GetField("Pid", InstanceFields).SetValue(value, pid);
        options.GetField("StartTimeUtc", InstanceFields).SetValue(value, start);
        return value;
    }

    // LockSnapshot deliberately has no job ID. Check the selected root, PID and exact
    // process timestamp, then cross-check the independent fixture at that root.
    private static bool Owns(object snapshot, string directory, string job, int pid, string start)
    {
        if (snapshot == null) return false;
        Type type = snapshot.GetType();
        string selected = (string)type.GetField("DataDirectory", InstanceFields).GetValue(snapshot);
        if (!String.Equals(selected, Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase)
            || (int)type.GetField("Pid", InstanceFields).GetValue(snapshot) != pid
            || (string)type.GetField("ProcessStartTimeUtc", InstanceFields).GetValue(snapshot) != start) return false;
        string[] lines = File.ReadAllLines(Path.Combine(directory, "job.lock"), Encoding.UTF8);
        return lines.Length == (start == "" ? 3 : 4) && lines[0] == job
            && lines[1] == pid.ToString(CultureInfo.InvariantCulture)
            && (start == "" ? lines[2] == "job-time" : lines[3] == start);
    }

    private static string LauncherLine(Type launcher, string mode)
    {
        MethodInfo build = launcher.GetMethod("BuildArguments", StaticPrivate, null,
            new[] { typeof(int).MakeByRefType(), typeof(string).MakeByRefType() }, null);
        if (build == null || !build.GetParameters()[0].IsOut || !build.GetParameters()[1].IsOut)
            throw new MissingMethodException("BuildArguments(out int, out string)");
        object[] values = { 0, null };
        string line = (string)build.Invoke(null, values);
        using (var self = Process.GetCurrentProcess())
        {
            string expected = self.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            Check(mode + "_pid", (int)values[0] == self.Id && line.StartsWith(
                "--pid " + self.Id.ToString(CultureInfo.InvariantCulture) + " ", StringComparison.Ordinal));
            Check(mode + "_start", (string)values[1] == expected && ReadArgument(line, "--start") == expected);
        }
        return line;
    }

    private static void CheckTarget(MethodInfo probe, object handle, string start, string label,
        string state, string stage)
    {
        object[] values = { handle, start, null };
        string actual = probe.Invoke(null, values).ToString();
        Check(label, actual == state && (string)values[2] == stage);
    }

    private static void CheckLauncherArguments(string exe, string work)
    {
        Assembly product = Assembly.LoadFrom(exe);
        Type paths = product.GetType("Auto7z_WPF.Services.AppPaths", true);
        Type launcher = product.GetType("Auto7z_WPF.Services.WatchdogLauncher", true);
        Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", Path.Combine(work, "local-root"));
        paths.GetProperty("IsPortable").SetValue(null, false, null);
        string localLine = LauncherLine(launcher, "local");
        string localData = ReadArgument(localLine, "--data");
        string localCandidate = ReadArgument(localLine, "--local-data");
        string portableCandidate = ReadArgument(localLine, "--portable-data");
        string expectedLocal = Path.Combine(work, "local-root", "Auto7z");
        string expectedPortable = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), ".config", "Auto7z");
        Check("args_current_local", String.Equals(localData, expectedLocal, StringComparison.OrdinalIgnoreCase)
            && String.Equals(localData, localCandidate, StringComparison.OrdinalIgnoreCase));
        Check("args_include_portable_candidate", String.Equals(portableCandidate, expectedPortable,
            StringComparison.OrdinalIgnoreCase));

        paths.GetProperty("IsPortable").SetValue(null, true, null);
        string portableLine = LauncherLine(launcher, "portable");
        string switchedData = ReadArgument(portableLine, "--data");
        string switchedLocal = ReadArgument(portableLine, "--local-data");
        Check("args_portable_root", String.Equals(switchedData, expectedPortable, StringComparison.OrdinalIgnoreCase)
            && String.Equals(ReadArgument(portableLine, "--portable-data"), expectedPortable, StringComparison.OrdinalIgnoreCase));
        Check("args_switch_changes_current_root", !String.Equals(switchedData, localData,
            StringComparison.OrdinalIgnoreCase));
        Check("args_switch_keeps_local_candidate", String.Equals(switchedLocal, localCandidate,
            StringComparison.OrdinalIgnoreCase));
        paths.GetProperty("IsPortable").SetValue(null, false, null);
    }

    private static void CheckLockOwnerSelection(string watchdogExe, string work)
    {
        Assembly watchdog = Assembly.LoadFrom(watchdogExe);
        Type runner = watchdog.GetType("Auto7z_WPF.Services.WatchdogRunner", true);
        string local = Path.Combine(work, "synthetic-local");
        string portable = Path.Combine(work, "synthetic-portable");
        string start = "2026-12-26T01:02:03.0000000Z";
        WriteLock(local, "foreign-job", 77, "2020-01-01T00:00:00.0000000Z");
        WriteLock(portable, "owned-job", 77, start);
        string marker = Path.Combine(portable, "output", ".auto7z-owner");
        Directory.CreateDirectory(Path.GetDirectoryName(marker));
        File.WriteAllText(marker, "owned-job\n", new UTF8Encoding(false));

        object options = NewOptions(runner, local, local, portable, 77, start);
        MethodInfo find = runner.GetMethod("FindOwnedLock", StaticPrivate);
        if (find == null) throw new MissingMethodException("FindOwnedLock");
        object[] args = { options };
        object snapshot = find.Invoke(null, args);
        Check("lock_selects_matching_pid_and_start", Owns(snapshot, portable, "owned-job", 77, start));
        WriteLock(local, "other-match", 77, start);
        Check("lock_selects_portable_root", Owns(find.Invoke(null, args), portable, "owned-job", 77, start));
        WriteLock(local, "foreign-job", 77, "2020-01-01T00:00:00.0000000Z");
        Check("owner_marker_untouched", File.ReadAllText(marker, new UTF8Encoding(false)) == "owned-job\n");

        object stale = NewOptions(runner, local, local, portable, 77,
            "2026-12-26T05:02:03.0000000Z");
        object[] staleArgs = { stale };
        object none = find.Invoke(null, staleArgs);
        Check("pid_reuse_start_mismatch_not_owned", none == null);
        object near = NewOptions(runner, local, local, portable, 77, "2026-12-26T01:02:03.0000001Z");
        Check("one_tick_reuse_not_owned", find.Invoke(null, new object[] { near }) == null);
        WriteLock(portable, "unrelated", 88, start);
        Check("foreign_pid_rejected", find.Invoke(null, args) == null);
        string absent = Path.Combine(work, "absent-portable-root", "Auto7z");
        object back = NewOptions(runner, absent, local, absent, 77, start);
        object[] backArgs = { back };
        WriteLock(local, "local-job", 77, start);
        Check("back_to_local", Owns(find.Invoke(null, backArgs), local, "local-job", 77, start));
        string foreign = Path.Combine(Path.GetDirectoryName(absent), "foreign.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(absent));
        File.WriteAllText(foreign, "keep");
        Check("foreign_config_local_owner", Owns(find.Invoke(null, backArgs), local, "local-job", 77, start));
        object noStart = NewOptions(runner, absent, local, absent, 77, null);
        Check("alternate_requires_target_start", find.Invoke(null, new object[] { noStart }) == null);
        object oldOptions = NewOptions(runner, absent, null, null, 77, start);
        Check("legacy_options_never_search_other_root", find.Invoke(null, new object[] { oldOptions }) == null);
        Check("foreign_config_untouched", File.ReadAllText(foreign) == "keep" && !Directory.Exists(absent));
        File.WriteAllText(Path.Combine(local, "job.lock"), "legacy\n77\njob-time\n");
        Check("legacy_cannot_override_root", find.Invoke(null, backArgs) == null);
        File.Delete(foreign);
        Directory.Delete(Path.GetDirectoryName(absent), false);
        WriteLock(local, "broken", 77, "not-a-time");
        Check("malformed_time_rejected", find.Invoke(null, backArgs) == null);
        File.WriteAllText(Path.Combine(local, "job.lock"), "legacy\n77\njob-time\n");
        Check("legacy_pid_only", Owns(find.Invoke(null, backArgs), local, "legacy", 77, ""));
        Check("inactive_portable_not_recreated", !Directory.Exists(Path.GetDirectoryName(absent)));
    }

    // 只在探针自身的现有句柄上读身份，不调用等待、恢复或终止入口。
    private static void CheckProcessIdentity(string exe, string watchdogExe)
    {
        Type state = Assembly.LoadFrom(exe).GetType("Auto7z_WPF.Services.TaskStateService", true);
        Type runner = Assembly.LoadFrom(watchdogExe).GetType("Auto7z_WPF.Services.WatchdogRunner", true);
        MethodInfo probe = runner.GetMethod("ProbeTarget", StaticPrivate, null,
            new[] { typeof(Microsoft.Win32.SafeHandles.SafeProcessHandle), typeof(string), typeof(string).MakeByRefType() }, null);
        if (probe == null || !probe.GetParameters()[2].IsOut)
            throw new MissingMethodException("ProbeTarget(SafeProcessHandle, string, out string)");
        MethodInfo build = state.GetMethod("BuildChildReceipt", StaticPrivate);
        MethodInfo parse = state.GetMethod("RegisteredChildPid", StaticPrivate);
        MethodInfo matches = state.GetMethod("MatchesChild", StaticPrivate);
        Type snapshot = state.GetNestedType("JobLockSnapshot", BindingFlags.NonPublic);
        using (Process self = Process.GetCurrentProcess())
        {
            DateTime start = self.StartTime.ToUniversalTime();
            long created = start.ToFileTimeUtc();
            string exact = start.ToString("o", CultureInfo.InvariantCulture);
            string near = start.AddTicks(1).ToString("o", CultureInfo.InvariantCulture);
            object handle = self.SafeHandle;
            CheckTarget(probe, handle, exact, "wait_matches_handle", "Alive", "process-times");
            CheckTarget(probe, handle, near, "wait_rejects_one_tick", "AlreadyGone", "process-times");
            CheckTarget(probe, handle, null, "wait_missing_unknown", "Unknown", "target-start");
            CheckTarget(probe, handle, "bad", "wait_bad_unknown", "Unknown", "target-start");

            // 用现有父 PID、合成任务时间测试身份判据。不会打开父进程或把探针登记到磁盘。
            Type basic = state.GetNestedType("ProcessBasicInformation", BindingFlags.NonPublic);
            int size = System.Runtime.InteropServices.Marshal.SizeOf(basic);
            object[] query = { handle, 0, null, size, 0 };
            int status = (int)state.GetMethod("NtQueryInformationProcess", StaticPrivate).Invoke(null, query);
            if (status != 0 || (int)query[4] != size) throw new Exception("self identity query failed");
            int parent = ((IntPtr)basic.GetField("ParentPid").GetValue(query[2])).ToInt32();
            string job = Guid.NewGuid().ToString("N");
            string issued = start.AddSeconds(-1).ToString("o", CultureInfo.InvariantCulture);
            string[] lines = { job, parent.ToString(CultureInfo.InvariantCulture), issued, issued };
            object owner = Activator.CreateInstance(snapshot, new object[] { lines });
            string receipt = (string)build.Invoke(null, new object[] { owner, self.Id, created });
            string image = self.MainModule.FileName;
            Check("child_round_trip", (int)parse.Invoke(null, new object[] { owner, receipt }) == self.Id);
            Check("child_matches_handle", (bool)matches.Invoke(null, new object[] { handle, owner, receipt, image }));
            Check("child_wrong_image", !(bool)matches.Invoke(null, new object[] { handle, owner, receipt, image + ".wrong" }));
            object changed = build.Invoke(null, new object[] { owner, self.Id, created + 1 });
            Check("child_wrong_creation", !(bool)matches.Invoke(null, new object[] { handle, owner, changed, image }));
            changed = build.Invoke(null, new object[] { owner, self.Id + 1, created });
            Check("child_wrong_pid", !(bool)matches.Invoke(null, new object[] { handle, owner, changed, image }));
            Check("child_missing", (int)parse.Invoke(null, new object[] { owner, null }) == 0);
            Check("child_truncated", (int)parse.Invoke(null, new object[] { owner, self.Id.ToString() }) == 0);
            Check("child_parent_self", build.Invoke(null, new object[] { owner, parent, created }) == null);
            Check("child_predates_job", build.Invoke(null, new object[] { owner, self.Id, created - 20000000 }) == null);
            lines[1] = (parent + 1).ToString(CultureInfo.InvariantCulture);
            object foreign = Activator.CreateInstance(snapshot, new object[] { lines });
            changed = build.Invoke(null, new object[] { foreign, self.Id, created });
            Check("child_wrong_parent", !(bool)matches.Invoke(null, new object[] { handle, foreign, changed, image }));
            lines[1] = parent.ToString(CultureInfo.InvariantCulture);
            lines[0] = Guid.NewGuid().ToString("N");
            object otherJob = Activator.CreateInstance(snapshot, new object[] { lines });
            Check("receipt_wrong_job", (int)parse.Invoke(null, new object[] { otherJob, receipt }) == 0);
            object legacy = Activator.CreateInstance(snapshot, new object[] { new string[] { job, lines[1], issued } });
            Check("receipt_legacy_lock", (int)parse.Invoke(null, new object[] { legacy, receipt }) == 0);
        }
    }

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2) throw new ArgumentException("expected Auto7z.exe and fresh work dir");
            string exe = Absolute(args[0]);
            string work = Absolute(args[1]);
            if (!File.Exists(exe)) throw new FileNotFoundException("product missing", exe);
            string watchdogExe = Path.Combine(Path.GetDirectoryName(exe), "Auto7zWatchdog.exe");
            if (!File.Exists(watchdogExe)) throw new FileNotFoundException("watchdog assembly missing", watchdogExe);
            Directory.CreateDirectory(work);
            if (Directory.GetFileSystemEntries(work).Length != 0)
                throw new IOException("work directory must be empty");

            CheckLauncherArguments(exe, work);
            CheckLockOwnerSelection(watchdogExe, work);
            CheckProcessIdentity(exe, watchdogExe);
            Console.WriteLine("TOTAL_FAIL=" + failures);
            return failures == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException());
            return 2;
        }
    }
}
