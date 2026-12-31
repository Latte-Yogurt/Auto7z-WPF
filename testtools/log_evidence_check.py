"""In-memory counterexamples for the evidence parser. No product, file setup, cleanup or subprocesses."""
from pathlib import PureWindowsPath
import unittest

from log_evidence import log_delta, match_recovery


NORMAL = 'Auto7z_2026-12-31.log'
ISSUE = 'Auto7z_Issue_2026-12-31.log'
TASK = PureWindowsPath(r'C:\synthetic\中文 [path]\fragment-name stage=decision')
ID = '0123456789abcdef' * 2
PREFIX = '崩溃恢复：recoveryId=' + ID + ' stage='
SUFFIX = ' 产物目录=' + str(TASK)
DECISION = PREFIX + 'decision 产物判定为残缺，准备复核清理条件（状态=active，锁存在且其进程已退出，标记匹配，复核通过后尝试整目录清理）。' + SUFFIX
MISSING = DECISION.replace('标记匹配，复核通过后尝试整目录清理', '未检出所有权标记，复核确缺时仅尝试顶层文件名清理')
REMOVED = PREFIX + 'outcome 清理检查后未检出产物目录。' + SUFFIX
RETAINED = PREFIX + 'outcome 产物目录保留或未清理完，请人工检查。' + SUFFIX


def line(level, text):
    return f'2026-12-31 09:08:07 [{level}]：{text}\r\n'.encode()


def compare(messages, present=False, marked=True, prior=b''):
    before = {ISSUE: prior}
    rows = log_delta(before, {ISSUE: prior + b''.join(line('WARNING', m) for m in messages)}, 'Warning')
    return match_recovery(rows, before, TASK, state='active', marked=marked, job_id='private-job', present=present)


class LogEvidenceCheck(unittest.TestCase):
    def test_threshold_and_channel(self):
        info = line('INFO', 'WD.START sample')
        warning = line('WARNING', 'WD.NO_LOCK sample')
        error = line('ERROR', 'failure')
        self.assertEqual(len(log_delta({}, {NORMAL: info, ISSUE: warning + error}, 'Info')), 3)
        self.assertEqual(len(log_delta({NORMAL: info}, {NORMAL: info, ISSUE: warning + error}, 'Warning')), 2)
        self.assertEqual(log_delta({}, {ISSUE: error}, 'Error'), [('ERROR', 'failure')])
        for level, name, raw in [('Warning', NORMAL, info), ('Error', ISSUE, warning), ('Info', ISSUE, info),
                                 ('Info', NORMAL, error), ('Info', NORMAL, b''), ('Info', ISSUE, b'\xef\xbb\xbf' + error),
                                 ('Info', ISSUE, error[:-1]), ('Info', ISSUE, error + b'forged\n')]:
            with self.subTest(level=level, name=name, size=len(raw)), self.assertRaises(AssertionError):
                log_delta({}, {name: raw}, level)
        with self.assertRaises(AssertionError):
            log_delta({NORMAL: info}, {NORMAL: b'new\n'}, 'Info')
        with self.assertRaises(UnicodeDecodeError):
            log_delta({}, {ISSUE: b'\xff\n'}, 'Info')

    def test_pair_and_real_outcome_contract(self):
        self.assertEqual(compare([DECISION, 'another warning: ' + str(TASK), REMOVED]), ID)
        self.assertEqual(compare([MISSING, RETAINED], present=True, marked=False), ID)
        for msgs in [[], [DECISION], [REMOVED, DECISION], [DECISION, REMOVED, REMOVED],
                     [DECISION, REMOVED.replace(ID, 'a' * 32)], [MISSING, REMOVED], [DECISION, RETAINED],
                     [DECISION.replace('active', 'cleaning'), REMOVED], [DECISION, REMOVED + str(TASK)],
                     [DECISION.replace(SUFFIX, ''), REMOVED], [DECISION, REMOVED.replace(str(TASK), '[path]')],
                     [DECISION, REMOVED.replace(str(TASK), str(TASK.parent / 'other'))], [DECISION, 'private-job', REMOVED],
                     [DECISION, PREFIX + 'outcome broken', REMOVED], [DECISION, REMOVED + '\u2028forged'],
                     [DECISION, REMOVED + '\r\nforged'], [DECISION, REMOVED.replace(ID, ID.upper())]]:
            with self.subTest(messages=msgs), self.assertRaises(AssertionError):
                compare(msgs)
        with self.assertRaises(AssertionError):
            compare([DECISION, REMOVED], prior=line('WARNING', DECISION))

    def test_info_start_and_unc_target(self):
        target = PureWindowsPath(r'\\server\share\目录 recoveryId=x')
        start = '崩溃恢复开始：lock=在，state=active，jobId=private-job，产物目录=' + str(target)
        events = b''.join(line('WARNING', m.replace(str(TASK), str(target))) for m in (DECISION, REMOVED))
        rows = log_delta({}, {NORMAL: line('INFO', start), ISSUE: events}, 'Info')
        self.assertEqual(match_recovery(rows, {}, target, state='active', marked=True,
                                        job_id='private-job', present=False), ID)


if __name__ == '__main__':
    unittest.main()
