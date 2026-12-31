using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Threading;

// 用法：batchcontract.exe <Auto7z.exe> <独占空目录>。不启动主窗口、不接入单实例。
// 用真实压缩包和 Dispatcher 驱动 GUI 任务入口，同时检查同步入口的退出状态。
internal static class BatchContract
{
    private static int failures;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "OK " : "FAIL ") + name);
        if (!ok) failures++;
    }

    private static void ThrowFromTask<T>(Action<T> report)
    {
        throw new IOException("synthetic task error");
    }

    private static void Ignore<T>(T info) { }

    private static void CheckHeaders(Assembly asm, string root)
    {
        var detect = asm.GetType("Auto7z_WPF.Services.ArchiveFormatMap", true).GetMethod("DetectByMagic");
        string file = Path.Combine(root, "header.bin");
        Action<string, byte[], string> test = (label, bytes, expected) =>
        {
            File.WriteAllBytes(file, bytes);
            Check(label, (string)detect.Invoke(null, new object[] { file }) == expected);
        };
        test("普通文本 MSWINDOWS", System.Text.Encoding.ASCII.GetBytes("MSWINDOWS version 1"), null);
        test("WIM", new byte[] { 77, 83, 87, 73, 77, 0, 0, 0 }, "wim");
        test("ZIP 错配", new byte[] { 80, 75, 3, 6 }, null);
        foreach (byte b in new byte[] { 3, 5, 7 }) test("ZIP " + b, new byte[] { 80, 75, b, (byte)(b + 1) }, "zip");
        test("RAR 非法版本", new byte[] { 82, 97, 114, 33, 26, 7, 2 }, null);
        test("RAR4", new byte[] { 82, 97, 114, 33, 26, 7, 0 }, "rar");
        test("RAR5", new byte[] { 82, 97, 114, 33, 26, 7, 1, 0 }, "rar");
        foreach (string text in new[] { "BZh", "BZhello", "BZh0", "BZh:" })
            test("非 BZip2 " + text, System.Text.Encoding.ASCII.GetBytes(text), null);
        foreach (string text in new[] { "BZh1", "BZh9" })
            test("BZip2 " + text, System.Text.Encoding.ASCII.GetBytes(text), "bz2");
        test("XZ 不完整", new byte[] { 253, 55, 122, 88, 90 }, null);
        test("XZ", new byte[] { 253, 55, 122, 88, 90, 0 }, "xz");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2) return 2;
        string root = Path.GetFullPath(args[1]);
        if (!Directory.Exists(root) || Directory.GetFileSystemEntries(root).Length != 0) return 2;
        Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", Path.Combine(root, "data"));
        Environment.SetEnvironmentVariable("AUTO7Z_NO_WATCHDOG", "1");
        var asm = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        var engine = asm.GetType("Auto7z_WPF.Services.SevenZipService", true);
        var service = Activator.CreateInstance(engine);
        var exe = engine.GetMethod("ExecuteCommand");
        var integrity = engine.GetMethod("CheckArchiveIntegrity");
        var vmType = asm.GetType("Auto7z_WPF.Auto7zViewModel", true);
        var vm = Activator.CreateInstance(vmType);
        var failed = vmType.GetProperty("LastTaskFailed");
        var runMode = vmType.GetProperty("CurrentRunMode");
        runMode.SetValue(vm, Enum.Parse(runMode.PropertyType, "Console"));
        var mode = vmType.GetProperty("CurrentOperationMode");
        mode.SetValue(vm, Enum.Parse(mode.PropertyType, "UnZip"));
        var inputs = vmType.GetMethod("SetPendingFiles");
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

        string src = Path.Combine(root, "sample.txt");
        string first = Path.Combine(root, "first.7z");
        string second = Path.Combine(root, "second.7z");
        string encrypted = Path.Combine(root, "protected.7z");
        string body = "sample roundtrip payload";
        File.WriteAllText(src, body);
        if (!(bool)engine.GetMethod("EnsureComponents").Invoke(service, new object[] { null })) return 2;
        Func<string, CancellationToken, object> run = (cmd, token) =>
            exe.Invoke(service, new object[] { cmd, null, token, null });
        Func<object, string> outcome = result => result.GetType().GetProperty("Outcome").GetValue(result).ToString();
        Func<string, string> verify = path => integrity.Invoke(null, new object[] { path }).ToString();
        string command = "a -t7z -y \"{0}\" \"" + src + "\"";
        string cancelled = Path.Combine(root, "cancelled.7z");
        object skipped = run(string.Format(command, cancelled), new CancellationToken(true));
        Check("预取消不启动写入", outcome(skipped) == "Cancelled" && !File.Exists(cancelled));
        if (outcome(run(string.Format(command, first), CancellationToken.None)) != "Success") return 2;
        File.Copy(first, second);
        if (outcome(run(string.Format(command, encrypted) + " -pFixture123 -mhe=on", CancellationToken.None)) != "Success") return 2;
        Check("正确密码可验证合成加密包", outcome(run("t -pFixture123 \"" + encrypted + "\"", CancellationToken.None)) == "Success");
        Check("无密码的恢复不能把完整加密包判成残片", verify(encrypted) == "Unknown");
        Check("普通归档完整", verify(first) == "Intact");
        string broken = Path.Combine(root, "broken.7z");
        File.WriteAllBytes(broken, new byte[4096]);
        Check("确实损坏的归档仍可识别", verify(broken) == "Incomplete");
        inputs.Invoke(vm, new object[] { new[] { first, second } });
        vmType.GetMethod("BeginExtractTask").Invoke(vm, null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while ((bool)vmType.GetProperty("IsBusy").GetValue(vm) && clock.ElapsedMilliseconds < 30000)
        {
            dispatcher.Invoke(new Action(() => { }), DispatcherPriority.Background);
            Thread.Sleep(5);
        }
        if ((bool)vmType.GetProperty("IsBusy").GetValue(vm)) return 2;
        int count = 0;
        foreach (var dir in Directory.GetDirectories(root))
        {
            string dest = Path.Combine(dir, "sample.txt");
            if (File.Exists(dest) && File.ReadAllText(dest) == body) count++;
        }
        Check("后台解压两个输入均有独立正确产物", count == 2 && !(bool)failed.GetValue(vm));

        // 不依赖文件锁或 7-Zip 版本，直接注入外层解压「完成但有警告」的结果。
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var finish = vmType.GetMethod("FinishExtract", flags);
        var progressType = asm.GetType("Auto7z_WPF.Models.ProgressInfo", true);
        var progress = typeof(Action<>).MakeGenericType(progressType);
        var ignore = typeof(BatchContract).GetMethod("Ignore", BindingFlags.NonPublic | BindingFlags.Static);
        var callback = Delegate.CreateDelegate(progress, ignore.MakeGenericMethod(progressType));
        finish.Invoke(vm, new object[] { callback, root, null, true }); // 普通归档无内层 tar。
        Check("解压警告同时反映到颜色与退出状态", (bool)failed.GetValue(vm) && (bool)vmType.GetProperty("IsResultWarning").GetValue(vm));
        var taskType = typeof(Action<>).MakeGenericType(progress);
        var throwing = typeof(BatchContract).GetMethod("ThrowFromTask", BindingFlags.NonPublic | BindingFlags.Static);
        var fail = Delegate.CreateDelegate(taskType, throwing.MakeGenericMethod(progressType));
        vmType.GetMethod("RunTaskAndWait", new[] { taskType }).Invoke(vm, new object[] { fail });
        Check("同步任务异常不能返回成功", (bool)failed.GetValue(vm) && (bool)vmType.GetProperty("IsResultFailed").GetValue(vm));
        inputs.Invoke(vm, new object[] { new[] { second } });
        vmType.GetMethod("RunExtractAndWait", Type.EmptyTypes).Invoke(vm, null);
        Check("后续干净任务复位失败与警告", !(bool)failed.GetValue(vm) && !(bool)vmType.GetProperty("IsResultWarning").GetValue(vm));
        inputs.Invoke(vm, new object[] { new[] { first, Path.Combine(root, "absent.7z") } });
        vmType.GetMethod("RunExtractAndWait", Type.EmptyTypes).Invoke(vm, null);
        Check("跳过一项不能报全成功", (bool)failed.GetValue(vm) && (bool)vmType.GetProperty("IsResultWarning").GetValue(vm));
        string stem = Path.Combine(root, "delayed.7z");
        byte[] blob = File.ReadAllBytes(first);
        int half = blob.Length / 2;
        using (var tail = File.Create(stem + ".002")) tail.Write(blob, half, blob.Length - half);
        inputs.Invoke(vm, new object[] { new[] { stem + ".002" } });
        using (var head = File.Create(stem + ".001")) head.Write(blob, 0, half);
        vmType.GetMethod("RunExtractAndWait", Type.EmptyTypes).Invoke(vm, null);
        bool recovered = false;
        foreach (string dir in Directory.GetDirectories(root, "delayed*"))
        {
            string path = Path.Combine(dir, "sample.txt");
            if (File.Exists(path) && File.ReadAllText(path) == body) recovered = true;
        }
        Check("执行前补齐首卷仍能还原内容", recovered && !(bool)failed.GetValue(vm));
        CheckHeaders(asm, root);
        string zip = Path.Combine(root, "rename.zip");
        if (outcome(run("a -tzip -y \"" + zip + "\" \"" + src + "\"", CancellationToken.None)) != "Success") return 2;
        string alias = Path.Combine(root, "rename.tgz");
        File.Move(zip, alias);
        mode.SetValue(vm, Enum.Parse(mode.PropertyType, "Auto"));
        inputs.Invoke(vm, new object[] { new[] { alias } });
        var auto = vmType.GetMethod("RunAutoDispatchAndWait");
        auto.Invoke(vm, new object[] { null });
        string[] restored = Directory.GetDirectories(root, "rename_*");
        Check("ZIP 改名 tgz 不做二次解压", !(bool)failed.GetValue(vm) && restored.Length == 1
            && File.ReadAllText(Path.Combine(restored[0], "sample.txt")) == body);

        string orphan = Path.Combine(root, "missing.7z.002");
        File.WriteAllText(orphan, "tail");
        inputs.Invoke(vm, new object[] { new[] { orphan, src } });
        var output = new StringWriter();
        var oldOut = Console.Out;
        var encoding = Console.OutputEncoding;
        try
        {
            // 非 UTF-8 的产品路径直接写标准流，不能用 StringWriter 截获。
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            Console.SetOut(output);
            auto.Invoke(vm, new object[] { null });
        }
        finally { Console.OutputEncoding = encoding; Console.SetOut(oldOut); }
        string summary = (string)vmType.GetProperty("ResultText").GetValue(vm);
        Check("混合批次的控制台末行与窗口警告一致", (bool)failed.GetValue(vm)
            && (bool)vmType.GetProperty("IsResultWarning").GetValue(vm) && !string.IsNullOrEmpty(summary)
            && output.ToString().TrimEnd().EndsWith(summary, StringComparison.Ordinal));

        // 路径展开后超过 Windows 的命令行长度，实际合并并回读每个文件。
        string many = Directory.CreateDirectory(Path.Combine(root, "many")).FullName;
        string[] paths = new string[34000 / (many.Length + 8) + 1];
        for (int i = 0; i < paths.Length; i++)
        {
            paths[i] = Path.Combine(many, "样本 " + i + ".txt");
            File.WriteAllText(paths[i], i.ToString());
        }
        mode.SetValue(vm, Enum.Parse(mode.PropertyType, "Zip"));
        inputs.Invoke(vm, new object[] { paths });
        var oldIn = Console.In;
        try { Console.SetIn(new StringReader("Y\n")); vmType.GetMethod("RunCompressAndWait", Type.EmptyTypes).Invoke(vm, null); }
        finally { Console.SetIn(oldIn); }
        string[] merged = Directory.GetFiles(many, "*.7z", SearchOption.AllDirectories);
        string unpacked = Path.Combine(root, "unpacked");
        bool complete = !(bool)failed.GetValue(vm) && merged.Length == 1
            && outcome(run("x -y -o\"" + unpacked + "\" \"" + merged[0] + "\"", CancellationToken.None)) == "Success"
            && Directory.GetFiles(unpacked).Length == paths.Length;
        for (int i = 0; complete && i < paths.Length; i++)
            complete = File.ReadAllText(Path.Combine(unpacked, Path.GetFileName(paths[i]))) == i.ToString();
        Check("长批次合并往返", complete);
        Check("输入清单已清理", Directory.GetFiles(Path.Combine(root, "data", "Auto7z"), "inputs-*.tmp").Length == 0);
        Console.WriteLine(failures == 0 ? "PASS" : "TOTAL PROBLEMS: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
