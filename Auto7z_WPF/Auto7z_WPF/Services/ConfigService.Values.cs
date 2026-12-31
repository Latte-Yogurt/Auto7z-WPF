using System;
using System.Collections.Generic;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    public partial class ConfigService
    {
        #region 单值读取与布尔解析
        // 保留空白时仅对 null 回退；其余值先检查空白并去首尾空白，有白名单时再校验。
        private static string GetValue(Dictionary<string, string> values, string key, string defaultValue,
            string[] validValues, bool preserveWhitespace = false)
        {
            string value = values.TryGetValue(key, out string raw) ? raw : null;
            // 密码的首尾空白甚至全空白都是内容，不属于需要归一化的配置文本。
            if (preserveWhitespace) return value ?? defaultValue;
            if (string.IsNullOrWhiteSpace(value)) return defaultValue;

            value = value.Trim();

            if (validValues != null && !Array.Exists(validValues, v => v.Equals(value, StringComparison.OrdinalIgnoreCase)))
            {
                return defaultValue;
            }

            return value;
        }

        private static bool ParseBool(Dictionary<string, string> values, string key, bool defaultValue)
        {
            string value = values.TryGetValue(key, out string raw) ? raw : null;
            if (string.IsNullOrWhiteSpace(value)) return defaultValue;

            // 布尔解析失败时保持默认值而不是当作 false，否则拼错的 true 会静默改掉行为。
            if (bool.TryParse(value.Trim(), out bool result))
            {
                return result;
            }

            return defaultValue;
        }
        #endregion

        #region 格式与枚举解析
        // 无法识别的格式只记一条警告并继续按 7z 处理，配置异常不该阻断启动。
        private static ArchiveFormat ParseFormat(string text)
        {
            ArchiveFormat? parsed = ArchiveFormatMap.Parse(text);
            if (parsed.HasValue) return parsed.Value;

            new LogService().WriteLog(
                EnumText.GetErrorText("Log_UnknownFormat", "配置中的压缩格式无法识别，已按 7z 处理：{0}", "[invalid]"),
                LogService.ErrorLevel.Warning);

            return ArchiveFormat.SevenZip;
        }

        // 校验算法标识：认得出就用规范标识（sha256 / SHA-256 / sha2-256 都归到 sha256），
        // 认不出回落默认。规范化放在这里，配置里同一个算法就只有一种写法。
        private static string ParseChecksumAlgorithm(string text)
        {
            HashAlgorithmInfo info = HashAlgorithms.ByName(text ?? string.Empty);
            return info != null ? info.Id : HashAlgorithms.Default.Id;
        }

        // 运行模式与压缩等级先匹配列出的中英文写法，未命中再交给 EnumText 解析。
        private static RuntimeModePreset ParseRuntimeMode(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return RuntimeModePreset.Balanced;

            switch (text.Trim())
            {
                case "低占用":
                case "低佔用":
                case "Low":
                    return RuntimeModePreset.Low;
                case "高性能":
                case "高效能":
                case "High":
                    return RuntimeModePreset.High;
                case "均衡":
                case "Balanced":
                    return RuntimeModePreset.Balanced;
            }

            return EnumText.ParseRuntimeMode(text);
        }

        private static CompressionLevelPreset ParseCompressionLevel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return CompressionLevelPreset.Normal;

            switch (text.Trim())
            {
                case "存储":
                case "存儲":
                case "Store":
                    return CompressionLevelPreset.Store;
                case "极限":
                case "極限":
                case "Ultra":
                    return CompressionLevelPreset.Ultra;
                case "标准":
                case "標準":
                case "Normal":
                    return CompressionLevelPreset.Normal;
            }

            return EnumText.ParseCompressionLevel(text);
        }
        #endregion

        #region 缺键补齐与默认值
        private static bool FillMissingKeys(Dictionary<string, string> values)
        {
            bool changed = false;
            foreach (var key in _keys)
            {
                if (values.ContainsKey(key.Name)) continue;
                values.Add(key.Name, DefaultValue(key.Name));
                changed = true;
            }
            return changed;
        }

        private static string DefaultValue(string key)
        {
            switch (key)
            {
                case "Language": return LanguageService.ResolveSystemLanguage();
                case "Volume": return "2000";
                case "Format": return "7z";
                case "Password": return string.Empty;
                case "Zstd": return bool.TrueString;
                case "GenerateSHA256": return bool.TrueString;
                case "ChecksumAlgorithm": return HashAlgorithms.Default.Id;
                case "AutoSave": return bool.TrueString;
                case "IsTopMost": return bool.FalseString;
                case "RuntimeMode": return RuntimeModePreset.Balanced.ToString();
                case "OutputPath": return string.Empty;
                case "IsSolidMode": return bool.FalseString;
                case "IsEncFileName": return bool.FalseString;
                case "CompressionLevel": return CompressionLevelPreset.Normal.ToString();
                case "UnzipPassword": return string.Empty;
                case "ErrorLevel": return "Warning";
                case "OperationMode": return OperationMode.Auto.ToString();
                case "ThemeMode": return AppConfig.DefaultThemeMode;
                case "ThemeColor": return AppConfig.DefaultThemeColor;
                default: return string.Empty;
            }
        }
        #endregion
    }
}
