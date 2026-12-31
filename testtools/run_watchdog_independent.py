#!/usr/bin/env python3
"""Standalone Windows watchdog gate. Only run on a reviewed private Rebuild copy.

python -I -B -S -X utf8 testtools/run_watchdog_independent.py --work <new sibling> --config Release
Review the plan before repeating with --approve <digest>. Requires PowerShell 7.
Runs noninteractive -h, -recover and watchdog controls, never a real archive task.
A private, no-UI exit-code fixture stands in for the GUI redirect and silent startup.
Two crash cases per entry terminate only the verified, still-open main process.
No job/tree termination. Preserve the work directory and its evidence ledger.
"""
import argparse
import ctypes as ct
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time

if not (sys.platform == 'win32' and sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode):
    sys.exit('Windows only; require -I -B -S')
import _winapi as win
import msvcrt

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import run_taskstatetmp as g
import run_taskstate_startup as startup
import test_env
import log_evidence as logs

CLI, GUI, DOG = 'Auto7z.exe', 'Auto7zGUI.exe', 'Auto7zWatchdog.exe'
PWSH = Path(r'C:\Program Files\PowerShell\7\pwsh.exe')
# Additional snapshots use normal -h shutdown. None means no state file.
EXIT_CONTROLS = {
    'empty-state': '{"JobId":"synthetic","JobState":""}',
    'no-state': None,
    'invalid-json': '{"JobState":"active",',
    'missing-key': '{"JobId":"synthetic"}',
    'unknown-state': '{"JobState":"synthetic"}',
    'duplicate-state': '{"JobState":"done","JobState":"active"}',
    'oversize': '{"JobState":"active"}' + ' ' * 65536,
    'unreadable': '{"JobState":"active"}',
    'occupied': '{"JobState":"active"}',
}
# Raw main and backup fixtures, and independent expected level before VM initialization.
INFO, WARNING, ERROR = ('{"ErrorLevel":"Info"}', '{"ErrorLevel":"Warning"}', '{"ErrorLevel":" Error "}')
ROUTE_LEVELS = {
    'config-info': (INFO, None, 'Info'), 'config-warning': (WARNING, None, 'Warning'),
    'config-invalid': ('{"ErrorLevel":"unsupported"}', INFO, 'Warning'),
    'config-error': (ERROR, None, 'Error'), 'config-error-active': (ERROR, None, 'Error'),
    'config-info-active': (INFO, None, 'Info'), 'config-warning-active': (WARNING, None, 'Warning'),
    'config-first': (None, None, 'Warning'), 'config-first-active': (None, None, 'Warning'),
    'config-no-key': ('{}', INFO, 'Warning'), 'config-no-main': (None, INFO, 'Warning'),
    'config-broken': ('{', '{', 'Warning'), 'config-backup-info': ('{', INFO, 'Info'),
    'config-backup-warning-active': ('{', WARNING, 'Warning'), 'config-backup-error-active': ('{', ERROR, 'Error'),
    'config-old-info': (INFO, None, 'Info'), 'config-old-warning': (WARNING, None, 'Warning'),
    'config-old-error': (ERROR, None, 'Error'),
}
for case in ROUTE_LEVELS:
    EXIT_CONTROLS[case] = '{"JobState":"active"}' if case.endswith('-active') else '{"JobState":"done"}'


def configuration(mode):
    # Process-chain controls explicitly opt in to Info. The missing-component case
    # deliberately exercises a real warning at the unconfigured default threshold.
    if mode == 'missing':
        return None, None, 'Warning'
    return ROUTE_LEVELS.get(mode, (INFO, None, 'Info'))


def fixture_config(data, mode, create=False):
    for name, content in zip(('Auto7z.json', 'Auto7z.json.bak'), configuration(mode)[:2]):
        path = data / name
        if create and content is not None:
            with path.open('xb') as f:
                f.write(content.encode())
        if content is None:
            expect(g.absent(path), 'unexpected config creation')
        else:
            g.plain(path, False)
            expect(path.read_bytes() == content.encode(), 'config drift')


K = ct.WinDLL('kernel32', use_last_error=True)
H, U, ref = ct.c_void_p, ct.c_ulong, ct.byref
for fn in ('CreateToolhelp32Snapshot', 'OpenProcess', 'CreateJobObjectW', 'CreateIoCompletionPort'):
    getattr(K, fn).restype = H


def expect(ok, why):
    if not ok:
        raise AssertionError(why)


def tree():
    """Snapshot PID -> parent. Log only our own processes, not other applications."""
    class Entry(ct.Structure):
        _fields_ = [('size', U), ('usage', U), ('pid', U), ('heap', ct.c_size_t),
                    ('module', U), ('threads', U), ('parent', U), ('priority', ct.c_long),
                    ('flags', U), ('image', ct.c_wchar * 260)]

    h = H(K.CreateToolhelp32Snapshot(2, 0))
    g.require(h.value != H(-1).value, 'snapshot unavailable')
    try:
        row = Entry()
        row.size = ct.sizeof(row)
        result = {}
        more = K.Process32FirstW(h, ref(row))
        while more:
            result[row.pid] = row.parent
            more = K.Process32NextW(h, ref(row))
        g.require(result and ct.get_last_error() == 18, 'snapshot incomplete')
        return result
    finally:
        K.CloseHandle(h)


def command_line(handle):
    buf = ct.create_string_buffer(65536)
    status = ct.WinDLL('ntdll').NtQueryInformationProcess(H(handle), 60, buf, len(buf), None)
    g.require(status == 0, 'process command unavailable')
    ptr = H.from_buffer(buf, ct.sizeof(H)).value
    size = ct.c_ushort.from_buffer(buf).value
    g.require(ptr and ct.addressof(buf) <= ptr <= ct.addressof(buf) + len(buf) - size, 'command bounds')
    return ct.wstring_at(ptr, size // 2)


def seed(root, main, started):
    data, job = root / 'Auto7z', 'independent-' + str(main)
    target = root / 'sample_压缩文件_aB3dE6gH9jK2mN5p'
    content = {'JobId': job, 'JobState': 'active', 'JobOutputDir': str(target),
               'JobStartedAt': started, 'JobArchiveFormat': '7z', 'JobOperation': 'Compress'}
    g.plain(data)
    with (data / 'job.lock').open('x', encoding='utf8') as f:
        f.write(f'{job}\n{main}\n{started}\n{started}\n')
    with (data / 'TaskState.json').open('x', encoding='utf8') as f:
        json.dump(content, f, ensure_ascii=False)
    target.mkdir()
    g.plain(target)
    with (target / '.auto7z-owner').open('x', encoding='utf8') as f:
        f.write(job + '\n' + started + '\n')
    with (target / 'archive.7z.tmp').open('xb') as f:
        f.write(b'owned fragment')
    return target


def build_fixture(gate):
    # Exit only: no file access, UI or descendants. The two controlled invocations
    # are a no-argument GUI redirect and the relay's six switch/value pairs.
    folder = gate.fresh(gate.work / 'fixture')
    src, image = folder / 'Exit.cs', folder / 'Exit.exe'
    with src.open('x', encoding='ascii') as f:
        f.write('class Exit { static int Main(string[] a) { return a.Length == 0 ? 17 : a.Length == 12 ? 19 : 21; } }')
    built = gate.run('compile', [g.CSC, '/nologo', '/target:winexe', '/out:' + str(image), src], folder, os.environ.copy())
    g.require(built['rc'] == 0 and g.absent(folder / '.config'), 'fixture build')
    return image, g.digest(image)


def prepare(gate, tag, entry, folder, hashes, mode, fixture):
    special = mode == 'crash'
    # test_env owns all data roots. Keep the outer Gate environment stable.
    tmp = gate.fresh(gate.temp / (tag + (' 中文（全角） & ! ^ %TMP%' if special else '')))
    prior = os.environ.copy()
    try:
        os.environ.update(TEMP=str(tmp), TMP=str(tmp), TMPDIR=str(tmp))
        root = test_env.isolate_data_root('watch', reset=False)
        env = test_env.child_env('watch')
    finally:
        for key in ('TEMP', 'TMP', 'TMPDIR', 'AUTO7Z_DATA_ROOT'):
            os.environ[key] = prior[key]
    g.require(root == tmp / 'Auto7zTest_data/watch' and env['AUTO7Z_DATA_ROOT'] == str(root), 'root drift')
    g.plain(root / 'Auto7z')
    images = gate.fresh(root / 'bin')
    dog = images / ('守护 （副本）! ^ & %PATH%.exe' if special else DOG)
    app = images / entry if entry != DOG else dog
    # Never redirect to an interactive product, even if incomplete parsing regresses.
    approved = {}
    for image in ((GUI, DOG) if entry == DOG else (CLI, GUI, DOG)):
        if image == DOG and mode == 'missing':
            continue
        stub = (entry == DOG and image == GUI) or (image == DOG and mode == 'unconfirmed')
        source, sha = fixture if stub else (folder / image, hashes[image])
        dest = dog if image == DOG else images / image
        g.copy_checked(source, dest, sha)
        approved[dest] = sha
    g.require(g.absent(images / '.config') and not list((root / 'Auto7z').iterdir()), 'pre-existing data')
    env.pop('AUTO7Z_RECOVERY_MODE', None)
    env.pop('AUTO7Z_WATCHDOG_TRACE', None)
    env.pop('AUTO7Z_WATCHDOG_SUPPRESS_INFO', None)
    # Adversarial inherited values must have no authority in either direction.
    old_values = {'config-old-info': '1', 'config-old-warning': '0', 'config-old-error': 'invalid'}
    if mode in old_values:
        env['AUTO7Z_WATCHDOG_SUPPRESS_INFO'] = old_values[mode]
    env.update(POWERSHELL_TELEMETRY_OPTOUT='1', N1_IMAGE=str(app))
    guard = ("$ErrorActionPreference='Stop';$a=[Reflection.Assembly]::LoadFile($env:N1_IMAGE);"
             "$p=$a.GetType('Auto7z_WPF.Services.AppPaths',$true);"
             "if($p::IsPortable -or $p::DataDirectory -cne ($env:AUTO7Z_DATA_ROOT+'\\Auto7z')){exit 2};"
             "[Console]::Write('isolated')")
    check = gate.run(tag + '-guard', [PWSH, '-NoLogo', '-NonInteractive', '-NoProfile', '-Command', guard],
                     images, env, seconds=15)
    g.require(check['rc'] == 0 and Path(check['stdout']).read_bytes() == b'isolated' and
              not Path(check['stderr']).read_bytes() and g.absent(images / '.config'), 'path guard failed')
    del env['N1_IMAGE'], env['AUTO7Z_NO_WATCHDOG']
    gate.verify()
    startup.check_idle()
    return root, env, app, dog, approved


def exercise(gate, tag, mode, root, env, app, dog, hashes):
    """Track all new/exit messages including short-lived processes, without kill-on-close."""
    watching = mode in ('normal', 'crash', 'no-lock') or mode in EXIT_CONTROLS
    held_state = None
    args = {'manual': ['-recover'], 'incomplete': ['--pid'], 'redirect': [],
            'unknown': ['--pid', str(os.getpid()), '--data', str(root / 'Auto7z'),
                        '--launcher', str(app.parent / GUI)]}.get(mode, ['-h'])
    port = job = hp = ht = reader = writer = None
    handles, events, exited = {}, {}, set()
    observed = target = initial = None
    resumed = drained = False
    output = bytearray()
    system = {Path(r'C:\Windows') / d / f for d in ('System32', 'SysWOW64')
              for f in ('cmd.exe', 'conhost.exe')}
    data = root / 'Auto7z'
    sentinel = root / 'keep'
    with sentinel.open('xb') as f:
        f.write(b'unrelated')
    keep = g.stamp(sentinel)

    def verify(handle, identity):
        inside = U()
        g.require(K.IsProcessInJob(H(handle), H(job), ref(inside)) and inside.value and
                  g.identity(handle) == identity, 'job membership / process identity')

    def live(handle):
        return win.WaitForSingleObject(handle, 0) == 258

    def attach(pid):
        g.require(pid not in events, 'reused PID')
        handle = hp if pid == main else K.OpenProcess(0x101000, False, pid)
        g.require(handle, 'process handle unavailable: ' + str(pid))
        handles[pid] = handle
        identity = g.identity(handle)
        verify(handle, identity)
        image = Path(identity[2])
        g.require(identity[0] == pid and identity[1] >= initial[1] and image in system | set(hashes),
                  'unreviewed process: ' + str(identity))
        cmd = command_line(handle) if image.name.lower() != 'conhost.exe' else image.name
        events[pid] = dict(identity=identity, cmd=cmd)
        if image == dog and watching:
            snap = tree()
            events[pid]['at_start'] = {p: snap.get(p) for p in (main, identity[3], pid)}
        if image in hashes:
            g.require(g.digest(image) == hashes[image], 'changed image')
        if image.name.lower() == 'cmd.exe':
            events[pid]['snapshot_parent'] = tree().get(pid)
        gate.save(dict(tag=tag, started=events[pid]))

    try:
        port = K.CreateIoCompletionPort(H(-1), None, 0, 1)
        job = K.CreateJobObjectW(None, None)
        assoc = (H * 2)(1, port)
        g.require(port and job and K.SetInformationJobObject(H(job), 7, assoc, ct.sizeof(assoc)), 'job setup')
        # Back-pressure holds both real -h entries *after* their startup cleanup.
        # Drain the pipe to let a normal entry shut down on its own, never by timeout.
        reader, writer = win.CreatePipe(None, 4096)
        padding = 3968 if watching else 0
        if padding:
            g.require(win.WriteFile(writer, b'x' * padding)[0] == padding, 'pipe prime')
        err = gate.logs / (tag + '.stderr')
        with open(os.devnull, 'rb') as stdin, err.open('xb') as stderr:
            info = subprocess.STARTUPINFO()
            std = [msvcrt.get_osfhandle(stdin.fileno()), writer, msvcrt.get_osfhandle(stderr.fileno())]
            info.hStdInput, info.hStdOutput, info.hStdError = std
            info.dwFlags |= subprocess.STARTF_USESTDHANDLES
            info.lpAttributeList = {'handle_list': std}
            try:
                for h in std:
                    os.set_handle_inheritable(h, True)
                hp, ht, main, _ = win.CreateProcess(str(app), subprocess.list2cmdline([str(app), *args]),
                    None, None, True, 4 | win.CREATE_NO_WINDOW, env, str(app.parent), info)
            finally:
                for h in std:
                    os.set_handle_inheritable(h, False)
        initial = g.identity(hp)
        g.require(initial[0] == main and initial[3] == os.getpid() and Path(initial[2]) == app and
                  initial[1] >= gate.driver[1] and g.digest(app) == hashes[app],
                  'launch identity')
        g.require(K.AssignProcessToJobObject(H(job), H(hp)), 'job association')
        verify(hp, initial)
        g.require(g.absent(app.parent / '.config') and not list(data.iterdir()) and
                  all(g.digest(p) == sha for p, sha in hashes.items()) and
                  (mode != 'missing' or g.absent(dog)), 'pre-resume drift')
        fixture_config(data, mode, create=True)
        if mode in ('config-old-info', 'config-old-warning', 'config-old-error'):
            directory = gate.fresh(data / 'Logs')
            with (directory / time.strftime('Auto7z_%Y-%m-%d.log')).open('xb') as f:
                f.write(b'previous-session-sentinel\r\n')
        baseline = logs.snapshot_logs(data)
        g.require(K.ResumeThread(H(ht)) == 1, 'resume')
        resumed = True
        deadline = time.monotonic() + 25
        while True:
            msg, key, who = U(), H(), H()
            ok = K.GetQueuedCompletionStatus(H(port), ref(msg), ref(key), ref(who), 20)
            if not ok:
                g.require(ct.get_last_error() == 258, 'job channel error')
            elif msg.value == 6:
                attach(who.value)
            elif msg.value in (7, 8):
                exited.add(who.value)
            elif msg.value == 4:
                break
            if time.monotonic() >= deadline:
                if watching and observed is None:
                    raise AssertionError('no simultaneous main and watchdog snapshot')
                raise RuntimeError('timeout; no tree termination')
            available = U()
            g.require(K.PeekNamedPipe(H(reader), None, 0, None, ref(available), None), 'pipe unavailable')
            if not watching or observed:
                if available.value:
                    output.extend(win.ReadFile(reader, available.value)[0])
                continue
            dogs = [pid for pid, row in events.items() if Path(row['identity'][2]) == dog]
            # A GUI StreamWriter can emit a UTF-8 BOM before startup; wait for actual help text.
            if not dogs or available.value <= padding + 8:
                continue
            dog_pid = dogs[0]
            parent = events[dog_pid]['identity'][3]
            if parent != main and parent not in exited:
                continue
            verify(hp, initial)
            verify(handles[dog_pid], events[dog_pid]['identity'])
            snap = tree()
            observed = dict(main=main, main_parent=snap.get(main), watchdog=dog_pid,
                            watchdog_parent=snap.get(dog_pid), parent_in_live_tree=parent in snap,
                            direct_child=parent == main, parent=parent)
            print('LIVE', tag, observed, flush=True)
            gate.save(dict(tag=tag, toolhelp=observed))
            expect(live(hp) and live(handles[dog_pid]) and snap.get(main) == os.getpid() and
                   snap.get(dog_pid) == parent, 'unstable process snapshot')
            if mode == 'crash':
                target = seed(root, main, g.utc(initial[1]))
                gate.save(dict(tag=tag, fragment=g.stamp(target / 'archive.7z.tmp'), lock=g.stamp(data / 'job.lock')))
            elif mode in EXIT_CONTROLS:
                state_file = data / 'TaskState.json'
                snapshot = EXIT_CONTROLS[mode]
                if snapshot is not None:
                    with state_file.open('x', encoding='utf8') as f:
                        f.write(snapshot)
                g.require(g.absent(data / 'job.lock'), 'unexpected lock')
                gate.save(dict(tag=tag, snapshot=g.stamp(state_file) if snapshot is not None else None))
                if mode == 'unreadable':
                    # No sharing until the entire observed job exits, including the monitor.
                    held_state = win.CreateFile(str(state_file), win.GENERIC_READ, 0, 0, win.OPEN_EXISTING, 0, 0)
                elif mode == 'occupied':
                    (data / 'job.lock').mkdir()
            else:
                # After startup cleanup, before stdout release/termination: a post-finish
                # snapshot versus a still-active state with no lock. Never delete a lock.
                state = 'done' if mode == 'normal' else 'active' if app.name == CLI else 'cleaning'
                with (data / 'TaskState.json').open('x', encoding='utf8') as f:
                    json.dump({'JobId': '' if state == 'done' else 'synthetic', 'JobState': state,
                               'JobOutputDir': 'escaped "JobState": "active"'}, f)
                g.require(g.absent(data / 'job.lock'), 'unexpected lock')
                gate.save(dict(tag=tag, state=state, snapshot=g.stamp(data / 'TaskState.json')))
            if mode in ('crash', 'no-lock'):
                # Never reopen or terminate by PID. Recheck creation time, image and job on the original handle.
                gate.verify()
                verify(hp, initial)
                g.require(live(hp) and g.digest(app) == hashes[app] and live(handles[dog_pid]), 'kill veto')
                win.TerminateProcess(hp, 73)
            output.extend(win.ReadFile(reader, available.value)[0])
        counts = (U * 12)()
        g.require(K.QueryInformationJobObject(H(job), 1, counts, ct.sizeof(counts), None), 'job counts')
        expect(counts[9] == len(events) > 0 and counts[10] == 0 and exited == set(events), 'incomplete process ledger')
        drained = True
        if held_state is not None:
            win.CloseHandle(held_state)
            held_state = None
        for pid, row in events.items():
            h = handles[pid]
            expect(not live(h) and g.identity(h) == row['identity'], 'exit identity')
            times = [ct.c_ulonglong() for _ in range(4)]
            g.require(K.GetProcessTimes(H(h), *(ref(t) for t in times)), 'process times')
            row.update(rc=win.GetExitCodeProcess(h), exit=times[1].value)
        with (gate.logs / (tag + '.stdout')).open('xb') as f:
            f.write(output[padding:])
        gate.save(dict(tag=tag, processes=events, total=counts[9], active=counts[10],
                       stdout=g.digest(gate.logs / (tag + '.stdout')), stderr=g.digest(err)))
        print('TREE', tag, [(p, r['identity'][3], Path(r['identity'][2]).name, r['rc'])
                            for p, r in events.items()], 'active=0', flush=True)
        expect(err.read_bytes() in (b'', b'\xef\xbb\xbf'), 'unexpected stderr')
        expect(g.stamp(sentinel) == keep and g.absent(app.parent / '.config'), 'side effect')
        if mode in ROUTE_LEVELS:
            fixture_config(data, mode)
        rows = logs.log_delta(baseline, logs.snapshot_logs(data), configuration(mode)[2])
        gate.save(dict(tag=tag, levels=[level for level, _ in rows], expected=configuration(mode)[2]))
        judge(mode, main, observed, events, app, dog, data, target, rows)
        if mode == 'crash':
            logs.recovery_pair(rows, baseline, target, state='active', marked=True, job_id='independent-' + str(main))
    finally:
        if held_state is not None:
            win.CloseHandle(held_state)
        # Closing the test pipe also releases a blocked writer on observer errors.
        for handle in (reader, writer):
            if handle:
                K.CloseHandle(H(handle))
        try:
            if hp and not resumed and initial and initial[0] == main and initial[3] == os.getpid() and Path(initial[2]) == app:
                # If assignment failed, do not strand a suspended process or run it unsupervised.
                if live(hp) and g.identity(hp) == initial:
                    win.TerminateProcess(hp, 74)
                    g.require(win.WaitForSingleObject(hp, 5000) == 0, 'suspended launch cleanup')
            if resumed and not drained:
                deadline = time.monotonic() + 15
                counts = (U * 12)()
                while K.QueryInformationJobObject(H(job), 1, counts, ct.sizeof(counts), None):
                    if not counts[10] or time.monotonic() >= deadline:
                        gate.save(dict(tag=tag, observer_error=True, active=counts[10]))
                        break
                    K.GetQueuedCompletionStatus(H(port), ref(U()), ref(H()), ref(H()), 100)
        finally:
            for handle in (ht, hp, *(h for h in handles.values() if h != hp), job, port):
                if handle:
                    K.CloseHandle(H(handle))


def journal(rows):
    # Every line has already been checked for channel and threshold, not just WD.*.
    records = []
    for level, text in rows:
        if 'WD.' not in text:
            continue
        match = re.fullmatch(r'(WD\.[A-Z_]+) (.+)', text)
        expect(match and not re.search(r'[A-Za-z]:[\\/]|[\\/]{2}|independent-|forged', text, re.I),
               'invalid or unsafe watchdog log')
        records.append((level, *match.groups()))
    return records


def check_evidence(mode, events, main, app, dog, data, rows):
    records = journal(rows)
    codes = sorted(code for _, code, _ in records)
    print('JOURNAL', mode, sorted((level, code) for level, code, _ in records), flush=True)
    if mode in ('manual', 'incomplete', 'redirect'):
        expect(not codes, 'unexpected monitor evidence')
        return
    if mode == 'missing':
        expect(codes == ['WD.MISSING'] and records[0][0] == 'WARNING', 'missing component not diagnosed')
        print('ACCOUNT failed: component missing')
        return
    if mode == 'unknown':
        expect(codes == ['WD.START', 'WD.UNKNOWN'] and any(level == 'INFO' and code == 'WD.START'
               for level, code, _ in records) and any(level == 'WARNING' and code == 'WD.UNKNOWN' and
               f'targetPid={os.getpid()} targetUtc=unknown stage=target-start ' in text
               for level, code, text in records), 'target uncertainty is not a no-lock exit')
        return
    started = g.utc(events[main]['identity'][1])
    relays = [p for p, row in events.items() if Path(row['identity'][2]).name.lower() == 'cmd.exe']
    dogs = [p for p, row in events.items() if Path(row['identity'][2]) == dog]
    expect(len(relays) == len(dogs) == 1, 'relay/monitor ledger mismatch')
    minimum = configuration(mode)[2]
    active = mode in ROUTE_LEVELS and mode.endswith('-active')
    if mode in ROUTE_LEVELS and minimum != 'Info':
        expect((data / 'TaskState.json').read_bytes() == EXIT_CONTROLS[mode].encode(), 'state changed')
        if active and minimum == 'Warning':
            expect(codes == ['WD.NO_LOCK'] and records[0][0] == 'WARNING' and
                   re.fullmatch(r'trace=[0-9a-f]{32} ' + re.escape(f'targetPid={main} targetUtc={started}')
                                + ' state=active lock=absent 看门狗已确认主进程退出，任务尚未收尾却缺少 job.lock，不启动恢复',
                                records[0][2]), 'missing or unsafe active-state warning')
        else:
            expect(not records, 'unexpected watchdog event at ' + minimum)
        return
    relay = [text for level, code, text in records if code == 'WD.RELAY' and level == 'INFO']
    expect(len(relay) == 1, 'missing or duplicate relay evidence')
    trace = relay[0].split(' ')[0]
    context = f'{trace} targetPid={main} targetUtc={started}'
    expect(re.fullmatch('trace=[0-9a-f]{32}', trace) and
           relay[0] == f'{context} relayPid={relays[0]} entry={app.stem}', 'relay identity/entry mismatch')
    if mode == 'unconfirmed':
        expect(codes == ['WD.RELAY'], 'silent fixture must not certify startup')
        print('ACCOUNT unconfirmed', context, 'relayPid=', relays[0])
        return
    dog_utc = g.utc(events[dogs[0]]['identity'][1])
    expect(('INFO', 'WD.START', f'{context} watchdogPid={dogs[0]} watchdogUtc={dog_utc}') in records,
           'expected verified startup; relay alone is unconfirmed')
    print('ACCOUNT confirmed', context, 'relayPid=', relays[0], 'watchdogPid=', dogs[0], 'watchdogUtc=', dog_utc)
    expected = ['WD.RELAY', 'WD.START']
    if mode == 'crash':
        expected += ['WD.OWNED', 'WD.RECOVER']
        expect(all(level == 'WARNING' and text.startswith(context + ' ') and str(data.parent) not in text
                   and 'independent-' not in text for level, code, text in records if code in expected[2:])
               and any(code == 'WD.RECOVER' and 'launcher=provided' in text and text.endswith(' -recover')
                       for _, code, text in records), 'unsafe or uncorrelated recovery evidence')
    else:
        state_file = data / 'TaskState.json'
        if mode in EXIT_CONTROLS:
            snapshot = EXIT_CONTROLS[mode]
            expect(g.absent(state_file) if snapshot is None else state_file.read_bytes() == snapshot.encode(),
                   'watchdog changed control snapshot: ' + mode)
            state = 'active' if active else 'done' if mode in ROUTE_LEVELS else 'empty' if mode == 'empty-state' else 'unknown'
        else:
            state = 'done' if mode == 'normal' else 'active' if app.name == CLI else 'cleaning'
            expect(json.loads(state_file.read_text('utf-8-sig'))['JobState'] == state,
                   'watchdog changed state without an owned lock')
        if mode == 'occupied':
            expect(codes == sorted(expected), 'existing lock path reported absent')
            return
        if mode == 'no-lock' or active:
            level, code = 'WARNING', 'WD.NO_LOCK'
            text = f'{context} state={state} lock=absent 看门狗已确认主进程退出，任务尚未收尾却缺少 job.lock，不启动恢复'
        elif mode in ('normal', 'empty-state') or mode in ROUTE_LEVELS:
            level, code = 'INFO', 'WD.EXIT'
            text = f'reason=normal {context} state={state} lock=absent 看门狗确认主进程已正常结束，无待恢复的任务残留'
        else:
            level, code = 'INFO', 'WD.EXIT'
            text = f'reason=state-unverified {context} state=unknown lock=absent 看门狗已确认主进程退出，任务状态不可核实，不启动恢复'
        # Match the whole line, not just a prefix: no raw state, path, username or job ID.
        expected.append(code)
        expect(records.count((level, code, text)) == 1, f'expected exactly one {level} {code}: {mode} state={state}')
        print('EXIT_EVIDENCE', level, code, text)
    expect(codes == sorted(expected), 'unexpected or duplicate watchdog event: ' + str(codes))


def judge(mode, main, observed, events, app, dog, data, target, rows):
    first = events[main]
    if mode in ('redirect', 'unconfirmed', 'missing', 'unknown'):
        children = [(Path(r['identity'][2]), r['identity'][3], pid, r['rc']) for pid, r in events.items()
                    if pid != main and Path(r['identity'][2]).name.lower() != 'conhost.exe']
        expect(first['rc'] == 0, 'control exit')
        if mode == 'redirect':
            expect(len(children) == 1 and children[0][:2] == (app.parent / GUI, main) and children[0][3] == 17,
                   'manual watchdog did not redirect to GUI fixture')
        elif mode == 'unconfirmed':
            relays = [p for path, parent, p, rc in children if path.name.lower() == 'cmd.exe' and parent == main and rc == 0]
            expect(len(children) == 2 and len(relays) == 1 and any(path == dog and parent == relays[0] and rc == 19
                   for path, parent, _, rc in children), 'silent launch fixture not observed')
        else:
            expect(not children, 'unexpected control descendants')
        check_evidence(mode, events, main, app, dog, data, rows)
        return
    if mode in ('manual', 'incomplete'):
        extra = [row['identity'] for pid, row in events.items() if pid != main]
        expect(first['rc'] == 0 and all(Path(i[2]).name.lower() == 'conhost.exe' and i[3] == main for i in extra),
               'recovery or incomplete invocation started another process')
        check_evidence(mode, events, main, app, dog, data, rows)
        return
    crash = mode == 'crash'
    expect(first['rc'] == (73 if mode in ('crash', 'no-lock') else 0), 'unexpected main exit')
    dogs = [p for p, row in events.items() if Path(row['identity'][2]) == dog]
    recoveries = [p for p, row in events.items() if p != main and Path(row['identity'][2]) == app]
    expect(observed and dogs == [observed['watchdog']], 'expected exactly one monitor, including recovery')
    monitor = events[dogs[0]]
    started = g.utc(first['identity'][1])
    expected = (f'--pid {main} --start "{started}" --data "{data}" --local-data "{data}" '
                f'--portable-data "{app.parent / ".config/Auto7z"}" --launcher "{app}"')
    print('AT_START', monitor['at_start'], 'ARGV', monitor['cmd'], flush=True)
    expect(monitor['cmd'].endswith(' ' + expected), 'six-argument contract')
    expect(monitor['exit'] >= first['exit'] and monitor['rc'] == int(crash), 'watchdog lifecycle')
    expect(len(recoveries) == int(crash), 'recovery count')
    if mode == 'occupied':
        g.plain(data / 'job.lock')
        expect(not list((data / 'job.lock').iterdir()), 'lock placeholder changed')
    else:
        expect(g.absent(data / 'job.lock'), 'unexpected lock')
    if crash:
        recovery = events[recoveries[0]]
        expect(recovery['identity'][3] == dogs[0] and recovery['cmd'].endswith(' -recover') and
               recovery['rc'] == 0 and recovery['identity'][1] >= first['exit'], 'wrong recovery leaf')
        expect(g.absent(target) and json.loads((data / 'TaskState.json').read_text('utf-8-sig'))['JobState'] == 'done',
               'owned residue not cleaned or task not done')
        print('RECOVER', recovery['cmd'], 'target removed, state done, lock absent, no secondary watchdog')
    # Deliberately separate the parent invariant from mere post-exit survival.
    parent = monitor['identity'][3]
    expect(parent != main, 'WATCHDOG_CHILD: ParentPid equals monitored PID')
    expect(parent in events and parent not in (main, dogs[0]) and not observed['parent_in_live_tree'],
           'watchdog still linked to a live parent')
    relay = events[parent]
    relays = [p for p, row in events.items() if Path(row['identity'][2]).name.lower() == 'cmd.exe']
    expect(relays == [parent] and relay['identity'][3] == main and
           relay['rc'] == 0 and relay['identity'][1] <= monitor['identity'][1] <= relay['exit'] <= first['exit'],
           'relay lifetime or identity mismatch')
    check_evidence(mode, events, main, app, dog, data, rows)
    print('RELAY', parent, relay['cmd'], 'ms=%.2f' % ((relay['exit'] - relay['identity'][1]) / 10000),
          'early_snapshot_parent=', relay['snapshot_parent'], 'live_snapshot=absent')


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--work', required=True, type=Path)
    parser.add_argument('--config', choices=g.CONFIGS, required=True)
    parser.add_argument('--approve')
    args = parser.parse_args()
    copy, work = HERE.parent, args.work
    g.require(work.parent == copy.parent and g.absent(work) and g.absent(copy / '.git') and
              g.re.fullmatch('[a-zA-Z0-9][a-zA-Z0-9_-]+', work.name), 'use private copy and fresh sibling')
    folder = copy / 'Auto7z_WPF/Auto7z_WPF/bin' / args.config
    g.require(g.absent(folder / '.config'), 'portable marker')
    hashes = {image: g.digest(folder / image) for image in (CLI, GUI, DOG)}
    cases = [(e, m) for e in (CLI, GUI) for m in ('normal', 'crash', 'no-lock', 'manual')] + [(DOG, 'incomplete')]
    controls = [(CLI, 'unconfirmed'), (GUI, 'missing'), (DOG, 'unknown'), (DOG, 'redirect')]
    controls.extend((CLI, mode) for mode in EXIT_CONTROLS)
    plan = dict(work=str(work), folder=str(folder), images=hashes, cases=cases, controls=controls,
                tools={p.name: g.digest(p) for p in (Path(sys.executable), PWSH, Path(__file__),
                       Path(g.__file__), Path(startup.__file__), Path(test_env.__file__), Path(logs.__file__), g.CSC)})
    token = hashlib.sha256(json.dumps(plan, sort_keys=True).encode()).hexdigest()
    if not args.approve:
        print(json.dumps(plan))
        print('NOT_EXECUTED', token)
        return 0
    g.require(args.approve == token, 'unapproved plan')
    failures = []
    with g.Gate(work) as gate:
        gate.save(dict(approved=plan))
        fixture = build_fixture(gate)
        for entry, mode in cases + controls:
            tag = Path(entry).stem + '-' + mode
            prepared = prepare(gate, tag, entry, folder, hashes, mode, fixture)
            try:
                exercise(gate, tag, mode, *prepared)
                print('PASS', tag)
            except AssertionError as error:
                if not str(error).startswith('WATCHDOG_CHILD:'):
                    raise
                failures.append(tag)
                print('FAIL', tag, error)
            startup.check_idle()
            gate.verify()
        expect(not failures, 'WATCHDOG_CHILD: ' + ', '.join(failures))
    print('PASS', args.config, 'cases=', len(cases), 'controls=', len(controls))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except AssertionError as error:
        print('FAIL:', error, file=sys.stderr)
        sys.exit(1)
    except Exception as error:
        print('BLOCKED_SAFE:', repr(error), file=sys.stderr)
        sys.exit(2)
