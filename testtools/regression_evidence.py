"""Pure verdicts for captured output. Never import or start a test driver here."""
import re


_FAILURE = re.compile(
    r'^(?:!!|FAIL(?:ED)?\b|ERROR\b|Traceback \(|BLOCKED_SAFE\b|NOT_EXECUTED\b|'
    r'\[(?:失败|未执行|FAIL|ERROR|BLOCKED_SAFE|✗|[A-Z]\d*)\]|TOTAL (?:PROBLEMS|ISSUES): [1-9])')


def _lines(rc, stdout, stderr=''):
    # Only stdout can provide evidence. Do not concatenate an incomplete line
    # with stderr, or let a cleanup traceback undo a failure by printing PASS.
    if rc != 0 or not stdout or '\ufffd' in stdout:
        return []
    lines = [s.strip() for s in stdout.splitlines() if s.strip()]
    if any(_FAILURE.match(s.strip()) for s in lines + (stderr or '').splitlines()):
        return []
    return lines


def _one(lines, prefix, pattern):
    matches = [s for s in lines if s.startswith(prefix)]
    return re.fullmatch(pattern, matches[0]) if len(matches) == 1 else None


def _ends(lines, *ending):
    return lines[-len(ending):] == list(ending) and all(lines.count(s) == 1 for s in ending)


def _sections(lines, pattern):
    return [m[1] for line in lines if (m := re.match(pattern, line))]


def _lifecycle(lines):
    # L2 deliberately permits a documented test_env migration notice instead of OK.
    if _sections(lines, r'=== (L\d+) ') != ['L%d' % i for i in range(1, 8)]:
        return False
    sections = re.split(r'(?m)^=== L\d+ .*? ===$', '\n'.join(lines))[1:]
    if len(sections) != 7 or not _ends(lines, 'L1–L7 静态检查通过，不代表动态套件获准运行', 'PASS'):
        return False
    for i, block in enumerate(sections, 1):
        if i == 2:
            rows = re.findall(r'(?m)^(?:OK +([\w.]+) 使用 Lifecycle|-- +([\w.]+) 用 test_env\.isolate_data_root（尚未迁到 Lifecycle，记为待迁移）)$', block)
            names = [a or b for a, b in rows]
            expected = ['run_regress.py', 'run_system_test.py', 'run_cs_probes.py', 'regress.py']
            if names not in (expected, expected + ['run_all.py']):
                return False
        elif len(re.findall(r'(?m)^OK +\S', block)) != 1:
            return False
    return re.search(r'(?m)^OK +包含全部 8 项关键条款$', sections[0]) is not None


def _name_stats(lines):
    # namecheck has exactly two nonempty stdout lines on success. Individual
    # categories may be empty, but zero identifiers is not a successful scan.
    if len(lines) != 2 or lines[-1] != '全部一致 ✓':
        return False
    m = re.fullmatch(r'统计: 私有实例字段 ([0-9]+)，静态字段 ([0-9]+)，常量 ([0-9]+)，属性 ([0-9]+)，方法 ([0-9]+)，局部变量 ([0-9]+)', lines[0])
    return bool(m and any(n.strip('0') for n in m.groups()))


def _appearance(lines):
    # 五项 OK 和三态配色明细必须各归其段。布局/词典数量来自子检查，不复制冻结表。
    divider = '=' * 74
    schema = (
        divider, '外观约束：颜色集中定义 / 布局未漂移 / 窗口结构完整', divider,
        '【A】颜色不在窗口里硬编码',
        r'OK +未发现调色、默认色和预设以外的 C# 颜色硬编码',
        r'OK +XAML 内联色值 [1-9][0-9]* 个，与基线一致',
        r'ResultFailure +#C0392B +✓', r'ResultWarning +#B8860B +✓', r'ResultSuccess +#1E883B +✓',
        '分支顺序与数量: Failed → Warning → default ✓',
        '【B】XAML 布局属性未漂移',
        r'OK +布局属性 ([1-9][0-9]{0,8}) 处、([1-9][0-9]{0,8}) 种取值，逐文件、控件和属性计次与基线一致（(.+)）',
        '【C】窗口结构与字符串键', r'OK +三语键完全一致（各 [1-9][0-9]* 个）',
        r'OK +所有 x:Class 都有对应的 partial class', divider, '颜色集中定义、布局未漂移、窗口结构完整', 'PASS',
    )
    rows = [re.fullmatch(pattern, line) for pattern, line in zip(schema, lines)]
    if len(lines) != len(schema) or not all(rows):
        return False
    total, kinds, details = rows[11].groups()
    entries = [re.fullmatch(r'((?:[\w-]+/)*[\w.-]+\.xaml)=([1-9][0-9]{0,8})', item)
               for item in details.split(', ')]
    return (all(entries) and len({item[1] for item in entries}) == len(entries)
            and int(kinds) <= int(total) == sum(int(item[2]) for item in entries))


def accepted(tool, process):
    """Check tool-specific rows, counts and the unique final verdict together."""
    lines = _lines(process.returncode, process.stdout, process.stderr)
    if not lines:
        return False
    oks = [s for s in lines if s.startswith('OK ')]
    if tool == 'namecheck':
        return _name_stats(lines)
    if tool == 'lifecyclecheck':
        return _lifecycle(lines)
    if tool == 'cleanlinesscheck':
        return bool(_one(lines, '参与检查 ', r'参与检查 [1-9]\d* 个 \.cs（排除 \d+ 个自动生成文件）')
                    and _sections(lines, r'【(K\d+)】') == ['K1', 'K2', 'K3', 'K4']
                    and len(oks) == 4 and _ends(lines, '空行/空白/Tab/大括号风格全部合规', 'PASS'))
    if tool == 'appearancecheck':
        return (not process.stderr and not getattr(process, 'timed_out', False)
                and getattr(process, 'timeout', False) is not True and _appearance(lines))
    if tool == 'releaseaudit':
        return bool(_one(lines, '期望:', r'期望: +Release（钩子应全部消失）') and len(oks) == 7
                    and len(set(oks)) == 7 and sum('已移除' in s or '已从交付物移除' in s for s in oks) == 5
                    and _one(lines, '类型总数:', r'类型总数: [1-9]\d*') and _ends(lines, 'PASS'))
    if tool == 'archcheck':
        return bool(_one(lines, '源文件 ', r'源文件 [1-9]\d* 个') and len(oks) == 6
                    and _sections(lines, r'【(A\d+)】') == ['A1', 'A2', 'A3', 'A4', 'A6', 'A5']
                    and _ends(lines, '同一份知识都只有一处，且刻意的解耦未被误伤', 'PASS'))
    if tool == 'hashcore_check':
        counts = _sections(oks, r'OK +([1-9]\d*) 个(?:核心|具体核心|标识)')
        return bool(_sections(lines, r'【(H\d+)】') == ['H1', 'H2', 'H3', 'H4', 'H5']
                    and len(oks) == 5 and len(counts) == 3 and '核心文件 %s 个' % counts[0] in lines
                    and oks[-1].endswith('在 %s 个合法 id 中' % counts[2]) and _ends(lines, 'Hash 核心族一致', 'PASS'))
    if tool == 'cmdcontract_check':
        return (len(oks) == len(set(oks)) == 15 and _sections(lines, r'【(\d+)】') == list('12345')
                and _ends(lines, '全部符合命令行契约', 'PASS'))
    if tool == 'shellconst_check':
        return ([' '.join(s.split()) for s in oks] == ['OK CLSID 一致', 'OK Handler 名一致', 'OK 四条 shellex 残留路径齐全']
                and _ends(lines, 'C# 与 C++ 的 CLSID / Handler 名完全一致', 'PASS'))
    if tool == 'configkeycheck':
        return ('三处键集合完全一致 ✓' in lines and 'AppConfig 持久化属性 19 个' in lines
                and _ends(lines, '全部属性都参与了读写 ✓', 'PASS'))
    if tool == 'guardcheck':
        blocked = _sections(lines, r'(.+?) +✓ 已拦住')
        required = ['含源码文件的目录', '路径不含标记串', '受控根本身', '工程目录']
        return (blocked in (required, required + ['桌面']) and sum('✓ 已放行' in s for s in lines) == 1
                and any(re.match(r'合法临时目录（应放行） +✓ 已放行', s) for s in lines)
                and sum(s.startswith('✓ ') for s in lines) == 4 and not any('!!' in s for s in lines)
                and _ends(lines, '破坏性操作防护完好 ✓', 'D20 保持回归保护'))
    if tool == 'behaviorcheck':
        ids = _sections(lines, r'✓ +(BC\d+) ')
        return (len(ids) == 33 and set(ids) == {'BC%d' % i for i in range(1, 34)}
                and sum(s.startswith('检查项 ') for s in lines) == 1
                and _ends(lines, '检查项 33 条，成立 33 条，不成立 0 条', '全部成立 ✓'))
    if tool == 'regioncheck':
        longs = _one(lines, '超长 region:', r'超长 region: (\d+)')
        if not longs or not _one(lines, '扫描文件 ', r'扫描文件 [1-9]\d* 个，region \d+ 个'):
            return False
        tail = ['配对/嵌套问题: 0', longs[0]]
        if longs[1] == '0':
            tail.append('结构全部符合 ✓')
        return (sum(s.startswith('配对/嵌套问题:') for s in lines) == 1
                and str(sum(s.startswith('-- ') for s in lines)) == longs[1] and _ends(lines, *tail))
    if tool == 'regress':
        return (_sections(lines, r'##### (T\d+): .+ #####') == ['T%02d' % i for i in range(1, 23)]
                and sum(s.startswith('TOTAL ISSUES:') for s in lines) == 1 and _ends(lines, 'TOTAL ISSUES: 0'))
    if tool == 'cs_check':
        return bool(_one(lines, '扫描文件 ', r'扫描文件 [1-9]\d* 个') and len(lines) >= 3
                    and re.fullmatch(r'REGISTERED: \d+', lines[-1]) and _ends(lines, 'TOTAL PROBLEMS: 0', lines[-1]))
    if tool in ('langkeycheck', 'tipcheck'):
        return (_ends(lines, 'TOTAL PROBLEMS: 0') and sum(s.startswith('TOTAL PROBLEMS:') for s in lines) == 1
                and any(re.search(r'代码取用 [1-9]\d* 个键' if tool == 'langkeycheck' else r'^词典: .*=[1-9]\d* 条', s) for s in lines))
    raise ValueError('unknown evidence contract: ' + tool)


# Fixed plan, never derived from the observed results or a possibly shortened loop.
# 30 regression entry calls: 29 single results and one call emitting 32 results.
REGRESS_SPECIAL_COUNT = 32
REGRESS_EXPECTED = 29 + REGRESS_SPECIAL_COUNT
DUAL_BUILDS = ('Debug', 'Release')
DUAL_COUNTS = {'run_regress.py': REGRESS_EXPECTED, 'run_system_test.py': 20, 'run_cs_probes.py': 34}
DUAL_PLAN = tuple((b, s) for b in DUAL_BUILDS for s in DUAL_COUNTS) + (('both', 'legacy_suites.py'),)
PROBES = ('langcheck resultprobe guardprobe hashprobe jsonrt crosspollute nullhard volumetmp '
          'batchcontract stream_parts watchdog_probe config_probe password_prompt state_probe queue_probe '
          'size_probe batchprog verify progprep progprep progprep chromecheck taborder dragprobe uiwidth '
          'move_probe portable shellcheck scopeprobe iconprobe dataprobe menuprobe shellproto bench').split()
RELEASE_SKIPS = frozenset('resultprobe guardprobe hashprobe crosspollute nullhard volumetmp batchprog '
                           'verify progprep chromecheck taborder dragprobe'.split())
LEGACY_CASES = ('roundtrip_test.py', 'password_adopt_test.py', 'extract_partial_test.py',
                'cmd_escape_test.py', 'cmd_real_test.py', 'archive_security_test.py',
                'overwrite_resource_test.py', 'cancel_residue_test.py', 'heuristic_probe.py')


def legacy_ok(rc, out, err=''):
    lines = _lines(rc, out, err)
    markers = _sections(lines, r'--- (\w+) ---$')
    if markers != list(DUAL_BUILDS) or not _ends(lines, '共 18 项，通过 18，失败 0', 'PASS'):
        return False
    if sum(s.startswith('共 ') for s in lines) != 1 or any('跳过（未构建' in s for s in lines):
        return False
    split = lines.index('--- Release ---')
    return all(tuple(_sections(part, r'OK +(\S+) +')) == LEGACY_CASES
               for part in (lines[lines.index('--- Debug ---'):split], lines[split:]))


def suite_evidence(build, script, rc, out):
    """Return (passed/completed, documented skips) or None for bad/missing evidence."""
    if (build, script) not in DUAL_PLAN:
        return None
    if script == 'legacy_suites.py':
        return (18, 0) if legacy_ok(rc, out) else None
    lines = _lines(rc, out)
    target = _one(lines, '被测程序', r'被测程序 *: .*[/\\]' + build + r'[/\\]Auto7z\.exe')
    n = DUAL_COUNTS[script]
    if not target or any('[失败]' in s or '[未执行]' in s or '[BLOCKED_SAFE]' in s for s in lines):
        return None
    if script != 'run_cs_probes.py':
        title = ('回归' if script == 'run_regress.py' else '系统') + '测试汇总:'
        summary = _one(lines, title, title + ' %d 项, 失败 0 项' % n)
        if not summary or '##### 清理临时产物 #####' not in lines:
            return None
        before = lines[:lines.index(summary[0])]
        after = lines[lines.index(summary[0]) + 1:lines.index('##### 清理临时产物 #####')]
        rows = [s for s in after if s.startswith('[通过] ')]
        if len(rows) == n and len(set(rows)) == n and rows == [s for s in before if s.startswith('[通过] ')]:
            return n, 0
        return None
    m = _one(lines, '合计', r'合计 34 项：通过/完成 ([1-9]\d?)，失败 0，跳过 (\d{1,2})')
    if not m:
        return None
    good, skipped = map(int, m.groups())
    rows = [s for s in lines[:lines.index(m[0])] if re.match(r'\S+ +\[(通过|完成|跳过)\] ', s)]
    skips = [s for s in rows if '[跳过]' in s]
    if good + skipped != n or len(rows) != n or len(skips) != skipped or [s.split()[0] for s in rows] != PROBES:
        return None
    if [s.split()[0] for s in rows if '[完成]' in s] != ['bench']:
        return None
    if not all('(%s)' % lang in row for lang, row in zip(('zh-CN', 'zh-TW', 'en-US'), rows[18:21])):
        return None
    # The child already checks actual execution and RELEASE_NO_TEST_HOOK.
    # A skipped invocation is not a pass, nor is a missing dependency an allowed skip.
    if skips and (build != 'Release' or not all(s.split()[0] in RELEASE_SKIPS and
                                              s.endswith('← Release 构建无测试钩子') for s in skips)):
        return None
    return good, skipped


def dual_complete(ledger):
    if tuple(key for key, _ in ledger) != DUAL_PLAN:
        return False
    for (build, script), result in ledger:
        if not result:
            return False
        good, skipped = result
        if good <= 0 or skipped < 0 or good + skipped != DUAL_COUNTS.get(script, 18):
            return False
        if skipped and (build, script) != ('Release', 'run_cs_probes.py'):
            return False
    return True


def missing_builds(project):
    return [b for b in DUAL_BUILDS if not (project / 'bin' / b / 'Auto7z.exe').is_file()]
