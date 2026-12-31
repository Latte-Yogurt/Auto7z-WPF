// .NET Framework / C# 5。只在本进程加载产品程序集，不走 App 启动、外壳或真实归档任务。
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

internal static class PasswordPromptProbe
{
    private const string Prompt = "Probe prompt";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object vm;
    private static Window owner;
    private static string action;
    private static string expectedPrompt = Prompt;
    private static int opened, closed;
    private static bool valid = true;

    private static void CancelTask()
    {
        vm.GetType().GetMethod("CancelCurrentTask").Invoke(vm, null);
    }

    private static void Loaded(object sender, RoutedEventArgs args)
    {
        var window = (Window)sender;
        if (args.OriginalSource != window) return;
        opened++;
        window.Closed += (s, e) => closed++;
        var model = window.DataContext;
        valid &= window.Owner == owner && !window.ShowActivated && window.Opacity == 0
            && (string)model.GetType().GetProperty("Prompt").GetValue(model) == expectedPrompt;

        // 走窗口的结果 API，不读取输入框，不发送键鼠事件。
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            switch (action)
            {
                case "cancel": window.GetType().GetMethod("Cancel").Invoke(window, null); break;
                case "close": window.Close(); break;
                case "owner": owner.Close(); break;
                case "task": CancelTask(); break;
                case "background": new Thread(CancelTask) { IsBackground = true }.Start(); break;
                case "race":
                    CancelTask();
                    if (window.IsVisible) window.GetType().GetMethod("Confirm").Invoke(window, new object[] { string.Empty });
                    break;
                default:
                    window.GetType().GetMethod("Confirm").Invoke(window, new object[] { string.Empty });
                    break;
            }
        }));
    }

    private static string OnWorker(Func<string> request)
    {
        var frame = new DispatcherFrame();
        string result = null;
        Exception error = null;
        var thread = new Thread(() =>
        {
            try { result = request(); }
            catch (Exception ex) { error = ex; }
            finally { frame.Continue = false; }
        }) { IsBackground = true };
        thread.Start();
        Dispatcher.PushFrame(frame);
        if (!thread.Join(3000)) throw new TimeoutException();
        if (error != null) throw error;
        return result;
    }

    private static void Verify(Func<string> request, string choice, bool worker)
    {
        action = choice;
        int before = opened;
        string result = worker ? OnWorker(request) : request();
        bool ok = valid && opened == before + (choice == "pre" ? 0 : 1) && closed == opened
            && (choice == "empty" ? result == string.Empty : result == null);
        Console.WriteLine("{0} {1} {2}", ok ? "OK" : "!!", worker ? "worker" : "ui", choice);
        if (!ok) throw new InvalidOperationException();
    }

    private static void VerifyTask(Func<string> request, string choice, bool worker)
    {
        vm.GetType().GetMethod("BeginTask", Private).Invoke(vm, null);
        try
        {
            if (choice == "pre") CancelTask();
            Verify(request, choice, worker);
            if (!owner.IsVisible || !owner.IsEnabled) throw new InvalidOperationException("Owner changed");
        }
        finally
        {
            vm.GetType().GetMethod("EndTask", Private).Invoke(vm, null);
        }
    }

    // 模拟 7-Zip 在自动尝试时也会报告 Wrong password。
    private static void VerifyPrompt(Assembly product, string root, int attempt, string output, string key)
    {
        var result = Activator.CreateInstance(product.GetType("Auto7z_WPF.Services.CommandResult", true));
        result.GetType().GetProperty("StandardError").SetValue(result, output);
        var config = Activator.CreateInstance(product.GetType("Auto7z_WPF.Services.AppConfig", true));
        var retry = vm.GetType().GetMethod("AskPasswordAndRetry", Private);
        string folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        expectedPrompt = string.Format((string)Application.Current.FindResource(key), attempt);
        Console.WriteLine("attempt {0}: {1}", attempt, key);
        Verify(() => (bool)retry.Invoke(vm, new object[] { result, attempt, 3, folder, config, null })
            ? (string)config.GetType().GetProperty("Password").GetValue(config) : null, "empty", true);
        expectedPrompt = Prompt;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2) return 2;
        try
        {
            string root = Path.GetFullPath(args[1]);
            if (!Directory.Exists(root) || Directory.GetFileSystemEntries(root).Length != 0) return 2;
            Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", root);
            Environment.SetEnvironmentVariable("AUTO7Z_NO_WATCHDOG", "1");
            Environment.SetEnvironmentVariable("AUTO7Z_AUTOANSWER", null);
            var product = Assembly.LoadFrom(args[0]);
            var paths = product.GetType("Auto7z_WPF.Services.AppPaths", true);
            if ((bool)paths.GetMethod("DetectPortableFromDisk").Invoke(null, null)
                || (string)paths.GetProperty("DataDirectory").GetValue(null) != Path.Combine(root, "Auto7z")) return 2;

            vm = Activator.CreateInstance(product.GetType("Auto7z_WPF.Auto7zViewModel", true));
            var ask = vm.GetType().GetMethod("RequestPassword", Private);
            Func<string> request = () => (string)ask.Invoke(vm, new object[] { Prompt, 1 });
            if (request() != null) throw new InvalidOperationException("No application");

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (string path in new[] { "WindowDirectory/UIResource", "Languages/zh-CN" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Auto7z;component/Resources/" + path + ".xaml")
                });
            var type = product.GetType("Auto7z_WPF.PasswordWindow", true);
            Window.ShowActivatedProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(false));
            Window.ShowInTaskbarProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(false));
            UIElement.OpacityProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(0.0));
            EventManager.RegisterClassHandler(type, FrameworkElement.LoadedEvent, new RoutedEventHandler(Loaded));

            Verify(request, "empty", false); // 第一个窗口不能把自己当作 Owner。
            owner = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            app.MainWindow = owner;
            owner.Show();
            Verify(request, "cancel", false);
            VerifyPrompt(product, root, 1, "Enter password", "PasswordPrompt");
            VerifyPrompt(product, root, 1, "Wrong password", "PasswordPrompt");
            VerifyPrompt(product, root, 2, "Wrong password", "PasswordWrongAttempt");
            VerifyTask(request, "pre", true);
            VerifyTask(request, "task", false);
            VerifyTask(request, "background", true);
            VerifyTask(request, "race", true);
            VerifyTask(request, "empty", true); // 上一任务排队的关窗动作不能影响本次。
            foreach (string choice in new[] { "empty", "cancel", "close", "owner" }) Verify(request, choice, true);
            if (app.Windows.Count != 0) throw new InvalidOperationException("Window leaked");
            app.Dispatcher.InvokeShutdown();
            if (request() != null) throw new InvalidOperationException("Dispatcher shutdown");
            Console.WriteLine("TOTAL PROBLEMS: 0");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("!! " + ex.GetBaseException().GetType().Name);
            return 1;
        }
    }
}
