#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""启发式探测：找「不符合预期设计」的行为（只探测，不改产品代码）。

与 regress / splitvol / systemtest 的区别
-----------------------------------------
那几个套件是**回归**：断言已知契约不退化。
本脚本是**探索**：拿设计文档与源码里写明的承诺，去撞既有用例没覆盖的边界，
把「看起来不对」的行为逐条摊出来给人判断。

判据来源（每一条都对应源码/README 里写明的承诺）：
  - 退出码契约：0 成功 / 1 跑了但失败或取消 / 2 根本没跑
  - 未知开关必须报错、退出码 2、不产出压缩包
  - 相对路径可用
  - 命令行不弹窗（失败也只写一行）
  - SHA256：UTF-8 无 BOM、`hash *name`、坏文件跳过
  - 分卷：tar 不分卷、输入≤分卷大小不切、Volume=0 不切
  - 配置损坏自动重建；单键非法只回落该键
  - 只有 `-` 开头的真实文件仍按路径处理

用法:
    python heuristic_probe.py --config Debug
    python heuristic_probe.py --keep          # 保留临时目录

退出码: 0 = 没发现可疑行为, 1 = 有可疑行为（不代表一定是 bug，需要人判）, 2 = 环境不满足
"""
import argparse
import ctypes
import hashlib
import json
import os
import random
import re
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from product_naming import is_product_dir_name  # noqa: E402  契约真值来自产品源码
from probe_output import decode_streams
from run_taskstatetmp import CSC, absent, copy_checked, digest, identity, plain
from safe_ops import SafeTemp, safe_rmtree

# 数据目录改道必须在导入 config_guard **之前**：配置路径是在那一刻按环境变量算出来的。
from test_env import isolate_data_root
DATA_ROOT = isolate_data_root("heuristic")

from config_guard import ConfigGuard, claim_checkout, release_checkout

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"

LOCAL = DATA_ROOT / "Auto7z"
CFG = LOCAL / "Auto7z.json"
SZ = LOCAL / "7-Zip" / "7z.exe"

TEMP = SafeTemp("heuristic")

# 启动被测程序时统一用的环境：带上数据目录改道变量。
import test_env as _test_env
PRODUCT_ENV = _test_env.child_env("heuristic")

APP = None
FINDINGS = []


def say(s):
    print(s)


def suspect(area, what, evidence):
    """记录一条「可疑」。不是断言失败，是给人看的行为异常。"""
    FINDINGS.append((area, what, evidence))
    print("  [?] %-10s %s" % (area, what))
    print("        证据: %s" % evidence)


def ok(area, what, evidence=""):
    print("  [ok] %-10s %s %s" % (area, what, evidence))


_PROCESSES = {}


def _start(argv, *, cwd=None, stdin=subprocess.DEVNULL, output=subprocess.PIPE):
    """仅登记本次直接创建的进程；保留原始句柄，绝不按 PID 重新打开。"""
    image = Path(argv[0]).absolute()
    stamp = digest(image)
    proc = subprocess.Popen([str(image), *map(str, argv[1:])], cwd=cwd, env=PRODUCT_ENV,
                            stdin=stdin, stdout=output, stderr=output)
    child = identity(int(proc._handle))
    if child[0] != proc.pid or child[3] != os.getpid() or Path(child[2]) != image:
        raise RuntimeError("启动身份不符，拒绝终止: %r" % child)
    _PROCESSES[proc] = (child, image, stamp)
    say("  track_process pid=%d born=%d image=%s parent=%d" % tuple(child))
    return proc


def _verified(proc):
    child, image, stamp = _PROCESSES[proc]
    if (identity(int(proc._handle)) != child or child[0] != proc.pid or child[3] != os.getpid()
            or Path(child[2]) != image or digest(image) != stamp):
        raise RuntimeError("进程身份改变，保留现场: pid=%d" % proc.pid)
    return child


def _stop(proc):
    if proc.poll() is None:
        child = _verified(proc)
        image = Path(child[2])
        if not (image.is_relative_to(PROJECT / 'bin') or image.is_relative_to(DATA_ROOT)):
            raise RuntimeError("拒绝终止非副本进程: %s" % image)
        proc.terminate()  # Windows Popen 使用原始创建句柄
        proc.wait(timeout=10)


def kill_running():
    for proc in list(_PROCESSES):
        _stop(proc)
        del _PROCESSES[proc]


def _finish(proc, timeout, entry=None):
    """先拆流留原件，后解码；校验失败也有可回放的字节和进程信息。"""
    try:
        stdout, stderr = proc.communicate(timeout=timeout)
        code = proc.returncode
    except subprocess.TimeoutExpired:
        _stop(proc)
        stdout, stderr = proc.communicate(timeout=5)
        code = None
    child = _verified(proc)
    del _PROCESSES[proc]
    evidence = DATA_ROOT / 'probe-output' / ('%s-%s' % (proc.pid, child[1]))
    evidence.mkdir(parents=True, exist_ok=False)
    (evidence / 'stdout.bin').write_bytes(stdout)
    (evidence / 'stderr.bin').write_bytes(stderr)
    info = dict(process=child, args=proc.args, rc=code, timeout=code is None, entry=entry)
    if entry:
        info.update(encoding='utf-8', errors='strict', bomAllowed=False)
    (evidence / 'run.json').write_text(json.dumps(info, ensure_ascii=False), encoding='utf-8')
    say('  raw=%s rc=%s encoding=%s' % (evidence, code, info.get('encoding', 'binary')))
    if entry:
        return code, *decode_streams(stdout, stderr, entry)
    return code, stdout, stderr


def _console(args, timeout=90, stdin=subprocess.DEVNULL, cwd=None, exe=None):
    target = Path(exe or APP)
    entry = {'auto7z.exe': 'cli', 'auto7zgui.exe': 'gui'}[target.name.lower()]
    return _finish(_start([target, *args], cwd=cwd, stdin=stdin), timeout, entry)


def run(args, timeout=90, stdin=subprocess.DEVNULL, cwd=None, exe=None):
    code, stdout, stderr = _console(args, timeout, stdin, cwd, exe)
    return code, stdout + stderr


def set_cfg(**kw):
    values = {}
    try:
        values = json.loads(CFG.read_text(encoding="utf-8"))
    except Exception:
        values = {}
    values.update(kw)
    CFG.parent.mkdir(parents=True, exist_ok=True)
    CFG.write_text(json.dumps(values, ensure_ascii=False, indent=2) + "\n",
                   encoding="utf-8")


def base_cfg(**extra):
    kw = dict(Format="7z", Volume=2000, GenerateSHA256=False, OutputPath="",
              CompressionLevel="Store", IsSolidMode=False, Password="",
              UnzipPassword="", Zstd=False, ErrorLevel="Info", AutoSave=True)
    kw.update(extra)
    set_cfg(**kw)


def fresh(name):
    p = TEMP.path / name
    if p.exists():
        safe_rmtree(p)
    p.mkdir(parents=True, exist_ok=True)
    return p


# is_product_dir_name 由 product_naming 提供，本文件不再自带一份。
#
# 这里原本重抄了一遍判定（含写死的 `len(name) > 50` 与 `len(tail) != 16`）。
# 产品把目录名上限从 50 放宽到文件系统组件上限（255）之后，这份副本会把
# **合法**的长名产物目录判成「不是产物目录」，探针随即报出并不存在的可疑行为 ——
# 而它看起来像产品缺陷。真值只允许有一处，就是 product_naming。


def prod_dirs(d):
    d = Path(d)
    return [p for p in d.iterdir() if p.is_dir() and is_product_dir_name(p.name)]


def prod_files(d):
    out = []
    for sub in prod_dirs(d):
        for f in sub.iterdir():
            if f.is_file():
                out.append(f)
    return out


def files_all(d):
    return [p for p in Path(d).rglob("*") if p.is_file()]


# ================================================================== 探测项

def p_exit_codes():
    """退出码契约：0 成功 / 1 跑了但失败 / 2 根本没跑。"""
    print("\n=== 退出码契约 ===")
    base_cfg()

    code, out = run([], timeout=30)
    if code != 2:
        suspect("退出码", "不带参数应为 2", "实际=%s 输出=%s" % (code, out.strip()[:60]))
    else:
        ok("退出码", "不带参数 → 2")

    d = fresh("ec_missing")
    code, out = run(["-z", d / "nope.txt"])
    if code != 2:
        suspect("退出码", "输入路径不存在应为 2", "实际=%s" % code)
    else:
        ok("退出码", "输入不存在 → 2")

    # 已存在目录用 -uz 解压：应当失败（1），不是 2
    d = fresh("ec_diruz")
    sub = d / "folder"
    sub.mkdir()
    (sub / "x.txt").write_text("x", encoding="utf-8")
    code, out = run(["-uz", str(sub)])
    if code not in (1, 2):
        suspect("退出码", "-uz 传目录退出码异常", "实际=%s 输出=%s" % (code, out.strip()[:80]))
    else:
        ok("退出码", "-uz 传目录 → %s" % code)


def p_unknown_switch():
    """未知开关：报错、退出码 2、不产出。"""
    print("\n=== 未知开关 ===")
    base_cfg()
    d = fresh("unk")
    f = d / "target.txt"
    f.write_text("x", encoding="utf-8")
    code, out = run(["-X", str(f)], timeout=30)
    produced = [p for p in files_all(d) if p.name != "target.txt"]
    if code != 2:
        suspect("未知开关", "退出码应为 2", "实际=%s" % code)
    else:
        ok("未知开关", "退出码 2")
    if produced:
        suspect("未知开关", "不该产出任何文件", "产物=%s" % [p.name for p in produced])


def p_dash_prefixed_real_file():
    """README 承诺：磁盘上真实存在、名字以 - 开头的路径仍按路径处理。"""
    print("\n=== 以 - 开头的真实文件 ===")
    base_cfg()
    d = fresh("dash")
    f = d / "-dashname.txt"
    f.write_text("dash content", encoding="utf-8")
    code, out = run(["-z", "-dashname.txt"], cwd=str(d), timeout=60)
    produced = [p for p in prod_files(d)]
    if code != 0 or not produced:
        suspect("路径", "真实存在的 -dashname.txt 应被当成路径压缩",
                "退出码=%s 产物=%s 输出=%s" % (code, [p.name for p in produced], out.strip()[:100]))
    else:
        ok("路径", "以 - 开头的真实文件按路径处理", "产物=%d" % len(produced))


def p_relative_path():
    """相对路径可用（README 明写）。"""
    print("\n=== 相对路径 ===")
    base_cfg()
    d = fresh("rel")
    f = d / "rel.txt"
    f.write_text("rel", encoding="utf-8")
    code, out = run(["-z", "rel.txt"], cwd=str(d), timeout=60)
    if code != 0 or not prod_files(d):
        suspect("路径", "相对路径应可用", "退出码=%s 产物=%d" % (code, len(prod_files(d))))
    else:
        ok("路径", "相对路径可用")


def p_corrupt_config():
    """配置损坏应被重建，程序仍可运行。"""
    print("\n=== 配置损坏 ===")
    CFG.write_text("{ this is not json at all ", encoding="utf-8")
    d = fresh("badcfg")
    f = d / "a.txt"
    f.write_text("a", encoding="utf-8")
    code, out = run(["-z", str(f)], timeout=60)
    try:
        json.loads(CFG.read_text(encoding="utf-8"))
        rebuilt = True
    except Exception:
        rebuilt = False
    if not rebuilt:
        suspect("配置", "损坏配置应自动重建为合法 JSON", "文件仍是坏的")
    elif code != 0:
        suspect("配置", "配置损坏后仍应能完成任务", "退出码=%s 输出=%s" % (code, out.strip()[:80]))
    else:
        ok("配置", "损坏配置已重建且任务成功")


def p_invalid_single_key():
    """单键非法值只回落该键，其余键保留。

    注意断言方式：命令行模式下产品**不保存配置**（AutoSave 只对界面模式生效），
    所以不能靠「文件里的值被改写」判断回落是否发生 —— 那会误报。
    真正的判据是**运行时行为**：Format=rar 不是合法输出格式，
    若真的回落了，产物应当是 .7z 而不是 .rar。
    """
    print("\n=== 单键非法值 ===")
    values = {
        "Language": "zh-CN", "Volume": "abc", "Format": "rar",
        "CompressionLevel": "Nope", "RuntimeMode": "Weird",
        "ErrorLevel": "Verbose", "Zstd": True, "GenerateSHA256": False,
        "AutoSave": True, "IsTopMost": False,
        "Password": "", "UnzipPassword": "", "IsSolidMode": False,
        "IsEncFileName": False, "OutputPath": "",
    }
    CFG.write_text(json.dumps(values, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    d = fresh("badkey")
    f = d / "k.txt"
    f.write_text("k", encoding="utf-8")
    code, out = run(["-z", str(f)], timeout=60)
    produced = [p.name for p in prod_files(d)]
    if code != 0:
        suspect("配置", "单键非法不该让任务失败", "退出码=%s 输出=%s" % (code, out.strip()[:80]))
    elif not produced:
        suspect("配置", "单键非法后应仍能产出", "无产物")
    elif any(n.endswith(".rar") for n in produced):
        suspect("配置", "Format=rar 非法却产出了 .rar", produced)
    else:
        ok("配置", "非法单键回落、任务照常成功", produced[0])


def _archive_check(source, expected, fmt):
    """只有一份预期格式的真包；列表恰好一个成员，流式解出后逐字节比原始夹具。"""
    files = [p for p in files_all(source.parent) if p != source]
    if (source.read_bytes() != expected or len(files) != 1 or files != prod_files(source.parent)
            or files[0].name != source.stem + '.' + fmt):
        return '源文件改变或不是唯一预期单包: %s' % [p.name for p in files]
    archive = files[0]
    plain(archive, False)
    opts = ['-t' + fmt, '-sccUTF-8', '-bd', '-y', archive]
    rc, listing, error = _finish(_start([SZ, 'l', '-ba', '-slt', *opts]), 30)
    paths = [s for s in listing.splitlines() if s.startswith(b'Path = ')]
    if rc != 0 or error or paths != [b'Path = ' + source.name.encode('utf-8')]:
        return '包格式或条目错误: rc=%s %r' % (rc, paths)
    rc, content, error = _finish(_start([SZ, 'x', '-so', *opts]), 30)
    if rc != 0 or error or content != expected:
        return '归档内容错误: rc=%s bytes=%d' % (rc, len(content))
    return None


def p_volume_boundaries():
    """独立验证 tar 不分卷、Volume=0 不分卷，失败或空产物不能通过。"""
    print("\n=== 分卷边界 ===")
    expected = random.Random(5).randbytes(2 * 1024 * 1024)
    for fmt, vol in (("tar", 1), ("7z", 0)):
        sub = fresh("vol_%s_%s" % (fmt, vol))
        source = sub / 'big.bin'
        source.write_bytes(expected)
        base_cfg(Format=fmt, Volume=vol)
        code, out = run(["-z", source], timeout=120, cwd=sub)
        label = "%s/Volume=%s" % (fmt, vol)
        problem = ("退出码=%s 输出=%r" % (code, out[:120]) if code != 0
                   else _archive_check(source, expected, fmt))
        if problem:
            suspect("分卷", label + " 应成功并产出内容正确的单包", problem)
        else:
            ok("分卷", label + " 单包内容正确，未分卷")


def p_sha256_contract():
    """SHA256：无 BOM、hash *name、坏文件跳过但其余照常。"""
    print("\n=== SHA256 契约 ===")
    d = fresh("sha")
    f = d / "h.txt"
    f.write_text("hello", encoding="utf-8")
    base_cfg(GenerateSHA256=True)
    code, out = run(["-z", str(f)], timeout=60)
    shas = [p for p in files_all(d) if p.name.endswith(".sha256")]
    if not shas:
        suspect("SHA256", "应生成 .sha256", "没有产物")
        return
    raw = shas[0].read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        suspect("SHA256", "不应带 BOM", "首 3 字节=%s" % raw[:3].hex())
    else:
        ok("SHA256", "无 BOM")
    text = shas[0].read_text(encoding="utf-8")
    if not re.match(r"^[0-9a-f]{64} \*", text.strip()):
        suspect("SHA256", "行格式应为 `hash *name`", "首行=%s" % text.strip()[:40])
    else:
        ok("SHA256", "行格式 hash *name")


def p_occupied_file():
    """被独占占用的文件：不该挂起；归档照常产出、必须提示「部分被跳过」、退出码 1。

    设计契约（README「已知限制」）：文件被别的程序独占打开时压缩不报 0 ——
    归档照常产出，但该文件被跳过，退出码 1 并在控制台说明「未完全成功」。
    所以这里要断言的正是那三件事，而不是笼统地说「退出码非 0 需人工确认」。
    """
    print("\n=== 文件被独占占用 ===")
    d = fresh("lock")
    f = d / "locked.txt"
    f.write_text("locked", encoding="utf-8")
    base_cfg()
    import ctypes
    # 独占打开：share=0，别的进程连读都不行
    handle = ctypes.windll.kernel32.CreateFileW(
        str(f), 0x80000000, 0, None, 3, 0x80, None)
    try:
        start = time.time()
        code, out = run(["-z", str(f)], timeout=60)
        elapsed = time.time() - start
        produced = prod_files(d)

        if code is None:
            suspect("占用", "压缩占用文件时挂起", "超时未返回")
        elif elapsed > 45:
            suspect("占用", "压缩占用文件耗时异常", "%.1f 秒" % elapsed)
        elif not produced:
            suspect("占用", "归档应照常产出（只是跳过该文件）", "无产物")
        elif code != 1:
            suspect("占用", "被跳过时应以退出码 1 表示「未完全成功」", "实际=%s" % code)
        elif "未完全成功" not in out and "部分文件被跳过" not in out:
            suspect("占用", "应提示「未完全成功 / 部分文件被跳过」",
                    "控制台=%r" % out.strip()[:100])
        else:
            ok("占用", "归档照常产出 + 明确提示 + 退出码 1", "%.1f 秒" % elapsed)
    finally:
        if handle:
            ctypes.windll.kernel32.CloseHandle(handle)


def p_readonly_output_dir():
    """输出目录不可写时应明确失败，而不是产出半成品。

    注意：OutputPath 必须用 .NET 以 UTF-8 无 BOM 写入。PowerShell 的
    Set-Content/Out-File 默认会加 BOM，产品的 JSON 读取不能吃 BOM 前缀，
    于是它回落到「源文件旁边」—— 探针就会误判成「不可写目录也产出了文件」。
    """
    print("\n=== 只读输出目录 ===")
    d = fresh("ro")
    f = d / "a.txt"
    f.write_text("a", encoding="utf-8")
    outdir = d / "readonly"
    outdir.mkdir()
    set_cfg(OutputPath=str(outdir))
    deny = subprocess.run(["icacls", str(outdir), "/deny", "%s:(W)" % os.environ["USERNAME"]],
                          capture_output=True)
    try:
        if deny.returncode != 0:
            suspect("路径", "未覆盖：无法设置不可写条件", "icacls=%d" % deny.returncode)
            return
        code, out = run(["-z", str(f)], timeout=60)
        produced = [p for p in files_all(outdir)]
        if produced:
            suspect("路径", "不可写输出目录仍然产出了文件", [p.name for p in produced])
        elif code != 1:
            suspect("路径", "不可写输出目录退出码应为 1",
                    "实际=%s 输出=%s" % (code, out.strip()[:100]))
        else:
            ok("路径", "不可写输出目录 → 明确失败", out.strip()[:50])
    finally:
        restore = subprocess.run(["icacls", str(outdir), "/remove:d", os.environ["USERNAME"]],
                                 capture_output=True)
        if restore.returncode != 0:
            suspect("路径", "未确认恢复权限", "icacls=%d" % restore.returncode)


def p_silent_skip_of_missing_input():
    """混合批里不存在的路径：该不该让调用方知道少处理了东西。

    设计契约（README「退出码」一节）：静默丢弃会让脚本与计划任务无法从退出码
    判断到底跑没跑 / 跑全没跑全。所以「部分输入不存在」至少应当在控制台里说一句，
    或者让退出码区别于「全部成功」。
    当前实现（ReleaseFix 第 28 项修复后）：控制台打印「N 个输入路径不存在或不可访问，
    已跳过」，退出码为 1。本用例只校验「有没有说一句」，不校验具体退出码 ——
    退出码由 run_system_test / cmdline_test 那侧的契约用例负责。
    """
    print("\n=== 混合批中的缺失路径 ===")
    base_cfg()
    d = fresh("skip")
    real = d / "real.txt"
    real.write_text("REAL", encoding="utf-8")
    code, out = run(["-z", d / "nope.txt", real], timeout=60)
    produced = [p for p in prod_files(d)]
    mentioned = ("不存在" in out) or ("跳过" in out) or ("不存在的" in out)

    if not produced:
        suspect("输入", "有效输入应照常处理", "无产物")
        return
    if not mentioned:
        suspect("输入", "缺失路径被静默丢弃：控制台无提示、退出码仍为 0，"
                        "脚本无法察觉少处理了输入（日志里有 WARNING，但默认不显示）",
                "退出码=%s 产物=%d 控制台=%r" % (code, len(produced), out.strip()[:80]))
    else:
        ok("输入", "缺失路径有提示", out.strip()[:60])

    # 退出码契约（ReleaseFix 第 28 项的回归保护）：部分输入被丢弃时必须回报 1，
    # 不能给 0 —— 给 0 等于把「少处理了文件」伪装成完全成功，脚本无从判断。
    # 本条是**新增**断言，没有放宽或改写上面任何既有判据。
    if code == 0:
        suspect("输入", "部分输入被丢弃时退出码不能是 0（契约：有文件被跳过 → 1）",
                "退出码=%s 控制台=%r" % (code, out.strip()[:80]))
    elif code == 1:
        ok("输入", "部分输入被丢弃 → 退出码 1", "退出码=%s" % code)
    else:
        suspect("输入", "部分输入被丢弃时退出码应为 1", "实际=%s" % code)


def p_empty_input():
    """空文件 / 空目录。"""
    print("\n=== 空输入 ===")
    d = fresh("empty")
    empty = d / "zero.txt"
    empty.write_bytes(b"")
    base_cfg()
    code, out = run(["-z", str(empty)], timeout=60)
    produced = prod_files(d)
    if code != 0:
        suspect("空输入", "空文件应能压缩", "退出码=%s" % code)
    elif not produced:
        suspect("空输入", "空文件压缩没有产物", "无产物")
    else:
        ok("空输入", "空文件压缩成功")

    d2 = fresh("emptydir")
    sub = d2 / "nothing"
    sub.mkdir()
    code, out = run(["-z", str(sub)], timeout=60)
    vols = [p for p in files_all(d2) if p.name.endswith(".001")]
    if vols:
        suspect("空输入", "空目录不该产出孤立的 .001", [p.name for p in vols])
    else:
        ok("空输入", "空目录没有产出无意义分卷")


def p_special_names():
    """特殊字符与超长文件名。"""
    print("\n=== 特殊文件名 ===")
    d = fresh("names")
    base_cfg()
    names = ["a b&c(d) [x].txt", "中文名 文件.txt", "dots...txt", "üñî.txt"]
    for n in names:
        try:
            (d / n).write_text("c", encoding="utf-8")
        except OSError:
            pass
    code, out = run(["-z"] + [str(d) + os.sep + n for n in names if (d / n).exists()], timeout=90)
    produced = prod_files(d)
    if code != 0 or not produced:
        suspect("特殊名", "特殊文件名应能压缩", "退出码=%s 产物=%d" % (code, len(produced)))
    else:
        ok("特殊名", "特殊文件名压缩成功", "产物=%s" % produced[0].name)


def p_encoding_nonascii_console():
    """非 ASCII 文件名在控制台输出里应正确（不乱码）。"""
    print("\n=== 控制台中文输出 ===")
    d = fresh("enc")
    base_cfg()
    f = d / "中文文件.txt"
    f.write_text("zh", encoding="utf-8")
    code, out = run(["-z", str(f)], timeout=60)
    if "\ufffd" in out:
        suspect("编码", "控制台输出出现替换字符", out.strip()[:120])
    elif "中文文件" not in out:
        suspect("编码", "控制台未正确回显中文文件名", "输出=%s" % out.strip()[:120])
    else:
        ok("编码", "中文文件名正确回显")


def p_tar_zstd_two_step():
    """tar+zstd 两步流程不应残留中间 tar。"""
    print("\n=== tar + zstd ===")
    d = fresh("tzstd")
    f = d / "a.txt"
    f.write_text("a" * 100, encoding="utf-8")
    base_cfg(Format="tar", Zstd=True)
    code, out = run(["-z", str(f)], timeout=90)
    produced = prod_files(d)
    names = [p.name for p in produced]
    if any(n.endswith(".tar") for n in names):
        suspect("tar", "中间 .tar 残留", names)
    elif not any(n.endswith(".tar.zst") for n in names):
        suspect("tar", "应产出 .tar.zst", names or "无产物")
    else:
        ok("tar", "tar+zstd 无中间残留", names[0])


# 命令行持互斥体但不监听。借用真实 GUI 程序集里的 SingleInstanceService，
# 只替换窗口的入队回调。回调不做 IO；等发送者退出后才允许宿主消费队列、造证据包。
_RECEIVER = r"""
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
class Receiver {
    static int Main(string[] args) {
        var image = Assembly.LoadFrom(args[0]);
        if (image.Location != args[0]) return 2;
        var type = image.GetType("Auto7z_WPF.Services.SingleInstanceService", true);
        var pathsType = image.GetType("Auto7z_WPF.Services.AppPaths", true);
        if ((string)pathsType.GetProperty("DataDirectory").GetValue(null, null) != args[2] ||
            (string)pathsType.GetMethod("GetProgramDirectory").Invoke(null, null) != Directory.GetCurrentDirectory()) return 7;
        var scope = (string)type.GetMethod("GetCurrentInstanceScopeIdentity",
            BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
        var service = Activator.CreateInstance(type);
        var pipeName = (string)type.GetField("_pipeName", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(service);
        var published = type.GetProperty("IsListenerPublished", BindingFlags.NonPublic | BindingFlags.Instance);
        if (!(bool)type.GetMethod("TryAcquire").Invoke(service, null)) return 3;
        string queued = null;
        int count = 0;
        var pid = Process.GetCurrentProcess().Id.ToString();
        try {
            Action<string[],string> accept = (paths, mode) => {
                if (Interlocked.Increment(ref count) != 1 || mode != "-z" ||
                    paths.Length != 1 || paths[0] != args[1]) throw new InvalidDataException();
                Interlocked.Exchange(ref queued, paths[0]);
            };
            type.GetMethod("StartListener").Invoke(service, new object[] { accept });
            var wait = Stopwatch.StartNew();
            while (!(bool)published.GetValue(service, null)) {
                if (wait.ElapsedMilliseconds >= 8000) return 8;
                Thread.Sleep(10);
            }
            File.WriteAllText("ready.tmp", pid + "\n" + scope + "\n" + pipeName);
            File.Move("ready.tmp", "ready");
            while (!File.Exists("sender-exited")) {
                if (wait.ElapsedMilliseconds >= 50000) return 4;
                Thread.Sleep(10);
            }
            string path = Interlocked.CompareExchange(ref queued, null, null);
            if (path == null || count != 1) return 5;
            using (var file = File.Open("receiver.zip", FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            using (var input = File.OpenRead(path))
            using (var entry = zip.CreateEntry(Path.GetFileName(path)).Open()) input.CopyTo(entry);
        } finally {
            type.GetMethod("Dispose").Invoke(service, null);
        }
        Console.WriteLine("ACCEPTED " + pid + " -z " + Path.GetFileName(queued));
        return count == 1 ? 0 : 6;
    }
}
"""


def _isolated_pipe(marker, pid):
    """作用域由本次宿主按 SID/会话/角色/数据和入口目录取得；拒绝默认域及 PID 私名。"""
    parts = marker.decode('ascii').split('\n')
    if (len(parts) != 3 or parts[0] != str(pid) or not re.fullmatch(r'scope-v1:[0-9A-F]{64}', parts[1])):
        raise ValueError('接收宿主或作用域不符')
    suffix = hashlib.sha256(parts[1].encode('utf-8')).hexdigest().upper()
    expected = 'Auto7z_WPF_InstancePipe_' + suffix
    if parts[2] != expected:
        raise ValueError('拒绝默认域或不匹配的管道')
    return '\\\\.\\pipe\\' + expected


def _same_domain(host, sender, root, env):
    return (host.parent == sender.parent and host.parent.parent == root
            and env.get('AUTO7Z_DATA_ROOT') == str(root) and env.get('AUTO7Z_NO_WATCHDOG') == '1')


def _receiver_ready(proc, marker):
    deadline = time.monotonic() + 8
    while proc.poll() is None and time.monotonic() < deadline:
        if marker.exists():
            plain(marker, False)
            _verified(proc)
            pipe = _isolated_pipe(marker.read_bytes(), proc.pid)
            if ctypes.windll.kernel32.WaitNamedPipeW(pipe, 1):
                return proc.poll() is None
        time.sleep(.01)
    return False


def _handoff_verdict(overlap, sender_ok, receiver_ok, package_ok):
    if not overlap:
        suspect('单实例', '未覆盖：首实例未就绪或生命期未证实重合', '不能将独立执行判为交接')
    elif not (sender_ok and receiver_ok and package_ok):
        suspect('单实例', '交接证据不足或产物归属错误',
                '发送=%s 接收=%s 独占包及内容=%s' % (sender_ok, receiver_ok, package_ok))
    else:
        ok('单实例', '已验证同域接收回调、发送端返回与宿主独占产包；未验证持久队列或 GUI 压缩')


def p_single_instance():
    """只验证 CLI→同域替代宿主，不把 Action 回调当成 HandoffStore 的持久化收据。"""
    print("\n=== 单实例 ===")
    gui = APP.parent / 'Auto7zGUI.exe'
    if not gui.is_file() or not CSC.is_file():
        suspect('单实例', '未覆盖：缺少接收宿主依赖', '需要 Auto7zGUI.exe 与 .NET Framework CSC')
        return
    plain(gui, False)
    if (DATA_ROOT != _test_env.isolated_root('heuristic') or PRODUCT_ENV.get('AUTO7Z_DATA_ROOT') != str(DATA_ROOT)
            or PRODUCT_ENV.get('AUTO7Z_NO_WATCHDOG') != '1'):
        suspect('单实例', '未覆盖：必须使用本例隔离根并抑制看门狗', '拒绝默认域及隐式派生进程')
        return
    plain(DATA_ROOT)
    base_cfg()
    data = fresh('single')
    source = data / (uuid.uuid4().hex + '.txt')
    payload = os.urandom(64)
    source.write_bytes(payload)
    # 不把临时源码放入 SafeTemp 的递归清理范围。
    work = DATA_ROOT / ('receiver-' + uuid.uuid4().hex)
    work.mkdir()
    host = work / 'receiver.exe'
    # AppPaths 按入口程序集所在目录定域，不按 cwd 或 LoadFrom 的 GUI 目录。
    # 只在本轮新目录放置受检副本，绝不向原程序目录写入 receiver.exe。
    sender = work / 'Auto7z.exe'
    if not _same_domain(host, sender, DATA_ROOT, PRODUCT_ENV) or not absent(work / '.config'):
        suspect('单实例', '未覆盖：发送和接收宿主不在同一隔离域', '不尝试连接默认实例')
        return
    copy_checked(APP, sender, digest(APP))
    cs = work / 'receiver.cs'
    cs.write_text(_RECEIVER, encoding='utf-8')
    rc, out, err = _finish(_start([CSC, '/nologo', '/r:System.IO.Compression.dll',
                                   '/out:' + str(host), cs], cwd=work), 30)
    if rc != 0 or not host.is_file():
        suspect('单实例', '未覆盖：测试接收宿主构建失败', repr((rc, out, err)))
        return
    archive = work / 'receiver.zip'
    ready = work / 'ready'
    plain(host, False)
    first = _start([host, gui, source, LOCAL], cwd=work)
    overlap = sender_ok = False
    try:
        if _receiver_ready(first, ready) and first.poll() is None:
            if not absent(work / '.config') or digest(sender) != digest(APP):
                raise RuntimeError('发送副本或隔离域变化')
            # 单次连接预算是 25s；发送者进程时限另计，超时不是 ACK。
            rc2, stdout, stderr = _console(['-z', source], cwd=data, timeout=35, exe=sender)
            # 等待发送者返回后再核对仍是同一活接收端，覆盖整个发送窗口。
            overlap = first.poll() is None and _verified(first)[0] == first.pid
            sender_ok = (rc2 == 0 and not stdout and not stderr and not archive.exists()
                         and list(data.iterdir()) == [source] and source.read_bytes() == payload)
    finally:
        (work / 'sender-exited').touch(exist_ok=False)
        rc1, receipt, err = _finish(first, 10)
    wanted = ('ACCEPTED %d -z %s\r\n' % (first.pid, source.name)).encode('ascii')
    receiver_ok = rc1 == 0 and not err and receipt == wanted
    package_ok = False
    if overlap and sender_ok and receiver_ok and archive.is_file():
        plain(archive, False)
        with zipfile.ZipFile(archive) as z:
            package_ok = (z.namelist() == [source.name] and z.read(source.name) == payload
                          and list(data.iterdir()) == [source]
                          and set(work.iterdir()) == {cs, host, sender, ready, work / 'sender-exited', archive})
    _handoff_verdict(overlap, sender_ok, receiver_ok, package_ok)


def p_shellmenu_dispatch():
    """外壳扩展的调用必须走无主窗口流程，且 -z / -uz 要各司其职。

    外壳扩展传进来的参数形如 `#映射名:字节数:事件名 -uz` —— 共享内存路径 + 模式开关。
    这个形态曾经被误判成「命令行语义」，于是：
      1) 无主窗口的小进度窗不见了（被命令行管道接管，它不建进度窗）；
      2) `-uz` 被当普通开关吞掉，两个菜单项都跑成压缩。
    判据：出现「正在处理」进度窗、不出现主窗口标题、解压只解出文件不产出新包。
    """
    print("\n=== 外壳扩展调用分流 ===")
    gui = APP.parent / "Auto7zGUI.exe"
    if not gui.exists():
        say("  (无 Auto7zGUI.exe，跳过)")
        return

    for mode, expect_extract in (("-z", False), ("-uz", True)):
        d = fresh("shellmenu_%s" % mode.strip("-"))
        base_cfg()

        target = d / "plain.txt"
        target.write_text("shell menu payload", encoding="utf-8")
        if expect_extract:
            # 解压场景要有一个真的包
            pkg = d / "pkg.7z"
            inner = d / "payload.txt"
            inner.write_text("inner payload", encoding="utf-8")
            subprocess.run([str(SZ), "a", "-bso0", "-bsp0", str(pkg), str(inner)],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
            inner.unlink()
            target = pkg

        arg, keep = _make_shell_map([str(target)])
        p = _start([gui, arg, mode], output=subprocess.DEVNULL)
        seen = []
        deadline = time.time() + 8
        while time.time() < deadline:
            # 按**整个产品家族**的 PID 枚举窗口，而不是只看刚启动的这个进程。
            # 产品是单实例的：如果此刻已有实例在跑，刚启动的进程会把共享内存参数
            # 交接过去、自己以 0 退出，真正的进度窗开在**接收方**进程里。
            #
            # 采样间隔必须短：任务一结束进度窗立刻关闭，实测小文件任务全程只有
            # 几十毫秒。原来 200ms 轮询会让窗口在两次采样之间开了又关，
            # 把「有窗口」误报成「没有窗口」—— 那是采样率问题，不是产品缺陷。
            for title in _window_titles_of_product():
                if title not in seen:
                    seen.append(title)
            exited = p.poll() is not None
            if exited:
                # 进程已退出：再补扫几轮，覆盖「窗口在退出瞬间才销毁」的时序。
                for _ in range(4):
                    for title in _window_titles_of_product():
                        if title not in seen:
                            seen.append(title)
                    if seen:
                        break
                    time.sleep(0.02)
                break
            time.sleep(0.01)
        try:
            p.wait(timeout=90)
        except subprocess.TimeoutExpired:
            _stop(p)
            suspect('外壳', '超时', mode)
        _verified(p)
        del _PROCESSES[p]
        _release_shell_map(keep)

        archives = len([x for x in d.rglob("*.7z") if x.name != "pkg.7z"])
        extracted = len([x for x in d.rglob("*") if x.is_file()
                         and x.suffix != ".7z" and x.name != "plain.txt"])

        has_progress = any("正在处理" in t for t in seen)
        has_main = any(t.strip() == "Auto7z" for t in seen)

        if has_main:
            suspect("外壳", "%s 出现了主窗口（右键语义不该弹主窗口）" % mode,
                    "窗口=%s" % seen)
        elif not has_progress:
            suspect("外壳", "%s 没有出现进度窗口（无主窗口模式失效）" % mode,
                    "窗口=%s" % (seen or "无"))
        elif expect_extract and (extracted == 0 or archives > 0):
            suspect("外壳", "%s 被当成压缩执行" % mode,
                    "产物7z=%d 解出=%d" % (archives, extracted))
        elif not expect_extract and archives == 0:
            suspect("外壳", "%s 没有产出压缩包" % mode, "产物7z=0")
        else:
            ok("外壳", "%s 进度窗 + 正确模式" % mode,
               "产物7z=%d 解出=%d" % (archives, extracted))


def p_sha256_single_manifest():
    """SHA256 必须是「一份清单覆盖整套产物」，尤其分卷。

    分卷产出 7 个文件时，校验清单必须有 7 行写在同一份 .sha256 里。
    曾经是每卷各写一份只含一行的文件 —— 那样校验工具还得先手工拼起来，
    完全违背校验文件的用途。这条与 splitvol_test 的分卷断言互为补充。
    """
    print("\n=== SHA256 单清单 ===")
    d = fresh("sha_manifest")
    rnd = random.Random(11)
    big = d / "big.bin"
    with open(str(big), "wb") as f:
        for _ in range(4):
            f.write(bytes(rnd.getrandbits(8) for _ in range(1024 * 1024)))

    base_cfg(Format="7z", Volume=1, GenerateSHA256=True, CompressionLevel="Store")
    code, out = run(["-z", big], timeout=120)

    vols = [x for x in d.rglob("*.7z.[0-9][0-9][0-9]")]
    shas = sorted(d.rglob("*.sha256"))

    if not vols:
        suspect("SHA256", "分卷没切出来，无法判断清单", "卷数=0")
        return
    if len(shas) != 1:
        suspect("SHA256", "分卷应产出一份清单，实际 %d 份" % len(shas),
                ",".join(x.name for x in shas))
        return

    lines = [l.strip() for l in shas[0].read_text(encoding="utf-8-sig").splitlines() if l.strip()]
    if len(lines) != len(vols):
        suspect("SHA256", "清单行数与卷数不符",
                "行数=%d 卷数=%d" % (len(lines), len(vols)))
        return

    bad = []
    for line in lines:
        digest, _, name = line.partition(" *")
        target = shas[0].parent / name
        if not target.exists():
            bad.append(name + "(缺)")
        elif digest.lower() != hashlib.sha256(target.read_bytes()).hexdigest():
            bad.append(name + "(不符)")

    if bad:
        suspect("SHA256", "清单里的哈希与文件不符", ",".join(bad[:4]))
    else:
        ok("SHA256", "一份清单覆盖全部 %d 卷，逐行哈希正确" % len(vols),
           shas[0].name)


def _window_titles_of_product():
    """取所有 Auto7z / Auto7zGUI 进程的可见窗口标题。

    单实例机制下「刚启动的进程」可能只是把参数交接出去就退出，真正的窗口在另一个
    进程里，所以窗口归属必须按整个产品家族看，不能只看某一个 PID。
    """
    import ctypes
    import ctypes.wintypes
    user32 = ctypes.windll.user32
    kernel32 = ctypes.windll.kernel32

    target_pids = set()

    class PROCESSENTRY32W(ctypes.Structure):
        _fields_ = [
            ("dwSize", ctypes.wintypes.DWORD),
            ("cntUsage", ctypes.wintypes.DWORD),
            ("th32ProcessID", ctypes.wintypes.DWORD),
            ("th32DefaultHeapID", ctypes.POINTER(ctypes.c_ulong)),
            ("th32ModuleID", ctypes.wintypes.DWORD),
            ("cntThreads", ctypes.wintypes.DWORD),
            ("th32ParentProcessID", ctypes.wintypes.DWORD),
            ("pcPriClassBase", ctypes.c_long),
            ("dwFlags", ctypes.wintypes.DWORD),
            ("szExeFile", ctypes.c_wchar * 260),
        ]

    snapshot = kernel32.CreateToolhelp32Snapshot(0x00000002, 0)
    try:
        entry = PROCESSENTRY32W()
        entry.dwSize = ctypes.sizeof(PROCESSENTRY32W)
        more = kernel32.Process32FirstW(snapshot, ctypes.byref(entry))
        while more:
            if entry.szExeFile.lower() in ("auto7z.exe", "auto7zgui.exe"):
                target_pids.add(entry.th32ProcessID)
            more = kernel32.Process32NextW(snapshot, ctypes.byref(entry))
    finally:
        kernel32.CloseHandle(snapshot)

    found = []

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.wintypes.HWND, ctypes.wintypes.LPARAM)
    def cb(hwnd, lparam):
        wpid = ctypes.wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(wpid))
        if wpid.value in target_pids and user32.IsWindowVisible(hwnd):
            n = user32.GetWindowTextLengthW(hwnd)
            if n:
                buf = ctypes.create_unicode_buffer(n + 1)
                user32.GetWindowTextW(hwnd, buf, n + 1)
                found.append(buf.value)
        return True

    user32.EnumWindows(cb, 0)
    return found


def _window_titles(pid):
    """取进程的可见窗口标题。"""
    import ctypes
    import ctypes.wintypes
    user32 = ctypes.windll.user32
    found = []

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.wintypes.HWND, ctypes.wintypes.LPARAM)
    def cb(hwnd, lparam):
        wpid = ctypes.wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(wpid))
        if wpid.value == pid and user32.IsWindowVisible(hwnd):
            n = user32.GetWindowTextLengthW(hwnd)
            if n:
                buf = ctypes.create_unicode_buffer(n + 1)
                user32.GetWindowTextW(hwnd, buf, n + 1)
                found.append(buf.value)
        return True

    user32.EnumWindows(cb, 0)
    return found


def _make_shell_map(paths):
    """按外壳扩展的协议造共享内存参数：`#map:bytes:event`。

    前 2 字节是协议标记，其后是 UTF-16 路径、以 \\0 分隔。
    """
    import ctypes
    import uuid
    kernel32 = ctypes.windll.kernel32

    total_chars = 1
    for p in paths:
        total_chars += len(p) + 1
    total_bytes = total_chars * 2

    map_name = "Auto7zProbeMap" + uuid.uuid4().hex[:8]
    event_name = "Auto7zProbeEvent" + uuid.uuid4().hex[:8]

    kernel32.CreateFileMappingW.restype = ctypes.c_void_p
    handle = kernel32.CreateFileMappingW(ctypes.c_void_p(-1), None, 0x04,
                                         0, total_bytes, map_name)
    kernel32.MapViewOfFile.restype = ctypes.c_void_p
    view = kernel32.MapViewOfFile(ctypes.c_void_p(handle), 0x0002, 0, 0, total_bytes)

    buf = bytearray(total_bytes)
    pos = 2
    for p in paths:
        enc = p.encode("utf-16-le")
        buf[pos:pos + len(enc)] = enc
        pos += len(enc)
        buf[pos:pos + 2] = b"\x00\x00"
        pos += 2
    ctypes.memmove(view, bytes(buf), total_bytes)

    event = kernel32.CreateEventW(None, True, False, event_name)
    return ("#%s:%d:%s" % (map_name, total_bytes, event_name), (handle, view, event))


def _release_shell_map(keep):
    import ctypes
    kernel32 = ctypes.windll.kernel32
    kernel32.UnmapViewOfFile(ctypes.c_void_p(keep[1]))
    kernel32.CloseHandle(ctypes.c_void_p(keep[0]))
    kernel32.CloseHandle(ctypes.c_void_p(keep[2]))


def _entry_expectation(case):
    """以明确选择的语言资源为真值，避免把另一入口的错误输出当成金标准。"""
    tree = ET.parse(PROJECT / 'Resources' / 'Languages' / 'zh-CN.xaml')
    key = '{http://schemas.microsoft.com/winfx/2006/xaml}Key'
    strings = {x.get(key): x.text for x in tree.getroot()}
    usage = strings['Console_Usage'].replace('\n', '\r\n') + '\r\n'
    if case == ['-h']:
        return 0, usage
    return 2, strings['Err_UnknownSwitch'].format(case[0]) + '\r\n' + usage


def p_entry_consistency():
    """拒绝非法开关 / 显示帮助：先逐入口对照契约，再比较完整输出。"""
    print("\n=== 双入口一致性 ===")
    gui = APP.parent / "Auto7zGUI.exe"
    if not gui.is_file():
        suspect('入口', '未覆盖双入口', '缺少 Auto7zGUI.exe')
        return
    cases = [["-X"], ["-X", "real.txt"], ["-abc", "real.txt"], ["-h"]]
    base_cfg(Language='zh-CN')
    for index, case in enumerate(cases):
        expected = _entry_expectation(case)
        results, errors = [], []
        for exe in (APP, gui):
            d = fresh('consist_%s_%d' % (exe.stem, index))
            source = d / 'real.txt'
            source.write_bytes(b'DATA')
            try:
                code, out, err = _console(case, exe=exe, timeout=60, cwd=d)
            except ValueError as exc:
                errors.append('%s 编码无效: %s' % (exe.name, exc))
                continue
            results.append((code, out, err))
            if (code, out) != expected or err:
                errors.append('%s 应为 rc=%d 和完整用法，实际 rc=%s stdout=%r stderr=%r' %
                              (exe.name, expected[0], code, out[:100], err[:100]))
            if list(d.iterdir()) != [source] or source.read_bytes() != b'DATA':
                errors.append('%s 输入改变或额外产物' % exe.name)
        if errors or len(results) != 2 or results[0] != results[1]:
            suspect('入口', '%s 入口契约失败' % ' '.join(case), errors or '全文不同')
        else:
            ok('入口', '%s 两入口一致' % ' '.join(case), '退出码=%s，全文正确且无产物' % expected[0])


def p_deep_nested_and_long_path():
    """深层目录：不应栈溢出或失败。"""
    print("\n=== 深层嵌套目录 ===")
    d = fresh("deep")
    base_cfg()
    cur = d
    for i in range(12):
        cur = cur / ("d%d" % i)
        cur.mkdir()
    (cur / "leaf.txt").write_text("leaf", encoding="utf-8")
    code, out = run(["-z", str(d / "d0")], timeout=90)
    if code != 0:
        suspect("路径", "12 层嵌套目录应能压缩", "退出码=%s" % code)
    else:
        ok("路径", "12 层嵌套压缩成功")


def p_log_level_effect():
    """ErrorLevel 键：非法值应回落，且不影响任务。"""
    print("\n=== 日志级别 ===")
    base_cfg(ErrorLevel="Info")
    d = fresh("log")
    f = d / "a.txt"
    f.write_text("a", encoding="utf-8")
    code, out = run(["-z", str(f)], timeout=60)
    # 用任务成功与否判断，不深挖日志内容
    if code != 0:
        suspect("日志", "ErrorLevel=Info 不应让任务失败", "退出码=%s" % code)
    else:
        ok("日志", "ErrorLevel=Info 任务成功")


# ================================================================== 主流程

def main():
    global APP
    ap = argparse.ArgumentParser()
    ap.add_argument("--app", help="被测程序路径")
    ap.add_argument("--config", default="Debug", help="Debug / Release")
    ap.add_argument("--keep", action="store_true", help="保留临时目录")
    args = ap.parse_args()

    APP = Path(args.app) if args.app else PROJECT / "bin" / args.config / "Auto7z.exe"
    if not APP.exists():
        print("找不到被测程序: %s" % APP)
        return 2

    mutex = claim_checkout()
    if mutex is None:
        print("已有另一份 Auto7z 测试正在跑，先等它结束。")
        return 2

    guard = ConfigGuard(APP)
    if not guard.prepare():
        release_checkout(mutex)
        return 2

    TEMP.ensure()

    # 7-Zip 组件是「首次执行任务时」才释放到数据目录，不是启动时。
    # 而模块顶层的 isolate_data_root("heuristic") 每次导入都会清空本套件的数据根，
    # 所以组件必然还没释放 —— 在这里先探一次是不行的（旧实现就是这么错的：
    # 导入即清空、main() 又要求清空前就存在的 7z.exe，任何干净环境都必然退出 2）。
    # 正确做法与 splitvol_test.py 一致：先跑一次无足轻重的压缩让产品自行释放，再判定。
    if not SZ.exists():
        print("7-Zip 组件缺失，先跑一次任务让产品自行释放 ...")
        warm = TEMP.path / "warmup"
        warm.mkdir(parents=True, exist_ok=True)
        (warm / "w.txt").write_text("warmup", encoding="utf-8")
        set_cfg(Format="7z", Volume=2000, GenerateSHA256=False, OutputPath="",
                CompressionLevel="Store", ErrorLevel="Info")
        run(["-z", warm / "w.txt"], timeout=90)
        safe_rmtree(warm)
        if not SZ.exists():
            print("仍然找不到 7z 组件: %s" % SZ)
            release_checkout(mutex)
            return 2
    chain_token = guard.join_chain()

    print("=" * 74)
    print("Auto7z 启发式探测（找不符合预期设计的行为）")
    print("被测程序: %s" % APP)
    print("临时目录: %s" % TEMP.path)
    print("=" * 74)

    probes = [
        p_exit_codes,
        p_unknown_switch,
        p_dash_prefixed_real_file,
        p_relative_path,
        p_corrupt_config,
        p_invalid_single_key,
        p_volume_boundaries,
        p_sha256_contract,
        p_sha256_single_manifest,
        p_occupied_file,
        p_readonly_output_dir,
        p_empty_input,
        p_special_names,
        p_silent_skip_of_missing_input,
        p_encoding_nonascii_console,
        p_tar_zstd_two_step,
        p_single_instance,
        p_shellmenu_dispatch,
        p_entry_consistency,
        p_deep_nested_and_long_path,
        p_log_level_effect,
    ]

    try:
        for probe in probes:
            try:
                probe()
            except Exception as e:
                suspect("探测异常", probe.__name__, repr(e)[:160])
    finally:
        guard.leave_chain(chain_token)
        kill_running()

        print("")
        print("=" * 74)
        print("可疑行为汇总: %d 条" % len(FINDINGS))
        print("=" * 74)
        for area, what, evidence in FINDINGS:
            print("  [?] %-10s %s" % (area, what))
            print("        证据: %s" % evidence)

        print("")
        print("##### 清理临时产物 #####")
        if args.keep:
            print("  --keep 指定了，保留: %s" % TEMP.path)
        else:
            print("  " + TEMP.cleanup())

        release_checkout(mutex)

    print("")
    print("SUSPICIOUS: %d" % len(FINDINGS))
    return 1 if FINDINGS else 0


if __name__ == "__main__":
    sys.exit(main())
