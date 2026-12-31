#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""死代码审查（只报告，不改代码）。

审查维度
--------
一、完全零引用成员      —— 字段/属性/方法/常量/枚举成员，除声明外无人提及
二、只写不读的成员      —— 有赋值但一次都没被读过（零引用判据抓不到这一类：
                            `AppState.CurrentStatus` 有 9 处赋值，引用数看着很"健康"）
三、无人引用的词典键    —— 三语词典里的键，代码与 XAML 都不取用
四、C++ 零引用函数      —— 外壳扩展与构建工具
五、死枚举类型          —— 枚举的所有成员都无人引用时，整个类型都是多余的
六、测试工具调用情况    —— 编了却没有任何脚本调用
七、x:Name 待确认      —— 声明了但无静态引用。**不判死代码**，只列清单交回 agent 逐条确认
                            （理由见「x:Name 询问」一节：可能只是后端预留的开发锚点）

判定口径
--------
"引用"= 标识符作为独立单词出现在**任一**被扫文件里，包含注释与字符串字面量。

为什么把字符串也算进来：本项目大量按名字取成员——反射探针
（`hashprobe` 调 `Calculate` / 取 `HashAlgorithms.All`、`guardprobe` 调守卫方法）、
WPF 的 `DynamicResource` / `{Binding X}`、安装脚本的命令行开关。
把这些算成"未引用"会得到一份满屏假阳性的报告，比不报更糟。

代价是漏报：真正的死代码只要名字在别处被提过一次就查不出来。
所以本工具的输出是**候选清单**，每条都必须人工复核后才能删。

反向的坑也踩过：本文件的注释里写过 "AppState.BasePath 就是这样躲过审查的"，
结果那句话本身成了 BasePath 的一次"引用"，让它继续隐身。
所以本脚本把自己排除在语料之外（SKIP_NAMES）。

用法:
    python deadcode.py                     # 扫当前工程；x:Name 只出清单
    python deadcode.py --verbose           # 连引用数一起打印
    python deadcode.py --ask-xname         # 对 x:Name 逐条交互确认（会等输入，别在 CI 里用）
退出码: 恒为 0（只报告，不判失败）
"""
import argparse
import bisect
import re
import sys
from functools import lru_cache
from pathlib import Path

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"
SHELL = WORKSPACE / "Auto7zShell"

# 接口实现与框架约定：这些成员必须存在，但没有直接调用点。
INTERFACE_MEMBERS = {
    "Execute", "CanExecute", "RaiseCanExecuteChanged",       # ICommand
    "Dispose", "GetHashCode", "Equals", "ToString",           # 框架约定
    "OnPropertyChanged", "SetProperty",                       # 基类受保护成员
    "QueryInterface", "AddRef", "Release",                    # COM
    "CreateInstance", "LockServer",                           # IClassFactory
    "Initialize", "QueryContextMenu", "InvokeCommand", "GetCommandString",
    "DllMain", "DllGetClassObject", "DllCanUnloadNow",
    "DllRegisterServer", "DllUnregisterServer", "DllSetMainExePath",
    "DllRemoveMainExePath", "DllSetLanguage", "DllInstall",
    "Main", "wmain",
    # WPF 由 XAML 触发的回调
    "InitializeComponent", "OnKeyDown", "OnExit", "OnStartup",
}

# P/Invoke 结构体字段：布局必须与 Win32 逐字段对齐，删掉会改变后续字段的偏移。
# 判据：所在结构体带 StructLayout 特性时，其字段一律保留。
STRUCT_LAYOUT_HINT = re.compile(r"StructLayout")

# 「只写不读」里有意为之的例外。
# acc：微基准里的累加器 —— 反射调用的返回值必须被用掉，否则 JIT 会把整个调用优化掉，
# 基准就测了个空。它天生"只写不读"，不是死代码。
ACCUMULATOR_BY_DESIGN = {"acc"}

ROOTS = [
    WORKSPACE / "README.md",
    WORKSPACE / "Auto7z_ReleaseFix.md",
    PROJECT,
    SHELL / "src",
    SHELL / "buildtool",
    WORKSPACE / "testtools",
]

SCAN_SUFFIXES = {".cs", ".cpp", ".h", ".xaml", ".py", ".ps1", ".md", ".rc", ".bat", ".csproj", ".json"}
SKIP_PARTS = {"bin", "obj", "objgui", "__pycache__", ".vs"}

# 审查脚本自己提到某个名字，不该算那个名字"被引用"
SKIP_NAMES = {"deadcode.py", "deadcode2.py"}


def gather_files():
    files = []
    for root in ROOTS:
        if root.is_file():
            if root.name not in SKIP_NAMES:
                files.append(root)
            continue
        if not root.exists():
            continue
        for p in root.rglob("*"):
            if not p.is_file() or p.name in SKIP_NAMES:
                continue
            if p.suffix.lower() not in SCAN_SUFFIXES:
                continue
            if any(part in SKIP_PARTS for part in p.parts):
                continue
            files.append(p)
    return sorted(set(files))


def load_corpus(files):
    corpus = {}
    for p in files:
        try:
            corpus[p] = p.read_text(encoding="utf-8")
        except (UnicodeDecodeError, OSError):
            try:
                corpus[p] = p.read_text(encoding="gbk", errors="replace")
            except OSError:
                continue
    return corpus


def word_pattern(name):
    """整词匹配的编译后正则。

    `name` 可能是任意标识符，用 `re.escape` 避免 `.` `$` 之类被当元字符。
    结果用 `functools.lru_cache` 缓存 —— 同一个名字在一次运行里会被
    `count_refs` 与 `count_reads` 各查一遍，重复编译纯属浪费。
    """
    return _cached_pattern(name)


@lru_cache(maxsize=None)
def _cached_pattern(name):
    return re.compile(r"(?<![\w$])" + re.escape(name) + r"(?![\w$])")


#: 词元 → 出现次数。整个语料只建一次索引，之后每个符号 O(1) 查询。
#: 为什么要它：`count_refs` 原本对**每个符号**编译正则并扫描**全部文件**，
#: 实测 2077 次调用累计 152 秒（`re.findall` 占 151.9 s）。
#: 而语料只有 220 个头文件 —— 先扫一遍建计数表，之后查表即可。
#: 判定口径与「整词匹配」完全等价：`[A-Za-z_]\w*` 的词边界就是 `\w` 边界，
#: 唯一差别是 `$` —— 原正则把 `$` 也当词内字符（C# 标识符可含 `$`？实际不行，
#: 但工具作者保守处理）。这里在建索引时把含 `$` 的词整体保留，查不到就回退慢路径。
#: 整词位置索引用的分词正则。
#:
#: ⚠ 必须与 `(?<![\w$])name(?![\w$])` 的边界**逐字符一致**，否则会多算：
#:   · 若写成 `[A-Za-z_$][\w$]*`，`0x1b` 里的 `b` 会被当成独立词元 →
#:     短名（`b` `c` `x` …）多算几十次（实测 13 个符号不等价）；
#:   · 正确做法是「`\w` 与 `$` 组成的极大连续段」，且**不要求首字符是字母** ——
#:     `(\w|\$)+` 才能保证 `0x1b` 是一个整段、其中的 `b` 不是词元。
_WORD_RE = re.compile(r"[\w$]+")

_token_index: dict[str, int] | None = None
_token_index_key: int | None = None


def _build_token_index(corpus):
    """建「整词 → 总出现次数」索引；corpus 变化时自动重建。"""
    global _token_index, _token_index_key
    key = (id(corpus), len(corpus))
    if _token_index is not None and _token_index_key == key:
        return _token_index
    idx: dict[str, int] = {}
    for text in corpus.values():
        for m in _WORD_RE.finditer(text):
            w = m.group(0)
            idx[w] = idx.get(w, 0) + 1
    _token_index = idx
    _token_index_key = key
    return idx


def count_refs(name, corpus):
    """整词出现次数（含注释与字符串，与工具的保守口径一致）。

    快路径：查预先建好的词元索引。慢路径回退：索引里没有该词说明确实 0 次，
    但若 `name` 含正则元字符以外的特殊情况（极少数），仍走原正则保证等价。
    """
    idx = _build_token_index(corpus)
    if name in idx:
        return idx[name]
    # 索引里没有 → 该词在任何文件里都不以独立词元出现。
    # 但 `name` 可能带 `$` 之外的特殊字符（如运算符重载名），用原正则兜底确认。
    pattern = word_pattern(name)
    return sum(len(pattern.findall(text)) for text in corpus.values())


@lru_cache(maxsize=None)
def _line_starts(text_key):
    """某段语料里每一行的起始偏移。

    为什么需要缓存：`count_reads` 要为**每个匹配**算出所在行号，
    原来的写法是 `text.count("\n", 0, m.start())`，每次从头数一遍换行 ——
    对长文件是 O(位置)，叠加到「每符号 × 每匹配」就成了 **O(n³)**，
    实测在本项目上跑不完（>8 分钟，CPU 281s 仍无输出）。
    改成预先算好行首偏移 + `bisect` 二分，单次查询 O(log 行数)。
    """
    starts = [0]
    idx = text_key.find("\n")
    while idx >= 0:
        starts.append(idx + 1)
        idx = text_key.find("\n", idx + 1)
    return starts


def _line_of(text, starts, pos):
    """二分定位 pos 所在行号（1 基）。"""
    return bisect.bisect_right(starts, pos)


#: 每个文件的「整词 → 该词所有出现的起始偏移列表」。
#:
#: 为什么要它：`count_reads` 对 1298 个字段/属性符号逐个跑 `re.finditer`，
#: 累计 49864 个匹配、11.8 秒 —— 而且每次都要重新扫一遍 14.5 个文件的全文。
#: 整词匹配的定义（`(?<![\w$])name(?![\w$])`）恰好等于「`\w+` 分词后等于 name 的那些词元」，
#: 所以扫一遍建位置表，之后每个符号只处理它自己的那几十个位置。
#:
#: ⚠ `$` 必须算进词元字符，否则 `a$b` 会被拆成 `a`、`b`，与 `(?![\w$])` 的语义不符。
_POS_INDEX: dict[Path, dict[str, list[int]]] | None = None
_POS_INDEX_KEY: int | None = None


def _build_pos_index(corpus):
    global _POS_INDEX, _POS_INDEX_KEY
    key = (id(corpus), len(corpus))
    if _POS_INDEX is not None and _POS_INDEX_KEY == key:
        return _POS_INDEX
    idx: dict[Path, dict[str, list[int]]] = {}
    for path, text in corpus.items():
        per: dict[str, list[int]] = {}
        for m in _WORD_RE.finditer(text):
            per.setdefault(m.group(0), []).append(m.start())
        idx[path] = per
    _POS_INDEX = idx
    _POS_INDEX_KEY = key
    return idx


def count_reads(name, corpus, decl_path, decl_line):
    """统计"读"的次数：排除声明行，也排除 `X = ...` / `X++` 这类纯赋值。

    这是本工具的核心判据。零引用判据对"只写不读"完全失效 ——
    `AppState.CurrentStatus` 被赋值 9 次，引用数高达 10，看着很健康，
    但从来没有一处读取过它，整个状态机（含 volatile/Interlocked）都是空转。

    性能与等价性：
      · 走「整词位置表」（`_build_pos_index`）：整词匹配 ≡ `\\w+`/`[\\w$]+` 分词后
        等于该名字的词元，所以每个符号只需处理它自己的位置，不再全文重扫。
      · 行号用 `_line_starts` 的二分查；`_line_starts` 按文本缓存，只算一次。
      · 赋值尾判用预编译的 `_ASSIGN_TAIL`（`re.match(text, pos, endpos)`，不切片）。

    ⚠ 赋值窗口必须是「标识符后 3 个字符」，与原实现的
      `tail = text[m.end():m.end()+3]` + `re.match(..., tail)` 完全一致。
      放宽窗口会改变判定：`X     = 5`（4 个以上空格）在原实现里算「读」
      （`\\s*` 吃满 3 个字符后没有 `=` 可匹配），放宽后算「写」。
      那会让「只写不读」结果漂移 —— 实测 3 个符号受影响
      （ShellClsid 7→5、dll 259→256、style 21→20）。
    """
    pos_index = _build_pos_index(corpus)
    reads = 0
    for path, text in corpus.items():
        positions = pos_index.get(path, {}).get(name)
        if not positions:
            continue
        starts = None
        for pos in positions:
            end = pos + len(name)
            if path == decl_path:
                if starts is None:
                    starts = _line_starts(text)
                if _line_of(text, starts, pos) == decl_line:
                    continue      # 声明本身
            if _ASSIGN_TAIL.match(text, end, end + 3):
                continue      # 纯赋值不算读
            reads += 1
    return reads


#: 赋值尾：`= …` / `+= …` / `++` / `--` 等，紧跟在标识符之后表示「写」。
#: 用 `re.match(text, pos, endpos)` 形式，既避免为每个匹配切片建新字符串，
#: 又保持「只看后 3 个字符」的原始窗口语义（见 count_reads 里的注释）。
_ASSIGN_TAIL = re.compile(r"\s*(?:=[^=]|\+=|-=|\*=|/=|\+\+|--)")


# ---------------------------------------------------------------- C# 声明提取

ENUM_BLOCK = re.compile(r"(?ms)enum\s+(\w+)\s*\{(.*?)\}")
ENUM_MEMBER = re.compile(r"(?m)^\s*(\w+)\s*(?:=\s*[^,\n]+)?,?\s*$")

CS_MODIFIERS = re.compile(
    r"\b(?:public|private|protected|internal|static|readonly|volatile|async|"
    r"const|override|virtual|sealed|partial|new|extern|unsafe|abstract)\b")

CS_DECL_LINE = re.compile(
    r"^(?P<type>[\w<>\[\],\.\?]+)\s+(?P<name>\w+)\s*(?P<tail>\(|\{|=>|=|;)")

CS_NOT_DECL = re.compile(r"^(?:return|throw|if|else|for|foreach|while|switch|case|using|lock|"
                         r"try|catch|finally|do|break|continue|yield|await|new|var|this|base)\b")


def _extract_decls_from_line(line):
    stripped = line.strip()
    if not stripped or stripped.startswith(("//", "/*", "*", "#", "[")):
        return None

    bare = re.sub(r"\s+", " ", CS_MODIFIERS.sub(" ", stripped)).strip()
    if CS_NOT_DECL.match(bare):
        return None

    m = CS_DECL_LINE.match(bare)
    if not m:
        return None

    tail = m.group("tail")
    kind = {"(": "method", "{": "property", "=>": "property", "=": "field", ";": "field"}.get(tail)
    if kind is None:
        return None

    name = m.group("name")
    if name in ("get", "set", "return", "value"):
        return None
    return name, kind


def _looks_like_bare_decl(line):
    """形如 `Type Name` 且没有后续符号：多行声明的第一行。"""
    stripped = line.strip()
    if not stripped or stripped.startswith(("//", "/*", "*", "#", "[")):
        return None
    bare = re.sub(r"\s+", " ", CS_MODIFIERS.sub(" ", stripped)).strip()
    if CS_NOT_DECL.match(bare):
        return None
    if re.fullmatch(r"[\w<>\[\],\.\?]+\s+\w+", bare):
        return bare.split()[-1]
    return None


def extract_cs_decls(corpus):
    """{name: (kind, path, line)}；同名取第一次出现。"""
    decls = {}
    struct_ranges = {}      # path -> [(start_line, end_line)]，StructLayout 结构体的行范围

    for path, text in corpus.items():
        if path.suffix != ".cs":
            continue

        lines = text.splitlines()

        # 先标出 P/Invoke 结构体的行范围：其字段一律不算死代码
        for m in re.finditer(r"(?m)^\s*\[StructLayout[^\]]*\]\s*$", text):
            start = text.count("\n", 0, m.start()) + 1
            depth = 0
            end = start
            for i in range(start - 1, len(lines)):
                depth += lines[i].count("{") - lines[i].count("}")
                if depth > 0 and i > start - 1:
                    end = i + 1
                if depth > 0 and lines[i].strip() == "}" and depth == 1:
                    end = i + 1
                    break
            struct_ranges.setdefault(path, []).append((start, end))

        for index, line in enumerate(lines):
            if not line[:1].isspace():
                continue

            got = _extract_decls_from_line(line)

            # 多行声明：名字在这一行，`{` 在下一行非空行。
            # `public static OperationStatus CurrentStatus` 换行后才是 `{`，
            # 只看单行会整条漏掉。
            if got is None:
                name = _looks_like_bare_decl(line)
                if name:
                    for nxt in lines[index + 1:]:
                        if not nxt.strip():
                            continue
                        if nxt.strip().startswith(("{", "=>")):
                            got = (name, "property")
                        break

            if not got:
                continue
            name, kind = got
            if name in decls:
                continue
            if kind == "field":
                line_no = index + 1
                if any(a <= line_no <= b for a, b in struct_ranges.get(path, [])):
                    continue      # P/Invoke 布局字段，保留
            decls[name] = (kind, path, index + 1)

        for block in ENUM_BLOCK.finditer(text):
            body = block.group(2)
            body_start = block.start(2)
            for m in ENUM_MEMBER.finditer(body):
                member = m.group(1)
                if not member or member in ("}", "{") or member in decls:
                    continue
                line = text.count("\n", 0, body_start + m.start()) + 1
                decls[member] = ("enum", path, line)

    return decls


def extract_enums(corpus):
    """{enum_name: (path, line, [members])}"""
    enums = {}
    for path, text in corpus.items():
        if path.suffix != ".cs":
            continue
        for m in re.finditer(r"(?m)^\s*(?:public|private|protected|internal)?\s*"
                             r"(?:static\s+)?enum\s+(\w+)\s*\{([^}]*)\}", text):
            name = m.group(1)
            if name in enums:
                continue
            members = [mm.group(1) for mm in ENUM_MEMBER.finditer(m.group(2))
                       if mm.group(1) not in ("}", "{")]
            enums[name] = (path, text.count("\n", 0, m.start()) + 1, members)
    return enums


# ---------------------------------------------------------------- C++ 声明提取

CPP_DECL_PATTERNS = [
    ("func", re.compile(r"(?m)^[ \t]*(?:static\s+)?(?:inline\s+)?"
                        r"(?:void|bool|int|HRESULT|LONG|HICON|HBITMAP|std::wstring|unsigned|UINT|DWORD)\s+"
                        r"(\w+)\s*\(")),
    ("export", re.compile(r'extern\s+"C"\s+HRESULT\s+STDAPICALLTYPE\s+(\w+)\s*\(')),
    ("export", re.compile(r'extern\s+"C"\s+BOOL\s+WINAPI\s+(\w+)\s*\(')),
]

CPP_FRAMEWORK = INTERFACE_MEMBERS | {"WinMain"}


def extract_cpp_decls(corpus):
    decls = {}
    for path, text in corpus.items():
        if path.suffix not in (".cpp", ".h"):
            continue
        for kind, pattern in CPP_DECL_PATTERNS:
            for m in pattern.finditer(text):
                name = m.group(1)
                # 运算符由 C++ 表达式或模板调用，普通名字引用统计不适用。
                if name == "operator" or name in decls or name in CPP_FRAMEWORK:
                    continue
                decls[name] = (kind, path, text.count("\n", 0, m.start()) + 1)
    return decls


# ---------------------------------------------------------------- 词典键

LANG_KEY = re.compile(r'x:Key="([^"]+)"')


def collect_lang_keys(corpus):
    keys = {}
    for path, text in corpus.items():
        if path.suffix != ".xaml" or "Languages" not in str(path):
            continue
        for m in LANG_KEY.finditer(text):
            keys.setdefault(m.group(1), []).append(path)
    return keys


def dynamic_resource_keys(corpus):
    used = set()
    pattern = re.compile(r"\{(?:Dynamic|Static)Resource\s+([\w\.]+)\s*\}")
    for path, text in corpus.items():
        if path.suffix != ".xaml":
            continue
        for m in pattern.finditer(text):
            used.add(m.group(1))
    return used


# ---------------------------------------------------------------- x:Name 询问
#
# 为什么 x:Name 不按死代码判、而是要「问」：
#
#   `x:Name` 在 WPF 里有两个互不相干的用途 ——
#     ① 被本文件或同窗口的 .cs / XAML 引用（`{Binding ElementName=X}`、
#        `TargetType` 选择器、`Storyboard.TargetName`、后台 `X.Property`）；
#     ② **只是给未来的后端逻辑留一个稳定的名字**，此刻谁都还没用它。
#
#   ② 在静态分析里与「死代码」长得一模一样：零引用、无调用点、删了也能编译。
#   但它的**性质完全不同** —— 前者是可以删的残留，后者是**刻意预留的锚点**，
#   删掉会让后来接手的人先得重新给控件起名、再改一遍绑定。
#
#   所以本工具对它**不下结论**：列出来、给出证据、交给 agent（或人）逐条确认。
#   这符合项目既有的保守原则（README「未引用 ≠ 可删」），也避免用一条正则
#   去替代「这个控件的存在是否有意」这类只有作者知道的判断。
#
#   ⚠ 不要为了「让报告变干净」把它改回自动判定。用户已明确裁定：
#   未引用的 x:Name 是后端预留的开发锚点，不是死代码。

XNAME = re.compile(r'x:Name="([^"]+)"')

#: WPF 框架按名解析的模板部件前缀。带这些前缀的名字由控件模板自身消费，
#: 静态分析永远看不到引用点，属**框架契约**而非预留锚点，直接豁免、不进询问清单。
PART_PREFIXES = ("PART_", "PART.", "ContentHost", "HeaderHost")


def collect_xnames(corpus):
    """收集所有 XAML 里声明的 x:Name。

    返回 {name: [路径, …]}（同名可出现在多个窗口，如 WindowBorder / MainGrid）。
    """
    names = {}
    for path, text in corpus.items():
        if path.suffix != ".xaml":
            continue
        for m in XNAME.finditer(text):
            names.setdefault(m.group(1), set()).add(path)
    return names


def xname_needs_asking(corpus, names):
    """挑出「声明了但没有静态引用点」的 x:Name，供 agent 逐条确认。

    一个名字算「有引用」只要满足任一（保守口径，宁可少报）：
      - 在任意 .cs 里作为整词出现（后台代码引用）；
      - 在**任一** XAML 里以 `ElementName="name"` / `TargetName="name"` 形式出现
        （跨文件绑定，例如样式资源里绑到窗口控件）；
      - 出现在字符串字面量里（`FindName("name")` 一类的动态查找）。

    **不能**用裸 `Name=name` 或裸引号形式判定 —— 那样每个 `x:Name="X"` 自己的声明
    都会把自己算成「已引用」，结果是永远一条都报不出来（实测过：用 `'"'+name+'"'`
    做判据时 60 个名字只报出 1 个）。只认带明确前缀的绑定形式。

    模板部件（`PART_` 等前缀）直接豁免，不进询问清单。
    """
    # ⚠ 关键：必须排除 XAML 的自动生成文件（`*.g.cs` / `*.g.i.cs`）。
    # 那些文件里每个 x:Name 都会长成一个字段声明 `internal System.Windows.Controls.X Name;`，
    # 如果把它们算进语料，**每个 x:Name 都会「引用自己」**，本段就永远报不出任何一条。
    # 实测过这个坑：不排除时 60 个名字只报出 1 个，排除后报出 26 个。
    GENERATED = (".g.cs", ".g.i.cs", ".designer.cs")

    def is_generated(path):
        name = path.name
        return any(name.endswith(sfx) for sfx in GENERATED)

    cs_text = {}
    for path, text in corpus.items():
        if path.suffix == ".cs" and not is_generated(path):
            cs_text[path] = text

    xaml_texts = [t for p, t in corpus.items() if p.suffix == ".xaml"]

    asking = []
    for name in sorted(names):
        if name.startswith(PART_PREFIXES):
            continue
        pat = re.compile(r"(?<![\w$])" + re.escape(name) + r"(?![\w$])")
        if any(pat.search(t) for t in cs_text.values()):
            continue
        # XAML 侧的**绑定**引用：只认带前缀的三种形式
        bound_forms = ('ElementName="%s"' % name,
                       "ElementName='%s'" % name,
                       'TargetName="%s"' % name,
                       "TargetName='%s'" % name,
                       'Source="%s"' % name)
        if any(form in t for t in xaml_texts for form in bound_forms):
            continue
        # 动态查找：FindName("name") / FindResource 一类
        dynamic_forms = ('FindName("%s")' % name, "FindName('%s')" % name,
                         '"%s"' % name)
        # 注意：裸 '"name"' 只在这种情况下算引用 —— 出现在 .cs 里。
        if any('"%s"' % name in t or "'%s'" % name in t for t in cs_text.values()):
            continue
        asking.append((name, sorted(names[name])))
    return asking


def _only_declared(all_xaml, name, form):
    """该 form 的出现是否只来自 `x:Name="name"` 这一种声明。"""
    decl = 'x:Name="%s"' % name
    total = all_xaml.count(form)
    return total <= all_xaml.count(decl)


# ---------------------------------------------------------------- 测试工具

#: 入口脚本自身：它们不「被调用」，而是发起调用的那一端。
#: 把它们当成「无人调用」报出来是纯噪声，所以显式排除。
TEST_ENTRYPOINTS = {
    "run_all_tests.py", "run_regress.py", "run_system_test.py",
    "run_cs_probes.py", "legacy_suites.py", "dualcheck.py", "run_bench.py",
    "clean_test_artifacts.py", "test_temp.py",
}

#: 设计上就是「给人手工敲一遍」的诊断工具：只读、只打印、无断言。
#: 它们没有自动化调用者是**预期状态**，不算死代码 —— 与 C# 探针里的
#: killwait / ltfprobe / resultedge 同理（见 README「自动化做不到的部分」）。
MANUAL_DIAGNOSTICS = {
    "check_reg.py",       # 打印注册状态
    "diff_reg.py",        # 7-Zip vs Auto7z 注册表对比
    "ui_probe.ps1",       # UI Automation 读进度
    "ui_feed_test.ps1",   # 拖拽入窗（接口级）
    "raw_pipe_test.py",   # 裸管道可行性实验（只打印，不判失败）
    "ack_negative_test.py",  # 不回 ACK 时判失败的负向验证
    "mutation_runner.py",    # 通用变异夹具，需自备 patch.json，不进日常回归
    "replay_session_edits.py",  # 灾后从会话日志重放补丁
    "heuristic_probe.py",    # 启发式探测，由 legacy_suites 跑但仍算专项
}


def tool_usage(corpus):
    """统计「测试工具是否有人调用」。

    覆盖两类，以前只查 C# 探针、把 testtools/*.py 整个漏掉了：

      1. **C# 探针**（testtools/cs/<name>/<name>.cs）——有没有 .py/.ps1 提到它；
      2. **Python 工具**（testtools/*.py）——有没有**别的** .py/.ps1 提到它。

    判定口径（与 run_regress.t_dead_code 的 hard/soft 划分一致）：
      - 入口脚本（TEST_ENTRYPOINTS）：不参与，它们本来就是发起端；
      - 手工诊断工具（MANUAL_DIAGNOSTICS）：参与但**预期无调用者**，不算死代码，
        在报告里单独标注「手工工具（预期无调用）」；
      - 其余 .py：**无人提及**才算真候选。

    注意：这里只做「文件名是否被提及」的文本级判断，属正则级、非语义级。
    拿到候选仍须人工复核（§1.6 四条门槛），不得直接删。

    性能（判据不变）：只做**文件级子串粗筛** ——
      整词匹配必然要求该子串先出现在文件里，所以不含它的文件直接跳过，
      命中的文件仍走原来的两条正则。实测 4.7s → 0.5s，输出逐行一致。

    ⚠ 不要改成「把全文分成 `\\w+` 词元集合再查名字」：
      那样对 `a.py` 这种**带点**的名字不等价 —— `\\w+` 会把 `a.py` 拆成 `a` 与 `py`，
      于是永远查不到，实测会让 90 多个本应「被调用」的脚本误报成「没有任何脚本调用」。
    """
    report = []

    # ---- 1. C# 探针 ----
    cs_dir = WORKSPACE / "testtools" / "cs"
    if cs_dir.exists():
        probes = sorted(d.name for d in cs_dir.iterdir()
                        if d.is_dir() and (d / (d.name + ".cs")).exists())
        scripts = {p: t for p, t in corpus.items()
                   if p.suffix in (".py", ".ps1") and "testtools" in str(p)}
        # 名字的正则预编译一次，不再对每个文件重复 escape/compile
        pats = {tool: re.compile(r"(?<![\w])" + re.escape(tool) + r"(?![\w])")
                for tool in probes}
        for tool in probes:
            pat = pats[tool]
            mentioned = []
            for p, t in scripts.items():
                if tool in t and pat.search(t):     # 先子串粗筛，再正则精判
                    mentioned.append(p.name)
            report.append((tool, mentioned, "testtools/cs"))

    # ---- 2. Python 工具（本次新增，补上原来的盲区）----
    tt_dir = WORKSPACE / "testtools"
    if tt_dir.exists():
        all_scripts = {p: t for p, t in corpus.items()
                       if p.suffix in (".py", ".ps1") and "testtools" in str(p)}
        for p in sorted(tt_dir.glob("*.py")):
            name = p.name
            if name in TEST_ENTRYPOINTS:
                continue
            stem = p.stem
            pat_name = re.compile(r"(?<![\w])" + re.escape(name) + r"(?![\w])")
            pat_import = re.compile(r"(?m)^\s*(from|import)\s+" + re.escape(stem) + r"\b")
            # 找「除自己之外」的脚本是否提到它（by 文件名 或 by import 的模块名）
            mentioned = []
            for q, qtext in all_scripts.items():
                if q.name == name:
                    continue
                hit = (name in qtext and pat_name.search(qtext)) or pat_import.search(qtext)
                if hit:
                    mentioned.append(q.name)
            report.append((name, mentioned, "testtools"))
    return report


# ---------------------------------------------------------------- 主流程

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--verbose", action="store_true")
    ap.add_argument("--ask-xname", action="store_true",
                    help="对无静态引用的 x:Name 逐条交互确认（默认只清单，不阻塞）")
    args = ap.parse_args()

    corpus = load_corpus(gather_files())
    print("=" * 74)
    print("死代码审查")
    print("=" * 74)
    print("扫描文件 %d 个（.cs/.cpp/.xaml/.py/.ps1/.md，跳过 bin/obj 与本脚本自身）" % len(corpus))

    findings = 0

    def emit(kind, name, rel, line, detail=""):
        nonlocal findings
        findings += 1
        loc = "%s:%d" % (rel, line) if line else rel
        print("  !! %-30s %-11s %-46s %s" % (name, kind, loc, detail))

    # ---- 一、完全零引用 ----
    print("")
    print("-" * 74)
    print("一、完全零引用成员")
    print("-" * 74)
    decls = extract_cs_decls(corpus)
    enums = extract_enums(corpus)
    enum_members = {m for _, _, ms in enums.values() for m in ms}

    zero = []
    for name, (kind, path, line) in sorted(decls.items()):
        if name in INTERFACE_MEMBERS:
            continue
        # 枚举类型交给第五节判、枚举成员这里判
        if name in enums:
            continue
        refs = count_refs(name, corpus)
        if refs <= 1:
            zero.append((name, kind, path, line, refs))
    if zero:
        for name, kind, path, line, refs in zero:
            emit(kind, name, path.relative_to(WORKSPACE), line,
                 "refs=%d" % refs if args.verbose else "")
    else:
        print("  (无)")

    # ---- 二、只写不读 ----
    print("")
    print("-" * 74)
    print("二、只写不读的成员（有赋值、从未被读取）")
    print("-" * 74)
    writeonly = []

    # 已删除、无需再审的键（Type 声明与 enum 成员走别的判据）
    for name, (kind, path, line) in sorted(decls.items()):
        if kind not in ("field", "property"):
            continue
        if name in INTERFACE_MEMBERS or name in ACCUMULATOR_BY_DESIGN:
            continue
        refs = count_refs(name, corpus)
        if refs <= 1:
            continue          # 已在第一节报过
        reads = count_reads(name, corpus, path, line)
        if reads == 0:
            writeonly.append((name, kind, path, line, refs))

    # C++ 里没有属性概念，这里只看 C#
    if writeonly:
        for name, kind, path, line, refs in writeonly:
            emit(kind, name, path.relative_to(WORKSPACE), line,
                 "writes=%d reads=0" % refs)
    else:
        print("  (无)")

    # ---- 三、词典键 ----
    print("")
    print("-" * 74)
    print("三、无人引用的词典键")
    print("-" * 74)
    lang_keys = collect_lang_keys(corpus)
    used_keys = dynamic_resource_keys(corpus)
    dead_keys = []
    for key in sorted(lang_keys):
        if key in used_keys:
            continue
        if count_refs(key, corpus) > len(lang_keys[key]):
            continue
        dead_keys.append(key)
    if dead_keys:
        for key in dead_keys:
            emit("lang-key", key, "Resources/Languages", 0, "%d 种语言" % len(lang_keys[key]))
    else:
        print("  (无)")

    # ---- 四、C++ ----
    print("")
    print("-" * 74)
    print("四、C++ 零引用函数")
    print("-" * 74)
    cpp_decls = extract_cpp_decls(corpus)
    cpp_zero = [(n, k, p, l, count_refs(n, corpus))
                for n, (k, p, l) in sorted(cpp_decls.items()) if count_refs(n, corpus) <= 1]
    if cpp_zero:
        for name, kind, path, line, refs in cpp_zero:
            emit(kind, name, path.relative_to(WORKSPACE), line, "refs=%d" % refs)
    else:
        print("  (无)")

    # ---- 五、死枚举 ----
    print("")
    print("-" * 74)
    print("五、死枚举类型（所有成员都无人引用）")
    print("-" * 74)
    dead_enums = []
    for name, (path, line, members) in sorted(enums.items()):
        if not members:
            continue
        # 类型名本身被引用过就说明还在用
        if count_refs(name, corpus) > 1:
            continue
        used_members = [m for m in members if count_refs(m, corpus) > 1]
        if not used_members:
            dead_enums.append((name, path, line, members))
    if dead_enums:
        for name, path, line, members in dead_enums:
            emit("enum", name, path.relative_to(WORKSPACE), line,
                 "成员 %s 全无人用" % ",".join(members))
    else:
        print("  (无)")

    # ---- 六、测试工具 ----
    print("")
    print("-" * 74)
    print("六、测试工具调用情况")
    print("-" * 74)
    for tool, mentioned, where in tool_usage(corpus):
        if mentioned:
            print("  %-30s 被调用: %s" % (tool, ", ".join(sorted(mentioned)[:3])))
        elif tool in MANUAL_DIAGNOSTICS:
            # 预期无自动化调用者：手工诊断工具与需要自备 patch 的夹具。
            print("  %-30s 手工工具（预期无调用）" % tool)
        else:
            emit("tool", tool, where, 0, "没有任何脚本调用")

    # ---- 七、x:Name 待确认（不判死代码，交回 agent）----
    print("")
    print("-" * 74)
    print("七、x:Name 无静态引用 —— 待确认，不判死代码")
    print("-" * 74)
    xnames = collect_xnames(corpus)
    asking = xname_needs_asking(corpus, xnames)
    if asking:
        print("  ⚠ 以下 %d 个 x:Name 在 .cs 与 XAML 里都找不到引用点。" % len(asking))
        print("    它们可能是【后端预留的开发锚点】，也可能是真残留 —— 本工具不下结论。")
        print("    请逐条确认：保留（预留锚点） / 删除（真残留） / 待查。")
        print("")
        for name, paths in asking:
            where = ", ".join(p.relative_to(WORKSPACE).as_posix() for p in paths)
            print("  ?? %-34s %s" % (name, where))
        print("")
        print("  确认后把结论回填到这里（或用 --ask-xname 逐条交互）：")
        for name, _ in asking:
            print("    [ ] %-32s → （保留 / 删除 / 待查）" % name)
        if args.ask_xname:
            print("")
            print("  --- 逐条确认（回车=跳过，k=保留，d=删除，?=待查）---")
            for name, _ in asking:
                try:
                    ans = input("    %s ? " % name).strip().lower()
                except EOFError:
                    break
                verdict = {"k": "保留（预留锚点）", "d": "删除（真残留）",
                           "?": "待查"}.get(ans, "未作答")
                print("      → %s" % verdict)
    else:
        print("  (无：所有 x:Name 都有静态引用点，或均为 PART_ 模板部件)")

    print("")
    print("=" * 74)
    print("候选合计: %d 条（每条都要人工复核后才可删）" % findings)
    if asking:
        print("另有 %d 个 x:Name 待确认（不计入上面的候选数，本工具不对其判定）" % len(asking))
    print("=" * 74)
    return 0


if __name__ == "__main__":
    sys.exit(main())
