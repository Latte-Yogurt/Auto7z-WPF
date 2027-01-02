using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 多算法校验值计算服务。这是本项目所有校验计算的唯一入口：
    /// 压缩完成后的校验文件、测试探针、界面进度都走这里。
    ///
    /// 设计取舍：
    /// **按批次选缓冲区**：大文件顺序扫描用 1MB；总大小为正且平均不到 1MB 时
    /// 换 64KB —— 实测 5000 个 4KB 文件快约 18%。
    /// **进度单调**：基于「已处理字节 / 总字节」，一次任务内单调递增，不再每个文件都从 0 跳到 100。
    /// **坏文件跳过**：批量计算不会因为一个坏文件全废，失败的文件按已知体积补齐进度。
    /// **哈希内核复用**：逐文件重置同一内核，实测与逐文件新建结果一致。
    /// </summary>
    public class HashingService : IDisposable
    {
        // 1MB 缓冲区。这个尺寸会落到大对象堆上，但顺序扫描大文件时它明显快于小缓冲，取舍是故意的。
        private const int BufferSize = 1024 * 1024;

        // 小文件占多数时 1MB 缓冲反而是浪费：每个文件都要从 1MB 的堆块里读几 KB，
        // 而真正的成本落在逐文件的元数据往返上。实测 5000 个 4KB 文件，64KB 缓冲比 1MB 快约 18%。
        private const int SmallFileBufferSize = 64 * 1024;

        // 总大小为正且平均文件大小低于此阈值时，整批用小缓冲。
        private const long SmallFileThreshold = 1024 * 1024;

        private const int UiRefreshMs = 100;           // 进度回调节流间隔

        /// <summary>
        /// 计算一批文件，并回报哪些文件没能算出值。
        ///
        /// 为什么需要这个重载：原先只有不带失败明细的 <c>Calculate</c> 版本（已随本重载合并而移除），单个文件读取失败时被静默跳过，
        /// 调用方只拿到「成功的那几行」。于是「5 个分卷里有 1 个读不出来」会生成一份**只有 4 行**的
        /// 校验清单，而调用方既没异常也没失败状态 —— 用户以为清单覆盖了全套，实际缺一项。
        /// 哈希算错是静默的，漏项同样是静默的，所以必须把失败明细摆到调用方眼前。
        /// </summary>
        public HashBatchResult CalculateDetailed(string[] paths, HashAlgorithmInfo algorithm,
            Action<int> progress, CancellationToken cancellationToken)
        {
            return CalculateBatch(paths, algorithm, progress, cancellationToken, null);
        }

        private static HashBatchResult CalculateBatch(string[] paths, HashAlgorithmInfo algorithm,
            Action<int> progress, CancellationToken cancellationToken, string manifestPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (paths == null || paths.Length == 0) return HashBatchResult.Empty();

            HashAlgorithmInfo target = algorithm ?? HashAlgorithms.Default;

            // 先把这批路径展开成「文件列表 + 每文件大小」，展开时一并算出总大小。
            //
            // 这里不再对每个文件各做一次 File.Exists 与 FileInfo.Length：两者都是元数据往返，
            // 每次都要向文件系统重问一遍同一个文件的属性。实测 5000 个 4KB 文件时，这两项
            // 合计占掉单次计算约 45% 的时间，而这些文件本来就在同一次目录枚举里列出来过。
            // 目录分支改用 FileSystemHelper 的原生遍历，一次拿回路径与大小（同样工作量约 1/5 的耗时）；
            // 打不开的文件在下面的读取阶段被单独 catch，效果与逐条探测等价。
            var files = new List<string>();
            var fileSizes = new List<long>();
            // 枚举阶段就没能读到的子目录/路径：它们里面的文件不会进入本次计算，
            // 因此清单必然不完整，最终一并计入 FailedFiles 让调用方看见。
            var unreadablePaths = new List<string>();
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(path)) continue;
                string fullPath = path;
                try
                {
                    fullPath = Path.GetFullPath(path);

                    // 单条输入可能是文件也可能是目录，必须分清，所以这里各探一次。
                    if (File.Exists(fullPath))
                    {
                        files.Add(fullPath);
                        try
                        {
                            fileSizes.Add(new FileInfo(fullPath).Length);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch
                        {
                            fileSizes.Add(0);
                        }
                    }
                    else if (Directory.Exists(fullPath))
                    {
                        FileSystemHelper.EnumerateFilesWithSizesDetailed(fullPath, out List<string> childFiles,
                            out List<long> childSizes, out List<string> skippedDirs, cancellationToken);
                        files.AddRange(childFiles);
                        fileSizes.AddRange(childSizes);

                        // 读不进去的子目录：这里进去的文件不会出现在清单里，必须让调用方知道。
                        foreach (string skipped in skippedDirs)
                        {
                            unreadablePaths.Add(skipped);
                        }
                    }
                    else
                    {
                        // 未探测到文件或目录：可能已删除、本来就不存在或无法访问。
                        // 这里**必须**记账 —— 早先这个分支是空的，该路径被完全丢弃，
                        // 于是 TotalFiles 少算一个、IsComplete 仍然是 true，
                        // 而「少一项的清单」正是本次要消灭的那种静默不完整。
                        unreadablePaths.Add(fullPath);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // 整个输入路径都无法访问：同样要记账，否则清单会看起来完整却少了整片内容。
                    unreadablePaths.Add(fullPath);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            // 清单只保留文件名。目录展开后才能判断重名；独立计算仍返回每一行供诊断。
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool duplicateNames = false;
            bool existingManifest = manifestPath != null && File.Exists(manifestPath);
            var destination = existingManifest ? ReadFileIdentity(manifestPath) : default;
            foreach (string file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!names.Add(Path.GetFileName(file))) duplicateNames = true;
                if (!existingManifest) continue;

                // 已有目标还要核对展开成员的身份，不能仅靠字符串排除硬链接、短名等别名。
                if (ReadFileIdentity(file).Equals(destination))
                    throw ChecksumErrors.Mark(
                        new ArgumentException("校验清单不能覆盖输入文件。", nameof(manifestPath)),
                        ChecksumFailure.Conflict);
            }
            if (duplicateNames && manifestPath != null)
                throw ChecksumErrors.Mark(
                    new InvalidDataException("校验清单中存在重复的文件名，未生成清单。"),
                    ChecksumFailure.DuplicateNames);

            long totalSize = 0;
            for (int i = 0; i < fileSizes.Count; i++) totalSize = AddBytes(totalSize, fileSizes[i]);

            var results = new List<string>(files.Count);
            // 记录每个没算出来的文件：调用方据此判断清单是否完整。
            var failed = new List<string>();
            // 算出了值，但读前与读后指纹不同：摘要可能已与磁盘现状不符。
            var changed = new List<string>();
            long processedSize = 0;
            DateTime lastUi = DateTime.MinValue;
            int lastPercent = -1;

            // 缓冲区按这批文件的大小分布挑一次，不再每个文件都重建。
            byte[] buffer = new byte[ChooseBufferSize(fileSizes, totalSize)];

            // 本批复用同一个 IHashCore；这不代表复用底层算法或提供程序。
            //
            // 释放用 try/finally + 运行时判断 IDisposable，而不是给 IHashCore 加接口约束：
            //   ① 不需要显式释放资源的内核不必实现 IDisposable；
            //   ② FrameworkCore 在重置时释放前一个实例，批次结束时由 finally 释放最后一个。
            // 这里按「谁实现了就释放谁」处理，两头都不吃亏，且不改变接口契约。
            IHashCore core = target.CreateCore();
            try
            {
                core.Initialize();

                for (int i = 0; i < files.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string filePath = files[i];
                    long beforeFile = processedSize;
                    bool inProgressCallback = false;
                    try
                    {
                        // 每个文件开始前复位摘要状态，复用实例不会把上一个文件的残余带进来。
                        core.Initialize();

                        // 读前/读后各取一次「长度 + 最后写入时间」。FileShare.ReadWrite 允许别的进程
                        // 同时写这个文件，摘要照样算得出来，但读到的字节未必来自同一时刻。
                        // 即使两次指纹一致也不能排除期间发生过写入。
                        //
                        // 取不到指纹不算失败（读得到内容就说明能算），只是无法作此判断，按「未变动」处理：
                        // 这里的目标是把「可判定且确实变了」这种情况暴露出来，不是给每次读取加一道否决权。
                        bool fingerprintBefore = TryReadFingerprint(filePath, out long lengthBefore, out DateTime writeBefore);

                        using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan))
                        {
                            int bytesRead;
                            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();

                                core.Append(buffer, 0, bytesRead);
                                processedSize = AddBytes(processedSize, bytesRead);

                                var now = DateTime.UtcNow;
                                if ((now - lastUi).TotalMilliseconds >= UiRefreshMs)
                                {
                                    lastUi = now;
                                    int percent = GetPercent(processedSize, totalSize);
                                    if (percent != lastPercent)
                                    {
                                        lastPercent = percent;
                                        // 与文件间和末尾的回调一致：异常原样传播，不按读失败补偿或清旧件。
                                        inProgressCallback = true;
                                        progress?.Invoke(percent);
                                        inProgressCallback = false;
                                        cancellationToken.ThrowIfCancellationRequested();
                                    }
                                }
                            }
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        results.Add(ChecksumWriter.FormatLine(
                            ChecksumWriter.ToHex(core.Finish()), Path.GetFileName(filePath)));

                        if (fingerprintBefore
                            && TryReadFingerprint(filePath, out long lengthAfter, out DateTime writeAfter)
                            && (lengthAfter != lengthBefore || writeAfter != writeBefore))
                        {
                            // 行照样写出去（一份可能过时的清单也比没有强），但必须登记，
                            // 让调用方能提醒用户该行的摘要可能已与磁盘现状不符。
                            changed.Add(filePath);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception) when (!inProgressCallback)
                    {
                        // 单个文件失败（被占用/无权限）时按预计长度补足尚未计入的进度，不打断整体流程；
                        // 但必须把它记下来 —— 否则调用方无从知道清单少了哪一项。
                        //
                        // 越界防护不是多余的：files 与 fileSizes 目前由三条路径成对填充
                        // （单文件、目录枚举、以及 catch 里的补 0），理论上等长。
                        // 但这层不变量没有任何编译期约束，一旦将来新增一条只往 files 里加、
                        // 忘了配 fileSizes 的路径，直接索引就可能抛 ArgumentOutOfRangeException ——
                        // 而它发生在「处理失败文件」的 catch 里，会把一次可恢复的读取失败
                        // 升级成整批计算崩溃，正是本方法最该避免的事。
                        if (i < fileSizes.Count)
                            processedSize = Math.Max(processedSize, AddBytes(beforeFile, fileSizes[i]));
                        failed.Add(filePath);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    int current = GetPercent(processedSize, totalSize);
                    if (current != lastPercent)
                    {
                        lastPercent = current;
                        progress?.Invoke(current);
                    }
                }
            }
            finally
            {
                // 只有实现了 IDisposable 的内核才释放（见上面的说明）。
                var disposable = core as IDisposable;
                if (disposable != null) disposable.Dispose();
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(100);
            cancellationToken.ThrowIfCancellationRequested();
            // 枚举阶段漏掉的路径与读取阶段失败的文件，对调用方是同一件事：清单没覆盖全。
            foreach (string missing in unreadablePaths)
            {
                failed.Add(missing);
            }

            return new HashBatchResult(results.ToArray(), failed, changed) { HasDuplicateNames = duplicateNames };
        }

        // 只查元数据，不申请读取文件内容的权限；句柄共享删除，不改变后续替换或清理的锁语义。
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr security, uint disposition, uint flags, IntPtr template);

        private static (uint Volume, uint High, uint Low) ReadFileIdentity(string path, bool directory = false)
        {
            const uint backupSemantics = 0x02000000; // 目录句柄需要 FILE_FLAG_BACKUP_SEMANTICS。
            uint flags = FileSystemHelper.FileFlagOpenReparsePoint | (directory ? backupSemantics : 0);
            using (var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileSystemHelper.OpenExisting, flags, IntPtr.Zero))
            {
                if (handle.IsInvalid || !NtfsFileGuard.GetFileInformationByHandle(handle, out var info)
                    || (info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0
                    || ((info.FileAttributes & (uint)FileAttributes.Directory) != 0) != directory)
                    throw ChecksumErrors.Mark(
                        new IOException("无法确认校验清单与输入路径的文件系统身份。"),
                        ChecksumFailure.Identity);
                return (info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
            }
        }

        // 只生成比较键，绝不把去掉扩展前缀的结果用于读写。普通相对路径、斜杠和点段
        // 已经由调用处的 GetFullPath 解析；扩展路径不保证做过这些处理，不能再按普通语义猜测。
        private static string ManifestPathKey(string fullPath, out int rootLength)
        {
            const string extendedUnc = @"\\?\UNC\";
            ArgumentException InvalidPath() => ChecksumErrors.Mark(
                new ArgumentException("校验路径必须能明确解析为普通或扩展的盘符绝对路径或 UNC 路径。"),
                ChecksumFailure.InvalidPath);

            bool extended = fullPath.StartsWith(@"\\?\", StringComparison.Ordinal);
            bool unc = extended ? fullPath.StartsWith(extendedUnc, StringComparison.OrdinalIgnoreCase)
                : fullPath.StartsWith(@"\\", StringComparison.Ordinal);
            // GetDirectoryNameLongPathSafe 在 250 字符起去前缀，仅识别大写 UNC；
            // 其它拼写会把共享路径的父目录变成相对路径，不能用它检查祖先或放临时件。
            if (unc && extended && fullPath.Length >= 250 && !fullPath.StartsWith(extendedUnc, StringComparison.Ordinal))
                throw InvalidPath();
            int start = extended ? (unc ? extendedUnc.Length : 4) : (unc ? 2 : 0);
            if (!unc)
            {
                if (fullPath.Length < start + 3 || fullPath[start + 1] != ':' || fullPath[start + 2] != '\\'
                    || !((fullPath[start] >= 'A' && fullPath[start] <= 'Z') || (fullPath[start] >= 'a' && fullPath[start] <= 'z')))
                    throw InvalidPath();
            }

            string[] parts = fullPath.Substring(unc ? start : start + 3).Split('\\');
            if (unc && (parts.Length < 2 || parts[1].Length == 0)) throw InvalidPath();
            rootLength = unc ? start + parts[0].Length + 1 + parts[1].Length : start + 3;
            char[] forbidden = Path.GetInvalidFileNameChars();
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (i == parts.Length - 1 && part.Length == 0) break;
                if (part.Length == 0 || part.IndexOfAny(forbidden) >= 0 || part.EndsWith(".", StringComparison.Ordinal)
                    || part.EndsWith(" ", StringComparison.Ordinal)
                    || ((!unc || i >= 2) && Regex.IsMatch(part, @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|$)",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                    throw InvalidPath();
            }

            // 两侧都带一个尾分隔符：同一路径和子项命中，foo 与 foobar 不命中。
            return (unc ? @"\\" : "") + fullPath.Substring(start).TrimEnd('\\') + "\\";
        }

        // Directory.Exists 会把探测失败也当作 false。只有明确缺失时才允许略过该层。
        private static bool IsManifestDirectory(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        // 新清单没有自己的文件 ID。只在输入含目录时查一次目标父链，补足短名等非词法别名。
        private static HashSet<(uint, uint, uint)> ReadManifestParents(string path, int rootLength, CancellationToken token)
        {
            var parents = new HashSet<(uint, uint, uint)>();
            int end = path.LastIndexOf('\\');
            while (end >= rootLength - 1)
            {
                token.ThrowIfCancellationRequested();
                string parent = path.Substring(0, Math.Max(rootLength, end));
                if (IsManifestDirectory(parent)) parents.Add(ReadFileIdentity(parent, true));
                if (end <= rootLength) break;
                end = path.LastIndexOf('\\', end - 1);
            }
            return parents;
        }

        /// <summary>
        /// 取文件的「长度 + 最后写入时间」作为一致性指纹。取不到时返回 false，
        /// 由调用方按「无法判定」处理（不是失败）。
        ///
        /// 用 FileInfo 而不是再开一次文件流：这里只需要元数据，一次属性查询与一次文件打开的成本
        /// 差了一个数量级，而它要在每个文件上执行两次。
        /// </summary>
        private static bool TryReadFingerprint(string filePath, out long length, out DateTime lastWriteUtc)
        {
            length = -1;
            lastWriteUtc = DateTime.MinValue;

            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return false;

                length = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
                return true;
            }
            catch
            {
                // 文件在两次探测之间被删掉、目录不可达、权限变化 —— 都归为「无法判定」。
                return false;
            }
        }

        /// <summary>
        /// 本批总大小为正且平均不到 1MB 时用小缓冲，否则用 1MB 的顺序扫描缓冲。
        /// </summary>
        private static int ChooseBufferSize(List<long> fileSizes, long totalSize)
        {
            if (fileSizes.Count == 0 || totalSize <= 0) return BufferSize;

            long average = totalSize / fileSizes.Count;
            return average < SmallFileThreshold ? SmallFileBufferSize : BufferSize;
        }

        // 总量和已处理量只用于进度。超过 long 上限时饱和，不能回绕成负值。
        private static long AddBytes(long size, long count)
        {
            return count > long.MaxValue - size ? long.MaxValue : size + count;
        }

        private static int GetPercent(long processed, long total)
        {
            if (total <= 0 || processed >= total) return 100;
            if (processed <= 0) return 0;
            return (int)(processed * 100m / total);
        }

        /// <summary>
        /// 计算一套产物的校验值并写成**一份**清单。
        ///
        /// 这是校验文件的正确形态：一个归档（尤其分卷）是多文件组成的产物，
        /// 校验清单必须把这些文件全部列在一份文件里，每行一条。
        /// 早先的实现对每个分卷各调一次，产出 7 个只含一行的清单 ——
        /// 那样谁也没法用它校验一整套包。
        /// </summary>
        /// <param name="producedFiles">本次产出的全部文件，按顺序列入清单。</param>
        /// <param name="checksumFilePath">要写出的清单路径，不能与输入相同或位于输入目录内。</param>
        /// <param name="algorithm">要用的算法；为空时退回默认算法。</param>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消标记。</param>
        public HashBatchResult WriteChecksumManifest(IReadOnlyList<string> producedFiles, string checksumFilePath,
            HashAlgorithmInfo algorithm, Action<int> progress, CancellationToken cancellationToken)
        {
            return WriteChecksumManifest(producedFiles, checksumFilePath, algorithm, progress, cancellationToken, true);
        }

        internal HashBatchResult WriteChecksumManifest(IReadOnlyList<string> producedFiles, string checksumFilePath,
            HashAlgorithmInfo algorithm, Action<int> progress, CancellationToken cancellationToken, bool collectionComplete)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (producedFiles == null) return HashBatchResult.Empty();
            if (string.IsNullOrWhiteSpace(checksumFilePath)) return HashBatchResult.Empty();

            var paths = new List<string>(producedFiles.Count);
            foreach (string file in producedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(file)) paths.Add(Path.GetFullPath(file));
            }
            cancellationToken.ThrowIfCancellationRequested();
            // 公开入口的空请求仍是空操作。交付后的收集异常即使零项也必须走旧清单三态。
            if (paths.Count == 0 && collectionComplete) return HashBatchResult.Empty();

            // 先固定绝对目标，避免进度回调改变当前目录。即使路径缺失或枚举失败、最终零行，
            // 也不能把输入或其子项当成旧清单清理。遇到重解析路径或无法确认时保守拒绝。
            checksumFilePath = Path.GetFullPath(checksumFilePath);
            string manifestKey = ManifestPathKey(checksumFilePath, out int rootLength);
            if (FileSystemHelper.HasReparsePointAncestor(checksumFilePath))
                throw ChecksumErrors.Mark(
                    new IOException("无法确认校验清单路径的安全性。"),
                    ChecksumFailure.UnsafeManifest);
            HashSet<(uint, uint, uint)> parents = null;
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string inputKey = ManifestPathKey(path, out _);
                if (manifestKey.StartsWith(inputKey, StringComparison.OrdinalIgnoreCase))
                    throw ChecksumErrors.Mark(
                        new ArgumentException("校验清单不能覆盖输入或位于输入目录内。", nameof(checksumFilePath)),
                        ChecksumFailure.Conflict);
                if (FileSystemHelper.HasReparsePointAncestor(path))
                    throw ChecksumErrors.Mark(
                        new IOException("无法确认校验输入路径的安全性。"),
                        ChecksumFailure.UnsafeInput);
                if (!IsManifestDirectory(path)) continue;
                if (parents == null) parents = ReadManifestParents(checksumFilePath, rootLength, cancellationToken);
                if (parents.Contains(ReadFileIdentity(path, true)))
                    throw ChecksumErrors.Mark(
                        new ArgumentException("校验清单不能位于输入目录内。", nameof(checksumFilePath)),
                        ChecksumFailure.Conflict);
            }

            HashBatchResult batch = CalculateBatch(paths.ToArray(), algorithm, progress, cancellationToken, checksumFilePath);
            batch.CollectionIncomplete = !collectionComplete;

            // 只写一份，且把全部行一次写进去；单文件时与旧行为完全一致。
            //
            // 注意：即使 batch 不完整也照样写出已算出的那些行 —— 一份残缺但有内容的清单，
            // 比完全没有清单更有用（至少能校验其中几项）。但返回值会保留收集、读取及变化状态，
            // 由调用方决定是提示用户还是把任务判为未完全成功，绝不能静默当成完整清单。
            if (batch.Lines != null && batch.Lines.Length > 0)
            {
                ChecksumWriter.WriteCancellable(checksumFilePath, batch.Lines, null, cancellationToken);
                return batch;
            }

            // 交付后没找到产物或全部无法计算。此时不能静默保留旧清单：
            // 上一轮为同名归档生成的 .sha256 还躺在那儿，用户拿它去校验本次的包，
            // 结果必然对不上，而界面上看起来「校验文件是有的」。
            // 删掉才是诚实的：没有清单，比有一份冒充本次产物的旧清单要好。
            cancellationToken.ThrowIfCancellationRequested();
            // 由调用方按三态统一报告；底层不另写路径、异常或重复警告。
            batch.StaleManifest = DeleteStaleManifest(checksumFilePath);
            return batch;
        }

        /// <summary>
        /// 清掉上一轮遗留的校验清单，并如实回报结果。
        /// 删不掉不是致命错误，但必须让调用方知道磁盘上还留着一份与本次产物无关的清单。
        ///
        /// 这里**不用 <see cref="File.Exists"/> 判断「是否存在」**。它不保证文件可读，
        /// 也不能区分确实缺失和探测失败：同名目录占位、路径无效或
        /// 权限不足等都可能返回 false。照此报告 NotPresent，就等于在可能仍有旧清单的情况下
        /// 宣称磁盘是干净的 —— 而这正是本方法存在的理由（不让旧清单冒充本次产物）。
        /// 改用 <see cref="File.GetAttributes(string)"/>：它成功即证明「确实存在」，
        /// 抛 FileNotFoundException / DirectoryNotFoundException 才是「确实不存在」，
        /// 其余异常都是「无法确认」，一律按 RemovalFailed 上报。
        /// </summary>
        private static StaleManifestOutcome DeleteStaleManifest(string checksumFilePath)
        {
            FileAttributes attributes;

            // 第一步：确认这个路径上到底有没有东西，把「不存在」与「无法确认」分开。
            try
            {
                attributes = File.GetAttributes(checksumFilePath);
            }
            catch (FileNotFoundException)
            {
                return StaleManifestOutcome.NotPresent;
            }
            catch (DirectoryNotFoundException)
            {
                // 连父目录都不存在，这个路径上不可能有文件。
                return StaleManifestOutcome.NotPresent;
            }
            catch (Exception)
            {
                // 路径无效、盘符不可达、权限不足……都属「无法确认」。
                // 不能当成「不存在」：真有一份旧清单在那里的话，用户会拿它去校验新产物。
                return StaleManifestOutcome.RemovalFailed;
            }

            // 第二步：不改旧件属性。目录、只读文件和重解析点都保留，报告清理失败。
            try
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                    return StaleManifestOutcome.RemovalFailed;

                File.Delete(checksumFilePath);
            }
            catch (Exception)
            {
                return StaleManifestOutcome.RemovalFailed;
            }

            // 第三步：删除后再确认一次。仍然拿不到「不存在」的明确答案，就不能报 Removed。
            try
            {
                File.GetAttributes(checksumFilePath);
                // 还能读到属性 —— 文件还在，删除没有生效。
                return StaleManifestOutcome.RemovalFailed;
            }
            catch (FileNotFoundException)
            {
                return StaleManifestOutcome.Removed;
            }
            catch (DirectoryNotFoundException)
            {
                return StaleManifestOutcome.Removed;
            }
            catch (Exception)
            {
                return StaleManifestOutcome.RemovalFailed;
            }
        }

        public void Dispose()
        {
            // 本类不持有需要释放的非托管资源，保留 Dispose 以支持 using 语法。
            GC.SuppressFinalize(this);
        }
    }
}
