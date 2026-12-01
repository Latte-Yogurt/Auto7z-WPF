#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""孤儿成员扫描：找出只定义、从不被引用的方法 / 字段 / 常量。

## 为什么需要它

项目已有 47 个检查器，但它们测的是**行为**（这道闸锁没锁、这条路径删没删）。
「某个 private 方法写了却从没被调用」不属于任何行为 —— 它不产生错误，
只是白占维护成本，而且会误导阅读者以为某条路径还存在。

本轮（最后一轮）的交付目标里明确要求「孤儿函数和孤儿值」，
所以需要一个直接对着**符号引用图**做检查的工具。

## 判定口径

只报**确定是孤儿**的，不报「可能是」的：

  · 只扫 `private` / `internal` 成员 —— `public` 的可能是对外 API 或供测试用，
    不能因为「本程序里没调用」就判死。
  · 要求「整个仓库里除定义处外没有任何出现」。
    C# 里同名方法可以在不同类里重名，所以按 (文件, 名称) 粒度判断，
    并对每个名称统计**全仓**出现次数。
  · 排除反射调用的已知名字（`--expect-mutant`、`TestHooks` 挂点等），
    那些只以字符串形式出现，静态扫描必然误报。
  · 排除 `static void Main`、事件处理方法（XAML 里按名字绑定）、
    序列化用的属性 —— 它们由框架按名字找，不会出现在代码引用里。

## 已知的误报源（如实写明，不假装零误报）

XAML 里 `Click="Button_Click"` 这类绑定是**字符串**，静态扫描看不到。
本工具把这些名字从「疑似孤儿」里剔除，并要求人工确认清单非空时逐个核对。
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
# `python orphan_check.py` 会把产物建到 AppData\Local\Temp\ **根层**，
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

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "orphan")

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


def xaml_handler_names():
    """从 XAML 里收集按名字绑定的处理器与元素名。

    这些名字在代码里不会以标识符形式出现，静态扫描必然误报，
    必须先从「疑似孤儿」里剔除。
    """
    names = set()
    for x in SRC.rglob("*.xaml"):
        if "\\obj" in str(x):
            continue
        try:
            text = x.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        # Click="Foo" / Checked="Foo" / SelectionChanged="Foo" ...
        for m in re.finditer(r'\b\w+\s*=\s*"([A-Za-z_]\w*)"', text):
            names.add(m.group(1))
        # x:Name="Foo" 生成同名字段，代码里会用到；也一并保留
        for m in re.finditer(r'x:Name\s*=\s*"([A-Za-z_]\w*)"', text):
            names.add(m.group(1))
    return names


# 反射 / 框架按名字查找的成员，静态扫描不可见
REFLECTION_WHITELIST = {
    "InvokeBeforePipeCreate",      # TestHooks 挂点，只在测试里按名字调用
    "TryParseFeed",                # 由 App 直接调用，但保留以防改名
    "IsGeneratedFolderName",       # FileSystemHelper 公开工具
}


def reflection_referenced_names(all_texts):
    """扫出所有以**字符串字面量**形式被引用的成员名。

    这类成员在源码里只以 `"Foo"` 出现，静态标识符统计一定会误判成孤儿。
    典型：测试工具用 `GetMethod("SetBeforePipeCreate")` 反射装挂点 ——
    它确实被使用，只是引用方式对静态扫描不可见。

    做法：把所有双引号里、形如 C# 标识符的字符串收集起来，直接从孤儿候选里剔除。
    宁可漏报（把真孤儿当成反射引用），也不要虚报 —— 虚报会让这个检查器
    失去可信度，最后被人整个关掉。
    """
    names = set()
    ident = re.compile(r'^[A-Za-z_]\w*$')
    for text in all_texts:
        for m in re.finditer(r'"([^"\\\n]{1,80})"', text):
            s = m.group(1)
            if ident.match(s):
                names.add(s)
    return names

MEMBER_PATTERNS = [
    # private/internal [static] 返回类型 名称(
    ("method", re.compile(
        r"^\s*(?:private|internal)\s+(?:static\s+)?(?:async\s+)?"
        r"(?:[\w<>\[\],\.\?]+\s+)?(?P<name>[A-Za-z_]\w*)\s*\(")),
    # private/internal const/readonly/static 字段
    ("field", re.compile(
        r"^\s*(?:private|internal)\s+(?:static\s+)?(?:readonly\s+)?"
        r"(?:const\s+)?[\w<>\[\],\.\?]+\s+(?P<name>[A-Za-z_]\w*)\s*(?:=|;)")),
]


def scan():
    files = product_cs_files()
    texts = {}
    for f in files:
        try:
            texts[f] = f.read_bytes().decode("utf-8-sig", errors="replace")
        except OSError:
            pass

    # 全仓名称出现次数（按标识符边界）
    usage = defaultdict(int)
    for f, text in texts.items():
        for m in re.finditer(r"\b([A-Za-z_]\w*)\b", text):
            usage[m.group(1)] += 1

    handlers = xaml_handler_names()

    # 反射引用的名字：仓库里所有 .cs/.py/.md 的字符串字面量里出现过就算
    all_texts = list(texts.values())
    for extra in list((Path(P) / 'testtools').rglob('*.py')):
        try:
            all_texts.append(extra.read_bytes().decode('utf-8', errors='replace'))
        except OSError:
            pass
    reflected = reflection_referenced_names(all_texts)

    orphans = []

    for f, text in texts.items():
        rel = str(f).replace(str(SRC) + os.sep, "")
        for line_no, line in enumerate(text.split("\n"), 1):
            s = line.strip()
            if s.startswith("//") or s.startswith("*") or s.startswith("///"):
                continue

            for kind, pat in MEMBER_PATTERNS:
                m = pat.match(line)
                if not m:
                    continue
                name = m.group("name")

                # 构造 / 事件处理 / XAML 绑定 / 框架入口：跳过
                if name in handlers:
                    continue
                if name in REFLECTION_WHITELIST:
                    continue
                if name in reflected:
                    continue
                if name in ("Main", "Equals", "GetHashCode", "ToString"):
                    continue

                # 全仓只出现一次 = 只有定义，没有引用
                if usage.get(name, 0) <= 1:
                    orphans.append({
                        "file": rel, "line": line_no, "kind": kind, "name": name,
                    })
                break  # 一行只算一次

    return orphans, len(files)


def main():
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("孤儿成员扫描（只定义、从不引用）")
    print("=" * 76)

    orphans, file_count = scan()
    print("\n扫描 %d 个产品源文件，发现疑似孤儿 %d 个：" % (file_count, len(orphans)))

    by_file = defaultdict(list)
    for o in orphans:
        by_file[o["file"]].append(o)

    for rel in sorted(by_file):
        print("  " + rel)
        for o in sorted(by_file[rel], key=lambda x: x["line"]):
            print("    L%-5d %-7s %s" % (o["line"], o["kind"], o["name"]))

    check("ORPHAN-1 不存在只定义不引用的私有成员",
          len(orphans) == 0,
          "发现 %d 个：%s" % (len(orphans),
                             ", ".join(o["name"] for o in orphans[:8])) if orphans else "0 个")

    out = os.path.join(SDK, "orphan.json")
    try:
        open(out, "w", encoding="utf-8").write(
            json.dumps(orphans, ensure_ascii=False, indent=2))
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
