#!/usr/bin/env python3
"""只读检查错误资源、诊断映射和异常标记；无需构建或加载产品。

在项目副本运行 python -I -S -B -X utf8 testtools/error_message_selftest.py。
这是静态契约检查；不代替 log_hygiene_probe 的实际 VM、日志和进程验证。
"""
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
if __name__ == '__main__':
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(HERE))
from langkeycheck import _CS_TOKEN, _arguments, code_keys, load_language_keys


FORMATS = {'en-US': '{0} (exit code: {1})', 'zh-CN': '{0}（退出码：{1}）', 'zh-TW': '{0}（結束碼：{1}）'}
EXCEPTIONS = {
    'ViewModel/Auto7zViewModel.Feedback.cs': {'Err_TaskUnexpected', 'Err_ComponentPreparation'},
    'Services/FileSystemHelper.cs': {'Err_PathTooLong'},
    'ViewModel/Auto7zViewModel.ArchiveOutputs.cs': {'Err_ChecksumUnexpected'},
    'Views/AboutWindow.xaml.cs': {'Err_OpenLink'},
    'ViewModel/MainWindowViewModel.cs': {'Err_PortableSwitchUnexpected'},
}


def require(ok, detail):
    if not ok:
        raise ValueError(detail)


def tokens(text):
    return [m for m in _CS_TOKEN.finditer(text) if not m[0].startswith(('//', '/*'))]


def unique(pairs, count, name):
    result = dict(pairs)
    require(len(result) == len(pairs) == count, name + ' 数量不对或存在重复')
    return result


def check_routes(probe, command, feedback):
    # 独立期望放在探针的分组表，不从产品生成测试值；静态检查还要抓到未纳入探针的新别名。
    # 去掉注释并统一标记间距，保留字符串内部的空格；不依赖源码行号或别名顺序。
    probe, command, feedback = (' '.join(t[0] for t in tokens(src)) for src in (probe, command, feedback))
    groups = re.findall(r'new \[ \] \{ ("Err_\w+"(?: , "[^"]+")+) \}', probe)
    rows = [re.findall(r'"([^"]+)"', group) for group in groups]
    expected = unique([(marker, key) for key, *markers in rows for marker in markers], 56, '探针别名')
    aliases = unique(re.findall(r'\( "([^"]+)" , CommandFailure \. (\w+) \)', command), 56, '命令诊断')
    keys = unique(re.findall(r'case CommandFailure \. (\w+) : return EnumText \. GetResourceText \( "(\w+)" , fallback \) ;',
                             feedback), 21, '显示分类')
    require(len(set(keys.values())) == 21 and set(aliases.values()) == keys.keys(), '显示分类合并或漏测')
    require({name: keys[kind] for name, kind in aliases.items()} == expected, '诊断映射与探针不一致')
    # 无 WPF 宿主不能观察真实窗口；另守住当前双端传参，防止只改回 GUI 显示而 CLI 仍为绿。
    route = feedback.partition('private void FailFromCommand (')[2].partition(' # endregion')[0]
    report = feedback.partition('private void ReportError (')[2].partition('private void LogSevenZipWarning (')[0]
    require('string detail = CommandFailureForDisplay ( failure ) ;' in route
            and 'ReportError ( detail , logDetail ) ;' in route and 'ReportTaskResult ( false , detail ) ;' in route
            and '_messageService . ShowError ( detail , out string log ) ;' in report
            and 'MessageService . FormatError ( logDetail )' in report, 'GUI、控制台与技术日志未独立传参')
    return set(keys.values()) | {'Err_SevenZipExitCodeFormat', 'Err_SevenZipFailure'}


def task_keys(text, path):
    # Mark 第二个实参是间接取键点。不能只检查异常构造器里的键，否则写错标记仍会判绿。
    ts = tokens(text)
    for i, m in enumerate(ts):
        if m[0] != 'TaskErrors' or [t[0] for t in ts[i + 1:i + 4]] != ['.', 'Mark', '(']:
            continue
        args = _arguments(ts, i + 4)
        require(len(args) == 2 and len(args[1]) == 1 and re.fullmatch(r'"Err_\w+"', args[1][0]),
                path + ' Mark 必须使用唯一字面键')
        key = args[1][0][1:-1]
        inner = [k for k, _, _ in code_keys(' '.join(args[0]), path, ('GetErrorText',))]
        slots = 0
        if args[0] == ['new', 'ArgumentException', '(', 'NullArgumentError', ')']:
            inner = ['Err_SevenZipNullArgument']
        elif len(inner) == 1:
            constructor = tokens(' '.join(args[0]))
            slots = len(_arguments(constructor, args[0].index('GetErrorText') + 2)) - 2
            require(slots in (0, 1), path + ' 只允许无参数或单路径标记')
        require(inner == [key], path + ' 异常构造与显示键不一致：' + key)
        yield key, slots


def check(project, probe):
    values = {}
    lang = load_language_keys(project, values)
    require(lang.keys() == FORMATS.keys() and all(s == lang['en-US'] for s in lang.values()), '三语词典集合不一致')
    sources = {file: (project / file).read_text(encoding='utf-8-sig') for file in (
        *EXCEPTIONS, 'Services/CommandResult.cs', 'Services/SevenZipService.cs', 'Services/SevenZipComponents.cs',
        'ViewModel/Auto7zViewModel.Tasks.cs', 'ViewModel/Auto7zViewModel.Compression.cs',
        'ViewModel/Auto7zViewModel.Extraction.cs')}
    vm = 'ViewModel/Auto7zViewModel.Feedback.cs'
    routes = check_routes(probe, sources['Services/CommandResult.cs'], sources[vm])
    used = {path: {key for key, _, _ in code_keys(text, path)} for path, text in sources.items()}
    for path, keys in EXCEPTIONS.items():
        require(keys <= used[path], path + ' 缺少直接取键：' + str(sorted(keys - used[path])))
    require(routes <= used[vm], '命令失败显示缺少直接取键')
    marked = [key for path, text in sources.items() for key in task_keys(text, path)]
    slots = dict(marked)
    require(len(marked) == 26 and len(slots) == len(set(marked)) and slots.keys() <= set.union(*used.values()),
            '任务异常标记点、参数或对应资源调用不符')
    required = routes.union(*EXCEPTIONS.values())
    for lang, table in values.items():
        for key in required | slots.keys():
            value = table.get(key, '')
            require(value.strip() and value.splitlines() == [value], lang + ' 缺键、空值或多行：' + key)
            if key == 'Err_SevenZipExitCodeFormat':
                require(value == FORMATS[lang], lang + ' 退出码模板不符')
            elif key in required:
                han = re.search(r'[\u3400-\u9fff]', value)
                require('exit=' not in value.lower() and not re.search(r'[{}]', value)
                        and (not han if lang == 'en-US' else han and not re.search(
                            r'[A-Za-z]', value.replace('7-Zip', '').replace('CRC', ''))), lang + ' 原因串混用语言或参数：' + key)
            else:
                require(value.count('{0}') == slots[key] and not re.search(r'[{}]', value.replace('{0}', '')),
                        lang + ' 标记路径参数不符：' + key)
    print('PASS 三语各 %d 键；56 别名，%d 命令键，%d 非命令键，%d 个标记点（%d 键）' % (
        len(values['en-US']), len(routes), len(required - routes), len(marked), len(slots)))


if __name__ == '__main__':
    check(HERE.parent / 'Auto7z_WPF' / 'Auto7z_WPF', (HERE / 'log_hygiene_probe.cs').read_text(encoding='utf-8-sig'))
