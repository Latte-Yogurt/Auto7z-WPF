using System;
using System.IO;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        #region 解压启动

        /// <summary>
        /// 执行一个已规划的归档输入，结束时在 finally 中调用 MarkTaskFinished。
        /// </summary>
        private void ExtractOne(Action<ProgressInfo> report, ArchiveBatchPlan.Input input)
        {
            try
            {
                ExtractOneCore(report, input);
            }
            finally
            {
                TaskStateService.MarkTaskFinished();
            }
        }

        private void ExtractOneCore(Action<ProgressInfo> report, ArchiveBatchPlan.Input input)
        {
            string archive = input.Path;
            // 与压缩侧同理：从任务受理到 7-Zip 吐出第一行进度之间有真实耗时的准备动作
            // （提取组件 → 校验归档 → 建目标目录）。不报这一句，界面与命令行在这段时间里
            // 完全没有输出，大归档解压时尤其明显。
            report(new ProgressInfo(0, ProgressStage.Preparing));

            if (!EnsureComponents(report)) return;

            _logService.WriteLog(EnumText.GetErrorText("Log_ExtractStageStarted",
                "解压阶段开始：format={0}", input.Format), LogService.ErrorLevel.Info);
            ReportTaskStart("Console_ExtractStart", "开始解压：{0}", archive);

            // 命名上下文在**流程起点**一次定下：源名取归档的逻辑名（分卷归并前的那一层），
            // 任务类型是解压。到建目录时只剩首卷路径，卷号会混进名字里。
            TaskFolderContext folderContext = TaskFolderContext.ForExtract(BuildArchiveSourceName(archive));

            if (!_sevenZipService.TryPrepareExtractOutputForTask(archive, folderContext, input.FormatTag,
                out string destinationDirectory, out Exception pathError))
            {
                FailWithError(pathError, report);
                return;
            }

            var runtimeConfig = new AppConfig
            {
                Format = input.Format,
                Password = UnzipPassword
            };

            RunExtractWithPasswordRetry(input, destinationDirectory, runtimeConfig, report);
        }


        #endregion
        #region 密码重试
        private void RunExtractWithPasswordRetry(ArchiveBatchPlan.Input input, string destinationDirectory, AppConfig runtimeConfig, Action<ProgressInfo> report)
        {
            string sourceArchive = input.Path;
            const int MaxPasswordAttempts = 3;
            int passwordVersion = 0;
            for (int attempt = 1; attempt <= MaxPasswordAttempts; attempt++)
            {
                // 首轮只是配置快照。只有重试时新输入且命令实际会传递的值才有资格回写。
                string retryPassword = attempt > 1 && SevenZipService.SupportsEncryption(runtimeConfig.Format)
                    ? runtimeConfig.Password : null;
                string command = _sevenZipService.BuildExtractCommand(sourceArchive, destinationDirectory, runtimeConfig);
                if (string.IsNullOrWhiteSpace(command))
                {
                    FailWithError(TaskErrors.Mark(new ArgumentException(EnumText.GetErrorText("Err_BuildExtractCommand", "无法构建解压命令")), "Err_BuildExtractCommand"), report);
                    return;
                }

                var result = _sevenZipService.ExecuteCommand(command, p => report(new ProgressInfo(p, ProgressStage.Extracting)), CurrentToken);
                ObserveTaskCommand(result);

                _logService.WriteLog("解压尝试 " + attempt + ": exit=" + result.ExitCode +
                    " RequiresPassword=" + result.RequiresPassword +
                    " Cancelled=" + result.Cancelled + " TimedOut=" + result.TimedOut,
                    LogService.ErrorLevel.Info);

                // 先用 Outcome 区分「部分成功」；Succeeded 表示命令已完成且退出码允许为 0 或 1，
                // 因此成功分支仍须保留，FinishExtract 会据 partialExtract 显示警告。
                bool partialExtract = result.Outcome == CommandOutcome.Partial;

                if (partialExtract)
                {
                    LogSevenZipWarning(result);
                }

                if (result.Succeeded)
                {
                    // 三个入口都立即采纳，不等 OnClosing，也不依赖 AutoSave。
                    AdoptVerifiedPassword(retryPassword, passwordVersion);

                    // 退出码 1 = 归档解开了但有条目被跳过，不能报成完全成功。
                    FinishExtract(report, destinationDirectory, input.InnerTarName, partialExtract);
                    return;
                }

                // 7-Zip 已经完整产出时，即使取消信号恰好晚到，也不能把成功的输出目录删掉。
                // 取消只在本次命令未完成时优先于残余的密码提示。
                if (result.Cancelled || CurrentToken.IsCancellationRequested)
                {
                    _sevenZipService.CleanupUnfinished(destinationDirectory);
                    FailFromCommand(result, report, cancelled: true);
                    return;
                }

                if (result.RequiresPassword || result.IsWrongPassword)
                {
                    passwordVersion = UnzipPasswordVersion;
                    if (!AskPasswordAndRetry(result, attempt, MaxPasswordAttempts, destinationDirectory, runtimeConfig, report))
                    {
                        return;
                    }

                    continue;
                }

                _sevenZipService.CleanupUnfinished(destinationDirectory);
                LogExtractFailure(result, sourceArchive);
                FailFromCommand(result, report, result.Cancelled);
                return;
            }

            // 循环跑满仍未收尾：当前不可达（每轮要么 return、要么 continue 到下一轮，
            // 而最后一轮会在 AskPasswordAndRetry 里因 attempt >= maxAttempts 报错并返回 false），
            // **但那是隐式契约** —— 它依赖 AskPasswordAndRetry 内部的那个判断。
            // 将来若把「密码重试次数」改成可配置、或让 AskPasswordAndRetry 在最后一轮
            // 返回 true（比如改成「再问一次」语义），这里就会静默走完循环：
            // 既不报失败、也不写结果，界面停在上一轮的状态 —— 那种「什么都没发生」最难查。
            // 显式兜底的成本是一行日志与一次报错，值得。
            _sevenZipService.CleanupUnfinished(destinationDirectory);
            FailWithError(TaskErrors.Mark(new InvalidOperationException(
                EnumText.GetErrorText("Err_PasswordRetries", "连续多次密码错误，已放弃解压")), "Err_PasswordRetries"), report);
        }

        private bool AskPasswordAndRetry(CommandResult result, int attempt, int maxAttempts,
            string destinationDirectory, AppConfig runtimeConfig, Action<ProgressInfo> report)
        {
            // 最后一次只报告用尽，不能再记录将要询问。
            if (attempt >= maxAttempts)
            {
                _sevenZipService.CleanupUnfinished(destinationDirectory);
                FailWithError(TaskErrors.Mark(new InvalidOperationException(EnumText.GetErrorText("Err_PasswordRetries", "连续多次密码错误，已放弃解压")), "Err_PasswordRetries"), report);
                return false;
            }

            // 每个归档的首轮是程序自动尝试（可能沿用旧密码），还没有向用户询问过。
            bool isWrong = attempt > 1 && result.IsWrongPassword;
            _logService.WriteLog(
                isWrong
                    ? EnumText.GetErrorText("Log_PasswordWrong", "密码错误，第 {0} 次尝试，重新询问密码", attempt)
                    : EnumText.GetErrorText("Log_PasswordAsked", "7-Zip 索要密码，第 {0} 次尝试，弹窗请求输入", attempt),
                LogService.ErrorLevel.Info);

            string prompt = isWrong
                ? (CurrentRunMode == RunMode.Console
                    ? EnumText.GetFormattedText("Console_PasswordWrong", "密码错误，第 {0} 次尝试，重新询问密码：", attempt)
                    : EnumText.GetFormattedText("PasswordWrongAttempt", "密码错误，第 {0} 次尝试，重新询问密码：", attempt))
                : (CurrentRunMode == RunMode.Console
                    ? EnumText.GetResourceText("Console_PasswordPrompt", "该压缩包已加密，请输入密码：")
                    : EnumText.GetResourceText("PasswordPrompt", "该压缩包已加密，请输入密码："));

            _awaitingPassword = true;
            string password;
            try
            {
                password = RequestPassword(prompt, attempt);
            }
            finally
            {
                _awaitingPassword = false;
            }

            // 取消任务要终止整批；只关密码窗则仍按原约定跳过当前归档。
            if (CurrentToken.IsCancellationRequested)
            {
                _sevenZipService.CleanupUnfinished(destinationDirectory);
                CurrentToken.ThrowIfCancellationRequested();
            }
            if (password == null)
            {
                _sevenZipService.CleanupUnfinished(destinationDirectory);
                FailFromCommand(result, report, cancelled: true);
                return false;
            }

            runtimeConfig.Password = password;
            // 只把密码交给本次 7-Zip 命令用，**不要**在这里改 UnzipPassword。
            //
            // 早先这里还有一行 UnzipPassword = password; 造成真实缺陷：
            // UnzipPassword 是纯内存属性（setter 只发通知、不写盘），提前赋值会让
            // AdoptVerifiedPassword 里「值已一致就跳过写盘」的优化误判为已保存，
            // 于是配置文件永远不会被更新 —— 内存是新密码、磁盘是旧密码，
            // 下次启动又拿旧密码去试。实测复现：解压成功 rc=0，
            // 但配置里仍是 STALE_WRONG_PW。
            //
            // 解压成功后，AdoptVerifiedPassword 按编辑版本和内存值判断是否采纳新密码。
            // 采纳后在保存锁内复核，再尝试写盘；不以磁盘上的旧密码作采纳判据。
            return true;
        }

        #endregion
        #region 密码采纳与记忆
        /// <summary>
        /// 把一个**已被验证通过**的解压密码写回配置。
        ///
        /// 这是三种入口（GUI 主窗口 / 右键菜单 / 命令行）唯一的密码回写点：
        /// 三者只在「怎么拿到密码字符串」上有差别，拿到之后全部汇合到
        /// <see cref="AskPasswordAndRetry"/>，再经这里落盘。
        ///
        /// 调用时机必须严格是「解压成功之后」。早期实现是「用户按下回车就写」，
        /// 结果连续输错几次时反而把**错的**密码存了下来，下次启动还会拿它去试 ——
        /// 那比不存更糟。现在只放在 <c>result.Succeeded</c> 分支里。
        ///
        /// 只写 <c>UnzipPassword</c>，不动压缩侧的 <c>Password</c>：用户证明的是
        /// 「这个密码能解开这个包」，把它抄到压缩侧等于悄悄换掉上一个包用的密码，
        /// 那是另一份语义完全不同的状态。
        /// </summary>
        /// <param name="password">已验证成功的密码；空值直接忽略。</param>
        /// <param name="version">本轮询问前的编辑版本。</param>
        private void AdoptVerifiedPassword(string password, int version)
        {
            if (string.IsNullOrEmpty(password)) return;

            bool adopted = TryUpdateSetting(() =>
            {
                if (version != UnzipPasswordVersion || string.Equals(UnzipPassword, password, StringComparison.Ordinal)) return false;
                UnzipPassword = password;
                version = UnzipPasswordVersion;
                return true;
            });
            // 调度 UI 返回后才进入保存锁；等待期间若界面已编辑（包括清空后保存），
            // 不再把旧的单键提交排在较新的整份保存之后。
            if (adopted)
            {
                lock (_configCommit)
                {
                    if (version == UnzipPasswordVersion && string.Equals(UnzipPassword, password, StringComparison.Ordinal))
                        RememberUnzipPassword(password);
                }
            }
        }

        /// <summary>
        /// 真正执行写盘的单元（可被测试单独驱动）。
        /// 写失败只记日志：密码没记住是个可恢复的小问题，不该让本次解压显示为失败。
        /// </summary>
        /// <param name="password">已验证成功的密码。</param>
        private void RememberUnzipPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return;

            if (_configService.Update("UnzipPassword", password))
            {
                // 下一次整存以本次落盘值为基准，用户再清空时仍能识别为修改。
                if (_lastSavedConfig != null) _lastSavedConfig.UnzipPassword = password;
            }
            else
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Err_ConfigSaveFailed", "保存配置失败，详情见日志。"),
                    LogService.ErrorLevel.Warning);
            }
        }

        #endregion
        #region 解压收尾

        /// <summary>
        /// 解压收尾。
        ///
        /// <paramref name="partial"/> 为 true 表示 7-Zip 退出码是 1（有警告）：
        /// 归档确实解开了，但其中有些条目没能处理。这种情况**不能报成完全成功** ——
        /// 界面必须显示为未完全成功、退出码给 1，与压缩侧对 exit=1 的处理保持一致。
        /// </summary>
        private void FinishExtract(Action<ProgressInfo> report, string destinationDirectory,
            string innerTarName, bool partial)
        {
            if (innerTarName != null)
            {
                if (!ExtractInnerTar(destinationDirectory, innerTarName, report, ref partial, out var cancelledResult))
                {
                    _sevenZipService.CleanupUnfinished(destinationDirectory);
                    if (cancelledResult != null)
                    {
                        FailFromCommand(cancelledResult, report, cancelled: true);
                        return;
                    }
                    FailWithError(TaskErrors.Mark(new InvalidOperationException(EnumText.GetErrorText("Err_InnerTarFailed", "解压压缩 tar 失败：未能解开内部的 tar")), "Err_InnerTarFailed"), report);
                    return;
                }
            }

            report(new ProgressInfo(100, ProgressStage.Finished));

            // BeginTask 已清空上批状态；此处合并同批前项和本项两层命令的警告。
            bool earlierFailure = LastTaskFailed;
            LastTaskFailed |= partial;
            if (LastTaskFailed)
            {
                // 本项有警告或同批前项失败，均按未完全成功显示黄色警告。
                //
                // 文案必须是解压侧的。这里原先复用压缩侧的 Result_PartialWarning，
                // 于是解压完成的提示会写「**压缩**已完成，但部分文件被跳过」——
                // 用户看到的是解压却被告知压缩完成，等于自相矛盾的结论。
                string partialText = EnumText.GetResourceText("Result_ExtractPartialWarning",
                    "解压已完成，但部分条目被跳过，详情见日志。");

                // 关键：把「为什么判成 partial」写进日志 —— 用户抱怨"原因不明、log 没记录"
                // 正是因为这里原先什么都不写。
                _logService.WriteLog(EnumText.GetErrorText("Log_ExtractPartialReason",
                    "解压判为未完全成功：本次 7z 有警告={0}，同批前序失败={1}",
                    partial, earlierFailure), LogService.ErrorLevel.Warning);

                SetResult(partialText, ResultSeverity.Warning);
                ReportTaskResult(true, partialText, partial: true);
                return;
            }

            string doneText = EnumText.GetResourceText("Result_ExtractDone", "解压完成");
            SetResult(doneText, ResultSeverity.Success);
            ReportTaskResult(true, doneText);
        }


        #endregion
        #region 密码获取

        private string RequestPassword(string prompt = null, int attempt = 1)
        {
            if (CurrentRunMode == RunMode.Console)
            {
                return RequestPasswordOnConsole(prompt, attempt);
            }

            var token = CurrentToken;
            return PasswordPromptService.RequestPassword(prompt, _logService, text => _messageService.AskPassword(text, token));
        }

        private string RequestPasswordOnConsole(string prompt, int attempt)
        {
            string message = !string.IsNullOrWhiteSpace(prompt)
                ? prompt
                : EnumText.GetResourceText("Console_PasswordPrompt", "该压缩包已加密，请输入密码：");

            WriteConsoleText(message, false);

            string line = ReadConsoleLine();
            if (line == null)
            {
                _logService.WriteLog(EnumText.GetErrorText("Log_PasswordCancelled", "用户取消了密码输入"), LogService.ErrorLevel.Info);
                WriteConsoleLine(string.Empty);
                return null;
            }

            WriteConsoleLine(string.Empty);

            _logService.WriteLog(EnumText.GetErrorText("Log_PasswordGot", "已获取密码"), LogService.ErrorLevel.Info);
            return line;
        }

        private static string ReadConsoleLine()
        {
            try
            {
                string line = Console.ReadLine();
                if (line == null) return null;
                // 密码首尾空格属于密码内容；ReadLine 已剥离换行符，无需 Trim。
                return line;
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region 解压失败与 tar 二次解压
        private void LogExtractFailure(CommandResult result, string archive)
        {
            _logService.WriteLog(
                "解压失败 exit=" + result.ExitCode +
                " RequiresPassword=" + result.RequiresPassword +
                " IsWrongPassword=" + result.IsWrongPassword +
                " 存档=" + archive +
                " 详情=" + (MissingExeLogDetail(result) ?? result.GetFailureDetail()),
                LogService.ErrorLevel.Error);
        }

        private bool ExtractInnerTar(string destinationDirectory, string innerTarName, Action<ProgressInfo> report,
            ref bool partial, out CommandResult cancelledResult)
        {
            cancelledResult = null;
            string innerTarPath = Path.Combine(destinationDirectory, innerTarName);
            if (!File.Exists(innerTarPath))
            {
                _logService.WriteLog(EnumText.GetErrorText("Log_InnerTarMissing", "未找到中间 tar 文件：{0}", innerTarPath), LogService.ErrorLevel.Warning);
                return false;
            }

            string innerCommand = _sevenZipService.BuildExtractCommand(innerTarPath, destinationDirectory, new AppConfig
            {
                Format = ArchiveFormat.Tar,
                Password = string.Empty
            });

            var innerResult = _sevenZipService.ExecuteCommand(
                innerCommand, p => report(new ProgressInfo(p, ProgressStage.Extracting)), CurrentToken);
            ObserveTaskCommand(innerResult);

            if (!innerResult.Succeeded)
            {
                if (innerResult.Cancelled || CurrentToken.IsCancellationRequested)
                {
                    cancelledResult = innerResult;
                    return false;
                }

                _logService.WriteLog(
                    EnumText.GetErrorText("Log_InnerTarFailed",
                        "解开中间 tar 失败：{0}", MissingExeLogDetail(innerResult) ?? innerResult.GetFailureDetail()),
                    LogService.ErrorLevel.Error);
                return false;
            }

            if (innerResult.Outcome == CommandOutcome.Partial)
            {
                partial = true;
                LogSevenZipWarning(innerResult);
            }
            DeleteQuietly(innerTarPath);
            return true;
        }

        #endregion
    }
}
