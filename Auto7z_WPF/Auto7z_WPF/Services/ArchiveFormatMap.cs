using System;
using System.IO;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 压缩格式与命令行文本之间的换算，以及按文件头识别压缩包类型。
    /// </summary>
    public static class ArchiveFormatMap
    {
        #region 格式换算
        public static string ToSwitchValue(ArchiveFormat format)
        {
            // 只有这三种能作为输出格式：-t 开关写死 7z/zip/tar 时就这么多，
            // gz/bz2/xz/zst/rar 之类要配置字典与附加参数，不在本程序的输出范围里。
            switch (format)
            {
                case ArchiveFormat.Zip: return "zip";
                case ArchiveFormat.Tar: return "tar";
                case ArchiveFormat.SevenZip:
                default: return "7z";
            }
        }

        public static string ToExtension(ArchiveFormat format)
        {
            return "." + ToSwitchValue(format);
        }

        /// <summary>把配置里读到的格式文本还原成枚举，无法识别返回 null。</summary>
        public static ArchiveFormat? Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            switch (text.Trim().ToLowerInvariant())
            {
                case "7z": return ArchiveFormat.SevenZip;
                case "zip": return ArchiveFormat.Zip;
                case "tar": return ArchiveFormat.Tar;
                default: return null;
            }
        }
        // 长、短后缀共用一套规则，避免任务状态、解压命令和中间文件名各认一组格式。
        internal static bool TryGetCompressedTar(string logicalPath, out string format, out string innerName)
        {
            format = null;
            innerName = null;
            if (string.IsNullOrWhiteSpace(logicalPath)) return false;

            string name = Path.GetFileName(logicalPath);
            string extension = Path.GetExtension(name).ToLowerInvariant();
            switch (extension)
            {
                case ".zst": case ".tzst": format = "Tar+Zstd"; break;
                case ".gz": case ".tgz": format = "Tar+Gzip"; break;
                case ".bz2": case ".tbz2": format = "Tar+Bzip2"; break;
                case ".xz": case ".txz": format = "Tar+Xz"; break;
                default: return false;
            }

            string stem = name.Substring(0, name.Length - extension.Length);
            if (extension[1] == 't') innerName = stem + ".tar";
            else if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) innerName = stem;
            else
            {
                format = null;
                return false;
            }
            return true;
        }

        #endregion

        #region 魔数识别
        /// <summary>按文件头判断压缩包类型，无法识别返回 null。</summary>
        public static string DetectByMagic(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;

            try
            {
                // 共享读：文件可能正被别的程序占用，独占打开会在这里误判成「不是压缩包」。
                using (var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    return ReadMagic(fs);
            }
            catch
            {
                // 兼容解压入口：读不到时仍允许调用方退回扩展名。
                return null;
            }
        }

        // 恢复直接传入已核对身份、固定为只读共享的文件。读错向上抛，不能混作无签名。
        internal static string ReadMagic(FileStream fs)
        {
            // tar 的 ustar 位于偏移 257；短读必须续读，不能把提前 EOF 当普通文件头。
            var header = new byte[262];
            int length = (int)Math.Min(fs.Length, header.Length);
            int read = 0;
            while (read < length)
            {
                int count = fs.Read(header, read, length - read);
                if (count == 0) throw new EndOfStreamException();
                read += count;
            }

            if (read >= 6 && header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC && header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C)
                return "7z";

            if (read >= 7 && header[0] == 0x52 && header[1] == 0x61 && header[2] == 0x72 && header[3] == 0x21 && header[4] == 0x1A && header[5] == 0x07
                && (header[6] == 0 || (read >= 8 && header[6] == 1 && header[7] == 0)))
                return "rar";

            if (read >= 4 && header[0] == 0x50 && header[1] == 0x4B
                && ((header[2] == 0x03 && header[3] == 0x04) || (header[2] == 0x05 && header[3] == 0x06)
                    || (header[2] == 0x07 && header[3] == 0x08)))
                return "zip";

            if (read >= 2 && header[0] == 0x1F && header[1] == 0x8B)
                return "gz";

            // BZh 后必须是块大小标记 1–9，不能把 BZhello 等普通文本当作归档。
            if (read >= 4 && header[0] == 0x42 && header[1] == 0x5A && header[2] == 0x68
                && header[3] >= '1' && header[3] <= '9')
                return "bz2";

            if (read >= 6 && header[0] == 0xFD && header[1] == 0x37 && header[2] == 0x7A && header[3] == 0x58 && header[4] == 0x5A && header[5] == 0)
                return "xz";

            if (read >= 4 && header[0] == 0x28 && header[1] == 0xB5 && header[2] == 0x2F && header[3] == 0xFD)
                return "zst";

            if (read >= 4 && header[0] == 0x4D && header[1] == 0x53 && header[2] == 0x43 && header[3] == 0x46)
                return "cab";

            // WIM 的签名是 MSWIM 加三个零字节；仅检查 MSWI 会误解压普通文本。
            if (read >= 8 && header[0] == 0x4D && header[1] == 0x53 && header[2] == 0x57 && header[3] == 0x49
                && header[4] == 0x4D && header[5] == 0 && header[6] == 0 && header[7] == 0)
                return "wim";

            if (read >= 262 && header[257] == 0x75 && header[258] == 0x73 && header[259] == 0x74 && header[260] == 0x61 && header[261] == 0x72)
                return "tar";

            return null;
        }
        #endregion
    }
}
