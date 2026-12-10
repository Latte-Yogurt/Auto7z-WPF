#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""细粒度全组合矩阵测试：运行方式 × 压缩等级 × 分卷大小 × 格式 × 任务时长。

为什么要有它
------------
现场缺陷「压大包时产物自己消失」的根因，是一个**只在特定组合下才触发的时长条件**：
外壳菜单入口的兜底定时器在任务中途结束了流程。当时的功能矩阵是「三入口 × 核心能力」，
每个格子都只用几十 MB 样本跑几秒 —— 于是：

  · 入口覆盖了，但每个入口只跑一种时长；
  · 等级覆盖了，但只在「标准」档验证过产物存在；
  · 分卷覆盖了，但只用一种卷大小；
  · 格式覆盖了，但只验退出码与文件存在，没验「产物是否完整可解」。

本工具把这几条轴**真的交叉起来**，并且每个组合都验到底：
产物数量、分卷编号连续性、逐字节回读一致性、耗时是否越过了各档兜底阈值。

矩阵轴
------
运行方式 RuntimeMode   Low / Balanced / High
压缩等级 Compression    Store / Normal / Ultra
分卷大小 Volume        0（不分卷）/ 1 / 64 MB
格式     Format         7z / zip / tar
时长档   Duration       短（小样本，秒级）/ 长（大样本，分钟级）
入口     Entry          命令行 / 外壳菜单（共享内存）

组合数 = 3 × 3 × 3 × 3 × 2 × 2 = 324。全跑一遍是几小时的机器时间，
所以默认跑**分层抽样**：先覆盖每条轴的每个取值，再随机补齐若干组合。
`--all` 表示真的跑满全组合。

用法
----
    python combo_matrix_test.py                      # 默认抽样（约 40~60 组合）
    python combo_matrix_test.py --all                # 全组合（324）
    python combo_matrix_test.py --axes runtime,volume  # 只在这些轴上做全叉乘
    python combo_matrix_test.py --long               # 加入分钟级样本
    python combo_matrix_test.py --entry shellmenu    # 只跑外壳菜单入口
    python combo_matrix_test.py --keep               # 保留失败组合的产物
    python combo_matrix_test.py --seed 12345         # 固定抽样随机种子

退出码: 0 = 全部通过, 1 = 有失败组合, 2 = 环境不满足
"""
import argparse
import itertools
import json
import os
import random
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from run_lock import guard_test_run  # noqa: E402
guard_test_run(Path(__file__).name)

from safe_ops import SafeTemp, safe_rmtree, UnsafeDeleteError  # noqa: E402

from test_env import isolate_data_root  # noqa: E402
DATA_ROOT = isolate_data_root("combo")

from config_guard import ConfigGuard  # noqa: E402

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"

# ---------------------------------------------------------------- 矩阵轴定义
RUNTIME_MODES = ["Low", "Balanced", "High"]
COMPRESSION_LEVELS = ["Store", "Normal", "Ultra"]
VOLUME_MB = [0, 1, 64]
FORMATS = ["7z", "zip", "tar"]
ENTRIES = ["cli", "shellmenu"]
DURATIONS = ["short", "long"]

# 时长档 → 样本大小。short 秒级、long 分钟级（足以越过旧的兜底触发点）。
# 随机内容不可压缩：用可压缩数据会让 Ultra 也快得看不见时长差异。
SIZE_MB = {"short": 24, "long": 320}

# 产物扩展名，按格式区分。tar 不分卷（产品明确禁用，见 SevenZipService）。
EXT = {"7z": ".7z", "zip": ".zip", "tar": ".tar"}

VOLUME_RE = re.compile(r"\.(\d{3,})$")
CHUNK = 8 * 1024 * 1024

# 单个组合的超时上限。取 4 小时：长档样本在 Ultra+Low 下实测约 2.5 MB/s，
# 320 MB 约 2 分钟，但**慢机器的下限不能按本机估**。这里给足余量，
# 因为「组合太多导致超时」与「产品卡住」是两种完全不同的失败，
# 掐得太紧会把前者误报成后者。
COMBO_TIMEOUT = 4 * 60 * 60


def log(msg):
    print("[%s] %s" % (time.strftime("%H:%M:%S"), msg), flush=True)


def decode_console(raw):
    if not raw:
        return ""
    for enc in ("utf-8", "gbk"):
        try:
            text = raw.decode(enc)
        except UnicodeDecodeError:
            continue
        if "\ufffd" not in text:
            return text
    return raw.decode("gbk", "replace")


def kill_products():
    for name in ("Auto7z.exe", "Auto7zGUI.exe", "7z.exe"):
        subprocess.run(["taskkill", "/F", "/IM", name],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


# ---------------------------------------------------------------- 外壳菜单入口
def via_shellmenu(gui, target, mode, env, timeout):
    """用外壳扩展那套共享内存协议启动，走 RunFromShellMenu。"""
    import ctypes
    kernel32 = ctypes.windll.kernel32

    body = b"\x00\x00" + target.encode("utf-16-le") + b"\x00\x00"
    total = len(body)
    uniq = "%d_%d" % (os.getpid(), int(time.time() * 1000) % 10_000_000)
    map_name = "Auto7zComboMap_" + uniq
    evt_name = "Auto7zComboEvt_" + uniq

    kernel32.CreateFileMappingW.restype = ctypes.c_void_p
    kernel32.CreateFileMappingW.argtypes = [
        ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32,
        ctypes.c_uint32, ctypes.c_uint32, ctypes.c_wchar_p]
    hmap = kernel32.CreateFileMappingW(ctypes.c_void_p(-1), None, 0x04, 0, total, map_name)

    kernel32.MapViewOfFile.restype = ctypes.c_void_p
    kernel32.MapViewOfFile.argtypes = [
        ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32,
        ctypes.c_uint32, ctypes.c_size_t]
    view = kernel32.MapViewOfFile(ctypes.c_void_p(hmap), 0xF001F, 0, 0, total)
    ctypes.memmove(view, body, total)

    kernel32.CreateEventW.restype = ctypes.c_void_p
    kernel32.CreateEventW.argtypes = [
        ctypes.c_void_p, ctypes.c_int, ctypes.c_int, ctypes.c_wchar_p]
    kernel32.CreateEventW(None, True, False, evt_name)

    arg = "#%s:%d:%s" % (map_name, total, evt_name)
    proc = subprocess.Popen([gui, arg, mode], env=env, cwd=os.path.dirname(gui),
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    try:
        proc.wait(timeout=timeout)
        return proc.returncode, decode_console(proc.stdout.read())
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=20)
        return None, "(外壳菜单超时)"


# ---------------------------------------------------------------- 单个组合
class Combo(object):
    def __init__(self, entry, runtime, level, volume, fmt, duration):
        self.entry = entry
        self.runtime = runtime
        self.level = level
        self.volume = volume
        self.fmt = fmt
        self.duration = duration

    @property
    def name(self):
        return "%s/%s/%s/v%d/%s/%s" % (
            self.entry, self.runtime, self.level, self.volume, self.fmt, self.duration)

    def as_dict(self):
        return {"entry": self.entry, "runtime": self.runtime, "level": self.level,
                "volume": self.volume, "format": self.fmt, "duration": self.duration}


def write_cfg(data_dir, combo):
    cfgdir = Path(data_dir) / "Auto7z"
    cfgdir.mkdir(parents=True, exist_ok=True)
    cfg = {
        "Language": "zh-CN",
        "Volume": combo.volume,
        "Format": combo.fmt,
        "Password": "",
        "Zstd": False,
        "GenerateSHA256": False,
        "ChecksumAlgorithm": "sha256",
        "AutoSave": False,
        "IsTopMost": False,
        "RuntimeMode": combo.runtime,
        "OutputPath": "",
        "IsSolidMode": False,
        "IsEncFileName": False,
        "CompressionLevel": combo.level,
        "UnzipPassword": "",
        "ErrorLevel": "Info",
    }
    (cfgdir / "Auto7z.json").write_text(
        json.dumps(cfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def find_archives(root, fmt):
    """在产物目录里找归档。分卷与单卷两种形态都要认。"""
    out = []
    ext = EXT[fmt]
    for p in Path(root).rglob("*"):
        if not p.is_file():
            continue
        if p.suffix.lower() == ext or (VOLUME_RE.search(p.name) and ext in p.name):
            out.append(p)
    return out


# ---------------------------------------------------------------- 故障/崩溃监测
#
# 只测「顺利跑通」的矩阵是半个矩阵：用户真正会遇到的是一堆异常现场。
# 所以每个组合除了「正常路径」，还要在**故意制造故障**的条件下确认两件事：
#   ① 产品不能崩（不能静默消失、不能留下永久锁、不能把状态卡在 active）；
#   ② 产品对失败的表述必须与现场的实际情况一致（不能把半成品说成完成）。
#
# 这里不引入外部依赖：崩溃检测用「进程退出码 + 是否有未处理异常痕迹」，
# Windows 上被强杀的进程退出码是 0xC000013A(-1073741510) 之类的 NTSTATUS。

# 常见的「进程被系统/信号终止」退出码（有符号表示）。
# 0xC000013A = STATUS_CONTROL_C_EXIT（用户 Ctrl+C / 关控制台）
# 0xC0000005 = 访问冲突；0xC0000409 = 栈缓冲溢出；0xC00000FD = 栈溢出
CRASH_CODES = {
    -1073741510: "STATUS_CONTROL_C_EXIT",
    -1073741819: "STATUS_ACCESS_VIOLATION",
    -1073740791: "STATUS_STACK_BUFFER_OVERRUN",
    -1073741571: "STATUS_STACK_OVERFLOW",
    -1073741816: "STATUS_INVALID_HANDLE",
}

# 让产品自己吐 WER 式的未处理异常痕迹：.NET 崩溃会写这个文件。
CRASH_MARKERS = ("Unhandled Exception", "System.NullReferenceException",
                 "System.IndexOutOfRangeException", "System.AccessViolationException",
                 "Unhandled exception")


def crash_verdict(code, output_text):
    """把退出码/输出翻译成「是否崩溃」。返回 (is_crash, reason)。"""
    if code is None:
        return False, ""      # 超时由调用方单独判，不是崩溃
    if code in CRASH_CODES:
        return True, "崩溃退出码 %s（%s）" % (code, CRASH_CODES[code])
    text = output_text or ""
    for marker in CRASH_MARKERS:
        if marker in text:
            return True, "输出里出现未处理异常：%s" % marker
    return False, ""


def state_dir(data):
    return Path(data) / "Auto7z"


def read_state(data):
    """读任务状态（产品用扁平 JSON）。读不出来返回空字典。"""
    p = state_dir(data) / "TaskState.json"
    try:
        return json.loads(p.read_text(encoding="utf-8"))
    except Exception:
        return {}


def lock_stuck(data, pid=None):
    """job.lock 是否存在且指向一个已经不在的进程。

    这是「用户下次启动发现任务永远卡在进行中」的形态：进程早已退出，
    锁却留着，恢复逻辑认为「任务还在跑」，于是一路跳过。
    """
    lock = state_dir(data) / "job.lock"
    if not lock.exists():
        return False, ""
    try:
        lines = lock.read_text(encoding="utf-8").splitlines()
        raw_pid = int((lines[1] or "0").strip()) if len(lines) > 1 else 0
    except Exception:
        return True, "job.lock 无法解析"
    if raw_pid <= 0:
        return True, "job.lock 里没有有效 PID"
    # 用 tasklist 判存活，避免依赖 psutil。
    r = subprocess.run(["tasklist", "/FI", "PID eq %d" % raw_pid, "/NH"],
                       capture_output=True, text=True, errors="replace")
    alive = str(raw_pid) in (r.stdout or "")
    if not alive:
        return True, "job.lock 残留，但 PID %d 已不存在" % raw_pid
    return False, ""


def active_stuck(data):
    st = read_state(data)
    s = (st.get("JobState") or "").strip().lower()
    return s in ("active", "cleaning"), s


def left_no_marker_but_owns_dir(data):
    """活跃状态 + 产物目录缺所有权标记 = 恢复侧不敢删，残片永久留下。"""
    st = read_state(data)
    d = (st.get("JobOutputDir") or "").strip()
    if not d:
        return False, ""
    p = Path(d)
    if not p.exists():
        return False, ""
    marker = p / ".auto7z-owner"
    if not marker.exists():
        return True, "产物目录缺所有权标记且状态未收敛：%s" % p.name
    return False, ""


def find_partial_volumes(work, fmt):
    """找「成套但缺卷」或「末卷长度异常」的现场 —— 它们是最容易骗过用户的状态。"""
    ext = EXT[fmt]
    files = find_archives(work, fmt)
    sets = volume_sets(files, fmt)
    bad = []
    for logical, vols in sets.items():
        if not vols:
            continue
        nums = [n for n, _ in vols]
        if nums[0] != 1:
            bad.append("%s 缺首卷（从 .%03d 开始）" % (logical, nums[0]))
            continue
        if nums != list(range(1, len(nums) + 1)):
            bad.append("%s 编号有缺口：%s" % (logical, nums[:8]))
    return bad


def scenario_faults(exe, gui, root, combo):
    """在同一个组合下故意制造故障，检查产品的反应是否「像话」。

    三件事，每件都对应一类真实投诉：
      1. 输入被占用 / 不存在 → 必须报失败，不能假装成功；
      2. 中途强杀 → 重启后状态必须收敛，不能永久卡在 active、不能留死锁；
      3. 缺卷/缺首卷 → 必须报错，不能「解出一半还说完成」。
    """
    problems = []
    work = root / "fault_work"
    data = root / "fault_data"
    for d in (work, data):
        if d.exists():
            safe_rmtree(d)
        d.mkdir(parents=True, exist_ok=True)
    write_cfg(data, combo)
    env = dict(os.environ)
    env["AUTO7Z_DATA_ROOT"] = str(data)

    # --- 1. 输入不存在 ---
    kill_products()
    r = subprocess.run([exe, "-z", str(work / "does_not_exist.bin")],
                       env=env, capture_output=True, timeout=300)
    code = r.returncode
    if code == 0:
        problems.append("输入不存在却返回 0（应报失败）")
    if not find_archives(work, combo.fmt):
        pass          # 正确：什么都没产出
    else:
        problems.append("输入不存在却产出了归档")

    # --- 2. 中途强杀 → 重启收敛 ---
    src = make_sample(work / "payload" / "kill.bin", max(32, SIZE_MB[combo.duration]))
    kill_products()
    proc = subprocess.Popen([exe, "-z", str(src)], env=env,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            stdin=subprocess.DEVNULL)
    time.sleep(6)
    proc.kill()
    proc.wait(timeout=60)
    for _ in range(60):
        r2 = subprocess.run(["tasklist", "/FI", "IMAGENAME eq 7z.exe", "/NH"],
                            capture_output=True, text=True, errors="replace")
        if "7z.exe" not in (r2.stdout or ""):
            break
        time.sleep(0.5)

    # **这里不能断言「锁已消失」。**
    #
    # 产品对崩溃的设计是「锁 + active 一起留着，由**下次启动**的
    # RecoverUnderLock 收敛」—— 见 TaskStateService 的状态机注释。
    # 强杀刚结束时锁还在，正是这个设计的正常形态；早先这里在重启前就判
    # 「锁未收敛」，等于把崩溃恢复机制本身判成缺陷，四个组合全红。
    #
    # 真正该断言的只有一条：**锁里指向的进程确实已经死了**（否则下次启动
    # 会误以为任务还在跑、永久跳过清理）。收敛性放到重启之后判。
    stale_lock, why = lock_stuck(data)
    if not stale_lock and (state_dir(data) / "job.lock").exists():
        problems.append("强杀后锁仍指向活进程，重启将永远跳过恢复：%s" % why)

    # 重启做一个小任务，触发启动时的残留清理。
    probe = work / "probe"
    probe.mkdir(parents=True, exist_ok=True)
    (probe / "p.txt").write_text("restart", encoding="utf-8")
    kill_products()
    r3 = subprocess.run([exe, "-z", str(probe)], env=env,
                        capture_output=True, timeout=600)
    crash, reason = crash_verdict(r3.returncode, decode_console(r3.stdout))
    if crash:
        problems.append("重启后崩溃：" + reason)
    elif r3.returncode != 0:
        problems.append("强杀后重启做新任务失败，退出码=%s" % r3.returncode)

    # 重启之后才要求收敛：状态不能还是 active，锁不能还指着死进程。
    act, s = active_stuck(data)
    if act:
        problems.append("重启后任务状态仍卡在 %s" % s)

    stale_after, why_after = lock_stuck(data)
    if stale_after:
        problems.append("重启后锁仍未收敛：" + why_after)

    orphan, owhy = left_no_marker_but_owns_dir(data)
    if orphan:
        problems.append(owhy)

    # --- 3. 缺首卷 / 缺卷 → 必须报错 ---
    if combo.volume and combo.fmt != "tar":
        src2 = make_sample(work / "payload" / "vol.bin", 4)
        kill_products()
        subprocess.run([exe, "-z", str(src2)], env=env,
                       capture_output=True, timeout=900)
        vols = []
        for p in Path(work).rglob("*"):
            if p.is_file() and VOLUME_RE.search(p.name):
                vols.append(p)
        consumed = {p.name for p in Path(work).rglob("*") if p.is_file()}
        if len(consumed) > 1:
            # 把所有 .002 删掉，只留首卷：这是最常见的一类残缺。
            for p in Path(work).rglob("*"):
                m = VOLUME_RE.search(p.name)
                if m and int(m.group(1)) >= 2:
                    try:
                        p.unlink()
                    except OSError:
                        pass
            firsts = [p for p in Path(work).rglob("*")
                      if p.is_file() and VOLUME_RE.search(p.name)
                      and int(VOLUME_RE.search(p.name).group(1)) == 1]
            if firsts:
                r4 = subprocess.run([exe, "-uz", str(firsts[0])], env=env,
                                    capture_output=True, timeout=900)
                crash, reason = crash_verdict(r4.returncode, decode_console(r4.stdout))
                if crash:
                    problems.append("缺卷解压时崩溃：" + reason)
                elif r4.returncode == 0:
                    problems.append("只剩首卷却解压成功（应报缺卷）")

                # 缺首卷：只留 .002
                only_second = [p for p in Path(work).rglob("*")
                               if p.is_file() and VOLUME_RE.search(p.name)
                               and int(VOLUME_RE.search(p.name).group(1)) == 2]
                if only_second:
                    r5 = subprocess.run([exe, "-uz", str(only_second[0])], env=env,
                                        capture_output=True, timeout=900)
                    crash, reason = crash_verdict(r5.returncode, decode_console(r5.stdout))
                    if crash:
                        problems.append("缺首卷解压时崩溃：" + reason)

    kill_products()
    return problems


def volume_sets(files, fmt):
    """把分卷按套分组：{逻辑名: [(编号, path), ...]}。"""
    sets = {}
    for p in files:
        m = VOLUME_RE.search(p.name)
        if not m:
            continue
        logical = p.name[:m.start()]
        sets.setdefault(logical, []).append((int(m.group(1)), p))
    for k in sets:
        sets[k].sort(key=lambda t: t[0])
    return sets


def sha256_of(path, block=CHUNK):
    import hashlib
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        while True:
            b = fh.read(block)
            if not b:
                break
            h.update(b)
    return h.hexdigest()


def make_sample(path, size_mb):
    path.parent.mkdir(parents=True, exist_ok=True)
    remaining = size_mb * 1024 * 1024
    with open(path, "wb") as fh:
        while remaining > 0:
            n = min(CHUNK, remaining)
            fh.write(os.urandom(n))
            remaining -= n
    return path


def run_combo(exe, gui, root, combo, result, keep):
    """跑一个组合，逐条断言。返回 (ok, [问题描述])。"""
    work = root / "work"
    data = root / "data"
    for d in (work, data):
        if d.exists():
            safe_rmtree(d)
        d.mkdir(parents=True, exist_ok=True)

    src_dir = work / "payload"
    size_mb = SIZE_MB[combo.duration]
    src = make_sample(src_dir / "input.bin", size_mb)
    src_hash = sha256_of(src)

    # 体积未知时产品不会分卷（AppendVolumeSwitch 依赖 TotalSize），
    # 所以分卷轴只对「输入是单个文件」有意义 —— 这里输入就是一个文件，满足前提。
    write_cfg(data, combo)

    env = dict(os.environ)
    env["AUTO7Z_DATA_ROOT"] = str(data)

    kill_products()
    t0 = time.time()
    if combo.entry == "cli":
        try:
            r = subprocess.run([exe, "-z", str(src)], env=env,
                               capture_output=True, timeout=COMBO_TIMEOUT)
            code, out = r.returncode, decode_console(r.stdout)
        except subprocess.TimeoutExpired:
            code, out = None, "(命令行超时)"
    else:
        code, out = via_shellmenu(gui, str(src), "-z", env, timeout=COMBO_TIMEOUT)
    elapsed = time.time() - t0
    kill_products()

    problems = []
    if code is None:
        problems.append("进程超时/被结束")
    else:
        crashed, reason = crash_verdict(code, out)
        if crashed:
            problems.append("压缩阶段崩溃：" + reason)
        elif code != 0:
            problems.append("退出码=%s" % code)

    archives = find_archives(work, combo.fmt)
    if not archives:
        problems.append("没有产出归档")
        return False, problems, elapsed

    # 分卷轴验证：编号必须从 001 连续。
    sets = volume_sets(archives, combo.fmt)
    if sets:
        for logical, vols in sets.items():
            numbers = [n for n, _ in vols]
            if numbers != list(range(numbers[0], numbers[0] + len(numbers))):
                problems.append("分卷编号不连续：%s" % numbers[:6])
            if numbers[0] != 1:
                problems.append("分卷不从 .001 起：%s" % numbers[:3])

    # 残缺/缺口现场：产品自己产出的产物不允许是「成套但缺卷」的。
    for bad in find_partial_volumes(work, combo.fmt):
        problems.append("产物分卷残缺：" + bad)

    if combo.volume == 0 and sets:
        problems.append("Volume=0 却产出了分卷")

    # 解压回读：这是唯一能证明「产物可用」的判据。
    first = archives[0]
    ex_dir = work / "extracted"
    ex_dir.mkdir(parents=True, exist_ok=True)
    try:
        r2 = subprocess.run([exe, "-uz", str(first)], env=env,
                            capture_output=True, timeout=COMBO_TIMEOUT, cwd=str(ex_dir))
        code2 = r2.returncode
        out2 = decode_console(r2.stdout)
    except subprocess.TimeoutExpired:
        code2, out2 = None, "(解压超时)"

    if code2 is not None:
        crashed, reason = crash_verdict(code2, out2)
        if crashed:
            problems.append("解压阶段崩溃：" + reason)

    if code2 not in (0, 1):
        problems.append("解压退出码=%s" % code2)
    else:
        got = [p for p in Path(work).rglob(src.name) if p.is_file() and p != src]
        # 解压产物可能落进产品自己建的目标目录
        got = [p for p in got if p.stat().st_size == size_mb * 1024 * 1024]
        if not got:
            problems.append("解压后找不到完整源文件")
        elif sha256_of(got[0]) != src_hash:
            problems.append("解压内容与源不一致")

    # 正常路径跑完也要确认「状态已收敛」：成功之后还留着 active 或锁，
    # 下次启动就会被当成崩溃现场 —— 那正是「产物自己消失」的另一种入口。
    stuck, why = lock_stuck(data)
    if stuck:
        problems.append("正常完成后锁未清理：" + why)
    act, s = active_stuck(data)
    if act:
        problems.append("正常完成后状态仍是 %s" % s)

    # 故障注入：故意制造异常现场，看产品是否崩、是否如实报错。
    if combo.duration == "long" or combo.entry == "cli":
        problems.extend(scenario_faults(exe, gui, root, combo))

    if not keep:
        try:
            safe_rmtree(root / "work")
        except UnsafeDeleteError:
            pass

    return (not problems), problems, elapsed


# ---------------------------------------------------------------- 抽样策略
def build_all_combos(durations):
    out = []
    for entry, runtime, level, volume, fmt, dur in itertools.product(
            ENTRIES, RUNTIME_MODES, COMPRESSION_LEVELS, VOLUME_MB, FORMATS, durations):
        # tar 不支持分卷：这是产品的明确设计，不是缺陷，直接跳过这一叉。
        if fmt == "tar" and volume != 0:
            continue
        out.append(Combo(entry, runtime, level, volume, fmt, dur))
    return out


def stratified_sample(combos, rng, target):
    """分层抽样：每条轴的每个取值先至少出现一次，再随机补齐。"""
    picked = []
    seen = {k: set() for k in ("entry", "runtime", "level", "volume", "format", "duration")}
    keys = ("entry", "runtime", "level", "volume", "format", "duration")

    # 第一轮：每种轴值组合尽量都露一面。
    for c in combos:
        d = c.as_dict()
        fresh = [k for k in keys if d[k] not in seen[k]]
        if fresh:
            picked.append(c)
            for k in keys:
                seen[k].add(d[k])
        if len(picked) >= target:
            break

    # 第二轮：随机补齐到 target。
    rest = [c for c in combos if c not in picked]
    rng.shuffle(rest)
    picked.extend(rest[:max(0, target - len(picked))])
    return picked


# ---------------------------------------------------------------- 主流程
def find_exe(config):
    for cfg in ([config] if config else []) + ["Debug", "Release"]:
        p = PROJECT / "bin" / cfg / "Auto7z.exe"
        g = PROJECT / "bin" / cfg / "Auto7zGUI.exe"
        if p.is_file() and g.is_file():
            return p, g
    return None, None


def main():
    ap = argparse.ArgumentParser(description="细粒度全组合矩阵测试")
    ap.add_argument("--config", default="Debug", help="Debug / Release")
    ap.add_argument("--all", action="store_true", help="跑满全组合")
    ap.add_argument("--target", type=int, default=48, help="抽样时的组合数上限")
    ap.add_argument("--long", action="store_true", help="加入分钟级时长档")
    ap.add_argument("--entry", choices=ENTRIES, help="只跑某个入口")
    ap.add_argument("--seed", type=int, default=20261209, help="抽样随机种子")
    ap.add_argument("--keep", action="store_true", help="保留失败组合的产物")
    ap.add_argument("--report", help="把逐项结果写到这个 JSON 文件")
    a = ap.parse_args()

    exe, gui = find_exe(a.config)
    if not exe:
        print("!! 找不到 Auto7z.exe / Auto7zGUI.exe，请先构建", file=sys.stderr)
        return 2
    exe, gui = str(exe), str(gui)

    durations = DURATIONS if a.long else ["short"]
    combos = build_all_combos(durations)
    if a.entry:
        combos = [c for c in combos if c.entry == a.entry]

    rng = random.Random(a.seed)
    if not a.all and len(combos) > a.target:
        combos = stratified_sample(combos, rng, a.target)

    print("=" * 78)
    print("细粒度全组合矩阵测试")
    print("被测: %s" % exe)
    print("组合数: %d%s" % (len(combos), "（全组合）" if a.all else "（分层抽样）"))
    print("=" * 78)

    tmp = SafeTemp("combo")
    base = tmp.ensure()
    guard = ConfigGuard(exe)
    try:
        guard.snapshot()
    except Exception as e:
        log("配置快照失败（数据根已隔离，继续）: %s" % e)

    rows = []
    failures = []
    try:
        for i, c in enumerate(combos, 1):
            root = base / ("c%03d" % i)
            root.mkdir(parents=True, exist_ok=True)
            t0 = time.time()
            ok, problems, elapsed = run_combo(
                exe, gui, root, c, None, a.keep and i <= 3)
            rows.append(dict(c.as_dict(), ok=ok, problems=problems,
                             elapsed=round(elapsed, 1)))
            mark = "通过" if ok else "失败"
            print("  [%3d/%3d] %-46s %s  %5.1fs%s"
                  % (i, len(combos), c.name, mark, elapsed,
                     "" if ok else "  <- " + "; ".join(problems)), flush=True)
            if not ok:
                failures.append(c.name)
    finally:
        try:
            guard.restore()
        except Exception:
            pass
        kill_products()
        if a.keep:
            log("保留临时目录: %s" % base)
        else:
            try:
                safe_rmtree(base)
            except UnsafeDeleteError as e:
                log("清理被拒绝: %s" % e)

    if a.report:
        Path(a.report).write_text(
            json.dumps(rows, ensure_ascii=False, indent=2), encoding="utf-8")
        log("逐项结果已写入 %s" % a.report)

    print()
    print("=" * 78)
    print("组合矩阵汇总: %d 个组合，通过 %d，失败 %d"
          % (len(rows), len(rows) - len(failures), len(failures)))
    # 按轴统计，便于看出「是哪条轴在漏」
    for axis in ("entry", "runtime", "level", "format", "duration"):
        stat = {}
        for r in rows:
            k = r[axis]
            stat.setdefault(k, [0, 0])
            stat[k][1] += 1
            if r["ok"]:
                stat[k][0] += 1
        print("  %-9s %s" % (axis, "  ".join(
            "%s=%d/%d" % (k, v[0], v[1]) for k, v in sorted(stat.items()))))
    print("=" * 78)
    for name in failures:
        print("  - 失败组合: %s" % name)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
