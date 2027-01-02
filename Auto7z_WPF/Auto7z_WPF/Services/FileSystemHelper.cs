using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Auto7z_WPF.Models;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 路径与目录的容错工具；分卷探测允许调用方通过取消令牌中止。
    /// </summary>
    public static partial class FileSystemHelper
    {
        // 进程内自增序号补足时间戳精度，区分同一 tick 内的种子。
        private static long _folderNameCounter;

        #region 原生目录遍历声明
        // 与 Win32 的 WIN32_FIND_DATAW 逐字段对应，字段顺序不能改；
        // 只用到属性、大小与文件名，其余字段保留占位以维持正确的偏移。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow;
            public uint ftCreationTimeHigh;
            public uint ftLastAccessTimeLow;
            public uint ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow;
            public uint ftLastWriteTimeHigh;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;

        // 迁移、归档收据和任务清理共用的 Win32 句柄契约：打开链接本身，按句柄标记删除。
        internal const uint FileFlagOpenReparsePoint = 0x00200000;
        internal const uint OpenExisting = 3;
        internal const uint GenericRead = 0x80000000;
        internal const uint DeleteAccess = 0x00010000;
        internal const int FileDispositionInfo = 4;
        internal const int ErrorSharingViolation = 32;
        internal const int ErrorLockViolation = 33;

        // FindNextFile 正常遍历到末尾时 GetLastError 就是这个值。
        // 任何别的值都说明枚举是被错误中断的（I/O 故障、目录在遍历途中被删），
        // 此时剩余条目根本没被读出来 —— 不能当成「遍历正常结束」。
        private const int ERROR_NO_MORE_FILES = 18;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileW(string fileName, out WIN32_FIND_DATAW findFileData);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextFileW(IntPtr findHandle, out WIN32_FIND_DATAW findFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr findHandle);
        #endregion

        #region 路径规范化与校验
        /// <summary>
        /// 取父目录，长路径安全。
        ///
        /// **为什么不能直接用 <see cref="Path.GetDirectoryName"/>.**
        /// .NET Framework 的 <c>Path.GetDirectoryName</c> 内部走
        /// <c>Path.NormalizePath</c>，它**根本不看** AppContext 的长路径开关，
        /// 只要入参超过 260 个字符就直接抛 <see cref="PathTooLongException"/>。
        /// 于是产品会出现「一半能、一半不能」的怪状：
        ///   7z.exe 能写 300+ 字符的路径（manifest 的 longPathAware 生效），
        ///   而写校验清单前先算一次父目录就炸了，用户看到「压缩完成」却没有 `.sha256`。
        ///
        /// 绕法来自同一个 API 自己的行为：带 <c>\\?\</c> 前缀的路径它会**跳过**规范化
        /// （前缀已表明是完整的 NT 路径，不需要再展开短名或解析相对段），
        /// 于是不再触发那条长度检查。取完再把前缀去掉，调用方拿到的仍是普通路径。
        ///
        /// 短路径仍走原 API：保持「末尾分隔符被去掉」「盘符根返回 null」这些既有语义，
        /// 不为了长路径把常见情况的行为也改掉。
        /// </summary>
        public static string GetDirectoryNameLongPathSafe(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            // 无根路径不加扩展前缀：`\\?\` 只对完整路径有意义。
            // IsPathRooted 仅判断是否有根，带盘符的相对路径也可能通过。
            // 调用方应先取得完整路径；无根输入在这里单独处理，
            // 若无法取到父目录就返回 null，与根目录一致。
            if (!Path.IsPathRooted(path))
            {
                try
                {
                    return Path.GetDirectoryName(path);
                }
                catch
                {
                    return null;
                }
            }

            // 短路径：原样委托，语义与改动前完全一致。
            if (path.Length < LongPathThreshold) return Path.GetDirectoryName(path);

            string extended = ToExtendedPath(path);
            try
            {
                string parent = Path.GetDirectoryName(extended);
                return parent == null ? null : FromExtendedPath(parent);
            }
            catch
            {
                // 真取不到时返回 null：调用方一律把 null 当作「没有父目录」，
                // 与 Path.GetDirectoryName 对根目录的返回值一致。
                return null;
            }
        }

        /// <summary>
        /// 会被 .NET Framework 的路径规范化拒绝的长度阈值。
        ///
        /// 取 250 而不是 260：规范化过程中可能补上盘符、去掉 <c>..</c> 段，
        /// 结果比入参更长；提前一点走扩展前缀，免得刚好卡在边界上偶发失败。
        /// </summary>
        private const int LongPathThreshold = 250;

        private const string ExtendedPathPrefix = @"\\?\";

        private const string ExtendedUncPrefix = @"\\?\UNC\";

        /// <summary>
        /// 把普通路径转成 <c>\\?\</c> 形式，已是扩展形式则原样返回。
        ///
        /// UNC（<c>\\server\share</c>）必须转成 <c>\\?\UNC\server\share</c> ——
        /// 直接拼 <c>\\?\</c> 会得到 <c>\\?\\\server\share</c>，那是个非法路径。
        /// </summary>
        private static string ToExtendedPath(string path)
        {
            if (path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal)) return path;

            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return ExtendedUncPrefix + path.Substring(2);
            }

            return ExtendedPathPrefix + path;
        }

        /// <summary>把 <c>\\?\</c> 形式转回普通路径；不是扩展形式则原样返回。</summary>
        private static string FromExtendedPath(string path)
        {
            if (path.StartsWith(ExtendedUncPrefix, StringComparison.Ordinal))
            {
                return @"\\" + path.Substring(ExtendedUncPrefix.Length);
            }

            if (path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
            {
                string plain = path.Substring(ExtendedPathPrefix.Length);

                // **盘符根要补回末尾分隔符。** 实测：GetDirectoryName(@"\\?\C:\a")
                // 返回 `\\?\C:`（没有结尾反斜杠），脱掉前缀就成了 `C:` ——
                // 而 `C:` 在 Win32 里的意思是「C 盘的当前目录」，不是根。
                // 调用方（逐级向上的重解析点检查）会因此去查一个完全不相干的位置。
                if (IsDriveRoot(plain)) return plain + Path.DirectorySeparatorChar;

                return plain;
            }

            return path;
        }

        #endregion
        #region 路径合法性校验
        /// <summary>是否是 <c>X:</c> 这种「盘符 + 冒号、没有分隔符」的残缺根形式。</summary>
        private static bool IsDriveRoot(string path)
        {
            return path.Length == 2
                && path[1] == ':'
                && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'));
        }

        // 去掉成对双引号及其外侧空白；没有成对引号时将原路径交给 Path 解析。
        public static string NormalizeDirectoryPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            string value = path;
            string quoted = path.Trim();
            if (quoted.Length >= 2 && quoted[0] == '"' && quoted[quoted.Length - 1] == '"')
                value = quoted.Substring(1, quoted.Length - 2);
            if (value.Length == 0) return string.Empty;

            try
            {
                // 解析成绝对路径，后续比较与拼接不受当前工作目录影响。
                return Path.GetFullPath(value);
            }
            catch
            {
                return value;
            }
        }

        // 输出路径可以是已存在的文件或目录；两者都不存在就判为无效，不替用户创建目录。
        public static bool TryValidateOutputPath(string outputPath, out string outDirectory)
        {
            outDirectory = null;

            // 未填输出路径视为合法，由调用方回落到默认目录。
            if (string.IsNullOrWhiteSpace(outputPath)) return true;

            string candidate = NormalizeDirectoryPath(outputPath);
            if (string.IsNullOrWhiteSpace(candidate)) return true;

            try
            {
                if (File.Exists(candidate))
                {
                    string dir = Path.GetDirectoryName(candidate);
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
                    outDirectory = dir;
                    return true;
                }

                if (Directory.Exists(candidate))
                {
                    outDirectory = candidate;
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsExistingFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                return File.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 判断 <paramref name="path"/> 是否落在 <paramref name="directory"/> 之内（含该目录本身）。
        ///
        /// **这是纯字符串判断，不碰文件系统。** 名字与其他语言的 Contains 类函数一致，
        /// 但语义严格限定为「规范化后的路径字符串是否以该目录为前缀」。
        ///
        /// 它<see langword="不"/>解析重解析点 —— `Path.GetFullPath` 只做规范化，
        /// 不会把 Junction / SymbolicLink 展开成真实目标。因此
        /// **绝不能拿它当「实际位置」的判据**去做删除或写入的边界检查：
        /// `Logs` 若是指向 `D:\ExternalData` 的联接，一条位于 `Logs\old.log` 的路径
        /// 在字符串上确实在日志目录内，但 `File.Delete` 会穿过联接到外部磁盘。
        /// 这类用途必须走 <see cref="IsWithinFilesystemBoundary"/>。
        ///
        /// 三个必须注意的点：
        /// 1. 双方都要先 GetFullPath，否则 "C:\a\b\..\c" 与 "C:\a\c" 会被当成不同路径；
        /// 2. 前缀比较必须补一个分隔符，否则 "C:\data" 会把 "C:\database" 认作子目录；
        /// 3. 比较用 OrdinalIgnoreCase：Windows 路径不区分大小写。
        /// </summary>
        public static bool IsUnderDirectory(string path, string directory)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory)) return false;
            if (ContainsBoundaryUnsafeCharacters(path) || ContainsBoundaryUnsafeCharacters(directory)) return false;

            try
            {
                string fullPath = Path.GetFullPath(path);
                string fullRoot = Path.GetFullPath(directory);

                // 目录本身也算「在其内」：两侧的尾部分隔符可能不同，
                // 不单独判等的话，补完分隔符的前缀永远比 "C:\a\b" 多一个字符而匹配不上。
                // 先用 TrimEnd 统一两侧形态，再补一个分隔符做前缀比较。
                string trimmedRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        trimmedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // 前缀比较必须带分隔符，否则 "C:\data" 会把 "C:\database" 认作子目录。
                // 根路径（"C:\"）TrimEnd 之后只剩 "C:"，补回分隔符正好是 "C:\"。
                string prefix = trimmedRoot + Path.DirectorySeparatorChar;
                return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // 路径规范化失败时按「不在其内」处理：
                // 边界校验只能往保守的方向失败，放行等于让它形同不存在。
                return false;
            }
        }

        private static bool ContainsBoundaryUnsafeCharacters(string path)
        {
            // 扩展路径前缀中的问号不是通配符；其后的路径仍须逐字符检查。
            int start = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? 4 : 0;
            for (int i = start; i < path.Length; i++)
            {
                char c = path[i];
                if (c < 0x20 || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return true;
            }
            return false;
        }

        #endregion
        #region 文件系统边界判定
        /// <summary>
        /// **写盘 / 删除前的实际文件系统边界校验**：字符串在目录内，且路径上
        /// 没有任何一个现存层级是重解析点（Junction / SymbolicLink / MountPoint）。
        ///
        /// 为什么必须与 <see cref="IsUnderDirectory"/> 分开，而不是直接改那个函数：
        /// 那个函数只比较规范化后的路径，不逐级检查文件属性；路径解析失败时返回 false，
        /// 已经有别的语义依赖它（输出目录自包含判断等）。
        /// 把 I/O 塞进去会让它在只读介质、网络路径、权限不足时表现变得不可预测，
        /// 而调用方根本没预期一个「路径字符串比较」会去做 20 次 GetFileAttributes。
        ///
        /// **两个函数的关系**：凡是要**穿透路径去删/写**的地方，用这个；
        /// 只关心「字符串上在不在里面」的地方，用 <see cref="IsUnderDirectory"/>。
        /// 本程序里前者是日志清理、临时文件清理、配置文件落盘 —— 都已改走这里。
        ///
        /// 路径比较不通过或祖先检查报告风险、抛错时返回 false。取父目录返回空值的边界见下文。
        /// 删除与写入不可逆，宁可拒绝一次合法操作，也不能放过一次越界。
        /// </summary>
        /// <param name="path">待检查的路径（文件或目录）。</param>
        /// <param name="directory">允许的根目录。</param>
        /// <returns>确认落在边界内返回 true。</returns>
        public static bool IsWithinFilesystemBoundary(string path, string directory)
        {
            // 第一层：纯字符串包含。不通过就不必碰文件系统。
            if (!IsUnderDirectory(path, directory)) return false;

            try
            {
                // 第二层：**每一个现存祖先**都不能是重解析点。
                //
                // 只查路径最后一段是不够的：`.config` 是联接、`Auto7z` 不是链接时，
                // 最后一段通过、实际位置却在别的磁盘上。必须逐级向上。
                return !HasReparsePointAncestor(path);
            }
            catch
            {
                // 探测本身失败（路径半路被删、权限不足）→ 无法确认 → 拒绝。
                return false;
            }
        }

        #endregion
        #region 重解析点检测
        /// <summary>
        /// 从 <paramref name="path"/> 向上遍历**每一个现存祖先**（含自身），
        /// 判断其中是否有重解析点。
        ///
        /// **不存在的那几层要跳过，不能停。**（2026-11-23 修复）
        ///
        /// 早先的写法是「遇到第一个不存在的层级就 return false」，理由写在注释里：
        /// 「再往上都是本来就不存在的路径段，删除与写入都不会碰到它们」。
        /// 这个推理是错的，而且错在最要紧的那一类调用上：
        ///
        ///     D:\config-holder       ← Junction 指向 E:\real-config
        ///        \Auto7z
        ///           \Auto7z.json    ← 尚不存在（正要写入）
        ///
        /// 遍历从 `Auto7z.json` 开始：它不存在 → 那一层的存在性检查为假 →
        /// **立刻 return false**，根本没走到上一层的 `config-holder`。
        /// 于是「父目录是联接」这个事实被完全漏掉。
        ///
        /// 实测确认（2026-11-23）：对上述路径，本方法与搬迁类里的同名方法
        /// **都返回 False（放行）**，而它们的文档注释都声称会检查每一个现存祖先。
        ///
        /// 而「待写目标尚不存在」恰恰是**写入**路径的常态 —— 配置文件第一次落盘时
        /// 它就是不存在的。所以这个缺陷不是边角，它让写入侧的前置校验整条失效。
        ///
        /// 正确做法：不存在的层级**跳过继续向上**。新建一个文件时，数据写在哪里
        /// 由**最近的现存祖先**决定，那个祖先是不是链接才是关键。
        ///
        /// 代价：路径整条都不存在时会一路走到盘符根，多几次属性查询。
        /// 这条路径只在写盘与删除前调用，不在热路径上。
        /// </summary>
        /// <param name="path">完整路径。</param>
        /// <returns>发现重解析点或属性等检查报告风险时返回 true；取父目录返回空值时停止上溯。</returns>
        public static bool HasReparsePointAncestor(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;

            string current;
            try
            {
                current = Path.GetFullPath(path);
            }
            catch
            {
                return true;
            }

            while (!string.IsNullOrEmpty(current))
            {
                // 每一层都问一次。ExistsAsReparsePoint 的三态语义已经覆盖了
                // 「不存在→false」与「无法确认→true」，这里不需要再判存在性 ——
                // 早先那句额外的存在性检查正是缺陷的来源。
                if (ExistsAsReparsePoint(current)) return true;

                // 向上取父目录走长路径辅助方法。早先直接调用 Path.GetDirectoryName，
                // 遇到长路径异常时曾按「无法确认」处理，导致调用方拒绝删除。
                // 当前辅助方法也可能把取父失败转换为 null，以下分支不区分它与根。
                // 症状是「产物目录里始终躺着一个删不掉的 .auto7z-owner」，
                // 而且只在目录名接近上限时出现，极难联想到路径长度。
                string parent = GetDirectoryNameLongPathSafe(current);

                // 取不到父目录（包括已到根）或路径不再变化，结束检查。
                if (string.IsNullOrEmpty(parent) ||
                    string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                current = parent;
            }

            return false;
        }

        /// <summary>
        /// 路径是否「存在且是重解析点」，**无法确认时按不安全处理**。
        ///
        /// 三种情况：
        /// 1. 确认不存在 → false（删除不存在的东西什么都不会发生）
        /// 2. 存在且是链接 → true
        /// 3. **无法确认**（无权限、IO 异常）→ true（拒绝）
        ///
        /// 参与的是不可逆操作的守卫，fail-open 方向是错的。
        /// </summary>
        /// <param name="path">待检查的路径。</param>
        /// <returns>存在且是重解析点（或无法确认）时返回 true。</returns>
        public static bool ExistsAsReparsePoint(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;

            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (FileNotFoundException)
            {
                // 确认不存在。
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                // 父目录都不存在。
                return false;
            }
            catch
            {
                // 无法确认 —— 按不安全处理。
                return true;
            }
        }

        #endregion
        #region 目录探测与写入探针
        // 只写本次独占新建的探针。重名或缺少删除权限均失败；异常退出也随句柄关闭删除，不再按名删除。
        public static bool IsDirectoryWritable(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return false;

            try
            {
                string probePath = Path.Combine(directoryPath, "Auto7z_" + Path.GetRandomFileName() + ".tmp");
                using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.DeleteOnClose))
                {
                    stream.WriteByte(0);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion
        #region 目录体积统计与文件枚举
        public static long GetSizeInBytes(string path)
        {
            return GetSizeInBytesDetailed(path, out _);
        }

        /// <summary>完整统计；无效输入或元数据读取失败可返回 -1，目录枚举失败（包括根目录）另计漏读。</summary>
        public static long GetSizeInBytesDetailed(string path, out int skippedDirectoryCount)
        {
            SizeProbeResult result = GetSizeForVolume(path, long.MaxValue, CancellationToken.None);
            skippedDirectoryCount = result.SkippedDirectories;
            return result.Bytes;
        }

        /// <summary>
        /// 分卷只关心是否严格超过剩余字节数。超出时返回剩余量 + 1（至多 long.MaxValue），
        /// 不再打开后续目录。主动提前结束不算漏读；此前已发现的漏读仍会返回。
        /// </summary>
        internal static SizeProbeResult GetSizeForVolume(string path, long remainingBytes, CancellationToken token)
        {
            if (remainingBytes < 0) throw new ArgumentOutOfRangeException(nameof(remainingBytes));
            token.ThrowIfCancellationRequested();
            var unreadable = new SizeProbeResult { Bytes = -1 };
            if (string.IsNullOrWhiteSpace(path)) return unreadable;

            try
            {
                // FileInfo 的属性和长度共享同一份元数据；不存在时 Attributes 可能为 -1。
                var info = new FileInfo(path);
                FileAttributes attributes = info.Attributes;
                token.ThrowIfCancellationRequested();
                if (attributes == (FileAttributes)(-1)) return unreadable;
                if ((attributes & FileAttributes.ReparsePoint) != 0) return new SizeProbeResult();
                if ((attributes & FileAttributes.Directory) != 0)
                    return ScanDirectory(path, remainingBytes, token, null, null, null);

                long length = info.Length;
                return new SizeProbeResult { Bytes = length > remainingBytes ? remainingBytes + 1 : length };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                || ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                token.ThrowIfCancellationRequested();
                return unreadable;
            }
        }

        /// <summary>完整枚举路径和大小；根目录缺失、打开失败、枚举中断都记为漏读。</summary>
        public static void EnumerateFilesWithSizesDetailed(string rootPath, out List<string> files,
            out List<long> sizes, out List<string> skippedDirectories)
        {
            EnumerateFilesWithSizesDetailed(rootPath, out files, out sizes, out skippedDirectories, CancellationToken.None);
        }

        internal static void EnumerateFilesWithSizesDetailed(string rootPath, out List<string> files,
            out List<long> sizes, out List<string> skippedDirectories, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            files = new List<string>();
            sizes = new List<long>();
            skippedDirectories = new List<string>();
            if (string.IsNullOrWhiteSpace(rootPath)) return;
            if (!Directory.Exists(rootPath) || ExistsAsReparsePoint(rootPath))
            {
                token.ThrowIfCancellationRequested();
                skippedDirectories.Add(rootPath);
                return;
            }

            ScanDirectory(rootPath, long.MaxValue, token, files, sizes, skippedDirectories);
        }

        // 清单模式必须走完全树；只算体积时不构造每个文件的完整路径，也不分配文件列表。
        private static SizeProbeResult ScanDirectory(string rootPath, long limit, CancellationToken token,
            List<string> files, List<long> sizes, List<string> skippedDirectories)
        {
            var result = new SizeProbeResult();
            var pending = new Stack<string>();
            pending.Push(rootPath);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string directory = pending.Pop();
                WIN32_FIND_DATAW data;
                IntPtr handle = FindFirstFileW(Path.Combine(directory, "*"), out data);
                if (handle == new IntPtr(-1))
                {
                    result.SkippedDirectories++;
                    skippedDirectories?.Add(directory);
                    continue;
                }

                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        string name = data.cFileName;
                        // 跳过重解析点，不进入联接或跟随文件链接，也不把它们算作 I/O 失败。
                        if (name != "." && name != ".." && (data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
                        {
                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                            {
                                pending.Push(Path.Combine(directory, name));
                            }
                            else
                            {
                                long length = data.nFileSizeHigh > int.MaxValue ? long.MaxValue
                                    : ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                                if (files != null)
                                {
                                    files.Add(Path.Combine(directory, name));
                                    sizes.Add(length);
                                }
                                else if (length > limit - result.Bytes)
                                {
                                    // 先做减法比较，不让 total + length 溢出。
                                    result.Bytes = limit == long.MaxValue ? long.MaxValue : limit + 1;
                                    return result;
                                }
                                else
                                {
                                    result.Bytes += length;
                                }
                            }
                        }

                        if (FindNextFileW(handle, out data)) continue;
                        if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES)
                        {
                            result.SkippedDirectories++;
                            skippedDirectories?.Add(directory);
                        }
                        break;
                    }
                }
                finally
                {
                    // 超过阈值和取消都会从循环内部退出，仍须关闭当前枚举句柄。
                    FindClose(handle);
                }
            }
            token.ThrowIfCancellationRequested();
            return result;
        }

        #endregion
        #region 目录清理
        // 清理临时目录失败不应中断压缩与解压主流程，残留文件留待下次清理。
        public static void DeleteDirectoryQuietly(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) return;

            // 递归删除前的 fail-closed 校验。
            //
            // 本方法是 public static，不能只依赖调用方对目录名、归属等条件的校验。
            // 若没有以下检查，一旦新增调用方传入外部可控值，
            // 就可能直接进入 Directory.Delete(..., true)。
            // 这里的路径检查不能代替调用方判断目标归属。
            //
            // 不做「必须在某个允许根之下」的判断：那需要额外的根参数、会改变公开
            // 签名，而调用方分散在压缩清理与崩溃恢复两处、各自的根不同。改为拒绝
            // **无论根是什么都绝不该递归删**的四类目标：
            //   1. 规范化失败（通配符 / 非法字符 / 超长路径）
            //   2. 盘符根或 UNC 共享根
            //   3. 系统关键目录及其祖先、后代（删 C:\Windows 与删 C:\ 一样危险）
            //   4. 路径上存在重解析点（否则会穿过联接删到别处）
            //
            // 已识别的危险目标拒绝删除；保持静默，不将原始路径送到调试监听器。
            string safePath;
            try
            {
                // 若规范化抛出下列路径异常，则拒绝删除。
                safePath = Path.GetFullPath(directoryPath);
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (NotSupportedException)
            {
                return;
            }
            catch (PathTooLongException)
            {
                return;
            }

            // GetFullPath 已做规范化；这里复查有根性，再判断是否属于危险目标。
            if (!Path.IsPathRooted(safePath) || !IsSafeToDeleteRecursively(safePath))
            {
                return;
            }

            try
            {
                Directory.Delete(safePath, true);
            }
            catch
            {
                // 被占用或权限不足时保留，交由下次启动重试
            }
        }

        #endregion
        #region 递归删除安全判定
        /// <summary>
        /// 递归删除的 fail-closed 目标校验：判断一个路径是否**绝不该**被递归删除。
        ///
        /// 与 <see cref="IsUnderDirectory"/> / <see cref="IsWithinFilesystemBoundary"/>
        /// 的分工：那两个需要「允许根」；本方法**不需要根**，
        /// 只回答「这个目标本身是不是危险目标」。
        ///
        /// 命中危险目标或重解析点检查报告风险、抛错时返回 false；保护目录清单可能不完整。
        /// </summary>
        /// <param name="directoryPath">待删除的目录路径。</param>
        /// <returns>可以安全递归删除返回 true。</returns>
        private static bool IsSafeToDeleteRecursively(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath)) return false;

            string full;
            try
            {
                // 规范化失败（通配符、非法字符、超长路径）→ 拒绝。
                full = Path.GetFullPath(directoryPath);
            }
            catch
            {
                return false;
            }

            // 去掉末尾分隔符后，若等于根（`C:\`）说明要删整个盘 → 拒绝。
            string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 0) return false;
            if (trimmed.Length == 2 && trimmed[1] == ':') return false;   // C:
            if (full.Length <= 3 && full.Length > 0 && full[1] == ':') return false;  // C:\

            // UNC 共享根（`\\server\share`）下直接删 → 拒绝。
            //
            // **判据是去掉 `\\` 后主机名与共享名之间恰有一个分隔符，不是「不含分隔符」。**（D2-208）
            //
            // 早先写的是 `rest.IndexOf(Separator) < 0` —— 那只在 `rest` 是**纯主机名**
            // （`\\server`，没有任何共享名）时才成立。而共享根 `\\server\share` 的
            // `rest` 是 `server\share`，`IndexOf` 返回 6，**不小于 0** → 不拒绝 →
            // **递归删除被放行**。注释写的「共享根下直接删 → 拒绝」与代码不符。
            //
            // 正确判据：共享根恰好是「主机名 + 一个分隔符 + 共享名」，
            // 再往下才是子目录（如 `\\server\share\dir`），还需通过后续检查。
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
            {
                string rest = full.Substring(2).TrimEnd(Path.DirectorySeparatorChar);
                if (rest.IndexOf(Path.DirectorySeparatorChar) < 0) return false;

                int firstSeparator = rest.IndexOf(Path.DirectorySeparatorChar);
                if (firstSeparator > 0 && rest.IndexOf(Path.DirectorySeparatorChar, firstSeparator + 1) < 0)
                {
                    // 恰好两级 = `\\server\share` 本身 → 共享根，拒绝。
                    return false;
                }
            }

            // 系统关键目录：无论允许根是什么都不该递归删除。
            string[] protectedRoots = BuildProtectedRoots();
            string cmp = trimmed + Path.DirectorySeparatorChar;
            foreach (string root in protectedRoots)
            {
                if (root.Length == 0) continue;
                string rc = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                // 目标是受保护目录本身、其祖先或其后代都拒绝：
                // 删 `C:\Windows` 与删 `C:\` 一样危险。
                if (cmp.StartsWith(rc, StringComparison.OrdinalIgnoreCase)
                    || rc.StartsWith(cmp, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // 路径上存在重解析点 → 拒绝（否则会穿过去删到别的地方）。
            try
            {
                if (HasReparsePointAncestor(trimmed)) return false;
            }
            catch
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// 构造「系统关键目录」清单：系统盘根下的 Windows / Program Files 系列 / ProgramData，
        /// 以及 System32、SysWOW64 这类绝对路径。
        ///
        /// 单项返回空值时跳过该项；查询抛异常时停止收集，保留已取得的路径。
        /// 清单因此可能不完整，未收录的路径不能依靠这份清单获得保护。
        /// 调用方仍需自行核实待删目标。
        /// </summary>
        private static string[] BuildProtectedRoots()
        {
            var list = new List<string>();
            try
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrWhiteSpace(win)) list.Add(win);

                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrWhiteSpace(pf)) list.Add(pf);

                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(pf86)) list.Add(pf86);

                string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrWhiteSpace(pd)) list.Add(pd);

                string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
                if (!string.IsNullOrWhiteSpace(sys)) list.Add(sys);

                string sysx = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
                if (!string.IsNullOrWhiteSpace(sysx)) list.Add(sysx);
            }
            catch
            {
                // 枚举失败就少几项保护，由其余的判据继续兜底。
            }
            return list.ToArray();
        }

        #endregion
        #region 名称生成

        // 产物目录名的中段词：**按界面语言本地化**，词放在语言词典里
        // （Resources/Languages/*.xaml 的 FolderTag_Compress / FolderTag_Extract），
        // 但识别侧必须接受所有语言的写法。
        //
        // 为什么可以本地化：目录名只作第一道「长得像产物目录」的白名单。
        // 清理仍须结合任务状态、路径和标记等条件判定，
        // 只有崩溃恢复在确认无标记时可按限定规则降级（见 TaskStateService.DeleteOutputDirectoryCore）。
        //
        // 为什么识别必须接受**全集**：用户切一次语言，之后生成的目录就换了词。
        // 若识别只认当前语言，切换前建的那些目录会突然「认不出来」，
        // 本该清掉的残留永远清不掉，用户只能手工删。
        // 所以 GenerateTaskFolderName 按当前语言取词，IsGeneratedFolderName 对全部语言的词做匹配。
        private const string CompressTagKey = "FolderTag_Compress";

        private const string ExtractTagKey = "FolderTag_Extract";

        // 支持的语言集合，与 LanguageService 的白名单必须是同一份知识。
        // 识别产物目录时要遍历它，所以在这里也列出
        //（不能反向依赖 LanguageService：控制台模式与测试探针会直接调本类）。
        private static readonly string[] _tagLanguages = { "zh-CN", "zh-TW", "en-US" };

        // 词典读不到时的最终兜底。与 en-US 的词保持一致，避免出现第三种格式。
        private const string FallbackCompressTag = "compressed";

        private const string FallbackExtractTag = "extracted";

        /// <summary>
        /// 单个路径组件（一个文件名或一个目录名）的长度上限，单位是 UTF-16 码元。
        ///
        /// 255 不是随便挑的数：NTFS、exFAT、ReFS 对**单个组件**的限制都是 255 个字符，
        /// 超过这个值 CreateDirectory / File.Create 会直接失败（ERROR_INVALID_NAME 或
        /// ERROR_PATH_NOT_FOUND），而不是截断。所以这是唯一的硬边界，
        /// 与整条路径的长路径支持（app.manifest 的 longPathAware，上限 32767）是两件事。
        /// </summary>
        public const int MaxPathComponentLength = 255;

        // 目录名总长上限（字符数，不是字节数）。
        //
        // **这里取文件系统组件上限，不再人为压到 50。** 50 是早先的防呆值，理由是按字节
        // 估算「目录路径 + 归档名 + 分卷后缀」的余量；实测它带来的问题比它防住的更多：
        // 用户把文件命名得越长，目录名越会在第 50 个字符处被拦腰截断，
        // 两个长名只要前 50 字相同就无法区分，而 255 以内本来是**完全合法**的目录名。
        // 真正的长路径支持由 app.manifest 的 longPathAware 负责；这里只需守住
        // 「单个组件不超过 255」这一条系统硬约束，剩下的长度应当完整保留。
        //
        // 注意 testtools\product_naming.py 会从源码里解析这个常量（它支持引用另一个常量），
        // 改名或改写成别的形态时要同步那边。
        private const int MaxFolderNameLength = MaxPathComponentLength;

        // 哈希尾巴取 16 个字符（生成时不含下划线），降低重名概率，
        // 同时给中文源名留出足够空间，不至于动不动就被截断。
        private const int HashTokenLength = 16;

        // 产物目录名识别入口；修改词表或尾段长度时，
        // 也要核对语言资源、生成逻辑及测试工具的识别规则。
        //
        // 判断一个目录名是否由 GenerateTaskFolderName 生成。
        //
        // 规则（三段固定结构）：
        //     <源名>_<中段词>_<16 位 base64url>
        // 尾段只含 [A-Za-z0-9_-]，且**长度恰好固定**；中段词取自**全部支持语言**的词表。
        // 源名部分不设白名单 —— 它来自用户自己的文件名，任何字符都可能出现，
        // 只能由生成侧负责清洗。
        //
        // 这是删除前的名称白名单校验，只能证明「名字像」，不能证明归属。
        // 普通失败清理要求匹配所有权标记；崩溃恢复另有无标记降级规则。
        // 标记也不是逐文件的归属证明，不能据此保证混入的同名文件不会被删除。
        public static bool IsGeneratedFolderName(string name)
        {
            return TryGetGeneratedFolderTag(name, out _);
        }

        #endregion
        #region 本地化标签缓存
        // ReadTag 和 ReadTagCore 在 FileSystemHelper.ProductNaming.cs 中，缓存字段在这里。
        //
        // 直接读编译进程序集的 xaml 资源，不依赖 WPF 宿主：
        // 语言词典被编进 `<程序集名>.g.resources`，键名是小写的
        // `resources/languages/<lang>.xaml`。命名还用于控制台模式和反射探针，
        // 因此这里不要求先通过 WPF 载入 ResourceDictionary。
        // 已取到的词典词：键是 "<语言>|<资源键>"，值是取到的词（取不到则记为 null）。
        //
        // 为什么要缓存：ReadTag 未命中时需调用 ReadTagCore，通常要
        //   ① Assembly.GetExecutingAssembly()；
        //   ② new ResourceSet() 打开整个 .g.resources 流；
        //   ③ 逐条遍历资源条目找出目标 xaml；
        //   ④ 把整份 xaml 读成字符串再用正则抓一个词。
        // 实测单次约 0.1 ms（bench B7 foldername.gen，20000 次 2.08 s），
        // 而它取的是**只随语言变化、不随任务变化**的内容 —— 同一进程内重复做几百次纯属浪费。
        //
        // 缓存是安全的：词典是编译进程序集的只读资源，运行期不会变；
        // 语言切换时 `<语言>` 前缀不同，自然落到不同的键，不会读到旧语言的词。
        // 取不到（null）也缓存 —— 否则缺某门语言的词典时每次都要重走一遍失败的 IO。
        private static readonly Dictionary<string, string> _tagCache = new Dictionary<string, string>();
        private static readonly object _tagCacheLock = new object();

        // 全部支持语言的中段词全集，仅用于**识别**。
        //
        // 这是本地化之后仍然能认出旧目录的关键：生成按当前语言，识别按全集。
        //
        // **结果缓存**：审阅时实测每次调用要 563 us（打开资源包 + 6 次正则），
        // 而崩溃恢复是逐目录调用它的 —— 一万个目录就是 5.6 秒。
        // 词表在进程生命周期内不会变（改语言只改"用哪个词生成"，不改变全集），
        // 所以缓存词表数组，避免每次重新枚举；首次并发访问可能重复构造。
        private static string[] _allFolderTagsCache;

        #endregion
        #region 文件夹名生成
        // 产物目录名：<源名>_<压缩文件|解压文件>_<哈希尾巴>。
        //
        // 源名已在流程起点取定（见 TaskFolderContext），这里只做：清洗 → 截断 → 拼哈希。
        // 哈希种子刻意**不掺入源名**，只掺时间戳与自增序号：
        //   1. 同一份输入连压两次也使用不同的种子，降低重名概率；
        //   2. 反过来说，目录名里的源名纯粹给人看，不参与唯一性。
        public static string GenerateTaskFolderName(TaskFolderContext context)
        {
            string tag = CurrentFolderTag(context.Kind);
            string hash = BuildHashToken();

            string source = SanitizeFolderSourceName(context.SourceName);

            // 源名 + 下划线 + 词 + 下划线 + 哈希尾巴必须落进上限内，超出就截源名。
            //
            // 上限就是文件系统的组件上限（255），所以只有源名本身已贴着硬上限时
            // 才会走到截断；正常长度的名字一律原样保留，不再出现「50 字符被拦腰砍」。
            // 词典文案若被改成超长字符串，tag 本身会把目录名顶出长度上限 —— 对 tag 也做截断。
            if (tag.Length > 60) tag = TruncateWithoutSplittingSurrogates(tag, 60);

            int room = MaxFolderNameLength - tag.Length - HashTokenLength - 2;
            if (room < 1) room = 1;   // 常量被改坏时不至于下标越界，宁可变长也不崩
            source = TruncateWithoutSplittingSurrogates(source, room);

            // 源名清洗后可能是空的（例如输入为空白，或去掉末尾点和空格后没有剩余字符）：
            // 这时用固定词顶上，保证名字仍是三段结构，识别与展示都不至于缺一块。
            if (source.Length == 0) source = "Archive";

            return source + "_" + tag + "_" + hash;
        }

        #endregion
        #region 哈希令牌与名称去重
        // 生成哈希尾巴：定长、只含 [A-Za-z0-9-]，**不含下划线**。
        //
        // **为什么生成侧不产出 `_`。** 产物目录名是三段结构 <源名>_<中段词>_<哈希尾巴>，
        // 段间用 `_` 分隔。尾巴里若带 `_`，`LastTagIndex` 找「最后一个 `_词_`」时就可能
        // 匹配到尾巴内部伪造出来的分隔符 —— 源名本身含这些字时尤其容易错位。
        // 生成侧主动不产出 `_`，`IsGeneratedFolderName` 靠「哈希起点 + 恰好 16 位」
        // 定位，尾巴内部不会再出现假分隔符，识别更稳。
        //
        // 识别侧仍接受旧尾巴中的 `_`，但先取最后一个 `_词_` 再验长度。
        // 若旧尾巴内恰好也有完整标签，可能因剩余长度不足而拒识，恢复时保留该目录。
        //
        // **跳过 `_` 而不是把它替换成 `-`。** 替换会让两个不同的 base64 字符塌缩成
        // 同一个输出字符，凭空增加碰撞；跳过只是把字母表从 64 缩到 63
        // （16 位约 95.6 bit，原 96 bit），且不产生别名。
        //
        // **internal 而非 private**：配置损坏留证（`ConfigService.PreserveBrokenConfig`）
        // 也要用同一个令牌生成算法。两处各写一份必然漂移 —— 而这里的算法带着
        // 「不产出 `_`」「base64url 映射」「定长补齐」三条不变量，
        // 复制一份就等于把这三条各复制一份，任何一处改动都会留下两份不一致的实现。
        internal static string BuildHashToken()
        {
            string seed = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);

            long seq = Interlocked.Increment(ref _folderNameCounter);
            seed += "#" + seq.ToString(CultureInfo.InvariantCulture);

            byte[] bytes = Encoding.UTF8.GetBytes(seed);
            using (var sha256 = SHA256.Create())
            {
                // base64 的 `+` 映射成 `-`，`/` 直接丢弃（它就是 `_` 的来源）。
                string base64 = Convert.ToBase64String(sha256.ComputeHash(bytes));
                var token = new StringBuilder(HashTokenLength);
                foreach (char ch in base64)
                {
                    if (ch == '/' || ch == '=') continue;
                    token.Append(ch == '+' ? '-' : ch);
                    if (token.Length == HashTokenLength) break;
                }

                // 32 字节 SHA256 的 base64 有 43 个有效字符，其中 `/` 期望只有约 0.7 个，
                // 凑不满 16 位的概率约 (1/64)^27，可以忽略 —— 但命名绝不允许失败
                // （建目录是主流程），所以这里补齐而不是抛异常。
                while (token.Length < HashTokenLength) token.Append('0');

                return token.ToString();
            }
        }

        internal static string PathTooLongMessage =>
            EnumText.GetErrorText("Err_PathTooLong", "路径过长。请尝试较短的路径。");

        // 只选择当前未占用的候选路径，不预留文件。重名时在完整扩展名前追加序号。
        public static string MakeUniqueFilePath(string directory, string fileName)
        {
            string candidate = Path.Combine(directory, fileName);
            if (!IsArchivePathOccupied(candidate, 0)) return candidate;

            string name = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            // 长后缀的内层名就是剥去最后一个扩展后的名字；.tgz 等短后缀则不是。
            if (ArchiveFormatMap.TryGetCompressedTar(fileName, out _, out string innerName) && innerName == name)
            {
                int split = name.Length - ".tar".Length;
                extension = name.Substring(split) + extension;
                name = name.Substring(0, split);
            }

            // 规划只为两位序号留了位置；按实际尾缀重新留足当前最长清单后缀的空间。
            int checksumRoom = ".blake2b-256".Length;
            const int lastNumber = 1000;
            const int randomAttempts = 8;
            for (int index = 2; index <= lastNumber + randomAttempts; index++)
            {
                string token = index <= lastNumber ? index.ToString(CultureInfo.InvariantCulture)
                    : Guid.NewGuid().ToString("N").Substring(0, 8);
                string suffix = " (" + token + ")" + extension;
                int room = MaxPathComponentLength - checksumRoom - suffix.Length;
                if (room < 1 || (room == 1 && name.Length > 0 && char.IsHighSurrogate(name[0])))
                    throw new PathTooLongException(PathTooLongMessage);
                candidate = Path.Combine(directory, TruncateWithoutSplittingSurrogates(name, room) + suffix);
                if (!IsArchivePathOccupied(candidate, checksumRoom)) return candidate;
            }
            throw TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_ArchiveNameExhausted", "无法分配未占用的归档文件名。")), "Err_ArchiveNameExhausted");
        }

        private static bool IsArchivePathOccupied(string candidate, int reserved)
        {
            // Exists 也可能因路径过长而返回 false。先核对组件和扩展绝对路径（含终止符）。
            const int maxPath = 32767;
            if (candidate.Length >= maxPath - reserved || Path.GetFileName(candidate).Length > MaxPathComponentLength - reserved)
                throw new PathTooLongException(PathTooLongMessage);
            string path = Path.GetFullPath(candidate);
            if (path.Length >= LongPathThreshold) path = ToExtendedPath(path);
            if (path.Length >= maxPath - reserved) throw new PathTooLongException(PathTooLongMessage);
            if (File.Exists(path) || Directory.Exists(path)) return true;

            // .tar.zst 还会先写中间 tar，成功后按名清理，也不能选中已有文件或目录。
            if (!path.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase)) return false;
            string tar = SevenZipService.BuildIntermediateTarPath(path);
            return File.Exists(tar) || Directory.Exists(tar);
        }
        #endregion
    }

    // 搬迁与持久收件共用的只读检查；不决定是否允许删除，也不接管调用方的句柄。
    internal static class NtfsFileGuard
    {
        private const int FileStreamInfo = 7;
        private const int ErrorHandleEof = 38;
        private const int StreamInfoBufferBytes = 4096;
        // FILE_STREAM_INFO：两个 DWORD 和两个 LARGE_INTEGER 后是 UTF-16 流名。
        private const int StreamNameOffset = 2 * sizeof(uint) + 2 * sizeof(long);
        private const string DefaultDataStream = "::$DATA";

        [StructLayout(LayoutKind.Sequential)]
        internal struct ByHandleFileInformation
        {
            internal uint FileAttributes;
            internal NativeFileTime CreationTime;
            internal NativeFileTime LastAccessTime;
            internal NativeFileTime LastWriteTime;
            internal uint VolumeSerialNumber;
            internal uint FileSizeHigh;
            internal uint FileSizeLow;
            internal uint NumberOfLinks;
            internal uint FileIndexHigh;
            internal uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeFileTime
        {
            internal uint Low;
            internal uint High;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetFileInformationByHandle(
            SafeFileHandle file, out ByHandleFileInformation info);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
            [Out] byte[] buffer, uint size);

        internal static bool SupportsIdentity(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root) || root.Length != 3 || root[1] != ':') return false;
                var drive = new DriveInfo(root);
                return (drive.DriveType == DriveType.Fixed || drive.DriveType == DriveType.Removable)
                    && string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        // 对目录，只有明确报告没有任何流才安全；缓冲不足或其它查询失败不能放行。
        internal static bool HasNoDirectoryStreams(SafeFileHandle handle)
        {
            byte[] streams = new byte[StreamInfoBufferBytes];
            return !GetFileInformationByHandleEx(handle, FileStreamInfo, streams, (uint)streams.Length)
                && Marshal.GetLastWin32Error() == ErrorHandleEof;
        }

        // 只接受一个普通、可写、未加密的默认数据流；链接数也必须恰好为一。
        internal static bool HasPlainData(SafeFileHandle handle)
        {
            byte[] streams = new byte[StreamInfoBufferBytes];
            int nameBytes = DefaultDataStream.Length * sizeof(char);
            return GetFileInformationByHandle(handle, out ByHandleFileInformation info)
                && info.NumberOfLinks == 1
                && (info.FileAttributes & (uint)(FileAttributes.ReadOnly | FileAttributes.Encrypted)) == 0
                && GetFileInformationByHandleEx(handle, FileStreamInfo, streams, (uint)streams.Length)
                && BitConverter.ToUInt32(streams, 0) == 0
                && BitConverter.ToUInt32(streams, sizeof(uint)) == nameBytes
                && Encoding.Unicode.GetString(streams, StreamNameOffset, nameBytes) == DefaultDataStream;
        }
    }
}
