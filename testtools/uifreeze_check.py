#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""前端外观冻结：逐文件比对 XAML 全文 SHA-256，仅把 CRLF 归一成 LF。

默认只读内置基线和项目 XAML，不需要 TEMP，不改道、不生成报告或基线。
与 appearancecheck.py 的布局语义检查独立，空白、缩进、属性顺序同样参与冻结。

如需读取历史补充指纹，显式指定 --temp-baseline DIR。调用者须先独占隔离目录，
将 TEMP、TMP 设为 AUTO7Z_SAFE_ROOT 下的 DIR，准备好其中已有的
_reports/uifreeze/uifreeze_baseline.json。只补新文件，不覆盖内置值，不回落源码树。
"""
import sys

if __name__ == "__main__":
    # 不要求调用者传 -B；导入项目路径助手时也不写 __pycache__。
    sys.dont_write_bytecode = True

import argparse
import hashlib
import json
import os
import re
import stat
from pathlib import Path


def xaml_files(src):
    excluded = {"obj", "objgui", "objwatchdog", "bin"}
    return sorted(f for f in src.rglob("*.xaml")
                  if not excluded.intersection(f.relative_to(src).parts[:-1]))


def fingerprint(path):
    raw = path.read_bytes()
    # 只归一化换行符：编辑器改行尾不算外观变更。
    normalized = raw.replace(b"\r\n", b"\n")
    return hashlib.sha256(normalized).hexdigest()


# 基线：XAML 外观指纹的**权威值**，直接固化在代码里。
#
# 为什么不再从外部 json 读：基线必须"永远在场"才能做比对。早先它存在
# `testtools\uifreeze_baseline.json`（源码树被污染），后来改到受控临时目录
# （被清理一删，下一次回归就退化成「首次运行，只记录不比对」，项数从 2 掉到 1，
# 回归立刻报「项数变了」）。
# 固化进代码之后：删掉任何缓存/临时文件都不影响比对，回归项数恒为 2。
#
# 2026-12-30 按已提交的 2.6.0 UI 重构（eed6b57）重新冻结 11 份 XAML。
# 包括标题栏、焦点环、独立取色器及配套三语资源；仅归一化 CRLF。
BASELINE = {
    "AboutWindow.xaml":      "d4b38f2b0b2c706daaf43f28a94cac64e93a22e4d196bb9a146d6921b38a0214",
    "App.xaml":              "0a5c2260e80cd98ac941434aaba0f3e6eea6dc7d440f22501e90a5a45e419aeb",
    "MainWindow.xaml":       "1fed0d65c11ae19e2284905286427330214279021fef4e4f8428915cfa774a6b",
    "MessageWindow.xaml":    "7555e3e2757a97f0037d7e12a7e627d0d8390b01adad9c62d10bb033fb0d1757",
    "PasswordWindow.xaml":   "77a836f7be658af4bf91d2d0d9cf4466f4d6f77edf8db6066928dd0225f5d96d",
    "ProcessWindow.xaml":    "911c613a51d017ccaf3a2d886659122ff42af754043d372039175a64f45337e3",
    "ThemeColorPicker.xaml": "f10275a4b912ee6f044a331636c3d4af1fefc30d9c615f035c77a5cbfc215ac2",
    "UIResource.xaml":       "6e967e33d5dd91b33a5c51133f0d062416cc4c99019fa14fbad81a69e52c6e50",
    "en-US.xaml":            "1b1ad2e1f5c2e4d2aa921fa442ea83a177d228d0815ebf9a9831635e00e14be9",
    "zh-CN.xaml":            "4d699f4c81d89c1aaa842d12cd1b8162b0c6e3688642c3a3314a95cdee1bd49e",
    "zh-TW.xaml":            "947e23ef540c078dbb6d03d1e64909cf9a5f0d4dac01e753b87956b5546e0e8d",
}


def temp_baseline(directory):
    """只读已准备好的补充文件。隔离和持锁仍由调用方负责。"""
    root = Path(directory)
    safe = Path(os.environ.get("AUTO7Z_SAFE_ROOT", ""))
    if (not root.is_absolute() or not safe.is_absolute() or safe == safe.parent
            or safe not in root.parents or ".." in root.parts or root.drive.startswith("\\")):
        raise ValueError("须提供 AUTO7Z_SAFE_ROOT 下独占的本地绝对 TEMP 子目录")
    for key in ("TEMP", "TMP"):
        if Path(os.environ.get(key, "")) != root:
            raise ValueError(f"{key} 必须与 --temp-baseline 指定的受控 TEMP 一致")

    target = root / "_reports" / "uifreeze" / "uifreeze_baseline.json"
    for part in [*reversed(target.parents), target]:
        info = part.lstat()
        if (stat.S_ISLNK(info.st_mode)
                or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
            raise ValueError(f"受控 TEMP 路径不可含链接或重解析点：{part}")
        if not (stat.S_ISREG if part == target else stat.S_ISDIR)(info.st_mode):
            raise ValueError(f"受控 TEMP 路径类型不符：{part}")
    extra = json.loads(target.read_text(encoding="utf-8"))
    if not isinstance(extra, dict) or not all(
            Path(k).name == k and k.endswith('.xaml') and isinstance(v, str)
            and re.fullmatch(r'[0-9a-f]{64}', v) for k, v in extra.items()):
        raise ValueError("补充基线必须是 XAML 文件名到 SHA-256 的映射")
    return extra


def check_static(src, baseline):
    """只读比对，不读环境变量；两项分别核对内容与文件集合。"""
    print("=" * 76)
    print("前端外观冻结（XAML 内容指纹）")
    print("=" * 76)
    files = xaml_files(src)
    actual = {}
    duplicates = []
    for f in files:
        if f.name in actual:
            duplicates.append(f.relative_to(src).as_posix())
        else:
            actual[f.name] = fingerprint(f)

    print("\n当前 %d 个 XAML：" % len(files))
    for name in sorted(actual):
        print("    %-24s %s" % (name, actual[name][:16]))

    changed = [n for n in actual if n in baseline and actual[n] != baseline[n]]
    added = [n for n in actual if n not in baseline] + duplicates
    removed = [n for n in baseline if n not in actual]
    print("\n【与基线比对】")
    for n in changed:
        print("    !! 已变更 %-24s %s -> %s" % (n, baseline[n][:12], actual[n][:12]))
    for n in added:
        print("    +  新增   %s" % n)
    for n in removed:
        print("    -  删除   %s" % n)
    if not (changed or added or removed):
        print(f"    {len(actual)} 个 XAML 归一化换行后全部与基线一致")

    results = [
        ("UIFREEZE-1 XAML 内容未被修改", not changed,
         "变更 %d 个：%s" % (len(changed), changed) if changed else "0 个变更"),
        ("UIFREEZE-2 XAML 文件集合未变", not added and not removed,
         "新增 %s 删除 %s" % (added, removed) if (added or removed) else "无增删"),
    ]
    for name, ok, detail in results:
        print(("  OK   " if ok else "  !!   ") + name + "  --- " + detail)
    print("\n" + "=" * 76)
    passed = sum(ok for _, ok, _ in results)
    print("共 %d 项，通过 %d，失败 %d" % (len(results), passed, len(results) - passed))
    print("PASS" if passed == len(results) else "FAIL")
    return 0 if passed == len(results) else 1


def main(argv=None):
    parser = argparse.ArgumentParser(description="只读检查 XAML 内容指纹与文件集合", allow_abbrev=False)
    parser.add_argument("project", nargs="?", type=Path, help="项目根目录（默认自动定位）")
    parser.add_argument("--temp-baseline", metavar="DIR", help="读取受控 TEMP 内已有的补充指纹")
    args = parser.parse_args(argv)
    baseline = dict(BASELINE)
    if args.temp_baseline is not None:
        try:
            extra = temp_baseline(args.temp_baseline)
        except (OSError, ValueError) as exc:
            parser.error(f"拒绝读取 TEMP 补充基线：{exc}")
        for name, value in extra.items():
            baseline.setdefault(name, value)
    project = args.project
    if project is None:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        from projectpaths import project_root
        project = project_root()
    return check_static(project / "Auto7z_WPF" / "Auto7z_WPF", baseline)


if __name__ == "__main__":
    sys.exit(main())
