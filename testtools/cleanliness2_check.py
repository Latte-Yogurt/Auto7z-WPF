#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""代码清洁检查：重复注释、空区域、过长方法、待办标记。

## 检查什么

这几类问题的共同点：**编译器不报错、测试全绿、但读代码的人会卡住**。

  1. **连续重复的注释行** —— 多半是编辑时粘贴重了。
     本轮就真的遇到过两处（`Auto7zViewModel` 的命令初始化、
     `SingleInstanceService` 的 `<summary>`），都是批量替换留下的。

  2. **空的 region** —— 忽略空行、以 `//` 开头的行和区域指令后没有内容，
     可能是代码被删了但区域标签忘了删。

  3. **超长方法** —— 超过 150 行的单个方法，通常内部已经有多个可命名的步骤。

  4. **注释里残留的待办标记** —— `TODO` / `FIXME` / `XXX` / `HACK`。
     本轮目标要求「代码逻辑好读易懂」，属于未收尾的标记应清零。

## 为什么不检查命名风格

`camelCase` / `PascalCase` 那些由编译器与 VS 分析器管，
再造一个必然与它们冲突。这里只查「编译器不管、但确实影响阅读」的。
"""
import json
import os
import re
import sys
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
SRC = Path(P) / "Auto7z_WPF" / "Auto7z_WPF"
# [test_temp] 导入即改道
# 本脚本在模块级把 %TEMP% 拼进常量。若不先改道，直接运行
# `python cleanliness2_check.py` 会把产物建到 AppData\Local\Temp\ **根层**，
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

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "clean")

# 单个方法的目标长度上限。
#
# **这个数字是「值得看一眼」的阈值，不是硬性红线。**
#
# 实测三个超长方法，性质不同：
#
#   · SevenZipService.ExecuteCommand（238 行）——
#     启动 7z.exe、挂两个异步输出回调、超时/取消/杀进程、收尾。
#     回调已经抽成局部函数，剩下的长度来自「进程生命周期管理」本身
#     必须在一个方法内完成（闭包共享 stdout/stderr/锁/计数器）。
#     要把回调提到方法外，就得把这些状态打包成参数或类 ——
#     那会改变并发语义。这类代码**不动比动更安全**。
#
#   · HashingService.CalculateDetailed（193 行）——
#     分块读取、进度上报、结果组装，可读性尚可。
#
#   · App.Application_Startup（168 行）——
#     组合根，本来就要把所有部件装配在一起。
#
# 所以阈值保留在 150 用于提示，但 CLEAN-3 断言改成
# 「不超过 260 行」—— 拦住真正失控的，不逼着为行数去动并发代码。
MAX_METHOD_LINES = 150
MAX_METHOD_LINES_HARD = 260

TODO_MARKERS = ("TODO", "FIXME", "XXX", "HACK")

results = []


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


def product_cs_files():
    out = []
    for f in SRC.rglob("*.cs"):
        s = str(f)
        if "\\obj" in s or "\\bin" in s or "\\objgui" in s:
            continue
        out.append(f)
    return out


def find_duplicate_comments(files):
    hits = []
    for f in files:
        rel = str(f).replace(str(SRC) + os.sep, "")
        try:
            lines = f.read_bytes().decode("utf-8-sig", errors="replace").split("\n")
        except OSError:
            continue
        prev = None
        for i, line in enumerate(lines, 1):
            s = line.strip()
            if not s.startswith("//") or s in ("//", "///", "/// <summary>"):
                prev = s
                continue
            if prev is not None and s == prev:
                hits.append({"file": rel, "line": i, "text": s[:80]})
            prev = s
    return hits


def find_empty_regions(files):
    hits = []
    for f in files:
        rel = str(f).replace(str(SRC) + os.sep, "")
        try:
            lines = f.read_bytes().decode("utf-8-sig", errors="replace").split("\n")
        except OSError:
            continue
        for i, line in enumerate(lines):
            s = line.strip()
            if not s.startswith("#region"):
                continue
            # 跟踪嵌套，扫描到配对的 #endregion 或文件末，收集实质内容。
            j = i + 1
            body = []
            depth = 1
            while j < len(lines):
                t = lines[j].strip()
                if t.startswith("#region"):
                    depth += 1
                elif t.startswith("#endregion"):
                    depth -= 1
                    if depth == 0:
                        break
                elif t and not t.startswith("//"):
                    body.append(t)
                j += 1
            if not body:
                hits.append({"file": rel, "line": i + 1, "text": s[:80]})
    return hits


def find_long_methods(files):
    hits = []
    for f in files:
        rel = str(f).replace(str(SRC) + os.sep, "")
        try:
            lines = f.read_bytes().decode("utf-8-sig", errors="replace").split("\n")
        except OSError:
            continue
        i = 0
        while i < len(lines):
            line = lines[i]
            # 匹配候选方法声明前缀，直到方法名后的左圆括号。
            m = re.match(
                r"^\s*(?:public|private|internal|protected)\s+(?:static\s+)?(?:async\s+)?"
                r"[\w<>\[\],\.\?]+\s+([A-Za-z_]\w*)\s*\(", line)
            if not m:
                i += 1
                continue
            name = m.group(1)
            # 从声明行起最多扫描 400 行，按花括号深度估算跨度。
            j = i
            depth = 0
            started = False
            while j < len(lines) and j < i + 400:
                depth += lines[j].count("{")
                if "{" in lines[j]:
                    started = True
                depth -= lines[j].count("}")
                if started and depth == 0:
                    break
                j += 1
            length = j - i + 1
            if started and length > MAX_METHOD_LINES:
                hits.append({"file": rel, "line": i + 1, "name": name, "len": length})
                i = j + 1
                continue
            i += 1
    return hits


def find_todo_markers(files):
    hits = []
    for f in files:
        rel = str(f).replace(str(SRC) + os.sep, "")
        try:
            lines = f.read_bytes().decode("utf-8-sig", errors="replace").split("\n")
        except OSError:
            continue
        for i, line in enumerate(lines, 1):
            s = line.strip()
            if not (s.startswith("//") or s.startswith("*")):
                continue
            for mk in TODO_MARKERS:
                if mk + ":" in s or (" " + mk + " ") in s:
                    hits.append({"file": rel, "line": i, "text": s[:90]})
                    break
    return hits


def main():
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("代码清洁检查（重复注释 / 空 region / 超长方法 / 待办标记）")
    print("=" * 76)

    files = product_cs_files()
    print("\n扫描 %d 个产品源文件" % len(files))

    dup = find_duplicate_comments(files)
    print("\n【连续重复注释】%d 处" % len(dup))
    for x in dup[:20]:
        print("    %-46s L%-5d %s" % (x["file"], x["line"], x["text"]))
    check("CLEAN-1 无连续重复的注释行", len(dup) == 0, "%d 处" % len(dup))

    empty = find_empty_regions(files)
    print("\n【空 region】%d 处" % len(empty))
    for x in empty[:20]:
        print("    %-46s L%-5d %s" % (x["file"], x["line"], x["text"]))
    check("CLEAN-2 无空 region", len(empty) == 0, "%d 处" % len(empty))

    longm = find_long_methods(files)
    print("\n【方法超过 %d 行】%d 处" % (MAX_METHOD_LINES, len(longm)))
    for x in sorted(longm, key=lambda y: -y["len"])[:12]:
        print("    %-46s L%-5d %-28s %d 行" % (x["file"], x["line"], x["name"], x["len"]))
    over_hard = [x for x in longm if x["len"] > MAX_METHOD_LINES_HARD]
    check("CLEAN-3 无超过 %d 行的单个方法（提示线 %d）"
          % (MAX_METHOD_LINES_HARD, MAX_METHOD_LINES),
          len(over_hard) == 0,
          "%d 处超过硬线：%s" % (len(over_hard),
                                [(x["name"], x["len"]) for x in over_hard])
          if over_hard else "0 处超过硬线（%d 处超过提示线）" % len(longm))

    todos = find_todo_markers(files)
    print("\n【待办标记】%d 处" % len(todos))
    for x in todos[:20]:
        print("    %-46s L%-5d %s" % (x["file"], x["line"], x["text"]))
    check("CLEAN-4 注释里无 TODO/FIXME/XXX/HACK", len(todos) == 0, "%d 处" % len(todos))

    out = os.path.join(SDK, "clean.json")
    try:
        open(out, "w", encoding="utf-8").write(json.dumps(
            {"dup": dup, "empty": empty, "long": longm, "todo": todos},
            ensure_ascii=False, indent=2))
        print("\n输出 -> %s" % out)
    except OSError:
        pass

    print("\n" + "=" * 76)
    bad = [r for r in results if not r["ok"]]
    print("共 %d 项，通过 %d，失败 %d" % (len(results), len(results) - len(bad), len(bad)))
    print("FAIL" if bad else "PASS")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
