using System.Collections.Generic;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 一批文件的校验计算结果。
    ///
    /// 存在的理由：只返回 string[] 时，调用方无法区分「这批只有 4 个文件」与
    /// 「这批有 5 个文件但 1 个读失败被跳过」。前者是正常的，后者意味着写出的校验清单不完整，
    /// 而用户会拿这份清单去校验一整套压缩包 —— 缺一项就等于永远校验不过，且原因不可见。
    /// </summary>
    public class HashBatchResult
    {
        public HashBatchResult(string[] lines, IList<string> failedFiles)
            : this(lines, failedFiles, null)
        {
        }

        public HashBatchResult(string[] lines, IList<string> failedFiles, IList<string> changedDuringReadFiles)
        {
            Lines = lines ?? new string[0];
            FailedFiles = failedFiles ?? new List<string>();
            ChangedDuringReadFiles = changedDuringReadFiles ?? new List<string>();
        }

        /// <summary>成功算出的行（格式 "hex *filename"）；有重名时保留计算结果，但不可发布为清单。</summary>
        public string[] Lines { get; private set; }

        /// <summary>未列入 <see cref="Lines"/> 的失败路径，可能含未能枚举的目录或未规范化的输入。</summary>
        public IList<string> FailedFiles { get; private set; }

        /// <summary>
        /// 算出了值，但读前与读后的文件指纹不同的文件路径。
        ///
        /// 这些行在 <see cref="Lines"/> 里，但并发写入时读到的字节未必来自同一时刻，
        /// 未必等于磁盘上此刻的内容。以前这种文件与正常文件完全无法区分：
        /// `FileShare.ReadWrite` 允许别的进程同时写，摘要照样算得出来，于是清单可能永远校验不过，
        /// 而清单本身看起来完美无缺。
        ///
        /// 仅在两次都能取得指纹且长度或最后写入时间不同时登记；未登记不能证明文件没变过。
        /// 这是一条**新的诚实契约**，不改变原有任何行为 —— 行照样写出去（总比没有强），
        /// 只是把「这一行可能已经过时」这件事摆到调用方眼前。
        /// </summary>
        public IList<string> ChangedDuringReadFiles { get; private set; }

        /// <summary>输入展开后存在相同的清单文件名，无法仅凭行内名称区分各项。</summary>
        public bool HasDuplicateNames { get; internal set; }

        /// <summary>是否未发现收集缺项、重名、失败路径或读取前后的指纹变化。</summary>
        public bool IsComplete { get { return !CollectionIncomplete && !HasDuplicateNames && FailedFiles.Count == 0 && ChangedDuringReadFiles.Count == 0; } }

        // 交付后收集产物就已缺项；不虚构一个「读取失败」的文件来表示枚举异常。
        internal bool CollectionIncomplete { get; set; }

        /// <summary>成功行数与失败路径数之和，不展开未能枚举的目录。</summary>
        public int TotalFiles { get { return Lines.Length + FailedFiles.Count; } }

        /// <summary>
        /// 上一轮遗留的同名校验清单最后怎么了。
        ///
        /// 只有写清单流程实际进入零行清理时才有意义：此时没有新清单可写，
        /// 磁盘上若还留着上一轮的清单，它会被当成本次产物的校验文件。
        /// 调用方据此决定提示「已清除」还是「删不掉，请手动检查」——
        /// 两种情况对用户的意义完全不同，不能合并成一句「清单没生成」。
        ///
        /// 清理时，<see cref="StaleManifestOutcome.NotPresent"/> 表示判定旧清单不存在，无法确认则报
        /// <see cref="StaleManifestOutcome.RemovalFailed"/>。未走清理时的枚举默认值不能用来判断磁盘状态。
        /// </summary>
        public StaleManifestOutcome StaleManifest { get; internal set; }

        public static HashBatchResult Empty()
        {
            return new HashBatchResult(new string[0], new List<string>());
        }
    }

    /// <summary>旧校验清单的清理结果，见 <see cref="HashBatchResult.StaleManifest"/>。</summary>
    public enum StaleManifestOutcome
    {
        /// <summary>执行清理时判定旧清单不存在；未执行清理时也可能保留此默认值。</summary>
        NotPresent,

        /// <summary>确认旧清单存在且已删除。</summary>
        Removed,

        /// <summary>
        /// 没能确认旧清单已被清除：它确实还在（删不掉），或者连「在不在」都无法判断。
        ///
        /// 两种情况的用户动作是同一个 —— 去那个路径手动看一眼 —— 所以合并为一个状态。
        /// 但**绝不能**把它报成 <see cref="NotPresent"/>：那等于宣称磁盘是干净的，
        /// 而实际可能正躺着一份描述着别的内容的清单。
        /// </summary>
        RemovalFailed
    }
}
