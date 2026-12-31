using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    public static partial class FileSystemHelper
    {
        #region 产物目录名识别
        private static bool TryGetGeneratedFolderTag(string name, out string tag)
        {
            tag = null;
            if (string.IsNullOrEmpty(name) || name.Length > MaxFolderNameLength) return false;

            // 中段词要按**所有语言**的写法匹配：用户切过语言后，
            // 旧目录用的是旧语言的词，只认当前语言会让它们变成"认不出来"。
            //
            // 用最后一个 `_词_` 定位：源名里恰好含这些字时，取靠后的那个才不会把源名截错。
            int tagIndex = -1;

            foreach (string candidate in AllFolderTags())
            {
                int at = LastTagIndex(name, candidate);
                if (at > tagIndex)
                {
                    tagIndex = at;
                    tag = candidate;
                }
            }

            if (tag == null || tagIndex <= 0) return false;

            // 源名部分至少要有一个字符（下标 0 处就是词的话算不合法）。
            if (tagIndex < 2) return false;

            int hashStart = tagIndex + tag.Length + 1;   // 跳过词后面的那个下划线
            if (hashStart + HashTokenLength != name.Length) return false;

            for (int i = hashStart; i < name.Length; i++)
            {
                if (!IsHashTokenChar(name[i])) return false;
            }

            return true;
        }

        // 取**最后一个** `_词_` 中「词」的起点；不构成 `_词_` 形态时返回 -1。
        //
        // 从后往前认是刻意的：源名自身可能含有同样的词（用户就有一个叫
        // 「备份_解压文件_abc」的文件），取最后一个才不会把源名截错。
        private static int LastTagIndex(string name, string tag)
        {
            string needle = "_" + tag + "_";
            int index = name.LastIndexOf(needle, StringComparison.Ordinal);
            if (index <= 0) return -1;

            // 返回词的起点（跳过前导下划线）。
            return index + 1;
        }

        private static bool IsHashTokenChar(char ch)
        {
            return (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch == '_'
                || ch == '-';
        }
        #endregion
        #region 本地化标签读取与校验
        // 按**当前界面语言**取产物目录名的中段词。
        //
        // 语言从 AppState.CurrentLanguage 取（LanguageService.SwitchLanguage 替换词典并重建缓存后写入），
        // 未知/未设置时回落英文 —— 命名绝不允许失败：建目录是主流程，
        // 为了一个显示用的词把任务搞挂是不划算的。
        private static string CurrentFolderTag(ArchiveTaskKind kind)
        {
            string key = kind == ArchiveTaskKind.Extract ? ExtractTagKey : CompressTagKey;
            string fallback = kind == ArchiveTaskKind.Extract ? FallbackExtractTag : FallbackCompressTag;

            // 当前语言优先；未知语言时用英文词典。
            string language = AppState.CurrentLanguage;
            if (string.IsNullOrWhiteSpace(language) || !IsTagLanguage(language))
            {
                language = _tagLanguages[_tagLanguages.Length - 1];
            }

            // 去掉首尾空白再传给 ReadTag。缓存键保留语言代号的大小写，
            // 资源名则在 ReadTagCore 中转为小写，
            // 所以仅大小写不同的代号可能命中同一份资源但使用不同缓存项。
            string normalized = language.Trim();
            return SafeTag(ReadTag(normalized, key), fallback);
        }

        private static bool IsTagLanguage(string language)
        {
            string trimmed = language.Trim();
            foreach (string known in _tagLanguages)
            {
                if (string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string ReadTag(string language, string key)
        {
            string cacheKey = language + "|" + key;
            lock (_tagCacheLock)
            {
                if (_tagCache.TryGetValue(cacheKey, out string cached)) return cached;
            }

            string value = ReadTagCore(language, key);

            lock (_tagCacheLock)
            {
                _tagCache[cacheKey] = value;
            }
            return value;
        }

        private static string ReadTagCore(string language, string key)
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (var set = new System.Resources.ResourceSet(
                    asm.GetManifestResourceStream(asm.GetName().Name + ".g.resources")))
                {
                    if (set == null) return null;

                    string wanted = "resources/languages/" + language.Trim().ToLowerInvariant() + ".xaml";

                    foreach (DictionaryEntry entry in set)
                    {
                        string name = entry.Key as string;
                        if (name == null || !string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        using (var stream = entry.Value as Stream)
                        {
                            if (stream == null) return null;
                            using (var reader = new StreamReader(stream, Encoding.UTF8))
                            {
                                return ExtractTagValue(reader.ReadToEnd(), key);
                            }
                        }
                    }
                }
            }
            catch
            {
                // 取不到就当这门语言没这个词：由调用方走兜底，不影响其它语言。
            }

            return null;
        }

        // 从词典 xaml 文本里取 `x:Key="key"` 那条的字符串值。
        // 按现有词典中字符串项的写法匹配首个符合条件的片段。
        // 这不是 XML 解析，不会排除注释中恰好匹配的文本。
        private static string ExtractTagValue(string xaml, string key)
        {
            if (string.IsNullOrEmpty(xaml)) return null;

            var match = System.Text.RegularExpressions.Regex.Match(
                xaml,
                "x:Key\\s*=\\s*\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*>(.*?)</",
                System.Text.RegularExpressions.RegexOptions.Singleline);

            if (!match.Success) return null;

            string value = match.Groups[1].Value.Trim();
            return value.Length == 0 ? null : value;
        }

        // 词里出现下划线会破坏 `<源名>_<词>_<哈希>` 的三段结构，也会让 LastTagIndex
        // 定位错位；出现路径分隔符会直接把一个目录名变成两级路径。
        // 取不到词或含上述字符时改用兜底词；这里不做完整的文件名校验。
        private static string SafeTag(string candidate, string fallback)
        {
            if (IsUsableTag(candidate)) return candidate;
            return IsUsableTag(fallback) ? fallback : "compressed";
        }

        private static bool IsUsableTag(string tag)
        {
            return !string.IsNullOrEmpty(tag)
                && tag.IndexOf('_') < 0
                && tag.IndexOf('\\') < 0
                && tag.IndexOf('/') < 0;
        }

        private static string[] AllFolderTags()
        {
            string[] cached = _allFolderTagsCache;
            if (cached != null) return cached;

            var seen = new HashSet<string>(StringComparer.Ordinal);

            // 先放内置兜底，保证语言资源整体不可用时仍能认出自己建过的英文名目录。
            seen.Add(FallbackCompressTag);
            seen.Add(FallbackExtractTag);

            foreach (string language in _tagLanguages)
            {
                foreach (string key in new[] { CompressTagKey, ExtractTagKey })
                {
                    string text = ReadTag(language, key);
                    if (IsUsableTag(text)) seen.Add(text);
                }
            }

            // 匹配不依赖顺序；直接复制集合，不额外排序。
            var result = new string[seen.Count];
            seen.CopyTo(result);
            _allFolderTagsCache = result;
            return result;
        }
        #endregion
        #region 名称净化
        /// <summary>
        /// 把字符串截到不超过 <paramref name="maxLength"/> 个码元；切点大于 1 时避开末尾的高代理。
        ///
        /// 为什么不能直接用 <c>Substring</c>：它按 UTF-16 码元切，而 emoji 与扩展平面汉字
        /// 占两个码元（一对高低代理）。在中间切开得到的**不是**「短一点的字符串」，
        /// 而是一个含孤立代理的非法序列，可能影响路径显示或后续查找。
        /// 因此切点大于 1 时，宁可少留一个码元。
        /// 上限仅为 1 时不执行这一步回退。
        /// </summary>
        private static string TruncateWithoutSplittingSurrogates(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (maxLength <= 0) return string.Empty;
            if (value.Length <= maxLength) return value;

            int cut = maxLength;

            // 切口前一个码元是高代理且切点大于 1 时，退一格，
            // 使跨越切口的代理对整体留在被舍弃的部分。
            if (char.IsHighSurrogate(value[cut - 1]) && cut > 1) cut--;

            return value.Substring(0, cut);
        }

        // 把「用户给的名字」变成可以安全嵌进目录名的片段。
        //
        // 处理的是 Windows 文件名的硬约束，不是审美：
        //   · 非法字符（\ / : * ? " < > | 与控制字符）→ 下划线，否则建目录直接失败；
        //   · 路径分隔符尤其危险：留着它会把一个目录名变成两级路径；
        //   · 先去掉源名片段首尾空白及尾部的点和空格，再交给调用方拼接；
        //   · 不做全角与半角转换。
        private static string SanitizeFolderSourceName(string sourceName)
        {
            if (string.IsNullOrWhiteSpace(sourceName)) return string.Empty;

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(sourceName.Length);

            for (int i = 0; i < sourceName.Length; i++)
            {
                char ch = sourceName[i];

                // 低于空格的控制字符用下划线替换，避免不可见字符干扰路径比较。
                if (ch < ' ') { sb.Append('_'); continue; }
                if (Array.IndexOf(invalid, ch) >= 0) { sb.Append('_'); continue; }

                sb.Append(ch);
            }

            // Windows 不允许文件名以点或空格结尾；
            // 另外「.」「..」是目录穿越字面量，无论如何都不能原样落进名字里。
            string result = sb.ToString().Trim().TrimEnd('.', ' ');
            if (result == "." || result == "..") return string.Empty;

            return result;
        }
        #endregion
    }
}
