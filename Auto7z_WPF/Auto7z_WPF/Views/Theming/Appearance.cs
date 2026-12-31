using System;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Media;

namespace Auto7z_WPF
{
    // 已确认的颜色供辅助窗口共享；调色器的草稿只覆盖主窗和调色窗本身。
    internal static class Appearance
    {
        internal const string DefaultColor = Services.AppConfig.DefaultThemeColor;

        internal static bool IsDark(string mode, bool systemDark)
        {
            return mode == "Dark" || (mode == "Auto" && systemDark);
        }

        // Windows 允许桌面与应用使用不同的明暗模式。「自动」优先跟随当前用户的桌面。
        internal static bool ReadSystemDark()
        {
            try
            {
                const string personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(personalize, writable: false))
                {
                    if (key?.GetValue("SystemUsesLightTheme") is int light && (light == 0 || light == 1))
                        return light == 0;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                ex is System.IO.IOException)
            {
                // 受限账户可能无法读取个性化设置，沿用下面的兼容路径。
            }

            // 没有独立桌面模式的旧系统先读 WinRT 应用背景色，再回退到 WPF 窗口色。
            try
            {
                Type settings = Type.GetType("Windows.UI.ViewManagement.UISettings, Windows, ContentType=WindowsRuntime", false);
                MethodInfo query = settings?.GetMethod("GetColorValue");
                if (query != null)
                {
                    var background = Enum.Parse(query.GetParameters()[0].ParameterType, "Background");
                    var value = query.Invoke(Activator.CreateInstance(settings), new[] { background });
                    Type type = value.GetType();
                    Func<string, byte> channel = key => (byte)(type.GetProperty(key)?.GetValue(value) ??
                        type.GetField(key)?.GetValue(value) ?? throw new MissingMemberException(type.FullName, key));
                    return 299 * channel("R") + 587 * channel("G") + 114 * channel("B") < 128000;
                }
            }
            catch (Exception ex) when (ex is TypeLoadException || ex is System.IO.FileNotFoundException ||
                ex is System.IO.FileLoadException || ex is System.Runtime.InteropServices.COMException ||
                ex is TargetInvocationException || ex is MissingMemberException || ex is NotSupportedException ||
                ex is UnauthorizedAccessException || ex is ArgumentException || ex is MemberAccessException ||
                ex is InvalidCastException || ex is System.Security.SecurityException)
            {
                // 旧版系统或受限宿主没有 UISettings，沿用 WPF 窗口色。
            }
            return Luminance(SystemColors.WindowColor) < 0.18;
        }

        private static double Linear(byte component)
        {
            double value = component / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        private static double Luminance(Color color)
        {
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }

        private static double Ratio(Color x, Color y)
        {
            double a = Luminance(x) + 0.05;
            double b = Luminance(y) + 0.05;
            return Math.Max(a, b) / Math.Min(a, b);
        }

        internal static SolidColorBrush Brush(string hex)
        {
            uint rgb;
            if (hex == null || hex.Length != 7 || hex[0] != '#' ||
                !uint.TryParse(hex.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb))
                return Brush(DefaultColor);
            return Frozen(Color.FromRgb((byte)(rgb >> 16), (byte)((rgb >> 8) & 255), (byte)(rgb & 255)));
        }

        private static SolidColorBrush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        internal static SolidColorBrush TextOn(Color color)
        {
            if (Ratio(color, Colors.White) >= 4.5) return Brushes.White;
            var ink = Brush("#13151A");
            return Ratio(color, ink.Color) >= 4.5 ? ink : Brushes.Black;
        }

        // 校正派生的前景色（含进度条填充），不改用户选定的背景色或保存的 HEX。
        private static SolidColorBrush Legible(Color source, Color background)
        {
            double end = TextOn(background) == Brushes.White ? 255 : 0;
            int low = 0, high = 256;
            Func<byte, int, byte> blend = (value, step) => (byte)Math.Round(value + (end - value) * step / 256);
            Func<int, Color> mix = step => Color.FromRgb(blend(source.R, step), blend(source.G, step), blend(source.B, step));
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (Ratio(mix(mid), background) < 4.55) low = mid + 1;
                else high = mid;
            }
            return Frozen(mix(low));
        }

        private static void Put(ResourceDictionary resources, string key, SolidColorBrush brush)
        {
            if ((resources[key] as SolidColorBrush)?.Color != brush.Color) resources[key] = brush;
        }

        internal static void Apply(Window window, string hex, bool night, bool highContrast)
        {
            ApplyPalette(window.Resources, hex, night, highContrast);
        }

        internal static void ApplyPalette(ResourceDictionary resources, string hex, bool night, bool highContrast)
        {
            SolidColorBrush paper = highContrast ? SystemColors.WindowBrush : night ? Brush("#29292E") : Brushes.White;
            SolidColorBrush ink = highContrast ? SystemColors.WindowTextBrush : Brush(night ? "#FAFAFC" : "#232328");
            SolidColorBrush raised = highContrast ? SystemColors.HighlightBrush : night ? Brush("#50505A") : Brushes.White;
            SolidColorBrush accent = highContrast ? SystemColors.HighlightBrush : Brush(hex);
            // 下拉项用低饱和度底色与勾同时表达选中，不能只依靠颜色。
            byte Tint(byte surface, byte value) => (byte)((surface * 7 + value) / 8);
            var selection = highContrast ? accent : Frozen(Color.FromRgb(
                Tint(paper.Color.R, accent.Color.R), Tint(paper.Color.G, accent.Color.G), Tint(paper.Color.B, accent.Color.B)));
            Put(resources, "Selection", selection);
            Put(resources, "OnSelection", highContrast ? SystemColors.HighlightTextBrush : Legible(accent.Color, selection.Color));
            Put(resources, "Paper", paper);
            // 相比卡片分隔线，外框在浅色主题下更深、深色主题下更亮；高对比度下两者都用系统文字色。
            Put(resources, "WindowOutline", highContrast ? ink : Brush(night ? "#74747F" : "#ACACB7"));
            Put(resources, "Ink", ink);
            Put(resources, "Hint", highContrast ? ink : Brush(night ? "#C4C4CE" : "#5C5C67"));
            var quiet = highContrast ? paper : Brush(night ? "#3A3A42" : "#EDEDF0");
            Put(resources, "Quiet", quiet);
            // 只在填充与轨道难以区分时校正进度色，不改变用户选择的主题色。
            Put(resources, "ProgressFill", highContrast || Ratio(accent.Color, quiet.Color) >= 3
                ? accent : Legible(accent.Color, quiet.Color));
            Put(resources, "Edge", highContrast ? ink : Brush(night ? "#46464E" : "#DEDEE4"));
            Put(resources, "Focus", highContrast ? ink : Brush(night ? "#B2D4FF" : "#1255A5"));
            Put(resources, "Panel", highContrast ? paper : Brush(night ? "#212126" : "#F6F6F8"));
            Put(resources, "Card", highContrast ? paper : night ? Brush("#303036") : Brushes.White);
            Put(resources, "Raised", raised);
            Put(resources, "Accent", accent);
            Put(resources, "OnAccent", highContrast ? SystemColors.HighlightTextBrush : TextOn(accent.Color));
            // 普通图标和选中项的底色不同：高对比主题下不能混用两套系统前景。
            Put(resources, "Link", highContrast ? ink : Legible(accent.Color, raised.Color));
            Put(resources, "OnRaised", highContrast ? SystemColors.HighlightTextBrush : Legible(accent.Color, raised.Color));
            Put(resources, "InvalidInput", highContrast ? paper : Brush(night ? "#64282D" : "#FFE4E1"));
            Put(resources, "ResultFailure", highContrast ? ink : Legible(Brush("#C0392B").Color, paper.Color));
            Put(resources, "ResultWarning", highContrast ? ink : Legible(Brush("#B8860B").Color, paper.Color));
            Put(resources, "ResultSuccess", highContrast ? ink : Legible(Brush("#1E883B").Color, paper.Color));
        }
    }
}
