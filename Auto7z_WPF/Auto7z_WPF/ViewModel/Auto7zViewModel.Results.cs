using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        public string ResultText
        {
            get => _resultText;
            set => SetProperty(ref _resultText, value);
        }

        public bool IsResultFailed
        {
            get => _isResultFailed;
            set => SetProperty(ref _isResultFailed, value);
        }

        /// <summary>
        /// 结果行是否应显示警告（黄色）。
        /// SetResult 设置的最终状态与 <see cref="IsResultFailed"/> 互斥，不代表任务退出码。
        /// </summary>
        public bool IsResultWarning
        {
            get => _isResultWarning;
            set => SetProperty(ref _isResultWarning, value);
        }

        public void SetResult(string text, ResultSeverity severity)
        {
            // 结果行三态：成功绿、失败红、警告黄。
            // IsResultFailed 只表示结果行的失败状态；
            // IsResultWarning 单独区分警告，整批任务是否失败另行记录。
            IsResultWarning = severity == ResultSeverity.Warning;
            IsResultFailed = severity == ResultSeverity.Failed;

            if (!SetProperty(ref _resultText, text ?? string.Empty, nameof(ResultText)))
            {
                OnPropertyChanged(nameof(ResultText));
            }
        }

        private void ReportTaskResult(bool success, string detail, bool cancelled = false, bool partial = false)
        {
            if (CurrentRunMode != RunMode.Console) return;

            if (cancelled)
            {
                WriteConsoleLine(EnumText.GetResourceText("Console_TaskCancelled", "已取消"));
                return;
            }

            // 部分文件被跳过时既不是干净的成功，也不是彻底失败，单独给一句结论，
            // 免得用户读到「失败：压缩完成」这种自相矛盾的行。
            if (partial)
            {
                WriteConsoleLine(EnumText.GetFormattedText("Console_TaskPartial", "未完全成功：{0}",
                    detail ?? string.Empty));
                return;
            }

            string template = success
                ? EnumText.GetResourceText("Console_TaskDone", "完成：{0}")
                : EnumText.GetResourceText("Console_TaskFailed", "失败：{0}");
            WriteConsoleLine(string.Format(template, detail ?? string.Empty));
        }
    }
}
