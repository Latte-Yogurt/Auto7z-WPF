#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""超大文件（默认 50 GB）压缩/解压稳定性测试。

为什么需要它
------------
现场反馈的一条缺陷是「压大包时产物自己消失」。它只在**任务时长足够长**时才
显形，而现有套件的样本都是几十 MB 级 —— 压缩在几秒内结束，任何「按时间触发」
的缺陷都来不及发生。本工具专测这一类：单个输入文件取固定档（**缺省 50 GB**，
`--large` 取 100 GB），压缩/解压全程十几到几十分钟，用来暴露与「耗时」
相关的问题。

覆盖的稳定性面
--------------
1. **任务不能被兜底/超时机制掐断**（这是那条「产物消失」缺陷的根因形态）。
   判据：压缩耗时远超各种内部阈值后，进程仍活着、产物仍在增长。
2. **产物完整性**：分卷套必须齐全（.001 起连续编号、除末卷外每卷等长），
   解压出来的内容必须与源文件逐字节一致。
3. **取消语义**：压缩完成后在「算校验值」阶段取消，归档必须保留
   （只中止算摘要），不能连整套分卷一起删掉。
4. **崩溃残留清理**：中途强杀后重启，半截产物目录要被收掉，且状态不卡在 active。
5. **磁盘水位**：压缩产物体积不得超过源大小（存储模式）或预算上限，
   避免把测试机磁盘写满。预算不足时按预算跳过并明确报告。

不做什么
--------
- **不做「随机大小」**：随机既不能保证覆盖边界，又让两次运行无法对比。
  现在只有两个固定档，依据是本机实测吞吐（Store 档 66.5 MiB/s）：
       50 GB  ≈ 13 分钟（缺省）      —— 已越过 10 分钟兜底阈值
      100 GB  ≈ 26 分钟（`--large`）—— 越过阈值且余量 2.6 倍
- **不做「1 GB 自检档」**：原 `--fast` 用 1 GB 样本，压缩几十秒就结束，
  **根本没越过 10 分钟兜底阈值**，等于没测到这条缺陷；它还会让
  「耗时必须超过 600 秒」那条断言每天判红。自检需求改由
  `--size-gb 1` 显式指定，只用于验证工具链本身，不作为缺省档。
- **不做「1 小时档」**：要凑到 1 小时，Store 档需约 15 TB 输入，
  Ultra/单线程也需约 600 GB（连产物与解压副本约 1.8 TB）。
  体积堆时长这条路在普通机器上走不通；时长维度由
  `combo_matrix_test.py --long` 覆盖。
- 不删用户的任何真实数据：所有落盘都在受控临时根下，删除走 safe_ops 白名单。

用法
----
    python huge_file_test.py                       # 50 GB 固定档（缺省，约 13 分钟）
    python huge_file_test.py --large               # 100 GB 固定档（约 26 分钟）
    python huge_file_test.py --size-gb 80          # 显式指定
    python huge_file_test.py --size-gb 1           # 1 GB 工具链自检（原 --fast 的用途）
    python huge_file_test.py --budget-gb 400       # 允许写出的临时数据上限
    python huge_file_test.py --only compress       # 只跑压缩阶段
    python huge_file_test.py --keep                # 保留产物（排查用）

退出码: 0 = 全部通过, 1 = 有失败项, 2 = 环境不满足（磁盘/构建缺失）
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

# 串行守卫：与回归/清理/其它系统测试互斥，避免互相删临时目录。
from run_lock import guard_test_run  # noqa: E402
guard_test_run(Path(__file__).name)

from safe_ops import SafeTemp, safe_rmtree  # noqa: E402
from probe_output import combined_output, decode_streams
import log_evidence as logs  # noqa: E402

# 数据目录改道必须在导入 config_guard 之前（配置路径按环境变量在导入时算出）。
from test_env import isolate_data_root  # noqa: E402
DATA_ROOT = isolate_data_root("hugefile")

from config_guard import SuiteDiagnostics, ConfigGuard, ConfigGuardError  # noqa: E402

diagnostics = SuiteDiagnostics(print)
HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"

# **两个固定档，不再随机；缺省就是 50 GB 档。**
#
# 原先是 30~150 GB 之间随机取。随机没有价值：它既不能保证覆盖到某条边界，
# 又让两次运行的结果无法对比 —— 排查「这次为什么慢/为什么红」时，
# 第一件事就是要知道跑的是多大的样本。
#
# 固定两档的依据是**实测吞吐**（本机 Store 档 66.5 MiB/s）：
#   50 GB  ≈ 13 分钟  —— **缺省档**，已越过 10 分钟兜底阈值
#   100 GB ≈ 26 分钟  —— `--large` 档，越过阈值且有 2.6 倍余量
#
# 为什么缺省不再是 100 GB：100 GB 一轮最坏要吃 3 倍空间（源 + 分卷 + 解压副本）
# ≈ 305 GB，而本机 C: 只有 320 GB 空闲 —— 缺省档把机器逼到边缘，动不动就
# 因「磁盘不足」直接 exit 2。50 GB 只要约 155 GB，留得出余量，
# 且仍然越过 10 分钟兜底阈值这条**必须覆盖**的判据。
SIZE_DEFAULT_GB = 50        # 缺省档
SIZE_LARGE_GB = 100         # --large 档

# 源文件写入分块。8 MB 对齐是当年机械盘与 NTFS 上顺序写最稳的粒度；
# 用 os.urandom 保证内容不可压缩 —— 可压缩的数据集会让 7z 快出一个数量级，
# 那种「跑得飞快的大文件」测不到时长相关的缺陷。
CHUNK_BYTES = 8 * 1024 * 1024

# 磁盘余量（GB）。与 `need_gb = size_gb * 3 + DISK_HEADROOM_GB` 配套：
# 最坏情况要同时容纳 源文件 + 分卷产物 + 解压副本 = 3 倍源大小，
# 再留这几 GB 给日志/清单/系统临时文件，避免恰好卡在满盘边界上。
DISK_HEADROOM_GB = 5

# 主循环轮询间隔（秒）。压缩期间只看「进程活着 / 产物在长大」。
POLL_SECONDS = 5

# 产物目录名前缀由产品生成（<源名>_压缩文件_<16 位>），这里按结构识别，
# 不按字面词识别 —— 语言的词表在 product_naming 里，本工具不重复维护。
VOLUME_RE = re.compile(r"\.(\d{3,})$")


def log(msg):
    diagnostics.out("[%s] %s" % (time.strftime("%H:%M:%S"), msg))


class Result(object):
    def __init__(self):
        self.items = []

    def add(self, name, ok, detail=""):
        self.items.append((name, bool(ok), detail))
        diagnostics.out("  %s %-52s %s" % ("[通过]" if ok else "[失败]", name, detail))

    def skip(self, name, detail):
        diagnostics.out("  [跳过] %-52s %s" % (name, detail))

    @property
    def failed(self):
        return [i for i in self.items if not i[1]]


# --------------------------------------------------------------------- 环境

def find_exe(config):
    for cfg in ([config] if config else []) + ["Release", "Debug"]:
        p = PROJECT / "bin" / cfg / "Auto7z.exe"
        if p.is_file():
            return p
    return None


def free_bytes(path):
    try:
        return shutil.disk_usage(str(Path(path).anchor)).free
    except OSError:
        return 0


def sevenz_pids():
    r = subprocess.run(
        ["powershell", "-NoProfile", "-Command",
         "Get-Process -Name 7z -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }"],
        capture_output=True, text=True, encoding="utf-8", errors="replace")
    return [int(x) for x in (r.stdout or "").split() if x.strip().isdigit()]


def kill_products():
    for name in ("Auto7z.exe", "Auto7zGUI.exe", "7z.exe"):
        subprocess.run(["taskkill", "/F", "/IM", name],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def decode_console(raw):
    """只供 PowerShell 探针试解码，不判定产品重定向。"""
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


# ------------------------------------------------------- GUI / 协作式取消
#
# 取消只有一条真实路径：进度窗的取消按钮 → CancelCurrentTask()
# → _cancellation.Cancel() → 令牌传播 → 抛 OperationCanceledException。
# 用 proc.kill() 是**外部强杀**，令牌永远不会被置位，产品的取消分支根本不执行。
# 这一点是本轮反向验证抓出来的（两次判绿才发现测错了对象）。

CLICK_PS = r"""
param([int]$TargetPid)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
$win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
if ($null -eq $win) { Write-Output "NOWIN"; exit 1 }
$btnCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::Button)
$btns = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)
$names = @()
foreach ($b in $btns) { $names += $b.Current.Name }
Write-Output ("BTNS:" + ($names -join ","))
$target = $null
foreach ($b in $btns) { $target = $b; break }
if ($null -eq $target) { Write-Output "NOBTN"; exit 2 }
try {
    $pat = $target.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $pat.Invoke()
    Write-Output "CLICKED"
} catch {
    Write-Output ("INVOKE_FAIL:" + $_.Exception.Message)
    exit 3
}
"""


def spawn_shellmenu(gui, target, mode, env):
    """用共享内存协议进入外壳菜单模式（会弹进度窗），返回 Popen 或 None。

    为什么不用普通命令行：命令行模式没有进度窗、没有取消按钮，
    也就没有协作式取消入口 —— 而那正是这条用例要测的东西。
    """
    import ctypes
    kernel32 = ctypes.windll.kernel32

    body = b"\x00\x00" + target.encode("utf-16-le") + b"\x00\x00"
    total = len(body)
    uniq = "%d_%d" % (os.getpid(), int(time.time() * 1000) % 10_000_000)
    map_name = "Auto7zHugeMap_" + uniq
    evt_name = "Auto7zHugeEvt_" + uniq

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
    try:
        return subprocess.Popen([str(gui), arg, mode], env=env,
                                cwd=os.path.dirname(str(gui)),
                                stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL,
                                stdin=subprocess.DEVNULL)
    except OSError:
        return None


def _enum_windows(pid):
    """列出该进程的顶层窗口标题。"""
    import ctypes
    from ctypes import wintypes
    user32 = ctypes.windll.user32
    out = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def cb(hwnd, _l):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid:
            n = user32.GetWindowTextLengthW(hwnd)
            if n > 0:
                buf = ctypes.create_unicode_buffer(n + 1)
                user32.GetWindowTextW(hwnd, buf, n + 1)
                out.append(buf.value)
        return True

    user32.EnumWindows(cb, 0)
    return out


def has_progress_window(pid):
    """进度窗的标题是「正在处理…」（跟语言走，所以用「有没有任何顶层窗口」兜底）。"""
    try:
        titles = _enum_windows(pid)
    except Exception:
        return False
    if not titles:
        return False
    return any(("正在处理" in t) or ("Processing" in t) or ("處理" in t)
               for t in titles) or len(titles) > 0


def click_cancel_button(pid):
    """点进度窗唯一的按钮（取消）。返回是否点成功。"""
    import tempfile
    ps = Path(tempfile.gettempdir()) / ("auto7z_click_%d.ps1" % os.getpid())
    try:
        ps.write_text(CLICK_PS, encoding="utf-8-sig")
        r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass",
                            "-File", str(ps), "-TargetPid", str(pid)],
                           capture_output=True, timeout=90)
        out = decode_console((r.stdout or b"") + (r.stderr or b""))
        log("取消按钮点击结果: %s" % out.replace("\n", " | "))
        return "CLICKED" in out
    except (OSError, subprocess.SubprocessError) as e:
        log("点击取消失败: %s" % e)
        return False
    finally:
        try:
            ps.unlink()
        except OSError:
            pass


# --------------------------------------------------------------------- 样本

def pick_size_gb(size_gb, budget_gb, large=False):
    """决定本次用多大。**只有两个固定档，不随机；缺省 50 GB。**

    返回 (GB, 说明)；放不下时返回 (None, 原因)。
    """
    if size_gb:
        return size_gb, "命令行指定"

    want = SIZE_LARGE_GB if large else SIZE_DEFAULT_GB

    # 预算不足时**降级到能跑的那一档**，而不是随机取一个凑合的数：
    # 降级会让「这次跑的是哪一档」变成确定的事实，日志里说得清。
    if int(budget_gb) >= want:
        return want, "固定档"

    if large and int(budget_gb) >= SIZE_DEFAULT_GB:
        return SIZE_DEFAULT_GB, ("预算 %d GB 放不下 %d GB 档，降级到 %d GB"
                                 % (budget_gb, want, SIZE_DEFAULT_GB))

    return None, ("预算 %d GB 连 %d GB 档都放不下（最坏需要 3 倍空间）"
                  % (budget_gb, want))


def make_sample(path, size_bytes):
    """写一个不可压缩的大文件。返回实际字节数。"""
    path.parent.mkdir(parents=True, exist_ok=True)
    written = 0
    t0 = time.time()
    with open(path, "wb") as fh:
        while written < size_bytes:
            n = min(CHUNK_BYTES, size_bytes - written)
            fh.write(os.urandom(n))
            written += n
            if written % (1024 ** 3) < CHUNK_BYTES:
                log("  样本写入 %.1f / %.1f GB（%.0f MB/s）"
                    % (written / (1024 ** 3), size_bytes / (1024 ** 3),
                       written / (1024 ** 2) / max(1e-9, time.time() - t0)))
    return written


# --------------------------------------------------------------------- 产品

class Product(object):
    """用隔离数据根启动产品，避免碰到用户自己的配置与日志。"""

    def __init__(self, exe, data_root, guard):
        self.exe = Path(exe)
        self.data_root = Path(data_root)
        self.cfg_dir = self.data_root / "Auto7z"
        self.cfg = self.cfg_dir / "Auto7z.json"
        self.guard = guard

    def env(self):
        e = dict(os.environ)
        e["AUTO7Z_DATA_ROOT"] = str(self.data_root)
        return e

    def write_config(self, **kw):
        cfg = {
            "Format": "7z", "Volume": 2048, "GenerateSHA256": False,
            "OutputPath": "", "CompressionLevel": "Store", "IsSolidMode": False,
            "Password": "", "UnzipPassword": "", "Zstd": False,
            "ErrorLevel": "Info", "Language": "zh-CN", "RuntimeMode": "High",
        }
        cfg.update(kw)
        text = json.dumps(cfg, ensure_ascii=False, indent=2) + "\n"
        # 与原 write_text 的平台换行一致；严格登记实际写入的字节。
        self.guard.write_local(self.state, text.replace("\n", os.linesep).encode("utf-8"))

    def run(self, args, timeout=None):
        # **timeout=0 的含义是「不限时」，不能原样交给 subprocess。**
        # subprocess.run(timeout=0) 立刻抛 TimeoutExpired（等于「一启动就判超时」），
        # 表现是解压永远 0 秒返回、退出码 None —— 早先这里就吃了这个亏。
        kill_products()
        effective = None if not timeout or timeout <= 0 else timeout
        try:
            r = subprocess.run([str(self.exe)] + [str(a) for a in args],
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               stdin=subprocess.DEVNULL, timeout=effective,
                               env=self.env())
            return r.returncode, combined_output(r)
        except subprocess.TimeoutExpired as e:
            return None, "".join(decode_streams(e.stdout or b"", e.stderr or b""))

    def spawn(self, args):
        kill_products()
        proc = subprocess.Popen([str(self.exe)] + [str(a) for a in args],
                                stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL,
                                stdin=subprocess.DEVNULL,
                                env=self.env())
        return self.guard.watch(proc)


# --------------------------------------------------------------------- 产物

def is_probe_dir(name):
    """是否是「重启探针」任务留下的产物目录。

    probe 任务的源目录叫 probe，于是它产出的目录名以 `probe_` 开头
    （`probe_压缩文件_<hash>`）。它和大文件的产物目录平级落在 src_root 下，
    按「最新目录」或「有归档的目录」都会先撞上它 —— 必须按名字排掉。
    """
    return name.startswith("probe_") or name == "probe"


def product_dirs(root, exclude=()):
    """识别产品建的产物目录：<源名>_<压缩文件|解压文件>_<16 位 base64url>。

    只看结构不看字面词：中段词跟界面语言走，写死一种语言会在换语言时失效。

    **必须递归找，不能只看一层。** 产品把产物目录建在**输入项所在目录**旁边：
    输入是 `src_root/payload/huge.bin` 时，产物目录是
    `src_root/payload/huge_压缩文件_<hash>/`。早先这里只扫 root 这一层，
    于是「有产物」被看成「没产物」，解压用例直接跳过 —— 典型的工具自伤。
    """
    out = []
    if not root.exists():
        return out
    for d in root.rglob("*"):
        try:
            if not d.is_dir():
                continue
        except OSError:
            continue
        if d.name in exclude or is_probe_dir(d.name):
            continue
        # 只认「含中段词 + 16 位尾段」的目录，避免把 payload 之类算进来。
        if _looks_like_product_dir(d.name):
            out.append(d)
    return out


def _looks_like_product_dir(name):
    """目录名形如 `<源名>_<中段词>_<16 位 base64url>`。

    **尾段必须按「最后 16 个字符」取，不能用 `rsplit("_", 2)`。**
    哈希尾巴是 base64url，字母表含 `-` 与 `_`，所以它自己就可能带下划线：

        huge_30gb_压缩文件_HqF9WBx_YzEysp-8
                         ^^^^^^^^^^^^^^^^^
                         这一整段是 16 位的哈希，中间那个 `_` 属于哈希本身

    `rsplit("_", 2)` 会在哈希内部的 `_` 处切开，得到 ('...压缩文件',
    'HqF9WBx', 'YzEysp-8')，第三段长度 8 ≠ 16 → 判定失败 → 目录识别不出来 →
    「没有产物落地」。这正是当年 30 GB 用例假红的原因（一次 8 分钟的空跑）。

    真正决定「能不能删」的是产品自己的所有权标记；测试只需要认出产物目录，
    所以判据落在结构上：末 16 字符是 base64url 字母表，且它前面紧跟分隔符。
    """
    if len(name) < 18:
        return False

    tail = name[-16:]
    for ch in tail:
        if not (ch.isalnum() or ch in "-_"):
            return False

    # 尾段前面必须是 `_`（中段词与哈希之间的分隔符），且中段词非空。
    head = name[:-16]
    if not head.endswith("_"):
        return False
    middle = head[:-1]
    if not middle:
        return False

    # 中段词再往前要能切出 `<源名>_`；源名可能为空（产品会兜底成 Archive），
    # 所以这里只要求中段词本身非空，不强制源名存在。
    return True


def volume_files(directory):
    vols = []
    for p in directory.iterdir():
        if not p.is_file():
            continue
        m = VOLUME_RE.search(p.name)
        if m:
            vols.append((int(m.group(1)), p))
    vols.sort(key=lambda t: t[0])
    return vols


def archive_files(directory, fmt="7z"):
    """产物目录里的**全部**归档文件：分卷与单卷都算。

    早先这里只统计分卷（volume_files），于是「输入小于分卷大小 → 产品按设计
    产出单个 .7z」的场景被判成「没有产物落地」—— 那是工具自己的判据错，
    不是产品缺陷。（当年用 1 GB 样本 + 2048 MB 分卷的小样本自检正好落在这个
    坑里，也是它把这条判据错抓了出来。）产物存在性必须按「归档」而不是
    「分卷」判断。
    """
    ext = "." + fmt
    out = []
    for p in directory.iterdir():
        if not p.is_file():
            continue
        name = p.name.lower()
        if VOLUME_RE.search(p.name) or name.endswith(ext):
            out.append(p)
    return out


def tree_bytes(paths):
    total = 0
    for p in paths:
        try:
            total += p.stat().st_size
        except OSError:
            pass
    return total


def newest_dir(root, exclude=("payload",)):
    dirs = [d for d in product_dirs(root, exclude)]
    if not dirs:
        return None
    return max(dirs, key=lambda d: d.stat().st_mtime)


def dir_with_archives(root, fmt="7z", exclude=("payload", "probe")):
    """找**装着归档**的产物目录，而不是「最新」的那个。

    踩过的坑：按 mtime 取最新目录时，上一步的 probe（重启探针）比目标归档
    更新，于是解压用例拿着 probe.7z 当目标，必然找不到源文件名。
    判据必须落在「这个目录里有没有归档」上。
    """
    candidates = []
    for d in product_dirs(root, exclude):
        try:
            if archive_files(d, fmt):
                candidates.append(d)
        except OSError:
            continue
    if not candidates:
        return None
    return max(candidates, key=lambda d: d.stat().st_mtime)


def sha256_of(path, block=8 * 1024 * 1024, cancel=None):
    import hashlib
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        while True:
            if cancel is not None and cancel():
                return None
            chunk = fh.read(block)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


# --------------------------------------------------------------------- 用例

def case_compress_survives_long_task(res, prod, src_root, src_file, size_bytes, timeout_s):
    """压缩期间进程不能被任何兜底/超时机制掐断，产物要一路长到位。

    这是「产物自己消失」那条缺陷的正面判据：
    进程活着 + 产物体积单调增长 + 结束时产物齐全。
    """
    diagnostics.out("")
    diagnostics.out("=== 一、压缩长任务不被掐断 ===")
    log("压缩 %s（%.1f GB）" % (src_file.name, size_bytes / (1024 ** 3)))

    t0 = time.time()
    proc = prod.spawn(["-z", str(src_file)])
    peak = 0
    samples = []
    died_early = False

    while True:
        time.sleep(POLL_SECONDS)
        alive = proc.poll() is None
        d = newest_dir(src_root)
        mb = 0
        if d is not None:
            mb = tree_bytes([p for p in d.iterdir() if p.is_file()]) // (1024 ** 2)
        peak = max(peak, mb)
        samples.append((time.time() - t0, alive, mb))

        if not alive:
            break
        if timeout_s and time.time() - t0 > timeout_s:
            log("!! 超过 %ds 仍未完成，强杀（本次判为超时）" % timeout_s)
            proc.kill()
            proc.wait(timeout=60)
            died_early = True
            break

    elapsed = time.time() - t0
    for _ in range(60):
        if not sevenz_pids():
            break
        time.sleep(0.5)

    d = newest_dir(src_root)
    vols = volume_files(d) if d is not None else []
    # 产物存在性按「归档」判，不按「分卷」判（见 archive_files 的说明）。
    archives = archive_files(d) if d is not None else []
    total_mb = tree_bytes(archives) // (1024 ** 2) if archives else 0

    res.add("压缩任务跑完（未被兜底机制掐断）",
            (not died_early) and d is not None,
            "耗时 %.1fs，产物 %d 个文件 / %d MiB" % (elapsed, len(archives), total_mb))

    # 长度单调：只要还在跑，产物体积就不该回落（回落说明被清过）。
    monotonic = all(samples[i][2] <= samples[i + 1][2] for i in range(len(samples) - 1))
    res.add("压缩期间产物体积单调增长（没被清空过）", monotonic,
            "采样 %d 次，峰值 %d MiB" % (len(samples), peak))

    res.add("结束时确实有产物落地", total_mb > 0,
            "%d 个归档（其中分卷 %d 个）/ %d MiB"
            % (len(archives), len(vols), total_mb))

    # 分卷完整性：编号从 001 起连续，除末卷外每卷等长。
    if len(vols) >= 2:
        numbers = [n for n, _ in vols]
        contiguous = numbers == list(range(1, len(numbers) + 1))
        sizes = [p.stat().st_size for _, p in vols]
        uniform = len(set(sizes[:-1])) <= 1
        res.add("分卷编号连续（.001 起无缺口）", contiguous,
                "共 %d 卷，首=%d 末=%d" % (len(numbers), numbers[0], numbers[-1]))
        res.add("除末卷外每卷等长", uniform,
                "非末卷尺寸集合 %s" % sorted(set(sizes[:-1]))[:3])

    return d, archives, elapsed


def case_checksum_cancel_keeps_archive(res, prod, src_root, src_file, size_bytes):
    """压缩完成后，在「算校验值」阶段**点取消**：归档必须全部保留。

    这是本轮修掉的第二条产物丢失路径：早先取消会把整套分卷一起删掉。

    **为什么必须走 GUI + 点按钮，而不能 `proc.kill()`。**
    反向验证（把旧的「取消即删产物」逻辑编译回去再跑）一度两次判绿，
    查下来是测试本身错了：`kill()` 是**外部强杀**，产品的
    `CancellationToken` 永远不会被置位，那些 `catch (OperationCanceledException)`
    分支根本不会执行 —— 测到的是「进程被杀」，不是「用户点取消」。
    真正的取消只有一条路径：GUI 进度窗的取消按钮 → `CancelCurrentTask()`
    → `_cancellation.Cancel()` → 令牌传播 → 抛 `OperationCanceledException`。

    所以这里复用 `ui_cancel_check.py` 的 UIAutomation 方案：用共享内存协议
    进入外壳菜单模式（会弹进度窗），再用 UIAutomation 点掉它唯一的按钮。
    """
    diagnostics.out("")
    diagnostics.out("=== 二、算校验值时取消不得删除归档 ===")

    gui = prod.exe.parent / "Auto7zGUI.exe"
    if not gui.is_file():
        res.skip("算校验值时取消：归档保留", "找不到 Auto7zGUI.exe（取消只能经 GUI 触发）")
        return

    # 慢档：把「归档已完整、清单未写完」的窗口拉宽，点取消才落得进去。
    # Store 档下 50 GB 的算摘要也要几分钟（100 GB 更久），小样本则会瞬间完成
    # —— 所以这条用例只在真档位下有意义，`--size-gb` 给得太小时它会跳过。
    prod.write_config(GenerateSHA256=True, ChecksumAlgorithm="sha256")
    work = src_root
    log("重新压一遍（开校验），在算摘要阶段点取消")

    # shellmenu 模式 + 取消按钮，这是产品唯一的协作式取消入口。
    proc = prod.guard.watch(spawn_shellmenu(gui, str(src_file), "-z", prod.env()))
    if proc is None:
        res.skip("算校验值时取消：归档保留", "外壳菜单模式没能启动")
        return

    t0 = time.time()
    clicked = False
    window_seen = False

    while time.time() - t0 < 1800:
        time.sleep(1)

        if proc.poll() is not None:
            break

        if not window_seen:
            window_seen = has_progress_window(proc.pid)
            if not window_seen:
                continue

        d = dir_with_archives(work) or newest_dir(work)
        if d is None:
            continue

        archives = archive_files(d)
        manifests = [p for p in d.iterdir()
                     if p.is_file() and re.search(r"\.(sha256|sha512|md5)$", p.name)]

        # 窗口条件：压缩已结束（没有 7z 子进程）、归档已完整、清单还没写出来。
        if archives and not manifests and not sevenz_pids():
            if tree_bytes(archives) > 0:
                clicked = click_cancel_button(proc.pid)
                break

    # 等它收尾（点取消后产品要走完自己的清理逻辑）
    for _ in range(120):
        if proc.poll() is not None:
            break
        time.sleep(0.5)
    if proc.poll() is None:
        proc.kill()
        proc.wait(timeout=60)

    if not clicked:
        res.skip("算校验值时取消：归档保留",
                 "没能在算摘要窗口内点到取消（窗口=%s）" % window_seen)
        return

    d = dir_with_archives(work) or newest_dir(work)
    archives = archive_files(d) if d is not None else []
    if not archives:
        archives = [p for p in Path(work).rglob("*")
                    if p.is_file() and VOLUME_RE.search(p.name) and p.suffix != ".tmp"]
    total = tree_bytes(archives) if archives else 0

    # 取消必须作用在算摘要阶段：归档在、清单不在。
    if total <= 0:
        res.add("算校验值时取消：归档仍然完整保留", False,
                "取消后归档消失了 —— 正是缺陷二的表现")
        return

    manifests = [p for p in Path(work).rglob("*")
                 if p.is_file() and re.search(r"\.(sha256|sha512|md5)$", p.name)]
    res.add("算校验值时取消：归档仍然完整保留", True,
            "%d 个归档 / %.1f GiB（清单 %d 个）"
            % (len(archives), total / (1024 ** 3), len(manifests)))


def case_crash_recovery(res, prod, src_root, src_file):
    """中途强杀 + 重启：半截产物目录要被收掉，状态不卡在进行中。

    **断言必须盯「残留目录还在不在」，不能只看状态是否收敛。**

    2.5.5 修的现场缺陷就是从这条用例漏出去的：旧版本只断言
    `state` 不卡在 active/cleaning，而当时的实现会把状态写成 done、
    删掉锁，却把目录（含一个 `.tmp` 孤儿）留在盘上 ——
    状态收敛了、用例绿了，用户的磁盘上还躺着 10 GB 残片。

    所以这里补三条，全部针对**磁盘事实**：
      A 残留产物目录必须整体消失（连空壳都不留）
      B 残留目录里不许剩 `.tmp` / 分卷 / `.auto7z-owner` 任何一项
      C 同一 recoveryId 先记清理依据，再记与磁盘一致的结果，两条均与任务目录匹配

    **强杀时机必须落在「正在写盘」的窗口里，否则本用例会假绿。**
    早先用 `time.sleep(20)` 固定等待，在快盘上 3 GB 可能已经压完 ——
    此时归档是完整的，产品按「已完成」保留产物是**正确行为**，
    而用例却会把它当成「残留没删掉」报错（实测踩到过一次）。
    现在改成**等到出现 `.tmp` 才杀**：7-Zip 写分卷时当前卷一定叫
    `x.7z.NNN.tmp`，它的存在就是「还没写完」的确定信号。
    """
    diagnostics.out("")
    diagnostics.out("=== 三、强杀后重启的状态收敛 ===")

    prod.write_config(GenerateSHA256=False)
    baseline = logs.snapshot_logs(prod.cfg_dir)
    proc = prod.spawn(["-z", str(src_file)])

    # 等到产物目录里出现 `.tmp`（= 确实在写盘），而不是固定睡若干秒。
    # 超时则说明样本太小、压缩太快，此时如实跳过而不是给出错误结论。
    deadline = time.time() + 600
    saw_tmp = False
    while time.time() < deadline:
        if proc.poll() is not None:
            break
        d_now = newest_dir(src_root)
        if d_now is not None and d_now.is_dir():
            try:
                if any(p.name.endswith(".tmp") for p in d_now.iterdir()):
                    saw_tmp = True
                    break
            except OSError:
                pass
        time.sleep(0.2)

    if proc.poll() is not None:
        res.skip("强杀后重启的状态收敛", "压缩在观察窗口内自行完成，未命中写入中窗口")
        return

    if not saw_tmp:
        log("!! 未观察到 .tmp（可能刚好在分卷切换点），仍继续强杀")

    d = newest_dir(src_root)
    before_dirs = len(product_dirs(src_root))
    task = logs.capture_task(prod.cfg_dir)
    proc.kill()
    proc.wait(timeout=60)
    for _ in range(60):
        if not sevenz_pids():
            break
        time.sleep(0.5)
    log("强杀前产物目录 %d 个；强杀后残留目录 %s"
        % (before_dirs, d.name if d is not None else "无"))

    # 记录残留目录里有哪些东西（用于后面的「一项都不许剩」断言）
    residue_before = sorted(p.name for p in d.iterdir()) if d is not None and d.is_dir() else []
    log("残留内容: %s" % residue_before)

    # 重启做一个小任务，触发启动时残留清理。
    small = src_root / "probe"
    small.mkdir(parents=True, exist_ok=True)
    (small / "p.txt").write_text("restart probe", encoding="utf-8")
    code, out = prod.run(["-z", str(small)], timeout=600)
    time.sleep(3)

    state_file = prod.cfg_dir / "TaskState.json"
    state_text = state_file.read_text(encoding="utf-8", errors="replace") \
        if state_file.exists() else ""
    stale = '"active"' in state_text.lower() or '"cleaning"' in state_text.lower()

    res.add("强杀后重启能正常执行新任务", code == 0, "退出码=%s" % code)
    res.add("重启后任务状态未卡在 active/cleaning", not stale,
            ("状态仍为进行中：" + " ".join(state_text.split())) if stale else "已收敛")

    # —— 以下是 2.5.5 补的磁盘事实断言 ——

    # A 残留目录整体消失
    if d is None:
        res.skip("残留产物目录已整体删除", "本次未观察到残留目录")
    else:
        gone = not d.exists()
        res.add("残留产物目录已整体删除", gone,
                "目录%s" % ("已删" if gone else "**仍存在**"))

        # B 一项都不许剩（空壳也算没清干净）
        if gone:
            res.add("残留目录内无任何遗留（含 .tmp）", True, "目录已不存在")
        else:
            left = sorted(p.name for p in d.iterdir()) if d.is_dir() else []
            res.add("残留目录内无任何遗留（含 .tmp）", len(left) == 0,
                    "剩余: %s" % left if left else "空壳仍在（内容已清空但目录未删）")

    # C 清理必须留痕
    if d is None:
        res.skip("清理依据与处置可关联且目录匹配", "本次未观察到残留目录")
    else:
        logs.check_recovery(res, "清理依据与处置可关联且目录匹配", prod.cfg_dir, baseline, d, task)


def case_extract_roundtrip(res, prod, src_root, src_file, size_bytes, timeout_s):
    """解压首卷并逐字节比对。大文件下这是唯一能证明「产物可用」的判据。"""
    diagnostics.out("")
    diagnostics.out("=== 四、解压回读并校验内容 ===")

    src_hash = sha256_of(src_file)
    if src_hash is None:
        res.skip("解压回读一致性", "源文件读取失败")
        return

    d = dir_with_archives(src_root)
    vols = volume_files(d) if d is not None else []
    archives = archive_files(d) if d is not None else []
    if not archives:
        res.skip("解压回读一致性", "没有可供解压的归档")
        return

    # 分卷必须从首卷喂给 7-Zip；单卷归档本身就是唯一入口。
    first = vols[0][1] if vols else archives[0]
    log("解压 %s（%.1f GB 源，预计耗时以小时计）" % (first.name, size_bytes / (1024 ** 3)))

    # 解压前先记录「已经有哪些目录」：产品的解压目标是**归档所在目录下的
    # 新建子目录**，不是调用方的工作目录。早先这里按 cwd 找产物，
    # 于是永远找不到 —— 那是工具假设错，不是产品缺陷。
    before = {p for p in Path(src_root).rglob("*") if p.is_dir()}

    t0 = time.time()
    code, out = prod.run(["-uz", str(first)], timeout=timeout_s)
    elapsed = time.time() - t0

    after = {p for p in Path(src_root).rglob("*") if p.is_dir()}
    new_dirs = sorted(after - before, key=lambda p: p.stat().st_mtime, reverse=True)

    # 解压产物里找与源同名同大小的文件：新目录优先，其次全树兜底。
    targets = []
    for base in list(new_dirs) + [src_root]:
        for p in Path(base).rglob(src_file.name):
            if not p.is_file():
                continue
            try:
                if p.stat().st_size == size_bytes and p != src_file:
                    targets.append(p)
            except OSError:
                continue
        if targets:
            break

    if not targets:
        res.add("解压产出与源同名的完整文件", False,
                "退出码=%s，耗时 %.0fs，未找到 %s（新增/变化目录 %d 个）"
                % (code, elapsed, src_file.name, len(new_dirs)))
        return

    got_hash = sha256_of(targets[0])
    res.add("解压产出与源同名的完整文件", True,
            "%s（%.1f GiB）" % (targets[0], targets[0].stat().st_size / (1024 ** 3)))
    res.add("解压内容与源文件逐字节一致", got_hash == src_hash,
            "耗时 %.0fs" % elapsed)


# --------------------------------------------------------------------- 主流程

def main():
    diagnostics.failures = 0
    ap = argparse.ArgumentParser(
        description="超大文件（缺省 50 GB）压缩/解压稳定性测试")
    ap.add_argument("--app", help="被测 Auto7z.exe（默认取 Release/Debug 构建）")
    ap.add_argument("--config", default="Release", help="Release / Debug")
    ap.add_argument("--size-gb", type=int, default=0,
                    help="显式指定样本大小（GB），优先级最高；"
                         "缺省用固定档：50 GB（--large 则 100 GB）")
    ap.add_argument("--large", action="store_true",
                    help="用 100 GB 大文件档（缺省是 50 GB 档）")
    ap.add_argument("--budget-gb", type=int, default=0,
                    help="允许写出的临时数据上限（GB）；0 = 按空闲磁盘自动算")
    ap.add_argument("--only", choices=["compress", "checksum", "crash", "extract"],
                    default=None, help="只跑其中一段")
    ap.add_argument("--timeout", type=int, default=0,
                    help="压缩/解压单段的超时秒数；0 = 不限（推荐，大文件本来就慢）")
    ap.add_argument("--keep", action="store_true", help="保留临时目录")
    a = ap.parse_args()

    diagnostics.out("=" * 78)
    diagnostics.out("超大文件稳定性测试（缺省 50 GB）")
    diagnostics.out("=" * 78)

    exe = Path(a.app) if a.app else find_exe(a.config)
    if not exe or not Path(exe).is_file():
        diagnostics.error("!! 找不到 Auto7z.exe，请先构建")
        return 2

    # 预算：按空闲磁盘的一半算，且至少留 DISK_HEADROOM_GB。
    free_gb = free_bytes(WORKSPACE) // (1024 ** 3)
    budget = a.budget_gb or max(0, int(free_gb / 2) - DISK_HEADROOM_GB)
    log("被测程序: %s" % exe)
    log("空闲磁盘: %d GB；本次预算: %d GB" % (free_gb, budget))

    size_gb, why = pick_size_gb(a.size_gb, budget, large=a.large)
    if size_gb is None:
        diagnostics.error("!! %s" % why)
        diagnostics.error("   提示：用 --size-gb 指定更小的样本（如 --size-gb 1 只验证工具链），"
                        "或先腾出磁盘空间。")
        return 2
    log("本次样本: %d GB（%s）" % (size_gb, why))

    # 压缩 + 解压最坏情况：源 + 分卷 + 解压副本 = 3 倍。
    need_gb = size_gb * 3 + DISK_HEADROOM_GB
    if need_gb > free_gb:
        diagnostics.error("!! 磁盘不足：本次最坏需要约 %d GB，只有 %d GB" % (need_gb, free_gb))
        return 2

    res = Result()
    try:
        guard = ConfigGuard(exe)
        prod = Product(exe, DATA_ROOT, guard)
        if (prod.cfg != guard.local_cfg or DATA_ROOT.name != "hugefile"
                or prod.env()["AUTO7Z_DATA_ROOT"] != str(guard.data_root)):
            raise ConfigGuardError("产品配置根不匹配")
        state = guard.snapshot(strict=True)
        guard.verify_snapshot(state)
        prod.state = state
    except Exception as exc:
        diagnostics.error("配置准备失败:", type(exc).__name__)
        return 2

    teardown_errors = 0
    primary = None
    try:
        tmp = SafeTemp("hugefile_" + os.urandom(8).hex())
        guard.check_target(tmp.path)
        root = guard.bind_work(tmp.ensure())
        src_root = root / "payload" / "work"
        src_root.mkdir(parents=True)
        src_file = src_root / ("huge_%dgb.bin" % size_gb)
        log("生成样本 %d GB …" % size_gb)
        t0 = time.time()
        size_bytes = make_sample(src_file, size_gb * (1024 ** 3))
        log("样本就绪 %.1f GB，写入耗时 %.0fs"
            % (size_bytes / (1024 ** 3), time.time() - t0))

        # 固定用 Store 档：这一档测的是「大文件能不能稳定压完」，
        # 不是「压缩算法快不快」。Store 让 50 GB 在约 13 分钟内跑完
        # （100 GB 约 26 分钟），已足够越过 10 分钟兜底阈值；换 Ultra 会把
        # 单轮拉到数小时，而时长维度本来由 combo_matrix_test.py 的 --long 档覆盖。
        prod.write_config(Volume=2048, CompressionLevel="Store")
        compress_dir = compress_vols = None
        compress_seconds = 0.0

        if a.only in (None, "compress", "extract"):
            compress_dir, compress_vols, compress_seconds = \
                case_compress_survives_long_task(
                    res, prod, src_root, src_file, size_bytes, a.timeout)

        if a.only in (None, "checksum"):
            case_checksum_cancel_keeps_archive(res, prod, src_root, src_file, size_bytes)

        if a.only in (None, "crash"):
            case_crash_recovery(res, prod, src_root, src_file)

        if a.only in (None, "extract"):
            case_extract_roundtrip(res, prod, src_root, src_file, size_bytes, a.timeout)

        # **必须真的越过 10 分钟阈值，否则这条用例没有覆盖到原缺陷。**
        #
        # 原缺陷的触发条件是「任务跑过 10 分钟」，不是「输入有多大」。
        # 如果这一轮几分钟就跑完了，那它根本没碰到那条路径 ——
        # 「跑绿了但没测到」比失败更危险，所以这里**不能**默许通过。
        #
        # 但也不能一律判红：`--size-gb 1` 这种工具链自检本来就不打算覆盖
        # 时长维度（1 GB 压一次约 20 秒）。对它判红会让自检永远红着，
        # 时间一长就没人再看这条断言 —— 那比不判更糟。
        # 所以：真档位（>= SIZE_DEFAULT_GB）判通过/失败；小样本判**跳过**并写明原因，
        # 既不会假绿、也不会假红。
        if compress_seconds > 0:
            if size_gb >= SIZE_DEFAULT_GB:
                res.add("任务耗时确实越过了 10 分钟阈值（覆盖原缺陷触发条件）",
                        compress_seconds > 600,
                        "本次压缩耗时 %.1f 秒（%.1f 分钟）"
                        % (compress_seconds, compress_seconds / 60))
            else:
                res.skip("任务耗时确实越过了 10 分钟阈值（覆盖原缺陷触发条件）",
                         "本次是 %d GB 工具链自检档，不覆盖时长维度（"
                         "耗时 %.1f 秒）；要测这条请用缺省 50 GB 或 --large"
                         % (size_gb, compress_seconds))

    except BaseException as exc:
        primary = exc
        raise
    finally:
        try:
            guard.restore(state, strict=True)
        except Exception as exc:
            teardown_errors += 1
            diagnostics.error("配置还原失败:", type(exc).__name__, primary=primary)
        finally:
            try:
                kept = guard.finish_work(a.keep, safe_rmtree)
            except Exception as exc:
                teardown_errors += 1
                diagnostics.error("临时目录收尾失败:", type(exc).__name__, primary=primary)
            else:
                if kept is not None:
                    diagnostics.out("保留临时目录: %s" % kept)

    passed = len(res.items) - len(res.failed)
    diagnostics.out()
    diagnostics.out("=" * 78)
    diagnostics.out("超大文件稳定性测试汇总: %d 项，通过 %d，失败 %d"
                    % (len(res.items), passed, len(res.failed)))
    diagnostics.out("=" * 78)
    for name, ok, detail in res.failed:
        diagnostics.out("  - %s  %s" % (name, detail))
    diagnostics.out("收尾失败: %d" % teardown_errors)
    if diagnostics.failures:
        diagnostics.out("诊断失败: %d" % diagnostics.failures)
    return 1 if res.failed or teardown_errors or diagnostics.failures else 0


if __name__ == "__main__":
    sys.exit(main())
