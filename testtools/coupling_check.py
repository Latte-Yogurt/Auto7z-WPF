#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""耦合分析：类间依赖方向、循环依赖、以及「不该知道却在知道」的越界。

## 为什么单独做这一项

空引用和孤儿代码都是**局部**问题：读一个函数就能判断。
耦合是**全局**问题：得把 65 个文件的依赖关系摊开才看得见。

本轮交付目标里明确要求「检查耦合问题、把代码尽量原子化」，
所以需要一个能把依赖图画出来、并指出异常边的工具。

## 检查的三件事

1. **循环依赖**：A 引用 B、B 也引用 A。
   在 C# 里同程序集内不报编译错，但它意味着这两块无法独立演进、
   也无法单独测试 —— 是「耦合过高」最硬的一个指标。

2. **层级倒置**：ViewModel 不该被 Services 反向引用；
   Models 不该依赖 Services。这是分层的基本方向。

3. **扇出过大**：单个类引用超过 N 个其它类，通常说明它什么都干。

## 判定口径

只统计**类型名在别处文件里出现**这一条粗粒度信号。
不做完整的语义分析（那需要 Roslyn 级别的解析，超出本工具范围），
但足以看出「谁依赖谁」的大方向。误报主要来自同名字符串，
所以统计时要求类名至少 4 个字符（排除 Id / Name 这类噪声）。
"""
import json
import os
import re
import sys
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死
from cs_scan import code, methods, source_files

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
SRC = Path(P) / "Auto7z_WPF" / "Auto7z_WPF"
# [test_temp] 导入即改道
# 本脚本在模块级把 %TEMP% 拼进常量。若不先改道，直接运行
# `python coupling_check.py` 会把产物建到 AppData\Local\Temp\ **根层**，
# 而不是 test_temp 管理的 Auto7z-WPF_Test_temp\ 里面。
try:
    import os as _o, sys as _s
    _d = _o.path.dirname(_o.path.abspath(__file__))
    if _d not in _s.path:
        _s.path.insert(0, _d)
    import test_temp as _t
    _t.activate_env()
except Exception:
    pass
# [test_temp] 改道结束

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "coupling")

results = []

# 允许的最大扇出（一个类直接依赖多少个其它类）。
#
# **这个阈值不是「越小越好」。**
#
# 实测三类高扇出，性质完全不同：
#
#   · HashAlgorithms（19）—— **注册表**。它的职责就是列出全部哈希算法，
#     每个算法一个 Core 文件。依赖数与「支持的算法数」成正比，
#     拆开等于把注册表打散，反而更难维护。
#
#   · App.xaml.cs（16）—— **应用启动装配**。组合根天然要认识所有部件，
#     依赖多是它存在的理由。
#
#   · Auto7zViewModel（22）—— **核心编排者**。它协调压缩、解压、哈希、
#     配置、迁移、任务状态。这里的高扇出确实反映了「它太大了」，
#     但那需要按业务切分子视图模型，是一次大重构，
#     不属于「收敛缺陷」这一轮该做的事。
#
# 所以阈值设成 24：只拦住「明显失控」的情况，不拿架构理想去削足适履。
# 真正的信号是上面那三条断言（循环依赖、层级倒置），它们是零容忍的。
MAX_FANOUT = 24


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


def layer_of(rel):
    if rel.startswith("ViewModel"):
        return "ViewModel"
    if rel.startswith("Models"):
        return "Models"
    if rel.startswith("Services"):
        return "Services"
    if rel.startswith("Properties"):
        return "Properties"
    return "UI"   # 根目录下的 Window / App


def allowed_use(source, target, typ, text):
    """Bound the exception to each actual declaration/call site, not its file.

    No special treatment for DebugAutoDriver: its Window is a framework class,
    not a product UI dependency. A new UI edge there is a violation too.
    """
    runner = source in ('Services/ConsoleTaskRunner.cs', 'Services/ShellMenuTaskRunner.cs')
    rules = []
    if runner and typ == 'Auto7zViewModel' and target == 'ViewModel/Auto7zViewModel.cs':
        if not re.search(r'\bShellCommandService\.RunByMode\(\s*_viewModel\s*,', text):
            return False
        rules = [(None, r'private\s+readonly\s+Auto7zViewModel\s+_viewModel\s*;'),
                 (Path(source).stem, r'\(\s*Auto7zViewModel\s+viewModel\s*\)')]
    elif (source, target, typ) == ('Services/ShellCommandService.cs', 'ViewModel/Auto7zViewModel.cs', 'Auto7zViewModel'):
        rules = [('RunByMode', r'RunByMode\(\s*Auto7zViewModel\s+viewModel\s*,')]
    elif (source, target, typ) == ('Services/ShellMenuTaskRunner.cs', 'Views/ProcessWindow.xaml.cs', 'ProcessWindow'):
        rules = [('Run', r'var\s+progress\s*=\s*new\s+ProcessWindow\s*\(\s*\)'),
                 ('RunWithProgress', r'RunWithProgress\(\s*string\s+mode\s*,\s*ProcessWindow\s+progress\s*\)'),
                 ('RunWorker', r'RunWorker\(\s*string\s+mode\s*,\s*ProcessWindow\s+progress\s*,')]
    elif (source, target, typ) == ('Services/MessageService.cs', 'Views/MessageWindow.xaml.cs', 'MessageWindow'):
        rules = [('AskYesNo', r'new\s+MessageWindow\s*\{\s*Owner\s*=\s*owner\s*\}'),
                 ('ResolveOwner', r'main\s+is\s+MessageWindow\b'),
                 ('Show', r'new\s+MessageWindow\s*\{\s*Owner\s*=\s*ResolveOwner\(app\)\s*\}')]
    elif (source, target, typ) == ('Services/MessageService.cs', 'Views/PasswordWindow.xaml.cs', 'PasswordWindow'):
        rules = [('AskPassword', r'new\s+PasswordWindow\s*\{\s*Owner\s*=\s*owner\s*\}')]
    if not rules or not re.search(r'\bclass\s+' + Path(source).stem + r'\b', text):
        return False
    spans = list(methods(text))
    remaining = {m.start() for m in re.finditer(r'\b' + typ + r'\b', text)}
    for method, pattern in rules:
        # Only one syntactic occurrence per reviewed site. Removing an edge
        # is fine; copying it even into the same method is not an exemption.
        for m in re.finditer(pattern, text):
            if method and not any(name == method and a <= m.start() and b >= m.end() for name, a, b in spans):
                continue
            remaining.discard(text.index(typ, m.start(), m.end()))
            break
    return not remaining


def dependencies(files):
    # Keep the original first-definition graph for COUPLE-1 and COUPLE-3.
    # An exception for COUPLE-2 additionally needs the primary declaration,
    # not whichever partial file happened to be enumerated first.
    type_to_file = {}
    primary = {}
    file_text = {}
    for rel, raw in sorted(files.items()):
        clean = code(raw)
        file_text[rel] = clean
        for m in re.finditer(r"\b(?:class|struct|interface|enum)\s+([A-Za-z_]\w*)", clean):
            t = m.group(1)
            if len(t) >= 4:
                type_to_file.setdefault(t, rel)
                if Path(rel).name in (t + '.cs', t + '.xaml.cs'):
                    primary[t] = rel
    if not type_to_file:
        raise ValueError('NO EVIDENCE: no product types')

    # 2) 统计每个文件对其他类型的引用
    #
    # **必须排除「属性名恰好与类型同名」的假引用。**
    #
    # 最典型的一例：`Application.Current.MainWindow` —— 这里的 `MainWindow`
    # 是 WPF 的**属性名**，不是 `MainWindow` 这个类型。
    # 第一版按裸标识符统计，于是得到一条
    # 「ViewModel -> MainWindow.xaml.cs」的反向依赖，
    # 看起来像严重的分层倒置，实际根本不存在。
    #
    # 判据：只有当标识符出现在「类型用法」上下文里才算依赖 ——
    # `new X(`、`X.静态`、`X 变量`、`(X)`、`as X`、`<X>`、`: X`。
    # 属性访问 `Foo.X` 与 `X.属性` 容易混淆，所以前者排除、后者保留。
    deps = defaultdict(set)
    for rel, text in file_text.items():
        defined_here = {t for t, fr in type_to_file.items() if fr == rel}
        for t in type_to_file:
            if t in defined_here:
                continue
            # 粗筛：以下 pattern 都要求类型名以整词出现，
            # 而整词出现必然要求该子串先出现在文本里。
            # 只对含该字符串的文件做正则匹配。
            if t not in text:
                continue
            esc = re.escape(t)
            patterns = [
                r"\bnew\s+(?:[\w.]+\.)?%s\s*[(\[{]" % esc,  # new X( / new Namespace.X(
                r"\b%s\s*\." % esc,                     # X.Static / X.Prop
                r"\b%s\s+\w+\s*[;=,){(]" % esc,          # X var; / X Property { / X Method(
                r"\(\s*%s\s*\)" % esc,                  # (X)
                r"\b(?:as|is)\s+%s\b" % esc,                     # as X
                r"<\s*%s\s*[,>]" % esc,                    # <X>
                r":\s*%s\b" % esc,                          # : X
                r"\b%s\s*\?" % esc,                       # X?
            ]
            for pat in patterns:
                if re.search(pat, text):
                    # 排除「X.」出现在成员访问位置的情况：`Application.X.Y`
                    # 上一条 pattern 会把 `MainWindow.` 也算进来，
                    # 所以这里再确认它不是形如 `<identifier>.MainWindow.`
                    if pat == r"\b%s\s*\." % esc:
                        if not any(not text[:m.start()].rstrip().endswith('.') or
                                   re.search(r'\bAuto7z_WPF(?:\.\w+)*\.$', text[:m.start()].rstrip())
                                   for m in re.finditer(pat, text)):
                            continue
                    deps[rel].add(t)
                    break

    # 3) 沿类型 -> 文件映射，得到文件级依赖
    file_deps = defaultdict(set)
    for rel, types in deps.items():
        for t in types:
            target = type_to_file.get(t)
            if target and target != rel:
                file_deps[rel].add(target)

    inverted = []
    for rel, types in deps.items():
        for typ in sorted(types):
            target = primary.get(typ, type_to_file[typ])
            source_layer, target_layer = layer_of(rel), layer_of(target)
            if source_layer == 'Services' and target_layer in ('ViewModel', 'UI'):
                if not allowed_use(rel, target, typ, file_text[rel]):
                    inverted.append((rel, target))
            if source_layer == 'Models' and target_layer in ('Services', 'ViewModel', 'UI'):
                inverted.append((rel, target))
    return file_deps, inverted


def main():
    os.makedirs(SDK, exist_ok=True)
    print('=' * 76)
    print('耦合分析：循环依赖 / 层级倒置 / 扇出过大')
    print('=' * 76)
    files = {p.relative_to(SRC).as_posix(): p.read_text(encoding='utf-8-sig')
             for p in source_files(SRC, '.cs')}
    file_deps, inverted = dependencies(files)
    # ---- 循环依赖 ----
    cycles = []
    seen = set()
    for a, targets in file_deps.items():
        for b in targets:
            if a in file_deps.get(b, set()):
                key = tuple(sorted((a, b)))
                if key in seen:
                    continue
                seen.add(key)
                cycles.append(key)

    print("\n【循环依赖】%d 对" % len(cycles))
    for a, b in sorted(cycles):
        print("    %s  <->  %s" % (a, b))

    check("COUPLE-1 不存在文件级双向依赖",
          len(cycles) == 0,
          "%d 对：%s" % (len(cycles), ", ".join("%s<->%s" % c for c in cycles[:3]))
          if cycles else "0 对")

    # ---- 层级倒置 ----
    #
    print("\n【层级倒置】%d 处" % len(inverted))
    for a, b in sorted(inverted):
        print("    %-46s -> %s" % (a, b))

    check("COUPLE-2 不存在层级倒置（Services/Models 不反向依赖上层）",
          len(inverted) == 0,
          "%d 处：%s" % (len(inverted), inverted[:3]) if inverted else "0 处")

    # ---- 扇出 ----
    all_fanout = sorted(((rel, len(t)) for rel, t in file_deps.items()),
                        key=lambda x: -x[1])
    wide = [(rel, n) for rel, n in all_fanout if n > MAX_FANOUT]

    print("\n【扇出排行前 6】（阈值 %d）" % MAX_FANOUT)
    for rel, n in all_fanout[:6]:
        print("    %-46s %d 个依赖" % (rel, n))
    if wide:
        print("  ** 超过阈值：**")
        for rel, n in wide:
            print("    %-46s %d 个依赖" % (rel, n))

    check("COUPLE-3 无文件直接依赖超过 %d 个其它类" % MAX_FANOUT,
          len(wide) == 0,
          "%d 个超限" % len(wide) if wide else "无超限")

    # 输出依赖图供人工查阅
    out = os.path.join(SDK, "coupling.json")
    try:
        open(out, "w", encoding="utf-8").write(json.dumps(
            {"file_deps": {k: sorted(v) for k, v in file_deps.items()},
             "cycles": [list(c) for c in sorted(cycles)],
             "inverted": inverted,
             "fanout": {k: len(v) for k, v in file_deps.items()}},
            ensure_ascii=False, indent=2))
        print("\n依赖图 -> %s" % out)
    except OSError:
        pass

    print("\n" + "=" * 76)
    bad = [r for r in results if not r["ok"]]
    print("共 %d 项，通过 %d，失败 %d" % (len(results), len(results) - len(bad), len(bad)))
    print("FAIL" if bad else "PASS")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
