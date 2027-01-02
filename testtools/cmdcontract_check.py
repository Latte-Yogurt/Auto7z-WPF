#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""命令行参数契约：冲突、未知开关、大小写、真实路径和分发。

2.5.1 前 -z -uz 会静默取最后一个模式；重复同一个开关则应正常执行。
跳过 -r / -ur（会弹 UAC、写 HKLM）。本入口仍属 BLOCKED_SAFE；只供外层
已核准、持锁、核实进程归属的独占构建副本，必须指定 --config 或 --app。
"""
import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from xml.etree import ElementTree

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root
from probe_output import decoded_result
from run_taskstatetmp import absent, digest, plain


LANGUAGES = ("zh-CN", "zh-TW", "en-US")
BUILDS = ("Debug", "Release")
RUN_FAILED = object()


def language_text(root, language):
    """按资源键精确取值，不以输出猜测期望语言，也不接受回退文案。"""
    if language not in LANGUAGES:
        raise ValueError("未知语言")
    file = root / "Auto7z_WPF" / "Auto7z_WPF" / "Resources" / "Languages" / (language + ".xaml")
    plain(file, False)
    templates = {"Err_UnknownSwitch", "Err_ConflictingSwitch", "Err_InputNotFound",
                 "Console_TaskDone", "Console_TaskFailed", "Console_CompressStart",
                 "Console_ProgressCompress", "Err_OutputDirNotWritable"}
    required = templates | {"Console_Usage", "Console_OptionSeparator", "Result_CompressDone",
                            "FolderTag_Compress", "ProcessWaiting"}
    text = {}
    for node in ElementTree.parse(file).getroot():
        key = node.get("{http://schemas.microsoft.com/winfx/2006/xaml}Key")
        if key not in required:
            continue
        value = node.text or ""
        if (key in text or node.tag != "{clr-namespace:System;assembly=mscorlib}String"
                or len(node) or not value.strip() or (key != "Console_Usage" and "\n" in value)
                or (key in templates and (value.count("{0}") != 1 or value.strip() == "{0}"
                                          or re.search(r"[{}]", value.replace("{0}", ""))))):
            raise ValueError("资源重复或格式错误: " + key)
        text[key] = value
    if text.keys() != required or not all("  " + sw + " " in text["Console_Usage"]
                                          for sw in ("-a", "-z", "-uz", "-h")):
        raise ValueError("缺少命令行资源或用法不完整")
    return text


def checked_image(root, config, app):
    safe = Path(os.environ.get("AUTO7Z_SAFE_ROOT", ""))
    temp = Path(os.environ.get("TEMP", ""))
    if (not safe.is_absolute() or safe == Path(safe.anchor) or safe not in temp.parents
            or safe not in root.parents or temp != Path(os.environ.get("TMP", ""))
            or root == temp or root in temp.parents or temp in root.parents):
        raise RuntimeError("缺少独占副本或隔离 TEMP/TMP")
    plain(temp)
    plain(root)
    if config is None and app is None:
        raise ValueError("需要 --app 或 --config，不能猜测构建")
    build = config if config is not None else app.parent.name
    image = root / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / build / "Auto7z.exe"
    if build not in BUILDS or (app is not None and app != image):
        raise ValueError("映像不属于指定构建")
    identity = plain(image, False), digest(image)
    if not absent(image.parent / ".config"):
        raise RuntimeError("拒绝便携目录")
    return image, identity, temp


def run(image, args, cwd, data):
    env = dict(os.environ, AUTO7Z_DATA_ROOT=str(data), AUTO7Z_AUTOANSWER="1")
    try:
        result = subprocess.run([str(image), *args], capture_output=True,
                                env=env, cwd=cwd, timeout=60)
        return decoded_result(result)
    except (OSError, subprocess.SubprocessError, ValueError) as error:
        # 超时、启动失败和双流解码错误均没有可接受的结果，不能用占位文本判通过。
        print("  !!   未取得有效结果: " + type(error).__name__)
        return RUN_FAILED


def verdict(result, text, kind, args, source, delivered):
    if (not isinstance(result, subprocess.CompletedProcess) or type(result.returncode) is not int
            or result.stderr != "" or not isinstance(result.stdout, str) or not result.stdout
            or getattr(result, "timed_out", False) or getattr(result, "timeout", False) is True):
        return False
    out = result.stdout.replace("\r\n", "\n")
    usage = text["Console_Usage"] + "\n"
    if kind == "compress":
        if result.returncode != 0 or delivered is not True:
            return False
        lines = out.split("\n")
        start = text["Console_CompressStart"].format(source)
        done = text["Console_TaskDone"].format(text["Result_CompressDone"])
        progress = re.escape(text["Console_ProgressCompress"]).replace(re.escape("{0}"), r"(?:100|[0-9]{1,2})")
        return (len(lines) >= 4 and lines[:2] == [start, text["ProcessWaiting"]]
                and lines[-2:] == [done, ""] and all(re.fullmatch(progress, line) for line in lines[2:-2]))
    if delivered is not False:
        return False
    if kind == "help":
        return result.returncode == 0 and out == usage
    if result.returncode != 2:
        return False
    if kind == "empty":
        return out == usage
    if kind == "missing":
        return out == text["Err_InputNotFound"].format(source) + "\n"
    if kind == "conflict":
        message = text["Err_ConflictingSwitch"].format(text["Console_OptionSeparator"].join(args))
    elif kind == "unknown":
        message = text["Err_UnknownSwitch"].format(args[0])
    else:
        return False
    return out == message + "\n" + usage


def archive_delivered(source, text):
    # 一次调用一个新目录；不拿上一轮的归档、清单、目录或错误卷号充数。
    artifacts = [p for p in source.parent.iterdir() if p != source]
    if not artifacts:
        return False
    pattern = re.escape(source.stem + "_" + text["FolderTag_Compress"] + "_") + r"[A-Za-z0-9-]{16}"
    if len(artifacts) != 1 or not re.fullmatch(pattern, artifacts[0].name):
        raise ValueError("意外产物或任务目录不符")
    folder = artifacts[0]
    plain(folder)
    archive = folder / (source.stem + ".7z")
    if list(folder.iterdir()) != [archive]:
        raise ValueError("产物名、数量或分卷不符")
    plain(archive, False)
    with archive.open("rb") as stream:
        if stream.read(6) != b"7z\xbc\xaf\x27\x1c" or archive.stat().st_size <= 32:
            raise ValueError("7z 头或长度异常")
    return True


def contract(exercise):
    results = []

    def check(label, *observations):
        ok = all(value is True for value in observations)
        results.append((label, ok))
        print(("  OK   " if ok else "  !!   ") + label)

    print("\n【1】互斥开关冲突")
    for pair in (("-z", "-uz"), ("-uz", "-z"), ("-a", "-z"), ("-a", "-uz")):
        check(" ".join(pair) + " 报冲突", exercise("conflict", *pair))
    check("-z -z 不报冲突（同一开关重复）", exercise("compress", "-z", "-z"))

    print("\n【2】未知开关")
    for sw in ("-xyz", "--help", "/A"):
        check(sw + " 被拒绝", exercise("unknown", sw))

    print("\n【3】大小写不敏感（README 承诺）")
    check("-h 与 -H 行为一致", exercise("help", "-h"), exercise("help", "-H"))
    check("-z 与 -Z 行为一致", exercise("compress", "-z"), exercise("compress", "-Z"))

    print("\n【4】以 - 开头但磁盘真有同名文件")
    check("按路径处理而非报未知开关", exercise("compress"))

    print("\n【5】白名单开关分发（跳过 -r/-ur：会弹 UAC）")
    for sw in ("-a", "-z", "-uz"):
        check(sw + " 正常分发", exercise("empty", sw), exercise("missing", sw))
    check("-h 正常分发", exercise("help", "-h"))
    if len(results) != 15 or len({label for label, _ in results}) != 15 or not all(ok for _, ok in results):
        print("FAIL")
        return 1
    print("全部符合命令行契约")
    print("PASS")
    return 0


def main():
    parser = argparse.ArgumentParser(allow_abbrev=False)
    parser.add_argument("root", nargs="?", type=Path)
    parser.add_argument("--config", choices=BUILDS)
    parser.add_argument("--app", type=Path)
    parser.add_argument("--language", choices=LANGUAGES, default="en-US")
    args = parser.parse_args()
    if args.config is None and args.app is None:
        parser.error("必须显式指定 --config 或 --app")
    root = args.root or project_root()
    if root.parts[-2:] == ("Auto7z_WPF", "Auto7z_WPF"):
        root = root.parent.parent
    image, identity, temp = checked_image(root, args.config, args.app)
    text = language_text(root, args.language)
    # 不再清空或接管固定旧目录。外层登记并在整轮收尾时核验、处置独占目录。
    suite = Path(tempfile.mkdtemp(prefix="Auto7zTest_cmdcontract_", dir=temp))
    owner = plain(suite)
    print("被测程序:", image, "SHA256:", identity[1], "语言:", args.language)
    print("本次独占目录（保留待复核）:", suite)

    def exercise(kind, *options):
        if plain(suite) != owner or checked_image(root, args.config, args.app) != (image, identity, temp):
            raise RuntimeError("映像或工作根已变更")
        case = Path(tempfile.mkdtemp(prefix="case_", dir=suite))
        work, data = case / "work", case / "data"
        if len(str(data).encode("utf-16-le")) // 2 >= 248:
            raise RuntimeError("数据改道路径过长")
        work.mkdir()
        (data / "Auto7z").mkdir(parents=True)
        cfg = dict(Language=args.language, Format="7z", Volume="0", OutputPath="",
                   GenerateSHA256=False, AutoSave=False)
        with (data / "Auto7z" / "Auto7z.json").open("x", encoding="utf-8") as stream:
            json.dump(cfg, stream)
        source = work / ("sample.txt" if options else "-dashfile.txt")
        argv = list(options)
        if kind == "unknown" and not absent(work / options[0]):
            raise RuntimeError("未知开关在磁盘上已存在，不能作为负例")
        if kind not in ("empty", "help"):
            if kind != "missing":
                with source.open("xb") as stream:
                    stream.write(b"hello\n")
                plain(source, False)
            elif not absent(source):
                raise RuntimeError("缺失输入意外存在")
            argv.append(str(source) if options else source.name)
        result = run(image, argv, work, data)
        if result is RUN_FAILED:
            raise RuntimeError("调用失败，停止后续用例")
        if kind not in ("empty", "help", "missing"):
            plain(source, False)
            if source.read_bytes() != b"hello\n":
                return False
        elif not absent(source):
            return False
        return verdict(result, text, kind, options, str(source), archive_delivered(source, text))

    return contract(exercise)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, RuntimeError, ValueError, ElementTree.ParseError) as error:
        print("  !!   验证中止:", type(error).__name__)
        sys.exit(2)
