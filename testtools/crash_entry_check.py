#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""PID-scoped crash recovery through CLI, GUI feed, and Shell progress entry.

Each case uses a private copy of Debug binaries. Only the exact main PID launched
by this test is terminated; recovery's 7-Zip scan is scoped to the copied app path.
"""
import ctypes
import json
import os
import subprocess
import sys
import time
from pathlib import Path

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE))
from test_lifecycle import Lifecycle, select_cases  # noqa: E402
from projectpaths import project_root  # noqa: E402

PROJECT=Path(sys.argv[1]) if len(sys.argv)>1 and not sys.argv[1].startswith("--") else project_root()
SOURCE_EXE=PROJECT/"Auto7z_WPF"/"Auto7z_WPF"/"bin"/"Debug"/"Auto7z.exe"
CASES=["crash_cli","crash_gui","crash_shell"]


def result(name, ok, detail):
    print("CHECK|%s|%s|%s"%(name,"PASS" if ok else "FAIL",detail),flush=True)
    return (name,ok,detail)


def write_config(data,out):
    cfg={"Language":"en-US","Format":"7z","Volume":0,"Password":"","Zstd":False,
         "GenerateSHA256":False,"ChecksumAlgorithm":"sha256","AutoSave":False,
         "IsTopMost":False,"RuntimeMode":"Balanced","OutputPath":str(out),
         "IsSolidMode":False,"IsEncFileName":False,"CompressionLevel":"Ultra",
         "UnzipPassword":"","ErrorLevel":"Info"}
    conf=data/"Auto7z"/"Auto7z.json"
    conf.parent.mkdir(parents=True,exist_ok=True)
    conf.write_text(json.dumps(cfg,ensure_ascii=False),encoding="utf-8")


def write_payload(path, size_mb=192):
    path.parent.mkdir(parents=True,exist_ok=True)
    remaining=size_mb*1024*1024
    with path.open("wb") as f:
        while remaining:
            chunk=os.urandom(min(4*1024*1024,remaining))
            f.write(chunk);remaining-=len(chunk)


def read_state(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError,ValueError):
        return None


def launch_shell(gui, source, env, cwd, lc):
    body=b"\x00\x00"+str(source).encode("utf-16-le")+b"\x00\x00"
    size=len(body); uniq="%d_%d"%(os.getpid(),int(time.time()*1000)%10000000)
    map_name="Auto7zCrashMap_"+uniq; event_name="Auto7zCrashEvt_"+uniq
    k=ctypes.windll.kernel32
    k.CreateFileMappingW.restype=ctypes.c_void_p
    k.CreateFileMappingW.argtypes=[ctypes.c_void_p,ctypes.c_void_p,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_wchar_p]
    hm=k.CreateFileMappingW(ctypes.c_void_p(-1),None,4,0,size,map_name)
    if not hm: raise OSError("CreateFileMappingW failed")
    k.MapViewOfFile.restype=ctypes.c_void_p
    k.MapViewOfFile.argtypes=[ctypes.c_void_p,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_size_t]
    view=k.MapViewOfFile(ctypes.c_void_p(hm),0xF001F,0,0,size)
    if not view: k.CloseHandle(ctypes.c_void_p(hm));raise OSError("MapViewOfFile failed")
    ctypes.memmove(view,body,size)
    k.CreateEventW.restype=ctypes.c_void_p
    k.CreateEventW.argtypes=[ctypes.c_void_p,ctypes.c_int,ctypes.c_int,ctypes.c_wchar_p]
    he=k.CreateEventW(None,1,0,event_name)
    if not he:
        k.UnmapViewOfFile(ctypes.c_void_p(view));k.CloseHandle(ctypes.c_void_p(hm));raise OSError("CreateEventW failed")
    arg="#%s:%d:%s"%(map_name,size,event_name)
    p=lc.track_process(subprocess.Popen([str(gui),arg,"-z"],env=env,cwd=str(cwd),
                 stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL))
    return p,(k,hm,view,he)


def run_case(case, lc):
    case_dir=lc.before_each(case);lc.own(case_dir)
    app_dir=case_dir/"private-app"
    # The clone keeps watchdog and 7z paths private to this test.
    import shutil
    shutil.copytree(SOURCE_EXE.parent,app_dir)
    exe=app_dir/"Auto7z.exe";gui=app_dir/"Auto7zGUI.exe"
    data=case_dir/"data";out=case_dir/"out";source=case_dir/"payload"/"input.bin"
    write_config(data,out);write_payload(source)
    env=dict(os.environ);env["AUTO7Z_DATA_ROOT"]=str(data);env.pop("AUTO7Z_NO_WATCHDOG",None)
    env["AUTO7Z_AUTOANSWER"]="0,0,0,0,0"
    handles=None
    if case=="crash_cli":
        p=lc.track_process(subprocess.Popen([str(exe),"-z",str(source)],env=env,cwd=str(app_dir),
             stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL))
    elif case=="crash_gui":
        p=lc.track_process(subprocess.Popen([str(gui),"--feed",str(source)],env=env,cwd=str(app_dir),
             stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL))
    else:
        p,handles=launch_shell(gui,source,env,app_dir,lc)

    state_file=data/"Auto7z"/"TaskState.json"
    active_dir=None;deadline=time.time()+90
    while time.time()<deadline and p.poll() is None:
        state=read_state(state_file)
        if state and state.get("JobState")=="active":
            candidate=Path(state.get("JobOutputDir", ""))
            if (candidate/".auto7z-owner").is_file():
                active_dir=candidate;break
        time.sleep(.025)
    seen=active_dir is not None
    if not seen:
        if p.poll() is None:
            p.kill()
        try:p.wait(timeout=10)
        except Exception:pass
        if handles:
            k,hm,view,he=handles
            k.UnmapViewOfFile(ctypes.c_void_p(view));k.CloseHandle(ctypes.c_void_p(hm));k.CloseHandle(ctypes.c_void_p(he))
        return [result(case+"_owner_seen",False,"active owner not observed before exit/timeout")]

    payload_deadline=time.time()+60
    payload_started=False
    while time.time()<payload_deadline and p.poll() is None:
        try:
            if any(x.name!=".auto7z-owner" for x in active_dir.iterdir()):
                payload_started=True;break
        except OSError:
            pass
        time.sleep(.025)
    if payload_started:
        time.sleep(.25)  # 让归档写入越过刚创建文件的瞬时窗口。
    p.kill()  # exact PID created by this test; no image-name or 7z-wide kill.
    try:p.wait(timeout=15)
    except subprocess.TimeoutExpired:pass
    if handles:
        k,hm,view,he=handles
        k.UnmapViewOfFile(ctypes.c_void_p(view));k.CloseHandle(ctypes.c_void_p(hm));k.CloseHandle(ctypes.c_void_p(he))

    outcomes=[result(case+"_owner_seen",seen,str(active_dir))]
    outcomes.append(result(case+"_payload_started",payload_started,"output entry observed before termination"))
    outcomes.append(result(case+"_main_pid_terminated",p.poll() is not None,"pid=%d rc=%s"%(p.pid,p.poll())))
    recover_deadline=time.time()+90
    state=None;lock=data/"Auto7z"/"job.lock"
    while time.time()<recover_deadline:
        state=read_state(state_file)
        if state and state.get("JobState")=="done" and not lock.exists():break
        time.sleep(.25)
    recovered=bool(state and state.get("JobState")=="done" and not lock.exists())
    outcomes.append(result(case+"_watchdog_recovered",recovered,
        "state=%s lock=%s"%(state.get("JobState") if state else None,lock.exists())))
    # Recovery should remove this incomplete owner-marked output; retain details if not.
    removed=not active_dir.exists()
    outcomes.append(result(case+"_incomplete_output_removed",removed,"exists="+str(active_dir.exists())))
    return outcomes


def main():
    selected=select_cases(CASES)
    if not SOURCE_EXE.is_file():
        print("缺少 Debug Auto7z.exe；先构建 Debug 方案")
        return 2
    lc=Lifecycle("crash_entry")
    lc.before_all();all_results=[]
    try:
        for case in selected:
            all_results.extend(run_case(case,lc))
            lc.after_each()
        bad=[r for r in all_results if not r[1]]
        print("共 %d 项，通过 %d，失败 %d"%(len(all_results),len(all_results)-len(bad),len(bad)))
        return 1 if bad or len(all_results)!=5*len(selected) else 0
    finally:
        lc.after_all(keep=bool(os.environ.get("AUTO7Z_TEST_KEEP")))

if __name__=="__main__":
    sys.exit(main())
