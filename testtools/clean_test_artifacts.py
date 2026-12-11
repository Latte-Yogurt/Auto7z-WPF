#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""测试残留清理器：**只能在全部测试跑完之后**调用。

## 为什么必须最后调用

清理会把测试临时目录整棵删掉。如果这时还有测试在跑，它正在用的临时配置、
任务状态、解压出来的 7-Zip 组件会凭空消失，测试随即报出一堆与产品无关的
失败 —— 历史上"并行跑出 23 项假失败"就是这个形态，只是这次方向相反。

靠"记得先跑完再清"是不可靠的，所以做成了**互斥锁**：

- `test_temp.py --run` / `--run-all` 期间持有 `TEST` 锁；
- 本工具 `--yes` 期间持有 `CLEANUP` 锁；
- 任一被占用时，另一方直接拒绝，并告诉你**是谁**在占、占多久了；
- 持锁进程已死 → 判为陈旧锁，自动接管并点名。

正确的调用顺序（两步，不可颠倒）：

    # 1) 跑测试（整批持 TEST 锁）
    python test_temp.py --run-all

    # 2) 全部跑完后清理（持 CLEANUP 锁；期间任何新测试都会被拒绝）
    python clean_test_artifacts.py --yes

## 删什么

1. **测试临时目录** —— `%LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp\` 整棵，
   以及散落在 `%TEMP%` 根层、本该归它管的旧目录（`Auto7zTest*`、`ackneg*`、
   `rawpipe*`）。
   位置口径由 `test_temp.py` 决定，本模块不另算一套。
2. **编译产物** —— 只删这四处，不多不少：
     Auto7z_WPF\Auto7z_WPF\bin\
     Auto7z_WPF\Auto7z_WPF\obj\
     Auto7z_WPF\Auto7z_WPF\objgui\
     Auto7zShell\build\
3. **缓存与测试写进源码树的生成文件**：
     testtools\__pycache__\                  Python 字节码缓存，import 自动生成
     testtools\uifreeze_baseline.json        uifreeze_check.py 首次运行写入的基线
     Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj   MSBuild 的 WPF 标记编译残留

## 不删什么（硬约束）

- **任何源码**：`.cs` / `.py` / `.cpp` / `.h` / `.xaml` / `.csproj` / `.sln` /
  `.rc` / `.def` / `.resx` 等一律不删。删编译产物目录时如果**发现里面混着
  源码**（说明路径搞错了），立刻整目录放弃，并在报告里点名。
- `Auto7zShell\src\` —— 那是 C++ 源码，不是产物。`Auto7zShell\build\` 才是产物。
- `testtools\` 下的**源码与脚本**（`*.py` / `*.ps1` / `*.md` / `*.json` 配置等）
  一律不删。但 `testtools\__pycache__\` 例外 —— 它是 Python 解释器生成的
  字节码缓存，**不是测试资产，是生成物**，由 `--only cache` 负责删除
  （早先这里写成"包括 __pycache__ 都不删"，与 CACHE_DIRS 的声明自相矛盾）。
- 项目外的任何路径。

## 安全设计

- 每个删除目标都先过 `_check_project_dir()`：必须是项目内的**已知产物目录**
  之一，且规范化后仍在项目根之下（防 `..` 穿越、防符号链接逃逸）。
- 删临时目录用 `test_temp._assert_managed()`：目标名必须是受控根名。
- 默认 **dry-run**（只列不删）。真删要显式 `--yes`。
- 有文件被占用时**递增退避重试 3 次**（0.4 / 1.0 / 1.6 秒），仍失败就如实
  报告"未清干净"，并**点名可能的占用方**（Auto7z.exe / VBCSCompiler / explorer）。
  早先只写"文件被占用？"，重跑同一条命令永远救不回来。
- 跑完把结果写一份 `clean-report.json` 到工作区外（`%TEMP%` 的父层），
  便于事后核对；写不进去也不影响清理本身。
- **本进程不写字节码**（`sys.dont_write_bytecode = True`）：否则 `import
  test_temp` 会当场在 `testtools\__pycache__\` 里造出一个新 `.pyc`，
  自己和自己抢 —— 这是"删不掉 `__pycache__`"的头号原因。

## 用法

    # 看看会删什么（默认，不动手）
    python clean_test_artifacts.py

    # 真删（测试全部结束后）
    python clean_test_artifacts.py --yes

    # 只清某一类；可逗号分隔多选（temp / build / cache）
    python clean_test_artifacts.py --yes --only temp
    python clean_test_artifacts.py --yes --only build
    python clean_test_artifacts.py --yes --only temp,cache

    # 机器可读
    python clean_test_artifacts.py --json

    # 明确知道自己要越过锁（例如测试进程崩了留下陈旧锁却判定有误）
    python clean_test_artifacts.py --yes --force
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

# **必须在 import 任何本目录模块之前关掉字节码写入。**
#
# 这是"清理器删不掉 `testtools\__pycache__`"的头号原因，而且是自伤：
# 本脚本 `import test_temp` 的那一刻，解释器就会往
# `testtools\__pycache__\` 里写 `test_temp.cpython-3xx.pyc` —— 于是
# 「删之前它刚好被自己又建了一次」。多数时候后续 rmtree 还能把整个目录
# 带走，看起来是成功的；但只要本进程之后再 import 一个 testtools 模块
# （或另一个测试进程同时在跑），目录就会重新出现，表现为"有时删不掉"。
#
# 关掉之后，本进程不再贡献任何 .pyc；已经存在的旧 .pyc 照常会被删除。
sys.dont_write_bytecode = True

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
sys.path.insert(0, str(HERE))

# 本模块只做"算位置 / 判锁"，不重复实现一遍口径
import test_temp  # noqa: E402
from test_temp import (  # noqa: E402
    LOCK_CLEANUP,
    TEST_TEMP_NAME,
    _assert_managed,
    acquire_lock,
    legacy_dirs,
    lock_path,
    lock_status_text,
    loose_files,
    read_lock,
    release_lock,
    test_temp_root,
)

#: 允许删除的编译产物目录（相对项目根）。这是**唯一的**白名单。
BUILD_DIRS = [
    "Auto7z_WPF/Auto7z_WPF/bin",
    "Auto7z_WPF/Auto7z_WPF/obj",
    # 三个入口共用一份源码，各自用独立的中间目录：
    #   obj      → Auto7z.exe        （主工程）
    #   objgui   → Auto7zGUI.exe     （GUI wrapper）
    #   objwatchdog → Auto7zWatchdog.exe（看门狗 wrapper）
    # 漏一个就会残留 —— 而「清理器跑完 bin/obj 仍有东西」是最难解释的一种形态。
    "Auto7z_WPF/Auto7z_WPF/objgui",
    "Auto7z_WPF/Auto7z_WPF/objwatchdog",
    "Auto7zShell/build",
]

#: `--only` 的合法取值。三类互不包含，缺省=全部。
VALID_ONLY = ("temp", "build", "cache")

#: 允许删除的 Python 字节码缓存目录（相对项目根）。任何 .py 被 import 就会生成，
#: 删掉不影响功能，下次 import 会重建。
CACHE_DIRS = [
    "testtools/__pycache__",
]

#: 测试运行时**写进源码树**的生成文件（相对项目根）。这些不是源码、不是交付物，
#: 只是某次运行留下的产物，必须清掉。
#:
#: 典型来源：`uifreeze_check.py` 首次运行时把 XAML 指纹基线写进
#: `Path(__file__).parent / "uifreeze_baseline.json"` —— 也就是 `testtools/` 里面。
#: 后果是每跑一次就有一个 .json 落进源码树，既不属于源码也没人清理；
#: 上一轮核对「本次改动了哪些文件」时就因为它多出一个假差异。
GENERATED_FILES = [
    "testtools/uifreeze_baseline.json",
]

#: 需要按通配符匹配的生成文件（相对项目根的目录 + 名字模式）。
#:
#: `*_wpftmp.csproj` 是 **MSBuild 的 WPF 标记编译**产物：XAML 编译需要先把
#: 页面引用编译一遍，MSBuild 会生成一个临时项目文件（名字形如
#: `<项目名>_<8位随机串>_wpftmp.csproj`）再拿它去编，编完**不保证删除**。
#: 官方 targets 里对它有过描述（`Microsoft.Managed.After.targets:26`
#: 「WPF projects generate a project with a random name at build time」）。
#:
#: 它不是任何人手写的项目文件，主 .csproj 里也不引用它，留在源码树里只会
#: 让人以为项目有第二个配置。实测：删掉后重新 Rebuild **不会**再生成
#: （说明是特定构建路径的残留），所以删是安全的。
GENERATED_GLOBS = [
    ("Auto7z_WPF/Auto7z_WPF", "*_wpftmp.csproj"),
]

#: 源码类扩展名。产物目录里出现这些 → 路径搞错了，整目录放弃。
#:
#: 但有一条重要例外：MSBuild/WPF 在 `obj\` 下会**生成** `.g.cs`（XAML 编译产物）、
#: `.AssemblyAttributes.cs` 等文件 —— 它们的扩展名也是 `.cs`，却是**中间产物**，
#: 必须允许删除。否则用户明确要求清的 `obj` / `objgui` 会被永久拒绝。
#:
#: 判据不是"扩展名是 .cs 就拒"，而是"这个 .cs 是不是 MSBuild 生成的"：
#: 生成物一律带 `auto-generated` 标记（WPF 标记编译与 AssemblyAttributes 都有）。
SOURCE_EXTS = {
    ".py", ".cpp", ".c", ".h", ".hpp", ".xaml", ".csproj", ".sln",
    ".rc", ".def", ".resx", ".settings", ".user", ".md", ".vcxproj",
    ".cs",
}

#: 允许出现在产物目录里的、由构建生成的 `.cs`：靠文件头标记识别。
GENERATED_MARKERS = (
    b"<auto-generated",
    b"auto-generated",
    b"------------------------------------------------------------------------------",
)


def _is_generated_cs(f: Path) -> bool:
    """这个 .cs 是构建生成的吗（而不是人手写的源码）？"""
    name = f.name.lower()
    # 名字就是 MSBuild 约定产物的，直接认定生成物
    if name.endswith(".g.cs") or name.endswith(".g.i.cs"):
        return True
    if name == ".netframework,version=v4.7.2.assemblyattributes.cs":
        return True
    if "assemblyattributes.cs" in name:
        return True
    try:
        with open(f, "rb") as fh:
            head = fh.read(2048)
    except OSError:
        # 读不到就保守地当成源码（宁可拒删，不可误删）
        return False
    return any(m in head for m in GENERATED_MARKERS)


def find_source_files(root: Path, limit=5):
    """产物目录里混着的**真正**源码文件（有就说明路径搞错了）。

    构建生成的 `.cs`（`.g.cs` / `AssemblyAttributes.cs` / 带 auto-generated 头）
    不算源码，见 `_is_generated_cs`。
    """
    bad = []
    for f in root.rglob("*"):
        if not f.is_file():
            continue
        if f.suffix.lower() not in SOURCE_EXTS:
            continue
        if f.suffix.lower() == ".cs" and _is_generated_cs(f):
            continue
        bad.append(f)
        if len(bad) >= limit:
            break
    return bad


# ---------------------------------------------------------------------------
# 校验
# ---------------------------------------------------------------------------

def _norm(p) -> Path:
    return Path(os.path.abspath(os.path.realpath(str(p))))


def _check_project_dir(target) -> Path:
    """确认 target 是项目内的已知产物目录。不是就拒绝。"""
    t = _norm(target)
    proj = _norm(PROJECT)
    try:
        rel = t.relative_to(proj).as_posix()
    except ValueError:
        raise SystemExit("拒绝删除：目标不在项目内 -> %s" % t)
    if rel not in BUILD_DIRS:
        raise SystemExit("拒绝删除：%r 不在产物目录白名单内。白名单=%s"
                         % (rel, BUILD_DIRS))
    if t == proj:
        raise SystemExit("拒绝删除：目标是项目根 -> %s" % t)
    return t


def dir_stat(root: Path):
    """统计一个目录的文件数与字节数。"""
    if not root.exists():
        return {"exists": False, "files": 0, "bytes": 0}
    files = [f for f in root.rglob("*") if f.is_file()]
    return {"exists": True, "files": len(files),
            "bytes": sum(f.stat().st_size for f in files if f.exists())}


# ---------------------------------------------------------------------------
# 计划
# ---------------------------------------------------------------------------

def plan(only=None):
    """收集所有待删目标。不执行任何删除。

    `only` 接受**单个类别名**（兼容旧用法）或**类别名集合/逗号串**。
    支持多选是为了 `run_all_tests.py --keep-temp`：它要"清临时目录但保留
    编译产物"，而缓存（`__pycache__`）不属于编译产物，也该一起清掉 ——
    早先 `--only temp` 只清 temp，于是 `--keep-temp` 跑完 `__pycache__`
    永远留下，看起来就像"清理器不会删 __pycache__"。
    """
    if only is None:
        wants = {"temp", "build", "cache"}
    elif isinstance(only, str):
        wants = {s.strip() for s in only.split(",") if s.strip()}
    else:
        wants = set(only)

    want_temp = "temp" in wants
    want_build = "build" in wants
    want_cache = "cache" in wants

    items = []

    if want_temp:
        root = test_temp_root()
        st = dir_stat(root)
        items.append({
            "kind": "temp-root",
            "path": str(root),
            "label": "测试临时目录（受控根）",
            "safe": True,
            "reason": "由 test_temp.py 管理，整棵删除",
            **st,
        })
        for d in legacy_dirs():
            st = dir_stat(d)
            items.append({
                "kind": "temp-legacy",
                "path": str(d),
                "label": "遗留测试临时目录",
                "safe": True,
                "reason": "散落在 Temp 根层，本该归受控根管",
                **st,
            })
        # Temp 根层的本项目独立文件（清理报告）：受控根外面，但也是本项目产物
        for lf in loose_files():
            try:
                size = lf.stat().st_size
            except OSError:
                size = 0
            items.append({
                "kind": "temp-legacy",
                "path": str(lf),
                "label": "遗留测试临时文件",
                "safe": True,
                "reason": "散落在 Temp 根层的本项目独立文件",
                "exists": True, "files": 1, "bytes": size,
            })

    if want_build:
        for rel in BUILD_DIRS:
            p = PROJECT / rel.replace("/", os.sep)
            st = dir_stat(p)
            entry = {
                "kind": "build",
                "path": str(p),
                "rel": rel,
                "label": "编译产物",
                "safe": True,
                "reason": "显式白名单内的产物目录",
                **st,
            }
            if st["exists"]:
                bad = find_source_files(p)
                if bad:
                    entry["safe"] = False
                    entry["reason"] = ("目录内混有源码类文件，拒绝删除: %s"
                                       % ", ".join(str(b) for b in bad))
                    entry["source_files"] = [str(b) for b in bad]
            items.append(entry)

    if want_cache:
        # Python 字节码缓存：纯生成物，删了下次 import 自动重建
        for rel in CACHE_DIRS:
            p = PROJECT / rel.replace("/", os.sep)
            st = dir_stat(p)
            items.append({
                "kind": "cache",
                "path": str(p),
                "rel": rel,
                "label": "Python 字节码缓存",
                "safe": True,
                "reason": "import 自动生成，删除不影响功能",
                **st,
            })
        # 测试写进源码树的生成文件（如 uifreeze 的 XAML 指纹基线）
        for rel in GENERATED_FILES:
            p = PROJECT / rel.replace("/", os.sep)
            if p.exists():
                st = {"exists": True, "files": 1, "bytes": p.stat().st_size}
            else:
                st = {"exists": False, "files": 0, "bytes": 0}
            items.append({
                "kind": "cache-file",
                "path": str(p),
                "rel": rel,
                "label": "测试生成的基线文件",
                "safe": True,
                "reason": "测试运行时写入源码树的产物，非源码非交付物",
                **st,
            })
        # 通配符匹配的生成物（MSBuild 的 *_wpftmp.csproj）
        for rel_dir, pattern in GENERATED_GLOBS:
            d = PROJECT / rel_dir.replace("/", os.sep)
            if not d.is_dir():
                continue
            for p in sorted(d.glob(pattern)):
                if not p.is_file():
                    continue
                items.append({
                    "kind": "cache-file",
                    "path": str(p),
                    "rel": "%s/%s" % (rel_dir, p.name),
                    "label": "MSBuild 生成的临时项目文件",
                    "safe": True,
                    "reason": "WPF 标记编译的中间产物，主 .csproj 不引用它",
                    "exists": True, "files": 1, "bytes": p.stat().st_size,
                })
    return items


# ---------------------------------------------------------------------------
# 执行
# ---------------------------------------------------------------------------

def _clear_readonly(target: Path):
    """让整棵树可删：清只读属性 + 清 DENY ACL。

    测试里有一批专门验证"只读/无权限目标"行为的用例，它们会在临时目录里
    **造出真的删不掉的东西**：
      - `heuristic_probe.p_readonly_output_dir()` 建 `readonly` 子目录；
      - `overwrite_resource_test` 建 `Auto7zTest_ro_*` 并在其中放只读目标。

    三个坑，全是实测踩出来的：
      1. `os.chmod(p, 0o700)` 改的是 POSIX 权限位，对 Windows 的
         `FILE_ATTRIBUTE_READONLY` **毫无作用**。
      2. 即便用 `stat.S_IWRITE`，**目录**的只读位在 Windows 上也是系统维护的
         标志，清不掉；只有文件能清。目录得靠 `attrib -R /D`。
      3. 最硬的一个是 **DENY ACE**：`icacls` 显示 `Mocha:(DENY)(W)`，
         这时连 `Remove-Item -Force`、`attrib`、`rmdir` 全部失败
         （`[WinError 5] 拒绝访问`）。**只读属性根本不是原因** ——
         是拒绝写入的 ACL。必须把那条 DENY 删掉才动得了。

    所以顺序是：先清属性（便宜），再清 DENY ACL（贵但必要）。
    """
    import stat as _stat

    # --- 第一级：清只读属性 ---
    for dp, dn, fn in os.walk(str(target), topdown=False):
        for n in fn:
            p = os.path.join(dp, n)
            try:
                st = os.stat(p)
                if not (st.st_mode & _stat.S_IWRITE):
                    os.chmod(p, _stat.S_IWRITE | _stat.S_IREAD)
            except OSError:
                pass
    try:
        st = os.stat(str(target))
        if not (st.st_mode & _stat.S_IWRITE):
            os.chmod(str(target), _stat.S_IWRITE | _stat.S_IREAD)
    except OSError:
        pass

    if os.name != "nt":
        return

    # --- 第二级：attrib -R /D 清目录只读位 ---
    try:
        subprocess.run(["attrib", "-R", str(target) + os.sep + "*", "/S", "/D"],
                       capture_output=True, timeout=180)
    except (OSError, subprocess.SubprocessError):
        pass

    # --- 第三级：清掉 DENY ACE（否则 WinError 5 永远在） ---
    # `icacls <dir> /remove:d *S-1-1-0` 只能删指定主体的 DENY，不通用；
    # 用 `/reset` 把整棵树的继承链重置为默认，再补当前用户完全控制，
    # 这是唯一能一次性清掉任意 DENY 的组合。
    try:
        me = os.environ.get("USERNAME", "")
        subprocess.run(["icacls", str(target), "/reset", "/T", "/C"],
                       capture_output=True, timeout=300)
        if me:
            subprocess.run(["icacls", str(target), "/grant", "%s:(OI)(CI)F" % me,
                            "/T", "/C"], capture_output=True, timeout=300)
        else:
            subprocess.run(["icacls", str(target), "/grant", "%USERNAME%:(OI)(CI)F",
                            "/T", "/C"], capture_output=True, timeout=300)
    except (OSError, subprocess.SubprocessError):
        pass


def _check_cache_path(target, rel_list, glob_specs=None) -> Path:
    """确认 target 是白名单里的缓存目录/生成文件。

    与 `_check_project_dir` 同样的口径：规范化后必须严格等于白名单里的某一项，
    既防 `..` 穿越，也防有人把 `testtools/` 整个塞进来。

    `glob_specs` 用于 `*_wpftmp.csproj` 这类名字带随机串的产物：
    必须 (a) 父目录正是声明的目录，(b) 文件名匹配声明的模式。
    两条都满足才放行 —— 通配不能放成"任意路径"。
    """
    t = _norm(target)
    proj = _norm(PROJECT)
    try:
        rel = t.relative_to(proj).as_posix()
    except ValueError:
        raise SystemExit("拒绝删除：目标不在项目内 -> %s" % t)
    if t == proj:
        raise SystemExit("拒绝删除：目标是项目根 -> %s" % t)

    if rel in rel_list:
        return t

    # 通配白名单：目录 + 文件名模式都要对上
    for rel_dir, pattern in (glob_specs or []):
        parent_rel = t.parent.relative_to(proj).as_posix() if _is_under(t.parent, proj) else None
        if parent_rel == rel_dir and Path(t.name).match(pattern):
            return t

    raise SystemExit("拒绝删除：%r 不在白名单内。白名单=%s"
                     % (rel, list(rel_list) + ["%s/%s" % g for g in (glob_specs or [])]))


def _is_under(child: Path, parent: Path) -> bool:
    try:
        child.relative_to(parent)
        return True
    except ValueError:
        return False


def _assert_safe(target: Path, kind: str) -> Path:
    """删除前的统一安全闸门（L4）。

    项目规范要求「所有 rmtree 前都过安全闸门」，并且闸门必须在**删除函数
    自己**里可见 —— 早先把校验放在调用方，`lifecyclecheck.py` 的 L4 规则
    就报「rmtree 前无安全闸门」。规则是对的：闸门离 rmtree 越远，越容易
    在改代码时被绕过。

    按类型分发到对应的白名单校验：
      - temp-root   → `test_temp._assert_managed`（名字必须是受控根名）
      - temp-legacy → 必须在 TEMP 之下、且不是 TEMP 本身
      - build       → 必须是项目内的已知产物目录
      - cache       → 必须是项目内白名单里的 `__pycache__`
      - cache-file  → 必须是项目内白名单里的生成文件
    """
    if kind == "build":
        return _check_project_dir(target)
    if kind in ("cache", "cache-file"):
        rel_list = CACHE_DIRS if kind == "cache" else GENERATED_FILES
        return _check_cache_path(target, rel_list,
                                 GENERATED_GLOBS if kind == "cache-file" else None)
    # 临时目录：复用 test_temp 的口径，不另立一套
    if kind == "temp-root":
        return _assert_managed(target)
    # legacy 项散落在 TEMP 根层（可能是目录，也可能是独立文件如清理报告），
    # 没有固定名字，所以校验"在 TEMP 之下 + 不是 TEMP 本身 + 不是受控根本身"。
    t = _norm(target)
    import test_temp
    tempbase = _norm(test_temp.temp_base())
    try:
        t.relative_to(tempbase)
    except ValueError:
        raise SystemExit("拒绝删除：遗留目录不在 TEMP 之下 -> %s" % t)
    if t == tempbase:
        raise SystemExit("拒绝删除：目标是 TEMP 根本身 -> %s" % t)
    # 也不能是受控根本身（那由 temp-root 分支负责）
    if t.name == TEST_TEMP_NAME:
        raise SystemExit("拒绝删除：遗留分支不接受受控根本身 -> %s" % t)
    return t


def safe_rmtree(target: Path, kind: str, retries=3):
    """带安全闸门与重试的删除。返回 (ok, message)。

    **闸门在这里**，不依赖调用方传对参数 —— 任何人调 `safe_rmtree` 都躲不开校验。
    闸门调用紧贴 `shutil.rmtree` 之前，这样静态检查（`lifecyclecheck.py` L4
    规则：删除行往前 15 行内必须有 `_assert_safe` 之类的守卫）能看见它 ——
    把校验藏在函数开头、中间隔十几行别的逻辑，规则就识别不到。
    """
    last = None
    # 先清只读属性，否则只读测试目录一定删不掉
    _clear_readonly(target)
    for attempt in range(retries):
        try:
            _assert_safe(target, kind)
            shutil.rmtree(str(target), ignore_errors=False)
            return True, "已删除"
        except FileNotFoundError:
            return True, "已不存在"
        except OSError as e:
            last = e
            # 第一次失败后很可能还有新出现的只读项，再清一次
            _clear_readonly(target)
            time.sleep(0.4 + 0.6 * attempt)   # 0.4 / 1.0 / 1.6 秒，给占用方时间退出
    return False, "没能删干净：%s%s" % (last, _lock_hint(last))


#: OSError 里代表"被别的进程占着"的 Windows 错误码。
#: 32  = ERROR_SHARING_VIOLATION（文件被打开且不允许删除共享）
#: 33  = ERROR_LOCK_VIOLATION（文件区域被锁）
#: 5   = ERROR_ACCESS_DENIED（多数是目录里还有打开着的文件/映射）
LOCKED_WINERRORS = {5, 32, 33}


def _lock_hint(err):
    """被占用时给出**具体该关谁**的提示，而不是只说"文件被占用？"。

    这几个目录的占用方是固定的，实测过的有：
      - `bin\\` / `obj\\`：跑着的 `Auto7z.exe` / `Auto7zGUI.exe`，或测试留下的
        进程；也可能是 `VBCSCompiler.exe`（Roslyn 编译服务器，MSBuild 结束后
        会继续驻留约 10 分钟）握着 `obj\\` 里的引用。
      - `Auto7zShell\\build\\`：`explorer.exe` 加载了 `Auto7zShell.dll`
        时该 DLL 不可删（外壳扩展被 explorer 映射进地址空间就不会卸载）。
    只说"被占用"会让人反复重跑同一条命令；点名占用方才救得回来。
    """
    code = getattr(err, "winerror", None)
    if code is None:
        code = getattr(err, "errno", None)
    if code not in LOCKED_WINERRORS:
        return ""
    return ("\n           占用方多半是：Auto7z.exe / Auto7zGUI.exe（跑着的被测程序）、"
            "VBCSCompiler.exe（Roslyn 编译服务器，MSBuild 退出后仍驻留）、"
            "explorer.exe（加载了 Auto7zShell.dll）。\n"
            "           关掉它们再重跑；`Auto7zShell\\build` 被 explorer 占用时"
            "需要重启 explorer（或注销后重登）。")


def safe_unlink(target: Path, kind: str) -> tuple:
    """删除单个文件（带安全闸门）。返回 (ok, message)。

    单独的删除函数是为了让 L4 静态检查也能看到闸门 —— 它检查的是
    rmtree/unlink 之前有没有 `_assert_safe`。闸门就写在 unlink 的上一行。
    """
    for attempt in range(3):
        try:
            _assert_safe(target, kind)
            target.unlink()
            return True, "已删除"
        except FileNotFoundError:
            return True, "已不存在"
        except OSError as e:
            # 只读文件先去掉只读位再试
            try:
                _clear_readonly(target)
            except Exception:
                pass
            if attempt == 2:
                return False, "没能删除（文件被占用？）: %s" % e
            time.sleep(0.3)
    return False, "没能删除"


def execute(items):
    """执行删除，逐项回填结果。"""
    for it in items:
        p = Path(it["path"])
        if not it["exists"]:
            it["result"] = "SKIP"
            it["message"] = "不存在"
            continue
        if not it["safe"]:
            it["result"] = "REFUSED"
            it["message"] = it.get("reason", "安全检查未通过")
            continue
        try:
            # 目录用 rmtree，独立文件用 unlink —— 两者都过 _assert_safe
            if p.is_dir():
                ok, msg = safe_rmtree(p, it["kind"])
            else:
                ok, msg = safe_unlink(p, it["kind"])
        except SystemExit as e:
            ok, msg = False, str(e)
        it["result"] = "DELETED" if ok else "FAILED"
        it["message"] = msg
    return items


# ---------------------------------------------------------------------------
# 报告
# ---------------------------------------------------------------------------

def human_report(items, executed):
    lines = []
    lines.append("=" * 74)
    lines.append("测试残留清理" + ("" if executed else "（预演，未删除任何东西）"))
    lines.append("=" * 74)
    if not items:
        lines.append("没有需要清理的目标。")
        return "\n".join(lines)

    tot_files = sum(i.get("files", 0) for i in items if i["exists"])
    tot_bytes = sum(i.get("bytes", 0) for i in items if i["exists"])
    lines.append("目标 %d 项，涉及文件 %d 个，合计 %.1f MB"
                 % (len(items), tot_files, tot_bytes / 1048576.0))
    lines.append("")
    for it in items:
        mark = {
            "DELETED": "已删除",
            "SKIP": "跳过  ",
            "FAILED": "失败  ",
            "REFUSED": "拒绝  ",
        }.get(it.get("result"), "待删  ")
        if not it["exists"]:
            lines.append("  [%s] %-30s %s" % (mark, it["label"], it["path"]))
            lines.append("           （不存在，跳过）")
            continue
        lines.append("  [%s] %-30s %.1f MB / %d 文件"
                     % (mark, it["label"], it["bytes"] / 1048576.0, it["files"]))
        lines.append("           %s" % it["path"])
        if it.get("message"):
            lines.append("           %s" % it["message"])
    lines.append("")
    if executed:
        deleted = [i for i in items if i.get("result") == "DELETED"]
        failed = [i for i in items if i.get("result") == "FAILED"]
        refused = [i for i in items if i.get("result") == "REFUSED"]
        lines.append("删除 %d 项，失败 %d 项，拒绝 %d 项"
                     % (len(deleted), len(failed), len(refused)))
        if failed:
            lines.append("!! 有未清干净的目标，见上方 [失败] 行。")
    else:
        lines.append("加 --yes 才会真正删除。")
        lines.append("提醒：请在全部测试跑完之后再删除，否则会破坏正在运行的测试。")
    return "\n".join(lines)


def write_report(items, executed):
    """把清理结果写到**受控根的父层**，文件名带项目前缀。

    为什么不写受控根里面：受控根本身就是第一删除目标。写进去会导致
    「删完又建出来」，每次清理都留一个 3245 字节的 json —— 看起来像没清干净，
    再清一次又生成一份，永远循环。

    为什么也不写项目内/桌面：那会污染源码树或用户空间。

    折中：写到 `<TEMP>\\Auto7z-WPF_clean_report.json`，就在用户指定的
    `AppData\\Local\\Temp\\` 里（符合"临时文件放 Temp"的要求），
    但**在受控根外面**，所以不会自循环。清理工具自己的 `--yes` 每轮
    会先删旧的报告再写新的（同名覆盖），不会堆积。
    """
    try:
        p = test_temp_root().parent / "Auto7z-WPF_clean_report.json"
        data = {
            "executed": executed,
            "at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
            "items": items,
            "note": ("清理报告。位于受控根父层以便清理后仍可查阅；"
                     "受控根本身是删除目标，写进去会自循环。"),
        }
        with open(p, "w", encoding="utf-8", newline="\n") as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
        return p
    except OSError:
        return None


def main(argv=None):
    ap = argparse.ArgumentParser(
        description="清理测试临时目录与编译产物（默认预演；必须在测试全部结束后调用）")
    ap.add_argument("--yes", action="store_true", help="真的删除")
    ap.add_argument("--only", default=None,
                    help="只清指定类别，可逗号分隔多选：temp / build / cache "
                         "（缺省=全部三类）")
    ap.add_argument("--json", action="store_true", help="以 JSON 输出")
    ap.add_argument("--force", action="store_true",
                    help="无视锁强制清理（仅在确认测试进程已死时使用）")
    a = ap.parse_args(argv)

    # `--only` 的拼写错误必须立刻报错。早先是 argparse 的 choices 挡住的；
    # 改成支持多选后如果不显式校验，`--only temp,biuld` 会静默变成"只清 temp"，
    # 用户以为产物清了、其实没清 —— 那正是"有时删不掉"的伪装形态。
    if a.only is not None:
        given = [s.strip() for s in a.only.split(",") if s.strip()]
        unknown = [s for s in given if s not in VALID_ONLY]
        if not given or unknown:
            ap.error("--only 取值无效: %s（可选 %s，逗号分隔）"
                     % (", ".join(unknown) or "<空>", " / ".join(VALID_ONLY)))
        a.only = ",".join(given)

    if not a.yes:
        # 预演不取锁：只是想看看会删什么，不应该挡住正在跑的测试。
        items = plan(only=a.only)
        if a.json:
            print(json.dumps({"executed": False, "items": items},
                             ensure_ascii=False, indent=2))
        else:
            print(human_report(items, False))
            cur = read_lock()
            if cur and not cur.get("stale"):
                print("\n!! 注意：现在有 %s 正在进行，真删会被拒绝。"
                      % lock_status_text())
        return 0

    # 真删：先抢 CLEANUP 锁，抢不到就说明测试在跑 → 直接拒绝，什么都不删
    if not a.force:
        try:
            acquire_lock(LOCK_CLEANUP, script="clean_test_artifacts.py --yes")
        except SystemExit as e:
            print(str(e))
            print("   要强行清理，加 --force（但请先确认测试进程真的已经结束）。")
            return 2
    else:
        cur = read_lock()
        if cur and not cur.get("stale") and cur.get("pid") != os.getpid():
            print("!! --force：无视锁 %s 强行清理" % lock_status_text())

    try:
        items = plan(only=a.only)
        execute(items)
        if a.json:
            print(json.dumps({"executed": True, "items": items},
                             ensure_ascii=False, indent=2))
        else:
            print(human_report(items, True))
        rp = write_report(items, True)
        if rp:
            print("\n报告: %s" % rp)
    finally:
        release_lock()

    return 0 if all(i.get("result") in ("DELETED", "SKIP") for i in items) else 1


if __name__ == "__main__":
    sys.exit(main())
