#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Lifecycle 环境归属定向回归。用 -v 或 TestEnvironment.test_rounds 逐项选择。

只提取相邻源码的定义，注入私有环境、纯内存路径、进程替身。不执行模块入口，
不改共享 os 模块，不启动产品，不在宿主文件系统建删测试目录。
"""
import ast
import os
import re
import stat
import sys
import time
import unittest
from pathlib import Path, PureWindowsPath
from types import SimpleNamespace
from unittest.mock import Mock


KEY = 'AUTO7Z_DATA_ROOT'
MISSING = object()


class Environment(dict):
    fault = None

    def __setitem__(self, key, value):
        if key == KEY and self.fault == 'before':
            raise OSError('before write')
        super().__setitem__(key, value)
        if key == KEY and self.fault == 'after':
            self.fault = None
            raise OSError('after write')

    def pop(self, key, default=None):
        if key == KEY and self.fault == 'pop':
            raise OSError('pop failed')
        return super().pop(key, default)


def fixture(old=MISSING, suite='synthetic'):
    env = Environment(TEMP=r'X:\private')
    if old is not MISSING:
        env[KEY] = old
    dirs = set()
    identities = {}
    removed = []

    class MemoryPath(PureWindowsPath):
        def resolve(self, strict=False):
            if strict and not self.exists():
                raise FileNotFoundError(str(self))
            return self

        def exists(self):
            return self in dirs

        is_dir = exists

        def lstat(self):
            if not self.exists():
                raise FileNotFoundError(str(self))
            return SimpleNamespace(st_mode=stat.S_IFDIR, st_file_attributes=0,
                                   st_dev=1, st_ino=identities.get(self, hash(self)))

        def mkdir(self, parents=False, exist_ok=False):
            if self.exists() and not exist_ok:
                raise FileExistsError(str(self))
            if parents:
                dirs.update(self.parents)
            if self.parent not in dirs:
                raise FileNotFoundError(str(self))
            dirs.add(self)

    def remove(path, **kwargs):
        root = MemoryPath(path)
        removed.append(root)
        dirs.difference_update({d for d in dirs if root == d or root in d.parents})

    temp = MemoryPath(env['TEMP'])
    dirs.update([temp, *temp.parents])
    src = Path(__file__).with_name('test_lifecycle.py')
    tree = ast.parse(src.read_text(encoding='utf-8'), filename=str(src))
    tree.body = [n for n in tree.body if isinstance(n, (ast.ClassDef, ast.FunctionDef))
                 or (isinstance(n, ast.Assign) and isinstance(n.targets[0], ast.Name)
                     and n.targets[0].id in {'DATA_ROOT_ENV', 'MARKER', '_ABSENT'})]
    fake_os = SimpleNamespace(environ=env, sep='\\', path=os.path)
    fs = SimpleNamespace(rmtree=Mock(side_effect=remove), which=lambda _: None)
    scope = dict(os=fake_os, shutil=fs, Path=MemoryPath, re=re, time=time, stat=stat, sys=sys,
                 subprocess=SimpleNamespace(TimeoutExpired=TimeoutError), __name__='synthetic')
    exec(compile(tree, str(src), 'exec'), scope)
    lc = scope['Lifecycle'](suite, verbose=False)
    return SimpleNamespace(lc=lc, env=env, fs=fs, dirs=dirs, removed=removed,
                           error=scope['LifecycleError'], scope=scope, identities=identities)


class TestEnvironment(unittest.TestCase):
    def setUp(self):
        self.original = dict(os.environ)

    def tearDown(self):
        self.assertTrue(self.original == dict(os.environ), '宿主环境变化')

    def test_rounds(self):
        for old in (MISSING, '', 'prior'):
            for scenario in ('normal', 'enter', 'body', 'cleanup', 'external', 'deleted'):
                with self.subTest(old='absent' if old is MISSING else old, scenario=scenario):
                    f = fixture(old)
                    lc = f.lc
                    expected = old
                    if scenario == 'enter':
                        lc._log = Mock(side_effect=ValueError('startup'))
                        with self.assertRaisesRegex(ValueError, 'startup'):
                            lc.__enter__()
                        self.assertFalse(f.removed)
                    elif scenario == 'body':
                        with self.assertRaisesRegex(ValueError, 'body'):
                            with lc:
                                raise ValueError('body')
                    elif scenario == 'cleanup':
                        lc.before_all()
                        f.fs.rmtree.side_effect = OSError('cleanup')
                        with self.assertRaisesRegex(OSError, 'cleanup'):
                            lc.after_all()
                        with self.assertRaises(f.error):
                            lc.before_all()
                    elif scenario == 'normal':
                        with lc:
                            lc.before_each('one')
                            self.assertEqual(f.env[KEY], str(lc.root))
                            lc.after_each()
                            self.assertEqual(f.env[KEY], str(lc.root))
                        self.assertFalse(lc.root.exists())
                    else:
                        lc.before_all()
                        if scenario == 'external':
                            expected = f.env[KEY] = 'external'
                        else:
                            expected = MISSING
                            del f.env[KEY]
                        with self.assertRaisesRegex(f.error, '归属'):
                            lc.after_all()
                    self.assertEqual(f.env.get(KEY, MISSING), expected)
                    calls = f.fs.rmtree.call_count
                    f.env[KEY] = str(lc.root)  # 结束后碰巧写回同值，不能再次认领
                    lc.after_all()
                    self.assertEqual(f.env[KEY], str(lc.root))
                    self.assertEqual(calls, f.fs.rmtree.call_count)

    def test_two_generations(self):
        f = fixture('construction')
        for old in ('first', ''):
            f.env[KEY] = old
            f.lc.before_all()
            with self.assertRaises(f.error):
                f.lc.before_all()
            f.lc.after_all()
            f.lc.after_all()
            self.assertEqual(f.env[KEY], old)
        self.assertEqual(f.removed, [f.lc.root, f.lc.root])

    def test_no_ownership(self):
        for existing, preset in ((True, True), (True, False), (False, True)):
            with self.subTest(existing=existing, preset=preset):
                f = fixture('prior')
                if existing:
                    f.lc.root.mkdir(parents=True)
                if preset:
                    f.env[KEY] = str(f.lc.root)
                before = (dict(f.env), set(f.dirs))
                f.lc.after_all()
                with self.assertRaises((FileExistsError, f.error)):
                    f.lc.before_all()
                f.lc.after_all()
                self.assertEqual(before, (f.env, f.dirs))
                self.assertFalse(f.removed)

    def test_missing_dependency(self):
        f = fixture('prior')
        before = (dict(f.env), set(f.dirs))
        with self.assertRaisesRegex(f.error, '依赖'):
            f.lc.before_all(['missing'])
        self.assertEqual(before, (f.env, f.dirs))
        self.assertFalse(f.removed)

    def test_install_errors(self):
        for fault in ('before', 'after'):
            with self.subTest(fault=fault):
                f = fixture('old')
                f.env.fault = fault
                with self.assertRaisesRegex(OSError, fault):
                    f.lc.before_all()
                f.lc.after_all()
                self.assertEqual(f.env[KEY], 'old')
                self.assertFalse(f.removed)
                with self.assertRaises(f.error):
                    f.lc.before_all()

    def test_restore_errors(self):
        for old, fault in (('prior', 'before'), (MISSING, 'pop')):
            with self.subTest(fault=fault):
                f = fixture(old)
                f.lc.before_all()
                f.env.fault = fault
                with self.assertRaises(OSError):
                    f.lc.after_all()
                f.env.fault = None
                f.lc.after_all()
                self.assertEqual(f.env[KEY], str(f.lc.root))
                with self.assertRaises(f.error):
                    f.lc.before_all()

    def test_keep(self):
        f = fixture('prior')
        f.env['AUTO7Z_TEST_KEEP'] = '1'
        with f.lc:
            self.assertEqual(f.env[KEY], str(f.lc.root))
        self.assertEqual(f.env[KEY], 'prior')
        self.assertTrue(f.lc.root.exists())
        f.lc.after_all()
        self.assertFalse(f.removed)
        with self.assertRaises((FileExistsError, f.error)):
            f.lc.before_all()

    def test_primary_exception(self):
        for explicit in (False, True):
            with self.subTest(explicit=explicit):
                f = fixture('prior')
                primary = ValueError('body')
                f.fs.rmtree.side_effect = OSError('cleanup')
                with self.assertRaises(ValueError) as caught:
                    if explicit:
                        f.lc.before_all()
                        try:
                            raise primary
                        finally:
                            f.lc.after_all()
                    else:
                        with f.lc:
                            raise primary
                self.assertIs(caught.exception, primary)
                self.assertIn('cleanup', ' '.join(primary.__notes__))
                self.assertEqual(f.env[KEY], 'prior')

    def test_startup_conflict(self):
        f = fixture('old')
        def change(_):
            f.env[KEY] = 'external'
            raise ValueError('startup')
        f.lc._log = change
        with self.assertRaises(ValueError) as caught:
            f.lc.before_all()
        self.assertIn('归属', ' '.join(caught.exception.__notes__))
        self.assertEqual(f.env[KEY], 'external')
        self.assertFalse(f.removed)

    def test_cleanup_faults(self):
        for source in ('case', 'guard', 'process'):
            with self.subTest(source=source):
                f = fixture('old')
                f.lc.before_all()
                fail = Mock(side_effect=OSError(source))
                if source == 'case':
                    f.lc.after_each = fail
                elif source == 'guard':
                    f.scope['_assert_safe'] = fail
                else:
                    f.lc.track_process(SimpleNamespace(poll=fail))
                with self.assertRaisesRegex(OSError, source):
                    f.lc.after_all()
                self.assertEqual(f.env[KEY], 'old')
                with self.assertRaises(f.error):
                    f.lc.before_all()

    def test_combined_failure(self):
        f = fixture('old')
        f.lc.before_all()
        f.fs.rmtree.side_effect = OSError('cleanup')
        f.env.fault = 'before'
        with self.assertRaisesRegex(OSError, 'cleanup') as caught:
            f.lc.after_all()
        self.assertIn('before write', ' '.join(caught.exception.__notes__))
        self.assertEqual(f.env[KEY], str(f.lc.root))

    def test_startup_rollback_failure(self):
        f = fixture()
        f.env.fault = 'pop'
        f.lc._log = Mock(side_effect=ValueError('startup'))
        with self.assertRaisesRegex(ValueError, 'startup') as caught:
            f.lc.__enter__()
        self.assertIn('pop failed', ' '.join(caught.exception.__notes__))
        self.assertFalse(f.removed)
        with self.assertRaises(f.error):
            f.lc.before_all()

    def test_replaced_directory(self):
        f = fixture('old')
        f.lc.before_all()
        f.scope['_directory_id'] = lambda path: (2, 0)
        with self.assertRaisesRegex(f.error, '身份'):
            f.lc.after_all()
        self.assertFalse(f.removed)
        self.assertEqual(f.env[KEY], 'old')

    def test_owned_cleanup_failure(self):
        f = fixture('old')
        f.lc.before_all()
        f.lc.own(f.lc.before_each('test'))
        f.fs.rmtree.side_effect = OSError('owned')
        with self.assertRaisesRegex(OSError, 'owned'):
            f.lc.after_all(keep=True)
        self.assertEqual(f.env[KEY], 'old')
        self.assertEqual(f.fs.rmtree.call_count, 1)
        with self.assertRaises(f.error):
            f.lc.before_all()

    def test_latest_snapshot(self):
        f = fixture('old')
        prepare = f.lc._new_root
        def create():
            prepare()
            f.env[KEY] = 'latest'
        f.lc._new_root = create
        with f.lc:
            child = dict(f.env)
            child[KEY] = 'child-only'
            self.assertEqual(f.env[KEY], str(f.lc.root))
        self.assertEqual(f.env[KEY], 'latest')

    def test_bad_suite(self):
        for name in (None, '..', 'a/b', r'..\else', 'a.', r'X:\redirect'):
            with self.subTest(name=name):
                f = fixture('old', name)
                with self.assertRaises(f.error):
                    f.lc.before_all()
                self.assertEqual(f.env[KEY], 'old')
                self.assertFalse(f.removed)


class TestFailureSealing(unittest.TestCase):
    """R3 回归：失败后封存，不重放同一清理且仍保留进程观察。"""

    def test_after_each_then_after_all_keep_does_not_replay(self):
        f = fixture('old')
        f.lc.before_all()
        case = f.lc.before_each('caller')
        f.lc.own(case)
        f.fs.rmtree.side_effect = PermissionError('still locked')
        with self.assertRaisesRegex(PermissionError, 'still locked'):
            try:
                f.lc.after_each()
            finally:
                f.lc.after_all(keep=True)
        self.assertEqual(f.fs.rmtree.call_count, 1)
        self.assertEqual(f.lc._phase, 'failed')
        self.assertEqual(f.env[KEY], 'old')

    def test_terminal_failure_rejects_replay_after_all(self):
        f = fixture('old')
        f.lc.before_all()
        f.lc.before_each('caller')
        f.fs.rmtree.side_effect = OSError('case unknown')
        with self.assertRaisesRegex(OSError, 'case unknown'):
            f.lc.after_all(keep=True)
        calls = f.fs.rmtree.call_count
        f.fs.rmtree.side_effect = None
        f.lc.after_each()
        f.lc.after_all(keep=True)
        self.assertEqual(f.fs.rmtree.call_count, calls)
        self.assertEqual(f.lc._phase, 'failed')
        self.assertEqual(f.env[KEY], 'old')

    def test_failed_case_still_observes_registered_process(self):
        f = fixture('old')
        f.lc.before_all()
        f.lc.before_each('caller')
        poll = Mock(return_value=0)
        f.lc.track_process(SimpleNamespace(poll=poll))
        f.fs.rmtree.side_effect = OSError('case unknown')
        with self.assertRaisesRegex(OSError, 'case unknown'):
            f.lc.after_all(keep=True)
        self.assertEqual(poll.call_count, 1)
        self.assertEqual(len(f.lc._process_observations), 1)
        self.assertEqual(f.env[KEY], 'old')

    def test_poll_failure_is_observed_and_not_retried(self):
        f = fixture('old')
        f.lc.before_all()
        poll = Mock(side_effect=OSError('poll unavailable'))
        f.lc.track_process(SimpleNamespace(poll=poll))
        with self.assertRaisesRegex(OSError, 'poll unavailable'):
            f.lc.after_all(keep=True)
        f.lc.after_all(keep=True)
        self.assertEqual(poll.call_count, 1)
        self.assertEqual(f.lc._process_observations[0]['error'], poll.side_effect)
        self.assertEqual(f.env[KEY], 'old')

    def test_running_process_uses_one_observation_snapshot(self):
        f = fixture('old')
        f.lc.before_all()
        proc = SimpleNamespace(poll=Mock(return_value=None), terminate=Mock(),
                               wait=Mock())
        f.lc.track_process(proc)
        f.lc.after_all(keep=True)
        self.assertEqual(proc.poll.call_count, 1)
        proc.terminate.assert_called_once_with()
        proc.wait.assert_called_once_with(timeout=5)
        self.assertIsNone(f.lc._process_observations[0]['status'])
        self.assertEqual(f.env[KEY], 'old')

    def test_failure_preserves_external_environment_rewrite(self):
        f = fixture('old')
        f.lc.before_all()
        f.lc.before_each('caller')
        f.env[KEY] = 'external'
        f.fs.rmtree.side_effect = OSError('case unknown')
        with self.assertRaisesRegex(OSError, 'case unknown'):
            f.lc.after_all(keep=True)
        self.assertEqual(f.env[KEY], 'external')
        self.assertEqual(f.lc._phase, 'failed')
        self.assertEqual(f.fs.rmtree.call_count, 1)


class Process:
    """同 PID 不同实例，wait 可使本实例或下一实例退出。"""
    pid = 7

    def __init__(self, status=None):
        self.status = status
        self.events = []
        self.finish = None

    def poll(self):
        self.events.append('poll')
        if isinstance(self.status, BaseException):
            raise self.status
        return self.status

    def terminate(self):
        self.events.append(('terminate', self.status))

    def wait(self, timeout):
        self.events.append(('wait', timeout))
        if self.finish:
            self.finish()
        self.status = 0
        return 0

    def kill(self):
        self.events.append('kill')


class TestFinalization(unittest.TestCase):
    def test_denied_descendant_is_not_revisited(self):
        from itertools import product
        for keep, explicit, persistent, replace in product((False, True), repeat=4):
            with self.subTest(keep=keep, explicit=explicit, persistent=persistent, replace=replace):
                f = fixture('')
                lc = f.lc
                lc.before_all()
                child = lc.before_each('locked')
                lc.own(child)
                identity = child.lstat().st_ino
                denied = PermissionError('locked')
                remove = f.fs.rmtree.side_effect
                attempts = []

                def reject(path):
                    target = type(child)(path)
                    attempts.append(target)
                    if child == target or target in child.parents:
                        if len(attempts) == 1 or persistent:
                            if replace:
                                f.identities[child] = identity + 1
                            raise denied
                    remove(path)

                f.fs.rmtree.side_effect = reject
                with self.assertRaises(PermissionError) as caught:
                    try:
                        if explicit:
                            lc.after_each()
                    finally:
                        lc.after_all(keep=keep)
                lc.after_each()
                lc.after_all(keep=not keep)
                self.assertIs(caught.exception, denied)
                self.assertEqual(f.env[KEY], '')
                self.assertEqual(lc._phase, 'failed')
                self.assertTrue(lc.root.exists() and child.exists())
                self.assertEqual(attempts, [child])
                self.assertEqual(child.lstat().st_ino, identity + int(replace))
                with self.assertRaises(f.error):
                    lc.before_all()

    def test_case_or_poll_error_only_observes(self):
        for source in ('case', 'explicit', 'first', 'last', 'mixed', 'closed'):
            with self.subTest(source=source):
                f = fixture('old')
                lc = f.lc
                lc.before_all()
                first, last = OSError('first'), OSError('last')
                if source in ('case', 'explicit'):
                    lc.before_each('locked')
                    f.fs.rmtree.side_effect = first
                a = Process(first if source in ('first', 'mixed', 'closed') else 0)
                b = Process(8 if source == 'closed' else None)
                c = Process(0)
                d = Process(last if source in ('last', 'mixed') else 1)
                for proc in (a, b, c, d):
                    lc.track_process(proc)
                with self.assertRaises(OSError) as caught:
                    try:
                        if source == 'explicit':
                            lc.after_each()
                    finally:
                        lc.after_all()
                lc.after_all()
                self.assertIs(caught.exception, last if source == 'last' else first)
                self.assertEqual(f.env[KEY], 'old')
                self.assertEqual([p.events for p in (a, b, c, d)], [['poll']] * 4)
                rows = lc._process_observations
                self.assertEqual([r['process'] for r in rows], [a, b, c, d])
                self.assertTrue(lc.root.exists())
                if source != 'closed':
                    self.assertTrue(rows[1].get('pending'))
                if source == 'mixed':
                    self.assertIs(rows[0]['error'], first)
                    self.assertIs(rows[-1]['error'], last)
                    self.assertIn('进程只读观察', ' '.join(first.__notes__))

    def test_wait_error_stops_following_actions(self):
        f = fixture('old')
        f.lc.before_all()
        a, b = Process(), Process()
        a.finish = Mock(side_effect=OSError('wait'))
        for p in (a, b):
            f.lc.track_process(p)
        with self.assertRaisesRegex(OSError, 'wait'):
            f.lc.after_all()
        self.assertEqual(b.events, ['poll'])
        self.assertTrue(f.lc.root.exists())
        self.assertEqual(f.env[KEY], 'old')

    def test_duplicate_instance_and_wait_changes(self):
        for outcome in ('live', 'exited', 'unknown'):
            with self.subTest(outcome=outcome):
                f = fixture('old')
                f.lc.before_all()
                a, b = Process(), Process()
                a.finish = lambda: setattr(b, 'status', {'live': None, 'exited': 0,
                                                         'unknown': OSError('recheck')}[outcome])
                for proc in (a, b, a):
                    self.assertIs(f.lc.track_process(proc), proc)
                if outcome == 'unknown':
                    with self.assertRaisesRegex(OSError, 'recheck'):
                        f.lc.after_all()
                else:
                    f.lc.after_all()
                f.lc.after_all()
                self.assertEqual(a.events, ['poll', ('terminate', None), ('wait', 5)])
                expected = [('terminate', None), ('wait', 5)] if outcome == 'live' else []
                self.assertEqual(b.events, ['poll', 'poll'] + expected)
                self.assertEqual(f.lc.root.exists(), outcome == 'unknown')
                self.assertEqual(f.env[KEY], 'old')

    def test_two_generations_with_process_and_timeout(self):
        f = fixture()
        for _ in range(2):
            proc = Process()
            def timeout_once():
                proc.finish = None
                raise TimeoutError()

            proc.finish = timeout_once
            with f.lc:
                f.lc.track_process(proc)
                f.lc.track_process(proc)
            self.assertEqual(proc.events, ['poll', ('terminate', None), ('wait', 5), 'kill', ('wait', 5)])
            self.assertEqual(len(f.lc._process_observations), 1)
            self.assertIs(f.lc._process_observations[0]['process'], proc)
            self.assertFalse(f.lc.root.exists())
            self.assertNotIn(KEY, f.env)

    def test_faulty_note_preserves_primary_and_chain(self):
        class BrokenNote(ValueError):
            def add_note(self, text):
                raise OSError('note refused')

        class BrokenRepr(OSError):
            def __repr__(self):
                raise ValueError('repr refused')

        for mode in ('invalid', 'override', 'repr', 'normal'):
            with self.subTest(mode=mode):
                f = fixture('old')
                sent = BrokenNote('body') if mode == 'override' else ValueError('body')
                if mode == 'invalid':
                    sent.__notes__ = 'invalid'
                cause, context = KeyError(), LookupError()
                fault = BrokenRepr() if mode == 'repr' else OSError('poll refused')
                with self.assertRaises(Exception) as caught:
                    try:
                        raise context
                    except LookupError:
                        with f.lc:
                            f.lc.track_process(Process(fault))
                            raise sent from cause
                self.assertIs(caught.exception, sent)
                self.assertIs(sent.__cause__, cause)
                self.assertIs(sent.__context__, context)
                self.assertIs(f.lc._diagnostics[0][1], fault)
                self.assertEqual(f.env[KEY], 'old')
                if mode == 'normal':
                    self.assertIn('poll refused', ' '.join(sent.__notes__))
                else:
                    self.assertEqual(f.lc._diagnostics[-1][0], '异常附注')

    def test_bad_note_during_startup_or_combined_cleanup(self):
        for startup in (False, True):
            with self.subTest(startup=startup):
                f = fixture()
                first = ValueError('first')
                first.__notes__ = 1
                f.env.fault = 'pop'
                with self.assertRaises(Exception) as caught:
                    if startup:
                        f.lc._log = Mock(side_effect=first)
                        f.lc.before_all()
                    else:
                        f.lc.before_all()
                        f.lc.track_process(Process(first))
                        f.lc.after_all()
                self.assertIs(caught.exception, first)
                self.assertTrue(any(str(e) == 'pop failed' for _, e in f.lc._diagnostics))
                f.env.fault = None
                f.lc.after_all()
                self.assertTrue(f.lc.root.exists())
                self.assertEqual(f.lc._phase, 'failed')


if __name__ == '__main__':
    unittest.main()
