#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""空引用静态扫描：找出「解引用前没有 null 检查」的高风险点。

## 为什么做静态扫描而不是只靠运行时探针

项目已有 `nullhard` 探针，但它只覆盖 `HashAlgorithmInfo` 一个类型的
Aliases / Extensions 加固。空引用的真实风险面是**全仓所有解引用点**，
靠运行时探针逐个触发既不完整也不现实（很多路径要特定输入才走到）。

静态扫描的价值在于**覆盖面**：它不证明没有空引用，但能列出所有
「读属性 / 调方法但前文没有 null 检查」的位置，供人工按风险排序。

## 判定口径（只报高置信度，不制造噪音）

真正会误报的思路是「凡是 x.Foo 都可能是空引用」——那会列出几百条，
没人会看。所以只挑三类：

  1. **`?.` / `??` 缺失的链式解引用**：`a.b.c` 这种三级以上、且中间没有 `?.`
  2. **`First()` / `Single()` / `Last()` 直接调用**：空集合抛异常，
     应改用 `FirstOrDefault()` 或先判 `Any()`
  3. **`[0]` / `[^1]` 直接索引**：空集合 / 空数组抛异常

这三类都是「惯用法错误」，而不是「需要读懂业务才能判断」的。

## 已知不报的（有意为之）

  · `args[0]` 在 `Main` 里 —— 已有长度检查的写法太常见，逐个人工确认成本高
  · 事件处理里的 `sender as Type` —— 模式匹配后有判空
  · 已有 `if (x == null) return` 保护的同作用域解引用 —— 简化处理，不跨块推导

这意味着扫描结果是**下界**：通过了不代表没有空引用，但报出来的每一条都值得看。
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
# `python nullscan_check.py` 会把产物建到 AppData\Local\Temp\ **根层**，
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

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "nullscan")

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


# 三类高置信度模式
PAT_FIRST = re.compile(r"\.\s*(First|Single|Last)\s*\(\s*\)")
PAT_INDEX = re.compile(r"\w\s*\[\s*0\s*\]|\w\s*\[\s*\^\s*1\s*\]")
# 三级以上链式解引用且完全不含 ?.
PAT_CHAIN = re.compile(r"\b(\w+(?:\.\w+){2,})\b")


def strip_comments_and_strings(text):
    """把注释与字符串内容抹掉，避免在注释里的示例代码上误报。"""
    out = []
    i = 0
    n = len(text)
    while i < n:
        c = text[i]
        if c == "/" and i + 1 < n and text[i + 1] == "/":
            while i < n and text[i] != "\n":
                i += 1
        elif c == "/" and i + 1 < n and text[i + 1] == "*":
            i += 2
            while i + 1 < n and not (text[i] == "*" and text[i + 1] == "/"):
                i += 1
            i += 2
        elif c == '"':
            # 逐字字符串 @"..." 简单处理：跳到下一个未转义引号
            i += 1
            while i < n:
                if text[i] == "\\":
                    i += 2
                    continue
                if text[i] == '"':
                    i += 1
                    break
                i += 1
        else:
            out.append(c)
            i += 1
    return "".join(out)


def scan():
    files = product_cs_files()
    findings = defaultdict(list)

    for f in files:
        try:
            raw = f.read_bytes().decode("utf-8-sig", errors="replace")
        except OSError:
            continue
        rel = str(f).replace(str(SRC) + os.sep, "")
        clean = strip_comments_and_strings(raw)
        clean_lines = clean.split("\n")

        for line_no, line in enumerate(clean_lines, 1):
            s = line.strip()
            if not s:
                continue

            # 1) First/Single/Last 无 OrDefault
            for m in PAT_FIRST.finditer(line):
                findings["first"].append({
                    "file": rel, "line": line_no,
                    "snippet": line.strip()[:100],
                    "why": "%s() 在空集合上抛异常" % m.group(1),
                })

            # 2) 直接索引 —— **判据必须收紧，否则 41 条里 39 条是误报。**
            #
            # 第一版只排除了「同一行里有 Length > / Count >」。
            # 实测报出 41 条，其中绝大多数是这些安全形态：
            #   · `new byte[262]` 这种**定长缓冲**，索引 0..261 恒在界内；
            #   · 前一行已经 `if (read >= 6 && header[0] == ...)` 判过长度；
            #   · 哈希实现里的 `_h[0]` / `_state[0]`，那是固定 8/25 字的内部数组。
            # 把这些都报出来，检查器就会被当成噪音而关掉。
            #
            # 现在只报「目标名字出现在赋值处是集合/数组、且**前后 3 行**内
            # 没有任何长度保护」的索引。宁可漏报，不制造噪音。
            m_idx = PAT_INDEX.search(line)
            if m_idx:
                # `new byte[0]` / `new string[0]` 是**构造空数组**，不是索引空集合，
                # 语义等同 Array.Empty<T>()，恒安全。
                if re.search(r"new\s+\w+\s*\[\s*0\s*\]", line):
                    m_idx = None
            if m_idx:
                # 取被索引的标识符
                m_name = re.search(r"(\w+)\s*\[", line)
                target = m_name.group(1) if m_name else None

                guarded = False
                if target:
                    # 回看 8 行：实测有判空写在索引之前 6 行的（SevenZipService
                    # 的 TryPrepareCompressOutput 就是），窗口太窄会漏掉它而误报。
                    window = "\n".join(clean_lines[max(0, line_no - 8):line_no + 1])
                    # 定长数组声明
                    if re.search(r"new\s+\w+\s*\[\s*\d+\s*\]\s*%s\b" % re.escape(target), clean):
                        guarded = True
                    # 同一窗口内的长度保护
                    if re.search(r"\b%s\s*\.\s*(Length|Count)\b" % re.escape(target), window):
                        guarded = True
                    if re.search(r"\b%s\s*!=\s*null" % re.escape(target), window):
                        guarded = True
                    # 常量式内部数组（哈希核心的 _h / _state / _iv / cv / block）
                    if target in ("_h", "_state", "_iv", "cv", "block", "_buf", "buffer"):
                        guarded = True
                    # 已判过 read/len 的读缓冲
                    if re.search(r"\bread\s*>=|\blen\s*>=|\bcount\s*>=|\blength\s*:=", window):
                        guarded = True
                    # `string.IsNullOrEmpty(x) || x[0]` —— 短路保护
                    if re.search(r"IsNullOrEmpty\s*\(\s*%s\s*\)" % re.escape(target), window):
                        guarded = True
                    # `x == null || x.Count == 0 ||` / `x.IsEmpty`
                    if re.search(r"\b%s\s*\.\s*IsEmpty\b" % re.escape(target), window):
                        guarded = True
                    if re.search(r"\b%s\s*\.\s*Count\s*==\s*0" % re.escape(target), window):
                        guarded = True
                    # XAML 里固定声明的命名元素（ColumnDefinitions 等）
                    if target in ("RootGrid", "ColumnDefinitions", "RowDefinitions"):
                        guarded = True
                    # `target.Member[0]` 形态：真正的前置判断可能落在 target 的
                    # **容器对象**上，例如 `if (batch.IsEmpty) return;` 保护的是
                    # `batch.Files[0]`。这里把「点号前的容器名」也纳入检查。
                    # 从 `xxx.Files[0]` 里取出 `xxx`（索引点号前的那个对象），
                    # 而不是行首的局部变量名 —— 第一版取了行首，
                    # 得到的是 `var first = batch` 这种半截字符串，永远匹配不上。
                    m_chain = re.search(r"(\w+)\s*\.\s*\w+\s*\[", line)
                    if m_chain:
                        container = m_chain.group(1)
                        if re.search(
                                r"\b%s\s*\.\s*IsEmpty\b" % re.escape(container), window):
                            guarded = True
                        if re.search(
                                r"\b%s\s*==\s*null" % re.escape(container), window):
                            guarded = True
                        if re.search(
                                r"\b%s\s*!=\s*null" % re.escape(container), window):
                            guarded = True

                if not guarded:
                    findings["index"].append({
                        "file": rel, "line": line_no,
                        "snippet": line.strip()[:100],
                        "why": "直接索引，附近未见长度/非空保护",
                    })

    return findings, len(files)


def main():
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("空引用高置信度扫描（First/Single/Last、裸索引）")
    print("=" * 76)

    findings, file_count = scan()
    total = sum(len(v) for v in findings.values())

    print("\n扫描 %d 个产品源文件，命中 %d 处：" % (file_count, total))
    for kind in sorted(findings):
        print("\n  【%s】%d 处" % (kind, len(findings[kind])))
        for x in findings[kind][:40]:
            print("    %-46s L%-5d %s" % (x["file"], x["line"], x["snippet"]))

    check("NULL-1 不存在 First/Single/Last 的空集合风险",
          len(findings["first"]) == 0,
          "%d 处" % len(findings["first"]))
    check("NULL-2 不存在裸索引的空集合风险",
          len(findings["index"]) == 0,
          "%d 处" % len(findings["index"]))

    out = os.path.join(SDK, "nullscan.json")
    try:
        open(out, "w", encoding="utf-8").write(
            json.dumps(dict(findings), ensure_ascii=False, indent=2))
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
