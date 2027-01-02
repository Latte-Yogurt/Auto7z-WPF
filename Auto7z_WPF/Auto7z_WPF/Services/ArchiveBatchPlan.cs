using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>在任务线程生成一次分派计划；不依赖窗口、结果状态或日志。</summary>
    internal sealed class ArchiveBatchPlan
    {
        internal sealed class Input
        {
            internal string Path { get; }
            internal ArchiveFormat Format { get; }
            internal string FormatTag { get; }
            internal string InnerTarName { get; }

            internal Input(string path, string magic)
            {
                Path = path;
                string logical = SevenZipService.GetLogicalArchiveName(path);
                // 只有单流压缩格式（或读不到文件头时的后缀回退）才可能需要再解一层。
                // 不能因 ZIP 改名为 .tgz 就删除已解出的内容并报「缺少中间 tar」。
                bool stream = magic == "gz" || magic == "bz2" || magic == "xz" || magic == "zst";
                if ((magic == null || stream) && ArchiveFormatMap.TryGetCompressedTar(logical, out string tag, out string inner))
                {
                    Format = ArchiveFormat.Tar;
                    FormatTag = tag;
                    InnerTarName = inner;
                    return;
                }
                Format = magic == null && logical.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
                    ? ArchiveFormat.Tar : ArchiveFormatMap.Parse(magic) ?? ArchiveFormat.SevenZip;
                FormatTag = Format.ToString();
            }
        }

        internal List<Input> Archives { get; } = new List<Input>();
        internal List<PendingFile> Others { get; } = new List<PendingFile>();
        internal List<string> Missing { get; } = new List<string>();

        // 入口只检查存在性。压缩保留选中的原卷；解压允许用未落地的逻辑名指代首卷。
        // null 仅用于尚未选定模式的交接：检查可用性，但保留用户选择的原路径供出队时再分类。
        internal static PendingFile Classify(string path, OperationMode? mode)
        {
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return null; }

            if (File.Exists(full))
            {
                if (mode.HasValue && mode != OperationMode.Zip && SevenZipService.GetLogicalArchiveName(full) != full)
                    full = SevenZipService.ResolveFirstVolumePath(full);
                return PendingFile.CreateLazy(full, false);
            }
            if (Directory.Exists(full)) return PendingFile.CreateLazy(full, true);
            if (mode == OperationMode.Zip) return null;
            string first = SevenZipService.ResolveFirstVolumePath(full);
            return first == full ? null : PendingFile.CreateLazy(mode.HasValue ? first : full, false);
        }

        internal static string[] PrepareHandoff(string[] paths, OperationMode? mode)
        {
            var prepared = new List<string>(paths.Length);
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                var input = Classify(path, mode);
                if (input != null) prepared.Add(input.Path);
            }
            return prepared.ToArray();
        }

        internal static ArchiveBatchPlan Create(PendingFileBatch batch, bool automatic, CancellationToken token)
        {
            var plan = new ArchiveBatchPlan();
            var volumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in batch.Files)
            {
                token.ThrowIfCancellationRequested();
                string path = file.Path;
                // 目录名即使以 .002 结尾，也不能改解旁边未选中的 .001 文件。
                if (file.IsDirectory)
                {
                    if (automatic) plan.Others.Add(file);
                    else plan.Missing.Add(path);
                    continue;
                }

                // 预检后首卷可能才刚到齐；按实际执行模式再归并续卷，不把它重新打包。
                string logical = SevenZipService.GetLogicalArchiveName(path);
                if (logical != path && !path.EndsWith(".001", StringComparison.Ordinal))
                {
                    if (SevenZipService.TryResolveSplit(path, out string first)) path = first;
                    else if (automatic && IsArchiveStem(logical))
                    {
                        if (volumes.Add(logical + ".001")) plan.Missing.Add(logical + ".001");
                        continue;
                    }
                }
                if (!File.Exists(path))
                {
                    plan.Missing.Add(path);
                    continue;
                }
                bool split = path.EndsWith(".001", StringComparison.Ordinal);
                if (split && !volumes.Add(path)) continue;

                string magic = ArchiveFormatMap.DetectByMagic(path);
                if (!automatic || split || magic != null) plan.Archives.Add(new Input(path, magic));
                else plan.Others.Add(file);
            }
            return plan;
        }

        // report.2024、photo.002 等普通数字后缀不能只因同批里有归档就被丢弃。
        private static bool IsArchiveStem(string path)
        {
            string extension = Path.GetExtension(path);
            return ArchiveFormatMap.Parse(extension.TrimStart('.')).HasValue
                || extension.Equals(".rar", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".cab", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".wim", StringComparison.OrdinalIgnoreCase)
                // 单流续卷通常没有文件头；缺首卷时按主名识别，不把续卷当普通文件重新压缩。
                || extension.Equals(".gz", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bz2", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".xz", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".zst", StringComparison.OrdinalIgnoreCase)
                || ArchiveFormatMap.TryGetCompressedTar(path, out _, out _);
        }
    }
}
