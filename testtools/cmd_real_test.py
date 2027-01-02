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
from probe_output import combined_output, decode_streams
from run_taskstatetmp import absent, digest, plain

DEFAULT_APP = Path(__file__).resolve().parent.parent / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / "Debug" / "Auto7z.exe"


def decode_console(raw):
    # 只读 cmd 与 MARK 混合输出，不作为产品重定向字节验收。
    # 先严格试 UTF-8，再试 GBK，最后用 Latin-1；不查询本地代码页。
    # 反过来先试 GBK 的话，UTF-8 字节会被「成功」解成乱码，看起来像产品输出坏了。
    for enc in ("utf-8", "gbk"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("latin-1")


def checked_temp(app):
    # 外层仍须证明副本、TEMP 与安全根独占。本工具不接管旧工作树。
    safe = Path(os.environ.get("AUTO7Z_SAFE_ROOT", ""))
    temp = Path(os.environ.get("TEMP", ""))
    if (not safe.is_absolute() or safe == Path(safe.anchor) or safe not in temp.parents
            or safe not in app.parents or temp != Path(os.environ.get("TMP", ""))):
        raise RuntimeError("缺少隔离的程序或临时目录")
    plain(temp)
    plain(app, False)
    if app.name.lower() != "auto7z.exe" or not absent(app.parent / ".config"):
        raise RuntimeError("拒绝未知映像或便携目录")
    return temp


class Runner:
    def __init__(self, app, work):
        self.app = Path(app)
        self.work = Path(work)
        if self.work.parent != checked_temp(self.app):
            raise RuntimeError("工作目录不属于本次临时根")
        plain(self.work)
        self.components = None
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
        if len(str(self.data).encode("utf-16-le")) // 2 >= 248:
            raise RuntimeError("隔离根过长，不能确认产品改道")
        self.data.mkdir()
        (self.data / "Auto7z").mkdir()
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
        self._env = dict(os.environ, AUTO7Z_DATA_ROOT=str(self.data))
        self._roots = (plain(self.app, False), plain(self.data), plain(self.data / "Auto7z"))

    @property
    def env(self):
        if (self.work.parent != checked_temp(self.app) or self._env.get("AUTO7Z_DATA_ROOT") != str(self.data)
                or self._roots != (plain(self.app, False), plain(self.data), plain(self.data / "Auto7z"))):
            raise RuntimeError("程序或隔离数据根已变化")
        return self._env.copy()

    def component_snapshot(self):
        folder = Path(self.env["AUTO7Z_DATA_ROOT"]) / "Auto7z" / "7-Zip"
        return [(p, digest(p)) for p in (folder / "7z.exe", folder / "7z.dll")]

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
    if archives:
        r.components = r.component_snapshot()  # C2 在本次新建的 _data 中释放；不能借父套件组件。
    if "MARK" in out:
        before = out[:out.rindex("MARK")]
        r.ok("MARK 之前有进度文本") if ("已处理" in before or "完成" in before) else r.bad("MARK 之前没有进度文本")
    else:
        r.bad("没看到 MARK 行")


def missing_input_ok(result, path):
    # 本例的隔离配置明确指定 zh-CN；Err_InputNotFound 由 Console.Out 输出。
    stdout, stderr = decode_streams(result.stdout, result.stderr)
    expected = "找不到指定的文件或目录：" + str(path)
    return result.returncode == 2 and not stderr and stdout.splitlines() == [expected]


def check_missing(r, mode, path, timeout):
    if not absent(path):
        r.bad("缺失输入夹具已被占用")
        return
    try:
        direct = subprocess.run([str(r.app), mode, str(path)], cwd=str(r.work), env=r.env,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
    except subprocess.TimeoutExpired:
        r.bad("缺失输入等待超时：" + mode)
        return
    print("  %s -> 被测进程退出码=%d" % (mode, direct.returncode))
    if missing_input_ok(direct, path) and absent(path):
        r.ok("退出码 2，标准输出明确指出缺失路径")
    else:
        r.bad("期望退出码 2、缺失路径提示和空错误流：" + mode)


def case_failure_exit_code(r):
    print("\n=== C3  所有输入都不存在：退出码必须为 2 ===")
    path = r.work / "根本不存在.bin"
    if not absent(path):
        r.bad("缺失输入夹具已被占用")
        return
    code, out, elapsed = r.cmd(r.exe_line('-Z "%s"' % path) + " & echo MARK %TIME%")
    print("  退出码(of cmd)=%d 用时=%.2fs" % (code, elapsed))
    if "MARK" not in out or str(path) not in out[:out.rindex("MARK")]:
        r.bad("MARK 前未看到缺失输入诊断")
    # 取产品本身的退出码，不把 cmd 复合命令的退出码当作产品证据。
    check_missing(r, "-z", path, 300)


def case_password(r):
    print("\n=== C4  加密包：密码在控制台问、错密码重试提示独占一行且带冒号 ===")
    src = r.work / "secret.txt"
    src.write_text("top secret", encoding="utf-8")
    if not r.components or r.component_snapshot() != r.components:
        r.bad("本轮未释放 7-Zip 组件或组件已变化")
        return
    sz = r.components[0][0]
    enc = r.work / "enc.7z"
    if not absent(enc):
        r.bad("加密包夹具已存在")
        return
    created = subprocess.run([str(sz), "a", "-t7z", "-pCorrect1", "-mhe=on", str(enc), str(src)],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=300,
                             cwd=str(r.work), env=r.env)
    if created.returncode != 0 or not enc.is_file():
        r.bad("加密包没有成功生成")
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
    print("\n=== C5  输入不存在：必须报错且退出码为 2 ===")
    for mode in ("-z", "-uz"):
        check_missing(r, mode, r.work / "no_such_entry.bin", 120)


def case_relative_path(r):
    print("\n=== C6  相对路径：应正常完成（B3 的回归保护）===")
    sub = r.work / "rel"
    sub.mkdir(exist_ok=True)
    (sub / "rel.txt").write_text("relative content", encoding="utf-8")
    # 必须带 env：否则又落到用户真实数据目录、且用默认格式（tar.zst），
    # 下面的 rglob("*.7z") 自然找不到 —— 这正是一处「假失败」的成因。
    proc = subprocess.run([str(r.app), "-z", "rel.txt"], cwd=str(sub),
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          timeout=180, env=r.env)
    out = combined_output(proc)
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
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                  timeout=60, env=r.env)
        except subprocess.TimeoutExpired:
            r.bad("文件被独占占用时 60 秒未返回（进程挂起）")
            return
        out = combined_output(proc)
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

    work = Path(tempfile.mkdtemp(prefix="Auto7zTest_cmdreal_", dir=checked_temp(app)))

    print("=" * 70)
    print("真实 cmd 语义测试")
    print("被测程序: %s" % app)
    print("=" * 70)
    r = Runner(app, work)
    work_id = plain(work)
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
            if work.parent != checked_temp(app) or plain(work) != work_id:
                raise RuntimeError("拒绝清理身份变化的工作目录")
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
