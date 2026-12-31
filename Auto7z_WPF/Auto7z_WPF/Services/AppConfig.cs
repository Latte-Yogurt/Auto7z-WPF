using System;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    public class AppConfig
    {
        #region 可持久化设置

        // 默认值必须与 ConfigService 的兜底同源：配置读不出来时走的是这里，
        // 而正常读取时走的是 ConfigService 的 LanguageService.FallbackLanguage。
        // 两处各自写死一个字符串，迟早会漂移成「读失败就变中文」这类问题。
        public string Language { get; set; } = LanguageService.FallbackLanguage;

        public string Volume { get; set; } = "2000";

        public ArchiveFormat Format { get; set; } = ArchiveFormat.SevenZip;

        public string Password { get; set; } = string.Empty;

        public bool Zstd { get; set; } = true;

        public bool GenerateSHA256 { get; set; } = true;

        // 校验文件的算法标识（sha256 / sha3-256 / blake3 …），对应 HashAlgorithms 的目录项。
        // 存标识而不是显示名：显示名跟语言走，标识不跟。
        //
        // 初值取 HashAlgorithms.Default.Id，不写死字符串：默认算法只在 HashAlgorithms 里定义一次，
        // 这里跟着走，改默认值时不会漏掉本处（HashAlgorithms 不反向依赖 AppConfig，无循环初始化）。
        public string ChecksumAlgorithm { get; set; } = HashAlgorithms.Default.Id;

        public bool AutoSave { get; set; } = true;

        public bool IsTopMost { get; set; } = false;

        // 便携模式不在这里：启动时只探测程序旁的 .config 目录，不要求已有 Auto7z 子目录，
        // 不再是一条可以写进配置、并可能与实际目录自相矛盾的记录（见 AppPaths）。

        public RuntimeModePreset RuntimeMode { get; set; } = RuntimeModePreset.Balanced;

        public string OutputPath { get; set; } = string.Empty;

        public bool IsSolidMode { get; set; } = false;

        public bool IsEncFileName { get; set; } = false;

        public CompressionLevelPreset CompressionLevel { get; set; } = CompressionLevelPreset.Normal;

        public string UnzipPassword { get; set; } = string.Empty;

        // 主窗口标题（x:Name="Auto7zTitle"）上切换出的三种操作模式：自动 / 压缩 / 解压。
        //
        // 早先这里没有这个键：用户在界面上选好模式后重启，标题又回到「自动模式」——
        // 一个天天用的开关每次开机都要重选一次。存枚举名而不是显示名，与
        // RuntimeMode / CompressionLevel 同理（显示名跟语言走，枚举名不跟）。
        public OperationMode OperationMode { get; set; } = OperationMode.Auto;

        // 界面上没有对应控件，只能直接改配置文件；仍放在这一区是因为它会被写回 Auto7z.json。
        public LogService.ErrorLevel ErrorLevel { get; set; } = LogService.ErrorLevel.Warning;

        // 只保存用户选择，不把「自动」当前对应的系统外观或为保证对比度派生的颜色写回。
        internal const string DefaultThemeMode = "Light";
        internal const string DefaultThemeColor = "#1C71D8";

        internal string ThemeMode { get; set; } = DefaultThemeMode;
        internal string ThemeColor { get; set; } = DefaultThemeColor;

        internal static string NormalizeThemeMode(string value)
        {
            string mode = value?.Trim();
            if (string.Equals(mode, "Auto", StringComparison.OrdinalIgnoreCase)) return "Auto";
            if (string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase)) return "Light";
            if (string.Equals(mode, "Dark", StringComparison.OrdinalIgnoreCase)) return "Dark";
            return DefaultThemeMode;
        }

        internal static string NormalizeThemeColor(string value)
        {
            string color = value?.Trim();
            if (color == null || color.Length != 7 || color[0] != '#') return DefaultThemeColor;
            for (int i = 1; i < color.Length; i++)
            {
                if (!Uri.IsHexDigit(color[i])) return DefaultThemeColor;
            }
            return color.ToUpperInvariant();
        }

        #endregion

        #region 运行时状态（不持久化）

        // 只用于分卷判断的输入总大小：BuildCompressConfig 填入，SevenZipService.AppendVolumeSwitch 读取。
        public long TotalSize { get; set; }

        #endregion
    }
}
