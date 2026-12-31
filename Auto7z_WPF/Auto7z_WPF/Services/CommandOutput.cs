using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Auto7z_WPF.Services
{
    /// <summary>每个进程独占一份输出。每路仅 EOF 能完成，不释放仍可能被迟到回调触及的等待句柄。</summary>
    internal sealed class CommandOutput
    {
        // 只认行首百分比，错误行里的百分号不会被误当成进度。
        private static readonly Regex _percentRegex =
            new Regex(@"^\s*(\d{1,3})\s*%(?:\s+\d+)?\s*[+\-]\s", RegexOptions.Compiled);

        private readonly StringBuilder _stdout = new StringBuilder();
        private readonly StringBuilder _stderr = new StringBuilder();
        private readonly TaskCompletionSource<bool> _stdoutClosed = new TaskCompletionSource<bool>();
        private readonly TaskCompletionSource<bool> _stderrClosed = new TaskCompletionSource<bool>();
        private readonly Action<int> _progress;
        private int _lastPercent = -1;

        internal CommandOutput(Action<int> progress)
        {
            _progress = progress;
            Drained = Task.WhenAll(_stdoutClosed.Task, _stderrClosed.Task);
        }

        internal Task Drained { get; }

        internal void OnOutput(string line)
        {
            if (line == null)
            {
                _stdoutClosed.TrySetResult(true);
                return;
            }

            lock (_stdout) _stdout.AppendLine(line);

            // Process 已按 CR、LF 和 CRLF 分行。没有百分号的普通输出无需正则匹配或切分。
            if (_progress == null || line.IndexOf('%') < 0) return;
            var match = _percentRegex.Match(line);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int percent)
                || percent > 100 || percent == _lastPercent) return;

            _lastPercent = percent;
            _progress(percent);
        }

        internal void OnError(string line)
        {
            if (line == null)
            {
                _stderrClosed.TrySetResult(true);
                return;
            }
            lock (_stderr) _stderr.AppendLine(line);
        }

        internal void CopyTo(CommandResult result)
        {
            // 超时仍会取快照，此时另一线程可能尚在追加最后一行。
            lock (_stdout) result.StandardOutput = _stdout.ToString().Trim();
            lock (_stderr) result.StandardError = _stderr.ToString().Trim();
        }
    }
}
