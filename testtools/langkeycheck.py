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


def load_language_keys(project):
    lang_dir = project / "Resources" / "Languages"
    if not lang_dir.is_dir():
        return {}
    return {
        f.stem: set(re.findall(r'x:Key="([^"]+)"', f.read_text(encoding="utf-8-sig", errors="replace")))
        for f in sorted(lang_dir.glob("*.xaml"))
    }


def load_used_keys(project):
    used = {}
    pattern = re.compile(r'\b(?:' + "|".join(ACCESSORS) + r')\s*\(\s*"([^"]+)"')
    for cs in project.rglob("*.cs"):
        if any(part in ("obj", "objgui", "bin") for part in cs.parts):
            continue
        for lineno, line in enumerate(
                cs.read_text(encoding="utf-8-sig", errors="replace").splitlines(), 1):
            for match in pattern.finditer(line):
                used.setdefault(match.group(1), []).append("%s:%d" % (cs.name, lineno))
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
    lang = load_language_keys(project)
    used = load_used_keys(project)

    print("=" * 70)
    print("资源键完整性检查")
    print("源码目录:", project)
    print("=" * 70)

    if not lang:
        print("!! 找不到 Resources/Languages/*.xaml")
        return 1

    problems = []

    print("\n--- 三语词典两两一致 ---")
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
    missing = sorted(set(used) - all_keys)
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
