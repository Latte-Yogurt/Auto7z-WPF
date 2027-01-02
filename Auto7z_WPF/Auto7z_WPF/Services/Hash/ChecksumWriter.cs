using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Auto7z_WPF.Services
{
    internal enum ChecksumFailure
    {
        ReadOnly, Conflict, DuplicateNames, Identity, InvalidPath, UnsafeManifest, UnsafeInput
    }

    // 只标记自有异常。保留 API 的异常类型、消息和参数名，由展示层按当前语言解释原因。
    internal static class ChecksumErrors
    {
        private const string ReasonKey = "Auto7z_WPF.ChecksumFailure";

        internal static T Mark<T>(T error, ChecksumFailure reason) where T : Exception
        {
            error.Data[ReasonKey] = reason;
            return error;
        }

        internal static ChecksumFailure? GetReason(Exception error)
        {
            return error.Data[ReasonKey] as ChecksumFailure?;
        }
    }

    /// <summary>
    /// 校验文本的格式化和写入。ToHex 生成小写十六进制，
    /// FormatLine 按「值 + 空格 + * + 文件名」组行，路径由调用方剥除。
    /// </summary>
    public static class ChecksumWriter
    {
        private static readonly char[] _hexLower = "0123456789abcdef".ToCharArray();

        /// <summary>字节数组转小写十六进制串。</summary>
        public static string ToHex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;

            var chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = _hexLower[b >> 4];
                chars[i * 2 + 1] = _hexLower[b & 0x0F];
            }
            return new string(chars);
        }

        /// <summary>
        /// 生成一行标准格式的校验文本。文件名本身以 * 开头时前面加下划线，
        /// 避免和 sha256sum 的引导符混淆。
        /// </summary>
        public static string FormatLine(string hex, string fileName)
        {
            string name = fileName ?? string.Empty;
            if (name.StartsWith("*", StringComparison.Ordinal)) name = "_" + name;

            return string.Format("{0} *{1}", hex, name);
        }

        /// <summary>
        /// 把一批行写出。默认 UTF-8 无 BOM：GBK 遇到非中文字符集的文件名会产生乱码/丢字，
        /// 而 BOM 会让不少校验解析软件把首行哈希当成无效内容。
        /// 不替换只读目标；取消后不回滚已完成的替换。
        /// </summary>
        public static void Write(string path, IEnumerable<string> lines, Encoding encoding = null)
        {
            WriteCancellable(path, lines, encoding, CancellationToken.None);
        }

        internal static void WriteCancellable(string path, IEnumerable<string> lines, Encoding encoding,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path) || lines == null) return;

            // 原子写入：先写同目录临时文件，完整落盘后再替换目标。
            //
            // 直接 new StreamWriter(path, false, ...) 会先把目标截断再写：一旦中途抛异常
            // （磁盘满、进程被结束、句柄被占用），旧的校验清单已经被毁，新的又不完整 ——
            // 两头都没有可用清单。这里沿用 TaskStateService 已有的那套原子写法。
            //
            // 取父目录**必须**走长路径安全版：Path.GetDirectoryName 在 .NET Framework 上
            // 不看长路径开关，路径一旦超过 260 字符就直接抛 PathTooLongException，
            // 于是「目录名放宽之后 .sha256 生不出来」—— 详见 FileSystemHelper 里那段说明。
            string directory = FileSystemHelper.GetDirectoryNameLongPathSafe(Path.GetFullPath(path));
            string tempPath = BuildTempPath(directory, Path.GetFileName(path));
            bool ownsTemp = false;
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemp = true;
                    using (var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(false)))
                    {
                        foreach (string line in lines)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteLine(line);
                        }
                        writer.Flush();
                        stream.Flush(true);
                    }
                }

                if (File.Exists(path))
                {
                    FileAttributes attributes = File.GetAttributes(path);
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        throw ChecksumErrors.Mark(
                            new UnauthorizedAccessException("校验清单为只读，未替换原文件。"),
                            ChecksumFailure.ReadOnly);
                    File.SetAttributes(tempPath, attributes);
                    // 提交线：发布后不检查取消、不回滚。
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(tempPath, path);
                }
                ownsTemp = false;
            }
            finally
            {
                // 只回收本次独占创建且尚未发布的临时件，不按最终名称删除。
                try
                {
                    if (ownsTemp) File.Delete(tempPath);
                }
                catch
                {
                    // 临时件回收失败不应掩盖原来的写入异常或取消。
                }
            }
        }

        /// <summary>
        /// 为原子写生成同目录临时路径，长度不越组件上限。
        ///
        /// 不能简单拼 `名字 + ".tmp" + 8 位 guid`：校验清单名本身可以是
        /// 「255 − 若干字符」那么长（归档名已按组件上限截过），再拼 12 个字符
        /// 就让**临时文件**先越界 —— 于是目标文件名合法、写入却抛
        /// PathTooLongException，这也是「.sha256 生不出来」的一种可能原因。
        /// 这里把被拼接后的总长压回上限内，前缀按需让位。
        /// </summary>
        private static string BuildTempPath(string directory, string fileName)
        {
            string suffix = ".tmp" + Guid.NewGuid().ToString("N").Substring(0, 8);

            // 至少留 1 个字符给名字主体，否则退化成目录下的裸 ".tmpXXXXXXXX"。
            int room = FileSystemHelper.MaxPathComponentLength - suffix.Length;
            if (room < 1) room = 1;

            if (fileName.Length > room)
            {
                int cut = room;
                if (char.IsHighSurrogate(fileName[cut - 1]) && cut > 1) cut--;
                fileName = fileName.Substring(0, cut);
            }

            return Path.Combine(directory, fileName + suffix);
        }
    }
}
