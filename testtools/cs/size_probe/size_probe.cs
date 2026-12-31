// C# 5, .NET Framework. Usage: size_probe.exe <absolute Auto7z.exe> <fresh absolute directory> [--bench]
// No product entry point, UI, registry, child process, or cleanup. All fixtures stay in the supplied directory.
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

internal static class SizeProbe
{
    private static int checks;
    private static Type itemType;
    private static Type batchType;
    private static MethodInfo lazy;
    private static MethodInfo measure;
    private static MethodInfo exact;
    private static MethodInfo list;
    private static MethodInfo capped;
    private static FieldInfo bytes;
    private static FieldInfo skipped;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CreateSymbolicLinkW(string link, string target, uint flags);

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
        checks++;
        Console.WriteLine("PASS " + name);
    }

    private static long Bytes(object result) { return (long)bytes.GetValue(result); }
    private static int Skips(object result) { return (int)skipped.GetValue(result); }

    private static T Sample<T>(long length, int misses)
    {
        object sample = Activator.CreateInstance(typeof(T));
        bytes.SetValue(sample, length);
        skipped.SetValue(sample, misses);
        return (T)sample;
    }

    private static object Lazy(string path, bool directory)
    {
        return lazy.Invoke(null, new object[] { path, directory });
    }

    private static object Known(string path, long length)
    {
        return Activator.CreateInstance(itemType, new object[] { path, length, false });
    }

    private static object Batch(params object[] items)
    {
        Array typed = Array.CreateInstance(itemType, items.Length);
        for (int i = 0; i < items.Length; ++i) typed.SetValue(items[i], i);
        return Activator.CreateInstance(batchType, new object[] { typed });
    }

    private static long Measure<T>(object batch, long limit, Func<string, long, CancellationToken, T> reader,
        CancellationToken token, out int misses)
    {
        object[] args = { limit, reader, token, 0 };
        long result = (long)measure.Invoke(batch, args);
        misses = (int)args[3];
        return result;
    }

    private static bool Cancelled(Action action)
    {
        try { action(); }
        catch (OperationCanceledException) { return true; }
        catch (TargetInvocationException ex)
        {
            if (ex.InnerException is OperationCanceledException) return true;
            throw;
        }
        return false;
    }

    private static void TestBatch<T>(string a, string b, string absent,
        Func<string, long, CancellationToken, T> read)
    {
        CancellationToken none = CancellationToken.None;
        int misses;
        object first = Lazy(a, false);
        object batch = Batch(first, Lazy(b, false), Lazy(absent, false));
        Check(Measure(batch, 3, read, none, out misses) == 4 && misses == 0,
            "strict boundary: 3+5 > 3; unreadable suffix never opened");
        Check(!(bool)itemType.GetProperty("SizeKnown").GetValue(first, null), "estimate does not poison exact cache");
        Check(Measure(batch, 8, read, none, out misses) == 8 && misses == 1,
            "equality keeps scanning and accounts for missing path");
        Check(Measure(Batch(Lazy(absent, false), Lazy(b, false)), 1, read, none, out misses) == 2 && misses == 1,
            "failure observed before cutoff is retained");

        int calls = 0;
        Func<string, long, CancellationToken, T> fake = delegate(string path, long remaining, CancellationToken token)
        {
            ++calls;
            if (path != b || remaining != 7) throw new Exception("Unexpected path or remaining budget");
            return Sample<T>(4, 2);
        };
        object repeated = Batch(Known(a, 3), Lazy(b, false), Lazy(b, false), Lazy(absent, false));
        Check(Measure(repeated, 10, fake, none, out misses) == 11 && calls == 1 && misses == 2,
            "known size, remaining budget, repeated input, one miss per incomplete item");

        object huge = Batch(Known(a, long.MaxValue - 2), Known(b, 12));
        Check((long)batchType.GetProperty("TotalSizeInBytes").GetValue(huge, null) == long.MaxValue,
            "exact sum saturates instead of overflowing");
        Check(Measure(huge, long.MaxValue, fake, none, out misses) == long.MaxValue && misses == 0,
            "overflow-safe cutoff at Int64.MaxValue");
        Check(Measure(huge, long.MaxValue - 2, fake, none, out misses) == long.MaxValue - 1,
            "strict cutoff near Int64.MaxValue");

        using (var source = new CancellationTokenSource())
        {
            Func<string, long, CancellationToken, T> cancelDuring = delegate(string path, long remaining, CancellationToken token)
            {
                if (token != source.Token) throw new Exception("Token not forwarded");
                source.Cancel();
                return Sample<T>(10, 0);
            };
            Check(Cancelled(delegate { int n; Measure(batch, 1, cancelDuring, source.Token, out n); }),
                "cancellation from a probe wins over early success");
            Check(Cancelled(delegate { int n; Measure(huge, 1, fake, source.Token, out n); }),
                "pre-cancelled batch with known sizes");
        }
    }

    private static void TestDirectory<T>(string root, bool benchmark)
    {
        var read = (Func<string, long, CancellationToken, T>)Delegate.CreateDelegate(
            typeof(Func<string, long, CancellationToken, T>), capped);
        var readExact = (Func<string, long>)Delegate.CreateDelegate(typeof(Func<string, long>), exact);
        CancellationToken none = CancellationToken.None;
        string tree = Path.Combine(root, "tree");
        string sub = Path.Combine(tree, "nested");
        string empty = Path.Combine(tree, "empty");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(empty);
        string a = Path.Combine(tree, "first.bin");
        string b = Path.Combine(sub, "next.bin");
        string absent = Path.Combine(root, "missing");
        File.WriteAllBytes(a, new byte[3]);
        File.WriteAllBytes(b, new byte[5]);
        File.WriteAllBytes(Path.Combine(sub, "empty.bin"), new byte[0]);

        Check(readExact(tree) == 8 && readExact(empty) == 0 && readExact(absent) == -1, "exact API: tree, empty, absent");
        Check(Bytes(read(a, 0, none)) == 1 && Bytes(read(a, 3, none)) == 3 && Bytes(read(a, 4, none)) == 3,
            "file: zero, equal, larger budgets");
        Check(Bytes(read(absent, 4, none)) == -1 && Bytes(read(empty, 0, none)) == 0, "missing is not empty");
        for (long limit = 0; limit <= 10; ++limit)
        {
            T sample = read(tree, limit, none);
            if (Bytes(sample) != Math.Min(8L, limit + 1) || Skips(sample) != 0)
                throw new Exception("Unexpected result for directory limit " + limit);
        }
        Check(true, "tree: empty file, nested files, all limits 0..10, strict greater-than");
        Check(Cancelled(delegate { read(tree, 1, new CancellationToken(true)); }), "pre-cancelled native scan propagates");

        TestBatch(a, b, absent, read);
        string target = Path.Combine(root, "link-target");
        Directory.CreateDirectory(target);
        string targetFile = Path.Combine(target, "not-in-tree.bin");
        File.WriteAllBytes(targetFile, new byte[37]);
        string dirLink = Path.Combine(tree, "dir-link");
        string fileLink = Path.Combine(tree, "file-link");
        if (CreateSymbolicLinkW(dirLink, target, 3))
            Check(readExact(tree) == 8 && Bytes(read(dirLink, 10, none)) == 0, "child and root directory links skipped");
        else Console.WriteLine("SKIP directory link: Win32 " + Marshal.GetLastWin32Error());
        if (CreateSymbolicLinkW(fileLink, targetFile, 2))
            Check(readExact(tree) == 8 && Bytes(read(fileLink, 10, none)) == 0, "child and root file links skipped");
        else Console.WriteLine("SKIP file link: Win32 " + Marshal.GetLastWin32Error());

        object[] listing = { tree, null, null, null };
        list.Invoke(null, listing);
        IList names = (IList)listing[1];
        IList lengths = (IList)listing[2];
        Check(names.Count == 3 && lengths.Count == 3 && names.Contains(a) && names.Contains(b)
            && (long)lengths[names.IndexOf(a)] == 3 && (long)lengths[names.IndexOf(b)] == 5
            && ((IList)listing[3]).Count == 0, "full listing paths, aligned sizes, no unexpected skips");
        listing[0] = absent;
        list.Invoke(null, listing);
        Check(((IList)listing[1]).Count == 0 && ((IList)listing[3]).Contains(absent), "missing listing root recorded");
        if (!benchmark) return;

        // No timing assertions: report comparable measurements after warmup, with file creation excluded.
        string bench = Path.Combine(root, "bench");
        string children = Path.Combine(bench, "many");
        Directory.CreateDirectory(children);
        File.WriteAllBytes(Path.Combine(bench, "enough.bin"), new byte[2048]);
        var one = new byte[1];
        for (int i = 0; i < 2048; ++i) File.WriteAllBytes(Path.Combine(children, i + ".bin"), one);
        Check(readExact(bench) == 4096 && Bytes(read(bench, 1024, none)) == 1025, "benchmark warmup");
        const int rounds = 20;
        long total = 0;
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < rounds; ++i) total += readExact(bench);
        sw.Stop();
        double fullMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        for (int i = 0; i < rounds; ++i) total += Bytes(read(bench, 1024, none));
        sw.Stop();
        Check(total == rounds * (4096L + 1025L), "benchmark results");
        Console.WriteLine("BENCH rounds={0} files=2049 full_ms={1:F3} capped_ms={2:F3}", rounds, fullMs, sw.Elapsed.TotalMilliseconds);
    }

    private static int Main(string[] args)
    {
        try
        {
            if ((args.Length != 2 && args.Length != 3) || (args.Length == 3 && args[2] != "--bench")
                || !Path.IsPathRooted(args[0]) || !Path.IsPathRooted(args[1]))
                throw new ArgumentException("Usage: size_probe.exe <absolute Auto7z.exe> <new empty absolute folder> [--bench]");
            string root = Path.GetFullPath(args[1]);
            if (root.TrimEnd('\\', '/').Length <= Path.GetPathRoot(root).TrimEnd('\\', '/').Length)
                throw new ArgumentException("Refusing a filesystem root");
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 || Directory.GetFileSystemEntries(root).Length != 0)
                throw new ArgumentException("The supplied folder must be empty and not a reparse point");
            Assembly app = Assembly.LoadFrom(args[0]);
            Type fs = app.GetType("Auto7z_WPF.Services.FileSystemHelper", true);
            itemType = app.GetType("Auto7z_WPF.Models.PendingFile", true);
            batchType = app.GetType("Auto7z_WPF.Models.PendingFileBatch", true);
            Type sample = app.GetType("Auto7z_WPF.Models.SizeProbeResult", true);
            bytes = sample.GetField("Bytes");
            skipped = sample.GetField("SkippedDirectories");
            exact = fs.GetMethod("GetSizeInBytes");
            capped = fs.GetMethod("GetSizeForVolume", BindingFlags.Static | BindingFlags.NonPublic);
            list = fs.GetMethod("EnumerateFilesWithSizesDetailed");
            measure = batchType.GetMethod("MeasureForVolume", BindingFlags.Instance | BindingFlags.NonPublic);
            lazy = itemType.GetMethod("CreateLazy");
            object[] detailedArgs = { root, 0 };
            Check((long)fs.GetMethod("GetSizeInBytesDetailed").Invoke(null, detailedArgs) == 0 && (int)detailedArgs[1] == 0,
                "legacy GetMethod(name) and out skipped count");
            typeof(SizeProbe).GetMethod("TestDirectory", BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(sample).Invoke(null, new object[] { root, args.Length == 3 });
            Console.WriteLine("PASS checks=" + checks);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
