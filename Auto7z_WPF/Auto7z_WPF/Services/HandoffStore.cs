using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    internal enum HandoffStage : byte { Pending, Claimed, Done, Failed, Cancelled }

    // 与 TaskState 的每个输出事务分离。只有 Pending 有路径；领取本身就是不可重试的屏障。
    internal sealed class HandoffRecord
    {
        internal Guid Id;
        internal long Sequence;
        internal long UtcTicks;
        internal string Domain;
        internal HandoffStage Stage;
        internal string Mode;
        internal string[] Files;
    }

    // 单 owner、单快照。新快照同目录刷盘、原子改名、重开核对后才确认；不从临时文件回滚。
    // 有界历史只用于防止近期同一票号重复提交，不把用户再次提交的相同路径视为重复。
    internal sealed class HandoffStore : IDisposable
    {
        internal const string DirectoryName = "HandoffQueue";
        private const string Snapshot = "queue.v1";
        private const string Lease = "owner.lock";
        private const int MaxLive = 128;
        private const int MaxReceipts = 1024;
        private const int MaxItems = 32768;
        private const int MaxBytes = 16 * 1024 * 1024;
        private const int Magic = 0x31513741; // A7Q1
        private static readonly UTF8Encoding _utf8 = new UTF8Encoding(false, true);
        private readonly string _root, _directory, _path, _domain;
        private readonly SecurityIdentifier _sid;
        private readonly object _sync = new object();
        private IDisposable _pins;
        private FileStream _lease;
        private List<HandoffRecord> _rows;
        private byte[] _digest;
        private bool _faulted;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string from, string to, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        private HandoffStore(string root, string domain)
        {
            if (!NtfsFileGuard.SupportsIdentity(root)) throw new UnauthorizedAccessException();
            _root = Path.GetFullPath(root);
            _directory = Path.Combine(_root, DirectoryName);
            _path = Path.Combine(_directory, Snapshot);
            _domain = domain;
            using (var user = WindowsIdentity.GetCurrent()) _sid = user.User;
            if (_sid == null) throw new UnauthorizedAccessException();
        }

        private static string CurrentDomain()
        {
            string identity = SingleInstanceService.GetCurrentInstanceScopeIdentity();
            // 与管道使用同一不透明域标识，不另存用户名、SID、程序路径和数据根。
            if (string.IsNullOrEmpty(identity) || _utf8.GetByteCount(identity) > 256)
                throw new UnauthorizedAccessException();
            return identity;
        }

        internal static HandoffStore Open()
        {
            if (!MigrationGate.TryEnterWrite())
                throw new UnauthorizedAccessException();
            try
            {
                var store = new HandoffStore(AppPaths.DataDirectory, CurrentDomain());
                store.Initialize(true);
                return store;
            }
            finally { MigrationGate.ExitWrite(); }
        }

        private void Initialize(bool create)
        {
            try
            {
                using (create ? DataFileGuard.PinDirectory(_root, _root) : DataFileGuard.PinExistingDirectory(_root))
                {
                    if (create && !Directory.Exists(_directory))
                    {
                        var acl = new DirectorySecurity();
                        acl.SetOwner(_sid);
                        acl.SetAccessRuleProtection(true, false);
                        acl.AddAccessRule(new FileSystemAccessRule(_sid, FileSystemRights.FullControl,
                            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                            PropagationFlags.None, AccessControlType.Allow));
                        Directory.CreateDirectory(_directory, acl);
                    }
                    _pins = DataFileGuard.PinExistingDirectory(_directory);
                }
                CheckDirectory();
                _lease = new FileStream(Path.Combine(_directory, Lease), FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                int stale = 0;
                foreach (string path in Directory.EnumerateFileSystemEntries(_directory))
                {
                    string name = Path.GetFileName(path);
                    if (name == Snapshot || name == Lease) continue;
                    // 中断可能留下暂存。它们不构成收件证据；不得重放、覆盖或按名字清扫。
                    if (!create || !name.EndsWith(".tmp", StringComparison.Ordinal) || ++stale > 4
                        || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
                        throw new InvalidDataException();
                }
                byte[] payload = ReadSnapshot(out _digest);
                _rows = payload == null ? new List<HandoffRecord>() : Decode(payload);
            }
            catch { Dispose(); throw; }
        }

        private void CheckDirectory()
        {
            CheckAcl(Directory.GetAccessControl(_directory), true);
            if ((File.GetAttributes(_directory) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                throw new UnauthorizedAccessException();
        }

        private void CheckAcl(FileSystemSecurity acl, bool directory)
        {
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
            if (!acl.AreAccessRulesProtected || !_sid.Equals(acl.GetOwner(typeof(SecurityIdentifier)))
                || rules.Count != 1 || !(rules[0] is FileSystemAccessRule rule) || rule.IsInherited
                || !rule.IdentityReference.Equals(_sid) || rule.AccessControlType != AccessControlType.Allow
                || rule.FileSystemRights != FileSystemRights.FullControl || rule.PropagationFlags != PropagationFlags.None
                || rule.InheritanceFlags != (directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                    : InheritanceFlags.None)) throw new UnauthorizedAccessException();
        }

        private FileStream OpenSnapshot()
        {
            DataFileGuard.CheckPath(_path, _directory);
            var handle = CreateFileW(_path, 0x80000000, FileShare.Read, IntPtr.Zero,
                FileMode.Open, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error == 2) return null; // ERROR_FILE_NOT_FOUND，不能把拒绝访问当作空队列。
                throw new IOException("Queue open failed.", unchecked((int)0x80070000) | error);
            }
            try
            {
                DataFileGuard.CheckFile(_path, _directory, handle);
                if (!NtfsFileGuard.HasPlainData(handle)) throw new UnauthorizedAccessException();
                return new FileStream(handle, FileAccess.Read);
            }
            catch { handle.Dispose(); throw; }
        }

        private byte[] ReadSnapshot(out byte[] digest)
        {
            digest = null;
            using (var stream = OpenSnapshot())
            {
                if (stream == null) return null;
                CheckAcl(stream.GetAccessControl(), false);
                if (stream.Length < 40 || stream.Length > MaxBytes) throw new InvalidDataException();
                using (var reader = new BinaryReader(stream, _utf8, true))
                {
                    byte[] data = ReadExact(reader, (int)stream.Length - 32);
                    using (var hash = SHA256.Create()) digest = hash.ComputeHash(data);
                    if (!ReadExact(reader, 32).SequenceEqual(digest)) throw new InvalidDataException();
                    return data;
                }
            }
        }

        private static byte[] ReadExact(BinaryReader reader, int count)
        {
            if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException();
            byte[] value = reader.ReadBytes(count);
            if (value.Length != count) throw new EndOfStreamException();
            return value;
        }

        private static string ReadText(BinaryReader reader, int limit)
        {
            int length = reader.ReadInt32();
            if (length > limit) throw new InvalidDataException();
            return _utf8.GetString(ReadExact(reader, length));
        }

        private static void WriteText(BinaryWriter writer, string text)
        {
            byte[] bytes = _utf8.GetBytes(text);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static bool Valid(string[] files, string mode)
        {
            if (mode != ShellCommandService.SwitchZip && mode != ShellCommandService.SwitchUnZip
                && mode != ShellCommandService.SwitchAuto && mode != null) return false;
            if (files == null || files.Length == 0 || files.Length > MaxItems) return false;
            long size = 0;
            foreach (string path in files)
            {
                if (string.IsNullOrEmpty(path) || path.Length > 32767 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                    || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)
                    || (size += _utf8.GetByteCount(path)) > 8 * 1024 * 1024) return false;
                string root = Path.GetPathRoot(path);
                if (root.Length < 3 || path.IndexOf(':', root.Length) >= 0
                    || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private static List<HandoffRecord> Decode(byte[] bytes)
        {
            var rows = new List<HandoffRecord>();
            var ids = new HashSet<Guid>();
            using (var reader = new BinaryReader(new MemoryStream(bytes, false), _utf8))
            {
                if (reader.ReadInt32() != Magic) throw new InvalidDataException();
                int count = reader.ReadInt32(), live = 0;
                if (count < 1 || count > MaxLive + MaxReceipts) throw new InvalidDataException();
                long last = 0;
                for (int i = 0; i < count; i++)
                {
                    var row = new HandoffRecord
                    {
                        Id = new Guid(ReadExact(reader, 16)), Sequence = reader.ReadInt64(), UtcTicks = reader.ReadInt64(),
                        Domain = ReadText(reader, 256), Stage = (HandoffStage)reader.ReadByte()
                    };
                    if (row.Id == Guid.Empty || !ids.Add(row.Id) || row.Sequence <= last || row.Domain.Length == 0
                        || row.UtcTicks < 1 || row.UtcTicks > DateTime.MaxValue.Ticks || row.Stage > HandoffStage.Cancelled)
                        throw new InvalidDataException();
                    last = row.Sequence;
                    if (row.Stage == HandoffStage.Pending || row.Stage == HandoffStage.Claimed) live++;
                    if (row.Stage == HandoffStage.Pending)
                    {
                        string mode = ReadText(reader, 3);
                        row.Mode = mode.Length == 0 ? null : mode;
                        int n = reader.ReadInt32();
                        if (n < 1 || n > MaxItems) throw new InvalidDataException();
                        row.Files = new string[n];
                        for (int j = 0; j < n; j++) row.Files[j] = ReadText(reader, 32767 * 3);
                        if (!Valid(row.Files, row.Mode)) throw new InvalidDataException();
                    }
                    rows.Add(row);
                }
                if (reader.BaseStream.Position != bytes.Length || live > MaxLive || count - live > MaxReceipts)
                    throw new InvalidDataException();
            }
            return rows;
        }

        private static byte[] Encode(List<HandoffRecord> rows)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, _utf8, true))
            {
                writer.Write(Magic);
                writer.Write(rows.Count);
                foreach (var row in rows)
                {
                    writer.Write(row.Id.ToByteArray());
                    writer.Write(row.Sequence);
                    writer.Write(row.UtcTicks);
                    WriteText(writer, row.Domain);
                    writer.Write((byte)row.Stage);
                    if (row.Stage != HandoffStage.Pending) continue;
                    WriteText(writer, row.Mode ?? string.Empty);
                    writer.Write(row.Files.Length);
                    foreach (string path in row.Files) WriteText(writer, path);
                    if (buffer.Length > MaxBytes - 32) throw new InvalidDataException();
                }
                if (buffer.Length > MaxBytes - 32) throw new InvalidDataException();
                return buffer.ToArray();
            }
        }

        private void VerifyCurrent()
        {
            if (_lease == null || _faulted || _domain != CurrentDomain() || !string.Equals(_root, Path.GetFullPath(AppPaths.DataDirectory),
                StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
            CheckDirectory();
            ReadSnapshot(out byte[] observed);
            if (_digest == null ? observed != null : observed == null || !_digest.SequenceEqual(observed))
                throw new InvalidDataException();
        }

        private void Publish(List<HandoffRecord> next, ref bool published)
        {
            byte[] payload = Encode(next);
            byte[] digest;
            using (var hash = SHA256.Create()) digest = hash.ComputeHash(payload);
            string temp = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
            var acl = new FileSecurity();
            acl.SetOwner(_sid);
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(_sid, FileSystemRights.FullControl, AccessControlType.Allow));
            SafeFileHandle pin = null;
            try
            {
                VerifyCurrent();
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileSystemRights.FullControl,
                    FileShare.None, 4096, FileOptions.WriteThrough, acl))
                {
                    pin = DataFileGuard.PinFile(temp, _directory, stream.SafeFileHandle);
                    CheckAcl(stream.GetAccessControl(), false);
                    stream.Write(payload, 0, payload.Length);
                    stream.Write(digest, 0, digest.Length);
                    stream.Flush(true);
                    if (!NtfsFileGuard.HasPlainData(stream.SafeFileHandle)) throw new UnauthorizedAccessException();
                }
                DataFileGuard.CheckFile(temp, _directory, pin);
                VerifyCurrent();
                // MOVEFILE_WRITE_THROUGH；仅允许替换本 owner 刚核对过的快照，不跨卷复制。
                if (!MoveFileExW(temp, _path, _digest == null ? 8u : 9u))
                {
                    int error = Marshal.GetLastWin32Error();
                    // 写穿或介质错误可能迟于改名。只有暂存仍是原件且主件未改变，才可明确拒绝。
                    try { DataFileGuard.CheckFile(temp, _directory, pin); VerifyCurrent(); }
                    catch { published = true; throw; }
                    throw new IOException("Queue publish failed.", unchecked((int)0x80070000) | error);
                }
                published = true;
                DataFileGuard.CheckFile(_path, _directory, pin);
                ReadSnapshot(out byte[] actual);
                if (actual == null || !actual.SequenceEqual(digest)) throw new InvalidDataException();
                _rows = next;
                _digest = actual;
            }
            finally
            {
                if (pin != null)
                {
                    if (!published)
                    {
                        try { DataFileGuard.DeleteUnpublished(temp, _directory, pin); }
                        catch { _faulted = true; }
                    }
                    pin.Dispose();
                }
            }
        }

        internal HandoffRecord[] Pending()
        {
            lock (_sync) return _rows.Where(r => r.Domain == _domain && r.Stage == HandoffStage.Pending).ToArray();
        }

        internal bool CanRetire
        {
            get { lock (_sync) return !_faulted && !_rows.Any(r => r.Stage <= HandoffStage.Claimed); }
        }

        internal int UnresolvedCount
        {
            get { lock (_sync) return _rows.Count(r => r.Stage == HandoffStage.Claimed
                || (r.Stage == HandoffStage.Pending && r.Domain != _domain)); }
        }

        // false 仅代表本次未发布。发布后验证失败、旧号冲突都必须是 Unknown，不能允许发送端重做。
        internal bool Accept(Guid id, string[] files, string mode)
        {
            lock (_sync)
            {
                if (_rows.Any(r => r.Id == id)) throw new InvalidOperationException("Duplicate handoff ticket.");
                if (id == Guid.Empty || _rows.Count(r => r.Stage <= HandoffStage.Claimed) >= MaxLive
                    || !MigrationGate.TryEnterWrite()) return false;
                bool published = false;
                try
                {
                    if (!Valid(files, mode)) return false;
                    var next = new List<HandoffRecord>(_rows);
                    next.Add(new HandoffRecord
                    {
                        Id = id, Domain = _domain, UtcTicks = DateTime.UtcNow.Ticks,
                        Sequence = next.Count == 0 ? 1 : checked(next[next.Count - 1].Sequence + 1),
                        Files = (string[])files.Clone(), Mode = mode, Stage = HandoffStage.Pending
                    });
                    Publish(next, ref published);
                    return true;
                }
                catch (Exception ex)
                {
                    _faulted |= published;
                    Report("receive", ex);
                    if (published) throw;
                    return false;
                }
                finally { MigrationGate.ExitWrite(); }
            }
        }

        internal bool Change(Guid id, HandoffStage from, HandoffStage to)
        {
            lock (_sync)
            {
                int index = _rows.FindIndex(r => r.Id == id && r.Domain == _domain && r.Stage == from);
                if (index < 0 || !(from == HandoffStage.Pending && (to == HandoffStage.Claimed || to == HandoffStage.Cancelled)
                    || from == HandoffStage.Claimed && to >= HandoffStage.Done && to <= HandoffStage.Cancelled)
                    || !MigrationGate.TryEnterWrite()) return false;
                bool published = false;
                try
                {
                    var next = new List<HandoffRecord>(_rows);
                    var row = next[index];
                    next[index] = new HandoffRecord { Id = id, Domain = row.Domain, UtcTicks = row.UtcTicks,
                        Sequence = row.Sequence, Stage = to };
                    if (next.Count(r => r.Stage >= HandoffStage.Done) > MaxReceipts)
                        next.RemoveAt(next.FindIndex(r => r.Stage >= HandoffStage.Done));
                    Publish(next, ref published);
                    return true;
                }
                catch (Exception ex)
                {
                    _faulted |= published;
                    Report("transition", ex);
                    return false;
                }
                finally { MigrationGate.ExitWrite(); }
            }
        }

        // 只在搬迁闸内、仅可清退本应用写入且只剩终态票号的收件快照。待处理、领取未结、
        // 占用、残留暂存、权限异常或额外数据流一律拒迁，不能由通用复制器复制出第二份可执行记录。
        internal static bool RetireForMigration(string root, out string directoryToRemove)
        {
            directoryToRemove = null;
            if (!MigrationGate.IsWritingByCurrentThread) return false;
            string directory = Path.Combine(root, DirectoryName);
            try { File.GetAttributes(directory); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            if (!string.Equals(Path.GetFullPath(root), Path.GetFullPath(AppPaths.DataDirectory),
                StringComparison.OrdinalIgnoreCase)) return false;
            using (var store = new HandoffStore(root, null))
            {
                store.Initialize(false);
                if (!store.CanRetire) return false;
                if (store._rows.Count > 0)
                {
                    SafeFileHandle pin;
                    using (var file = store.OpenSnapshot())
                    {
                        if (file == null) return false;
                        pin = DataFileGuard.PinFile(store._path, directory, file.SafeFileHandle);
                    }
                    using (pin)
                    {
                        store.ReadSnapshot(out byte[] current);
                        if (current == null || !store._digest.SequenceEqual(current)) return false;
                        DataFileGuard.DeleteUnpublished(store._path, directory, pin);
                    }
                }
            }
            // 释放租约和目录句柄后，才交给搬迁方核验并清理；原本缺失时不交出路径。
            directoryToRemove = directory;
            return true;
        }

        internal static string FormatReport(string phase, Exception error)
        {
            string detail = error == null ? string.Empty : " " + error.GetType().Name + " 0x" + error.HResult.ToString("X8");
            return "HandoffQueue: " + phase + detail;
        }

        internal static void Report(string phase, Exception error = null)
        {
            try
            {
                new LogService().WriteLog(FormatReport(phase, error), LogService.ErrorLevel.Error);
            }
            catch { /* 诊断不可改变已提交状态。 */ }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                try { _lease?.Dispose(); }
                finally { _lease = null; _pins?.Dispose(); _pins = null; }
            }
        }
    }
}
