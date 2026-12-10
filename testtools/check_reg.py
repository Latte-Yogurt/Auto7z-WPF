#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""检查外壳扩展的注册状态（手工诊断工具）。

只读：只查注册表，不写任何东西。用它看「注册到底成没成」——
比在 regedit 里逐层点开快，也能把三处挂载点一次列全。

用法:
    python check_reg.py

退出码：恒为 0（这是给人看的诊断输出，不是断言型检查）。
真正判「有没有幽灵注册」的是 run_regress.py 的 t_no_ghost()，那个会 FAIL。
"""
import winreg

CLSID = r"{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}"
HKLM = winreg.HKEY_LOCAL_MACHINE
HKCR = winreg.HKEY_CLASSES_ROOT

DEFAULT = [""]
DEFAULT_AND_MODEL = ["", "ThreadingModel"]
DEFAULT_AND_PATH = ["", "MainExePath"]


def show(hive, path, names, label):
    """按给定的值名逐个查。"""
    try:
        with winreg.OpenKey(hive, path) as k:
            parts = []
            for name in names:
                try:
                    value, _ = winreg.QueryValueEx(k, name)
                    parts.append("%s=%s" % (name or "(默认)", value))
                except FileNotFoundError:
                    parts.append("%s=(无)" % (name or "(默认)"))
            print("  %-50s %s" % (label, "; ".join(parts)))
    except FileNotFoundError:
        print("  %-50s (键不存在)" % label)
    except OSError as e:
        print("  %-50s 错误: %s" % (label, e))


def main():
    print("=== 1) 菜单挂载点 ===")
    for sub in ["*", "Directory", "Folder"]:
        show(HKLM, "Software\\Classes\\" + sub + r"\shellex\ContextMenuHandlers\Auto7z", DEFAULT, "HKLM [%s]" % sub)
    for sub in ["*", "Directory", "Folder"]:
        show(HKCR, sub + r"\shellex\ContextMenuHandlers\Auto7z", DEFAULT, "HKCR [%s]" % sub)

    print("")
    print("=== 2) COM 类注册 ===")
    show(HKLM, r"Software\Classes\CLSID\%s" % CLSID, DEFAULT, "HKLM CLSID")
    show(HKLM, r"Software\Classes\CLSID\%s\InprocServer32" % CLSID, DEFAULT_AND_MODEL, "HKLM InprocServer32")
    show(HKLM, r"Software\Classes\CLSID\%s\Auto7z" % CLSID, DEFAULT_AND_PATH, "HKLM Auto7z")
    show(HKCR, r"CLSID\%s\InprocServer32" % CLSID, DEFAULT_AND_MODEL, "HKCR InprocServer32")

    print("")
    print("=== 3) Approved 列表 ===")
    approved = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved"
    show(HKLM, approved, [CLSID], "HKLM")
    show(winreg.HKEY_CURRENT_USER, approved, [CLSID], "HKCU")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
