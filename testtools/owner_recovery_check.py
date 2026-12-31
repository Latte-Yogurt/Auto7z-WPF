#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Auto7z owner registration, retry-delete, and stale-job recovery regressions.

This suite runs the probe against a private copy of Debug output so recovery's
7-Zip process scan cannot touch a user's installed Auto7z component path.
"""
import os
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from test_lifecycle import Lifecycle, select_cases  # noqa: E402
from projectpaths import project_root  # noqa: E402

PROJECT = Path(sys.argv[1]) if len(sys.argv) > 1 and not sys.argv[1].startswith("--") else project_root()
SOURCE_APP = PROJECT / "Auto7z_WPF" / "Auto7z_WPF" / "bin" / "Debug" / "Auto7z.exe"
CSC = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")
CASE = "owner_recovery"

PROBE_CS = r'''using System;
using System.IO;
using System.Reflection;
using System.Text;
class OwnerRecoveryProbe {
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

 static Type S;
 static object Call(string name, BindingFlags flags, params object[] args) {
  return S.GetMethod(name, flags).Invoke(null, args);
 }
 static void Check(string name, bool ok, string detail) {
  Console.WriteLine("CHECK|"+name+"|"+(ok?"PASS":"FAIL")+"|"+detail);
 }
 static int Main(string[] a) {
  try {
   string exe=a[0], data=a[1];
   Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", data);
   Environment.SetEnvironmentVariable("AUTO7Z_NO_WATCHDOG", "1");
   Assembly asm=Assembly.LoadFrom(exe);
   S=asm.GetType("Auto7z_WPF.Services.TaskStateService");
   asm.GetType("Auto7z_WPF.Services.AppPaths").GetMethod("EnsureDataDirectory").Invoke(null,null);

   string first=Path.Combine(data,"first_压缩文件_1234567890abcdef");
   string second=Path.Combine(data,"second_压缩文件_1234567890abcdef");
   bool firstOk=(bool)Call("TryMarkTaskStartedWithFormat",BindingFlags.Public|BindingFlags.Static,
      first,"7z","Compress");
   bool secondOk=(bool)Call("TryMarkTaskStartedWithFormat",BindingFlags.Public|BindingFlags.Static,
      second,"7z","Compress");
   bool firstMarker=File.Exists(Path.Combine(first,".auto7z-owner"));
   bool secondMarker=File.Exists(Path.Combine(second,".auto7z-owner"));
   Check("registration_first",firstOk,firstOk.ToString());
   Check("registration_refuses_active_job",!secondOk,secondOk.ToString());
   Check("registration_owner_scope",firstMarker&&!secondMarker,"first="+firstMarker+",second="+secondMarker);
   Call("MarkTaskFinished",BindingFlags.Public|BindingFlags.Static);

   string locked=Path.Combine(data,"locked_压缩文件_1234567890abcdef");
   Directory.CreateDirectory(locked);
   File.WriteAllText(Path.Combine(locked,".auto7z-owner"),"job123\n2026-12-16T00:00:00Z\narchive:payload.7z\n",new UTF8Encoding(false));
   string payload=Path.Combine(locked,"payload.7z.002"); File.WriteAllText(payload,"payload");
   if(!Witness(S,locked,"job123","payload.7z",true)) throw new Exception("Missing writer receipt");
    object failedDelete;
   using(var hold=new FileStream(payload,FileMode.Open,FileAccess.Read,FileShare.None)) {
    failedDelete=Call("DeleteOutputDirectory",BindingFlags.NonPublic|BindingFlags.Static,locked,"job123");
   }
   bool markerSurvived=File.Exists(Path.Combine(locked,".auto7z-owner"));
   object retry=Call("DeleteOutputDirectory",BindingFlags.NonPublic|BindingFlags.Static,locked,"job123");
   Check("delete_failure_is_retained",String.Equals(failedDelete.ToString(),"RetainedSafely",StringComparison.Ordinal),failedDelete.ToString());
   Check("owner_survives_partial_delete",markerSurvived,markerSurvived.ToString());
   Check("delete_retry_succeeds",String.Equals(retry.ToString(),"Deleted",StringComparison.Ordinal)&&!Directory.Exists(locked),retry+";exists="+Directory.Exists(locked));

   string stale=Path.Combine(data,"stale_压缩文件_1234567890abcdef");
   bool staleRegistered=(bool)Call("TryMarkTaskStartedWithFormat",BindingFlags.Public|BindingFlags.Static,
      stale,"7z","Compress");
   File.Delete(Path.Combine(stale,".auto7z-owner"));
   string lockPath=Path.Combine(data,"Auto7z","job.lock");
   string[] lines=File.ReadAllLines(lockPath); lines[1]="2147483647";
   File.WriteAllLines(lockPath,lines,new UTF8Encoding(false));
   Call("CleanupStaleTask",BindingFlags.Public|BindingFlags.Static);
   string state=File.ReadAllText(Path.Combine(data,"Auto7z","TaskState.json"));
   Check("stale_fixture_registered",staleRegistered,staleRegistered.ToString());
   Check("stale_directory_preserved",Directory.Exists(stale),Directory.Exists(stale).ToString());
   Check("stale_lock_released",!File.Exists(lockPath),File.Exists(lockPath).ToString());
   Check("stale_state_done",state.Contains("\"JobState\": \"done\""),state);

   string complete=Path.Combine(data,"complete_压缩文件_1234567890abcdef");
   bool completeRegistered=(bool)Call("TryMarkTaskStartedWithFormat",BindingFlags.Public|BindingFlags.Static,
      complete,"7z","Compress");
   string archive=Path.Combine(complete,"recovered.7z"); File.Copy(a[2],archive);
   lockPath=Path.Combine(data,"Auto7z","job.lock");
   lines=File.ReadAllLines(lockPath); lines[1]="2147483647";
   File.WriteAllLines(lockPath,lines,new UTF8Encoding(false));
   Call("CleanupStaleTask",BindingFlags.Public|BindingFlags.Static);
   state=File.ReadAllText(Path.Combine(data,"Auto7z","TaskState.json"));
   Check("complete_fixture_registered",completeRegistered,completeRegistered.ToString());
   Check("complete_archive_preserved",File.Exists(archive),File.Exists(archive).ToString());
   Check("complete_owner_removed",!File.Exists(Path.Combine(complete,".auto7z-owner")),File.Exists(Path.Combine(complete,".auto7z-owner")).ToString());
   Check("complete_lock_released",!File.Exists(lockPath),File.Exists(lockPath).ToString());
   Check("complete_state_done",state.Contains("\"JobState\": \"done\""),state);

   string unknown=Path.Combine(data,"unknown_压缩文件_1234567890abcdef");
   bool unknownRegistered=(bool)Call("TryMarkTaskStartedWithFormat",BindingFlags.Public|BindingFlags.Static,
      unknown,"7z","Compress");
   string unknownMarker=Path.Combine(unknown,".auto7z-owner");
   File.WriteAllText(unknownMarker,"some-other-job-id\n",new UTF8Encoding(false));
   string heldArchive=Path.Combine(unknown,"held.7z"); File.Copy(a[2],heldArchive);
   lockPath=Path.Combine(data,"Auto7z","job.lock");
   lines=File.ReadAllLines(lockPath); lines[1]="2147483647";
   File.WriteAllLines(lockPath,lines,new UTF8Encoding(false));
   using(var hold=new FileStream(heldArchive,FileMode.Open,FileAccess.Read,FileShare.None)) {
    Call("CleanupStaleTask",BindingFlags.Public|BindingFlags.Static);
   }
   state=File.ReadAllText(Path.Combine(data,"Auto7z","TaskState.json"));
   Check("unknown_fixture_registered",unknownRegistered,unknownRegistered.ToString());
   Check("unknown_archive_preserved",File.Exists(heldArchive),File.Exists(heldArchive).ToString());
   Check("unknown_mismatched_owner_preserved",File.Exists(unknownMarker)&&File.ReadAllText(unknownMarker).StartsWith("some-other-job-id",StringComparison.Ordinal),File.Exists(unknownMarker).ToString());
   Check("unknown_lock_released",!File.Exists(lockPath),File.Exists(lockPath).ToString());
   Check("unknown_state_done",state.Contains("\"JobState\": \"done\""),state);
   return 0;
  } catch(Exception ex) {
   Console.WriteLine("PROBE_ERROR|"+ex);
   return 1;
  }
 }
}'''


def main():
    cases = select_cases([CASE])
    if not cases:
        print("共 0 项，通过 0，失败 0")
        return 0
    if not SOURCE_APP.is_file() or not CSC.is_file():
        print("缺少 Debug Auto7z.exe 或 .NET Framework csc.exe")
        return 2

    lc = Lifecycle("owner_recovery")
    lc.before_all()
    results = []
    try:
        case_dir = lc.before_each(CASE)
        lc.own(case_dir)
        clone = case_dir / "isolated-app"
        shutil.copytree(SOURCE_APP.parent, clone)
        clone_exe = clone / "Auto7z.exe"
        probe_cs = case_dir / "OwnerRecoveryProbe.cs"
        probe_exe = case_dir / "OwnerRecoveryProbe.exe"
        data = case_dir / "data"
        data.mkdir(parents=True,exist_ok=True)
        component_dir=data/"Auto7z"/"7-Zip";component_dir.mkdir(parents=True,exist_ok=True)
        source_modules=PROJECT/"Auto7z_WPF"/"Auto7z_WPF"/"Resources"/"Modules"
        shutil.copy2(source_modules/"7z.exe",component_dir/"7z.exe")
        shutil.copy2(source_modules/"7z.dll",component_dir/"7z.dll")
        archive_source=case_dir/"known-good.txt";archive_source.write_text("known-good archive payload",encoding="utf-8")
        archive_file=case_dir/"known-good.7z"
        make_archive=subprocess.run([str(source_modules/"7z.exe"),"a","-t7z","-y",str(archive_file),str(archive_source)],
                                    cwd=str(source_modules),capture_output=True,timeout=60)
        if make_archive.returncode!=0 or not archive_file.is_file():
            print("无法创建完整归档夹具:",make_archive.returncode)
            print("共 1 项，通过 0，失败 1")
            return 1
        probe_cs.write_text(PROBE_CS, encoding="utf-8")
        lc.own(probe_cs, probe_exe)
        compile_run = subprocess.run([str(CSC), "/nologo", "/out:"+str(probe_exe), str(probe_cs)],
                                     capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=60)
        if compile_run.returncode != 0:
            print(compile_run.stdout, compile_run.stderr)
            print("共 1 项，通过 0，失败 1")
            return 1
        env = dict(os.environ)
        env["AUTO7Z_DATA_ROOT"] = str(data)
        env["AUTO7Z_NO_WATCHDOG"] = "1"
        proc = lc.track_process(subprocess.Popen([str(probe_exe), str(clone_exe), str(data), str(archive_file)],
                              env=env, cwd=str(clone), stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT))
        try:
            out, _ = proc.communicate(timeout=90)
        except subprocess.TimeoutExpired:
            proc.kill()
            out, _ = proc.communicate(timeout=10)
            print(out.decode("utf-8", "replace"))
            print("探针超时")
            return 1
        text = out.decode("utf-8", "replace")
        print(text, end="")
        for line in text.splitlines():
            if line.startswith("CHECK|"):
                parts=line.split("|",3)
                if len(parts)==4:
                    results.append((parts[1],parts[2]=="PASS",parts[3]))
        bad=[r for r in results if not r[1]]
        expected=20
        ok=(proc.returncode==0 and len(results)==expected and not bad)
        print("共 %d 项，通过 %d，失败 %d" % (len(results),sum(1 for r in results if r[1]),len(bad)+(0 if len(results)==expected else 1)))
        if len(results)!=expected:
            print("用例数量不符：期望 %d，实际 %d"%(expected,len(results)))
        return 0 if ok else 1
    finally:
        lc.after_all(keep=bool(os.environ.get("AUTO7Z_TEST_KEEP")))


if __name__ == "__main__":
    sys.exit(main())
