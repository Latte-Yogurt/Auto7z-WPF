using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

// 首击有效性探针：每次全新启动产品，用**真实鼠标输入**点一个控件，
// 记录「点几次才生效」。1 = 首击就生效（正常），2/3 = 首击被吞（缺陷）。
//
// 为什么要这么测：用户报的是「点一次没反应、双击才有反馈」，而且是**概率性**的。
// 进程内合成事件（taborder 那种 MoveFocus）测不到鼠标通路，外部探针才能测到。
//
// 每个控件都用**独立的一次启动**来测：缺陷与「启动后的第一次点击」相关，
// 同一个进程里连着点会互相掩盖（点过一次之后状态已经变了）。
static class ClickProbe
{
    const uint LEFTDOWN = 0x0002;
    const uint LEFTUP = 0x0004;
    const int SW_RESTORE = 9;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOSIZE = 0x0001;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool alt);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static string exePath;
    static string mode;
    static StreamWriter log;
    static bool verbose;

    static void L(string s)
    {
        Console.WriteLine(s);
        if (log != null) { log.WriteLine(s); log.Flush(); }
    }

    // 收起态 260x260 窗口内的逻辑坐标（窗口左上角为原点）。
    // UIA 取得到元素就用元素中心，取不到就用这组兜底 —— 标题栏那几个是 Grid/TextBlock，
    // 自动化树里经常查不到。
    static readonly Dictionary<string, int[]> Coords = new Dictionary<string, int[]>
    {
        { "Auto7zTitle", new int[] { 40, 19 } },
        { "MinimizeButton", new int[] { 223, 17 } },
        { "CloseButton", new int[] { 248, 17 } },
        { "AboutButton", new int[] { 55, 244 } },
        { "SettingButton", new int[] { 211, 244 } },
        { "RadioButton_Auto", new int[] { 130, 84 } },
        { "RadioButton_Zip", new int[] { 130, 130 } },
        { "RadioButton_UnZip", new int[] { 130, 176 } },
    };

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.WriteLine("用法: clickprobe.exe <报告目录> <Auto7zGUI.exe 路径> <OperationMode> <每个控件试几次> [diag]");
            return 2;
        }

        string reportDir = args[0];
        exePath = args[1];
        mode = args[2];
        int trials = int.Parse(args[3]);
        verbose = args.Length > 4 && args[4] == "diag";

        Directory.CreateDirectory(reportDir);
        log = new StreamWriter(Path.Combine(reportDir, "clickprobe.txt"), false, new UTF8Encoding(false));

        // 探针自己必须 DPI 感知：不感知时 GetWindowRect 给的是按主屏缩放过的坐标，
        // 与 SetCursorPos / WindowFromPoint 的物理坐标不是同一套，落点会整体偏掉。
        try { SetProcessDPIAware(); } catch { }

        L("=== 首击有效性探针 ===");
        L("被测程序: " + exePath);
        L("配置模式: " + mode + "    每控件启动次数: " + trials);
        L("");

        string[] targets = {
            "Auto7zTitle", "AboutButton", "SettingButton", "MinimizeButton", "CloseButton",
            "RadioButton_Auto", "RadioButton_Zip", "RadioButton_UnZip"
        };

        int firstOk = 0, firstTotal = 0, bad = 0;

        foreach (string target in targets)
        {
            int ok = 0, ran = 0;
            for (int i = 0; i < trials; i++)
            {
                int clicks = RunTarget(target);
                if (clicks < 0) { bad++; continue; }
                ran++;
                if (clicks == 1) ok++;
            }
            firstOk += ok;
            firstTotal += ran;
            L(string.Format("{0,-18} 首击生效 {1}/{2}{3}",
                target, ok, ran, ran > 0 && ok < ran ? "   <-- 首击被吞" : ""));
        }

        L("");
        L("首击生效合计: " + firstOk + "/" + firstTotal + "    未能完成的轮次: " + bad);
        L("TOTAL PROBLEMS: " + (firstTotal - firstOk + bad));
        return (firstTotal - firstOk + bad) == 0 ? 0 : 1;
    }

    // 一次全新启动 + 一次目标点击。返回生效所需的点击次数；负数表示这轮没跑成。
    static int RunTarget(string target)
    {
        string root = Path.Combine(Path.GetTempPath(), "a7zclick-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string dataDir = Path.Combine(root, "Auto7z");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "Auto7z.json"), BuildConfig(), new UTF8Encoding(false));

        Process proc = null;
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath)
            };
            psi.EnvironmentVariables["AUTO7Z_DATA_ROOT"] = root;
            proc = Process.Start(psi);

            IntPtr hwnd = IntPtr.Zero;
            for (int i = 0; i < 200 && hwnd == IntPtr.Zero; i++)
            {
                Thread.Sleep(100);
                if (proc.HasExited) break;
                hwnd = FindAppWindow((uint)proc.Id);
            }
            if (hwnd == IntPtr.Zero)
            {
                L("  [" + target + "] 没能找到 WPF 主窗口");
                return -1;
            }

            Thread.Sleep(900);
            Focus(hwnd);

            RECT start;
            GetWindowRect(hwnd, out start);
            double scale = (start.Right - start.Left) / 260.0;

            if (verbose)
            {
                L(string.Format("  [diag] hwnd=0x{0:X} class={1} title={2} rect=({3},{4})-({5},{6}) scale={7:F2}",
                    hwnd.ToInt64(), ClassOf(hwnd), TitleOf(hwnd),
                    start.Left, start.Top, start.Right, start.Bottom, scale));
            }

            bool needPanel = target.StartsWith("RadioButton");
            int titleClicks = 0;
            if (needPanel)
            {
                titleClicks = ClickUntil(hwnd, "Auto7zTitle", scale, 3, delegate { return PanelVisible(hwnd); });
                if (titleClicks < 0)
                {
                    L("  [" + target + "] 标题点不开模式面板");
                    return -1;
                }
                Focus(hwnd);
            }

            int clicks = ClickUntil(hwnd, target, scale, 3,
                delegate { return Effect(target, hwnd, proc, start); });

            L(string.Format("  {0,-18} {1}{2}",
                target, clicks < 0 ? "3 次点击都没生效" : ("用了 " + clicks + " 次点击"),
                needPanel ? "（先点标题 " + titleClicks + " 次）" : ""));
            return clicks;
        }
        catch (Exception e)
        {
            L("  [" + target + "] 异常: " + e.GetType().Name + ": " + e.Message);
            return -1;
        }
        finally
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
            try { if (proc != null) proc.WaitForExit(3000); } catch { }
            try { Directory.Delete(root, true); } catch { }
            Thread.Sleep(300);
        }
    }

    // 找产品真正的 WPF 主窗口。
    // MainWindowHandle 不可靠：控制台子系统的 exe 会让进程多出一个控制台窗口，
    // 它常常排在前面被当成「主窗口」，点它当然没有任何效果。
    static IntPtr FindAppWindow(uint pid)
    {
        IntPtr found = IntPtr.Zero;
        var candidates = new List<IntPtr>();

        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid || !IsWindowVisible(h)) return true;
            candidates.Add(h);
            string cls = ClassOf(h);
            if (cls.StartsWith("HwndWrapper", StringComparison.Ordinal)) found = h;
            return true;
        }, IntPtr.Zero);

        if (verbose)
        {
            foreach (IntPtr h in candidates)
            {
                RECT r;
                GetWindowRect(h, out r);
                L(string.Format("  [diag] 候选窗口 0x{0:X} class={1} title={2} rect=({3},{4})-({5},{6})",
                    h.ToInt64(), ClassOf(h), TitleOf(h), r.Left, r.Top, r.Right, r.Bottom));
            }
        }

        return found;
    }

    static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string TitleOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    // 点到生效为止，返回用了第几次；max 次都不生效返回 -1。
    static int ClickUntil(IntPtr hwnd, string name, double scale, int max, Func<bool> ok)
    {
        for (int i = 1; i <= max; i++)
        {
            POINT p = ResolvePoint(hwnd, name, scale);

            POINT probe = p;
            IntPtr under = WindowFromPoint(probe);
            if (under != hwnd)
            {
                L(string.Format("  [警告] {0} 落点 ({1},{2}) 不在被测窗口上，命中 0x{3:X} class={4} title={5}",
                    name, p.X, p.Y, under.ToInt64(), ClassOf(under), TitleOf(under)));
            }
            else if (verbose)
            {
                L(string.Format("  [diag] {0} 第 {1} 次点击落点 ({2},{3}) 命中被测窗口", name, i, p.X, p.Y));
            }

            SetCursorPos(p.X, p.Y);
            Thread.Sleep(120);
            mouse_event(LEFTDOWN, 0, 0, 0, IntPtr.Zero);
            Thread.Sleep(60);
            mouse_event(LEFTUP, 0, 0, 0, IntPtr.Zero);
            Thread.Sleep(550);

            if (ok()) return i;
        }
        return -1;
    }

    static POINT ResolvePoint(IntPtr hwnd, string name, double scale)
    {
        int[] lc = Coords[name];
        RECT r;
        GetWindowRect(hwnd, out r);

        POINT p = new POINT();
        p.X = r.Left + (int)Math.Round(lc[0] * scale);
        p.Y = r.Top + (int)Math.Round(lc[1] * scale);

        try
        {
            AutomationElement win = AutomationElement.FromHandle(hwnd);
            if (win != null)
            {
                AutomationElement e = win.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, name));
                if (e != null && !e.Current.IsOffscreen)
                {
                    System.Windows.Rect b = e.Current.BoundingRectangle;
                    if (!double.IsNaN(b.Width) && b.Width > 1 && b.Height > 1)
                    {
                        int cx = (int)(b.Left + b.Width / 2);
                        int cy = (int)(b.Top + b.Height / 2);
                        if (cx >= r.Left && cx < r.Right && cy >= r.Top && cy < r.Bottom)
                        {
                            p.X = cx;
                            p.Y = cy;
                        }
                    }
                }
            }
        }
        catch { }

        return p;
    }

    // 模式面板是否可见：面板里的 RadioButton_Auto 出现且不在屏外。
    static bool PanelVisible(IntPtr hwnd)
    {
        try
        {
            AutomationElement win = AutomationElement.FromHandle(hwnd);
            if (win == null) return false;
            AutomationElement e = win.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "RadioButton_Auto"));
            if (e == null) return false;
            if (e.Current.IsOffscreen) return false;
            System.Windows.Rect b = e.Current.BoundingRectangle;
            return !double.IsNaN(b.Width) && b.Width > 1;
        }
        catch { return false; }
    }

    static bool Effect(string target, IntPtr hwnd, Process proc, RECT before)
    {
        switch (target)
        {
            case "Auto7zTitle":
                return PanelVisible(hwnd);

            case "AboutButton":
                return CountWindows((uint)proc.Id) > 1;

            case "SettingButton":
                {
                    RECT now;
                    GetWindowRect(hwnd, out now);
                    return (now.Right - now.Left) != (before.Right - before.Left);
                }

            case "MinimizeButton":
                return IsIconic(hwnd);

            case "CloseButton":
                for (int i = 0; i < 30; i++)
                {
                    if (proc.HasExited) return true;
                    Thread.Sleep(100);
                }
                return false;

            default:
                // 模式三选一：选中后面板必须收起。
                return !PanelVisible(hwnd);
        }
    }

    static int CountWindows(uint pid)
    {
        int n = 0;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h)) n++;
            return true;
        }, IntPtr.Zero);
        return n;
    }

    static void Focus(IntPtr hwnd)
    {
        ShowWindow(hwnd, SW_RESTORE);
        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
        SwitchToThisWindow(hwnd, true);
        SetForegroundWindow(hwnd);
        Thread.Sleep(350);
    }

    static string BuildConfig()
    {
        return "{\n"
            + "  \"Language\": \"zh-CN\",\n"
            + "  \"Volume\": \"2000\",\n"
            + "  \"Format\": \"7z\",\n"
            + "  \"Password\": \"\",\n"
            + "  \"Zstd\": true,\n"
            + "  \"GenerateSHA256\": true,\n"
            + "  \"ChecksumAlgorithm\": \"sha256\",\n"
            + "  \"AutoSave\": true,\n"
            + "  \"IsTopMost\": false,\n"
            + "  \"RuntimeMode\": \"Balanced\",\n"
            + "  \"OutputPath\": \"\",\n"
            + "  \"IsSolidMode\": false,\n"
            + "  \"IsEncFileName\": false,\n"
            + "  \"CompressionLevel\": \"Normal\",\n"
            + "  \"UnzipPassword\": \"\",\n"
            + "  \"ErrorLevel\": \"Info\",\n"
            + "  \"OperationMode\": \"" + mode + "\"\n"
            + "}\n";
    }
}
