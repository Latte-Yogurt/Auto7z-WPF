// C# 5, .NET Framework x64. No window, app entry point, real pipe, mutex or registry.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

internal static class QueueProbe
{
    private const int Limit = 8 * 1024 * 1024;
    private static int checks;

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        checks++;
    }

    private static T Bind<T>(Type owner, string name, object instance) where T : class
    {
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (instance == null ? BindingFlags.Static : BindingFlags.Instance);
        MethodInfo method = owner.GetMethod(name, flags);
        if (method == null) throw new MissingMethodException(owner.FullName, name);
        object bound = instance == null ? Delegate.CreateDelegate(typeof(T), method)
            : Delegate.CreateDelegate(typeof(T), instance, method);
        return (T)bound;
    }

    private static void CheckQueue(Assembly app)
    {
        Type type = app.GetType("Auto7z_WPF.Services.RequestQueue", true);
        object queue = Activator.CreateInstance(type, true);
        var enqueue = Bind<Func<string[], string, bool>>(type, "Enqueue", queue);
        var drain = Bind<Action<Func<bool>, Action<string[], string>>>(type, "Drain", queue);
        var seen = new List<string>();
        bool busy = true;
        bool moving = false;
        Func<bool> blocked = () => busy || moving;
        Action<string[], string> start = null;
        start = delegate(string[] files, string mode)
        {
            seen.Add((mode ?? "ui") + ":" + string.Join("|", files));
            if (files[0] == "skip") return; // No task, hence no TaskCompleted.
            if (files[0] == "A1")
            {
                int prior = seen.Count;
                enqueue(new[] { "tail" }, "-a");
                drain(blocked, start); // Simulate a nested message pump before the busy flag is set.
                Check(seen.Count == prior, "nested consumption while starting a batch");
            }
            busy = true;
        };

        Check(!enqueue(null, null) && !enqueue(new string[0], "-z"), "empty batch accepted");
        string[] first = { "A1", "A2" };
        Check(enqueue(first, "-z"), "first submit failed");
        first[0] = "changed";
        enqueue(new[] { "B" }, "-z");
        enqueue(new[] { "skip" }, "-uz");
        enqueue(new[] { "C1", "C2" }, "-uz");
        enqueue(new[] { "D" }, null);
        drain(blocked, start);
        Check(seen.Count == 0, "started while busy");
        busy = false;
        moving = true;
        drain(blocked, start);
        Check(seen.Count == 0, "started during directory move");
        moving = false;
        drain(blocked, start);
        Check(busy && seen.Count == 1 && seen[0] == "-z:A1|A2", "snapshot or selection boundary lost");
        drain(blocked, start);
        Check(seen.Count == 1, "parallel starts before completion");
        busy = false;
        drain(blocked, start);
        Check(busy && seen.Count == 2 && seen[1] == "-z:B", "same-mode requests merged");
        busy = false;
        drain(blocked, start);
        Check(busy && seen.Count == 4 && seen[2] == "-uz:skip" && seen[3] == "-uz:C1|C2",
            "no-work batch stalled the next request, or mode was lost");
        busy = false;
        drain(blocked, start);
        Check(busy && seen.Count == 5 && seen[4] == "ui:D", "mode leaked into drag and drop");
        busy = false;
        drain(blocked, start);
        Check(busy && seen.Count == 6 && seen[5] == "-a:tail", "submission during drain lost or reordered");
        busy = false;
        drain(blocked, start);
        Check(seen.Count == 6, "duplicate submission");

        enqueue(new[] { "error" }, null);
        enqueue(new[] { "next" }, "-a");
        bool threw = false;
        try { drain(blocked, delegate(string[] files, string mode) { throw new ApplicationException(); }); }
        catch (ApplicationException) { threw = true; }
        drain(blocked, start);
        Check(threw && seen.Count == 7 && seen[6] == "-a:next", "consumer stuck after callback exception");

        // Parallel producers only; the production consumer, like the Dispatcher, is single-threaded.
        Parallel.For(0, 128, delegate(int id)
        {
            string tag = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            enqueue(new[] { tag, tag + "b" }, id % 2 == 0 ? "-z" : "-uz");
        });
        var ids = new HashSet<int>();
        busy = false;
        drain(blocked, delegate(string[] files, string mode)
        {
            int id = int.Parse(files[0], System.Globalization.CultureInfo.InvariantCulture);
            if (files.Length != 2 || files[1] != files[0] + "b" || id < 0 || id >= 128 ||
                mode != (id % 2 == 0 ? "-z" : "-uz") || !ids.Add(id))
                throw new InvalidOperationException("concurrent submit split or duplicated a request");
        });
        Check(ids.Count == 128, "concurrent submission lost");
    }

    private sealed class AckSink : MemoryStream
    {
        public int Flushes;
        public override void Flush() { Flushes++; base.Flush(); }
    }

    private static void CheckProtocol(Assembly app)
    {
        Type type = app.GetType("Auto7z_WPF.Services.SingleInstanceService", true);
        var build = Bind<Func<string[], string, byte[]>>(type, "BuildPayload", null);
        var valid = Bind<Func<long, bool>>(type, "IsValidPayloadLength", null);
        var write = Bind<Action<Stream, string, Action>>(type, "WriteAckCore", null);
        Check(!valid(-1) && !valid(0) && valid(1), "minimum receive size");
        Check(valid(Limit - 1) && valid(Limit) && !valid(Limit + 1) && !valid(long.MaxValue),
            "8 MiB receive cap changed");
        Check(build(null, "-z") == null && build(new string[0], null) == null, "empty input payload");
        string[] names = { "   spaced.txt", "C:\\file \u4E2D\u6587\uD83D\uDDC3.7z" };
        string joined = string.Join("\n", names);
        Check(Encoding.UTF8.GetString(build(names, null)) == joined, "mode-free wire format");
        const string prefix = "AUTO7Z_MODE=-uz\n";
        Check(Encoding.UTF8.GetString(build(names, "-uz")) == prefix + joined, "mode header or UTF-8 content");

        // The final three-byte character makes a character-count check fail this boundary.
        const string second = "\u754C";
        int overhead = Encoding.UTF8.GetByteCount(prefix + "\n" + second);
        for (int delta = -1; delta <= 1; delta++)
        {
            int total = Limit + delta;
            byte[] data = build(new[] { new string('x', total - overhead), second }, "-uz");
            Check(delta > 0 ? data == null : data != null && data.Length == total,
                "UTF-8 payload boundary: " + total);
        }

        int drains = 0;
        using (var rejected = new AckSink())
        {
            write(rejected, "AUTO7Z_ACK_FAIL", delegate { drains++; });
            Check(drains == 0 && rejected.Flushes == 0 &&
                Encoding.UTF8.GetString(rejected.ToArray()) == "AUTO7Z_ACK_FAIL", "negative ACK waited on writer");
        }
        using (var accepted = new AckSink())
        {
            write(accepted, "AUTO7Z_ACK_OK", delegate { drains++; });
            Check(drains == 1 && accepted.Flushes == 1 &&
                Encoding.UTF8.GetString(accepted.ToArray()) == "AUTO7Z_ACK_OK", "successful ACK not drained");
        }
    }

    public static int Main(string[] args)
    {
        if (args.Length != 2 || !Path.IsPathRooted(args[0]) || !File.Exists(args[0]) ||
            string.IsNullOrWhiteSpace(args[1]))
        {
            Console.Error.WriteLine("usage: queue_probe.exe <absolute Auto7z.exe> <isolated work dir>");
            return 2;
        }
        try
        {
            Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", Path.GetFullPath(args[1]));
            Assembly app = Assembly.LoadFrom(args[0]);
            CheckQueue(app);
            CheckProtocol(app);
            Console.WriteLine("PASS queue and in-memory handoff checks=" + checks);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL queue probe: " + ex);
            return 1;
        }
    }
}
