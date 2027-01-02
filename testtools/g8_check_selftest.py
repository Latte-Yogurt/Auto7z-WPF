# -*- coding: utf-8 -*-
"""在同一份源码副本上自测 G8 锁静态断言。只读文件，所有反例仅修改内存字符串。"""
import ast
import re
import unittest
from pathlib import Path


def lock_checks():
    # 不导入驱动，不执行其顶层代码、main 或探针。只提取受审的静态函数。
    checker = Path(__file__).with_name('g8_check.py')
    tree = ast.parse(checker.read_bytes(), filename=str(checker))
    names = {'extract_method', '_lock_code', '_lock_method', 'writes_process_start', 'reads_legacy_lock'}
    functions = [n for n in tree.body if isinstance(n, ast.FunctionDef) and n.name in names]
    if len(functions) != len(names) or {n.name for n in functions} != names or any(n.decorator_list for n in functions):
        raise AssertionError('G8 静态入口已变更，需复核')
    scope = {'re': re, '__builtins__': {'all': all, 'len': len, 'set': set, 'zip': zip}}
    exec(compile(ast.Module(body=functions, type_ignores=[]), str(checker), 'exec'), scope)
    return scope


class LockGuardTests(unittest.TestCase):
    WRITE = 'private static bool TryCreateLock('
    START = 'private static string GetCurrentProcessStartTimeUtc('
    SNAPSHOT = 'public JobLockSnapshot('
    ALIVE = 'private static bool? IsSameProcessAlive('

    @classmethod
    def setUpClass(cls):
        root = Path(__file__).resolve().parents[1]
        state = root / 'Auto7z_WPF' / 'Auto7z_WPF' / 'Services' / 'TaskStateService.cs'
        cls.source = state.read_text(encoding='utf-8-sig')
        cls.checks = lock_checks()
        # 正控失败时不允许用“所有反例均为 False”报告通过。
        for name in ('writes_process_start', 'reads_legacy_lock'):
            if cls.checks[name](cls.source) is not True:
                raise AssertionError(name + ' 未通过实际源码正控')

    def changed(self, signature, old, new):
        method = self.checks['extract_method'](self.source, signature)
        self.assertIsNotNone(method)
        self.assertEqual(self.source.count(method), 1)
        self.assertEqual(method.count(old), 1, old)
        self.assertNotEqual(old, new)
        return self.source.replace(method, method.replace(old, new))

    def reject(self, signature, cases):
        guard = 'writes_process_start' if signature in (self.WRITE, self.START) else 'reads_legacy_lock'
        for label, old, new in cases:
            with self.subTest(case=label):
                self.assertIs(self.checks[guard](self.changed(signature, old, new)), False)

    def test_writer_equivalent_spelling(self):
        method = self.checks['extract_method'](self.source, self.WRITE)
        renamed = re.sub(r'\b(lines|fs|writer|line|processStart|handle|path)\b', r'local_\1', method)
        renamed = renamed.replace('string local_processStart', 'var local_processStart').replace('new[]', 'new string[]')
        renamed = renamed.replace('foreach (string', 'foreach (var')
        renamed = renamed.replace('local_writer.WriteLine(local_line);', '{ local_writer.WriteLine(local_line); }')
        renamed = renamed.replace('4096, FileOptions', '8192, /* } */ FileOptions')
        self.assertNotEqual(renamed, method)
        self.assertIs(self.checks['writes_process_start'](self.source.replace(method, renamed)), True)

    def test_utc_source_and_four_slots(self):
        self.reject(self.START, [
            ('local time', 'StartTime.ToUniversalTime()', 'StartTime'),
            ('not the start', 'process.StartTime', 'DateTime.UtcNow'),
            ('wrong UTC format', '"o"', '"s"'),
            ('fake return', 'return process.StartTime', 'return string.Empty; return process.StartTime'),
        ])
        task = 'DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)'
        pid = 'process.Id.ToString(CultureInfo.InvariantCulture)'
        job = 'Guid.NewGuid().ToString("N")'
        self.reject(self.WRITE, [
            ('no empty guard', 'if (string.IsNullOrEmpty(processStart)) return false;', ''),
            ('missing fourth', task + ', processStart', task),
            ('reversed times', task + ', processStart', 'processStart, ' + task),
            ('reversed PID and job', job + ', ' + pid, pid + ', ' + job),
            ('wrong PID', pid, '"123"'),
            ('local task time', 'DateTime.UtcNow', 'DateTime.Now'),
            ('extra slot', ', processStart };', ', processStart, processStart };'),
            ('replaced array', 'string path = LockFilePath;', 'lines = new string[3]; string path = LockFilePath;'),
        ])

    def test_protected_creation(self):
        for field, bad in [('LockFileName = "job.lock"', 'LockFileName = "other.lock"'),
                           ('_utf8NoBom = new UTF8Encoding(false)', '_utf8NoBom = new UTF8Encoding(true)')]:
            with self.subTest(field=field):
                self.assertEqual(self.source.count(field), 1)
                self.assertIs(self.checks['writes_process_start'](self.source.replace(field, bad)), False)
        self.reject(self.WRITE, [
            ('different file', 'new FileStream(path,', 'new FileStream(other,'),
            ('boundary reversed', 'if (!FileSystemHelper.', 'if (FileSystemHelper.'),
            ('other boundary', 'path, AppPaths.DataDirectory', 'path, otherRoot'),
            ('not exclusive', 'FileMode.CreateNew', 'FileMode.Create'),
            ('no delete', ' | FileSystemRights.Delete', ''),
            ('sharing', 'FileShare.None', 'FileShare.Read'),
            ('writer stream', 'new StreamWriter(fs,', 'new StreamWriter(other,'),
            ('leaveOpen false', '1024, true', '1024, false'),
            ('not original handle', 'handle = fs.SafeFileHandle', 'handle = other.SafeFileHandle'),
        ])

    def test_write_and_rollback(self):
        write = 'writer.WriteLine(line);'
        self.reject(self.WRITE, [
            ('different array', 'line in lines', 'line in other'),
            ('wrong writer', write, 'other.WriteLine(line);'),
            ('wrong item', write, 'writer.WriteLine(lines[0]);'),
            ('skip a line', write, 'if (line != processStart) ' + write),
            ('no write', write, ';'),
            ('extra write', write, '{ ' + write + write + ' }'),
            ('no writer flush', 'writer.Flush();', ''),
            ('no durable flush', 'fs.Flush(true);', 'fs.Flush();'),
            ('other flush', 'fs.Flush(true);', 'other.Flush(true);'),
            ('no deletion', 'byte remove = 1;', 'byte remove = 0;'),
            ('other handle', 'SetFileInformationByHandle(handle,', 'SetFileInformationByHandle(other,'),
            ('by path', 'throw;', 'File.Delete(path); throw;'),
            ('swallow failure', 'throw;', ''),
            ('wrong snapshot', 'new JobLockSnapshot(lines)', 'new JobLockSnapshot(other)'),
        ])

    def test_no_decoys(self):
        write = 'writer.WriteLine(line);'
        self.reject(self.WRITE, [
            ('line comment', write, '; // ' + write),
            ('hidden extra write', write, write + ' // comment\u2028writer.WriteLine("extra");'),
            ('block comment', write, '/* ' + write + ' */ ;'),
            ('string', write, 'Log("' + write + '");'),
            ('verbatim string', write, 'Log(@"} ' + write + ' {");'),
            ('excluded code', write, '\n#if false\n' + write + '\n#endif\n;'),
        ])
        sink = self.checks['extract_method'](self.source, self.WRITE)
        self.assertIs(self.checks['writes_process_start'](self.source + sink), False)
        self.assertIs(self.checks['writes_process_start'](self.source.replace(sink, '/* ' + sink + ' */')), False)

    def test_old_unguarded_writer_rejected(self):
        sink = self.checks['extract_method'](self.source, self.WRITE)
        old = '''using (var fs = new FileStream(LockFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                 using (var writer = new StreamWriter(fs, _utf8NoBom)) {
                     foreach (string line in lines) writer.WriteLine(line);
                     writer.Flush();
                 }'''
        now = sink[sink.index('string path = LockFilePath;'):sink.index('owner = new JobLockSnapshot(lines);')]
        self.assertIs(self.checks['writes_process_start'](self.changed(self.WRITE, now, old)), False)

    def test_three_line_read_compatibility(self):
        # 旧 [job, pid, taskUtc] 没有第四槽；只检源码分支，不伪造产品执行结果。
        self.assertIs(self.checks['reads_legacy_lock'](self.source), True)
        self.reject(self.SNAPSHOT, [
            ('third used as fourth', 'lines[3].Trim()', 'lines[2].Trim()'),
            ('index past three', 'Length > 3', 'Length >= 3'),
            ('placeholder time', 'lines[3].Trim() : string.Empty', 'lines[3].Trim() : lines[2]'),
            ('wrong PID', '? lines[1] : null', '? lines[0] : null'),
            ('legacy full identity', 'Length == 4', 'Length >= 3'),
        ])
        self.reject('private static string ReadLockStartTime(', [
            ('probe wrong field', '?.ProcessStartTime', '?.JobStartedAt'),
        ])
        self.reject('private static JobLockSnapshot ReadJobLock(', [
            ('truncated read', 'File.ReadAllLines(LockFilePath, _utf8NoBom)', 'new string[3]'),
        ])
        self.reject(self.ALIVE, [
            ('missing fallback', 'if (legacy) return true;', '// if (legacy) return true;'),
            ('skip PID check', 'if (process.HasExited) return false;', ''),
            ('parse old as new', 'if (!legacy &&', 'if (legacy &&'),
            ('bad time authorizes recovery', 'out recorded)) return null;', 'out recorded)) return false;'),
            ('PID reuse accepted', 'return deltaSeconds <= 2.0;', 'return true;'),
        ])


if __name__ == '__main__':
    unittest.main()
