// Framework C# 5. Run each case in a fresh process, with an existing empty local root.
// taskstatetmp_probe.exe <absolute Auto7z.exe> <root> <replace|move|occupied|empty|done> <live driver PID> <exited compiler PID>
// Set AUTO7Z_DATA_ROOT=<root>, AUTO7Z_NO_WATCHDOG=1 before launching. No GUI, task recovery or child processes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using Microsoft.Win32.SafeHandles;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;

internal static class TaskStateTmpProbe
{
    private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static Type service, gate;
    private static string root, data, target, backup, own;
    private static int total, failed, live, dead;

    private static void Check(string label, bool ok)
    {
        total++;
        if (!ok) failed++;
        Console.WriteLine("CHECK|" + label + (ok ? "|PASS" : "|FAIL"));
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Plain(string directory)
    {
        Require(directory.Length > 3 && directory[1] == ':' && directory[2] == '\\' &&
                directory == Path.GetFullPath(directory), "Expected absolute local directory");
        for (DirectoryInfo dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent)
            Require(dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) == 0, "Unsafe directory");
    }

    private static string Stamp(string path)
    {
        if (!File.Exists(path)) return Directory.Exists(path) ? "DIR" : "ABSENT";
        using (var sha = SHA256.Create())
            return File.GetLastWriteTimeUtc(path).Ticks + "|" + new FileInfo(path).Length + "|" +
                BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
    }

    private static void Snapshot(string stage)
    {
        Console.WriteLine("SNAPSHOT|" + stage + "|ticksUTC|bytes|SHA256");
        foreach (string path in Directory.GetFileSystemEntries(data))
            Console.WriteLine(Path.GetFileName(path) + "|" + Stamp(path));
    }

    private static bool Write(string state)
    {
        var values = new List<KeyValuePair<string, string>> {
            new KeyValuePair<string, string>("JobId", ""),
            new KeyValuePair<string, string>("JobState", state) };
        return (bool)service.GetMethod("WriteStateAtomic", Private).Invoke(null,
            new object[] { values, new List<bool> { false, false } });
    }

    private static void ExpectFailure(string stage)
    {
        Snapshot("before-" + stage);
        Exception error = null;
        try { Write("cleaning"); }
        catch (TargetInvocationException ex) { error = ex.InnerException; }
        Console.WriteLine("EXCEPTION|" + error);
        Check(stage + "_throws_io", error is IOException || error is UnauthorizedAccessException);
        Snapshot("after-" + stage);
        Check(stage + "_gate_released", (int)gate.GetField("_writerDepth", Private).GetValue(null) == 0);
    }

    private static void Atomic(string mode)
    {
        if (mode == "move")
        {
            Directory.CreateDirectory(target);
            ExpectFailure(mode);
            Check("move_preserves_directory", Directory.Exists(target) && !File.Exists(backup));
            Check("move_no_residue", Stamp(own) == "ABSENT");
            return;
        }
        Check("create", Write("active") && File.Exists(target) && !File.Exists(backup) && !File.Exists(own));
        string first = File.ReadAllText(target);
        Check("replace", Write("done") && !File.Exists(own) && File.ReadAllText(backup) == first);
        string current = File.ReadAllText(target);
        Check("flat_json", current.Contains("\"done\"") && first.Contains("\"active\"") &&
              current.IndexOf('{') == current.LastIndexOf('{') && current.IndexOf('{') == 0);
        File.SetLastWriteTimeUtc(target, new DateTime(2003, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(backup, new DateTime(2002, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        string mainStamp = Stamp(target), bakStamp = Stamp(backup);
        Check("unchanged_returns_false", !Write("done"));
        Check("unchanged_bytes_mtimes", Stamp(target) == mainStamp && Stamp(backup) == bakStamp);
        if (mode == "occupied")
        {
            File.WriteAllText(own, "existing", Utf8);
            string existing = Stamp(own);
            using (File.Open(own, FileMode.Open, FileAccess.Read, FileShare.Read)) ExpectFailure(mode);
            Check("denied_preserves_existing", Stamp(own) == existing);
        }
        else
        {
            using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read)) ExpectFailure(mode);
            Check("replace_no_residue", Stamp(own) == "ABSENT");
        }
        Check("failure_bytes_mtimes", Stamp(target) == mainStamp && Stamp(backup) == bakStamp);
        Check("retry", Write("cleaning") && !File.Exists(own) && File.ReadAllText(backup) == current &&
              File.ReadAllText(target).Contains("\"cleaning\""));
    }

    // Decode instructions rather than searching for bytes inside operands.
    // An intact file alone cannot tell a missing first guard from a later veto.
    private static bool GuardsBeforeDelete(MethodInfo clean, MethodInfo alive, MethodInfo delete)
    {
        var codes = new Dictionary<short, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public))
        {
            var op = (OpCode)field.GetValue(null);
            codes[op.Value] = op;
        }
        // A call alone is not a veto: the second PID check can mask a dropped result.
        // Match the lifted bool? != false test in both Debug and Release. The only
        // decision between IsSameProcessAlive and TryDeleteStateTemp must bypass
        // deletion; an extra PID exception (the Ignore mutation) is not a veto.
        bool guarded = false, value = false, hasValue = false, combined = false;
        int decisions = 0;
        long skip = -1;
        using (var il = new BinaryReader(new MemoryStream(clean.GetMethodBody().GetILAsByteArray())))
        {
            while (il.BaseStream.Position < il.BaseStream.Length)
            {
                short code = il.ReadByte();
                if (code == 0xfe) code = unchecked((short)(0xfe00 | il.ReadByte()));
                var op = codes[code];
                if (guarded)
                {
                    if (op == OpCodes.Pop) return false;
                    if (op == OpCodes.And && value && hasValue) combined = true;
                    if (op.OperandType == OperandType.ShortInlineBrTarget || op.OperandType == OperandType.InlineBrTarget)
                    {
                        int delta = op.OperandType == OperandType.ShortInlineBrTarget ? il.ReadSByte() : il.ReadInt32();
                        if (!combined || delta <= 0) return false;
                        if (op.FlowControl == FlowControl.Cond_Branch) decisions++;
                        // Debug branches over an unconditional continue; Release branches directly to MoveNext.
                        skip = Math.Max(skip, il.BaseStream.Position + delta);
                        continue;
                    }
                }
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineI: case OperandType.ShortInlineVar:
                    case OperandType.ShortInlineBrTarget: il.ReadByte(); break;
                    case OperandType.InlineVar: il.ReadInt16(); break;
                    case OperandType.InlineI8: case OperandType.InlineR: il.ReadInt64(); break;
                    case OperandType.InlineSwitch: il.ReadBytes(checked(4 * il.ReadInt32())); break;
                    case OperandType.InlineMethod:
                        MethodBase called = clean.Module.ResolveMethod(il.ReadInt32());
                        if (op == OpCodes.Call && called.Equals(alive)) guarded = true;
                        if (guarded && called.DeclaringType == typeof(bool?))
                        {
                            if (called.Name == "GetValueOrDefault") value = true;
                            if (called.Name == "get_HasValue") hasValue = true;
                        }
                        if (called.Equals(delete))
                            return guarded && combined && decisions == 1 && skip >= il.BaseStream.Position;
                        break;
                    default: il.ReadInt32(); break;
                }
            }
        }
        return false;
    }

    // Replay only these two methods from the loaded assembly. The original, unmodified
    // reflection/file tests below still run. No tracing or patching in other processes.
    private static MethodInfo aliveMethod, openMethod;
    private static string writerPath;
    private static int parsedPid, liveParses, liveFirst, liveSecond, liveOpens;
    private static bool samePid = true, secondResult;

    private static bool ParseCandidate(string text, NumberStyles style, IFormatProvider format, out int pid)
    {
        bool ok = int.TryParse(text, style, format, out pid);
        parsedPid = ok ? pid : -1;
        if (ok && pid == live && text == live.ToString(CultureInfo.InvariantCulture)) liveParses++;
        return ok;
    }

    private static bool? First(int pid, string time)
    {
        samePid &= parsedPid == pid;
        if (pid == live) liveFirst++;
        return (bool?)aliveMethod.Invoke(null, new object[] { pid, time });
    }

    private static bool? Second(int pid, string time)
    {
        bool? result = (bool?)aliveMethod.Invoke(null, new object[] { pid, time });
        if (pid == live) { liveSecond++; secondResult = result == true; }
        return result;
    }

    private static SafeFileHandle Open(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template)
    {
        var handle = (SafeFileHandle)openMethod.Invoke(null,
            new object[] { path, access, share, security, creation, flags, template });
        if (string.Equals(path, writerPath, StringComparison.OrdinalIgnoreCase) && !handle.IsInvalid) liveOpens++;
        return handle;
    }

    private static string Hash(byte[] bytes)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
    }

    // Metadata tokens have method-local scope in DynamicILInfo. Relocate only those
    // four-byte operands, preserving every instruction, branch target, local and EH range.
    private static DynamicMethod Observe(MethodInfo method, MethodInfo delete, DynamicMethod observedDelete,
        out bool candidateFlow)
    {
        var body = method.GetMethodBody();
        byte[] original = body.GetILAsByteArray(), bytes = (byte[])original.Clone();
        var args = Array.ConvertAll(method.GetParameters(), p => p.ParameterType);
        var clone = new DynamicMethod("Observe" + method.Name, method.ReturnType, args, service, true);
        clone.InitLocals = body.InitLocals;
        var info = clone.GetDynamicILInfo();
        var locals = SignatureHelper.GetLocalVarSigHelper();
        foreach (var v in body.LocalVariables) locals.AddArgument(v.LocalType, v.IsPinned);
        info.SetLocalSignature(locals.GetSignature());
        var codes = new Dictionary<short, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public))
        {
            var op = (OpCode)f.GetValue(null);
            codes[op.Value] = op;
        }
        var relocations = new Dictionary<int, int>();
        int candidate = -1, firstArg = -1, address = -1, load = -1, priorLoad = -1;
        int parses = 0, guards = 0, opens = 0, deletes = 0;
        bool empty = false, overwritten = false;
        using (var il = new BinaryReader(new MemoryStream(original)))
        {
            while (il.BaseStream.Position < original.Length)
            {
                short code = il.ReadByte();
                if (code == 0xfe) code = unchecked((short)(0xfe00 | il.ReadByte()));
                var op = codes[code];
                int pos = (int)il.BaseStream.Position, operand = -1, token = 0;
                bool isEmpty = false;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineI: case OperandType.ShortInlineVar:
                    case OperandType.ShortInlineBrTarget: operand = il.ReadByte(); break;
                    case OperandType.InlineVar: operand = il.ReadUInt16(); break;
                    case OperandType.InlineI8: case OperandType.InlineR: il.ReadInt64(); break;
                    case OperandType.InlineSwitch: il.ReadBytes(checked(4 * il.ReadInt32())); break;
                    case OperandType.InlineString:
                        string text = method.Module.ResolveString(il.ReadInt32());
                        token = info.GetTokenFor(text); isEmpty = text.Length == 0; break;
                    case OperandType.InlineField:
                        var field = method.Module.ResolveField(il.ReadInt32());
                        token = info.GetTokenFor(field.FieldHandle, field.DeclaringType.TypeHandle);
                        isEmpty = op == OpCodes.Ldsfld && field.Equals(typeof(string).GetField("Empty")); break;
                    case OperandType.InlineType:
                        token = info.GetTokenFor(method.Module.ResolveType(il.ReadInt32()).TypeHandle); break;
                    case OperandType.InlineMethod:
                        MethodBase called = method.Module.ResolveMethod(il.ReadInt32());
                        string hook = null;
                        if (called.DeclaringType == typeof(int) && called.Name == "TryParse" && called.GetParameters().Length == 4)
                        { parses++; candidate = address; hook = "ParseCandidate"; }
                        if (called.Equals(aliveMethod))
                        {
                            if (guards++ == 0 && empty && op == OpCodes.Call) firstArg = priorLoad;
                            hook = method.Equals(delete) ? "Second" : "First";
                        }
                        if (called.Equals(openMethod)) { opens++; hook = "Open"; }
                        if (hook != null) called = typeof(TaskStateTmpProbe).GetMethod(hook, Private);
                        if (called.Equals(delete)) { deletes++; token = info.GetTokenFor(observedDelete); }
                        else token = info.GetTokenFor(called.MethodHandle, called.DeclaringType.TypeHandle);
                        break;
                    case OperandType.InlineI: case OperandType.ShortInlineR:
                    case OperandType.InlineBrTarget: il.ReadInt32(); break;
                    default: throw new NotSupportedException(op.Name);
                }
                if (token != 0)
                {
                    relocations.Add(pos, BitConverter.ToInt32(original, pos));
                    BitConverter.GetBytes(token).CopyTo(bytes, pos);
                }
                int store = op == OpCodes.Stloc || op == OpCodes.Stloc_S ? operand :
                    op == OpCodes.Stloc_0 ? 0 : op == OpCodes.Stloc_1 ? 1 : op == OpCodes.Stloc_2 ? 2 : op == OpCodes.Stloc_3 ? 3 : -1;
                if (candidate >= 0 && guards == 0 && candidate == store) overwritten = true;
                address = op == OpCodes.Ldloca || op == OpCodes.Ldloca_S ? operand : -1;
                priorLoad = load;
                load = op == OpCodes.Ldloc || op == OpCodes.Ldloc_S ? operand :
                    op == OpCodes.Ldloc_0 ? 0 : op == OpCodes.Ldloc_1 ? 1 : op == OpCodes.Ldloc_2 ? 2 : op == OpCodes.Ldloc_3 ? 3 : -1;
                empty = isEmpty;
            }
        }
        candidateFlow = parses == 1 && candidate >= 0 && candidate == firstArg && !overwritten && guards == 1;
        Require(method.Equals(delete) ? opens == 1 && guards > 0 : parses == 1 && guards > 0 && deletes > 0,
            "Observation points missing");
        var clauses = body.ExceptionHandlingClauses;
        using (var stream = new MemoryStream())
        using (var w = new BinaryWriter(stream))
        {
            w.Write(0x41 | ((4 + 24 * clauses.Count) << 8)); // fat EH table
            foreach (var c in clauses)
            {
                w.Write((int)c.Flags); w.Write(c.TryOffset); w.Write(c.TryLength);
                w.Write(c.HandlerOffset); w.Write(c.HandlerLength);
                w.Write(c.Flags == ExceptionHandlingClauseOptions.Clause ? info.GetTokenFor(c.CatchType.TypeHandle) :
                    c.Flags == ExceptionHandlingClauseOptions.Filter ? c.FilterOffset : 0);
            }
            if (clauses.Count > 0) info.SetExceptions(stream.ToArray());
        }
        byte[] normalized = (byte[])bytes.Clone();
        foreach (var r in relocations) BitConverter.GetBytes(r.Value).CopyTo(normalized, r.Key);
        for (int i = 0; i < original.Length; ++i) Require(normalized[i] == original[i], "IL differs outside tokens");
        Console.WriteLine("IL|{0}|source={1}|normalized={2}|relocated={3}|tokens={4}|eh={5}|out_slot={6}|arg_slot={7}",
            method.Name, Hash(original), Hash(normalized), Hash(bytes), relocations.Count, clauses.Count, candidate, firstArg);
        info.SetCode(bytes, body.MaxStackSize);
        return clone;
    }

    private static void Recovery(bool withState)
    {
        MethodInfo clean = service.GetMethod("CleanupStaleTempFiles", Private);
        Check("cleanup_exists", clean != null);
        if (clean == null) return;
        // Inspect the first executable instruction; do not run the full crash-recovery path.
        MethodInfo entry = service.GetMethod("RecoverUnderLock", Private);
        byte[] il = entry.GetMethodBody().GetILAsByteArray();
        int pos = 0;
        while (pos < il.Length && il[pos] == 0) pos++;
        Check("cleanup_before_early_returns", pos + 5 <= il.Length && il[pos] == 0x28 &&
              entry.Module.ResolveMethod(BitConverter.ToInt32(il, pos + 1)).Equals(clean));
        MethodInfo alive = service.GetMethod("IsSameProcessAlive", Private);
        Require(object.Equals(alive.Invoke(null, new object[] { live, "" }), true) &&
                object.Equals(alive.Invoke(null, new object[] { dead, "" }), false), "Invalid PID controls");
        if (withState) Require(Write("active") && Write("done"), "Cannot seed two generations");
        string prefix = target + ".tmp.", old = prefix + dead, busy = prefix + "2147483647";
        string directory = prefix + "2147483646", nested = Path.Combine(data, "nested");
        string outside = Path.Combine(root, Path.GetFileName(old));
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(nested);
        var keep = new Dictionary<string, string>();
        foreach (string path in new[] { own, prefix + live, prefix + "0", prefix + "0" + dead, prefix + "-1",
            prefix + "+1", prefix + "2147483648", prefix + "abc", prefix + dead + ".tmp", prefix + " 1",
            Path.Combine(nested, Path.GetFileName(old)), Path.Combine(data, "Auto7z.json.tmp." + dead), outside })
        {
            File.WriteAllText(path, "keep", Utf8);
            File.SetLastWriteTimeUtc(path, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            keep.Add(path, Stamp(path));
        }
        File.WriteAllText(old, "fresh but dead", Utf8);
        File.WriteAllText(busy, "busy", Utf8);
        MethodInfo delete = service.GetMethod("TryDeleteStateTemp", Private);
        bool firstGuard = GuardsBeforeDelete(clean, alive, delete);
        // Independently enter the second guard, as if the first saw a dead PID.
        string writer = prefix + live;
        delete.Invoke(null, new object[] { writer, data, null, live });
        bool secondGuard = Stamp(writer) == keep[writer];
        string mainStamp = Stamp(target), bakStamp = Stamp(backup), oldStamp = Stamp(old), busyStamp = Stamp(busy);
        Snapshot("before-cleanup");
        using ((IDisposable)gate.GetMethod("SuspendWrites").Invoke(null, null)) clean.Invoke(null, null);
        Check("closed_gate", Stamp(old) == oldStamp && Stamp(busy) == busyStamp);
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.Read)) clean.Invoke(null, null);
        Check("dead_pid_removed", Stamp(old) == "ABSENT");
        Check("busy_preserved", Stamp(busy) == busyStamp);
        clean.Invoke(null, null);
        clean.Invoke(null, null);
        Snapshot("after-cleanup");
        Check("retry_after_release", Stamp(busy) == "ABSENT");
        Check("directory_preserved", Directory.Exists(directory));
        // Measure separately after all original cleanup calls. Re-seed a known dead
        // file for each pass: an observer that never traverses the directory cannot pass.
        aliveMethod = alive; openMethod = service.GetMethod("CreateFileW", Private); writerPath = writer;
        bool unused, firstGuardDataflow;
        var observedDelete = Observe(delete, delete, null, out unused);
        var observedClean = Observe(clean, delete, observedDelete, out firstGuardDataflow);
        observedDelete.Invoke(null, new object[] { writer, data, null, live });
        int directSecondChecks = liveSecond, directOpens = liveOpens;
        bool directSecondResult = secondResult;
        bool traversed = true;
        for (int pass = 1; pass <= 3; pass++)
        {
            File.WriteAllText(old, "dead control", Utf8);
            observedClean.Invoke(null, null);
            traversed &= Stamp(old) == "ABSENT";
            Console.WriteLine("OBSERVED|pass={0}|live_parses={1}|live_first={2}|live_second={3}|live_opens={4}|dead_removed={5}",
                pass, liveParses, liveFirst, liveSecond, liveOpens, traversed);
        }
        firstGuardDataflow &= samePid && liveParses == 3 && liveFirst == 3;
        int liveRecoverySecondChecks = liveSecond - directSecondChecks, liveHandleOpenDelta = liveOpens - directOpens;
        Console.WriteLine("GUARDS|first_call={0}|live_veto={1}|candidate_pid_dataflow={2}|direct_second_checks={3}|direct_second_result={4}|live_recovery_second_checks={5}|live_handle_open_delta={6}",
            firstGuard, secondGuard, firstGuardDataflow, directSecondChecks, directSecondResult,
            liveRecoverySecondChecks, liveHandleOpenDelta);
        foreach (var item in keep)
            Check("keep_" + item.Key.Substring(root.Length + 1), Stamp(item.Key) == item.Value &&
                (item.Key != writer || (firstGuard && firstGuardDataflow && secondGuard &&
                    traversed && directOpens == 1 && directSecondChecks == 1 && directSecondResult &&
                    liveRecoverySecondChecks == 0 && liveHandleOpenDelta == 0)));
        Check(withState ? "done_bytes_mtimes" : "no_state_created",
            Stamp(target) == mainStamp && Stamp(backup) == bakStamp && (withState || (mainStamp == "ABSENT" && bakStamp == "ABSENT")));
        Check("cleanup_gate_released", (int)gate.GetField("_writerDepth", Private).GetValue(null) == 0);
    }

    public static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Utf8;
            Require(args.Length == 5, "Expected exe, root, mode, live PID, dead PID");
            string exe = args[0], mode = args[2];
            root = args[1]; live = int.Parse(args[3]); dead = int.Parse(args[4]);
            Plain(root);
            Require(exe == Path.GetFullPath(exe) && File.Exists(exe), "Invalid product path");
            string image = Assembly.GetExecutingAssembly().Location;
            foreach (string file in new[] { exe, image })
            {
                Plain(Path.GetDirectoryName(file));
                Require(!Directory.Exists(Path.Combine(Path.GetDirectoryName(file), ".config")), "Portable marker");
            }
            Require(Directory.GetFileSystemEntries(root).Length == 0 && Environment.GetEnvironmentVariable("AUTO7Z_DATA_ROOT") == root
                && Environment.GetEnvironmentVariable("AUTO7Z_NO_WATCHDOG") == "1", "Expected isolated environment");
            Assembly product = Assembly.LoadFrom(exe);
            Require(string.Equals(product.Location, exe, StringComparison.OrdinalIgnoreCase), "Unexpected product image");
            Console.WriteLine("LOADED|" + product.Location + "|" + Stamp(product.Location));
            Type paths = product.GetType("Auto7z_WPF.Services.AppPaths", true);
            data = Path.Combine(root, "Auto7z");
            Require(!(bool)paths.GetProperty("IsPortable").GetValue(null, null) &&
                data == (string)paths.GetProperty("DataDirectory").GetValue(null, null), "Unexpected product data root");
            service = product.GetType("Auto7z_WPF.Services.TaskStateService", true);
            gate = product.GetType("Auto7z_WPF.Services.MigrationGate", true);
            target = Path.Combine(data, "TaskState.json"); backup = target + ".bak";
            using (Process self = Process.GetCurrentProcess())
            {
                own = target + ".tmp." + self.Id;
                Console.WriteLine("PROCESS|{0}|{1:o}|{2}|live={3}|dead={4}", self.Id, self.StartTime.ToUniversalTime(), self.MainModule.FileName, live, dead);
            }
            Console.WriteLine("ISOLATED|portable=false|markers=absent|data=" + data + "|mode=" + mode);
            Directory.CreateDirectory(data);
            if (mode == "empty" || mode == "done") Recovery(mode == "done");
            else if (mode == "replace" || mode == "move" || mode == "occupied") Atomic(mode);
            else throw new ArgumentException("Unknown mode");
            Console.WriteLine("TOTAL=" + total + " FAIL=" + failed);
            return failed == 0 ? 0 : 1;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 2; }
    }
}
