#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""测试用的配置隔离与运行闸门。

为什么需要它
------------
以下是产品状态位置与历史隔离风险，并非本工具的还原清单。
测试若污染这些位置，下一轮测试或用户自己运行程序时可能读到被改过的配置：

  1. %LOCALAPPDATA%\Auto7z\Auto7z.json        普通模式配置
  2. <exe 目录>\.config\Auto7z\              便携模式的数据目录
  3. HKCU\Software\Auto7z                     界面语言（只影响右键菜单文字）

其中 2 是最阴的一个：**只要 exe 旁边存在 .config\Auto7z\Auto7z.json，产品就
判定自己是便携版，完全无视 %LOCALAPPDATA% 那份配置**，连 7-Zip 组件和日志
都搬到 exe 旁边。实测确认过：留一份这样的文件在那儿，之后每一条测试读到的
都是它，而测试改的却是 %LOCALAPPDATA% 那份 —— 表现成一大片查不出原因的失败。

另外，产品是单实例的。并行测试若共用配置，可能相互覆盖；即使隔离配置，
也可能把任务交接给对方的实例（实测并行跑出的 23 项失败全是假失败）。
`claim_checkout()` 提供命名互斥体；驱动同一单实例产品的套件应使用同一个名字
（默认 `Auto7zTest_shared`），不同名称之间没有互斥保护。

嵌套调用要能继承，否则会把父进程锁在外面
------------------------------------------
`run_system_test.py` 会以子进程方式调用 `splitvol_test.py`。父进程持有互斥体时，
子进程去抢同名互斥体必然失败、直接退出 —— 分卷那项就永远跑不成。
所以父进程启动子进程时传 `AUTO7Z_TEST_CHECKOUT_INHERITED=1`，
子进程看到它就跳过抢锁（见 `child_env_with_inherited_checkout()`）。
这个标记只用于嵌套，不要拿它绕过并行保护。

用法
----
    from config_guard import (ConfigGuard, claim_checkout, release_checkout,
                              child_env_with_inherited_checkout)

    mutex = claim_checkout()
    if mutex is None: 退出（已有别的套件在跑）

    guard = ConfigGuard(app_path)          # 构造前须按下文设置当前进程的隔离数据根
    if not guard.prepare():                # 检测便携配置等
        退出

    token = guard.join_chain()             # 加入配置链
    try:
        ... 跑测试 ...
    finally:
        guard.leave_chain(token)           # 只有最后一个离开时才真正还原
        release_checkout(mutex)

启动子测试脚本（嵌套）时：

    subprocess.run([sys.executable, "splitvol_test.py", "--app", app],
                   env=child_env_with_inherited_checkout())

单独使用（在已设置隔离根的环境中查看配置现状）：

    python config_guard.py --app "<exe>" --show
    # --clear / --purge-portable 是 BLOCKED_SAFE，不由此入口执行

安全边界
--------
构造前须在当前进程设置 AUTO7Z_DATA_ROOT，指向已创建且能通过校验的
`%TEMP%\Auto7zTest_data\<name>`。只快照和还原隔离根下的普通配置，不还原注册表。
exe 旁存在 `.config` 就拒绝测试，不自动清理或还原便携数据。
"""

import argparse
import ctypes
import json
import os
import shutil
import stat
import sys
from pathlib import Path

# 数据目录名与配置文件名：跟产品里的 AppPaths.DataFolderName / ConfigFileName 对齐。
DATA_FOLDER = "Auto7z"
CONFIG_FILE = "Auto7z.json"
PORTABLE_ROOT = ".config"

# 产品的数据根目录改道变量，与 Services/AppPaths.cs 的 AppPaths.DataRootVariable 对齐。
# 设成绝对路径时，产品的普通模式数据目录挂到它下面而不是 %LOCALAPPDATA%。
DATA_ROOT_ENV = "AUTO7Z_DATA_ROOT"

# _looks_like_source_tree 用于识别疑似源码树的扩展名；不作为本模块删除配置的判据。
SOURCE_EXTS = {
    ".cs", ".py", ".cpp", ".h", ".xaml", ".csproj", ".sln", ".def", ".rc",
}


class SuiteDiagnostics:
    """每个单入口套件单独计数；仅保护诊断写入，不代理业务 I/O。"""
    def __init__(self, printer):
        self.printer = printer
        self.failures = 0

    def _write(self, channel, *values):
        try:
            stream = getattr(sys, channel)
            if stream is None:  # print(file=None) 会悄悄改用 stdout。
                raise OSError("诊断流不可用")
            self.printer(*values, file=stream, flush=True)
        except Exception as fault:
            self.failures += 1
            return type(fault).__name__

    def out(self, *values):
        fault = self._write("stdout", *values)
        if fault:
            self._write("stderr", "诊断失败: stdout", fault)

    def error(self, label, kind=None, *, primary=None):
        # 只允许阶段标签和异常类型进入回退/注记，不复制异常文本、配置或业务输出。
        values = (label,) if kind is None else (label, kind)
        fault = self._write("stderr", *values)
        if fault:
            note = "诊断失败: stderr " + fault
            if kind is not None:
                note += "；%s %s" % (label, kind)
            self._write("stdout", note)
            if primary is not None and hasattr(BaseException, "add_note"):
                try:
                    BaseException.add_note(primary, note)
                except Exception:  # 自定义异常可能已有不合法的 __notes__。
                    self.failures += 1


class ConfigGuardError(Exception):
    """配置隔离的自检没通过。"""


def _norm(p):
    return Path(os.path.abspath(os.path.realpath(str(p))))


def _plain(path, *, file=False, optional=False):
    """先查词法路径，只有明确不存在才允许跳过。"""
    try:
        info = path.lstat()
    except FileNotFoundError:
        if optional:
            return False
        raise ConfigGuardError("隔离路径不存在: %s" % path)
    except OSError as exc:
        raise ConfigGuardError("无法核验路径: %s (%s)" % (path, exc)) from exc
    expected = stat.S_ISREG if file else stat.S_ISDIR
    if (not expected(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400
            or (file and info.st_nlink != 1)):
        raise ConfigGuardError("拒绝链接、重解析点或异常类型: %s" % path)
    return True


def _check_chain(path, *, file=False):
    if not path.is_absolute() or ".." in path.parts:
        raise ConfigGuardError("不是明确的绝对路径: %s" % path)
    for parent in reversed(path.parents):
        _plain(parent)
    _plain(path, file=file)


def _require_isolated_data_root():
    root = Path(os.environ.get(DATA_ROOT_ENV, ""))
    temp = Path(os.environ.get("TEMP", ""))
    if (not temp.is_absolute() or root.parent != temp / ISOLATED_ROOT_NAME
            or root.name.endswith((".", " ")) or (os.path.isreserved(root.name) if hasattr(os.path, "isreserved") else root.is_reserved())):
        raise ConfigGuardError("未指定有效的独占数据根，拒绝使用真实配置: %s" % root)
    _check_chain(root)
    try:
        if root.resolve(strict=True) != temp.resolve(strict=True) / ISOLATED_ROOT_NAME / root.name:
            raise ConfigGuardError("数据根解析越界: %s" % root)
    except OSError as exc:
        raise ConfigGuardError("无法解析数据根: %s" % exc) from exc
    return root


def _local_path(root):
    cfg = root / DATA_FOLDER / CONFIG_FILE
    _plain(cfg.parent, optional=True)
    _plain(cfg, file=True, optional=True)
    try:
        if cfg.resolve() != root.resolve(strict=True) / DATA_FOLDER / CONFIG_FILE:
            raise ConfigGuardError("配置路径解析越界: %s" % cfg)
    except OSError as exc:
        raise ConfigGuardError("无法解析配置路径: %s" % exc) from exc
    return cfg


def local_config_path():
    return _local_path(_require_isolated_data_root())


def portable_data_dir(exe_path):
    r"""exe 旁边的便携数据目录：<exe 目录>\.config\Auto7z"""
    return _norm(Path(exe_path).parent / PORTABLE_ROOT / DATA_FOLDER)


def portable_config_path(exe_path):
    return portable_data_dir(exe_path) / CONFIG_FILE


def _looks_like_source_tree(directory):
    try:
        for f in Path(directory).rglob("*"):
            if f.is_file() and f.suffix.lower() in SOURCE_EXTS:
                return True
    except OSError:
        pass
    return False


# 驱动同一单实例产品的套件应共用同一个互斥体，否则同时跑会互相抢实例、
# 把任务交接给对方，症状是一大片查不出原因的假失败（实测并行跑出过 23 项假失败）。
# 只隔离「配置」是不够的 —— 互斥体也必须统一，否则两个套件仍会同时驱动产品。
CHECKOUT_NAME = "Auto7zTest_shared"

# 嵌套调用的继承标记。run_system_test.py 会以子进程方式调用 splitvol_test.py，
# 子进程若去抢同一个互斥体必然失败（父进程正持有），于是会直接退出 ——
# 分卷那项就永远跑不成。父进程在启动子进程时把这个变量传下去，
# 子进程看到它就跳过抢锁，直接认为"已持有"。
CHECKOUT_INHERITED_ENV = "AUTO7Z_TEST_CHECKOUT_INHERITED"


def claim_checkout(name=CHECKOUT_NAME):
    """拿一个命名互斥体当「同时只跑一个测试」的闸门。

    返回句柄（调用方负责 CloseHandle），已被别的测试占用时返回 None。
    嵌套调用（父进程已持有、并通过环境变量声明）时返回整数 0 作为占位句柄，
    release_checkout 对 0 不做任何事。
    """
    if os.environ.get(CHECKOUT_INHERITED_ENV) == "1":
        return 0

    kernel32 = ctypes.windll.kernel32
    handle = kernel32.CreateMutexW(None, True, "Global\\%s" % name)
    if not handle:
        return None
    # 已存在时 GetLastError 是 ERROR_ALREADY_EXISTS = 183
    if kernel32.GetLastError() == 183:
        kernel32.CloseHandle(handle)
        return None
    return handle


def release_checkout(handle):
    if handle:
        ctypes.windll.kernel32.CloseHandle(handle)


def child_env_with_inherited_checkout():
    """给子进程用的环境变量副本：声明"互斥体已由父进程持有"。

    只给嵌套调用用（父进程调子测试脚本），不要用它来绕过并行保护。
    """
    env = os.environ.copy()
    env[CHECKOUT_INHERITED_ENV] = "1"
    return env


# ---------------------------------------------------------------- 数据目录隔离
#
# 为什么必须隔离
# --------------
# 被测程序是**真实程序**，它启动后会往数据目录里写配置、日志、TaskState，
# 并在第一次压缩时把 7-Zip 组件释放到那儿。数据目录默认是
# %LOCALAPPDATA%\Auto7z —— 也就是用户自己那份。测试跑一轮之后：
#   · 用户的 Auto7z.json 被改成了测试用的值（语言、压缩等级、算法……）；
#   · Logs 被测试的日志刷满；
#   · 7-Zip 组件被覆盖成测试构建释放的版本。
# 用户下次打开程序，看到的是测试留下的状态。靠"跑完再还原"是不够的：
# 测试中途被 Ctrl+C、崩溃、或两个套件交错时，还原根本执行不到。
#
# 正确做法是**一开始就不写那里**：产品支持 AUTO7Z_DATA_ROOT 改道
# （见 Services/AppPaths.cs 的 DataRootVariable），把它指到 %TEMP% 下的
# 受控目录，配置文件、日志、TaskState、7-Zip 组件就全都落在临时目录里，
# 用户真实的那份目录**一个字节都不会被碰**。隔离是常态，还原只是兜底。
#
# 为什么不能改 LOCALAPPDATA 环境变量达到同样效果：产品的
# Environment.GetFolderPath(SpecialFolder.LocalApplicationData) 走 SHGetFolderPath，
# 读的是用户配置文件里的已知文件夹路径，与环境变量无关（已实测确认）。所以
# 只能由产品自己提供一个明确的改道点，测试再把它指到临时目录。

DATA_ROOT_ENV = "AUTO7Z_DATA_ROOT"

DATA_ROOT_ENV = "AUTO7Z_DATA_ROOT"

# 隔离根目录名：与 safe_ops 的标记串保持一致，这样某个测试忘了清理时
# 还能被清理脚本按标记认出来。
ISOLATED_ROOT_NAME = "Auto7zTest_data"


def isolated_data_root(name="shared"):
    """取（并确保存在）一个受控的数据根目录：%TEMP%\\Auto7zTest_data\\<name>。

    不同套件应传不同的 name；同名调用会共用目录（默认 shared）。
    需要读回上一轮配置的子进程应沿用同一个根。
    """
    root = Path(os.environ.get("TEMP", r"C:\Windows\Temp")) / ISOLATED_ROOT_NAME / name
    root.mkdir(parents=True, exist_ok=True)
    return root


def child_env_isolated(name="shared"):
    """给子进程用的环境变量副本：把产品的数据目录改道到受控临时目录。

    这是**默认**给子进程用的那份 env：所有会启动被测程序的地方都该用它，
    否则测试就会写进用户的真实数据目录。
    """
    env = os.environ.copy()
    env[DATA_ROOT_ENV] = str(isolated_data_root(name))
    return env


class ConfigGuard(object):
    """被测程序配置的隔离与还原。

    snapshot()  原样保留配置字节（含换行符），restore() 一对一还回去
    clear()     删掉配置，让产品下次启动重建一份默认值（这才是「清空配置」）
    purge_portable()  禁止自动清理便携目录

    链式用法（先在当前进程设置已核验的隔离数据根，多个测试接着跑时统一还原）：
        guard = ConfigGuard(app)
        token = guard.join_chain()      # 第一个进来的负责记下原始配置
        try:
            ... 跑测试 ...
        finally:
            guard.leave_chain(token)    # 只有最后一个离开时才真正还原
    """

    # 链式会话的共享状态文件。带固定标记，让"谁先来、谁最后走"
    # 这种跨进程协调有个落地的地方。
    #
    # **位置必须跟着 TEMP 走**，不能钉死在 `%TEMP%` 根层：
    # `test_temp.py` 把整个 TEMP 改道到 `Auto7z-WPF_Test_temp\` 之后，
    # 本文件若仍写 `Path(os.environ["TEMP"]) / 名字`，它会落在受控根**里面**
    # （那是期望行为）；但如果哪次运行没有走受控根，它就会散落在
    # `C:\Users\<用户>\AppData\Local\Temp\` 根层，清理工具扫的就是那一层 ——
    # 漏掉一个文件，整个「临时文件统一管理」就不成立了。
    #
    # 所以显式优先放受控根的 `_reports\` 下；拿不到受控根时才退回 TEMP 根层
    # （此时至少仍在 Temp 里，`clean_test_artifacts.py` 的遗留扫描能捡到）。
    CHAIN_FILE_NAME = "Auto7zTest_config_chain.json"

    def __init__(self, exe_path, verbose=True):
        self.exe_path = Path(exe_path).absolute()
        self.exe_dir = self.exe_path.parent
        self.data_root = _require_isolated_data_root()
        self.local_cfg = _local_path(self.data_root)
        self.portable_dir = self.exe_dir / PORTABLE_ROOT / DATA_FOLDER
        self.portable_cfg = self.portable_dir / CONFIG_FILE
        self.verbose = verbose
        self._binding = self._identity()
        self._ticket = None
        self._writers = []
        self._work = None

    def _identity(self):
        _check_chain(self.exe_path, file=True)
        binding = []
        for path in (self.data_root, self.exe_dir, self.exe_path):
            try:
                info = path.stat()
            except OSError as exc:
                raise ConfigGuardError("无法核验目录/入口身份: %s" % exc) from exc
            if not info.st_ino:
                raise ConfigGuardError("无法确定目录/入口身份: %s" % path)
            binding.append((path, info.st_dev, info.st_ino))
        return tuple(binding)

    def _check_binding(self):
        root = _require_isolated_data_root()
        if (root != self.data_root or self.local_cfg != _local_path(root)
                or self.exe_dir != self.exe_path.parent or self._identity() != self._binding):
            raise ConfigGuardError("隔离根、配置或被测副本已变化，拒绝操作")

    def _portable_present(self):
        try:
            (self.exe_dir / PORTABLE_ROOT).lstat()
        except FileNotFoundError:
            return False
        except OSError as exc:
            raise ConfigGuardError("无法判定 exe 旁 .config: %s" % exc) from exc
        return True

    # ------------------------------------------------------------ 链式会话
    @staticmethod
    def _chain_path():
        """链文件位置：优先受控根下的 `_reports\\`，否则退回 TEMP 根层。"""
        try:
            import test_temp
            return test_temp.report_path(ConfigGuard.CHAIN_FILE_NAME, sub="chain")
        except Exception:
            return (Path(os.environ.get("TEMP", r"C:\Windows\Temp"))
                    / ConfigGuard.CHAIN_FILE_NAME)

    def join_chain(self):
        """加入配置链，返回本次的令牌（进程 pid）。

        第一个进来的工具把**当时的原始配置**落到链文件里；后续工具只登记自己的 pid，
        绝不覆盖那份原始快照 —— 这正是旧做法出问题的根源：每个工具都"还原到自己开始那刻"，
        而那一刻往往已经是被上一个工具改过的状态，于是越还原越偏。

        读取或 JSON 解析失败、顶层不是字典或缺 original 时按无链重建；其他错误仍可能抛出。
        """
        self._assert_isolated_environment()
        path = self._chain_path()
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except Exception:
            data = None

        if not isinstance(data, dict) or "original" not in data:
            data = {
                # 原样保留字节（含换行符），base64 存，避免任何编码/换行转换
                "original": self._encode_snapshot(self.snapshot()),
                "members": [],
            }

        pid = os.getpid()
        members = data.get("members") or []
        if pid not in members:
            members.append(pid)
        data["members"] = members

        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
        self._chain_path_cache = path
        return pid

    def leave_chain(self, token):
        """离开配置链。只有最后一个成员离开时才把原始配置还回去。"""
        self._assert_isolated_environment()
        path = self._chain_path()
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except Exception:
            return False

        members = [m for m in (data.get("members") or []) if m != token]
        data["members"] = members

        if members:
            # 还有人要跑：只把自己摘掉，原样保留快照给下一位
            path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
            return False

        # 最后一个：还原，然后删掉链文件
        self.restore(self._decode_snapshot(data.get("original")))
        try:
            path.unlink()
        except OSError:
            pass
        return True

    @staticmethod
    def _encode_snapshot(state):
        """把 snapshot() 的字节转成可 JSON 存的形式。None 表示"原本不存在"。"""
        import base64
        out = {}
        for key, payload in (state or {}).items():
            out[key] = None if payload is None else base64.b64encode(payload).decode("ascii")
        return out

    @staticmethod
    def _decode_snapshot(encoded):
        import base64
        if not isinstance(encoded, dict):
            return None
        out = {}
        for key, value in encoded.items():
            out[key] = None if value is None else base64.b64decode(value.encode("ascii"))
        return out

    # ------------------------------------------------------------ 现状描述
    def describe(self):
        self._check_binding()
        lines = ["  普通配置: %s%s" % (self.local_cfg, "" if self.local_cfg.exists() else "（不存在）")]
        if self._portable_present():
            lines.append("  !! exe 旁存在 .config，拒绝测试；不读取或清理便携数据")
        return "\n".join(lines)

    # ------------------------------------------------------------ 自检
    def prepare(self, purge_portable=False):
        """跑测试之前的自检。

        便携配置在时会顶掉普通配置，测试改了半天其实改的是另一份。
        默认只报告并拒绝运行（静静删掉用户真实的便携数据太危险），
        即使传入 purge_portable=True 也不在普通测试路径自动清掉；
        便携标识存在时 fail-closed，危险 CLI 由 BLOCKED_SAFE 入口拒绝。
        """
        try:
            self._assert_isolated_environment()
        except ConfigGuardError as exc:
            print("!! 配置隔离自检拒绝运行: %s" % exc)
            return False

        return True

    def _assert_isolated_environment(self):
        self._check_binding()
        if self._portable_present():
            raise ConfigGuardError("exe 旁存在 .config 便携标识，拒绝运行，不自动清理")

    def purge_portable(self):
        raise ConfigGuardError("BLOCKED_SAFE: 禁止自动清理便携目录")

    # ------------------------------------------------------------ 快照 / 清空
    def snapshot(self, *, strict=False):
        """原样保留配置字节。

        用 text 模式读会把 CRLF 折成 LF，写回去就成了另一种换行 ——
        内容虽等价，但用户的配置文件不该被测试改动任何一个字节。
        """
        if strict:
            if self._ticket is not None:
                raise ConfigGuardError("上次严格快照尚未还原")
            self._expected = self._current()
            state = {"local": self._expected[2], "portable": None}
            self._ticket = (state, state["local"])
            return state
        self._assert_isolated_environment()
        try:
            payload = self.local_cfg.read_bytes()
        except FileNotFoundError:
            payload = None
        return {"local": payload, "portable": None}

    def clear(self):
        """仅清理已核验隔离根的普通配置。"""
        self._assert_isolated_environment()
        try:
            self.local_cfg.unlink()
        except FileNotFoundError:
            return []
        return [str(self.local_cfg)]

    def watch(self, proc):
        """仅登记本套件直接启动的异步写入者，不按名称猜测进程归属。"""
        if proc is not None:
            self._writers.append(proc)
        return proc

    def require_idle(self):
        if any(proc.poll() is None for proc in self._writers):
            raise ConfigGuardError("配置写入进程仍在运行，保留现场")

    def check_target(self, root):
        # SafeTemp.ensure 会重置现有目录，只允许本轮新生成、尚不存在的目标。
        _check_chain(root.parent)
        if (root.parent != Path(os.environ["TEMP"])
                or not root.name.startswith("Auto7zTest_") or root == self.data_root.parent):
            raise ConfigGuardError("样本目录不属于本轮")
        try:
            root.lstat()
        except FileNotFoundError:
            self._target = root
            return
        raise ConfigGuardError("样本目录已存在，拒绝重置")

    def bind_work(self, root):
        _check_chain(root)
        info = root.stat()
        if root != self._target or not info.st_ino:
            raise ConfigGuardError("样本目录不匹配")
        self._work = root, info.st_dev, info.st_ino
        return root

    def check_work(self, root):
        _check_chain(root)
        info = root.stat()
        if self._work != (root, info.st_dev, info.st_ino):
            raise ConfigGuardError("样本目录身份已变化")

    def finish_work(self, keep, cleanup):
        if self._work is None:
            return
        root = self._work[0]
        self.require_idle()
        self.check_work(root)
        if keep:
            return root  # 由入口统一报告，保留操作不依赖输出流。
        self.cleanup_checked(root, cleanup)

    @staticmethod
    def cleanup_checked(root, cleanup):
        _check_chain(root)
        result = cleanup(root)
        if result and "没能删干净" in result:
            raise ConfigGuardError("临时目录清理失败")
        try:
            root.lstat()
        except FileNotFoundError:
            return
        raise ConfigGuardError("临时目录仍在")

    @staticmethod
    def _file_id(info):
        if not info.st_ino or info.st_nlink != 1 or not stat.S_ISREG(info.st_mode):
            raise ConfigGuardError("无法确认普通配置身份")
        return info.st_dev, info.st_ino, info.st_mode

    def _current(self):
        """严格路径：绑定父目录、文件、权限与原字节；仅明确缺失视为无文件。"""
        self._assert_isolated_environment()
        path = self.local_cfg
        try:
            parent = path.parent.stat()
            if not parent.st_ino:
                raise ConfigGuardError("无法确认配置父目录身份")
            directory = (parent.st_dev, parent.st_ino)
            try:
                before = path.lstat()
            except FileNotFoundError:
                return directory, None, None
            identity = self._file_id(before)
            payload = path.read_bytes()
            after = path.lstat()
            if (self._file_id(after) != identity or before.st_mtime_ns != after.st_mtime_ns
                    or len(payload) != after.st_size):
                raise ConfigGuardError("读取配置期间发生变化")
            return directory, (identity, after.st_mtime_ns), payload
        except OSError as exc:
            raise ConfigGuardError("读取或核验普通配置失败") from exc

    def verify_snapshot(self, state, *, restoring=False):
        if (self._ticket is None or state is not self._ticket[0]
                or set(state) != {"local", "portable"} or state["portable"] is not None
                or (state["local"] is not None and type(state["local"]) is not bytes)
                or state["local"] is not self._ticket[1]):
            raise ConfigGuardError("不是本次完整严格快照")
        self.require_idle()
        current = self._current()
        if restoring and state["local"] is None and current == (self._expected[0], None, None):
            self._expected = current  # 原本没有且确实已不存在，不再尝试删除。
        elif current != self._expected:
            raise ConfigGuardError("配置身份、权限或内容已变化，拒绝覆盖未知修改")

    def write_local(self, state, payload):
        """只有此接口写入且回读成功的字节才归本轮所有。"""
        if type(payload) is not bytes:
            raise ConfigGuardError("需要配置原始字节")
        self.verify_snapshot(state)
        directory, version, current = self._expected
        if payload == current:
            return
        path = self.local_cfg
        touched = False
        try:
            # 禁止 wb 的提前截断；原有文件就地写，保留权限。新建必须独占。
            with path.open("x+b" if version is None else "r+b") as stream:
                identity = self._file_id(os.fstat(stream.fileno()))
                if version is not None and (identity != version[0] or stream.read() != current):
                    raise ConfigGuardError("写入前配置已变化")
                self._assert_isolated_environment()
                parent = path.parent.stat()
                if ((parent.st_dev, parent.st_ino) != directory
                        or self._file_id(path.lstat()) != identity):
                    raise ConfigGuardError("配置路径已被替换")
                stream.seek(0)
                touched = True
                if stream.write(payload) != len(payload):
                    raise ConfigGuardError("配置短写")
                stream.truncate()
            observed = self._current()
            if (observed[0] != directory or observed[1] is None
                    or observed[1][0] != identity or observed[2] != payload):
                raise ConfigGuardError("写入后配置身份或回读不符")
            self._expected = observed
        except (OSError, ConfigGuardError) as exc:
            # 非原子写入可能留下部分内容；仅在原目录仍可信时保全原件，不自动重试覆盖。
            if touched and state["local"] is not None:
                try:
                    self._assert_isolated_environment()
                    parent = path.parent.stat()
                    if (parent.st_dev, parent.st_ino) == directory:
                        copy = path.with_name(path.name + ".restore-" + os.urandom(8).hex())
                        with copy.open("xb") as out:
                            if out.write(state["local"]) != len(state["local"]):
                                raise ConfigGuardError("配置取证副本短写")
                        if copy.read_bytes() != state["local"]:
                            raise ConfigGuardError("配置取证副本回读不符")
                except OSError as error:
                    raise ConfigGuardError("配置写入及取证失败") from error
            raise ConfigGuardError("配置写入或复核失败") from exc

    def restore(self, state, *, strict=False):
        if strict:
            self.verify_snapshot(state, restoring=True)
            if state["local"] is not None:
                self.write_local(state, state["local"])
            elif self._expected[1] is not None:
                try:
                    self.local_cfg.unlink()
                except FileNotFoundError:
                    pass
                except OSError as exc:
                    raise ConfigGuardError("删除本轮普通配置失败") from exc
                if self._current() != (self._expected[0], None, None):
                    raise ConfigGuardError("删除后普通配置仍存在或父目录已变化")
            self._ticket = self._expected = None
            return
        if state is None:
            return
        self._assert_isolated_environment()
        if state.get("portable") is not None:
            raise ConfigGuardError("拒绝写入便携配置")
        self._restore_one(self.local_cfg, state.get("local"))

    @staticmethod
    def _restore_one(path, payload):
        try:
            if payload is None:
                if path.exists():
                    path.unlink()
            else:
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(payload)
        except OSError as e:
            print("  !! 还原配置失败 (%s): %s" % (path, e))


# ---------------------------------------------------------------- 命令行用法

def main():
    ap = argparse.ArgumentParser(description="配置隔离：清空 / 还原被测程序的配置")
    ap.add_argument("--app", required=True, help="被测程序路径（Auto7z.exe）")
    ap.add_argument("--clear", action="store_true", help="已禁用：不清空配置")
    ap.add_argument("--purge-portable", action="store_true", help="已禁用：不清理便携目录")
    ap.add_argument("--show", action="store_true", help="只看现状，不动任何东西")
    args = ap.parse_args()

    # 这些参数原用于清空配置或清理便携目录，现由 BLOCKED_SAFE 拒绝；不能靠
    # 自检把危险入口包装成安全动作。
    if args.clear or args.purge_portable:
        print("BLOCKED_SAFE: --clear/--purge-portable 不在此入口执行破坏性操作")
        return 2

    app = Path(args.app)
    if not app.exists():
        print("找不到被测程序: %s" % app)
        return 2

    try:
        guard = ConfigGuard(app)
    except ConfigGuardError as exc:
        print("配置隔离自检拒绝运行: %s" % exc)
        return 2

    if args.show or not (args.clear or args.purge_portable):
        print("=" * 70)
        print("配置现状")
        print("=" * 70)
        print(guard.describe())
        if not (args.clear or args.purge_portable):
            print("")
            print("加 --clear 清空配置、--purge-portable 删便携数据；两者都没有就只是查看。")
        return 0

    print("=" * 70)
    print("配置清理: %s" % app)
    print("=" * 70)
    print(guard.describe())

    if args.purge_portable:
        print("")
        print("  " + guard.purge_portable())

    if args.clear:
        removed = guard.clear()
        print("")
        if removed:
            for r in removed:
                print("  已删除: %s" % r)
            print("  下次启动由产品重建一份默认配置。")
        else:
            print("  没有可删的配置（本来就不存在）。")

    return 0


if __name__ == "__main__":
    sys.exit(main())
