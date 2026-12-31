using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Auto7z_WPF.Models
{
    public sealed class PendingFile
    {
        private bool _sizeKnown;

        public PendingFile(string path, long sizeInBytes, bool isDirectory)
        {
            Path = path;
            SizeInBytes = sizeInBytes;
            IsDirectory = isDirectory;
            _sizeKnown = true;
        }

        // 界面线程只做存在性检查，目录字节数留到任务线程再算：
        // 拖一个几万文件的目录进来时，递归遍历整棵树足以让窗口冻住。
        public static PendingFile CreateLazy(string path, bool isDirectory)
        {
            var file = new PendingFile(path, 0, isDirectory);
            file._sizeKnown = false;
            return file;
        }

        public string Path { get; }

        public long SizeInBytes { get; private set; }

        public bool SizeKnown => _sizeKnown;

        public void SetSize(long sizeInBytes)
        {
            // 已知大小不再改写，避免后续统计覆盖分卷判断所用的值。
            // 检查和赋值不构成原子操作，不能用来协调并发统计。
            if (_sizeKnown) return;
            _sizeKnown = true;
            SizeInBytes = sizeInBytes < 0 ? 0 : sizeInBytes;
        }

        public bool IsDirectory { get; }

        public string Name => System.IO.Path.GetFileName(Path);
    }

    /// <summary>
    /// 一次体积统计的结果：字节数 + 因打不开/枚举中断而整棵跳过的子树数量。
    ///
    /// 标准 <c>Func</c> 委托不能直接表达 <c>out</c> 形参，
    /// 因此用结构体同时返回字节数和跳过明细，调用方仍可
    /// 把统计函数作为参数传入。
    /// </summary>
    public struct SizeProbeResult
    {
        /// <summary>统计到的字节数；-1 表示整条路径都读不出来。</summary>
        public long Bytes;

        /// <summary>读到了、但这几棵子树被跳过；&gt; 0 即「没读全」。</summary>
        public int SkippedDirectories;
    }

    public sealed class PendingFileBatch
    {
        public PendingFileBatch(IEnumerable<PendingFile> files)
        {
            Files = (files ?? Enumerable.Empty<PendingFile>()).ToList();
        }

        public IReadOnlyList<PendingFile> Files { get; }

        public bool IsEmpty => Files.Count == 0;

        /// <summary>已知文件大小之和；超过 long 范围时饱和，未知项不参与累加。</summary>
        public long TotalSizeInBytes
        {
            get
            {
                long total = 0;
                foreach (PendingFile file in Files)
                {
                    long bytes = file.SizeInBytes;
                    if (bytes <= 0) continue;
                    if (bytes > long.MaxValue - total) return long.MaxValue;
                    total += bytes;
                }
                return total;
            }
        }

        /// <summary>
        /// 按剩余预算逐项探测；恰好等于阈值时仍要检查后续非空项。
        /// 超出时返回阈值 + 1（不超过 long.MaxValue）。估值不写入 PendingFile 的精确大小缓存。
        /// </summary>
        internal long MeasureForVolume(long volumeBytes, Func<string, long, CancellationToken, SizeProbeResult> probe,
            CancellationToken token, out int incompleteCount)
        {
            if (volumeBytes < 0) throw new ArgumentOutOfRangeException(nameof(volumeBytes));
            if (probe == null) throw new ArgumentNullException(nameof(probe));
            token.ThrowIfCancellationRequested();
            incompleteCount = 0;
            long total = 0;
            // 同一输入重复出现时只探测一次，不改变原批次对每个条目的计量语义。
            var measured = Files.Count > 1 ? new Dictionary<string, SizeProbeResult>(StringComparer.OrdinalIgnoreCase) : null;
            foreach (PendingFile file in Files)
            {
                token.ThrowIfCancellationRequested();
                long remaining = volumeBytes - total;
                SizeProbeResult sample;
                if (file.SizeKnown)
                {
                    sample = new SizeProbeResult { Bytes = file.SizeInBytes };
                }
                else if (measured == null || file.Path == null || !measured.TryGetValue(file.Path, out sample))
                {
                    sample = probe(file.Path, remaining, token);
                    token.ThrowIfCancellationRequested();
                    if (measured != null && file.Path != null) measured[file.Path] = sample;
                }

                if (sample.Bytes < 0 || sample.SkippedDirectories > 0) incompleteCount++;
                if (sample.Bytes <= 0) continue;
                if (sample.Bytes > remaining)
                    return volumeBytes == long.MaxValue ? long.MaxValue : volumeBytes + 1;
                total += sample.Bytes;
            }
            return total;
        }

        // 需要精确体积的调用方仍可延迟补齐所有未统计的条目。
        public void EnsureSizes(Func<string, long> compute)
        {
            EnsureSizes(compute, out _);
        }

        /// <summary>
        /// 补齐体积，并回报有多少条目的体积没读全。
        ///
        /// 这个数字只用于留痕，不影响压缩本身：体积算少一点只会让分卷判断偏保守，
        /// 而读失败不该让一次压缩中断。但「算少了」必须能被看见，
        /// 否则用户遇到「该分卷却没分」时日志里一个字都没有。
        /// </summary>
        public void EnsureSizes(Func<string, long> compute, out int incompleteCount)
        {
            incompleteCount = 0;
            if (compute == null) return;

            foreach (var file in Files)
            {
                if (file.SizeKnown) continue;

                long size = compute(file.Path);
                file.SetSize(size);

                // SetSize 会把负数夹成 0，所以必须在这里判断原始返回值。
                if (size < 0) incompleteCount++;
            }
        }

        /// <summary>
        /// 带明细的版本：统计函数同时回报该路径下被跳过的子树数量。
        ///
        /// 两种不完整都计入 incompleteCount：
        /// - 整条路径读不出来（<see cref="SizeProbeResult.Bytes"/> 为 -1）；
        /// - 路径本身统计到了，但其中若干棵子树被跳过（SkippedDirectories &gt; 0）。
        /// 后者尤其容易漏掉 —— 早先连计数都没有，`GetSizeInBytes` 只回一个数字，
        /// 调用方分不清「确实只有这么大」与「少读了几棵子树」。
        /// </summary>
        public void EnsureSizes(Func<string, SizeProbeResult> compute, out int incompleteCount)
        {
            incompleteCount = 0;
            if (compute == null) return;

            foreach (var file in Files)
            {
                if (file.SizeKnown) continue;

                SizeProbeResult probe = compute(file.Path);
                file.SetSize(probe.Bytes);

                if (probe.Bytes < 0 || probe.SkippedDirectories > 0) incompleteCount++;
            }
        }
    }
}
