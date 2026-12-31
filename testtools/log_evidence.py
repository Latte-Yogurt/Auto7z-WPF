"""Read-only assertions for an already isolated test data directory. Never start or clean a product."""
import json
from pathlib import Path
import re
import stat


_FILE = re.compile(r'Auto7z_(Issue_)?[0-9]{4}-[0-9]{2}-[0-9]{2}\.log')
_LINE = re.compile(r'[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2} '
                   r'\[(INFO|WARNING|ERROR)\]：([^\r\n\v\f\x1c-\x1e\x85\u2028\u2029\ufeff]+)')
_RECOVERY = re.compile(r'崩溃恢复：recoveryId=([0-9a-f]{32}) stage=(decision|outcome) (.+)')


def _require(condition, reason):
    if not condition:
        raise AssertionError(reason)


def _plain(path, directory):
    info = path.lstat()
    _require(not (getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT), 'linked log path')
    _require(stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode) and info.st_nlink == 1,
             'not a plain log object')


def snapshot_logs(data):
    """Use only with a fresh suite root verified by test_env/the driver. Do not follow links."""
    _require(data.is_absolute() and '..' not in data.parts and data.name == 'Auto7z'
             and data.parent.parent.name == 'Auto7zTest_data', 'unverified test layout')
    logs = data / 'Logs'
    for parent in reversed(logs.parents):
        _plain(parent, True)
    try:
        _plain(logs, True)
    except FileNotFoundError:
        return {}
    result = {}
    for path in sorted(logs.iterdir()):
        _require(_FILE.fullmatch(path.name), 'unexpected file under Logs')
        _plain(path, False)
        result[path.name] = path.read_bytes()
    return result


def log_delta(before, after, minimum):
    """Strict UTF-8, complete records, no truncation, no new empty files; check every producer."""
    levels = {'Info': {'INFO', 'WARNING', 'ERROR'}, 'Warning': {'WARNING', 'ERROR'}, 'Error': {'ERROR'}}[minimum]
    _require(before.keys() <= after.keys(), 'previous log disappeared')
    rows = []
    for name, raw in sorted(after.items()):
        old = before.get(name, b'')
        match = _FILE.fullmatch(name)
        _require(match and raw.startswith(old) and (raw or name in before), 'changed baseline or empty new log')
        delta = raw[len(old):]
        if not delta:
            continue
        _require((not old or old.endswith(b'\n')) and delta.endswith(b'\n'), 'incomplete log record')
        for line in delta.decode('utf-8')[:-1].split('\n'):
            row = _LINE.fullmatch(line[:-1] if line.endswith('\r') else line)
            _require(row and row[1] in levels and bool(match[1]) == (row[1] != 'INFO'),
                     'malformed, misrouted or below-threshold event')
            rows.append(row.groups())
    return rows


def match_recovery(rows, before, target, *, state, marked, job_id, present):
    """Pure comparison against independently collected observations for one synthetic task."""
    _require(state in ('active', 'cleaning') and target.is_absolute() and target.name and job_id,
             'missing task context')
    pair = []
    for level, text in rows:
        # Startup Info already carries jobId. A path may itself contain spaces or field-like text.
        if level == 'INFO' and text.startswith('崩溃恢复开始：'):
            continue
        _require(job_id.casefold() not in text.casefold().replace(str(target).casefold(), ''), 'unexpected job identifier')
        if text.startswith('崩溃恢复：recoveryId'):
            event = _RECOVERY.fullmatch(text)
            _require(level == 'WARNING' and event, 'invalid recovery record')
            pair.append(event.groups())
    _require(len(pair) == 2, 'missing or duplicate recovery records')
    (identity, first, basis), (second_id, second, outcome) = pair
    _require(identity == second_id and (first, second) == ('decision', 'outcome')
             and not any(identity.encode('ascii') in old for old in before.values()), 'wrong order or stale recoveryId')
    marker = ('标记匹配，复核通过后尝试整目录清理' if marked else
              '未检出所有权标记，复核确缺时仅尝试顶层文件名清理')
    suffix = f' 产物目录={target}'
    _require(basis == f'产物判定为残缺，准备复核清理条件（状态={state}，锁存在且其进程已退出，{marker}）。' + suffix,
             'wrong recovery basis or target')
    observed = '产物目录保留或未清理完，请人工检查。' if present else '清理检查后未检出产物目录。'
    _require(outcome == observed + suffix, 'recovery outcome or target disagrees with disk')
    return identity


def recovery_pair(rows, before, target, *, state, marked, job_id):
    """Only true absence counts; permission failure, a link or a file is not a retained directory."""
    _require(target.is_absolute() and target.name and '..' not in target.parts, 'invalid recovery target')
    try:
        _plain(target, True)
    except FileNotFoundError:
        present = False
    else:
        present = True
    return match_recovery(rows, before, target, state=state, marked=marked, job_id=job_id, present=present)


def capture_task(data):
    """Observation only; never interrupt an in-flight scenario to retry a blocked read."""
    try:
        path = data / 'TaskState.json'
        _plain(path, False)
        return json.loads(path.read_text(encoding='utf-8-sig'))
    except (OSError, ValueError, AssertionError):
        return None  # Absence of pre-event evidence fails the check below.


def check_recovery(result, label, data, before, target, task, *, marked=True, minimum='Info'):
    """Adapt the strict check to the legacy result collectors. Never report raw task data."""
    try:
        _require(isinstance(task, dict) and isinstance(task.get('JobOutputDir'), str)
                 and Path(task['JobOutputDir']) == target and isinstance(task.get('JobId'), str),
                 'task snapshot does not match the observed directory')
        rows = log_delta(before, snapshot_logs(data), minimum)
        identity = recovery_pair(rows, before, target, state=task.get('JobState'), marked=marked, job_id=task['JobId'])
    except (AssertionError, OSError, ValueError) as error:
        result.add(label, False, str(error) if isinstance(error, AssertionError) else type(error).__name__)
    else:
        result.add(label, True, 'recoveryId=' + identity + ' decision → outcome')
