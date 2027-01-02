using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 便携模式下的数据目录搬迁：把整棵数据目录从一个根移到另一个根。
    ///
    /// 为什么单独成类（从 Auto7zViewModel 提取）：
    /// 这块逻辑原本是 ViewModel 里 182 行的「便携数据目录搬迁」region，六个方法**全是 static**、
    /// 不碰任何实例状态、只依赖 AppPaths 与文件系统。它属于「文件系统搬迁」这个独立职责，
    /// 与「界面状态机」没有内聚关系 —— 放在 ViewModel 里只是因为它长在那里。
    ///
    /// 提取后 ViewModel 少 182 行，而这块逻辑可以单独推理与测试（它的核心风险是
    /// 「删到哪里」而不是「界面怎么显示」，两者的关注点完全不同）。
    ///
    /// **注意**：这里只做搬迁，不决定「该不该搬」。模式切换的判定留在 ViewModel，
    /// 因为那涉及 _isPortable 字段与日志/外壳注册等副作用。
    /// </summary>
    public static class DataDirectoryMover
    {
        /// <summary>普通模式 → 便携模式：把数据目录搬到程序目录旁的 .config 下。</summary>
        /// <returns>搬移是否成功。</returns>
        public static bool MoveToPortable()
        {
            string portableRoot = AppPaths.GetPortableRootDirectory();
            string target = Path.Combine(portableRoot, AppPaths.DataFolderName);

            string source = Path.Combine(AppPaths.GetLocalRootDirectory(), AppPaths.DataFolderName);
            return MoveWithRollback(source, target, portableRoot);
        }

        // 不能凭「文件数 + 总长度」回滚整棵目标树：同长替换不会改变总量，
        // 目标中也可能混有其他进程在搬迁期间新建的文件。只撤销本轮已证实的副本。
        private sealed class CopyJournal
        {
            public readonly Dictionary<string, CopiedFile> Files =
                new Dictionary<string, CopiedFile>(StringComparer.Ordinal);
            public readonly Dictionary<string, CopiedDirectory> Directories =
                new Dictionary<string, CopiedDirectory>(StringComparer.Ordinal);
            public readonly List<string> CreatedDirectories = new List<string>();
            public readonly List<string> Removed = new List<string>();
            public string PendingPath;
            public FileStream Pending;
            public bool CleanupStarted;
            public bool NewTarget;
            public bool Finished;
            public readonly List<Replacement> Replacements = new List<Replacement>();
            public string TargetRoot;
            public string RecoveryRoot;
            public MigrationDirectoryLock RecoveryLock;
            public FileStream Index;
        }

        // 自动搬迁涉及删除原件；不把路径、大小、时间当作不可靠文件索引的替代品。
        internal static bool SupportsIdentity(string path) => NtfsFileGuard.SupportsIdentity(path);

        // 同步入口，提示只归本次调用者；搬迁中不可经 LogService 写回正在移动的目录。
        [ThreadStatic] private static MigrationWarning _lastMigrationWarning;
        internal static string LastMigrationWarning => _lastMigrationWarning?.Diagnostic;
        internal static MigrationWarning LastMigrationDetails => _lastMigrationWarning;

        // 原诊断保留旧的拼接顺序和分隔符。只保存固定模板和本来就公开的参数，
        // 不捕获异常、文件句柄或迁移清单；调用方取得快照后，在闸外才查语言资源。
        internal sealed class MigrationWarning
        {
            private readonly string _key, _fallback;
            private readonly object[] _arguments;
            private readonly MigrationWarning _previous;
            internal string Diagnostic { get; }

            internal MigrationWarning(MigrationWarning previous, string separator, string key, string fallback, object[] arguments)
            {
                _key = key;
                _fallback = fallback;
                _arguments = arguments;
                _previous = previous;
                Diagnostic = string.Format(System.Globalization.CultureInfo.InvariantCulture, fallback, arguments)
                    + separator + previous?.Diagnostic;
            }

            internal string ForDisplay(Func<string, string, object[], string> format)
            {
                string line = format(_key, _fallback, _arguments);
                return _previous == null ? line : line + Environment.NewLine + _previous.ForDisplay(format);
            }
        }

        private static void SetWarning(string key, string fallback, params object[] arguments)
            => _lastMigrationWarning = new MigrationWarning(null, null, key, fallback, arguments);

        private static void PrependWarning(string separator, string key, string fallback, params object[] arguments)
            => _lastMigrationWarning = new MigrationWarning(_lastMigrationWarning, separator, key, fallback, arguments);

        private const string RecoverySuffix = ".auto7z-rollback";

        private const string PendingSuffix = ".auto7z-pending";

        private static string RecoveryPath(string directory, string suffix = RecoverySuffix)
        {
            string full = TrimTrailingSeparators(Path.GetFullPath(directory));
            return Path.Combine(Path.GetDirectoryName(full), "." + Path.GetFileName(full) + suffix);
        }

        private static bool IsRecoveryDirectory(string directory)
        {
            string name = Path.GetFileName(directory);
            return name.Equals(HandoffStore.DirectoryName, StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(RecoverySuffix, StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(PendingSuffix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasPendingRecovery(string directory)
        {
            try
            {
                string current = TrimTrailingSeparators(Path.GetFullPath(directory));
                if (current.Split(Path.DirectorySeparatorChar).Any(IsRecoveryDirectory))
                {
                    SetWarning("Migration_InRecovery",
                        "不能在旧版恢复区内搬迁：{0}", current);
                    return true;
                }
                // 子树迁移也不能绕过父级待处理的恢复区；不向认可根之外探测兄弟项。
                while (!string.IsNullOrEmpty(current) && IsUnderKnownRoot(current))
                {
                    // 普通根可以是盘符根；Auto7z 同级的两种记录已在上一层检查，卷根自身没有同级项。
                    string parent = Path.GetDirectoryName(current);
                    if (parent == null && current.Length == 3 && current[1] == ':'
                        && string.Equals(current, Path.GetPathRoot(current), StringComparison.OrdinalIgnoreCase)) break;
                    if (string.IsNullOrEmpty(parent)) throw new IOException("无法确认迁移记录的父目录。");
                    foreach (string suffix in new[] { PendingSuffix, RecoverySuffix })
                    {
                        string recovery = RecoveryPath(current, suffix);
                        // 不靠解析内容放行：即使空文件、损坏、异型项或不可读也须人工处置。
                        if (IsUnderKnownRoot(recovery) && (HasReparsePointAncestor(recovery)
                            || ProbeDirectory(recovery) != DirectoryProbe.Missing))
                        {
                            SetWarning("Migration_RecoveryBlocked",
                                "迁移记录或恢复区已存在或不可安全访问，请先核对并另存，勿直接删除：{0}", recovery);
                            return true;
                        }
                    }
                    current = parent;
                }
                return false;
            }
            catch
            {
                SetWarning("Migration_PendingCheck",
                    "无法核对待处理的迁移记录：{0}", directory);
                return true;
            }
        }

        private static bool MoveWithRollback(string source, string target, string portableRootToRemove,
            string portableSource = null)
        {
            _lastMigrationWarning = null;
            if (!SupportsIdentity(source) || !SupportsIdentity(target))
            {
                SetWarning("Migration_Identity",
                    "无法确认本地 NTFS 文件身份，已拒绝自动搬迁。");
                return false;
            }
            var journal = new CopyJournal
            {
                NewTarget = ProbeDirectory(target) == DirectoryProbe.Missing
            };
            bool complete = false;
            try
            {
                if (!MoveDataDirectoryCore(source, target, journal))
                {
                    if (journal.NewTarget && !journal.CleanupStarted && journal.Finished
                        && IsSafeToDeleteRecursively(target) && !HasReparsePointAncestor(target))
                    {
                        RemoveEmptyDirectory(target);
                        if (portableRootToRemove != null) RemoveEmptyDirectory(portableRootToRemove);
                    }
                    return false;
                }
                if (portableSource != null)
                {
                    RemoveEmptyDirectory(portableSource);
                    if (ProbeDirectory(portableSource) != DirectoryProbe.Missing)
                    {
                        SetWarning("Migration_PortableMarker",
                            "便携标识仍存在：{0}", portableSource);
                        return false;
                    }
                }
                complete = true;
                return complete;
            }
            finally
            {
                try { FinishReplacements(journal, complete); }
                finally { FinishPending(journal, complete); }
                // 失败时模式未切换，尽可能补回仍在使用的配置；保留目标与持久记录，不自动重试。
                if (!complete && journal.Removed.Count != 0 && (portableSource != null || portableRootToRemove != null))
                    RestoreRemovedFiles(source, target, journal);
                if (!complete && portableRootToRemove != null && ProbeDirectory(portableRootToRemove) != DirectoryProbe.Missing)
                    PrependWarning(Environment.NewLine, "Migration_PortableRemains",
                        "便携目录仍存在，下次启动可能切换模式，请先核对：{0}", portableRootToRemove);
                if (!complete && journal.CleanupStarted)
                    PrependWarning(string.Empty, "Migration_CleanupStarted",
                        "已开始清理源目录，未撤销目标副本。请先核对并另存两侧数据。");
            }
        }

        private static void UndoCopies(CopyJournal journal)
        {
            if (journal.CleanupStarted) return;
            FinishReplacements(journal, false);
            foreach (var pair in journal.Files)
            {
                if (pair.Value.Replaced) continue;
                // 方向与清源相反。原件和副本都要复核；路径或内容改变就保留副本。
                var reverse = new CopiedFile { Source = pair.Value.Target, Target = pair.Value.Source };
                DeleteOnlyIfSameFileObject(pair.Value.TargetPath, pair.Key, reverse);
            }
            for (int i = journal.CreatedDirectories.Count - 1; i >= 0; i--)
            {
                string path = journal.CreatedDirectories[i];
                if (!HasReparsePointAncestor(path)) RemoveEmptyDirectory(path);
            }
        }

        /// <summary>便携模式 → 普通模式：把数据目录搬回本地根（默认 %LOCALAPPDATA%），并清掉空的 .config。</summary>
        /// <returns>搬移是否成功。</returns>
        public static bool MoveToLocal()
        {
            _lastMigrationWarning = null;
            string portableRoot = AppPaths.GetPortableRootDirectory();
            string source = Path.Combine(portableRoot, AppPaths.DataFolderName);
            string target = Path.Combine(AppPaths.GetLocalRootDirectory(), AppPaths.DataFolderName);

            if (HasPendingRecovery(source) || HasPendingRecovery(target)) return false;
            if (ProbeDirectory(portableRoot) != DirectoryProbe.Missing && !CanClearDirectory(portableRoot)) return false;
            // .config 中有外来内容时先拒绝，避免搬空源后下次启动读到默认配置。
            try
            {
                if (Directory.Exists(portableRoot) && Directory.EnumerateFileSystemEntries(portableRoot)
                    .Any(p => !string.Equals(Path.GetFullPath(p), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            catch (Exception ex)
            {
                SetWarning("Migration_PortableCheck",
                    "无法确认便携根可清理：{0}", ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + ")");
                return false;
            }

            return MoveWithRollback(source, target, null, portableRoot);
        }

        // 只回拷本轮已经提交删除的源项。不得枚举目标树：它可能含与本轮无关的本机数据。
        private static void RestoreRemovedFiles(string source, string target, CopyJournal journal)
        {
            int missing = journal.Removed.Count;
            try
            {
                using (MigrationGate.SuspendWrites())
                {
                    if (!ValidateMigrationPaths(target, source, ProbeDirectory(target))) return;
                    using (var guard = MigrationDirectoryLock.AcquireForPublish(source, true, out _))
                    {
                        if (guard == null) return;
                        foreach (string path in journal.Removed)
                        {
                            try
                            {
                                CopiedFile receipt = journal.Files[path];
                                if (!IsPathInside(Path.GetFullPath(path), Path.GetFullPath(source))
                                    || !IsPathInside(Path.GetFullPath(receipt.TargetPath), Path.GetFullPath(target))
                                    || !guard.VerifyUnchanged(out _) || HasReparsePointAncestor(path)
                                    || ProbeDirectory(path) != DirectoryProbe.Missing) continue;
                                Directory.CreateDirectory(Path.GetDirectoryName(path));
                                if (!guard.VerifyUnchanged(out _)) continue;
                                CopyOneFileCore(receipt.TargetPath, path, journal, receipt);
                                missing--;
                            }
                            catch (Exception)
                            {
                                // 未补回的项仍计入 missing；继续尝试其它有凭据的项目。
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 由 finally 汇总仍需人工核对的项，不向锁内的外部监听器发送路径。
            }
            finally
            {
                if (missing != 0)
                    PrependWarning(Environment.NewLine, "Migration_RestoreMissing",
                        "有 {0} 项未能安全补回，请按记录核对副本：{1}", missing, target);
            }
        }

        // NTFS 目录没有普通文件的默认 ::$DATA。FileStreamInfo 返回任何流、缓冲不足、
        // 权限失败等都不准删；只有目录句柄枚举明确返回 ERROR_HANDLE_EOF 才算没有流。
        private static bool CanClearDirectory(string path)
        {
            return TryGetDirectoryIdentity(path, true, out _);
        }

        private static bool TryGetDirectoryIdentity(string path, bool requireNoStreams, out FileIdentity identity)
        {
            identity = default(FileIdentity);
            const uint backupSemantics = 0x02000000, readAttributes = 0x80;
            if (!SupportsIdentity(path) || HasReparsePointAncestor(path)) return false;
            using (var handle = CreateFileW(path, readAttributes, FILE_SHARE_ALL_IDENTITY, IntPtr.Zero,
                       OPEN_EXISTING_IDENTITY, backupSemantics | FILE_FLAG_OPEN_REPARSE_POINT_IDENTITY, IntPtr.Zero))
            {
                if (handle.IsInvalid || !NtfsFileGuard.GetFileInformationByHandle(handle, out var info)
                    || (info.FileAttributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint))
                       != (uint)FileAttributes.Directory) return false;
                identity.VolumeSerial = info.VolumeSerialNumber;
                identity.FileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                if (identity.FileIndex == 0) return false;
                if (!requireNoStreams) return true;
                if (NtfsFileGuard.HasNoDirectoryStreams(handle)) return true;
            }
            SetWarning("Migration_Streams",
                "目录有命名流或无法核实，请保留原目录：{0}", path);
            return false;
        }

        // 必须仍在原写闸内。只在收件箱已清退且原先存在时，按搬迁的空目录规则清理并核实。
        internal static bool RetireHandoffForMigration(string root)
        {
            if (!HandoffStore.RetireForMigration(root, out string directory)) return false;
            if (directory == null) return true;
            RemoveEmptyDirectory(directory);
            try { File.GetAttributes(directory); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }

        /// <summary>
        /// 删掉一个空目录。
        ///
        /// 便携判定看的是 .config 目录本身，所以「取消便携」必须真的把这个目录删掉。
        /// 目录里还有别的东西时不动它 —— 那些不是本程序的，删掉就是越权。
        /// 非空时本方法直接返回；取消便携时由调用方复查便携根并按结果设置警告。
        /// </summary>
        public static void RemoveEmptyDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                if (Directory.EnumerateFileSystemEntries(path).Any()) return;

                if (CanClearDirectory(path)) Directory.Delete(path, false);
            }
            catch
            {
                // 删不掉就留着；便携根是否清除由调用方另行判断。
            }
        }

        /// <summary>
        /// 判断某个目录是否位于「本程序的数据目录」之内，只有在其内才允许递归删除。
        ///
        /// 这是删除前的路径守卫之一。允许的范围严格限定为：
        /// <c>{便携根}/Auto7z</c> 与 <c>{本地根}/Auto7z</c> 及其子路径。
        /// </summary>
        /// <param name="directoryPath">待校验的目录。</param>
        /// <returns>允许递归删除返回 true。</returns>
        public static bool IsSafeToDeleteRecursively(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath)) return false;

            try
            {
                string full = Path.GetFullPath(directoryPath);
                string[] roots =
                {
                    Path.GetFullPath(AppPaths.GetPortableRootDirectory()),
                    Path.GetFullPath(AppPaths.GetLocalRootDirectory())
                };

                foreach (string root in roots)
                {
                    string dataDirectory = Path.GetFullPath(Path.Combine(root, AppPaths.DataFolderName));

                    if (string.Equals(full, dataDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        // **数据根目录自身也要查重解析点。**
                        //
                        // 早先这里直接返回「名字对不对」，跳过了链接检查 ——
                        // 于是一个指向 D:\ImportantData 的 Junction 只要叫 Auto7z、
                        // 位置在 .config 下，就能通过全部校验，然后被递归删除。
                        // 上一轮加的重解析点防护只在「子目录分支」里，根目录这一支漏了。
                        //
                        // 这不是补一个 if 就完事：还要检查**每一个现存祖先目录**，
                        // 因为 .config 本身也可能是链接。见下面 HasReparsePointAncestor。
                        if (!string.Equals(Path.GetFileName(full), AppPaths.DataFolderName,
                                StringComparison.Ordinal))
                        {
                            return false;
                        }

                        return !HasReparsePointAncestor(full);
                    }

                    if (full.StartsWith(dataDirectory + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        // 字符串上在数据目录内 —— 但还要确认**真的**在。
                        //
                        // 如果这条路径的最后一段（或中间某段）是重解析点，
                        // 它实际指向的可能是另一个磁盘。对这种路径做递归删除，
                        // 删掉的是外部数据。第二道防线：这里再挡一次。
                        return !HasReparsePointAncestor(full);
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>先复制整棵树，再逐项核实并清源；失败时保留无法确认归属的文件。</summary>
        /// <param name="sourceDirectory">源目录。</param>
        /// <param name="targetDirectory">目标目录。</param>
        /// <returns>搬迁并清理是否成功。</returns>
        public static bool MoveDataDirectory(string sourceDirectory, string targetDirectory)
        {
            return MoveWithRollback(sourceDirectory, targetDirectory, null);
        }

        private static bool MoveDataDirectoryCore(string sourceDirectory, string targetDirectory, CopyJournal journal)
        {
            try
            {
                // **不能用 `Directory.Exists` 的布尔值同时表达「不存在」与「无法访问」。**
                //
                // `Directory.Exists` 在权限不足、路径非法、磁盘不可用等情况下
                // 一律返回 false。早先直接
                //     if (!Directory.Exists(source))
                //     {
                //         CreateDirectory(target);
                //         return true;
                //     }
                // 于是「源目录存在但当前进程读不了」会被当成「源目录不存在」——
                // 目标目录被建出来、原有配置没迁、调用方收到**成功**，
                // 程序随即切到新数据目录，用户看到的是一套默认配置。
                // 这是典型的「错误的成功」，比报错难查得多。
                //
                // 现在用四态探测区分。
                if (!SupportsIdentity(sourceDirectory) || !SupportsIdentity(targetDirectory))
                {
                    SetWarning("Migration_Identity",
                        "无法确认本地 NTFS 文件身份，已拒绝自动搬迁。");
                    return false;
                }
                DirectoryProbe sourceState = ProbeDirectory(sourceDirectory);

                // **源与目标都必须先过前置校验，一个都不能少**（BUG-02）。
                //
                // 早先只校验了源目录，目标目录直接 `Directory.CreateDirectory` 就用。
                // 后果：程序目录旁的 `.config` 若是指向 D:\ExternalData 的 Junction，
                // 「普通模式 → 便携模式」就会一路把配置、日志、组件写进那个外部目录，
                // 目标目录也不能落在任何恢复区；搬迁不能把失败现场当成普通数据搬走。
                //
                // 现在两侧对称校验。目标校验必须在 CreateDirectory **之前** ——
                // 创建动作本身就会落到链接指向的位置，事后再查已经晚了。
                if (!ValidateMigrationPaths(sourceDirectory, targetDirectory, sourceState))
                    return false;
                if (HasPendingRecovery(sourceDirectory) || HasPendingRecovery(targetDirectory)) return false;
                // 即使调用者只选中原源侧的子树再搬往第三处，也不能绕开另一端的模式切换记录。
                if (HasPendingRecovery(Path.Combine(AppPaths.GetLocalRootDirectory(), AppPaths.DataFolderName))
                    || HasPendingRecovery(Path.Combine(AppPaths.GetPortableRootDirectory(), AppPaths.DataFolderName))) return false;

                // 收件箱不是普通数据。目标已有箱子不合并；源只允许清退空箱或纯终态票号。
                // 后续 CopyTreeItems 仍拒绝任何迟到或嵌套的收件箱，防止待办复制到另一根。
                using (MigrationGate.SuspendWrites())
                {
                    if (HasReparsePointAncestor(Path.Combine(targetDirectory, HandoffStore.DirectoryName))
                        || ProbeDirectory(Path.Combine(targetDirectory, HandoffStore.DirectoryName)) != DirectoryProbe.Missing
                        || !RetireHandoffForMigration(sourceDirectory))
                    {
                        SetWarning("Migration_Queue",
                            "请先在原数据目录的主窗口核对待处理队列，勿迁移未确认的收件记录。");
                        return false;
                    }
                }
                if (sourceState == DirectoryProbe.Missing)
                {
                    // 仍在创建后按句柄核对，不能把创建期间出现的链接当成正常目标。
                    using (var emptyTarget = MigrationDirectoryLock.AcquireOrCreate(targetDirectory, out _))
                        return emptyTarget != null && emptyTarget.VerifyUnchanged(out _);
                }

                if (sourceState == DirectoryProbe.Unreadable)
                {
                    // 存在但读不了：必须报失败，绝不能假装成功。
                    return false;
                }

                if (sourceState == DirectoryProbe.Unreachable)
                {
                    // 路径非法 / 磁盘不可用：同样报失败。
                    return false;
                }

                // **从这里开始进入写入隔离**（BUG-01 / BUG-03）。
                //
                // 下面每一步都在动被日志、配置、任务状态同时写着的那些文件。
                // 普通写入限时等闸，未获准则放弃本次写入；开闸后不自动重放。
                // 用 using 而不是手动 try/finally：中途任何异常都必须开闸，
                // 否则此后所有日志与配置写入会永久静默 —— 而程序看起来「一切正常」，
                // 只是什么都不记录了，这类故障极难排查。
                //
                // **闸门可以重入**：调用方（SetPortableMode）为了把「模式切换」这一步
                // 也纳入同一个事务，会先自己持一次闸再调用本方法；本方法这一层只加深度，
                // 真正加解锁发生在最外层。见 MigrationGate 的注释。
                using (MigrationGate.SuspendWrites())
                {
                    // **先安全创建再锁定目标目录**（BUG-05）。
                    //
                    // 早先是 `TryAcquire(target)`：目标不存在时它返回 null 且不报错，
                    // 调用方理解为「没什么可锁的」继续往下走。而首次切便携时
                    // 目标目录**通常还不存在** —— 于是最常见的那条路径上，
                    // 整个搬迁过程**从来没有锁**，T3 那个「别人在这里建联接」的窗口
                    // 完全敞开。
                    //
                    // AcquireForPublish 先经 AcquireOrCreate 创建并打开目标，再重开并复核身份：
                    // 若打开时末级对象是联接，直接拒绝。
                    //
                    // 拿不到锁就**放弃搬迁**：可能是共享冲突、系统错误，
                    // 或路径上是个链接，此时路径的稳定性无从保证，
                    // 继续搬正是 TOCTOU 想利用的状态。
                    //
                    // **源目录不在这里锁定 —— 这是修出来的第二版。**
                    // 第一版把源目录也锁了，看似更严谨，实际是个自锁：
                    // 句柄带着 DELETE 访问权且不共享，而流程最后一步恰好是
                    // 对源目录做整体删除 —— 我们把自己的路堵死了，搬迁永远返回失败。
                    // 便携模式回归测试立刻暴露了它（连普通模式都切不过去）。
                    using (MigrationDirectoryLock dirLock =
                        MigrationDirectoryLock.AcquireForPublish(targetDirectory, true, out _))
                    {
                        if (dirLock == null || HasPendingRecovery(sourceDirectory) || HasPendingRecovery(targetDirectory)
                            || HasReparsePointAncestor(Path.Combine(targetDirectory, HandoffStore.DirectoryName))
                            || ProbeDirectory(Path.Combine(targetDirectory, HandoffStore.DirectoryName)) != DirectoryProbe.Missing)
                            return false;

                        CopyThenDeleteSourceCore(sourceDirectory, targetDirectory, journal, dirLock);
                        if (!dirLock.VerifyUnchanged(out _)) return false;

                        // 保留被占用、已改变或不在复制清单内的项目，并报告迁移未完成。
                        if (Directory.EnumerateFileSystemEntries(sourceDirectory).Any()) return false;

                        // **删除之前才复查源目录，并且用「不递归」删除。**
                        //
                        // 第一版在这里加了一把源目录的锁 —— 那是个自锁：
                        // 句柄带着 DELETE 访问权且不共享，而紧接着的动作就是
                        // `Directory.Delete(sourceDirectory)`，等于把自己的路堵死，
                        // 搬迁永远返回失败。便携模式回归测试立刻把它暴露了出来
                        // （连普通模式都切不过去，因为搬迁从未成功返回）。
                        //
                        // 第二版改成：不在删除前后持有该目录的句柄，而是
                        //   1. 删除前最后一刻复查它不是重解析点；
                        //   2. **递归参数传 false**。
                        //
                        // 第 2 条是真正的安全落点：`recursive: true` 会在
                        // 「判断为空」之后、真正删除之前又新冒出一个子目录时
                        // 把那个子目录也一起删掉；而 `false` 只删空目录，
                        // 出现意外内容时直接抛 IOException，由外层捕获报失败。
                        // 加上前置的空检查，「空判断→删除」之间能做的破坏被压到最小。
                        //
                        // 这里仍然存在一个无法用路径 API 消除的窗口（TOCTOU 的本质），
                        // 如实记在这里而不是假装它不存在：
                        // 若目录在复查之后、删除之前被换成 Junction，
                        // `Directory.Delete(path, false)` 作用在联接上时删除的是**联接本身**，
                        // 不会递归进入它指向的目标 —— .NET 对重解析点有这个保护，
                        // 这也是选择「不递归」而不是「递归」的另一个理由。
                        RequireCopiedDirectory(sourceDirectory, targetDirectory, journal);
                        Directory.Delete(sourceDirectory, false);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                // 保留已有恢复提示；只把故障类别和码交给调用方，不向正在搬迁的根写日志。
                PrependWarning(string.IsNullOrEmpty(LastMigrationWarning) ? string.Empty : Environment.NewLine,
                    "Migration_Failure",
                    "数据目录搬迁失败：{0}", ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + ")");
                return false;
            }
        }

        /// <summary>
        /// 搬迁开始前的**双侧**前置校验：检查适用的路径范围和双方的重解析点，
        /// 且两者不能是同一处、不能互相包含。
        ///
        /// 这是 BUG-02 的修复落点。校验失败一律返回 false，让调用方报「切换失败」——
        /// 宁可让用户看到一次失败，也不能在用户不知情时把数据写到别处。
        ///
        /// 检查项（顺序按「越便宜越先」排）：
        ///   1. 双侧路径都必须能转换为绝对路径
        ///   2. 目标不能在源内部、源也不能在目标内部（互相包含会边搬边改自己）
        ///   3. 源未确认缺失时必须通过数据目录的删除守卫
        ///   4. 目标必须落在程序认可的根之下（防止配置改写把目标指到任意路径）
        ///   5. 双侧的每一个现存祖先都不能是重解析点
        ///
        /// 第 4 项单独存在的理由：`MoveDataDirectory` 是 public 方法，
        /// 将来若有人绕过 `MoveToPortable` / `MoveToLocal` 直接调用它，
        /// 目标就完全由调用方决定。守卫必须在这里，不能只靠上游的约定。
        /// </summary>
        /// <param name="sourceDirectory">源目录。</param>
        /// <param name="targetDirectory">目标目录。</param>
        /// <param name="sourceState">已探测出的源状态（Missing 时跳过源侧的删除守卫）。</param>
        /// <returns>允许开始搬迁返回 true。</returns>
        private static bool ValidateMigrationPaths(string sourceDirectory, string targetDirectory,
            DirectoryProbe sourceState)
        {
            string fullSource;
            string fullTarget;
            try
            {
                fullSource = Path.GetFullPath(sourceDirectory);
                fullTarget = Path.GetFullPath(targetDirectory);
            }
            catch
            {
                // 路径无法规范化（如含非法字符、超长）：不能开始。
                return false;
            }

            // --- 2. 不能互相包含 ---
            // 相同也在这里被挡下（IsPathInside 语义为「不含相等」，故需显式判等）。
            if (string.Equals(TrimTrailingSeparators(fullSource), TrimTrailingSeparators(fullTarget),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (IsPathInside(fullTarget, fullSource) || IsPathInside(fullSource, fullTarget))
            {
                // 目标在源内部：边搬边把自己刚写出来的文件再搬一遍，永不收敛。
                // 源在目标内部：目标树中还包含待清理的源树，二者不独立。
                return false;
            }

            // --- 3. 源侧：原有守卫（数据目录白名单 + 重解析点） ---
            // 源不存在时不构成威胁（不会有删除），跳过。
            if (sourceState != DirectoryProbe.Missing && !IsSafeToDeleteRecursively(fullSource))
            {
                return false;
            }

            // --- 4. 目标侧：必须落在程序认可的根之下 ---
            if (!IsUnderKnownRoot(fullTarget))
            {
                return false;
            }

            // --- 5. 双侧逐级重解析点检查 ---
            // 源已经由 IsSafeToDeleteRecursively 查过，这里只需补目标侧；
            // 但源侧在 Missing 分支上没有被查过（那时它还不存在），
            // 而「建出来的源路径上方有链接」同样会出事，所以两侧都显式再查一次。
            // 代价是几十次属性查询，搬迁本来就慢，这点开销可以忽略。
            if (HasReparsePointAncestor(fullSource)) return false;
            if (HasReparsePointAncestor(fullTarget)) return false;

            return true;
        }

        /// <summary>
        /// 目标是否落在程序认可的根目录之下：{便携根} 或 {本地根}。
        ///
        /// 判据与 <see cref="IsSafeToDeleteRecursively"/> 同源，但**语义不同**：
        /// 那个是「允许递归删除哪里」，这个是「允许往哪里写」。
        /// 删除限于根下的数据目录及其子路径；这里也接受根本身和其他子路径。
        /// 两套判据不能互换，写入前还要另查重解析点。
        ///
        /// 允许目标等于某个根：`MoveToPortable` 的目标是 `{便携根}/Auto7z`，
        /// 而便携根本身可能就是程序目录下的 `.config`，其下再没有别的层级。
        /// </summary>
        /// <param name="fullTarget">已规范化的绝对路径。</param>
        /// <returns>落在认可范围内返回 true。</returns>
        private static bool IsUnderKnownRoot(string fullTarget)
        {
            string[] roots;
            try
            {
                roots = new[]
                {
                    Path.GetFullPath(AppPaths.GetPortableRootDirectory()),
                    Path.GetFullPath(AppPaths.GetLocalRootDirectory())
                };
            }
            catch
            {
                return false;
            }

            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;

                // 等于根本身也算（TrimTrailingSeparators 处理盘符根 "C:\"）。
                if (string.Equals(TrimTrailingSeparators(fullTarget), TrimTrailingSeparators(root),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (IsPathInside(fullTarget, root)) return true;
            }

            return false;
        }

        /// <summary>
        /// <paramref name="candidate"/> 是否位于 <paramref name="root"/> **内部**（不含相等）。
        ///
        /// 与搬迁类里早先各处手写的 `StartsWith(root + 分隔符)` 相比，
        /// 它多处理了「盘符根」这一种：`Path.GetFullPath("C:\\")` 返回的字符串
        /// **已经**以分隔符结尾，再拼一个就变成 `C:\\`，而 `C:\Auto7zOutput`
        /// 并不以 `C:\\` 开头 —— 判定为「不在源内」，自包含检查整个被绕过。
        /// 实测确认：源 C:\、候选 C:\Auto7zOutput、前缀 C:\\ → StartsWith=False。
        ///
        /// 调用方须先各自 `Path.GetFullPath`。
        /// </summary>
        /// <param name="candidate">待判断的路径。</param>
        /// <param name="root">容器路径。</param>
        /// <returns>candidate 在 root 内部时返回 true。</returns>
        private static bool IsPathInside(string candidate, string root)
        {
            if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root)) return false;

            string c = TrimTrailingSeparators(candidate);
            string r = TrimTrailingSeparators(root);

            // 相等不算「在内部」。
            if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return false;

            // 把 r 的末尾分隔符整成恰好一个，再比前缀。
            string prefix = r.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? r
                : r + Path.DirectorySeparatorChar;

            return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 去掉路径末尾的分隔符，但**保留根目录自身的那个**。
        ///
        /// `C:\`         → `C:\`    （盘符根不能变成 `C:`，那是「当前目录在 C 盘」的意思）
        /// `C:\a\`       → `C:\a`
        /// `\\srv\share\` → `\\srv\share`
        /// </summary>
        /// <param name="path">已规范化的绝对路径。</param>
        /// <returns>去掉末尾多余分隔符的路径。</returns>
        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;

            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 0) return path;

            // `C:` 这种形态要补回分隔符，否则语义从「C 盘根」变成「C 盘当前目录」。
            if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed + Path.DirectorySeparatorChar;

            return trimmed;
        }

        /// <summary>目录探测结果。四态，不能用 bool 代替。</summary>
        private enum DirectoryProbe
        {
            /// <summary>确认存在且可访问。</summary>
            Present = 0,

            /// <summary>确认不存在。</summary>
            Missing = 1,

            /// <summary>存在但当前进程无法读取（权限不足等）。</summary>
            Unreadable = 2,

            /// <summary>路径非法、磁盘不可用、或其它无法判断的情形。</summary>
            Unreachable = 3,
        }

        /// <summary>
        /// 判断一个目录的四种状态。**不依赖 `Directory.Exists` 的布尔值。**
        ///
        /// 做法：用 `File.GetAttributes` 取属性。
        ///   - 成功              → 存在（再看是不是目录）
        ///   - FileNotFound      → 确认不存在
        ///   - DirectoryNotFound → 父目录不存在 → 确认不存在
        ///   - Unauthorized      → 存在但读不了（**不能当不存在**）
        ///   - 其它（IO、参数）  → 无法判断，按不可达处理（**不能当不存在**）
        /// </summary>
        /// <param name="path">待探测的目录路径。</param>
        /// <returns>四态结果。</returns>
        private static DirectoryProbe ProbeDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return DirectoryProbe.Unreachable;

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return DirectoryProbe.Missing;
            }
            catch (DirectoryNotFoundException)
            {
                return DirectoryProbe.Missing;
            }
            catch (UnauthorizedAccessException)
            {
                // 存在但读不了 —— 这正是 BUG-02 的核心场景。
                return DirectoryProbe.Unreadable;
            }
            catch
            {
                return DirectoryProbe.Unreachable;
            }

            // 取到属性但不是目录：调用方期待的是目录，按不可达处理。
            if ((attributes & FileAttributes.Directory) == 0) return DirectoryProbe.Unreachable;

            // 目录属性拿到了还不够 —— 能列目录才算可访问。
            try
            {
                using (var e = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                {
                    e.MoveNext();   // 只取第一项，不遍历全部
                }
            }
            catch (UnauthorizedAccessException)
            {
                return DirectoryProbe.Unreadable;
            }
            catch
            {
                return DirectoryProbe.Unreachable;
            }

            return DirectoryProbe.Present;
        }

        /// <summary>
        /// 搬迁一棵目录树：**先完整复制，再清理源**。
        ///
        /// ## 为什么必须分成两个阶段（P1-2）
        ///
        /// 早先这里是「每复制完一个文件就立刻删掉源文件」。看起来省空间，
        /// 实际把**单文件的原子性**错当成了**整棵目录的事务性**：
        ///
        ///     复制 a.txt → 删 a.txt → 复制 b.txt 时失败
        ///     ⇒ 源目录缺 a.txt，目标目录可能缺 b.txt，两边都不完整
        ///
        /// 更隐蔽的后果在便携模式：目标目录建出来时顺带创建了 `.config`，
        /// 而 `AppPaths.DetectPortableFromDisk()` 把「`.config` 是否存在」
        /// 当作便携的唯一判据。于是中途失败后：
        ///
        ///     · 当前进程仍认为自己处于普通模式
        ///     · 一部分数据已经在 `.config/Auto7z`，另一部分还在原处
        ///     · 用户重启 → 因为 `.config` 存在 → 进入便携模式 → 读到不完整的数据
        ///
        /// 现在改成两段：
        ///   1. `CopyTree` —— 只复制，源目录**一个字节都不动**
        ///   2. `DeleteSourceTree` —— 全部复制成功后，才逐文件比对长度并清理源
        ///
        /// 第 1 步失败时抛异常，第 2 步根本不会执行，源目录保持完整。
        /// 调用方（`MoveDataDirectory`）拿到的就是「没搬成，但数据都在」。
        ///
        /// `DeleteSourceTree` 内部仍然只删「确实位于源根之下、且长度与目标一致」的文件，
        /// 并且**单层**删除空目录（不是 `recursive: true`）：
        /// 递归删除会在「判断为空」之后、真正删除之前把新冒出来的内容一起删掉。
        ///
        /// **遇到重解析点（Junction / SymbolicLink / MountPoint）时不跟随**（2026-11-23 修复）：
        ///
        /// `Directory.GetDirectories` / `GetFiles` **会穿过 Junction 进入外部目录**。
        /// 实测：在 `src\sub\link` 建一个指向 `outside` 的 Junction 后，
        /// `Directory.GetFiles("src\sub\link")` 能读到 outside 里的文件。
        ///
        /// 如果照常递归，`IsSafeToDeleteRecursively` 那条「路径字符串在数据目录内」的
        /// 检查会通过（字符串确实在内部），但实际操作的是**外部磁盘上的真实文件** ——
        /// 可能把用户 `D:\ImportantData` 里的东西搬进数据目录，或者反过来。
        ///
        /// 迁移复制遇到重解析点或无法确认的源项就失败，不跟随链接，也不进入清源。
        /// </summary>
        private static void CopyThenDeleteSourceCore(string sourceDirectory, string targetDirectory,
            CopyJournal copied, MigrationDirectoryLock dirLock)
        {
            if (copied == null) throw new ArgumentNullException(nameof(copied));
            if (dirLock == null || !MigrationGate.IsWritingByCurrentThread
                || !string.Equals(dirLock.Path, targetDirectory, StringComparison.Ordinal))
                throw new InvalidOperationException("缺少本次迁移的独占闸或目标目录锁。");
            try
            {
                if (!dirLock.VerifyUnchanged(out string error)) throw new IOException(error);
                CopyTree(sourceDirectory, targetDirectory, copied);
                if (!dirLock.VerifyUnchanged(out error)) throw new IOException(error);
                if (!CopiedFilesUnchanged(copied))
                    throw new IOException("复制后的文件已变化、被占用或无法确认，已停止清理源目录。");
                BeginPending(copied, sourceDirectory);
                if (!dirLock.VerifyUnchanged(out error)) throw new IOException(error);
                copied.CleanupStarted = true;
                DeleteSourceTree(sourceDirectory, sourceDirectory, targetDirectory, copied);
            }
            catch
            {
                // 主搬迁路径仍在写入闸门与目标目录锁内；开始清源后不得撤回目标。
                if (!copied.CleanupStarted) UndoCopies(copied);
                throw;
            }
        }

        private struct CopiedFile
        {
            public FileIdentity Source;
            public FileIdentity Target;
            public string TargetPath;
            public bool Replaced;
            public byte[] Digest;
            public FileSecurity SourceAccess;
        }

        // 清源会改变目录时间戳；按两侧对象身份复核，不按目录时间戳或是否新建目标来认领。
        private struct CopiedDirectory
        {
            public FileIdentity Source;
            public FileIdentity Target;
        }

        private static void RequireCopiedDirectory(string source, string target, CopyJournal copied)
        {
            if (!copied.Directories.TryGetValue(source, out CopiedDirectory receipt)
                || !TryGetDirectoryIdentity(target, false, out FileIdentity destination) || !receipt.Target.SameAs(destination)
                || !TryGetDirectoryIdentity(source, true, out FileIdentity original) || !receipt.Source.SameAs(original))
                throw new IOException("目录不在复制清单内、已变化或无法确认，已停止清源：" + source);
        }

        private static bool CopiedFilesUnchanged(CopyJournal copied)
        {
            foreach (var entry in copied.Files)
            {
                // 共享读允许复制，但未必允许删除。按提交阶段的共享方式试开，不标记删除。
                if (HasReparsePointAncestor(entry.Key) || HasReparsePointAncestor(entry.Value.TargetPath)
                    || (File.GetAttributes(entry.Key) & FileAttributes.ReadOnly) != 0) return false;
                using (var source = OpenCommitFile(entry.Key, true))
                using (var target = OpenCommitFile(entry.Value.TargetPath, false))
                {
                    if (!TryGetFileIdentity(source, out FileIdentity original) || !entry.Value.Source.SameVersion(original)
                        || !TryGetFileIdentity(target, out FileIdentity copy) || !entry.Value.Target.SameVersion(copy)
                        || original.SameAs(copy) || !HasPlainData(source) || !HasPlainData(target)) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 递归**只复制、不删除**：把 <paramref name="sourceDirectory"/> 的内容复制到
        /// <paramref name="targetDirectory"/>，源目录保持完整。
        ///
        /// 这个「不删」是 P1-2 的核心。早先复制和清源交织在一起：
        /// 每复制完一个文件就立刻删掉源文件，于是中途任何一个文件失败
        /// （被占用、权限、磁盘满），**前面已经删掉的源文件就回不来了** ——
        /// 源目录残缺、目标目录也残缺，两边都不完整。
        ///
        /// 现在拆成两步：
        ///   1. `CopyTree` 只复制（本方法），源目录**一个字节都不动**
        ///   2. 全部复制成功、外层确认无误后，才由 `DeleteSourceTree` 清理源
        ///
        /// 清源前失败时源未删；进入清源后目标已可能是唯一副本，失败也保留它及旧版恢复区。
        ///
        /// **遇到重解析点（Junction / SymbolicLink / MountPoint）时不跟随**（2026-11-23 修复）：
        ///
        /// `Directory.GetDirectories` / `GetFiles` **会穿过 Junction 进入外部目录**。
        /// 实测：在 `src\sub\link` 建一个指向 `outside` 的 Junction 后，
        /// `Directory.GetFiles("src\sub\link")` 能读到 outside 里的文件。
        ///
        /// 如果照常递归，`IsSafeToDeleteRecursively` 那条「路径字符串在数据目录内」的
        /// 检查会通过（字符串确实在内部），但实际操作的是**外部磁盘上的真实文件** ——
        /// 可能把用户 `D:\ImportantData` 里的东西搬进数据目录，或者反过来。
        ///
        /// 迁移复制遇到重解析点或无法确认的源项就失败，避免漏复制后仍清源。
        /// 失败后的补回只逐项使用清源收据，不会重新遍历目标树。
        /// </summary>
        /// <param name="sourceDirectory">源目录（只读，不修改）。</param>
        /// <param name="targetDirectory">目标目录；主搬迁路径由外层持有目标根的发布锁。</param>
        /// <param name="copied">本轮清源凭据，复制前必须提供。</param>
        private static void CopyTree(string sourceDirectory, string targetDirectory, CopyJournal copied)
        {
            if (copied == null) throw new ArgumentNullException(nameof(copied));
            copied.TargetRoot = TrimTrailingSeparators(Path.GetFullPath(targetDirectory));
            CopyTreeItems(sourceDirectory, targetDirectory, copied);
            if (copied.Replacements.Count != 0) PublishReplacements(copied);
        }

        private static void CopyTreeItems(string sourceDirectory, string targetDirectory, CopyJournal copied)
        {
            if (copied == null) throw new ArgumentNullException(nameof(copied));
            var receipt = new CopiedDirectory();
            if (!TryGetDirectoryIdentity(sourceDirectory, true, out receipt.Source))
                throw new IOException("无法确认源目录身份或没有命名流。");
            if (HasReparsePointAncestor(targetDirectory)) throw new IOException("目标路径含有链接。");
            bool create = !Directory.Exists(targetDirectory);
            Directory.CreateDirectory(targetDirectory);
            if (create) copied.CreatedDirectories.Add(targetDirectory);
            if (ExistsAsReparsePoint(targetDirectory)) throw new IOException("目标目录不可用。");
            if (!TryGetDirectoryIdentity(targetDirectory, false, out receipt.Target) || receipt.Source.SameAs(receipt.Target))
                throw new IOException("无法确认独立的目标目录。");
            copied.Directories.Add(sourceDirectory, receipt);

            // **每次进入一层都复查这一层不是重解析点**（BUG-06）。
            //
            // 上一层的循环已经查过「这个子目录」了，但那是在**调用之前**。
            // 从那次检查到这里真正开始遍历，中间有窗口；TOCTOU 就住在里面。
            // 这一句把检查挪到「动手的那一刻」，窗口缩到最小。
            //
            // 注意仍然无法做到零窗口（路径式 API 的固有限制），
            // 主搬迁路径的 MigrationDirectoryLock 锁定的是目标根，
            // 不能代替这里对源目录的逐层检查。
            if (ExistsAsReparsePoint(sourceDirectory)) throw new IOException("无法确认复制源目录。");

            foreach (string file in Directory.GetFiles(sourceDirectory))
            {
                // 文件本身也可能是符号链接：搬它会把「链接」变成「内容」，
                // 或者把外部文件搬进来。迁移不能跳过后继续清源。
                if (IsRecoveryDirectory(file))
                {
                    SetWarning("Migration_ExistingRecord",
                        "请先核对并另存已有恢复记录：{0}", file);
                    throw new IOException("源目录包含待处理的恢复记录。");
                }
                if (ExistsAsReparsePoint(file))
                    throw new IOException("无法安全迁移源文件，已停止清理源目录。");

                string targetFile = Path.Combine(targetDirectory, Path.GetFileName(file));
                CopyOneFileCore(file, targetFile, copied, null);
            }

            foreach (string directory in Directory.GetDirectories(sourceDirectory))
            {
                // **Junction / SymbolicLink / MountPoint 一律不跟随、不搬运。**
                // 见方法注释里的实测说明：跟随会把外部目录的内容搬进来或搬走。
                //
                // 用 fail-closed 的 ExistsAsReparsePoint，而不是旧的 fail-open 遍历判据：
                // 这里最终要删除整棵子树，判断不了就必须当链接处理。
                if (IsRecoveryDirectory(directory))
                {
                    SetWarning("Migration_ExistingRecovery",
                        "请先核对并另存已有恢复区：{0}", directory);
                    throw new IOException("源目录包含待处理的恢复区。");
                }
                if (ExistsAsReparsePoint(directory))
                    throw new IOException("无法安全迁移源子目录，已停止清理源目录。");

                string childTarget = Path.Combine(targetDirectory, Path.GetFileName(directory));
                if (HasPendingRecovery(childTarget))
                    throw new IOException("子目录存在待处理的恢复区。");
                CopyTreeItems(directory, childTarget, copied);
            }
        }

        /// <summary>
        /// 清理**已经全部复制成功**的源目录树：先删文件，再自底向上删空目录。
        ///
        /// 只在 `CopyTree` 完整走完、且外层确认目标可用之后才调用。
        ///
        /// 清源发现清单外项目、链接或任何不确定性，立即抛出并逐层终止。
        /// 不靠最后的根目录空检推断安全，也不在失败后继续删除其他原件。
        ///
        /// 目录用 `Directory.Delete(path, false)` 单层删除：
        /// 递归删除会在「判断为空」之后、真正删除之前把新冒出来的内容一起删掉，
        /// 而这里每一层单独判断、单独删除，意外内容只会让它失败，不会让它被删。
        /// </summary>
        /// <param name="currentDirectory">当前要清理的目录。</param>
        /// <param name="sourceRoot">本次搬迁的源根（用于边界校验）。</param>
        /// <param name="targetRoot">对应的目标根（用于比对文件长度）。</param>
        /// <param name="copied">只允许删除本轮已核对的源文件和目录。</param>
        private static void DeleteSourceTree(string currentDirectory, string sourceRoot, string targetRoot,
            CopyJournal copied)
        {
            string fullRoot = Path.GetFullPath(sourceRoot);
            string fullCurrent = Path.GetFullPath(currentDirectory);

            // 边界校验：只清理确实位于本次搬迁源目录之下的那一层。
            bool isRoot = string.Equals(fullCurrent, fullRoot, StringComparison.OrdinalIgnoreCase);
            if (!isRoot && !IsPathInside(fullCurrent, fullRoot)) throw new IOException("清源路径不在源根内。");

            // 对应到目标侧的同一个子目录：源根 → 目标根，保持相对结构。
            string relative = fullCurrent.Substring(fullRoot.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetCurrent = string.IsNullOrEmpty(relative)
                ? targetRoot
                : Path.Combine(targetRoot, relative);
            RequireCopiedDirectory(currentDirectory, targetCurrent, copied);

            // 先删这一层的文件（已确认复制到目标），再递归清理子目录。
            foreach (string file in Directory.GetFiles(currentDirectory))
            {
                if (IsRecoveryDirectory(file) || ExistsAsReparsePoint(file))
                    throw new IOException("无法安全清理源文件：" + file);

                string fileName = Path.GetFileName(file);
                string targetFile = Path.Combine(targetCurrent, fileName);

                // **删源必须是「删我们复制过的那一个文件对象」，而不是「删这个路径」。**
                //
                // 只比长度不足以判断身份（P1-A）。`CopyOneFileCore` 用
                // `FileShare.Read | FileShare.Delete` 打开源文件 —— 共享 Delete 是必需的
                // （否则无法在持有句柄时完成提交），但它同时允许别的进程在这个文件上
                // 做**重命名 / 删除**。于是存在这条时序：
                //
                //   1. 我们打开源 A，复制内容到目标
                //   2. 别的进程把 A 改名，再放一个同名、同长度、内容不同的 B
                //   3. 我们比对长度 —— 通过
                //   4. `File.Delete(path)` 删掉的是 **B**
                //
                // 结果：目标里是 A，源路径上的 B 被永久删除。
                // 这不是「长度校验发现不了同长度改写」，而是**文件身份变了**。
                //
                // 判据：删除前重新按路径打开一次，比对
                // 「卷序列号 + 文件索引」，与复制时记录的身份一致才删。
                // 新冒出的源文件即使恰好有同长度的旧目标，也没有本轮凭据。
                CopiedFile receipt;
                if (!copied.Files.TryGetValue(file, out receipt) || !IsSafeToRemoveSourceFile(file, targetFile)
                    || !DeleteOnlyIfSameFileObject(file, targetFile, receipt))
                    throw new IOException("源文件不在清单、已变化或无法安全删除：" + file);
                copied.Removed.Add(file);
            }

            foreach (string child in Directory.GetDirectories(currentDirectory))
            {
                if (IsRecoveryDirectory(child) || ExistsAsReparsePoint(child))
                    throw new IOException("无法安全清理源子目录：" + child);
                DeleteSourceTree(child, sourceRoot, targetRoot, copied);
            }

            if (HasReparsePointAncestor(currentDirectory) || Directory.EnumerateFileSystemEntries(currentDirectory).Any())
                throw new IOException("无法确认源目录已清空：" + currentDirectory);

            // **源根目录本身不由这里删除。**
            //
            // 调用方（`MoveDataDirectory`）在拿回控制权后还要做三件事：
            //   ① 复核目标目录身份（VerifyUnchanged）
            //   ② 检查源目录已经为空
            //   ③ 复查源目录不是重解析点，然后 `Directory.Delete(sourceDirectory, false)`
            //
            // 若这里就把根删掉，第 ② 步会看到「目录不存在」，紧接着的
            // `Directory.EnumerateFileSystemEntries` 直接抛 DirectoryNotFoundException，
            // 被外层 catch 吞成 `return false` —— 搬迁明明成功了却报失败，
            // `.config` 留在原处，下次启动又被判成便携。
            //
            // 实测踩到：便携模式探针报「切回普通模式后便携目录仍在磁盘上」，
            // 而目标侧文件已经完整复制过去了。根因就是这里多删了一层。
            RequireCopiedDirectory(currentDirectory, targetCurrent, copied);
            if (!isRoot) Directory.Delete(currentDirectory, false);
        }

        /// <summary>
        /// 仅在源与目标仍匹配复制凭据且通过内容等复核时，才尝试标记删除源文件。
        ///
        /// **为什么必须这么做（P1-A）**
        ///
        /// `CopyOneFileCore` 用 `FileShare.Read | FileShare.Delete` 打开源文件。
        /// 共享 `Delete` 是必需的 —— 否则无法在持有句柄期间完成目标提交。
        /// 但它同时允许其它进程对该文件执行**重命名 / 删除**。于是：
        ///
        ///     1. 打开源 A 并复制
        ///     2. 别的进程把 A 改名，放入同名、同长度、内容不同的 B
        ///     3. 长度校验通过（长度确实一样）
        ///     4. 按路径删除 —— 删掉的是 B
        ///
        /// 目标保存 A，源路径上的 B 永久消失。**问题在于文件身份被换掉了**，
        /// 不是「长度校验不够严」。
        ///
        /// **做法**：删除前按路径重新取「卷序列号 + 文件索引」作为对象身份，
        /// 与目标副本交叉核对 —— 用句柄判断而不是用路径字符串，
        /// 这是唯一能证明「该路径现在还是那个对象」的方式。
        ///
        /// 判据：
        ///   · 源与目标身份必须**不同**（相同说明二者是同一对象，删源等于删目标）；
        ///   · 源和目标仍分别匹配本轮复制时的身份、长度与最后写入时间；
        ///   · 最后复核和删除使用同一个禁止并发写入、替换的源句柄；
        ///   · 任何一步取不到身份 → **不删**。判断不了就保留，
        ///     源里多留一份数据，远好于删掉一个可能是别人的文件。
        /// </summary>
        /// <param name="sourceFile">源文件路径。</param>
        /// <param name="targetFile">目标副本路径（用于交叉核对身份）。</param>
        /// <param name="receipt">从实际复制句柄及成功提交的目标取得的快照。</param>
        /// <returns>成功标记删除返回 true；任何判据不成立而未删返回 false。</returns>
        private static bool DeleteOnlyIfSameFileObject(string sourceFile, string targetFile, CopiedFile receipt)
        {
            if (HasReparsePointAncestor(sourceFile) || HasReparsePointAncestor(targetFile)) return false;
            FileIdentity sourceId;
            FileIdentity targetId;

            if (!TryGetFileIdentity(sourceFile, out sourceId)) return false;
            if (!TryGetFileIdentity(targetFile, out targetId)) return false;

            // 源与目标是同一个对象：删它就是删目标副本。
            if (sourceId.SameAs(targetId)) return false;

            // 不能把清理阶段刚看到的对象当成复制阶段的基准。
            if (!receipt.Source.SameVersion(sourceId) || !receipt.Target.SameVersion(targetId)) return false;

            using (SafeFileHandle sourceFileHandle = OpenCommitFile(sourceFile, true))
            using (SafeFileHandle targetFileHandle = OpenCommitFile(targetFile, false))
            {
                FileIdentity beforeDelete, targetBeforeDelete;
                if (!TryGetFileIdentity(sourceFileHandle, out beforeDelete)
                    || !beforeDelete.SameAs(sourceId) || !receipt.Source.SameVersion(beforeDelete)
                    || !TryGetFileIdentity(targetFileHandle, out targetBeforeDelete)
                    || !receipt.Target.SameVersion(targetBeforeDelete)
                    || !HasPlainData(sourceFileHandle) || !HasPlainData(targetFileHandle)) return false;

                // 时间戳可被还原。两个句柄都禁止写入、替换，逐块比较后在原句柄上提交。
                // 只在数据目录搬迁时执行，不对用户的压缩输入做额外扫描。
                try
                {
                    using (var source = new FileStream(sourceFileHandle, FileAccess.Read))
                    using (var target = new FileStream(targetFileHandle, FileAccess.Read))
                    {
                        if (!SameContent(source, target)
                            || (receipt.Digest != null && !receipt.Digest.SequenceEqual(Digest(target)))) return false;
                        byte deleteFile = 1;
                        return SetFileInformationByHandle(sourceFileHandle, FileDispositionInfo, ref deleteFile, 1);
                    }
                }
                catch (IOException)
                {
                    return false;
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        private static bool SameContent(FileStream source, FileStream target)
        {
            if (source.Length != target.Length) return false;
            long remaining = source.Length;
            if (remaining == 0) return true;
            int size = (int)Math.Min(remaining, 65536);
            var a = new byte[size];
            var b = new byte[size];
            while (remaining > 0)
            {
                int n = (int)Math.Min(remaining, size);
                if (source.Read(a, 0, n) != n || target.Read(b, 0, n) != n) return false;
                for (int i = 0; i < n; i++) if (a[i] != b[i]) return false;
                remaining -= n;
            }
            return true;
        }

        private const int FileDispositionInfo = FileSystemHelper.FileDispositionInfo;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
            ref byte deleteFile, uint bufferSize);

        private static SafeFileHandle OpenCommitFile(string path, bool delete)
        {
            const uint readDataAndAttributes = 0x0001 | 0x0080;
            const uint deleteAccess = 0x00010000;
            return CreateFileW(path, readDataAndAttributes | (delete ? deleteAccess : 0u),
                (uint)FileShare.Read, IntPtr.Zero, OPEN_EXISTING_IDENTITY,
                FILE_FLAG_OPEN_REPARSE_POINT_IDENTITY, IntPtr.Zero);
        }

        /// <summary>
        /// 文件对象身份：卷序列号 + 文件索引。
        ///
        /// NTFS 用它唯一标识一个对象 —— 重命名不改变身份，
        /// 而同名的另一个新文件身份必然不同。这正是「路径变了但对象没变」
        /// 与「对象被换掉了」的区分依据。
        /// </summary>
        private struct FileIdentity
        {
            public uint VolumeSerial;
            public ulong FileIndex;
            public ulong Length;
            public ulong LastWrite;

            // 元数据不是内容证明：同对象、同长度且写入时间也被还原时无法区分。
            public bool SameVersion(FileIdentity other)
            {
                return SameAs(other) && Length == other.Length && LastWrite == other.LastWrite;
            }

            public bool SameAs(FileIdentity other)
            {
                return VolumeSerial == other.VolumeSerial && FileIndex == other.FileIndex;
            }
        }

        private const uint FILE_SHARE_ALL_IDENTITY = 0x1 | 0x2 | 0x4; // Read | Write | Delete
        private const uint OPEN_EXISTING_IDENTITY = FileSystemHelper.OpenExisting;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT_IDENTITY = FileSystemHelper.FileFlagOpenReparsePoint;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        // 必须能从正在读/即将删除的那个句柄取快照，不能只对文件名采样。
        private static bool TryGetFileIdentity(SafeFileHandle handle, out FileIdentity identity)
        {
            identity = default(FileIdentity);
            if (handle == null || handle.IsInvalid || handle.IsClosed) return false;

            if (!NtfsFileGuard.GetFileInformationByHandle(handle, out var info)) return false;
            if ((info.FileAttributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;

            identity.VolumeSerial = info.VolumeSerialNumber;
            identity.FileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            if (identity.FileIndex == 0) return false;
            identity.Length = ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow;
            identity.LastWrite = ((ulong)info.LastWriteTime.High << 32) | info.LastWriteTime.Low;
            return true;
        }

        /// <summary>按路径只查元数据，不跟随末级重解析点；提交时另取不共享写、删的句柄。</summary>
        private static bool TryGetFileIdentity(string path, out FileIdentity identity)
        {
            identity = default(FileIdentity);

            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                using (SafeFileHandle handle = CreateFileW(path, 0, FILE_SHARE_ALL_IDENTITY,
                           IntPtr.Zero, OPEN_EXISTING_IDENTITY,
                           FILE_FLAG_OPEN_REPARSE_POINT_IDENTITY, IntPtr.Zero))
                {
                    return TryGetFileIdentity(handle, out identity);
                }
            }
            catch
            {
                // 打不开或查询失败：交给调用方按「判断不了」处理（不删）。
                return false;
            }
        }


        /// <summary>
        /// 删除前的长度预检：目标副本必须存在、且长度与源一致。
        ///
        /// 长度一致不能证明内容一致，但它能挡住「复制之后源又被改过」这一类
        /// —— 长度一改就不删，数据留在源里，不会凭空消失。
        /// 长度相同的静默改写无法用这种方式发现，后续还要由
        /// `DeleteOnlyIfSameFileObject` 逐块比对内容，并在凭据有摘要时核对目标摘要。
        /// 本方法通过不代表已经满足全部删除条件。
        /// </summary>
        /// <param name="sourceFile">源文件。</param>
        /// <param name="targetFile">目标副本。</param>
        /// <returns>通过长度预检返回 true。</returns>
        private static bool IsSafeToRemoveSourceFile(string sourceFile, string targetFile)
        {
            try
            {
                if (!File.Exists(targetFile)) return false;

                var sourceInfo = new FileInfo(sourceFile);
                var targetInfo = new FileInfo(targetFile);

                // 长度一致不能证明内容一致，但它能挡住「复制之后源又被改过」这一类 ——
                // 长度一改就不删，数据留在源里，不会凭空消失。
                // 长度相同的静默改写无法用这种方式发现；后续还要逐块比对，
                // 并在凭据有摘要时核对目标摘要。这里仅作预检，
                // 不单凭长度决定删除。
                //
                // **长度一致也不等于对象一致**：路径可能已被换成同名同长度的另一份文件。
                // 那一层由 DeleteOnlyIfSameFileObject 用「卷序列号 + 文件索引」判断（P1-A）。
                return sourceInfo.Length == targetInfo.Length;
            }
            catch
            {
                // 读不到信息就无法确认，保留源文件 —— 宁可多留一个文件，
                // 也不能删掉一份可能没被复制过去的数据。
                return false;
            }
        }

        // 一个有界恢复槽，位于目标的同级目录；绝不复用、清扫上一次或第三方的槽。
        // 旧文件按原句柄、同卷改名，保留字节和元数据；index.tsv 先于第一次改名刷盘。
        // 已有目标不能用 File.Replace(..., null)，也不能在检查之后按名字替换并发写入。
        private sealed class Replacement
        {
            public string SourcePath, TargetPath, BackupPath;
            public FileStream Source, Temp, Old;
            public FileIdentity Original, Previous, Staged;
            public byte[] Content;
            public bool Saved, Published;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectoryW(string path, IntPtr security);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
        private static extern bool SetRenameInfo(SafeFileHandle file, int informationClass,
            IntPtr buffer, uint size);

        private static void RenameWithoutReplace(SafeFileHandle handle, string destination)
        {
            if (HasReparsePointAncestor(destination)) throw new IOException("提交路径不安全。");
            // FILE_RENAME_INFO: BOOL(含对齐)、HANDLE、DWORD、WCHAR[]；绝对路径，禁止覆盖。
            byte[] name = new UnicodeEncoding(false, false, true).GetBytes(Path.GetFullPath(destination));
            int lengthOffset = 2 * IntPtr.Size;
            byte[] info = new byte[lengthOffset + 4 + name.Length + 2];
            BitConverter.GetBytes(name.Length).CopyTo(info, lengthOffset);
            name.CopyTo(info, lengthOffset + 4);
            IntPtr buffer = Marshal.AllocHGlobal(info.Length);
            try
            {
                Marshal.Copy(info, 0, buffer, info.Length);
                if (!SetRenameInfo(handle, 3, buffer, (uint)info.Length))  // FileRenameInfo
                    throw new IOException("无法安全发布文件，Win32 错误码 " + Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static FileStream CreateOwnedFile(string path, bool setAcl = false, bool hidden = false)
        {
            const uint readWriteDelete = 0xC0010000, writeDac = 0x40000, createNew = 1;
            var handle = CreateFileW(path, readWriteDelete | (setAcl ? writeDac : 0u), 0,
                IntPtr.Zero, createNew, FILE_FLAG_OPEN_REPARSE_POINT_IDENTITY | (hidden ? (uint)FileAttributes.Hidden : 0u), IntPtr.Zero);
            try
            {
                if (handle.IsInvalid) throw new IOException("无法独占创建迁移文件：" + path);
                return new FileStream(handle, FileAccess.ReadWrite);
            }
            catch { handle.Dispose(); throw; }
        }

        private static void DiscardOwnedFile(FileStream stream)
        {
            if (stream == null) return;
            try
            {
                byte delete = 1;
                // 只标记本轮始终持有的句柄。创建冲突、改名或删除失败时都不能按路径补删。
                if (!SetFileInformationByHandle(stream.SafeFileHandle, FileDispositionInfo, ref delete, 1))
                    throw new IOException("无法结束本轮暂存文件。");
            }
            finally { stream.Dispose(); }
        }

        private static byte[] Digest(FileStream stream)
        {
            stream.Position = 0;
            using (var hash = SHA256.Create()) return hash.ComputeHash(stream);
        }

        // 只迁移可以完整表示成一个普通数据流的文件。只复制主流再清源会丢掉 ADS；
        // 硬链接和 EFS 也不能在新对象上等价重建。清源、撤销前要在最终句柄上再查。
        internal static bool HasPlainData(SafeFileHandle handle) => NtfsFileGuard.HasPlainData(handle);

        private static FileStream OpenPrevious(string path, out FileIdentity identity)
        {
            const uint readControlDataDelete = 0x30081;
            var handle = CreateFileW(path, readControlDataDelete, (uint)FileShare.Read,
                IntPtr.Zero, OPEN_EXISTING_IDENTITY, FILE_FLAG_OPEN_REPARSE_POINT_IDENTITY, IntPtr.Zero);
            try
            {
                // 不能把旧文件上的加密、特殊流或链接语义悄悄换成普通副本。
                if (!TryGetFileIdentity(handle, out identity) || !HasPlainData(handle))
                    throw new IOException("旧目标被占用或无法安全替换：" + path);
                return new FileStream(handle, FileAccess.Read);
            }
            catch { handle.Dispose(); throw; }
        }

        private static void CopyOneFileCore(string source, string target, CopyJournal copied, CopiedFile? restore)
        {
            // 正向复制和逐项补回都属于本次事务；清源后只能凭本次收据补回，不能覆盖现存文件。
            if (copied == null) throw new ArgumentNullException(nameof(copied));
            if (!MigrationGate.IsWritingByCurrentThread || copied.CleanupStarted != restore.HasValue)
                throw new InvalidOperationException("复制阶段与迁移凭据不符。");
            if (HasReparsePointAncestor(source) || HasReparsePointAncestor(target))
                throw new IOException("复制路径含链接或不可访问。");
            bool replace = !restore.HasValue && !copied.NewTarget && File.Exists(target);
            var item = new Replacement { SourcePath = source, TargetPath = target };
            try
            {
                if (replace) item.Old = OpenPrevious(target, out item.Previous);
                if (restore.HasValue)
                {
                    // 本轮目标在复核和复制期间保持禁止写删；缺失、换对象或换版本都不导回。
                    var handle = OpenCommitFile(source, false);
                    try { item.Source = new FileStream(handle, FileAccess.Read); }
                    catch { handle.Dispose(); throw; }
                }
                else item.Source = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (!TryGetFileIdentity(item.Source.SafeFileHandle, out item.Original)
                    || item.Original.SameAs(item.Previous)
                    || !HasPlainData(item.Source.SafeFileHandle)
                    || (restore.HasValue && !restore.Value.Target.SameVersion(item.Original)))
                    throw new IOException("无法确认源文件身份或无法完整迁移该文件。");
                item.Temp = CreateOwnedFile(BuildUniqueTempPath(target), replace || restore.HasValue);
                if (replace || restore.HasValue)
                {
                    // 普通文件仍源胜出，但不可因临时文件继承父目录权限而放宽原目标 DACL。
                    var previous = restore.HasValue ? restore.Value.SourceAccess : item.Old.GetAccessControl();
                    string dacl = previous.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                    // 同目录继承的 ACL 若已一致，不重新应用，否则系统可能重新合并继承项。
                    if (dacl != item.Temp.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access))
                    {
                        var access = new FileSecurity();
                        access.SetSecurityDescriptorBinaryForm(previous.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
                        item.Temp.SetAccessControl(access);
                        if (dacl != item.Temp.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access))
                            throw new IOException("无法保持原目标访问权限。");
                    }
                }
                item.Source.CopyTo(item.Temp);
                item.Temp.Flush(true);
                if (!TryGetFileIdentity(item.Temp.SafeFileHandle, out item.Staged)
                    || item.Staged.Length != item.Original.Length) throw new IOException("无法确认临时副本。");
                item.Content = Digest(item.Temp);
                if (!item.Content.SequenceEqual(Digest(item.Source)) || !HasPlainData(item.Temp.SafeFileHandle))
                    throw new IOException("临时副本校验失败。");
                if (restore.HasValue && (!item.Content.SequenceEqual(restore.Value.Digest)
                    || !TryGetFileIdentity(item.Source.SafeFileHandle, out FileIdentity current)
                    || !restore.Value.Target.SameVersion(current) || !HasPlainData(item.Source.SafeFileHandle)))
                    throw new IOException("本轮目标已变化，不自动补回。");
                if (replace)
                {
                    // 整棵树直到最后一个子项均已读完、暂存并预检之后才提交冲突文件。
                    copied.Replacements.Add(item);
                    item = null; // 后续由事务释放句柄
                }
                else Publish(item, copied, restore);
            }
            finally { if (item != null) ReleaseFiles(item); }
        }

        private static void Publish(Replacement item, CopyJournal copied, CopiedFile? restore)
        {
            if (copied == null || copied.CleanupStarted != restore.HasValue)
                throw new InvalidOperationException("发布阶段与迁移凭据不符。");
            var sourceAccess = restore.HasValue ? null : item.Source.GetAccessControl();
            RenameWithoutReplace(item.Temp.SafeFileHandle, item.TargetPath);
            item.Published = true;
            item.Temp.Dispose();
            item.Temp = null;
            if (restore.HasValue) return; // 补回沿用正向收据，不反向登记或改变清源清单。
            if (!TryGetFileIdentity(item.TargetPath, out FileIdentity current)
                || !item.Staged.SameAs(current) || item.Original.SameAs(current)
                || current.Length != item.Original.Length) throw new IOException("无法确认已发布的目标。");
            copied.Files.Add(item.SourcePath, new CopiedFile
            {
                Source = item.Original, Target = current, TargetPath = item.TargetPath, Replaced = item.Saved,
                Digest = item.Content, SourceAccess = sourceAccess
            });
        }

        // 位于目标的同级，不放进即将删除的源树或待删除的 .config。双向及子树入口都查询它。
        // 不论是否有同名冲突，第一项清源前必须已有独占、刷盘的凭据。仅用于人工核对；
        // 崩溃后不能根据记录猜测哪些删除已提交，也不自动回放或回收旧记录。
        private static void BeginPending(CopyJournal journal, string source)
        {
            // 纯目录树也会清源；沿用 v1 的两侧根路径和列头，此时文件明细为零行。
            string path = RecoveryPath(journal.TargetRoot, PendingSuffix);
            if (!IsUnderKnownRoot(path) || HasReparsePointAncestor(path))
                throw new IOException("迁移记录路径不安全。");
            journal.PendingPath = path;
            var record = journal.Pending = CreateOwnedFile(path, true, true);
            // 索引含路径和摘要；写入前关闭继承，仅授予当前用户访问权。
            var access = new FileSecurity();
            access.SetAccessRuleProtection(true, false);
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                access.AddAccessRule(new FileSystemAccessRule(user.User, FileSystemRights.FullControl, AccessControlType.Allow));
                record.SetAccessControl(access);
                var actual = record.GetAccessControl();
                var rules = actual.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
                if (!actual.AreAccessRulesProtected || rules.Count != 1 || !(rules[0] is FileSystemAccessRule rule)
                    || rule.IsInherited || !rule.IdentityReference.Equals(user.User) || rule.AccessControlType != AccessControlType.Allow
                    || rule.FileSystemRights != FileSystemRights.FullControl || !HasPlainData(record.SafeFileHandle))
                    throw new IOException("无法保证迁移记录的访问权限或文件类型。");
            }
            using (var writer = new StreamWriter(record, new UTF8Encoding(false, true), 4096, true))
            {
                writer.WriteLine("cleanup-pending-v1\t{0}\t{1}", Path.GetFullPath(source), journal.TargetRoot);
                writer.WriteLine("source\ttarget\tsourceVolume\tsourceId\tsourceTime\ttargetVolume\ttargetId\ttargetTime\tlength\tSHA256");
                foreach (var entry in journal.Files)
                {
                    var f = entry.Value;
                    writer.WriteLine("{0}\t{1}\t{2}\t{3}\t{4}\t{5}\t{6}\t{7}\t{8}\t{9}",
                        Path.GetFullPath(entry.Key), Path.GetFullPath(f.TargetPath), f.Source.VolumeSerial,
                        f.Source.FileIndex, f.Source.LastWrite, f.Target.VolumeSerial, f.Target.FileIndex,
                        f.Target.LastWrite, f.Target.Length, BitConverter.ToString(f.Digest).Replace("-", ""));
                }
            }
            record.Flush(true);
            if (HasReparsePointAncestor(path) || !TryGetFileIdentity(record.SafeFileHandle, out FileIdentity id)
                || !TryGetFileIdentity(path, out FileIdentity current) || !id.SameAs(current))
                throw new IOException("无法核对待处理记录的身份。");
        }

        private static void FinishPending(CopyJournal journal, bool complete)
        {
            if (journal.PendingPath == null) return;
            try
            {
                // 只在模式标识也已提交后按一直持有的句柄移除，绝不按路径清理。
                if (complete && journal.Pending != null && HasPlainData(journal.Pending.SafeFileHandle))
                {
                    DiscardOwnedFile(journal.Pending);
                    return;
                }
            }
            catch (Exception)
            {
                /* 留下现场并提示 */
            }
            finally
            {
                try
                {
                    journal.Pending?.Dispose();
                }
                catch (Exception)
                {
                    // 释放失败不能掩盖迁移故障，也不能据此删除待核对的记录。
                }
            }
            if (journal.Pending == null)
                PrependWarning(Environment.NewLine, "Migration_PendingCreate",
                    "无法创建迁移记录，请检查：{0}", journal.PendingPath);
            else
                PrependWarning(Environment.NewLine, "Migration_PendingRetained",
                    "请另存两侧，并核对待处理记录，勿直接删除：{0}", journal.PendingPath);
        }

        private static void PublishReplacements(CopyJournal journal)
        {
            if (!CopiedFilesUnchanged(journal)) throw new IOException("新文件清源预检失败。");
            string root = RecoveryPath(journal.TargetRoot);
            if (!IsUnderKnownRoot(root) || HasReparsePointAncestor(root)
                || !CreateDirectoryW(root, IntPtr.Zero)) throw new IOException("无法独占创建恢复区：" + root);
            journal.RecoveryRoot = root;
            journal.RecoveryLock = MigrationDirectoryLock.AcquireForPublish(root, false, out string error);
            if (journal.RecoveryLock == null || HasReparsePointAncestor(root))
                throw new IOException(error ?? "无法锁定恢复区。");
            journal.Index = CreateOwnedFile(Path.Combine(root, "index.tsv"));
            using (var writer = new StreamWriter(journal.Index, new UTF8Encoding(false, true), 4096, true))
            {
                writer.WriteLine("backup\tpreviousPath\tvolume\tfileId\tlength\tlastWriteFileTime\tpreviousSHA256\tincomingSHA256");
                int slot = 0;
                foreach (Replacement item in journal.Replacements)
                {
                    using (var handle = OpenCommitFile(item.SourcePath, true))
                    {
                        if (!TryGetFileIdentity(handle, out FileIdentity id) || !item.Original.SameVersion(id)
                            || !HasPlainData(handle))
                            throw new IOException("冲突文件清源预检失败。");
                    }
                    string name = (++slot).ToString("D8", System.Globalization.CultureInfo.InvariantCulture) + ".old";
                    item.BackupPath = Path.Combine(root, name);
                    writer.WriteLine("{0}\t{1}\t{2}\t{3}\t{4}\t{5}\t{6}\t{7}", name, Path.GetFullPath(item.TargetPath),
                        item.Previous.VolumeSerial, item.Previous.FileIndex, item.Previous.Length, item.Previous.LastWrite,
                        BitConverter.ToString(Digest(item.Old)).Replace("-", ""),
                        BitConverter.ToString(item.Content).Replace("-", ""));
                }
            }
            journal.Index.Flush(true);
            foreach (Replacement item in journal.Replacements)
            {
                if (HasReparsePointAncestor(item.TargetPath) || !journal.RecoveryLock.VerifyUnchanged(out error)
                    || !TryGetFileIdentity(item.TargetPath, out FileIdentity id) || !item.Previous.SameVersion(id))
                    throw new IOException("原目标或恢复区身份变化。");
                RenameWithoutReplace(item.Old.SafeFileHandle, item.BackupPath);
                item.Saved = true;
                if (!TryGetFileIdentity(item.BackupPath, out FileIdentity old) || !item.Previous.SameVersion(old))
                    throw new IOException("无法核实旧版备份。");
                Publish(item, journal, null);
                item.Source.Dispose();
                item.Source = null;
            }
        }

        private static bool MatchesPublished(Replacement item, CopiedFile receipt, bool rollback)
        {
            if (HasReparsePointAncestor(item.TargetPath)) return false;
            using (var handle = OpenCommitFile(item.TargetPath, rollback))
            {
                if (!TryGetFileIdentity(handle, out FileIdentity target) || !receipt.Target.SameVersion(target)
                    || !HasPlainData(handle)) return false;
                using (var file = new FileStream(handle, FileAccess.Read))
                {
                    if (!item.Content.SequenceEqual(Digest(file))) return false;
                    if (!rollback)
                    {
                        // 提交已最终成功；仍核对现存目标，只有在它被锁定时才释放旧版本。
                        DiscardOwnedFile(item.Old);
                        item.Old = null;
                        return true;
                    }
                    if (HasReparsePointAncestor(item.SourcePath)) return false;
                    using (var source = OpenCommitFile(item.SourcePath, false))
                    {
                        if (!TryGetFileIdentity(source, out FileIdentity id) || !receipt.Source.SameVersion(id)
                            || !HasPlainData(source)) return false;
                        using (var original = new FileStream(source, FileAccess.Read))
                        {
                            if (!item.Content.SequenceEqual(Digest(original))) return false;
                            byte delete = 1;
                            return SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1);
                        }
                    }
                }
            }
        }

        private static void ReleaseFiles(Replacement item)
        {
            try
            {
                if (item.Published) item.Temp?.Dispose();
                else DiscardOwnedFile(item.Temp);
            }
            finally
            {
                try { item.Source?.Dispose(); }
                finally { item.Old?.Dispose(); }
            }
        }

        private static void FinishReplacements(CopyJournal journal, bool complete)
        {
            if (journal.Finished) return;
            journal.Finished = true;
            bool retain = false;
            for (int i = journal.Replacements.Count - 1; i >= 0; i--)
            {
                Replacement item = journal.Replacements[i];
                try
                {
                    if (!item.Saved) continue;
                    if (journal.RecoveryLock == null || !journal.RecoveryLock.VerifyUnchanged(out _)
                        || HasReparsePointAncestor(item.BackupPath)
                        || !TryGetFileIdentity(item.BackupPath, out FileIdentity id) || !item.Previous.SameVersion(id))
                        continue;
                    if (!complete && journal.CleanupStarted) continue;
                    if (item.Published && (!journal.Files.TryGetValue(item.SourcePath, out CopiedFile receipt)
                        || !MatchesPublished(item, receipt, !complete))) continue;
                    // 从未发布成功，或者已核实并撤销本轮副本；此处仍可能有第三方抢占空位。
                    if (!complete) RenameWithoutReplace(item.Old.SafeFileHandle, item.TargetPath);
                    item.Saved = false;
                }
                catch (Exception)
                {
                    retain = true;
                }
                finally
                {
                    retain |= item.Saved;
                    try { ReleaseFiles(item); }
                    catch (Exception)
                    {
                        retain = true;
                    }
                }
            }
            if (journal.RecoveryRoot == null) return;
            try
            {
                if (retain) journal.Index?.Dispose();
                else DiscardOwnedFile(journal.Index);
            }
            catch (Exception)
            {
                retain = true;
            }
            finally { journal.RecoveryLock?.Dispose(); }
            if (!retain && journal.RecoveryLock != null && !HasReparsePointAncestor(journal.RecoveryRoot))
                RemoveEmptyDirectory(journal.RecoveryRoot);
            if (retain || ProbeDirectory(journal.RecoveryRoot) != DirectoryProbe.Missing)
                PrependWarning(Environment.NewLine, "Migration_RecoveryRetained",
                    "请保留并核对旧版恢复区（如有 index.tsv，按其中的原路径核对）：{0}", journal.RecoveryRoot);
        }

        /// <summary>
        /// 路径是否「存在且是重解析点」，**无法确认时按不安全处理**。
        ///
        /// 用于删除守卫：路径**不存在**时不构成安全威胁（删不存在的东西什么也不会发生），
        /// 因此要显式区分「不存在」与「存在但是链接」。
        /// 早先守卫里直接用了旧方法 <c>IsReparsePoint</c>，
        /// 而它当时「取不到属性即返回 true」，把「待创建的子目录」也判成了不安全 ——
        /// guardcheck 报「数据目录的子目录 / 深层子目录 实际 False、预期 True」。
        ///
        /// 现行守卫除判断链接外，还要处理属性读取失败：
        /// 已知缺失与无法确认不能混为一谈。
        /// 读取成功时按 ReparsePoint 属性判断，普通文件或目录返回 false。
        /// 读取失败时只对明确表示缺失的异常返回 false。
        ///
        /// 三种情况的处置（这是 BUG-03 的修复）：
        ///   1. 路径确实不存在      → false（删不存在的东西什么都不会发生）
        ///   2. 存在且确认是链接    → true
        ///   3. **无法确认**（无权限读属性、IO 异常等） → true（拒绝）
        ///
        /// 早先是 `catch { return false; }` —— 把「无法确认是不是链接」
        /// 当成「确认不是链接」。这个函数参与的是**递归删除**的安全判断，
        /// fail-open 方向是错的：宁可拒绝一次合法删除，也不能放过一次误删。
        ///
        /// 历史上另有用于高频遍历的 <c>IsReparsePoint</c>，语义不同：
        /// 当时遍历假定路径存在，取不到属性按「刚好被删了」返回 false，
        /// 避免把正常路径大量误判成链接。
        /// 不要把这种旧遍历策略用于当前的删除守卫。
        /// </summary>
        /// <param name="path">待检查的路径。</param>
        /// <returns>存在且是重解析点（或无法确认）时返回 true。</returns>
        private static bool ExistsAsReparsePoint(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (FileNotFoundException)
            {
                // 确认不存在：不是链接，删除它什么也不会发生。
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                // 父目录都不存在：同上。
                return false;
            }
            catch
            {
                // UnauthorizedAccessException / IOException / 其它：
                // **无法确认**，按不安全处理。宁可拒绝。
                return true;
            }
        }

        /// <summary>
        /// 从 <paramref name="path"/> 向上遍历**每一个现存祖先**，其中是否有重解析点。
        ///
        /// 为什么不能只查路径本身（BUG-01 的修复）：
        /// 目录结构可能是
        ///     程序目录\.config  ->  Junction 指向别处
        ///         \Auto7z
        /// 此时 `Auto7z` 自身**不是**链接，但它的父目录 `.config` 是 ——
        /// 于是 `Auto7z` 的实际位置在另一个磁盘上。只查最后一段会漏掉这种情况。
        ///
        /// **不存在的那几层要跳过，不能停。**（2026-11-23 修复）
        ///
        /// 早先这里写的是「遇到第一个不存在的层级就 return false」，
        /// 理由「再往上都是本来就不存在的路径段，删除不会碰到它们」——
        /// 对**删除**成立，对**写入**不成立：
        ///
        ///     D:\holder  ← Junction 指向 E:\real
        ///        \Auto7z
        ///           \Auto7z.json   ← 尚不存在，正要写入
        ///
        /// 从 `Auto7z.json` 往上第一层就不存在 → 立刻 return false，
        /// 根本没走到 `holder`。而新建文件的数据落在哪，恰恰由最近的现存祖先决定。
        /// 实测确认：修复前该路径返回 False（放行），修复后返回 True（拒绝）。
        ///
        /// 任何一层「无法确认」都返回 true（拒绝删除与写入）。
        /// </summary>
        /// <param name="path">完整的绝对路径。</param>
        /// <returns>某个现存祖先（含自身）是重解析点，或无法确认时返回 true。</returns>
        private static bool HasReparsePointAncestor(string path)
        {
            string current;
            try
            {
                current = Path.GetFullPath(path);
            }
            catch
            {
                return true;
            }

            // 逐级向上，最多走到盘符根（Path.GetDirectoryName 返回 null 时停）。
            while (!string.IsNullOrEmpty(current))
            {
                // 每一层都问一次。ExistsAsReparsePoint 的三态语义已经覆盖
                // 「不存在→false」与「无法确认→true」，不需要再额外判存在性 ——
                // 无法判断时拒绝进入。
                if (ExistsAsReparsePoint(current)) return true;

                // 长路径安全版：Path.GetDirectoryName 在 .NET Framework 上不看长路径开关，
                // 路径超过 260 字符就抛 PathTooLongException —— 搬迁类早先没同步这条修复。
                string parent = FileSystemHelper.GetDirectoryNameLongPathSafe(current);

                // **取不到父目录 ≠ 走到根了。** 旧代码把「抛异常」当成「无法确认」直接
                // 返回 true（fail-closed），这条语义必须保留：把异常静默换成 false
                // 等于把「查不清」当成「没有重解析点」，而它的后果是允许递归删除。
                if (parent == null)
                {
                    // 盘符根（C:\）的正常返回值就是 null，只有非根才属于「查不清」。
                    string root = Path.GetPathRoot(current);
                    return string.Equals(current, root, StringComparison.OrdinalIgnoreCase) == false;
                }

                if (parent.Length == 0 || string.Equals(parent, current,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                current = parent;
            }

            return false;
        }

        /// <summary>
        /// 为目标文件生成临时路径候选：目标目录下的 `.moving-GUID.tmp`。
        ///
        /// 两个约束同时满足：
        ///   · **足够短且与原文件名无关**（BUG-06）—— 原文件名哪怕贴着 255 字符上限，
        ///     临时名也还是 44 个字符，不会因为拼接而超限；
        ///   · **与目标同目录** —— 暂存和按句柄发布不能跨卷，不退化为复制后删除。
        ///
        /// 名字里带 GUID 以降低撞名概率，配合 `CreateFileW` 的 `CREATE_NEW`，
        /// 即便真的撞上也会抛异常而不是覆盖 —— fail-closed。
        /// </summary>
        /// <param name="target">目标文件路径。</param>
        /// <returns>带 GUID 的临时路径候选。</returns>
        private static string BuildUniqueTempPath(string target)
        {
            string directory = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(directory)) directory = ".";

            return Path.Combine(directory, MovingTempPrefix + Guid.NewGuid().ToString("N") + MovingTempSuffix);
        }

        /// <summary>
        /// 搬迁临时文件的名字前缀。与 GUID、后缀组合后长度为固定值，
        /// **不含原文件名** —— 这是 BUG-06 的落点：原文件名合法不代表加后缀后仍合法。
        /// </summary>
        private const string MovingTempPrefix = ".moving-";

        /// <summary>搬迁临时文件的名字后缀。</summary>
        private const string MovingTempSuffix = ".tmp";

    }
}
