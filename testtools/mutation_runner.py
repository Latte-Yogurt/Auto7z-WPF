#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""变异测试夹具：把「变异 -> 构建 -> 检查器」三步做成一条不会骗人的流水线。

## 为什么需要这个夹具（本轮第二次踩同一个坑）

我在做 BUG-04 的变异测试时手写成这样：

    改源码 -> 构建 -> 跑检查器

构建其实**失败了**（CS1010 常量中有换行符），但我没看构建返回码，
检查器对着**上一轮的旧二进制**跑出 PASS。差一点就得寸进尺地宣布
「变异没被抓住 → 检查器无效」，而真相是检查器根本没跑被测代码。

上一轮的 `fake-green-incident.md` 记的正是这类事故，这次换了张脸又来一次。
所以把它变成工具：**构建失败 = 整次变异无效**，直接判错，不给「用旧产物蒙混」留缝。

用法
----
    python mutation_runner.py --patch <patch.json>

patch.json:
    {
      "name": "bug04-去掉发布前复查",
      "file": "Auto7z_WPF/Auto7z_WPF/Services/SingleInstanceService.cs",
      "find": "精确子串",
      "replace": "替换成",
      "config": "Debug",
      "checkers": [["lifecycle_race_check.py"], ["shutdown_check.py"]],
      "expect": "fail"          # 变异后检查器应当 FAIL
    }

判据（三者全中才算变异有效）：
    1. 变异确实改变了文件内容（find 子串存在、替换后内容不同）
    2. 构建**成功**（返回码 0，且输出里没有 error）
    3. 各检查器的实际结果与 expect 一致

任何一条不满足 → 退出码 1，并在报告里写清是哪一条。
"""
import json
import os
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent

#: 副本模式：设置 `MUTATION_COPY_ROOT` 时，全部改动、构建、检查器都在**副本**里进行，
#: 项目源码一个字节都不碰（§1.7「禁止在源码目录内做变异测试」）。
#:
#: 为什么必须有这个模式：原实现直接在项目源码上 `write_bytes` 再写回。
#: 中途被杀、断电、或者某个检查器把进程弄崩，源码就停在**已变异**状态 ——
#: 而它看起来仍然像正常源码（改的是 `==` 改成 `!=` 这种），极难发现。
#: 副本模式下，最坏结果只是丢一份临时副本。
_COPY_ROOT = os.environ.get("MUTATION_COPY_ROOT")
if _COPY_ROOT:
    PROJECT = Path(_COPY_ROOT)
    # 副本里也要能找到 testtools（检查器脚本来自原项目，但被测程序来自副本）。
    _TT_SRC = HERE

MSBUILD = r"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
CSPROJ = PROJECT / "Auto7z_WPF" / "Auto7z_WPF" / "Auto7z_WPF.csproj"
GUIPROJ = PROJECT / "Auto7z_WPF" / "Auto7z_WPF" / "Auto7z_WPF.Gui.csproj"
SHELL_TOOL = PROJECT / "Auto7zShell" / "buildtool" / "buildtool.exe"
SHELL_DIR = PROJECT / "Auto7zShell"
VCVARS = r"C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"


def build_shell():
    """构建 C++ 外壳扩展。返回 (ok, 摘要)。

    单独一支是因为它不走 MSBuild —— 走的是项目自带的 buildtool.exe。
    变异测试必须能覆盖它，否则 BUG-05 这类「改成动态缓冲」的修补
    就完全落在变异测试的覆盖范围之外，那正是最需要变异测试的地方。
    """
    if not SHELL_TOOL.is_file():
        return False, "找不到 buildtool.exe: %s" % SHELL_TOOL

    r = subprocess.run([str(SHELL_TOOL), "--vcvars", VCVARS], cwd=str(SHELL_DIR),
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    out = (r.stdout or "") + (r.stderr or "")
    low = out.lower()
    # cl 的失败形态：返回码非 0，或输出里有 "error C"。
    if r.returncode != 0 or "error c" in low:
        return False, "外壳构建失败 rc=%s\n%s" % (r.returncode, out.strip()[-1500:])
    return True, "外壳构建成功"


def kill_stale_processes():
    r"""构建前清掉可能锁住 bin\Debug\Auto7z.exe 的产品进程。

    **这不是可有可无的卫生措施，它直接决定变异测试的可信度。**

    实测：43 个补丁连跑，失败项在两次全量运行之间是**随机漂移**的
    （一次是 b3-bug02a + b4-bug01a，另一次是 b3-bug01b + b4-bug03b），
    而每一个单独重跑都 PASS。

    根因是 `warning MSB3026: 无法将 obj\\Debug\\Auto7z.exe 复制到
    bin\\Debug\\Auto7z.exe，文件正由另一进程使用` —— 构建压根没完成，
    检查器跑的是上一次的二进制，于是变异「没被抓住」。

    那种失败最危险的地方在于它**看起来像检查器缺陷**，
    会诱导人去改本来正确的检查器。
    """
    for name in ("Auto7zGUI.exe", "Auto7z.exe", "7z.exe"):
        try:
            subprocess.run(["taskkill", "/F", "/IM", name],
                           capture_output=True, timeout=15)
        except Exception:
            pass
    time.sleep(2)


def build(config):
    """构建并**严格判定成功**。返回 (ok, 摘要)。

    只信返回码是不够的：MSBuild 在部分错误下仍可能返回 0，
    而 /v:minimal 里的 "error CS" 才是真信号。两个都看。
    """
    kill_stale_processes()
    procs = [CSPROJ]
    if config == "Debug":
        procs.append(GUIPROJ)

    for proj in procs:
        r = subprocess.run([MSBUILD, str(proj), "/t:Build",
                            "/p:Configuration=" + config, "/v:minimal", "/nologo"],
                           capture_output=True, text=True, encoding="utf-8", errors="replace")
        out = (r.stdout or "") + (r.stderr or "")
        low = out.lower()
        if r.returncode != 0 or "error cs" in low or "error msb" in low:
            return False, "构建失败 rc=%s\n%s" % (r.returncode, out.strip()[-1500:])

    # 目标文件在 C++ 侧时，也要把外壳重新构建一遍。
    return True, "构建成功（0 错）"


def main():
    if len(sys.argv) < 3 or sys.argv[1] != "--patch":
        print("用法: python mutation_runner.py --patch <patch.json>")
        return 2

    spec = json.loads(Path(sys.argv[2]).read_text(encoding="utf-8"))
    name = spec.get("name", "未命名变异")
    target = PROJECT / spec["file"]
    config = spec.get("config", "Debug")
    expect = spec.get("expect", "fail")

    print("=" * 76)
    print("变异测试: %s" % name)
    print("=" * 76)

    if not target.is_file():
        print("  !! 目标文件不存在: %s" % target)
        return 1

    # **按字节读，但匹配与写回要各按各的规则。**
    #
    # 这里有两个互相拉扯的要求，第一版只满足了其中一个：
    #
    #   ① 匹配：补丁里的 find 子串是用 `\n` 写的（JSON 里的换行），
    #      而源文件是 CRLF。文本模式读时 Python 会自动归一化，所以能匹配；
    #      改成字节读之后就不再归一化，10 个补丁当场全部「变异点未命中」。
    #
    #   ② 写回：必须保持文件原有字节，不能把 CRLF 改成 LF ——
    #      数据文件（许可原文）的哈希一旦变了，「原文一字不动」就不成立。
    #
    # 解决办法：解码后按 **\n 归一化再匹配**（满足 ①），
    # 写回前按**原文件的换行风格还原**（满足 ②）。
    original_bytes = target.read_bytes()
    raw_text = original_bytes.decode("utf-8-sig")

    had_bom = original_bytes.startswith(b"\xef\xbb\xbf")
    encoding = "utf-8-sig" if had_bom else "utf-8"

    # 以 CRLF 为主的文件（本项目全部 C# 源）在写回时还原成 CRLF。
    crlf_count = raw_text.count("\r\n")
    lf_only_count = raw_text.count("\n") - crlf_count
    uses_crlf = crlf_count > 0 and crlf_count >= lf_only_count

    # 归一化后的文本用于匹配与替换。
    original = raw_text.replace("\r\n", "\n")
    find = spec["find"].replace("\r\n", "\n")
    replace = spec["replace"].replace("\r\n", "\n")

    if find not in original:
        print("  !! 变异点未命中：find 子串在源文件里找不到。")
        print("     这说明源码已被改动（或补丁过期），变异无效 —— 不能当作「没抓到」。")
        return 1

    mutated = original.replace(find, replace, 1)
    if mutated == original:
        print("  !! 替换后内容没有变化，变异无效。")
        return 1

    # 还原换行风格：这一步是「字节保真」的落点。
    mutated_out = mutated.replace("\n", "\r\n") if uses_crlf else mutated

    problems = []
    is_shell = target.suffix.lower() in (".cpp", ".h", ".rc", ".def")
    try:
        target.write_bytes(mutated_out.encode(encoding))
        print("  .. 已应用变异")

        # C++ 目标要额外构建外壳扩展；C# 目标走 MSBuild。
        if is_shell:
            ok_shell, shell_detail = build_shell()
            print("  " + ("OK  " if ok_shell else "!!  ") + shell_detail.splitlines()[0])
            ok_build, build_detail = (True, "C# 侧未改动") if ok_shell \
                else (False, shell_detail)
            if not ok_shell:
                problems.append("外壳构建失败，变异测试不成立（检查器没机会跑被测代码）")
                print(shell_detail)
        else:
            ok_build, build_detail = build(config)
            print("  " + ("OK  " if ok_build else "!!  ") + build_detail.splitlines()[0])
        if not ok_build:
            problems.append("构建失败，变异测试不成立（检查器没机会跑被测代码）")
            print(build_detail)
        else:
            for cmd in spec["checkers"]:
                # **每个检查器跑之前也清一次。**
                #
                # 只在构建前清是不够的：某些检查器（funcmatrix / ui_cancel /
                # portable / stress）会真的启动产品进程。它们跑完留下的实例
                # 不影响本次判定，但会污染**下一个补丁**的检查器 ——
                # 让它在「文件被占用」的状态下工作，结论不可信。
                #
                # 实测症状：43 个补丁全量连跑时，失败项每次都不一样
                # （b3-bug02a+b4-bug01a / b3-bug01b+b4-bug03b / b4-bug01a），
                # 而任何一项单独重跑都 PASS。
                kill_stale_processes()

                # 副本模式下必须把被测项目根告诉检查器，否则它们读的还是**原项目**
                # （那些脚本大多把 PROJECT 写成 `testtools` 的上一级）。
                # 检查器支持的改道手段：环境变量 MUTATION_PROJECT_ROOT 优先，
                # 其次是它们自己的 projectpaths 解析（指向原项目）。
                checker_env = dict(os.environ)
                if _COPY_ROOT:
                    checker_env["MUTATION_PROJECT_ROOT"] = str(PROJECT)
                    checker_env["AUTOA7Z_PROJECT_ROOT"] = str(PROJECT)
                    checker_env["AUTO7Z_PROJECT_ROOT"] = str(PROJECT)

                r = subprocess.run([sys.executable] + cmd, cwd=str(HERE), env=checker_env,
                                   capture_output=True, text=True,
                                   encoding="utf-8", errors="replace")
                out = (r.stdout or "") + (r.stderr or "")
                verdict = "PASS" if r.returncode == 0 else "FAIL"
                print("  .. %-34s -> %s (rc=%s)" % (" ".join(cmd), verdict, r.returncode))
                if expect == "fail" and r.returncode == 0:
                    problems.append("%s 在变异后仍报 PASS —— 检查器抓不住这个缺陷"
                                    % " ".join(cmd))
                    print("     末尾输出: " + out.strip()[-600:])
                elif expect == "pass" and r.returncode != 0:
                    problems.append("%s 在变异后报 FAIL，但预期应为 PASS" % " ".join(cmd))
                    print("     末尾输出: " + out.strip()[-600:])
    finally:
        # 还原也走字节：写回**原始字节**而不是重新编码文本，
        # 这是保证「文件一字不动」的唯一可靠方式。
        target.write_bytes(original_bytes)
        print("  .. 已还原源码")

        # **用字节比对，不是文本比对。**
        #
        # 第一版这里比的是 `read_text(...) == original` —— 文本相等不等于字节相等，
        # 换行被改写时它照样报「还原成功」。数据文件（许可原文）一旦被这样改写，
        # 文件仍然"正确"但哈希已变，而许可核对恰恰依赖哈希。
        ok_restore = target.read_bytes() == original_bytes
        if not ok_restore:
            problems.append("源码还原失败（字节级不一致）！")
        else:
            # **还原后重建前必须再清一次进程。**
            #
            # 这是全量连跑时随机失败的**真正根因**：
            # 检查器（funcmatrix / ui_cancel / portable / stress）刚跑完，
            # 它们启动的产品进程可能还活着并锁着 bin\Debug\Auto7z.exe。
            # 此时还原源码会成功，但紧接着的 Rebuild 拿不到文件锁 →
            # 「还原后重建失败」→ 整条变异被判为「无效 / 未按预期表现」。
            #
            # 症状极具误导性：看起来像检查器没抓住缺陷，
            # 而实际上检查器已经 FAIL（抓到了），只是收尾步骤失败。
            kill_stale_processes()

            if is_shell:
                ok_build, build_detail = build_shell()
            else:
                ok_build, build_detail = build(config)
            print("  " + ("OK  " if ok_build else "!!  ") + "还原后重建: "
                  + build_detail.splitlines()[0])
            if not ok_build:
                problems.append("还原后重建失败")

    print("\n" + "=" * 76)
    if problems:
        for p in problems:
            print("  !! " + p)
        print("变异结论: 无效 / 未按预期表现")
        print("FAIL")
        return 1

    print("变异结论: 检查器%s了这个缺陷" % ("抓住" if expect == "fail" else "正确放行"))
    print("PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
