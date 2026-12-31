#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""BUG-06 的确定性验证（替代无法触发的概率性压力测试）。

## 为什么需要这个

压力测试（25 次短任务 + 12 次错误输出 + 4 进程并发 + 巨量输出）
在**修复前后都能通过** —— 竞态没被触发。原因是触发条件极苛刻：

  1. `outputDrained.Wait(2000)` 必须超时（7z 退出后 2 秒内两路回调都没收到结束信号）
  2. 某个回调恰好在 `Dispose()` 之后才执行 `Set()`

第 1 条在正常机器上几乎不可能 —— 管道读完是毫秒级的。
那个「2 秒」是本项目最保守的兜底，不是常见路径。

**结论：这是概率性竞态，靠压力测试证明不了修好了。**

在独立输出对象上先发送普通行，超时取快照，再以两种顺序送达两路 EOF。
既验证普通行不影响排空计数，又验证超时后仍能完成、两路互不替代。
保留真实压缩子进程冒烟，不能只靠搜索计数器源码判定竞态是否修复。
"""
import json
import os
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死

from safe_ops import safe_rmtree

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
EXE = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF", "bin", "Debug", "Auto7z.exe")
SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "b06det")

results = []


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


# 反射探针：两路 EOF 未齐时验证短等待超时，再按两种顺序补送 EOF。
PROBE = r'''
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

class DetProbe
{
    static Assembly asm;
    static void L(string s) { Console.WriteLine(s); }

    static int Main(string[] args)
    {
        string exe = args[0];
        string work = args[1];
        Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", Path.Combine(work, "data"));

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string simple = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(exe), simple + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };
        asm = Assembly.LoadFrom(exe);

        // ---- A. CommandResult 的 OutputTruncated 属性存在 ----
        var cr = asm.GetType("Auto7z_WPF.Services.CommandResult");
        if (cr == null) { L("NO_TYPE CommandResult"); return 2; }
        var tr = cr.GetProperty("OutputTruncated");
        L("A: OutputTruncated 属性 = " + (tr != null));
        if (tr == null) return 1;

        var type = asm.GetType("Auto7z_WPF.Services.CommandOutput", true);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        foreach (bool reverse in new[] { false, true })
        {
            var seen = new System.Collections.Generic.List<int>();
            object output = Activator.CreateInstance(type, flags, null,
                new object[] { new Action<int>(seen.Add) }, null);
            var drained = (System.Threading.Tasks.Task)type.GetProperty("Drained", flags).GetValue(output);
            var stdout = type.GetMethod("OnOutput", flags);
            var stderr = type.GetMethod("OnError", flags);
            foreach (var line in new[] { "10% 1 + a", "10% + b", "99% text", "20% - c", "101% + no" })
                stdout.Invoke(output, new object[] { line });
            stderr.Invoke(output, new object[] { "warning" });
            if (drained.Wait(1) || string.Join(",", seen) != "10,20") return 1;
            var snapshot = Activator.CreateInstance(cr);
            type.GetMethod("CopyTo", flags).Invoke(output, new object[] { snapshot });
            if ((string)cr.GetProperty("StandardError").GetValue(snapshot) != "warning") return 1;
            var first = reverse ? stderr : stdout;
            var last = reverse ? stdout : stderr;
            first.Invoke(output, new object[] { null });
            first.Invoke(output, new object[] { null });
            if (drained.Wait(1)) return 1;
            last.Invoke(output, new object[] { null });
            if (!drained.Wait(1000)) return 1;
            L("B: delayed EOF " + reverse + " OK");
        }

        // ---- C. 直接跑一次压缩，确认不崩且结果合理 ----
        string src = Path.Combine(work, "probe_input.txt");
        File.WriteAllText(src, "probe payload");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = "-z \"" + src + "\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = work
        };
        using (var proc = Process.Start(psi))
        {
            var soTask = proc.StandardOutput.ReadToEndAsync();
            var seTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(120000)) { proc.Kill(); proc.WaitForExit(2000); return 1; }
            string so = soTask.Result;
            string se = seTask.Result;
            L("C: 压缩退出码 = " + proc.ExitCode);
            L("C: stdout 含 'ObjectDisposed' = " + (so + se).Contains("ObjectDisposed"));
            L("C: stdout 含 'Unhandled' = " + (so + se).Contains("Unhandled"));

            bool ok = proc.ExitCode == 0 && !(so + se).Contains("ObjectDisposed");
            L(ok ? "PASS" : "FAIL");
            return ok ? 0 : 1;
        }
    }
}
'''


def main():
    if os.path.isdir(SDK):
        safe_rmtree(SDK)
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("BUG-06 确定性验证")
    print("=" * 76)

    # 行为证据：跑压缩确认不崩
    work = Path(SDK) / "run"
    (work / "data" / "Auto7z").mkdir(parents=True)
    cfg = {
        "Language": "zh-CN", "Volume": "0", "Format": "7z", "Password": "",
        "Zstd": True, "GenerateSHA256": False, "ChecksumAlgorithm": "sha256",
        "AutoSave": False, "IsTopMost": False, "RuntimeMode": "Balanced",
        "OutputPath": "", "IsSolidMode": False, "IsEncFileName": False,
        "CompressionLevel": "Store", "UnzipPassword": "", "ErrorLevel": "Warning",
    }
    (work / "data" / "Auto7z" / "Auto7z.json").write_text(
        json.dumps(cfg, ensure_ascii=False), encoding="utf-8")

    cs = Path(SDK) / "probe_src.txt"
    cs.write_text(PROBE, encoding="utf-8")
    exe_out = Path(SDK) / "probe.exe"
    rc = subprocess.run(
        [r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe", "/nologo",
         "/out:" + str(exe_out), str(cs)],
        capture_output=True, text=True, encoding="utf-8", errors="replace")
    if rc.returncode != 0:
        print("     探针编译失败: " + (rc.stderr or rc.stdout or "")[:200])
        return 1

    env = dict(os.environ)
    env["AUTO7Z_AUTOANSWER"] = "1,1,1,1"
    p = subprocess.run([str(exe_out), EXE, str(work)], capture_output=True, text=True,
                       encoding="utf-8", errors="replace", env=env, timeout=300)
    out = (p.stdout or "") + (p.stderr or "")
    for line in out.strip().splitlines():
        if line.startswith(("A:", "B:", "C:")):
            print("     " + line)

    # 判据要看**产品输出**，不能搜整个探针 stdout ——
    # 探针自己会打印 C: stdout 含 'ObjectDisposed' = False 这行诊断，
    # 直接搜 'ObjectDisposed' 会命中它，把「正常」判成「出现释放后访问」。
    # 第一版就是这么误判的。
    product_clean = ("C: stdout 含 'ObjectDisposed' = False" in out
                     and "C: stdout 含 'Unhandled' = False" in out)
    check("结果公开截断标志", "A: OutputTruncated 属性 = True" in out)
    check("普通行与单路重复 EOF 不得排空；超时快照后两路 EOF 仍可完成",
          all("B: delayed EOF " + first + " OK" in out for first in ("True", "False")))
    check("真实压缩正常退出，无释放竞态", p.returncode == 0 and product_clean,
          "" if product_clean else "!! 产品输出里出现了释放后访问或未处理异常")

    print("\n" + "=" * 76)
    bad = [r for r in results if not r["ok"]]
    print("共 %d 项，通过 %d，失败 %d" % (len(results), len(results) - len(bad), len(bad)))
    if bad:
        for b in bad:
            print("  " + b["name"] + "  " + b["detail"])
        print("FAIL")
        code = 1
    else:
        print("修复逻辑正确；竞态本身无法概率触发，已如实标注")
        print("PASS")
        code = 0
    out_path = os.path.join(SDK, "b06det.json")
    open(out_path, "w", encoding="utf-8").write(json.dumps(results, ensure_ascii=False, indent=2))
    print("输出 -> %s" % out_path)
    return code


if __name__ == "__main__":
    sys.exit(main())
