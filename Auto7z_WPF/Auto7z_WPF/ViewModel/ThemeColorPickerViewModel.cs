using System;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Media;

namespace Auto7z_WPF
{
    internal sealed class ThemeColorPickerViewModel : ObservableObject
    {
        private readonly Action<string> _preview;
        private string _hexText;
        private bool _isValid;
        private Color _sampleColor;
        private Color _hueColor;

        internal event Action<bool> RequestClose;
        internal event Action ChannelsChanged;

        public ICommand ApplyCommand { get; }
        public ICommand CancelCommand { get; }
        public Color OriginalColor { get; }
        public Color SampleColor => _sampleColor;
        public Color HueColor => _hueColor;
        public bool IsValid => _isValid;

        internal double Hue { get; private set; } = 212;
        internal double Saturation { get; private set; }
        internal double Value { get; private set; }
        internal string Current { get; private set; }

        // 编辑时保留原文；无效或未输完的值不覆盖上一个有效色，也不发送预览。
        public string HexText
        {
            get => _hexText;
            set
            {
                if (!SetProperty(ref _hexText, value)) return;
                Color color;
                if (!TryReadHex(value, out color))
                {
                    SetProperty(ref _isValid, false, nameof(IsValid));
                    return;
                }
                ReadChannels(color);
                UpdateColor(color);
            }
        }

        internal ThemeColorPickerViewModel(string initial, Action<string> preview)
        {
            Color original;
            if (!TryReadHex(initial, out original))
                TryReadHex(Services.AppConfig.DefaultThemeColor, out original);
            OriginalColor = original;
            ReadChannels(original);
            UpdateColor(original);
            NormalizeHex();
            // Owner 尚未设置，初始化不能向主窗推送预览。
            _preview = preview;

            // RelayCommand 不发 CanExecuteChanged，按钮的即时禁用由 IsValid 绑定负责。
            ApplyCommand = new RelayCommand<object>(_ =>
            {
                if (IsValid) RequestClose?.Invoke(true);
            }, _ => IsValid);
            CancelCommand = new RelayCommand<object>(_ => RequestClose?.Invoke(false));
        }

        internal void NormalizeHex()
        {
            // 只更新文本，不从量化后的 RGB 反算 HSV，避免拖动时标记跳动。
            if (IsValid) SetProperty(ref _hexText, Current, nameof(HexText));
        }

        internal void SelectHue(double fraction)
        {
            Hue = Clamp(fraction) * 360;
            UpdateFromChannels();
        }

        internal void SelectPlane(double saturation, double value)
        {
            Saturation = Clamp(saturation);
            Value = Clamp(value);
            UpdateFromChannels();
        }

        internal void MoveHue(int direction, bool coarse)
        {
            Hue = Math.Max(0, Math.Min(360, Hue + direction * (coarse ? 10 : 1)));
            UpdateFromChannels();
        }

        internal void MovePlane(int dx, int dy, bool coarse)
        {
            double step = coarse ? 0.1 : 0.01;
            SelectPlane(Saturation + dx * step, Value + dy * step);
        }

        private void UpdateFromChannels()
        {
            UpdateColor(FromHsv(Hue, Saturation, Value));
            NormalizeHex();
        }

        private void UpdateColor(Color color)
        {
            SetProperty(ref _isValid, true, nameof(IsValid));
            SetProperty(ref _hueColor, FromHsv(Hue, 1, 1), nameof(HueColor));
            // 灰阶时移动色相条仍要移动标记，但无需重复刷新整个主窗。
            ChannelsChanged?.Invoke();
            if (!SetProperty(ref _sampleColor, color, nameof(SampleColor))) return;
            Current = string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
            _preview?.Invoke(Current);
        }

        private static bool TryReadHex(string text, out Color color)
        {
            color = default(Color);
            if (string.IsNullOrEmpty(text)) return false;
            int start = text[0] == '#' ? 1 : 0;
            if (text.Length != start + 6) return false;
            for (int i = start; i < text.Length; i++)
                if (!Uri.IsHexDigit(text[i])) return false;

            int rgb = int.Parse(text.Substring(start), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            color = Color.FromRgb((byte)(rgb >> 16), (byte)((rgb >> 8) & 255), (byte)(rgb & 255));
            return true;
        }

        private void ReadChannels(Color color)
        {
            double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
            Value = Math.Max(r, Math.Max(g, b));
            double range = Value - Math.Min(r, Math.Min(g, b));
            Saturation = Value == 0 ? 0 : range / Value;
            if (range == 0) return;
            double sector = Value == r ? (g - b) / range
                          : Value == g ? 2 + (b - r) / range
                                       : 4 + (r - g) / range;
            Hue = (sector * 60 + 360) % 360;
        }

        private static double Clamp(double value)
        {
            return Math.Min(1, Math.Max(0, value));
        }

        private static byte Channel(double value)
        {
            return (byte)Math.Round(255 * Clamp(value));
        }

        private static Color FromHsv(double hue, double saturation, double value)
        {
            double h = hue % 360 / 60;
            double chroma = saturation * value;
            double min = value - chroma;
            double middle = min + chroma * (1 - Math.Abs(h % 2 - 1));
            byte v = Channel(value), x = Channel(middle), m = Channel(min);
            switch ((int)h)
            {
                case 0: return Color.FromRgb(v, x, m);
                case 1: return Color.FromRgb(x, v, m);
                case 2: return Color.FromRgb(m, v, x);
                case 3: return Color.FromRgb(m, x, v);
                case 4: return Color.FromRgb(x, m, v);
                default: return Color.FromRgb(v, m, x);
            }
        }
    }
}
