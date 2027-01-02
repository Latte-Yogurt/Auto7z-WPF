#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""架构约束检查：防止「同一份知识写多遍」的耦合回潮。

背景
----
2026-11-22 LTS 轮合并了三处重复，每处都是真实隐患：

1. **组件路径算了三遍**（`ComponentsPath` / `ComponentsDirectory` / `SevenZipExePath`
   各自 Path.Combine 一次）。当时算出来一样，但将来认定「组件该放别处」要改三处，
   漏一处就出现「检查的路径」与「启动的路径」不是同一个 —— 文件明明在，程序却说找不到。

2. **模式分派写了两遍**（`ConsoleTaskRunner` 与 `ShellMenuTaskRunner` 各一个 switch）。
   将来加模式开关漏改一处，就出现「命令行能用、右键菜单不认」。

3. **开关→枚举映射写了两遍且兜底方向相反**
   （`App.ParseMode` 未知→Zip vs `MainWindow.ParseHandedMode` 未知→Auto）。
   眼下不可达，但两条路径的默认值互相矛盾，是典型的埋雷。

本检查把「这些知识只能有一处」变成可判定的规则，防止后续改动又把它们复制出去。

注意边界：**不是禁止所有重复**。像 Hash 核心族那种「每个算法一个薄封装类」
是刻意的解耦（工厂模式），不能合并成巨型类 —— 那不是原子化而是「原子服务」，
用户明确反对。本检查以重复映射为主，另查静态类声明和 Hash 核心族文件数。
"""
import os
import re
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死
from cs_scan import blank, code, methods, source_files


P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
if os.path.isdir(os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")):
    SRC = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")
else:
    SRC = P

problems = []


def collect():
    return {p.relative_to(SRC).as_posix(): p.read_text(encoding='utf-8-sig')
            for p in source_files(SRC, '.cs')}


def fail(code, msg):
    problems.append((code, msg))


SERVICE = 'Services/ShellCommandService.cs'
_VALUES = re.compile(r'\bOperationMode\s*\.\s*(Auto|Zip|UnZip)\b')
_COMPONENT = r'AppPaths\s*\.\s*ComponentsDirectory\b'


def path_problems(rel, text):
    # Exclude just the known property expression, once. A second use on the
    # same line, including a second Path.Combine, must still be inspected.
    clean = code(text)
    literals = code(text, strings=True)
    if rel == 'Services/SevenZipComponents.cs':
        clean = re.sub(r'\bstring\s+ComponentsDirectory\s*=>\s*' + _COMPONENT + r'\s*;',
                       lambda m: blank(m[0]), clean, count=1)
    if rel == 'Services/AppPaths.cs':
        literals = re.sub(r'\bstring\s+ComponentsDirectory\s*=>\s*Path\s*\.\s*Combine\s*\(\s*DataDirectory\s*,\s*"7-Zip"\s*\)\s*;',
                          lambda m: blank(m[0]), literals, count=1)
    for body, pattern in ((clean, r'\b' + _COMPONENT),
                          (literals, r'\bPath\s*\.\s*Combine\s*\([^;]*?"7-Zip"\s*[,)]')):
        for m in re.finditer(pattern, body):
            yield '%s:%d' % (rel, body.count('\n', 0, m.start()) + 1)


def architecture(files):
    found = {'A1': [], 'A2': [], 'A3': [], 'A4': []}
    for rel in ('Services/AppPaths.cs', 'Services/SevenZipComponents.cs'):
        declarations = re.findall(r'\bstring\s+ComponentsDirectory\s*=>', code(files.get(rel, '')))
        if len(declarations) != 1:
            found['A1'].append('NO EVIDENCE: ComponentsDirectory 应唯一定义于 ' + rel)
    svc = code(files.get(SERVICE, ''))
    allowed = {}
    for rule, name in (('A2', 'RunByMode'), ('A3', 'ParseOperationMode')):
        spans = [(a, b) for method, a, b in methods(svc) if method == name]
        if len(spans) != 1:
            found[rule].append('%s 预期唯一，实际 %d' % (name, len(spans)))
            continue
        a, b = spans[0]
        body = svc[a:b]
        if rule == 'A2':
            calls = ('RunExtractAndWait', 'RunCompressAndWait', 'RunAutoDispatchAndWait')
            if not all(len(re.findall(r'\b' + call + r'\s*\(', body)) == 1 for call in calls) or not all(
                    word in body for word in ('SwitchZip', 'SwitchUnZip')):
                found[rule].append('RunByMode 分派证据不完整或重复')
        elif set(_VALUES.findall(body)) != {'Auto', 'Zip', 'UnZip'}:
            found[rule].append('ParseOperationMode 映射不完整')
        allowed[rule] = a, b
    parser = svc[slice(*allowed['A3'])] if 'A3' in allowed else ''
    if not re.search(r'public\s+static\s+OperationMode\s+ParseOperationMode\s*\(\s*string\s+mode\s*\)', parser) or not re.search(
            r'if\s*\(\s*!recognized\s*\)\s*return\s+OperationMode\.Auto\s*;\s*return\s+candidate\s*;\s*\}\s*$', parser
    ) or len(re.findall(r'\breturn\b', parser)) != 2:
        found['A4'].append('未知或 null 模式须回退 Auto，不能从注释或其它方法取得证据')
    for rel, text in files.items():
        found['A1'].extend(path_problems(rel, text))
        masked = code(text)
        literal = code(text, strings=True)
        for method, a, b in methods(masked):
            body = masked[a:b]
            loc = '%s:%s' % (rel, method)
            if not (rel == SERVICE and allowed.get('A2') == (a, b)):
                if (('SwitchUnZip' in body and 'RunExtractAndWait' in body) or
                        ('SwitchZip' in body and 'RunCompressAndWait' in body)):
                    found['A2'].append(loc)
            if rel == SERVICE and allowed.get('A3') == (a, b):
                continue
            # Distinct values plus a textual switch, if/else mapping, expression
            # or lambda. Do not flag a lone default or an enum -> display label.
            if len(set(_VALUES.findall(body))) >= 2 and (
                    re.search(r'\bcase\s+"|"\s*=>', literal[a:b]) or
                    re.search(r'\bSwitch(?:UnZip|Zip|Auto)\b|[?:]\s*OperationMode\s*\.|\breturn\s+OperationMode\s*\.', body)):
                found['A3'].append(loc)
        if rel == SERVICE and 'A3' in allowed:
            a, b = allowed['A3']
            masked = masked[:a] + blank(masked[a:b]) + masked[b:]
        for i, line in enumerate(masked.splitlines(), 1):
            if len(set(_VALUES.findall(line))) >= 2:
                found['A3'].append('%s:%d (同一行多个枚举值)' % (rel, i))
        if re.search(r'\b(?:Dictionary|IDictionary|IReadOnlyDictionary)\s*<[^;>]*\bOperationMode\s*>', masked):
            found['A3'].append(rel + ' (映射表)')
    return found


print('=' * 74)
print('架构约束：同一份知识只能有一处')
print('=' * 74)
files = collect()
print('源文件 %d 个' % len(files))
issues = architecture(files)
for rule, title in (('A1', '组件路径只从 ComponentsDirectory 派生'), ('A2', '模式分派只有一处（ShellCommandService.RunByMode）'),
                    ('A3', '开关→枚举映射只有一处（ShellCommandService.ParseOperationMode）'), ('A4', 'ParseOperationMode 的兜底方向')):
    print('\n【%s】%s' % (rule, title))
    if issues[rule]:
        fail(rule, title + ': ' + ', '.join(issues[rule][:8]))
    else:
        print('  OK   ' + title)

# ---------------------------------------------------------------- A6 全静态类必须声明 static
#
# 对仅含静态成员的类，用 static class 表达不允许实例成员和实例化的约束。
# 本项按每个文件中首个匹配的 public 类声明和全文件成员形态筛查候选，
# 不解析成员归属，也不验证构造器是否可访问。
#
# 2026-11-23 发现两处：ShellRegistrationService（21 静态/0 实例）、
# ShellCommandService（9 静态/0 实例），两者都有私有构造器作为人工防线，
# 私有构造器也受编译器的访问控制；static class 还能禁止类内部实例化和添加实例成员。
print("\n【A6】全静态类必须声明为 static class")
all_static_violations = []
for rel, text in files.items():
    m = re.search(r'public\s+(static\s+)?class\s+(\w+)', text)
    if not m or m.group(1):
        continue                      # 已是 static class，或本文件没有 public class
    cls = m.group(2)
    inst = stat = 0
    for line in text.splitlines():
        s = line.strip()
        mm = re.match(r'(public|private|internal|protected)\s+(static\s+)?([\w<>\[\],\.\?]+)\s+(\w+)\s*[\(\{]', s)
        if not mm:
            continue
        if mm.group(4) in ('if', 'for', 'while', 'switch', 'return', cls):
            continue
        if mm.group(2):
            stat += 1
        else:
            inst += 1
    if stat > 0 and inst == 0:
        all_static_violations.append('%s(%s): %d 静态/0 实例' % (rel, cls, stat))

if all_static_violations:
    fail("A6", "以下类全是静态成员却没声明 static class（可以 new 出空壳）: "
         + "; ".join(all_static_violations))
else:
    print("  OK   没有「全静态却不是 static class」的类型")

# ---------------------------------------------------------------- A5 刻意重复的黑名单
print("\n【A5】确认没有误伤刻意解耦的部分")
# Hash 核心族每个算法一个薄封装类 —— 这是工厂模式，不是耦合
cores = [r for r in files if r.startswith("Services/Hash/Cores/")]
if len(cores) >= 20:
    print("  OK   Hash 核心族保持 %d 个独立薄封装（刻意的解耦，未合并）" % len(cores))
else:
    fail("A5", "Hash 核心族文件数异常: %d" % len(cores))
    print("  !!   Hash 核心族只剩 %d 个文件" % len(cores))

# ---------------------------------------------------------------- 汇总
print("\n" + "=" * 74)
if problems:
    print("发现 %d 项架构约束违规：" % len(problems))
    for c, m in problems:
        print("  [%s] %s" % (c, m))
    print("FAIL")
    sys.exit(1)

print("同一份知识都只有一处，且刻意的解耦未被误伤")
print("PASS")
sys.exit(0)
