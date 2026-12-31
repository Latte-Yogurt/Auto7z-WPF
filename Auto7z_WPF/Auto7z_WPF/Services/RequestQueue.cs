using System;
using System.Collections.Concurrent;

namespace Auto7z_WPF.Services
{
    internal sealed class RequestQueue
    {
        // 单次多选是一项请求。即使相邻两次模式相同，也不能擅自合并成一个包。
        private sealed class QueuedRequest
        {
            public QueuedRequest(string[] files, string mode)
            {
                Files = (string[])files.Clone();
                Mode = mode;
            }

            public string[] Files { get; }
            public string Mode { get; }
        }

        private readonly ConcurrentQueue<QueuedRequest> _requests = new ConcurrentQueue<QueuedRequest>();
        private bool _draining;

        // 管道线程和拖放入口都只提交快照，不读写 ViewModel。
        public bool Enqueue(string[] files, string mode)
        {
            if (files == null || files.Length == 0) return false;
            _requests.Enqueue(new QueuedRequest(files, mode));
            return true;
        }

        // 单一 Dispatcher 消费；防止嵌套消息循环在启动过程中重入。
        public void Drain(Func<bool> blocked, Action<string[], string> start)
        {
            if (_draining) return;
            _draining = true;
            try
            {
                // 启动任务会同步置忙；无效空批没有完成事件，直接继续取下一批。
                while (!blocked() && _requests.TryDequeue(out QueuedRequest request))
                {
                    start(request.Files, request.Mode);
                }
            }
            finally
            {
                _draining = false;
            }
        }
    }
}
