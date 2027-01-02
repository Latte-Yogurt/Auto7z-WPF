#!/usr/bin/env python3
"""Independent Windows gate for taskstatetmp_probe, NOT the original C# suite.

Use a reviewed, freshly built private project copy (no .git, no portable data).
Run python -I -B -S <copy>/testtools/run_taskstatetmp.py --work <new sibling>
--config Debug,Release --only replace,move,occupied,empty,done to review the
plan. Only after authorization, repeat with --approve <printed SHA256>.
The work tree is never reused. Preserve binaries, ledger and raw logs there.
"""
import argparse
import ctypes as ct
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import time


EXPECTED = {'replace': 10, 'move': 4, 'occupied': 10, 'empty': 22, 'done': 22}
CONFIGS = ('Debug', 'Release')
CSC = Path(r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe')
PROBE = 'taskstatetmp_probe'
EPOCH = 116444736000000000

# T15-P05 wording contract. Keep the raw log/console text and test both streams;
# an exit code or retained file alone is not evidence for this semantic claim.
# 只认完整警告和同一条路径。manifest_count 统计本次新写入，不统计遗留的同名文件。
CANCELLATION_CLAIMS = (
    '校验值计算被取消；压缩产物已完整保留，未生成新校验清单。若有同名文件，未作处理：{0}',
    '校驗值計算已取消；壓縮產物已完整保留，未產生新校驗清單。若有同名檔案，未作處理：{0}',
    'Checksum calculation was cancelled. The archive was kept. No new manifest was written; '
    'any existing file at this path was left alone: {0}',
)


def cancellation_wording_ok(outcome, cancelled, log_text, console_text,
                            archive_count, manifest_count, *, stderr='', previous_unchanged=True):
    """Console.Out 和警告日志缺一不可；stderr 不能补齐 stdout 上缺失的声明。"""
    if (not isinstance(outcome, str) or cancelled is not True or previous_unchanged is not True
            or not isinstance(stderr, str)
            or not all(isinstance(s, str) and s.strip() for s in (log_text, console_text))):
        return False
    if type(manifest_count) is not int or manifest_count != 0 or type(archive_count) is not int or archive_count < 0:
        return False
    kept = ('完整保留', '完整性已确认', '完整性已確認', 'archive was kept intact',
            'archive itself is intact and was kept', 'archive was kept')
    if outcome.lower() in ('failed', 'unknown'):
        return not any(claim in text.lower() for text in (log_text, console_text, stderr) for claim in kept)
    if outcome.lower() != 'success' or not archive_count or stderr:
        return False
    conflicts = ('已生成新校验清单', '已產生新校驗清單', '已覆盖同名文件', '已覆寫同名檔案',
                 'a new manifest was written', 'existing file at this path was overwritten')
    if any(claim in text.lower() for text in (log_text, console_text) for claim in conflicts):
        return False

    def warnings(text, log):
        found = []
        for line in text.splitlines():
            if log:
                line = re.sub(r'^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \[WARNING\]：', '', line)
            if any(claim in line.lower() for claim in kept):
                found.append(line)
        return found

    messages = warnings(console_text, False)
    if len(messages) != 1 or warnings(log_text, True) != messages:
        return False
    return any(messages[0].startswith(prefix) and messages[0][len(prefix):].strip() not in ('', '{0}')
               for prefix in (claim.removesuffix('{0}') for claim in CANCELLATION_CLAIMS))


def wording_stream(evidence, name):
    key = name + 'RawPath'
    if key not in evidence:
        return evidence.get(name, '')  # 仅文案检查，不是重定向字节证据。
    raw_path = evidence[key]
    if not raw_path:
        raise ValueError('missing raw evidence: ' + key)
    # -I omits the script directory. Load only the adjacent shared decoder;
    # never guess the encoding of an issue log from the console entry point.
    raw = Path(raw_path).read_bytes()
    if name == 'log':
        return raw.decode('utf-8-sig', errors='strict')
    import importlib.util
    spec = importlib.util.spec_from_file_location('probe_output', Path(__file__).with_name('probe_output.py'))
    decoder = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(decoder)
    return decoder.decode_output(raw, evidence.get(name + 'Entry', 'cli'),
                                 evidence.get(name + 'Stream', 'stderr' if name == 'stderr' else 'stdout'))


def password_diagnostic_ok(integrity, archive_count):
    """A genuine password error is Unknown and retains the archive, not a path echo."""
    return integrity == 'Unknown' and type(archive_count) is int and archive_count > 0


def verifier_process_assertion(name, rc, uncertain, path, header_committed, observed_extra_tests):
    """Check F1's process-count contract using call identity/count, not rc alone."""
    normal_fast_path = (rc == 0 and not uncertain and
                        str(path).lower().endswith('.7z') and bool(header_committed))
    expected = 0 if normal_fast_path else 1
    return int(observed_extra_tests) == expected


def verify_evidence(evidence):
    """Consume a process observation, never substitute integrity or text for a count."""
    require(isinstance(evidence, dict) and all(type(evidence.get(k)) is t for k, t in (
        ('case', str), ('rc', int), ('uncertain', bool), ('path', str), ('headerCommitted', bool),
        ('sevenZipTestProcessCount', int))) and evidence['case'] and evidence['path'], 'bad verifier evidence')
    require(verifier_process_assertion(evidence['case'], evidence['rc'], evidence['uncertain'],
                                      evidence['path'], evidence['headerCommitted'],
                                      evidence['sevenZipTestProcessCount']), 'T15-P06 verifier process-count contract failed')
    if evidence['case'] == 'password-diagnostic':
        require(password_diagnostic_ok(evidence.get('integrity'), evidence.get('archiveCount')),
                'password failure must remain Unknown and retain the archive')


def verifier_self_test():
    control = verifier_process_assertion('normal', 0, False, 'x.7z', True, 0)
    head_mutation = verifier_process_assertion('normal-head-false', 0, False, 'x.7z', True, 1)
    bad_header = (verifier_process_assertion('bad-header', 0, False, 'x.7z', False, 1) and
                  not verifier_process_assertion('bad-header', 0, False, 'x.7z', False, 0))
    suspicious = (verifier_process_assertion('suspicious-exit', 0, True, 'x.7z', True, 1) and
                  not verifier_process_assertion('suspicious-exit', 0, True, 'x.7z', True, 0))
    print('CHECK|verifier_normal_fast_path_zero|%s' % ('PASS' if control else 'FAIL'))
    print('CHECK|verifier_header_constant_false_mutation|%s' % ('FAIL' if head_mutation else 'PASS'))
    print('CHECK|verifier_exceptional_header_full_test|%s' % ('PASS' if bad_header else 'FAIL'))
    print('CHECK|verifier_suspicious_exit_full_test|%s' % ('PASS' if suspicious else 'FAIL'))
    return 0 if (control and not head_mutation and bad_header and suspicious) else 1


def wording_self_test():
    """Independent literals; omission of a translation or a stream must go red."""
    samples = ('校验值计算被取消；压缩产物已完整保留，未生成新校验清单。若有同名文件，未作处理：x.sha256',
               '校驗值計算已取消；壓縮產物已完整保留，未產生新校驗清單。若有同名檔案，未作處理：x.sha256',
               'Checksum calculation was cancelled. The archive was kept. No new manifest was written; '
               'any existing file at this path was left alone: x.sha256')
    ok = cancellation_wording_ok
    clean = 'integrity=Unknown; 任务已取消'
    negative = all(ok(state, True, clean, clean, 1, 0) and
                   not ok(state, True, sample, clean, 1, 0) and not ok(state, True, clean, sample, 1, 0) and
                   not ok(state, True, clean, clean, 1, 0, stderr=sample) and
                   not ok(state, True, '', clean, 1, 0) and not ok(state, True, clean, '', 1, 0)
                   for sample in (*samples, 'archive itself is intact and was kept') for state in ('unknown', 'failed'))
    positive = all(ok('success', True, '2026-12-30 12:34:56 [WARNING]：' + s, s, 1, 0)
                   and ok('success', True, s, s, 2, 0, previous_unchanged=True) for s in samples)
    mutation = False
    for sample, absent, changed, untouched in zip(samples,
            ('未生成新校验清单', '未產生新校驗清單', 'No new manifest was written'),
            ('已生成新校验清单', '已產生新校驗清單', 'A new manifest was written'),
            ('未作处理', '未作處理', 'was left alone')):
        for bad in ('', absent, sample.replace(absent, changed), sample.replace(untouched, 'overwritten'),
                    sample.replace('x.sha256', ''), sample + '\n' + sample.replace(absent, changed)):
            mutation |= (ok('success', True, bad, sample, 1, 0) or ok('success', True, sample, bad, 1, 0)
                         or ok('success', True, bad, bad, 1, 0))
        mutation |= (ok('success', True, sample, sample, 1, 1) or ok('success', True, sample, sample, 0, 0)
                     or ok('success', True, sample, sample, 1, 0, previous_unchanged=False)
                     or ok('success', True, sample, '', 1, 0, stderr=sample)
                     or ok('success', False, sample, sample, 1, 0))
    print('CHECK|wording_failed_unknown_cancel|%s' % ('PASS' if negative else 'FAIL'))
    print('CHECK|wording_success_cancel_DL30|%s' % ('PASS' if positive else 'FAIL'))
    print('CHECK|wording_mutation_manifest_claim|%s' % ('FAIL' if mutation else 'PASS'))
    return 0 if (negative and positive and not mutation) else 1


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def selection(text, choices):
    items = text.split(',')
    require(len(items) == len(set(items)) and all(x in choices for x in items), 'invalid or duplicate selection')
    return items


def labels(mode, pid, live, dead):
    if mode == 'move':
        return ['move_throws_io', 'move_gate_released', 'move_preserves_directory', 'move_no_residue']
    if mode in ('replace', 'occupied'):
        return ['create', 'replace', 'flat_json', 'unchanged_returns_false', 'unchanged_bytes_mtimes',
                mode + '_throws_io', mode + '_gate_released',
                'replace_no_residue' if mode == 'replace' else 'denied_preserves_existing',
                'failure_bytes_mtimes', 'retry']
    prefix = 'TaskState.json.tmp.'
    names = ['Auto7z\\' + prefix + str(x) for x in (pid, live, 0, '0' + str(dead), '-1', '+1',
                                                  2147483648, 'abc', str(dead) + '.tmp', ' 1')]
    names += ['Auto7z\\nested\\' + prefix + str(dead), 'Auto7z\\Auto7z.json.tmp.' + str(dead), prefix + str(dead)]
    return ['cleanup_exists', 'cleanup_before_early_returns', 'closed_gate', 'dead_pid_removed', 'busy_preserved',
            'retry_after_release', 'directory_preserved'] + ['keep_' + x for x in names] + [
            'done_bytes_mtimes' if mode == 'done' else 'no_state_created', 'cleanup_gate_released']


def utc(ticks):
    seconds, part = divmod(ticks - EPOCH, 10000000)
    return time.strftime('%Y-%m-%dT%H:%M:%S', time.gmtime(seconds)) + f'.{part:07d}Z'


def judge(row, output, errors):
    mode, root, pid, live, dead = (row[k] for k in ('mode', 'root', 'pid', 'live', 'dead'))
    require(row['rc'] == 0 and not row['timeout'] and not errors, 'nonzero exit, stderr or timeout')
    require(min(pid, live, dead) > 0 and len({pid, live, dead}) == 3, 'bad PID controls')
    lines = output.decode('utf-8').splitlines()
    def exact(prefix, expected):
        require([x for x in lines if x.startswith(prefix)] == expected, 'bad ' + prefix)
    exact('PROCESS', [f"PROCESS|{pid}|{utc(row['born'])}|{row['exe']}|live={live}|dead={dead}"])
    exact('LOADED', ['LOADED|' + row['loaded']])
    exact('ISOLATED', [f'ISOLATED|portable=false|markers=absent|data={root}\\Auto7z|mode={mode}'])
    exact('GUARDS', ['GUARDS|first_call=True|live_veto=True|candidate_pid_dataflow=True|direct_second_checks=1|direct_second_result=True|live_recovery_second_checks=0|live_handle_open_delta=0'] if mode in ('empty', 'done') else [])
    if 'wording' in row:
        evidence = row['wording']
        require(isinstance(evidence, dict), 'bad wording evidence')
        console = wording_stream(evidence, 'console')
        stderr = ''
        if 'stderrRawPath' in evidence or 'stderr' in evidence:
            extra = dict(evidence, stderrEntry=evidence.get('consoleEntry', 'cli'), stderrStream='stderr')
            stderr = wording_stream(extra, 'stderr')
        require(evidence.get('consoleStream', 'stdout') == 'stdout' and
                cancellation_wording_ok(evidence.get('outcome', ''), evidence.get('cancelled'),
                                        wording_stream(evidence, 'log'), console,
                                        evidence.get('archiveCount'), evidence.get('manifestCount'), stderr=stderr,
                                        previous_unchanged=evidence.get('previousManifestUnchanged', True)),
                'T15-P05 wording contract failed')
    if 'verifier' in row:
        verify_evidence(row['verifier'])
    names = labels(mode, pid, live, dead)
    require(len(names) == len(set(names)) == EXPECTED[mode], 'bad static inventory')
    exact('CHECK', ['CHECK|' + x + '|PASS' for x in names])
    exact('TOTAL', [f'TOTAL={len(names)} FAIL=0'])
    require(lines[-1].startswith('TOTAL=') and not any(re.search(r'(?i)\b(?:skip(?:ped)?|not_executed|blocked_safe)\b', x) for x in lines), 'invalid completion')
    return len(names)


def reconcile(plan, rows):
    require(plan and [(r['config'], r['mode']) for r in rows] == plan, 'missing, reordered or duplicate case')
    for key in ('id', 'root', 'stdout', 'stderr', 'pid'):
        require(len({r[key] for r in rows}) == len(plan), 'reused ' + key)
    total = 0
    for r in rows:
        require(r['cleanup'] == 'clean' and r['before'] == r['after'] and r['before'][:2] == [r['pid'], r['born']], 'bad ledger')
        require(r['args'] == [r['exe'], r['product'], r['root'], r['mode'], str(r['live']), str(r['dead'])], 'bad invocation')
        require(r['id'] == r['config'] + '-' + r['mode'] and Path(r['root']).name == r['id'], 'bad case id')
        for key in ('stdout', 'stderr'):
            require(Path(r[key]).name == r['id'] + '.' + key + '.log' and digest(Path(r[key])) == r[key + '_hash'], 'wrong raw log')
        total += judge(r, Path(r['stdout']).read_bytes(), Path(r['stderr']).read_bytes())
    return total


def plain(p, directory=True):
    require(p.is_absolute() and re.fullmatch('[A-Za-z]:', p.drive) and '..' not in p.parts, 'not local: ' + str(p))
    for a in (*reversed(p.parents), p):
        s = a.lstat()
        require(not s.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT, 'redirect: ' + str(a))
        if a != p or directory:
            require(stat.S_ISDIR(s.st_mode), 'not directory: ' + str(a))
        else:
            # Windows services Framework csc via a WinSxS hard link. It is
            # read-only to this gate and never an eligible cleanup resource.
            require(stat.S_ISREG(s.st_mode) and (s.st_nlink == 1 or a == CSC), 'not plain file: ' + str(a))
    require(p.resolve(strict=True) == p, 'path mismatch: ' + str(p))
    return s.st_dev, s.st_ino


def absent(p):
    try:
        p.lstat()
    except FileNotFoundError:
        return True
    return False


def digest(p):
    plain(p, False)
    return hashlib.sha256(p.read_bytes()).hexdigest()


def stamp(p):
    h = digest(p)
    s = p.stat()
    return f'{p}|{s.st_mtime_ns // 100 + 621355968000000000}|{s.st_size}|{h.upper()}'


def copy_checked(src, dst, sha):
    plain(dst.parent)
    require(digest(src) == sha, 'source changed')
    with dst.open('xb') as f:
        f.write(src.read_bytes())
    require(digest(dst) == sha == digest(src), 'copy mismatch')


def identity(handle):
    # Keep the creation handle until the post-exit checks; PID alone is not identity.
    k = ct.WinDLL('kernel32', use_last_error=True)
    h = ct.c_void_p(handle)
    name, size = ct.create_unicode_buffer(32768), ct.c_ulong(32768)
    if not k.QueryFullProcessImageNameW(h, 0, name, ct.byref(size)):
        # Some Windows builds no longer expose the Win32 name after exit.
        # Query the native image on the original process object, never by PID.
        buffer = ct.create_string_buffer(65536)
        rc = ct.WinDLL('ntdll').NtQueryInformationProcess(h, 27, buffer, len(buffer), None)
        require(rc == 0, 'OS image unavailable: ' + hex(rc & 0xffffffff))
        address = ct.c_void_p.from_buffer(buffer, ct.sizeof(ct.c_void_p)).value
        length = ct.c_ushort.from_buffer(buffer).value
        require(address and ct.addressof(buffer) <= address <= ct.addressof(buffer) + len(buffer) - length, 'invalid OS name')
        native = ct.wstring_at(address, length // 2)
        drive = ct.create_unicode_buffer(32768)
        require(k.QueryDosDeviceW('C:', drive, len(drive)) and native.startswith(drive.value + '\\'), 'unknown native image')
        name.value = 'C:' + native[len(drive.value):]
    dates = [ct.c_ulonglong() for _ in range(4)]
    require(k.GetProcessTimes(h, *(ct.byref(x) for x in dates)), 'OS times unavailable')
    info = (ct.c_size_t * 6)()
    require(ct.WinDLL('ntdll').NtQueryInformationProcess(h, 0, info, ct.sizeof(info), None) == 0, 'OS parent unavailable')
    require(k.GetProcessId(h) == info[4] != 0, 'invalid process identity')
    return [info[4], dates[0].value, name.value, info[5]]


def dead_pid(pid):
    k = ct.WinDLL('kernel32', use_last_error=True)
    k.OpenProcess.restype = ct.c_void_p
    handle = k.OpenProcess(0x101000, False, pid)
    if not handle:
        require(ct.get_last_error() == 87, 'PID status unknown')
        return
    try:
        raise RuntimeError('compiler PID still present or reused')
    finally:
        k.CloseHandle(ct.c_void_p(handle))


class Gate:
    """BeforeAll/Each, Execute, AfterEach/All. No global sweep or inherited lock."""
    def __init__(self, work):
        self.work = work
        self.logs = work / 'logs'
        self.temp = work / 'temp'
        self.suite = self.temp / 'Auto7zTest_data' / 'taskstatetmp'
        self.env, self.dirs, self.events, self.rows = {}, {}, [], []
        self.mutex = self.lock = None
        self.driver = None

    def fresh(self, path):
        plain(path.parent)
        path.mkdir()
        self.dirs[path] = plain(path)
        require(not list(path.iterdir()), 'directory not empty')
        return path

    def verify(self):
        for p, key in self.dirs.items():
            require(plain(p) == key, 'directory replaced: ' + str(p))
        for key, (_, value) in self.env.items():
            require(os.environ.get(key) == value, 'environment conflict: ' + key)
        require(identity(-1) == self.driver, 'driver changed')

    def save(self, event):
        self.events.append(event)
        if self.logs in self.dirs:
            require(plain(self.logs) == self.dirs[self.logs], 'logs replaced')
            with (self.logs / f'{len(self.events):03d}.json').open('x', encoding='utf-8') as f:
                json.dump(event, f, ensure_ascii=False, indent=2)

    def __enter__(self):
        k = ct.WinDLL('kernel32', use_last_error=True)
        k.CreateMutexW.restype = ct.c_void_p
        require(not os.environ.get('AUTO7Z_RUN_LOCK_OWNER'), 'refuse inherited lock')
        handle = k.CreateMutexW(None, False, 'Global\\Auto7z_WPF_Isolated_TEST_CLEANUP_v1')
        require(handle, 'TEST/CLEANUP mutex unavailable')
        owned = False
        try:
            while True:
                status = k.WaitForSingleObject(ct.c_void_p(handle), 300000)
                if status == 258:  # WAIT_TIMEOUT: queue again, never count as a case failure
                    print('TEST/CLEANUP mutex busy; retrying after 300s', file=sys.stderr, flush=True)
                    continue
                owned = status in (0, 0x80)
                require(status == 0, 'TEST/CLEANUP mutex abandoned or wait failed')
                break
        except BaseException:
            if owned:
                k.ReleaseMutex(ct.c_void_p(handle))
            k.CloseHandle(ct.c_void_p(handle))
            raise
        self.mutex = ct.c_void_p(handle)
        try:
            self.driver = identity(-1)
            require(self.driver[0] == os.getpid() and Path(self.driver[2]) == Path(sys.executable), 'driver image')
            self.fresh(self.work)
            self.fresh(self.logs)
            self.fresh(self.temp)
            lockdir = self.fresh(self.temp / 'Auto7z-WPF_Test_temp')
            self.lock = (lockdir / '.run.lock').open('x', encoding='utf-8')
            json.dump(dict(kind='TEST', pid=os.getpid(), script=Path(__file__).name, started_at=time.time()), self.lock)
            self.lock.flush()
            self.lock_id = plain(Path(self.lock.name), False)
            self.fresh(self.suite.parent)
            self.fresh(self.suite)
            values = dict(TEMP=self.temp, TMP=self.temp, TMPDIR=self.temp, AUTO7Z_DATA_ROOT=self.suite,
                          AUTO7Z_NO_WATCHDOG='1', AUTO7Z_TEST_ROOT=self.work, AUTO7Z_SAFE_ROOT=self.work,
                          LOCALAPPDATA=self.fresh(self.temp / 'Local'), APPDATA=self.fresh(self.temp / 'Roaming'))
            for key, value in values.items():
                self.env[key] = (os.environ.get(key), str(value))
                os.environ[key] = str(value)
            self.verify()
            self.save(dict(driver=self.driver, python=digest(Path(sys.executable)), mutex='exclusive', temp=str(self.temp), suite=str(self.suite)))
            return self
        except BaseException:
            self.__exit__(*sys.exc_info())
            raise

    def __exit__(self, exc_type, exc, tb):
        if self.mutex is None:
            return
        conflicts = []
        try:
            for key, (old, ours) in reversed(self.env.items()):
                try:
                    if os.environ.get(key) != ours:
                        conflicts.append(key)
                        continue
                    if old is None:
                        os.environ.pop(key)
                    else:
                        os.environ[key] = old
                    require(os.environ.get(key) == old, key)
                except Exception as error:
                    conflicts.append(str(error))
            try:
                if self.lock is not None:
                    p = Path(self.lock.name)
                    self.lock.close()
                    require(plain(p.parent) == self.dirs[p.parent] and plain(p, False) == self.lock_id, 'lock changed')
                    p.unlink()
                    require(absent(p), 'lock cleanup failed')
            except Exception as error:
                conflicts.append(str(error))
            self.save(dict(error=repr(exc), restoration_conflicts=conflicts, cases=self.rows,
                           evidence='retain work tree; only verified case files and own lock removed'))
        finally:
            k = ct.WinDLL('kernel32')
            released = k.ReleaseMutex(self.mutex)
            k.CloseHandle(self.mutex)
            self.mutex = None
        if conflicts or not released:
            raise RuntimeError('restoration/lock failure: ' + repr(conflicts))

    def run(self, name, argv, cwd, env, seconds=45, row=None):
        import _winapi as win
        import msvcrt
        import subprocess
        require(re.fullmatch('[a-zA-Z0-9_-]+', name), 'invalid id')
        self.verify()
        plain(cwd)
        plain(Path(env['AUTO7Z_DATA_ROOT']))
        require(env['AUTO7Z_NO_WATCHDOG'] == '1' and env['TEMP'] == env['TMP'], 'child env')
        plain(Path(env['TEMP']))
        argv = list(map(str, argv))
        image = Path(argv[0])
        out, err = [self.logs / (name + '.' + suffix + '.log') for suffix in ('stdout', 'stderr')]
        if row is None:
            row = {}
        row.update(id=name, args=argv, start=time.time_ns(), rc=None, timeout=False, exe=str(image),
                   sha=digest(image), stdout=str(out), stderr=str(err), cwd=str(cwd), temp=env['TEMP'], data=env['AUTO7Z_DATA_ROOT'])
        hp = ht = None
        try:
            with out.open('xb') as stdout, err.open('xb') as stderr, open(os.devnull, 'rb') as stdin:
                info = subprocess.STARTUPINFO()
                handles = [msvcrt.get_osfhandle(x.fileno()) for x in (stdin, stdout, stderr)]
                info.hStdInput, info.hStdOutput, info.hStdError = handles
                info.dwFlags |= subprocess.STARTF_USESTDHANDLES
                info.lpAttributeList = {'handle_list': handles}
                try:
                    for handle in handles:
                        os.set_handle_inheritable(handle, True)
                    hp, ht, pid, _ = win.CreateProcess(str(image), subprocess.list2cmdline(argv), None, None,
                        True, 4 | win.CREATE_NO_WINDOW, env, str(cwd), info)
                finally:
                    for handle in handles:
                        os.set_handle_inheritable(handle, False)
                row['pid'] = pid
                before = row['before'] = identity(hp)
                row['born'] = before[1]
                require(before[0] == pid and before[3] == os.getpid() and Path(before[2]) == image
                        and before[1] >= self.driver[1] and digest(image) == row['sha'], 'child identity mismatch')
                self.save(dict(track_process=dict(row)))
                require(ct.WinDLL('kernel32').ResumeThread(ct.c_void_p(ht)) == 1, 'start failed')
                row['timeout'] = win.WaitForSingleObject(hp, seconds * 1000) != 0
                row['after'] = identity(hp)
                require(before == row['after'] and not row['timeout'], 'timeout or identity uncertain: retain, do not kill')
                row['rc'] = win.GetExitCodeProcess(hp)
            require(digest(image) == row['sha'], 'image changed')
            self.verify()
            return row
        finally:
            if ht is not None:
                win.CloseHandle(ht)
            if hp is not None:
                win.CloseHandle(hp)
            row['end'] = time.time_ns()
            for key in ('stdout', 'stderr'):
                path = Path(row[key])
                if not absent(path):
                    row[key + '_hash'] = digest(path)
            self.save(dict(process=dict(row)))

    def cleanup(self, row):
        if row['cleanup'] == 'clean':
            return
        self.verify()
        root = Path(row['root'])
        require(root.parent == self.suite and root.name == row['id'] and plain(root) == self.dirs[root], 'case ownership')
        data = root / 'Auto7z'
        allowed = {data, data / 'TaskState.json', data / 'TaskState.json.bak'}
        if row['mode'] in ('empty', 'done'):
            allowed |= {data / 'nested', data / 'TaskState.json.tmp.2147483646'}
            allowed.update(root / label[5:] for label in labels(row['mode'], row['pid'], row['live'], row['dead']) if label.startswith('keep_'))
        entries = []
        def register(p):
            require(p in allowed or p == root, 'unregistered resource: ' + str(p))
            directory = stat.S_ISDIR(p.lstat().st_mode)
            key = plain(p, directory)
            if directory:
                for child in p.iterdir():
                    register(child)
            entries.append((p, key, directory))
        register(root)
        self.save(dict(case=row['id'], resources=[(str(p), key, directory) for p, key, directory in entries]))
        for path, key, directory in entries:
            require(plain(root) == self.dirs[root] and plain(path, directory) == key and path.is_relative_to(root), 'resource changed')
            if directory:
                path.rmdir()
            else:
                path.unlink()
            require(absent(path), 'cleanup failed')
        del self.dirs[root]
        row['cleanup'] = 'clean'


def inventory(copy, work, plan):
    require(work.parent == copy.parent and work != copy and absent(work), 'work must be a fresh sibling')
    require(re.fullmatch('[A-Za-z0-9][A-Za-z0-9_-]+', work.name), 'invalid work name')
    require(absent(copy / '.git'), 'use an exclusive project copy, not a checkout')
    files = {'driver': Path(__file__), 'source': copy / 'testtools' / 'cs' / PROBE / (PROBE + '.cs'),
             'compiler': CSC, 'python': Path(sys.executable)}
    for cfg, mode in plan:
        files[cfg] = copy / 'Auto7z_WPF' / 'Auto7z_WPF' / 'bin' / cfg / 'Auto7z.exe'
        require(len(labels(mode, 1, 2, 3)) == EXPECTED[mode], 'inventory count')
    for p in files.values():
        require(absent(p.parent / '.config'), 'portable marker')
    return dict(copy=str(copy), identity=plain(copy), work=str(work), cases=plan,
                checks=sum(EXPECTED[m] for _, m in plan), files={k: (str(v), digest(v)) for k, v in files.items()})


def execute(gate, scope):
    gate.save(dict(approved=scope, status='NOT_EXECUTED'))
    images = gate.fresh(gate.work / 'images')
    src = images / (PROBE + '.cs')
    exe = images / (PROBE + '.exe')
    files = scope['files']
    copy_checked(Path(files['source'][0]), src, files['source'][1])
    require(digest(CSC) == files['compiler'][1] and absent(exe), 'compiler mismatch or stale output')
    build = gate.run('compile', [CSC, '/nologo', '/codepage:65001', '/out:' + str(exe), src], images, os.environ.copy())
    require(build['rc'] == 0 and digest(src) == files['source'][1], 'build failed or inputs changed')
    dead = build['pid']
    dead_pid(dead)
    probe_sha = digest(exe)
    for cfg in dict.fromkeys(c for c, _ in scope['cases']):
        product = gate.fresh(images / cfg) / 'Auto7z.exe'
        copy_checked(Path(files[cfg][0]), product, files[cfg][1])
    for cfg, mode in scope['cases']:
        product = images / cfg / 'Auto7z.exe'
        name = cfg + '-' + mode
        root = gate.fresh(gate.suite / name)
        live = os.getpid()
        row = dict(config=cfg, mode=mode, root=str(root), live=live, dead=dead, loaded=stamp(product),
                   product=str(product), cleanup='retained', status='NOT_EXECUTED')
        gate.rows.append(row)
        try:
            for p in (product, exe):
                require(absent(p.parent / '.config'), 'portable marker')
            require(digest(exe) == probe_sha and digest(product) == files[cfg][1] and not list(root.iterdir()), 'wrong inputs')
            dead_pid(dead)
            env = dict(os.environ, AUTO7Z_DATA_ROOT=str(root))
            gate.run(name, [exe, product, root, mode, live, dead], images, env, row=row)
            dead_pid(dead)
            require(stamp(product) == row['loaded'] and digest(exe) == probe_sha, 'changed image')
            row['status'] = {0: 'UNVERIFIED', 1: 'ASSERTION_FAILURE', 2: 'FIXTURE_ERROR'}.get(row['rc'], 'ERROR')
            row['checks'] = judge(row, Path(row['stdout']).read_bytes(), Path(row['stderr']).read_bytes())
            row['status'] = 'VERIFIED'
        finally:
            if row['status'] == 'VERIFIED':
                gate.cleanup(row)
            gate.save(dict(result=dict(row)))
    return reconcile(scope['cases'], gate.rows)


def main():
    if sys.argv[1:] == ['--self-test-wording']:
        return wording_self_test()
    if sys.argv[1:] == ['--self-test-verifier']:
        return verifier_self_test()
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    for option in ('work', 'config', 'only', 'approve'):
        parser.add_argument('--' + option, action='append', required=option != 'approve')
    args = parser.parse_args()
    require(all(len(v) == 1 for v in vars(args).values() if v is not None), 'repeated option')
    configs = selection(args.config[0], CONFIGS)
    modes = selection(args.only[0], EXPECTED)
    plan = [(cfg, mode) for cfg in configs for mode in modes]
    copy, work = Path(__file__).parents[1], Path(args.work[0])
    scope = inventory(copy, work, plan)
    approval = hashlib.sha256(json.dumps(scope, sort_keys=True).encode()).hexdigest()
    if not args.approve:
        print(json.dumps(scope, indent=2))
        print('PLAN ONLY / NOT_EXECUTED', approval)
        return 0
    require(sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode, 'use python -I -B -S')
    require(args.approve == [approval], 'scope not approved')
    gate = Gate(work)
    try:
        with gate:
            require(plain(copy) == scope['identity'] and all(digest(Path(p)) == h for p, h in scope['files'].values()), 'scope changed')
            total = execute(gate, scope)
            require(total == scope['checks'], 'incorrect total')
    except Exception as error:
        print('FAILED:', error, file=sys.stderr)
        return 1 if gate.rows and gate.rows[-1]['status'] == 'ASSERTION_FAILURE' else 2
    print(f'PASS cases={len(plan)} checks={total} evidence={gate.logs}')
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception as exc:
        print('BLOCKED_SAFE:', exc, file=sys.stderr)
        sys.exit(2)
