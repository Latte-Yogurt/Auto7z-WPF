using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 命令行解析入口，并负责把外壳扩展经共享内存传来的路径读出来。
    /// </summary>
    public static class ShellCommandService
    {
        #region 开关定义
        /// <summary>共享内存候选参数的前缀；格式匹配且读出非 null 列表时才置 fromShell。</summary>
        private const char MapPrefix = '#';
        private const long MaxMapBytes = 64L * 1024 * 1024;

        public const string SwitchAuto = "-a";
        public const string SwitchZip = "-z";
        public const string SwitchUnZip = "-uz";

        public const string SwitchRegister = "-r";

        public const string SwitchUnRegister = "-ur";

        public const string SwitchHelp = "-h";

        /// <summary>
        /// 只跑崩溃残留恢复、然后退出。
        ///
        /// **这个开关是给看门狗用的，不是给人的。** 主程序被强杀后，看门狗
        /// （<c>Auto7zWatchdog.exe</c>）用它尝试重新拉起原产品入口：
        /// 跑一遍 <c>TaskStateService.CleanupStaleTask</c>，按恢复规则处理残留，然后退出。
        ///
        /// 为什么不让看门狗自己去删文件：那等于把「该删哪个目录、产物是否完整、
        /// 有没有所有权标记」这套判据复制第二份。两份判据迟早会分叉，
        /// 而分叉的后果是删错用户的东西。看门狗只负责在确认目标退出且命中归属锁后请求恢复，
        /// 「怎么清」永远只有产品里那一份实现。
        ///
        /// 它必须是一个**不启动看门狗、不建锁、不起任何恢复链**的叶子。
        /// 这条性质由 <c>App.RunRecoveryOnly</c> 与 <c>WatchdogLauncher.Start</c>
        /// 的调用位置共同保证，见那两处的说明。
        /// </summary>
        public const string SwitchRecover = "-recover";

        /// <summary>
        /// 合法的开关白名单。解析时先逐项分发，再检查未分发的参数。
        ///
        /// 未命中白名单时还要区分开关与路径：
        ///   - /A、--help、-abc 之类形似开关且磁盘上查不到时，收集为未知开关；
        ///   - 其余按路径处理，包括磁盘上存在的同名文件或目录。
        /// 不把未知开关的形态判定当作合法开关的定义。
        /// </summary>
        private static readonly string[] _knownSwitches =
        {
            SwitchAuto, SwitchZip, SwitchUnZip, SwitchRegister, SwitchUnRegister, SwitchHelp,
            SwitchRecover
        };

        /// <summary>
        /// 参数是否命中白名单。大小写不敏感（README 承诺 <c>-A</c> 与 <c>-a</c> 等价）。
        ///
        /// 本方法查询 _knownSwitches；解析循环还会逐项比对已知开关。
        /// 新增或删除开关需同步更新白名单和分发分支。
        /// </summary>
        public static bool IsKnownSwitch(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg)) return false;

            foreach (string known in _knownSwitches)
            {
                if (string.Equals(arg, known, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        /// <summary>
        /// 把模式开关翻译成「执行哪个任务」。未知开关一律按自动分派处理。
        ///
        /// 为什么这个映射放在本类：本类持有开关的定义（<c>SwitchAuto</c> 等常量与白名单），
        /// 「某个开关该干什么」属于同一份知识。早先 ConsoleTaskRunner 与
        /// ShellMenuTaskRunner 各写了一遍同样的 switch，两份的分支与默认值必须永远一致 ——
        /// 将来加一个模式开关（比如 -t 指定 tar），漏改一处就出现
        /// 「命令行能用、右键菜单不认」这种只在特定入口复现的怪问题。
        ///
        /// 两个入口在进度回调上的区别：命令行路径传 null（进度直接写控制台），
        /// 外壳菜单路径传真实的回调（进度要刷 ProcessWindow）。
        /// </summary>
        /// <param name="viewModel">要驱动任务的 ViewModel。</param>
        /// <param name="mode">模式开关，可能为 null。</param>
        /// <param name="report">进度回调，可为 null。</param>
        public static void RunByMode(Auto7zViewModel viewModel, string mode, System.Action<ProgressInfo> report)
        {
            if (viewModel == null) return;

            if (string.Equals(mode, SwitchUnZip, StringComparison.OrdinalIgnoreCase))
            {
                viewModel.RunExtractAndWait(report);
                return;
            }

            if (string.Equals(mode, SwitchZip, StringComparison.OrdinalIgnoreCase))
            {
                viewModel.RunCompressAndWait(report);
                return;
            }

            // SwitchAuto 与 null（不带开关）都走自动分派，
            // 与用法说明里的默认行为一致。
            viewModel.RunAutoDispatchAndWait(report);
        }

        #endregion
        #region 模式映射（全项目唯一入口）

        /// <summary>
        /// 把模式文本翻译成 <see cref="OperationMode"/>。**全项目唯一的模式映射入口。**
        ///
        /// ## 为什么只能有一处
        ///
        /// 这份映射原本有两份：命令行解析一份、配置文件解析一份。两份的**输入域不同**
        /// （前者只认 `-a`/`-z`/`-uz`，后者还认枚举名与小写），于是「同一个概念该认哪些写法」
        /// 这个知识被写了两遍 —— 加一种写法就要记得改两处，漏一处就出现
        /// 「配置文件里写了中文却只对命令行生效」这类诡异现象。
        ///
        /// 更早还有一次真实事故：两份实现的**兜底方向相反**
        /// （`App.ParseMode` 未知→Zip、`MainWindow.ParseHanded` 未知→Auto），
        /// 同一个非法开关在命令行压成包、在拖拽入口却能自动识别。
        /// 现在合并为一份超集实现，兜底统一为 <see cref="OperationMode.Auto"/>。
        ///
        /// ## 输入域（按优先级）
        ///
        /// 1. **命令行开关**：`-a` / `-z` / `-uz`（大小写不敏感）
        /// 2. **枚举名**：`Auto` / `Zip` / `UnZip`（忽略大小写，TryParse 后用 GetName 回比）
        /// 3. **小写单词**：`auto` / `zip` / `unzip`（同一分支，只认单个名称，不认数字或逗号组合）
        /// 4. **中文**：`自动`/`压缩`/`解压`（简体）与 `自動`/`壓縮`/`解壓`（繁体）
        /// 5. **其余**（含 null / 空白 / 无法识别）：一律 <see cref="OperationMode.Auto"/>
        ///
        /// 第 5 条的兜底方向与「不带开关时的默认行为」一致 —— 自动模式两种输入都会处理，
        /// 猜错方向的代价最小。
        /// </summary>
        /// <param name="mode">模式开关、枚举名或本地化词，可能为 null。</param>
        /// <returns>对应的操作模式；无法识别时为 <see cref="OperationMode.Auto"/>。</returns>
        public static OperationMode ParseOperationMode(string mode)
        {
            // 先归一化成一个「候选模式」，再在末尾按是否识别返回。
            //
            // **为什么不每个分支各写一句 return**：
            // archcheck 的 A4 用它来验证「兜底方向唯一」—— 判据是
            // 「`return OperationMode.Zip` 在方法体内不超过 1 次」。
            // 逐个分支返回会让 Zip 出现多次，A4 就分不清哪个才是兜底。
            // 未识别时显式返回 Auto，已识别时统一返回候选值。
            OperationMode candidate = OperationMode.Auto;
            bool recognized = false;

            if (!string.IsNullOrWhiteSpace(mode))
            {
                string trimmed = mode.Trim();

                // 1. 命令行开关（英文，大小写不敏感）
                if (string.Equals(trimmed, SwitchZip, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = OperationMode.Zip;
                    recognized = true;
                }
                else if (string.Equals(trimmed, SwitchUnZip, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = OperationMode.UnZip;
                    recognized = true;
                }
                else if (string.Equals(trimmed, SwitchAuto, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = OperationMode.Auto;
                    recognized = true;
                }
                else if (Enum.TryParse(trimmed, ignoreCase: true, out OperationMode parsed)
                         && string.Equals(trimmed, Enum.GetName(typeof(OperationMode), parsed), StringComparison.OrdinalIgnoreCase))
                {
                    // 2/3. 只接受单个枚举名；TryParse 也能解析数字及逗号组合，不能仅检查结果值。
                    candidate = parsed;
                    recognized = true;
                }
                else
                {
                    // 4. 中文（简繁各一套）
                    switch (trimmed.ToLowerInvariant())
                    {
                        case "自动":
                        case "自動":
                            candidate = OperationMode.Auto;
                            recognized = true;
                            break;
                        case "压缩":
                        case "壓縮":
                            candidate = OperationMode.Zip;
                            recognized = true;
                            break;
                        case "解压":
                        case "解壓":
                            candidate = OperationMode.UnZip;
                            recognized = true;
                            break;
                    }
                }
            }

            // 5. 未识别（含 null / 空白）→ 自动模式。
            // `recognized` 保留在这里是为了让上面每个分支的语义显式可读，
            // 也方便将来加「未知值是否要记日志」时不必重构。
            if (!recognized) return OperationMode.Auto;

            return candidate;
        }

        #endregion

        #region 简化重载
        public static void Parse(string[] args, out List<string> paths, out string mode,
            out bool register, out bool unregister, out bool help, out bool fromShell)
        {
            Parse(args, out paths, out mode, out register, out unregister, out help, out fromShell,
                out _, out _, out _);
        }

        public static void Parse(string[] args, out List<string> paths, out string mode,
            out bool register, out bool unregister, out bool help, out bool fromShell,
            out List<string> unknownSwitches)
        {
            Parse(args, out paths, out mode, out register, out unregister, out help, out fromShell,
                out unknownSwitches, out _, out _);
        }

        #endregion
        #region 完整解析入口与路径映射
        /// <summary>
        /// 完整解析入口。
        ///
        /// <paramref name="conflictingSwitches"/> 与 <paramref name="unknownSwitches"/> 分开：
        /// 两者都是"参数写错了"，但用户要做的事不同 ——
        /// 前者是「两个互斥开关同时给了，删掉一个」，后者是「这个开关根本不存在」。
        /// 合并成一句「无法识别的选项」会让用户去查文档找那个"不存在"的开关，
        /// 而它其实存在、只是不能和另一个同时用。
        ///
        /// <paramref name="recover"/> 单列一个输出参数而不是塞进 mode：
        /// <see cref="SwitchRecover"/> 与三个模式开关是**正交**的两件事 ——
        /// 它不决定"压还是解"，只决定"这条进程是来收尾的还是来干活的"。
        /// 混进 mode 会让 ParseOperationMode 多出一个既不压缩也不解压的返回值，
        /// 而那三个分支的调用方全都在假设"拿到 mode 就必须跑一个任务"。
        /// </summary>
        public static void Parse(string[] args, out List<string> paths, out string mode,
            out bool register, out bool unregister, out bool help, out bool fromShell,
            out List<string> unknownSwitches, out List<string> conflictingSwitches,
            out bool recover)
        {
            // 先初始化输出：集合为空，模式为 null，各标志为 false。
            paths = new List<string>();
            mode = null;
            register = false;
            unregister = false;
            help = false;
            fromShell = false;
            recover = false;
            unknownSwitches = new List<string>();
            conflictingSwitches = new List<string>();

            if (args == null) return;

            foreach (string arg in args)
            {
                if (string.IsNullOrWhiteSpace(arg)) continue;

                // **区分「格式像协议」与「确实是协议」，两者处理不同。**
                //
                // `#` 是合法 Windows 文件名字符，所以 `#backup.txt` 是一个**真实文件**；
                // 而 `#name:bytes:event` 是外壳扩展写的共享内存协议参数。
                //
                // 早先这里无条件 `continue`：
                //
                //     Auto7z.exe "#backup.txt"
                //
                // `ReadPathMap` 解析失败返回 null，但 `continue` 照旧执行 ——
                // 真实存在的文件既不进 paths、也不报错，用户看到「什么都没发生」。
                //
                // 但反过来「解析失败就一律当路径」也不对：格式完全符合协议、
                // 只是映射打不开（外壳刚退出、共享内存已释放）时，
                // `#NoSuchMap:123:NoSuchEvent` 会变成一个**不存在的文件路径**，
                // 排在任务列表里等着报「找不到文件」。
                //
                // 所以按**格式**分流，而不是按解析是否成功分流：
                //   · 格式符合协议（三段、第二段是数字）→ 这是协议参数，
                //     无论映射能不能打开都**不**当路径；解析成功就取路径。
                //   · 格式不符合 → 普通文件名，继续往下走路径处理。
                //
                // 判断函数用 LooksLikePathMap，只做**格式**校验，不碰共享内存。
                if (arg.Length > 1 && arg[0] == MapPrefix)
                {
                    if (LooksLikePathMap(arg))
                    {
                        List<string> mapped = ReadPathMap(arg);
                        if (mapped != null)
                        {
                            paths.AddRange(mapped);
                            fromShell = true;
                        }
                        continue;
                    }

                    // 格式不符合协议：当作普通文件名，继续往下走（不 continue）。
                }

        #endregion
        #region 开关白名单与冲突判定
                // 这里逐一分发已知开关；其余参数还可能按路径处理 ——
                // 是否算「未知开关」还要看白名单、LooksLikeSwitch 和磁盘存在性。
                //
                // 三个模式开关互斥。早先的写法是「后来者覆盖先来者」，于是
                //     Auto7z.exe -z -uz a.txt
                // 会静默按 -uz 执行（解压一个文本文件，失败），而用户以为自己同时给了
                // 两个开关、程序应当报错。命令行的契约是「参数写错必须让调用方知道」。
                if (string.Equals(arg, SwitchAuto, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, SwitchZip, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, SwitchUnZip, StringComparison.OrdinalIgnoreCase))
                {
                    if (mode != null && !string.Equals(mode, arg, StringComparison.OrdinalIgnoreCase))
                    {
                        // 两个**不同**的模式开关：冲突。记下两个，让调用方能给出
                        // 「-z 与 -uz 不能同时使用」这种用户看得懂的提示。
                        string firstMode = mode;
                        if (!conflictingSwitches.Exists(s => string.Equals(s, firstMode, StringComparison.OrdinalIgnoreCase)))
                            conflictingSwitches.Add(mode);
                        if (!conflictingSwitches.Exists(s => string.Equals(s, arg, StringComparison.OrdinalIgnoreCase)))
                            conflictingSwitches.Add(arg);
                        continue;
                    }
                    mode = arg;
                    continue;
                }

                if (string.Equals(arg, SwitchRegister, StringComparison.OrdinalIgnoreCase))
                {
                    register = true;
                    continue;
                }
                if (string.Equals(arg, SwitchUnRegister, StringComparison.OrdinalIgnoreCase))
                {
                    unregister = true;
                    continue;
                }
                if (string.Equals(arg, SwitchHelp, StringComparison.OrdinalIgnoreCase))
                {
                    help = true;
                    continue;
                }

                // 恢复开关：只是置位，不参与模式判定。
                //
                // 它**不**与模式开关互斥：将来若有人写 `-recover -uz`，那是毫无意义的组合，
                // 但把它报成"选项冲突"会让看门狗这条路径多一个可能出错的分支，
                // 而看门狗传的参数是我们自己生成的、永远只有这一个开关。
                // 此处只置位，仍解析其余参数；启动层优先执行恢复并返回。
                if (string.Equals(arg, SwitchRecover, StringComparison.OrdinalIgnoreCase))
                {
                    recover = true;
                    continue;
                }

                // 走到这里说明上面的分发没有命中。
                // 先用白名单判一次：命中说明「是已知开关但没有对应的分发分支」，
                // 那是代码缺陷（新增开关时漏改解析）；这里仍归入未知开关列表，
                // 避免静默当路径处理，但调用方无法据此区分漏分发和输入错误。
                if (IsKnownSwitch(arg))
                {
                    unknownSwitches.Add(arg);
                    continue;
                }

                // 未命中白名单：形如开关且磁盘上查不到的才按未知处理，并收集起来一次报出。
                // 只报第一个的话，用户改掉一个还会再撞上下一个，反复试错。
                // 磁盘上真有同名文件（名字恰好以 - 开头）时仍按路径处理，这是 README 的承诺。
                if (LooksLikeSwitch(arg) && !ExistsOnDisk(arg))
                {
                    unknownSwitches.Add(arg);
                    continue;
                }

                paths.Add(arg);
            }

            // 登记与撤销不能互相覆盖。仅帮助时仍不执行任何动作；原有未知/模式冲突优先级不变。
            if (register && unregister && !help)
            {
                conflictingSwitches.Add(SwitchRegister);
                conflictingSwitches.Add(SwitchUnRegister);
            }
        }

        #endregion
        #region 开关形态与磁盘存在性判定
        /// <summary>
        /// 判断参数长得像开关：至少两个字符且以 - 或 / 开头。
        ///
        /// 注意这里**不**做精确匹配 —— 精确匹配的结果交给白名单决定。
        /// 本方法的职责只有一件事：区分「用户想写的开关」与「一个普通路径」。
        /// </summary>
        private static bool LooksLikeSwitch(string arg)
        {
            return arg.Length > 1 && (arg[0] == '-' || arg[0] == '/');
        }

        /// <summary>磁盘上真有以 - 开头的文件时仍按路径处理，避免把真实文件当成拼错的开关。</summary>
        private static bool ExistsOnDisk(string path)
        {
            try
            {
                return File.Exists(path) || Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }
        #endregion

        #region 共享内存路径映射
        /// <summary>
        /// 检查 `#name:bytes:event` 的三段格式（分隔符是半角冒号）。
        /// 映射名非空，字节数是 1 至 64 MiB 范围内的整数，事件名可为空。
        /// 格式不符时仍走普通参数处理；格式符合时由 ReadPathMap 尝试读取
        /// 以 NUL 分隔的 UTF-16 路径列表，读取返回 null 时不追加路径。
        /// 本方法本身只判断参数是否符合协议格式。
        ///
        /// 只做格式校验（`#name:bytes:event` 三段、第二段是合法数字、长度在上界内），
        /// **不接触共享内存** —— 所以它和「映射此刻能不能打开」是两件事。
        ///
        /// 为什么要分开：`#` 是合法文件名字符。用「解析是否成功」来分流，
        /// 会把「格式对但映射已释放」的协议参数当成一个不存在的文件路径；
        /// 用「格式是否符合」来分流，才能同时满足：
        ///
        ///   · `#backup.txt`              → 格式不符 → 普通文件（真实存在就能用）
        ///   · `#NoSuchMap:123:NoSuchEv` → 格式相符 → 协议参数（不当作文件）
        /// </summary>
        /// <param name="argument">以 `#` 开头的参数。</param>
        /// <returns>格式符合协议返回 true。</returns>
        private static bool LooksLikePathMap(string argument)
        {
            if (string.IsNullOrEmpty(argument) || argument[0] != MapPrefix) return false;

            // 与 ReadPathMap 保持同一套格式判据。改一处必须改另一处，
            // 否则会出现「格式判为协议、解析却按另一套规则拒绝」的错位。
            string body = argument.Substring(1);
            string[] parts = body.Split(':');
            if (parts.Length != 3) return false;

            if (parts[0].Length == 0) return false;

            long totalBytes;
            if (!long.TryParse(parts[1], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out totalBytes))
            {
                return false;
            }

            if (totalBytes <= 0 || totalBytes > MaxMapBytes) return false;

            return true;
        }

        private static List<string> ReadPathMap(string argument)
        {
            string body = argument.Substring(1);
            string[] parts = body.Split(':');
            if (parts.Length != 3) return null;

            string mapName = parts[0];
            long totalBytes;
            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out totalBytes))
                return null;
            string eventName = parts[2];

            // 上界必须在这里挡住：totalBytes 来自不可信的参数文本，
            // 超出 int 范围时 unchecked 强转可能截断为错误的长度，甚至变成负数；
            // 即使在 int 范围内，过大的值也可能直接申请数 GB 内存。
            // 外壳扩展写进来的路径串最大也就几十 MB，64MB 足够覆盖 200 个长路径。
            if (mapName.Length == 0 || totalBytes <= 0 || totalBytes > MaxMapBytes) return null;

            List<string> paths = new List<string>();

            try
            {
                using (var mapping = MemoryMappedFile.OpenExisting(mapName, MemoryMappedFileRights.Read))
                {
                    int byteCount = (int)totalBytes;
                    using (var view = mapping.CreateViewAccessor(0, byteCount, MemoryMappedFileAccess.Read))
                    {
                        byte[] buffer = new byte[byteCount];
                        view.ReadArray(0, buffer, 0, byteCount);

                        // 前 2 个字节是协议标记，真正的路径从其后的偏移开始平铺。
                        int position = 2;
                        bool truncated = false;
                        while (position + 2 <= buffer.Length)
                        {
                            int end = position;
                            while (end + 1 < buffer.Length && (buffer[end] | (buffer[end + 1] << 8)) != 0)
                            {
                                end += 2;
                            }

                            // 走到缓冲区末尾还没遇到 NUL：无法确认最后一条路径完整，
                            // 剩下的这半条路径不可信。已经解出来的路径照常返回，但一条都没解出来时
                            // 返回 null，调用方不会因这个参数置 fromShell；
                            // 这里不决定后续显示窗口还是报告错误。
                            if (end + 1 >= buffer.Length)
                            {
                                truncated = true;
                                break;
                            }

                            int charCount = (end - position) / 2;
                            if (charCount > 0)
                            {
                                paths.Add(Encoding.Unicode.GetString(buffer, position, charCount * 2));
                            }

                            position = end + 2;
                        }

                        if (truncated && paths.Count == 0) return null;
                    }
                }
            }
            catch (Exception)
            {
                // 映射打不开或被对方提前释放，都按「不是有效的映射参数」处理，绝不把异常抛给命令行入口。
                return null;
            }

            try
            {
                IntPtr handle = OpenEvent(EventModifyState, false, eventName);
                if (handle != IntPtr.Zero)
                {
                    SetEvent(handle);
                    CloseHandle(handle);
                }
            }
            catch (Exception)
            {
                // 通知事件置位失败不影响已经读到的路径，扩展那边最多等到它自己的兜底超时。
            }

            return paths;
        }
        #endregion

        #region 事件句柄互操作
        /// <summary>OpenEvent 所需的修改状态访问权。</summary>
        private const uint EventModifyState = 0x0002;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenEvent(uint desiredAccess, bool inheritHandle, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetEvent(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
        #endregion
    }
}
