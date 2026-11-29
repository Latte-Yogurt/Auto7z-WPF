#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""一键跑完全部测试，**最后统一清理**。

## 为什么需要它

各套件自己清理临时产物，会遇到两个反复出现的问题：

1. **清理时机不对**。某个套件跑完就把受控根删掉，下一个套件随即发现
   「前置条件没了」—— `uifreeze_check` 的 XAML 基线、`longpath_check` 依赖的
   `Auto7zShell.dll`，都因此让回归报出「项数变了」这种与产品无关的失败。
2. **单项清理彼此打架**。清理是全局动作，它删的是所有套件共用的东西；
   由"跑完自己那一份"的局部代码来触发，天然会误伤。

所以把**调度**与**收尾**收到一个入口：

    构建 → 依次跑全部套件 → 全部结束后清理一次

单项测试因此不需要再自己删临时文件，只管跑。

## 执行顺序（每一步都有原因）

```
1. 取 TEST 锁          —— 全程独占，清理插不进来
2. 前置构建            —— Debug / Release / Auto7zShell.dll
3. 依次跑套件          —— 串行，互不抢单实例与配置
4. 汇总                —— 逐项列出通过/失败/耗时
5. 释放 TEST 锁
6. 取 CLEANUP 锁 → 清理 → 释放
```

第 2 步不能省：`longpath_check` 的 D/E 组要读 `Auto7zShell.dll`，
缺了它 20 项变 17 项；而 `Auto7zShell\\build` 恰好是清理目标之一。
所以每次全量跑之前必须重新构建，否则「上一次清理」会毒化「这一次测试」。

第 6 步放在最后、且单独取 CLEANUP 锁：确保清理时**没有任何测试在跑**。

## 用法

```powershell
python run_all_tests.py                 # 构建 + 全跑 + 清理
python run_all_tests.py --no-build      # 跳过构建（已有产物时）
python run_all_tests.py --no-clean      # 跑完不清理（留现场排查）
python run_all_tests.py --keep-temp     # 清理临时目录，但保留编译产物
python run_all_tests.py --only run_regress.py,run_system_test.py
python run_all_tests.py --list          # 只列出会跑哪些套件
```

退出码：0 = 全部通过且清理成功；1 = 有套件失败；2 = 前置条件不满足。
"""
import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent
PROJECT = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF"
SHELL_DIR = WORKSPACE / "Auto7zShell"

sys.path.insert(0, str(HERE))

# 串行守卫：本脚本是"一次完整运行"，要独占临时目录。
from run_lock import guard_test_run  # noqa: E402

# MSBuild 通常不在 PATH 上，按 VS2022 各版本的默认路径探测。
MSBUILD_CANDIDATES = [
    r"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
    r"C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe",
    r"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
    r"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe",
]

VCVARS_CANDIDATES = [
    r"C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat",
    r"C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat",
    r"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat",
    r"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat",
]

#: 要跑的套件，按「快的先跑、慢的放后」排序。
#:
#: 每个条目：(脚本名, 附加参数, 超时秒数, 一句话说明)
SUITES = [
    ("test_lifecycle.py",    [], 300,  "测试基础设施自检"),
    ("lifecyclecheck.py",    [], 300,  "生命周期规范 L1–L7"),
    ("cmdcontract_check.py", [], 600,  "命令行参数契约"),
    ("roundtrip_test.py",    [], 900,  "压缩→解压→SHA256 内容一致"),
    ("cmd_escape_test.py",   [], 900,  "参数转义与格式矩阵"),
    ("fsedge_check.py",      [], 900,  "文件系统异常场景"),
    ("nullscan_check.py",    [], 600,  "空引用高置信度扫描"),
    ("uifreeze_check.py",    [], 600,  "前端外观冻结（XAML 指纹）"),
    ("p1_concurrency_check.py", [], 1200, "P1 并发与失败恢复"),
    ("stress_check.py",      [], 1200, "高频短任务/巨量输出压力"),
    ("run_cs_probes.py",     [], 1800, "C# 探针全套"),
    ("run_bench.py",         [], 1800, "性能基准（不判失败）"),
    ("legacy_suites.py",     [], 2400, "历史脚本接入（9 脚本 × 双构建）"),
    ("run_system_test.py",   [], 2400, "系统端到端"),
    ("run_regress.py",       [], 3600, "主回归"),
]

#: 跑完不判失败（只提供参考值）的套件。
NON_BLOCKING = {"run_bench.py"}


def find_first(paths):
    for p in paths:
        if Path(p).is_file():
            return Path(p)
    return None


def run_cmd(cmd, cwd, timeout=1800, echo=True, env=None):
    """跑一个命令，返回 (exit, stdout, stderr, 秒)。"""
    if echo:
        print("    $ %s" % " ".join(str(c) for c in cmd))
    t0 = time.time()
    try:
        r = subprocess.run([str(c) for c in cmd], cwd=str(cwd), env=env,
                           capture_output=True, text=True,
                           encoding="utf-8", errors="replace",
                           timeout=timeout)
        dt = time.time() - t0
        return r.returncode, r.stdout or "", r.stderr or "", dt
    except subprocess.TimeoutExpired:
        return 124, "", "timeout after %ss" % timeout, time.time() - t0
    except Exception as e:
        return 1, "", str(e), time.time() - t0


# ---------------------------------------------------------------------------
# 1. 前置构建
# ---------------------------------------------------------------------------

def ensure_build(need_release=True):
    """构建 Debug、Release 与外壳扩展。返回 (ok, 说明列表)。

    为什么每次全量跑都要构建：`Auto7zShell\\build`、`obj`、`bin` 都是
    **清理目标**。上一次运行结束时它们是空的；不重新构建，这次的
    `longpath_check`（要 DLL）、`Release 交付物审计`（要 bin\\Release）都会失败，
    而失败原因与产品无关 —— 正是要消灭的那类噪音。
    """
    notes = []
    msbuild = find_first(MSBUILD_CANDIDATES)
    if msbuild is None:
        return False, ["找不到 MSBuild.exe（需要 VS2022 或 Build Tools）"]

    sln = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF.sln"
    if not sln.is_file():
        return False, ["找不到解决方案: %s" % sln]

    configs = ["Debug"] + (["Release"] if need_release else [])
    for cfg in configs:
        print("  [build] MSBuild %s ..." % cfg)
        code, out, err, dt = run_cmd(
            [msbuild, str(sln), "/t:Rebuild", "/p:Configuration=" + cfg,
             "/v:minimal", "/nologo"],
            cwd=WORKSPACE, timeout=1800, echo=False)
        if code != 0:
            tail = "\n".join((out + err).strip().splitlines()[-12:])
            return False, ["%s 构建失败（退出码 %d）" % (cfg, code), tail]
        notes.append("%s 构建 OK（%.1fs）" % (cfg, dt))

    # 外壳扩展
    print("  [build] Auto7zShell.dll ...")
    buildtool = SHELL_DIR / "buildtool" / "buildtool.exe"
    if not buildtool.is_file():
        bat = SHELL_DIR / "buildtool" / "buildtool.bat"
        if bat.is_file():
            code, out, err, _ = run_cmd(["cmd", "/c", str(bat)],
                                        cwd=bat.parent, timeout=900, echo=False)
            if not buildtool.is_file():
                return False, ["buildtool.exe 编译失败（退出码 %d）" % code]
        else:
            return False, ["缺少 buildtool.bat，无法构建外壳扩展"]

    vcvars = find_first(VCVARS_CANDIDATES)
    args = [str(buildtool), "--clean"]
    if vcvars:
        args += ["--vcvars", str(vcvars)]
    code, out, err, dt = run_cmd(args, cwd=SHELL_DIR, timeout=900, echo=False)
    product = SHELL_DIR / "build" / "Auto7zShell.dll"
    if not product.is_file():
        tail = "\n".join((out + err).strip().splitlines()[-12:])
        return False, ["外壳扩展构建失败（退出码 %d）" % code, tail]
    notes.append("Auto7zShell.dll 构建 OK（%.1fs）" % dt)

    # 部署到被测程序旁边：组件按同目录找主程序
    for cfg in configs:
        dst_dir = PROJECT / "bin" / cfg
        if dst_dir.is_dir():
            try:
                shutil.copy2(str(product), str(dst_dir / "Auto7zShell.dll"))
            except OSError as e:
                notes.append("部署到 bin\\%s 失败: %s" % (cfg, e))
    return True, notes


# ---------------------------------------------------------------------------
# 2. 跑套件
# ---------------------------------------------------------------------------

def run_suites(only=None, extra_args=None):
    """依次跑套件。返回结果列表。"""
    results = []
    extra_args = extra_args or []
    # 把锁"传下去"：本进程已持 TEST 锁，子套件里也有一键入口（会 guard_test_run）。
    # 不告诉它们"锁是父进程的"，它们就会看到父进程的锁还活着而 exit 2 ——
    # 表现是「单独跑通过、在这里报退出码 2」。
    child_env = dict(os.environ)
    child_env["AUTO7Z_RUN_LOCK_OWNER"] = str(os.getpid())

    for name, argv, timeout, desc in SUITES:
        if only and name not in only:
            continue
        script = HERE / name
        if not script.is_file():
            print("\n=== %-24s 跳过：脚本不存在 ===" % name)
            results.append({"suite": name, "desc": desc, "exit": None,
                            "seconds": 0.0, "note": "脚本不存在"})
            continue

        print("\n" + "=" * 74)
        print("=== %s —— %s" % (name, desc))
        print("=" * 74)
        t0 = time.time()
        code, out, err, dt = run_cmd(
            [sys.executable, str(script)] + list(argv) + list(extra_args),
            cwd=HERE, timeout=timeout, echo=False, env=child_env)
        # 只打尾部，避免刷屏
        tail = [ln for ln in (out or "").strip().splitlines() if ln.strip()][-8:]
        for ln in tail:
            print("  | " + ln)
        if err.strip():
            etail = [ln for ln in err.strip().splitlines() if ln.strip()][-3:]
            for ln in etail:
                print("  ! " + ln)
        print("  -> exit=%s  %.1fs" % (code, dt))
        results.append({"suite": name, "desc": desc, "exit": code,
                        "seconds": round(dt, 1), "tail": tail})
    return results


# ---------------------------------------------------------------------------
# 3. 收尾清理
# ---------------------------------------------------------------------------

def do_cleanup(keep_build=False):
    """跑清理脚本。返回 (ok, 说明)。"""
    script = HERE / "clean_test_artifacts.py"
    if not script.is_file():
        return False, "找不到 clean_test_artifacts.py"
    args = [sys.executable, str(script), "--yes"]
    if keep_build:
        args += ["--only", "temp"]
    code, out, err, dt = run_cmd(args, cwd=HERE, timeout=900, echo=False)
    tail = [ln for ln in (out or "").strip().splitlines() if ln.strip()]
    keep = [ln for ln in tail if ("删除" in ln and "项" in ln) or "报告:" in ln]
    if not keep:
        keep = tail[-5:]
    return code == 0, "\n".join(keep)


# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

def main(argv=None):
    ap = argparse.ArgumentParser(
        description="一键跑完全部测试，最后统一清理",
        formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--no-build", action="store_true", help="跳过前置构建")
    ap.add_argument("--no-release", action="store_true", help="只构建 Debug")
    ap.add_argument("--no-clean", action="store_true", help="跑完不清理（留现场）")
    ap.add_argument("--keep-temp", action="store_true",
                    help="清理临时目录但保留编译产物（--only temp）")
    ap.add_argument("--only", metavar="NAMES", default="",
                    help="只跑逗号分隔的套件名（如 run_regress.py,run_system_test.py）")
    ap.add_argument("--list", action="store_true", help="只列出会跑哪些套件")
    ap.add_argument("--args", metavar="ARGS", default="",
                    help="追加给每个套件的参数（空格分隔）")
    a = ap.parse_args(argv)

    if a.list:
        print("会依次跑这些套件（按此顺序）：")
        for i, (name, argv_, timeout, desc) in enumerate(SUITES, 1):
            print("  %2d. %-24s %-38s 超时 %ds" % (i, name, desc, timeout))
        print()
        print("跑完统一清理: clean_test_artifacts.py --yes")
        return 0

    only = set(x.strip() for x in a.only.split(",") if x.strip())
    extra = a.args.split() if a.args.strip() else []

    # 全程持 TEST 锁：清理插不进来
    guard_test_run(Path(__file__).name)

    t_all = time.time()
    print("=" * 74)
    print("Auto7z 全量测试")
    print("受控临时目录: %s" % os.environ.get("TEMP"))
    print("=" * 74)

    # ---- 1. 前置构建 ----
    if not a.no_build:
        print("\n########## 前置构建 ##########")
        ok, notes = ensure_build(need_release=not a.no_release)
        for n in notes:
            print("  " + n if "\n" not in n else n)
        if not ok:
            print("\n!! 前置构建失败，无法继续：")
            for n in notes:
                print("   " + n)
            print("\n提示：加 --no-build 可跳过构建（前提是已有产物）。")
            return 2
    else:
        print("\n（--no-build：跳过前置构建）")

    # ---- 2. 跑套件 ----
    results = run_suites(only=only or None, extra_args=extra)

    # ---- 3. 汇总 ----
    print("\n" + "=" * 74)
    print("全量测试汇总")
    print("=" * 74)
    failed = []
    for r in results:
        code = r["exit"]
        if code is None:
            mark = "SKIP"
        elif code == 0:
            mark = "OK  "
        elif r["suite"] in NON_BLOCKING:
            mark = "WARN"
        else:
            mark = "FAIL"
            failed.append(r["suite"])
        print("  [%s] %-24s %-34s exit=%-4s %6.1fs"
              % (mark, r["suite"], r["desc"], code, r["seconds"]))
    print()
    print("套件 %d 个：通过 %d，失败 %d，跳过 %d"
          % (len(results),
             sum(1 for r in results if r["exit"] == 0),
             len(failed),
             sum(1 for r in results if r["exit"] is None)))
    if failed:
        print("失败套件: %s" % ", ".join(failed))

    # ---- 4. 收尾清理（最后一步，且全程无测试在跑）----
    clean_ok = True
    if a.no_clean:
        print("\n（--no-clean：跳过清理，临时文件保留在 %s）" % os.environ.get("TEMP"))
    else:
        print("\n########## 收尾清理 ##########")
        # **先放掉 TEST 锁，再让清理去取 CLEANUP 锁。**
        # 两个锁互斥正是为了防止"边测边清"；但这里是**我们自己**持有 TEST 锁，
        # 不放就永远清不了（实测会被自己的锁挡住并 exit 2）。
        # 必须先确保所有子进程都已结束（run_suites 是同步调用，此时已全部退出），
        # 然后交出 TEST、让清理独占。
        try:
            from run_lock import release_quietly as _rel
            _rel()
            print("  [lock] 已释放 TEST 锁，交给清理")
        except Exception as e:
            print("  [lock] 释放 TEST 锁失败: %s" % e)
        clean_ok, msg = do_cleanup(keep_build=a.keep_temp)
        for ln in msg.splitlines():
            print("  " + ln)
        if not clean_ok:
            print("  !! 清理未完全成功，见上方输出")

    total = time.time() - t_all
    print("\n总耗时 %.1f 分钟" % (total / 60.0))
    if not failed and clean_ok:
        print("结论：全部通过，已清理。")
        return 0
    if failed:
        print("结论：有套件失败，见上。")
        return 1
    print("结论：测试通过，但清理未完成。")
    return 1


if __name__ == "__main__":
    sys.exit(main())
