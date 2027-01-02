#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""把此前「写好但从未接入」的 9 个测试脚本纳入回归。

## 为什么要专门做这件事

2026-11-23 做了一次「检查器是否真的在跑」的审计，发现 19 个测试工具
从未被任何套件引用。逐个核实后，其中 **9 个是真测试脚本**（有 main + 退出码），
它们写好了却孤立地放在目录里，等于不存在。

审计暴露了三个真实问题，全都因为「没人跑」而长期潜伏：

1. **4 个脚本直接崩溃** —— `NameError: safe_rmtree is not defined`。
   某次把 `shutil.rmtree` 批量换成 `safe_rmtree` 时漏了 import。
   如果它们被接入过套件，第一次跑就会暴露。

2. **`password_adopt_test` 挖出一个 P1 产品缺陷** ——
   `AskPasswordAndRetry` 里提前执行了 `UnzipPassword = password;`，
   而该属性是纯内存的（setter 只发通知、不写盘）。于是
   `AdoptVerifiedPassword` 里「值已一致就跳过写盘」的优化误判为已保存，
   配置文件**永远不会被更新**：内存是新密码、磁盘是旧密码，
   下次启动又拿旧密码去试。实测复现（解压成功 rc=0 但配置仍是旧值），
   修复后密码正确回写。

3. **`cmd_real_test` 的 4 项断言是「假失败」** ——
   Runner 没设 `AUTO7Z_DATA_ROOT`、也没写配置文件，于是产品用了默认格式
   **tar.zst**，而断言在找 `*.7z`。表现是「退出码 0、末行『完成：压缩完成』、
   产物=0」，看起来像压缩失败，其实是后缀和断言对不上。

结论：**「写好了」不等于「在跑」。** 本模块把这 9 个脚本逐个接入。
"""
import importlib.util
import re
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
WORKSPACE = HERE.parent

# 串行守卫：本脚本会串行拉起 9 个测试脚本，期间必须独占临时目录。
sys.path.insert(0, str(HERE))
from run_lock import guard_test_run  # noqa: E402
from conout import decode_product_output
from regression_evidence import DUAL_BUILDS, LEGACY_CASES
from run_taskstatetmp import absent, plain
from test_env import child_env
RUN_LOCK = guard_test_run(Path(__file__).name)

# 逐个脚本的执行方式。有些需要额外参数，有些输出格式不同。
CASES = [
    # (文件名, 支持哪个参数, 判定正则, 说明)
    #
    # 六项在模块导入时优先 Release；其中两项虽解析 --config，却不据此重设 EXE。
    # 父进程只分派，独立子进程在 main 前绑定映像并核对子脚本自己报告的路径。
    ("roundtrip_test.py", "bound", r"全部一致", "压缩→解压→SHA256 内容一致性"),
    ("password_adopt_test.py", "bound", r"全部通过", "解压成功后正确密码必须回写配置"),
    ("extract_partial_test.py", "app", r"全部通过", "批量解压失败结论不被后续成功覆盖"),
    ("cmd_escape_test.py", "bound", r"全部通过", "命令行参数转义与格式矩阵"),
    ("cmd_real_test.py", "app", r"全部通过", "真实 cmd 语义（含退出码与相对路径）"),
    ("archive_security_test.py", "bound", r"失败 0", "恶意归档与文件系统边界"),
    ("overwrite_resource_test.py", "bound", r"全部通过", "覆盖行为与资源保护"),
    ("cancel_residue_test.py", "bound", r"全部通过", "取消/强杀后的残留检查"),
    ("heuristic_probe.py", "app", r"0 条", "启发式探测：找不符合预期设计的行为"),
]


def build_image(build):
    if build not in DUAL_BUILDS:
        raise ValueError("无效构建配置")
    app = WORKSPACE / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / build / "Auto7z.exe"
    plain(app, False)
    if not absent(app.parent / ".config"):
        raise RuntimeError("不能使用便携目录")
    return app


def child_command(name, build, support):
    if (name, support) not in [(n, s) for n, s, *_ in CASES] or name not in LEGACY_CASES:
        raise ValueError("未登记的子脚本或映像绑定方式")
    script = HERE / name
    plain(script, False)
    app = build_image(build)
    if support == "app":
        return [sys.executable, str(script), "--app", str(app)]
    if support == "bound":
        return [sys.executable, "-B", str(HERE / "legacy_suites.py"), "--bound-case", name, build, str(app)]
    raise ValueError("缺少显式构建选择")


def bound_case(name, build, image):
    # 只允许持锁调度器的子进程走此分支，不能用参数指定任意模块或映像。
    if not RUN_LOCK.get("inherited") or child_command(name, build, "bound")[-1] != image:
        return 2
    script = HERE / name
    spec = importlib.util.spec_from_file_location(script.stem, script)
    module = importlib.util.module_from_spec(spec)
    sys.argv = [str(script)]
    if name in ("cmd_escape_test.py", "cancel_residue_test.py"):
        sys.argv += ["--config", build]
    spec.loader.exec_module(module)
    if module.ROOT != WORKSPACE or not hasattr(module, "EXE"):
        return 2
    module.EXE = build_image(build)
    return module.main()


def run_one(name, pattern, build, support):
    cmd = child_command(name, build, support)

    # 必须给每个子脚本**自己的**隔离数据根。
    #
    # 早先这里是 env.pop("AUTO7Z_DATA_ROOT")，结果在回归里跑时子脚本
    # 继承了回归自己的 AUTO7Z_DATA_ROOT（regress/ 那个共享目录），
    # 而那个目录正被回归主流程占用 —— 产品的单实例互斥会把子脚本挡掉，
    # 表现为「独立跑 9/9 通过、在回归里却退出码 1」。
    # 必须声明「互斥闸门已由父进程持有」。
    #
    # heuristic_probe.py 等脚本会在开头 claim_checkout() 拿一个全局命名互斥体，
    # 防止两份测试并行互相抢配置与单实例。本模块是被回归**嵌套调用**的，
    # 回归主进程已持有那个互斥体，子脚本一拿就失败，然后打印
    # 「已有另一份 Auto7z 测试正在跑，先等它结束」并返回 2 ——
    # 表现是「独立跑 3 次全通过、在回归里必失败」。
    #
    # config_guard 本来就提供了嵌套调用的正确姿势：父进程通过这个环境变量
    # 声明锁已持有，子进程的 claim_checkout() 直接返回占位句柄 0。
    # 这是官方支持的路径，不是绕过保护。
    # 子脚本使用自己的临时数据根。父层预热的组件不在这些根内，不能当成本例前提。
    # extract_partial / heuristic 自行预热；cmd_real 在本例 C2 释放组件供 C4 核验。
    env = child_env("legacy-%s-%s" % (build, Path(name).stem))
    env["AUTO7Z_TEST_CHECKOUT_INHERITED"] = "1"
    env["AUTO7Z_PROJECT_ROOT"] = str(WORKSPACE)
    # 串行锁同样要向下传：本模块已持 TEST 锁，被拉起的 9 个脚本里若有
    # 一键入口（自己会 guard_test_run），不知道这一点就会 exit 2。
    env["AUTO7Z_RUN_LOCK_OWNER"] = str(RUN_LOCK["pid"])

    try:
        proc = subprocess.run(
            cmd,
            cwd=str(WORKSPACE), env=env,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
            timeout=900,
        )
    except subprocess.TimeoutExpired:
        return False, "超时（900 秒）"

    out = decode_product_output(proc.stdout)[0]
    tail = out.strip().splitlines()[-1] if out.strip() else "(无输出)"

    # 崩溃检测：Python 异常栈比「退出码非 0」更明确
    if "Traceback (most recent call last)" in out:
        m = re.search(r"^(\w*Error): (.+)$", out, re.M)
        return False, "崩溃: %s" % (m.group(0) if m else "未知异常")

    if support == "bound":
        images = [s for s in out.splitlines() if s.startswith("被测程序:")]
        if images != ["被测程序: " + cmd[-1]]:
            return False, "未执行：子脚本映像缺失、重复或与构建不符"
    if re.search(pattern, out) and proc.returncode == 0:
        return True, tail[:70]

    # 失败时把完整输出落盘：只看一行摘要无法定位是哪一环出问题
    #
    # **落盘位置从 testtools/ 改到受控临时目录下的 _reports/**。
    # 早先写 `HERE / "legacy_fail_*.log"`，后果是每跑一次失败的回归就往
    # 源码树里丢一个日志文件 —— 它们既不属于源码、也没人清理，
    # 而且会让「本次运行改动了哪些文件」的核对失效（上一轮就因为
    # 这个文件被重写，导致基线比对出现一个假差异）。
    try:
        import test_temp
        dump = test_temp.reports_dir("legacy") / ("legacy_fail_"
                                                  + Path(name).stem + ".log")
        dump.write_text(out, encoding="utf-8")
    except Exception:
        pass

    fails = re.findall(r"^\s*-\s+(.+)$", out, re.M)
    if fails:
        return False, "失败 %d 项: %s" % (len(fails), fails[0][:50])
    return False, "退出码=%d 末行=%s" % (proc.returncode, tail[:60])


def run_one_with_retry(name, pattern, build, support):
    """失败时重试一次。

    为什么需要重试：本组脚本里有依赖**单实例互斥**与**独占文件占用**的用例
    （heuristic_probe 的单实例交接、cmd_real_test 的占用快速返回）。
    在回归里跑时前面刚有别的测试起进程，互斥锁或句柄可能还没完全释放 ——
    表现为「独立跑 3 次全通过、在回归里偶发 1 项失败」。

    这类失败不是产品问题，也不是脚本问题，是测试间的最小间隔不足。
    重试一次能吃掉这个抖动；若重试仍失败，那就是真问题，照常报出来。
    """
    ok, detail = run_one(name, pattern, build, support)
    if ok or detail.startswith("未执行"):
        return ok, detail

    # 缺乏进程归属证据，重试前也不得按映像名清场。
    import time
    time.sleep(2)
    ok2, detail2 = run_one(name, pattern, build, support)
    if ok2:
        return True, "重试后通过（首次: %s）" % detail[:40]
    return False, detail2


def main():
    print("=" * 74)
    print("历史测试脚本接入检查（9 个此前从未被套件调用的脚本）")
    print("=" * 74)
    print("覆盖 Debug 与 Release 两个构建")

    total = passed = failed = 0
    problems = []

    if tuple(case[0] for case in CASES) != LEGACY_CASES or DUAL_BUILDS != ("Debug", "Release"):
        print("FAIL: 双构建计划缺项、重复或顺序错误")
        return 1
    for build in DUAL_BUILDS:
        print("\n--- %s ---" % build)
        for name, support, pattern, desc in CASES:
            try:
                ok, detail = run_one_with_retry(name, pattern, build, support)
            except (OSError, RuntimeError, ValueError) as exc:
                ok, detail = False, "未执行或环境校验失败: %s" % exc
            total += 1
            mark = "  OK   " if ok else "  !!   "
            print("%s%-28s %s" % (mark, name, detail))
            if ok:
                passed += 1
            else:
                failed += 1
                problems.append((build, name, desc, detail))

    print("")
    print("=" * 74)
    print("共 %d 项，通过 %d，失败 %d" % (total, passed, failed))

    if failed or total != 18:
        print("")
        print("失败明细：")
        for build, name, desc, detail in problems:
            print("  [%s] %s (%s)" % (build, name, desc))
            print("      %s" % detail)
        print("FAIL")
        return 1

    print("PASS")
    return 0


if __name__ == "__main__":
    if sys.argv[1:2] == ["--bound-case"]:
        sys.exit(bound_case(*sys.argv[2:]) if len(sys.argv) == 5 else 2)
    sys.exit(main())
