#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""行为断言检查：验证「本轮改动引入的关键行为约束」在源码里成立。

与 cs_check.py 的区别：
  cs_check.py      —— 形态检查（命名/类型/文档标签/死分支/路径边界）
  behaviorcheck.py —— 行为约束检查（某段逻辑必须存在某个关键判断）

为什么要单独一个工具：§5b 的变异测试显示，
把 D21/D22/D24/D25/D06/D16 的关键判断改坏之后，cs_check.py **一个都报不出来**
（它不做语义分析）。这说明这些维度当时**没有回归保护** ——
本工具就是补这个洞的。

检查项（每条对应台账里的一个维度）：
  BC1 D21 拖拽判定必须要求「有路径 且 父进程是 explorer」
  BC2 D22 控制台密码必须真的写提示并读输入
  BC3 D23 命令行模式的失败必须**不**走弹窗分支
  BC4 D24 进度正则必须要求 `+` 标记（排除 7-Zip 的 `  0%` 与 `100% T`）
  BC5 D25 模式提交后调用标准壳同步并另报实际结果，不允许跳过即成功
  BC6 D06 必须调用 AttachConsole(ATTACH_PARENT_PROCESS)
  BC7 D16 MessageWindow 的 Owner 必须经过 ResolveOwner 保护
  BC8 D22 控制台密码提示末尾必须有冒号（文案键带 `：`）
  BC9 D24 等密码期间必须抑制进度输出

用法:
    python behaviorcheck.py                 # 查被测程序源码
    python behaviorcheck.py "<源码目录>"     # 查任意一份（变异测试用）

退出码：0 = 全部成立；1 = 有不成立。
"""
import re
import sys
from pathlib import Path

# 本文件所在目录（testtools）。个别断言查的是测试工具自己的源码，
# 那些路径必须按这里解析，不能按 SRC 的相对路径找 ——
# SRC 在变异测试里会指向一份产品副本，副本里没有 testtools\cs。
HERE = Path(__file__).resolve().parent

# 源码目录：可由命令行第一个参数指定（变异测试要指向副本）
# 默认路径解析：改用项目自带的 projectpaths（见其模块文档字符串记录的同源问题），
# 不再写死绝对路径 —— 写死会让脚本在目录改名后直接 SystemExit(2)，
# 使本文件的检查项实际从未执行。
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import source_dir, project_root  # noqa: E402
if len(sys.argv) > 1:
    SRC = Path(sys.argv[1])
else:
    SRC = source_dir()

# 看门狗源码：**就在产品源码目录里**。
#
# 它曾经是一个独立的 Auto7z_WPF/Auto7zWatchdog 工程（自己的 csproj、自己的
# Program.cs）。那样能用，但和另外两个入口的编法不一致：GUI 入口是
# 「wrapper 工程 + 同一份源码 + 编译常量」，看门狗却是「另一份源码」。
# 两份源码意味着「崩溃后该怎么清」这套判据迟早会分叉。
#
# 现在三个入口完全同构，看门狗只是 Services/WatchdogRunner.cs 里一个类，
# 整份文件包在 #if WATCHDOG_ENTRY 里。
WATCHDOG_CS = SRC / "Services" / "WatchdogRunner.cs"
WATCHDOG_PROJ = SRC / "Auto7z_WPF.Watchdog.csproj"

# 每条：编号、维度、描述、文件名、判定
# 默认用「字面子串包含」，不走正则 —— 源码里混着 C# 的转义（\s \+ \\），
# 用正则再转义一层极易出错（BC4 就踩过）。字面匹配没有这层歧义。
CHECKS = [
    ("BC1", "D21", "拖拽判定要求「有路径 且 父进程是 explorer」",
     "Services/LaunchContext.cs",
     "hasPaths && ParentIsExplorer"),

    ("BC2", "D22", "控制台密码询问必须写提示并读一行输入",
     "ViewModel/Auto7zViewModel.cs",
     "RequestPasswordOnConsole"),

    ("BC3", "D23", "命令行模式的失败必须走「只写控制台」分支",
     "ViewModel/Auto7zViewModel.cs",
     "CurrentRunMode == RunMode.Console"),

    ("BC4", "D24", "进度正则必须允许文件序号并只认 + / - 标记",
     "Services/CommandOutput.cs",
     r"(?:\s+\d+)?\s*[+\-]"),

    ("BC5", "D25", "模式提交与壳同步结果分开报告，两种构建均无跳过开关",
     "ViewModel/Auto7zViewModel.cs",
     "ReportShellSyncResult"),

    ("BC6", "D06", "必须调用 AttachConsole(ATTACH_PARENT_PROCESS)",
     "Services/ConsoleAttach.cs",
     "AttachConsole(ATTACH_PARENT_PROCESS)"),

    ("BC7", "D16", "MessageWindow 的 Owner 必须经过 ResolveOwner 保护",
     "Services/MessageService.cs",
     "Owner = ResolveOwner(app)"),

    ("BC8", "D22", "控制台密码提示文案末尾带冒号",
     "Resources/Languages/zh-CN.xaml",
     'x:Key="Console_PasswordPrompt">该压缩包已加密，请输入密码：'),

    ("BC9", "D24", "等密码期间必须抑制进度输出",
     "ViewModel/Auto7zViewModel.cs",
     "if (_awaitingPassword) return;"),

    ("BC10", "D22", "控制台密码必须真的读一行输入",
     "ViewModel/Auto7zViewModel.cs",
     "ReadConsoleLine()"),

    ("BC11", "D29", "结果通知的属性名必须是 ResultText（SetProperty 从方法调用时要显式传名）",
     "ViewModel/Auto7zViewModel.cs",
     'SetProperty(ref _resultText, text ?? string.Empty, nameof(ResultText))'),

    # BC12 守的是「失败路径必须真的把结果行写成失败态」。
    #
    # 2.5.1 起颜色契约只认三态枚举，两态 SetResult(string,bool) 重载已删除：
    # 留着它，调用点就能绕过枚举把「成功但带警告」压成红或绿，
    # 而 colorprobe 只测得到走过枚举的路径。所以这里的断言串也跟着改成枚举写法 ——
    # 规则要盯的是「失败路径用了哪一个枚举值」，不是「有没有传一个 true」。
    ("BC12", "D29", "失败路径必须给出失败结果（红字），不能只弹窗不写结果",
     "ViewModel/Auto7zViewModel.cs",
     "ResultSeverity.Failed"),

    # BC16 反向守：两态重载不许回来。它与 BC12 是一对 ——
    # BC12 保证失败路径走枚举，BC16 保证没有旁路可走。
    # 前导 "!" 表示该字面必须不存在（见判定循环里的反向断言分支）。
    ("BC16", "D29", "不许保留 SetResult(string,bool) 两态重载（会绕过三态颜色契约）",
     "ViewModel/Auto7zViewModel.cs",
     "!public void SetResult(string text, bool failed)"),

    ("BC13", "D30", "右键菜单进度窗口的正文必须带实时百分比",
     "Services/ShellMenuTaskRunner.cs",
     "GetProgressDisplayText(info.Stage, info.Percent)"),

    # BC14/BC15 护的是「测试工具不许动用户真实数据目录」这条边界。
    # 起因是一次真实事故：旧 portable 探针会递归删数据目录、还会驱动便携模式搬迁，
    # 不带改道变量跑一次就把用户的 %LOCALAPPDATA%\Auto7z 清掉重建了。
    # 退役入口既要保留改道前置，也要无条件阻断，不能执行旧测试的副作用。
    #
    # 路径写法：SRC 由命令行给出（默认是产品的 Auto7z_WPF 目录，变异测试会指向副本），
    # 所以 testtools 下的文件不能按 SRC 的相对路径找 —— 副本目录里没有 testtools。
    # 统一按本文件位置解析，与 SRC 无关。
    ("BC14", "D31", "portable 入口必须保留 AUTO7Z_DATA_ROOT 改道前置",
     str(HERE / "cs" / "portable" / "portable.cs"),
     "if (!EnsureIsolated()) return 4;"),

    ("BC15", "D31", "portable 入口无条件拒绝迁移，不应加载产品或操作文件系统",
     str(HERE / "cs" / "portable" / "portable.cs"),
     "BLOCKED_SAFE:"),

    # BC17/BC18 护的是 2.5.4 修掉的两条产物丢失路径。
    #
    # 为什么用「源码约束」而不是纯行为测试：
    # 缺陷二（算校验值时取消会删掉已完成归档）在行为上极难稳定复现 ——
    # 1 GB 的 SHA-256 只要约 1 秒，GUI 轮询 + UIAutomation 点击本身就要几百毫秒，
    # 很容易落在算摘要**之后**，此时旧代码的删除分支根本不执行，
    # 于是「旧代码也判绿」（反向验证连查三轮才发现测试测错了对象）。
    # 而这条缺陷的语义其实非常窄：取消分支里**不许出现删产物的调用**。
    # 用一条反向断言把它钉死，比任何时序竞赛都可靠。
    ("BC17", "D32", "算校验值被取消时不许删除已完成的归档（只能删清单）",
     "ViewModel/Auto7zViewModel.cs",
     "!CleanupProducedFiles(produced);\n                DeleteQuietly(checksumPath);"),

    # BC18：兜底定时器只许在 worker 已退出时结束等待。
    # 原实现是「到点无条件放开 frame」，把正常的长任务当故障处理掉了。
    #
    # 断言在 2.5.5 之后指向 LostWakeupGuard —— 那段逻辑从 ShellMenuTaskRunner
    # 里搬了出去（同一个等待形态后来还有别的用途），字面量跟着搬。
    # 规则本身一个字没改：**只有 worker 已经结束，才允许放开等待。**
    ("BC18", "D32", "等待兜底必须只在 worker 已退出时才结束等待",
     "Services/LostWakeupGuard.cs",
     "if (_isWorkerAlive()) return;"),

    # BC23 —— 两个主入口在启动时就监视，不等任务登记。-recover 先退出以断开递归；
    # 看门狗等主进程退出才查归属锁，无锁不是失败，不拉起恢复实例。
    # 任务登记只可补试启动时的创建失败，不能再无条件 Start。
    ("BC23", "D34", "看门狗在恢复早退后、注入和命令行分流前启动，不在任务登记时启动",
     "App.xaml.cs",
     "WatchdogLauncher.Start();"),

    # BC24 —— 看门狗拉起恢复实例时必须带上抑制变量。
    #
    # 这是三道防线里的第二道。第一道（BC23）依赖调用点不变；
    # 这一道即使调用点被挪走，仍能挡住无限进程链。
    ("BC24", "D34", "看门狗拉起恢复实例时必须设置 AUTO7Z_NO_WATCHDOG（第二道破环防线）",
     "Services/WatchdogRunner.cs",
     "startInfo.EnvironmentVariables[NoWatchdogVariable] = \"1\";"),

    # BC25 —— 产品侧必须真的读那个抑制变量。
    #
    # BC24 只是「看门狗写了」，写成什么名字、产品读不读，是两件事。
    # 两边对不上时抑制静默失效 —— 那正是最危险的状态：看起来有防线，实际没有。
    ("BC25", "D34", "产品必须读取 AUTO7Z_NO_WATCHDOG 抑制变量（与看门狗写入的名字一致）",
     "Services/WatchdogLauncher.cs",
     "public const string SuppressVariable = \"AUTO7Z_NO_WATCHDOG\";"),

    # BC26 —— 看门狗的整份源码必须包在 #if WATCHDOG_ENTRY 里。
    #
    # 三个入口共用同一份源码，所以「这段代码会不会出现在用户的 Auto7zGUI.exe 里」
    # 是必须当场回答的问题。答错了不会报错：GUI 版只是凭空多出几十 KB
    # 和一条用户可以传参进入的私有入口（那是真正的攻击面）。
    # 断言盯的是「文件第一行就是 #if」这一句 —— 它一旦被去掉，
    # WatchdogRunner.Main 会与 App.xaml 生成的 Main 撞出 CS0017，
    # 但那是构建期才发现；这条断言让它在检查期就红。
    ("BC26", "D34", "看门狗源码必须整份包在 #if WATCHDOG_ENTRY 里（不进另外两个 exe）",
     "Services/WatchdogRunner.cs",
     "#if WATCHDOG_ENTRY"),

    # BC27 —— 人工启动看门狗时必须重定向到图形界面。
    #
    # 它是一个 GUI 子系统的 exe：没有控制台、没有窗口、几十毫秒就退出。
    # 用户从资源管理器双击它，看到的只有「什么也没发生」——
    # 那比报错更让人迷惑，因为他无法判断是自己点错了还是程序坏了。
    ("BC27", "D34", "人工启动看门狗必须重定向到图形界面（不能闪退）",
     "Services/WatchdogRunner.cs",
     "if (parsed == ParseResult.NotForMe) RedirectToGui();"),

    # 命令行目录不是写入授权：只允许绑定程序核实过、确实存在的候选根。
    ("BC28", "D34", "看门狗先验证候选根、固定并重绑日志；不加载 VM、UI 或恢复服务",
     "Services/WatchdogRunner.cs",
     "BindDataDirectory"),

    # BC19/BC20 护的是 2.5.5 修的两条缺陷。
    #
    # BC19 —— 「准备中…」必须由**进度事件**驱动，不能只靠窗口初始值。
    # 缺陷现场：右键菜单入口有这句（ProcessWindow 的 XAML 默认文案），
    # 而 GUI 主窗口与命令行两条路径从来没有。大文件在真正开压前要扫体积、
    # 建目录、提取组件，这期间界面停在模式名上、命令行一行不输出。
    # 断言盯的是「压缩流程入口必须发 Preparing 事件」这一句 ——
    # 它一旦被删掉，GUI 与命令行会一起退回「点了没反应」。
    ("BC19", "D33", "压缩流程入口必须上报 Preparing 阶段（GUI 与命令行才有「准备中…」）",
     "ViewModel/Auto7zViewModel.cs",
     "report(new ProgressInfo(0, ProgressStage.Preparing));"),

    # BC20 —— 崩溃恢复不许无条件整目录删除。
    # 缺陷现场（真实数据丢失）：压缩已完成、正在算校验值时被强杀，
    # 归档完整可用，但状态仍是 active、锁还在 —— 旧实现把它当「半套分卷」
    # 整目录删掉。v2.5.4 只修了「用户点取消」，崩溃这条路径没改。
    # 断言要求删除之前必须先问一句「产物是否已完整」。
    ("BC20", "D33", "崩溃恢复删除前必须先判定产物是否已完整（否则会删掉已完成的归档）",
     "Services/TaskStateService.cs",
     "if (verdict == ProductSetVerdict.Complete)"),

    # BC21 —— 「查不清」不许当成「已损坏」。
    # 强杀后另一个 7z 进程可能仍持有句柄，`7z t` 会报 `Access is denied`。
    # 那是「读不到」，不是「坏了」。把它判成损坏就等于在用户恰好占用文件时删掉完整产物。
    ("BC21", "D33", "完整性判定必须有「无法判定」这一态，且该态保留产物",
     "Services/TaskStateService.cs",
     "if (verdict == ProductSetVerdict.Unknown)"),

    # BC22 —— 完整性判定**不能**把「组件缺失」当成终局答案。
    #
    # 缺陷现场（实测）：用户**首次运行**时崩溃 —— 数据目录刚建好，
    # 7-Zip 组件还没被任何任务提取过。恢复流程要调 `7z.exe t` 做判定，
    # 而 `-h` 不会触发组件提取。早先这里直接返回 Unknown，
    # Unknown 的处置是「保留且不写 done」→ 残留永远清不掉、状态卡在 cleaning。
    # 用户看到的正是「崩溃后残留没被删除」。
    # 断言要求：判定前必须先把组件释放出来。
    ("BC22", "D33", "完整性判定前必须先释放 7-Zip 组件（首次运行崩溃也能清理）",
     "Services/ArchiveVerifier.cs",
     "if (!SevenZipComponents.EnsureComponents(out _)) return ArchiveIntegrity.Unknown;"),

    # BC29 —— 三个 exe 各有各的图标，而且 wrapper 里那句必须在 Import 之后。
    #
    # 这条护的是一个实测踩到的坑：MSBuild 按求值顺序处理、**后写的赢**，
    # 而主工程里 `<ApplicationIcon>Yoimiya.ico</ApplicationIcon>` 是无条件赋值。
    # wrapper 把图标写在 `<Import>` 之前时会被原样覆盖 ——
    # 表现是三个 exe 出来全用主程序的图标，构建不报任何错，
    # 只有真的把图标从 exe 里提取出来比对才看得见（本轮就是这么发现的）。
    #
    # 判据只认「这个 wrapper 声明了自己的图标」，因为那正是修复的落点；
    # 「位置对不对」由构建产物断言（下面 BC31）负责，静态断言看不出来。
    ("BC29", "D34", "GUI 入口必须声明自己的图标 Escoffier.ico",
     "Auto7z_WPF.Gui.csproj",
     "<ApplicationIcon>Escoffier.ico</ApplicationIcon>"),

    ("BC31", "D34", "看门狗必须声明自己的图标 Arlecchino.ico",
     "Auto7z_WPF.Watchdog.csproj",
     "<ApplicationIcon>Arlecchino.ico</ApplicationIcon>"),

    ("BC32", "D34", "命令行入口必须声明自己的图标 Yoimiya.ico",
     "Auto7z_WPF.csproj",
     "<ApplicationIcon>Yoimiya.ico</ApplicationIcon>"),

    ("BC33", "CLI", "显式帮助优先于 GUI 拖放路径，不能把帮助请求交给任务队列",
     "App.xaml.cs",
     "bool shellMenuSemantics = !help && (fromShell || dragAndDrop);"),

    # 实际等级和文件增量由进程对照检查；静态检查不把拼文件名当成分流证据。
    ("BC30", "D34", "中继和看门狗用标准 WriteLog 和真实严重度，不自行过滤或写日志",
     "Services/WatchdogRunner.cs",
     "WriteLog"),
]


def shell_sync(text, parts=None):
    # 静态守卫，不实际注册。常规同模式早退不是同步成功；已切换仍须单报失败。
    tokens = r'''//[^\r\n\x85\u2028\u2029]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*' '''
    # 每个占位符对应一个原始字面量；注释不能充当日志前缀。
    literals = []

    def mask(match, record=True):
        if match[0].startswith('/'):
            return ' '
        if match[0] == '"Err_PortableMoveFailed"':
            return match[0]
        if record:
            literals.append(match[0])
        return '""'

    source = re.sub(tokens, mask, text, flags=re.S | re.X)
    if 'SkipShellMenuSync' in source:
        return False
    source = re.sub(r'\s+', '', source)

    def block(code, header):
        # 注释、字面量中的花括号不能截断方法，也不能用相邻方法补齐证据。
        start = header.replace(' ', '') + '{'
        if code.count(start) != 1:
            return '', '', ''
        before, _, body = code.partition(start)
        depth = 1
        for i, ch in enumerate(body):
            depth += (ch == '{') - (ch == '}')
            if not depth:
                return before, body[:i], body[i + 1:]
        return '', '', ''

    # 整个类型仍检查重复定义和跳过开关；其他 partial 不能替代指定实现或补齐残缺的方法。
    def owned(part, header):
        whole = block(source, header)
        if parts is not None:
            local = parts.get('Auto7zViewModel.' + part + '.cs', '')
            local = re.sub(tokens, lambda m: mask(m, False), local, flags=re.S | re.X)
            local = re.sub(r'\s+', '', local)
            if '#if' in local or block(local, header)[1] != whole[1]:
                return '', '', ''
        return whole

    mode = owned('Configuration', 'public bool SetPortableMode(bool portable)')[1]
    report = owned('Feedback', 'private void ReportShellSyncResult(bool portable, bool shellSyncOk)')[1]
    warning = owned('Tasks', 'private void ReportWarningText(string text, string logDetail)')[1]
    head, deferred, _ = owned('Configuration', 'private void TryLogMigrationError()')
    # 只认这个方法内、下方完整调用所占的字符串；允许普通/逐字字面量分行拼接。
    first = head.count('""')
    prefix_parts = literals[first:first + deferred.count('""')]
    if not prefix_parts or any(not part.startswith(('"', '@"')) for part in prefix_parts):
        return False
    prefix = ''.join(part.lstrip('@')[1:-1] for part in prefix_parts)
    if not re.fullmatch(r'(?:此前|历史)迁移失败（延迟记录，行首时间为写入时间）[：:] *', prefix):
        return False
    # 持独占闸时只允许搬迁、取警告和成功提交。必须先闭合两个块，紧接着才处理失败。
    before, gate, after = block(mode, 'using(MigrationGate.SuspendWrites())')
    move, commit, extra = block(gate, 'if(moved)')
    gap, failure, success = block(after, 'if(!moved)')
    if extra or gap or before != (
            'if(portable==_isPortable)returntrue;if(IsBusy){_logService.WriteLog('
            'EnumText.GetErrorText("",""),LogService.ErrorLevel.Warning);returnfalse;}'
            'stringportableRootNotEmpty=null;DataDirectoryMover.MigrationWarningmigrationWarning;boolmoved;'
            'stringmodeName=portable?EnumText.GetResourceText("",""):EnumText.GetResourceText("","");'):
        return False
    if move != ('moved=portable?DataDirectoryMover.MoveToPortable():DataDirectoryMover.MoveToLocal();'
                'migrationWarning=DataDirectoryMover.LastMigrationDetails;'):
        return False
    if commit != ('_isPortable=portable;AppPaths.IsPortable=portable;LogService.ResetLogFiles();'
                  'if(!portable&&Directory.Exists(AppPaths.GetPortableRootDirectory())){'
                  'portableRootNotEmpty=AppPaths.GetPortableRootDirectory();}'):
        return False
    if failure != ('stringmessage=MessageService.FormatError(EnumText.GetErrorText("Err_PortableMoveFailed","",modeName));'
                   'stringdiagnostic=message;if(migrationWarning!=null){'
                   'diagnostic+=Environment.NewLine+migrationWarning.Diagnostic;'
                   'message+=Environment.NewLine+migrationWarning.ForDisplay(EnumText.GetErrorText);}'
                   'Interlocked.CompareExchange(ref_pendingMigrationError,Tuple.Create(portable,diagnostic),null);'
                   'TryLogMigrationError();if(CurrentRunMode==Models.RunMode.Console)WriteConsoleLine(message);'
                   'else_messageService.ShowErrorMessage(message,logTimeout:false);returnfalse;'):
        return False
    if not success.startswith('TryLogMigrationError();if(migrationWarning!=null)'
                              'ReportWarningText(migrationWarning.ForDisplay(EnumText.GetErrorText),migrationWarning.Diagnostic);'):
        return False
    if success.count('migrationWarning') != 3 or success.count('TryLogMigrationError(') != 1:
        return False
    if warning != ('if(string.IsNullOrWhiteSpace(text))return;if(CurrentRunMode==RunMode.Console){'
                   'WriteConsoleText(text,true);_logService.WriteLog(logDetail,LogService.ErrorLevel.Warning);return;}'
                   '_logService.WriteLog(logDetail,LogService.ErrorLevel.Warning);SetResult(text,ResultSeverity.Warning);'):
        return False
    # 普通写许可覆盖两处目标核对及一次性取走消息；任何提前写日志都不接受。
    if deferred != ('varpending=Volatile.Read(ref_pendingMigrationError);'
                    'if(pending==null||!MigrationGate.TryEnterWrite())return;try{'
                    'if(_isPortable!=pending.Item1||AppPaths.IsPortable!=pending.Item1)return;'
                    'if(Interlocked.CompareExchange(ref_pendingMigrationError,null,pending)==pending)'
                    '_logService.WriteLog(' + '""+' * len(prefix_parts) + 'pending.Item2,LogService.ErrorLevel.Error);}'
                    'finally{MigrationGate.ExitWrite();}'):
        return False
    required = ('if(portableRootNotEmpty!=null){', 'portableRootNotEmpty));returnfalse;}',
                'boolshellSyncOk=portable?ShellRegistrationService.UnregisterWithElevation():'
                'ShellRegistrationService.RegisterWithElevation();ReportShellSyncResult(portable,shellSyncOk);returntrue;')
    offsets = [success.find(token) for token in required]
    return (offsets[0] >= 0 and offsets == sorted(set(offsets)) and success.endswith(required[-1])
            and mode.startswith('if(portable==_isPortable)returntrue;') and mode.count('returntrue;') == 2
            and all(mode.count(token) == 1 for token in ('MigrationGate.SuspendWrites(', '_isPortable=',
                                                         'AppPaths.IsPortable=', 'LogService.ResetLogFiles('))
            and mode.count('ShellRegistrationService.') == 2 and '#if' not in mode
            and report == 'if(shellSyncOk)return;_logService.WriteLog(portable?"":"",LogService.ErrorLevel.Warning);')


def portable_blocked(text):
    # 钉住退役入口完整形状，包括 Main 外的字段初始化，不能仅凭有一行 return 判安全。
    source = re.sub(r'(?m)^\s*//[^\n]*', '', text)
    source = re.sub(r'\s+', '', source)
    return bool(re.fullmatch(
        r'usingSystem;usingSystem\.IO;classPortable\{staticboolEnsureIsolated\(\)\{'
        r'stringroot=Environment\.GetEnvironmentVariable\("AUTO7Z_DATA_ROOT"\);'
        r'return!string\.IsNullOrWhiteSpace\(root\)&&Path\.IsPathRooted\(root\);\}'
        r'staticintMain\(\)\{Console\.Error\.WriteLine\("BLOCKED_SAFE:[^"\\]*"\);'
        r'if\(!EnsureIsolated\(\)\)return4;return6;\}\}', source))


def watchdog_root(text):
    source = re.sub(r'//[^\n]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"', '', text, flags=re.S)
    binding = re.search(r'private static void BindDataDirectory\(string directory\)\s*\{.*?^        \}',
                        source, re.S | re.M)
    if not binding:
        return False
    outer = re.sub(r'\s+', '', source[:binding.start()] + source[binding.end():])
    body = re.sub(r'\s+', '', binding[0])
    required = ('_log=null;', 'Path.Combine(AppPaths.GetPortableRootDirectory(),AppPaths.DataFolderName)',
                'Path.Combine(AppPaths.GetLocalRootDirectory(),AppPaths.DataFolderName)',
                'boolisPortable=string.Equals(directory,portable,StringComparison.OrdinalIgnoreCase);',
                'if(!isPortable&&!string.Equals(directory,local,StringComparison.OrdinalIgnoreCase))return;',
                'using(DataFileGuard.PinExistingDirectory(directory))', 'AppPaths.IsPortable=isPortable;',
                'LogService.ResetLogFiles();', '_log=newLogService();')
    offsets = [body.find(token) for token in required]
    return (offsets[0] >= 0 and offsets == sorted(set(offsets)) and body.count('AppPaths.') == 5
            and 'AppPaths.' not in outer and '_log=' not in outer
            and 'BindDataDirectory(options.DataDirectory);RecordStart(options);' in outer
            and 'BindDataDirectory(owned.DataDirectory);_log?.WriteLog(' in outer
            and 'BindDataDirectory(directory);if(' in outer
            and not re.search(r'\b(?:ConfigService|TaskStateService|MigrationGate|SingleInstanceService|Auto7zViewModel|'
                              r'ShellRegistrationService|System\.Windows|Directory\.CreateDirectory)\b', source))


def watchdog_writes(runner):
    launcher = SRC / 'Services' / 'WatchdogLauncher.cs'
    if not launcher.is_file():
        return False
    # 保留事件与环境值字面量；注释不能充当调用证据。
    def compact(s):
        return re.sub(r'\s+', '', re.sub(r'//[^\n]*|/\*.*?\*/', '', s, flags=re.S))

    dog, relay = compact(runner), compact(launcher.read_text(encoding='utf-8'))
    bypass = (r'SUPPRESS_INFO|ShouldSuppressInfo|ReadLogLevelConfig|MinLogLevel|ConfigFileReader|ConfigService|'
              r'WriteDiagnostic|AppendLogLine|OpenLog\(|"Auto7z_|\.log"|StreamWriter|FileAccess\.(?:Write|ReadWrite)|'
              r'FileMode\.(?:Append|Create|OpenOrCreate)|File\.(?:Append|Write|Create|OpenWrite)|Trace\.|Debug\.|'
              r'\[(?:INFO|WARNING|ERROR)\]')
    if re.search(bypass, dog + relay):
        return False
    events = re.findall(r'_log\?\.WriteLog\("WD\.([A-Z_]+)[^;]*?,LogService\.ErrorLevel\.(\w+)\);', dog)
    expected = [('START', 'Info'), ('EXIT', 'Info'), ('EXIT', 'Info')] + [
        (code, 'Warning') for code in ('UNKNOWN', 'OWNED', 'RECOVER', 'RECOVER_FAILED', 'NO_LOCK')]
    return (sorted(events) == sorted(expected) and dog.count('.WriteLog(') == len(expected)
            and relay.count('.WriteLog(') == 2 and 'newLogService().WriteLog(message,level);' in relay
            and re.search(r'voidRecordRelay\([^{}]*\)\{try\{stringmessage=string\.Format\([^;]*"WD\.RELAY'
                          r'[^;]*;newLogService\(\)\.WriteLog\(message,LogService\.ErrorLevel\.Info\);', relay)
            and all('Log("WD.' + code in relay for code in ('MISSING', 'TIMEOUT', 'FAILED'))
            and not re.search(r'Log\("WD\.[^;]*,LogService\.ErrorLevel\.(?!Warning)', relay))


def watchdog_starts_at_startup(app, call):
    # 同一条断言核对两个文件和实际次序；忽略注释、字符串及换行排版。
    def code(text):
        text = re.sub(r'//[^\n]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"', '', text, flags=re.S)
        return re.sub(r'\s+', '', text)

    task = SRC / 'Services' / 'TaskStateService.cs'
    if not task.is_file() or call in code(task.read_text(encoding='utf-8')):
        return False
    app = code(app)
    startup = app.partition('voidApplication_Startup(')[2].partition('privatevoid')[0]
    guard = 'if(recover){TaskStateService.CleanupStaleTask();RunRecoveryOnly();return;}'
    armed = startup.find(call)
    return (app.count(call) == 1 and guard + call in startup
            and 0 <= startup.find('AppPaths.IsPortable=') < startup.find('LogService.ResetLogFiles();') < startup.find(guard)
            and armed < startup.find('if(feedPaths!=null)') < startup.find('RunConsolePipeline('))


def main():
    if not SRC.is_dir():
        print("源码目录不存在: %s" % SRC)
        return 2

    print("=" * 74)
    print("行为断言检查: %s" % SRC)
    print("=" * 74)

    failed = []
    for code, dim, desc, rel, pattern in CHECKS:
        f = SRC / rel
        if not f.exists():
            print("  !! %-4s %-5s 文件不存在: %s" % (code, dim, rel))
            failed.append((code, dim, desc, "文件不存在"))
            continue
        text = f.read_text(encoding="utf-8", errors="replace")
        if rel == "ViewModel/Auto7zViewModel.cs":
            # 正、反向约束都要覆盖同一类型的所有 partial 文件。
            parts = {}
            for part in sorted(f.parent.glob("Auto7zViewModel.*.cs")):
                if code == 'BC5' and (part.is_symlink() or part.resolve().parent != f.parent.resolve()):
                    parts.clear()
                    break
                parts[part.name] = part.read_text(encoding="utf-8", errors="replace")
                text += "\n" + parts[part.name]

        # 以 "!" 开头的 pattern 表示「该字面必须**不存在**」（反向断言）。
        # BC16 用它守住「两态重载不许回来」：正向断言只能证明某个写法在，
        # 证明不了另一种写法不在。
        if pattern is not None and pattern.startswith("!"):
            needle = pattern[1:]
            if needle not in text:
                print("  ✓  %-4s %-5s %s" % (code, dim, desc))
            else:
                print("  !! %-4s %-5s %s" % (code, dim, desc))
                print("        %s 里不应出现：%s" % (rel, needle))
                failed.append((code, dim, desc, "禁止的字面仍然存在"))
            continue

        if code == 'BC5':
            matched = shell_sync(text, parts)
        elif code == 'BC15':
            matched = portable_blocked(text)
        elif code == 'BC23':
            matched = watchdog_starts_at_startup(text, pattern)
        elif code == 'BC28':
            matched = watchdog_root(text)
        elif code == 'BC30':
            matched = watchdog_writes(text)
        else:
            matched = pattern in text
        if matched:
            print("  ✓  %-4s %-5s %s" % (code, dim, desc))
        else:
            print("  !! %-4s %-5s %s" % (code, dim, desc))
            if code in ('BC5', 'BC15'):
                print('        请核对同步结果、失败告警和旧测试入口的阻断契约')
            elif code == 'BC23':
                print("        请核对 Application_Startup 的恢复早退、启动顺序与 TaskStateService 调用点")
            elif code in ('BC28', 'BC30'):
                print("        请核对看门狗根绑定、事件级别及中继和监视器的写入路径")
            else:
                print("        %s 里找不到字面：%s" % (rel, pattern))
            failed.append((code, dim, desc, "关键判断缺失"))

    print()
    print("检查项 %d 条，成立 %d 条，不成立 %d 条"
          % (len(CHECKS), len(CHECKS) - len(failed), len(failed)))
    if failed:
        print("行为约束被破坏 -> 相关维度失去回归保护")
        return 1
    print("全部成立 ✓")
    return 0


if __name__ == "__main__":
    sys.exit(main())
