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

只列出在下述证据范围内未找到引用的候选：

  · 只扫 `private` / `internal` 成员 —— `public` 的可能是对外 API 或供测试用，
    不能因为「本程序里没调用」就判死。
  · 不把注释、声明、任意字符串或其他窗口的同名按钮当作调用。
  · 只认有事件绑定或反射查找语法的外部名称；普通接口调用仍是引用。
  · 依旧是名称级启发式，不证明重载、动态反射或同名成员的精确归属。
    结果仅供人工复核，不得据此自动删除成员。
"""
import ast
import json
import xml.etree.ElementTree as ET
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


# Event attributes in the current XAML and ordinary WPF event forms. Content,
# x:Name, comments, design-time attributes and other windows are not handlers.
_EVENTS = set(('Click Checked Unchecked SelectionChanged Loaded Unloaded Startup Exit Closing Closed '
               'Activated Deactivated SourceInitialized StateChanged ContentRendered SizeChanged '
               'IsVisibleChanged KeyDown KeyUp PreviewKeyDown PreviewKeyUp MouseLeftButtonDown '
               'MouseLeftButtonUp MouseRightButtonDown MouseRightButtonUp MouseDown MouseUp '
               'PreviewMouseDown PreviewMouseUp MouseMove MouseEnter MouseLeave PreviewMouseWheel '
               'MouseWheel DragEnter DragOver DragLeave Drop TextChanged PasswordChanged ValueChanged '
               'GotFocus LostFocus GotKeyboardFocus LostKeyboardFocus RequestNavigate').split())


def xaml_handler_names(documents):
    handlers = set()
    for text in documents:
        root = ET.fromstring(text)
        owner = root.get('{http://schemas.microsoft.com/winfx/2006/xaml}Class', '').split('.')[-1]
        if owner:
            for element in root.iter():
                for attr, value in element.attrib.items():
                    if attr in _EVENTS and re.fullmatch(r'[A-Za-z_]\w*', value):
                        handlers.add((owner, value))
    return handlers


_REFLECTION = re.compile(r'(?:\bGet(?:Method|Field|Property|Member|Event)|\bInvokeMember)\s*\(\s*@?"(\w+)"')


def reflection_referenced_names(texts):
    names = set()
    for text in texts:
        if 'Get' not in text and 'InvokeMember' not in text and 'Bind<' not in text:
            continue
        visible = code(text, strings=True)
        masked = code(text)
        for m in _REFLECTION.finditer(visible):
            if not masked[m.start()].isspace():
                names.add(m[1])
        # The probe helper Bind<T>(type, "Method", target) calls GetMethod.
        if re.search(r'\bGetMethod\s*\(', masked):
            if re.search(r'\bBind<\w+>\s*\(Type\s+\w+,\s*string\s+name\b', masked) and '.GetMethod(name,' in masked:
                for m in re.finditer(r'\bBind<[^;\n]+?>\s*\(\s*\w+\s*,\s*"(\w+)"', visible):
                    if not masked[m.start()].isspace():
                        names.add(m[1])
            # state_probe and g8 carry the method name through Call(...).
            # Require an actual GetMethod + Invoke wrapper, not a helper name.
            for method, start, end in methods(masked):
                body = masked[start:end]
                if method != 'Call' or '.Invoke(' not in body:
                    continue
                signature = re.search(r'\bCall\(\s*(Type\s+\w+\s*,\s*)?string\s+(\w+)', body)
                if not signature or not re.search(r'\.GetMethod\(\s*' + signature[2] + r'\b', body):
                    continue
                prefix = r'\w+\s*,\s*' if signature[1] else ''
                for m in re.finditer(r'\bCall\(\s*' + prefix + r'"(\w+)"', visible):
                    if not masked[m.start()].isspace():
                        names.add(m[1])
    return names


def probe_sources(tools):
    for path in source_files(tools, ('.cs', '.py')):
        text = path.read_text(encoding='utf-8-sig')
        if path.suffix == '.cs':
            yield text
        elif 'GetMethod' in text or 'GetField' in text or 'GetProperty' in text or 'GetMember' in text:
            # C# source embedded in Python, not arbitrary quoted identifiers,
            # Python comments or a documentation example in a docstring.
            for node in ast.walk(ast.parse(text, filename=str(path))):
                if isinstance(node, (ast.Assign, ast.AnnAssign)) and node.value is not None:
                    # lifecycle_race builds its probe by joining a C# literal
                    # with a timeout. Inspect literals only, never eval Python.
                    for item in ast.walk(node.value):
                        if isinstance(item, ast.Constant) and isinstance(item.value, str) and 'class ' in item.value:
                            yield item.value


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
    files = {f.relative_to(SRC).as_posix(): f.read_text(encoding='utf-8-sig')
             for f in source_files(SRC, '.cs')}
    xaml = [x.read_text(encoding='utf-8-sig') for x in source_files(SRC, '.xaml')]
    if not xaml:
        raise ValueError('NO EVIDENCE: no product XAML')
    return candidates(files, xaml, probe_sources(Path(P) / 'testtools')), len(files)


def candidates(files, xaml, probes):
    handlers = xaml_handler_names(xaml)
    reflected = reflection_referenced_names(files.values()) | reflection_referenced_names(probes)
    members = []
    usage = defaultdict(int)
    local = defaultdict(int)
    for rel, source in files.items():
        text = code(source)
        # Private references can cross partial files, not unrelated classes.
        cls = re.search(r'\b(?:class|struct)\s+(\w+)', text)
        owner = cls[1] if cls else rel
        for identifier in re.findall(r'\b[A-Za-z_]\w*\b', text):
            usage[identifier] += 1
            local[owner, identifier] += 1
        for number, line in enumerate(text.splitlines(), 1):
            for part in re.split(r'(?<=[;{}])', line):
                for kind, pattern in MEMBER_PATTERNS:
                    m = pattern.match(part)
                    if not m:
                        continue
                    name = m['name']
                    if name == 'Main' and re.match(r'\s*(?:private|internal)\s+static\s+(?:void|int)\s+Main\s*\(', part):
                        continue
                    # Definitions (including repeated names) are not uses.
                    usage[name] -= 1
                    local[owner, name] -= 1
                    members.append((owner, part.lstrip().startswith('private'),
                                    {'file': rel, 'line': number, 'kind': kind, 'name': name}))
                    break
    if not members:
        raise ValueError('NO EVIDENCE: no private/internal members scanned')
    orphans = []
    for owner, private, member in members:
        name = member['name']
        if member['kind'] == 'method' and (owner, name) in handlers:
            continue
        if name in reflected:
            continue
        if (local[owner, name] if private else usage[name]) <= 0:
            orphans.append(member)
    return orphans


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
