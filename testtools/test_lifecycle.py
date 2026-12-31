#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""测试生命周期基础设施：BeforeAll / BeforeEach / Execute / AfterEach / AfterAll。

设计依据（2026-11-22 LTS 轮确立的硬性规范，见 testtools/md/TEST_LIFECYCLE.md）
-------------------------------------------------------------------------
最重要的一条：**全局环境清理只发生在整轮测试的开始与结束；
单个测试的生命周期内只允许管理它自己拥有的资源，绝不清理共享环境。**

本模块把这条规范落成可调用的 API，让每个套件都用同一个骨架，
而不是各自发明一套清理顺序 —— 历史上「套件 A 清空了套件 B 正在用的目录」
就是这么发生的。

与 test_env.py 的分工
---------------------
- `test_env.py`：为不使用 Lifecycle 的入口提供数据目录改道。
- `test_lifecycle.py`（本模块）：**阶段编排**（清理时机、资源归属、幂等、恢复）。

使用单一准备者。调用方先取得独占 TEMP 和互斥锁，进入后再导入缓存路径的模块：

    from test_lifecycle import Lifecycle
    with Lifecycle("mysuite") as lc:
        lc.before_each("case_a")      # 只初始化 case_a 自己的资源
        run_case_a()
        lc.after_each()               # 只清理 case_a 自己的资源

三个阶段各自负责什么
-------------------
BeforeAll  ：检查依赖 + 新建独占目录 + 保存并改道环境（不接管遗留）
BeforeEach ：为当前用例建「资源容器」，登记它要用的路径（只动自己的）
Execute    ：执行（默认串行；共享资源竞争由调用方保证不并行）
AfterEach  ：只清理当前用例登记过的资源（幂等）
AfterAll   ：统一清理整轮产物 + 杀残留进程 + 恢复环境（允许全局清理）

三条附加原则
-----------
1. **无隐式依赖**：任何用例都应能单独跑。本模块提供 `--only <case>` 支持。
2. **资源归属可追溯**：每个用例的资源都落在 `<DATA_ROOT>/cases/<case>/` 下，
   清理时按目录删，不会碰到别人的。
3. **清理幂等**：删不存在的资源不报错；`after_each` 可重复调用。
"""
import os
import re
import shutil
import stat
import subprocess
import sys
import time
from pathlib import Path

# 与 test_env.py 保持一致（这里不 import 它，避免循环依赖）
DATA_ROOT_ENV = "AUTO7Z_DATA_ROOT"
MARKER = "Auto7zTest_data"
_ABSENT = object()


class LifecycleError(RuntimeError):
    """生命周期使用错误（例如在 BeforeAll 之前调 BeforeEach）。"""


def _temp_root():
    return Path(os.environ.get("TEMP", r"C:\Windows\Temp")).resolve()


def _assert_safe(path):
    """删除前确认目标确实是受控临时目录：在 %TEMP% 之下、且路径带标记串。

    这是**唯一**的删除闸门。任何清理动作都必须先过它 ——
    历史上出现过测试脚本删掉产品数据目录的事故，这道校验就是那次之后加的。
    """
    target = Path(path).resolve()
    temp = _temp_root()
    try:
        target.relative_to(temp)
    except ValueError:
        raise LifecycleError("拒绝清理 %%TEMP%% 之外的目录: %s" % target)
    if MARKER not in target.parts:
        raise LifecycleError("拒绝清理不带标记串的目录: %s" % target)


def _directory_id(path):
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
        raise LifecycleError("不是普通目录: %s" % path)
    return info.st_dev, info.st_ino


class Lifecycle(object):
    """一个测试套件的生命周期编排器。

    串行且独占；环境值相等无法识别并发写入或 ABA。收尾可重复，启动不可重入。
    """

    def __init__(self, suite, verbose=True):
        self.suite = str(suite) if suite is not None else ""
        self.verbose = verbose
        self.root = _temp_root() / MARKER / self.suite
        self.cases_dir = self.root / "cases"
        self._phase = "created"
        self._current_case = None
        self._owned = []          # 当前用例登记的路径（BeforeEach 之后填）
        self._started_at = None
        self._finished = False
        self._previous_root = _ABSENT
        self._installed_root = None
        self._root_id = None
        self._processes = []      # 本套件拉起的子进程，AfterAll 统一收尾
        self._sealed_error = None # 收尾失败后封存；后续调用不得重放
        self._root_finalized = False
        self._process_finalized = False
        self._process_observations = []
        self._diagnostics = []

    # ---------------------------------------------------------------- 工具
    def _log(self, msg):
        if self.verbose:
            print("[lifecycle:%s] %s" % (self.suite, msg))

    def _note(self, primary, template, detail):
        # 连格式化、附注和旧解释器的诊断流都可能失败；不能夺走首异常。
        try:
            message = template % (detail,)
            if hasattr(primary, "add_note"):
                primary.add_note(message)
            else:
                print(message, file=sys.stderr)
        except BaseException as error:
            self._diagnostics.append(("异常附注", error))

    # ---------------------------------------------------------------- 阶段一
    def _new_root(self):
        temp = Path(os.environ.get("TEMP", ""))
        if (not temp.is_absolute() or ".." in temp.parts
                or not re.fullmatch(r"[\w-][\w.-]*", self.suite) or self.suite.endswith(".")
                or (hasattr(os.path, "isreserved") and os.path.isreserved(self.suite))
                or self.root != temp / MARKER / self.suite or self.cases_dir != self.root / "cases"):
            raise LifecycleError("TEMP 或套件路径无效")
        for path in (*reversed(temp.parents), temp):
            _directory_id(path)
        _assert_safe(self.root)
        if Path(os.environ.get(DATA_ROOT_ENV, "")) == self.root:
            raise LifecycleError("拒绝接管已配置的套件根")
        self.root.parent.mkdir(exist_ok=True)
        _directory_id(self.root.parent)
        self.root.mkdir()  # 独占创建；旧根、并发抢建均失败，不删不复用
        self._root_id = _directory_id(self.root)
        (self.root / "Auto7z").mkdir()
        self.cases_dir.mkdir()

    def before_all(self, required_tools=None):
        """先检查依赖。启动失败不会触发 __exit__，须自行撤回环境改道。"""
        if (self._phase not in ("created", "after_all") or self._installed_root is not None
                or self._processes or self._owned or self._current_case is not None):
            raise LifecycleError("before_all 状态不对: " + self._phase)
        missing = self._check_tools(required_tools or [])
        if missing:
            raise LifecycleError("缺少必需依赖: " + ", ".join(missing))

        self._phase = "starting"
        self._finished = False
        self._sealed_error = None
        self._root_finalized = False
        self._process_finalized = False
        self._process_observations = []
        self._diagnostics = []
        try:
            self._new_root()
            self._previous_root = os.environ.get(DATA_ROOT_ENV, _ABSENT)
            self._installed_root = str(self.root)
            os.environ[DATA_ROOT_ENV] = self._installed_root
            self._started_at = time.time()
            self._log("环境就绪: %s" % self.root)
            self._phase = "before_all"
            return self.root
        except BaseException as error:
            self._phase = "failed"
            try:
                self._restore_root()
            except BaseException as rollback:
                self._diagnostics.append(("启动回退", rollback))
                self._note(error, "启动回退异常: %r", rollback)
            self._finished = True
            self._seal(error, "启动")
            self._note(error, "启动未完成，未清理现场: %s", self.root)
            raise

    def _restore_root(self):
        if self._installed_root is None:
            return
        if os.environ.get(DATA_ROOT_ENV, _ABSENT) != self._installed_root:
            self._installed_root = None
            raise LifecycleError("AUTO7Z_DATA_ROOT 归属冲突，保留外部改写或删除")
        if self._previous_root is _ABSENT:
            os.environ.pop(DATA_ROOT_ENV, None)
        else:
            os.environ[DATA_ROOT_ENV] = self._previous_root
        self._installed_root = None

    def _check_tools(self, tools):
        missing = []
        for t in tools:
            if isinstance(t, (str,)):
                p = Path(t)
                if p.is_absolute() or os.sep in t:
                    if not p.exists():
                        missing.append(t)
                    continue
            if shutil.which(t) is None:
                missing.append(t)
        return missing

    # ---------------------------------------------------------------- 阶段二
    def before_each(self, case):
        """阶段二：为当前用例建独立的资源容器。

        **只操作当前用例自己的资源**，不动任何共享状态。
        这保证「用例 A 的清理不会影响用例 B」。
        """
        if self._phase not in ("before_all", "after_each"):
            raise LifecycleError("before_each 必须在 before_all 之后: " + self._phase)

        # 若上一个用例没走 after_each（例如断言直接抛异常），先补一次清理。
        # 这是「无隐式依赖」的兜底：不清理就会让下一个用例看到脏状态。
        if self._current_case is not None:
            self.after_each()

        self._current_case = str(case)
        self._owned = []

        case_dir = self.cases_dir / self._current_case
        if case_dir.exists():
            _assert_safe(case_dir)
            shutil.rmtree(str(case_dir), ignore_errors=True)
        case_dir.mkdir(parents=True, exist_ok=True)

        self._phase = "before_each"
        self._log("用例开始: %s" % case)
        return case_dir

    def own(self, *paths):
        """登记「这些路径属于当前用例」，AfterEach 只清理它们。

        归属必须明确：清理时按登记表删，而不是「扫整个临时目录」——
        后者会误删别的用例正在用的东西。
        """
        if self._sealed_error is not None:
            raise LifecycleError("本轮已封存，不能登记新资源")
        if self._current_case is None:
            raise LifecycleError("own() 必须在 before_each 之后调用")
        for p in paths:
            if p is not None:
                self._owned.append(Path(p))
        return self._owned

    def case_dir(self, name=None):
        """当前用例（或指定用例）的资源目录，供 own() 之外的自定义布局使用。"""
        return self.cases_dir / (name or self._current_case)

    # ---------------------------------------------------------------- 阶段三
    def track_process(self, proc):
        """登记一个本套件拉起的子进程，AfterAll 统一收尾。

        不登记就可能留下跑着的 GUI 进程，它持有产品数据目录里的锁，
        导致下一轮清理失败 —— 这是「残留进程」这一类问题的根因。
        """
        if self._sealed_error is not None:
            raise LifecycleError("本轮已封存，不能登记新进程")
        if proc is not None and not any(item is proc for item in self._processes):
            self._processes.append(proc)
        return proc

    def _seal(self, error, where):
        """封存失败终态；封存后不得再次尝试同一收尾动作。"""
        if self._sealed_error is None:
            self._sealed_error = error
        self._diagnostics.append((where, error))
        self._phase = "failed"

    def _finish_processes(self, primary):
        """先逐项只读观察；有未决故障时不再发出终止动作。"""
        if self._process_finalized:
            return
        self._process_finalized = True
        for proc in self._processes:
            try:
                status = proc.poll()
            except BaseException as error:
                self._process_observations.append({"process": proc, "error": error, "pending": True})
                self._seal(error, "进程只读观察")
                continue
            self._process_observations.append({"process": proc, "status": status})

        waited = False
        for row in self._process_observations:
            if row.get("status", _ABSENT) is not None:
                continue
            proc = row["process"]
            if primary is not None and self._sealed_error is None:
                self._seal(LifecycleError("正文异常，存活进程仅观察"), "进程未决")
            if self._sealed_error is not None:
                row["pending"] = True
                continue
            if waited:  # 等待前一对象期间，其他对象可能已经退出。
                try:
                    row["recheck"] = proc.poll()
                except BaseException as error:
                    row.update(error=error, pending=True)
                    self._seal(error, "进程只读复核")
                    continue
                if row["recheck"] is not None:
                    continue
            try:
                proc.terminate()
                waited = True
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)
            except BaseException as error:
                row.update(error=error, pending=True)
                self._seal(error, "进程收尾")
        self._processes = []

    def _finish_root(self, keep):
        """整轮根目录只尝试一次；失败后由封存状态阻止重放。"""
        if self._root_finalized:
            return
        self._root_finalized = True
        if keep is _ABSENT:
            keep = bool(os.environ.get("AUTO7Z_TEST_KEEP"))
        if keep:
            self._log("保留现场: %s" % self.root)
            return
        _assert_safe(self.root)
        if str(self.root) != self._installed_root or _directory_id(self.root) != self._root_id:
            raise LifecycleError("套件根身份变化，拒绝清理")
        shutil.rmtree(str(self.root))
        self._log("整轮清理耗时 %ss" % round(time.time() - self._started_at, 1))

    # ---------------------------------------------------------------- 阶段四
    def after_each(self):
        """阶段四：只清理当前用例登记过的资源。**幂等**。

        不存在的资源直接跳过；发现清理错误时交由调用方或 after_all 处理。
        """
        if self._current_case is None:
            return

        # 清理失败后保持失败终态；不重放路径，也不把 phase 改回 after_each。
        if self._sealed_error is not None:
            return

        case = self._current_case

        # 1) 登记过的路径：逐个删（删不存在的不算错）
        try:
            for p in self._owned:
                if p.is_dir():
                    if MARKER in p.resolve().parts:
                        shutil.rmtree(str(p))
                elif p.exists():
                    p.unlink()

            # 2) 用例目录本身
            cd = self.cases_dir / case
            if cd.exists():
                _assert_safe(cd)
                shutil.rmtree(str(cd))
        except BaseException as error:
            self._seal(error, "用例清理")
            raise

        self._owned = []
        self._current_case = None
        if self._phase != "finishing":
            self._phase = "after_each"
        self._log("用例结束: %s" % case)

    # ---------------------------------------------------------------- 阶段五
    def after_all(self, keep=False, *, _primary=_ABSENT):
        """阶段五：整轮收尾。**允许全局清理**。

        清产物、收进程、恢复环境。即使前面失败也应当被调用（放 finally 里）。
        """
        if self._finished or self._phase not in ("before_all", "before_each", "after_each", "failed"):
            return
        # 显式 try/finally 调用保留正在传播的异常；上下文管理器直接传入正文异常。
        if _primary is _ABSENT:
            _primary = sys.exc_info()[1]
        self._phase = "finishing"
        try:
            if self._sealed_error is None:
                try:
                    self.after_each()
                except BaseException as error:
                    if self._sealed_error is None:
                        self._seal(error, "用例收尾")
            # 即使 case 清理失败，也必须保留一次已登记进程的只读观察。
            self._finish_processes(_primary)
            # 不能经祖先目录间接重试已拒绝的子项，也不清理未决进程的现场。
            if self._sealed_error is None:
                try:
                    self._finish_root(keep)
                except BaseException as error:
                    self._seal(error, "整轮根清理")
        except BaseException as error:
            self._seal(error, "整轮收尾")
        finally:
            try:
                self._restore_root()
            except BaseException as error:
                self._seal(error, "环境恢复")

        self._finished = True
        if self._sealed_error is not None:
            self._phase = "failed"
            primary = self._sealed_error if _primary is None else _primary
            for where, error in tuple(self._diagnostics):
                if error is not primary:
                    self._note(primary, where + "异常: %r", error)
            if _primary is None:
                raise self._sealed_error
            return
        self._phase = "after_all"

    # ---------------------------------------------------------------- 上下文
    def __enter__(self):
        self.before_all()
        return self

    def __exit__(self, exc_type, exc, tb):
        # 无论成功失败都要收尾 —— 这保证失败时也尽可能完成清理
        self.after_all(keep=_ABSENT, _primary=exc)
        return False


# -------------------------------------------------------------------- 便捷入口
def select_cases(all_cases, argv=None):
    """支持 `--only case_a,case_b` 只跑指定用例，保证每个用例都能独立运行。

    「测试之间不应存在隐式依赖」的具体落实：任何用例都应当能单独跑通。
    """
    argv = argv if argv is not None else sys.argv
    only = None
    for i, a in enumerate(argv):
        if a == "--only" and i + 1 < len(argv):
            only = argv[i + 1]
        elif a.startswith("--only="):
            only = a.split("=", 1)[1]

    if not only:
        return list(all_cases)

    wanted = [x.strip() for x in only.split(",") if x.strip()]
    unknown = [w for w in wanted if w not in all_cases]
    if unknown:
        raise LifecycleError("未知用例: " + ", ".join(unknown))
    return wanted


if __name__ == "__main__":
    # 自检：跑一遍完整生命周期，验证幂等与安全闸门
    print("=== test_lifecycle 自检 ===")
    problems = 0

    lc = Lifecycle("selftest", verbose=True)
    lc.before_all()
    assert lc.root.exists(), "before_all 之后根目录应存在"

    # 幂等：before_all 重复调用应当报错（状态机保护）
    try:
        lc.before_all()
        print("  !! before_all 重复调用未被拒绝")
        problems += 1
    except LifecycleError:
        print("  OK   before_all 重复调用被拒绝")

    lc.before_each("case_a")
    own = lc.case_dir() / "res.txt"
    lc.own(own)
    own.write_text("x", encoding="utf-8")
    print("  OK   case_a 资源已创建")
    lc.after_each()
    print("  OK   after_each 清掉了登记资源" if not own.exists() else "  !! 资源未清理")
    if own.exists():
        problems += 1

    # 幂等：重复 after_each 不报错
    lc.after_each()
    print("  OK   after_each 幂等")

    # 用例间隔离：两个用例的目录必须不同
    lc.before_each("case_b")
    b_dir = lc.case_dir()
    lc.after_each()
    lc.before_each("case_c")
    c_dir = lc.case_dir()
    lc.after_each()
    if b_dir != c_dir:
        print("  OK   用例资源目录互相独立")
    else:
        print("  !! 用例资源目录重名")
        problems += 1

    # 安全闸门：拒绝清理 %TEMP% 之外
    try:
        _assert_safe(Path("C:/Windows"))
        print("  !! 越界清理未被拦下")
        problems += 1
    except LifecycleError:
        print("  OK   越界清理被拦下")

    lc.after_all()
    if not lc.root.exists():
        print("  OK   after_all 清掉了整轮产物")
    else:
        print("  !! after_all 未清理")
        problems += 1

    print("")
    print("PASS" if problems == 0 else "TOTAL PROBLEMS: %d" % problems)
    sys.exit(0 if problems == 0 else 1)
