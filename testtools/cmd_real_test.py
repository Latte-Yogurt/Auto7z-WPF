"""真实 cmd 语义测试（#13 的回归保护）。

为什么必须单独有这一份
======================
`cmdline_test.py` 用 `subprocess.run([exe, ...])` 直接起进程，天然会等它结束，
**测不出** cmd 自己的等待语义。而 #13 的原症状恰恰是「cmd 立刻还回提示符，
之后用户敲的 Y/N 与密码被 cmd 当成自己的命令」。

注意：**不能**用 .bat 包一层来跑。批处理里 cmd 会等 GUI 程序，
那样即使子系统改错也照样"通过"。C1–C4 的等待语义检查走 `cmd /s /c`
并追加 `echo MARK`；C3 另直启取退出码，C5–C7 直接启动被测程序。

用法：
    python cmd_real_test.py [--app <Auto7z.exe>] [--keep]

退出码：0 全部通过；1 有失败项；2 环境不满足。
"""
import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from safe_ops import safe_rmtree

DEFAULT_APP = Path(__file__).resolve().parent.parent / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / "Debug" / "Auto7z.exe"


def decode_console(raw):
    # 先严格试 UTF-8，再试 GBK，最后用 Latin-1；不查询本地代码页。
    # 反过来先试 GBK 的话，UTF-8 字节会被「成功」解成乱码，看起来像产品输出坏了。
    for enc in ("utf-8", "gbk"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("latin-1")


class Runner:
    def __init__(self, app, work):
        self.app = Path(app)
        self.work = Path(work)
        self.failures = []

        # 必须显式给一份隔离的数据根 + 配置，否则两件事都会错：
        #
        #   1. 不设 AUTO7Z_DATA_ROOT 时产品会写进用户真实的 %LOCALAPPDATA%\Auto7z，
        #      测试就污染了用户环境（AppPaths 里明确写了这条改道的存在意义）。
        #   2. 没有配置文件时产品用默认格式。实测默认是 **tar.zst 而不是 7z**，
        #      于是下面那些 rglob("*.7z") 一条也找不到 —— 表现为
        #      「退出码 0、末行『完成：压缩完成』、产物=0」，看起来像压缩失败，
        #      其实是产物后缀和断言对不上。这个测试因此长期失败而原因一直不明。
        self.data = self.work / "_data"
        (self.data / "Auto7z").mkdir(parents=True, exist_ok=True)
        cfg = {
            "Language": "zh-CN", "Volume": "0", "Format": "7z",
            "Password": "", "Zstd": True, "GenerateSHA256": True,
            "ChecksumAlgorithm": "sha256", "AutoSave": False,
            "IsTopMost": False, "RuntimeMode": "Balanced", "OutputPath": "",
            "IsSolidMode": False, "IsEncFileName": False,
            "CompressionLevel": "Normal", "UnzipPassword": "",
            "ErrorLevel": "Info",
        }
        import json
        (self.data / "Auto7z" / "Auto7z.json").write_text(
            json.dumps(cfg, ensure_ascii=False), encoding="utf-8")
        self.env = dict(os.environ)
        self.env["AUTO7Z_DATA_ROOT"] = str(self.data)

    def ok(self, msg):
        print("  [通过] " + msg)

    def bad(self, msg):
        print("  [失败] " + msg)
        self.failures.append(msg)

    def cmd(self, line, stdin_text=None, timeout=300):
        """用真实 cmd.exe 跑一行命令（不是批处理）。

        整行作为一个字符串交给 CreateProcess，cmd 自己解析；
        用列表传参会先被 Python 加一层引号，cmd 解析出来的东西就变了。
        """
        argv = 'cmd /s /c "%s"' % line
        started = time.time()
        proc = subprocess.run(
            argv,
            input=(stdin_text or "").encode("ascii", "ignore"),
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
            cwd=str(self.work), timeout=timeout, env=self.env)
        return proc.returncode, decode_console(proc.stdout), time.time() - started

    def exe_line(self, args):
        return '"%s" %s' % (self.app, args)


def case_help(r):
    print("\n=== C1  -h：输出可读、cmd 等它跑完 ===")
    code, out, elapsed = r.cmd(r.exe_line("-h") + " & echo MARK %TIME%")
    print("  退出码=%d 用时=%.2fs" % (code, elapsed))
    has_usage = ("用法" in out) or ("Usage" in out)
    has_mark = "MARK" in out
    bad_cmd = re.search(r"不是内部或外部命令|is not recognized", out)
    r.ok("有用法输出") if has_usage else r.bad("没有用法输出")
    r.ok("cmd 继续执行了后续命令（MARK 出现）") if has_mark else r.bad("没看到 MARK 行")
    if has_usage and has_mark:
        # 只比较用法关键词和最后一个 MARK 的出现顺序，不判断全部输出何时结束。
        if out.rindex("MARK") > out.index("用法" if "用法" in out else "Usage"):
            r.ok("输出顺序正确：用法在前，MARK 在后")
        else:
            r.bad("顺序异常：MARK 出现在用法之前，cmd 没有等待")
    r.ok("没有「不是内部或外部命令」") if not bad_cmd else r.bad("出现 cmd 抢输入的症状")


def case_merge(r):
    print("\n=== C2  多文件 Y/N：cmd 等到压缩结束 ===")
    for name, size in (("ca.bin", 6 * 1024 * 1024), ("cb.bin", 6 * 1024 * 1024)):
        data = bytes((i * 37 + 11) % 251 for i in range(1024)) * (size // 1024)
        (r.work / name).write_bytes(data)
    code, out, elapsed = r.cmd(
        r.exe_line('-Z "%s" "%s"' % (r.work / "ca.bin", r.work / "cb.bin")) + " & echo MARK %TIME%",
        stdin_text="y\n")
    archives = list(r.work.rglob("*.7z"))
    print("  退出码=%d 用时=%.2fs 产物=%d" % (code, elapsed, len(archives)))
    r.ok("控制台问了 Y/N") if ("(Y/N)" in out or "Y/N" in out) else r.bad("没看到 Y/N 问句")
    r.ok("产物已生成") if archives else r.bad("没有生成压缩包")
    if "MARK" in out:
        before = out[:out.rindex("MARK")]
        r.ok("MARK 之前有进度文本") if ("已处理" in before or "完成" in before) else r.bad("MARK 之前没有进度文本")
    else:
        r.bad("没看到 MARK 行")


def case_failure_exit_code(r):
    print("\n=== C3  失败路径：退出码必须非 0（退出码语义：0 成功 / 1 失败或取消 / 2 没跑）===")
    code, out, elapsed = r.cmd(
        r.exe_line('-Z "%s"' % (r.work / "根本不存在.bin")) + " & echo MARK %TIME%")
    match = re.search(r"MARK (\S+)", out)
    print("  退出码(of cmd)=%d 用时=%.2fs" % (code, elapsed))
    # 退出码要从被测进程直接取，cmd 里的 %ERRORLEVEL% 在复合命令行里会被提前展开
    direct = subprocess.run([str(r.app), "-z", str(r.work / "根本不存在.bin")],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=300)
    print("  被测进程退出码=%d 输出行数=%d" % (direct.returncode, len(decode_console(direct.stdout).strip().splitlines())))
    if direct.returncode == 0:
        r.bad("失败任务退出码仍为 0（退出码语义要求失败必须是 1）")
    else:
        r.ok("失败退出码非 0")


def case_password(r):
    print("\n=== C4  加密包：密码在控制台问、错密码重试提示独占一行且带冒号 ===")
    src = r.work / "secret.txt"
    src.write_text("top secret", encoding="utf-8")
    # 组件在产品的数据目录里；该目录可能被改道到 %TEMP%（见 test_env.py）。
    _root = os.environ.get("AUTO7Z_DATA_ROOT")
    sz = (Path(_root) if _root and os.path.isabs(_root)
          else Path(os.environ["LOCALAPPDATA"])) / "Auto7z" / "7-Zip" / "7z.exe"
    if not sz.exists():
        r.bad("找不到 7z.exe，无法构造加密包")
        return
    enc = r.work / "enc.7z"
    subprocess.run([str(sz), "a", "-t7z", "-pCorrect1", "-mhe=on", str(enc), str(src)],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=300)
    if not enc.exists():
        r.bad("加密包没有生成")
        return
    code, out, elapsed = r.cmd(
        r.exe_line('-uz "%s"' % enc) + " & echo MARK %TIME%",
        stdin_text="WrongPass\nCorrect1\n")
    print("  退出码=%d 用时=%.2fs" % (code, elapsed))
    asked = "请输入密码" in out or "password" in out.lower()
    r.ok("控制台问了密码") if asked else r.bad("没有问密码")
    # 注意：stdin 是管道时没有终端回显，提示语后面的换行不会出现在输出里，
    # 所以这里只能判「末尾有没有冒号」，判不了「是不是独占一行」——
    # 独占一行需要真实键盘输入，列入人工测试项。
    retry = re.search(r"密码错误[^\r\n]*?重新询问密码([:：])", out)
    if retry:
        r.ok("重试提示带末尾冒号")
        segment = out[retry.start():retry.end()]
        print("        实际文本：%s" % segment)
    else:
        r.bad("没看到带冒号的「密码错误」重试提示")
    bad_cmd = re.search(r"不是内部或外部命令|is not recognized", out)
    r.ok("没有「不是内部或外部命令」") if not bad_cmd else r.bad("出现 cmd 抢输入的症状")


def case_missing_input(r):
    print("\n=== C5  输入不存在：必须报错且退出码非 0（退出码语义：2 = 没跑）===")
    for args, name in (("-z", "不存在的输入"), ("-uz", "不存在的压缩包")):
        direct = subprocess.run([str(r.app), args, str(r.work / "no_such_entry.bin")],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
        out = decode_console(direct.stdout).strip()
        print("  %s -> 退出码=%d 输出行数=%d" % (name, direct.returncode, len(out.splitlines())))
        r.ok("退出码非 0") if direct.returncode != 0 else r.bad("%s 的退出码仍为 0" % name)
        r.ok("有错误提示") if out else r.bad("%s 没有任何输出" % name)


def case_relative_path(r):
    print("\n=== C6  相对路径：应正常完成（B3 的回归保护）===")
    sub = r.work / "rel"
    sub.mkdir(exist_ok=True)
    (sub / "rel.txt").write_text("relative content", encoding="utf-8")
    # 必须带 env：否则又落到用户真实数据目录、且用默认格式（tar.zst），
    # 下面的 rglob("*.7z") 自然找不到 —— 这正是一处「假失败」的成因。
    proc = subprocess.run([str(r.app), "-z", "rel.txt"], cwd=str(sub),
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          timeout=180, env=r.env)
    out = decode_console(proc.stdout)
    made = list(sub.rglob("*.7z"))
    print("  退出码=%d 产物=%d 末行=%s" % (proc.returncode, len(made), out.strip().splitlines()[-1] if out.strip() else "(无输出)"))
    r.ok("退出码 0") if proc.returncode == 0 else r.bad("相对路径退出码 %d" % proc.returncode)
    r.ok("已生成压缩包") if made else r.bad("相对路径没有产出压缩包（仍是「无法确定输出目录」）")

def case_locked_file(r):
    print("\n=== C7  文件被独占占用：必须快速返回，不得挂起（P1 的回归保护）===")
    target = r.work / "locked.bin"
    target.write_bytes(b"L" * 4096)
    # 保持普通读写句柄打开，模拟文件使用中；这里没有显式设置独占共享模式。
    # 不能保证触发 7-Zip 的 Cannot open 警告。若发生文件跳过，
    # 产品应快速收尾；历史上这里会弹出等不到人点的提示框，从而永久挂起。
    handle = open(target, "r+b")
    try:
        handle.write(b"Z" * 1024)
        handle.flush()
        started = time.time()
        try:
            proc = subprocess.run([str(r.app), "-z", str(target)], cwd=str(r.work),
                                  stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                  timeout=60)
        except subprocess.TimeoutExpired:
            r.bad("文件被独占占用时 60 秒未返回（进程挂起）")
            return
        out = decode_console(proc.stdout)
        elapsed = time.time() - started
        print("  退出码=%d 用时=%.2fs 末行=%s"
              % (proc.returncode, elapsed,
                 out.strip().splitlines()[-1] if out.strip() else "(无输出)"))
        r.ok("未挂起（60 秒内返回）") if elapsed < 60 else r.bad("用时过长")
        # 归档缺文件不属于「完全成功」，退出码必须是 1，不能报 0。
        r.ok("退出码为 1（部分文件被跳过）") if proc.returncode == 1 else \
            r.bad("退出码 %d，期望 1" % proc.returncode)
        r.ok("有说明性输出") if out.strip() else r.bad("没有任何输出")
    finally:
        handle.close()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--app", default=str(DEFAULT_APP))
    ap.add_argument("--keep", action="store_true")
    a = ap.parse_args()

    app = Path(a.app)
    if not app.exists():
        print("被测程序不存在: %s" % app)
        return 2

    work = Path(tempfile.gettempdir()) / "Auto7zTest_cmdreal"
    if work.exists():
        safe_rmtree(work)
    work.mkdir(parents=True)

    print("=" * 70)
    print("真实 cmd 语义测试")
    print("被测程序: %s" % app)
    print("=" * 70)
    r = Runner(app, work)
    try:
        case_help(r)
        case_merge(r)
        case_failure_exit_code(r)
        case_password(r)
        case_missing_input(r)
        case_relative_path(r)
        case_locked_file(r)
    finally:
        if a.keep:
            print("\n保留临时目录: %s" % work)
        else:
            resolved = str(work.resolve())
            temp = str(Path(tempfile.gettempdir()).resolve())
            if resolved.lower().startswith(temp.lower()) and "Auto7zTest" in resolved:
                safe_rmtree(work)

    print("\n" + "=" * 70)
    if r.failures:
        print("失败 %d 项：" % len(r.failures))
        for f in r.failures:
            print("  - " + f)
        return 1
    print("全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
