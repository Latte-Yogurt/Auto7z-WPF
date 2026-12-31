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
5. 收掉遗留被测进程    —— 否则 bin\obj\ 被占用，清理必然 WinError 32
6. 释放 TEST 锁
7. 取 CLEANUP 锁 → 清理 → 释放
```

第 2 步不能省：`longpath_check` 的 D/E 组要读 `Auto7zShell.dll`，
缺了它 20 项变 17 项；而 `Auto7zShell\\build` 恰好是清理目标之一。
所以每次全量跑之前必须重新构建，否则「上一次清理」会毒化「这一次测试」。

第 5 步也不能省：某些套件用 Popen 起 `Auto7z.exe` / `Auto7zGUI.exe` 后只等
主进程退出，GUI 与它 spawn 的子任务仍握着自己的映像文件。进程活着时
`bin\\Debug\\Auto7z.exe` 不可删，rmtree 直接报 WinError 32 ——
这就是「清理器有时删不掉 bin/obj」的真实原因（取决于上一轮跑了哪些套件）。

第 7 步放在最后、且单独取 CLEANUP 锁：确保清理时**没有任何测试在跑**。

## 用法

```powershell
python run_all_tests.py                 # 构建 + 全跑 + 清理
python run_all_tests.py --no-build      # 跳过构建（已有产物时）
python run_all_tests.py --no-clean      # 跑完不清理（留现场排查）
python run_all_tests.py --keep-temp     # 清临时目录与缓存，但保留编译产物
python run_all_tests.py --only run_regress.py,run_system_test.py
python run_all_tests.py --list          # 只列出会跑哪些套件
python run_all_tests.py --args "--large"  # 把参数透传给每个套件
python run_all_tests.py --args "--size-gb 1"  # 例：大文件夹只跑 1 GB 工具链自检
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

# **不写字节码缓存。**
#
# 本脚本自己在 `testtools\` 里，`import run_lock` / `test_temp` 会当场生成
# `testtools\__pycache__\*.pyc`；收尾清理刚把这个目录删掉，父进程再过一会儿
# 又写回去（例如 `do_cleanup` 里的延迟 import），于是"清理成功"之后目录仍在。
# 关掉写入是唯一稳定的办法 —— 不要让清理工具与它自己的清理目标抢同一个目录。
sys.dont_write_bytecode = True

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
    # 手工诊断工具放最前面：它最便宜（几秒），且能立刻抓出"工具自己烂掉"——
    # 后面的套件都用得到这些工具，先确认它们能跑，比跑到一半才发现划算。
    # 它只验可执行性（退出码 + 无未处理异常），不复制各工具的业务判据。
    ("manual_tools_check.py", [], 300,  "手工诊断工具可执行性"),
    ("run_all_summary_test.py", [], 60, "测试入口摘要与退出码"),
    ("test_lifecycle.py",    [], 300,  "测试基础设施自检"),
    ("lifecyclecheck.py",    [], 300,  "生命周期规范 L1–L7"),
    ("cmdcontract_check.py", [], 600,  "命令行参数契约"),
    ("roundtrip_test.py",    [], 900,  "压缩→解压→SHA256 内容一致"),
    ("cmd_escape_test.py",   [], 900,  "参数转义与格式矩阵"),
    ("fsedge_check.py",      [], 900,  "文件系统异常场景"),
    ("nullscan_check.py",    [], 600,  "空引用高置信度扫描"),
    # 配置与任务状态的 .bak 轮替/回退（B1–B7）。
    #
    # **为什么放在这里而不是归进 run_regress**：它测的是一类**结构性质**
    # （备份在内容未变时不得轮替、主文件损坏时必须能从备份恢复），
    # 与 run_regress 的业务断言不同族。放在静态检查之后、并发之前，
    # 是因为它便宜（几次界面启动 + 一个小压缩任务，约 1 分钟），
    # 而它守的缺陷后果很重：`.bak` 被冗余写入刷成主文件的副本之后，
    # 主文件一坏就没有任何可回退的上一代，用户设置会整份丢失。
    ("configbak_test.py",    [], 900,  "配置/状态 .bak 轮替与回退恢复"),
    ("uifreeze_check.py",    [], 600,  "前端外观冻结（XAML 指纹）"),
    ("p1_concurrency_check.py", [], 1200, "P1 并发与失败恢复"),
    ("stress_check.py",      [], 1200, "高频短任务/巨量输出压力"),
    ("run_cs_probes.py",     [], 1800, "C# 当前调度表（34 项）"),
    ("run_bench.py",         [], 1800, "性能基准（不判失败）"),
    ("legacy_suites.py",     [], 2400, "历史脚本接入（9 脚本 × 双构建）"),
    ("run_system_test.py",   [], 2400, "系统端到端"),
    ("run_regress.py",       [], 3600, "主回归"),
    # 强制终止（taskkill / 任务管理器「结束进程」）下的崩溃恢复。
    #
    # **为什么必须独立存在，不能靠 crashrecover_test 顶替**：
    # 那个套件用 `proc.kill()`（Python 的 TerminateProcess），而现场是
    # 任务管理器结束进程 —— 父进程被杀时 7z 子进程往往还在写盘，
    # Windows 还要回收一批句柄，恢复流程面对的磁盘状态并不相同。
    # 2.5.5 之前没有这个套件，crashrecover_test 全绿，而现场「崩溃后残留没被删掉」
    # 与「已完成的归档被删掉」两件事都真实存在。测试绿了不等于功能对。
    #
    # 它同时守住两个方向：该清的清掉、**该留的留下**（算校验值时强杀，
    # 归档已完整落地，绝不能被当残片删除）。只守一边会退化成
    # 「永不清理」或「继续丢数据」。
    #
    # 放在主回归之后：它每个场景都要真压 1~3 GB，属于耗时档。
    ("taskkill_crash_test.py", [], 3600, "强制终止崩溃恢复（taskkill 双向断言）"),
    ("watchdog_test.py",     [], 2400, "看门狗：强杀后自动清理 / 破环 / 图标外行为"),
    # 组合矩阵：运行方式 × 等级 × 分卷 × 格式 × 时长 × 入口，
    # 并且**故意制造故障**（占用/强杀/缺卷）验证产品的异常反应。
    # 放在主回归之后：它是唯一按「矩阵 × 故障注入」成倍放大的套件，
    # 前面的套件已经便宜地拦住了大多数问题，没必要让它先跑。
    ("combo_matrix_test.py", [], 7200, "细粒度全组合矩阵 + 故障/崩溃注入"),
    # 超大文件：默认 50 GB 档（约 13 分钟），`--large` 档 100 GB（约 26 分钟）。
    # 两档都真跑，不再有"1 GB 自检档"：那个档位压缩几十秒就结束，
    # 根本没越过 10 分钟兜底阈值，测不到它要测的缺陷。
    # 需要 1 GB 工具链自检时，显式传 --args "--size-gb 1"。
    #
    # 超时按**全流程**算，不是按单次压缩算：50 GB 档要跑 压缩 + 开校验再压一遍
    # （取消用例）+ 解压回读 + 两次 SHA256，实测吞吐 ~50 MB/s 时约 65~70 分钟。
    # 给到 2 小时留足余量 —— 这里的超时宁松勿紧：掐紧了会把"慢"误报成"卡死"，
    # 而两者是完全不同性质的失败。
    ("huge_file_test.py",    [], 7200, "超大文件稳定性（默认 50 GB 档）"),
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
        script = SHELL_DIR / "buildtool" / "buildtool.py"
        if script.is_file():
            # 用当前解释器跑，不依赖 PATH 里的 python —— 套件本身也是 python 起的。
            code, out, err, _ = run_cmd([sys.executable, str(script)],
                                        cwd=script.parent, timeout=900, echo=False)
            if not buildtool.is_file():
                return False, ["buildtool.exe 编译失败（退出码 %d）" % code]
        else:
            return False, ["缺少 buildtool.py，无法构建外壳扩展"]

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
        # 套件自己的缺省档由它自己决定（huge_file_test 缺省 50 GB），
        # 本入口不再注入任何兜底参数 —— 早先这里偷偷加 `--fast`，
        # 于是"默认全量跑"其实只跑了 1 GB 自检，等于没测大文件。
        argv_final = list(argv) + list(extra_args)

        code, out, err, dt = run_cmd(
            [sys.executable, str(script)] + argv_final,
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

#: 测试会启动、且退出时不一定被收干净的被测进程。
#:
#: 为什么要在这里杀：这些进程的映像在 `bin\`、`obj\` 里，只要还活着，
#: 对应目录就删不掉（WinError 32）—— 那是「清理器有时删不掉 bin/obj」的
#: 实际主因。只杀这些**项目自己的**进程名，不碰 7z.exe（那是外部工具，
#: 且产品可能正在用它；强杀会污染正在跑的任务）。
#:
#: `Auto7zWatchdog.exe` 必须在这里。
#:
#: 它不是"顺手加上"的：看门狗的存活时间**等于被测进程的整个生命周期**，
#: 而任何一次 `taskkill /F` 崩溃用例结束之后，看门狗都会拉起一个恢复实例。
#: 若测试在这一刻收尾，留下的看门狗就会一直等那个已经不存在的 PID ——
#: 它是 `WaitForExit` 阻塞在句柄上，不会自己超时。下一次跑测试时
#: 它仍然挂着，并且**继续持有 Auto7zWatchdog.exe 的映像**，于是 `bin\`
#: 删不掉，收尾清理报 WinError 32。这正是本清单存在的理由。
STRAY_PROCESS_NAMES = ("Auto7z.exe", "Auto7zGUI.exe", "Auto7zWatchdog.exe")


def reap_stray_products(verbose=True):
    """结束测试遗留的被测进程。返回被杀掉的进程名列表。

    用 `taskkill /F /IM <name> /T`：`/T` 连子进程一起收（GUI 会 spawn 7z）。
    taskkill 找不到进程时退出码非 0，这不算错误 —— 绝大多数时候本来就没有。
    """
    killed = []
    for name in STRAY_PROCESS_NAMES:
        try:
            r = subprocess.run(["taskkill", "/F", "/IM", name, "/T"],
                               capture_output=True, text=True,
                               encoding="utf-8", errors="replace", timeout=60)
        except (OSError, subprocess.SubprocessError):
            continue
        # 成功时 taskkill 输出 "成功: ..."（中/英系统措辞不同），
        # 失败时输出 "没有找到..." —— 用退出码 + 是否含 SUCCESS 判断不可靠，
        # 用"退出码为 0"即可：0 表示确实终止了至少一个进程。
        if r.returncode == 0:
            killed.append(name)
    if killed and verbose:
        print("  [reap] 已结束测试遗留进程: %s" % ", ".join(killed))
    return killed


def do_cleanup(keep_build=False):
    """跑清理脚本。返回 (ok, 说明)。"""
    script = HERE / "clean_test_artifacts.py"
    if not script.is_file():
        return False, "找不到 clean_test_artifacts.py"
    args = [sys.executable, str(script), "--yes"]
    if keep_build:
        # `--keep-temp` 的语义是"保留**编译产物**"，不是"保留所有非 temp 的东西"。
        # 缓存（`__pycache__` / 基线 / *_wpftmp.csproj）属于生成物而非编译产物，
        # 必须照清 —— 早先这里只传 `--only temp`，于是 --keep-temp 跑完
        # `testtools\__pycache__` 一定残留，看起来像"清理器删不掉 __pycache__"。
        args += ["--only", "temp,cache"]
    code, out, err, dt = run_cmd(args, cwd=HERE, timeout=900, echo=False)
    tail = [ln for ln in (out or "").strip().splitlines() if ln.strip()]
    keep = [ln for ln in tail if ("删除" in ln and "项" in ln) or "报告:" in ln]
    if not keep:
        keep = tail[-5:]
    return code == 0, "\n".join(keep)


def conclusion_result(failed, clean_ok, no_clean):
    """汇总套件与清理状态，避免把显式跳过清理误报成已清理。"""
    if failed:
        return "有套件失败，见上。", 1
    if no_clean:
        return "全部通过；按 --no-clean 保留临时产物，未执行清理。", 0
    if clean_ok:
        return "全部通过，已清理。", 0
    return "测试通过，但清理未完成。", 1


def main(argv=None):
    ap = argparse.ArgumentParser(
        description="一键跑完全部测试，最后统一清理",
        formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--no-build", action="store_true", help="跳过前置构建")
    ap.add_argument("--no-release", action="store_true", help="只构建 Debug")
    ap.add_argument("--no-clean", action="store_true", help="跑完不清理（留现场）")
    ap.add_argument("--keep-temp", action="store_true",
                    help="清临时目录与缓存，但保留编译产物（--only temp,cache）")
    ap.add_argument("--only", metavar="NAMES", action="append", default=None,
                    help="只跑逗号分隔的套件名（如 run_regress.py,run_system_test.py）")
    ap.add_argument("--list", action="store_true", help="只列出会跑哪些套件")
    ap.add_argument("--args", metavar="ARGS", default="",
                    help="追加给每个套件的参数（空格分隔）")
    a = ap.parse_args(argv)

    only = None
    known_names = {name for name, _argv, _timeout, _desc in SUITES}
    # 仅未指定表示全部；重复传参时逐项验证，仍以最后一项为准。
    for selection in a.only or ():
        only = {x.strip() for x in selection.split(",") if x.strip()}
        if not only:
            print("!! --only 不能为空")
            return 2
        unknown = sorted(only - known_names)
        if unknown:
            print("!! --only 含未知套件: %s" % ", ".join(unknown))
            print("   可选值: %s" % ", ".join(sorted(known_names)))
            return 2

    if a.list:
        print("会依次跑这些套件（按此顺序）：")
        for i, (name, argv_, timeout, desc) in enumerate(SUITES, 1):
            print("  %2d. %-24s %-38s 超时 %ds" % (i, name, desc, timeout))
        print()
        print("跑完统一清理: clean_test_artifacts.py --yes")
        return 0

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
    results = run_suites(only=only, extra_args=extra)
    if not results:
        print("!! 没有选中任何套件，拒绝继续（避免零项假绿）")
        return 2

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
        # **先收掉测试留下的被测进程，再清理。**
        #
        # 这是 `bin` 目录"有时删不掉"的实际主因：某些套件用 Popen 起
        # `Auto7z.exe` 后只等主进程退出，GUI/子任务进程仍握着自己的映像文件，
        # 于是 `bin\Debug\Auto7z.exe` 不可删，rmtree 报 WinError 32。
        # 不杀这些进程直接清理，失败就是必然，只是"有时"而已 ——
        # 取决于上一轮跑了哪些套件。
        reap_stray_products()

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
    message, exit_code = conclusion_result(bool(failed), clean_ok, a.no_clean)
    print("结论：" + message)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
