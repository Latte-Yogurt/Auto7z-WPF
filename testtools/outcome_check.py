#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""验证 CommandOutcome 五态语义（GPT6 建议第 1 条的落实）。

## 背景

GPT6 指出 `Succeeded` 把退出码 0 和 1 都当成功，建议区分：
完全成功 / 警告或部分成功 / 完全失败 / 用户取消 / 超时。

核实结论：`Succeeded` 的语义是「7-Zip 跑完了、产物出来了」（含 exit 1），
而「是否完全成功」由 `HasWarning` 承载，调用方两条路径都在用 ——
所以「部分成功被报成完全成功」并没有发生。

但**命名确实容易误读**。现在加了显式的 `CommandOutcome` 枚举把结论明确化：
    Success / Partial / Failed / Cancelled / TimedOut

本脚本验证：真实操作下 Outcome 的取值与命令行退出码是否一致。

## 验证矩阵

| 场景 | 期望 Outcome | 期望退出码 |
|---|---|---|
| 正常压缩 | Success | 0 |
| 部分文件被占用（7z exit=1） | Partial | 1 |
| 输入不存在 | Failed | 2 |
| 加密包无密码 | Failed 或要求密码 | 非 0 |
"""
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死

from safe_ops import safe_rmtree
from conout import decode_product_output

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
EXE = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF", "bin", "Debug", "Auto7z.exe")
SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "outcome")

results = []


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


def prep(tag, **over):
    work = os.path.join(SDK, tag, "work")
    data = os.path.join(SDK, tag, "data")
    os.makedirs(work, exist_ok=True)
    cfgdir = os.path.join(data, "Auto7z")
    os.makedirs(cfgdir, exist_ok=True)
    cfg = {
        "Language": "zh-CN", "Volume": "0", "Format": "7z", "Password": "",
        "Zstd": True, "GenerateSHA256": False, "ChecksumAlgorithm": "sha256",
        "AutoSave": False, "IsTopMost": False, "RuntimeMode": "Balanced",
        "OutputPath": "", "IsSolidMode": False, "IsEncFileName": False,
        "CompressionLevel": "Store", "UnzipPassword": "", "ErrorLevel": "Info",
    }
    cfg.update(over)
    open(os.path.join(cfgdir, "Auto7z.json"), "w", encoding="utf-8").write(
        json.dumps(cfg, ensure_ascii=False, indent=2))
    env = dict(os.environ)
    env["AUTO7Z_DATA_ROOT"] = data
    env["AUTO7Z_AUTOANSWER"] = "1,1,1,1"
    return work, data, env


def run(args, env, cwd, timeout=180):
    try:
        p = subprocess.run([EXE] + args, capture_output=True, env=env, cwd=cwd, timeout=timeout)
        return p.returncode, decode_product_output((p.stdout or b"") + (p.stderr or b""))[0]
    except subprocess.TimeoutExpired:
        return None, "(超时)"


def main():
    if os.path.isdir(SDK):
        safe_rmtree(SDK)
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("CommandOutcome 五态语义验证（GPT6 建议第 1 条）")
    print("=" * 76)

    # ---------- 1. 完全成功 ----------
    print("\n【1】正常压缩 → 应为完全成功")
    w, d, env = prep("ok")
    f = os.path.join(w, "a.txt")
    open(f, "w", encoding="utf-8").write("content")
    rc, out = run(["-z", f], env, w)
    check("退出码 0", rc == 0, "rc=%s" % rc)
    check("输出无「未完全成功」", "未完全成功" not in out,
          "" if "未完全成功" not in out else "!! 完全成功却报了部分")

    # ---------- 2. 部分成功（7z exit=1）----------
    print("\n【2】部分文件被占用 → 应为部分成功（退出码 1）")
    w2, d2, env2 = prep("partial")
    ok_file = os.path.join(w2, "ok.txt")
    locked = os.path.join(w2, "locked.txt")
    open(ok_file, "w", encoding="utf-8").write("fine")
    open(locked, "w", encoding="utf-8").write("locked")

    # 用 .NET 的 FileShare.None 独占该文件 —— 这是实测**确实**能让 7-Zip 报
    # exit=1 的方式。先前用 msvcrt.locking 锁不住（7z 仍能读），
    # 于是「部分成功」场景根本没被触发，测试误判成产品没报部分成功。
    # **让 PowerShell 只负责持锁，不要再由它去调产品并拼接输出。**
    # （2026-12-09 修复：编码链路 + 退出码判据）
    #
    # 早先 ps1 里写的是 `& $Exe -z $A $B 2>&1 | Out-String`，有两个问题：
    #   1. PowerShell 5.1 的 Out-String 输出走**控制台代码页**（实测 936），
    #      而这里用 encoding="utf-8" 解码 → 「未完全成功」这种中文提示全丢，
    #      于是「界面明确标为部分成功」这一项必然判红；
    #   2. 退出码要靠解析 `RC=<n>` 文本才拿得到，多一层易错环节。
    #
    # 现在：ps1 只打开独占句柄并保持到我们放行为止；
    # 产品由 Python 直接调（T-02 已给它补上 stdin=DEVNULL），
    # 拿到的是原始字节 → 交给 conout 自适应解码；退出码直接用 returncode。
    lock_ps = os.path.join(w2, "_lock.ps1")
    release_flag = os.path.join(w2, "_release.flag")
    open(lock_ps, "w", encoding="utf-8").write(
        'param([string]$Lock, [string]$ReleaseFlag)\n'
        '$ErrorActionPreference = "Stop"\n'
        '$fs = [System.IO.File]::Open($Lock, [System.IO.FileMode]::Open,\n'
        '    [System.IO.FileAccess]::Read, [System.IO.FileShare]::None)\n'
        'try {\n'
        '    while (-not (Test-Path $ReleaseFlag)) { Start-Sleep -Milliseconds 100 }\n'
        '} finally { $fs.Close() }\n')

    # **stdin 必须显式关掉。**（2026-12-09 修复 T-02）
    #
    # 这里给产品传了**两个**文件（ok_file 与 locked），产品的设计是弹一句
    # 「检测到多个文件，是否合并为单个压缩包？(Y/N)」并等键盘输入。
    # capture_output=True 只重定向 stdout/stderr，**不碰 stdin** ——
    # 于是子进程继承父进程的 stdin，一旦不是交互式终端就永久阻塞，
    # 实测在回归里卡了 7 分钟，直到外部强杀才继续（而强杀又让退出码变成 -1，
    # 把这一项判成失败，掩盖了真正的问题）。
    #
    # 关掉 stdin 后，产品的 ReadLine 立即读到 EOF，按「不合并」继续，
    # 正好是我们想测的「部分成功」路径。
    locker = subprocess.Popen(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass",
         "-File", lock_ps, locked, release_flag],
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL, cwd=w2)
    try:
        # 等持锁的 ps1 真正打开句柄（最多 10 秒）
        import time as _time
        for _ in range(100):
            if locker.poll() is not None:
                break
            _time.sleep(0.1)
            # 句柄一旦打开，产品读该文件就会失败 —— 用一个短探测确认
            try:
                with open(locked, "rb"):
                    pass
            except OSError:
                break
        proc = subprocess.run(
            [EXE, "-z", ok_file, locked],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            env=env2, cwd=w2, timeout=300)
    finally:
        try:
            open(release_flag, "w").close()
        except OSError:
            pass
        try:
            locker.wait(timeout=10)
        except Exception:
            locker.kill()
    out2 = decode_product_output((proc.stdout or b"") + (proc.stderr or b""))[0]
    rc2 = proc.returncode

    has_partial_line = "未完全成功" in out2 or "部分文件被跳过" in out2
    check("退出码 1（README 契约）", rc2 == 1, "rc=%s" % rc2)
    check("界面明确标为部分成功", has_partial_line,
          "" if has_partial_line else "!! 没有部分成功的提示")

    # ---------- 3. 完全失败 ----------
    print("\n【3】输入不存在 → 应为完全失败（退出码 2）")
    w3, d3, env3 = prep("fail")
    rc3, out3 = run(["-z", os.path.join(w3, "nope.txt")], env3, w3)
    check("退出码 2（没跑）", rc3 == 2, "rc=%s" % rc3)

    print("\n" + "=" * 76)
    bad = [r for r in results if not r["ok"]]
    print("共 %d 项，通过 %d，失败 %d" % (len(results), len(results) - len(bad), len(bad)))
    if bad:
        for b in bad:
            print("  " + b["name"] + "  " + b["detail"])
        print("FAIL")
        code = 1
    else:
        print("完全成功 / 部分成功 / 完全失败 三态在命令行退出码上均正确")
        print("PASS")
        code = 0
    out_path = os.path.join(SDK, "outcome.json")
    open(out_path, "w", encoding="utf-8").write(json.dumps(results, ensure_ascii=False, indent=2))
    print("输出 -> %s" % out_path)
    return code


if __name__ == "__main__":
    sys.exit(main())
