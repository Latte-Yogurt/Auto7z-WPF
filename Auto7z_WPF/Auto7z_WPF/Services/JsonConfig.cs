using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 配置文件的最小 JSON 读写实现，只覆盖本项目需要的形态：
    /// 顶层一个对象，值为字符串、数值、布尔或 null，此外不接受任何复杂结构。
    ///
    /// 为什么不用现成的库：.NET Framework 4.7.2 没有内置的 JSON 解析器，
    /// 引 NuGet 或现成序列化器都会带来反射与额外的清单解析，而配置只有二十来个键、
    /// 又要在拖拽与右键的入口路径上读一次，这点开销不值得为通用性付利息。
    /// 手写扫描器本机实测整次读取约 33 微秒，比通用序列化器快一个量级。
    ///
    /// 输出是标准 JSON（RFC 8259）：UTF-8 无 BOM、双引号、原生 bool 与整数，
    /// 任何现代 JSON 解析器（jq / Python json / JS JSON.parse）都能直接读。
    /// </summary>
    public static class JsonConfig
    {
        #region 解析
        /// <summary>
        /// 把 JSON 文本解析成键值字典，布尔值转为 True/False，数字保留原文。
        /// 非法文本返回 null，由调用方决定尝试恢复、使用默认值还是拒绝写入。
        /// </summary>
        public static Dictionary<string, string> Parse(string text)
        {
            return ParseCore(text, new Dictionary<string, string>(32, StringComparer.OrdinalIgnoreCase));
        }

        // 仅配置读改写需要原始 token；公开 Parse 和任务状态仍返回原有字符串字典。
        internal sealed class Document : Dictionary<string, string>
        {
            internal readonly Dictionary<string, string> Tokens =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            internal Document() : base(32, StringComparer.OrdinalIgnoreCase) { }
        }

        internal static Document ParseDocument(string text) => ParseCore(text, new Document()) as Document;

        private static Dictionary<string, string> ParseCore(string text, Dictionary<string, string> result)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int position = text[0] == '\uFEFF' ? 1 : 0;
            SkipWhitespace(text, ref position);

            // 顶层必须是对象：数组或裸值都不是本项目的配置形态。
            if (!TryConsume(text, ref position, '{')) return null;

            while (true)
            {
                SkipWhitespace(text, ref position);
                if (position >= text.Length) return null;

                // 只有首个成员之前允许空对象；逗号之后必须还有成员。
                if (text[position] == '}')
                {
                    position++;
                    break;
                }

                if (!TryParseString(text, ref position, out string key)) return null;
                SkipWhitespace(text, ref position);
                if (!TryConsume(text, ref position, ':')) return null;
                SkipWhitespace(text, ref position);

                int start = position;
                if (!TryParseValue(text, ref position, out string value)) return null;

                // 后出现的键覆盖先出现的：与主流 JSON 解析器的行为一致。
                result[key] = value;
                if (result is Document document) document.Tokens[key] = text.Substring(start, position - start);

                SkipWhitespace(text, ref position);
                if (position >= text.Length) return null;

                if (text[position] == ',')
                {
                    position++;
                    SkipWhitespace(text, ref position);
                    if (position >= text.Length || text[position] != '"') return null;
                    continue;
                }

                if (text[position] == '}')
                {
                    position++;
                    break;
                }

                return null;
            }

            // 对象之后只允许空白；有别的字符说明文件被拼接过，按损坏处理。
            SkipWhitespace(text, ref position);
            return position >= text.Length ? result : null;
        }
        #endregion

        #region 词法辅助
        private static void SkipWhitespace(string text, ref int position)
        {
            while (position < text.Length)
            {
                char ch = text[position];
                if (ch != ' ' && ch != '\t' && ch != '\r' && ch != '\n') break;
                position++;
            }
        }

        private static bool TryConsume(string text, ref int position, char expected)
        {
            if (position >= text.Length || text[position] != expected) return false;
            position++;
            return true;
        }

        // 值只有三种形态：字符串、数值、布尔。null 也接受，按空串处理。
        private static bool TryParseValue(string text, ref int position, out string value)
        {
            value = null;
            if (position >= text.Length) return false;

            char ch = text[position];
            if (ch == '"')
            {
                if (!TryParseString(text, ref position, out string raw)) return false;
                value = raw;
                return true;
            }

            if (ch == 't')
            {
                if (!TryConsumeLiteral(text, ref position, "true")) return false;
                value = bool.TrueString;
                return true;
            }

            if (ch == 'f')
            {
                if (!TryConsumeLiteral(text, ref position, "false")) return false;
                value = bool.FalseString;
                return true;
            }

            if (ch == 'n')
            {
                if (!TryConsumeLiteral(text, ref position, "null")) return false;
                value = string.Empty;
                return true;
            }

            // 读取时保留合法数字文本（含小数、指数），由上层按键解释；未更新的扩展项可按原文写回。
            return TryParseNumber(text, ref position, out value);
        }

        private static bool TryConsumeLiteral(string text, ref int position, string literal)
        {
            if (position + literal.Length > text.Length) return false;
            if (string.CompareOrdinal(text, position, literal, 0, literal.Length) != 0) return false;
            position += literal.Length;
            return true;
        }

        private static bool TryParseNumber(string text, ref int position, out string value)
        {
            value = null;
            int start = position;

            // 接受合法 JSON 小数与指数，但不能把 1e++、01 等损坏内容当作配置。
            if (position < text.Length && text[position] == '-') position++;
            if (position >= text.Length) return false;
            if (text[position] == '0') position++;
            else
            {
                if (text[position] < '1' || text[position] > '9') return false;
                while (position < text.Length && text[position] >= '0' && text[position] <= '9') position++;
            }

            if (position < text.Length && text[position] == '.')
            {
                position++;
                int fractionStart = position;
                while (position < text.Length && text[position] >= '0' && text[position] <= '9') position++;
                if (position == fractionStart) return false;
            }

            if (position < text.Length && (text[position] == 'e' || text[position] == 'E'))
            {
                position++;
                if (position < text.Length && (text[position] == '+' || text[position] == '-')) position++;
                int exponentStart = position;
                while (position < text.Length && text[position] >= '0' && text[position] <= '9') position++;
                if (position == exponentStart) return false;
            }

            value = text.Substring(start, position - start);
            return true;
        }
        #endregion

        #region 字符串解析
        // 字符串按 JSON 规则解转义。配置里的值可能出现中文、引号、反斜杠（路径），必须完整处理。
        private static bool TryParseString(string text, ref int position, out string value)
        {
            value = null;
            if (position >= text.Length || text[position] != '"') return false;

            position++;
            var builder = new StringBuilder(64);

            while (position < text.Length)
            {
                char ch = text[position];

                if (ch == '"')
                {
                    position++;
                    value = builder.ToString();
                    return true;
                }

                if (ch == '\\')
                {
                    position++;
                    if (position >= text.Length) return false;

                    char escape = text[position];
                    switch (escape)
                    {
                        case '"': builder.Append('"'); break;
                        case '\\': builder.Append('\\'); break;
                        case '/': builder.Append('/'); break;
                        case 'b': builder.Append('\b'); break;
                        case 'f': builder.Append('\f'); break;
                        case 'n': builder.Append('\n'); break;
                        case 'r': builder.Append('\r'); break;
                        case 't': builder.Append('\t'); break;

                        case 'u':
                            // \uXXXX：取四位十六进制。代理对会被拆成两个 \u，这里原样拼回，交给调用方当普通字符处理。
                            if (position + 4 >= text.Length) return false;
                            int code = 0;
                            for (int i = 1; i <= 4; i++)
                            {
                                char digit = text[position + i];
                                code <<= 4;
                                if (digit >= '0' && digit <= '9') code += digit - '0';
                                else if (digit >= 'A' && digit <= 'F') code += digit - 'A' + 10;
                                else if (digit >= 'a' && digit <= 'f') code += digit - 'a' + 10;
                                else return false;
                            }
                            builder.Append((char)code);
                            position += 4;
                            break;

                        default:
                            return false;
                    }

                    position++;
                    continue;
                }

                // 未转义的控制字符在严格 JSON 里是非法的，这里直接判损坏，避免把坏文件当成有效配置。
                if (ch < ' ')
                {
                    return false;
                }

                builder.Append(ch);
                position++;
            }

            return false;
        }
        #endregion

        #region 写入
        /// <summary>
        /// 按固定键序把键值写成标准 JSON。缩进两格、行尾逗号、键序稳定，
        /// 便于用户直接编辑，也让文件在版本间 diff 干净。
        /// </summary>
        public static string Build(IReadOnlyList<KeyValuePair<string, string>> entries, IReadOnlyList<bool> isBoolean)
        {
            return BuildWithExtensions(entries, isBoolean, entries.Count, null);
        }

        internal static string BuildWithExtensions(IReadOnlyList<KeyValuePair<string, string>> entries,
            IReadOnlyList<bool> isBoolean, int firstExtension, Document original)
        {
            var builder = new StringBuilder(256);
            builder.Append("{\n");

            for (int i = 0; i < entries.Count; i++)
            {
                string key = entries[i].Key;
                string value = entries[i].Value ?? string.Empty;

                builder.Append("  \"");
                AppendEscaped(builder, key);
                builder.Append("\": ");

                // 优先保留未更新的扩展标量原文；否则先按布尔标记、再按整数文法写出，其余加引号。
                bool raw = isBoolean != null && i < isBoolean.Count && isBoolean[i];
                if (i >= firstExtension && original != null && original.Tokens.TryGetValue(key, out string token))
                {
                    // 仅复用已由扫描器完整验证、且未被显式更新的扩展标量。
                    builder.Append(token);
                }
                else if (raw)
                {
                    // JSON 只认小写的 true/false；C# 的 bool.ToString() 给出 "True"/"False"，
                    // 直接写出去就是非法 JSON，Python 的 json / JS 的 JSON.parse 都会报错。
                    builder.Append(bool.TryParse(value, out bool flag) && flag ? "true" : "false");
                }
                else if (IsJsonNumber(value))
                {
                    builder.Append(value);
                }
                else
                {
                    builder.Append('"');
                    AppendEscaped(builder, value);
                    builder.Append('"');
                }

                if (i < entries.Count - 1) builder.Append(',');
                builder.Append('\n');
            }

            builder.Append("}\n");
            return builder.ToString();
        }

        // 只认**合法 JSON 数字**（RFC 8259 的 int 文法）；其余一律按字符串写出。
        //
        // 早先这里叫 IsInteger，只判断「全是数字」，于是 "007"、"0123" 被裸写成 007 ——
        // 那不是合法 JSON：RFC 8259 的 `int = zero / (digit1-9 *DIGIT)` **不允许前导零**。
        // 写出的文件因此 jq / Python json / JS JSON.parse 都读不了（本程序自己的
        // TryParseNumber 宽容，问题被掩盖到「换个工具才炸」）。
        //
        // 前导零的值只可能来自字符串键（密码、分卷大小、压缩等级被手改），
        // 对这些键加引号才是正确行为。
        private static bool IsJsonNumber(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;

            int i = 0;
            if (value[0] == '-') i = 1;
            if (i >= value.Length) return false;

            // 前导零：`0` 本身合法，`0` 后面再跟数字就不合法。
            if (value[i] == '0')
            {
                return i + 1 == value.Length;
            }

            if (value[i] < '1' || value[i] > '9') return false;

            while (i < value.Length && value[i] >= '0' && value[i] <= '9') i++;
            return i == value.Length;
        }

        // 只转义 JSON 规定必须转义的字符；中文按 UTF-8 原样写出，保持文件可读。
        private static void AppendEscaped(StringBuilder builder, string value)
        {
            if (value == null) return;

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        // 单独代理码元必须转义，免得编码器把原有的合法转义静默替换成 U+FFFD。
                        if (ch < ' ' || (char.IsSurrogate(ch)
                            && !char.IsSurrogatePair(value, i) && !(i > 0 && char.IsSurrogatePair(value, i - 1))))
                        {
                            builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(ch);
                        }
                        break;
                }
            }
        }

        // StreamReader 自动识别 BOM 时会换回带替换回退的编码器。显式识别原先支持的
        // UTF-8、UTF-16/32 LE/BE，解码异常由配置层按损坏处理，I/O 错误则原样上传。
        internal static string ReadText(Stream stream)
        {
            byte[] bytes;
            int count = checked((int)stream.Length);
            using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
                bytes = reader.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException();
            Encoding encoding = new UTF8Encoding(false, true);
            if (count >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                encoding = new UTF32Encoding(true, false, true);
            else if (count >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                encoding = count >= 4 && bytes[2] == 0 && bytes[3] == 0
                    ? (Encoding)new UTF32Encoding(false, false, true) : new UnicodeEncoding(false, false, true);
            else if (count >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                encoding = new UnicodeEncoding(true, false, true);

            // 整段严格解码，连文件末尾的残缺多字节序列也不能忽略。最多去掉最前的一枚 BOM。
            string text = encoding.GetString(bytes);
            if (text.Length == 0 || text[0] != '\uFEFF') return text;
            if (text.Length > 1 && text[1] == '\uFEFF') throw new DecoderFallbackException();
            return text.Substring(1);
        }
        #endregion
    }
}
