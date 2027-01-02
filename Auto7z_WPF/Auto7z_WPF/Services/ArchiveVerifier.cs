using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 归档完整性判定的三态结果（见 <see cref="ArchiveVerifier.CheckArchiveIntegrity"/>）。
    ///
    /// **为什么必须是三态而不是布尔。** 这个判定用于压缩交付和残留清理，
    /// 而两个方向错了后果完全不对称：
    ///   · 把完整当残片删 → **数据丢失**（用户几个小时的成果没了）；
    ///   · 把残片当完整留 → 占点空间，用户手工删掉即可。
    /// 所以「查不清楚」必须有独立的第三态，且它的处置方向是**保留**。
    ///
    /// 实测就踩到过：强杀后另一个 7z 进程仍持有归档句柄，`7z t` 返回非 0，
    /// 错误行是 `Access is denied` —— 那是「读不到」，不是「坏了」。
    /// 用布尔返回会把它判成损坏，进而删掉一份可能完整的产物。
    /// </summary>
    public enum ArchiveIntegrity
    {
        /// <summary>按适用的压缩快路或 7-Zip 测试判定完整，保留产物；不一定做过全包测试。</summary>
        Intact = 0,

        /// <summary>路径为空、归档缺失或检测到明确残缺诊断。是否清理还取决于调用方的其他条件。</summary>
        Incomplete = 1,

        /// <summary>
        /// 无法判定：被占用、无权限、组件缺失、超时。
        /// **保留产物**，不据此删除 —— 不能因为此刻读不到就删。
        /// </summary>
        Unknown = 2
    }

    /// <summary>只对有明确损坏证据的归档给出可清理结论，不接触任务状态或用户密码。</summary>
    internal static class ArchiveVerifier
    {
        private const int SevenZipStartHeaderBytes = 32;
        // BinaryReader 按小端读取 7z 签名 37 7A BC AF 27 1C。
        private const uint SevenZipSignaturePrefix = 0xAFBC7A37;
        private const ushort SevenZipSignatureSuffix = 0x1C27;
        private const int SevenZipFatalError = 2;
        private const int KillWaitMs = 2000;
        private const int OutputDrainWaitMs = 2000;

        // 只接受本步的文件或首卷，不能由同目录另一个完整包代替。
        // 复核不继承取消令牌，不传口令，不写产物。
        internal static ArchiveIntegrity CheckCompressionOutput(string path, string directory, bool uncertain)
        {
            try
            {
                bool split = !File.Exists(path);
                string candidate = split ? path + ".001" : path;
                if (!FileSystemHelper.IsWithinFilesystemBoundary(candidate, directory)) return ArchiveIntegrity.Unknown;
                if (split)
                {
                    // 7-Zip 会自行打开后续卷，不能只验证 .001 的路径。
                    foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                        if (FileSystemHelper.ExistsAsReparsePoint(entry)) return ArchiveIntegrity.Unknown;
                }

                // 边界检查允许末段尚不存在；上游检查之后产物也可能消失或被替换。
                if ((File.GetAttributes(candidate) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return ArchiveIntegrity.Unknown;

                // 正常 rc=0 不把每次压缩都变成全量解码；额外拦截未回填的 7z 起始头。
                // 头部异常只升级到 7z t，不单凭猜测删除文件。
                if (!uncertain && (!path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
                    || HasCommittedStartHeader(candidate, split))) return ArchiveIntegrity.Intact;
                return CheckArchiveIntegrity(candidate);
            }
            catch (Exception) { return ArchiveIntegrity.Unknown; }
        }

        private static bool HasCommittedStartHeader(string path, bool split)
        {
            using (var input = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)))
            {
                // 6 字节签名、2 字节版本；其后 24 字节是起始头 CRC、下一头偏移、长度和 CRC。
                if (input.BaseStream.Length < SevenZipStartHeaderBytes
                    || input.ReadUInt32() != SevenZipSignaturePrefix || input.ReadUInt16() != SevenZipSignatureSuffix)
                    return false;
                input.ReadUInt16();
                uint expected = input.ReadUInt32();
                byte[] header = input.ReadBytes(20);
                if (header.Length != 20) return false;
                var crc = new Crc32Core();
                crc.Append(header, 0, header.Length);
                byte[] digest = crc.Finish();
                Array.Reverse(digest); // Crc32Core 输出大端摘要；7z 字段和 Windows x64 均为小端。
                if (BitConverter.ToUInt32(digest, 0) != expected) return false;

                // 分卷的下一头可跨卷，但从文件起点算起的末端仍须能用流位置表示。
                ulong offset = BitConverter.ToUInt64(header, 0), size = BitConverter.ToUInt64(header, 8);
                ulong available = (ulong)((split ? long.MaxValue : input.BaseStream.Length) - SevenZipStartHeaderBytes);
                return offset <= available && size <= available - offset;
            }
        }

        internal static ArchiveIntegrity CheckArchiveIntegrity(string archivePath)
            => CheckArchiveIntegrityCore(archivePath, null, null);

        // 仅用于恢复时的改名候选；扫头、所有候选的测试与排空共用同一扫描时钟。
        internal const int RecoveryProbeBudgetMs = 12000;

        internal static ArchiveIntegrity CheckRenamedArchiveIntegrity(string archivePath, string magic, Stopwatch budget)
        {
            // 固定开关显式选解码器，不让后缀把目标解释成无校验的 split 容器。
            string type;
            switch (magic)
            {
                case "7z": type = "-t7z"; break;
                case "zip": type = "-tzip"; break;
                case "tar": type = "-ttar"; break;
                case "gz": type = "-tgzip"; break;
                case "xz": type = "-txz"; break;
                case "bz2": type = "-tbzip2"; break;
                case "zst": type = "-tzstd"; break;
                default: return ArchiveIntegrity.Unknown;
            }
            if (budget == null || !budget.IsRunning || string.IsNullOrWhiteSpace(archivePath)
                || archivePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || archivePath.IndexOf('"') >= 0
                || Path.GetFullPath(archivePath) != archivePath || Path.GetFileName(archivePath).Length == 0)
                return ArchiveIntegrity.Unknown;
            return CheckArchiveIntegrityCore(archivePath, type, budget);
        }

        private static ArchiveIntegrity CheckArchiveIntegrityCore(string archivePath, string type, Stopwatch budget)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return ArchiveIntegrity.Incomplete;
            try
            {
                // 缺失与无权限不能都按 File.Exists 的 false 处理。
                File.GetAttributes(archivePath);
            }
            catch (FileNotFoundException) { return budget == null ? ArchiveIntegrity.Incomplete : ArchiveIntegrity.Unknown; }
            catch (DirectoryNotFoundException) { return budget == null ? ArchiveIntegrity.Incomplete : ArchiveIntegrity.Unknown; }
            catch (Exception) { return ArchiveIntegrity.Unknown; }

            try
            {
                if (!SevenZipComponents.EnsureComponents(out _)) return ArchiveIntegrity.Unknown;
                var startInfo = new ProcessStartInfo
                {
                    FileName = SevenZipComponents.SevenZipExePath,
                    Arguments = (budget == null ? "t -sccUTF-8 " : "t -sccUTF-8 -spd " + type + " -- ")
                        + "\"" + archivePath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false)
                };

                using (var process = new Process { StartInfo = startInfo })
                {
                    if (budget != null && budget.ElapsedMilliseconds >= RecoveryProbeBudgetMs) return ArchiveIntegrity.Unknown;
                    process.Start();

                    // 与 ExecuteCommand 同样的理由：立刻关 stdin，
                    // 否则 7z 可能停在等输入上而不退出。
                    try { process.StandardInput.Close(); } catch { /* 进程可能已退出 */ }

                    if (budget != null) return CheckRenamedProcess(process, budget);

                    // 同时排空两路；任一路超时或读取失败时都不能凭半截诊断做删除决定。
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    // 有界等待：完整性判定是启动路径上的动作，不能让一次卡住拖住启动。
                    const int IntactCheckBudgetMs = 60 * 1000;
                    if (!process.WaitForExit(IntactCheckBudgetMs))
                    {
                        try { process.Kill(); } catch { /* 可能刚好自己退出 */ }
                        try { process.WaitForExit(KillWaitMs); } catch { /* 尽力而为 */ }
                        return ArchiveIntegrity.Unknown;
                    }

                    if (process.ExitCode == 0) return ArchiveIntegrity.Intact;
                    if (process.ExitCode != SevenZipFatalError || !Task.WaitAll(new Task[] { stdout, stderr }, OutputDrainWaitMs))
                        return ArchiveIntegrity.Unknown;

                    string output = stdout.Result + Environment.NewLine + stderr.Result;
                    // 逐行解析 7-Zip 诊断；路径回显只作为普通文本，不参与分类。
                    bool sawIncompleteDiagnostic = false;
                    foreach (string diagnostic in CommandResult.DiagnosticLines(output))
                    {
                        if (CommandResult.IsPasswordDiagnostic(diagnostic)
                            || CommandResult.MatchesDiagnostic(diagnostic, _unreadableDiagnostics))
                            return ArchiveIntegrity.Unknown;
                        if (IsIncompleteDiagnosticLine(diagnostic))
                            sawIncompleteDiagnostic = true;
                    }
                    return sawIncompleteDiagnostic ? ArchiveIntegrity.Incomplete : ArchiveIntegrity.Unknown;
                }
            }
            catch
            {
                // 组件缺失、路径异常、权限不足 —— 一律「无法判定」，交由调用方保守保留。
                return ArchiveIntegrity.Unknown;
            }
        }

        private static ArchiveIntegrity CheckRenamedProcess(Process process, Stopwatch budget)
        {
            // 未知后缀下的报错也可能来自缺卷、加密或不支持的变体，不用诊断授权删除。
            // 流式丢弃回显，不缓存用户内容。超时只对本次启动的进程请求结束并有界复核。
            bool exited = false;
            try
            {
                var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                long left = RecoveryProbeBudgetMs - budget.ElapsedMilliseconds;
                if (left <= 0 || !process.WaitForExit((int)left)) return ArchiveIntegrity.Unknown;
                exited = true;
                left = RecoveryProbeBudgetMs - budget.ElapsedMilliseconds;
                if (left <= 0 || !Task.WaitAll(new[] { stdout, stderr }, (int)left)) return ArchiveIntegrity.Unknown;
                return process.ExitCode == 0 ? ArchiveIntegrity.Intact : ArchiveIntegrity.Unknown;
            }
            finally
            {
                if (!exited)
                {
                    try { process.Kill(); } catch { /* 已退或无法终止，不授权清理。 */ }
                    try { process.WaitForExit(KillWaitMs); } catch { /* 未确认，仍保留。 */ }
                }
            }
        }

        // 即使另一路已报损坏，也不能把读不到或缺口令当成残片。
        private static readonly string[] _unreadableDiagnostics =
        {
            "Cannot open encrypted archive", "Can not open encrypted archive",
            "Cannot open encrypted file", "Can not open encrypted file",
            "Data Error in encrypted file", "CRC Failed in encrypted file",
            "Access is denied", "Access denied", "The process cannot access the file",
            "The process cannot access the file because it is being used by another process",
            "The process cannot access the file because another process has locked a portion of the file",
            "The file is locked", "being used by another process", "拒绝访问",
            "另一个程序正在使用此文件，进程无法访问", "另一个程序正在使用此文件", "另一个程序正在使用",
            "另一个程序已锁定文件的一部分，进程无法访问",
            "进程无法访问", "文件被锁定"
        };

        private static readonly string[] _incompleteDiagnostics =
        {
            "Unexpected end of archive", "Headers Error", "CRC Failed", "Data Error"
        };

        private static bool IsIncompleteDiagnosticLine(string diagnostic)
        {
            if (CommandResult.MatchesDiagnostic(diagnostic, _incompleteDiagnostics)) return true;

            // 格式名可省略，如「as archive」或「as [7z] archive」；不能只凭 as 放行任意路径。
            const string prefix = "Cannot open the file as ";
            if (!diagnostic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string tail = diagnostic.Substring(prefix.Length);
            if (tail.StartsWith("[", StringComparison.Ordinal))
            {
                int end = tail.IndexOf("] ", StringComparison.Ordinal);
                if (end <= 1) return false;
                for (int i = 1; i < end; i++)
                    if (!char.IsLetterOrDigit(tail[i]) && ".-_".IndexOf(tail[i]) < 0) return false;
                tail = tail.Substring(end + 2);
            }
            return CommandResult.MatchesDiagnostic(tail, "archive");
        }
    }
}
