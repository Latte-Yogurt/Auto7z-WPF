using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

// stream_parts.exe <Auto7z.exe> <empty directory>. Inspect the plan, not the UI or 7-Zip.
internal static class StreamParts
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static int failures;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "OK " : "!! ") + name);
        if (!ok) failures++;
    }

    private static string Paths(object plan, string group)
    {
        var items = (IEnumerable)plan.GetType().GetProperty(group, Instance).GetValue(plan);
        return string.Join("|", items.Cast<object>().Select(item => Path.GetFileName(
            item as string ?? (string)item.GetType().GetProperty("Path", Instance).GetValue(item))));
    }

    private static int Main(string[] args)
    {
        if (args.Length != 2) return 2;
        string root = Path.GetFullPath(args[1]);
        if (!Directory.Exists(root) || Directory.GetFileSystemEntries(root).Length != 0) return 2;
        var asm = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        var planType = asm.GetType("Auto7z_WPF.Services.ArchiveBatchPlan", true);
        var classify = planType.GetMethod("Classify", Static);
        var create = planType.GetMethod("Create", Static);
        var batchType = asm.GetType("Auto7z_WPF.Models.PendingFileBatch", true);
        Func<string, string, object> select = (name, mode) => classify.Invoke(null, new object[] {
            Path.Combine(root, name), Enum.Parse(classify.GetParameters()[1].ParameterType, mode) });
        Func<string[], object> prepare = names =>
        {
            var inputs = Array.CreateInstance(classify.ReturnType, names.Length);
            for (int i = 0; i < names.Length; i++) inputs.SetValue(select(names[i], "Auto"), i);
            return Activator.CreateInstance(batchType, new object[] { inputs });
        };
        Action<string, object, string, string, string> checkPlan = (label, batch, missing, archives, others) =>
        {
            var plan = create.Invoke(null, new object[] { batch, true, CancellationToken.None });
            Check(label, Paths(plan, "Missing") == missing && Paths(plan, "Archives") == archives
                && Paths(plan, "Others") == others);
        };

        Action<string> tail = name => File.WriteAllText(Path.Combine(root, name), "tail");
        foreach (string ext in new[] { "gz", "bz2", "xz", "zst" })
        {
            string stem = "one." + ext;
            tail(stem + ".002");
            checkPlan(stem, prepare(new[] { stem + ".002" }), stem + ".001", "", "");
        }
        var plain = new[] { "photo.002", "report.2024", "plain.gz", "short.gz.02", "bad.xz.00a" };
        foreach (string name in plain) tail(name);
        checkPlan("ordinary names", prepare(plain), "", "", string.Join("|", plain));
        tail("two.ZsT.1000");
        File.WriteAllBytes(Path.Combine(root, "one.gz.003"), new byte[] { 0x1f, 0x8b });
        var mixed = prepare(new[] { "one.gz.003", "photo.002", "one.gz.002", "two.ZsT.1000" });
        checkPlan("split before magic, deduplicate, keep ordinary input", mixed, "one.gz.001|two.ZsT.001", "", "photo.002");

        // A first volume arriving between selection and execution takes precedence over missing.
        File.WriteAllBytes(Path.Combine(root, "one.gz.001"), new byte[] { 0x1f, 0x8b });
        checkPlan("late first part", mixed, "two.ZsT.001", "one.gz.001", "photo.002");
        var zip = select("one.gz.002", "Zip");
        Check("explicit Zip keeps selected part", (string)zip.GetType().GetProperty("Path").GetValue(zip)
            == Path.Combine(root, "one.gz.002"));
        Console.WriteLine("TOTAL PROBLEMS: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
