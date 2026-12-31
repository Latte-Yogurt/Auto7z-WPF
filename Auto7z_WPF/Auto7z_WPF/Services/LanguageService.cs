using System;
using System.Linq;
using System.Reflection;
using System.Windows;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 语言资源的加载与切换，支持的语言固定三种，未知语言一律回落到英文。
    /// </summary>
    public class LanguageService
    {
        #region 语言资源与清单
        // 用路径片段识别语言字典，切换时只移除这些，其他合并字典不受影响。
        private const string LanguagesFolder = "languages/";

        // 语言代号必须与 Resources/Languages 下的文件名一致，改这里要同步资源文件。
        private static readonly string[] _supportedLanguages = { "zh-CN", "zh-TW", "en-US" };

        public const string FallbackLanguage = "en-US";

        private readonly string _assemblyName;

        private Uri _appResourceBase;

        // pack:// URI 首次构造依赖 WPF 的 PackUriHelper，未启动 WPF 的宿主会抛 UriFormatException，
        // 因此延迟到真正需要时再建，失败就留空。
        private Uri AppResourceBase
        {
            get
            {
                if (_appResourceBase != null) return _appResourceBase;

                try
                {
                    _appResourceBase = new Uri($"pack://application:,,,/{_assemblyName};component/", UriKind.Absolute);
                }
                catch
                {
                    _appResourceBase = null;
                }

                return _appResourceBase;
            }
        }

        #endregion
        public event EventHandler LanguageChanged;

        // 语言词典属于整个应用，不属于发起切换的实例。绑定到 VM 的组合文案
        // 与 DynamicResource 同步刷新；弱订阅不持有已经关闭的窗口。
        private sealed class ResourceUpdates
        {
            public event EventHandler<EventArgs> Changed;
            internal void Notify() => Changed?.Invoke(this, EventArgs.Empty);
        }

        private static readonly ResourceUpdates _updates = new ResourceUpdates();

        internal static void ObserveResources(EventHandler<EventArgs> handler)
        {
            WeakEventManager<ResourceUpdates, EventArgs>.AddHandler(_updates, nameof(ResourceUpdates.Changed), handler);
        }

        public LanguageService()
        {
            _assemblyName = Assembly.GetExecutingAssembly().GetName().Name;
        }

        #region 系统语言与切换
        public static bool IsSupported(string languageCode)
        {
            return !string.IsNullOrWhiteSpace(languageCode)
                && Array.Exists(_supportedLanguages, l => l.Equals(languageCode.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        // 返回副本，避免调用方改到内部数组导致白名单失效。
        public static string[] GetSupportedLanguages()
        {
            return (string[])_supportedLanguages.Clone();
        }

        // 先精确匹配支持列表；中文再按 Hant、TW、HK 判断简繁，其余语言回落英文。
        public static string ResolveSystemLanguage()
        {
            string cultureName = System.Globalization.CultureInfo.CurrentUICulture.Name;
            if (string.IsNullOrWhiteSpace(cultureName)) return FallbackLanguage;

            foreach (string supported in _supportedLanguages)
            {
                if (supported.Equals(cultureName, StringComparison.OrdinalIgnoreCase)) return supported;
            }

            if (cultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                bool isTraditional = cultureName.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0
                    || cultureName.IndexOf("TW", StringComparison.OrdinalIgnoreCase) >= 0
                    || cultureName.IndexOf("HK", StringComparison.OrdinalIgnoreCase) >= 0;

                return isTraditional ? "zh-TW" : "zh-CN";
            }

            return FallbackLanguage;
        }

        // 先摘掉旧的语言字典再挂新的，否则同一个资源键会因加载顺序不同而随机生效。
        public void SwitchLanguage(string languageCode)
        {
            // 先归一化，再检查 IsSupported，最后使用处理后的值加载词典。
            //
            // 早先的写法只在 IsSupported 内部 Trim 之后比较，而 IsSupported 返回 true 时
            // 外面的 languageCode **原样未动** —— 于是传 " zh-CN " 会通过校验，
            // 接着拼出 "Resources/Languages/ zh-CN .xaml" 这个不存在的 URI，
            // 异常被下面的 catch 吞掉，界面语言静默停在旧值。
            // 这里直接处理传入的空白和大小写差异，不依赖调用方预先清理。
            string normalized = Normalize(languageCode);

            if (!IsSupported(normalized))
            {
                normalized = FallbackLanguage;
            }

            // 先加载新词典；加载失败不动旧词典，替换途中出错则记录错误，不保证回滚。
            bool replaced = false;
            try
            {
                var newDict = LoadLanguageDictionary(normalized);
                var merged = Application.Current.Resources.MergedDictionaries;

                foreach (var dict in merged.Where(IsLanguageDictionary).ToList())
                {
                    merged.Remove(dict);
                }

                merged.Add(newDict);

                // 缓存不重建的话，后台线程仍会读到上一个语言的文案。
                EnumText.RebuildTextCache(newDict);

                AppState.CurrentLanguage = normalized;
                replaced = true;
            }
            catch (Exception ex)
            {
                new LogService().WriteLog(
                    EnumText.GetErrorText("Log_LanguageSwitchFailed",
                        "切换语言失败（{0}）：{1}", languageCode, ex.Message),
                    LogService.ErrorLevel.Error);
            }

            if (replaced) _updates.Notify();
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 空白回退到默认语言，已支持的代号统一为白名单写法，其余仅去首尾空白。
        ///
        /// 为什么需要归到白名单的写法而不只是 Trim：资源文件名是
        /// <c>Resources/Languages/zh-CN.xaml</c>，Windows 上大小写不敏感但
        /// pack:// URI 解析在部分宿主里区分大小写；统一成白名单里的那份最省心，
        /// 也让 <see cref="AppState.CurrentLanguage"/> 里存的值始终可比对。
        /// </summary>
        internal static string Normalize(string languageCode)
        {
            if (string.IsNullOrWhiteSpace(languageCode)) return FallbackLanguage;

            string trimmed = languageCode.Trim();
            foreach (string supported in _supportedLanguages)
            {
                if (supported.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) return supported;
            }

            return trimmed;
        }

        #endregion
        #region 语言字典加载
        // 先用相对 URI 让 WPF 从当前程序集解析；宿主未启动 WPF 时这一步会失败，
        // 才用 pack:// 绝对地址兜底。
        internal ResourceDictionary LoadLanguageDictionary(string languageCode)
        {
            try
            {
                return new ResourceDictionary
                {
                    Source = new Uri($"Resources/Languages/{languageCode}.xaml", UriKind.Relative)
                };
            }
            catch
            {
                Uri baseUri = AppResourceBase;
                // 没有可用的程序集基址就说明两种方式都行不通，把原始异常抛给上层记录。
                if (baseUri == null) throw;

                return new ResourceDictionary
                {
                    Source = new Uri(baseUri, $"Resources/Languages/{languageCode}.xaml")
                };
            }
        }

        // 按路径片段判断而不是比较完整 URI，相对地址与 pack:// 两种来源都能识别。
        private static bool IsLanguageDictionary(ResourceDictionary dict)
        {
            var source = dict?.Source?.OriginalString;
            if (string.IsNullOrWhiteSpace(source)) return false;

            return source.Replace('\\', '/').ToLowerInvariant().Contains(LanguagesFolder);
        }
        #endregion
    }
}
