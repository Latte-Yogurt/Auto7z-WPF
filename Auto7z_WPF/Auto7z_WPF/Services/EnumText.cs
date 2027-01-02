using System;
using System.Collections.Generic;
using System.Windows;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 枚举与资源文案之间的双向映射，界面文本一律经此取用，换语言后各处保持一致。
    /// </summary>
    public static class EnumText
    {
        #region 文案缓存
        // 后台压缩线程也要取文案，而 ResourceDictionary 只能在其所属 UI 线程访问，
        // 因此把字符串拷进只读字典，供任意线程安全读取。
        private static volatile IReadOnlyDictionary<string, string> _textCache;

        private const string RuntimeModeLowKey = "RuntimeMode_Low";
        private const string RuntimeModeBalancedKey = "RuntimeMode_Balanced";
        private const string RuntimeModeHighKey = "RuntimeMode_High";

        private const string LevelStoreKey = "Level_Store";
        private const string LevelNormalKey = "Level_Normal";
        private const string LevelUltraKey = "Level_Ultra";

        // 每次切换语言整体重建而不是增量合并，避免旧语言的残留键继续生效；
        // 只收录非空字符串，样式与模板不进缓存。
        public static void RebuildTextCache(ResourceDictionary dictionary)
        {
            // 资源键大小写固定，用 Ordinal 比较既快又不会因区域性规则误匹配。
            var cache = new Dictionary<string, string>(StringComparer.Ordinal);

            if (dictionary != null)
            {
                foreach (object key in dictionary.Keys)
                {
                    if (key is string name && !string.IsNullOrEmpty(name))
                    {
                        var value = dictionary[name] as string;
                        if (!string.IsNullOrEmpty(value)) cache[name] = value;
                    }
                }
            }

            // 整体换缓存：先赋新值再返回，读方拿到的要么是旧语言整套、要么是新语言整套，
            // 不会读到两种语言混在一起的中间态。
            _textCache = cache;
        }

        #endregion
        #region 资源查询与格式化
        // 缓存未命中时再查应用资源，最后原样返回调用方给的兜底文本，可能为空。
        public static string GetResourceText(string key, string fallback)
        {
            var cache = _textCache;
            if (!string.IsNullOrEmpty(key) && cache != null && cache.TryGetValue(key, out var cached))
            {
                if (!string.IsNullOrEmpty(cached)) return cached;
            }

            try
            {
                // Application.Current 在非 UI 线程或未启动的宿主里不可用，查不到就按兜底处理。
                var app = Application.Current;
                if (app != null)
                {
                    // TryFindResource 在键不存在时返回 null 而不抛异常，正适合这种逐级回退的查找。
                    var value = app.TryFindResource(key) as string;
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }
            catch
            {
                // 资源系统不可用时退回默认文本
            }
            return fallback;
        }

        /// <summary>
        /// 取文案并按 <paramref name="arg"/> 格式化；占位符与参数不匹配时退回原文。
        ///
        /// 与 <see cref="GetErrorText"/> 是同一实现，保留两个名字只是为了调用点的语义可读性
        /// （错误文案用 GetErrorText、普通文案用这个）。实现委托过去，避免两处各改一半。
        /// </summary>
        public static string GetFormattedText(string key, string fallback, params object[] arg)
        {
            return GetErrorText(key, fallback, arg);
        }

        internal static string GetVersionedTitle()
        {
            string title = GetResourceText("AboutTitle", string.Empty);
            Version version = typeof(EnumText).Assembly.GetName().Version;
            return version == null ? title : GetFormattedText("AboutVersionFormat", title, title, version.ToString(3));
        }

        /// <summary>
        /// 取文案并按 <paramref name="arg"/> 格式化；<paramref name="arg"/> 为空或格式化失败时退回原文。
        ///
        /// 这是本类**唯一**的格式化实现，<see cref="GetFormattedText"/> 委托到这里。
        /// 格式化失败不抛异常：文案问题不该让界面崩掉。
        /// </summary>
        public static string GetErrorText(string key, string fallback, params object[] arg)
        {
            string text = GetResourceText(key, fallback);
            if (string.IsNullOrEmpty(text)) return text;

            if (arg == null || arg.Length == 0) return text;

            try
            {
                return string.Format(text, arg);
            }
            catch
            {
                return text;
            }
        }


        #endregion
        #region 预设枚举文案
        // 资源键集中成常量，正向取文案与反向解析共用同一套键，避免两边写错对不上。
        public static string GetRuntimeModeKey(RuntimeModePreset mode)
        {
            switch (mode)
            {
                case RuntimeModePreset.Low: return RuntimeModeLowKey;
                case RuntimeModePreset.High: return RuntimeModeHighKey;
                case RuntimeModePreset.Balanced:
                default: return RuntimeModeBalancedKey;
            }
        }

        // 资源缺失时退回枚举名，至少还能看出当前模式。
        public static string ToText(RuntimeModePreset mode)
        {
            return GetResourceText(GetRuntimeModeKey(mode), mode.ToString());
        }

        // 先认枚举名，兼容旧配置与英文环境；再按当前语言显示文本反查；都失败才回落默认值。
        public static RuntimeModePreset ParseRuntimeMode(string text)
        {
            // 非标志预设只接受单值；TryParse 会把逗号分隔的名称按位或成另一个已定义值。
            if (!string.IsNullOrWhiteSpace(text) && text.IndexOf(',') < 0)
            {
                // Enum.TryParse 会把任意数字当成有效枚举，必须再用 IsDefined 拦掉未定义值。
                if (Enum.TryParse(text.Trim(), true, out RuntimeModePreset parsed) && Enum.IsDefined(typeof(RuntimeModePreset), parsed))
                    return parsed;

                if (string.Equals(text.Trim(), ToText(RuntimeModePreset.Low), StringComparison.Ordinal)) return RuntimeModePreset.Low;
                if (string.Equals(text.Trim(), ToText(RuntimeModePreset.High), StringComparison.Ordinal)) return RuntimeModePreset.High;
                if (string.Equals(text.Trim(), ToText(RuntimeModePreset.Balanced), StringComparison.Ordinal)) return RuntimeModePreset.Balanced;
            }
            return RuntimeModePreset.Balanced;
        }


        public static string GetCompressionLevelKey(CompressionLevelPreset level)
        {
            switch (level)
            {
                case CompressionLevelPreset.Store: return LevelStoreKey;
                case CompressionLevelPreset.Ultra: return LevelUltraKey;
                case CompressionLevelPreset.Normal:
                default: return LevelNormalKey;
            }
        }

        public static string ToText(CompressionLevelPreset level)
        {
            return GetResourceText(GetCompressionLevelKey(level), level.ToString());
        }

        // 压缩等级同样先认枚举名，再按当前语言的显示文本反查。
        public static CompressionLevelPreset ParseCompressionLevel(string text)
        {
            if (!string.IsNullOrWhiteSpace(text) && text.IndexOf(',') < 0)
            {
                if (Enum.TryParse(text.Trim(), true, out CompressionLevelPreset parsed) && Enum.IsDefined(typeof(CompressionLevelPreset), parsed))
                    return parsed;

                if (string.Equals(text.Trim(), ToText(CompressionLevelPreset.Store), StringComparison.Ordinal)) return CompressionLevelPreset.Store;
                if (string.Equals(text.Trim(), ToText(CompressionLevelPreset.Ultra), StringComparison.Ordinal)) return CompressionLevelPreset.Ultra;
                if (string.Equals(text.Trim(), ToText(CompressionLevelPreset.Normal), StringComparison.Ordinal)) return CompressionLevelPreset.Normal;
            }
            return CompressionLevelPreset.Normal;
        }


        #endregion
        #region 格式与操作模式文案
        public static string GetOperationModeKey(OperationMode mode)
        {
            switch (mode)
            {
                case OperationMode.Zip: return "ZipModeText";
                case OperationMode.UnZip: return "UnZipModeText";
                case OperationMode.Auto:
                default: return "AutoModeText";
            }
        }

        // 兜底文案用英文，资源缺失时仍能提示用户拖放。
        public static string ToText(OperationMode mode)
        {
            string fallback;
            switch (mode)
            {
                case OperationMode.Zip: fallback = "Drag & Drop to Compress"; break;
                case OperationMode.UnZip: fallback = "Drag & Drop to Decompress"; break;
                case OperationMode.Auto:
                default: fallback = "Drag & Drop to Compress/Decompress"; break;
            }
            return GetResourceText(GetOperationModeKey(mode), fallback);
        }


        #endregion
    }
}
