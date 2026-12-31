using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Collections.Generic;

/// <summary>
/// 验证「准备中…」文案在三个入口都成立。
///
/// 为什么用反射而不是起真实 GUI 进程 + UIAutomation：
///   · UIAutomation 需要 comtypes（本机没有），且读的是渲染后的文本，
///     中间夹着 Dispatcher 排队，时序难以断言；
///   · 本探针直接调 ViewModel 的公开方法，验证的是**文案生成逻辑本身**，
///     这正是缺陷所在（不是渲染问题）。
/// 真实进程路径由 taskkill_crash_test.py 与控制台探针覆盖。
///
/// 断言：
///   A1 GetStageText(Preparing) 返回「准备中…」（zh-CN）
///   A2 GetProgressDisplayText(Preparing, 0) 返回同一句（右键菜单进度窗用的就是这个）
///   A3 UpdateProgress(Preparing) 后 MainText 变成「准备中…」（GUI 主窗口）
///   A4 之后 UpdateProgress(Compressing, 42) 能正常切到百分比文案
///   A5 UpdateProgress(Finished) 回到模式名
///   A6 英文词典下返回 "Preparing…"
/// </summary>
class Progprep
{
    static StreamWriter w;
    static int failed;

    static void L(string s) { w.WriteLine(s); w.Flush(); Console.WriteLine(s); }

    static void Check(string name, bool ok, string detail)
    {
        if (!ok) failed++;
        // 失败行必须带 "!!"：run_cs_probes.judge_report_file 只认这个标记。
        // 这是本文件与测试框架之间的契约，改文案时不能把它去掉。
        L("  [" + (ok ? "通过" : "失败") + "] " + (ok ? "" : "!! ") + name + "  " + detail);
    }

    [STAThread]
    static int Main(string[] a)
    {
        if (a.Length < 2)
        {
            Console.WriteLine("用法: progprep.exe <报告输出目录> <Auto7z.exe 路径> [语言]");
            return 2;
        }

        string language = a.Length > 2 ? a[2] : "zh-CN";
        w = new StreamWriter(Path.Combine(a[0], "progprep.txt"), false, Encoding.UTF8);
        w.AutoFlush = true;

        var asm = Assembly.LoadFrom(a[1]);
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string simple = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(a[1]), simple + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Auto7z;component/Resources/WindowDirectory/UIResource.xaml", UriKind.Absolute)
        });
        if (language != "zh-CN" && language != "zh-TW" && language != "en-US") return 2;
        var expected = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Auto7z;component/Resources/Languages/" + language + ".xaml", UriKind.Absolute)
        };

        L("##### 「准备中…」文案验证 (" + language + ") #####");

        var vmType = asm.GetType("Auto7z_WPF.Auto7zViewModel");
        var stageType = asm.GetType("Auto7z_WPF.Models.ProgressStage");
        var infoType = asm.GetType("Auto7z_WPF.Models.ProgressInfo");

        var vm = Activator.CreateInstance(vmType);

        // Exercise only the resource service, never the ViewModel's Shell sync.
        try
        {
            vmType.GetProperty("CurrentLanguage").SetValue(vm, language);
            var service = asm.GetType("Auto7z_WPF.Services.LanguageService", true);
            service.GetMethod("SwitchLanguage").Invoke(Activator.CreateInstance(service), new object[] { language });
            D(app);
            var merged = app.Resources.MergedDictionaries;
            var state = asm.GetType("Auto7z_WPF.Services.AppState", true);
            if (merged.Count != 2 || !merged[1].Source.OriginalString.EndsWith("Resources/Languages/" + language + ".xaml", StringComparison.Ordinal)
                || (string)state.GetField("CurrentLanguage").GetValue(null) != language
                || !object.Equals(merged[1]["ProcessWaiting"], expected["ProcessWaiting"]))
                throw new InvalidOperationException("Wrong language dictionary or state");
        }
        catch (Exception ex)
        {
            L("  !! Language switch failed: " + ex.Message);
            return 1;
        }

        object preparing = Enum.Parse(stageType, "Preparing");
        object compressing = Enum.Parse(stageType, "Compressing");
        object finished = Enum.Parse(stageType, "Finished");

        // A1
        var getStageText = vmType.GetMethod("GetStageText");
        string prepText = (string)getStageText.Invoke(vm, new[] { preparing });
        L("  GetStageText(Preparing) = '" + prepText + "'");
        Check("A1 准备阶段有独立文案", !string.IsNullOrWhiteSpace(prepText),
              "非空");

        // A2
        var getDisplay = vmType.GetMethod("GetProgressDisplayText");
        string dispText = (string)getDisplay.Invoke(vm, new[] { preparing, (object)0 });
        L("  GetProgressDisplayText(Preparing,0) = '" + dispText + "'");
        Check("A2 进度窗文案与阶段文案一致", dispText == prepText,
              "一致=" + (dispText == prepText));

        // A3 GUI MainText
        var update = vmType.GetMethod("UpdateProgress",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var mainProp = vmType.GetProperty("MainText");

        string before = (string)mainProp.GetValue(vm);
        L("  更新前 MainText = '" + before + "'");

        var infoPrep = Activator.CreateInstance(infoType, new[] { (object)0, preparing });
        update.Invoke(vm, new[] { infoPrep });
        D(app);

        string afterPrep = (string)mainProp.GetValue(vm);
        L("  UpdateProgress(Preparing) 后 MainText = '" + afterPrep + "'");
        Check("A3 GUI MainText 显示准备中", afterPrep == prepText,
              "期望='" + prepText + "' 实际='" + afterPrep + "'");

        // A4 之后能切到百分比
        var infoComp = Activator.CreateInstance(infoType, new[] { (object)42, compressing });
        update.Invoke(vm, new[] { infoComp });
        D(app);
        string afterComp = (string)mainProp.GetValue(vm);
        L("  UpdateProgress(Compressing,42) 后 MainText = '" + afterComp + "'");
        Check("A4 能切到压缩百分比", afterComp.Contains("42"),
              "含 42=" + afterComp.Contains("42"));

        // A5 完成后回模式名
        var infoFin = Activator.CreateInstance(infoType, new[] { (object)100, finished });
        update.Invoke(vm, new[] { infoFin });
        D(app);
        string afterFin = (string)mainProp.GetValue(vm);
        L("  UpdateProgress(Finished) 后 MainText = '" + afterFin + "'");
        Check("A5 完成后回到模式名", !string.IsNullOrWhiteSpace(afterFin) && afterFin != prepText,
              "值='" + afterFin + "'");

        // A6 语言相关
        Check("A6 文案跟随语言", !string.IsNullOrWhiteSpace(prepText) && prepText == (string)expected["ProcessWaiting"],
              "语言=" + language + " 文案='" + prepText + "'");

        L("");
        L(failed == 0 ? "DONE (全部通过)" : ("DONE (失败 " + failed + " 项)"));
        return failed == 0 ? 0 : 1;
    }

    static void D(Application app)
    {
        for (int i = 0; i < 15; i++)
        {
            app.Dispatcher.Invoke(DispatcherPriority.Background, new Action(delegate { }));
            System.Threading.Thread.Sleep(15);
        }
    }
}
