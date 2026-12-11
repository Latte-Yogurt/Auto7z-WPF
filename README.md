# Auto7z

<div align="center">

<img src="ScreenShot.png" width="300">

[English](#english) | [中文](#中文)

</div>

---

## English

### What it is

A Windows GUI archiver built on 7-Zip ZS (7-Zip 26.05 ZS v1.5.7 R1, x64).

Drag files onto the window, or right-click them in Explorer and pick **Compress with Auto7z** / **Extract with Auto7z**. It can also be driven from the command line.

- GUI: drag in files or folders, pick format, level, password, split size, SHA256, solid mode, encrypted file names.
- Explorer context menu: a native COM shell extension adds two entries to the right-click menu.
- Command line: scriptable, no GUI, progress on stdout, exits when done.
- Portable mode: all data lives next to the exe, nothing left in `%LOCALAPPDATA%`.
- Three languages: English, 简体中文, 繁體中文.

### How to start it

The solution builds **three executables from the same source**, with the same
compression engine and the same configuration. Two of them are for you to start,
and which one you pick decides whether a console is involved at all. The third,
`Auto7zWatchdog.exe`, is started by the program itself and is never meant to be
launched by hand.

| How you start it | Main window | Progress shown in | Asks you by |
|---|---|---|---|
| Double-click `Auto7zGUI.exe` | yes | the main window | a dialog |
| `Auto7z.exe file...` in a console | **no** | the console | typing in the console |
| Right-click → **Compress/Extract with Auto7z** | **no** | a small progress window | a small dialog |
| Drag files onto `Auto7zGUI.exe` | **no** | a small progress window | a small dialog |

The last two never open the main window: the expectation for a context-menu
action is "click it and walk away", and a full main window popping up is
intrusive. They share a small progress window (`ProcessWindow`) instead, and
ask through small dialogs (`MessageWindow` / `PasswordWindow`).

The command-line mode borrows the console it was started from, so its output
and its questions land in the window you typed the command into.

#### Three executables, one solution

One `Auto7z_WPF.sln`, three projects, three exes — all compiled from the same source:

| Executable | Subsystem | Used for |
|---|---|---|
| `Auto7z.exe` | console | the command line only — `cmd` waits for it, so `Y/N` answers and passwords typed at the prompt reach the program. With no arguments it prints the usage and exits with code 2; it never opens the main window |
| `Auto7zGUI.exe` | GUI | double-click, Start-menu / desktop shortcut, Explorer context menu, dropping files on it — never creates a console window, not even for a frame. When started **with switches** it attaches to the parent console first and then follows exactly the same command-line pipeline as `Auto7z.exe` |
| `Auto7zWatchdog.exe` | GUI | started by the product itself right after a task takes its lock; waits for the main process to die and then relaunches it with `-recover`. Never launched by hand — double-clicking it redirects to `Auto7zGUI.exe` |

A single executable cannot do both: the PE subsystem field decides whether
`cmd` waits for the process *and* whether Windows allocates a console at
launch. Use `Auto7z.exe` when typing commands, `Auto7zGUI.exe` for the
graphical entries.

`Auto7z.exe` and `Auto7zGUI.exe` share the same single-instance mutex and named
pipe, so a second launch of either one hands its file list to the instance that is
already running. The watchdog deliberately does **not** take that mutex: it is a
child of the running product, and competing for the same name would make the two
shut each other out.

### Requirements

- Windows only, x64. The shell extension is a 64-bit COM DLL and must match the bitness of Explorer.
- .NET Framework 4.7.2, WPF.
- Visual Studio 2022 (or newer) with the .NET desktop workload, to build the C# project.
- Visual Studio Build Tools with the x64 C++ toolchain, to build the shell extension.
- 7-Zip ZS is bundled as an embedded resource and extracted to the data directory at runtime.

### Layout

```
Auto7z-WPF/
├── Auto7z_WPF/              the WPF application
│   └── Auto7z_WPF/
│       ├── Auto7z_WPF.csproj      console build → Auto7z.exe (command line)
│       ├── Auto7z_WPF.Gui.csproj  GUI build → Auto7zGUI.exe (all graphical entries)
│       ├── Auto7z_WPF.Watchdog.csproj  watchdog build → Auto7zWatchdog.exe
│       ├── Auto7z_Watchdog body: Services/WatchdogRunner.cs (#if WATCHDOG_ENTRY)
│       ├── App.xaml.cs      startup, run-mode dispatch, single instance
│       ├── MainWindow.xaml  main window
│       ├── ProcessWindow.xaml  progress window (context-menu / drag mode)
│       ├── MessageWindow.xaml   dialogs
│       ├── PasswordWindow.xaml  password prompt
│       ├── Services/        config, 7-Zip driver, shell registration, logging
│       ├── ViewModel/       main view model
│       ├── Models/          enums and small value types
│       └── Resources/       language dictionaries, images, 7-Zip binaries
├── Auto7zShell/             the Explorer context menu extension
│   ├── buildtool/           the build tool (exe) and its source
│   └── src/                 the COM component
└── testtools/               regression and system test scripts
```

Each of the three sub-directories carries its own `README.md`: its layout, build
steps and the details specific to that part live there.

### Building

The C# project:

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    Auto7z_WPF\Auto7z_WPF.sln /t:Rebuild /p:Configuration=Release /p:Platform="Any CPU"
```

`msbuild` is usually not on `PATH` — use the full path above, or run from a Visual Studio developer prompt.
The solution contains three projects, so this produces **all three**:
`bin\<Configuration>\Auto7z.exe` (console, command line),
`bin\<Configuration>\Auto7zGUI.exe` (GUI, all graphical entries) and
`bin\<Configuration>\Auto7zWatchdog.exe` (the watchdog that triggers crash-residue cleanup).

The shell extension, in two steps — the first builds the build tool itself, the second builds the component with it:

```bat
python Auto7zShell\buildtool\buildtool.py
Auto7zShell\buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

`buildtool.py` compiles `buildtool.exe` from `BuildTool.cpp`; `buildtool.exe` then compiles the component and leaves it in `Auto7zShell\build\Auto7zShell.dll`. `buildtool.exe` is statically linked and only needs `KERNEL32.dll` and `SHELL32.dll`. It needs the MSVC x64 toolchain; if it can't find one it prints the download steps and opens the browser.

`buildtool.py` probes the Visual Studio 2022 `vcvars64.bat` in order: Community, Professional, Enterprise, Build Tools, then Build Tools under `Program Files (x86)`. If your toolchain lives somewhere else, pass it with `--vcvars` as shown above, or edit the `VCVARS_CANDIDATES` list in the script.

Copy the resulting `Auto7zShell.dll` next to `Auto7z.exe` — the application looks for it in its own directory. `Auto7zGUI.exe` belongs in the same directory: the Explorer context menu and drag-and-drop use it, and it has to sit next to `Auto7z.exe`.

After replacing the dll, re-register it (`Auto7z.exe -r`) **and restart Explorer**. The component is an in-process COM server, so a running `explorer.exe` keeps the old image mapped and ignores the new file on disk.

### Usage

```
Auto7z.exe [options] [files or folders...]

  -a            automatic mode (default): unpack archives, compress the rest
  -z            compress
  -uz           unpack
  -r            register the Explorer context menu (needs administrator)
  -ur           unregister the Explorer context menu (needs administrator)
  -h            show this help
```

The switches are case-insensitive (`-A` == `-a`), but the canonical spelling is
the lower-case one printed by `-h`.

Command line mode never opens a window. Progress goes to the console and the
process exits when the task is done.

With several files, the "merge into one archive?" question is asked on the
console instead of in a dialog. If there is no console to read (a pipe, a
scheduled task), it merges.

**Encrypted archives**: if the archive needs a password that was not given on
the command line, the console asks for it and retries (up to three times):

```
开始解压：...\enc.7z
该压缩包已加密，请输入密码：
```

### Dragging files onto the exe

Dropping files onto the `Auto7zGUI.exe` icon does **not** open the main window —
it behaves like the Explorer context menu: a small progress window shows the
progress and small dialogs ask the questions. The application tells the two
apart by looking at the parent process: Explorer started it, so it is a
drag-and-drop.

### Registering the context menu

```bat
Auto7z.exe -r
Auto7z.exe -ur
```

Registration writes to `HKEY_LOCAL_MACHINE\Software\Classes`, so it needs administrator rights. When the process is not elevated, it runs `regsvr32` with the `runas` verb and the user gets a UAC prompt.

The extension is a traditional `IContextMenu` extension, so on Windows 11 the entries live under **Show more options**.

The menu text follows the interface language. The application records the current language under `HKCU\Software\Auto7z`, and the extension reads it from there. When that key is missing, the extension falls back to the `Language` key in `Auto7z.json`, and to English after that.

### Exit codes

`Auto7z.exe` reports the outcome to the caller, so scripts and scheduled tasks
can tell success from failure:

| Code | Meaning |
|---|---|
| 0 | everything succeeded (or the usage was printed for `-h`) |
| 1 | the task ran but failed, was cancelled, **or finished with some files skipped** (a missing path inside a mixed batch, a warning-level extraction, or a checksum entry that may be stale all land here) |
| 2 | nothing ran: missing/unknown arguments, or none of the input paths exist |

Relative input paths are accepted (`Auto7z.exe -z file.txt` inside the file's
folder works); they are resolved to absolute paths before the output folder is
chosen.

### Progress and cancelling

Progress comes straight from 7-Zip's own `-bsp1` stream and is parsed per percentage point,
so the number moves in the console, in the main window's status text and in the small
progress window used by the context menu. In the context-menu mode, closing the small
progress window is a **cancel**: the 7-Zip child process is killed and the half-written
folder is deleted before the window disappears.

### How it works

The context menu extension is a small COM component (`Auto7zShell.dll`) that implements `IContextMenu` and `IShellExtInit`. It is registered under `*\shellex\ContextMenuHandlers`, `Directory\...` and `Folder\...`, which is what makes Explorer hand over the whole selection at once. A `shell\command` registration would start one process per file instead. `Directory\Background` is deliberately **not** registered: a folder's empty background area has no selection, so there is nothing to compress or extract.

Each task creates its own output folder, named `<source>_<compressed|extracted>_<16-char hash>`. The middle word is **localised** — it lives in the language dictionaries as `FolderTag_Compress` / `FolderTag_Extract`, so a Chinese interface gives `我的文件_压缩文件_3aF7s8R_wBTivPxG` and `我的文件_解压文件_pDPVAjERmO1BH9HC`, English gives `myFile_compressed_…` and `myFile_extracted_…`, and Traditional Chinese gives `壓縮檔` / `解壓縮檔`. The source part is the first input item (compress) or the archive's logical name (extract, so `x.7z.001…` all read `x`); the middle word follows what *that task* is actually doing, which is why auto mode can produce both from one batch; the hash tail comes from timestamp + in-process counter, so repeating the same input never collides. **Recognition deliberately accepts every language's words, not just the current one**: crash recovery gates deletion on this name shape, so a folder created before a language switch must still be recognised afterwards — otherwise its leftovers could never be cleaned up. The name is only the first gate; actual ownership is proven by the marker file inside the folder.

The selected paths are passed to the application through a named shared memory block, because the command line cannot hold hundreds of long paths (32767 character limit). The command line only carries a reference to it. That shared-memory form is also how the application recognises "this came from the context menu" and switches to the no-main-window mode.

Only one instance of the application runs at a time. A second launch hands its file list to the running instance over a named pipe and exits; the running instance queues the batch and works through them one at a time.

Portable mode **hard-disables** the context menu rather than merely toggling it: startup unregisters any stale entry, `-r` is refused outright, and `SetLanguage` returns without writing. A process that *started* portable never enters the toggle branch at all, so "unregister when the switch flips" would leave its registration behind.

### External dependencies

No NuGet packages. The only bundled dependency is the 7-Zip ZS build.

**7-Zip ZS**

- Purpose: the actual compression and decompression.
- Distribution: `7z.dll` and `7z.exe` are embedded as resources and extracted to the data directory at runtime.
- Source: 7-Zip ZS by mcmilk, a fork of 7-Zip with Zstandard support.
- Version: **26.05 ZS v1.5.7 R1 (x64)** — read from the binaries' own version resource, not from prose.
- License: 7-Zip itself is LGPL-2.1+, some files are BSD 2/3-clause or public domain, and the RAR decoder carries the unRAR restriction.
- Auto7z's own licence is GPL-3.0; the full text is in `LICENSE`.

7-Zip ZS is invoked as a child process using **unmodified upstream binaries** (it is
not linked into this program), so LGPL-2.1 section 6 applies: corresponding source
comes from <https://github.com/mcmilk/7-Zip-zstd> (tag `v26.05-v1.5.7-R1`).

The version is verifiable without any document: it is read from the binaries' own
version resource (`Resources/Modules/7z.exe` → `26.05 ZS v1.5.7 R1`).

### Design decisions (not outstanding defects)

These are deliberate. Do not re-list them as follow-up items during review:

- **The password travels on the command line in plaintext.** `7z.exe` receives it as `-p"…"`, so a co-located process could read it from the process list. Moving it to stdin would mean the password can no longer carry characters the console cannot deliver — in particular **a Chinese password could not be entered at all**. Correctness for the user's own password beats hiding it from a process on the same machine, so plaintext-on-the-command-line *is* the design. The password still never reaches the log: only error text is logged.
- **The password is stored in plaintext in `Auto7z.json` too, and that is the product decision.** Auto7z is a local archiving tool, not a credential manager and not a network service: it does not hold secrets, transmit them, or claim to protect them. The password here is a parameter handed to 7-Zip so the *archive* can be encrypted; guarding that parameter with DPAPI would bolt on a layer of complexity this tool's purpose does not call for. The confidentiality of the archive is 7-Zip's job, and the password is already visible in the on-screen `TextBox` (deliberately). **If this is ever distributed for shared or enterprise machines, that judgement changes** — DPAPI with a migration path would be the right call then, not a hand-rolled cipher.
- **Directory-size estimation still skips subtrees it cannot read.** The value only decides whether to split; estimating low makes that decision conservative, and a read failure should not abort a compression that would otherwise succeed. This is deliberately *not* the same class as a short checksum manifest, where one missing entry is actively misleading. The count of skipped subtrees is logged; the policy itself is unchanged.
- **A file that changes mid-hash still gets its digest written.** The response is a report (`Log_ChecksumChangedDuringRead`), not a failure and not a dropped line — a possibly-stale manifest can still verify everything else.
- **The write-path boundary check fails closed.** `FileSystemHelper.IsUnderDirectory` returns `false` for any path it cannot normalise (wildcards, over-long paths, a missing drive). A boundary check that opens up when it is confused is not a boundary check.

---

## 中文

### 这是什么

一个基于 7-Zip ZS（7-Zip 26.05 ZS v1.5.7 R1，x64）的 Windows 图形化压缩工具。

把文件拖进窗口，或者在资源管理器里右键选「用 Auto7z 压缩」「用 Auto7z 解压」。也可以从命令行调用。

- 图形界面：拖入文件或文件夹，可选格式、压缩等级、密码、分卷大小、SHA256、固实压缩、加密文件名。
- 资源管理器右键菜单：原生 COM 外壳扩展，在右键菜单里加两项。
- 命令行：可脚本化，不弹界面，进度输出到控制台，任务做完就退出。
- 便携模式：数据全放在程序旁边，`%LOCALAPPDATA%` 里不留东西。
- 三种语言：简体中文、繁體中文、English。

### 启动方式

一个解决方案编出**三个可执行体**，共用同一套源码、压缩引擎与配置。
其中两个由你启动，启动哪一个决定这次有没有控制台；第三个 `Auto7zWatchdog.exe`
由程序自己拉起，不供人手动启动。

| 启动方式 | 主窗口 | 进度显示在 | 用什么方式问你 |
|---|---|---|---|
| 双击 `Auto7zGUI.exe` | 有 | 主窗口 | 对话框 |
| 在 cmd 里敲 `Auto7z.exe 文件...` | **无** | 控制台 | 在控制台里敲字 |
| 资源管理器右键 →「用 Auto7z 压缩/解压」 | **无** | 小进度窗口 | 小对话框 |
| 把文件拖到 `Auto7zGUI.exe` 图标上 | **无** | 小进度窗口 | 小对话框 |

后两种**永远不打开主窗口** —— 右键操作的预期是「点了就走」，冒出一个完整主窗口很突兀。
它们改用一个小进度窗口（`ProcessWindow`）显示进度，用小对话框（`MessageWindow` /
`PasswordWindow`）问话。

命令行模式会**借用启动它的那个控制台**，所以输出和提问都落在你敲命令的那个窗口里。

#### 三个可执行体，一个解决方案

一个 `Auto7z_WPF.sln`、三个工程、三个 exe —— 编的是同一份源码：

| 可执行体 | 子系统 | 用途 |
|---|---|---|
| `Auto7z.exe` | Console | 只做命令行 —— `cmd` 会等它跑完，所以 `Y/N` 与密码输入不会被提示符抢走。不带任何参数时打印用法并以退出码 2 结束，不再拉起主窗口 |
| `Auto7zGUI.exe` | GUI | 双击、开始菜单 / 桌面快捷方式、资源管理器右键菜单、把文件拖到它上面 —— 全程不创建控制台窗口，一帧闪都没有。**带开关参数时**它会先附加到父控制台，再走与 `Auto7z.exe` 完全相同的命令行管道（见下） |
| `Auto7zWatchdog.exe` | GUI | 任务建锁之后由主程序自己拉起，等到主进程结束、盘上还留着锁时用 `-recover` 再拉一次。**不供人手动启动** —— 双击它会被重定向到 `Auto7zGUI.exe` |

单文件做不到两者兼得：PE 子系统这一个字段同时决定「`cmd` 等不等它跑完」
和「启动时 Windows 给不给它分配控制台」。敲命令用 `Auto7z.exe`，
图形入口用 `Auto7zGUI.exe`。

`Auto7z.exe` 与 `Auto7zGUI.exe` 的单实例互斥名与命名管道是同一套，所以再启动
其中任何一个，都会把文件列表交给已经在跑的那个实例。
看门狗**刻意不参与**那把互斥：它是主程序的子进程，去抢同一个名字只会让两者
互相顶掉。

### 环境

- 仅限 Windows，x64。外壳扩展是 64 位 COM DLL，位数要跟资源管理器对上。
- .NET Framework 4.7.2，WPF。
- 编译 C# 部分需要 Visual Studio 2022（或更新）加 .NET 桌面开发工作负载。
- 编译右键菜单组件需要 Visual Studio Build Tools 的 x64 C++ 工具链。
- 7-Zip ZS 以嵌入资源的形式打包，运行时释放到数据目录。

### 目录结构

```
Auto7z-WPF/
├── Auto7z_WPF/              WPF 主程序
│   └── Auto7z_WPF/
│       ├── Auto7z_WPF.csproj      Console 构建 → Auto7z.exe（命令行）
│       ├── Auto7z_WPF.Gui.csproj  GUI 构建 → Auto7zGUI.exe（所有图形入口）
│       ├── Auto7z_WPF.Watchdog.csproj  看门狗构建 → Auto7zWatchdog.exe
│       ├── 看门狗本体：Services/WatchdogRunner.cs（整份包在 #if WATCHDOG_ENTRY 里）
│       ├── App.xaml.cs      启动流程、运行方式分流、单实例
│       ├── MainWindow.xaml  主窗口
│       ├── ProcessWindow.xaml  进度窗口（右键菜单 / 拖拽模式）
│       ├── MessageWindow.xaml   对话框
│       ├── PasswordWindow.xaml  密码输入
│       ├── Services/        配置、7-Zip 调用、注册、日志
│       ├── ViewModel/       主视图模型
│       ├── Models/          枚举与小结构
│       └── Resources/       语言词典、图片、7-Zip 二进制
├── Auto7zShell/             资源管理器右键菜单扩展
│   ├── buildtool/           构建工具（exe）及其源码
│   └── src/                 COM 组件
└── testtools/               回归测试与系统测试脚本
```

三个子目录各自带一份 `README.md`：该部分的目录结构、编译步骤与专属细节都在那里。

### 编译

C# 部分：

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    Auto7z_WPF\Auto7z_WPF.sln /t:Rebuild /p:Configuration=Release /p:Platform="Any CPU"
```

`msbuild` 通常不在 `PATH` 上 —— 用上面的完整路径，或从 Visual Studio 开发者命令行里跑。
解决方案里有三个工程，所以这一步会同时产出 `bin\<Configuration>\Auto7z.exe`（Console，命令行）、
`bin\<Configuration>\Auto7zGUI.exe`（GUI，所有图形入口）与
`bin\<Configuration>\Auto7zWatchdog.exe`（看门狗，崩溃后负责触发残留清理）。

右键菜单组件，两步走 —— 第一步编译构建工具本身，第二步用它编译组件：

```bat
python Auto7zShell\buildtool\buildtool.py
Auto7zShell\buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

`buildtool.py` 用 `BuildTool.cpp` 编出 `buildtool.exe`；`buildtool.exe` 再编组件，产物在 `Auto7zShell\build\Auto7zShell.dll`。`buildtool.exe` 是静态链接的，只依赖 `KERNEL32.dll` 与 `SHELL32.dll`。它需要 MSVC 的 x64 工具链；找不到时会打印下载步骤并打开浏览器。

`buildtool.py` 按顺序探测 Visual Studio 2022 的 `vcvars64.bat`：Community、Professional、Enterprise、BuildTools，最后是 `Program Files (x86)` 下的 BuildTools。工具链装在别处时，按上面的样子用 `--vcvars` 传入真实路径，或者改掉脚本里的 `VCVARS_CANDIDATES` 列表。

编出来的 `Auto7zShell.dll` 要放在 `Auto7z.exe` 旁边 —— 程序在同目录下找它。

换掉这个 dll 之后，要重新注册（`Auto7z.exe -r`）**并重启资源管理器**。组件是进程内 COM，正在跑的 `explorer.exe` 仍映射着旧的那份，磁盘上的新文件对它无效。

### 用法

```
Auto7z.exe [选项] [文件或目录...]

  -a            自动模式（默认）：压缩包解开、其余的压起来
  -z            压缩
  -uz           解压
  -r            注册右键菜单（需要管理员权限）
  -ur           注销右键菜单（需要管理员权限）
  -h            显示帮助
```

开关不区分大小写（`-A` 与 `-a` 等价），以 `-h` 打印出来的小写写法为准。

命令行模式不弹窗口。进度输出到控制台，任务做完进程就退出。

多个文件时，「是否合并成一个压缩包」改成在控制台里问。读不到输入（管道、计划任务等场景）就按合并处理。

**加密压缩包**：命令行没给密码时，控制台会问你要，并自动重试（最多 3 次）：

```
开始解压：...\enc.7z
该压缩包已加密，请输入密码：
```

### 把文件拖到 exe 图标上

把文件拖到 `Auto7zGUI.exe` 图标上**不会**打开主窗口 —— 它跟右键菜单一样：
用小进度窗口显示进度，用小对话框问话。
程序靠看父进程来区分：父进程是 explorer，说明是拖拽。

### 注册右键菜单

```bat
Auto7z.exe -r
Auto7z.exe -ur
```

注册写在 `HKEY_LOCAL_MACHINE\Software\Classes`，需要管理员权限。进程没有提权时会用 `runas` 跑一次 `regsvr32`，用户会看到 UAC 提示。

这是传统的 `IContextMenu` 扩展，Windows 11 上两项在「显示更多选项」里。

菜单文字跟着界面语言走。主程序把当前语言记在 `HKCU\Software\Auto7z` 下，组件从那儿读。读不到就回退去读 `Auto7z.json` 里的 `Language` 键，再读不到就用英文。

### 退出码

`Auto7z.exe` 会把结果告诉调用方，脚本与计划任务据此判断成败：

| 码 | 含义 |
|---|---|
| 0 | 全部成功（`-h` 打印用法也算成功） |
| 1 | 任务跑了但失败、被取消，**或有文件被跳过**（混合批里缺失的路径、警告级解压、某条校验摘要可能已过时，都属于这一档） |
| 2 | 根本没跑：参数缺失/无法识别，或输入路径一个都不存在 |

相对路径可用（在文件所在目录里 `Auto7z.exe -z file.txt` 能正常压缩）——
程序会先把它转成绝对路径，再推导输出目录。

### 进度与取消

进度直接取自 7-Zip 的 `-bsp1` 输出，按百分点解析：控制台、主窗口状态文字、
右键菜单用的小进度窗口显示的是同一串数字。右键菜单模式下，**关掉小进度窗口就是取消**——
7-Zip 子进程会被结束，压到一半的目录会在窗口消失前删掉。

### 大概原理

右键菜单扩展是个小的 COM 组件（`Auto7zShell.dll`），实现 `IContextMenu` 与 `IShellExtInit`。它注册在 `*\shellex\ContextMenuHandlers`、`Directory\...` 与 `Folder\...` 下，资源管理器会把整个选区一次性交过来。换成 `shell\command` 那种注册方式，资源管理器会对每个文件各起一个进程。`Directory\Background` 是**有意不注册**的：文件夹空白处没有选中项，压缩/解压无从谈起。

每个任务开一个自己的输出目录，名字是 `<源名>_<压缩文件|解压文件>_<16 位哈希>`，其中中段词**按界面语言本地化**，词存在语言词典的 `FolderTag_Compress` / `FolderTag_Extract` 两条键里：中文界面得到 `我的文件_压缩文件_3aF7s8R_wBTivPxG` 与 `我的文件_解压文件_pDPVAjERmO1BH9HC`，英文界面得到 `myFile_compressed_…` 与 `myFile_extracted_…`（繁体用 `壓縮檔` / `解壓縮檔`）。源名段压缩侧取本批第一个输入项，解压侧取归档的逻辑名（于是 `x.7z.001…` 统一是 `x`）；中段词跟着**这一条任务实际在做什么**走，所以自动模式能从同一批输入产生两种名字；哈希尾巴由时间戳 + 进程内序号生成，同一份输入重复执行不会相撞。**识别侧刻意接受所有语言的词，而不只是当前语言**：崩溃恢复靠这个命名结构决定能删什么，切换语言之前建出来的目录，之后必须仍然认得出来 —— 否则那批残留永远清不掉。名字只是第一道闸门，真正的归属由目录里的标记文件证明。

选中的路径走命名共享内存传给程序，因为命令行装不下几百个长路径（32767 字符上限），命令行里只带一个引用。程序也靠这个共享内存形式认出「这是右键菜单来的」，从而切到无主窗口模式。

程序同一时间只跑一个实例。第二次启动会把文件列表通过命名管道交给已经在跑的那个，自己退出；已有实例把这一批排进队列，一个一个处理。

便携模式由磁盘事实判定（程序旁是否存在 `.config` 目录），配置里没有这个开关。
便携模式下右键菜单被**硬性禁用**：启动时撤掉陈旧注册、`-r` 直接拒绝、`SetLanguage` 短路返回——
不只是"切换那一刻注销一次"。原因见「三个可执行体，一个解决方案」一节：便携启动的进程根本不进切换分支，
只做切换期注销会留下一条指向移动盘上 dll 的注册，资源管理器随后就会去加载一个不存在的路径。

### 外部依赖

没有引入任何 NuGet 包，唯一的内置依赖是 7-Zip ZS。

**7-Zip ZS**

- 用途：实际的压缩与解压。
- 分发：`7z.dll` 与 `7z.exe` 作为嵌入资源打包，运行时释放到数据目录。
- 来源：mcmilk 的 7-Zip ZS，给 7-Zip 加了 Zstandard 支持的分支。
- 版本：**26.05 ZS v1.5.7 R1 (x64)** —— 取自随包二进制自己的版本资源，不是文档转述。
- 许可：7-Zip 主体为 LGPL-2.1+，部分文件为 BSD 2/3-clause 或 public domain，RAR 解码带 unRAR restriction。
- Auto7z 自身为 GPL-3.0，全文见 `LICENSE`。

7-Zip ZS 以**未修改的上游二进制**通过子进程调用（不是链接进本程序），因此按
LGPL-2.1 第 6 条处理：对应源码取自 <https://github.com/mcmilk/7-Zip-zstd>
（tag `v26.05-v1.5.7-R1`）。

版本不依赖任何文档即可核对：直接读随包二进制自己的版本资源
（`Resources/Modules/7z.exe` → `26.05 ZS v1.5.7 R1`）。

### 设计取舍（不是待修缺陷）

这几条是**有意如此**，复核时请不要把它们重新列成「顺延事项」：

- **密码以明文走命令行。** `7z.exe` 收到的是 `-p"…"`，同机进程理论上能从进程列表读到。
  改用 stdin 会让密码无法承载控制台送不进去的字符，其中**中文密码将完全无法输入**。
  用户自己密码的正确性优先于「挡住在同一台机器上看进程列表的人」，所以明文上命令行就是设计本身。
  密码不进日志这一点不变：日志只记错误文本。
- **密码在 `Auto7z.json` 里同样是明文，这是产品的明确决定。** Auto7z 是本机压缩工具，
  不是凭据管理器，也不是联网服务：它不保管机密、不传输机密，也不宣称要保护机密。
  这里的密码只是「交给 7-Zip 的一个参数」，目的是让**归档**被加密；用 DPAPI 去保护这个
  参数，等于给一个不需要这层复杂度的工具硬加一层。归档的机密性由 7-Zip 的加密负责，
  而界面上那个密码框本来就是明文 TextBox（为支持中文输入）。
  **如果将来要面向多人共用或企业环境分发，这个判断需要重估**：那时应当用 DPAPI
  并配套迁移路径，而不是自己造一个加密。
- **体积统计读不到的子树照样跳过。** 这个值只用于判断要不要分卷，算少一点只让判断偏保守，
  而读失败不该让一次本来能成功的压缩中断。它**不是**校验清单那种「少一项就在误导」的性质。
  跳过的子树数量会记进日志，策略本身不变。
- **算到一半被改动的文件，摘要照样写出去。** 处理方式是上报（`Log_ChecksumChangedDuringRead`），
  不是失败或丢弃那一行 —— 一份可能过时的清单仍能用来校验其余部分。
- **写盘边界校验失败即拒绝。** `FileSystemHelper.IsUnderDirectory` 对任何无法规范化的路径返回
  `false`（通配符、超长路径、盘符不存在）。一个「搞不清楚就放行」的边界校验等于没有边界校验。

