namespace Auto7z_WPF.Models
{
    public sealed class ProgressInfo
    {
        // 在这里夹紧而不是让调用方各自判断：7-Zip 的百分比流偶尔会越界，
        // 统一限制在 0–100，让进度条和其他消费者拿到相同范围的值。
        public ProgressInfo(int percent, ProgressStage stage)
        {
            Percent = percent < 0 ? 0 : (percent > 100 ? 100 : percent);
            Stage = stage;
        }

        public int Percent { get; }

        public ProgressStage Stage { get; }
    }

    public enum ProgressStage
    {
        Idle = 0,
        Compressing = 1,
        Extracting = 2,
        CalculatingSHA256 = 3,
        Finished = 4,
        Failed = 5,

        /// <summary>
        /// 准备阶段：任务已受理，但 7-Zip 还没开始吐进度。
        ///
        /// **为什么必须有这一档**：大文件在真正开压之前，程序要先做几件耗时的事 ——
        /// 扫描体积（几万文件的目录要遍历整棵树）、建产物目录、提取 7z 组件。
        /// 这期间没有任何进度事件，界面/控制台就停在「上一次的文案」上：
        /// GUI 停在模式名（如「自动模式」），命令行干脆一行都不输出。
        /// 用户看到的是「点了没反应」，而那正是本工具最主要的使用场景（大文件）。
        ///
        /// 早先右键菜单入口能显示「准备中…」，靠的是 ProcessWindow 的 XAML 默认文案
        /// （Text="{DynamicResource ProcessWaiting}"）—— 那是**窗口初始值**，
        /// 不是进度事件。所以只有会创建那个窗口的入口才有这句话，
        /// GUI 主窗口与命令行两条路径始终缺失，本档就是为了补上这个语义。
        ///
        /// 放在枚举末尾：既有成员的数值保持不变，序列化/比较不受影响。
        /// </summary>
        Preparing = 6
    }
}
