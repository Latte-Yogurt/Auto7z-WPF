#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""Auto7z 静态检查：命名/类型一致性、死分支、文档标签、路径边界。

这是为 §5b 变异测试补上的检查工具：
原有的 regress.py 只做运行时行为检查，
"控件类型与代码 cast 不一致"、"空 catch"、"文档标签没闭合"、
"递归删除缺边界检查" 这四类缺陷它一个都测不出来，
对应的测试项属于「无效测试」。

用法:
    python cs_check.py <源码目录>
    python cs_check.py <源码目录> --json

退出码: 0 = 没发现问题, 1 = 有问题
"""
import json
import re
import sys
from pathlib import Path

SRC_EXT = (".cs", ".xaml", ".cpp", ".h")


def collect_sources(root):
    out = []
    for p in sorted(root.rglob("*")):
        if not p.is_file():
            continue
        if p.suffix not in SRC_EXT:
            continue
        # 生成目录：bin / obj / objgui（WPF 的中间输出）/ build。
        # 早先只匹配 "obj"，漏掉了 objgui —— 那里全是 `.g.cs`，
        # 由 MSBuild 生成、自带 BOM，被编码检查当成源文件报了出来。
        # 用 startswith 而不是精确等值，这样 objgui / objRelease 之类的变体一并覆盖。
        if any(x == "bin" or x.startswith("obj") or x == "build" for x in p.parts):
            continue
        out.append(p)
    return out


def read(p):
    raw = p.read_bytes()
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return raw.decode("utf-16", errors="replace")
    return raw.decode("utf-8", errors="replace")


# ---------------------------------------------------------------- ① 命名/类型
# XAML 里 x:Name 含类型词，但元素类型不是那个类型
TYPE_WORDS = {
    "Button": "Button", "TextBox": "TextBox", "CheckBox": "CheckBox",
    "RadioButton": "RadioButton", "ComboBox": "ComboBox", "Image": "Image",
    "TextBlock": "TextBlock", "Grid": "Grid", "StackPanel": "StackPanel",
    "Border": "Border", "TabItem": "TabItem", "PasswordBox": "PasswordBox",
    "ListBox": "ListBox", "Slider": "Slider", "Window": "Window",
    "ToggleButton": "ToggleButton", "RadioButton_": "RadioButton",
}


def check_naming(sources, findings):
    """① XAML x:Name 的类型词与实际元素类型不符；
    ② 代码里 FindName/X cast 的目标类型与 XAML 实际元素类型不符。"""
    # 收集每个 xaml 的 x:Name -> 元素类型
    name_to_elem = {}   # (xaml, xname) -> elem
    for p in sources:
        if p.suffix != ".xaml":
            continue
        text = read(p)
        for m in re.finditer(r'<((?:\w+:)?\w+)\s[^>]*?\bx:Name="([^"]+)"[^>]*>', text, re.S):
            elem, name = m.group(1), m.group(2)
            name_to_elem[(p.name, name)] = elem

            # ① 类型词不符
            for word, tname in TYPE_WORDS.items():
                if word in name and elem != tname:
                    # 已知且有意为之的例外：
                    #   Grid 做成按钮样子（标题栏的最小化/关闭）
                    #   StackPanel 里放 Image（图片面板）
                    #   Border 名字里带 Window/Border（窗口边框）
                    #   RadioButton_ 前缀是命名约定，RadioButton 本就是 Button 的子类
                    if word == "Button" and elem == "Grid":
                        continue
                    # 自绘标题按钮提供 Button 自动化语义，但不是 WPF Button 子类。
                    if word == "Button" and elem == "local:CaptionButton" and name in ("CloseButton", "MinimizeButton"):
                        continue
                    if word == "Image" and elem == "StackPanel":
                        continue
                    if word == "Window" and elem == "Border":
                        continue
                    if word == "Grid" and elem == "Border" and name.startswith("Border_"):
                        continue
                    if word == "Button" and elem == "RadioButton" and name.startswith("RadioButton_"):
                        continue
                    findings.append({
                        "class": "① 命名/类型不匹配",
                        "file": p.name,
                        "line": text[:m.start()].count("\n") + 1,
                        "detail": 'x:Name="%s" 含类型词 %s，实际元素是 <%s>' % (name, word, elem),
                    })

    # ② 代码里的 as 转换与 XAML 实际类型不符
    #    键是 (XAML 文件名, x:Name)，代码文件按 "同名.cs" 对应到同名 XAML。
    for p in sources:
        if p.suffix != ".cs":
            continue
        text = read(p)
        # PasswordWindow.xaml.cs -> PasswordWindow.xaml
        xaml_name = p.name[:-3] if p.name.endswith(".cs") else p.stem + ".xaml"
        # FindName("X") as Type  以及  FindName("X") as Some.Namespace.Type
        for m in re.finditer(r'FindName\(\s*"([^"]+)"\s*\)\s*as\s+([\w\.]+)', text):
            fname, ctype = m.group(1), m.group(2).split(".")[-1]
            elem = name_to_elem.get((xaml_name, fname))
            if elem is None:
                continue
            if ctype not in TYPE_WORDS:
                continue
            if elem == ctype:
                continue
            # 已知例外：FindName 拿到的可能是派生类型（基类 -> 派生类 是合法的）
            if ctype in ("FrameworkElement", "Control", "UIElement"):
                continue
            findings.append({
                "class": "① 命名/类型不匹配",
                "file": p.name,
                "line": text[:m.start()].count("\n") + 1,
                "detail": 'FindName("%s") as %s，但 XAML 里它是 <%s> —— 该转换恒为 null'
                          % (fname, ctype, elem),
            })


# ---------------------------------------------------------------- ② 死分支
CATCH_HEAD = re.compile(r"\bcatch\b\s*(?:\([^)]*\))?\s*\{")
COMMENT_RE = re.compile(r"/\*.*?\*/|//[^\n]*", re.S)


def _strip_code(inner):
    """去掉注释，返回 (剩余代码, 注释文本)。"""
    comments = " ".join(m.group(0) for m in COMMENT_RE.finditer(inner))
    code = COMMENT_RE.sub("", inner)
    return code, comments


def _empty_catch_body(text, brace_idx):
    """从 { 起做括号配对，返回 (是否只有注释没有语句, 注释文本)。

    必须做配对而不是只看一行：`catch` 与 `}` 分行、中间只有注释的写法
    单行正则完全漏掉（这是原先工具的一个盲区）。
    """
    depth = 0
    i = brace_idx
    buf = []
    while i < len(text):
        c = text[i]
        if c == "{":
            depth += 1
            i += 1
            continue
        if c == "}":
            depth -= 1
            if depth == 0:
                code, comments = _strip_code("".join(buf))
                return code.strip() == "", comments
            i += 1
            continue
        if depth >= 1:
            buf.append(c)
        i += 1
    return False, ""


def check_dead_branch(sources, findings):
    """空 catch / 恒假条件。

    空 catch 分两档：
      已说明 —— 吞掉异常但写了原因（`catch { /* 删不掉不影响结果 */ }`），登记但不判失败；
      未说明 —— 光秃秃地吞掉异常，判失败。
    规则：**异常可以吞，但必须写明为什么吞**。
    """
    for p in sources:
        if p.suffix != ".cs":
            continue
        text = read(p)
        lines = text.splitlines()

        for m in CATCH_HEAD.finditer(text):
            empty, comments = _empty_catch_body(text, m.end() - 1)
            if not empty:
                continue
            line = text[:m.start()].count("\n") + 1
            reason = comments.strip().strip("/*").strip()
            if len(reason) >= 4:
                findings.append({
                    "class": "② 空 catch（已说明）",
                    "file": p.name,
                    "line": line,
                    "detail": "空 catch，已写明原因：%s" % reason[:60],
                    "registered": True,
                })
            else:
                findings.append({
                    "class": "② 空 catch（未说明）",
                    "file": p.name,
                    "line": line,
                    "detail": "空 catch 吞掉异常且没有说明原因",
                })

        # if (false) / if (true) 之类恒定条件
        for i, l in enumerate(lines):
            if re.search(r"\bif\s*\(\s*(false|true|0|1)\s*\)", l.strip()):
                findings.append({
                    "class": "② 死分支/空 catch",
                    "file": p.name,
                    "line": i + 1,
                    "detail": "恒定条件的 if：分支永远不会走" + l.strip()[:60],
                })


# ---------------------------------------------------------------- ③ 文档标签
def check_doc_tags(sources, findings):
    """XML 文档标签不配对、重复。"""
    for p in sources:
        if p.suffix != ".cs":
            continue
        text = read(p)
        so = len(re.findall(r"<summary>", text))
        sc = len(re.findall(r"</summary>", text))
        if so != sc:
            findings.append({
                "class": "③ 未闭合文档标签",
                "file": p.name,
                "line": 0,
                "detail": "<summary> 开启 %d 次，</summary> 关闭 %d 次 —— 后续整段会被注释吞掉" % (so, sc),
            })
        po = len(re.findall(r"<param[ >]", text))
        pc = len(re.findall(r"</param>", text))
        if po != pc:
            findings.append({
                "class": "③ 未闭合文档标签",
                "file": p.name,
                "line": 0,
                "detail": "<param> %d 个，</param> %d 个" % (po, pc),
            })
        ro = len(re.findall(r"<returns>", text))
        rc = len(re.findall(r"</returns>", text))
        if ro != rc:
            findings.append({
                "class": "③ 未闭合文档标签",
                "file": p.name,
                "line": 0,
                "detail": "<returns> %d 个，</returns> %d 个" % (ro, rc),
            })
        # 连续重复的同一行 summary
        lines = text.splitlines()
        for i in range(len(lines) - 1):
            a, b = lines[i].strip(), lines[i + 1].strip()
            if a and a == b and a.startswith("///"):
                findings.append({
                    "class": "③ 未闭合文档标签",
                    "file": p.name,
                    "line": i + 1,
                    "detail": "重复的文档标签：%s" % a[:60],
                })


# ---------------------------------------------------------------- ⑤ 路径边界
DANGEROUS_CALLS = [
    # 只盯递归删除：单文件删除的输入要么是程序自己拼的临时文件，
    # 要么紧跟在 File.Exists 判断之后，误报太多没有意义。
    (r"Directory\.Delete\(\s*([^,)]+)\s*,\s*true\s*\)", "递归删除目录"),
    (r"DirectoryInfo\.Delete\(\s*true\s*\)", "递归删除目录"),
]


def check_path_guard(sources, findings):
    """递归删除缺边界校验：删除调用之前没有 null / 存在性 / 根路径检查。

    只查递归删除（recursive=true）。单文件删除的输入要么是程序自己拼的临时文件，
    要么紧跟在 File.Exists 判断之后，全查的话误报会淹没真问题。

    **跳过注释行。**（2026-11-23 修复）

    本项目注释的习惯是把「早先的写法」原样引在说明里，例如
    「第一版对源目录做整体递归删除，那是自锁」。

    早先这里逐行匹配、不看是不是注释，于是**把修复说明本身当成了缺陷**：
    真正危险的调用已经不存在，报出来的却是解释「它为什么被删掉」的那段话。
    这类误报最坏的地方是会鼓励人把注释写得更含糊 —— 反而降低可读性。
    """
    for p in sources:
        if p.suffix not in (".cs",):
            continue
        lines = read(p).splitlines()
        for i, l in enumerate(lines):
            s = l.strip()
            # 整行注释直接跳过：`//` `///` `*` `/*` 开头的都是说明文字。
            if s.startswith("//") or s.startswith("*") or s.startswith("/*"):
                continue
            for pat, what in DANGEROUS_CALLS:
                if not re.search(pat, s):
                    continue
                window = "\n".join(lines[max(0, i - 8):i])
                has_guard = bool(re.search(
                    r"(IsNullOrWhiteSpace|string\.IsNullOrEmpty|ArgumentException|"
                    r"Directory\.Exists|File\.Exists|StartsWith|IsPathRooted|"
                    r"GetFullPath|GetInvalidFileNameChars|EnumerateFileSystemEntries)", window))
                if not has_guard:
                    findings.append({
                        "class": "⑤ 路径缺边界检查",
                        "file": p.name,
                        "line": i + 1,
                        "detail": "%s 前没有路径边界校验：%s" % (what, s[:70]),
                    })


# ---------------------------------------------------------------- ⑥ 源文件编码
# 本项目的源文件一律是 UTF-8 无 BOM，且大量注释与资源串是中文。
#
# 教训（真实事故）：用 PowerShell 的 `Get-Content -Raw` + `Set-Content -Encoding UTF8`
# 改写 C# 源文件时，读的一侧按系统 ANSI(GBK) 解码了 UTF-8 字节，写的一侧又加了 BOM ——
# 结果整份文件的中文变成「瑙ｅ帇」这类乱码，换行被吃掉，编译直接失败。
# 更糟的是它**看起来**像一次普通编辑，等到构建报错才发现，而磁盘上没有备份。
#
# 所以这里加一条硬检查：任何源文件出现「疑似 GBK 被当作 UTF-8 读过」的特征，
# 或 BOM 与项目约定不符，都判失败。这比事后从会话日志重放补丁便宜得多。
MOJIBAKE_MARKERS = (
    "瑙ｅ帇",   # 解压
    "鍘嬬缉",   # 压缩
    "鏂囦欢",   # 文件
    "閿欒",   # 错误
    "鍔犺浇",   # 加载
    "鏍￠獙",   # 校验
)

# GBK 把无法映射的字节塞进 Unicode 私用区（PUA），UTF-8 源文件里本不该出现。
PUA_START, PUA_END = 0xE000, 0xF8FF


def check_encoding(sources, findings):
    """源文件编码体检：BOM、乱码特征串、私用区字符、替换字符。"""
    for p in sources:
        if p.suffix not in (".cs", ".xaml", ".cpp", ".h"):
            continue
        raw = p.read_bytes()

        # 约定：无 BOM。带 BOM 的 C# 能被编译，但会在 diff 与工具链里制造噪音，
        # 而且它正是那次事故的副产物之一。
        if raw[:3] == b"\xef\xbb\xbf":
            findings.append({
                "class": "⑥ 源文件编码",
                "file": str(p.name),
                "line": 1,
                "detail": "文件带 UTF-8 BOM，项目约定为无 BOM",
            })
            continue

        try:
            text = raw.decode("utf-8")
        except UnicodeDecodeError as e:
            findings.append({
                "class": "⑥ 源文件编码",
                "file": str(p.name),
                "line": raw[:e.start].count(b"\n") + 1,
                "detail": "不是合法 UTF-8：%s" % e.reason,
            })
            continue

        for marker in MOJIBAKE_MARKERS:
            if marker in text:
                line = text[:text.index(marker)].count("\n") + 1
                findings.append({
                    "class": "⑥ 源文件编码",
                    "file": str(p.name),
                    "line": line,
                    "detail": "疑似 ANSI/UTF-8 混读产生的乱码：%s" % marker,
                })
                break

        for i, ch in enumerate(text):
            if PUA_START <= ord(ch) <= PUA_END or ch == "\ufffd":
                line = text[:i].count("\n") + 1
                findings.append({
                    "class": "⑥ 源文件编码",
                    "file": str(p.name),
                    "line": line,
                    "detail": "出现私用区/替换字符 U+%04X，文件已被错误转码" % ord(ch),
                })
                break


def main():
    if len(sys.argv) < 2:
        print("用法: python cs_check.py <源码目录> [--json]")
        return 2
    root = Path(sys.argv[1])
    if not root.is_dir():
        print("目录不存在: %s" % root)
        return 2

    sources = collect_sources(root)
    findings = []
    check_naming(sources, findings)
    check_dead_branch(sources, findings)
    check_doc_tags(sources, findings)
    check_path_guard(sources, findings)
    check_encoding(sources, findings)

    problems = [f for f in findings if not f.get("registered")]
    registered = [f for f in findings if f.get("registered")]

    if "--json" in sys.argv:
        print(json.dumps(findings, ensure_ascii=False, indent=2))
        return 1 if problems else 0

    print("=" * 70)
    print("Auto7z 静态检查: %s" % root)
    print("扫描文件 %d 个" % len(sources))
    print("=" * 70)

    by_class = {}
    for f in problems:
        by_class.setdefault(f["class"], []).append(f)
    for cls in sorted(by_class):
        print()
        print("--- %s (%d) ---" % (cls, len(by_class[cls])))
        for f in by_class[cls]:
            print("  !! %s:%s  %s" % (f["file"], f["line"] or "-", f["detail"]))

    if registered:
        print()
        print("--- 已登记（不计失败）(%d) ---" % len(registered))
        for f in registered:
            print("  -- %s:%s  %s" % (f["file"], f["line"] or "-", f["detail"]))

    if not problems:
        print()
        print("(无问题)")

    print()
    print("TOTAL PROBLEMS: %d" % len(problems))
    print("REGISTERED: %d" % len(registered))
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
