using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        // 只有压缩命令逐步通过 AcceptCompressionOutput 门禁后，摘要取消文案才可声称归档完整保留。
        // 该事实按每次 StartCompressCore 复位，避免失败批次沿用上一份成功批次的状态。
        private bool _compressionStageSucceeded;
        private TaskStateService.CompressionFinish _checksumFinish;
        private string _checksumVolumeWarning;

        private void FinishOutputTask()
        {
            if (_checksumFinish == null) TaskStateService.MarkTaskFinished();
            else _checksumFinish.Retry();
        }

        #region 压缩分发
        private void CompressFiles(PendingFileBatch batch, Action<ProgressInfo> report)
        {
            // 解压或前一阶段的失败不能污染压缩自己的 partial 判定；任务总失败状态仍需保留。
            bool failureBeforeCompression = LastTaskFailed;
            LastTaskFailed = false;
            try
            {
                CompressFilesCore(batch, report);
                // 分别压缩也要等整批汇总后再显示首个卷号警告，避免被完成文案覆盖或盖住失败。
                if (_checksumVolumeWarning != null && IsResultWarning)
                    SetResult(_checksumVolumeWarning, ResultSeverity.Warning);
                if (failureBeforeCompression && !LastTaskFailed)
                {
                    // 最后一项压缩成功不代表混合批次全部成功。控制台与窗口显示同一批次结论。
                    // 预检剔除无效输入时，压缩阶段本身已报告「未完全成功」。
                    if (!IsResultWarning) ReportTaskResult(false, ResultText, partial: true);
                    SetResult(EnumText.GetFormattedText("Console_TaskPartial", "未完全成功：{0}", ResultText), ResultSeverity.Warning);
                }
            }
            finally
            {
                _checksumVolumeWarning = null;
                LastTaskFailed |= failureBeforeCompression;
            }
        }

        private void CompressFilesCore(PendingFileBatch batch, Action<ProgressInfo> report)
        {
            var files = batch.Files;
            if (batch.IsEmpty)
            {
                CompleteWithoutWork(report);
                return;
            }

            ReportTaskStart("Console_CompressStart", "开始压缩：{0}",
                string.Join("; ", files.Select(f => f.Path)));

            if (files.Count > 1)
            {
                if (AskPackInOneFile())
                {
                    _logService.WriteLog(EnumText.GetErrorText("Log_ChoseMerge", "用户选择合并为单个压缩包，共 {0} 个文件", files.Count), LogService.ErrorLevel.Info);
                    StartCompress(batch, report);
                }
                else
                {
                    _logService.WriteLog(EnumText.GetErrorText("Log_ChoseSeparate", "用户选择不合并，{0} 个文件分别压缩", files.Count), LogService.ErrorLevel.Info);
                    CompressEach(files, report);
                }
                return;
            }

            StartCompress(batch, report);
        }

        #endregion
        #region 压缩命令执行

        // 只需要知道是否超过分卷阈值，不把提前结束的体积当成文件精确大小。
        private long MeasureVolumeInput(PendingFileBatch batch, SevenZipService.VolumeSpecState volumeState, long volumeBytes)
        {
            switch (volumeState)
            {
                case SevenZipService.VolumeSpecState.Valid:
                    // 体积只用于判断要不要分卷，读失败不该中断压缩 —— 但「没读全」必须留痕，
                    // 否则用户遇到「该分卷却没分」时日志里一个字都没有，只能靠猜。
                    // 两种不完整都计数：整条读不出来，以及读到了但有子树被跳过。
                    long measured = batch.MeasureForVolume(volumeBytes, FileSystemHelper.GetSizeForVolume,
                        CurrentToken, out int sizeMisses);

                    if (sizeMisses > 0)
                    {
                        _logService.WriteLog(
                            EnumText.GetErrorText("Log_SizeEstimateIncomplete",
                                "体积统计未能读全：{0} 个输入路径读取失败，分卷判断可能偏保守（压缩本身不受影响）",
                                sizeMisses),
                            LogService.ErrorLevel.Warning);
                    }
                    return measured;

                case SevenZipService.VolumeSpecState.ExplicitlyOff:
                    // 填 0 是用户的明确选择，不是错误；启用 Info 时可记录本次未分卷的原因。
                    _logService.WriteLog(
                        EnumText.GetErrorText("Log_VolumeSplitDisabled", "分卷大小设为 0，本次不进行分卷（该值是合法的禁用开关）"),
                        LogService.ErrorLevel.Info);
                    break;

                case SevenZipService.VolumeSpecState.Invalid:
                    // 非法值不阻断任务：按不分卷继续压缩，但必须让用户从日志里看到配置写错了。
                    _logService.WriteLog(
                        EnumText.GetErrorText("Log_VolumeInvalid", "分卷大小无效（{0}），已按不分卷处理", Volume),
                        LogService.ErrorLevel.Warning);
                    break;
            }
            return 0;
        }

        private void StartCompress(PendingFileBatch batch, Action<ProgressInfo> report)
        {
            _checksumFinish = null;
            try
            {
                StartCompressCore(batch, report);
            }
            finally
            {
                // 单个输出目录就是一个持久化 job，不能等整批全部完成才释放锁。
                FinishOutputTask();
            }
        }

        private void StartCompressCore(PendingFileBatch batch, Action<ProgressInfo> report)
        {
            // 每个压缩批次独立取证；失败/Unknown 不得继承上一份成功批次的摘要资格。
            _compressionStageSucceeded = false;
            // **先报「准备中」再干活。**
            //
            // 从这里到 7-Zip 吐出第一行进度之间，有一串真实耗时的准备动作：
            //   提取组件 → 校验输出路径 → 按需估量体积（可提前结束）→ 准备产物目录
            // 大文件/大目录时这段可能几十秒，而这期间原本**一个进度事件都没有**，
            // 界面停在模式名上、命令行一行不输出 —— 用户以为程序没反应。
            //
            // 必须放在 EnsureComponents 之前：那一步也可能很慢（首次运行要释放 7z）。
            report(new ProgressInfo(0, ProgressStage.Preparing));

            if (!EnsureComponents(report)) return;

            string validatedOutputPath = ValidateOutputPath();
            var runtimeConfig = BuildCompressConfig();
            _logService.WriteLog(EnumText.GetErrorText("Log_CompressStageStarted",
                "压缩阶段开始：format={0}, inputs={1}", runtimeConfig.Format, batch.Files.Count), LogService.ErrorLevel.Info);
            var volumeState = SevenZipService.ResolveVolumeSpec(runtimeConfig.Format, runtimeConfig.Volume, out long volumeBytes);
            runtimeConfig.TotalSize = MeasureVolumeInput(batch, volumeState, volumeBytes);
            // 扫描期间取消不应创建 owner 或空目录。
            CurrentToken.ThrowIfCancellationRequested();

            // 命名上下文在**流程起点**一次定下：源名取本批第一个输入项，任务类型是压缩。
            // 显式提供上下文，不依赖建目录时按首项路径推导的兼容逻辑。
            TaskFolderContext folderContext = TaskFolderContext.ForCompress(BuildFolderSourceName(batch));

            string taskArchiveFormat = runtimeConfig.Format == ArchiveFormat.Tar && runtimeConfig.Zstd
                ? "Tar+Zstd" : runtimeConfig.Format.ToString();
            // 登记前确定本次计划的归档名；这不表示恢复清理只会删除同名文件。
            string archiveName = SevenZipService.BuildArchiveName(BuildArchiveBaseName(batch), runtimeConfig);
            if (!_sevenZipService.TryPreparePlannedOutput(validatedOutputPath, batch.Files, folderContext,
                taskArchiveFormat, archiveName, out string outputDirectory, out Exception pathError))
            {
                FailWithError(pathError, report);
                return;
            }

            var finish = new TaskStateService.CompressionFinish(outputDirectory);
            string archivePath = FileSystemHelper.MakeUniqueFilePath(outputDirectory, archiveName);
            if (!string.Equals(archivePath, Path.Combine(outputDirectory, archiveName), StringComparison.Ordinal))
            {
                // 登记后有其他文件或目录占位，不能改名偏离计划，也不能按失败产物清理。
                FailWithError(TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_ArchivePathOccupied",
                    "归档或中间文件路径已被占用，未启动压缩：{0}", archiveName)), "Err_ArchivePathOccupied"), report);
                return;
            }

            IDisposable inputList = null;
            try
            {
                List<string> commands;
                try
                {
                    commands = _sevenZipService.BuildTaskCompressCommands(
                        batch.Files.Select(f => f.Path).ToArray(), runtimeConfig, archivePath, out inputList);
                    if (commands.Count == 0)
                        throw TaskErrors.Mark(new ArgumentException(EnumText.GetErrorText("Err_BuildCompressCommand", "无法构建压缩命令")), "Err_BuildCompressCommand");
                }
                catch (Exception ex)
                {
                    TaskStateService.CleanupFailedCompression(outputDirectory);
                    FailWithError(ex, report);
                    return;
                }
                // RunCompressCommands 只有在每步 AcceptCompressionOutput 门禁通过时才返回 true。
                if (!RunCompressCommands(commands, archivePath, outputDirectory, report)) return;
                // 到达这里即表示所有压缩步骤均通过门禁；失败路径保留复位的 false。
                _compressionStageSucceeded = true;
            }
            finally
            {
                inputList?.Dispose();
            }

            if (GenerateSHA256)
            {
                // 命令验收不等于崩溃保护已收尾；在枚举、计算或写清单之前确认本轮正常结案。
                _checksumFinish = finish;
                if (finish.TryFinishBeforeChecksum())
                    WriteChecksumFiles(archivePath, outputDirectory, report);
                else
                    ReportChecksumWarning(EnumText.GetErrorText("Log_ChecksumFinishUnconfirmed",
                        "压缩任务收尾未能完全确认，已跳过校验，未生成新校验清单：{0}", archivePath));
            }

            report(new ProgressInfo(100, ProgressStage.Finished));
            string doneText = EnumText.GetResourceText("Result_CompressDone", "压缩完成");
            // 有失败标记或跳过的输入时，不能把产出归档当作完全成功。
            // 结果行仍用完成文案，以黄色警告区分；控制台按 partial 上报。
            // 这里不用红色失败状态，以区分归档未能交付的情形。
            bool partial = LastTaskFailed || LastRejectedInputCount > 0;
            SetResult(doneText, partial ? ResultSeverity.Warning : ResultSeverity.Success);
            ReportTaskResult(!partial, doneText, partial: partial);
        }

        #endregion
        #region 压缩参数与命令执行
        private AppConfig BuildCompressConfig()
        {
            return new AppConfig
            {
                Format = Format,
                Volume = Volume,
                Password = Password,
                Zstd = Zstd,
                IsSolidMode = IsSolidMode,
                IsEncFileName = IsEncFileName,
                CompressionLevel = CompressionLevel,
                RuntimeMode = RuntimeMode,
                UnzipPassword = UnzipPassword
            };
        }


        private bool AcceptCompressionOutput(CommandResult result, string path, string directory, Action<ProgressInfo> report)
        {
            if (!result.Succeeded)
            {
                TaskStateService.CleanupFailedCompression(directory);
                FailFromCommand(result, report, result.Cancelled);
                return false;
            }

            if (!_sevenZipService.ArchiveExists(path))
            {
                TaskStateService.CleanupFailedCompression(directory);
                FailWithError(TaskErrors.Mark(new FileNotFoundException(EnumText.GetErrorText("Err_ArchiveNotCreated",
                    "压缩命令已结束，但未生成压缩文件：{0}", path)), "Err_ArchiveNotCreated"), report);
                return false;
            }

            bool uncertain = result.Outcome == CommandOutcome.Partial || result.OutputTruncated || CurrentToken.IsCancellationRequested;
            ArchiveIntegrity integrity = ArchiveVerifier.CheckCompressionOutput(path, directory, uncertain);
            if (integrity == ArchiveIntegrity.Intact) return true;

            // Unknown 不授权删除，也不允许进入“已完成”警告或摘要阶段。
            string detail = "7-Zip: exit=" + result.ExitCode + ", integrity=" + integrity + ", " + path;
            _logService.WriteLog(detail, LogService.ErrorLevel.Warning);
            if (integrity == ArchiveIntegrity.Incomplete) TaskStateService.CleanupFailedCompression(directory);
            if (CurrentToken.IsCancellationRequested) FailFromCommand(result, report, cancelled: true);
            else
            {
                string displayMessage = integrity == ArchiveIntegrity.Incomplete
                    ? EnumText.GetErrorText("Err_ArchiveIncomplete", "压缩文件不完整，请勿使用该产物：{0}", path)
                    : EnumText.GetErrorText("Err_ArchiveIntegrityUnknown", "无法确认压缩文件是否完整，已保留产物供检查：{0}", path);
                FailWithErrorCore(new InvalidDataException(detail), report, displayMessage);
            }
            return false;
        }

        private bool RunCompressCommands(List<string> commands, string archivePath, string outputDirectory, Action<ProgressInfo> report)
        {
            var produced = new List<string> { archivePath };
            var warnings = new List<CommandResult>();

            for (int i = 0; i < commands.Count; i++)
            {
                if (i > 0)
                {
                    produced.Add(SevenZipService.BuildIntermediateTarPath(archivePath));
                }

                var result = _sevenZipService.ExecuteCompression(commands[i],
                    p => report(new ProgressInfo(p, ProgressStage.Compressing)), CurrentToken, outputDirectory);
                ObserveTaskCommand(result);

                // 进程先于取消轮询退出时，终止码 1 与普通警告无法区分。
                // 每步都先核对产物；不能把中断的 tar 再压成看似正常的 zstd。
                string stepPath = i + 1 == commands.Count ? archivePath : SevenZipService.BuildIntermediateTarPath(archivePath);
                if (!AcceptCompressionOutput(result, stepPath, outputDirectory, report)) return false;
                if (result.Outcome == CommandOutcome.Partial) warnings.Add(result);
            }

            if (commands.Count > 1)
            {
                CleanupProducedFiles(produced.Skip(1));
            }

            if (warnings.Count > 0)
            {
                foreach (var warning in warnings) LogSevenZipWarning(warning);
                // 命令行模式不能弹窗：ShowWarning 会推一个 DispatcherFrame 等用户点确定，
                // 而命令行根本没有界面线程在跑消息循环，弹出来就是永久挂起。
                string warnText = EnumText.GetResourceText("Result_PartialWarning", "压缩已完成，但部分文件被跳过，详情见日志。");
                ReportWarningText(warnText);

                // 归档已产出但确有文件被跳过：按退出码契约属「任务跑了但未完全成功」，不能报 0。
                // 调用方拿 0 会把一次丢文件的操作当成成功，脚本无从察觉。
                LastTaskFailed = true;
            }

            return true;
        }

        #endregion
    }
}
