#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""强制终止（taskkill / 任务管理器「结束进程」）下的崩溃恢复测试。

## 为什么必须单独一个套件

`crashrecover_test.py` 用的是 `proc.kill()`，那是 Python 的 `TerminateProcess`。
它与用户现场（任务管理器结束进程 / `taskkill /F`）**在句柄释放时机上并不等价**：
任务管理器结束进程时，父进程被杀但 7z 子进程往往仍在写盘，Windows 还要回收
一批句柄 —— 恢复流程面对的磁盘状态因此不同。

2.5.5 之前本套件不存在，`crashrecover_test` 全部通过，而现场「崩溃后残留没被删掉」
依然存在。**测试绿了不等于功能对**，缺的正是这一层覆盖。

## 覆盖的场景矩阵

    A  压缩中强杀（分卷，7z 仍在写）        → 残留必须清理
    B  压缩中强杀（不分卷）                  → 残留必须清理
    C  压缩已完成、算校验值期间强杀（单卷）  → **归档必须保留**
    D  压缩已完成、算校验值期间强杀（分卷）  → **归档必须保留**
    E  外壳菜单入口压缩中强杀                → 残留必须清理
    F  解压中强杀                            → 残留必须清理
    G  强杀后保留孤儿 7z（句柄未释放）        → 仍必须清理
    H  崩溃点 A（锁在、状态未写）             → 保守清理，不删用户文件

C/D 是 2.5.5 修的数据丢失：压缩已经写完，归档完整可用，但状态仍是 active。
旧实现把它当「半套分卷」整目录删除 —— 用户几小时的成果消失。
**这两个场景在 2.5.5 之前必红**，是本套件的核心价值。

## 判定原则

每个场景都断言两件事：
  1. **该清的清掉了**（残片不留在盘上）；
  2. **该留的留下了**（完整归档不被误删）。
只断言其一会让测试变成单向的：只查 1 会退化成「永不清理」，
只查 2 会退化成「继续删掉用户的成果」。

用法:
    python taskkill_crash_test.py                  # 默认 Debug 构建
    python taskkill_crash_test.py --app <Auto7z.exe>
    python taskkill_crash_test.py --quick          # 只跑核心 4 个场景
    python taskkill_crash_test.py --keep           # 保留临时目录

退出码: 0 = 全部通过, 1 = 有失败项, 2 = 环境不满足
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from product_naming import is_product_dir_name  # noqa: E402
from safe_ops import SafeTemp, safe_rmtree  # noqa: E402

# 数据目录改道必须早于 config_guard 导入（理由见 test_env 的模块文档）。
from test_env import isolate_data_root
DATA_ROOT = isolate_data_root("taskkill")

from config_guard import ConfigGuard, claim_checkout, release_checkout  # noqa: E402

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"

LOCAL = DATA_ROOT / "Auto7z"
STATE_FILE = LOCAL / "TaskState.json"
LOCK_FILE = LOCAL / "job.lock"
CONFIG_FILE = LOCAL / "Auto7z.json"

TEMP = SafeTemp("taskkill")

import test_env as _test_env  # noqa: E402
PRODUCT_ENV = _test_env.child_env("taskkill")


class Result(object):
    def __init__(self):
        self.items = []
        self.failed = 0
        self.skipped = 0

    def add(self, name, ok, detail=""):
        self.items.append((name, ok, detail))
        if not ok:
            self.failed += 1
        print("  [%s] %-40s %s" % ("通过" if ok else "失败", name, detail))

    def skip(self, name, detail=""):
        self.skipped += 1
        print("  [跳过] %-40s %s" % (name, detail))

    def summary(self):
        print("")
        print("=" * 72)
        print("强制终止崩溃恢复测试汇总: %d 项, 失败 %d 项, 跳过 %d 项"
              % (len(self.items), self.failed, self.skipped))
        print("=" * 72)
        for name, ok, detail in self.items:
            print("  [%s] %-40s %s" % ("通过" if ok else "失败", name, detail))


# ---------------------------------------------------------------- 工具函数

def read_state_retry(tries=200, delay=0.02):
    """读 TaskState.json。

    产品用 File.Replace 原子写，替换瞬间文件可能被独占 —— 直接读会 PermissionError。
    这是测试侧的读取竞态，不是产品缺陷，必须重试。
    """
    for _ in range(tries):
        try:
            return json.loads(STATE_FILE.read_text(encoding="utf-8"))
        except (PermissionError, OSError, ValueError):
            time.sleep(delay)
    return None


def read_issue_log():
    logs = LOCAL / "Logs"
    if not logs.is_dir():
        return ""
    chunks = []
    for f in sorted(logs.glob("Auto7z_Issue_*.log")):
        try:
            chunks.append(f.read_text(encoding="utf-8", errors="replace"))
        except OSError:
            continue
    return "\n".join(chunks)


def cleanup_state_files():
    for f in (STATE_FILE, Path(str(STATE_FILE) + ".bak"), LOCK_FILE):
        try:
            if f.exists():
                f.unlink()
        except OSError:
            pass


def write_config(**kv):
    """写配置。键名与 ConfigService 的键表一致（Volume 单位是 MB）。"""
    CONFIG_FILE.parent.mkdir(parents=True, exist_ok=True)
    base = {"ErrorLevel": "Info"}
    base.update(kv)
    CONFIG_FILE.write_text(json.dumps(base, ensure_ascii=False), encoding="utf-8")


def make_file(path, mb):
    path.parent.mkdir(parents=True, exist_ok=True)
    chunk = os.urandom(4 * 1024 * 1024)
    remaining = mb
    with open(path, "wb") as f:
        while remaining > 0:
            f.write(chunk)
            remaining -= 4


def ps(cmd):
    r = subprocess.run(["powershell", "-NoProfile", "-Command", cmd],
                       capture_output=True, text=True)
    return r.stdout.strip()


def count_7z():
    out = ps("(Get-Process 7z -ErrorAction SilentlyContinue | Measure-Object).Count")
    try:
        return int(out)
    except ValueError:
        return 0


def kill_all_7z():
    """清掉所有 7z 孤儿进程。

    必须做：上一场景遗留的 7z 会持有文件句柄，让下一场景的目录创建/删除莫名失败。
    这类「测试之间互相污染」正是历史上一批假失败的来源。
    """
    ps("Get-Process 7z -ErrorAction SilentlyContinue | Stop-Process -Force")
    time.sleep(0.8)


def taskkill(pid, tree=False):
    """模拟任务管理器「结束进程」/「结束进程树」。"""
    args = ["taskkill", "/F", "/PID", str(pid)]
    if tree:
        args = ["taskkill", "/F", "/T", "/PID", str(pid)]
    subprocess.run(args, capture_output=True, timeout=30)


def wait_for(predicate, timeout=60, interval=0.02):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if predicate():
            return True
        time.sleep(interval)
    return predicate()


def run_app(app, args, timeout=180):
    try:
        r = subprocess.run([str(app)] + args, capture_output=True, timeout=timeout,
                           env=PRODUCT_ENV)
        return r.returncode
    except subprocess.TimeoutExpired:
        return -1


def start_task(app, mode, target):
    return subprocess.Popen([str(app), mode, str(target)],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            env=PRODUCT_ENV)


def product_dirs(parent):
    out = []
    if not parent.exists():
        return out
    for d in parent.iterdir():
        try:
            if d.is_dir() and is_product_dir_name(d.name):
                out.append(d)
        except OSError:
            continue
    return out


def dir_listing(path):
    try:
        return sorted(p.name for p in path.iterdir())
    except OSError:
        return []


def classify_verdict(outdir, expect_keep):
    """按期望判定并给出人话结论。"""
    exists = outdir.exists()
    listing = dir_listing(outdir) if exists else []

    # 只剩所有权标记 / 清单半成品 → 视为已清理（目录壳没有价值）
    meaningful = [n for n in listing if n != ".auto7z-owner"]

    if expect_keep:
        return (exists and bool(meaningful),
                "保留=%s 内容=%s" % (exists, meaningful[:6]))
    return (not exists or not meaningful,
            "清理=%s 剩余=%s" % (not exists, meaningful[:6]))


# ---------------------------------------------------------------- 场景实现

def prepare_scenario(name, volume_mb, size_mb, extra_config=None):
    """为单个场景准备独立的工作目录与配置，返回 (work, big_path)。"""
    work = TEMP.path / name
    work.mkdir(parents=True, exist_ok=True)
    cleanup_state_files()

    cfg = {"Volume": str(volume_mb), "CompressionLevel": "Store",
           "GenerateSHA256": "True"}
    if extra_config:
        cfg.update(extra_config)
    write_config(**cfg)

    big = work / "big.bin"
    make_file(big, size_mb)
    return work, big


def capture_window(app, mode, target, wait_mode, timeout=900):
    """启动任务并等到指定窗口，返回 (proc, outdir) 或 (None, None)。

    wait_mode:
      "compressing" —— 7z 正在写（存在 .tmp 或 7z 进程 > 0）
      "checksum"    —— 压缩那一步已完成（7z 进程数 0）但 Auto7z 仍活着
    """
    proc = start_task(app, mode, target)

    if not wait_for(lambda: STATE_FILE.exists() and LOCK_FILE.exists(), timeout=120):
        proc.kill()
        proc.wait()
        return None, None

    state = read_state_retry()
    if not state:
        proc.kill()
        proc.wait()
        return None, None
    outdir = Path(state.get("JobOutputDir", ""))

    def window_reached():
        if proc.poll() is not None:
            return False
        if wait_mode == "compressing":
            names = dir_listing(outdir)
            if any(".tmp" in n for n in names):
                return True
            return count_7z() > 0
        # checksum
        if count_7z() > 0:
            return False
        names = dir_listing(outdir)
        return any(n.endswith(".7z") or n.endswith(".7z.001") for n in names)

    hit = wait_for(window_reached, timeout=timeout, interval=0.05)
    if not hit or proc.poll() is not None:
        if proc.poll() is None:
            taskkill(proc.pid)
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
        return None, None

    return proc, outdir


def scenario_compress_kill(res, app, name, volume_mb, size_mb, wait_mode,
                           expect_keep, tree_kill=False, label=None):
    """通用场景：启动压缩 → 命中窗口 → taskkill → 重启 → 双向断言。"""
    label = label or name
    print("")
    print("=== %s ===" % label)
    work, big = prepare_scenario(name, volume_mb, size_mb)

    proc, outdir = capture_window(app, "-z", big, wait_mode)
    if proc is None:
        res.skip(label, "未能命中 %s 窗口（任务太快完成）" % wait_mode)
        kill_all_7z()
        return

    state = read_state_retry()
    pre_state = state.get("JobState") if state else None
    before = dir_listing(outdir)
    print("    杀前: state=%s 文件=%s" % (pre_state, before[:6]))

    taskkill(proc.pid, tree=tree_kill)
    try:
        proc.wait(timeout=20)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait()

    # 先留一会儿孤儿 7z（模拟句柄未释放），再清掉
    time.sleep(0.3)
    kill_all_7z()

    after_kill = dir_listing(outdir) if outdir.exists() else []
    print("    杀后: 目录存在=%s 文件=%s" % (outdir.exists(), after_kill[:6]))

    # 重启触发恢复
    rc = run_app(app, ["-h"])
    print("    重启 rc=%s" % rc)

    ok, detail = classify_verdict(outdir, expect_keep)
    res.add(label, ok, detail)

    # 清理动作必须留痕（崩溃清理删的是用户磁盘内容，必须可追溯）
    if not expect_keep:
        log_text = read_issue_log()
        mentioned = str(outdir).lower() in log_text.lower()
        res.add(label + " / 清理有日志", mentioned,
                "日志提到该目录" if mentioned else "日志里没有这次删除的记录")

    kill_all_7z()


def scenario_shellmenu_kill(res, app):
    """外壳菜单入口（GUI 入口带路径 = shell-menu 语义）压缩中强杀。"""
    print("")
    print("=== E: 外壳菜单入口压缩中强杀 ===")
    work, big = prepare_scenario("e", 100, 1200)

    proc, outdir = capture_window(app, "-z", big, "compressing")
    if proc is None:
        res.skip("E: 外壳菜单压缩中强杀", "未能命中压缩窗口")
        kill_all_7z()
        return

    print("    杀前: %s" % dir_listing(outdir)[:6])
    taskkill(proc.pid)
    try:
        proc.wait(timeout=20)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait()
    time.sleep(0.3)
    kill_all_7z()

    run_app(app, ["-h"])
    ok, detail = classify_verdict(outdir, expect_keep=False)
    res.add("E: 外壳菜单压缩中强杀", ok, detail)
    kill_all_7z()


def scenario_extract_kill(res, app):
    """解压中强杀 → 残留目标目录必须清理。"""
    print("")
    print("=== F: 解压中强杀 ===")
    work, big = prepare_scenario("f", 100, 1500)

    # 先造一个包（用产品自己压，保证格式一致）
    rc = run_app(app, ["-z", str(big)], timeout=1800)
    archives = []
    for d in work.iterdir():
        if d.is_dir():
            archives.extend([p for p in d.iterdir()
                             if p.name.endswith(".7z") or p.name.endswith(".7z.001")])
    if not archives:
        res.skip("F: 解压中强杀", "未能造出压缩包 (rc=%s)" % rc)
        return

    archive = archives[0]
    cleanup_state_files()

    proc, outdir = capture_window(app, "-uz", archive, "compressing")
    if proc is None:
        res.skip("F: 解压中强杀", "未能命中解压窗口")
        kill_all_7z()
        return

    print("    杀前: %s" % dir_listing(outdir)[:6])
    taskkill(proc.pid)
    try:
        proc.wait(timeout=20)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait()
    time.sleep(0.3)
    kill_all_7z()

    run_app(app, ["-h"])
    ok, detail = classify_verdict(outdir, expect_keep=False)
    res.add("F: 解压中强杀", ok, detail)
    kill_all_7z()


def scenario_lock_without_state(res, app):
    """崩溃点 A：锁在、状态未写 → 保守清理，绝不删用户文件。"""
    print("")
    print("=== H: 锁在、状态未写（保守清理） ===")
    work = TEMP.path / "h"
    work.mkdir(parents=True, exist_ok=True)
    cleanup_state_files()

    LOCK_FILE.parent.mkdir(parents=True, exist_ok=True)
    LOCK_FILE.write_text("onlylockid\n99999\n2026-11-15T00:00:00Z\n", encoding="utf-8")
    STATE_FILE.write_text(
        '{\n  "JobId": "",\n  "JobState": "",\n  "JobOutputDir": "",\n  "JobStartedAt": ""\n}\n',
        encoding="utf-8")

    user_dir = work / "userdata"
    user_dir.mkdir(parents=True, exist_ok=True)
    (user_dir / "keep.txt").write_text("keep", encoding="utf-8")

    run_app(app, ["-h"])

    kept = (user_dir / "keep.txt").exists()
    lock_gone = not LOCK_FILE.exists()
    res.add("H: 保守清理不删用户文件", kept, "用户文件%s" % ("保留" if kept else "被误删"))
    res.add("H: 锁被删除", lock_gone, "锁%s" % ("已删" if lock_gone else "仍在"))
    cleanup_state_files()


# ---------------------------------------------------------------- 伪造崩溃现场

def fabricate_residue(job_id, pid, lock_start_time, name_suffix="partial"):
    """手工造一个崩溃现场：产物目录 + 所有权标记 + active 状态 + job.lock。

    返回产物目录路径。

    为什么用伪造而不是真强杀：这几个场景要控制的变量（PID 指向哪个进程、
    锁里的启动时间是什么、组件在不在）**无法通过真实任务制造出来** ——
    真强杀得到的 PID 一定是死的、启动时间一定是对的。
    伪造让「PID 被重用」「首次运行无组件」这类边界变得可确定性复现。
    """
    d = TEMP.path / ("residue_" + job_id[:8]) / ("probe_压缩文件_aB3dE6gH9jK2mN5p")
    d.mkdir(parents=True, exist_ok=True)
    (d / ".auto7z-owner").write_text(job_id + "\n2026-12-10T00:00:00Z\n", encoding="utf-8")
    # 一份**内容无效**的分卷：7-Zip 会明确报「打不开」，属于「确认残片」
    (d / (name_suffix + ".7z.001")).write_bytes(b"z" * 8192)

    STATE_FILE.parent.mkdir(parents=True, exist_ok=True)
    STATE_FILE.write_text(json.dumps({
        "JobId": job_id, "JobState": "active",
        "JobOutputDir": str(d), "JobStartedAt": lock_start_time,
    }, ensure_ascii=False), encoding="utf-8")

    LOCK_FILE.write_text("\n".join([job_id, str(pid), lock_start_time,
                                    lock_start_time]) + "\n", encoding="utf-8")
    return d


def ensure_components_ready():
    """确保数据目录里有 7-Zip 组件。

    完整性判定要调 `7z.exe t`；`-h` 不会触发组件提取。
    不准备好就断言「残留应当被清理」会得到一个**假失败** ——
    实际上那正是产品的一个真实缺陷（见场景 K），
    但常规场景必须先把环境准备到「正常可用」。
    """
    exe = LOCAL / "7-Zip" / "7z.exe"
    if exe.exists():
        return True
    bootstrap = TEMP.path / "_bootstrap.bin"
    bootstrap.write_bytes(b"x" * 1024)
    run_app(APP_UNDER_TEST, ["-z", str(bootstrap)], timeout=300)
    return exe.exists()


APP_UNDER_TEST = None


def scenario_pid_reuse(res, app):
    """锁里的 PID 被系统分配给了**另一个无关进程**（PID 重用）。

    这是「残留永远清不掉」最经典的一类原因，且与崩溃时序无关：
    强杀后重启，旧 PID 恰好被别人占用 → 恢复侧认为「任务还在跑」→ 跳过清理。
    产品靠「PID + 进程启动时间」双重比对来识破，这里逐条验证。

    **不调用 ensure_components_ready**：这个场景测的是 PID 判据，
    与组件是否就绪无关；提前准备组件会把「首次运行无组件」这条
    独立缺陷掩盖掉，让场景 K 的反向验证失去意义。
    """
    print("")
    print("=== I: 锁里 PID 被重用（启动时间不符） ===")
    cleanup_state_files()

    # 用测试进程自己的 PID：它确实活着，但启动时间与锁里写的明显不同
    real_start = ps("(Get-Process -Id %d).StartTime.ToUniversalTime().ToString('o')" % os.getpid())
    d = fabricate_residue("pidreusejob123456", os.getpid(),
                          "2026-12-10T00:00:00Z")
    print("    残留: %s" % d.name)
    print("    锁 PID=%d（活着），锁里启动时间故意写成 2026-12-10T00:00:00Z"
          "，真实启动时间=%s" % (os.getpid(), real_start))

    run_app(app, ["-h"])

    gone = not d.exists()
    res.add("I: PID 重用被识破（残留清理）", gone,
            "目录%s" % ("已删" if gone else "仍在（被误判成任务还在跑）"))
    cleanup_state_files()


def scenario_really_running(res, app):
    """锁里的 PID 活着**且启动时间匹配** = 任务真的还在跑 → 必须保留。"""
    print("")
    print("=== J: 任务真的还在跑（PID + 启动时间都匹配） ===")
    cleanup_state_files()

    real_start = ps("(Get-Process -Id %d).StartTime.ToUniversalTime().ToString('o')" % os.getpid())
    if not real_start:
        res.skip("J: 进行中任务不被误删", "读不到测试进程的启动时间")
        return

    d = fabricate_residue("reallivejob1234567", os.getpid(), real_start)
    print("    残留: %s，锁 PID=%d 且启动时间匹配" % (d.name, os.getpid()))

    run_app(app, ["-h"])

    kept = d.exists()
    lock_kept = LOCK_FILE.exists()
    res.add("J: 进行中任务的目录保留", kept, "目录%s" % ("保留" if kept else "**被误删**"))
    res.add("J: 进行中任务的锁保留", lock_kept, "锁%s" % ("保留" if lock_kept else "**被删**"))
    cleanup_state_files()


def scenario_first_run_no_components(res, app):
    """**首次运行**（数据目录里还没有 7-Zip 组件）时崩溃 → 残留仍必须能清理。

    这是探针抓到的真实缺陷：完整性判定要调 `7z.exe`，而首次运行时
    组件还没被任何任务提取过。早先这里直接答「查不清」，
    于是残留永远清不掉、状态卡在 cleaning —— 用户看到的就是
    「崩溃后残留没被删掉」。现在判定前会先把组件释放出来。
    """
    print("")
    print("=== K: 首次运行（无组件）崩溃恢复 ===")
    cleanup_state_files()

    comp = LOCAL / "7-Zip"
    if comp.exists():
        shutil.rmtree(comp, ignore_errors=True)

    d = fabricate_residue("firstrunjob1234567", 999999, "2026-12-10T00:00:00Z")
    print("    残留: %s，组件存在=%s" % (d.name, (comp / "7z.exe").exists()))

    run_app(app, ["-h"])

    gone = not d.exists()
    comp_ready = (comp / "7z.exe").exists()
    res.add("K: 无组件时残留仍被清理", gone,
            "目录%s，组件%s" % ("已删" if gone else "仍在",
                                "已自动释放" if comp_ready else "仍缺失"))
    cleanup_state_files()


def scenario_tmp_orphan_no_marker(res, app):
    """**只剩 `.tmp` 孤儿、且没有所有权标记** → 仍必须清掉那个 `.tmp`。

    这是 2.5.5 修的现场缺陷（用户报告）。现场形态：
        目录里只剩 `免安装.7z.002.tmp`，
        分卷 / `.7z` / `.auto7z-owner` 都已不在，
        而 `job.lock` + `state=active` 还在，**且没有任何日志**。

    成因是归属校验把「有没有标记」当成「要不要动这个目录」的唯一判据，
    而**标记文件自己也在被清理之列** —— 同一轮清理删掉了标记，
    下一轮就因为没有标记而拒绝清理剩下的东西，`.tmp` 因此永久留下。

    修复后：没有标记时降级为「只删本程序残片、保留目录本身」。
    """
    print("")
    print("=== L: 只剩 .tmp 孤儿、无所有权标记 ===")
    cleanup_state_files()

    d = TEMP.path / "tmponly" / "免安装_压缩文件_JzNV0fJmsQaXkiNh"
    d.mkdir(parents=True, exist_ok=True)
    # 精确复刻现场：只有 .tmp，没有标记、没有正式分卷
    (d / "免安装.7z.002.tmp").write_bytes(b"x" * 129873)

    job = "tmponlyjob1234567"
    STATE_FILE.parent.mkdir(parents=True, exist_ok=True)
    STATE_FILE.write_text(json.dumps({
        "JobId": job, "JobState": "active",
        "JobOutputDir": str(d),
        "JobStartedAt": "2026-12-10T07:01:29.9990511Z",
    }, ensure_ascii=False), encoding="utf-8")
    LOCK_FILE.write_text("\n".join([job, "999999",
                                    "2026-12-10T07:01:29.9990511Z",
                                    "2026-12-10T07:01:14.6896402Z"]) + "\n",
                         encoding="utf-8")

    print("    恢复前: %s" % sorted(p.name for p in d.iterdir()))

    run_app(app, ["-h"])

    # **空壳目录也必须消失。** 用户报告的正是「文件夹怎么没删」——
    # 只清内容、留一个空目录，在用户看来就是没清理干净。
    # 目录名已通过产物格式白名单，里面又没有用户文件，壳就该一起收走。
    gone = not d.exists()
    tmp_left = [p.name for p in d.iterdir() if p.name.endswith(".tmp")] if d.exists() else []
    res.add("L: .tmp 孤儿已被清除", not tmp_left,
            "剩余 %s" % tmp_left if tmp_left else "已清除")
    res.add("L: 空目录壳也被删除", gone,
            "目录%s" % ("已删" if gone else "**仍存在**"))

    # 全程必须有日志 —— 现场最难查的一点就是「一条日志都没有」
    log_text = read_issue_log()
    res.add("L: 清理过程有日志", bool(log_text.strip()),
            "日志 %d 字符" % len(log_text))
    mentioned = str(d).lower() in log_text.lower()
    res.add("L: 日志含目录路径", mentioned,
            "提到" if mentioned else "**未提到**")

    cleanup_state_files()


def scenario_tmp_orphan_keeps_user_files(res, app):
    """无标记时降级清理**只能删本程序残片**，绝不能碰用户的文件。

    这是「降级」这一步的安全边界：既然不再要求所有权标记，
    就必须靠「文件名是不是本程序产物」来划界。用户的 `说明.txt` 必须留下。
    """
    print("")
    print("=== M: 无标记降级清理不误删用户文件 ===")
    cleanup_state_files()

    d = TEMP.path / "tmpuser" / "免安装_压缩文件_JzNV0fJmsQaXkiNh"
    d.mkdir(parents=True, exist_ok=True)
    (d / "免安装.7z.002.tmp").write_bytes(b"x" * 4096)
    (d / "说明.txt").write_text("这是用户的文件，不该被删", encoding="utf-8")
    (d / "游戏存档.sav").write_bytes(b"save" * 100)

    job = "tmpuserjob1234567"
    STATE_FILE.parent.mkdir(parents=True, exist_ok=True)
    STATE_FILE.write_text(json.dumps({
        "JobId": job, "JobState": "active",
        "JobOutputDir": str(d),
        "JobStartedAt": "2026-12-10T07:01:29.9990511Z",
    }, ensure_ascii=False), encoding="utf-8")
    LOCK_FILE.write_text("\n".join([job, "999999",
                                    "2026-12-10T07:01:29.9990511Z",
                                    "2026-12-10T07:01:14.6896402Z"]) + "\n",
                         encoding="utf-8")

    print("    恢复前: %s" % sorted(p.name for p in d.iterdir()))

    run_app(app, ["-h"])

    left = sorted(p.name for p in d.iterdir()) if d.exists() else []
    print("    恢复后: %s" % left)

    res.add("M: .tmp 孤儿已清除", not any(n.endswith(".tmp") for n in left),
            "剩余 %s" % left)
    res.add("M: 用户文件 说明.txt 保留", "说明.txt" in left,
            "%s" % ("保留" if "说明.txt" in left else "**被误删**"))
    res.add("M: 用户文件 游戏存档.sav 保留", "游戏存档.sav" in left,
            "%s" % ("保留" if "游戏存档.sav" in left else "**被误删**"))
    # 目录里还有用户文件时必须保留目录 —— 这是「删空壳」的安全边界
    res.add("M: 有用户文件时目录保留", d.exists(),
            "目录%s" % ("保留" if d.exists() else "**被误删**"))

    cleanup_state_files()



def scenario_orphan_handles(res, app):
    """G: 强杀后**不立即**清孤儿 7z，让恢复流程自己处理句柄占用。"""
    print("")
    print("=== G: 强杀后孤儿 7z 仍持有句柄 ===")
    work, big = prepare_scenario("g", 100, 1500)

    proc, outdir = capture_window(app, "-z", big, "compressing")
    if proc is None:
        res.skip("G: 孤儿 7z 占用下清理", "未能命中压缩窗口")
        kill_all_7z()
        return

    print("    杀前: %s 7z=%d" % (dir_listing(outdir)[:6], count_7z()))
    taskkill(proc.pid)
    try:
        proc.wait(timeout=20)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait()

    # **不杀 7z**：让它在恢复流程运行时仍持有分卷句柄。
    # 恢复侧有 KillOrphanSevenZip + 退避重试，应当能收敛。
    orphans = count_7z()
    print("    保留孤儿 7z = %d，立即重启" % orphans)

    t0 = time.time()
    run_app(app, ["-h"], timeout=300)
    elapsed = time.time() - t0
    print("    恢复耗时 %.1fs" % elapsed)

    ok, detail = classify_verdict(outdir, expect_keep=False)
    res.add("G: 孤儿 7z 占用下清理", ok, detail + " 用时%.1fs" % elapsed)

    # 恢复流程必须把孤儿 7z 杀掉（否则它会继续写半截产物）
    remaining = count_7z()
    res.add("G: 孤儿 7z 已被回收", remaining == 0, "剩余 7z 进程 %d" % remaining)
    kill_all_7z()


# ---------------------------------------------------------------- 主流程

def main():
    ap = argparse.ArgumentParser(description="强制终止（taskkill）崩溃恢复测试")
    ap.add_argument("--app", help="Auto7z.exe 路径，默认 bin/Debug")
    ap.add_argument("--gui", help="Auto7zGUI.exe 路径（外壳菜单场景用），默认同目录")
    ap.add_argument("--config", default="Debug", help="Debug / Release")
    ap.add_argument("--quick", action="store_true", help="只跑核心 4 个场景")
    ap.add_argument("--keep", action="store_true", help="保留临时目录")
    args = ap.parse_args()

    app = Path(args.app) if args.app else PROJECT / "bin" / args.config / "Auto7z.exe"
    if not app.exists():
        print("找不到被测程序: %s" % app)
        return 2

    gui = Path(args.gui) if args.gui else app.with_name("Auto7zGUI.exe")
    if not gui.exists():
        # 外壳菜单场景退化为用命令行入口，其余场景照跑
        gui = app

    # 伪造崩溃现场的辅助函数要用到被测程序（准备组件时跑一次真实任务）
    global APP_UNDER_TEST
    APP_UNDER_TEST = app

    mutex = claim_checkout()
    if mutex is None:
        print("已有别的测试套件在跑，跳过（并行会抢配置、互相交接任务）")
        return 0

    guard = ConfigGuard(app)
    if not guard.prepare():
        release_checkout(mutex)
        return 2

    try:
        token = guard.join_chain()
        try:
            print("=" * 72)
            print("强制终止（taskkill）崩溃恢复测试")
            print("被测程序: %s" % app)
            print("外壳入口: %s" % gui)
            print("数据目录: %s" % DATA_ROOT)
            print("临时目录: %s" % TEMP.path)
            print("=" * 72)

            kill_all_7z()
            res = Result()

            # 核心：残片必须清理
            scenario_compress_kill(res, app, "a", 100, 1200, "compressing", False,
                                   label="A: 分卷压缩中强杀")
            scenario_compress_kill(res, app, "b", 0, 2500, "compressing", False,
                                   label="B: 不分卷压缩中强杀")

            # 核心：完整归档必须保留（2.5.5 修的数据丢失）
            scenario_compress_kill(res, app, "c", 0, 2500, "checksum", True,
                                   label="C: 算校验值时强杀（单卷，归档须保留）")
            scenario_compress_kill(res, app, "d", 300, 3000, "checksum", True,
                                   label="D: 算校验值时强杀（分卷，归档须保留）")

            if not args.quick:
                scenario_shellmenu_kill(res, gui)
                scenario_extract_kill(res, app)
                scenario_orphan_handles(res, app)
                scenario_lock_without_state(res, app)
                scenario_pid_reuse(res, app)
                scenario_really_running(res, app)
                scenario_first_run_no_components(res, app)
                scenario_tmp_orphan_no_marker(res, app)
                scenario_tmp_orphan_keeps_user_files(res, app)

            res.summary()
            return 1 if res.failed else 0
        finally:
            guard.leave_chain(token)
    finally:
        kill_all_7z()
        release_checkout(mutex)
        if not args.keep:
            safe_rmtree(TEMP.path)


if __name__ == "__main__":
    sys.exit(main())
