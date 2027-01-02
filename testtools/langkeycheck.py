#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""资源键完整性检查：代码取用的键必须存在于三语词典里。

为什么需要它：`find_dead2.py` 只做三语词典**互相**差集，从不与代码实际取用的
键集合比对。三份词典同时缺同一个键时，它会报「一致」，而代码里取不到该键、
静默回落到硬编码文案——这个缺陷已经真实发生过两次。

用法：
    python langkeycheck.py [源码目录]
退出码：0 = 全部存在，1 = 有缺失
"""
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

HERE = Path(__file__).resolve().parent
DEFAULT_PROJECT = HERE.parent / "Auto7z_WPF" / "Auto7z_WPF"


def is_focus_ring(style, wpf):
    """Accept only the link-local visual overlay, never arbitrary inline styles."""
    def shape(node):
        return node.tag, node.attrib, [shape(child) for child in node]

    def setter(prop, value):
        return wpf + 'Setter', {'Property': prop, 'Value': value}, []

    trigger = (wpf + 'DataTrigger', {
        'Binding': '{Binding Tag, RelativeSource={RelativeSource AncestorType=Grid}}', 'Value': 'True'},
        [setter('BorderBrush', '{DynamicResource Focus}'), setter('BorderThickness', '2')])
    return shape(style) == (wpf + 'Style', {'TargetType': 'Border'}, [
        setter('BorderThickness', '0'), (wpf + 'Style.Triggers', {}, [trigger])])

# 取用语言资源键的全部入口
ACCESSORS = (
    "GetResourceText", "GetErrorText", "GetFormattedText",
    "TryFindResource", "FindResource", "GetConsoleText",
)


def load_language_keys(project, values=None):
    lang_dir = project / "Resources" / "Languages"
    if not lang_dir.is_dir():
        return {}
    result = {}
    attr = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
    for path in sorted(lang_dir.glob('*.xaml')):
        entries = [(node.get(attr), node.text or '') for node in ET.parse(path).getroot() if attr in node.attrib]
        table = dict(entries)
        if not table or len(table) != len(entries):
            raise ValueError(path.name + '：语言词典为空或顶层键重复')
        result[path.stem] = set(table)
        if values is not None:
            values[path.stem] = table
    return result


# DataDirectoryMover 把键、兜底和参数保存到 MigrationWarning，闸外才经委托取词。
# 只认此源文件里的两个助手，不能把分隔符、兜底、注释或其他方法中的普通字符串当成键。
_WARNING_SLOTS = {'SetWarning': 0, 'PrependWarning': 1}
_CS_TOKEN = re.compile(r'''//[^\r\n\x85\u2028\u2029]*|/\*[\s\S]*?\*/|(?:\$@|@\$|@)"(?:""|[^"])*"|'''
                       r'''\$?"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'|\w+|\S''')


def _arguments(tokens, start):
    # 分离最外层逗号。括号、索引、初始化器与字符串中的逗号仍属于原参数。
    pairs = {'(': ')', '[': ']', '{': '}'}
    stack, args = [], [[]]
    for i in range(start, len(tokens)):
        token = tokens[i][0]
        if token == ')' and not stack:
            return args
        if token == ',' and not stack:
            args.append([])
            continue
        if token in pairs:
            stack.append(pairs[token])
        elif token in (')', ']', '}') and (not stack or token != stack.pop()):
            break
        args[-1].append(token)
    raise ValueError('取键调用括号不匹配')


def code_keys(text, location, accessors=ACCESSORS, *, migration=False):
    """返回（键、取用点、迁移格式信息或 None）；只处理可静态确定的字面量。"""
    if not migration and not any(name in text for name in accessors):
        return
    tokens = [m for m in _CS_TOKEN.finditer(text) if not m[0].startswith(('//', '/*'))]
    if migration and any(m[0] == '#' for m in tokens):
        raise ValueError(location + '：迁移调用含未核对的预处理指令')
    for i, match in enumerate(tokens[:-1]):
        name = match[0]
        indirect = migration and name in _WARNING_SLOTS
        if not (indirect or name in accessors) or tokens[i + 1][0] != '(':
            continue
        if i and tokens[i - 1][0] == 'void':
            continue  # 方法声明
        if indirect and i >= 2 and tokens[i - 1][0] == '.' and tokens[i - 2][0] != 'DataDirectoryMover':
            continue  # 其他类型的同名方法不是迁移委托。
        site = '%s:%d' % (location, text.count('\n', 0, match.start()) + 1)
        args = _arguments(tokens, i + 2)
        if name == 'SetResourceReference':
            if len(args) == 2 and re.fullmatch(
                    r'(?:\w+\.)?(?:Text|ToolTip|Name|HelpText|ItemStatus|Content)Property', ''.join(args[0])):
                # 仅识别直接值和条件表达式的结果；不把条件中的比较字符串算作资源键。
                expr = args[1]
                for pos, token in enumerate(expr):
                    if (token.startswith(('"', '@"')) and (not pos or expr[pos - 1] in ('?', ':', '('))
                            and (pos + 1 == len(expr) or expr[pos + 1] in (':', ')'))):
                        yield token.removeprefix('@')[1:-1], site, None
            continue
        slot = _WARNING_SLOTS[name] if indirect else int(name == 'SetToolTip')
        key = args[slot] if slot < len(args) else []
        if len(key) != 1 or not key[0].startswith(('"', '@"')):
            if indirect:
                raise ValueError(site + '：迁移键不是指定槽位的单个字面量')
            continue
        detail = None
        if indirect:
            fallback = args[slot + 1] if slot + 1 < len(args) else []
            if (len(fallback) != 1 or not fallback[0].startswith(('"', '@"')) or not all(args)):
                raise ValueError(site + '：迁移兜底或实参无法静态核对')
            detail = (fallback[0].removeprefix('@')[1:-1], len(args) - slot - 2)
        yield key[0].removeprefix('@')[1:-1], site, detail


def warning_problems(warnings, values):
    # 当前契约是无格式修饰的编号槽，每个实参各一次；允许译文换序和成对转义花括号。
    for key, site, (fallback, count) in warnings:
        templates = {'fallback': fallback, **{lang: table.get(key) for lang, table in values.items()}}
        for name, text in templates.items():
            if text is None:
                continue  # 三语缺键由各自的差集检查报告。
            tokens = re.findall(r'\{\{|\}\}|\{[0-9]+\}|[{}]', text)
            slots = sorted(t[1:-1] for t in tokens if t not in ('{{', '}}'))
            if not text.strip() or slots != sorted(map(str, range(count))):
                yield f'{site} {name} {key}：占位符与 {count} 个迁移实参不符'


def load_used_keys(project, warnings=None):
    used = {}
    for cs in project.rglob("*.cs"):
        if any(part in ("obj", "objgui", "objwatchdog", "bin", "publish") for part in cs.relative_to(project).parts):
            continue
        mover = cs == project / 'Services' / 'DataDirectoryMover.cs'
        for key, site, detail in code_keys(cs.read_text(encoding='utf-8-sig'), cs.name, migration=mover):
            used.setdefault(key, []).append(site)
            if detail is not None and warnings is not None:
                warnings.append((key, site, detail))
    return used


def check_xaml(project, language_keys):
    """区分 UI 资源与语言词典，同时检查设计器样例和模板中的资源引用。"""
    shared = project / 'Resources' / 'WindowDirectory' / 'UIResource.xaml'
    key = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
    wpf = '{http://schemas.microsoft.com/winfx/2006/xaml/presentation}'
    style_tag = wpf + 'Style'
    ui = ET.parse(shared).getroot()
    ui_keys = {item.get(key) for item in ui if item.get(key)}
    problems = []
    styles = set()
    used_styles = set()
    # 模板生成的文字不能显式指定 Style。只在设置侧栏把共享样式映射到 TextBlock 类型键。
    local = '{clr-namespace:Auto7z_WPF}'
    xname = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
    viewport_style = 'SettingsGeneratedTextStyle'
    text_style = ui.find(f"{style_tag}[@{key}='{viewport_style}'][@TargetType='TextBlock']")
    if text_style is None or text_style.find(
            f"{wpf}Setter[@Property='AutomationProperties.IsOffscreenBehavior'][@Value='FromClip']") is None:
        problems.append(f'{shared.name}: {viewport_style} 必须按视口裁剪判定屏幕外文字')
    text_properties = {'Text', 'Header', 'Content', 'Title', 'ToolTip', 'AutomationProperties.Name',
                       'AutomationProperties.HelpText', 'AutomationProperties.ItemStatus'}
    for path in [shared, project / 'App.xaml', *sorted((project / 'Views').rglob('*.xaml'))]:
        root = ui if path == shared else ET.parse(path).getroot()
        # These are focus decorations, not named reusable resource entries.
        # Match the owning scope and complete shape, never just a type name.
        focus_styles = set()
        if path == shared:
            captions = [s for s in ui if s.tag == style_tag and s.attrib == {'TargetType': 'local:CaptionButton'}]
            if len(captions) == 1 and len(captions[0]) == 1:
                setter = captions[0][0]
                if setter.tag == wpf + 'Setter' and not len(setter) and setter.attrib == {
                        'Property': 'FocusVisualStyle', 'Value': '{x:Null}'}:
                    focus_styles.add(captions[0])
            if len(focus_styles) != 1:
                problems.append(f'{path.name}: CaptionButton 必须仅有一个自绘焦点类型样式')
        elif path == project / 'Views' / 'AboutWindow.xaml':
            for link in ('GithubLink', 'LicenseLink'):
                grids = [grid for grid in root.iter(wpf + 'Grid')
                         if grid.get('Tag') == '{Binding (local:TabFocus.Visible), ElementName=' + link + '}'
                         and grid.find(f"{local}AboutLink[@{xname}='{link}']") is not None]
                if len(grids) != 1:
                    problems.append(f'{path.name}: 焦点绑定不唯一: {link}')
                    continue
                rings = grids[0].findall(f"{wpf}Border[@IsHitTestVisible='False']/{wpf}Border.Style/{style_tag}")
                if len(rings) != 1 or not is_focus_ring(rings[0], wpf):
                    problems.append(f'{path.name}: 焦点环作用域或触发器不符: {link}')
                else:
                    focus_styles.add(rings[0])
        if root.tag == wpf + 'Window':
            design = '{http://schemas.microsoft.com/expression/blend/2008}'
            if root.get('Style') != '{StaticResource WindowBoardStyle}' or any(
                    design + a in root.attrib for a in ('Width', 'Height', 'DesignWidth', 'DesignHeight')):
                problems.append(f'{path.name}: 设计画板与运行时必须共享窗口样式和尺寸约束')
            if path.name == 'MainWindow.xaml':
                columns = root.findall(f".//{wpf}Grid[@{xname}='RootGrid']/{wpf}Grid.ColumnDefinitions/{wpf}ColumnDefinition")
                panel = root.find(f".//{local}SettingsPanel[@{xname}='SidePanel']")
                if (root.get('Width'), root.get('Height')) != ('520', '260') or (
                        [c.get('Width') for c in columns] != ['*', '*'] or panel is None or panel.get('Visibility', 'Visible') != 'Visible'):
                    problems.append(f'{path.name}: 主窗设计画板必须完整展示两个等宽区域')
            elif root.get('SizeToContent') != 'Height' or 'Height' in root.attrib or 'MinHeight' not in root.attrib:
                problems.append(f'{path.name}: 辅助窗口必须保留自适应高度和最小高度')
        aliases = []
        if path == project / 'Views' / 'MainWindow.xaml':
            resources = root.find(f".//{local}SettingsPanel[@{xname}='SidePanel']/{local}SettingsPanel.Resources")
            if resources is not None:
                aliases = [item for item in resources if item.get(key) == '{x:Type TextBlock}'
                           and item.tag == wpf + 'StaticResource'
                           and item.get('ResourceKey') == viewport_style]
            if len(aliases) != 1:
                problems.append(f'{path.name}: 设置侧栏必须局部引用 {viewport_style}')
            else:
                used_styles.add(viewport_style)
        for node in root.iter():
            tag = node.tag.rsplit('}', 1)[-1]
            if tag == 'StaticResource' and node.get(key, '').startswith('{x:Type ') and node not in aliases:
                problems.append(f'{path.name}: 不允许在此处隐式映射类型样式: {node.get(key)}')
            if node.tag == style_tag and node not in focus_styles:
                name = node.get(key, '')
                if path != shared or node not in ui or not name or name.startswith('{') or name in styles:
                    problems.append(f'{path.name}: 样式必须在共享字典顶层使用唯一名称: {name or node.get("TargetType")}')
                # 未命名样式已在上面报告，不把空串误计为一个未被引用的共享样式。
                if name:
                    styles.add(name)
            for attr, value in node.attrib.items():
                prop = attr.rsplit('}', 1)[-1]
                if tag == 'Setter' and prop == 'Value':
                    prop = node.get('Property', '')
                if prop in text_properties and not value.startswith('{'):
                    problems.append(f'{path.name}: {tag}.{prop} 存在硬编码文本')
                if prop in ('Style', 'BasedOn', 'ItemContainerStyle'):
                    style = re.fullmatch(r'\{(?:Static|Dynamic)Resource (\w+)\}', value)
                    if style:
                        used_styles.add(style[1])
                    else:
                        problems.append(f'{path.name}: {tag}.{prop} 必须显式引用命名样式')
                for kind, name in re.findall(r'\{(Static|Dynamic)Resource (\w+)\}', value):
                    if name in language_keys and kind != 'Dynamic':
                        problems.append(f'{path.name}: 语言资源 {name} 未动态加载')
                    elif name not in ui_keys and name not in language_keys:
                        problems.append(f'{path.name}: 缺失资源 {name}')
    for cs in (project / 'Views').rglob('*.cs'):
        used_styles.update(re.findall(r'SetResourceReference\((?:FrameworkElement\.)?StyleProperty,\s*"(\w+)"',
                                      cs.read_text(encoding='utf-8-sig')))
    for name in sorted(used_styles - styles):
        problems.append('引用了未定义的样式 ' + name)
    for name in sorted(styles - used_styles):
        problems.append('样式没有显式引用 ' + name)
    print(f'  {len(styles)} 个共享样式，{len(used_styles)} 个显式引用键')
    return problems


def resolve_source_dir(arg):
    """把命令行参数解析成「真正含 Resources 语言目录 的源码目录」。

    为什么需要这一步：本脚本原先把 argv[1] 直接当源码目录用，
    于是传入项目根（`Auto7z-WPF/`）时会在 `Auto7z-WPF/Resources/Languages` 里找，
    而实际路径是 `Auto7z-WPF/Auto7z_WPF/Auto7z_WPF/Resources/Languages` ——
    必然报「找不到语言词典」。

    这个 bug 之所以长期没被发现，是因为**本脚本从未被任何套件调用**：
    它写好了却孤立地放在 testtools 目录里，没人跑过。
    （2026-11-23 接入回归时发现。）

    兼容三种传法：项目根 / 外层 Auto7z_WPF 目录 / 源码目录本身。
    """
    p = Path(arg) if arg else DEFAULT_PROJECT
    if (p / "Resources" / "Languages").is_dir():
        return p
    for candidate in (p / "Auto7z_WPF" / "Auto7z_WPF", p / "Auto7z_WPF"):
        if (candidate / "Resources" / "Languages").is_dir():
            return candidate
    return p


def main():
    project = resolve_source_dir(sys.argv[1] if len(sys.argv) > 1 else None)
    values, warnings = {}, []
    try:
        lang = load_language_keys(project, values)
        used = load_used_keys(project, warnings)
    except (ValueError, OSError, ET.ParseError) as error:
        print('!! 无法核对词典或取键调用：', error)
        return 1

    print("=" * 70)
    print("资源键完整性检查")
    print("源码目录:", project)
    print("=" * 70)

    if not lang:
        print("!! 找不到 Resources/Languages/*.xaml")
        return 1

    problems = []

    print("\n--- 三语词典两两一致 ---")
    for missing_name in sorted({'zh-CN', 'zh-TW', 'en-US'} - lang.keys()):
        problems.append('缺少词典 ' + missing_name)
        print('  !!', problems[-1])
    for name, keys in lang.items():
        print("  %-6s %d 键" % (name, len(keys)))
    names = sorted(lang)
    for i in range(len(names)):
        for j in range(i + 1, len(names)):
            a, b = lang[names[i]], lang[names[j]]
            if a != b:
                problems.append("%s 与 %s 键集合不一致" % (names[i], names[j]))
                print("  !! %s 独有: %s" % (names[i], sorted(a - b)))
                print("  !! %s 独有: %s" % (names[j], sorted(b - a)))

    print("\n--- 代码取用键 ⊆ 词典键 ---")
    all_keys = set().union(*lang.values())
    missing = sorted(set(used) - set.intersection(*lang.values()))
    for problem in warning_problems(warnings, values):
        problems.append(problem)
        print('  !!', problem)
    if missing:
        for key in missing:
            problems.append("缺失键 " + key)
            print("  !! 缺失 %s  取用点: %s" % (key, ", ".join(used[key][:3])))
    else:
        print("  OK：代码取用 %d 个键，全部存在于词典" % len(used))

    print("\n--- XAML 样式与动态资源 ---")
    for error in check_xaml(project, all_keys):
        problems.append(error)
        print('  !!', error)

    print("\nTOTAL PROBLEMS: %d" % len(problems))
    return 0 if not problems else 1


if __name__ == "__main__":
    sys.exit(main())
