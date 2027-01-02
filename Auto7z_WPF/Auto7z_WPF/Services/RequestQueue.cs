using System;
using System.Collections.Generic;
using System.Threading;

namespace Auto7z_WPF.Services
{
    internal sealed class RequestQueue : IDisposable
    {
        // 同一批多选始终只占一格。磁盘提交在锁外执行，后到的拖放不能穿过尚未决的格子。
        private sealed class QueuedRequest
        {
            internal Guid Id;
            internal string[] Files;
            internal string Mode;
            internal bool Writing;
            internal bool Ready;
        }

        private readonly LinkedList<QueuedRequest> _requests = new LinkedList<QueuedRequest>();
        internal event Action ReceiptUncertain;
        private readonly Queue<QueuedRequest> _reviewed = new Queue<QueuedRequest>();
        private readonly object _gate = new object();
        private HandoffStore _store;
        private string _listenerScope;
        private Guid _current;
        private bool _sealed, _draining, _writing, _disposed;

        internal bool HasWork
        {
            get { lock (_gate) return _draining || _writing || _requests.Count != 0 || _reviewed.Count != 0 || _current != Guid.Empty; }
        }

        // 在真正持有业务权后、发布监听之前调用。失败不妨碍本地任务，但绝不退回内存 ACK。
        internal bool Attach()
        {
            _listenerScope = SingleInstanceService.GetCurrentInstanceScopeIdentity();
            try { return _listenerScope != null && OpenStore(); }
            catch (Exception error)
            {
                HandoffStore.Report("open", error);
                return false;
            }
        }

        private bool OpenStore()
        {
            // 重挂时监听已经发布。磁盘 I/O 不占预留锁，只在锁内发布可用的收件箱。
            var store = HandoffStore.Open();
            lock (_gate)
            {
                if (!_sealed && _store == null)
                {
                    _store = store;
                    return true;
                }
            }
            store.Dispose();
            return false;
        }

        // 主窗口启动时先截取清单，然后再发布。只询问本次接管前的 Pending，绝不重新分派 Claimed。
        internal HandoffRecord[] Pending(out int unresolved)
        {
            unresolved = _store?.UnresolvedCount ?? 0;
            return _store?.Pending() ?? Array.Empty<HandoffRecord>();
        }

        internal void Review(HandoffRecord[] rows, Func<HandoffRecord, bool?> decide)
        {
            foreach (var row in rows)
            {
                bool? choice = decide(row);
                if (choice == null) break; // 保留本批和其余未询问批次，避免连续弹窗。
                if (!choice.Value)
                {
                    if (!_store.Change(row.Id, HandoffStage.Pending, HandoffStage.Cancelled))
                    {
                        HandoffStore.Report("discard not confirmed");
                        throw new InvalidOperationException();
                    }
                    continue;
                }
                lock (_gate)
                {
                    if (_sealed) break;
                    _reviewed.Enqueue(new QueuedRequest { Id = row.Id, Files = row.Files, Mode = row.Mode, Ready = true });
                }
            }
        }

        // 本进程的首批、拖放和调试注入不发 ACK，不写收件箱。
        public bool Enqueue(string[] files, string mode)
        {
            if (files == null || files.Length == 0) return false;
            lock (_gate)
            {
                if (_sealed) return false;
                _requests.AddLast(new QueuedRequest { Files = (string[])files.Clone(), Mode = mode, Ready = true });
                return true;
            }
        }

        // 单监听线程；在主窗关闸锁内只预留，不执行磁盘 I/O。CLI 只提交，不排入本次消费队列。
        internal Func<bool> Reserve(Guid id, string[] files, string mode, bool defer = false)
        {
            lock (_gate)
            {
                if (_sealed || _writing || _store == null || files == null || files.Length == 0) return null;
                var item = new QueuedRequest { Id = id, Files = (string[])files.Clone(), Mode = mode?.ToLowerInvariant(), Writing = true };
                _writing = true;
                if (!defer) _requests.AddLast(item);
                return () => Commit(item);
            }
        }

        private bool Commit(QueuedRequest item)
        {
            bool accepted = false;
            try
            {
                accepted = _store.Accept(item.Id, item.Files, item.Mode);
                return accepted;
            }
            finally
            {
                bool release;
                lock (_gate)
                {
                    // 拒收不能留下大快照，尤其当前一批还在等用户输入时。
                    if (!accepted) _requests.Remove(item);
                    item.Ready = accepted;
                    item.Writing = _writing = false;
                    release = _disposed;
                    Monitor.PulseAll(_gate);
                }
                if (release) CloseStore();
            }
        }

        internal bool Receive(Guid id, string[] files, string mode) => Reserve(id, files, mode)?.Invoke() == true;
        internal bool Defer(Guid id, string[] files, string mode) => Reserve(id, files, mode, true)?.Invoke() == true;

        private QueuedRequest Take(bool final)
        {
            lock (_gate)
            {
                if (!_sealed && _reviewed.Count != 0) return _reviewed.Dequeue();
                while (!_sealed && _requests.Count != 0)
                {
                    var next = _requests.First.Value;
                    if (next.Writing)
                    {
                        // 主窗由提交完成通知补唤醒；小窗末次判空须与正在提交的请求分先后。
                        if (!final) return null;
                        if (Monitor.Wait(_gate, 2000)) continue;
                        break; // 不能确认完成时只保留磁盘记录，不能启动半笔请求。
                    }
                    _requests.RemoveFirst();
                    if (next.Ready) return next;
                }
                if (final) _sealed = true;
                return null;
            }
        }

        private bool Claim(QueuedRequest item)
        {
            if (item.Id == Guid.Empty) return true;
            if (!_store.Change(item.Id, HandoffStage.Pending, HandoffStage.Claimed))
            {
                HandoffStore.Report("claim not confirmed; not started");
                ReceiptUncertain?.Invoke();
                return false;
            }
            _current = item.Id;
            return true;
        }

        // 主窗仅在真实 TaskCompleted 或无有效输入时结案；小窗仅在同步 runner 返回后结案。
        internal void Finish(bool failed, bool cancelled)
        {
            Guid id = _current;
            if (id == Guid.Empty) return;
            _current = Guid.Empty;
            var stage = cancelled ? HandoffStage.Cancelled : failed ? HandoffStage.Failed : HandoffStage.Done;
            if (!_store.Change(id, HandoffStage.Claimed, stage))
            {
                HandoffStore.Report("outcome not confirmed; no replay");
                ReceiptUncertain?.Invoke();
            }
        }

        internal bool TryTakeOrSeal(out string[] files, out string mode)
        {
            QueuedRequest item;
            while ((item = Take(true)) != null)
            {
                if (!Claim(item)) continue;
                files = item.Files;
                mode = item.Mode;
                return true;
            }
            files = null;
            mode = null;
            return false;
        }

        internal int Seal()
        {
            lock (_gate)
            {
                _sealed = true;
                Monitor.PulseAll(_gate);
                return _requests.Count;
            }
        }

        // 单一 Dispatcher 消费；防止嵌套消息循环在启动过程中重入。
        public void Drain(Func<bool> blocked, Action<string[], string> start)
        {
            if (_draining) return;
            _draining = true;
            try
            {
                while (!blocked() && _current == Guid.Empty)
                {
                    var item = Take(false);
                    if (item == null) break;
                    if (!Claim(item)) continue;
                    try { start(item.Files, item.Mode); }
                    catch { Finish(true, false); throw; }
                }
            }
            finally { _draining = false; }
        }

        // 只交回本次暂停或恢复的诊断；当前根可能仍是迁移源，不能按普通启动故障直接记录。
        internal string MigrationError { get; private set; }

        // 迁移与预留互斥。旧管道不能为新根接单；迁移失败也须重新核定实际根才能恢复接收。
        internal bool DetachForMigration(out bool unavailable)
        {
            MigrationError = null;
            unavailable = false;
            HandoffStore store;
            lock (_gate)
            {
                if (_sealed || HasWork || _store?.CanRetire == false) return false;
                store = _store;
                _store = null;
            }
            try { store?.Dispose(); return true; }
            catch (Exception error)
            {
                MigrationError = HandoffStore.FormatReport("pause", error);
                unavailable = true;
                return false;
            }
        }

        // 成功后旧监听永久停收。失败也可能已提交模式或遗留 .config，不能跨域接单。
        internal bool TryResumeAfterMigration(bool moved)
        {
            MigrationError = null;
            if (moved)
            {
                _listenerScope = null;
                return false;
            }
            try
            {
                return _listenerScope != null && AppPaths.IsPortable == AppPaths.DetectPortableFromDisk()
                    && _listenerScope == SingleInstanceService.GetCurrentInstanceScopeIdentity() && OpenStore();
            }
            catch (Exception error)
            {
                MigrationError = HandoffStore.FormatReport("open", error);
                return false;
            }
        }

        private void CloseStore()
        {
            try { _store?.Dispose(); }
            catch (Exception ex) { HandoffStore.Report("close", ex); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _sealed = _disposed = true;
                if (_writing) return; // 迟到提交自己释放；不能令 CLI 脚本等待队列的业务执行。
            }
            CloseStore();
        }
    }
}
