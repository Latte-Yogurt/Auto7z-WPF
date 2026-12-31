using System;
using System.IO;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        #region 控制台输出
        public RunMode CurrentRunMode { get; set; } = RunMode.Gui;

        public bool ConsoleProgressEnabled => CurrentRunMode == RunMode.Console;


        private static void WriteConsoleLine(string text)
        {
            WriteConsoleText(text, true);
        }

        private static void WriteConsoleText(string text, bool newLine)
        {
            if (text == null || (!newLine && text.Length == 0)) return;

            try
            {
                var encoding = Console.OutputEncoding;
                if (encoding == null || encoding.CodePage == 65001)
                {
                    if (newLine) Console.WriteLine(text);
                    else Console.Write(text);
                    return;
                }

                string payload = newLine ? text + Environment.NewLine : text;
                byte[] bytes = encoding.GetBytes(payload);
                using (Stream stdout = Console.OpenStandardOutput())
                {
                    stdout.Write(bytes, 0, bytes.Length);
                    stdout.Flush();
                }
            }
            catch
            {
                try
                {
                    if (newLine) Console.WriteLine(text);
                    else Console.Write(text);
                }
                catch
                {
                    // 连标准流都写不进去（控制台已关闭）时只能丢弃这行输出。
                }
            }
        }

        #endregion
        #region 进度文案生成
        private void WriteConsoleProgress(ProgressInfo info)
        {
            // 准备阶段是**一次性**提示，不走「百分比去重」那条路：
            // 它没有百分比（恒为 0），去重逻辑会把它和真正的 0% 混为一谈。
            if (info.Stage == ProgressStage.Preparing)
            {
                if (_awaitingPassword) return;
                if (_consolePreparingWritten) return;

                _consolePreparingWritten = true;
                WriteConsoleLine(GetStageText(ProgressStage.Preparing));
                return;
            }

            if (info.Stage != ProgressStage.Compressing
                && info.Stage != ProgressStage.Extracting
                && info.Stage != ProgressStage.CalculatingSHA256)
            {
                return;
            }

            if (_awaitingPassword) return;

            // 进入真正的 7-Zip 进度后，准备阶段的那句已经过时了；
            // 这里清掉标志，让同一批里的**下一项**还能再报一次准备中。
            _consolePreparingWritten = false;

            if (_lastConsolePercent == info.Percent) return;
            _lastConsolePercent = info.Percent;

            string template = GetProgressTextTemplate(info.Stage);
            WriteConsoleLine(string.Format(template, info.Percent));
        }


        private string GetProgressTextTemplate(ProgressStage stage)
        {
            switch (stage)
            {
                case ProgressStage.Compressing:
                    return _consoleCompressTemplate ?? "7z processed...{0}%";

                case ProgressStage.Extracting:
                    return _consoleExtractTemplate ?? "7z processed...{0}%";

                case ProgressStage.CalculatingSHA256:
                    return _consoleSHA256Template ?? "Checksum: {0}%";

                default:
                    return _progressTextTemplate ?? "7z: {0}%";
            }
        }

        public string GetProgressDisplayText(ProgressStage stage, int percent)
        {
            switch (stage)
            {
                case ProgressStage.Compressing:
                case ProgressStage.Extracting:
                case ProgressStage.CalculatingSHA256:
                    return string.Format(GetProgressTextTemplate(stage), percent);

                case ProgressStage.Finished:
                    return GetStageText(ProgressStage.Finished);

                case ProgressStage.Failed:
                    return GetStageText(ProgressStage.Failed);

                // 准备阶段：7-Zip 还没吐进度，但任务已经在干活了（扫体积/建目录/提取组件）。
                // 必须单独给一句文案，否则界面停在上一轮的字符串上，看起来像没响应。
                case ProgressStage.Preparing:
                    return GetStageText(ProgressStage.Preparing);

                default:
                    return GetStageText(stage);
            }
        }

        public string GetStageText(ProgressStage stage)
        {
            switch (stage)
            {
                case ProgressStage.Compressing:
                    return EnumText.GetResourceText("ProcessStageCompress", "Compressing…");

                case ProgressStage.Extracting:
                    return EnumText.GetResourceText("ProcessStageExtract", "Extracting…");

                case ProgressStage.CalculatingSHA256:
                    return EnumText.GetResourceText("ProcessStageSHA256", "Calculating checksums…");

                case ProgressStage.Finished:
                    return EnumText.GetResourceText("ProcessStageFinished", "Done");

                case ProgressStage.Failed:
                    return EnumText.GetResourceText("ProcessStageFailed", "Failed");

                // 准备中：与右键菜单进度窗的初始文案（ProcessWaiting）用同一个资源键，
                // 三个入口因此显示的是同一句话 —— 早先只有会建 ProcessWindow 的入口才有它。
                case ProgressStage.Preparing:
                    return EnumText.GetResourceText("ProcessWaiting", "Preparing…");

                default:
                    return EnumText.GetResourceText("ProcessWaiting", "Preparing…");
            }
        }

        #endregion
    }
}
