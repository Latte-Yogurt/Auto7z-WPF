# -*- coding: utf-8 -*-
"""检查 ConfigService 的键表与 Save/ApplyValues 是否漂移。

键表、写出和读取三处分别维护同一组键：
  `_keys` 数组声明了 19 个键，用于「缺键补齐」判断；
  `Save()` 通过 SaveChanges 合并 Capture 的 Set 清单（旧版直接写出）；
  `ApplyValues()` 里又逐行读了一份清单。

三者只要有一处漏掉/多写，就会出现：
  - 键表有、Save 没有 → 每次加载都判定「缺键」，反复重写配置文件
  - Save 有、键表没有 → 该键永远不会被补齐，旧文件里缺它时读到默认值
  - ApplyValues 漏键 → 配置里写了但程序不生效（最隐蔽）
"""
import io
import os
import re

import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
if os.path.isdir(os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")):
    P = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")
F = os.path.join(P, "Services", "ConfigService.cs")


def code(source):
    # 注释和字符串示例不能充当调用证据。只保留键名形态的普通字符串。
    tokens = r'''@"(?:[^"]|"")*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|//[^\n]*|/\*.*?\*/'''
    return re.sub(tokens, lambda m: m[0] if re.fullmatch(r'"\w+"', m[0]) else ' ', source, flags=re.S)


def method(signature):
    # 当前项目的块方法以声明同缩进的 } 结束；不跨到下一个方法兜底。
    blocks = re.findall(r'^([ \t]*)' + re.escape(signature) + r'\s*\{(.*?)^\1\}', text, re.M | re.S)
    return blocks[0][1] if len(blocks) == 1 else ''


text = code(io.open(F, encoding="utf-8", errors="replace").read())

# 1) 键表
m = re.search(r'private static readonly ConfigKey\[\] _keys\s*=\s*\{(.*?)\};', text, re.S)
table = re.findall(r'new ConfigKey\("(\w+)"', m.group(1)) if m else []

# 2) 只认实际 Save 路径。看到 Capture 的同名键并不意味着合并、提交仍然相连。
save_block = method('public bool Save(AppConfig config)')
if save_block:
    committed = re.search(r'return SaveDocument\((?:path,\s*)?BuildDocument\(values\)\);', save_block)
    bound = committed is not None and save_block.rfind('Set(') < committed.start()
else:
    forward = re.search(r'^\s*public bool Save\(AppConfig config\)\s*=>\s*SaveChanges\(config,\s*null\);', text, re.M)
    save_block = method('private static Dictionary<string, string> Capture(AppConfig config)')
    changes = method('internal bool SaveChanges(AppConfig config, AppConfig previous)')
    merge = '''var settings = Capture(config);
               foreach (var pair in settings)
               {
                   if (current != null && pair.Value == baseline[pair.Key] && pair.Value != current[pair.Key])
                       continue;
                   Set(values, pair.Key, pair.Value);
               }
               if (!SaveDocument(path, BuildDocument(values), original)) return false;'''
    bound = bool(forward and save_block.rstrip().endswith('return values;') and
                 re.sub(r'\s+', '', merge) in re.sub(r'\s+', '', changes))

setter = method('private static void Set(Dictionary<string, string> values, string key, string value)')
build = method('private static string BuildDocument(Dictionary<string, string> values)')
bound = bound and 'values[key] = value ?? string.Empty;' in setter and bool(re.search(
    r'foreach \(var key in _keys\)\s*\{.*?values\.TryGetValue\(key\.Name,.*?'
    r'entries\.Add\(new KeyValuePair<string, string>\(key\.Name, value\)\);.*?'
    r'return JsonConfig\.Build(?:WithExtensions)?\(entries, isBoolean[,)]', build, re.S))
save_keys = re.findall(r'\bSet\(values,\s*"(\w+)"', save_block)
written_props = re.findall(r'\bSet\(values,\s*"\w+",[^;]*?\bconfig\.(\w+)', save_block)

# 3) ApplyValues 里的读取
load = method('internal bool TryLoad(out AppConfig config)')
if 'return LoadSnapshot(out config, permitted);' in load:
    load = method('private bool LoadSnapshot(out AppConfig config, bool permitted)')
apply_block = method('private static void ApplyValues(AppConfig config, Dictionary<string, string> values)')
apply_keys = re.findall(r'(?:GetValue|ParseBool)\(values,\s*"(\w+)"', apply_block)
read_props = re.findall(r'\bconfig\.(\w+)\s*=[^;]*?\b(?:GetValue|ParseBool)\(values,', apply_block)

print("=" * 74)
print("ConfigService 键表一致性")
print("=" * 74)
print("  _keys         %d 个: %s" % (len(table), ", ".join(table)))
print("  Save 写出     %d 个" % len(save_keys))
print("  ApplyValues  %d 个" % len(apply_keys))

ok = True


def diff(name, a, b):
    global ok
    only_a = [x for x in a if x not in b]
    only_b = [x for x in b if x not in a]
    if only_a:
        ok = False
        print("  [%s] 只在 %s 有: %s" % ("✗", name[0], ", ".join(only_a)))
    if only_b:
        ok = False
        print("  [%s] 只在 %s 有: %s" % ("✗", name[1], ", ".join(only_b)))


diff(("_keys", "Save"), table, save_keys)
diff(("_keys", "ApplyValues"), table, apply_keys)
diff(("Save", "ApplyValues"), save_keys, apply_keys)

if not bound:
    ok = False
    print("  [✗] 无法确认 Save 到 BuildDocument/SaveDocument 的写出链")
if ('TryLoad(out AppConfig config);' not in method('public AppConfig Load()') or
        'ApplyValues(config, values);' not in load):
    ok = False
    print("  [✗] 加载路径未调用 ApplyValues")
if len(table) != 19 or len(set(table)) != 19 or table != save_keys or table != apply_keys:
    ok = False
    print("  [✗] 键表、写出和读取须同序且各有 19 个唯一键")
if written_props != save_keys or read_props != apply_keys:
    ok = False
    print("  [✗] 写出或读取的键名与 AppConfig 属性不符")

if ok:
    print("  三处键集合完全一致 ✓")

# 4) AppConfig 里的属性是否都被覆盖
cfg = io.open(os.path.join(P, "Services", "AppConfig.cs"),
              encoding="utf-8", errors="replace").read()
props = re.findall(r'\b(?:public|internal) [\w.]+\??\s+(\w+)\s*\{\s*get;\s*set;\s*\}', code(cfg))
persisted = [p for p in props if p != "TotalSize"]  # TotalSize 是运行时状态，不持久化
not_saved = [p for p in persisted if p not in save_keys]
not_applied = [p for p in persisted if p not in apply_keys]

print("\n  AppConfig 持久化属性 %d 个" % len(persisted))
if set(persisted) != set(table):
    ok = False
    print("  [✗] 持久化属性与键表不符")
if not_saved:
    ok = False
    print("  [✗] 未写入配置: %s" % ", ".join(not_saved))
if not_applied:
    ok = False
    print("  [✗] 未从配置读取: %s" % ", ".join(not_applied))
if ok:
    print("  全部属性都参与了读写 ✓")

print("\n" + ("PASS" if ok else "FAIL"))
raise SystemExit(0 if ok else 1)
