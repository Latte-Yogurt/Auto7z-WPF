#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""一键测试入口的串行守卫：谁在跑就拦住谁，跑完自动放开。

## 为什么不能只把锁做在 `test_temp.py` 里

`test_temp.py --run` 是启动器，它**不该持锁** —— 被它拉起的脚本自己就是
一键入口，会取锁；启动器再取一次，子进程就会看到"另一个活着的 PID 占着锁"
（其实那是自己的父进程）而被拒绝，一键测试被自己的启动器挡死。

所以决定权下沉到**真正的一次运行**：每个一键入口在启动时调用一次本模块：

    # 放在 sys.path.insert 之后、任何 import 配置工具之前
    from run_lock import guard_test_run
    guard_test_run(Path(__file__).name)

接入后的行为：

- 没有别的运行 → 取得锁，继续；
- 另一个测试/清理正在跑 → **立刻退出码 2**，并打印是谁、跑了多久、怎么办；
- 父进程已经持锁并把 `AUTO7Z_RUN_LOCK_OWNER` 传了下来 → **继承**，不取锁、
  也不在退出时释放（那是父进程的锁）；
- 本进程结束（正常退出、异常退出、Ctrl+C）→ 锁自动释放（atexit）。

## 为什么用"进程存活"而不是超时来判陈旧

超时会误判：一个跑了 40 分钟的 `splitvol_test` 会被 30 分钟的超时规则当成
死锁，下一个进程就去接管，于是两边同时写临时目录 —— 正是要防的那件事。
改为读锁里的 PID，用 `OpenProcess`+`GetExitCodeProcess` 判活：**进程真死了
才接管**，活着多久都不算陈旧。

## 谁持锁、谁不持

**核心原则：只有"最外层的那一次运行"取锁，里面的一律继承。**

| 入口 | 持锁 | 说明 |
|---|---|---|
| `run_all_tests.py` | **是** | 最外层全量入口，全程独占 |
| `run_regress.py` / `run_system_test.py` / `run_cs_probes.py` / `run_bench.py` / `legacy_suites.py` / `dualcheck.py` | **是**（但被父入口调用时自动转为继承） | 单独跑时它们是外层；被 `run_all_tests.py` 拉起时就是内层 |
| `test_temp.py --run X` | 否 | 纯启动器，X 会自己取 |
| `test_temp.py --run-all` | **是**（被父入口调用时转为继承） | 一批；把继承传给子套件 |
| `clean_test_artifacts.py --yes` | **是**（CLEANUP） | 与 TEST 互斥 |

**继承是怎么判定的**（`guard_test_run` 里的前 15 行）：

```
父进程取锁时把自己 pid 写进 lock 文件；
拉起子进程时把同一个 pid 放进环境变量 AUTO7Z_RUN_LOCK_OWNER；
子进程启动 → 读 lock 文件拿到 owner_pid → 与自己 env 里的值比对：
    相同  → 锁是自家父进程的，**继承**：不取锁、退出时也不释放
    不同  → 真有别人在跑，exit 2 并打印对方是谁
    环境变量缺失 → 按独立运行处理，正常取锁
```

两个容易搞错的点，都已处理：

1. **继承者不能释放锁**。否则子进程一退出就把父进程的运行放开了，
   清理就能趁父进程还在跑时插进来 —— 那正是要防的事。
   所以 `run_all` / `guard_test_run` 的清理都用 `_release_if_owned()`，
   继承来的锁一律不碰。
2. **不能绕过 `guard_test_run` 直接 `acquire_lock`**。直接取会跳过继承判定，
   明明是自家父进程却被自己的锁挡住（实测 `test_temp.run_all` 就这样
   exit 2 过一次）。

于是唯一正确的顺序被强制出来：

    跑测试  →  全部结束后  →  清理
"""
import atexit
import os
import sys

#: 本进程实际持有的锁（继承来的不算，因为不该由我们释放）。
_ACQUIRED = None

#: 本进程是"继承者"（父进程持锁）。
_INHERITED = None


def guard_test_run(script_name, kind=None, quiet=False, redirect_temp=True):
    """一键测试入口的第一行守卫。被占用时 SystemExit(2)。

    参数:
        script_name:   出现在锁文件里的标识，一般传 `Path(__file__).name`。
        kind:          锁类型，默认 TEST。
        quiet:         True 时不打印常规提示。
        redirect_temp: 是否顺便把本进程的 TEMP/TMP 改到受控根（默认 True）。

    **`guard_test_run` 同时负责"位置管理"，不是只负责加锁。**
    每个一键入口的第一行就是它，所以它在这里改 `os.environ`，后续所有代码
    （包括 `test_env.isolated_root`、`safe_ops.SafeTemp`、各检查器的模块级
    常量 `SDK = os.path.join(os.environ["TEMP"], ...)`）读到的都已经是受控根。

    为什么必须在**模块级常量求值之前**做：那些检查器在 import 时就把
    `%TEMP%\\Auto7zTest_data\\xxx` 算进了全局变量。等测到一半再改环境变量，
    已经算好的路径不会跟着变 —— 产物照样落在旧位置。

    返回 dict：成功取得/继承时为锁信息；重复调用幂等。
    """
    global _ACQUIRED, _INHERITED
    if _ACQUIRED is not None or _INHERITED is not None:
        return _ACQUIRED or _INHERITED

    # 延迟导入：守卫必须能在 test_temp 缺失时给出清晰错误，而不是 ImportError 栈。
    try:
        import test_temp
    except Exception as e:  # pragma: no cover - 只在部署不完整时触发
        sys.stderr.write(
            "!! 无法加载 test_temp.py（测试临时目录管理器）: %s\n"
            "   一键测试入口依赖它来保证串行与位置管理。\n" % e)
        raise SystemExit(2)

    # --- 位置管理：把本进程的 TEMP/TMP/TMPDIR 改到受控根 ---
    # 放在取锁之前：取锁本身要创建受控根目录。
    if redirect_temp:
        try:
            root = test_temp.ensure_root()
            for k in test_temp.ENV_KEYS:
                os.environ[k] = str(root)
            if not quiet:
                print("  [run_lock] 临时目录已改道: %s" % root)
        except SystemExit:
            raise
        except Exception as e:
            sys.stderr.write("!! 无法建立受控临时目录: %s\n" % e)
            raise SystemExit(2)

    kind = kind or test_temp.LOCK_TEST

    # 先看是不是"父进程持锁、我被叫来干活"
    inherited_owner = os.environ.get(test_temp.LOCK_INHERIT_ENV, "").strip()
    if inherited_owner:
        cur = test_temp.read_lock()
        try:
            same = cur and int(cur.get("pid")) == int(inherited_owner)
        except (TypeError, ValueError):
            same = False
        if cur and not cur.get("stale") and same:
            _INHERITED = dict(cur)
            _INHERITED["inherited"] = True
            if not quiet:
                print("  [run_lock] 继承父进程的 %s 锁 (owner pid=%s)，本进程不再取锁"
                      % (cur.get("kind"), inherited_owner))
            return _INHERITED
        # 继承变量存在但锁对不上（父进程已退出/锁被接管）：
        # 说明我们成了孤儿，正常去取自己的锁即可，不要沿用失效的继承。
        if not quiet:
            print("  [run_lock] 继承变量 %s=%s 与现有锁不符，按独立运行处理"
                  % (test_temp.LOCK_INHERIT_ENV, inherited_owner))

    try:
        info = test_temp.acquire_lock(kind, script=script_name)
    except SystemExit as e:
        # 把拒绝原因原样打出来，再以 2 结束 —— 调用方（人或 CI）能直接看懂
        sys.stderr.write(str(e) + "\n")
        raise SystemExit(2)

    _ACQUIRED = info
    atexit.register(release_quietly)
    if not quiet:
        print("  [run_lock] 已取得 %s 锁 (pid=%d, script=%s)"
              % (kind, os.getpid(), script_name))
        print("  [run_lock] 临时目录: %s" % test_temp.test_temp_root())
    return info


def release_quietly():
    """释放本进程持有的锁。atexit 用；失败不抛（退出阶段抛了会盖住真正的错误）。

    **继承来的锁一律不释放** —— 那会把父进程的运行一并放开，
    导致清理能在父进程还在跑时插进来。
    """
    global _ACQUIRED
    if _ACQUIRED is None:
        return
    try:
        import test_temp
        test_temp.release_lock()
    except Exception:
        pass
    _ACQUIRED = None


def current_run():
    """当前持有的锁信息（自己取的或继承的都算；没有则 None）。"""
    return _ACQUIRED or _INHERITED


def is_inherited():
    """本次是否只是继承者（不拥有锁）。"""
    return _ACQUIRED is None and _INHERITED is not None
