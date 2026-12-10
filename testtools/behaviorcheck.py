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
  BC5 D25 右键菜单注册同步必须能被 SkipShellMenuSync 关掉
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

# 每条：编号、维度、描述、文件名、判定
# 判定用「字面子串包含」，不走正则 —— 源码里混着 C# 的转义（\s \+ \\），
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
     "Services/SevenZipService.cs",
     r"(?:\s+\d+)?\s*[+\-]"),

    ("BC5", "D25", "右键菜单注册同步必须能被 SkipShellMenuSync 关掉（仅 Debug）",
     "ViewModel/Auto7zViewModel.cs",
     "if (SkipShellMenuSync) return true;"),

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
    # 起因是一次真实事故：portable 探针会递归删数据目录、还会驱动便携模式搬迁，
    # 不带改道变量跑一次就把用户的 %LOCALAPPDATA%\Auto7z 清掉重建了。
    # 这两条断言保证「没改道就拒绝运行」那道闸门不会被后来的人顺手删掉。
    #
    # 路径写法：SRC 由命令行给出（默认是产品的 Auto7z_WPF 目录，变异测试会指向副本），
    # 所以 testtools 下的文件不能按 SRC 的相对路径找 —— 副本目录里没有 testtools。
    # 统一按本文件位置解析，与 SRC 无关。
    ("BC14", "D31", "portable 探针必须要求 AUTO7Z_DATA_ROOT 改道才肯运行",
     str(HERE / "cs" / "portable" / "portable.cs"),
     "if (!EnsureIsolated()) return 4;"),

    ("BC15", "D31", "portable 探针切换后必须核对数据目录没有落到真实位置",
     str(HERE / "cs" / "portable" / "portable.cs"),
     "CheckNotRealData(dataDir, realData,"),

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
    ("BC18", "D32", "外壳菜单兜底定时器必须只在 worker 已退出时才结束等待",
     "Services/ShellMenuTaskRunner.cs",
     "if (worker.IsAlive) return;"),
]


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

        if pattern in text:
            print("  ✓  %-4s %-5s %s" % (code, dim, desc))
        else:
            print("  !! %-4s %-5s %s" % (code, dim, desc))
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
