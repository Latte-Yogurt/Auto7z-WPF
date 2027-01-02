# -*- coding: utf-8 -*-
"""以合成源码调用 configkeycheck 的真实入口，不改项目中的 C# 文件。"""
import io
import runpy
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch


CHECKER = Path(__file__).resolve().with_name('configkeycheck.py')
KEYS = [f'Key{i}' for i in range(19)]
PROPS = '\n'.join(f'public string {k} {{ get; set; }}' for k in KEYS)
DIRECT = 'return LoadSnapshot(out config, permitted);'
CHAIN = '''bool canSave = LoadSnapshot(out config, permitted);
           LogService.RefreshConfiguration();
           return canSave;'''
ENTRY = '''TryLoad(out AppConfig config);
    return config;'''
APPLY = 'ApplyValues(config, values);'
GUARD = 'if (values == null) return false;'
FILL = 'bool changed = FillMissingKeys(values);'
READ = f'''string path = ConfigPath;
    var values = LoadValues(path, out bool canSave, out string original, out _, permitted);
    {GUARD}
    {FILL}
    {APPLY}
    return canSave;'''
SNAPSHOT = f'''private bool LoadSnapshot(out AppConfig config, bool permitted)
{{
    config = new AppConfig();
    try {{ {READ} }}
    catch (Exception ex) {{ config = new AppConfig(); return Failure("load", ex); }}
}}
'''


def service(body, snapshot=SNAPSHOT):
    # 只构造检查所需的 C# 片段；写出用旧式 Save，和真实项目的 Capture 路径互补。
    table = ',\n'.join(f'new ConfigKey("{k}", false)' for k in KEYS)
    save = '\n'.join(f'Set(values, "{k}", config.{k});' for k in KEYS)
    apply = '\n'.join(f'config.{k} = GetValue(values, "{k}");' for k in KEYS)
    return f'''public partial class ConfigService
{{
private static readonly ConfigKey[] _keys = {{ {table} }};
public bool Save(AppConfig config)
{{
    {save}
    return SaveDocument(BuildDocument(values));
}}
private static void Set(Dictionary<string, string> values, string key, string value)
{{
    values[key] = value ?? string.Empty;
}}
private static string BuildDocument(Dictionary<string, string> values)
{{
    foreach (var key in _keys)
    {{
        values.TryGetValue(key.Name, out string value);
        entries.Add(new KeyValuePair<string, string>(key.Name, value));
    }}
    return JsonConfig.Build(entries, isBoolean);
}}
public AppConfig Load()
{{
    {ENTRY}
}}
internal bool TryLoad(out AppConfig config)
{{
    {body}
}}
{snapshot}
private static void ApplyValues(AppConfig config, Dictionary<string, string> values)
{{
    {apply}
}}
}}
'''


class ConfigKeyCheckTests(unittest.TestCase):
    def check(self, source, error=None, props=PROPS):
        with tempfile.TemporaryDirectory(prefix='configkeycheck-') as tmp:
            services = Path(tmp) / 'Services'
            services.mkdir()
            (services / 'ConfigService.cs').write_text(source, encoding='utf-8')
            (services / 'AppConfig.cs').write_text(props, encoding='utf-8')
            output = io.StringIO()
            with patch.object(sys, 'argv', [str(CHECKER), tmp]), patch.object(sys, 'path', sys.path[:]), \
                    patch.object(sys, 'dont_write_bytecode', True), redirect_stdout(output), \
                    self.assertRaises(SystemExit) as result:
                runpy.run_path(str(CHECKER), run_name='__main__')
            text = output.getvalue()
            self.assertEqual(result.exception.code, 1 if error else 0, text)
            self.assertEqual(text.strip().splitlines()[-1], 'FAIL' if error else 'PASS', text)
            if error:
                self.assertIn(error, text)
            else:
                self.assertIn('全部属性都参与了读写 ✓', text)

    def test_direct_and_inline(self):
        self.check(service(DIRECT))
        inline = 'config = new AppConfig(); ' + READ.replace('out _, permitted', 'out _')
        self.check(service(inline.replace('return canSave;', 'return true;'), snapshot=''))
        self.check(service(inline.replace(APPLY, 'if (values == null) ' + APPLY), snapshot=''),
                   '加载路径未调用 ApplyValues')

    def test_current_chain(self):
        self.check(service('bool permitted = MigrationGate.TryEnterWrite();\n'
                           'try { lock (_transactions) { ' + CHAIN + ' } } '
                           'finally { if (permitted) MigrationGate.ExitWrite(); }'))

    def test_spacing_and_optional_refresh(self):
        for body in ('return\n LoadSnapshot ( out config , permitted ) ;',
                     'var _saved = LoadSnapshot(out config, permitted); return _saved;',
                     'var\n ok = LoadSnapshot( out /* } */ config,\npermitted ); // {\n'
                     'LogService . RefreshConfiguration ( ); return\n ok ;'):
            with self.subTest(body=body):
                self.check(service(body))
        self.check(service(CHAIN).replace('TryLoad(out AppConfig config)', 'TryLoad ( out\nAppConfig config )')
                   .replace('ApplyValues(config, values);', 'ApplyValues ( config,\nvalues ) ;'))
        self.check(service(CHAIN).replace('string path =', 'var path =')
                   .replace('var values =', 'Dictionary<string, string> values ='))

    def test_broken_delegation(self):
        for body in ('return false;', 'LoadSnapshot(out config, permitted); return true;',
                     CHAIN.replace('out config', 'out other'), CHAIN.replace('permitted', 'true'),
                     CHAIN.replace('return canSave', 'return permitted'),
                     CHAIN.replace('return canSave', 'canSave = true; return canSave'),
                     CHAIN.replace('RefreshConfiguration', 'Refresh'),
                     CHAIN.replace('RefreshConfiguration()', 'RefreshConfiguration("not empty")'),
                     CHAIN.replace('LoadSnapshot', 'Other.LoadSnapshot'),
                     CHAIN.replace('LoadSnapshot', 'FakeLoadSnapshot'),
                     'return false; ' + DIRECT, 'bool Local() { ' + CHAIN + ' } return false;',
                     'bool LoadSnapshot(out AppConfig c, bool p) => false; ' + DIRECT,
                     'ApplyValues(config, values); ' + CHAIN.replace('return canSave', 'return true'),
                     '// ' + DIRECT + '\nreturn false;', '/* ' + CHAIN + ' */ return false;',
                     'var example = @"' + CHAIN + '"; return false;'):
            with self.subTest(body=body):
                self.check(service(body), '加载路径未调用 ApplyValues')

    def test_sibling_cannot_supply_missing_call(self):
        other = 'private bool Other()\n{\n    ' + DIRECT + '\n}\n'
        source = service('return false;', other + SNAPSHOT)
        self.check(source, '加载路径未调用 ApplyValues')
        self.check(source.replace('return false;\n}', 'return false; }'), '加载路径未调用 ApplyValues')

    def test_missing_or_wrong_target(self):
        for snapshot in ('', SNAPSHOT + SNAPSHOT, SNAPSHOT.replace('bool permitted', 'int permitted'),
                         SNAPSHOT.replace('ApplyValues', '// ApplyValues'),
                         SNAPSHOT.replace('ApplyValues', 'OtherApplyValues')):
            with self.subTest(snapshot=snapshot):
                self.check(service(DIRECT, snapshot), '加载路径未调用 ApplyValues')
        self.check(service(CHAIN).replace('TryLoad(out AppConfig config);', 'OtherTryLoad(out AppConfig config);'),
                   '加载路径未调用 ApplyValues')
        self.check(service(CHAIN).replace('void ApplyValues(', 'void OtherApplyValues('), '只在 _keys 有')

    def test_load_must_return_direct_out(self):
        call = 'TryLoad(out AppConfig config);'
        for entry in ('void NeverCalled() { ' + call + ' } return new AppConfig();',
                      'if (false) { ' + call + ' } return new AppConfig();',
                      call + ' return new AppConfig();', 'return new AppConfig(); ' + ENTRY,
                      call + ' config = new AppConfig(); return config;',
                      '// ' + call + '\nreturn new AppConfig();',
                      'var sample = @"' + call + '"; return new AppConfig();'):
            with self.subTest(entry=entry):
                self.check(service(CHAIN).replace(ENTRY, entry), '加载路径未调用 ApplyValues')

    def test_nonnull_apply(self):
        for read in (READ.replace(GUARD, 'if (values == null) { return false; }'),
                     READ.replace(APPLY, 'if (values != null) { ' + APPLY + ' }'),
                     READ.replace(GUARD, 'if (values != null) {').replace(APPLY, APPLY + ' }'),
                     READ.replace(GUARD, '').replace(FILL, 'if (values != null)'),
                     READ.replace('LoadValues(', 'LoadValues /* { */ (\n').replace('==', ' ==\n')):
            with self.subTest(read=read):
                self.check(service(CHAIN, SNAPSHOT.replace(READ, read)))

    def test_unreachable_or_fake_apply(self):
        for fake in ('if (values == null) ' + APPLY, 'if (values == null) { ' + APPLY + ' }',
                     'if (canSave) ' + APPLY, 'if (values != null && canSave) { ' + APPLY + ' }',
                     'if (values != null) { return false; ' + APPLY + ' }',
                     'return false; ' + APPLY, 'throw new Exception(); ' + APPLY,
                     'goto End; ' + APPLY + ' End:', 'void NeverCalled() { ' + APPLY + ' }',
                     'Action f = () => { ' + APPLY + ' };', '/* ' + APPLY + ' */',
                     'var sample = @"' + APPLY + '";', 'var s = "' + APPLY + '";',
                     '\n#if false\n' + APPLY + '\n#endif\n', APPLY + APPLY,
                     'ApplyValues(other, values);', 'ApplyValues(config, defaults);',
                     'values = null; ' + APPLY, 'config = new AppConfig(); ' + APPLY):
            with self.subTest(fake=fake):
                self.check(service(CHAIN, SNAPSHOT.replace(APPLY, fake)), '加载路径未调用 ApplyValues')

    def test_unknown_structure_fails_closed(self):
        source = service(CHAIN)
        cases = {
            'no guard': source.replace(GUARD, ''),
            'wrong guard': source.replace(GUARD, 'if (values != null) return false;'),
            'wrong source': source.replace('LoadValues(path', 'OtherValues(path'),
            'unused values': source.replace('var values =', 'var unrelated ='),
            'wrong input': source.replace('out _, permitted', 'out _, true'),
            'discard result': source.replace(APPLY, APPLY + ' config = new AppConfig();'),
            'out overwrite': source.replace(APPLY, APPLY + ' Reset(out config);'),
            'shadow apply': source.replace(APPLY, APPLY + ' void ApplyValues(AppConfig c, object v) {}'),
            'catch only': source.replace(APPLY, '').replace('return Failure', APPLY + ' return Failure'),
            'nested type': source.replace(SNAPSHOT, 'class Other {\n' + SNAPSHOT + '}'),
            'sibling type': source.replace(SNAPSHOT, '') + 'class Other {\n' + SNAPSHOT + '}',
            'dead snapshot': source.replace(CHAIN, 'if (false) { ' + CHAIN + ' } throw new Exception();'),
            'second snapshot': source.replace(CHAIN, 'LoadSnapshot(out config, permitted); ' + CHAIN),
            'catch snapshot': source.replace(CHAIN, 'try { throw new Exception(); } catch { ' + CHAIN + ' }'),
            'missing brace': source.rstrip()[:-1],
        }
        for case, bad in cases.items():
            with self.subTest(case=case):
                self.check(bad, '加载路径未调用 ApplyValues')

    def test_apply_receiver_and_snapshot_tail(self):
        tail = '''if (changed && canSave && !SaveDocument(path, BuildDocument(values), original))
                      Failure("fill");
                  if (canSave) _snapshots.Add(config, Capture(config));'''
        for call in (APPLY, 'ConfigService.' + APPLY, 'global::Auto7z_WPF.Services.ConfigService.' + APPLY,
                     'if (values != null) { ' + APPLY + ' }'):
            with self.subTest(call=call):
                source = service(CHAIN, SNAPSHOT.replace(APPLY, call + '\n' + tail))
                self.check('namespace Auto7z_WPF.Services {\n' + source + '}')
        instance = service(DIRECT).replace('private static void ApplyValues', 'private void ApplyValues')
        self.check(instance.replace(APPLY, 'this.' + APPLY))
        self.check(instance.replace(APPLY, 'ConfigService.' + APPLY), '加载路径未调用 ApplyValues')
        self.check(service(DIRECT).replace(APPLY, 'this.' + APPLY), '加载路径未调用 ApplyValues')

    def test_apply_binding_and_output_identity(self):
        shadow = 'void ApplyValues<T>(AppConfig x, T y) {}'
        reset = '(config) = new AppConfig();'
        cases = {
            'shadow_generic': APPLY + shadow,
            'reset_parens': APPLY + reset,
            'nested reset': APPLY + ' (( /* left */ config )) = new AppConfig();',
            'deconstruct': APPLY + ' (config, canSave) = (new AppConfig(), canSave);',
            'alias': APPLY + ' ref AppConfig other = ref (config); other = new AppConfig();',
            'ref': APPLY + ' Reset(ref (config));',
            'after block': 'if (values != null) { ' + APPLY + ' } ' + reset,
            'delegate': 'Action<AppConfig, object> ApplyValues = (x, y) => {}; ' + APPLY,
            'wrong class': 'Other.' + APPLY,
        }
        for case, replacement in cases.items():
            with self.subTest(case=case):
                self.check(service(CHAIN, SNAPSHOT.replace(APPLY, replacement)),
                           '加载路径未调用 ApplyValues 或结构无法确认，请人工复核')
        self.check(service(DIRECT, SNAPSHOT.replace('return canSave;', 'return canSave; ' + shadow)),
                   '加载路径未调用 ApplyValues')
        inline = 'config = new AppConfig(); ' + READ.replace('out _, permitted', 'out _')
        self.check(service(inline.replace(APPLY, APPLY + reset), snapshot=''), '加载路径未调用 ApplyValues')

    def test_plain_apply_declaration(self):
        source = service(CHAIN)
        head = 'private static void ApplyValues'
        for prefix in ('// [Conditional("IGNORED")]\n', 'private const string Tag = "[Gate]"; ',
                       '[System.Diagnostics.Conditional("OTHER")] private static void Other() {}\n'):
            with self.subTest(prefix=prefix):
                self.check(source.replace(head, prefix + 'private /* ] */ static\n void ApplyValues'))
        # ApplyValues 也可以是类中的首个成员。
        before, apply = source.split(head)
        self.check(before.replace('{\n', '{\n' + head + apply.removesuffix('}\n'), 1) + '}\n')

    def test_apply_declaration_requires_review(self):
        head = 'private static void ApplyValues'
        source = ('using System.Diagnostics;\nusing Gate = System.Diagnostics.ConditionalAttribute;\n'
                  + service(CHAIN))
        for prefix in ('[System.Diagnostics.Conditional("T110_DISABLED")]', '[Conditional("SYM")]',
                       '[method: global::System.Diagnostics.ConditionalAttribute (\n @"SYM" )]',
                       '[Gate(/* ] */ "SYM")] // ; }\n', '[Conditional("SYM")]\n[DebuggerStepThrough]',
                       '[DebuggerStepThrough, Gate("SYM")]', '[DebuggerStepThrough]', '[Unknown]', 'new',
                       '// comment\u2028[Gate("SYM")]', '#region methods\u0085[Gate("SYM")]\n#endregion',
                       # 非法或不完整的特性参数也不能静默通过，不作为可编译变异计分。
                       "[Conditional('X')]", '[Conditional("")]', '[]'):
            with self.subTest(prefix=prefix):
                self.check(source.replace(head, prefix + '\n /* ; } */ ' + head),
                           'ApplyValues 声明前有特性或未知修饰')
        instance = source.replace(head, '[Gate("SYM")] private void ApplyValues')
        self.check(instance.replace(APPLY, 'this.' + APPLY), 'ApplyValues 声明前有特性或未知修饰')

    def test_key_drift(self):
        source = service(DIRECT)
        for old, new in [('new ConfigKey("Key0", false),', ''), ('"Key1"', '"Key2"'),
                         ('GetValue(values, "Key3"', 'GetValue(values, "Wrong"'),
                         ('Set(values, "Key4", config.Key4);', '')]:
            with self.subTest(old=old):
                self.check(source.replace(old, new, 1), '同序且各有 19 个唯一键')

    def test_property_mapping_and_missing_property(self):
        source = service(DIRECT)
        for old, new in [('config.Key5);', 'config.Key6);'), ('config.Key5 =', 'config.Key6 =')]:
            with self.subTest(old=old):
                self.check(source.replace(old, new), '键名与 AppConfig 属性不符')
        self.check(source, '持久化属性与键表不符', PROPS.split('\n', 1)[1])


if __name__ == '__main__':
    unittest.main(verbosity=2)
