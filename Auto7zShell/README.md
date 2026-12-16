# Auto7zShell —— 右键菜单外壳扩展

Windows 资源管理器右键菜单扩展。右键文件或文件夹时提供「用 Auto7z 压缩」「用 Auto7z 解压」两项，文字跟着主程序的界面语言走。

用 C++ 写成独立的 COM 组件（`Auto7zShell.dll`），由主程序 `Auto7z.exe` 在命令行下注册。

> 这份文档只讲 C++ 组件这一侧（注册表、菜单项、传参协议、作用范围）。
> 组件被拉起之后主程序怎么表现 —— 不弹主窗口、进度显示在小进度窗口、提问用小对话框 ——
> 属于 WPF 主程序那一侧，不在本文件范围内。

## 目录结构

```
Auto7zShell/
├── buildtool/
│   ├── BuildTool.cpp      构建工具源码
│   ├── buildtool.py       编译构建工具用
│   └── buildtool.exe      构建工具
├── README.md              本文件
├── src/
│   ├── ShellExtension.cpp 组件实现
│   ├── ShellExtension.def 导出表
│   ├── ShellProtocol.h    与主程序之间的传参约定
│   └── ShellResource.rc   菜单文字，三种语言各一套
└── build/                 构建产物
    ├── Auto7zShell.dll
    └── ShellResource.res
```

`build\` 目录由构建工具创建，不在版本库里。`cl` 生成的对象文件与中间产物也落在 `build\`，不会污染 `src\`。

## 构建

```bat
python buildtool\buildtool.py
buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

第一个用 `BuildTool.cpp` 编译构建工具本身，第二个构建组件。产物在 `build\Auto7zShell.dll`，要拷到主程序旁边 —— 组件按同目录找主程序。

`buildtool.py` 按顺序探测 Visual Studio 2022 的 `vcvars64.bat`：Community、Professional、Enterprise、BuildTools，最后是 `Program Files (x86)` 下的 BuildTools；工具链装在别处时，按上面的样子用 `--vcvars` 传入真实路径，或者改掉脚本里的 `VCVARS_CANDIDATES` 列表。

组件的 `buildtool.exe` 支持 `--clean` 先清空 `build\` 目录再构建。

### 构建工具

| 参数 | 作用 |
|---|---|
| 无 | 构建 |
| `--clean` | 先清空产物目录再构建 |
| `--vcvars <路径>` | 指定 `vcvars64.bat` 的位置 |
| `--help` | 显示用法 |

`buildtool.exe` 是静态链接的，只依赖 `KERNEL32.dll` 与 `SHELL32.dll`，拷到任何 Windows 机器上都能跑。

用脚本而不是直接改构建步骤，是因为脚本是明文，谁都能改；编译成 exe 之后要改就得先看懂 C++。

脚本本身是 Python（`buildtool.py`）而不是 bat，原因是编码：cmd 按**本地代码页**读 bat，UTF-8 的中文注释会被解析错，只能存成 GBK —— 那又和仓库「UTF-8 无 BOM + LF」的约定打架，git 每次都要为它做特殊处理。Python 按 UTF-8 读源码，换行统一 LF，和 `testtools\` 下其它脚本一致。

不过要说清楚 —— **exe 也不等于防篡改**。反编译工具照样能改。真要防篡改得做 **Authenticode 代码签名**，改了签名就失效。

### 缺少编译环境时

构建工具找不到 MSVC 工具链时，会打印下载步骤并**直接打开浏览器**：

```
找不到 vcvars64.bat，编译不了 buildtool.exe。
需要 Visual Studio 2022（Community/Professional/Enterprise）
或 Build Tools，并且装了 x64 的 C++ 工具链。
下载地址: https://visualstudio.microsoft.com/downloads/
装的时候勾选「使用 C++ 的桌面开发」，组件里保留
「适用于 Windows 的 C++ MSVC 生成工具」与「Windows 11 SDK」。
装完重开命令行再跑一次就行。
已经装在别的位置的话，把 VCVARS_CANDIDATES 里的路径改成实际的。
正在打开下载页...
```

装 Build Tools 时要勾的工作负载：

- 「使用 C++ 的桌面开发」
- 右侧工作负载选「MSVC 生成工具」
- 组件里保留「适用于 Windows 的 C++ MSVC 生成工具」与「Windows 11 SDK」

工具链默认在几个常见位置找（按顺序）：VS 2022 的 Community / Professional / Enterprise / BuildTools，最后是 `Program Files (x86)` 下的 BuildTools。装在别处就把 `buildtool.py` 里的 `VCVARS_CANDIDATES` 改掉，或者直接用 `--vcvars` 指定 `vcvars64.bat` 的完整路径。

### 构建工具内部做了什么

组件这一步（`buildtool.exe`）把三步放在**同一个 cmd 会话**里一次做完：

```
call vcvars64.bat && cl ... && rc ... && link ...
```

之所以不把工具链的环境变量搬回自己的进程：那样要读 `set` 的输出、处理编码、还容易在变量名大小写上出岔子（`Path` 与 `PATH` 是同一项，删一次会把刚设好的也删掉）。让同一个 cmd 先跑 vcvars 再跑 cl 与 link，环境变量自然是对的。

`buildtool.py` 编 `buildtool.exe` 时同理：`call vcvars64.bat && cl ...` 拼成一条 `cmd.exe /c` 的命令行，分两次调用的话，vcvars 设好的环境只活在它自己的会话里。

构建失败时会把编译器的输出显示出来，不会只丢一句「构建失败」。

### 编译选项

| 选项 | 原因 |
|---|---|
| `/utf-8` | 源码是 UTF-8，不加这个编译器会按本地代码页（GBK）读，中文注释和字符串会乱 |
| `rc /c 65001` | `.rc` 是 UTF-8，rc 默认按 ANSI 读；不显式指定代码页会把中文菜单文字解成乱码 |
| `/MT` | 静态链接 CRT，dll 不依赖运行库，部署到别的机器不用带 VC++ redistributable |
| `/O2` | 优化 |
| `/W3` | 警告级别 |
| `/DUNICODE /D_UNICODE` | 全部用宽字符 API |
| `/EHsc` | 启用 C++ 异常 |

链接的库：`ole32.lib`（COM）、`shell32.lib`（外壳 API）、`advapi32.lib`（注册表）、`shlwapi.lib`、`user32.lib`（菜单与图标）、`gdi32.lib`（把图标画成位图）。

### 文件编码

| 文件 | 编码 | 原因 |
|---|---|---|
| `ShellExtension.cpp` | UTF-8 无 BOM | 靠 `/utf-8` 让编译器按 UTF-8 读 |
| `ShellProtocol.h` | UTF-8 无 BOM | 同上 |
| `ShellExtension.def` | ASCII | 链接器只认这个 |
| **`ShellResource.rc`** | **UTF-8 无 BOM** | **靠 `rc /c 65001` 让 rc 按 UTF-8 读，中文菜单文字不乱码** |
| `BuildTool.cpp` | UTF-8 无 BOM | 同上，`buildtool.py` 编译它时也带 `/utf-8` |
| `buildtool.py` | UTF-8 无 BOM | Python 源码，LF 换行；`/utf-8` 只作用于它编译的 C++，与之无关 |

改 `ShellResource.rc` 时存成 **UTF-8 无 BOM**，靠构建命令里的 `/c 65001` 识别。

改 `ShellExtension.cpp` / `BuildTool.cpp` 时反过来，存成 **UTF-8 无 BOM** —— 这两个文件靠编译器的 `/utf-8` 开关识别，带 BOM 也能编，但源码里的中文注释会依赖编译器版本的处理方式。

`buildtool.py` 存成 **UTF-8 无 BOM + LF**：Python 3 按 UTF-8 读源码，LF 是仓库统一的换行，不需要任何额外约定。

## 组件接口

```
IContextMenu   菜单项、命令执行
IShellExtInit  接收资源管理器传来的选中项
```

类 ID：`{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}`

导出函数：

| 导出 | 作用 |
|---|---|
| `DllGetClassObject` | COM 入口，返回类工厂 |
| `DllCanUnloadNow` | COM 入口 |
| `DllRegisterServer` | 写注册表：CLSID、InprocServer32、Approved、三个菜单挂载点，顺带写主程序路径 |
| `DllUnregisterServer` | 删掉上面那些 |
| `DllSetMainExePath` | 记录主程序位置，供菜单图标与启动时使用 |
| `DllRemoveMainExePath` | 清掉上面那个 |
| `DllSetLanguage` | 记下主程序当前用的语言，写在 `HKCU\Software\Auto7z` |

## 注册表

COM 类走 `HKEY_CLASSES_ROOT`（等价于 `HKLM\Software\Classes`），菜单挂载点**显式**写 `HKLM\Software\Classes`，Approved 列表写 `HKLM`（这三处都需要管理员权限）。

`MainExePath` 记的是执行 `-r` 的那个程序。启动时组件会先看同目录有没有 `Auto7zGUI.exe`，有就用它（图形入口不开控制台）；
所以 `-r` 用哪个 exe 执行都可以，注册表里那一条不必手工改。

### 便携模式下不允许注册

主程序在便携模式（程序旁存在 `.config` 目录）下**拒绝注册本组件**，`-r` 会打印原因并退出，
`DllSetLanguage` 也不再被调用。原因是注册写的是绝对路径：便携程序被拷到别的机器或盘符后，
那条注册指向一个已经不存在的 dll，资源管理器仍会尝试加载 —— 这是实打实的越界调用。

只在"切换便携模式那一刻注销"是不够的：以便携方式**启动**的进程根本不进切换分支，
陈旧注册就会一直留着。所以主程序在启动时还会调一次 `DllUnregisterServer` 做清理
（仅在已提权时动手，不弹 UAC）。这些都在主程序侧实现，组件本身不需要改。

```
HKLM\Software\Classes\CLSID\{6C3F8A21-...}
    (默认)                = Auto7z Shell Extension
    InprocServer32
        (默认)            = <dll 路径>
        ThreadingModel    = Apartment
    Auto7z
        MainExePath       = <Auto7z.exe 路径>

HKLM\Software\Classes\*\shellex\ContextMenuHandlers\Auto7z
HKLM\Software\Classes\Directory\shellex\ContextMenuHandlers\Auto7z
HKLM\Software\Classes\Folder\shellex\ContextMenuHandlers\Auto7z
    (默认)                = {6C3F8A21-...}

HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved
    {6C3F8A21-...}       = Auto7z Shell Extension
```

语言在另一个位置，普通用户就能写：

```
HKCU\Software\Auto7z
    Language              = zh-CN
```

`DllUnregisterServer` 删 Approved 时删的也是 `HKEY_LOCAL_MACHINE` 那一份 —— 与注册时写入的同一个键，两边对得上，卸载后不会留下残留条目。

### 四个容易踩的坑

**一、菜单挂载点要写 `HKLM\Software\Classes`**

写 `HKEY_CLASSES_ROOT\*\...` 会被系统拒掉（错误 5）—— HKCR 的 `*` 只认 HKLM 那一份，合并视图不给写。

**二、Approved 列表必须写 HKLM**

写在 `HKEY_CURRENT_USER` 下资源管理器**不认**，扩展会被**静默禁用** —— 右键菜单完全不出现，而且没有任何错误提示。这是最难查的一个。

**三、注册完要通知资源管理器**

不然它还拿着启动时缓存的处理器列表。主程序里已经调了 `SHChangeNotify(SHCNE_ASSOCCHANGED)`；手工改注册表后要自己发这个通知。

**四、语言要走 HKCU，不要走注册表的 CLSID 段**

语言跟着界面走，界面语言随时会变。写在 `HKCU\Software\Auto7z` 下，主程序改语言时写一次就行，用户自己就有权限，不用提权。放进 `CLSID\...\Auto7z` 里就写不进去了 —— 那要管理员权限。

## 菜单项

| 位置 | 文字 |
|---|---|
| 0 | 用 Auto7z 压缩 / 用 Auto7z 壓縮 / Compress with Auto7z |
| 1 | 用 Auto7z 解压 / 用 Auto7z 解壓 / Extract with Auto7z |

文字在 `ShellResource.rc` 的字符串表里，三种语言各一套，id 的百位区分：

| id | 语言 |
|---|---|
| 101 / 102 | 简体中文 |
| 201 / 202 | 繁體中文 |
| 301 / 302 | English |

跟 `ShellExtension.cpp` 里的 `kStringCompressZhCN` 等常量对应。读不到语言时用英文那套。

图标取主程序的图标：组件从注册表 `CLSID\...\Auto7z\MainExePath` 找到 `Auto7zGUI.exe`（回退 `Auto7z.exe`），
用 `ExtractIconExW` 先取 16 像素的小图标，取不到再取大图标缩到菜单尺寸（`HALFTONE` 平滑），
最后画成位图交给菜单项。取不到就菜单项不带图标，不影响用。

图标和位图都是**每次组件处于空闲期时复用缓存**（`LoadMainIcon` / `LoadMainMenuBitmap` 使用文件级 `g_mainIconCache` / `g_mainMenuBitmapCache`）。当 `DllCanUnloadNow` 确认 COM 对象、锁和待交接任务都归零时，调用 `ReleaseCachedGdiObjects` 释放句柄；`DllMain` 不调用 GDI，以免在 loader lock 下执行不安全操作。

注册表里没有 `MainExePath` 时，组件回退到「dll 同目录下的 `Auto7z.exe`」来找主程序。

## 启动哪一份主程序

同一个解决方案编出三个可执行体：`Auto7z.exe`（Console 子系统，命令行专用，`cmd` 会等它跑完）、`Auto7zGUI.exe`（GUI 子系统，图形入口，全程不创建控制台）与 `Auto7zWatchdog.exe`（GUI 子系统，由主程序自己拉起的看门狗）。`cmd` 只等 Console 子系统的程序，而 PE 子系统又决定启动时给不给控制台，单文件无法兼得。

组件启动主程序时**优先用同目录下的 `Auto7zGUI.exe`**，找不到才退回注册表里登记的 `Auto7z.exe`：右键菜单不需要控制台，用 GUI 那一份才不会为一次点击凭空开出一个黑窗。

## 传参方式

选中的文件列表**不走命令行**，走命名共享内存：

```
Auto7zGUI.exe #<映射名>:<字节数>:<事件名> [-z|-uz]
```

组件只会传这两个开关：压缩 `-z`、解压 `-uz`（见 `ShellExtension.cpp` 的 `InvokeCommand`）。
不传开关时主程序按自动模式处理。

## 命令槽位怎么认（`FindCommandSlot`）

`InvokeCommand` 收到的谓词有两种写法：字符串（`Auto7z.Extract` / `Auto7z.Compress`）与
`MAKEINTRESOURCE(下标)`（0 = 压缩，1 = 解压）。识别逻辑在 `FindCommandSlot`，有两条容易踩的坑：

**`fMask` 带 `CMIC_MASK_UNICODE` 不代表 `lpVerbW` 一定有值**

调用方可能置了 Unicode 位，却只填 ANSI 的 `lpVerb`，把 `lpVerbW` 留成 `NULL`。
这时 `IS_INTRESOURCE(lpVerbW)` 为**真**（`NULL` 被当成资源 ID），`LOWORD(NULL)` 又等于 0，
于是会被当成「压缩」—— 表现是**点「解压」却在压缩**，而且 `InvokeCommand` 仍返回 `S_OK`，
日志与子进程一切正常，极难发现。

正确做法是：`lpVerbW` 为 `NULL` 时回退按 `lpVerb` 判据；两者都拿不到有效槽位就返回 `E_FAIL`
（**失败关闭**），宁可这次点击不生效，也不能静默执行成另一个操作。

**下标越界要拒绝，不能取模**

`id & 0x3` 之类的写法会把非法下标绕回合法槽位。`FindCommandSlot` 用的是 `> kCmdExtract` 直接拒绝。

映射名与事件名由组件生成，形如 `Auto7zShellMap<PID><序号>` / `Auto7zShellEvent<PID><序号>`——
唯一性靠「进程 id + 进程内自增序号」。主程序按名字打开共享内存，从里面读出以 `\0` 分隔的
UTF-16 路径列表。共享内存第一个 `wchar_t` 是 0，表示后面按 UTF-16 读。

用共享内存是为了绕开命令行的长度上限（32767 字符）—— 一次选中上百个长路径时命令行装不下。

句柄的生命周期：组件写完数据后**保持句柄打开**，等主程序读完才关。命名共享内存最后一个句柄
关闭时对象就销毁了，提前关掉主程序就读不到了。这个等待放在**后台线程**里做
（`StartChildHandoff`），不在 `InvokeCommand` 里同步等 —— 后者是在资源管理器的界面线程上，
子进程要是没起来（exe 被挪走、被杀毒软件挡住），右键菜单会整个卡住。

主程序读完会 `SetEvent` 通知组件，后台线程收到后关句柄；最多等 30 秒，超时就直接放掉。
`DllCanUnloadNow` 会把这个后台线程也算进去，线程没走完就不让 dll 卸载。

## 作用范围

菜单项只对**磁盘上真实存在的文件或文件夹**显示：

| 目标 | 有菜单项 |
|---|---|
| 普通文件 | 有 |
| 普通文件夹 | 有 |
| 盘符根目录（`C:\`、`D:\`） | 无 |
| 回收站里的项目 | 无 |
| 虚拟路径（此电脑等） | 无 |

判断靠 `GetFileAttributesW` 加 `GetVolumePathNameW`。回收站的内部文件在 `$Recycle.Bin` 下，压缩它们没有意义。

## 几个实现上的要点

**`QueryInterface` 要按接口分别返回指针**

`IContextMenu` 和 `IShellExtInit` 在对象里的偏移不一样（多重继承），一律返回 `IContextMenu` 的地址，资源管理器拿 `IShellExtInit` 去用就会调错函数，**静默禁用扩展**。

**GUID 比较用 `IsEqualIID`，不要用 `==`**

C++ 里 GUID 没有重载 `operator==`，比较的是地址，永远不相等。

**`QueryContextMenu` 的返回值是加进去的菜单项个数**

返回 `S_OK`（也就是 0）等于告诉资源管理器「没有菜单项」。

**`Initialize` 始终返回 S_OK**

取不到路径时返回失败会让资源管理器静默禁用整个扩展。取不到就当没有，到 `InvokeCommand` 再说。

**菜单项位图不能在插入后删掉**

`MIIM_BITMAP` 不会复制位图，菜单项一直引用那个句柄。删掉之后菜单里就是空白图标。

**`InsertMenuItemW` 两次要用不同的位置**

用同一个 `indexMenu` 的话第二项会插到第一项前面，顺序就反了。第二次要传 `indexMenu + 1`。

## 检查组件是否正常

工具在 `..\testtools\`，用 Python 3 驱动；编译好的二进制放在**各自的目录里**（`..\testtools\cs\shellcheck\shellcheck.exe` 这种），先编译再跑：

```powershell
# 在 Auto7zShell\ 目录下执行
cd ..\testtools
python cs\build_all.py          # 或只编指定的: python cs\build_all.py shellcheck

$bin = "..\Auto7z_WPF\Auto7z_WPF\bin\Debug"
$clsid = "{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}"

# 组件能不能建出菜单, 菜单项文字对不对
& "cs\shellcheck\shellcheck.exe" "$bin\Auto7zShell.dll" $clsid "$env:TEMP\t.txt"

# 哪些地方该出现菜单项
& "cs\scopeprobe\scopeprobe.exe" "$bin\Auto7zShell.dll" $clsid $env:TEMP

# 完整链路: Initialize → InvokeCommand → 真的产出压缩包
& "cs\dataprobe\dataprobe.exe" "$bin\Auto7zShell.dll" $clsid "$env:TEMP\t.txt"

# 菜单图标
& "cs\iconprobe\iconprobe.exe" "$bin\Auto7zShell.dll" $clsid "$env:TEMP\t.txt"
```

这些工具都要 `Auto7zShell.dll` 跟 `Auto7z.exe` 在同一个目录（`$bin`），菜单图标要从主程序取。

## 排查清单

右键菜单不出现时，按这个顺序查：

1. `reg query "HKLM\Software\Classes\*\shellex\ContextMenuHandlers\Auto7z"` —— 挂载点在不在
2. `reg query "HKLM\Software\Classes\CLSID\{6C3F8A21-...}\InprocServer32"` —— dll 路径对不对、`ThreadingModel` 是不是 `Apartment`
3. `reg query "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved" /v "{6C3F8A21-...}"` —— 在不在批准名单里
4. `reg query "HKCU\Software\Auto7z" /v Language` —— 语言记了没有，记的是不是界面语言
5. dll 位数对不对 —— 64 位 Explorer 需要 64 位 dll，`regsvr32` 要用 `System32` 里那个
6. 重启资源管理器，排除缓存
7. 跑一遍 `shellcheck` 工具，看组件本身能不能建出菜单
