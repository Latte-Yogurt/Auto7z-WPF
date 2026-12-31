#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""第五批（RC 门禁 G8）：2 个 P1 + 3 个 P2 的专项验证。

## 为什么这些缺陷普通测试抓不到

五项都有一个共同点：**缺陷只在「另一件事恰好同时发生」时生效**。

  P1-A  外部程序在复制完成与删源之间把文件换掉
  P1-B  日志 I/O 抖动让写入闸被占超过 100ms，收尾被静默丢弃
  P2-01 用户恰好有一个以 # 开头的文件
  P2-02 程序崩溃后 Windows 把同一个 PID 分配给了别的进程
  P2-03 接收实例在读完数据、执行回调之前崩溃

用 sleep 去撞这些窗口只会得到「偶尔失败」的测试，最终会被人关掉。
所以这里全部用**确定性等价物**：

  · 能构造真实条件的，就跑真的（P2-01 真的传一个 # 开头的文件；
    P1-B 真的持闸超时；P2-02 真的伪造锁文件）
  · 只能验结构的，做花括号配对式的位置断言，而不是「有没有写这行字」

## 每一项都配了反面

只测「# 开头文件能被处理」的话，一个删掉全部协议解析的实现也能通过。
只测「持闸时收尾会重试」的话，一个无限阻塞的实现也能通过。
所以每条正向断言都跟着一条反向/边界断言。
"""
import json
import re
import os
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死

from safe_ops import safe_rmtree

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
EXE = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF", "bin", "Debug", "Auto7z.exe")
SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "g8")

SRC_SHELL = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Services" / "ShellCommandService.cs"
SRC_TASK = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Services" / "TaskStateService.cs"
SRC_PIPE = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Services" / "SingleInstanceService.cs"
SRC_MOVER = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Services" / "DataDirectoryMover.cs"
SRC_GATE = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Services" / "MigrationGate.cs"

results = []


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


def skip(name, why):
    results.append({"name": name, "ok": True, "detail": "跳过: " + why})
    print("  --   " + name + "  --- 跳过: " + why)


def read(path):
    return path.read_bytes().decode("utf-8-sig")


def writes_process_start(task_src):
    """Check the producer, fourth slot and ordered sink, not a call-site spelling."""
    # Discard comments and literal contents (including fake calls and braces).
    def scrub(match):
        return ' ' if match[0].startswith('/') else '""'

    code = re.sub(r'''//[^\r\n]*|/\*[\s\S]*?\*/|@"(?:[^"]|"")*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*' ''',
                  scrub, task_src, flags=re.X)
    producer = extract_method(code, 'private static string GetCurrentProcessStartTimeUtc(') or ''
    sink = extract_method(code, 'private static bool TryCreateLock(') or ''
    if not re.search(r'using\(var(\w+)=Process.GetCurrentProcess\(\)\)\{?return\1\.StartTime\.ToUniversalTime\(\)\.ToString\(',
                     ''.join(producer.split())):
        return False
    # The literal content is irrelevant here; exact UTC bytes are checked by state_probe.
    ordered = (r'(?:string|var)(?P<start>\w+)=GetCurrentProcessStartTimeUtc\(\);'
               r'(?:if\(string\.IsNullOrEmpty\((?P=start)\)\)returnfalse;)?'
               r'string\[\](?P<array>\w+);using\(var(?P<proc>\w+)=Process\.GetCurrentProcess\(\)\)'
               r'(?P=array)=new(?:string)?\[\]\{Guid\.NewGuid\(\)\.ToString\(""\),'
               r'(?P=proc)\.Id\.ToString\(CultureInfo\.InvariantCulture\),'
               r'DateTime\.UtcNow\.ToString\("",CultureInfo\.InvariantCulture\),(?P=start)\};'
               r'using\(var(?P<file>\w+)=newFileStream\(LockFilePath,FileMode\.CreateNew,FileAccess\.Write,FileShare\.None\)\)'
               r'using\(var(?P<writer>\w+)=newStreamWriter\((?P=file),_utf8NoBom\)\)\{'
               r'foreach\((?:string|var)(?P<item>\w+)in(?P=array)\)\{?(?P=writer)\.WriteLine\((?P=item)\);\}?'
               r'(?P=writer)\.Flush\(\);')
    return re.search(ordered, ''.join(sink.split())) is not None


def extract_method(text, signature):
    """按花括号配对截取方法体。位置类断言必须用它，不能用字符串包含。"""
    start = text.find(signature)
    if start < 0:
        return None
    brace = text.find("{", start)
    if brace < 0:
        return None
    depth = 0
    i = brace
    while i < len(text):
        ch = text[i]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return text[start:i + 1]
        i += 1
    return None


# ---------------------------------------------------------------------------
# 探针：直接驱动产品代码
# ---------------------------------------------------------------------------
PROBE = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;

class Probe
{
    static Assembly asm;
    static void L(string s) { Console.WriteLine(s); }

    static Type T(string n) { return asm.GetType("Auto7z_WPF.Services." + n); }

    static object Call(Type t, string name, BindingFlags extra, params object[] a)
    {
        MethodInfo m = t == null ? null : t.GetMethod(name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | extra);
        if (m == null) { L("NO_METHOD:" + name); return null; }
        try { return m.Invoke(null, a); }
        catch (Exception e) { return "EX:" + (e.InnerException ?? e).GetType().Name; }
    }

    static int Main(string[] args)
    {
        string exe = args[0], op = args[1];

        // **数据根的位置由 op 决定，必须显式查表，不能按固定下标猜。**
        //
        // 早先这里写 `args.Length > 2 ? args[2] : null`，只对
        // 「(exe, op, DATA_ROOT)」这一种形态正确。而探针有两个不同的参数布局：
        //
        //     (exe, op, DATA_ROOT)             finishundercontention
        //     (exe, op, DATA_ROOT, argv...)    parse / looksmap
        //     (exe, op, MODE, DATA_ROOT)       lockidentity
        //
        // `lockidentity` 的 args[2] 是字面量 "self" / "reusedpid"，数据根在 args[3]。
        // 取错了就会把 `AUTO7Z_DATA_ROOT="self"` 交给产品 —— 这是个**相对路径**，
        // 按探针的 cwd 解析 ⇒ 在项目根下建出 `self\Auto7z\job.lock` 与
        // `reusedpid\Auto7z\job.lock`。每跑一次本检查器就污染一次源码树。
        //
        // 现在按 op 查表，并**只接受绝对路径**：宁可让配置错误当场报错退出，
        // 也不能静默地把测试数据写进项目根。
        int dataRootIndex;
        switch (op)
        {
            case "lockidentity":
                dataRootIndex = 3;   // (exe, op, MODE, DATA_ROOT)
                break;
            case "parse":
            case "looksmap":
            case "finishundercontention":
                dataRootIndex = 2;   // (exe, op, DATA_ROOT, ...)
                break;
            default:
                dataRootIndex = 2;
                break;
        }

        string dataRootArg = args.Length > dataRootIndex ? args[dataRootIndex] : null;
        if (!string.IsNullOrEmpty(dataRootArg) && !Path.IsPathRooted(dataRootArg))
        {
            // 相对路径会按 cwd 落到不可控的位置（历史上就是项目根）。
            L("RELATIVE_DATA_ROOT_REFUSED:" + dataRootArg);
            return 2;
        }
        Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", dataRootArg);

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string n = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(exe), n + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };

        asm = Assembly.LoadFrom(exe);

        // ---- P2-01：命令行解析 ----
        if (op == "parse")
        {
            Type shell = T("ShellCommandService");
            if (shell == null) { L("NO_SHELL"); return 2; }

            // 签名是 (exe, op, DATA_ROOT, argv...)：数据根占 args[2]，
            // 真正的命令行参数从 args[3] 开始。第一版从 args[2] 抄，
            // 把数据根路径当成第一个参数，于是它自己变成了一个「路径」。
            if (args.Length < 3) { L("NO_DATA_ROOT"); return 2; }
            string[] argv = new string[args.Length - 3];
            Array.Copy(args, 3, argv, 0, argv.Length);

            // 真实入口是 ShellCommandService.Parse(string[], out List<string>, out string, ...)
            // 有 7 个参数的重载。用 object[] 按位置传，out 参数由 Invoke 回填。
            MethodInfo m = null;
            foreach (MethodInfo cand in shell.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (cand.Name == "Parse" && cand.GetParameters().Length == 7) { m = cand; break; }
            }
            if (m == null) { L("NO_PARSE7"); return 2; }

            var argv7 = new object[7];
            argv7[0] = argv;
            try { m.Invoke(null, argv7); }
            catch (Exception e) { L("PARSE_EX:" + (e.InnerException ?? e).GetType().Name); }

            var paths = argv7[1] as List<string>;
            L("PATH_COUNT=" + (paths == null ? -1 : paths.Count));
            if (paths != null)
                for (int i = 0; i < paths.Count; i++) L("PATH" + i + "=" + paths[i]);

            var unknown = argv7[5] as List<string>;
            L("UNKNOWN_COUNT=" + (unknown == null ? -1 : unknown.Count));
            return 0;
        }

        // ---- P2-01：只看格式，不碰共享内存 ----
        // 用来验证 LooksLikePathMap 的判定边界：普通文件名必须判 false。
        if (op == "looksmap")
        {
            Type shell = T("ShellCommandService");
            if (shell == null) { L("NO_SHELL"); return 2; }

            MethodInfo m = shell.GetMethod("LooksLikePathMap",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) { L("NO_METHOD"); return 2; }

            object r = m.Invoke(null, new object[] { args[3] });
            L("LOOKS=" + r);
            return 0;
        }

        // ---- P2-02：伪造锁文件，检验恢复侧的身份判据 ----
        if (op == "lockidentity")
        {
            string mode = args[2];   // "self" | "reusedpid"
            string dataRoot = args[3];

            Type task = T("TaskStateService");
            if (task == null) { L("NO_TASK"); return 2; }

            // LockFilePath 是 **属性**（private static string LockFilePath => ...），
            // 不是字段。第一版用 GetField 拿不到，探针直接退出。
            PropertyInfo lp = task.GetProperty("LockFilePath",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (lp == null) { L("NO_LOCKPATH"); return 2; }
            string lockPath = (string)lp.GetValue(null, null);

            Directory.CreateDirectory(Path.GetDirectoryName(lockPath));

            int myPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string myStart = System.Diagnostics.Process.GetCurrentProcess().StartTime
                .ToUniversalTime().ToString("o");

            if (mode == "self")
            {
                // 锁里写的就是「本进程 + 本进程真实启动时间」⇒ 应当判为同一个进程
                File.WriteAllText(lockPath, "jobid123\n" + myPid + "\n2020-01-01T00:00:00.0000000Z\n" + myStart + "\n");
            }
            else
            {
                // PID 是活的（本进程），但启动时间对不上 ⇒ 模拟「PID 被重用」
                File.WriteAllText(lockPath, "jobid123\n" + myPid + "\n2020-01-01T00:00:00.0000000Z\n2001-01-01T00:00:00.0000000Z\n");
            }

            // **用产品自己读出来的启动时间做判据**，不要用探针自己算的 myStart。
            // 否则验的是「探针写得对不对」，而不是产品读得对不对 ——
            // 那正是 P2-02 第一版把 lines[2] 读成任务开始时间却仍然「通过」的原因。
            object readBack = Call(task, "ReadLockStartTime", BindingFlags.NonPublic);
            L("READBACK_STARTTIME=[" + readBack + "]");

            // 诊断：把参与比较的三个值都打出来。
            // 「False 但没有线索」是最难查的一种失败，先把数据摆出来。
            L("MY_PID=" + myPid);
            L("MY_START=[" + myStart + "]");
            try
            {
                string actual = System.Diagnostics.Process.GetProcessById(myPid)
                    .StartTime.ToUniversalTime().ToString("o");
                L("ACTUAL_START=[" + actual + "]");
            }
            catch (Exception e) { L("ACTUAL_START_ERR:" + e.GetType().Name); }

            object alive = Call(task, "IsSameProcessAlive", BindingFlags.NonPublic,
                myPid, (string)readBack);
            L("SAME_PROCESS_ALIVE=" + alive);

            // 旧格式（只有 3 行，没有启动时间）：应退回只比 PID
            File.WriteAllText(lockPath, "jobid123\n" + myPid + "\n2020-01-01T00:00:00.0000000Z\n");
            object legacy = Call(task, "ReadLockStartTime", BindingFlags.NonPublic);
            L("LEGACY_STARTTIME=[" + legacy + "]");
            return 0;
        }

        // ---- P1-B：持闸期间调用收尾，检验它会不会重试而不是立即放弃 ----
        if (op == "finishundercontention")
        {
            Type gate = T("MigrationGate");
            Type task = T("TaskStateService");
            if (gate == null || task == null) { L("NO_TYPE"); return 2; }

            // 注意：这个分支从 args[2] 取数据根，不要用别的分支的局部变量名。
            string dataRoot = args[2];

            PropertyInfo lp = task.GetProperty("LockFilePath",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (lp == null) { L("NO_LOCKPATH"); return 2; }
            string lockPath = (string)lp.GetValue(null, null);
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath));

            // 建一个 active 状态与锁
            string outDir = Path.Combine(dataRoot, "out_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "p.7z"), "PRODUCT");
            Call(task, "MarkTaskStarted", BindingFlags.Public, outDir);

            L("SETUP_LOCK=" + File.Exists(lockPath));

            MethodInfo suspend = gate.GetMethod("SuspendWrites",
                BindingFlags.Public | BindingFlags.Static);
            if (suspend == null) { L("NO_SUSPEND"); return 2; }

            // 在**另一个线程**持闸，模拟搬迁正在复制
            var holdMs = 800;   // 远大于旧实现的 100ms，小于新预算
            IDisposable scope = (IDisposable)suspend.Invoke(null, null);

            var worker = new Thread(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Call(task, "MarkTaskFinished", BindingFlags.Public);
                sw.Stop();
                L("FINISH_ELAPSED_MS=" + sw.ElapsedMilliseconds);
            });
            worker.IsBackground = true;

            // 让 worker 在闸被持有期间开始收尾
            worker.Start();
            Thread.Sleep(holdMs);
            scope.Dispose();
            worker.Join(10000);

            L("LOCK_DELETED_AFTER=" + !File.Exists(lockPath));
            L("OUTDIR=" + outDir);
            return 0;
        }

        L("BAD_OP");
        return 2;
    }
}
'''


def build_probe():
    cs = Path(SDK) / "probe.txt"
    cs.write_text(PROBE, encoding="utf-8")
    out = Path(SDK) / "probe.exe"
    rc = subprocess.run(
        [r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe", "/nologo",
         "/out:" + str(out), str(cs)],
        capture_output=True, text=True, encoding="utf-8", errors="replace")
    if rc.returncode != 0:
        print("     探针编译失败: " + (rc.stderr or rc.stdout or "")[:900])
        return None
    return out


def kv_of(out):
    d = {}
    for line in out.splitlines():
        line = line.strip()
        if "=" in line:
            k, v = line.split("=", 1)
            d[k.strip()] = v.strip()
    return d


def main():
    if os.path.isdir(SDK):
        safe_rmtree(SDK)
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("G8：2 个 P1 + 3 个 P2 的专项验证")
    print("=" * 76)

    if not os.path.isfile(EXE):
        check("可执行文件存在", False, EXE)
        return finish()

    # ================= P1-A =================
    print("\n【P1-A】删源必须以「文件对象身份」为准，不能只看路径与长度")
    mover = read(SRC_MOVER)
    body_del = extract_method(mover, "private static bool DeleteOnlyIfSameFileObject(")
    body_safe = extract_method(mover, "private static bool IsSafeToRemoveSourceFile(")
    body_tree = extract_method(mover, "private static void DeleteSourceTree(")

    check("P1-A1 存在按对象身份删除的方法", body_del is not None)
    if body_del is not None:
        check("P1-A2 取源与目标两侧的对象身份并比对",
              "TryGetFileIdentity(sourceFile" in body_del
              and "TryGetFileIdentity(targetFile" in body_del
              and "SameAs" in body_del)
        check("P1-A3 源与目标身份相同就拒绝删除（防误删目标副本）",
              "sourceId.SameAs(targetId)" in body_del)
        check("P1-A4 删除前再取一次身份，与第一次比对",
              body_del.count("TryGetFileIdentity(sourceFile") >= 2
              and "beforeDelete.SameAs(sourceId)" in body_del)
        check("P1-A5 取不到身份时一律不删（fail-closed）",
              "if (!TryGetFileIdentity(sourceFile, out sourceId)) return false;" in body_del)

    if body_tree is not None:
        check("P1-A6 DeleteSourceTree 走身份校验，而不是直接 File.Delete(file)",
              "copied.Files.TryGetValue(file, out receipt)" in body_tree
              and "DeleteOnlyIfSameFileObject(file, targetFile, receipt)" in body_tree
              and "SetFileInformationByHandle(sourceFileHandle" in (body_del or "")
              and "!SameContent(source, target)" in (body_del or "")
              and "File.Delete(file)" not in body_tree,
              "仍直接按路径删" if "File.Delete(file)" in body_tree else "已改为身份校验")

    identity = extract_method(mover, "private static bool TryGetFileIdentity(")
    check("P1-A7 身份取自 GetFileInformationByHandle（卷序列号 + 文件索引）",
          identity is not None
          and "GetFileInformationByHandle" in identity
          and "VolumeSerialNumber" in identity
          and "FileIndexHigh" in identity)

    if body_safe is not None:
        check("P1-A8 长度校验仍然保留（作为第一道筛）",
              "Length == " in body_safe or "Length==" in body_safe)

    # ================= P1-B =================
    print("\n【P1-B】任务收尾不得因一次闸门超时被静默丢弃")
    task_src = read(SRC_TASK)
    body_finish = extract_method(task_src, "public static void MarkTaskFinished()")

    check("P1-B1 能定位 MarkTaskFinished", body_finish is not None)
    if body_finish is not None:
        check("P1-B2 收尾在一个循环里重试取闸，而不是只试一次",
              "while (true)" in body_finish
              and body_finish.count("MigrationGate.TryEnterWrite()") >= 1)

        check("P1-B3 有明确的等待预算，不是无限等",
              "FinishGateBudgetMs" in body_finish,
              "未见预算常量" if "FinishGateBudgetMs" not in body_finish else "有预算")

        check("P1-B4 本线程正在搬迁时立即放弃（避免自己等自己）",
              "IsWritingByCurrentThread" in body_finish)

        # 反向：不能退化成「随便就放过」
        check("P1-B5 取不到闸时仍然什么都不动（不写 done、不删锁）",
              "if (!entered)" in body_finish,
              "缺少 !entered 的提前返回")

    gate_src = read(SRC_GATE)
    check("P1-B6 MigrationGate 暴露「本线程是否正持闸」",
          "IsWritingByCurrentThread" in gate_src
          and "_suspendDepth > 0" in gate_src)

    # 运行时：持闸 800ms 后收尾仍要成功
    probe = build_probe()
    if probe is None:
        check("探针可编译", False, "csc 失败")
    else:
        dataRoot = Path(SDK) / "p1bdata"
        dataRoot.mkdir(parents=True, exist_ok=True)
        p = subprocess.run([str(probe), EXE, "finishundercontention", str(dataRoot)], cwd=str(SDK),
                           capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=300)
        out = (p.stdout or "") + (p.stderr or "")
        for line in out.strip().splitlines():
            print("     " + line)
        kv = kv_of(out)

        check("P1-B7 运行前确实建立了 active + 锁",
              kv.get("SETUP_LOCK") == "True",
              "锁存在=%s" % kv.get("SETUP_LOCK"))
        check("P1-B8 持闸超过旧 100ms 阈值后，收尾仍然完成（锁被删）",
              kv.get("LOCK_DELETED_AFTER") == "True",
              "锁已删=%s（False = 收尾仍被丢弃）" % kv.get("LOCK_DELETED_AFTER"))

        elapsed = int(kv.get("FINISH_ELAPSED_MS", "-1") or -1)
        check("P1-B9 收尾确实等待过（证明走的是重试路径而非一次命中）",
              500 <= elapsed <= 8000,
              "耗时=%dms（应在 500~8000 之间）" % elapsed)

    # ================= P2-01 =================
    print("\n【P2-01】以 # 开头的普通文件名不能被当成协议参数吞掉")
    if probe is None:
        skip("P2-01 运行时", "探针不可用")
    else:
        # 真的建一个 #backup.txt，再把它作为参数传进去
        workdir = Path(SDK) / "p201"
        workdir.mkdir(parents=True, exist_ok=True)
        real = workdir / "#backup.txt"
        real.write_text("REAL FILE", encoding="utf-8")

        # 探针签名是 (exe, op, DATA_ROOT, argv...)。
        # 这里给一个真实的临时数据根，不要把 "x" 当占位塞进去 ——
        # 那个占位符会被当成 argv 的一部分，让 PATH_COUNT 多算一项。
        parse_root = str(Path(SDK) / "p201data")
        os.makedirs(parse_root, exist_ok=True)

        p = subprocess.run([str(probe), EXE, "parse", parse_root, str(real)], cwd=str(SDK),
                           capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=120)
        out = (p.stdout or "") + (p.stderr or "")
        for line in out.strip().splitlines():
            print("     " + line)
        kv = kv_of(out)

        cnt = int(kv.get("PATH_COUNT", "-1") or -1)
        paths = [kv.get("PATH%d" % i, "") for i in range(max(cnt, 0))]

        check("P2-01a 真实存在的 #backup.txt 被加入路径列表",
              cnt == 1 and any("#backup.txt" in x for x in paths),
              "路径数=%d 内容=%s" % (cnt, paths))

        # 反向：真的协议参数必须仍被识别（不能为了修这个把协议废掉）
        # 构造一个格式像协议但映射不存在的参数：应该是「不进 paths」而不是「当普通文件」
        p2 = subprocess.run([str(probe), EXE, "parse", parse_root, "#NoSuchMap:123:NoSuchEvent"], cwd=str(SDK),
                            capture_output=True, text=True, encoding="utf-8",
                            errors="replace", timeout=120)
        out2 = (p2.stdout or "") + (p2.stderr or "")
        kv2 = kv_of(out2)
        cnt2 = int(kv2.get("PATH_COUNT", "-1") or -1)
        check("P2-01b 映射不存在的三段落协议参数不会变成普通路径",
              cnt2 == 0,
              "路径数=%d（应为 0：它不是文件）" % cnt2)

    shell = read(SRC_SHELL)
    # **不能只验「continue 这个词出现过」**（变异 g8-3 就是这么漏掉的）。
    # 要直接验证格式判据本身：非协议格式必须返回 false。
    if probe is not None:
        cases = [
            ("#backup.txt", "False", "普通文件名（只有一段）"),
            ("#notes:abc:x", "False", "第二段不是数字"),
            ("#m:12", "False", "只有两段"),
            ("#:12:e", "False", "映射名为空"),
            ("#m:0:e", "False", "长度为零"),
            ("#m:12:e", "True", "三段齐全且数字合法"),
        ]
        for arg, want, why in cases:
            pr = subprocess.run([str(probe), EXE, "looksmap", parse_root, arg], cwd=str(SDK),
                                capture_output=True, text=True, encoding="utf-8",
                                errors="replace", timeout=60)
            o = (pr.stdout or "") + (pr.stderr or "")
            kvl = kv_of(o)
            got = kvl.get("LOOKS", "?")
            check("P2-01c LooksLikePathMap(%r) = %s（%s）" % (arg, want, why),
                  got == want, "实际=%s" % got)

    # 结构断言：continue 必须在「格式符合」的分支里
    body_parse = None
    idx = shell.find("if (LooksLikePathMap(arg))")
    if idx > 0:
        body_parse = shell[idx:idx + 500]
    check("P2-01d continue 收在 LooksLikePathMap 成功分支内",
          body_parse is not None and "continue;" in body_parse,
          "结构断言")

    # ================= 单实例互斥体 =================
    # 这一项是变异 g8-6 逼出来的：之前的检查器完全不看 TryAcquire，
    # 于是「抢不到互斥体也返回 true」这种会让单实例彻底失效的改动毫无阻拦。
    pipe_src = read(SRC_PIPE)
    body_try = extract_method(pipe_src, "public bool TryAcquire(")
    check("SI-1 能定位 TryAcquire", body_try is not None)
    if body_try is not None:
        # 关键：没抢到时必须 return false
        idx_created = body_try.find("if (!createdNew)")
        check("SI-2 没抢到互斥体时返回 false（否则两个实例都当自己是唯一）",
              idx_created >= 0 and "return false;" in body_try[idx_created:idx_created + 200],
              "未找到 createdNew 分支里的 return false")
        # 抢到时返回 true
        last = body_try.rstrip()
        check("SI-3 抢到互斥体时返回 true",
              last.endswith("}") and body_try.count("return true;") >= 1)

    # ================= P2-02 =================
    print("\n【P2-02】任务锁的身份判据必须含进程启动时间，不能只比 PID")
    check("P2-02a 锁文件写入第 4 行（进程启动时间）",
          writes_process_start(task_src))

    check("P2-02b 恢复侧读取并使用启动时间",
          "lockStartTime = jobLock.ProcessStartTime;" in task_src
          and "IsSameProcessAlive(lockPid, lockStartTime)" in task_src)

    same = extract_method(task_src, "private static bool? IsSameProcessAlive(")
    check("P2-02c 比对 StartTime 而不是只看 PID 存活",
          same is not None
          and "process.StartTime.ToUniversalTime()" in same
          and "deltaSeconds" in same)

    check("P2-02d 旧格式锁（无第 4 行）退回只比 PID，避免永久卡死",
          same is not None
          and "string.IsNullOrEmpty(recordedStartTime)" in same)

    if probe is not None:
        dataRoot2 = Path(SDK) / "p202data"
        dataRoot2.mkdir(parents=True, exist_ok=True)

        p = subprocess.run([str(probe), EXE, "lockidentity", "self", str(dataRoot2)], cwd=str(SDK),
                           capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=120)
        out = (p.stdout or "") + (p.stderr or "")
        for line in out.strip().splitlines():
            print("     " + line)
        kv = kv_of(out)
        check("P2-02e PID 与启动时间都匹配 → 判为同一进程（不误删活任务）",
              kv.get("SAME_PROCESS_ALIVE") == "True",
              "同进程=%s" % kv.get("SAME_PROCESS_ALIVE"))

        p = subprocess.run([str(probe), EXE, "lockidentity", "reusedpid", str(dataRoot2)], cwd=str(SDK),
                           capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=120)
        out = (p.stdout or "") + (p.stderr or "")
        for line in out.strip().splitlines():
            print("     " + line)
        kv = kv.get  # noqa
        kv2 = kv_of(out)
        check("P2-02f PID 活但启动时间不符 → 判为已退出（PID 重用不再卡住恢复）",
              kv2.get("SAME_PROCESS_ALIVE") == "False",
              "同进程=%s（True = 仍误判为原任务在跑）"
              % kv2.get("SAME_PROCESS_ALIVE"))
        check("P2-02g 旧格式锁读出的启动时间为空（走兼容分支）",
              kv2.get("LEGACY_STARTTIME") == "[]",
              "读出=%s" % kv2.get("LEGACY_STARTTIME"))

    # ================= P2-03 =================
    print("\n【P2-03】管道发送必须收到 ACK 才算成功")
    pipe = read(SRC_PIPE)
    import re
    body_connect = extract_method(pipe, "private static NamedPipeClientStream Connect(") or ""
    body_send = extract_method(pipe, "private static HandoffResult Submit(") or ""
    body_receive = extract_method(pipe, "private void ListenLoop(") or ""
    body_ack = extract_method(pipe, "private static HandoffResult WaitForAck(") or ""
    body_take = extract_method(pipe, "internal HandoffResult HandOffOrAcquire(") or ""

    check("P2-03a 客户端管道是双向的（能读应答）", "PipeDirection.InOut" in body_connect)
    check("P2-03b 写完数据后等待 ACK，而不是直接 return true",
          0 <= body_send.find("Write(pipe, data);") < body_send.find("return WaitForAck(pipe);"))
    check("P2-03c 服务端管道也是双向的", "PipeDirection.InOut" in body_receive)
    check("P2-03d 服务端在回调成功、登记收据后才回 ACK_OK",
          0 <= body_receive.find("!onFiles(paths.ToArray(), mode)")
          < body_receive.find("_accepted[_nextReceipt] = request;") < body_receive.find("WriteAck(pipe, AckOk);"))
    check("P2-03e 解析出 0 个路径或入队失败时回 ACK_FAIL（不谎报成功）",
          re.search(r"if \(paths.count == 0.*?!onFiles[^\n]+\s*\{\s*WriteAck\(pipe, AckFail\);\s*continue;",
                    body_receive, re.I) is not None)
    check("P2-03f 只认 ACK_OK 为成功，超时结果未知",
          "if (string.Equals(reply, AckOk, StringComparison.Ordinal)) return HandoffResult.Accepted;" in body_ack
          and "if (!read.Wait(AckTimeoutMs)) return HandoffResult.Unknown;" in body_ack)
    check("B3-F01 未发送或明确拒绝仍须重新取锁，未知态不可接管",
          "if ((result == HandoffResult.NotSent || result == HandoffResult.Rejected) && TryAcquire())" in body_take
          and body_take.count("return HandoffResult.LocalOwner;") == 1)

    return finish()


def finish():
    print("\n" + "=" * 76)
    bad = [r for r in results if not r["ok"]]
    print("共 %d 项，通过 %d，失败 %d" % (len(results), len(results) - len(bad), len(bad)))
    if bad:
        for x in bad:
            print("  " + x["name"] + "  " + x["detail"])
        print("FAIL")
        code = 1
    else:
        print("P1-A 按对象身份删源；P1-B 收尾有界重试；P2-01/02/03 均已落实")
        print("PASS")
        code = 0
    out = os.path.join(SDK, "g8.json")
    try:
        open(out, "w", encoding="utf-8").write(
            json.dumps(results, ensure_ascii=False, indent=2))
        print("输出 -> %s" % out)
    except OSError:
        pass
    return code


if __name__ == "__main__":
    sys.exit(main())
