using System;

namespace Auto7z_WPF.Services
{
    /// <summary>只处理交互结果和日志；窗口及线程调度由调用方提供的交互入口负责。</summary>
    internal static class PasswordPromptService
    {
        internal static string RequestPassword(string prompt, LogService logService, Func<string, string> askPassword)
        {
            string password;
            try
            {
                password = askPassword(prompt);
            }
            catch (Exception ex)
            {
                // 窗口创建或调度失败时按取消处理，不把输入内容或异常明文写入日志。
                logService.WriteLog(
                    EnumText.GetErrorText("Log_PasswordDialogFailed", "弹出密码输入框失败：{0}", ex.GetType().Name),
                    LogService.ErrorLevel.Error);
                return null;
            }

            // 空串是用户明确确认的结果，不能与取消合并。
            logService.WriteLog(
                password == null
                    ? EnumText.GetErrorText("Log_PasswordCancelled", "用户取消了密码输入")
                    : EnumText.GetErrorText("Log_PasswordGot", "已获取密码"),
                LogService.ErrorLevel.Info);
            return password;
        }
    }
}
