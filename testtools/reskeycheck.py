# -*- coding: utf-8 -*-
"""资源键一致性检查（可全自动化，正对应用户说的"颜色映射这种你完全可以检查的"）。

检查四件事：
  A. 三语键集合是否完全一致（缺一个 → 某种语言下界面出现裸键名）
  B. 代码里引用的键是否都存在（缺 → 静默回落到 fallback，用户看到英文）
  C. 未发现静态引用的候选键（动态引用另行核实）
  D. **结果三态的颜色映射**是否与文档/预期一致（成功绿/警告黄/失败红）
"""
import os
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死
from langkeycheck import code_keys, warning_problems


# 调用方可能传项目根（含 Auto7z_WPF/Auto7z_WPF 两级），
# 也可能直接传产品源码目录（run_regress.py 的 PROJECT 就是后者）。
# 两种都要能跑，否则接进回归时会因为路径重复而找不到 Resources 目录，
# 表现为「检查未跑完」——本轮踩过一次。
_arg = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
if os.path.isdir(os.path.join(_arg, "Auto7z_WPF", "Auto7z_WPF")):
    P = _arg
    SRC = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")
elif os.path.isdir(os.path.join(_arg, "Resources", "Languages")):
    SRC = _arg
    P = os.path.dirname(os.path.dirname(_arg))
else:
    P = _arg
    SRC = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")
LANGS = ("zh-CN", "zh-TW", "en-US")


def load_keys(values=None):
    keys = {}
    for lang in LANGS:
        f = os.path.join(SRC, "Resources", "Languages", lang + ".xaml")
        key = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
        entries = [(item.get(key), item.text or '') for item in ET.parse(f).getroot() if key in item.attrib]
        names = [name for name, _ in entries]
        if not names or len(names) != len(set(names)):
            raise ValueError(lang + "：语言词典为空或顶层键重复")
        keys[lang] = set(names)
        if values is not None:
            values[lang] = dict(entries)
    return keys


def collect_code():
    out = {}
    for root, dirs, fs in os.walk(SRC):
        dirs[:] = [d for d in dirs if d not in ("obj", "objgui", "objwatchdog", "bin", "publish")]
        for n in fs:
            if n.endswith((".cs", ".xaml")):
                full = os.path.join(root, n)
                rel = os.path.relpath(full, SRC).replace("\\", "/")
                if not rel.startswith("Resources/Languages/"):
                    out[rel] = Path(full).read_text(encoding="utf-8-sig")
    return out


def check_result_colors(mainwin, palette):
    """只认 ShowResult 中的三态分派及集中调色板，不把别处的 default 当作成功。"""
    expected = [("case ResultSeverity.Failed", "ResultFailure", "#C0392B"),
                ("case ResultSeverity.Warning", "ResultWarning", "#B8860B"),
                ("default", "ResultSuccess", "#1E883B")]
    method = mainwin.partition("void ShowResult(")[2].partition("\n        }")[0]
    switch = re.search(r'\bswitch\s*\(severity\)\s*\{([^{}]*)\}', method)
    body = switch[1] if switch else ''
    labels = re.findall(r'\b(case\s+[^:]+|default)\s*:', body)
    branches = dict(re.findall(r'\b(case\s+[\w.]+|default)\s*:\s*([^:]*?)\bbreak;', body))
    order = labels == [label for label, _, _ in expected]
    ok = order
    for label, key, color in expected:
        usage = 'MainText.SetResourceReference(TextBlock.ForegroundProperty, "%s");' % key
        definitions = [line.strip() for line in palette.splitlines()
                       if line.strip().startswith('Put(resources, "%s",' % key)]
        found = (branches.get(label, '').strip() == usage and len(definitions) == 1
                 and 'Brush("%s")' % color in definitions[0])
        ok &= found
        print("  %-14s %s  %s" % (key, color, "✓" if found else "✗ 未找到"))
    print("  分支顺序与数量: Failed → Warning → default", "✓" if order else "✗ 异常")
    return ok


def main():
    values = {}
    try:
        keys = load_keys(values)
    except (ValueError, ET.ParseError, OSError) as error:
        print("词典读取失败：", error)
        return 1
    code = collect_code()

    print("=" * 78)
    print("资源键一致性检查")
    print("=" * 78)
    for lang in LANGS:
        print("  %-6s %3d 键" % (lang, len(keys[lang])))

    # ---- A. 三语键集合一致性 ----
    print("\n【A】三语键集合一致性")
    base = keys["zh-CN"]
    allok = True
    for lang in LANGS:
        miss = sorted(base - keys[lang])
        extra = sorted(keys[lang] - base)
        if miss:
            allok = False
            print("  [缺失] %s 少了 %d 个: %s" % (lang, len(miss), ", ".join(miss[:8])))
        if extra:
            # **多余也必须判失败。**（2026-12-09 修复 T-05）
            #
            # 早先这里只打印、不置 allok=False，于是三语键数 186/187/187 时
            # 输出「[多余] zh-TW 多了 1 个: AutoModeButton」之后**仍然打印
            # 『三语键集合完全一致 ✓』并 exit 0** —— 检测逻辑发现了差异，
            # 判定语句却没把它当失败。这正是「一条永远判绿的断言，价值等于零」。
            #
            # 这是被 §6.2 的变异测试 M4 抓出来的：删掉 zh-CN 的 AutoModeButton 后，
            # 本检查器明明报出了差异，却仍判绿。
            allok = False
            print("  [多余] %s 多了 %d 个: %s" % (lang, len(extra), ", ".join(extra[:8])))
    if allok:
        print("  三语键集合完全一致 ✓")
    else:
        print("  三语键集合**不一致** ✗")

    # ---- B. 代码引用的键是否存在 ----
    used = set()

    accessors = ('GetResourceText', 'GetErrorText', 'GetFormattedText', 'SetToolTip', 'SetResourceReference')
    warnings = []
    try:
        for rel, text in code.items():
            if not rel.endswith('.cs'):
                continue
            mover = rel == 'Services/DataDirectoryMover.cs'
            for key, site, detail in code_keys(text, rel, accessors, migration=mover):
                used.add(key)
                if detail is not None:
                    warnings.append((key, site, detail))
    except ValueError as error:
        print('  !! 无法核对取键调用：', error)
        return 1

    print("\n【B】代码引用的键是否都存在（共引用 %d 个）" % len(used))
    for problem in warning_problems(warnings, values):
        print('  !!', problem)
        allok = False
    missing = []
    for lang in LANGS:
        miss = sorted(used - keys[lang])
        if miss:
            missing.append((lang, miss))
    if missing:
        for lang, ms in missing:
            print("  [缺失] %s 缺 %d 个: %s" % (lang, len(ms), ", ".join(ms[:10])))
    else:
        print("  全部引用键在三语中都存在 ✓")

    # ---- C. 静态候选：排除三语定义本身，不能据此删除动态构造的键。 ----
    allkeys = set().union(*keys.values())
    blob = "\n".join(code.values())
    tokens = set(re.findall(r'\w+', blob))
    unused = sorted(k for k in allkeys if k not in tokens and not (re.search(r'\W', k) and k in blob))
    print("\n【C】未找到静态引用的候选键: %d 个" % len(unused))
    for k in unused[:20]:
        print("  ? " + k)

    # ---- D. 结果三态颜色映射 ----
    print("\n【D】结果三态颜色映射")
    mainwin = code.get("Views/MainWindow.xaml.cs", "")
    palette = code.get("Views/Theming/Appearance.cs", "")
    allok &= check_result_colors(mainwin, palette)

    return 0 if allok and not missing else 1


if __name__ == "__main__":
    raise SystemExit(main())
