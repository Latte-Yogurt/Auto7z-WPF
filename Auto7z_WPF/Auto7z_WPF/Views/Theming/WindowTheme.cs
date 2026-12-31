using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Auto7z_WPF
{
    // 辅助窗共享同一份已确认的画刷，不依赖 Owner（外壳模式甚至没有主窗）。
    // 只在当前 UI 线程使用；不保存窗口引用，也不改 App 的语言字典。
    internal sealed class WindowTheme
    {
        [ThreadStatic] private static WindowTheme _current;
        private static WindowTheme Current => _current ?? (_current = new WindowTheme());
        private readonly ResourceDictionary _palette = new ResourceDictionary();
        private string _mode = Services.AppConfig.DefaultThemeMode;
        private string _color = Appearance.DefaultColor;

        internal static void Publish(string mode, string color, bool dark)
        {
            var theme = Current;
            theme._mode = mode;
            theme._color = color;
            Appearance.ApplyPalette(theme._palette, color, dark, SystemParameters.HighContrast);
        }

        private void Refresh()
        {
            bool dark = Appearance.IsDark(_mode, _mode == "Auto" && Appearance.ReadSystemDark());
            Appearance.ApplyPalette(_palette, _color, dark, SystemParameters.HighContrast);
        }

        internal static void Attach(Window window)
        {
            var theme = Current;
            if (theme._palette.Count == 0) theme.Refresh();
            window.Resources.MergedDictionaries.Add(theme._palette);
            WatchSystem(window, theme.Refresh);
        }

        // 系统广播先交给 WPF 更新 SystemParameters；同一轮只刷新一次。
        internal static void WatchSystem(Window window, Action refresh)
        {
            HwndSource source = null;
            bool pending = false;
            IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
            {
                const int WM_SETTINGCHANGE = 0x001A, WM_SYSCOLORCHANGE = 0x0015, WM_THEMECHANGED = 0x031A;
                if (!pending && !window.Dispatcher.HasShutdownStarted &&
                    (message == WM_SETTINGCHANGE || message == WM_THEMECHANGED || message == WM_SYSCOLORCHANGE))
                {
                    pending = true;
                    window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        pending = false;
                        if (source != null && !source.IsDisposed) refresh();
                    }));
                }
                return IntPtr.Zero;
            }

            window.SourceInitialized += (s, e) =>
            {
                source = PresentationSource.FromVisual(window) as HwndSource;
                source?.AddHook(OnMessage);
            };
            window.Closed += (s, e) =>
            {
                if (source != null && !source.IsDisposed) source.RemoveHook(OnMessage);
                source = null;
            };
        }
    }
}
