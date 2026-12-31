using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Threading;

// 用法：cancel_feedback.exe <Auto7z.exe> <独占空目录> [expectedCancelLines]
// 仅启动本次探针自己的 7z 子进程；不触碰真实配置、注册表、窗口或全局进程。
internal static class CancelFeedback
{
    private static int failures;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "OK " : "FAIL ") + name);
        if (!ok) failures++;
    }

    private static int Count(string text, string needle)
    {
        int count = 0;
        int at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += needle.Length;
        }
        return count;
    }

    private static object Execute(Assembly asm, object service, string command)
    {
        var serviceType = service.GetType();
        return serviceType.GetMethod("ExecuteCommand").Invoke(service,
            new object[] { command, null, CancellationToken.None, null });
    }

    private static bool Succeeded(object result)
    {
        return (bool)result.GetType().GetProperty("Succeeded").GetValue(result, null);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 2 || args.Length > 3) return 2;

        string exe = Path.GetFullPath(args[0]);
        string root = Path.GetFullPath(args[1]);
        int expected = args.Length == 3 ? int.Parse(args[2]) : 1;
        if (!File.Exists(exe) || !Directory.Exists(root) || Directory.GetFileSystemEntries(root).Length != 0)
            return 2;

        Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", Path.Combine(root, "data"));
        Environment.SetEnvironmentVariable("AUTO7Z_NO_WATCHDOG", "1");

        var asm = Assembly.LoadFrom(exe);
        var serviceType = asm.GetType("Auto7z_WPF.Services.SevenZipService", true);
        var service = Activator.CreateInstance(serviceType);
        if (!(bool)serviceType.GetMethod("EnsureComponents").Invoke(service, new object[] { null })) return 2;

        string source = Path.Combine(root, "payload.txt");
        string first = Path.Combine(root, "first.7z");
        string second = Path.Combine(root, "second.7z");
        using (var stream = File.Create(source))
        {
            byte[] chunk = new byte[1024 * 1024];
            for (int i = 0; i < chunk.Length; i++) chunk[i] = (byte)((i * 17 + 31) & 0xff);
            for (int i = 0; i < 512; i++) stream.Write(chunk, 0, chunk.Length);
        }
        string add = "a -t7z -y -mx0 \"{0}\" \"{1}\"";
        if (!Succeeded(Execute(asm, service, string.Format(add, first, source)))) return 2;
        if (!Succeeded(Execute(asm, service, string.Format(add, second, source)))) return 2;

        var vmType = asm.GetType("Auto7z_WPF.Auto7zViewModel", true);
        var vm = Activator.CreateInstance(vmType);
        vmType.GetProperty("CurrentRunMode").SetValue(vm,
            Enum.Parse(vmType.GetProperty("CurrentRunMode").PropertyType, "Console"), null);
        vmType.GetProperty("CurrentOperationMode").SetValue(vm,
            Enum.Parse(vmType.GetProperty("CurrentOperationMode").PropertyType, "UnZip"), null);
        vmType.GetMethod("SetPendingFiles").Invoke(vm, new object[] { new[] { first, second } });

        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var output = new StringWriter();
        var oldOut = Console.Out;
        var oldEncoding = Console.OutputEncoding;
        try
        {
            // 产品在非 UTF-8 时直接写 OpenStandardOutput，绕过 StringWriter。
            // 临时切换到 UTF-8，使测试驱动捕获与产品 Console.Write 分支一致。
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            Console.SetOut(output);
            vmType.GetMethod("BeginExtractTask").Invoke(vm, null);
            // Cancel shortly after dispatch so the first archive has started its real 7-Zip command.
            // The second archive then exercises the outer batch cancellation catch.
            Thread.Sleep(100);
            vmType.GetMethod("CancelCurrentTask").Invoke(vm, null);

            var busy = vmType.GetProperty("IsBusy");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while ((bool)busy.GetValue(vm, null) && clock.ElapsedMilliseconds < 30000)
            {
                dispatcher.Invoke(new Action(() => { }), DispatcherPriority.Background);
                Thread.Sleep(5);
            }
            Check("任务在限时内收尾", !(bool)busy.GetValue(vm, null));
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.OutputEncoding = oldEncoding;
        }

        string captured = output.ToString();
        int cancelLines = Count(captured, "已取消");
        Console.WriteLine("CANCEL_LINES=" + cancelLines);
        Console.WriteLine("EXPECTED_CANCEL_LINES=" + expected);
        Console.WriteLine("CAPTURED_BEGIN");
        Console.Write(captured);
        Console.WriteLine("CAPTURED_END");
        Check("取消反馈恰好一次", cancelLines == expected);
        Check("任务保持失败结论", (bool)vmType.GetProperty("LastTaskFailed").GetValue(vm, null));

        Console.WriteLine(failures == 0 ? "PASS" : "TOTAL PROBLEMS: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
