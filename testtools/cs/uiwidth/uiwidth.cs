using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

class UiWidth
{
    static string lp;
    static StreamWriter w;
    static int problems = 0;

    static void L(string s) { w.WriteLine(s); w.Flush(); }

    [STAThread]
    static int Main(string[] a)
    {
        if (a.Length < 3)
        {
            Console.WriteLine("用法: uiwidth.exe <报告输出目录> <Auto7z.exe 路径> <语言词典目录>");
            Console.WriteLine("  检查三语文案在界面上的溢出与遮挡。");
            return 2;
        }

        string ws = a[0];
        string asmPath = a[1];
        string langDir = a[2];
        lp = Path.Combine(ws, "uiwidth.txt");
        w = new StreamWriter(lp, false, Encoding.UTF8);
        w.AutoFlush = true;

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string simple = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(asmPath), simple + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };

        var asm = Assembly.LoadFrom(asmPath);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Auto7z;component/Resources/WindowDirectory/UIResource.xaml", UriKind.Absolute)
        });

        foreach (string loc in new[] { "zh-CN", "en-US", "zh-TW" })
        {
            SwitchLanguage(app, loc);
            L("");
            L("========== 运行时 " + loc + " ==========");
            CheckWindow(asm, "Auto7z_WPF.MessageWindow", "MessageWindow", loc);
            CheckWindow(asm, "Auto7z_WPF.PasswordWindow", "PasswordWindow", loc);
        }

        L("");
        L("========== 静态 XAML 文本检查 ==========");
        CheckXamlText(Path.Combine(Path.GetDirectoryName(langDir), ".."), langDir);

        L("");
        L("========== 词典文本宽度 ==========");
        CheckDictionary(langDir, 284);

        L("");
        L("TOTAL PROBLEMS: " + problems);
        w.Dispose();
        Console.WriteLine("TOTAL PROBLEMS: " + problems);
        return problems == 0 ? 0 : 1;
    }

    static void SwitchLanguage(Application app, string loc)
    {
        foreach (var d in app.Resources.MergedDictionaries
                 .Where(x => x.Source != null
                     && x.Source.OriginalString.ToLowerInvariant().Contains("languages")).ToList())
        {
            app.Resources.MergedDictionaries.Remove(d);
        }
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Auto7z;component/Resources/Languages/" + loc + ".xaml", UriKind.Absolute)
        });
    }

    /// <summary>
    /// 这条键是否按设计允许折行 / 根本不会显示在界面上。
    ///
    /// **为什么用前缀而不是「是否被引用」**：
    /// 曾经尝试「只检查被 {DynamicResource} 引用的键」，但 `GetResourceText("Key", …)`
    /// 的调用里既有「设到控件上」的，也有「只传给 LogService」的 —— 单看调用无法区分。
    /// 而语言键的**命名前缀本身就编码了用途**（这是项目既定约定，
    /// 见 Resources/Languages/*.xaml 的分组注释）：
    ///
    ///   Warn_ / Err_ / Log_ / Console_ / Tip_  → **不进界面**（日志、控制台、Tooltip）
    ///   Result_ / Process* / *_Title / …      → 进界面，受宽度约束
    ///
    /// 早先的实现漏了 `Warn_` 前缀，于是 `Warn_WatchdogMissing`（1600+ 字符）
    /// 被报成「界面超长」。**补上 `Warn_` 即可，不需要放宽阈值**：
    /// available 仍由调用方传入（284）。
    /// </summary>
    static bool IsAlwaysSkippedKey(string key)
    {
        // 日志/控制台/提示类：不进界面
        if (key.StartsWith("Tip_")) return true;
        if (key.StartsWith("Log_")) return true;
        if (key.StartsWith("Err_")) return true;
        if (key.StartsWith("Console_")) return true;
        // **2026-12-12 补**：Warn_ 前缀同样是「写日志用」的告警文案，
        // 与 Err_ 同性质（Err_ 走日志、Warn_ 也走日志），早先只排除了 Err_。
        if (key.StartsWith("Warn_")) return true;

        // 结果行与提示框正文：宿主控件设了 TextWrapping，允许折行
        if (key == "MultiFilePackQuery" || key == "Result_PartialWarning" ||
            key == "Result_ExtractPartialWarning" ||
            key == "PasswordPrompt" || key == "PasswordWrongAttempt") return true;
        return false;
    }

    static void CheckDictionary(string langDir, double available)
    {
        foreach (string loc in new[] { "zh-CN", "en-US", "zh-TW" })
        {
            string path = Path.Combine(langDir, loc + ".xaml");
            if (!File.Exists(path)) { L("  !! 缺少词典: " + path); problems++; continue; }

            L("");
            L("[" + loc + "]  超过 " + available.ToString("F0") + "px 的文案:");
            var text = File.ReadAllText(path, Encoding.UTF8);
            var matches = Regex.Matches(text, "x:Key=\"([^\"]+)\"[^>]*>([^<]*)<");
            int found = 0;

            foreach (Match m in matches)
            {
                string key = m.Groups[1].Value;
                string value = m.Groups[2].Value;
                if (string.IsNullOrWhiteSpace(value)) continue;

                // 前缀即用途：日志/控制台/提示类不进界面，宽度无约束。
                if (IsAlwaysSkippedKey(key)) continue;

                double width = MeasureWidth(value);
                if (width > available)
                {
                    L("  !! 过长  " + key.PadRight(28) + " " + width.ToString("F0")
                      + "px   '" + Trunc(value) + "'");
                    problems++;
                    found++;
                }
            }
            if (found == 0) L("  (无)");
        }
    }

    static void CheckXamlText(string projectDir, string langDir)
    {
        foreach (string loc in new[] { "zh-CN", "en-US", "zh-TW" })
        {
            string dictPath = Path.Combine(langDir, loc + ".xaml");
            if (!File.Exists(dictPath)) continue;

            var dict = ReadDictionary(dictPath);

            L("");
            L("[" + loc + "]");
            int problemsHere = 0;

            foreach (string xaml in new[] { "MainWindow.xaml", "AboutWindow.xaml" })
            {
                string path = Path.Combine(projectDir, "Views", xaml);
                if (!File.Exists(path)) throw new FileNotFoundException("找不到待检查窗体", path);

                string text = File.ReadAllText(path, Encoding.UTF8);
                foreach (string tag in FindControlTags(text))
                {
                    // 标签控件用 Text、按钮/复选框用 Content，两者都要查。
                    // 早先只读 Content，于是 <TextBlock Text="{DynamicResource …}"/> 这一整类
                    // （侧栏所有字段标签都是这种写法）从来没被检查过 —— 繁中「校驗演算法：」
                    // 在 Width=70 里溢出到 78px、被右侧下拉框盖住，工具却报「(无)」。
                    string key = ReadAttribute(tag, "Content");
                    if (key == null) key = ReadAttribute(tag, "Text");
                    if (key == null || !key.StartsWith("{DynamicResource ")) continue;
                    key = key.Substring("{DynamicResource ".Length).TrimEnd('}').Trim();

                    if (!dict.ContainsKey(key)) continue;
                    string content = dict[key];
                    if (string.IsNullOrWhiteSpace(content)) continue;

                    string widthText = ReadAttribute(tag, "Width");
                    if (widthText == null) continue;
                    int fixedWidth;
                    if (!int.TryParse(widthText, out fixedWidth)) continue;

                    double need = MeasureWidth(content);
                    if (need > fixedWidth)
                    {
                        L("  !! 溢出  " + xaml.PadRight(16) + key.PadRight(26)
                          + " 需要 " + need.ToString("F0") + "px 固定宽 " + fixedWidth
                          + "px  '" + Trunc(content) + "'");
                        problemsHere++;
                    }
                }
            }

            problems += problemsHere;
            if (problemsHere == 0) L("  (无)");
        }
    }

    static Dictionary<string, string> ReadDictionary(string path)
    {
        var dict = new Dictionary<string, string>();
        string text = File.ReadAllText(path, Encoding.UTF8);
        int pos = 0;
        while (true)
        {
            int keyStart = text.IndexOf("x:Key=", pos, StringComparison.Ordinal);
            if (keyStart < 0) break;

            int quoteStart = text.IndexOf('"', keyStart + 6);
            if (quoteStart < 0) break;
            int quoteEnd = text.IndexOf('"', quoteStart + 1);
            if (quoteEnd < 0) break;
            string key = text.Substring(quoteStart + 1, quoteEnd - quoteStart - 1);

            int gt = text.IndexOf('>', quoteEnd);
            if (gt < 0) break;
            int lt = text.IndexOf('<', gt);
            if (lt < 0) break;

            dict[key] = text.Substring(gt + 1, lt - gt - 1);
            pos = lt + 1;
        }
        return dict;
    }

    static List<string> FindControlTags(string text)
    {
        var result = new List<string>();
        // TextBlock 必须在列表里：侧栏每个字段标签都是 <TextBlock Text="{DynamicResource …}" Width="70"/>，
        // 它们的固定宽同样会把长文案裁掉。早先漏了 TextBlock，这整类标签从未被检查过。
        string[] names = { "CheckBox", "ComboBox", "TextBox", "Button", "RadioButton", "TextBlock" };

        int pos = 0;
        while (pos < text.Length)
        {
            int lt = text.IndexOf('<', pos);
            if (lt < 0) break;

            string name = null;
            foreach (string n in names)
            {
                if (text.Length > lt + n.Length + 1 &&
                    text.Substring(lt + 1, n.Length) == n &&
                    (text[lt + 1 + n.Length] == ' ' || text[lt + 1 + n.Length] == '\t'))
                {
                    name = n;
                    break;
                }
            }
            if (name == null) { pos = lt + 1; continue; }

            int gt = text.IndexOf('>', lt);
            if (gt < 0) break;
            result.Add(text.Substring(lt, gt - lt + 1));
            pos = gt + 1;
        }
        return result;
    }

    static string ReadAttribute(string tag, string attribute)
    {
        // 必须要求属性名前是空白，否则 "Width=" 会命中 "MinWidth=" / "MaxWidth=" 的子串 ——
        // 那会把 MinWidth 当成固定宽，于是本工具把「按内容自适应」的标签误报成「固定宽溢出」。
        // 这个子串误匹配曾导致一次错误的判断：RuntimeModeLabel 的 MinWidth=38 被读成 Width=38，
        // 工具报「中文需要 55px、固定宽 38px」，实际上 WPF 的 MinWidth 不裁文字。
        int idx = -1;
        int from = 0;
        string needle = attribute + "=";
        while (true)
        {
            int hit = tag.IndexOf(needle, from, StringComparison.Ordinal);
            if (hit < 0) break;
            // 前一个字符必须是空白（或属性名就在标签名之后），这样才是一个独立的属性名。
            bool atBoundary = hit == 0 || char.IsWhiteSpace(tag[hit - 1]);
            if (atBoundary) { idx = hit; break; }
            from = hit + 1;
        }
        if (idx < 0) return null;

        int quoteStart = tag.IndexOf('"', idx);
        if (quoteStart < 0) return null;
        int quoteEnd = tag.IndexOf('"', quoteStart + 1);
        if (quoteEnd < 0) return null;

        return tag.Substring(quoteStart + 1, quoteEnd - quoteStart - 1);
    }

    static void CheckWindow(Assembly asm, string typeName, string label, string loc)
    {
        var type = asm.GetType(typeName);
        if (type == null) { L("[" + label + "] 类型不存在"); problems++; return; }

        Window win;
        try
        {
            win = (Window)Activator.CreateInstance(type);
            // 保留实际的布局和可见性测量，不让探针弹到用户面前或抢焦点。
            win.ShowActivated = false;
            win.ShowInTaskbar = false;
            win.Opacity = 0;
            win.Show();
            Drain(win);
        }
        catch (Exception e)
        {
            L("[" + label + "] 创建失败: " + RootMessage(e));
            problems++;
            return;
        }

        L("");
        L("[" + loc + "] " + label + "  窗口 " + win.ActualWidth + "x" + win.ActualHeight);

        var items = new List<FrameworkElement>();
        Collect(win, items);

        foreach (var e in items)
        {
            if (!e.IsVisible || e.ActualWidth <= 0) continue;

            string content = GetText(e);
            if (string.IsNullOrEmpty(content)) continue;

            var tb = e as TextBlock;
            if (tb != null && tb.TextWrapping == TextWrapping.Wrap) continue;

            double need = MeasureWidth(content, e);
            if (need > e.ActualWidth + 1.5)
            {
                L("  !! 溢出   " + Name(e) + "  需要 " + need.ToString("F0")
                  + "px 可用 " + e.ActualWidth.ToString("F0")
                  + "px  文字='" + Trunc(content) + "'");
                problems++;
            }
        }

        var contentItems = items.Where(IsContentElement).ToList();
        for (int i = 0; i < contentItems.Count; i++)
        {
            for (int j = i + 1; j < contentItems.Count; j++)
            {
                var ea = contentItems[i];
                var eb = contentItems[j];
                if (IsAncestor(ea, eb) || IsAncestor(eb, ea)) continue;
                if (IsFocusOverlay(ea, eb) || IsFocusOverlay(eb, ea)) continue;

                var ra = ToScreenRect(ea, win);
                var rb = ToScreenRect(eb, win);
                var inter = System.Windows.Rect.Intersect(ra, rb);
                if (inter.Width > 1 && inter.Height > 1)
                {
                    L("  !! 遮挡   " + Name(ea) + "('" + Trunc(GetText(ea)) + "') 压住  "
                      + Name(eb) + "('" + Trunc(GetText(eb)) + "')  "
                      + inter.Width.ToString("F0") + "x" + inter.Height.ToString("F0") + "px");
                    problems++;
                }
            }
        }

        win.Close();
    }

    // 仅豁免同一个控件模板内的空心焦点描边。不能按名称全局跳过 Border，
    // 也不能把来自另一控件、带填充或会截获输入的覆盖层当成装饰。
    static bool IsFocusOverlay(FrameworkElement part, FrameworkElement overlay)
    {
        var ring = overlay as Border;
        if (ring == null || ring.IsHitTestVisible || ring.Child != null || ring.Background != null
            || !ReferenceEquals(part.TemplatedParent, ring.TemplatedParent)) return false;

        return (part.TemplatedParent is Button && part is Border && part.Name == "Face" && ring.Name == "FocusRing")
            || (part.TemplatedParent is TextBox && part is ScrollViewer && part.Name == "PART_ContentHost" && ring.Name == "Ring");
    }

    static bool IsContentElement(FrameworkElement e)
    {
        if (!e.IsVisible || e.ActualWidth <= 0 || e.ActualHeight <= 0) return false;

        bool hasText = !string.IsNullOrEmpty(GetText(e));
        bool hasName = !string.IsNullOrEmpty(e.Name);
        if (!hasText && !hasName) return false;

        string typeName = e.GetType().Name;
        string[] ignored = { "AdornerLayer", "CaretElement", "ContentPresenter", "border",
                             "PART_ContentHost", "PART_ScrollContentPresenter", "TextBoxView",
                             "WindowBorder", "Path", "Rectangle", "Grid", "StackPanel", "Panel" };
        if (ignored.Contains(typeName)) return false;
        if (e.Name == "AdornerLayer" || e.Name == "CaretElement") return false;

        return true;
    }

    static void Collect(DependencyObject root, List<FrameworkElement> list)
    {
        if (root == null) return;
        var fe = root as FrameworkElement;
        if (fe != null) list.Add(fe);
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++) Collect(VisualTreeHelper.GetChild(root, i), list);
    }

    static bool IsAncestor(FrameworkElement maybe, FrameworkElement child)
    {
        var parent = VisualTreeHelper.GetParent(child);
        while (parent != null)
        {
            if (ReferenceEquals(parent, maybe)) return true;
            parent = VisualTreeHelper.GetParent(parent);
        }
        return false;
    }

    static System.Windows.Rect ToScreenRect(FrameworkElement e, Window win)
    {
        var p = e.TranslatePoint(new Point(0, 0), win);
        return new System.Windows.Rect(p.X, p.Y, e.ActualWidth, e.ActualHeight);
    }

    static string Name(FrameworkElement e)
    {
        if (!string.IsNullOrEmpty(e.Name)) return e.Name;
        string t = e.GetType().Name;
        if (t == "TextBlock") return "TextBlock";
        if (t == "Button") return "Button";
        if (t == "CheckBox") return "CheckBox";
        return t;
    }

    static string GetText(FrameworkElement e)
    {
        var tb = e as TextBlock;
        if (tb != null) return tb.Text ?? "";
        var btn = e as Button;
        if (btn != null) return btn.Content as string ?? "";
        var cb = e as CheckBox;
        if (cb != null) return cb.Content as string ?? "";
        return "";
    }

    static string Trunc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > 44 ? s.Substring(0, 44) + "..." : s;
    }

    static double MeasureWidth(string content) { return MeasureWidth(content, null); }

    static double MeasureWidth(string content, FrameworkElement e)
    {
        try
        {
            FontFamily family = new FontFamily("Microsoft YaHei Light");
            double size = 13;
            FontStyle style = FontStyles.Normal;
            FontWeight weight = FontWeights.Normal;

            var tb = e as TextBlock;
            if (tb != null)
            {
                family = tb.FontFamily; size = tb.FontSize;
                style = tb.FontStyle; weight = tb.FontWeight;
            }
            else if (e != null)
            {
                family = TextElement.GetFontFamily(e);
                size = TextElement.GetFontSize(e);
                style = TextElement.GetFontStyle(e);
                weight = TextElement.GetFontWeight(e);
            }

            var ft = new FormattedText(content, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(family, style, weight, FontStretches.Normal),
                size, Brushes.Black, 1.0);
            return ft.WidthIncludingTrailingWhitespace;
        }
        catch (Exception ex)
        {
            L("  !! 测量失败: " + RootMessage(ex));
            problems++;
            return 0;
        }
    }

    static string RootMessage(Exception e)
    {
        while (e.InnerException != null) e = e.InnerException;
        return e.GetType().Name + ": " + e.Message;
    }

    static void Drain(Window win)
    {
        for (int i = 0; i < 25; i++)
        {
            win.Dispatcher.Invoke(DispatcherPriority.Background, new Action(delegate { }));
            System.Threading.Thread.Sleep(15);
        }
    }
}
