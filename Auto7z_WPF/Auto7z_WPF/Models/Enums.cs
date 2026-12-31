namespace Auto7z_WPF.Models
{
    public enum ArchiveFormat
    {
        SevenZip = 0,
        Zip = 1,
        Tar = 2
    }

    public enum CompressionLevelPreset
    {
        Store = 0,
        Normal = 1,
        Ultra = 2
    }

    public enum RuntimeModePreset
    {
        Low = 0,
        Balanced = 1,
        High = 2
    }

    public enum OperationMode
    {
        Auto = 0,
        Zip = 1,
        UnZip = 2
    }

    /// <summary>
    /// 结果行的三态：成功、警告、失败。警告也可提示跳过的输入，不代表整批成功。
    ///
    /// 只留「失败/成功」两态时，带警告的成功会被涂成红色 —— 那与语义相反：
    /// 归档确实产出了，只是少了几个条目，退出码给 1 已经足够表达「未完全成功」。
    ///
    /// <see cref="Success"/> 必须保持为 0，作为枚举的默认值；主窗显示时，
    /// 未识别的严重度也由着色逻辑的 default 分支按成功处理。
    /// </summary>
    public enum ResultSeverity
    {
        Success = 0,
        Warning = 1,
        Failed = 2
    }

    // 运行方式由编译期与启动方式共同决定，不能按「有没有主窗口」反推：
    // 三种模式连「信息往哪写、怎么问用户」都不同，混用会把控制台输出漏进 GUI 进程。
    public enum RunMode
    {
        Gui = 0,

        Console = 1,

        ShellMenu = 2
    }

    /// <summary>
    /// 本次任务做什么：决定产物目录名里的本地化中段词（如「压缩文件 / 解压文件」）。
    ///
    /// 与 <see cref="OperationMode"/> 的区别：那个是**用户选的模式**（自动/压缩/解压），
    /// 而自动模式会把同一批输入拆成两种任务分别执行。目录名表达的是**这一条任务**
    /// 实际在做什么，所以必须由分派结果决定，不能拿用户选的那个模式去猜。
    /// </summary>
    public enum ArchiveTaskKind
    {
        /// <summary>压缩：目录名使用压缩标签（简中为「压缩文件」）。</summary>
        Compress = 0,

        /// <summary>解压：目录名使用解压标签（简中为「解压文件」）。</summary>
        Extract = 1
    }

    /// <summary>
    /// 产物目录的命名上下文：**源名 + 任务类型**，两者都在流程起点一次定下。
    ///
    /// 为什么要把它们装成一个类型，而不是让 <c>GenerateTaskFolderName()</c>
    /// 各调用点自己拼名字：
    ///
    ///   1. 源名必须在**整个流程的起点**取（压缩侧取本批第一项、解压侧取归档逻辑名），
    ///      到了真正建目录那一步，手上只剩一个临时路径，已经无从知道压的是什么；
    ///   2. 目录名格式只允许存在一处实现。压缩与解压的调用点各拼一遍，迟早分叉 ——
    ///      这类「两处拼同一个名字」的缺陷在本项目里已经出现过。
    ///
    /// 只做数据承载，不依赖任何服务，便于单元测试与静态检查。
    /// </summary>
    public struct TaskFolderContext
    {
        private readonly string _sourceName;

        private readonly ArchiveTaskKind _kind;

        private TaskFolderContext(string sourceName, ArchiveTaskKind kind)
        {
            _sourceName = sourceName;
            _kind = kind;
        }

        /// <summary>被处理的文件（不含扩展名）或文件夹名；可能为空/含非法字符，由生成函数负责清洗。</summary>
        public string SourceName => _sourceName;

        public ArchiveTaskKind Kind => _kind;

        /// <summary>压缩任务：<paramref name="sourceName"/> 取本批首项的文件基名或目录名。</summary>
        public static TaskFolderContext ForCompress(string sourceName)
        {
            return new TaskFolderContext(sourceName, ArchiveTaskKind.Compress);
        }

        /// <summary>解压任务：<paramref name="sourceName"/> 取归档名（分卷归并成逻辑名后去掉扩展名）。</summary>
        public static TaskFolderContext ForExtract(string sourceName)
        {
            return new TaskFolderContext(sourceName, ArchiveTaskKind.Extract);
        }
    }
}
