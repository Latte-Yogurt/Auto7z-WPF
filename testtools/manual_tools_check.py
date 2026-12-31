#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""手工诊断工具的**串联入口**：把原先"只能手工敲"的工具接进一键测试。

## 为什么要这个文件

`testtools/` 里有一批工具**设计上就是给人手工敲的**（打印注册状态、对比注册表结构、
测管道可行性……）。它们没有断言、不进回归，于是长期处于"存在但从不执行"的状态 ——
真坏了也没人知道（历史上就出现过「4 个工具一调用就 NameError」）。

把它们删掉是错的：排障时没有替代品。让它们继续沉睡也是错的：坏了发现不了。
所以折中成一个**只测"还跑得起来"**的入口：

    • 不复刻各工具的业务判据；
    • 检查能否跑完、退出码是否允许，以及输出中是否有指定异常标记；
    • 冒烟失败只表示没通过这些检查，不判断是工具还是产品的问题。

## 判据（刻意只到这一步）

    通过 = 退出码在允许集合内，且输出里没有 traceback / 未处理异常标记

**不**断言输出内容对不对 —— 那是这些工具各自的领域知识，
一旦在这里复制一遍它们的判据，两边就会漂移（这正是 `deadcode.py` 盲区那类问题的翻版）。

## 用法

    python manual_tools_check.py              # 跑全部
    python manual_tools_check.py --list       # 只列出会跑什么
    python manual_tools_check.py --only check_reg.py,diff_reg.py

退出码：0 = 全部能跑；1 = 有工具跑不起来。
"""
import argparse
import os
import re
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
PY = sys.executable

#: 异常文本特征。合并输出中命中即判冒烟失败，不据此归因。
CRASH_MARKERS = [
    "Traceback (most recent call last)",
    "System.NullReferenceException",
    "Unhandled exception",
    "未处理异常",
]


def _app_path():
    """定位被测程序：优先 Debug，其次 Release。"""
    for cfg in ("Debug", "Release"):
        p = PROJECT / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / cfg / "Auto7z.exe"
        if p.is_file():
            return p
    return None


#: (脚本, 需要的额外参数类型, 允许的退出码, 一句话说明)
#:
#: `arg` 取值：
#:   None        —— 本入口不传额外参数（包括故意缺参的用例）
#:   "app"       —— 需要传被测程序路径（第一参数）
#: 退出码用集合表示：这些工具里有的"总是 0"（纯打印），有的"0/1/2 都是正常"
#: （如 replay_session_edits 缺参时 argparse 返 2）。
TOOLS = [
    ("check_reg.py", None, {0},
     "打印外壳扩展注册状态（只读诊断）"),
    ("diff_reg.py", None, {0},
     "7-Zip 与 Auto7z 的注册表结构对比（只读诊断）"),
    ("ack_negative_test.py", None, {0, 1},
     "负向验证：接收方不回 ACK 时必须判失败"),
    ("raw_pipe_test.py", None, {0},
     "裸管道实验：长度前缀、载荷与 ACK 全部匹配"),
    ("mutation_runner.py", None, {0, 1, 2},
     "通用变异夹具（无 patch.json 时应打印用法并以 2 退出）"),
    ("replay_session_edits.py", None, {0, 1, 2},
     "从会话日志重放补丁（缺参时 argparse 以 2 退出）"),
]


def run_tool(script, arg_kind, allowed, timeout=180):
    """跑一个工具，返回 (ok, detail)。"""
    path = HERE / script
    if not path.is_file():
        return False, "脚本不存在"

    cmd = [PY, str(path)]
    if arg_kind == "app":
        app = _app_path()
        if app is None:
            return False, "缺少被测程序（先构建）"
        cmd.append(str(app))

    env = dict(os.environ)
    # 尝试把 test_temp.ENV_KEYS 指向受控根；设置异常时仍继续，不能保证隔离成功。
    try:
        import test_temp
        root = test_temp.ensure_root()
        for k in test_temp.ENV_KEYS:
            env[k] = str(root)
    except Exception:
        pass

    t0 = time.time()
    try:
        r = subprocess.run(cmd, cwd=str(HERE), capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=timeout,
                           env=env)
    except subprocess.TimeoutExpired:
        return False, "超时 %ss" % timeout
    dt = time.time() - t0

    out = (r.stdout or "") + (r.stderr or "")
    code = r.returncode

    crashed = [m for m in CRASH_MARKERS if m in out]
    if crashed:
        return False, "未处理异常（%s）exit=%s" % (crashed[0], code)
    if code not in allowed:
        return False, "退出码 %s 不在允许集合 %s" % (code, sorted(allowed))

    first = ""
    for ln in out.splitlines():
        s = ln.strip()
        if s and not s.startswith("="):
            first = s[:54]
            break
    return True, "exit=%s %.1fs%s" % (code, dt, ("  " + first) if first else "")


def main():
    ap = argparse.ArgumentParser(description="手工诊断工具串联入口")
    ap.add_argument("--list", action="store_true")
    ap.add_argument("--only", default="")
    ap.add_argument("--verbose", action="store_true")
    a = ap.parse_args()

    only = {x.strip() for x in a.only.split(",") if x.strip()}
    tools = [t for t in TOOLS if not only or t[0] in only]

    if a.list:
        print("手工诊断工具（只验「还跑得起来」，不断言业务结论）：")
        for s, kind, allowed, desc in TOOLS:
            print("  %-28s %-42s 允许退出码=%s" % (s, desc, sorted(allowed)))
        return 0

    print("=" * 72)
    print("手工诊断工具串联检查")
    print("只断言：能跑完、退出码符合、无未处理异常")
    print("=" * 72)

    passed, failed = 0, []
    for script, kind, allowed, desc in tools:
        ok, detail = run_tool(script, kind, allowed)
        mark = "通过" if ok else "失败"
        print("  [%s] %-28s %s" % (mark, script, detail))
        if a.verbose and not ok:
            print("        说明: %s" % desc)
        if ok:
            passed += 1
        else:
            failed.append(script)

    print("")
    print("=" * 72)
    print("汇总: %d 项，通过 %d，失败 %d" % (len(tools), passed, len(failed)))
    print("=" * 72)
    if failed:
        print("跑不起来的工具: %s" % ", ".join(failed))
        print("这些工具未接入自动化已久，损坏不会被其它套件发现 —— 请修复或删除。")
        return 1
    print("全部工具可正常执行 ✓")
    return 0


if __name__ == "__main__":
    sys.exit(main())
