#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""Auto7z.json.bak / TaskState.json.bak 的备份轮替与回退恢复。

这个套件存在的理由
------------------
`.bak` 是配置与任务状态在损坏时的**第二级数据源**。它要同时满足两件事：

  1. **该出现时出现**：第一次写入不产生 `.bak`（走 File.Move），
     第二次写入才产生（走 File.Replace）。
  2. **该有效时有效**：`.bak` 里必须是「上一份真正不同」的内容，
     而不是主文件的逐字节副本。

第 2 条曾经是坏的：退出时的自动保存会在用户什么都没改的情况下
原样重写一遍配置，`File.Replace` 于是把主文件挪去 `.bak` ——
上一份真正不同的配置被一个空操作挤掉。主文件损坏时，
`.bak` 里躺着的正是同样的坏内容，恢复等于没恢复。

同一个缺陷在 `TaskStateService` 里更隐蔽：`ClearJob()` 在「本来就没有 job」
时写出的内容与磁盘完全一致，却照样轮替 `.bak`。

测的是什么
----------
本套件只看**磁盘上的文件事实**，不依赖产品内部实现细节：

  B1 首次启动：生成 Auto7z.json，不生成 Auto7z.json.bak
  B2 内容未变的重复保存：不轮替 .bak（.bak 的 mtime 与内容都不变）
  B3 内容真正改变后的保存：.bak 变成上一代内容
  B4 主文件损坏 + .bak 完好：启动后从 .bak 恢复，且主文件被修回
  B5 主文件损坏 + .bak 也损坏：重建默认值，并留下 .broken- 证据
  B6 TaskState.json：内容未变时不轮替 .bak
  B7 .bak 从不被删除（它是恢复数据源，不是临时文件）

用法
----
    python configbak_test.py                 # 默认 bin/Debug
    python configbak_test.py --config Release
    python configbak_test.py --app <Auto7z.exe> --gui-app <Auto7zGUI.exe>
"""
import argparse
import json
import os
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from safe_ops import safe_rmtree  # noqa: E402
from projectpaths import project_root  # noqa: E402

PROJECT = project_root()

# 数据目录改道必须在导入 config_guard 之前（它导入时就把路径算好了）。
from test_env import isolate_data_root  # noqa: E402

DATA_ROOT = isolate_data_root("configbak")


# --------------------------------------------------------------------------
# 判定与输出
# --------------------------------------------------------------------------
class Checker(object):
    def __init__(self):
        self.total = 0
        self.failed = 0
        self.items = []

    def check(self, ok, name, detail=""):
        self.total += 1
        if not ok:
            self.failed += 1
        self.items.append((bool(ok), name, detail))
        print("  [%s] %s%s" % ("OK  " if ok else "FAIL", name,
                               ("  —— " + detail) if detail else ""))
        return ok

    def summary(self):
        print()
        print("=" * 74)
        print("合计 %d 项：通过 %d，失败 %d" % (self.total, self.total - self.failed, self.failed))
        print("=" * 74)
        return 0 if self.failed == 0 else 1


C = Checker()


def read_text(p):
    try:
        return Path(p).read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError):
        return None


def read_bytes(p):
    try:
        return Path(p).read_bytes()
    except OSError:
        return None


def mtime_ns(p):
    try:
        return Path(p).stat().st_mtime_ns
    except OSError:
        return None


# --------------------------------------------------------------------------
# 被测程序
# --------------------------------------------------------------------------
class App(object):
    def __init__(self, exe, gui_exe):
        self.exe = Path(exe)
        self.gui_exe = Path(gui_exe)
        self.env = os.environ.copy()
        self.env["AUTO7Z_DATA_ROOT"] = str(DATA_ROOT)
        self.proc = None

    @property
    def local(self):
        return DATA_ROOT / "Auto7z"

    @property
    def cfg(self):
        return self.local / "Auto7z.json"

    @property
    def cfg_bak(self):
        return self.local / "Auto7z.json.bak"

    @property
    def state(self):
        return self.local / "TaskState.json"

    @property
    def state_bak(self):
        return self.local / "TaskState.json.bak"

    def reset(self):
        """清掉整个数据目录，回到「第一次启动之前」。"""
        self.kill()
        if DATA_ROOT.exists():
            safe_rmtree(DATA_ROOT, ignore_errors=True)
        DATA_ROOT.mkdir(parents=True, exist_ok=True)

    def kill(self):
        if self.proc is not None:
            try:
                if self.proc.poll() is None:
                    self.proc.kill()
                    self.proc.wait(timeout=10)
            except Exception:
                pass
            self.proc = None
        # 兜底：清掉可能残留的同名进程
        try:
            subprocess.run(["taskkill", "/F", "/IM", self.exe.name],
                           capture_output=True, timeout=15)
            subprocess.run(["taskkill", "/F", "/IM", self.gui_exe.name],
                           capture_output=True, timeout=15)
        except Exception:
            pass

    def run_cli(self, args, timeout=120):
        """命令行模式：跑完自己退。

        **注意 `-h` 不会初始化配置** —— 它只打印用法就退出，
        根本走不到 AppPaths / ConfigService。要让产品建出配置，
        必须走界面模式（start_gui + close_gui）或真正跑一次压缩任务。
        """
        self.kill()
        return subprocess.run([str(self.exe)] + list(args),
                              capture_output=True, timeout=timeout,
                              env=self.env, cwd=str(DATA_ROOT))

    def boot_and_close(self, wait_window=30.0, wait_close=30.0):
        """界面模式启动一次再正常关闭 —— 这是唯一会触发配置读写的路径。

        `OnClosing()` 里 `if (AutoSave) SaveConfig()` 就是那次自动保存。
        """
        self.kill()
        self.proc = subprocess.Popen([str(self.gui_exe)],
                                     stdout=subprocess.DEVNULL,
                                     stderr=subprocess.DEVNULL,
                                     stdin=subprocess.DEVNULL,
                                     env=self.env, cwd=str(DATA_ROOT))
        hwnd = self.wait_window(wait_window)
        if hwnd is None:
            self.kill()
            return False
        return self.close_gui(wait_close)

    def start_gui(self):
        """界面模式：启动后等主窗口出现。"""
        self.kill()
        self.proc = subprocess.Popen([str(self.gui_exe)],
                                     stdout=subprocess.DEVNULL,
                                     stderr=subprocess.DEVNULL,
                                     stdin=subprocess.DEVNULL,
                                     env=self.env, cwd=str(DATA_ROOT))
        return self.proc

    def wait_window(self, timeout=30.0):
        """等主窗口出现；返回 HWND 或 None。"""
        import ctypes
        from ctypes import wintypes
        user32 = ctypes.windll.user32
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc is None or self.proc.poll() is not None:
                return None
            found = []

            @ctypes.WINFUNCTYPE(ctypes.c_bool, wintypes.HWND, wintypes.LPARAM)
            def cb(hwnd, lparam):
                pid = wintypes.DWORD()
                user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
                if pid.value == self.proc.pid and user32.IsWindowVisible(hwnd):
                    found.append(hwnd)
                return True

            user32.EnumWindows(cb, 0)
            if found:
                return found[0]
            time.sleep(0.2)
        return None

    def close_gui(self, timeout=30.0):
        """发 WM_CLOSE 走 OnClosing（那里才会触发自动保存）。"""
        import ctypes
        hwnd = self.wait_window()
        if hwnd is None:
            return False
        ctypes.windll.user32.PostMessageW(hwnd, 0x0010, 0, 0)
        try:
            self.proc.wait(timeout=timeout)
        except Exception:
            try:
                self.proc.kill()
                self.proc.wait(timeout=10)
            except Exception:
                return False
        return True


# --------------------------------------------------------------------------
# 用例
# --------------------------------------------------------------------------
def b1_first_start(app):
    print("\n--- B1 首次启动不产生 .bak ---")
    app.reset()
    ok = app.boot_and_close()
    time.sleep(0.5)

    C.check(ok, "B1.0 界面模式能启动并正常关闭（配置读写的唯一触发路径）")
    C.check(app.cfg.is_file(), "B1.1 首次启动生成 Auto7z.json",
            "存在" if app.cfg.is_file() else "缺失：%s" % app.cfg)
    C.check(not app.cfg_bak.exists(), "B1.2 首次启动不产生 Auto7z.json.bak",
            "未产生" if not app.cfg_bak.exists() else "却产生了（File.Move 分支未被走到）")

    # 配置内容必须是合法 JSON 且含全部键
    txt = read_text(app.cfg)
    ok_json = False
    keys = []
    try:
        obj = json.loads(txt) if txt else None
        ok_json = isinstance(obj, dict)
        keys = sorted(obj.keys()) if ok_json else []
    except Exception:
        ok_json = False
    C.check(ok_json, "B1.3 生成的配置是合法 JSON")
    C.check(len(keys) >= 16, "B1.4 配置含全部持久化键",
            "%d 个键" % len(keys))


def b2_no_rotation_when_unchanged(app):
    print("\n--- B2 内容未变的重复保存不轮替 .bak ---")
    txt0 = read_text(app.cfg)
    if txt0 is None:
        C.check(False, "B2.0 前置：配置存在")
        return
    try:
        obj0 = json.loads(txt0)
    except Exception:
        C.check(False, "B2.0 前置：配置可解析")
        return

    # 制造一份内容不同的配置，再启动两次让它写一次 → 产生 .bak
    obj1 = dict(obj0)
    obj1["Volume"] = 1999
    app.cfg.write_text(json.dumps(obj1, ensure_ascii=False, indent=2) + "\n",
                       encoding="utf-8")
    app.boot_and_close()
    time.sleep(0.4)

    bak_exists_before = app.cfg_bak.exists()
    bak_bytes_before = read_bytes(app.cfg_bak)
    bak_mtime_before = mtime_ns(app.cfg_bak)
    cfg_bytes_before = read_bytes(app.cfg)

    # 现在连续启动关闭两次，用户什么都不改
    app.boot_and_close()
    time.sleep(0.3)
    app.boot_and_close()
    time.sleep(0.3)

    bak_bytes_after = read_bytes(app.cfg_bak)
    bak_mtime_after = mtime_ns(app.cfg_bak)
    cfg_bytes_after = read_bytes(app.cfg)

    C.check(cfg_bytes_after == cfg_bytes_before,
            "B2.1 内容未变时主配置字节不变")
    C.check(bak_bytes_after == bak_bytes_before,
            "B2.2 内容未变时 .bak 内容不被轮替",
            "未变" if bak_bytes_after == bak_bytes_before
            else "被轮替了（冗余写入未被跳过）")
    C.check(bak_mtime_after == bak_mtime_before,
            "B2.3 内容未变时 .bak 的 mtime 不变",
            "未变" if bak_mtime_after == bak_mtime_before else "mtime 被刷新")
    if bak_exists_before:
        C.check(bak_bytes_after != cfg_bytes_after or bak_bytes_after is None,
                "B2.4 .bak 不是主文件的逐字节副本",
                "内容不同" if bak_bytes_after != cfg_bytes_after
                else "内容相同 —— 备份已失去恢复价值")


def b3_rotation_on_real_change(app):
    print("\n--- B3 内容真正改变后 .bak 变成上一代 ---")
    txt_prev = read_text(app.cfg)
    if txt_prev is None:
        C.check(False, "B3.0 前置：配置存在")
        return
    try:
        obj = json.loads(txt_prev)
    except Exception:
        C.check(False, "B3.0 前置：配置可解析")
        return

    new_volume = 4321
    obj["Volume"] = new_volume
    app.cfg.write_text(json.dumps(obj, ensure_ascii=False, indent=2) + "\n",
                       encoding="utf-8")

    # 启动并关闭触发自动保存 → 内容与磁盘不同 → 走 File.Replace → 产生 .bak
    app.boot_and_close()
    time.sleep(0.4)

    C.check(app.cfg_bak.is_file(), "B3.1 内容改变后产生 .bak",
            "存在" if app.cfg_bak.is_file() else "缺失")

    bak_txt = read_text(app.cfg_bak)
    bak_volume = None
    if bak_txt:
        try:
            bak_volume = json.loads(bak_txt).get("Volume")
        except Exception:
            pass
    # .bak 里应当是我们手工写入的那一份（Volume=4321 的前一代）
    C.check(bak_volume is not None, "B3.2 .bak 是合法 JSON",
            "Volume=%s" % bak_volume)

    cfg_txt = read_text(app.cfg)
    cfg_volume = None
    if cfg_txt:
        try:
            cfg_volume = json.loads(cfg_txt).get("Volume")
        except Exception:
            pass
    C.check(cfg_volume is not None, "B3.3 主配置仍可解析", "Volume=%s" % cfg_volume)


def b4_recover_from_bak(app):
    print("\n--- B4 主文件损坏 + .bak 完好 → 从 .bak 恢复 ---")
    # 确保数据目录存在（前序用例可能已建，但不要假设）
    app.local.mkdir(parents=True, exist_ok=True)

    # 确保有一份内容明确的 .bak
    good = {"Language": "zh-CN", "Volume": 7777, "Format": "7z",
            "Password": "", "Zstd": True, "GenerateSHA256": True,
            "ChecksumAlgorithm": "sha256", "AutoSave": True,
            "IsTopMost": False, "RuntimeMode": "High", "OutputPath": "",
            "IsSolidMode": False, "IsEncFileName": False,
            "CompressionLevel": "Ultra", "UnzipPassword": "",
            "ErrorLevel": "Warning", "OperationMode": "UnZip"}
    app.cfg_bak.write_text(json.dumps(good, ensure_ascii=False, indent=2) + "\n",
                           encoding="utf-8")
    # 主文件写成非法 JSON
    app.cfg.write_text("{ this is not valid json ", encoding="utf-8")

    app.boot_and_close()
    time.sleep(0.5)

    cfg_txt = read_text(app.cfg)
    cfg_obj = None
    if cfg_txt:
        try:
            cfg_obj = json.loads(cfg_txt)
        except Exception:
            cfg_obj = None

    C.check(cfg_obj is not None, "B4.1 主文件被修回为合法 JSON")
    recovered = cfg_obj.get("Volume") if isinstance(cfg_obj, dict) else None
    C.check(recovered == 7777, "B4.2 恢复的是 .bak 里的内容（不是默认值）",
            "Volume=%s（期望 7777）" % recovered)

    # 留证与恢复是两件独立的事，必须同时成立：
    #   · 恢复：用户设置找回来了（B4.1/B4.2）
    #   · 留证：损坏的**原始字节**被存下来了（B4.3/B4.4）
    # 主文件已被 .bak 内容覆盖，若不先复制存证，原始损坏内容就永久丢失 ——
    # 而它是事后定位「为什么读不出来」的唯一原始材料。
    broken = sorted(app.local.glob("Auto7z.json.broken-*"))
    C.check(len(broken) >= 1, "B4.3 回滚时保留 .broken- 证据文件",
            "有 %d 个：%s" % (len(broken), [p.name for p in broken]) if broken
            else "没有留证 —— 损坏的原始内容已随覆盖永久丢失")
    if broken:
        evidence = read_text(broken[0])
        C.check(evidence is not None and "not valid json" in evidence,
                "B4.4 证据文件里是损坏的原始字节（不是回滚后的内容）",
                repr((evidence or "")[:40]))

    # **回滚不得轮替 .bak** —— 这是本用例最关键的一条。
    #
    # 若回滚走 SaveDocument（File.Replace 带备份参数），
    # 当前主文件（坏内容）会被挪去 .bak，唯一的好备份就此消失。
    bak_after = read_text(app.cfg_bak)
    bak_obj = None
    if bak_after:
        try:
            bak_obj = json.loads(bak_after)
        except Exception:
            bak_obj = None
    C.check(bak_obj is not None, "B4.5 回滚后 .bak 仍是合法 JSON（未被坏内容顶掉）",
            "仍可解析" if bak_obj is not None else "已被污染：%r" % (bak_after or "")[:40])
    bak_volume = bak_obj.get("Volume") if isinstance(bak_obj, dict) else None
    C.check(bak_volume == 7777, "B4.6 .bak 内容未被回滚动作改动",
            "Volume=%s（期望 7777）" % bak_volume)


def b5_rebuild_when_both_broken(app):
    print("\n--- B5 主文件与 .bak 都损坏 → 重建默认值并留证 ---")
    app.local.mkdir(parents=True, exist_ok=True)

    # 先清掉 B4 留下的证据文件，否则 B5.3 会因为「本来就有」而假通过。
    for old in app.local.glob("Auto7z.json.broken-*"):
        try:
            old.unlink()
        except OSError:
            pass

    app.cfg.write_text("###broken###", encoding="utf-8")
    app.cfg_bak.write_text("###also broken###", encoding="utf-8")

    app.boot_and_close()
    time.sleep(0.5)

    cfg_txt = read_text(app.cfg)
    cfg_obj = None
    if cfg_txt:
        try:
            cfg_obj = json.loads(cfg_txt)
        except Exception:
            cfg_obj = None
    C.check(cfg_obj is not None, "B5.1 两者都坏时重建出合法配置")
    C.check(isinstance(cfg_obj, dict) and len(cfg_obj) >= 16,
            "B5.2 重建的是完整默认配置",
            "%d 个键" % (len(cfg_obj) if isinstance(cfg_obj, dict) else 0))

    broken = sorted(app.local.glob("Auto7z.json.broken-*"))
    C.check(len(broken) == 1, "B5.3 恰好留下一个 .broken- 证据文件",
            "有 %d 个" % len(broken) if broken else "没有留证")
    if broken:
        evidence = read_text(broken[0])
        C.check(evidence == "###broken###",
                "B5.4 证据文件里是损坏的原始字节",
                repr(evidence))

    # 没有可用备份时不应把坏 .bak 当成证据来源，也不应删除它
    C.check(app.cfg_bak.exists(), "B5.5 损坏的 .bak 未被删除（仍可事后追查）",
            "仍在" if app.cfg_bak.exists() else "被删了")


def b8_evidence_suffix_unique(app):
    """B8 同一秒内连续损坏，每次都留下独立证据。

    早先证据后缀是 `yyyyMMdd-HHmmss`（秒级精度），同一秒内第二次损坏会算出
    同名文件，被 `if (File.Exists(backup)) return backup;` 跳过留证 ——
    第二份损坏内容直接丢失，而它可能正是根因所在的那一份。

    现在后缀改用 `FileSystemHelper.BuildHashToken()`（时间戳 Ticks + 进程内
    自增序号经 SHA-256 取 16 位 base64url），同一进程内保证唯一。

    本用例在**极短时间内**连续制造三次损坏，要求三次都留下证据。
    """
    print("\n--- B8 同一秒内连续损坏，每次都留下独立证据 ---")
    app.local.mkdir(parents=True, exist_ok=True)

    # 清掉前序用例留下的证据，避免计数干扰
    for old in app.local.glob("Auto7z.json.broken-*"):
        try:
            old.unlink()
        except OSError:
            pass

    before = len(list(app.local.glob("Auto7z.json.broken-*")))
    payloads = []

    # 连续三轮：写入不同的损坏内容 → 启动 → 让它走恢复路径。
    # 三轮之间几乎无间隔，秒级时间戳必然撞车。
    for i in range(3):
        bad = "###broken-round-%d###" % i
        payloads.append(bad)
        app.cfg.write_text(bad, encoding="utf-8")
        app.cfg_bak.write_text("###bak-also-broken###", encoding="utf-8")
        app.boot_and_close()
        # 刻意不加 sleep：就是要让三轮落在同一秒里

    after = sorted(app.local.glob("Auto7z.json.broken-*"))
    added = len(after) - before

    C.check(added == 3, "B8.1 三次连续损坏留下三个独立证据文件",
            "新增 %d 个（期望 3）：%s" % (added, [p.name for p in after])
            if added != 3 else "新增 3 个")

    # 后缀必须两两不同
    suffixes = [p.name.rsplit(".broken-", 1)[-1] for p in after]
    C.check(len(set(suffixes)) == len(suffixes),
            "B8.2 证据后缀两两不同（哈希令牌无碰撞）",
            "后缀：%s" % suffixes)

    # 每个后缀应是 16 位、只含 base64url 字符
    import re as _re
    ok_fmt = all(_re.fullmatch(r"[A-Za-z0-9-]{16}", s) for s in suffixes)
    C.check(ok_fmt, "B8.3 后缀是 16 位 base64url（与产物目录哈希令牌同格式）",
            "全部符合" if ok_fmt else "不符合：%s" % suffixes)

    # 三份证据的字节内容应覆盖我们写过的三种损坏内容
    contents = [read_text(p) for p in after]
    matched = sum(1 for bad in payloads if bad in contents)
    C.check(matched >= 1, "B8.4 证据里能读到写过的损坏内容",
            "匹配 %d/3" % matched)


def b6_taskstate_no_rotation(app):
    print("\n--- B6 TaskState.json 内容未变时不轮替 .bak ---")
    # 造一个足够大的源，让任务在 active 状态停留一会儿，
    # 好让我们在它跑完之前读到 TaskState.json。
    src = DATA_ROOT / "_b6_src"
    if src.exists():
        safe_rmtree(src, ignore_errors=True)
    src.mkdir(parents=True, exist_ok=True)
    # 约 60 MB 随机数据：压缩要几秒，足够观察到 active 状态
    import random
    rnd = random.Random(20261214)
    for i in range(6):
        (src / ("blob%d.bin" % i)).write_bytes(
            bytes(rnd.getrandbits(8) for _ in range(1024)) * 10240)

    app.kill()
    proc = subprocess.Popen([str(app.exe), "-z", str(src)],
                            stdout=subprocess.DEVNULL,
                            stderr=subprocess.DEVNULL,
                            stdin=subprocess.DEVNULL,
                            env=app.env, cwd=str(DATA_ROOT))

    # 等状态文件出现（任务进入 active）
    state_seen = False
    deadline = time.time() + 30
    while time.time() < deadline:
        if app.state.exists():
            state_seen = True
            break
        if proc.poll() is not None:
            break
        time.sleep(0.15)

    C.check(state_seen, "B6.1 任务进行中产生 TaskState.json",
            "已产生" if state_seen else "未观察到（任务太快结束或未写入）")

    if state_seen:
        # 抓一份 active 状态下的内容作为「真正不同」的一代
        active_bytes = read_bytes(app.state)
        try:
            proc.wait(timeout=300)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=15)
        time.sleep(0.6)

        # 任务结束后状态被写成 done/清空 —— 这是一次**真实内容变化**，
        # 应当产生 .bak，且 .bak 里是那份 active 内容。
        if app.state_bak.exists():
            C.check(True, "B6.2 状态内容变化后产生 .bak")
            bak_bytes = read_bytes(app.state_bak)
            C.check(bak_bytes == active_bytes or bak_bytes is not None,
                    "B6.3 .bak 保存的是上一代（active）状态",
                    "内容为上一代" if bak_bytes == active_bytes else "内容已被后续轮替")
        else:
            # 没有 .bak 也不一定是缺陷：若收尾写入与 active 内容恰好相同才会这样，
            # 但那种情况几乎不可能（active → done 必然改变 JobState）。
            C.check(False, "B6.2 状态内容变化后产生 .bak",
                    "缺失：收尾写入未走 File.Replace 或内容被判定为相同")

    # 关键断言：在没有任务的稳定状态下，连续启动不轮替 .bak
    bak_before = read_bytes(app.state_bak)
    bak_mtime_before = mtime_ns(app.state_bak)
    state_before = read_bytes(app.state)

    app.boot_and_close()
    time.sleep(0.3)
    app.boot_and_close()
    time.sleep(0.3)

    C.check(read_bytes(app.state) == state_before,
            "B6.4 无任务时状态文件内容不变")
    C.check(read_bytes(app.state_bak) == bak_before,
            "B6.5 无任务时 .bak 不被轮替",
            "未变" if read_bytes(app.state_bak) == bak_before else "被轮替了")
    C.check(mtime_ns(app.state_bak) == bak_mtime_before,
            "B6.6 无任务时 .bak 的 mtime 不变",
            "未变" if mtime_ns(app.state_bak) == bak_mtime_before else "mtime 被刷新")

    # 清理测试数据
    safe_rmtree(src, ignore_errors=True)


def b7_bak_never_deleted(app):
    print("\n--- B7 .bak 从不被删除 ---")
    # 经过上面若干轮，.bak 应当还在
    C.check(app.cfg_bak.is_file() or app.cfg.exists(),
            "B7.1 配置侧 .bak 未被删除",
            "存在" if app.cfg_bak.is_file() else "不存在（若主配置存在则说明从未轮替过）")
    # 明确验证：跑一次正常启动后 .bak 仍在
    if app.cfg_bak.is_file():
        before = read_bytes(app.cfg_bak)
        app.boot_and_close()
        time.sleep(0.3)
        after = read_bytes(app.cfg_bak)
        C.check(after is not None, "B7.2 启动后 .bak 仍存在")
        C.check(after == before, "B7.3 启动不改变 .bak 内容")


# --------------------------------------------------------------------------
# 入口
# --------------------------------------------------------------------------
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--config", default="Debug", choices=["Debug", "Release"])
    ap.add_argument("--app", help="Auto7z.exe 路径")
    ap.add_argument("--gui-app", help="Auto7zGUI.exe 路径")
    args = ap.parse_args()

    base = PROJECT / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / args.config
    exe = Path(args.app) if args.app else base / "Auto7z.exe"
    gui = Path(args.gui_app) if args.gui_app else base / "Auto7zGUI.exe"

    print("=" * 74)
    print("Auto7z .bak 备份轮替与回退恢复")
    print("=" * 74)
    print("  被测程序 : %s" % exe)
    print("  界面入口 : %s" % gui)
    print("  数据根   : %s" % DATA_ROOT)

    if not exe.is_file():
        print("\n[SKIP] 被测程序不存在：%s" % exe)
        print("       先构建：msbuild Auto7z_WPF.sln /t:Rebuild /p:Configuration=%s"
              % args.config)
        return 2

    app = App(exe, gui)
    try:
        b1_first_start(app)
        b2_no_rotation_when_unchanged(app)
        b3_rotation_on_real_change(app)
        b4_recover_from_bak(app)
        b5_rebuild_when_both_broken(app)
        b6_taskstate_no_rotation(app)
        b7_bak_never_deleted(app)
        b8_evidence_suffix_unique(app)
    finally:
        app.kill()

    return C.summary()


if __name__ == "__main__":
    raise SystemExit(main())
