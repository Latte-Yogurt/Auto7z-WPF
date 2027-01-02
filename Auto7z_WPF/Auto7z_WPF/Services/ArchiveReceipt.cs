using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 压缩计划标记的可选第四行记录观测到的文件集摘要，供 DeleteSet 严格核对。
    /// TaskStateService 的普通失败与崩溃恢复清理不以该摘要限定文件集：归属匹配时
    /// 可清理目录树，崩溃恢复缺标时还可按顶层文件名降级（风险见 DL-11～13）。
    /// </summary>
    internal sealed class ArchiveReceipt
    {
        private const int MaxParts = 256;
        internal const int MaxOwnerMarkerBytes = 4096;
        internal const int DeleteRetryInitialMs = 100;
        internal const int DeleteRetryMaxMs = 1000;
        private const string Prefix = "files-v1:";
        private readonly string _markerPath;
        private readonly string _directory;
        private readonly string _jobId;
        private readonly string _plan;
        private readonly Dictionary<string, string> _observed = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _nextSample;
        private string _saved;

        internal ArchiveReceipt(string markerPath, string jobId, string plan)
        {
            _markerPath = markerPath;
            _directory = Path.GetDirectoryName(markerPath);
            _jobId = jobId;
            _plan = plan;
        }

        // 不阻塞压缩：用既有等待循环限频采样，不挂后台线程，也不读归档内容。
        internal void Observe(Process writer)
        {
            if (_clock.ElapsedMilliseconds < _nextSample) return;
            _nextSample = _clock.ElapsedMilliseconds + 500;
            try
            {
                if (writer.HasExited || FileSystemHelper.HasReparsePointAncestor(_directory)) return;
                using (var marker = OpenMarker(_markerPath, true))
                {
                    string[] lines = ReadOwner(marker, _jobId);
                    if (lines == null || lines.Length < 3 || lines[2] != "archive:" + _plan
                        || (lines.Length == 4 && lines[3] != _saved)) return;
                    string digest = Snapshot(writer, null);
                    if (digest == null || digest == _saved || writer.HasExited) return;
                    byte[] data = Encoding.UTF8.GetBytes(string.Join("\n", lines, 0, 3) + "\n" + digest + "\n");
                    marker.Position = 0;
                    marker.Write(data, 0, data.Length);
                    marker.SetLength(data.Length);
                    marker.Flush();
                    _saved = digest;
                }
            }
            catch (Exception)
            {
                // 不支持查询或锁冲突时停止采样，不在此处按文件名补签。
                _nextSample = long.MaxValue;
            }
        }

        // 先锁住整套文件再提交；删除的必须是刚才验证的那个句柄，不能重新按路径打开。
        internal static bool DeleteSet(string markerPath, string jobId, string plan, int retryMs)
        {
            using (var marker = OpenMarker(markerPath, false))
            {
                string[] lines = ReadOwner(marker, jobId);
                if (lines == null) return false;
                var receipt = new ArchiveReceipt(markerPath, jobId, plan);
                if (receipt.Files().Count != 0)
                {
                    if (lines.Length != 4 || plan == null || lines[2] != "archive:" + plan
                        || !lines[3].StartsWith(Prefix, StringComparison.Ordinal))
                        return false;
                    if (!receipt.Commit(lines[3], retryMs)) return false;
                }
                return receipt.Files().Count == 0 && DeleteHandle(marker.SafeFileHandle);
            }
        }

        // 打开所有权标记，核对任务后尝试按句柄删除该标记，不在这里复核或删除归档。
        // 摘要过期不是一次失败删除后的第二次授权。
        internal static void RemoveMarker(string markerPath, string jobId)
        {
            using (var marker = OpenMarker(markerPath, false))
            {
                if (ReadOwner(marker, jobId) != null) DeleteHandle(marker.SafeFileHandle);
            }
        }

        private bool Commit(string expected, int budget)
        {
            var handles = new List<SafeFileHandle>();
            try
            {
                long deadline = _clock.ElapsedMilliseconds + budget;
                int delay = DeleteRetryInitialMs;
                while (true)
                {
                    try
                    {
                        if (Snapshot(null, handles) != expected) return false;
                        break;
                    }
                    catch (IOException)
                    {
                        foreach (var handle in handles) handle.Dispose();
                        handles.Clear();
                        int remaining = (int)(deadline - _clock.ElapsedMilliseconds);
                        if (remaining <= 0) return false;
                        System.Threading.Thread.Sleep(Math.Min(remaining, delay));
                        delay = Math.Min(DeleteRetryMaxMs, delay * 2);
                    }
                }
                if (FileSystemHelper.HasReparsePointAncestor(_directory) || Files().Count != handles.Count) return false;
                foreach (var handle in handles)
                {
                    if (!DeleteHandle(handle)) return false;
                }
                return true;
            }
            finally
            {
                foreach (var handle in handles) handle.Dispose();
            }
        }

        // 限定到登记的单个归档、其明确分卷或写入临时文件。不得遍历子目录。
        private static bool MatchesPlan(string name, string plan)
        {
            if (plan == null) return false;
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            if (HasVolumeSuffix(name) && !name.EndsWith(".000", StringComparison.Ordinal))
                name = name.Substring(0, name.LastIndexOf('.'));
            if (name == plan) return true;
            return plan.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase)
                && name == plan.Substring(0, plan.Length - 4);
        }

        private static bool IsValidRecoveryPlan(string plan, string extension)
        {
            return !string.IsNullOrWhiteSpace(plan) && plan.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && plan.Length <= FileSystemHelper.MaxPathComponentLength && plan.Length > extension.Length
                && plan.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsValidReceipt(string value)
        {
            if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            try
            {
                byte[] digest = Convert.FromBase64String(value.Substring(Prefix.Length));
                return digest.Length == 32 && value == Prefix + Convert.ToBase64String(digest);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // 任务状态写的是枚举名或 Tar+Zstd；兼容旧短名，不把解压可读格式当成压缩计划。
        private static string RecoveryExtension(string archiveFormat)
        {
            switch (archiveFormat)
            {
                case "SevenZip": case "7z": return ".7z";
                case "Zip": case "zip": return ".zip";
                case "Tar": case "tar": return ".tar";
                case "Tar+Zstd": return ".tar.zst";
                default: return null;
            }
        }

        private static string RecoveryStem(string name, bool allowVolumes)
        {
            bool temporary = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            if (temporary) name = name.Substring(0, name.Length - 4);
            if (!HasVolumeSuffix(name)) return temporary ? name : null;
            if (!allowVolumes) return null; // Tar 和 Tar+Zstd 的两步命令均不生成分卷。
            int dot = name.LastIndexOf('.');
            for (int i = dot + 1; i < name.Length; i++)
            {
                if (name[i] != '0') return name.Substring(0, dot);
            }
            return null; // .000、.0000.tmp 等全零后缀都不是合法卷。
        }

        private bool SameFiles(List<string> expected)
        {
            List<string> actual = Files();
            if (actual.Count != expected.Count) return false;
            for (int i = 0; i < actual.Count; i++)
            {
                if (!string.Equals(actual[i], expected[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        #region 分卷后缀判定
        /// <summary>
        /// 是否以「点 + 至少三位数字」结尾（分卷号），例如 <c>x.7z.001</c>、<c>x.7z.1000</c>。
        /// 不接受一、两位数字，避免把 <c>setup.1</c> 这类用户文件误判成产物。
        /// </summary>
        private static bool HasVolumeSuffix(string lowerName)
        {
            int dot = lowerName.LastIndexOf('.');
            if (dot < 0) return false;

            string number = lowerName.Substring(dot + 1);
            if (number.Length < 3) return false;

            foreach (char c in number)
            {
                if (c < '0' || c > '9') return false;
            }

            return true;
        }

        #endregion

        private List<string> Files()
        {
            var files = new List<string>();
            foreach (string path in Directory.EnumerateFileSystemEntries(_directory))
            {
                string name = Path.GetFileName(path);
                if (path == _markerPath) continue;
                files.Add(name);
                if (files.Count > MaxParts) break;
            }
            files.Sort(StringComparer.Ordinal);
            return files;
        }

        // 哈希用于把有序清单压到固定长度，不是授权密钥。没有可信的进程观测就不写清单。
        private string Snapshot(Process writer, List<SafeFileHandle> pending)
        {
            var names = Files();
            if (names.Count == 0 || names.Count > MaxParts || !DataDirectoryMover.SupportsIdentity(_directory)) return null;
            var manifest = new StringBuilder().Append(_jobId).Append('\n').Append(_directory).Append('\n').Append(_plan).Append('\n');
            foreach (string name in names)
            {
                string path = Path.Combine(_directory, name);
                if (!MatchesPlan(name, _plan) || !FileSystemHelper.IsWithinFilesystemBoundary(path, _directory))
                    return null;
                var handle = Open(path, writer == null ? DeleteAccess | ReadAttributes : ReadAttributes,
                    writer == null ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
                if (pending != null) pending.Add(handle);
                try
                {
                    string version = Version(handle);
                    if (version == null) return null;
                    if (writer != null && (!_observed.TryGetValue(name, out string previous) || previous != version))
                    {
                        if (!HeldBy(handle, writer.Id) || writer.HasExited || Version(handle) != version) return null;
                        if (_observed.Count >= MaxParts && previous == null) return null;
                        _observed[name] = version;
                    }
                    manifest.Append(name).Append('|').Append(version).Append('\n');
                }
                finally
                {
                    if (pending == null) handle.Dispose();
                }
            }
            using (var hash = SHA256.Create())
                return Prefix + Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(manifest.ToString())));
        }

        private static FileStream OpenMarker(string path, bool write)
        {
            string directory = Path.GetDirectoryName(path);
            if (!FileSystemHelper.IsWithinFilesystemBoundary(path, directory)) throw new IOException();
            var handle = Open(path, ReadAccess | (write ? WriteAccess : DeleteAccess), FileShare.Read);
            try
            {
                if (!Regular(handle, out _)) throw new IOException();
                return new FileStream(handle, write ? FileAccess.ReadWrite : FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static string[] ReadOwner(FileStream marker, string jobId)
        {
            if (marker.Length > MaxOwnerMarkerBytes || string.IsNullOrEmpty(jobId)) return null;
            using (var reader = new StreamReader(marker, new UTF8Encoding(false, true), true, 1024, true))
            {
                string[] lines = reader.ReadToEnd().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
                return lines.Length >= 2 && lines.Length <= 4 && lines[0] == jobId ? lines : null;
            }
        }

        private const uint ReadAccess = FileSystemHelper.GenericRead, WriteAccess = 0x40000000;
        private const uint ReadAttributes = 0x80, DeleteAccess = FileSystemHelper.DeleteAccess;

        private static SafeFileHandle Open(string path, uint access, FileShare share)
        {
            var handle = CreateFileW(path, access, (uint)share, IntPtr.Zero,
                FileSystemHelper.OpenExisting, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == FileSystemHelper.ErrorSharingViolation || error == FileSystemHelper.ErrorLockViolation)
                throw new IOException("文件被占用");
            throw new System.ComponentModel.Win32Exception(error);
        }

        private static bool Regular(SafeFileHandle file, out FileInfoNative info)
        {
            return GetFileInformationByHandle(file, out info) && info.Links == 1
                && (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
        }

        private static string Version(SafeFileHandle file)
        {
            // NTFS 的 ChangeTime 还覆盖同长度改写后恢复 LastWriteTime 的情况。
            const int fileBasicInfo = 0;
            if (!Regular(file, out FileInfoNative info) || (info.IndexHigh | info.IndexLow) == 0
                || !GetFileInformationByHandleEx(file, fileBasicInfo, out BasicInfo basic, (uint)Marshal.SizeOf(typeof(BasicInfo)))
                || basic.ChangeTime == 0) return null;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:X8}:{1:X8}{2:X8}:{3:X16}:{4:X8}{5:X8}:{6:X16}:{7:X16}", info.Volume,
                info.IndexHigh, info.IndexLow, basic.CreationTime, info.SizeHigh, info.SizeLow, basic.LastWriteTime, basic.ChangeTime);
        }

        private static bool HeldBy(SafeFileHandle file, int pid)
        {
            // 只查询本次输出文件，不枚举系统进程。平台不支持或缓冲区不足都不能登记。
            const int fileProcessIdsUsingFileInformation = 47;
            var ids = new IntPtr[32];
            if (NtQueryInformationFile(file, out IoStatus status, ids, (uint)(ids.Length * IntPtr.Size),
                fileProcessIdsUsingFileInformation) != 0) return false;
            long count = ids[0].ToInt64() & 0xffffffffL;
            if (count <= 0 || count >= ids.Length || status.Bytes.ToInt64() < (count + 1) * IntPtr.Size) return false;
            for (int i = 1; i <= count; i++)
            {
                if (ids[i].ToInt64() == pid) return true;
            }
            return false;
        }

        private static bool DeleteHandle(SafeFileHandle file)
        {
            byte remove = 1;
            return Regular(file, out _) && SetFileInformationByHandle(file, FileSystemHelper.FileDispositionInfo, ref remove, 1);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoNative
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
            public uint Attributes, Padding;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatus
        {
            public IntPtr Status, Bytes;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, uint length);

        [DllImport("kernel32.dll")]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte remove, uint length);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus status, [Out] IntPtr[] ids,
            uint length, int kind);
    }
}
