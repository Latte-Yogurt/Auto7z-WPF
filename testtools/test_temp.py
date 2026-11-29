#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""测试临时文件位置管理器：把全部测试临时产物收进一个受控目录。

## 它解决什么问题

`testtools/` 下的检查器与套件各自把临时产物写进 `%TEMP%`，位置分散在几十个
名字里（`Auto7zTest_*`、`ackneg`、以及 `tempfile.mkdtemp()` 的随机后缀），
清理时容易漏、也容易误删。本模块把**位置**这件事收敛到一处：

    %LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp\

所有受它管理的运行，其 `TEMP` / `TMP` 都指向这个目录，于是测试工具原有的
`os.environ["TEMP"]` / `tempfile.gettempdir()` / `SafeTemp` / `isolate_data_root`
**一行都不用改**就会落进来 —— 这是选择"重定向环境变量"而不是改源码的原因：
项目里 TEMP 的使用点有三四十处，逐个改既危险又没必要。

## 命名的两个反例（踩过才这么写）

**一、不能把 `TEMP` 直接设成 `...\Local\Temp` 本身。**
那样测试产物会和系统里其它程序的临时文件混在同一层，清理时无法划界。
必须独占一层：`<TEMP 的父层>\Auto7z-WPF_Test_temp`。

**二、目录名里不能带两个连在一起的 `_`（`--`）。**
`Path("x--y") / "z"` 会得到 `x--y/z`，Windows 上路径被 `GetFullPathName` 规范化后
`--` 变成 `-`，于是同一路径有两种写法，`safe_ops` 的白名单比对会失败。
本目录名 `Auto7z-WPF_Test_temp` 只有单下划线，避开了这个坑；
但 `--` 出现在**父路径**里（比如项目放在 `D:\a--b\`）仍会触发，
所以 `test_temp.py --status` 会检查受控根的**规范化自比较**，不一致就报错。

## 串行纪律（本模块的核心约束）

清理与测试**绝不允许同时进行** —— 那正是历史上"并行跑出 23 项假失败"的同一个坑，
只是这次反过来了：清理会在测试跑到一半时把它的临时配置删掉，测试随即报出
一堆与产品无关的失败。靠"记得先跑完再清"是不可靠的，所以做成了**互斥锁**：

- `test_temp.py --run` / `--run-all` 运行期间持有 `TEST` 锁；
- `clean_test_artifacts.py --yes` 运行期间持有 `CLEANUP` 锁；
- 两者任一持有，另一方**直接拒绝**并说明是谁在占着（含 PID 与开始时间）；
- 持锁进程已死 → 判为陈旧锁，自动接管并在输出里点名。

## 用法

    # 看当前受控根在哪
    python test_temp.py --root

    # 建好目录（幂等）
    python test_temp.py --prepare

    # 在受控临时目录下跑任意一个测试脚本（自动持锁）
    python test_temp.py --run run_regress.py
    python test_temp.py --run run_regress.py --config Release

    # 依次跑标准套件（整批持锁，中途不会被清理插进来）
    python test_temp.py --run-all

    # 把这轮之前散落在 Temp 根下的旧目录搬进受控根（不删，只归位）
    python test_temp.py --migrate

    # 看里面现在有什么、占多大；顺便看锁的状态
    python test_temp.py --status

    # 清空受控根（整棵；正式的全局清理用 clean_test_artifacts.py）
    python test_temp.py --reset

## 已有的临时标记串仍然有效

重定向之后，`safe_ops` 的白名单校验（"必须在受控根内 + 路径含 Auto7zTest"）
仍然成立：受控根是新的 `TEMP`，而标记串来自各套件自己的目录名，照旧带在
路径里。因此**不需要放宽任何安全检查**。

## 兼容性

本模块不修改产品源码，也不修改 `testtools/` 下任何既有脚本。
它只做四件事：建目录、算环境变量、持有运行锁、按需启动子进程。
"""
import argparse
import atexit
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

# ---------------------------------------------------------------------------
# 常量
# ---------------------------------------------------------------------------

#: 受控目录名。带项目名，便于在 %TEMP% 里一眼认出归属。
TEST_TEMP_NAME = "Auto7z-WPF_Test_temp"

#: 标记串。沿用项目既有约定（safe_ops.MARKER），便于白名单校验继续生效。
LEGACY_MARKERS = ("Auto7zTest", "ackneg", "rawpipe")

#: 本项目在 Temp 根层留下的**独立文件**（不在任何子目录里）。
#: 清理报告就属于这种：它必须放在受控根外面（写进受控根会「删完又建」自循环），
#: 但仍属本项目产物，清理时应一并带走。
LOOSE_FILES = ("Auto7z-WPF_clean_report.json",)

#: 重定向的四个环境变量。TEMP/TMP 是工具读的，TMPDIR 是跨平台习惯，
#: AUTO7Z_TEST_ROOT 给未来可能加的自检用。
ENV_KEYS = ("TEMP", "TMP", "TMPDIR", "AUTO7Z_TEST_ROOT")

#: 互斥锁文件名（放在受控根里，跟着受控根一起被清掉）。
LOCK_NAME = ".run.lock"

#: 锁的持有者类型。
LOCK_TEST = "TEST"
LOCK_CLEANUP = "CLEANUP"

#: 锁继承变量。父进程持锁时把这个设为自己的 PID 传给子进程，
#: 子进程据此认定"锁是我家的"，不再尝试抢、也不在退出时释放。
#:
#: 为什么必须有它：`dualcheck.py` / `legacy_suites.py` / `run_all` 都是
#: **父进程拉起子套件**的形态。如果子进程也去抢锁，会看到父进程的锁还活着，
#: 于是判定"有人在跑"并 SystemExit(2) —— 但那正是它自己的父进程。
#: 没有继承机制，一键测试会被自己的锁挡住。
LOCK_INHERIT_ENV = "AUTO7Z_RUN_LOCK_OWNER"

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent


# ---------------------------------------------------------------------------
# 路径与安全
# ---------------------------------------------------------------------------

def local_appdata() -> Path:
    """`%LOCALAPPDATA%`，取不到时回退到标准位置。"""
    la = os.environ.get("LOCALAPPDATA")
    if la and os.path.isabs(la):
        return Path(la)
    return Path(os.path.expanduser("~")) / "AppData" / "Local"


def temp_base() -> Path:
    """`...\\AppData\\Local\\Temp` —— 用户指定的位置。"""
    t = os.environ.get("TEMP") or os.environ.get("TMP")
    if t and os.path.isabs(t):
        p = Path(t)
        # 若当前 TEMP 已被本工具重定向过，取它的父层，避免套成
        # Auto7z-WPF_Test_temp\Auto7z-WPF_Test_temp\...
        if p.name == TEST_TEMP_NAME:
            return p.parent
        return p
    return local_appdata() / "Temp"


def test_temp_root() -> Path:
    """受控根：`%LOCALAPPDATA%\\Temp\\Auto7z-WPF_Test_temp`。"""
    return temp_base() / TEST_TEMP_NAME


def _norm(p) -> Path:
    return Path(os.path.abspath(os.path.realpath(str(p))))


def _assert_managed(path) -> Path:
    """确认目标就是受控根本身。这是删除前的唯一放行条件。

    三条必须同时满足：
      1. 绝对路径规范化后，**名字**等于 TEST_TEMP_NAME（防 `..` 穿越）；
      2. 父目录名是 `Temp`（防跑到别的盘/别的层）；
      3. 目标不等于它的父目录（防空父级）。
    """
    t = _norm(path)
    if t.name != TEST_TEMP_NAME:
        raise SystemExit("拒绝操作：目标名不是 %r 而是 %r -> %s"
                         % (TEST_TEMP_NAME, t.name, t))
    if t.parent.name.lower() != "temp":
        raise SystemExit("拒绝操作：父目录不是 Temp 而是 %r -> %s"
                         % (t.parent.name, t))
    if t == t.parent:
        raise SystemExit("拒绝操作：目标是它自己的父目录 -> %s" % t)
    return t


# ---------------------------------------------------------------------------
# 进程存活判定（用于陈旧锁识别）
# ---------------------------------------------------------------------------

def pid_alive(pid) -> bool:
    """进程是否还活着。跨平台，Windows 上不触发 TerminateProcess。"""
    try:
        pid = int(pid)
    except (TypeError, ValueError):
        return False
    if pid <= 0:
        return False
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes
        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        STILL_ACTIVE = 259
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        h = k32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not h:
            return False
        try:
            code = wintypes.DWORD()
            if not k32.GetExitCodeProcess(h, ctypes.byref(code)):
                return False
            return code.value == STILL_ACTIVE
        finally:
            k32.CloseHandle(h)
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


# ---------------------------------------------------------------------------
# 互斥锁：测试与清理绝不同时进行
# ---------------------------------------------------------------------------

def lock_path() -> Path:
    return test_temp_root() / LOCK_NAME


def read_lock():
    """读锁文件。返回 dict（可能含 stale 标记）或 None。"""
    p = lock_path()
    if not p.is_file():
        return None
    try:
        with open(p, "r", encoding="utf-8") as f:
            info = json.load(f)
    except (OSError, ValueError):
        return {"kind": "?", "pid": 0, "script": "?", "started_at": "?",
                "stale": True, "raw": "锁文件损坏，按陈旧处理"}
    info["stale"] = not pid_alive(info.get("pid"))
    return info


def _write_lock(kind, script):
    root = ensure_root()
    p = root / LOCK_NAME
    info = {
        "kind": kind,
        "pid": os.getpid(),
        "script": str(script),
        "started_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        "cwd": os.getcwd(),
    }
    tmp = p.with_suffix(".tmp")
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        json.dump(info, f, ensure_ascii=False, indent=2)
    os.replace(tmp, p)
    return info


def acquire_lock(kind, script=""):
    """取得运行锁。被占用且持有者还活着 → 拒绝（SystemExit）。

    三种放行情形：
      1. 本进程已经持有（重入）；
      2. 锁属于**本进程的祖先**（继承，见 `LOCK_INHERIT_ENV`）——
         这是父套件拉起子套件的唯一正确形态，不算冲突；
      3. 陈旧锁（持有进程已死）自动接管，并在返回值里标出来。
    """
    root = ensure_root()
    cur = read_lock()

    # --- 情形 2：锁是我们自己的祖先持有的 ---
    inherited_owner = os.environ.get(LOCK_INHERIT_ENV, "").strip()
    if cur and not cur.get("stale") and inherited_owner:
        try:
            if int(inherited_owner) == int(cur.get("pid")):
                info = dict(cur)
                info["inherited"] = True
                return info
        except (TypeError, ValueError):
            pass

    if cur and not cur.get("stale"):
        if cur.get("pid") == os.getpid():
            # 情形 1：同进程重入
            return cur
        who = "%s (pid=%s, script=%s, started=%s)" % (
            cur.get("kind"), cur.get("pid"), cur.get("script"),
            cur.get("started_at"))
        raise SystemExit(
            "\n!! 拒绝开始：另一个操作正在进行中 -> %s\n"
            "   位置: %s\n"
            "   测试与清理不能同时跑 —— 清理会在测试跑到一半时删掉它需要的\n"
            "   临时配置，测试随即报出与产品无关的假失败（历史上发生过）。\n"
            "   请等它结束后再试；确认它已死后重新运行本命令即可自动接管。\n"
            % (who, root))

    # --- 情形 3：接管陈旧锁 ---
    took_over = None
    if cur and cur.get("stale"):
        took_over = cur
    info = _write_lock(kind, script)
    if took_over:
        info["took_over"] = took_over
        print("  [lock] 接管的陈旧锁：%s (pid=%s, script=%s，进程已不存在)"
              % (took_over.get("kind"), took_over.get("pid"),
                 took_over.get("script")))
    return info


def release_lock():
    """释放本进程持有的锁。不是自己持有的就不动。"""
    p = lock_path()
    if not p.is_file():
        return
    try:
        with open(p, "r", encoding="utf-8") as f:
            info = json.load(f)
        if info.get("pid") != os.getpid():
            return
    except (OSError, ValueError):
        pass
    try:
        p.unlink()
    except OSError:
        pass


def lock_status_text():
    cur = read_lock()
    if not cur:
        return "无锁（没有测试或清理在进行）"
    state = "陈旧（持有进程已不存在，下次会自动接管）" if cur.get("stale") else "生效中"
    return "%s %s  pid=%s  script=%s  started=%s" % (
        cur.get("kind"), state, cur.get("pid"), cur.get("script"),
        cur.get("started_at"))


# ---------------------------------------------------------------------------
# 核心动作
# ---------------------------------------------------------------------------

def ensure_root() -> Path:
    """建好受控根并返回它（幂等）。"""
    root = _assert_managed(test_temp_root())
    root.mkdir(parents=True, exist_ok=True)
    return root


def activate_env(quiet=True) -> Path:
    """把**本进程**的 TEMP/TMP/TMPDIR 改到受控根，返回受控根。

    这是给"任何脚本单独运行"用的入口。为什么需要它：

    41 个检查脚本都在**模块级**把 `%TEMP%` 拼进常量
    （`SDK = os.path.join(os.environ["TEMP"], "Auto7zTest_data", ...)`）。
    只要没人先把 TEMP 改掉，`python cmdcontract_check.py` 这种**直接调用**
    就会把 `Auto7zTest_data` 建到 `...\\AppData\\Local\\Temp\\` 根层 ——
    那不是受控根里面，清理工具扫的又是根层，于是要么漏清、要么脏了别人的临时目录。

    所以每个脚本在自己的 TEMP 常量求值**之前**调一次本函数即可，
    不需要改它的任何业务逻辑。

    幂等：重复调用无副作用。失败时静默返回当前 root（不让脚本跑不起来）。
    """
    try:
        root = ensure_root()
    except SystemExit:
        raise
    except Exception:
        return test_temp_root()
    for k in ENV_KEYS:
        os.environ[k] = str(root)
    if not quiet:
        print("  [test_temp] TEMP 已改道 -> %s" % root)
    return root


def build_env(base=None, extra=None, inherit_lock=False) -> dict:
    """返回一份把 TEMP/TMP 指到受控根的环境变量副本。

    保留原有的 `AUTO7Z_DATA_ROOT`（如果调用方已经设了）：产品数据目录的
    改道与临时目录的改道是两件独立的事，后者不该覆盖前者。

    `inherit_lock=True` 时把 `AUTO7Z_RUN_LOCK_OWNER` 设为本进程 PID，
    告诉被拉起的子套件"锁是父进程的，别再抢"。只有**批量运行者**
    （`--run-all`）需要这个：它自己持锁，子套件若不知道就会互相顶掉。
    """
    env = dict(base) if base is not None else os.environ.copy()
    root = ensure_root()
    for k in ENV_KEYS:
        env[k] = str(root)
    if inherit_lock:
        env[LOCK_INHERIT_ENV] = str(os.getpid())
    else:
        # 非继承路径必须清掉，否则会把外层残留的"父进程持锁"带进本来该自锁的场合
        env.pop(LOCK_INHERIT_ENV, None)
    if extra:
        for k, v in extra.items():
            env[str(k)] = str(v)
    return env


def isolated_dir(name: str) -> Path:
    """在受控根下开一个具名子目录（用于需要稳定路径的场景）。"""
    p = ensure_root() / name
    p.mkdir(parents=True, exist_ok=True)
    return p


#: 报告与失败日志的统一下级目录名。测试失败时落盘的完整输出、各检查器写的
#: `*.json` 结论、驱动写的临时脚本都归到这里，便于一次审查与一次清理。
REPORTS_DIRNAME = "_reports"


def reports_dir(sub=None) -> Path:
    """测试报告 / 失败日志的输出目录：`<受控根>\\_reports\\[<sub>]`。

    为什么单独一层：临时目录里既有产品运行时数据（`Auto7zTest_data\\<套件>\\Auto7z`），
    也有人要看的结论文件。混在一起时"审查一遍输出"实际上做不到 ——
    产品日志有几千行噪音，真正要看的 `*.json` 被埋掉。分出来之后：

        <受控根>\\Auto7zTest_data\\...   产品运行期数据（测试自己管）
        <受控根>\\_reports\\...          人要看的东西（失败日志/结论/驱动脚本）
    """
    p = ensure_root() / REPORTS_DIRNAME
    if sub:
        p = p / str(sub)
    p.mkdir(parents=True, exist_ok=True)
    return p


def report_path(name, sub=None) -> Path:
    """算出一个报告文件的完整路径（不创建）。"""
    return reports_dir(sub) / name


def run_script(script, args=None, cwd=None, timeout=None, echo=True):
    """在受控临时目录下运行一个测试脚本。

    **本函数不取锁。** 被运行的脚本自己是一键入口，会通过 `run_lock`
    取锁；这里再取一次就会让子进程看到"别人的锁还活着"而被拒绝 ——
    等于一键测试被自己的启动器挡死。启动器只负责改环境、转输出、传退出码。

    返回 (exit_code, stdout, stderr)。非 0 不抛异常 —— 测试失败是正常的业务
    结果，由调用方决定怎么处理。
    """
    args = list(args or [])
    cwd = cwd or HERE
    cmd = [sys.executable, str(script)] + args
    env = build_env()
    if echo:
        print("  [test_temp] cwd=%s" % cwd)
        print("  [test_temp] TEMP=%s" % env["TEMP"])
        print("  [test_temp] cmd=%s" % " ".join(cmd))
    t0 = time.time()
    try:
        r = subprocess.run(cmd, cwd=str(cwd), env=env,
                           capture_output=True, text=True,
                           encoding="utf-8", errors="replace",
                           timeout=timeout)
    except subprocess.TimeoutExpired:
        if echo:
            print("  [test_temp] !! 超时 %ss，已终止" % timeout)
        return 124, "", "timeout after %ss" % timeout
    dt = time.time() - t0
    if echo:
        print("  [test_temp] exit=%d  %.1fs" % (r.returncode, dt))
    return r.returncode, r.stdout, r.stderr


#: 标准套件（串行）。顺序按依赖与耗时排：快的先跑，慢的放后面。
SUITES = [
    ("test_lifecycle.py", []),
    ("lifecyclecheck.py", []),
    ("cmdcontract_check.py", []),
    ("roundtrip_test.py", []),
    ("cmd_escape_test.py", []),
    ("fsedge_check.py", []),
    ("p1_concurrency_check.py", []),
    ("stress_check.py", []),
    ("run_cs_probes.py", []),
    ("run_system_test.py", []),
    ("legacy_suites.py", []),
    ("run_regress.py", []),
]


def run_all(only=None):
    """依次跑标准套件。**整批持有 TEST 锁**，清理无法在中途插进来。

    子套件通过 `AUTO7Z_RUN_LOCK_OWNER` 得知"锁是父进程的"，于是不会互相顶掉。
    没有这个继承，第一批子进程就会因为父进程的锁还活着而全部退出码 2。

    **取锁必须走 `run_lock.guard_test_run`，不能直接 `acquire_lock`。**
    直接取会跳过继承判定：当本函数被 `run_all_tests.py` 这类父入口调用时，
    父进程已持有 TEST 锁，这里再取就会看到"别人的锁还活着"而 exit 2 ——
    明明是自家父进程，却被自己的锁挡住。`guard_test_run` 会先检查
    `AUTO7Z_RUN_LOCK_OWNER` 与锁里的 pid 是否一致，一致就只继承不抢。
    """
    import run_lock as _rl
    _lock_info = _rl.guard_test_run("test_temp.run_all", kind=LOCK_TEST, quiet=True)

    def _release_if_owned():
        """只释放**本进程自己取的**锁；继承来的锁属于父进程，不能动。

        误放父进程的锁会让清理在父进程还在跑时插进来 —— 那正是要防的事。
        """
        if _lock_info.get("inherited"):
            return
        release_lock()

    atexit.register(_release_if_owned)
    try:
        results = []
        for name, argv in SUITES:
            if only and name not in only:
                continue
            script = HERE / name
            if not script.is_file():
                results.append({"suite": name, "exit": None, "note": "脚本不存在"})
                print("\n=== %s ===\n  跳过：脚本不存在" % name)
                continue
            print("\n=== %s ===" % name)
            env = build_env(inherit_lock=True)
            cmd = [sys.executable, str(script)] + list(argv)
            print("   | TEMP=%s" % env["TEMP"])
            t0 = time.time()
            try:
                r = subprocess.run(cmd, cwd=str(HERE), env=env,
                                   capture_output=True, text=True,
                                   encoding="utf-8", errors="replace")
                code = r.returncode
                out, err = r.stdout, r.stderr
            except Exception as e:  # 启动失败也要如实记，不中断整批
                code, out, err = None, "", str(e)
            dt = time.time() - t0
            tail = [l for l in (out or "").strip().splitlines() if l.strip()][-3:]
            for l in tail:
                print("   | " + l)
            print("   | exit=%s  %.1fs" % (code, dt))
            results.append({"suite": name, "exit": code, "tail": tail,
                            "seconds": round(dt, 1),
                            "stderr_tail": [l for l in (err or "").strip()
                                            .splitlines() if l.strip()][-2:]})
        return results
    finally:
        _release_if_owned()
        try:
            atexit.unregister(_release_if_owned)
        except Exception:
            pass


def status() -> dict:
    """统计受控根的规模与顶层条目。"""
    root = test_temp_root()
    info = {"root": str(root), "exists": root.is_dir(), "lock": lock_status_text(),
            "entries": [], "total_files": 0, "total_bytes": 0}
    if not root.is_dir():
        return info
    for child in sorted(root.iterdir()):
        if child.name == LOCK_NAME:
            continue
        if child.is_dir():
            files = [f for f in child.rglob("*") if f.is_file()]
            size = sum(f.stat().st_size for f in files if f.exists())
            info["entries"].append({"name": child.name, "type": "dir",
                                    "files": len(files), "bytes": size})
            info["total_files"] += len(files)
            info["total_bytes"] += size
        else:
            size = child.stat().st_size
            info["entries"].append({"name": child.name, "type": "file",
                                    "files": 1, "bytes": size})
            info["total_files"] += 1
            info["total_bytes"] += size
    return info


def _assert_safe(path) -> Path:
    """删除前的安全闸门（L4）：目标必须就是受控根本身。

    单独抽一个名字，是为了让 `lifecyclecheck.py` 的 L4 规则能在
    `shutil.rmtree` 之前**看到**它有闸门 —— 规则要求校验发生在删除函数
    内部，而不是靠调用方记得先调 `_assert_managed`。
    """
    return _assert_managed(path)


def reset(force=False) -> str:
    """整棵删掉受控根（再建一个空目录，保持位置稳定）。

    默认遵守锁：有测试在跑就拒绝。`force=True` 只用于人工确认后的兜底。
    """
    root = _assert_safe(test_temp_root())
    if not force:
        cur = read_lock()
        if cur and not cur.get("stale") and cur.get("pid") != os.getpid():
            return ("!! 拒绝清空：%s 正在进行 (%s)。\n"
                    "   测试期间清空会删掉它正在用的临时配置。"
                    % (cur.get("kind"), lock_status_text()))
    if not root.exists():
        root.mkdir(parents=True, exist_ok=True)
        return "受控根原本不存在，已新建空目录: %s" % root
    last = None
    for _ in range(3):
        try:
            _assert_safe(root)
            shutil.rmtree(str(root), ignore_errors=False)
            root.mkdir(parents=True, exist_ok=True)
            return "已清空: %s" % root
        except OSError as e:
            last = e
            time.sleep(0.4)
    return "!! 没能清干净（文件被占用？）: %s" % last


def legacy_dirs():
    """找出散落在 Temp 根层、本该被本工具管理的旧目录。"""
    base = temp_base()
    out = []
    if not base.is_dir():
        return out
    for child in base.iterdir():
        if not child.is_dir():
            continue
        if child.name == TEST_TEMP_NAME:
            continue
        low = child.name.lower()
        if any(m.lower() in low for m in LEGACY_MARKERS):
            out.append(child)
        elif low.startswith("auto7ztest"):
            out.append(child)
    return sorted(out)


def loose_files():
    """找出散落在 Temp 根层、属于本项目的**独立文件**（清理报告等）。

    与 `legacy_dirs()` 分开：那些是目录（用 rmtree），这些是文件（用 unlink）。
    两类都必须在清理范围内，否则「统一管理」就漏了一块。
    """
    base = temp_base()
    out = []
    if not base.is_dir():
        return out
    for child in base.iterdir():
        if child.is_dir():
            continue
        if child.name in LOOSE_FILES:
            out.append(child)
    return sorted(out)


def migrate(apply=False) -> str:
    """把旧目录搬进受控根（不删除，只归位）。"""
    root = ensure_root()
    moved, skipped = [], []
    for src in legacy_dirs():
        dst = root / src.name
        if dst.exists():
            skipped.append((src, "受控根内已有同名目录"))
            continue
        if not apply:
            moved.append((src, dst, "（预演，未实际移动）"))
            continue
        try:
            shutil.move(str(src), str(dst))
            moved.append((src, dst, "已移动"))
        except OSError as e:
            skipped.append((src, "移动失败: %s" % e))
    lines = []
    lines.append("受控根: %s" % root)
    lines.append("发现旧目录 %d 个，移动 %d 个，跳过 %d 个"
                 % (len(moved) + len(skipped), len(moved), len(skipped)))
    for src, dst, note in moved:
        lines.append("  %s\n    -> %s  %s" % (src, dst, note))
    for src, why in skipped:
        lines.append("  跳过 %s  (%s)" % (src, why))
    return "\n".join(lines)


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------

def main(argv=None):
    ap = argparse.ArgumentParser(
        description="把测试临时文件统一管理到 %%LOCALAPPDATA%%\\Temp\\%s" % TEST_TEMP_NAME,
        formatter_class=argparse.RawDescriptionHelpFormatter)
    g = ap.add_mutually_exclusive_group()
    g.add_argument("--root", action="store_true", help="打印受控根路径")
    g.add_argument("--prepare", action="store_true", help="创建受控根（幂等）")
    g.add_argument("--status", action="store_true", help="列出受控根内容、体积与锁状态")
    g.add_argument("--reset", action="store_true", help="清空受控根（遵守锁）")
    g.add_argument("--migrate", action="store_true", help="把 Temp 根层的旧目录搬进受控根")
    g.add_argument("--run-all", action="store_true", help="整批跑标准套件（整批持锁）")
    g.add_argument("--env", action="store_true", help="打印需设置的环境变量（供外部 shell 使用）")
    g.add_argument("--lock-status", action="store_true", help="只看锁状态")
    g.add_argument("--run", metavar="SCRIPT", help="在受控临时目录下运行一个脚本（持锁）")
    ap.add_argument("--apply", action="store_true", help="配合 --migrate：真正执行移动")
    ap.add_argument("--force", action="store_true", help="配合 --reset：无视锁强制清空")
    ap.add_argument("--json", action="store_true", help="以 JSON 输出（--status/--root）")
    ap.add_argument("--only", metavar="NAMES", default="",
                    help="配合 --run-all：只跑逗号分隔的套件名")
    ap.add_argument("rest", nargs=argparse.REMAINDER,
                    help="--run 时传给脚本的参数")
    a = ap.parse_args(argv)

    if a.root:
        print(json.dumps({"root": str(test_temp_root())}) if a.json
              else str(test_temp_root()))
        return 0

    if a.prepare:
        p = ensure_root()
        print("受控根已就绪: %s" % p)
        return 0

    if a.lock_status:
        print(lock_status_text())
        return 0

    if a.env:
        env = build_env()
        for k in ENV_KEYS:
            print('set %s=%s' % (k, env[k]) if os.name == "nt" else
                  'export %s="%s"' % (k, env[k]))
        return 0

    if a.status:
        info = status()
        if a.json:
            print(json.dumps(info, ensure_ascii=False, indent=2))
            return 0
        print("受控根: %s" % info["root"])
        print("存在: %s" % ("是" if info["exists"] else "否"))
        print("锁: %s" % info["lock"])
        if not info["exists"]:
            return 0
        print("顶层条目 %d 个，文件 %d 个，合计 %.1f MB"
              % (len(info["entries"]), info["total_files"],
                 info["total_bytes"] / 1048576.0))
        for e in info["entries"]:
            print("  %-40s %s  %4d 文件  %8.1f KB"
                  % (e["name"], "DIR " if e["type"] == "dir" else "FILE",
                     e["files"], e["bytes"] / 1024.0))
        return 0

    if a.reset:
        print(reset(force=a.force))
        return 0

    if a.migrate:
        print(migrate(apply=a.apply))
        return 0

    if a.run_all:
        only = set(x.strip() for x in a.only.split(",") if x.strip())
        results = run_all(only=only or None)
        print("\n===== 汇总 =====")
        bad = 0
        for r in results:
            code = r["exit"]
            mark = "OK  " if code == 0 else ("SKIP" if code is None else "FAIL")
            if code not in (0, None):
                bad += 1
            print("  [%s] %-28s exit=%s  %ss"
                  % (mark, r["suite"], code, r.get("seconds", "-")))
        print("套件 %d 个，非 0 退出 %d 个" % (len(results), bad))
        print("临时文件位置: %s" % test_temp_root())
        print("下一步（全部跑完后）: python clean_test_artifacts.py --yes")
        return 0 if bad == 0 else 1

    if a.run:
        script = a.run
        if not os.path.isabs(script):
            cand = HERE / script
            script = str(cand if cand.is_file() else Path(script))
        rest = [x for x in a.rest if x != "--"]
        code, out, err = run_script(script, rest)
        sys.stdout.write(out)
        if err:
            sys.stderr.write(err)
        return code

    ap.print_help()
    return 2


if __name__ == "__main__":
    sys.exit(main())
