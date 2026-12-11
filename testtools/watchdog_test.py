#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""看门狗（Auto7zWatchdog.exe）专项测试。

## 这个套件补的是什么

看门狗在 2.5.5 引入，但**引入时没有任何行为测试**。当时只有
`behaviorcheck.py` 里 10 条**源码字面量**断言（BC23–BC28、BC30），
那些断言证明的是「源码里写着这句话」，证明不了「运行时真的这么干」。

一个对照实验把这件事说清楚了：把 `AUTO7Z_NO_WATCHDOG=1` 设上再跑
`taskkill_crash_test.py`，**结果一模一样全绿**。也就是说关掉看门狗，
当时的测试一条都不会红 —— 它对这整块功能没有任何感知。

本套件覆盖的就是那个空洞。核心是场景 D：

    强杀主进程 → **测试什么都不做** → 等看门狗自己把残留清掉

这条是看门狗**唯一的存在理由**（用户崩溃之后再也没打开过程序），
而它在本套件之前完全没有被验证过。

## 为什么必须设 AUTO7Z_NO_WATCHDOG（对绝大多数场景）

因为不设的话，测试的断言对象会被污染：

    taskkill 主进程
        ├─ 看门狗拉起 Auto7z.exe -recover   ← 几毫秒内
        └─ 测试自己拉起 Auto7z.exe -h       ← 几十毫秒后

两者都要跑 CleanupStaleTask，靠 Local\Auto7z_TaskState 互斥体串行化。
「谁清的」从此不可归因 —— 测出来的可能全部是那个额外进程干的。
所以凡是**不专门测看门狗**的场景都显式抑制它，让断言只对着被测的那条路径。
场景 D 反过来，那里必须让看门狗活着，那才是被测对象。

## taskkill /T 会把看门狗一起杀掉（已实测确认）

看门狗是主程序用 Process.Start 拉起来的**子进程**，所以
`taskkill /F /T /PID <主程序>` 会把整棵树收掉，包括看门狗。
后果是「仓库里没有任何进程会去清理」——残留留在盘上，
直到用户下次打开程序时由启动恢复处理。

这不是缺陷，是**设计上的最后一道兜底**：进程树被整体删除时，
清理能力退化到与没有看门狗时完全一致，不会更差。
本套件的场景 E 把这个行为钉住，免得将来有人「顺手修一下 /T」
——那需要的是一套完全不同的机制（常驻服务或计划任务），不是改几行代码。

## 退出码

0 = 全部通过（含合理跳过）；1 = 有失败；2 = 前置条件不满足。
"""
import argparse
import json
import os
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.dont_write_bytecode = True

from projectpaths import project_root  # noqa: E402
from product_naming import is_product_dir_name  # noqa: E402
from safe_ops import SafeTemp, safe_rmtree  # noqa: E402

# 数据目录改道必须早于 config_guard 导入（理由见 test_env 的模块文档）。
from test_env import isolate_data_root
DATA_ROOT = isolate_data_root("watchdog")

from config_guard import ConfigGuard, claim_checkout, release_checkout  # noqa: E402

WORKSPACE = project_root()
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"

LOCAL = DATA_ROOT / "Auto7z"
STATE_FILE = LOCAL / "TaskState.json"
LOCK_FILE = LOCAL / "job.lock"
CONFIG_FILE = LOCAL / "Auto7z.json"

TEMP = SafeTemp("watchdog")

import test_env as _test_env  # noqa: E402

#: 抑制变量名，与产品的 WatchdogLauncher.SuppressVariable 逐字一致。
#: 这里各写一份而不是从源码解析：套件要能独立说明「自己在抑制什么」。
NO_WATCHDOG = "AUTO7Z_NO_WATCHDOG"


class Result(object):
    """极简断言收集器，与 projectpaths / crashrecover 一致的口径。"""

    def __init__(self):
        self.items = []
        self.failed = 0
        self.skipped = 0

    def add(self, name, ok, detail=""):
        self.items.append((name, bool(ok), detail))
        if not ok:
            self.failed += 1
        print("  [%s] %-46s %s" % ("通过" if ok else "失败", name, detail))

    def skip(self, name, detail=""):
        self.skipped += 1
        print("  [跳过] %-46s %s" % (name, detail))

    def must(self, name, detail=""):
        """**被测对象缺失**时的失败，不是跳过。

        区分两种「没测成」是本套件的一条硬规矩：

          · skip   —— 环境没构造出来（任务太快、等不到 .tmp 窗口）。
                       跳过是对的：现场不存在，断言本来就不该跑。
          · must   —— **看门狗本应存在却不存在**（没启动、没被清理）。
                       这不能跳过。跳过不算失败，于是「看门狗彻底不工作」
                       会表现为「本套件 0 失败」，等于没有断言。

        本轮就是这么发现的：把 Auto7zWatchdog.exe 藏起来再跑一遍，
        D 场景原本报的是「跳过 · 看门狗未启动」，退出码靠别的项撑着 ——
        如果那是唯一的失败项，整个套件会绿。
        """
        self.failed += 1
        print("  [失败] %-46s %s" % (name, detail))

    def summary(self):
        total = len(self.items)
        print("\n" + "=" * 70)
        print("看门狗专项测试汇总: %d 项, 失败 %d 项, 跳过 %d 项"
              % (total, self.failed, self.skipped))
        print("=" * 70)
        for name, ok, detail in self.items:
            print("  [%s] %-46s %s" % ("通过" if ok else "失败", name, detail))


# ---------------------------------------------------------------------------
# 环境与进程工具
# ---------------------------------------------------------------------------

def product_env(suppress_watchdog=True):
    """启动被测程序用的环境。

    suppress_watchdog=True 时设上抑制变量，让被测路径只跑产品自己的恢复 ——
    这样「谁清的」才可归因（理由见模块文档）。
    """
    env = _test_env.child_env("watchdog")
    if suppress_watchdog:
        env[NO_WATCHDOG] = "1"
    else:
        # 显式删掉：父进程若恰好带着它，会悄悄污染「让看门狗活着」这个前提。
        env.pop(NO_WATCHDOG, None)
    return env


def set_cfg(**kw):
    """直接写配置文件。产品启动时读它，不必等界面。"""
    cfg = {
        "Language": "zh-CN", "Volume": 0, "Format": "7z", "Password": "",
        "Zstd": False, "GenerateSHA256": False, "ChecksumAlgorithm": "sha256",
        "AutoSave": True, "IsTopMost": False, "RuntimeMode": "Balanced",
        "OutputPath": "", "IsSolidMode": False, "IsEncFileName": False,
        "CompressionLevel": "Store", "UnzipPassword": "", "ErrorLevel": "Info",
    }
    cfg.update(kw)
    CONFIG_FILE.parent.mkdir(parents=True, exist_ok=True)
    CONFIG_FILE.write_text(json.dumps(cfg, ensure_ascii=False, indent=2),
                           encoding="utf-8")


def clean_state():
    """清掉上一场景留下的锁与状态，避免互相干扰。"""
    for p in (LOCK_FILE, STATE_FILE, Path(str(STATE_FILE) + ".bak")):
        try:
            if p.exists():
                p.unlink()
        except OSError:
            pass


def make_input(size_mb, name="big.bin"):
    """造一个不可压缩的输入（随机内容），保证任务跑得够久、能被强杀在写到一半时。"""
    work = TEMP.path / ("input_" + name.replace(".", "_"))
    if work.exists():
        safe_rmtree(work)
    work.mkdir(parents=True, exist_ok=True)
    target = work / name
    with open(target, "wb") as fh:
        # 4 MB 一块，够快又不至于把内存吃满。
        chunk = os.urandom(4 * 1024 * 1024)
        for _ in range(max(1, int(size_mb // 4))):
            fh.write(chunk)
    return work, target


def watchdog_procs():
    """当前在跑的看门狗进程 PID 列表。"""
    r = subprocess.run(
        ["powershell", "-NoProfile", "-Command",
         "@(Get-Process -Name Auto7zWatchdog -ErrorAction SilentlyContinue | "
         "Select-Object -ExpandProperty Id) -join ','"],
        capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=60)
    text = (r.stdout or "").strip()
    if not text:
        return []
    out = []
    for part in text.split(","):
        try:
            out.append(int(part.strip()))
        except ValueError:
            continue
    return out


def wait_until(predicate, timeout=60.0, interval=0.1):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if predicate():
            return True
        time.sleep(interval)
    return predicate()


def kill_all_products():
    """收尾：把本项目三个 exe 与 7z 一起收掉。

    必须连看门狗一起收：它的存活时间等于被测进程整个生命周期，
    留着它会继续等一个已经不存在的 PID（WaitForExit 阻塞在句柄上，不会自己超时），
    并且继续持有 Auto7zWatchdog.exe 的映像 —— 于是 bin\\ 删不掉。
    """
    for name in ("Auto7z.exe", "Auto7zGUI.exe", "Auto7zWatchdog.exe", "7z.exe"):
        try:
            subprocess.run(["taskkill", "/F", "/IM", name, "/T"],
                           capture_output=True, timeout=30)
        except (OSError, subprocess.SubprocessError):
            pass
    time.sleep(0.5)


def run_app(app, args, env, timeout=300, cwd=None):
    try:
        r = subprocess.run([str(app)] + list(args), capture_output=True,
                           timeout=timeout, env=env, cwd=cwd)
        return r.returncode
    except subprocess.TimeoutExpired:
        return -1


def start_task(app, mode, target, env, cwd=None):
    return subprocess.Popen([str(app), mode, str(target)],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            env=env, cwd=cwd)


def product_dirs(parent):
    """parent 下所有符合产物目录命名契约的目录。"""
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


def dir_files(d):
    if not d.exists():
        return []
    out = []
    for root, _dirs, files in os.walk(str(d)):
        for f in files:
            out.append(os.path.join(root, f))
    return out


def read_issue_log():
    """读问题日志全文。看门狗只往这一份里写（见产品 README）。"""
    logs = LOCAL / "Logs"
    if not logs.is_dir():
        return ""
    text = []
    for p in sorted(logs.glob("*Issue*.log")):
        try:
            text.append(p.read_text(encoding="utf-8", errors="replace"))
        except OSError:
            continue
    return "\n".join(text)


def read_normal_log():
    logs = LOCAL / "Logs"
    if not logs.is_dir():
        return ""
    text = []
    for p in sorted(logs.glob("Auto7z_*.log")):
        if "Issue" in p.name:
            continue
        try:
            text.append(p.read_text(encoding="utf-8", errors="replace"))
        except OSError:
            continue
    return "\n".join(text)


# ---------------------------------------------------------------------------
# 场景 A：不会起看门狗的三条路径
# ---------------------------------------------------------------------------
def scenario_a(res, app):
    """A：-h / -recover / 无任务 都不该把看门狗拉起来。

    这三条是「无限递归被断开」的第一道防线的**运行时**验证 ——
    behaviorcheck 的 BC23 只证明源码里那句调用写在 MarkTaskStarted 之后，
    这里证明它真的只在建锁之后才发生。
    """
    print("\n=== A: 不建锁的路径不该启动看门狗 ===")
    clean_state()
    kill_all_products()
    env = product_env(suppress_watchdog=False)

    # A1: -h 打印用法就退出，从不建锁
    run_app(app, ["-h"], env, timeout=120)
    time.sleep(1.5)
    procs = watchdog_procs()
    res.add("A1 -h 不启动看门狗", len(procs) == 0,
            "看门狗=%s" % (procs or "无"))

    # A2: -recover 是看门狗拉起的那个实例，它自己绝不能再起一个
    clean_state()
    run_app(app, ["-recover"], env, timeout=180)
    time.sleep(1.5)
    procs = watchdog_procs()
    res.add("A2 -recover 不启动看门狗（破环）", len(procs) == 0,
            "看门狗=%s" % (procs or "无"))

    # A3: 目录里没有 Auto7zWatchdog.exe 时，功能照常、只是少了兜底
    #     这一条用「改名再改回」来测，避免依赖构建产物的布局。
    watchdog_exe = Path(app).parent / "Auto7zWatchdog.exe"
    if not watchdog_exe.exists():
        res.skip("A3 看门狗缺失时产品仍能正常压缩", "同目录没有 Auto7zWatchdog.exe")
        return

    hidden = watchdog_exe.with_suffix(".exe.hidden")
    try:
        watchdog_exe.rename(hidden)
        work, target = make_input(8, "nowd.bin")
        rc = run_app(app, ["-z", str(target)], env, timeout=300)
        res.add("A3 看门狗缺失时产品仍能正常压缩", rc == 0, "rc=%s" % rc)
        produced = product_dirs(work)
        res.add("A3 看门狗缺失时仍产出归档",
                len(produced) == 1 and any(
                    f.lower().endswith(".7z") for f in dir_files(produced[0])),
                "产物目录=%d" % len(produced))
    finally:
        if hidden.exists():
            try:
                hidden.rename(watchdog_exe)
            except OSError:
                pass
    clean_state()


# ---------------------------------------------------------------------------
# 场景 B：任务真的开始后，看门狗必须出现
# ---------------------------------------------------------------------------
def scenario_b(res, app):
    """B：任务建锁之后看门狗必须被拉起来，且参数指向正确的主进程。

    这是「看门狗到底有没有在工作」的最基本断言 —— 本套件之前完全没有。
    """
    print("\n=== B: 任务开始时看门狗必须被启动 ===")
    clean_state()
    kill_all_products()
    set_cfg(ErrorLevel="Info")
    env = product_env(suppress_watchdog=False)

    work, target = make_input(600, "b.bin")
    proc = start_task(app, "-z", target, env, cwd=str(work))
    try:
        appeared = wait_until(
            lambda: LOCK_FILE.exists() and len(watchdog_procs()) > 0, timeout=120)
        res.add("B1 建锁后看门狗被启动", appeared,
                "锁=%s 看门狗=%s" % (LOCK_FILE.exists(), watchdog_procs() or "无"))

        if appeared:
            # 看门狗的父进程必须是主程序 —— 否则「监视哪个 PID」无从谈起。
            r = subprocess.run(
                ["powershell", "-NoProfile", "-Command",
                 "(Get-CimInstance Win32_Process -Filter \"Name='Auto7zWatchdog.exe'\")."
                 "ParentProcessId"],
                capture_output=True, text=True, encoding="utf-8",
                errors="replace", timeout=60)
            parent = (r.stdout or "").strip().splitlines()
            parent_pid = int(parent[0]) if parent and parent[0].strip().isdigit() else 0
            res.add("B2 看门狗的父进程就是被测主进程", parent_pid == proc.pid,
                    "父=%s 主=%s" % (parent_pid, proc.pid))

            # 命令行里必须带着 --pid/--data/--launcher。缺任何一个它都不知道该等谁。
            r = subprocess.run(
                ["powershell", "-NoProfile", "-Command",
                 "(Get-CimInstance Win32_Process -Filter \"Name='Auto7zWatchdog.exe'\")."
                 "CommandLine"],
                capture_output=True, text=True, encoding="utf-8",
                errors="replace", timeout=60)
            cmdline = (r.stdout or "").strip()
            has_all = all(k in cmdline for k in ("--pid", "--data", "--launcher"))
            res.add("B3 看门狗命令行带齐 --pid/--data/--launcher", has_all,
                    "命令行=%s" % (cmdline[:90] or "(空)"))
            res.add("B4 命令行里的 --pid 就是主进程", str(proc.pid) in cmdline,
                    "主=%s" % proc.pid)

            # 同一时刻只该有一个看门狗。多个意味着「每跑一个任务就再起一个」，
            # 那些多余的在主进程退出后会各自空转一遍。
            count = len(watchdog_procs())
            res.add("B5 同时只有一个看门狗", count == 1, "%d 个" % count)
    finally:
        proc.kill()
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            pass
        kill_all_products()
    clean_state()


# ---------------------------------------------------------------------------
# 场景 C：正常完成后看门狗静默退场、不污染日志
# ---------------------------------------------------------------------------
def scenario_c(res, app):
    """C：正常收工时看门狗必须安静退出，一行日志都不写。

    这里护的是实测抓到的一条回归：看门狗最初每次任务都往**常规**日志写
    「开始监视」。而日志阈值由 ErrorLevel 配置管辖，看门狗读不到那份配置，
    于是 `ErrorLevel=Error` 时常规日志里凭空多出 [INFO] 行 ——
    产品的「ErrorLevel 到底生效没有」这条契约当场被破坏。
    """
    print("\n=== C: 正常完成后看门狗静默退场 ===")
    clean_state()
    kill_all_products()

    # **把日志目录整个清掉。**
    #
    # 前面几个场景（尤其是 A3 临时改名看门狗）会在同一个数据目录里留下日志。
    # 不清的话，「常规日志里有没有 INFO」这条断言测的其实是**前面场景**的
    # 输出，与本场景无关 —— 本轮实测就是这么红的：C5 看到 272 字符，
    # 全部来自 A 场景；C6 看到的问题日志来自 A3 的「未找到 Auto7zWatchdog.exe」。
    # 断言本身是对的，但对象错了。
    logs = LOCAL / "Logs"
    if logs.is_dir():
        safe_rmtree(logs)

    # ErrorLevel 设成最高：常规日志里本来就不该有任何 INFO。
    set_cfg(ErrorLevel="Error")
    env = product_env(suppress_watchdog=False)

    work, target = make_input(16, "c.bin")
    rc = run_app(app, ["-z", str(target)], env, timeout=600)
    res.add("C1 正常压缩成功", rc == 0, "rc=%s" % rc)

    # 看门狗必须自己退场，不能挂着等一个已经结束的进程。
    exited = wait_until(lambda: len(watchdog_procs()) == 0, timeout=60)
    res.add("C2 主进程正常收工后看门狗自行退出", exited,
            "残留=%s" % (watchdog_procs() or "无"))

    res.add("C3 正常完成后没有残留锁", not LOCK_FILE.exists(),
            "锁%s" % ("仍在" if LOCK_FILE.exists() else "已删"))
    leftover = product_dirs(work)
    res.add("C4 正常完成后产物目录保留", len(leftover) == 1, "%d 个" % len(leftover))

    # 关键：看门狗不许往常规日志里写任何一行。
    #
    # 判据只认**看门狗自己的话**（"看门狗"这个前缀），不认「有没有 [INFO]」。
    #
    # 为什么不能一刀切地说「ErrorLevel=Error 就不许有任何 INFO」：
    # 产品在**启动路径**上有一批 INFO 是跑在配置读出来**之前**的 ——
    # 比如「崩溃恢复开始」「分卷大小设为 0」这两条，它们发生的时候
    # ErrorLevel 还没从 Auto7z.json 里读出来，日志器用的是默认阈值。
    # 那是产品自己的既有行为，与看门狗无关；拿它来断言看门狗会让这条用例
    # 变成「测别的东西」（本轮实测：C5 红在 272 字符上，全是产品的启动行）。
    #
    # 真正要守住的是：**看门狗一行都不许往这个文件里写。**
    normal = read_normal_log()
    res.add("C5 看门狗没往常规日志写任何一行",
            "看门狗" not in normal,
            "常规日志%d字符，含看门狗=%s" % (len(normal), "看门狗" in normal))
    # 正常路径上也不该往问题日志写东西。
    issue = read_issue_log()
    res.add("C6 正常路径不产生看门狗问题日志",
            "看门狗" not in issue,
            "问题日志%d字符，含看门狗=%s" % (len(issue), "看门狗" in issue))


# ---------------------------------------------------------------------------
# 场景 D：强杀之后「测试什么都不做」，看门狗必须自己把残留清掉
# ---------------------------------------------------------------------------
def scenario_d(res, app):
    """D：**本套件的核心。**

    强杀主进程，然后测试**什么都不做**（不重启、不碰磁盘），
    只等看门狗把残留目录清掉。这是看门狗唯一的存在理由 ——
    「用户崩溃之后再也没打开过程序」。

    本套件之前，没有任何测试覆盖这一条：`taskkill_crash_test.py` 强杀之后
    自己调 `run_app(app, ["-h"])` 触发恢复，测的是**启动恢复**，
    与看门狗无关（实测：关掉看门狗它照样全绿）。
    """
    print("\n=== D: 强杀后不重启，看门狗自己清理残留 ===")
    clean_state()
    kill_all_products()

    logs = LOCAL / "Logs"
    if logs.is_dir():
        safe_rmtree(logs)

    # **必须分卷。**
    #
    # `.tmp` 只在分卷时出现：7-Zip 写满一卷就改名成正式名，再开下一个 `.tmp`；
    # 单卷归档从头到尾只写一个最终文件名，中途没有任何 `.tmp` 可等。
    # 早先这里用 Volume=0 等 `.tmp`，结果每次都超时（返回值又没人看），
    # 于是「等残片」实际上变成了「等 120 秒然后继续」—— 那时任务早就正常做完、
    # 锁已经删掉了，强杀的是一个不存在的进程。断言对象整个错了。
    #
    # 分卷取 100 MB：400 MB 输入在 Max 档下约 12 秒跑完，
    # 而 `.tmp` 从第 0.3 秒起就一直在（实测 232 次采样全部命中）。
    set_cfg(ErrorLevel="Info", CompressionLevel="Max", Volume=100)
    env = product_env(suppress_watchdog=False)

    work, target = make_input(400, "d.bin")
    proc = start_task(app, "-z", target, env, cwd=str(work))

    try:
        if not wait_until(lambda: LOCK_FILE.exists(), timeout=120):
            res.skip("D1 强杀后看门狗自动清理残留", "job.lock 未出现，无法构造崩溃现场")
            return

        # **看门狗没启动 = 失败，不是跳过。** 它本该在（B 场景已经证明正常的
        # 产品会拉起它），现在不在说明这一块整条路径都没工作 —— 那正是要报的错。
        if not wait_until(lambda: len(watchdog_procs()) > 0, timeout=90):
            res.must("D1 强杀后看门狗自动清理残留",
                     "看门狗从未启动（本场景无法进行，且这本身就是缺陷）")
            return

        if not wait_until(lambda: len(product_dirs(work)) > 0, timeout=120):
            res.skip("D1 强杀后看门狗自动清理残留", "产物目录未出现")
            return
        outdir = product_dirs(work)[0]

        # **必须杀在「第一卷都还没写满」的窗口里。**
        #
        # 这是个容易写错的地方，本轮实测踩了两遍：
        #
        # 产品在 2.5.5 起会在删除之前先问 7-Zip「这个归档是不是已经完整」。
        # 如果强杀时已经写完了若干整卷（例如 `x.7z.001` 已经收尾），
        # 恢复流程会把它判成 **Complete** —— 按「已完成」处理，
        # 只清状态与锁、**保留产物**。那是**正确行为**，不是缺陷。
        #
        # 但本场景要断言的是「看门狗把残片清掉了」。若现场恰好被判成 Complete，
        # 目录会被保留，D3 就会红 —— 而红的原因与看门狗毫无关系。
        # 实测就是这么红的：等了 120 秒后 `.tmp` 早就变成正式卷，
        # 恢复日志明明白白写着「已有完整可用的归档」。
        #
        # 判据：看到 `.tmp` **且还没有任何正式卷**（`x.7z.NNN`）时立刻动手。
        # 那个瞬间 7-Zip 正在写第一卷，没有任何一卷是完整的，
        # 完整性判定必然落到 Incomplete。
        def only_tmp_so_far():
            files = [Path(f).name for f in dir_files(outdir)]
            has_tmp = any(f.lower().endswith(".tmp") for f in files)
            has_final = any(
                f.lower().endswith(tuple(".%03d" % i for i in range(1, 100)))
                and not f.lower().endswith(".tmp")
                for f in files)
            return has_tmp and not has_final

        if not wait_until(only_tmp_so_far, timeout=120, interval=0.02):
            res.skip("D1 强杀后看门狗自动清理残留",
                     "没赶上「只有 .tmp、还没有正式卷」的窗口，无法构造 Incomplete 现场")
            return

        before = dir_files(outdir)
        res.add("D1 强杀前已有残片写在盘上", len(before) > 0,
                "%d 个文件：%s" % (len(before),
                                   ", ".join(Path(f).name for f in before[:3])))

        # **只杀主进程，不杀 /T。** 看门狗是它的子进程，/T 会一起收掉，
        # 那样这一场景测的就不是看门狗了（见场景 E）。
        subprocess.run(["taskkill", "/F", "/PID", str(proc.pid)],
                       capture_output=True, timeout=60)
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()

        res.add("D2 强杀后锁仍留在盘上（标准崩溃现场）", LOCK_FILE.exists(),
                "锁%s" % ("仍在" if LOCK_FILE.exists() else "意外已删"))

        # —— 从这里开始，测试什么都不做，只等 ——
        cleaned = wait_until(
            lambda: not outdir.exists() and not LOCK_FILE.exists(), timeout=180)

        res.add("D3 看门狗自动清理了残留目录（测试未重启程序）", cleaned,
                "目录%s 锁%s" % ("仍在" if outdir.exists() else "已删",
                                 "仍在" if LOCK_FILE.exists() else "已删"))
        res.add("D4 看门狗拉起恢复后自行退出",
                wait_until(lambda: len(watchdog_procs()) == 0, timeout=60),
                "残留=%s" % (watchdog_procs() or "无"))

        # 清理动作必须留痕 —— 用户在反馈里能交上来的就是这份问题日志。
        issue = read_issue_log()
        res.add("D5 看门狗的动作写进了问题日志",
                "看门狗" in issue and "终止" in issue,
                "问题日志%d字符" % len(issue))
        res.add("D6 日志里带上了被清理的目录路径",
                outdir.name in issue, "查找=%s" % outdir.name)

        # 恢复实例绝不常驻：它跑完就该退，进程表里不该留下 Auto7z.exe。
        res.add("D7 恢复实例跑完就退出（不常驻）",
                wait_until(lambda: not _any_running("Auto7z.exe"), timeout=120),
                "残留 Auto7z.exe")
    finally:
        kill_all_products()
    clean_state()


def _any_running(name):
    """按进程名查是否在跑。

    **必须去掉 .exe。** `Get-Process -Name` 匹配的是进程名（不带扩展名），
    传 `'Auto7zGUI.exe'` 永远返回 0 个 —— 那会写成一条「永远假」的断言：
    看起来在检查「GUI 起没起来」，实际上不管起没起都报失败。
    本轮就是这么踩到的（F2 一直是红的，而手工双击明明能起）。
    """
    stem = name[:-4] if name.lower().endswith(".exe") else name
    r = subprocess.run(
        ["powershell", "-NoProfile", "-Command",
         "@(Get-Process -Name '%s' -ErrorAction SilentlyContinue).Count" % stem],
        capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=60)
    try:
        return int((r.stdout or "0").strip() or 0) > 0
    except ValueError:
        return False


# ---------------------------------------------------------------------------
# 场景 E：taskkill /T 会连看门狗一起收 —— 最后一道兜底
# ---------------------------------------------------------------------------
def scenario_e(res, app):
    """E：进程树被整体删除时，清理能力退化为「下次启动才清」。

    这是**有意如此**的，不是缺陷：看门狗是主程序的子进程，
    `taskkill /F /T` 会把它一起收掉。此时仓库里没有任何进程会去清理，
    残留留在盘上，直到用户下次打开程序。

    钉住这个行为的理由：将来有人看到「/T 之后没自动清理」时，
    第一反应会是「顺手修一下」。那需要的是一套**完全不同**的机制
    （常驻服务 / 计划任务），不是改几行代码 —— 而他改完之前，
    这条断言会先把「原设计是什么」讲清楚。
    """
    print("\n=== E: taskkill /T 收掉整棵进程树时退化为下次启动清理 ===")
    clean_state()
    kill_all_products()
    # 同 D：必须分卷才等得到 .tmp，理由见 D 的注释。
    set_cfg(ErrorLevel="Info", CompressionLevel="Max", Volume=100)
    env = product_env(suppress_watchdog=False)

    work, target = make_input(400, "e.bin")
    proc = start_task(app, "-z", target, env, cwd=str(work))
    try:
        if not wait_until(lambda: LOCK_FILE.exists(), timeout=120):
            res.skip("E1 /T 强杀后退化为下次启动清理", "job.lock 未出现")
            return
        # 看门狗必须在 —— E1 断言的就是「/T 连它一起收掉」。
        # 它要是不在，那条断言就没有对象可谈，且说明这一块没工作。
        if not wait_until(lambda: len(watchdog_procs()) > 0, timeout=90):
            res.must("E1 /T 连看门狗一起收掉（子进程，预期行为）",
                     "看门狗从未启动（本场景无法进行，且这本身就是缺陷）")
            return

        if not wait_until(lambda: len(product_dirs(work)) > 0, timeout=120):
            res.skip("E1 /T 强杀后退化为下次启动清理", "产物目录未出现")
            return
        outdir = product_dirs(work)[0]

        # 同 D：必须在「只有 .tmp、还没有正式卷」时动手，否则恢复会判成
        # Complete 并保留产物（那是正确行为），E3 的断言对象就不是本次现场了。
        def only_tmp_e():
            files = [Path(f).name for f in dir_files(outdir)]
            has_tmp = any(f.lower().endswith(".tmp") for f in files)
            has_final = any(
                f.lower().endswith(tuple(".%03d" % i for i in range(1, 100)))
                and not f.lower().endswith(".tmp")
                for f in files)
            return has_tmp and not has_final

        if not wait_until(only_tmp_e, timeout=120, interval=0.02):
            res.skip("E1 /T 强杀后退化为下次启动清理",
                     "没赶上「只有 .tmp、还没有正式卷」的窗口")
            return

        subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                       capture_output=True, timeout=60)
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()

        # /T 之后看门狗必须没了 —— 这正是「没有进程能清理」的原因。
        gone = wait_until(lambda: len(watchdog_procs()) == 0, timeout=30)
        res.add("E1 /T 连看门狗一起收掉（子进程，预期行为）", gone,
                "残留=%s" % (watchdog_procs() or "无"))

        # 因此残留必须还在：没有谁去清它。
        time.sleep(5)
        res.add("E2 /T 之后残留仍在盘上（无进程可清理）",
                outdir.exists() and LOCK_FILE.exists(),
                "目录%s 锁%s" % ("仍在" if outdir.exists() else "已删",
                                 "仍在" if LOCK_FILE.exists() else "已删"))

        # 但下一次启动必须清掉 —— 这是兜底的那一层。
        # 用 -h（抑制看门狗）来触发，确保这确实是启动恢复干的。
        quiet_env = product_env(suppress_watchdog=True)
        run_app(app, ["-h"], quiet_env, timeout=300)
        cleaned = wait_until(
            lambda: not outdir.exists() and not LOCK_FILE.exists(), timeout=120)
        res.add("E3 下次启动时启动恢复清掉了残留", cleaned,
                "目录%s 锁%s" % ("仍在" if outdir.exists() else "已删",
                                 "仍在" if LOCK_FILE.exists() else "已删"))
    finally:
        kill_all_products()
    clean_state()


# ---------------------------------------------------------------------------
# 场景 F：人工启动看门狗 → 重定向到图形界面
# ---------------------------------------------------------------------------
def scenario_f(res, app):
    """F：用户自己双击看门狗时不能闪退，必须把图形界面拉起来。

    它是一个 GUI 子系统的 exe：没有控制台、没有窗口、几十毫秒就退出。
    直接闪退会让用户以为程序坏了 —— 比报错更让人迷惑，
    因为他无法判断是自己点错了还是程序根本没启动。
    """
    print("\n=== F: 人工启动看门狗必须重定向到图形界面 ===")
    kill_all_products()

    watchdog_exe = Path(app).parent / "Auto7zWatchdog.exe"
    gui_exe = Path(app).parent / "Auto7zGUI.exe"
    if not watchdog_exe.exists():
        res.skip("F1 人工启动重定向到 GUI", "同目录没有 Auto7zWatchdog.exe")
        return
    if not gui_exe.exists():
        res.skip("F1 人工启动重定向到 GUI", "同目录没有 Auto7zGUI.exe")
        return

    env = product_env(suppress_watchdog=True)
    # 不带产品参数 = 人工启动。用 Popen 而不是 run：看门狗会自己很快退出，
    # 但它拉起的是 GUI —— 那一个不会退，run 会一直等下去。
    p = subprocess.Popen([str(watchdog_exe)], env=env,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                         cwd=str(Path(app).parent))
    try:
        code = p.wait(timeout=90)
    except subprocess.TimeoutExpired:
        p.kill()
        code = None
    res.add("F1 人工启动的看门狗自己很快退出", code == 0, "退出码=%s" % code)

    appeared = wait_until(lambda: _any_running("Auto7zGUI.exe"), timeout=60)
    res.add("F2 图形界面被拉起来了", appeared,
            "Auto7zGUI.exe%s" % ("在跑" if appeared else "未出现"))

    # 反证：人工启动不该起第二个看门狗（否则每双击一次就多一个）。
    time.sleep(1.5)
    procs = watchdog_procs()
    res.add("F3 人工启动不会留下多余看门狗", len(procs) == 0,
            "残留=%s" % (procs or "无"))

    kill_all_products()


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------
def main():
    ap = argparse.ArgumentParser(description="看门狗（Auto7zWatchdog.exe）专项测试")
    ap.add_argument("--app", help="Auto7z.exe 路径，默认 bin/Debug")
    ap.add_argument("--config", default="Debug", help="Debug / Release")
    ap.add_argument("--keep", action="store_true", help="保留临时目录")
    ap.add_argument("--quick", action="store_true",
                    help="只跑 A/B/C/F（不跑耗时最长的 D/E 崩溃场景）")
    args = ap.parse_args()

    app = Path(args.app) if args.app else PROJECT / "bin" / args.config / "Auto7z.exe"
    if not app.exists():
        print("找不到被测程序: %s" % app)
        return 2

    # 单实例闸门：与其它套件共用互斥体，避免并行抢配置。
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
            print("=" * 70)
            print("看门狗专项测试")
            print("被测程序: %s" % app)
            print("数据目录: %s" % LOCAL)
            print("临时目录: %s" % TEMP.path)
            print("=" * 70)

            clean_state()
            set_cfg()
            res = Result()

            scenario_a(res, app)
            scenario_b(res, app)
            scenario_c(res, app)
            scenario_f(res, app)
            if not args.quick:
                scenario_d(res, app)
                scenario_e(res, app)

            res.summary()
            return 1 if res.failed else 0
        finally:
            guard.leave_chain(token)
    finally:
        kill_all_products()
        release_checkout(mutex)
        if not args.keep:
            safe_rmtree(TEMP.path)


if __name__ == "__main__":
    sys.exit(main())
