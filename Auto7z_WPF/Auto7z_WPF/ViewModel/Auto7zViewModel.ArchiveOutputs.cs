using System;
using System.Globalization;
using System.IO;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        #region 压缩产物与校验文件

        private void WriteChecksumFiles(string archivePath, string outputDirectory, Action<ProgressInfo> report)
        {
            // 摘要阶段只能消费压缩门禁的成功事实；失败/Unknown 即使被错误地继续调用也不得写清单。
            if (!_compressionStageSucceeded)
            {
                LastTaskFailed = true;
                return;
            }

            // **模型在这里切换：压缩结束之后，取消不再等于「这次任务没有产物」。**
            //
            // 仅当 RunCompressCommands 中每步通过 AcceptCompressionOutput 后才会进入这里。用户此时取消，
            // 取消的是「算校验值」这一步，不是「压缩」。早先这里把 produced
            // （也就是整套分卷 / 整个归档）连同清单一起删掉，并把任务报成取消：
            //
            //   · 用户看到进度到 100% 之后点了一下取消，几分钟的压缩成果就此消失；
            //   · 对 100 GB 级的任务，算校验值本身可能就要十几分钟到一小时，
            //     在这个窗口里点取消的概率一点都不低；
            //   · 而分卷被删掉一半（删到某个卷时失败）留下的是**成套但残缺**的残片，
            //     比完全没有更糟 —— 那套包已经解不开了。
            //
            // 现在的语义：取消只中止「算清单」，清单文件按「未生成」处理并如实留痕；
            // 归档产物保留，另行提示校验清单未生成；这里不设置独立的任务结果。
            // 这既符合「产物已产出就不该被撤销」的方向，也避免了半套残留。
            HashAlgorithmInfo algorithm = ChecksumAlgorithm;
            string checksumPath = GetChecksumFilePath(archivePath, algorithm);

            try
            {
                var token = CurrentToken;
                var produced = _sevenZipService.CollectChecksumFiles(archivePath, token);
                if (!produced.IsComplete)
                {
                    // 先记录收集失败；后续即使只能写部分行或写入抛错，也不能再声称任务全部成功。
                    LastTaskFailed = true;
                    if (produced.EnumerationError != null)
                        ReportChecksumWarning(EnumText.GetErrorText("Log_ChecksumEnumerationFailed",
                            "校验清单不完整：枚举压缩产物失败（{0}），仅找到 {1} 项：{2}",
                            produced.EnumerationError.GetType().Name, produced.Files.Count, outputDirectory));
                    else if (produced.Files.Count == 0)
                        ReportChecksumWarning(EnumText.GetErrorText("Log_ChecksumNoOutputs",
                            "未找到可校验的压缩产物，未生成新清单：{0}", archivePath));

                    if (produced.VolumeSequenceError != null)
                    {
                        if (CurrentRunMode == RunMode.Gui && _checksumVolumeWarning == null)
                            _checksumVolumeWarning = produced.VolumeSequenceError;
                        ReportChecksumWarning(produced.VolumeSequenceError + " — " + archivePath);
                    }

                    if (produced.SkippedVolumes != 0)
                        ReportChecksumWarning(EnumText.GetErrorText("Log_ChecksumSkippedVolumes",
                            "校验清单不完整：已跳过 {0} 个临时或卷号不规范的文件，原文件未删除：{1}",
                            produced.SkippedVolumes, outputDirectory));
                }

                using (var hashing = new HashingService())
                {
                    // 分别压缩时每份清单独立计进度，不继承上一份的 100%。
                    _batchReportedPercent = 0;
                    HashBatchResult batch = hashing.WriteChecksumManifest(produced.Files, checksumPath, algorithm,
                        p => OutputProgress(report, new ProgressInfo(p, ProgressStage.CalculatingSHA256)),
                        token, produced.IsComplete);

                    // 清单可能不完整：某个分卷读不出来时，那份 .sha256 只会列出剩下的几个。
                    // 用户拿它去校验整套包必然对不上，而原因在界面上完全不可见 ——
                    // 所以必须写进日志（Warning 级，默认阈值就能看到）并计入任务失败。
                    if (batch != null && !batch.IsComplete)
                    {
                        ReportIncompleteChecksum(batch, checksumPath);
                    }

                    // 有些文件算出了值，但读取前后的指纹不同：
                    // 读到的字节未必来自同一时刻，摘要可能已经过时。
                    // 单独报一条 —— 这与「读不出来」是两回事，混在同一句里会让用户按错误的思路排查。
                    if (batch != null && batch.ChangedDuringReadFiles.Count > 0)
                    {
                        _logService.WriteLog(
                            EnumText.GetErrorText("Log_ChecksumChangedDuringRead",
                                "校验清单中 {0} 个文件在计算期间被修改，对应的摘要可能已与磁盘内容不一致：{1}",
                                batch.ChangedDuringReadFiles.Count,
                                string.Join("; ", batch.ChangedDuringReadFiles)),
                            LogService.ErrorLevel.Warning);

                        // 与清单漏项同性质：清单在，但其中部分行已经不可信。
                        LastTaskFailed = true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 临时件由写入方回收；此处不知道最终路径的归属，不能删除任何同名文件或卷。
                ReportChecksumWarning(EnumText.GetErrorText("Log_ChecksumCancelledArchived",
                    "校验值计算被取消；压缩产物已完整保留，未生成新校验清单。若有同名文件，未作处理：{0}", checksumPath));
            }
            catch (Exception ex)
            {
                // 保留已交付的归档，由压缩收尾将清单生成失败报告为部分成功。
                LastTaskFailed = true;
                string message = EnumText.GetErrorText("Log_SHA256Failed", "生成校验文件失败：{0}", DescribeChecksumFailure(ex));
                var reason = ChecksumErrors.GetReason(ex);
                bool known = reason.HasValue && Enum.IsDefined(typeof(ChecksumFailure), reason.Value);
                ReportChecksumWarning(message, known ? null : TaskErrors.Diagnostic(ex));
            }
        }

        private static string DescribeChecksumFailure(Exception error)
        {
            string fallback = EnumText.GetErrorText("Err_ChecksumUnexpected", "无法完成校验操作。");
            switch (ChecksumErrors.GetReason(error))
            {
                case ChecksumFailure.ReadOnly:
                    return EnumText.GetErrorText("Err_ChecksumReadOnly", fallback);
                case ChecksumFailure.Conflict:
                    return EnumText.GetErrorText("Err_ChecksumConflict", fallback);
                case ChecksumFailure.DuplicateNames:
                    return EnumText.GetErrorText("Err_ChecksumDuplicateNames", fallback);
                case ChecksumFailure.Identity:
                    return EnumText.GetErrorText("Err_ChecksumIdentity", fallback);
                case ChecksumFailure.InvalidPath:
                    return EnumText.GetErrorText("Err_ChecksumInvalidPath", fallback);
                case ChecksumFailure.UnsafeManifest:
                    return EnumText.GetErrorText("Err_ChecksumUnsafeManifest", fallback);
                case ChecksumFailure.UnsafeInput:
                    return EnumText.GetErrorText("Err_ChecksumUnsafeInput", fallback);
                default:
                    return fallback;
            }
        }

        private void ReportChecksumWarning(string message, string diagnostic = null)
        {
            _logService.WriteLog(diagnostic == null ? message : message + " " + diagnostic, LogService.ErrorLevel.Warning);
            if (CurrentRunMode == RunMode.Console) WriteConsoleText(message, true);
        }

        #endregion
        #region 校验清单辅助
        /// <summary>
        /// 校验清单不完整时的收尾：写日志、必要时把「旧清单怎么了」也说清楚、并计入任务失败。
        ///
        /// 单独提出来（原先是 WriteChecksumFiles 里 30 行的内联块）的原因：
        /// 它是一段**完整的现场还原逻辑**，包含三层判断（漏了几个 / 旧清单在不在 / 要不要上控制台），
        /// 与「算校验值」本身是两件事。混在主流程里会让这段最难懂的判断被流程代码包住。
        ///
        /// 为什么必须报：用户拿一份「只有 4 行」的清单去校验一整套 5 个分卷，
        /// 必然对不上，而界面上完全看不出少了一项。
        ///
        /// 为什么「旧清单」要单独说：一个文件都没算出来时，新清单根本没写出去。
        /// 此时磁盘上若还留着上一轮的同名文件，它会被当成本次产物的校验文件 ——
        /// 「已清除」与「删不掉、请手动检查」是两种完全不同的现场，合并成一句
        /// 会让用户按错误的思路排查。
        /// </summary>
        /// <param name="batch">本次计算结果（已确认 IsComplete 为 false）。</param>
        /// <param name="checksumPath">校验清单路径。</param>
        private void ReportIncompleteChecksum(HashBatchResult batch, string checksumPath)
        {
            if (batch.FailedFiles.Count > 0)
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Log_ChecksumIncomplete",
                        "校验清单不完整：{0} 个文件中有 {1} 个无法读取，清单只包含其余的 {2} 项。缺失：{3}",
                        batch.TotalFiles, batch.FailedFiles.Count, batch.Lines.Length,
                        string.Join("; ", batch.FailedFiles)),
                    LogService.ErrorLevel.Warning);
            }

            // 一个都没算出来时清单根本没写出去。此时旧清单是否还在，
            // 直接决定用户要不要去磁盘上手动处理 —— 两种现场必须分开报。
            if (batch.Lines.Length == 0 && batch.StaleManifest != StaleManifestOutcome.NotPresent)
            {
                bool removed = batch.StaleManifest == StaleManifestOutcome.Removed;
                string staleText = EnumText.GetErrorText(
                    removed ? "Log_ChecksumManifestCleared" : "Log_ChecksumManifestStaleKept",
                    removed
                        ? "本次没有任何文件能算出校验值，未生成新的校验清单；上一轮遗留的同名校验文件已清除：{0}"
                        : "本次没有任何文件能算出校验值，且上一轮的校验文件未能确认已清除（可能仍存在），它可能与本次产物无关，请手动检查：{0}",
                    checksumPath);

                _logService.WriteLog(staleText, LogService.ErrorLevel.Warning);

                if (CurrentRunMode == RunMode.Console)
                {
                    WriteConsoleText(staleText, true);
                }
            }

            // 清单漏项与压缩时「有文件被跳过」同一性质：产物在，但内容缺了一块。
            LastTaskFailed = true;
        }

        /// <summary>
        /// 校验文件落在归档旁边，文件名取逻辑名 + 算法首选后缀：分卷 x.7z.001… 对应 x.7z.sha256。
        ///
        /// 不分卷时逻辑名就是归档本身，得到 x.7z.sha256 —— 与旧行为一致，
        /// 已有脚本按这个路径取文件不会受影响。换了算法时后缀跟着换（x.7z.sha3-256），
        /// 这正是校验工具认算法的唯一线索，写错后缀会被按另一个算法读回去。
        /// </summary>
        private static string GetChecksumFilePath(string archivePath, HashAlgorithmInfo algorithm)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return archivePath;

            string logical = SevenZipService.GetLogicalArchiveName(archivePath);
            string extension = algorithm != null ? algorithm.Extension : HashAlgorithms.Default.Extension;
            return logical + extension;
        }

        private static void DeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // 删不掉不影响原本要报的错误。
            }
        }

        #endregion

        #region 归档命名辅助

        /// <summary>
        /// 压缩产物目录名取本批首项：目录和卷号形态的文件保留原名，普通文件去扩展名。
        ///
        /// 与归档基名（<see cref="BuildArchiveBaseName"/>）刻意分开：
        /// 归档基名会在多选时追加「等 N 个」，那个后缀属于归档文件名；
        /// 目录名要短、要一眼能认，所以只取第一项，多选不在这里表达。
        /// </summary>
        private static string BuildFolderSourceName(PendingFileBatch batch)
        {
            if (batch == null || batch.IsEmpty) return null;

            var first = batch.Files[0];
            return first.IsDirectory ? first.Name : GetCompressSourceBaseName(first.Path);
        }

        /// <summary>
        /// 解压产物目录名里的「源名」：归档的逻辑名再去掉扩展名。
        ///
        /// 先归一到逻辑名是必须的：<c>x.7z.001</c> 直接剥一层只会得到 <c>x.7z</c>，
        /// 而用户认的是「x 这一套包」。逻辑名再去扩展名，任何卷号进来都落到同一个名字上。
        /// </summary>
        private static string BuildArchiveSourceName(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return null;

            string logical = SevenZipService.GetLogicalArchiveName(archivePath);
            string fileName = Path.GetFileName(logical);
            if (string.IsNullOrWhiteSpace(fileName)) return null;

            // .tar 这类复合容器的两层后缀都要剥：x.tar.zst 的源名是 x，不是 x.tar。
            string name = Path.GetFileNameWithoutExtension(logical);
            if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - 4);
            }

            return string.IsNullOrWhiteSpace(name) ? fileName : name;
        }

        private static string BuildArchiveBaseName(PendingFileBatch batch)
        {
            if (batch == null || batch.IsEmpty) return "Archive";

            var first = batch.Files[0];
            string baseName = first.IsDirectory
                ? first.Name
                : GetCompressSourceBaseName(first.Path);

            if (string.IsNullOrWhiteSpace(baseName)) baseName = "Archive";

            if (batch.Files.Count > 1)
            {
                string pattern = EnumText.GetResourceText("Archive_MergedNamePattern", "{0} 等 {1} 个");
                baseName = string.Format(CultureInfo.CurrentCulture, pattern,
                    baseName, batch.Files.Count.ToString(CultureInfo.InvariantCulture));
            }

            return baseName;
        }

        /// <summary>
        /// 压缩单个文件时的产物基名。
        ///
        /// 普通文件沿用 `xx.txt` → `xx.7z` 的老规矩（剥掉扩展名）。
        /// 但分卷例外：`ASCIIPlayer.7z.021` 若按 GetFileNameWithoutExtension 剥一层，
        /// 得到 `ASCIIPlayer.7z`，再接上 `.7z` 就成了 `ASCIIPlayer.7z.7z` ——
        /// 这个名字看起来像「压缩了 .7z 分卷」，用户根本分不清自己压的是哪一卷，
        /// 而且和真实的分卷产物 `.7z.001` 形式撞在一起，极易被误读成压缩了首卷。
        ///
        /// 所以分卷保留完整的卷名：`ASCIIPlayer.7z.021` → `ASCIIPlayer.7z.021.7z`，
        /// 一眼就能看出压的是第 021 卷。
        /// </summary>
        private static string GetCompressSourceBaseName(string path)
        {
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName)) return fileName;

            // 只对「卷名」形态（点 + 至少三位纯数字）保留全名。
            string logical = SevenZipService.GetLogicalArchiveName(path);
            if (!string.Equals(logical, path, StringComparison.OrdinalIgnoreCase))
            {
                return fileName;
            }

            return Path.GetFileNameWithoutExtension(path);
        }

        #endregion
    }
}
