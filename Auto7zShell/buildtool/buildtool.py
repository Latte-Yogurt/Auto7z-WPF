#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""编译构建工具本身：BuildTool.cpp -> buildtool.exe。

为什么这一步是 .py 而不是 .bat
------------------------------
原先这里是 buildtool.bat。**它坏掉的真因是换行，不是编码** —— 这一点实测过，
别再照着「bat 只能存 GBK」的旧说法去理解（那是错的）。

实测结论（同一份内容，只改编码与换行，四种组合各跑一次）：

    编码      换行    结果
    UTF-8    LF      失败（cmd 报 'xx' is not recognized）
    UTF-8    CRLF    成功
    GBK      LF      失败
    GBK      CRLF    成功

决定成败的是 **CRLF**，编码两种都能跑。原因是 cmd.exe 处理 LF-only 的批处理时，
多行 `^` 续行会断，于是 cl 命令被拆成一堆孤立词逐个当命令执行。

当时仓库的 `.gitattributes` 里没有 `*.bat text eol=crlf`，
所以 git 不会替它保住 CRLF —— 那个文件被 LF 化之后就静默损坏了（退出码 1、不产出 exe），
而且**看不出是换行的问题**，只会看到一堆莫名其妙的「不是内部或外部命令」。

Python 没有这条约束：解释器接受 LF，不需要任何 eol 规则保护。

顺带两点：bat 的编码确实也是个坑（cmd 按本地代码页读脚本，中文注释会乱码，
但中文只出现在 REM 行时不影响执行），只是**它不是这次故障的原因**。
`testtools\` 下已有 Python 脚本；这里也改用 Python，不再需要为原批处理单独保留编码/换行例外。

这个脚本只负责编出 buildtool.exe；组件本身由 buildtool.exe 去编，不在这里。

用法:
    python buildtool.py

产物:
    buildtool.exe（与脚本同目录）。中间文件 .obj 落在临时目录，不污染源码目录。
"""
import os
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent

DOWNLOAD = "https://visualstudio.microsoft.com/downloads/"

# 保留原有前五项的优先级，再补齐 BuildTool.cpp 支持的其他安装位置。
VS_ROOT = r"C:\Program Files\Microsoft Visual Studio"
VS_ROOT_X86 = r"C:\Program Files (x86)\Microsoft Visual Studio"
VCVARS_CANDIDATES = [
    os.path.join(root, edition, r"VC\Auxiliary\Build\vcvars64.bat")
    for root, edition in (
        (VS_ROOT, r"2022\Community"),
        (VS_ROOT, r"2022\Professional"),
        (VS_ROOT, r"2022\Enterprise"),
        (VS_ROOT, r"2022\BuildTools"),
        (VS_ROOT_X86, r"2022\BuildTools"),
        (VS_ROOT_X86, r"18\BuildTools"),
        (VS_ROOT, r"18\BuildTools"),
        (VS_ROOT_X86, r"2022\Community"),
        (VS_ROOT_X86, r"2022\Professional"),
        (VS_ROOT_X86, r"2022\Enterprise"),
    )
]


def quote(path):
    """与 BuildTool.cpp 一样，拒绝即使加引号也无法原样传给 cmd 的路径。"""
    text = os.fspath(path)
    if not text or any(char in text for char in '"%!\r\n\0'):
        raise ValueError("命令行路径为空或含不安全字符（双引号、%、!、回车、换行或 NUL）")
    return '"%s"' % text


def find_vcvars():
    for candidate in VCVARS_CANDIDATES:
        if os.path.isfile(candidate):
            return candidate
    return None


def print_missing_toolchain():
    print("找不到 vcvars64.bat，编译不了 buildtool.exe。")
    print("需要 Visual Studio 2022（Community/Professional/Enterprise）")
    print("或 Build Tools，并且装了 x64 的 C++ 工具链。")
    print("下载地址: %s" % DOWNLOAD)
    print("装的时候勾选「使用 C++ 的桌面开发」，组件里保留")
    print("「适用于 Windows 的 C++ MSVC 生成工具」与「Windows 11 SDK」。")
    print("装完重开命令行再跑一次就行。")
    print("已经装在别的位置的话，把 VCVARS_CANDIDATES 里的路径改成实际的。")
    print("正在打开下载页...")
    try:
        os.startfile(DOWNLOAD)
    except OSError:
        # 打不开浏览器不影响结论：地址上面已经打印出来了。
        pass


def build_command(vcvars):
    """拼出「call vcvars && cl ...」这一整条命令行。"""
    # 生成的工具还要通过 Workspace::Locate 的项目目录检查。
    if any(char in str(HERE) for char in "&|<>^"):
        raise ValueError("构建目录含不支持的命令行字符（&、|、<、> 或 ^）")
    source = HERE / "BuildTool.cpp"
    exe = HERE / "buildtool.exe"
    # 中间产物 .obj 扔到临时目录：源码目录里只留 .cpp / .py / .exe 三样，
    # 免得每编一次就多一个没人管的目标文件混进版本库。
    obj = Path(tempfile.gettempdir()) / "Auto7zBuildTool.obj"

    cl = " ".join([
        "cl",
        "/nologo",
        # /utf-8 让 cl 按 UTF-8 读源码，代码里的中文才不会被代码页截断。
        "/utf-8",
        "/EHsc",
        "/O2",
        # /MT 静态链接 CRT，编出的 exe 拷到别的机器上不用带运行库。
        "/MT",
        "/W3",
        "/DUNICODE",
        "/D_UNICODE",
        # /Fe 定产物、/Fo 定目标文件，否则 cl 会按当前工作目录在别处乱写。
        "/Fe:" + quote(exe),
        "/Fo:" + quote(obj),
        quote(source),
        "ole32.lib",
        "shell32.lib",
        "advapi32.lib",
        "shlwapi.lib",
        "user32.lib",
    ])

    # vcvars 会把一屏环境信息刷出来，输出丢掉；紧接着在同一条 cmd 命令里调 cl。
    return "call %s >nul && %s" % (quote(vcvars), cl)


def main():
    if not (HERE / "BuildTool.cpp").is_file():
        print("找不到 BuildTool.cpp: %s" % HERE, file=sys.stderr)
        return 1

    vcvars = find_vcvars()
    if vcvars is None:
        print_missing_toolchain()
        return 1

    # 必须在同一个 cmd 会话中先调 vcvars 再调 cl，才能沿用设置好的工具链环境。
    try:
        command = 'cmd.exe /d /v:off /c "%s"' % build_command(vcvars)
    except ValueError as exc:
        print("拒绝构建：%s" % exc, file=sys.stderr)
        return 1

    print("正在编译 buildtool.exe ...")
    result = subprocess.run(command, cwd=str(HERE))
    if result.returncode != 0:
        print("构建失败（退出码 %d）" % result.returncode, file=sys.stderr)
        return 1

    print("构建完成: %s" % (HERE / "buildtool.exe"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
