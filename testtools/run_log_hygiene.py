#!/usr/bin/env python3
"""Standalone Windows gate: run on an isolated, reviewed Rebuild copy only.

python -I -B -S -X utf8 testtools/run_log_hygiene.py --config Debug --work <fresh sibling>
Repeat with --approve <printed digest> after reviewing the plan. No GUI or shell startup.
Each configuration needs its own fresh work tree; retain the process ledger for review.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import sys

if not (sys.platform == 'win32' and sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode):
    sys.exit('Require Windows and -I -B -S')
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import run_taskstatetmp as g
import test_env

REF = Path(r'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2')
LANGUAGES = ('en-US', 'zh-CN', 'zh-TW')
CHECKS = (['isolation', 'stdout_noise', 'stderr_noise'] + ['reason_' + str(i) for i in range(11)] + [
    'system_heading', 'encrypted', 'header_password', 'exception', 'missing_detail', 'standard_api', 'default_filter', 'important_warning',
    'invalid_no_files', 'routing', 'important_info', 'important_error', 'error_filter', 'error_issue', 'ordinary_cancel', 'warning_issues',
    'business_error', 'missing_exe_log', 'unknown_missing_log', 'password_boundary',
    'truncated_cancel', 'exception_cancel', 'input_warning', 'retention_warning', 'retention_retry',
    'lock_warning', 'lock_retry', 'components', 'real_compression_exit1', 'real_raw_files', 'real_warning', 'vm_compression',
    'archive_test', 'real_rejection', 'dialog_body', 'vm_extraction', 'selected_archive', 'audit_boundary']
    + ['display_' + lang for lang in LANGUAGES])


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--config', choices=g.CONFIGS, required=True)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--approve')
    args = parser.parse_args()
    copy, work = HERE.parent, args.work
    g.require(g.absent(copy / '.git') and work.parent == copy.parent and g.absent(work)
              and re.fullmatch('[A-Za-z0-9][A-Za-z0-9_-]+', work.name), 'require private copy and fresh sibling')
    product = copy / 'Auto7z_WPF/Auto7z_WPF/bin' / args.config / 'Auto7z.exe'
    source = HERE / 'log_hygiene_probe.cs'
    dictionaries = [copy / 'Auto7z_WPF/Auto7z_WPF/Resources/Languages' / (lang + '.xaml') for lang in LANGUAGES]
    g.require(g.absent(product.parent / '.config'), 'portable marker')
    files = [product, source, *dictionaries, g.CSC, Path(__file__), Path(g.__file__), Path(test_env.__file__), Path(sys.executable)]
    hashes = {p.name: g.digest(p) for p in files}
    plan = dict(config=args.config, copy=copy.name, identity=g.plain(copy), work=work.name,
                images=hashes, checks=len(CHECKS), cases='standard-api,config-levels,locked,7z-warning,corrupt,paths,single-line,safe-diagnostics')
    token = hashlib.sha256(json.dumps(plan, sort_keys=True).encode()).hexdigest()
    if not args.approve:
        print(json.dumps(plan))
        print('NOT_EXECUTED', token)
        return 0
    g.require(args.approve == token, 'unapproved plan')
    # Gate takes the shared TEST/CLEANUP mutex itself; never nest another acquisition.
    with g.Gate(work) as gate:
        gate.save(dict(approved=plan))
        g.require(g.plain(copy) == plan['identity'] and all(g.digest(p) == hashes[p.name] for p in files), 'drift')
        previous = os.environ['AUTO7Z_DATA_ROOT']
        try:
            root = test_env.isolate_data_root('log_hygiene', reset=False)
            env = test_env.child_env('log_hygiene')
        finally:
            os.environ['AUTO7Z_DATA_ROOT'] = previous  # Gate verifies its own parent environment
        g.require(root == gate.temp / 'Auto7zTest_data/log_hygiene' and env['AUTO7Z_DATA_ROOT'] == str(root)
                  and not list((root / 'Auto7z').iterdir()), 'data root mismatch')
        folder = gate.fresh(work / 'images')
        for f in (source, product, *dictionaries):
            g.copy_checked(f, folder / f.name, hashes[f.name])
        exe = folder / 'probe.exe'
        refs = ['/r:' + str(REF / (lib + '.dll')) for lib in
                ('PresentationCore', 'PresentationFramework', 'WindowsBase', 'System.Xaml')]
        build = gate.run('build', [g.CSC, '/nologo', '/codepage:65001', '/out:' + str(exe), *refs,
                                   '/r:' + str(folder / product.name), folder / source.name], folder, env)
        g.require(build['rc'] == 0, 'compile failed; see private build log')
        g.require(g.absent(folder / '.config') and all(g.digest(folder / f.name) == hashes[f.name]
                  for f in (product, *dictionaries)), 'image or language drift')
        run = gate.run('probe', [exe], folder, env, seconds=110)
        lines = Path(run['stdout']).read_text(encoding='utf-8-sig').splitlines()
        checks = [line for line in lines if line.startswith('CHECK|')]
        for line in checks:
            print(line)
        if run['rc'] or Path(run['stderr']).stat().st_size or checks != ['CHECK|' + n + '|PASS' for n in CHECKS]:
            print('FAIL', args.config, 'rc=', run['rc'], 'checks=', len(checks))
            return 1
        for line in lines:
            if line.startswith('EVIDENCE|'):
                print(line)
        print('PASS', args.config, 'checks=', len(CHECKS))
        return 0


if __name__ == '__main__':
    sys.exit(main())
