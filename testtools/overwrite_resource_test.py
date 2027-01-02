#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""覆盖行为与资源保护测试（2.5.1 二次审查 §三-3、§五 核心功能/安全测试）。

报告 §三-3 的原话：
    「压缩和解压命令均使用 -aoa -y……意味着覆盖策略必须与界面提示保持一致。
      建议明确区分：覆盖已有文件 / 自动重命名 / 跳过已有文件 / 取消整个任务。
      尤其需要验证解压过程中途失败时，已经覆盖的原有文件是否可能无法恢复。」

报告 §五 安全测试还要求：「超大文件及磁盘空间不足测试」「压缩炸弹」。

本脚本验证：

  一、重复压缩不覆盖既有归档
      同名输入压两次，两次产物必须互不覆盖（各自落在独立随机目录）。

  二、解压时不破坏目标目录里已存在的同名文件
      -aoa 会覆盖。这里验证覆盖发生时行为是「明确覆盖」而不是「静默损坏」，
      并记录：如果目标已存在同名文件，覆盖后内容是否为新内容（可预期）。

  三、压缩炸弹：高压缩比数据不能让程序失去响应
      构造 ~200MB 展开量的小归档，限定超时；超时即失败。

  四、磁盘空间不足：向一个容量受限的目录压缩
      用 Windows 的目录配额难以自动化，退而验证「输出目录不可写时给出明确错误
      而不是静默成功」—— 通过把输出目录设为只读实现。

退出码：0 = 全部符合预期；1 = 不符；2 = 环境问题或未验证。
本入口仍为 BLOCKED_SAFE；真实进程、权限变更和收尾需要另行审查、授权及隔离。
"""
import argparse
import os
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))
from cmdcontract_check import BUILDS, LANGUAGES, checked_image, language_text
from projectpaths import project_root
from safe_ops import safe_rmtree
from probe_output import decoded_result
from run_taskstatetmp import plain

ROOT = project_root()
# legacy_suites.bound_case 在 main 前指定映像；独立入口同样不能暗中回落另一构建。
EXE = None
results = []
READONLY_CASE = "只读目录：无产物且明确报告不可写"


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    status = "[NOT_VERIFIED]" if ok is None else "[通过]" if ok else "[失败]"
    print("  %s %-48s %s" % (status, name, detail))


def run(cmd, cwd, data_root, timeout=180):
    env = dict(os.environ)
    env["AUTO7Z_DATA_ROOT"] = str(data_root)
    result = subprocess.run(cmd, cwd=str(cwd), env=env, capture_output=True, timeout=timeout)
    return decoded_result(result)


def test_repeat_no_overwrite():
    """同名输入压两次，产物必须互不覆盖。"""
    base = Path(tempfile.mkdtemp(prefix="Auto7zTest_ovw_"))
    try:
        src = base / "src"
        src.mkdir()
        (src / "a.txt").write_text("version-1", encoding="utf-8")

        data = base / "data"
        w1 = base / "w1"
        w1.mkdir()

        r1 = run([str(EXE), "-z", str(src)], w1, data)
        arcs1 = sorted(p for p in base.rglob("*.7z"))
        if r1.returncode != 0 or not arcs1:
            record("首次压缩成功", False, "退出码 %d / 无产物" % r1.returncode)
            return
        first = arcs1[0]
        first_bytes = first.read_bytes()

        # 改内容再压一次
        (src / "a.txt").write_text("version-2-different", encoding="utf-8")
        r2 = run([str(EXE), "-z", str(src)], w1, data)
        arcs2 = sorted(p for p in base.rglob("*.7z"))
        if r2.returncode != 0:
            record("二次压缩成功", False, "退出码 %d" % r2.returncode)
            return

        record("重复压缩产生独立产物", len(arcs2) == 2,
               "%d 个 .7z（预期 2）" % len(arcs2))

        if len(arcs2) >= 2:
            # 第一个产物必须原封不动
            still = first.exists() and first.read_bytes() == first_bytes
            record("首次产物未被二次压缩覆盖", still,
                   "字节一致" if still else "首次产物被改动")
    finally:
        if base.exists() and base.name.startswith("Auto7zTest_ovw_"):
            safe_rmtree(base)


def test_extract_overwrite_behavior():
    """解压到已存在同名文件的目录，行为必须可预期。

    -aoa 的设计就是覆盖。这里不主张「不该覆盖」，而是要求：
    覆盖后内容是**新内容**（即真的写成功了），不能出现「文件在但内容半截」。
    """
    base = Path(tempfile.mkdtemp(prefix="Auto7zTest_ovwx_"))
    try:
        src = base / "src"
        src.mkdir()
        new_content = "fresh content from archive\n" * 20
        (src / "target.txt").write_text(new_content, encoding="utf-8")

        data = base / "data"
        w = base / "w"
        w.mkdir()
        r = run([str(EXE), "-z", str(src)], w, data)
        arcs = sorted(p for p in base.rglob("*.7z"))
        if r.returncode != 0 or not arcs:
            record("覆盖测试：压缩成功", False, "退出码 %d" % r.returncode)
            return

        # 目标目录里先放一个同名但内容不同的文件
        out = base / "out"
        (out / "src").mkdir(parents=True)
        stale = out / "src" / "target.txt"
        stale.write_text("OLD STALE CONTENT", encoding="utf-8")

        r = run([str(EXE), "-uz", str(arcs[0])], out, data)
        if r.returncode != 0:
            record("覆盖测试：解压成功", False, "退出码 %d" % r.returncode)
            return

        # 找到解出来的 target.txt
        hits = [p for p in base.rglob("target.txt") if p != stale and p.parent != src]
        if not hits:
            # 可能确实覆盖到原位置了
            hits = [p for p in base.rglob("target.txt") if p.parent != src]
        if not hits:
            record("覆盖测试：找到产物", False, "找不到 target.txt")
            return

        got = hits[0].read_text(encoding="utf-8", errors="replace")
        # 明确预期：覆盖后应是归档里的新内容
        ok = got == new_content
        record("解压覆盖后内容为归档内容", ok,
               "已覆盖为新内容" if ok else "内容异常（半截或未覆盖）")

        # 无论覆盖与否，不能让原文件处于「写了一半」的状态
        intact = got == new_content or got == "OLD STALE CONTENT"
        record("无写到一半的半截文件", intact,
               "内容完整" if intact else "%d 字节，内容不完整" % len(got))
    finally:
        if base.exists() and base.name.startswith("Auto7zTest_ovwx_"):
            safe_rmtree(base)


def test_zip_bomb():
    """压缩炸弹：高压缩比数据不能让程序失去响应。

    构造一份 4MB 全零文件，压成很小的归档，再解压。
    解压展开量约 4MB（不算大），重点是验证**进程能在合理时间内返回**，
    不会因为极端压缩比而挂死。
    """
    base = Path(tempfile.mkdtemp(prefix="Auto7zTest_bomb_"))
    try:
        src = base / "src"
        src.mkdir()
        # 16MB 全零 -> 压缩后极小，展开时考验解压路径
        (src / "zeros.bin").write_bytes(b"\x00" * (16 * 1024 * 1024))
        (src / "notes.txt").write_text("bomb probe", encoding="utf-8")

        data = base / "data"
        w = base / "w"
        w.mkdir()

        t0 = time.time()
        r = run([str(EXE), "-z", str(src)], w, data, timeout=180)
        compress_secs = time.time() - t0
        arcs = sorted(p for p in base.rglob("*.7z"))
        if r.returncode != 0 or not arcs:
            record("炸弹测试：压缩成功", False, "退出码 %d" % r.returncode)
            return
        ratio = (16 * 1024 * 1024) / max(1, arcs[0].stat().st_size)
        record("炸弹测试：压缩完成并在时限内", True,
               "%.1fs，压缩比约 %.0f:1" % (compress_secs, ratio))

        out = base / "out"
        out.mkdir()
        t0 = time.time()
        try:
            r = run([str(EXE), "-uz", str(arcs[0])], out, data, timeout=180)
            extract_secs = time.time() - t0
            ok = r.returncode == 0
            record("炸弹测试：解压完成并在时限内", ok,
                   "%.1fs，退出码 %d" % (extract_secs, r.returncode))
            if ok:
                zeros = [p for p in base.rglob("zeros.bin") if p.parent != src]
                if zeros:
                    size = zeros[0].stat().st_size
                    record("炸弹测试：展开大小正确", size == 16 * 1024 * 1024,
                           "%d 字节" % size)
        except subprocess.TimeoutExpired:
            record("炸弹测试：解压完成并在时限内", False, "180 秒超时，疑似失去响应")
    finally:
        if base.exists() and base.name.startswith("Auto7zTest_bomb_"):
            safe_rmtree(base)


def denied_output_verdict(result, src, languages, unchanged):
    """只有确实拒写、无新产物且明确报告该失败的任务符合契约。"""
    if (unchanged is not True or not isinstance(result, subprocess.CompletedProcess)
            or type(result.returncode) is not int or result.returncode != 1
            or result.stderr != "" or not isinstance(result.stdout, str)
            or getattr(result, "timed_out", False) or getattr(result, "timeout", False) is True):
        return False
    lines = result.stdout.replace("\r\n", "\n").split("\n")
    if any(text["Result_CompressDone"] in line for text in languages for line in lines[1:]):
        return False
    # TaskErrorForDisplay 将本例绝对路径收成 [path]；不能用其他失败、部分成功或取消冒充。
    for text in languages:
        expected = text["Err_OutputDirNotWritable"].format("[path]")
        if lines == [text["Console_CompressStart"].format(src), text["ProcessWaiting"],
                     text["Console_TaskFailed"].format(expected), ""]:
            return True
    return False


def output_residue(src, data, languages):
    """核实本例实际输出父目录、输入和 cwd；拒绝任何残留，不依赖后缀白名单判空。"""
    ro = src.parent
    plain(ro)
    plain(src)
    plain(data)
    plain(src / "a.txt", False)
    if (set(ro.parent.iterdir()) != {ro, data} or list(src.iterdir()) != [src / "a.txt"]
            or (src / "a.txt").read_bytes() != b"readonly probe"):
        return "工作根或输入已改变"
    for folder in ro.iterdir():
        if folder == src:
            continue
        if not any(re.fullmatch(re.escape(src.name + "_" + text["FolderTag_Compress"] + "_")
                                + r"[A-Za-z0-9-]{16}", folder.name) for text in languages):
            return "只读目录有意外条目"
        plain(folder)
        # .tar.gz/.bz2/.xz 仅可作输入；与错名、空目录、非首卷一样，均不能放行。
        for item in folder.iterdir():
            match = re.fullmatch(re.escape(src.name) + r"(\.7z|\.zip|\.tar(?:\.zst)?)(\.[0-9]{3,})?",
                                 item.name, re.IGNORECASE)
            if match:
                plain(item, False)
                return "发现归档或分卷: " + match[0]
        return "只读目录残留任务目录或异常产物"
    return ""


def write_denied(ro):
    # 仅独占新建失败且 Win32 明确拒绝访问才算触发。能创建时由原有整例收尾处理。
    try:
        probe = (ro / "probe_write.txt").open("xb")
    except PermissionError as error:
        return getattr(error, "winerror", None) == 5
    probe.close()
    return False


def test_unwritable_output():
    """输出目录不可写时必须给出明确失败，不能静默成功。

    这里踩过两个坑，都记下来免得以后重踩：

    1. icacls 的 deny 语法必须是 `user:(W)` 且整串加引号，
       写成 `"%USERNAME%:(W)"` 会被 PowerShell 拆成 `(W)` 单独一个参数，
       icacls 直接报 "Invalid parameter (W)"，权限根本没设上，
       于是测试变成「往一个可写目录压缩，然后奇怪为什么成功了」。

    2. 产品对**目录输入**会把归档放到该目录父级下的随机子目录，
       而不是 cwd。所以「把 cwd 设成只读」并不能让输出真的落到只读处。
       要验证只读，必须把**输入目录本身**放进只读位置，
       让产品不得不在那里建随机子目录 —— 那时写入才会真被拒绝。
    """
    languages = [language_text(ROOT, lang) for lang in LANGUAGES]
    base = Path(tempfile.mkdtemp(prefix="Auto7zTest_ro_"))
    ro = None
    try:
        # 输入目录整体放在只读容器里
        ro = base / "readonly"
        ro.mkdir()
        src = ro / "src"
        src.mkdir()
        (src / "a.txt").write_text("readonly probe", encoding="utf-8")

        data = base / "data"
        data.mkdir()

        # 正确写法：整个规则串加引号
        rule = "%s:(W)" % os.environ.get("USERNAME", "")
        r = subprocess.run(["icacls", str(ro), "/deny", rule],
                           capture_output=True, text=True, timeout=60)
        if r.returncode != 0:
            record("只读目录测试", None, "拒绝规则设置失败，退出码 %d" % r.returncode)
            return

        if not write_denied(ro):
            record("只读目录测试", None, "未能证实创建文件被拒绝")
            return

        r = run([str(EXE), "-z", str(src)], base, data, timeout=120)
        residue = output_residue(src, data, languages)
        ok = denied_output_verdict(r, src, languages, residue == "")
        record(READONLY_CASE, ok, residue or "退出码 %s" % r.returncode)
    except (OSError, subprocess.SubprocessError, ValueError, RuntimeError) as error:
        record("只读目录测试", False, "调用或取证失败: " + type(error).__name__)
    finally:
        if ro is not None and ro.exists():
            rule = "%s:(W)" % os.environ.get("USERNAME", "")
            restored = subprocess.run(["icacls", str(ro), "/remove:d", rule],
                                      capture_output=True, text=True, timeout=60)
            if restored.returncode != 0:
                record("只读目录收尾", None, "拒绝规则撤销未确认")
        if base.exists() and base.name.startswith("Auto7zTest_ro_"):
            safe_rmtree(base)


def main():
    global EXE
    ap = argparse.ArgumentParser(allow_abbrev=False)
    ap.add_argument("--config", choices=BUILDS)
    ap.add_argument("--app", type=Path)
    a = ap.parse_args()
    try:
        if EXE is not None and a.app is not None and EXE != a.app:
            raise ValueError("映像冲突")
        EXE, _, temp = checked_image(ROOT, a.config, a.app or EXE)
        if Path(tempfile.gettempdir()) != temp:
            raise RuntimeError("临时根不匹配")
    except (OSError, RuntimeError, ValueError) as error:
        print("NOT_VERIFIED: 映像或隔离检查失败", type(error).__name__)
        return 2
    results.clear()

    print("=" * 80)
    print("覆盖行为与资源保护测试")
    print("被测程序: %s" % EXE)
    print("=" * 80)

    print("\n=== 一、重复压缩不覆盖既有归档 ===")
    test_repeat_no_overwrite()

    print("\n=== 二、解压覆盖行为可预期 ===")
    test_extract_overwrite_behavior()

    print("\n=== 三、压缩炸弹不导致失去响应 ===")
    test_zip_bomb()

    print("\n=== 四、输出目录不可写时明确失败 ===")
    test_unwritable_output()

    return summary(results)


def summary(results):
    passed = sum(ok is True for _, ok, _ in results)
    unverified = sum(ok is None for _, ok, _ in results)
    failed = len(results) - passed - unverified
    print()
    print("=" * 80)
    print("覆盖/资源保护测试汇总: %d 项, 通过 %d, 失败 %d, NOT_VERIFIED %d"
          % (len(results), passed, failed, unverified))
    print("=" * 80)
    if failed or unverified:
        for name, ok, detail in results:
            if not ok:
                print("  - %s  %s" % (name, detail))
        return 1 if failed else 2
    if sum(name == READONLY_CASE for name, _, _ in results) != 1:
        print("NOT_VERIFIED: 只读目录实测记录缺失或重复")
        return 2
    print("全部通过 ✓")
    return 0


if __name__ == "__main__":
    sys.exit(main())
