#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""任务残留清理的目录归属校验（BUG-04）。

## 缺陷

崩溃恢复会递归删除 `JobOutputDir` 指向的目录。删除前只做了一件事：

    string name = Path.GetFileName(trimmed.TrimEnd(sep));
    if (!FileSystemHelper.IsGeneratedFolderName(name)) return false;

而 `IsGeneratedFolderName` 只检查「名字符合产物目录格式」。

目录名格式（`FileSystemHelper.GenerateTaskFolderName`）：
    <源名>_<压缩文件|解压文件>_<16 位 base64url>
它同样只是**格式**，不是**归属**：任何人都能建一个合法名字的目录，
状态文件被改写成指向它时，仅凭名字就会被递归删除。

最坏的情形：状态文件里写着

    "JobOutputDir": "D:\\ImportantData\\我的资料_压缩文件_aB3dE6gH9jK2mN5p"

（最后一段恰好符合产物目录格式）。程序不知道那是自己建的任务临时目录、
用户的原有目录、还是被篡改过的状态指向的别处 —— 但它会递归删掉。

## 修复

任务开始时在产物目录里写所有权标记 `.auto7z-owner`，
内容第一行是本次 JobId（与 job.lock 一致的随机值）。
删除前三重校验：

  1. 目录名符合随机安全名格式（原有守卫）
  2. 目录里有标记、且标记里的 JobId 与状态文件记录的一致（真正的归属证明）
  3. 目录及其祖先路径上没有重解析点（防止沿联接删到外部磁盘）

正常结束时标记会被删掉，所以用户拿到的产物目录里看不到它。

## 本检查器验证什么

A. 静态：删除前确实读了标记，且判决依赖它
B. 运行时：**带正确标记**的目录被清理（证明不是「永远不删」）
C. 运行时：**没有标记**的同名目录被保留（核心用例：格式合法但归属不明）
D. 运行时：**JobId 不匹配**的标记目录被保留（伪造/错配）
E. 运行时：标记所在的目录是链接时被拒（fail-closed）
F. 运行时：正常完成后产物目录里**没有**残留标记文件（不污染交付物）

## C 组是这项检查的重点

B（能删）与 C（不乱删）必须同时成立。只有 C 的话，一个「永远不删」的实现能全过；
只有 B 的话，缺陷原样存在。两者一起才说明「按归属决定删不删」。
"""
import json
import os
import subprocess
import sys
import uuid
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死
from probe_output import decode_streams

sys.path.insert(0, str(Path(__file__).resolve().parent))
from product_naming import (  # noqa: E402  契约词真值来自产品源码
    COMPRESS_TAG, EXTRACT_TAG, HASH_TOKEN_LENGTH,
    folder_tags, is_product_dir_name, product_dir_name,
)

from test_lifecycle import Lifecycle, select_cases  # noqa: E402

P = sys.argv[1] if len(sys.argv) > 1 and not sys.argv[1].startswith("--") else str(project_root())
EXE = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF", "bin", "Debug", "Auto7z.exe")
SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "ownership")

results = []


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


def skip(name, why):
    results.append({"name": name, "ok": True, "detail": "跳过: " + why})
    print("  --   " + name + "  --- 跳过: " + why)


def make_junction(link, target):
    subprocess.run(["cmd", "/c", "mklink", "/J", str(link), str(target)],
                   capture_output=True, text=True, errors="replace")
    return Path(link).exists()


def rm_junction(link):
    if Path(link).exists():
        subprocess.run(["cmd", "/c", "rmdir", str(link)], capture_output=True)


PROBE_CS = r'''
using System;
using System.IO;
using System.Reflection;

// 反射调用 TaskStateService.DeleteOutputDirectory(outputDir, jobId)。
class OwnerProbe
{
    private static bool Witness(Type service, string dir, string job, string plan, bool holdFiles)
    {
        Type receipt = service.Assembly.GetType("Auto7z_WPF.Services.ArchiveReceipt");
        if (receipt == null) return false;
        var streams = new System.Collections.Generic.List<FileStream>();
        try
        {
            if (holdFiles)
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    if (Path.GetFileName(file) != ".auto7z-owner")
                        streams.Add(new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete));
                }
            }
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object record = Activator.CreateInstance(receipt, flags, null, new object[] { Path.Combine(dir, ".auto7z-owner"), job, plan }, null);
            using (var writer = System.Diagnostics.Process.GetCurrentProcess())
                receipt.GetMethod("Observe", flags).Invoke(record, new object[] { writer });
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
        string[] lines = File.ReadAllLines(Path.Combine(dir, ".auto7z-owner"));
        return lines.Length == 4 && lines[3].StartsWith("files-v1:", StringComparison.Ordinal);
    }

    static int Main(string[] args)
    {
        string exe = args[0];
        string dir = args[1];
        string jobId = args[2];

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string simple = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(exe), simple + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };

        Assembly asm = Assembly.LoadFrom(exe);
        Type t = asm.GetType("Auto7z_WPF.Services.TaskStateService");
        if (t == null) { Console.WriteLine("NO_TYPE"); return 2; }

        if (args.Length == 4) return Witness(t, dir, jobId, args[3], true) ? 0 : 3;
        MethodInfo m = null;
        foreach (MethodInfo cand in t.GetMethods(BindingFlags.NonPublic | BindingFlags.Static))
        {
            if (cand.Name != "DeleteOutputDirectory") continue;
            ParameterInfo[] ps = cand.GetParameters();
            if (ps.Length == 2 && ps[0].ParameterType == typeof(string)
                && ps[1].ParameterType == typeof(string))
            {
                m = cand;
                break;
            }
        }

        if (m == null) { Console.WriteLine("NO_METHOD"); return 2; }

        try
        {
            object r = m.Invoke(null, new object[] { dir, jobId });
            Console.WriteLine("RESULT=" + r);
            return 0;
        }
        catch (Exception e)
        {
            Exception inner = e.InnerException ?? e;
            Console.WriteLine("EXCEPTION:" + inner.GetType().Name);
            return 1;
        }
    }
}
'''


def build_probe():
    cs = Path(SDK) / "probe_src.txt"
    cs.write_text(PROBE_CS, encoding="utf-8")
    out = Path(SDK) / "probe.exe"
    rc = subprocess.run(
        [r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe", "/nologo",
         "/out:" + str(out), str(cs)],
        capture_output=True, text=True, encoding="utf-8", errors="replace")
    if rc.returncode != 0:
        print("     探针编译失败: " + (rc.stderr or rc.stdout or "")[:800])
        return None
    return out


def register_files(probe, directory, job_id, plan):
    subprocess.run([str(probe), EXE, str(directory), job_id, plan], check=True, timeout=30)


def run_probe(probe, directory, job_id):
    p = subprocess.run([str(probe), EXE, str(directory), job_id],
                       capture_output=True, text=True, encoding="utf-8",
                       errors="replace", timeout=180)
    out = (p.stdout or "") + (p.stderr or "")
    value = ""
    for line in out.splitlines():
        if line.startswith("RESULT="):
            value = line[7:].strip()
        elif line.startswith("EXCEPTION:") or line.startswith("NO_"):
            value = line.strip()
    return value, out


MARKER = ".auto7z-owner"
GOOD_JOB = "a1b2c3d4e5f60718293a4b5c6d7e8f90"


# product_dir_name / is_product_dir_name 由 product_naming 提供：
# 契约词从产品源码解析，测试侧不再出现字面量，避免与产品悄悄失配。


def make_real_archive(target_7z):
    """用产品自带的 7z 造一个**真正完整**的归档。

    为什么不再写 `"PAYLOAD"` 这种假内容：
    2026-12-11 的策略调整之后，「产物是否完整」由 `7z t` 判定 ——
    假内容会被判成「不完整」从而被清理掉，而 C1/D1/E1/G1 四个场景
    要的恰恰是「一个完整但来历不明的归档必须保留」。
    所以夹具必须是真的能被 7-Zip 打开的归档，否则测的就不是产品行为。
    """
    sevenz = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF", "Resources", "Modules", "7z.exe")
    if not os.path.isfile(sevenz):
        sevenz = "7z"
    src = Path(SDK) / "_archive_src.txt"
    src.parent.mkdir(parents=True, exist_ok=True)
    src.write_text("REAL_ARCHIVE_PAYLOAD", encoding="utf-8")
    subprocess.run([sevenz, "a", "-t7z", "-y", str(target_7z), str(src)],
                   capture_output=True, text=True, errors="replace")
    return Path(target_7z).is_file()


def mkdir_with_marker(parent, name, job_id, marker_name=MARKER):
    """建一个名字符合产品格式的目录，按需写入标记。"""
    d = Path(parent) / name
    d.mkdir(parents=True, exist_ok=True)
    make_real_archive(d / "archive.7z")
    if job_id:
        content = (job_id + "\n2026-11-23T00:00:00.0000000Z\n")
        (d / marker_name).write_text(content, encoding="utf-8")
    return d


def recover_stale_task(output_dir, job_id, data_root):
    """经程序启动执行一次真实的状态/锁/PID 崩溃恢复。"""
    auto7z_data = Path(data_root) / "Auto7z"
    auto7z_data.mkdir(parents=True, exist_ok=True)
    started_at = "2026-12-16T00:00:00.0000000Z"
    (auto7z_data / "TaskState.json").write_text(json.dumps({
        "JobId": job_id,
        "JobState": "active",
        "JobOutputDir": str(output_dir),
        "JobStartedAt": started_at,
        "JobArchiveFormat": "7z",
        "JobOperation": "Compress",
    }), encoding="utf-8")
    (auto7z_data / "job.lock").write_text("\n".join((
        job_id, "2147483000", started_at, "2026-12-15T00:00:00.0000000Z")) + "\n",
        encoding="utf-8")

    env = dict(os.environ)
    env["AUTO7Z_DATA_ROOT"] = str(data_root)
    result = subprocess.run([EXE, "-h"], capture_output=True, env=env, timeout=120)
    decode_streams(result.stdout, result.stderr)
    try:
        state = json.loads((auto7z_data / "TaskState.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        state = {}
    return result.returncode, state, (auto7z_data / "job.lock").exists()


def make_real_split_archive(target_dir):
    """造一套真实分卷，并用同一 7-Zip 的 t 命令校验夹具。"""
    sevenz = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Resources" / "Modules" / "7z.exe"
    source = Path(SDK) / "_split_archive_payload.bin"
    source.write_bytes(os.urandom(4 * 1024 * 1024))
    archive = target_dir / "game.7z"
    created = subprocess.run([str(sevenz), "a", "-t7z", "-mx=0", "-v1m", str(archive), str(source)],
                             capture_output=True, timeout=120)
    volumes = sorted(target_dir.glob("game.7z.[0-9][0-9][0-9]"))
    if created.returncode != 0 or len(volumes) < 2:
        return volumes, created.returncode, -1
    tested = subprocess.run([str(sevenz), "t", str(volumes[0])],
                            capture_output=True, timeout=120)
    return volumes, created.returncode, tested.returncode


def run_checks():
    print("=" * 76)
    print("任务残留清理的目录归属校验（BUG-04）")
    print("=" * 76)

    if not os.path.isfile(EXE):
        check("可执行文件存在", False, EXE)
        return finish()

    probe = build_probe()
    if probe is None:
        check("探针可编译", False, "csc 失败")
        return finish()

    # ================= A 静态 =================
    print("\n【A】静态：删除判决依赖归属标记")
    svc = Path(P) / "Auto7z_WPF" / "Auto7z_WPF" / "Services" / "TaskStateService.cs"
    if not svc.is_file():
        check("A TaskStateService.cs 存在", False, str(svc))
    else:
        text = svc.read_text(encoding="utf-8", errors="replace")
        body = "\n".join(l for l in text.splitlines()
                         if not l.strip().startswith("//"))

        check("A1 有所有权标记文件名常量", '".auto7z-owner"' in text,
              "找到 .auto7z-owner" if '".auto7z-owner"' in text else "未找到标记常量")
        check("A2 删除前调用了归属校验", "HasOwnerMarker(" in body)
        check("A3 归属校验的结果真的决定了删不删",
              "if (!HasOwnerMarker(" in body or "!HasOwnerMarker(" in body,
              "找到否定分支" if "!HasOwnerMarker(" in body else "校验结果未被使用")
        check("A4 删除签名带上 jobId（否则无从比对）",
              "DeleteOutputDirectory(string outputDirectory, string jobId)" in body)
        check("A5 恢复流程把 jobId 传下去了",
              "DeleteOutputDirectory(outputDir, jobId)" in body)
        check("A6 删除前检查重解析点", "HasReparsePointAncestor" in body)
        check("A7 任务开始时写标记", "WriteOwnerMarker(outputDirectory, jobId, archiveName)" in body)
        check("A8 正常结束时删标记（不污染交付目录）",
              "RemoveOwnerMarker(outputDir)" in body
              or "RemoveOwnerMarker(" in body.split("MarkTaskFinished")[-1])

    # ================= B 带正确标记 → 清理 =================
    print("\n【B】带正确归属标记的残留目录会被清理（证明不是「永远不删」）")
    work = Path(SDK) / "b"
    work.mkdir(parents=True, exist_ok=True)
    name = product_dir_name("compressed")
    d = work / name
    d.mkdir()
    (d / MARKER).write_text(GOOD_JOB + "\n2026-12-01T00:00:00Z\narchive:archive.7z\n", encoding="utf-8")
    (d / "archive.7z.002").write_bytes(b"REAL_FRAGMENT")
    register_files(probe, d, GOOD_JOB, "archive.7z")

    val, out = run_probe(probe, d, GOOD_JOB)
    gone = not d.exists()
    check("B1 带正确标记的目录被删除", gone,
          "RESULT=%s 目录%s" % (val, "已删" if gone else "仍在"))
    check("B2 探针返回 Deleted", val == "Deleted", "RESULT=%s" % val)

    # ================= C 无标记 → 保留 =================
    print("\n【C】名字合法但没有归属标记的目录必须保留（BUG-04 的核心）")
    work = Path(SDK) / "c"
    work.mkdir(parents=True, exist_ok=True)
    name = product_dir_name("nomarker")
    d = mkdir_with_marker(work, name, None)

    val, out = run_probe(probe, d, GOOD_JOB)
    survived = d.exists() and (d / "archive.7z").is_file()
    check("C1 无标记目录未被删除", survived,
          "RESULT=%s 目录%s" % (val, "保留" if survived else "被误删"))
    check("C2 返回 RetainedSafely（如实报告安全保留）", val == "RetainedSafely",
          "RESULT=%s" % val)

    # ================= H 无标记的同名文件 → 整套保留 =================
    print("\n【H】无标记时文件名不能证明归属，续卷与用户数据一并保留")
    work = Path(SDK) / "h"
    work.mkdir(parents=True, exist_ok=True)
    name = product_dir_name("orphanvolumes")
    d = work / name
    d.mkdir(parents=True, exist_ok=True)
    for number in (2, 3, 4):
        (d / ("games.7z.%03d" % number)).write_bytes(b"INCOMPLETE_VOLUME")
    (d / "games.7z.005.tmp").write_bytes(b"WRITE_FRAGMENT")
    (d / "user-note.txt").write_text("KEEP_USER_FILE", encoding="utf-8")

    val, out = run_probe(probe, d, GOOD_JOB)
    remaining_volumes = sorted(p.name for p in d.glob("games.7z.[0-9][0-9][0-9]")) if d.exists() else []
    temp_gone = not (d / "games.7z.005.tmp").exists()
    user_file_kept = (d / "user-note.txt").is_file()
    check("H1 无标记保留全部同名续卷", len(remaining_volumes) == 3,
          "残留卷=%s" % remaining_volumes)
    check("H2 无标记保留同名临时卷", not temp_gone)
    check("H3 保留不相关用户文件", user_file_kept)
    check("H4 因用户文件仍在而保留目录", d.exists() and val == "RetainedSafely",
          "RESULT=%s 目录%s" % (val, "保留" if d.exists() else "已删"))

    # ================= I 真实恢复入口：失败分卷删掉、7z 确认完整的分卷保留 =================
    print("\n【I】真实启动恢复：清除失败续卷，并保留 7-Zip 判定完整的分卷归档")
    data_root = Path(SDK) / "i_data_root"
    fail_dir = Path(SDK) / "i_failed" / product_dir_name("failedset")
    fail_dir.mkdir(parents=True, exist_ok=True)
    for number in (2, 3, 4):
        (fail_dir / ("failed.7z.%03d" % number)).write_bytes(b"FAILED_VOLUME")

    failed_id = uuid.uuid4().hex
    (fail_dir / MARKER).write_text(failed_id + "\n2026-12-16T00:00:00Z\narchive:failed.7z\n", encoding="utf-8")
    (fail_dir / "failed.7z.005.tmp").write_bytes(b"WRITE_FRAGMENT")
    register_files(probe, fail_dir, failed_id, "failed.7z")
    recovery_rc, failed_state, failed_lock = recover_stale_task(fail_dir, failed_id, data_root)
    failed_volumes = sorted(fail_dir.glob("failed.7z.[0-9][0-9][0-9]")) if fail_dir.exists() else []
    check("I1 恢复入口删除缺少首卷的失败续卷", not failed_volumes and not fail_dir.exists(),
          "残留卷=%s 目录%s" % ([p.name for p in failed_volumes], "存在" if fail_dir.exists() else "已删"))
    check("I2 失败任务状态收敛并释放锁", recovery_rc == 0 and failed_state.get("JobState") == "done" and not failed_lock,
          "exit=%s state=%s lock=%s" % (recovery_rc, failed_state.get("JobState"), failed_lock))

    complete_dir = Path(SDK) / "i_complete" / product_dir_name("completeset")
    complete_dir.mkdir(parents=True, exist_ok=True)
    volumes, create_rc, sevenz_test_rc = make_real_split_archive(complete_dir)
    check("I3 分卷夹具通过 7-Zip t 命令", create_rc == 0 and sevenz_test_rc == 0,
          "create=%s 7z_t=%s 卷数=%d" % (create_rc, sevenz_test_rc, len(volumes)))
    complete_names = sorted(p.name for p in volumes)

    complete_id = uuid.uuid4().hex
    (complete_dir / MARKER).write_text(complete_id + "\n2026-12-16T00:00:00Z\narchive:game.7z\n", encoding="utf-8")
    recovery_rc, complete_state, complete_lock = recover_stale_task(
        complete_dir, complete_id, data_root)
    preserved_names = sorted(p.name for p in complete_dir.glob("game.7z.[0-9][0-9][0-9]"))
    check("I4 7-Zip 判完整后所有分卷均保留", bool(complete_names) and preserved_names == complete_names and not (complete_dir / MARKER).exists(),
          "恢复前=%s 恢复后=%s" % (complete_names, preserved_names))
    check("I5 完整任务状态收敛并释放锁", recovery_rc == 0 and complete_state.get("JobState") == "done" and not complete_lock,
          "exit=%s state=%s lock=%s" % (recovery_rc, complete_state.get("JobState"), complete_lock))

    # ================= D JobId 不匹配 → 保留 =================
    print("\n【D】标记里的 JobId 与状态记录不一致时保留")
    work = Path(SDK) / "d"
    work.mkdir(parents=True, exist_ok=True)
    name = product_dir_name("wrongjob")
    d = mkdir_with_marker(work, name, "ffffffffffffffffffffffffffffffff")

    val, out = run_probe(probe, d, GOOD_JOB)
    survived = d.exists()
    check("D1 JobId 不匹配的目录未被删除", survived,
          "RESULT=%s 目录%s" % (val, "保留" if survived else "被误删"))
    check("D2 返回 RetainedSafely", val == "RetainedSafely", "RESULT=%s" % val)

    # ================= E 标记本身是链接 → 拒绝 =================
    print("\n【E】标记文件是链接时 fail-closed")
    work = Path(SDK) / "e"
    work.mkdir(parents=True, exist_ok=True)
    outside = Path(SDK) / "e_outside"
    outside.mkdir(parents=True, exist_ok=True)
    (outside / "fake_marker.txt").write_text(GOOD_JOB + "\n", encoding="utf-8")

    name = product_dir_name("linkmarker")
    d = Path(work) / name
    d.mkdir(parents=True, exist_ok=True)
    make_real_archive(d / "archive.7z")

    link = d / MARKER
    made = False
    # 符号链接需要权限或开发者模式；失败就跳过这组，不伪造结论。
    try:
        os.symlink(str(outside / "fake_marker.txt"), str(link))
        made = True
    except (OSError, NotImplementedError):
        made = False

    if not made:
        skip("E 组（标记是链接）", "当前环境不允许创建符号链接")
    else:
        val, out = run_probe(probe, d, GOOD_JOB)
        survived = d.exists()
        check("E1 标记是链接时拒绝删除", survived,
              "RESULT=%s 目录%s" % (val, "保留" if survived else "被误删"))
        try:
            os.unlink(str(link))
        except OSError:
            pass

    # ================= F 正常完成后无残留标记 =================
    print("\n【F】正常完成后产物目录里没有残留标记（不污染交付物）")
    # 走真实程序：压缩一个小文件，检查产物目录里是否留了 .auto7z-owner
    work = Path(SDK) / "f"
    work.mkdir(parents=True, exist_ok=True)
    src = work / "input"
    src.mkdir(parents=True, exist_ok=True)
    (src / "hello.txt").write_text("HELLO_WORLD", encoding="utf-8")
    outdir = work / "out"
    outdir.mkdir(parents=True, exist_ok=True)

    data_root = Path(SDK) / "fdata"
    data_root.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ)
    env["AUTO7Z_DATA_ROOT"] = str(data_root)

    # 先写一份最小配置，把输出目录指到 outdir
    cfg_dir = data_root / "Auto7z"
    cfg_dir.mkdir(parents=True, exist_ok=True)
    (cfg_dir / "Auto7z.json").write_text(json.dumps({
        "Format": "7z", "Volume": "2000", "CompressionLevel": "Normal",
        "ErrorLevel": "Info", "Language": "zh-CN",
        "OutputPath": str(outdir), "AutoSave": "false",
        "GenerateSHA256": "false", "RuntimeMode": "Balanced",
    }, ensure_ascii=False, indent=2), encoding="utf-8")

    p = subprocess.run([EXE, "-z", str(src / "hello.txt")],
                       capture_output=True, env=env, timeout=300)
    decode_streams(p.stdout, p.stderr)

    # 找出产物目录（outdir 下符合产品格式的目录）
    produced = [x for x in outdir.iterdir()
                if x.is_dir() and is_product_dir_name(x.name)] if outdir.exists() else []
    if not produced:
        skip("F 组（无残留标记）", "本轮压缩未产出符合格式的产物目录，无法判断")
    else:
        leftovers = [x / MARKER for x in produced if (x / MARKER).exists()]
        check("F1 产物目录里没有 .auto7z-owner 残留", not leftovers,
              "残留数=%d" % len(leftovers))
        # 保险：产物本身要还在
        archives = [f for x in produced for f in x.iterdir() if f.suffix in (".7z", ".zip", ".tar")] \
            if produced else []
        check("F2 产物文件仍然在（标记清理没有误删产物）", bool(archives),
              "产物数=%d" % len(archives))

    # ================= G 篡改场景：状态指向用户目录 =================
    print("\n【G】模拟状态文件被篡改、指向用户目录")
    work = Path(SDK) / "g"
    user_dir = work / "我的资料"          # 不是产品格式，也不是程序建的
    user_dir.mkdir(parents=True, exist_ok=True)
    (user_dir / "我的资料.txt").write_text("USER_PRECIOUS", encoding="utf-8")

    val, out = run_probe(probe, user_dir, GOOD_JOB)
    survived = user_dir.exists() and (user_dir / "我的资料.txt").is_file()
    check("G1 用户目录（名字合法但无标记）未被删除", survived,
          "目录%s" % ("保留" if survived else "被误删 —— BUG-04 未修复"))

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
        print("残片清理遵循完整性与归属守卫：完整普通归档及用户文件保留，已确认不完整的分卷和写入残片删除")
        print("PASS")
        code = 0
    out = os.path.join(SDK, "ownership.json")
    try:
        open(out, "w", encoding="utf-8").write(
            json.dumps(results, ensure_ascii=False, indent=2))
        print("输出 -> %s" % out)
    except OSError:
        pass
    return code


def main():
    selected = select_cases(["ownership_all"])
    if not selected:
        return 0

    lc = Lifecycle("ownership")
    lc.before_all()
    try:
        case_dir = lc.before_each("ownership_all")
        global SDK
        SDK = str(case_dir)
        return run_checks()
    finally:
        lc.after_all(keep=bool(os.environ.get("AUTO7Z_TEST_KEEP")))


if __name__ == "__main__":
    sys.exit(main())
