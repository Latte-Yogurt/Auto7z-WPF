using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 路径与目录的容错工具，所有对外方法都以返回值表达失败，不向调用方抛异常。
    /// </summary>
    public static class FileSystemHelper
    {
        // 自增序号补足时间戳精度，保证同一 tick 内生成的名称也不重复。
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

            // 相对路径不走扩展前缀：`\\?\` 只对**完整**路径有意义，把相对路径拼成
            // `\\?\abc\def` 会被当成「卷名为 abc 的 UNC」，得到一个畸形结果。
            // 本方法的所有调用点传的都是绝对路径（逐级向上遍历前已 GetFullPath）。
            // 这里仍不接受抛异常：返回 null 表示「没有父目录」，与根目录一致。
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

        // 拖拽来源的路径常带引号和多余空白，先清洗再交给 Path 解析。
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

            try
            {
                string fullPath = Path.GetFullPath(path);
                string fullRoot = Path.GetFullPath(directory);

                // 目录本身也算「在其内」：GetFullPath 会把尾部反斜杠去掉，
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
                // 路径非法（含通配符、超长、盘符不存在）时按「不在其内」处理：
                // 边界校验只能往保守的方向失败，放行等于让它形同不存在。
                return false;
            }
        }

        #endregion
        #region 文件系统边界判定
        /// <summary>
        /// **写盘 / 删除前的实际文件系统边界校验**：字符串在目录内，且路径上
        /// 没有任何一个现存层级是重解析点（Junction / SymbolicLink / MountPoint）。
        ///
        /// 为什么必须与 <see cref="IsUnderDirectory"/> 分开，而不是直接改那个函数：
        /// 那个函数是**纯函数** —— 不碰文件系统、不会失败、可任意调用，
        /// 已经有别的语义依赖它（输出目录自包含判断等）。
        /// 把 I/O 塞进去会让它在只读介质、网络路径、权限不足时表现变得不可预测，
        /// 而调用方根本没预期一个「路径字符串比较」会去做 20 次 GetFileAttributes。
        ///
        /// **两个函数的关系**：凡是要**穿透路径去删/写**的地方，用这个；
        /// 只关心「字符串上在不在里面」的地方，用 <see cref="IsUnderDirectory"/>。
        /// 本程序里前者是日志清理、临时文件清理、配置文件落盘 —— 都已改走这里。
        ///
        /// 失败方向：无法确认（路径非法、属性读不出、祖先层级判不清）一律返回 false。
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
        /// <returns>某个现存祖先（含自身）是重解析点，或无法确认时返回 true。</returns>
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

                // 向上取父目录必须走长路径安全版：Path.GetDirectoryName 在路径超过
                // 260 字符时抛 PathTooLongException，而下面的 catch 会把它当成
                // 「无法确认」→ 返回 true（判为不安全）→ 调用方拒绝删除。
                // 症状是「产物目录里始终躺着一个删不掉的 .auto7z-owner」，
                // 而且只在目录名接近上限时出现，极难联想到路径长度。
                string parent = GetDirectoryNameLongPathSafe(current);

                // 到根了（C:\ 的 GetDirectoryName 返回 null）或不再变化。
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
        // 用随机文件名做写入探针：固定名会覆盖并截断用户目录里的同名文件，随机名写完立即删除。
        public static bool IsDirectoryWritable(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return false;

            string probePath = Path.Combine(directoryPath, "Auto7z_" + Path.GetRandomFileName() + ".tmp");
            try
            {
                using (var stream = new FileStream(probePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(0);
                }
                File.Delete(probePath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion
        #region 目录体积统计
        // 目录按文件逐个累加；无法获取时返回 -1 而不是 0，调用方才能区分空目录与读取失败。
        public static long GetSizeInBytes(string path)
        {
            return GetSizeInBytesDetailed(path, out _);
        }

        /// <summary>
        /// 体积统计，并回报有哪些子树没能读进去。
        ///
        /// 为什么需要这个重载：早先读不到的子树是被静默 `continue` 掉的，调用方拿到的数字
        /// 看起来像个完整答案，其实少了若干子树。这个值本身只用于判断要不要分卷，
        /// 因此**读失败不该中断压缩**（这条策略不变，与哈希清单的缺口不是同一类问题）；
        /// 但「少读了一部分」这件事必须能被看见 —— 用户抱怨「明明应该分卷却没分」时，
        /// 日志里要有线索可查，而不是只能靠猜。
        /// </summary>
        /// <param name="path">文件或目录路径。</param>
        /// <param name="skippedDirectoryCount">因打不开或枚举被中断而整棵跳过的子树数量。</param>
        public static long GetSizeInBytesDetailed(string path, out int skippedDirectoryCount)
        {
            skippedDirectoryCount = 0;

            if (string.IsNullOrWhiteSpace(path)) return -1;
            try
            {
                var attributes = File.GetAttributes(path);

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    return GetDirectorySizeNative(path, out skippedDirectoryCount);
                }

                return new FileInfo(path).Length;
            }
            catch
            {
                return -1;
            }
        }

        // 用 FindFirstFile/FindNextFile 原生遍历。
        // DirectoryInfo.EnumerateFiles 每个条目都要构造一个 FileInfo 并单独取属性，
        // 本机实测 5000 文件目录约 4.9ms，原生遍历约 2.6ms —— 少的那一半全是托管对象的分配与元数据往返。
        // 目录体积只用于分卷判断，容错策略是读不到的子树跳过，不因此让整次统计失败。
        //
        // 但「跳过」与「读完」必须能区分：FindNextFile 返回 false 在正常结束（ERROR_NO_MORE_FILES）
        // 与枚举被错误中断时含义完全不同，早先两者都被当成结束，后半段条目凭空消失而调用方毫不知情。
        // 这里与 EnumerateFilesWithSizesDetailed 用同一套判据，把没能读全的子树记进计数。
        private static long GetDirectorySizeNative(string rootPath, out int skippedDirectoryCount)
        {
            long total = 0;
            int skipped = 0;

            // 显式栈而不是递归：目录层级很深时递归会吃掉线程栈，而这里跑在任务线程上，栈大小不可控。
            var pending = new Stack<string>();
            pending.Push(rootPath);

            while (pending.Count > 0)
            {
                string directory = pending.Pop();

                WIN32_FIND_DATAW data;
                IntPtr handle = FindFirstFileW(Path.Combine(directory, "*"), out data);
                // 打开失败（权限不足、目录已被删）就跳过这一棵子树，与托管实现的行为一致；
                // 但这棵子树确实没读，必须计数。
                if (handle == new IntPtr(-1))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    // 不能写成 do/while：循环体里用 continue 处理 "."/".." 会跳过推进那一步，
                    // 枚举会卡在第一条原地空转。推进放在循环体末尾，continue 之前。
                    while (true)
                    {
                        string name = data.cFileName;
                        if (name != "." && name != "..")
                        {
                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                            {
                                // 重解析点（符号链接/联接）不跟进去：跟进去可能成环，也可能跨到别的卷上。
                                // 这是有意的设计，不算漏读，不进计数。
                                if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
                                {
                                    pending.Push(Path.Combine(directory, name));
                                }
                            }
                            else
                            {
                                total += ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                            }
                        }

                        if (FindNextFileW(handle, out data)) continue;

                        // 正常遍历结束是 ERROR_NO_MORE_FILES；其余错误码意味着这棵子树只读了一半。
                        if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES) skipped++;
                        break;
                    }
                }
                finally
                {
                    FindClose(handle);
                }
            }

            skippedDirectoryCount = skipped;
            return total;
        }
        #endregion

        #region 文件枚举（带漏读记账）
        /// <summary>
        /// 枚举目录下的全部文件与大小，并回报有哪些子目录没能读进去。
        ///
        /// 存在的理由：打不开的子目录（权限不足、枚举途中被删）早先是被静默 `continue` 掉的，
        /// 调用方无从区分「这个目录确实只有这些文件」与「有一部分子目录根本没读到」。
        /// 对哈希清单来说这是致命的 —— 漏掉的文件不会出现在清单里，而清单看起来是完整的；
        /// 对体积统计来说，算少了会让分卷判断偏保守或偏激进。
        ///
        /// 三条漏项路径都必须记进 skippedDirectories：目录打不开、枚举中途出错、根目录在调用前被删。
        /// 只覆盖第一条是不够的 —— 后两条同样会交出一份「看起来完整」的清单。
        /// </summary>
        public static void EnumerateFilesWithSizesDetailed(string rootPath, out List<string> files,
            out List<long> sizes, out List<string> skippedDirectories)
        {
            files = new List<string>();
            sizes = new List<long>();
            skippedDirectories = new List<string>();

            if (string.IsNullOrWhiteSpace(rootPath)) return;

            // 根目录在调用方做 Directory.Exists 检查之后、真正枚举之前被删掉，
            // 早先这里直接 return：调用方拿到的是「空列表 + 零个跳过目录」，
            // 于是把「什么都没读到」当成「这个目录确实没有文件」。必须记账。
            if (!Directory.Exists(rootPath))
            {
                skippedDirectories.Add(rootPath);
                return;
            }

            var pending = new Stack<string>();
            pending.Push(rootPath);

            while (pending.Count > 0)
            {
                string directory = pending.Pop();

                WIN32_FIND_DATAW data;
                IntPtr handle = FindFirstFileW(Path.Combine(directory, "*"), out data);
                if (handle == new IntPtr(-1))
                {
                    // 记下来而不是默默跳过：这是「清单可能不完整」的唯一线索。
                    skippedDirectories.Add(directory);
                    continue;
                }

                try
                {
                    while (true)
                    {
                        string name = data.cFileName;
                        // 注意：这里不能 continue —— 循环体末尾才是推进枚举的那一步，
                        // 提前 continue 会让 "." / ".." 卡在原地空转。
                        if (name != "." && name != "..")
                        {
                            string fullPath = Path.Combine(directory, name);

                            if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                            {
                                // 重解析点（符号链接/联接）不跟进去：可能成环，也可能跨到别的卷上。
                                // 这是**有意的设计**，不算「漏读」，所以不进 skippedDirectories。
                                if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
                                {
                                    pending.Push(fullPath);
                                }
                            }
                            else
                            {
                                files.Add(fullPath);
                                sizes.Add(((long)data.nFileSizeHigh << 32) | data.nFileSizeLow);
                            }
                        }

                        if (FindNextFileW(handle, out data)) continue;

                        // FindNextFile 返回 false 有两种完全不同的含义：
                        // 正常遍历结束（ERROR_NO_MORE_FILES），以及枚举被错误中断（I/O 故障、目录中途被删）。
                        // 早先两者被一概当成「正常结束」，后半段条目就这么静默消失了 ——
                        // 于是调用方拿到一份看起来完整的清单，而它其实缺了一截。
                        int nextError = Marshal.GetLastWin32Error();
                        if (nextError != ERROR_NO_MORE_FILES)
                        {
                            // 已读到的条目保留（有总比没有强），但本目录记为不完整，
                            // 让调用方知道这份结果不能当作全集。
                            skippedDirectories.Add(directory);
                        }
                        break;
                    }
                }
                finally
                {
                    FindClose(handle);
                }
            }
        }

        #endregion
        #region 目录清理
        // 清理临时目录失败不应中断压缩与解压主流程，残留文件留待下次清理。
        public static void DeleteDirectoryQuietly(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) return;

            // 递归删除前的 fail-closed 校验。
            //
            // 本方法是 public static，调用方目前传的都是内部生成、或已经过
            // DeleteOutputDirectory 三重校验（名字格式 / 所有权标记 / 无重解析点）
            // 的路径。但方法本身对「传进来什么」不设防 —— 一旦将来新增调用方
            // 传入外部可控值，这里就是一条直通 Directory.Delete(..., true) 的路。
            //
            // 不做「必须在某个允许根之下」的判断：那需要额外的根参数、会改变公开
            // 签名，而调用方分散在压缩清理与崩溃恢复两处、各自的根不同。改为拒绝
            // **无论根是什么都绝不该递归删**的四类目标：
            //   1. 规范化失败（通配符 / 非法字符 / 超长路径）
            //   2. 盘符根或 UNC 共享根
            //   3. 系统关键目录及其祖先（删 C:\Windows 与删 C:\ 一样危险）
            //   4. 路径上存在重解析点（否则会穿过联接删到别处）
            //
            // 失败方向一律「拒绝删除」：删错不可逆，留一份残留可以再清。
            string safePath;
            try
            {
                // GetFullPath 对通配符 / 非法字符 / 超长路径都会抛异常 —— 一律拒绝。
                safePath = Path.GetFullPath(directoryPath);
            }
            catch (ArgumentException)
            {
                System.Diagnostics.Debug.WriteLine("[Auto7z] 递归删除被拒绝（路径无法规范化）：" + directoryPath);
                return;
            }
            catch (NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine("[Auto7z] 递归删除被拒绝（路径格式不支持）：" + directoryPath);
                return;
            }
            catch (PathTooLongException)
            {
                System.Diagnostics.Debug.WriteLine("[Auto7z] 递归删除被拒绝（路径过长）：" + directoryPath);
                return;
            }

            // IsPathRooted 保证拿到绝对路径；IsSafeToDeleteRecursively 判危险目标。
            if (!Path.IsPathRooted(safePath) || !IsSafeToDeleteRecursively(safePath))
            {
                System.Diagnostics.Debug.WriteLine("[Auto7z] 递归删除被拒绝（目标路径不安全）：" + directoryPath);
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
        /// 失败方向：任何无法确认的情形一律返回 false（= 不安全 = 拒绝删除）。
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
            // **判据是「去掉 `\\` 之后恰好还剩一段」（server\share），不是「不含分隔符」。**（D2-208）
            //
            // 早先写的是 `rest.IndexOf(Separator) < 0` —— 那只在 `rest` 是**纯主机名**
            // （`\\server`，没有任何共享名）时才成立。而共享根 `\\server\share` 的
            // `rest` 是 `server\share`，`IndexOf` 返回 6，**不小于 0** → 不拒绝 →
            // **递归删除被放行**。注释写的「共享根下直接删 → 拒绝」与代码不符。
            //
            // 正确判据：共享根恰好是「主机名 + 一个分隔符 + 共享名」，
            // 再往下才是子目录（`\\server\share\dir` 允许，因为那是用户自己的目录）。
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
                // 目标是受保护目录**本身或其祖先**都拒绝：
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
        /// 取不到的项直接跳过（例如某些精简系统没有 SysWOW64）——
        /// 少一项保护不会造成误删，多一项保护可能误拒合法删除，两者权衡取前者更安全：
        /// 真正要删的产物目录都在用户输出目录或数据目录下，不会命中这些路径。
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
        // 为什么可以本地化：真正决定「能不能删」的不是名字，而是目录里的所有权标记
        // （见 TaskStateService.DeleteOutputDirectory 与 HasOwnerMarker）。名字只作第一道
        // 「长得像产物目录」的白名单，本地化不会放松删除边界。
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

        // 哈希尾巴的长度。取 16 位 base64url（96 bit）：碰撞概率可忽略，
        // 同时给中文源名留出足够空间，不至于动不动就被截断。
        private const int HashTokenLength = 16;

        // 对外的「怎么认出这是本程序的产物目录」判据，测试工具也按同一份规则识别。
        // 改词表或哈希长度时，只有这一处需要改。
        //
        // 判断一个目录名是否由 GenerateTaskFolderName 生成。
        //
        // 规则（三段固定结构）：
        //     <源名>_<中段词>_<16 位 base64url>
        // 尾段只含 [A-Za-z0-9_-]，且**长度恰好固定**；中段词取自**全部支持语言**的词表。
        // 源名部分不设白名单 —— 它来自用户自己的文件名，任何字符都可能出现，
        // 只能由生成侧负责清洗。
        //
        // 这是给「删除前的白名单校验」用的：崩溃恢复只能删本程序自己建的产物目录，
        // 绝不能碰用户目录里恰好同名的东西。注意它只能证明「名字像」，不能证明归属 ——
        // 真正的归属证明是目录里的所有权标记（见 TaskStateService.HasOwnerMarker）。
        public static bool IsGeneratedFolderName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxFolderNameLength) return false;

            // 中段词要按**所有语言**的写法匹配：用户切过语言后，
            // 旧目录用的是旧语言的词，只认当前语言会让它们变成"认不出来"。
            //
            // 用最后一个 `_词_` 定位：源名里恰好含这些字时，取靠后的那个才不会把源名截错。
            int tagIndex = -1;
            string tag = null;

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

        // 按**当前界面语言**取产物目录名的中段词。
        //
        // 语言从 AppState.CurrentLanguage 取（由 ApplyLanguage 每次切换后写入），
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

            // 规范化只做一次：ReadTag 内部还要用同一个值拼资源名，
            // 而它的缓存键也基于这个值 —— 在这里统一归一化，
            // 避免 "zh-CN" / " zh-cn " 这类写法各自占一份缓存。
            string normalized = language.Trim();
            return SafeTag(ReadTag(normalized, key), fallback);
        }

        #endregion
        #region 本地化标签读取与校验
        private static bool IsTagLanguage(string language)
        {
            string trimmed = language.Trim();
            foreach (string known in _tagLanguages)
            {
                if (string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // 从某门语言的词典里取一条字符串值。
        //
        // 直接读编译进程序集的 xaml 资源，不依赖 WPF 宿主：
        // 语言词典被编进 `<程序集名>.g.resources`，键名是小写的
        // `resources/languages/<lang>.xaml`。控制台模式与反射探针里没有 WPF，
        // 用 ResourceDictionary 的相对 URI / pack:// 两级加载都拿不到，会静默返回 null。
        // 已取到的词典词：键是 "<语言>|<资源键>"，值是取到的词（取不到则记为 null）。
        //
        // 为什么要缓存：ReadTag 每次调用都要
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
        // 语言词典全是 `<sys:String x:Key="...">值</sys:String>` 这一种形态，
        // 不必完整 XML 解析；用正则也不会因某份文件带 BOM 或注释而失败。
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
        // 改坏了词典就退回英文，而不是产出一个坏名字。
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

        // 全部支持语言的中段词全集，仅用于**识别**。
        //
        // 这是本地化之后仍然能认出旧目录的关键：生成按当前语言，识别按全集。
        //
        // **结果缓存**：审阅时实测每次调用要 563 us（打开资源包 + 6 次正则），
        // 而崩溃恢复是逐目录调用它的 —— 一万个目录就是 5.6 秒。
        // 词表在进程生命周期内不会变（改语言只改"用哪个词生成"，不改变全集），
        // 所以算一次就够。缓存用数组而不是迭代器，避免每次重新枚举。
        private static string[] _allFolderTagsCache;

        #endregion
        #region 文件夹名生成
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

            // 顺序无要求，但固定成稳定顺序便于排查。
            var result = new string[seen.Count];
            seen.CopyTo(result);
            _allFolderTagsCache = result;
            return result;
        }

        // 产物目录名：<源名>_<压缩文件|解压文件>_<哈希尾巴>。
        //
        // 源名已在流程起点取定（见 TaskFolderContext），这里只做：清洗 → 截断 → 拼哈希。
        // 哈希种子刻意**不掺入源名**，只掺时间戳与自增序号：
        //   1. 同一份输入连压两次得到不同目录名，不会撞在一起，也不需要追加序号；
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

            // 源名清洗后可能是空的（输入为空、或只剩非法字符）：
            // 这时用固定词顶上，保证名字仍是三段结构，识别与展示都不至于缺一块。
            if (source.Length == 0) source = "Archive";

            return source + "_" + tag + "_" + hash;
        }

        #endregion
        #region 名称净化与去重
        /// <summary>
        /// 把字符串截到不超过 <paramref name="maxLength"/> 个码元，且绝不切开代理对。
        ///
        /// 为什么不能直接用 <c>Substring</c>：它按 UTF-16 码元切，而 emoji 与扩展平面汉字
        /// 占两个码元（一对高低代理）。在中间切开得到的**不是**「短一点的字符串」，
        /// 而是一个含孤立代理的非法序列 —— Win32 收到它只会换成「?」，
        /// 于是用户看到的目录名和程序以为的名字不一致，按名字查找/清理也会落空。
        /// 少留一个字符是这里唯一可接受的代价。
        /// </summary>
        private static string TruncateWithoutSplittingSurrogates(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (maxLength <= 0) return string.Empty;
            if (value.Length <= maxLength) return value;

            int cut = maxLength;

            // 切口正好落在低位代理之后：说明切口前一个码元是高位代理（一对被劈开了），
            // 退一格把这一对完整留下。
            if (char.IsHighSurrogate(value[cut - 1]) && cut > 1) cut--;

            return value.Substring(0, cut);
        }

        // 把「用户给的名字」变成可以安全嵌进目录名的片段。
        //
        // 处理的是 Windows 文件名的硬约束，不是审美：
        //   · 非法字符（\ / : * ? " < > | 与控制字符）→ 下划线，否则建目录直接失败；
        //   · 路径分隔符尤其危险：留着它会把一个目录名变成两级路径；
        //   · 末尾的点与空格会被 Win32 静默剥掉，剥完可能连哈希尾巴一起受影响，先自己去掉；
        //   · 全角字符不动 —— 用户选的文件名长什么样，目录名就长什么样。
        private static string SanitizeFolderSourceName(string sourceName)
        {
            if (string.IsNullOrWhiteSpace(sourceName)) return string.Empty;

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(sourceName.Length);

            for (int i = 0; i < sourceName.Length; i++)
            {
                char ch = sourceName[i];

                // 控制字符一律拒绝：它们在目录名里不可见，却能让路径比较出错。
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

        // 生成哈希尾巴：定长、只含 [A-Za-z0-9-]，**不含下划线**。
        //
        // **为什么生成侧不产出 `_`。** 产物目录名是三段结构 <源名>_<中段词>_<哈希尾巴>，
        // 段间用 `_` 分隔。尾巴里若带 `_`，`LastTagIndex` 找「最后一个 `_词_`」时就可能
        // 匹配到尾巴内部伪造出来的分隔符 —— 源名本身含这些字时尤其容易错位。
        // 生成侧主动不产出 `_`，`IsGeneratedFolderName` 靠「哈希起点 + 恰好 16 位」
        // 定位，尾巴内部不会再出现假分隔符，识别更稳。
        //
        // **识别侧仍然接受 `_`（`IsHashTokenChar` 未改）。** 这是刻意的：磁盘上已有的
        // 旧产物目录有约四分之一的尾巴含 `_`，放宽识别口径会让它们「认不出来」，
        // 崩溃恢复就不再清理它们。生成侧收紧、识别侧放宽，新旧目录都能正确识别。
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

        // 重名时在文件名后追加递增序号，与资源管理器的命名习惯一致。
        public static string MakeUniqueFilePath(string directory, string fileName)
        {
            string candidate = Path.Combine(directory, fileName);
            if (!File.Exists(candidate)) return candidate;

            string name = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            int index = 2;
            while (File.Exists(candidate) && index <= 1000)
            {
                candidate = Path.Combine(directory, $"{name} ({index}){extension}");
                index++;
            }
            // 上千个同名文件后序号会把文件名顶过 255 字符上限，改用短随机尾巴。
            if (File.Exists(candidate))
                candidate = Path.Combine(directory, name + " (" + Guid.NewGuid().ToString("N").Substring(0, 8) + ")" + extension);
            return candidate;
        }
        #endregion
    }
}
