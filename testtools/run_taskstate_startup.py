#!/usr/bin/env python3
"""Opt-in, Windows-only, separate Release -recover file oracle (not the five helper modes).

Only on a reviewed, freshly built private copy; approve the exact displayed
Release digest after checking its provenance and noninteractive recovery route.
python -I -B -S run_taskstate_startup.py --work <new sibling> --only empty,done,busy
prints a plan, never starts Auto7z. Repeat with --approve-recovery <plan SHA256>
only after explicit approval. Retain the small synthetic fixture trees as evidence.
"""
import argparse
import ctypes as ct
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys


CASES = {'empty': 1, 'done': 1, 'busy': 2}


def check_idle():
    """Read-only conflict checks. Never signal or take over an existing process."""
    k = ct.WinDLL('kernel32', use_last_error=True)
    k.OpenMutexW.restype = k.CreateToolhelp32Snapshot.restype = ct.c_void_p
    mutex = k.OpenMutexW(0x100000, False, 'Local\\Auto7z_TaskState')
    if mutex:
        k.CloseHandle(ct.c_void_p(mutex))
        raise RuntimeError('existing task mutex')
    if ct.get_last_error() != 2:
        raise RuntimeError('task mutex status unknown')

    class Entry(ct.Structure):
        _fields_ = [('size', ct.c_ulong), ('usage', ct.c_ulong), ('pid', ct.c_ulong), ('heap', ct.c_size_t),
                    ('module', ct.c_ulong), ('threads', ct.c_ulong), ('parent', ct.c_ulong),
                    ('priority', ct.c_long), ('flags', ct.c_ulong), ('image', ct.c_wchar * 260)]

    handle = ct.c_void_p(k.CreateToolhelp32Snapshot(2, 0))
    if handle.value == ct.c_void_p(-1).value:
        raise RuntimeError('process list unavailable')
    try:
        row = Entry()
        row.size = ct.sizeof(row)
        ok = k.Process32FirstW(handle, ct.byref(row))
        if not ok:
            raise RuntimeError('empty process list')
        while ok:
            if row.image.lower() in ('auto7z.exe', 'auto7zgui.exe', 'auto7zwatchdog.exe'):
                raise RuntimeError('other product instance')
            ok = k.Process32NextW(handle, ct.byref(row))
        if ct.get_last_error() != 18:
            raise RuntimeError('incomplete process list')
    finally:
        k.CloseHandle(handle)


def execute(g, gate, app, sha, case):
    root = gate.fresh(gate.suite / case)
    data = gate.fresh(root / 'Auto7z')
    env = dict(os.environ, AUTO7Z_RECOVERY_MODE='local', AUTO7Z_DATA_ROOT=str(root))
    sample = gate.run(case + '-pid', [sys.executable, '-I', '-B', '-S', '-c', 'pass'], root, env)
    g.require(sample['rc'] == 0, 'PID control failed')
    dead = sample['pid']
    g.dead_pid(dead)
    prefix = 'TaskState.json.tmp.'
    old = data / (prefix + str(dead))
    keep = {data / (prefix + str(os.getpid())): b'live', root / old.name: b'outside',
            data / (prefix + '0' + str(dead)): b'noncanonical'}
    if case == 'done':
        keep[data / 'TaskState.json'] = b'{"JobId":"","JobState":"done"}'
        keep[data / 'TaskState.json.bak'] = b'{"JobId":"","JobState":""}'
    for path, content in [(old, b'dead'), *keep.items()]:
        with path.open('xb') as f:
            f.write(content)
    saved = {p: g.stamp(p) for p in keep}
    original = g.stamp(old)
    gate.save(dict(case=case, baseline=list(saved.values()), victim=original, dead=dead, live=gate.driver))
    launches = []
    for i in range(CASES[case]):
        busy = case == 'busy' and i == 0
        gate.verify()
        g.require(g.absent(app.parent / '.config') and g.digest(app) == sha and
                  set(app.parent.iterdir()) == {app}, 'unreviewed binary directory')
        g.require(set(data.iterdir()) == {old, *(p for p in keep if p.parent == data)} and
                  all(p.read_bytes() == content for p, content in keep.items()) and g.stamp(old) == original,
                  'unapproved recovery inputs')
        g.dead_pid(dead)
        check_idle()
        held = old.open('rb') if busy else None  # Windows CRT denies FILE_SHARE_DELETE
        try:
            row = gate.run(case + '-' + str(i), [app, '-recover'], app.parent, env, seconds=20)
            g.require(row['rc'] == 0 and row['sha'] == sha and row['before'] == row['after'] and
                      not Path(row['stderr']).read_bytes(), 'unverified recovery process')
            launches.append(row['pid'])
            check_idle()
            g.dead_pid(dead)
            unchanged = all(g.stamp(p) == s for p, s in saved.items())
            no_extra = set(data.iterdir()) == {p for p in keep if p.parent == data} | ({old} if busy else set())
            victim = g.stamp(old) == original if busy else g.absent(old)
            gate.save(dict(case=case, pid=row['pid'], busy=busy, unchanged=unchanged, victim=victim,
                           no_extra=no_extra, cleanup='retained for cross-process audit'))
            print('CHECK|%s|pid=%d|rc=%d|%s|%s' % (case, row['pid'], row['rc'],
                  'held_preserved' if busy else 'startup_dead_pid_removed', 'PASS' if victim else 'FAIL'))
            if not (unchanged and no_extra and victim):
                raise AssertionError('external file oracle failed')
        finally:
            if held:
                held.close()
    return launches


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    for opt in ('work', 'only', 'approve-recovery'):
        parser.add_argument('--' + opt, action='append', required=opt != 'approve-recovery')
    args = parser.parse_args()
    if not (sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode):
        parser.error('require -I -B -S')
    if any(len(v) != 1 for v in vars(args).values() if v is not None):
        parser.error('repeated option')
    helper = Path(__file__).with_name('run_taskstatetmp.py')
    spec = importlib.util.spec_from_file_location('taskgate', helper)
    g = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(g)
    cases = g.selection(args.only[0], CASES)
    copy = Path(__file__).parents[1]
    work = Path(args.work[0])
    g.require(work.parent == copy.parent and g.absent(work) and g.absent(copy / '.git') and
              g.re.fullmatch('[A-Za-z0-9][A-Za-z0-9_-]+', work.name), 'require exclusive copy and fresh sibling')
    product = copy / 'Auto7z_WPF/Auto7z_WPF/bin/Release/Auto7z.exe'
    g.require(g.absent(product.parent / '.config'), 'portable marker')
    count = sum(CASES[c] for c in cases)
    plan = dict(work=str(work), copy=g.plain(copy), cases=cases, launches=count, args=['-recover'],
                product=str(product), sha=g.digest(product), helper=g.digest(helper),
                driver=g.digest(Path(__file__)), python=g.digest(Path(sys.executable)))
    token = hashlib.sha256(json.dumps(plan, sort_keys=True).encode()).hexdigest()
    if not args.approve_recovery:
        print(json.dumps(plan))
        print('NOT_EXECUTED', token)
        return 0
    g.require(args.approve_recovery == [token], 'recovery scope not approved')
    with g.Gate(work) as gate:
        gate.save(dict(approved=plan, status='NOT_EXECUTED'))
        app = gate.fresh(work / 'image') / 'Auto7z.exe'
        g.copy_checked(product, app, plan['sha'])
        launches = [pid for case in cases for pid in execute(g, gate, app, plan['sha'], case)]
        g.require(len(set(launches)) == len(launches) == count, 'incorrect launch ledger')
        gate.save(dict(launches=launches, evidence='retained synthetic roots'))
    print('PASS recovery cases=%d launches=%d' % (len(cases), count))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except AssertionError as exc:
        print('FAIL:', exc, file=sys.stderr)
        sys.exit(1)
    except Exception as exc:
        print('BLOCKED_SAFE:', exc, file=sys.stderr)
        sys.exit(2)
