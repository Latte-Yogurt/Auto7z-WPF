#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""外壳扩展注册/注销的注册表契约检查（B02 的回归保护）。

背景
----
注册表里 Approved 列表要写在 HKEY_LOCAL_MACHINE ——
写在 HKEY_CURRENT_USER 下资源管理器不认，扩展会被静默禁用。
但 DllUnregisterServer 原来删的是 HKEY_CURRENT_USER 那一份，
跟注册时写入的键对不上，于是 HKLM 下那份永远留着。

这个脚本检查「注销代码删的键」跟「注册代码写的键」是不是同一个。
只看最终状态不够 —— 残留的 Approved 值可能在跑测试之前就已经在了
（本机跑前快照里就有），那是历史遗留，不是本轮代码造成的。

用法:
    python shellreg_check.py                      # 查默认工程
    python shellreg_check.py "<工程根目录>"        # 查任意一份（变异测试用）

退出码：0 = 契约成立；1 = 不成立。
"""
import re
import sys
from pathlib import Path

# 默认路径解析：改用项目自带的 projectpaths（见其模块文档字符串记录的同源问题），
# 不再写死绝对路径 —— 写死会让脚本在目录改名后直接 SystemExit(2)，
# 使本文件的检查项实际从未执行。
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import source_dir, project_root  # noqa: E402
DEFAULT_ROOT = project_root()

if len(sys.argv) > 1:
    ROOT = Path(sys.argv[1])
else:
    ROOT = DEFAULT_ROOT

CPP = ROOT / "Auto7zShell" / "src" / "ShellExtension.cpp"

# 注册时写的 Approved 路径（源码里的字面量）
APPROVED_SUBPATH = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved"


def read(p):
    return p.read_text(encoding="utf-8", errors="replace")


def main():
    if not CPP.exists():
        print("找不到 ShellExtension.cpp: %s" % CPP)
        return 2

    text = read(CPP)
    failures = []

    print("=" * 74)
    print("外壳扩展注册表契约检查")
    print("源码: %s" % CPP)
    print("=" * 74)

    # Approved 现在由同一事务对象管理。仍分别检查写/删 hive、顺序和完整字面路径。
    write = re.search(r'approved\.Write\(\s*HKEY_(\w+)\s*,\s*tx\)', text)
    remove = re.search(r'approved\.Remove\(\s*HKEY_(\w+)\s*,\s*tx\s*,\s*true\)', text)
    field = re.search(r'ProductKey\s+approved\s*\{L"([^"]+)"\s*,\s*\{\{clsid,\s*kClassName\}\}\}', text)
    checks = [
        ('RC1 Approved 注册到 HKLM', write and write[1] == 'LOCAL_MACHINE'),
        ('RC2 Approved 同 hive 仅删本值', remove and write and remove[1] == write[1]
         and 'RegDeleteValueW(key.value, slots[0].name)' in text),
        ('RC3 注册点在注销点之前', write and remove and write.start() < remove.start()),
        ('RC4 Approved 共享路径和 CLSID', field and field[1].replace('\\\\', '\\') == APPROVED_SUBPATH),
        ('RC5 事务检查并绑定本副本', 'approved.Inspect(HKEY_LOCAL_MACHINE, tx, true)' in text
         and 'RegOpenKeyTransactedW(root,' in text and 'RegCreateKeyTransactedW(root,' in text
         and 'old.Dll() != dll || old.Exe() != exe' in text and '!old.Complete()' in text
         and 'DeleteKeyTree(' not in text and 'struct RegistrationTransaction' in text
         and 'GetMainExePath(' not in text[text.index('struct RegistrationTransaction'):]),
    ]
    service = ROOT / 'Auto7z_WPF/Auto7z_WPF/Services/ShellRegistrationService.cs'
    exports = CPP.with_suffix('.def')
    cs = read(service) if service.is_file() else ''
    names = read(exports).split() if exports.is_file() else []
    checks.append(('RC6 显式安装导出与提权通道', 'DllInstall' in names
                   and 'DllInstall(BOOL install, LPCWSTR command)' in text
                   and 'InstallName = "DllInstall"' in cs and '"/n /u "' in cs and '"/n "' in cs
                   and 'Invoke(dllPath, InstallName, exe, false)' in cs))
    for label, passed in checks:
        print('  ' + ('✓ ' if passed else '!! ') + label)
        if not passed:
            failures.append(label)

    print()
    if failures:
        print("契约不成立 %d 项 —— B02 没有回归保护" % len(failures))
        for f in failures:
            print("  !! %s" % f)
        return 1
    print("注册/注销的 Approved 契约成立 ✓")
    print("B02 有回归保护")
    return 0


if __name__ == "__main__":
    sys.exit(main())
