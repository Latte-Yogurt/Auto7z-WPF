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
    # C# 的这些换行也会结束 // 注释或 #region 标题，不能连下一行的特性一起抹掉。
    source = re.sub(r'[\x85\u2028\u2029]', '\n', source)
    # 字面量保留占位，不能把字符串参数抹成空参数。原始字符串和条件编译不猜分支。
    tokens = r'''"""|@"(?:[^"]|"")*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|//[^\n]*|/\*.*?\*/'''

    def mask(m):
        if m[0].startswith('/'):
            return ' '
        if m[0] == '"""':
            return '#'
        return m[0] if re.fullmatch(r'"\w+"', m[0]) else '""'

    result = re.sub(tokens, mask, source, flags=re.S)
    result = re.sub(r'^[ \t]*#(?:end)?region\b[^\n]*', '', result, flags=re.M)
    return '' if '#' in result else result


def spaced(fragment):
    # 标点旁允许换行，但不把相邻的标识符合成一个。
    parts = re.split(r'([(),.;])\s*', fragment)
    return r'\s*'.join(re.escape(p).replace(r'\ ', r'\s+') for p in parts if p)


def outer_blocks(source):
    # 只列当前层的块，排除嵌套类型、局部函数等；括号失配时整层不可用。
    pairs = {'}': '{', ')': '(', ']': '['}
    stack, blocks = [], {}
    for i, char in enumerate(source):
        if char in '{([':
            stack.append((char, i))
        elif char in pairs:
            if not stack or stack[-1][0] != pairs[char]:
                return {}
            _, start = stack.pop()
            if not stack and char == '}':
                blocks[start] = i
    return {} if stack else blocks


def member_info(source, signature, blocks):
    heads = re.finditer(r'\b' + spaced(signature) + r'\s*\{', source)
    matches = [m for m in heads if m.end() - 1 in blocks]
    if len(matches) != 1:
        return None, ''
    head = matches[0]
    start = head.end() - 1
    return head.start(), source[start + 1:blocks[start]]


def member(source, signature, blocks):
    return member_info(source, signature, blocks)[1]


def method(signature):
    return member(text, signature, members)


def compact(body):
    # 只压缩标点周围的空白，保留标识符边界。
    return re.sub(r'\s*([^\w\s])\s*', r'\1', ' '.join(body.split()))


def unwrap(body, head, suffix=''):
    # 只剥去完整包裹当前路径的已知块，不能跨过提前返回、其它分支或异常处理。
    if not body.startswith(head + '{'):
        return body
    end = outer_blocks(body).get(len(head))
    if end is None or body[end + 1:] != suffix:
        return ''
    return body[len(head) + 1:end]


def delegates_snapshot(body):
    call = 'LoadSnapshot(out config,permitted);'
    if body == 'return ' + call:
        return True
    chain = (r'(?:bool|var) (?P<result>[^\W\d]\w*)=' + re.escape(call) +
             r'(?:LogService\.RefreshConfiguration\(\);)?return (?P=result);')
    return re.fullmatch(chain, body) is not None


def applies_values(body, inline):
    # 从入口沿连续直连语句走到 ApplyValues，不在整个方法里搜索调用文本。
    if not body.startswith('config=new AppConfig();') or 'LoadSnapshot(' in body:
        return False
    if body.count('LoadValues(') != 1 or body.count('ApplyValues(') != 1:
        return False
    body = body.removeprefix('config=new AppConfig();')
    body = unwrap(body, 'try', 'catch(Exception ex){config=new AppConfig();return Failure("load",ex);}')
    read = (r'(?:string|var) path=ConfigPath;(?:var |Dictionary<string,string>)values='
            r'LoadValues\(path,out bool canSave,out string original,out _' +
            (r'(?:,permitted)?' if inline else ',permitted') + r'\);')
    loaded = re.match(read, body)
    if not loaded:
        return False
    body = body[loaded.end():]
    guard = re.match(r'if\(values==null\)(?:return false;|\{return false;\})', body)
    fill = 'bool changed=FillMissingKeys(values);'
    if guard:
        body = body[guard.end():].removeprefix(fill)
    braced = body.startswith('if(values!=null){')
    if body.startswith('if(values!=null)'):
        body = body.removeprefix('if(values!=null)')
        if braced:
            body = body[1:].removeprefix(fill)
    elif not guard:
        return False

    # 局部泛型函数即使声明在调用后也能遮蔽类方法；括号或解构左值也能覆盖 config。
    # 因此匹配到正常返回为止，只接受已知补键、登记快照和返回语句。
    receiver, call, tail = body.partition('ApplyValues(config,values);' + ('}' if braced else ''))
    if not call or receiver not in apply_receivers:
        return False
    tail = tail.removeprefix('if(changed&&canSave&&!SaveDocument(path,BuildDocument(values),original))Failure("fill");')
    tail = tail.removeprefix('if(canSave)_snapshots.Add(config,Capture(config));')
    return tail == 'return canSave;' or (inline and tail == 'return true;')


def load_chain():
    entry = compact(method('public AppConfig Load()'))
    if entry != 'TryLoad(out AppConfig config);return config;':
        return False
    body = compact(method('internal bool TryLoad(out AppConfig config)'))
    body = body.removeprefix('bool permitted=MigrationGate.TryEnterWrite();')
    body = unwrap(body, 'try', 'finally{if(permitted)MigrationGate.ExitWrite();}')
    body = unwrap(body, 'lock(_transactions)')
    if 'LoadSnapshot(' not in body:
        return applies_values(body, inline=True)
    if not delegates_snapshot(body):
        return False
    snapshot = method('private bool LoadSnapshot(out AppConfig config, bool permitted)')
    return applies_values(compact(snapshot), inline=False)


source = code(Path(F).read_text(encoding="utf-8", errors="replace"))
namespaced = re.search(r'\bnamespace\b', source)
if namespaced:
    source = member(source, 'namespace Auto7z_WPF.Services', outer_blocks(source))
text = member(source, 'class ConfigService', outer_blocks(source))
members = outer_blocks(text)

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
signature = 'void ApplyValues(AppConfig config, Dictionary<string, string> values)'
static_start, static_apply = member_info(text, 'private static ' + signature, members)
instance_start, instance_apply = member_info(text, 'private ' + signature, members)
apply_block = static_apply or instance_apply
# Conditional 可让编译器省略调用。只接受紧接类起点或上一成员的普通声明；
# 不猜特性别名和编译符号，仍用方法体独立核对键表。
apply_start = static_start if static_apply else instance_start
unknown_prefix = apply_start is not None and text[:apply_start].rstrip()[-1:] not in ('', ';', '}')
apply_receivers = ('', 'ConfigService.') if static_apply else ('', 'this.')
if static_apply and namespaced:
    apply_receivers += ('Auto7z_WPF.Services.ConfigService.', 'global::Auto7z_WPF.Services.ConfigService.')
if static_apply and instance_apply:
    apply_receivers = ()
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
if not apply_block or unknown_prefix or not load_chain():
    ok = False
    reason = '（ApplyValues 声明前有特性或未知修饰）' if unknown_prefix else ''
    print("  [✗] 加载路径未调用 ApplyValues 或结构无法确认，请人工复核并做行为回归" + reason)
if len(table) != 19 or len(set(table)) != 19 or table != save_keys or table != apply_keys:
    ok = False
    print("  [✗] 键表、写出和读取须同序且各有 19 个唯一键")
if written_props != save_keys or read_props != apply_keys:
    ok = False
    print("  [✗] 写出或读取的键名与 AppConfig 属性不符")

if ok:
    print("  三处键集合完全一致 ✓")

# 4) AppConfig 里的属性是否都被覆盖
cfg = (Path(P) / "Services" / "AppConfig.cs").read_text(encoding="utf-8", errors="replace")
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
