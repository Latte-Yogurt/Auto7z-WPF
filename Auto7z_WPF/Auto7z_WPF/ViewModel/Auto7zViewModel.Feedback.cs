using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        #region 多文件打包询问
        private bool AskPackInOneFile()
        {
            if (CurrentRunMode == RunMode.Console)
            {
                return AskPackInOneFileOnConsole();
            }

            string question = EnumText.GetResourceText("MultiFilePackQuery",
                "Multiple files have been detected. Pack into a single file?");
            if (string.IsNullOrWhiteSpace(question)) return true;

            bool? result = _messageService.AskYesNo(question, out string log, CurrentToken);
            _logService.WriteLog(log, LogService.ErrorLevel.Info);

            // 关窗取消当前任务，交给 ExecuteTask 统一收尾；只有明确选「否」才逐个压缩。
            if (!result.HasValue) CancelCurrentTask();
            CurrentToken.ThrowIfCancellationRequested();
            return result.Value;
        }

        private bool AskPackInOneFileOnConsole()
        {
            string question = EnumText.GetResourceText("Console_MergeQuestion",
                "Multiple files detected. Pack into a single archive? (Y/N)");

            WriteConsoleText(question, false);

            bool hasInput = TryReadConsoleAnswer(out bool answer);

            WriteConsoleLine(string.Empty);

            return hasInput ? answer : true;
        }

        private bool TryReadConsoleAnswer(out bool answer)
        {
            answer = true;

            try
            {
                string line = Console.ReadLine();
                if (line == null) return false;

                line = line.Trim();
                if (line.Length == 0) return true;

                answer = !(line.Equals("n", StringComparison.OrdinalIgnoreCase)
                           || line.Equals("no", StringComparison.OrdinalIgnoreCase)
                           || line.Equals("否", StringComparison.Ordinal));
                return true;
            }
            catch (Exception ex)
            {
                // EOF 是正常的无输入；实际读取错误导致使用默认选项时才留痕。
                _logService.WriteLog("读取打包选项失败，使用默认合并：" + ex.GetType().Name,
                    LogService.ErrorLevel.Warning);
                return false;
            }
        }


        #endregion
        #region 校验与失败汇报
        // 仅主窗会并行编辑这两项。UI 线程递增版本，任务线程在每次尝试前独立取样。
        private protected volatile int OutputPathVersion;
        private protected volatile int UnzipPasswordVersion;

        private bool TryUpdateSetting(Func<bool> update)
        {
            // 比较与赋值在同一次 UI 调度完成。文件系统探测、日志和写盘仍在任务线程。
            var dispatcher = CurrentRunMode == RunMode.Gui ? Application.Current?.Dispatcher : null;
            if (dispatcher == null || dispatcher.CheckAccess()) return update();
            if (dispatcher.HasShutdownStarted) return false;
            try
            {
                return dispatcher.Invoke(update);
            }
            catch (OperationCanceledException) when (dispatcher.HasShutdownStarted)
            {
                return false;
            }
        }

        private string ValidateOutputPath()
        {
            int version = OutputPathVersion;
            string path = OutputPath;
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            if (FileSystemHelper.TryValidateOutputPath(path, out string directory))
            {
                return directory ?? string.Empty;
            }

            bool cleared = TryUpdateSetting(() =>
            {
                if (version != OutputPathVersion || !string.Equals(path, OutputPath, StringComparison.Ordinal)) return false;
                OutputPath = string.Empty;
                OutputPathInvalidated?.Invoke(this, EventArgs.Empty);
                return true;
            });
            _logService.WriteLog(cleared
                ? EnumText.GetErrorText("Log_OutputPathInvalid", "输出路径不存在，已清空：{0}", path)
                : EnumText.GetErrorText("Err_OutputDirNotFound", "输出目录不存在：{0}", path), LogService.ErrorLevel.Warning);

            return string.Empty;
        }

        private bool EnsureComponents(Action<ProgressInfo> report)
        {
            bool ready = _sevenZipService.EnsureComponents(out Exception error);
            _logService.WriteLog(EnumText.GetErrorText("Log_ComponentsChecked",
                ready ? "7-Zip 组件校验完成" : "7-Zip 组件校验失败"), LogService.ErrorLevel.Info);
            if (ready) return true;

            FailWithError(error ?? new FileNotFoundException(EnumText.GetErrorText("Err_ComponentMissing", "未找到 7-Zip 组件")), report);
            return false;
        }

        private void CompleteWithoutWork(Action<ProgressInfo> report)
        {
            _taskLastExitCode = 0;
            report(new ProgressInfo(0, ProgressStage.Finished));
            MainText = GetDefaultModeText();
        }

        private void ReportError(string detail, string logDetail = null)
        {
            if (CurrentRunMode == RunMode.Console)
            {
                _logService.WriteLog(logDetail ?? detail, LogService.ErrorLevel.Error);
                return;
            }

            _messageService.ShowError(detail, out string log);
            _logService.WriteLog(logDetail == null ? log : MessageService.FormatError(logDetail), LogService.ErrorLevel.Error);
        }


        /// <summary>
        /// 记录 7-Zip 的「有警告但已完成」提示。
        ///
        /// 压缩与解压两条路径都会遇到这种情况，文案与级别必须一致 ——
        /// 早先两处各自写了一遍完整的 WriteLog 调用（而且都是 170 字符的超长行），
        /// 将来改文案时漏改一处，用户会在压缩里看到一套说法、解压里看到另一套。
        /// 提取之后只有一个出处。
        /// </summary>
        /// <param name="result">7-Zip 的执行结果。</param>
        private void LogSevenZipWarning(CommandResult result)
        {
            _logService.WriteLog(
                EnumText.GetErrorText("Log_SevenZipWarning",
                    "7-Zip 提示（有警告但已完成）：{0}", DescribeCommand(result)),
                LogService.ErrorLevel.Warning);
        }

        // 只补入程序自己检查过的组件路径；不从进程输出或异常正文中提取路径。
        private static string MissingExeLogDetail(CommandResult result)
        {
            if (!(result?.Error is FileNotFoundException missing) || result.TimedOut
                || missing.FileName == null || missing.FileName != SevenZipService.SevenZipExePath) return null;
            return EnumText.GetErrorText("Err_SevenZipExeMissing", "未找到 7z.exe：{0}", missing.FileName);
        }

        private static string DescribeCommand(CommandResult result)
        {
            string reason = MissingExeLogDetail(result) ?? result.GetFailureDetail();
            return result.OutputTruncated
                ? EnumText.GetErrorText("Err_OutputTruncated", "（输出未读全，原因可能不准确）{0}", reason)
                : reason;
        }

        // 只用于错误框和控制台的既有短提示，不作为日志正文。
        private static string TaskErrorForDisplay(string text)
        {
            var match = Regex.Match(text, @"[A-Za-z]:[\\/]|[\\/]{2}|[\r\n\u0085\u2028\u2029]");
            if (!match.Success) return text;
            return text.Substring(0, match.Index) + (match.Length == 1 ? " […]" : "[path]");
        }

        private void FailWithError(Exception error, Action<ProgressInfo> report)
        {
            LastTaskFailed = true;

            string message = error?.Message ?? string.Empty;
            string detail = TaskErrorForDisplay(message);
            ReportError(detail, message);

            report(new ProgressInfo(0, ProgressStage.Failed));
            MainText = GetDefaultModeText();
            SetResult(EnumText.GetResourceText("Result_Failed", "Failed"), ResultSeverity.Failed);
            ReportTaskResult(false, detail);
        }

        private void FailFromCommand(CommandResult result, Action<ProgressInfo> report, bool cancelled)
        {
            LastTaskFailed = true;

            if (cancelled)
            {
                // 口令窗关闭（token 未取消）仍按原约定只跳过当前归档；
                // 只有整批任务令牌取消时才对内层/外层重复回调做幂等抑制。
                if (CurrentToken.IsCancellationRequested)
                {
                    if (_cancelFeedbackReported) return;
                    _cancelFeedbackReported = true;
                }

                // 单纯取消是用户操作；进程异常、超时、输出截断不能被「已取消」掩盖。
                string cancellation = EnumText.GetErrorText("Log_TaskCancelled", "任务已取消");
                if (result != null && (result.Error != null || result.TimedOut || result.OutputTruncated))
                    _logService.WriteLog(cancellation + ": " + DescribeCommand(result), LogService.ErrorLevel.Warning);
                else
                    _logService.WriteLog(cancellation, LogService.ErrorLevel.Info);
                report(new ProgressInfo(0, ProgressStage.Failed));
                MainText = GetDefaultModeText();
                SetResult(EnumText.GetResourceText("Result_Cancelled", EnumText.GetErrorText("Log_TaskCancelled", "任务已取消")), ResultSeverity.Failed);
                ReportTaskResult(false, null, cancelled: true);
                return;
            }

            string detail = result?.GetFailureDetail();
            string logDetail = MissingExeLogDetail(result);
            if (string.IsNullOrWhiteSpace(detail))
            {
                detail = EnumText.GetErrorText("Err_UnexpectedExitCode", "7-Zip 返回非 0 退出码：{0}",
                    result?.ExitCode.ToString(CultureInfo.InvariantCulture) ?? EnumText.GetResourceText("UnknownValue", "?"));
            }

            // 输出排空超时时，如果 detail 来自命令输出，真正的错误行可能已经丢失。
            // detail 也可能来自异常或退出码，不一定是解析输出得到的。
            // 这里统一提示原因可能不完整。
            if (result != null && result.OutputTruncated)
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Log_OutputTruncated",
                        "7-Zip 输出未能完整读取（排空超时），下面的失败原因可能不完整：{0}", logDetail ?? detail),
                    LogService.ErrorLevel.Warning);

                if (logDetail != null) logDetail = DescribeCommand(result);
                detail = EnumText.GetErrorText("Err_OutputTruncated",
                    "（输出未读全，原因可能不准确）{0}", detail);
            }

            ReportError(detail, logDetail);

            report(new ProgressInfo(0, ProgressStage.Failed));
            MainText = GetDefaultModeText();
            SetResult(EnumText.GetResourceText("Result_Failed", "Failed"), ResultSeverity.Failed);
            ReportTaskResult(false, detail);
        }


        #endregion
        #region 辅助与收尾
        // 写注册表的副作用必须留痕：UAC 取消或 dll 写失败时切换已成功，注册表旧项仍在。
        private void ReportShellSyncResult(bool portable, bool shellSyncOk)
        {
            if (shellSyncOk) return;

            _logService.WriteLog(
                portable
                    ? "已切到便携模式，但右键菜单自动注销失败；注册表里可能仍留有指向本程序安装目录的旧登记项"
                    : "已切到普通模式，但右键菜单注册失败（可能取消过 UAC）；右键菜单在重启资源管理器前可能不可用",
                LogService.ErrorLevel.Warning);
        }

        private static void CleanupProducedFiles(IEnumerable<string> paths)
        {
            foreach (var path in paths) DeleteQuietly(path);
        }

        private void RefreshTitle()
        {
            FullTitle = EnumText.GetVersionedTitle();
        }

        public void ApplyLanguage()
        {
            // 归一化到白名单里的规范写法，再往下传。
            //
            // 不能只判 IsSupported 就原样使用：IsSupported 内部会 Trim + 忽略大小写地比较，
            // 所以 " ZH-cn " 会被判为支持，但这不会改变原字符串。
            // ShellRegistrationService.SetLanguage 检查空白、便携模式与 DLL 路径，
            // 允许调用时把原值传给外壳扩展，不会替调用方规范化语言名。
            // 因此要在传入前对齐写法，避免界面与菜单使用不同的语言。
            //
            // SwitchLanguage 内部自己会归一（见 LanguageService.Normalize），
            // 但 SetLanguage 走的是另一条路、拿的是这里的字面量，所以必须在本方法归一。
            string language = LanguageService.IsSupported(CurrentLanguage)
                ? CurrentLanguage.Trim()
                : LanguageService.FallbackLanguage;

            // 大小写也对齐到白名单里的那份：LocalApplicationData 之外，
            // 资源文件名 zh-CN.xaml 在部分宿主里区分大小写。
            foreach (string supported in LanguageService.GetSupportedLanguages())
            {
                if (string.Equals(supported, language, StringComparison.OrdinalIgnoreCase))
                {
                    language = supported;
                    break;
                }
            }

            // 属性本身也要回到规范值：它是公开状态、界面与后续调用都读它。
            if (!string.Equals(CurrentLanguage, language, StringComparison.Ordinal))
            {
                CurrentLanguage = language;
            }

            _languageService.SwitchLanguage(language);
            _logService.WriteLog(EnumText.GetErrorText("Log_LanguageChanged",
                "语言已应用：{0}", language), LogService.ErrorLevel.Info);

            ShellRegistrationService.SetLanguage(language);
        }


        #endregion
    }
}
