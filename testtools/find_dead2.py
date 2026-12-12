#!/usr/bin/env python3
r"""审查弃用方法与废键值:
- 词典里的键有没有被引用
- public 方法有没有被人调用
- 配置文件里的键有没有被代码读取
"""
import io
import json
import os
import re
import sys
from pathlib import Path

# 默认指向主工程目录；可以传一个路径参数来审查别的副本（变异测试要用）。
# 写死绝对路径的问题是换个目录就失效，而失效时脚本会照常输出"看起来正常"的结果。
# 默认路径解析：改用项目自带的 projectpaths（见其模块文档字符串记录的同源问题），
# 不再写死绝对路径 —— 写死会让脚本在目录改名后直接 SystemExit(2)，
# 使本文件的检查项实际从未执行。
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import source_dir, project_root  # noqa: E402
_default = source_dir()
PROJECT = Path(sys.argv[1]) if len(sys.argv) > 1 else _default
LANG_DIR = PROJECT / "Resources" / "Languages"

# 产品的数据目录可能被改到 %TEMP% 下（见 test_env.py）：优先读改道变量，
# 否则读到的是用户真实那份配置，报告里"配置键有没有被代码引用"那节就没意义了。
_root = os.environ.get("AUTO7Z_DATA_ROOT")
CFG = (Path(_root) if _root and os.path.isabs(_root)
       else Path(os.environ["LOCALAPPDATA"])) / "Auto7z" / "Auto7z.json"

# 收集全部源码
sources = []
for p in PROJECT.rglob("*"):
    if p.suffix not in (".cs", ".xaml"):
        continue
    if "bin" in p.parts or "obj" in p.parts:
        continue
    sources.append((p, io.open(p, encoding="utf-8").read()))
all_text = "\n".join(t for _, t in sources)

#: 整词 → 出现次数。给第四节「没人调用的 public 方法」用。
#:
#: 为什么要有它：那一节原本对**每个方法名**执行一次
#: `re.findall(r'\b%s\b' % name, all_text)` —— 而 `all_text` 是全部
#: .cs + .xaml 拼起来的一整块（本项目约 122 万字符）。方法名有一百多个，
#: 于是整体是 O(方法数 × 全文字符数)，实测 5.15 秒。
#:
#: ⚠ 分词必须与 `\b` 的语义**逐字符一致**：Python 的 `\b` 是「`\w` 与非 `\w` 之间」，
#: 而 `\w` 在 str 模式下含 Unicode 字母（**中文也算 `\w`**）。
#: 所以不能用 `[A-Za-z0-9_]+` 分词 —— 那样 `名称s` 会被切成 `s`，
#: 与 `\bs\b` 的结果不同（实测 400 个词里有 2 处不等价：`s` 60≠58、`Auto7z` 108≠103）。
#: 这里直接复用 `\w+` 作为词元，保证 `\b` 语义完全一致。
_WORD_RE = re.compile(r"\w+")
_TOKEN_COUNT = {}
for _m in _WORD_RE.finditer(all_text):
    _w = _m.group(0)
    _TOKEN_COUNT[_w] = _TOKEN_COUNT.get(_w, 0) + 1


def _count_word(name):
    """整词出现次数（与 `re.findall(r'\\b%s\\b' % name, all_text)` 等价）。"""
    return _TOKEN_COUNT.get(name, 0)

print("=" * 66)
print("一、语言词典里的废键")
print("=" * 66)

lang_keys = {}
for f in sorted(LANG_DIR.glob("*.xaml")):
    txt = io.open(f, encoding="utf-8").read()
    keys = re.findall(r'x:Key="([^"]+)"', txt)
    lang_keys[f.name] = keys
    dups = [k for k in set(keys) if keys.count(k) > 1]
    if dups:
        print("  !! %s 重复键: %s" % (f.name, ", ".join(dups)))

unused = []
for name, keys in lang_keys.items():
    for k in keys:
        if ('"%s"' % k) in all_text:
            continue
        if ("{DynamicResource %s}" % k) in all_text:
            continue
        unused.append((name, k))

if unused:
    for name, k in unused:
        print("  !! 无人引用: %-34s (%s)" % (k, name))
else:
    print("  (无)")

print("")
print("=" * 66)
print("二、三语词典一致性")
print("=" * 66)
names = list(lang_keys)
for i in range(len(names)):
    for j in range(i + 1, len(names)):
        a, b = set(lang_keys[names[i]]), set(lang_keys[names[j]])
        if a - b:
            print("  !! %s 多出: %s" % (names[i], ", ".join(sorted(a - b))))
        if b - a:
            print("  !! %s 多出: %s" % (names[j], ", ".join(sorted(b - a))))
print("  各语言键数: " + ", ".join("%s=%d" % (n, len(lang_keys[n])) for n in names))

print("")
print("=" * 66)
print("三、配置文件里的键")
print("=" * 66)
if CFG.exists():
    try:
        values = json.loads(CFG.read_text(encoding="utf-8"))
    except Exception as e:
        values = None
        print("  !! 配置不是合法 JSON: %s" % e)
    if values is not None:
        for name in values:
            read = ('"%s"' % name) in all_text
            print("  %-20s %s" % (name, "被代码引用" if read else "!! 无人引用"))
else:
    print("  (配置不存在)")

print("")
print("=" * 66)
print("四、没人调用的 public 方法")
print("=" * 66)

# ---------------------------------------------------------------------------
# 「没人调用」的两类已知假阳性来源 —— 静态字符串计数看不到它们：
#
#   ① **接口成员**。`ICommand.Execute` / `INotifyPropertyChanged.PropertyChanged`
#      这类成员由框架在运行时按接口调用，实现方永远「没有代码写它的名字」。
#      把它们报成死代码是纯噪声。
#
#   ② **反射目标**。测试探针大量用
#      `type.GetMethod("ProbeClearResult")` / `GetProperty("Aliases")` /
#      `GetType("Auto7z_WPF.Services.TestHooks")` 按名字取成员，
#      名字只以**字符串字面量**出现。若不把这些名字收进来，
#      `SetBeforePipeCreate`、`ProbeClearResult` 这些「只被测试反射用」的成员
#      会被误判成零引用 —— 2026-12-11 那轮就因此差点删掉一个测试正在用的观察点。
#
# 下面把这两类先算出来，再从候选里剔除。
# ---------------------------------------------------------------------------

# ① 接口成员白名单：成员名 → 所属接口（仅收录本项目实际实现的）
INTERFACE_MEMBERS = {
    "CanExecuteChanged": "ICommand",
    "CanExecute": "ICommand",
    "Execute": "ICommand",
    "PropertyChanged": "INotifyPropertyChanged",
}

# ② 反射目标名：扫测试工具里的 GetMethod/GetProperty/GetType/GetField 字面量
REFL_PAT = re.compile(
    r'\.(?:GetMethod|GetProperty|GetField|GetEvent|GetType)\s*\(\s*"([A-Za-z_][\w\.\+]*)"')
refl_names = set()
refl_files = 0

# 反射只可能发生在「测试工具」与「产品代码」两处，两处都要扫。
# 从源码目录反推项目根：<root>/Auto7z_WPF/Auto7z_WPF → <root>
_project_root = PROJECT.parent.parent if PROJECT.name == "Auto7z_WPF" else PROJECT
_scan_dirs = [_project_root / "testtools", PROJECT]
for _d in _scan_dirs:
    if not _d or not _d.exists():
        continue
    for f in _d.rglob("*"):
        if f.suffix.lower() not in (".cs", ".py", ".ps1"):
            continue
        low = str(f).lower()
        if "__pycache__" in low or "\\bin\\" in low or "\\obj" in low:
            continue
        try:
            ftext = io.open(f, encoding="utf-8", errors="replace").read()
        except Exception:
            continue
        got = REFL_PAT.findall(ftext)
        if got:
            refl_files += 1
            for g in got:
                # GetType("A.B.C") 取末段；成员名原样
                refl_names.add(g)
                refl_names.add(g.split(".")[-1])

if refl_names:
    print("  （已识别 %d 个反射目标名，来自 %d 个测试文件）" % (len(refl_names), refl_files))

method_names = {}
for p, txt in sources:
    if p.suffix != ".cs":
        continue
    for m in re.finditer(
            r'^\s*public\s+(?:static\s+)?(?:async\s+)?[\w<>\[\],\.\?]+\s+(\w+)\s*\(',
            txt, re.M):
        method_names.setdefault(m.group(1), []).append(p)

found = False
for name, files in sorted(method_names.items()):
    if name in ("Main", "get", "set", "Dispose", "Equals", "GetHashCode", "ToString"):
        continue
    # ① 接口成员：框架按接口调用，不算死代码
    if name in INTERFACE_MEMBERS:
        continue
    # ② 反射目标：按名字被取用，不算死代码
    if name in refl_names:
        continue
    count = _count_word(name)
    decl = len(files)
    if count <= decl:
        print("  !! %-32s 声明 %d 处, 全项目出现 %d 次" % (name, decl, count))
        found = True

if not found:
    print("  (无)")

print("")
print("=" * 66)
print("五、导出但没用的 C++ 导出函数")
print("=" * 66)
dll = PROJECT / "bin" / "Debug" / "Auto7zShell.dll"
if dll.exists():
    cs = PROJECT.parent.parent / "Auto7zShell" / "src" / "ShellExtension.cpp"
    if not cs.exists():
        cs = project_root() / "Auto7zShell" / "src" / "ShellExtension.cpp"
    cpp = io.open(cs, encoding="utf-8").read()
    for m in re.finditer(r'extern "C"[^;{]*?(\w+)\s*\(', cpp):
        fn = m.group(1)
        used = fn in all_text
        print("  %-24s %s" % (fn, "被主程序使用" if used else "(仅组件内部)"))
