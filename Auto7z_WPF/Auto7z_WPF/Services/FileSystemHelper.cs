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
        // 拖拽来源的路径常带引号和多余空白，先清洗再交给 Path 解析。
        public static string NormalizeDirectoryPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            string value = path.Trim().Trim('"').Trim();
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

                string parent;
                try
                {
                    parent = Path.GetDirectoryName(current);
                }
                catch
                {
                    return true;
                }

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

            try
            {
                Directory.Delete(directoryPath, true);
            }
            catch
            {
                // 被占用或权限不足时保留，交由下次启动重试
            }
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
        // 所以 Generate 按当前语言取词，IsGenerated 对全部语言的词做匹配。
        private const string CompressTagKey = "FolderTag_Compress";

        private const string ExtractTagKey = "FolderTag_Extract";

        // 支持的语言集合，与 LanguageService 的白名单必须是同一份知识。
        // 识别产物目录时要遍历它，所以在这里也列出
        //（不能反向依赖 LanguageService：控制台模式与测试探针会直接调本类）。
        private static readonly string[] _tagLanguages = { "zh-CN", "zh-TW", "en-US" };

        // 词典读不到时的最终兜底。与 en-US 的词保持一致，避免出现第三种格式。
        private const string FallbackCompressTag = "compressed";

        private const string FallbackExtractTag = "extracted";

        // 目录名总长上限（字符数，不是字节数）。
        //
        // 名字里含中文，必须按**字节**去想它的下游：7z.exe 收到的是 ANSI/UTF-8 命令行，
        // 中文默认代码页下一个字 2~3 字节。50 个字符最坏约 150 字节，再加上
        // 「目录路径 + 归档名 + 分卷后缀」仍能留在资源管理器与多数工具的习惯范围内。
        // 这只是一个防呆上限：真正的长路径支持由 app.manifest 的 longPathAware 负责。
        private const int MaxFolderNameLength = 50;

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

            return SafeTag(ReadTag(language, key), fallback);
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

        // 从某门语言的词典里取一条字符串值。
        //
        // 直接读编译进程序集的 xaml 资源，不依赖 WPF 宿主：
        // 语言词典被编进 `<程序集名>.g.resources`，键名是小写的
        // `resources/languages/<lang>.xaml`。控制台模式与反射探针里没有 WPF，
        // 用 ResourceDictionary 的相对 URI / pack:// 两级加载都拿不到，会静默返回 null。
        private static string ReadTag(string language, string key)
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

        // 时间戳加序号再哈希，得到不含路径分隔符的短尾巴，可安全用在目录名末尾。
        //
        // 只保留给需要「纯随机名」的调用方与测试探针；产品内两处产物目录
        // 都走 GenerateTaskFolderName，不再用这个。
        public static string GenerateSafeFolderName()
        {
            return BuildHashToken();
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
            int room = MaxFolderNameLength - tag.Length - HashTokenLength - 2;
            if (room < 1) room = 1;   // 常量被改坏时不至于下标越界，宁可变长也不崩
            if (source.Length > room) source = source.Substring(0, room);

            // 源名清洗后可能是空的（输入为空、或只剩非法字符）：
            // 这时用固定词顶上，保证名字仍是三段结构，识别与展示都不至于缺一块。
            if (source.Length == 0) source = "Archive";

            return source + "_" + tag + "_" + hash;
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

        // 生成 base64url 形态的哈希尾巴：定长、只含 [A-Za-z0-9_-]。
        private static string BuildHashToken()
        {
            string seed = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);

            long seq = Interlocked.Increment(ref _folderNameCounter);
            seed += "#" + seq.ToString(CultureInfo.InvariantCulture);

            byte[] bytes = Encoding.UTF8.GetBytes(seed);
            using (var sha256 = SHA256.Create())
            {
                string base64 = Convert.ToBase64String(sha256.ComputeHash(bytes));
                string token = base64.Replace('/', '_').Replace('+', '-').TrimEnd('=');
                return token.Length <= HashTokenLength ? token : token.Substring(0, HashTokenLength);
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
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(directory, $"{name} ({index}){extension}");
                index++;
            }
            return candidate;
        }
        #endregion
    }
}
