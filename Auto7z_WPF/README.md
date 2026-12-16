# Auto7z

v2.5.8

Windows 图形化压缩工具，基于 7-Zip ZS 内核（7-Zip 26.05 ZS v1.5.7 R1，x64）。

- 图形界面：拖文件进来就能压缩或解压，支持密码、分卷、SHA256、固实压缩、文件名加密
- 右键菜单：资源管理器里右键文件或文件夹，直接「用 Auto7z 压缩 / 用 Auto7z 解压」
- 命令行：可以脚本化调用，支持自动 / 压缩 / 解压三种模式
- 便携模式：数据全放在程序目录，拔了就能带走
- 多语言：简体中文、繁体中文、English

> 变更清单见 [`Auto7z_ReleaseFix.md`](../Auto7z_ReleaseFix.md)。

## 快速开始

### 图形界面

双击 `Auto7zGUI.exe`（图形入口），把文件或文件夹拖进窗口。

- 选中压缩包 → 自动解压
- 选中普通文件 → 自动压缩
- 混合选中 → 逐个判断

「是不是压缩包」是看**文件头魔数**判断的，认得 7z、zip、tar、rar、gz、bz2、xz、zst、cab、wim 这几种，扩展名对不上也没关系。

多个文件会问要不要合并成一个压缩包。

键盘也能用：`Tab` / `Shift+Tab` 走一遍全部控件，顺序是「标题 → 模式三选一 → 关于 → 设置 → 最小化 → 关闭 → 侧栏页签 → 该页内容」。其中**模式三选一只有在模式面板展开时才在 Tab 链里** —— 面板收起时那三个按钮不在可视化树里，`Tab` 会从标题直接跳到「关于」。标题、最小化、关闭这三个是画出来的（不是 `Button`），但同样能停焦点，`Enter` 与 `空格` 触发的就是鼠标点它们时的那条命令。

### 右键菜单

在资源管理器里右键文件，右键菜单里会有「用 Auto7z 压缩」和「用 Auto7z 解压」。文字跟着界面语言走。

菜单项要**多选时只开一个进程**，所有选中的文件一次传过去，不会一个文件开一个进程。

### 命令行

```
Auto7z.exe [选项] [文件或目录...]

  -a            自动模式, 压缩包解压、其余文件压缩 (默认)
  -z            压缩模式
  -uz           解压模式
  -r            注册右键菜单 (需要管理员权限)
  -ur           注销右键菜单 (需要管理员权限)
  -h            显示本说明
```

开关不区分大小写（`-A` 与 `-a` 等价），以 `-h` 打印出来的小写写法为准。

不带选项直接给路径时按自动模式处理。命令行模式**不弹界面**，进度输出到控制台，任务做完进程自动退出。

`-h` 的用法说明现在按配置里的界面语言输出（简体 / 繁体 / 英文各一套），不再是写死的中文。

多文件时「是否合并成一个压缩包」改成在控制台里问。读不到输入（管道、计划任务等场景）就按合并处理。

**不带任何参数**直接跑 `Auto7z.exe` 时只打印用法并以退出码 2 结束 —— 它是命令行入口，
不会再拉起主窗口；图形入口是 `Auto7zGUI.exe`。

把文件拖到 `Auto7zGUI.exe` 图标上时，会进入资源管理器拖放流程：显示小型进度窗口并使用小对话框，不走上文所述的命令行控制台流程。

## 构建

需要 Visual Studio 2022 或更新版本，带 **.NET Framework 4.7.2** 桌面开发工作负载。

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    Auto7z_WPF.sln /t:Rebuild /p:Configuration=Release /p:Platform="Any CPU"
```

`msbuild` 通常不在 `PATH` 上 —— 用完整路径，或从 Visual Studio 开发者命令行里跑。

右键菜单组件是独立的 C++ 项目，源码在 `..\Auto7zShell\src\`，构建工具在 `..\Auto7zShell\buildtool\`。要出右键菜单功能，两个都要构建：

```bat
python ..\Auto7zShell\buildtool\buildtool.py
..\Auto7zShell\buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

第一条把 `buildtool.exe` 编译出来，第二条用它把组件编到 `..\Auto7zShell\build\Auto7zShell.dll`（`buildtool.py` 默认探测 VS 2022 Community 的 `vcvars64.bat`，装在别处就用 `--vcvars` 传真实路径）。把那个 dll 拷到主程序的输出目录（`bin\Release\` 或 `bin\Debug\`）里。

构建完的目录里要有：

```
Auto7z.exe
Auto7z.exe.config
Auto7zGUI.exe         ← 图形入口（GUI 子系统）
Auto7zGUI.exe.config
Auto7zWatchdog.exe    ← 看门狗（崩溃后自动重跑一次清理，见下）
Auto7zShell.dll      ← 右键菜单组件
```

组件跟主程序放同一个目录，它按同目录找主程序。

三个 exe 由同一个解决方案里的三个工程产出，`/t:Rebuild` 或 VS2022 里按 F6 一次全出：

| 工程 | 产出 | 编译常量 | 图标 |
|---|---|---|---|
| `Auto7z_WPF.csproj` | `Auto7z.exe`（Console 子系统） | — | `Yoimiya.ico` |
| `Auto7z_WPF.Gui.csproj` | `Auto7zGUI.exe`（GUI 子系统） | `GUI_ENTRY` | `Escoffier.ico` |
| `Auto7z_WPF.Watchdog.csproj` | `Auto7zWatchdog.exe`（GUI 子系统） | `WATCHDOG_ENTRY` | `Arlecchino.ico` |

后两个是 **wrapper 工程**：它们分别只有十几行，`<Import Project="Auto7z_WPF.csproj" />`
之后改几个属性（输出类型、程序集名、编译常量、图标、中间目录），
编的是**同一份源码**。所以加一个入口不需要复制任何代码，
也不会出现「两份实现慢慢分叉」。

各自的中间目录互不干扰：`obj\` / `objgui\` / `objwatchdog\`。
三个工程的 `OutputPath` 都指向同一个 `bin\<Configuration>\` ——
看门狗要在同目录找到主程序，主程序也要在同目录找到它。

**三个 exe 各有自己的图标，这不是装饰。**
`Auto7z.exe`（双击只会打印用法）与 `Auto7zGUI.exe`（双击出窗口）是两个不同角色的
程序，图标一样时用户从任务栏、快捷方式、「打开方式」列表里根本分不清点的是哪个 ——
而点错命令行版的结果是「弹个黑窗口又立刻没了」，看起来就像程序坏了。
看门狗另有自己的图标，理由相同，而且它本来就不该被用户点。

图标那句话在 wrapper 里**必须写在 `<Import>` 之后**：MSBuild 按求值顺序处理、
后写的赢，而主工程里 `<ApplicationIcon>` 是无条件赋值。写在 Import 之前会被
原样覆盖 —— 表现是三个 exe 出来全用主程序的图标，构建不报任何错，
只有真的把图标从 exe 里提取出来比对才看得见（本轮就是这么发现的，
`behaviorcheck` 的 BC29/BC31/BC32 现在把三条声明钉住）。

## 部署

### 安装版（InnoSetup）

```ini
[Files]
Source: "..\Auto7z_WPF\Auto7z_WPF\bin\Release\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Run]
Filename: "{app}\Auto7z.exe"; Parameters: "-r"; Flags: runhidden; Tasks: desktopicon

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
// Auto7zShell.dll 被资源管理器加载在自己的进程里；`-ur` 只删注册表，跨进程
// 卸载做不到。不把它释放出来，卸载程序随后删 {app} 时 dll 仍被占用，删不掉、
// 要等重启。

function FindWindowW(ClassName, WindowName: String): Longint;
  external 'FindWindowW@user32.dll stdcall';

// 任务栏或桌面窗口在，就说明资源管理器回来了。
function ExplorerRunning: Boolean;
begin
  Result := (FindWindowW('Shell_TrayWnd', '') <> 0) or
            (FindWindowW('Progman', '') <> 0);
end;

procedure KillExplorerToReleaseShellDll;
var
  ErrorCode: Integer;
begin
  if Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM explorer.exe', '',
          SW_HIDE, ewWaitUntilTerminated, ErrorCode) then
  begin
    Log('taskkill /F /IM explorer.exe returned ' + IntToStr(ErrorCode));
    Sleep(1000);   // 等进程退出、dll 句柄真正释放
  end
  else
    Log('Could not start taskkill, error ' + IntToStr(ErrorCode) + ': ' + SysErrorMessage(ErrorCode));
end;

procedure EnsureExplorerRunning;
var
  ErrorCode: Integer;
  Waited: Integer;
begin
  Waited := 0;
  while (Waited < 10000) and not ExplorerRunning do
  begin
    Sleep(500);
    Waited := Waited + 500;
  end;

  if ExplorerRunning then
    Exit;

  // AutoRestartShell 被关掉的机器上没人拉它，补一次。
  ShellExec('', ExpandConstant('{win}\explorer.exe'), '', '',
            SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

procedure RunUnregisterShellMenu;
var
  ErrorCode: Integer;
  AppExe: String;
begin
  AppExe := ExpandConstant('{app}\Auto7z.exe');
  if not FileExists(AppExe) then
  begin
    Log('Auto7z.exe not found, skipping context menu cleanup');
    Exit;
  end;

  if ShellExec('runas', AppExe, '-ur', ExpandConstant('{app}'),
               SW_HIDE, ewWaitUntilTerminated, ErrorCode) then
  begin
    Log('Ran Auto7z.exe -ur to unregister the context menu');
  end
  else
  begin
    Log('Elevated cleanup failed, error ' + IntToStr(ErrorCode) + ': ' + SysErrorMessage(ErrorCode));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ShellDll: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    // 先跑 -ur 清注册表，再杀 explorer：资源管理器重新起来时才不会又把
    // dll 加载回去。这一步在 [UninstallDelete] 之前，dll 才能被真正删掉。
    RunUnregisterShellMenu;

    ShellDll := ExpandConstant('{app}\Auto7zShell.dll');
    if FileExists(ShellDll) then
      KillExplorerToReleaseShellDll;
  end
  else if CurUninstallStep = usPostUninstall then
    EnsureExplorerRunning;
end;
```

`-r` / `-ur` 就是给安装程序用的。注册要管理员权限，`PrivilegesRequired=admin` 时安装程序本身就是管理员，不会多弹 UAC。

卸载走 `[Code]` 而不是 `[UninstallRun]`，是因为第三方卸载工具跑卸载时不一定给管理员权限 —— 那样注册表写不进去，右键菜单会残留，指向一个已经不存在的 dll。

**为什么要杀 explorer**：`Auto7zShell.dll` 是进程内的 COM 组件，资源管理器右键用过一次就把它加载进自己的进程，`-ur` 只能删注册表，没法让别的进程卸载 dll。所以 `usUninstall` 里注销完就 `taskkill` 一次，等句柄释放后 `[UninstallDelete]` 才能把 `{app}` 删干净；`usPostUninstall` 再确认任务栏回来，回来得晚就在这里拉一把。

代价是用户已经打开的文件夹窗口会被关掉，任务栏一般 1～2 秒就恢复（Winlogon 的 `AutoRestartShell` 默认会重启它）。只有在 `Auto7zShell.dll` 确实存在时才动手，没装过外壳扩展的旧版本卸载不会被牵连。

### 便携版

把整个目录拷走就能用。数据写在程序目录下的 `.config\Auto7z\`。

**便携模式由目录本身决定，配置里没有这个开关。** 启动时只看一处事实：

```
程序目录\.config\ 存在  ⇔  便携模式
```

判据是 `.config` 目录**本身**，不是它下面的 `Auto7z` 子目录。程序没运行时不会有人替它建
`Auto7z` 子目录，所以「在旁边留一个空的 `.config`」就是最自然的便携打包方式 ——
只认 `Auto7z` 子目录的话，这份空 `.config` 会被无视，程序照常读 `%LOCALAPPDATA%`，
用户以为拷走的东西其实没跟着走。

这样判定的理由是「同一时刻只可能有一个数据目录」。如果把便携状态记成一个配置键，
就会出现「配置说在普通模式、而 `.config` 里明明有一份正在用的配置」这种自相矛盾的局面，
程序该听谁？听配置就会把数据目录指向空位置、把真正在用的那份晾在一边。
换成「文件在哪就是哪」之后，矛盾在结构上无法产生。
（Keypirinha、Handy、VS Code 一类便携程序都是这个做法。）

在设置里勾上「便携模式」会：
- 把数据目录搬到程序旁边（迁移是**覆盖式**的：同名文件以刚搬进去的那份为准，
  搬成功后源目录才删除；搬失败则状态不变，绝不留下两边各有一份配置的中间态）
- 注销右键菜单，并且在便携模式下**禁止再注册**（便携程序不该在系统里留痕迹，
  见下面「便携模式禁用右键菜单」）

取消勾选则搬回来，搬完空的 `.config` 目录会一并清掉 —— 这一步是必须的：
判据就是那个目录，它还留着的话下次启动会被判回便携、把数据又搬回来，等于取消不掉。
`.config` 里还有别的文件（不是本程序的）时不会强删，只记一条警告日志，
此时取消便携不彻底，日志里会说明下次启动仍会判定为便携。

## 配置

配置文件在 `%LOCALAPPDATA%\Auto7z\Auto7z.json`（便携模式是程序目录下的 `.config\Auto7z\Auto7z.json`）。

格式是**标准 JSON**（RFC 8259）：顶层一个对象，值为原生类型 —— 布尔写 `true` / `false`，
数字写裸值，其余写字符串。UTF-8 无 BOM，缩进两格，键序固定。任何现代 JSON 解析器
（`jq`、Python 的 `json`、JS 的 `JSON.parse`、`System.Text.Json`）都能直接读它。

```json
{
  "Language": "zh-CN",
  "Volume": 2000,
  "Format": "7z",
  "Zstd": true,
  "CompressionLevel": "Normal"
}
```

| 键 | 类型 | 说明 | 默认值 |
|---|---|---|---|
| `Language` | 字符串 | 界面语言：`zh-CN` / `zh-TW` / `en-US` | 按系统语言推断 |
| `Volume` | 数字 | 分卷大小（MB），`0` 表示不分卷 | `2000` |
| `Format` | 字符串 | 压缩格式：`7z` / `zip` / `tar` | `7z` |
| `Password` | 字符串 | 压缩密码 | 空 |
| `UnzipPassword` | 字符串 | 解压密码 | 空 |
| `Zstd` | 布尔 | tar 归档是否用 zstd 压缩 | `true` |
| `GenerateSHA256` | 布尔 | 是否生成校验文件 | `true` |
| `ChecksumAlgorithm` | 字符串 | 校验算法标识：`sha256` / `sha3-256` / `blake3` / `crc32` …（见「校验算法」一节） | `sha256` |
| `AutoSave` | 布尔 | 是否自动保存设置 | `true` |
| `IsSolidMode` | 布尔 | 是否固实压缩 | `false` |
| `IsEncFileName` | 布尔 | 是否加密文件名（仅 7z，且需要密码） | `false` |
| `CompressionLevel` | 字符串 | 压缩等级：`Store` / `Normal` / `Ultra` | `Normal` |
| `OutputPath` | 字符串 | 输出目录，空表示源文件旁边 | 空 |
| `IsTopMost` | 布尔 | 窗口是否置顶 | `false` |
| `RuntimeMode` | 字符串 | 运行模式：`Low` / `Balanced` / `High`，控制线程数与字典大小 | `Balanced` |
| `ErrorLevel` | 字符串 | 日志级别：`Info` / `Warning` / `Error`（隐藏开关，界面上没有对应控件） | `Warning` |
| `OperationMode` | 字符串 | 上次使用的操作模式：`Auto` / `Zip` / `UnZip`（隐藏开关，界面上没有对应控件）。接受枚举名、大小写变体、命令行开关 `-a`/`-z`/`-uz` 与中文「自动」「压缩」「解压」（简繁皆可），认不出一律按 `Auto` | `Auto` |

> `OperationMode` 与 `ErrorLevel` 一样是**持久化键**：它们会被读出、被写出、也会出现在默认配置里，
> 只是界面上没有对应控件。两者的取值解析都走 `ShellCommandService.ParseOperationMode`
> 这一个入口，配置文件与命令行认的是同一套写法。

便携模式**不是配置项**：它由「程序目录旁有没有 `.config` 目录」判定，见上一节。
旧版本留下的 `IsPortable` 键**不再被读取** —— 文件里残留它不会被采信，也不影响使用。
但它也不会被主动删掉：配置写回时只规范化**已知键**，未知键（含 `IsPortable` 这类历史遗留键）
按原文原样保留在文件末尾，顺序不变。这样用户手工加的自定义键同样不会被程序吞掉。

`Format` 只支持 `7z` / `zip` / `tar` 三种输出。gz、bz2、xz、zst、rar 等只用于**识别**（判断某个文件是不是压缩包、决定自动模式下解不解），不能作为输出格式。解压不写死格式，由 7-Zip 按文件头自己认，所以 rar / gz / xz / cab / tar.zst 都能解开。

`Volume` 有三条限制：tar 格式不支持分卷（7-Zip 会生成解不开的 `.tar.001`）；输入总大小不超过分卷大小时不切分；输入为空时不切分（否则会产出一个孤零零的 `.7z.001`）。

`Volume` 的合法取值**只认纯数字**。判定顺序是「先算出最终字节值，再判断这个值是否合法」：
不是纯数字（`abc`、`-5`、`+5`、`1,000`、`5.5`、`0x10`、`1e3`）、超出 `long` 能表示的范围、
以及换算成字节后溢出 `long` 的（例如 `9007199254740992`，乘 `1024*1024` 会溢出成 0）都算非法。
**非法值不阻断任务**：一律按不分卷继续压缩，并在问题日志里写一条 WARNING
（`分卷大小无效（<值>），已按不分卷处理`）。之所以要在乘以 `1024*1024` 之前挡掉上界，
是因为溢出会让「体积没超过分卷就不分卷」这条守卫恒不成立，进而无条件下发 `-v<huge>m`，
7-Zip 会直接报 `Incorrect volume size` 并以退出码 1 结束、零产物。

`0` 与「非法值」是两种不同的情形，产品用三种状态区分：

| 输入 | 状态 | 行为 | 日志 |
|---|---|---|---|
| 未填 / 纯空白 | Disabled | 不分卷 | 不记录（没配置，不是问题） |
| `0` | ExplicitlyOff | 不分卷 | **Info**：`分卷大小设为 0，本次不分卷 —— 0 是「禁用分卷」的合法取值，不是错误` |
| 纯数字且换算后不溢出 | Valid | 按值分卷 | 不记录 |
| 其他（含溢出） | Invalid | 不分卷 | **Warning**：`分卷大小无效（<值>），已按不分卷处理` |

`0` 那条落在 **Info** 级、写进当天的普通日志；其余非 Info 级别都进 `Auto7z_Issue_*.log`。
注意 `LogService.MinLogLevel` 默认是 `Warning`，所以 **Info 默认会被过滤掉** ——
想在日志里看到「填 0」这条痕迹，需要把配置里的 `ErrorLevel` 调成 `Info`。
这是既有的日志阈值设计，不是本次改动引入的。

`RuntimeMode` 与 `CompressionLevel` 是两个独立的旋钮：前者决定 `-mmt` 线程数（低占用 1、均衡取一半核心、高性能取满全部核心），后者决定 `-md` 字典大小（标准 4/16/32 MB、极限 16/32/64 MB，按低/均衡/高排列）。存储等级不下发 `-md`——那一档 7-Zip 用 Copy 方法，本来就没有字典。

配置文件坏了会自动重建，缺键也会补齐；单个键的值非法只回落该键的默认值，不整份作废。
早期版本用过的 `ZipLevel`、`Portable`、`MainText` 等旧键对程序没有影响，既不读也不写，原样保留在文件里。

### 产物目录命名

每任务在输出目录（压缩）或归档所在目录（解压）下开一个独立子目录，名字是三段结构：

```
<源名>_<中段词>_<16 位哈希>
```

- **源名**：压缩侧取本批第一个输入项的名字（文件剥掉扩展名、目录取目录名）；
  解压侧取归档的逻辑名再去扩展名 —— 分卷 `x.7z.001…` 统一落到 `x`。
- **中段词**：**按界面语言本地化**，词存在语言词典的 `FolderTag_Compress` /
  `FolderTag_Extract` 两条键里（zh-CN `压缩文件`/`解压文件`，zh-TW `壓縮檔`/`解壓縮檔`，
  en-US `compressed`/`extracted`），由 `AppState.CurrentLanguage` 决定取哪一套。
  词本身取「压缩」还是「解压」由**这一条任务实际在做什么**决定：自动模式下同一批输入会
  拆成两种任务分别执行，所以它跟着分派结果走，不跟用户选的模式走。
- **哈希尾巴**：时间戳 + 进程内自增序号再 SHA256，取 base64url 前 16 位（96 bit）。
  它只用于唯一性，不掺源名 —— 同一份输入连压两次也会得到不同目录，不会相撞。

名字总长上限 **255 个字符** —— 这不是本程序挑的数字，而是 NTFS / exFAT / ReFS 对
**单个路径组件**的硬限制，超过它 `CreateDirectory` 会直接失败（不是截断）。
源的非法字符（`\ / : * ? " < > |` 与控制字符）替换成下划线，末尾的点与空格去掉；
只有真的顶到 255 才截源名，且截断**不切开代理对**（emoji 与扩展平面汉字占两个码元，
从中间切会留下一个孤立代理，Win32 收到它只会换成 `?`）。清洗后为空时源名段用
`Archive` 顶上。

**识别侧接受所有语言的词，而不只是当前语言。** 崩溃恢复靠名字认出「这是本程序建的产物目录」
（`FileSystemHelper.IsGeneratedFolderName`），如果只认当前语言，用户切一次语言之后，
之前建出来的目录就会认不出来、残留永远清不掉。所以取词按当前语言、识别按全集。

名字只是**第一道闸门**；真正的归属证明是目录里的所有权标记
（`TaskStateService.HasOwnerMarker`），因此把名字本地化不会放宽删除边界。

举例：中文界面下压缩 `我的文件.txt` → `我的文件_压缩文件_3aF7s8R_wBTivPxG`；
英文界面下压缩 `myFile.txt` → `myFile_compressed_…`。

#### 长路径：产品自己要能吃下自己产出的路径

目录名可以长到 255，整条路径就很容易超过 260 —— 这时**必须由产品自己**把这条路走通，
否则它会产出自己打不开的东西。长路径支持要三层同时到位，缺一层的症状都很隐蔽：

| 层 | 在哪 | 不开的后果 |
|---|---|---|
| Win32 长路径感知 | `app.manifest` 的 `longPathAware` + 系统策略 | `7z.exe` 自己写不了长路径的包 |
| .NET Framework 长路径开关 | `App.config` 的 `AppContextSwitchOverrides`（`UseLegacyPathHandling=false`、`BlockLongPaths=false`） | 托管侧 `System.IO` 一律抛 `PathTooLongException` |
| 避开不看开关的 API | `FileSystemHelper.GetDirectoryNameLongPathSafe` | 见下 |

第三层是最难想到的：**`Path.GetDirectoryName` 在 .NET Framework 上根本不看那两个开关**，
它内部走 `Path.NormalizePath`，入参一超过 260 字符就直接抛 `PathTooLongException`。
症状因此非常不对称 —— `7z.exe` 已经把包写出来了，但写校验清单前先算一次父目录就炸，
用户看到「压缩完成」却拿不到 `.sha256`，日志里只有一行 WARNING。
同一件事也曾发生在 `HasReparsePointAncestor` 里：取父目录抛异常 → 被当成「无法确认」
→ 判为不安全 → 产物目录里的 `.auto7z-owner` 永远删不掉。现在它同样改走
`GetDirectoryNameLongPathSafe`，并且**取不到父目录时仍保持 fail-closed**（返回 true）——
「查不清」绝不能被当成「没有重解析点」。

`GetDirectoryNameLongPathSafe` 的绕法是给路径加 `\\?\` 前缀（UNC 用 `\\?\UNC\`）：
带前缀的路径会被 `NormalizePath` **跳过规范化**，于是不再触发长度检查；取完再脱掉前缀。
短路径仍走原生 API，不为了长路径改掉常见情况的行为。

### 校验算法

校验文件的算法由 `ChecksumAlgorithm` 决定，可选值来自 `Services\Hash\HashAlgorithms.cs` 的算法目录
（18 种：MD5、SHA-1/224/256/384/512、SHA-512/224、SHA-512/256、SHA3-224/256/384/512、
BLAKE2s-256、BLAKE2b-256/512、BLAKE3、CRC-32、CRC-64）。

三条契约：

1. **配置里存标识，不存显示名。** 显示名（`SHA-256`）跟语言走，标识（`sha256`）不跟。
   读取时按别名归一化（`SHA-256`、`sha2-256`、`sha256sum` 都归到 `sha256`），认不出回落默认。
2. **文件后缀跟着算法走。** `x.7z` 配 SHA-256 得到 `x.7z.sha256`；换成 SHA3-256 就是 `x.7z.sha3-256`。
   后缀是校验工具辨认算法的唯一线索，写错会被按另一个算法读回去，校验必然对不上。
3. **行格式与 sha256sum 通用**：`<小写十六进制> *<文件名>`，UTF-8 无 BOM。
   文件名以 `*` 开头时前面补一个下划线，避免和引导符混淆。

**一次任务只产出一份清单。** 分卷场景尤其明显：7 个卷各写一份只含一行的文件是没法用的，
校验工具需要的是「一份清单覆盖整套包」。清单名取逻辑名（`big.7z.001…` →
`big.7z.sha256`），不挂在某个分卷上。

校验计算只有一处实现：`Services\Hash\HashingService.cs`。两份实现必然会在某次改动后
悄悄漂移，而哈希算错是静默的。

2.4.0 把原先那层 `SHA256Service` 兼容壳**整体删掉了**（连同它的
`CalculateSHA256ToFile`）：产品侧早就没有调用方，只有运行时探针还按名反射它。
现在探针直接反射 `HashingService`，正式流程一律走
`HashingService.WriteChecksumManifest`（一套分卷产物只写一份清单）。

### `AUTO7Z_DATA_ROOT` 环境变量

设成**绝对路径**时，普通模式的数据目录挂到该路径下（仍叫 `Auto7z`），而不是 `%LOCALAPPDATA%`。
配置、日志、`TaskState.json`、释放出来的 7-Zip 组件全都跟着走。

这是给测试工具用的：测试驱动的是真实程序，默认会写进用户自己那份数据目录。
有了这条改道，测试把所有东西都写进 `%TEMP%` 下的受控目录，用户真实的那份一个字节都不会被碰。
相对路径与非法值一律当未设置处理（相对路径的含义取决于当前工作目录，而工作目录可能在运行期间被改掉）。

便携模式的判定不受这个变量影响：它只看 `程序目录\.config` 是否存在。

> 它不能靠改 `LOCALAPPDATA` 环境变量替代：`Environment.GetFolderPath(SpecialFolder.LocalApplicationData)`
> 走 `SHGetFolderPath`，读的是用户配置文件里的已知文件夹，与环境变量无关（已实测确认）。

## 多语言

界面语言由 `Language` 键决定，切换后立刻生效。

右键菜单的文字也跟着换：主程序把当前语言写到 `HKCU\Software\Auto7z\Language`，组件建菜单时从那儿读。写 HKCU 是因为那是普通用户自己就有权限写的键，界面语言随时会变，不需要提权；组件读不到时还会回退去读配置文件里的 `Language` 元素，再读不到就用英文。

三种语言各有一份词典，在 `Resources\Languages\` 下（`zh-CN.xaml` / `zh-TW.xaml` / `en-US.xaml`），键要一一对应。

## 7-Zip 组件

`Resources\Modules\` 下带着 `7z.dll` 和 `7z.exe`（7-Zip 26.05 ZS v1.5.7 R1，x64），**执行第一个压缩/解压任务时**释放到数据目录（不是启动时—— 所以干净环境下首次启动只生成配置文件，`7-Zip\` 目录是空的）。

释放前会核对大小，跟资源对不上说明文件坏了，会重新释放一遍。

## 代码结构

```
Auto7z_WPF/
├── Auto7z_WPF.csproj           Console 构建 → Auto7z.exe（命令行）
├── Auto7z_WPF.Gui.csproj       GUI 构建 → Auto7zGUI.exe（双击 / 开始菜单 / 右键 / 拖拽）
├── Auto7z_WPF.Watchdog.csproj  看门狗构建 → Auto7zWatchdog.exe（崩溃后自动重跑清理）
├── App.xaml / App.xaml.cs      启动流程：运行方式分流、单实例
├── App.config                  .NET 运行时与程序集绑定重定向
├── app.manifest                清单（执行级别、兼容性）
├── MainWindow.xaml(.cs)        主窗口：拖放、队列、界面交互
├── ProcessWindow.xaml(.cs)     进度窗口（右键菜单 / 拖拽模式用，不出主窗口）
├── MessageWindow.xaml(.cs)     消息提示（无边框窗口）
├── PasswordWindow.xaml(.cs)    密码输入
├── AboutWindow.xaml(.cs)       关于窗口
├── Models/
│   ├── Enums.cs                枚举定义（含 RunMode 运行方式）
│   ├── PendingFile.cs          待处理文件
│   └── ProgressInfo.cs         进度信息
├── Services/
│   ├── AppConfig.cs            配置项
│   ├── AppPaths.cs             数据目录定位（根目录 + 数据目录名）
│   ├── AppState.cs             运行时状态
│   ├── ArchiveFormatMap.cs     格式 ↔ 7-Zip -t 开关、按魔数识别格式
│   ├── ConfigService.cs        配置读写（JSON）
│   ├── JsonConfig.cs           最小 JSON 读写（零 NuGet、零反射）
│   ├── ConsoleAttach.cs        借用父进程(cmd)的控制台，并重建标准流绑定
│   ├── ConsoleTaskRunner.cs    命令行模式的任务执行
│   ├── DataDirectoryMover.cs   数据目录搬迁（复制 → 提交 → 删除源）
│   ├── MigrationGate.cs        搬迁期间的读写隔离闸门（写入方取读锁，搬迁取写锁）
│   ├── MigrationDirectoryLock.cs  搬迁的目标目录独占锁
│   ├── EnumText.cs             枚举与界面文案的多语言文本
│   ├── FileSystemHelper.cs     文件系统辅助
│   ├── LanguageService.cs      语言切换
│   ├── LaunchContext.cs        判定启动方式（拖拽 / 双击 / 命令行）
│   ├── LogService.cs           日志
│   ├── LostWakeupGuard.cs      等待兜底（worker 已结束而唤醒信号丢了时才放开等待）
│   ├── MessageService.cs       弹窗
│   ├── SevenZipService.cs      调 7z.exe 的核心逻辑
│   ├── ShellCommandService.cs  命令行解析
│   ├── ShellMenuTaskRunner.cs  右键菜单 / 拖拽模式的任务执行（无主窗口）
│   ├── ShellRegistrationService.cs  右键菜单注册
│   ├── SingleInstanceService.cs    单实例与任务交接
│   ├── TaskStateService.cs     任务状态持久化与崩溃残留清理
│   ├── TestHooks.cs            测试注入入口（仅 Debug 构建）
│   ├── WatchdogLauncher.cs     启动外部看门狗
│   ├── WatchdogRunner.cs       看门狗进程本体（整份包在 #if WATCHDOG_ENTRY 里）
│   ├── DebugAutoDriver.cs      DEBUG 构建下自动驱动弹窗按钮（仅测试）
│   └── WindowHelper.cs         窗口辅助：拖动、自绘按钮的键盘激活、方向键导航
├── ViewModel/
│   ├── Auto7zViewModel.cs      主视图模型
│   ├── ObservableObject.cs     INotifyPropertyChanged 基类 + ICommand 实现（RelayCommand&lt;T&gt;）
│   └── WindowChromeViewModel.cs  无边框窗口的标题栏（最小化 / 关闭）
├── Properties/
│   ├── AssemblyInfo.cs         程序集信息
│   ├── Resources.resx          资源
│   └── Settings.settings       设置
└── Resources/
    ├── Languages/               三语词典
    ├── Images/                  主题图片
    ├── Modules/                 内置 7z 组件
    └── WindowDirectory/         窗口资源字典
```

`Services/Hash/` 里另有 `HashAlgorithms.cs`（18 种摘要的登记表）、
`HashingService.cs`（唯一的哈希实现入口）与 `Cores/`（每种算法一个
`IHashCore` 实现，共 23 个文件）。**逐文件列出来没有信息量**，
要紧的是那条约束：所有 SHA256 调用都走 `HashingService`，
不要在调用方内联第二份哈希循环（见「几个关键设计」）。

### 几个关键设计

**同一份源码编多个 exe（每个入口一个 PE 子系统）**：
`Auto7z.exe` 是 Console 子系统，命令行专用 —— `cmd` 会等它跑完，
`Y/N` 与密码输入才不会被提示符抢走。代价是双击它时 Windows 会先分配一个控制台窗口。
`Auto7zGUI.exe` 是 GUI 子系统，双击 / 开始菜单 / 右键菜单 / 拖拽都用它，
全程不创建控制台，连一帧闪烁都没有。
PE 子系统这一个字段同时决定「cmd 等不等」与「启动时给不给控制台」，单文件无法兼得，
所以这两个入口要分开编 —— 加上下面的看门狗，一个解决方案一共产出三个 exe。

第三个入口 `Auto7zWatchdog.exe` 走的是**完全相同的办法**：
`Auto7z_WPF.Watchdog.csproj` 同样只 import 主工程，改几个属性（GUI 子系统、
程序集名、`WATCHDOG_ENTRY` 编译常量、图标），编的还是同一份源码。
它是不是独立工程、有没有第二份代码，决定的是「崩溃后该怎么清」这套判据
会不会分叉 —— 答案是不能分叉，所以它必须是同一份源码里的一个类。

分工是硬性的，不是「看父进程猜」：

- `Auto7z.exe` 不带参数时只打印用法并以退出码 2 退出，**不会**拉起主窗口；
- `Auto7zGUI.exe` 带路径（拖拽 / 右键）就是那套小窗口流程，不带路径就是主窗口；
- **带开关参数时，两个入口走的是同一条命令行管道**（`RunConsolePipeline`）。
  图形入口会先 `AttachConsole` 借到父进程的控制台再执行，因此 `-h` / `-r` / `-ur`
  以及拼错的开关在两边表现完全一致：输出落到用户的窗口里，退出码也一样。

最后一条是刻意设计：两个命令行入口共用同一份源码，命令行语义（用法文本、未知开关判定、
退出码契约、密码问答）只有**一处实现**。若让图形入口自己再解释一遍命令行参数，
两边迟早分叉 —— 实测就出现过「`Auto7zGUI.exe -X real.txt` 静默忽略并照常压缩」，
而 `Auto7z.exe -X` 正确报错，同一套参数给出两种结论。

借不到控制台时（双击启动、父进程是 explorer）字面输出会落空，但**退出码依旧正确**，
脚本仍能据此判断成败。

**单实例**：程序只跑一个实例。第二次启动时把文件列表交给已有实例（命名管道），已有实例排队处理。避免多个进程抢同一个 7z 组件。

**三种运行方式**：`RunMode` 枚举区分 `Gui` / `Console` / `ShellMenu`。
三者的差异不只是"有没有界面" —— 信息输出到哪、怎么问用户都不一样，
所以显式区分，不靠"有没有主窗口"去反推。

哪条入口能进哪种模式现在是编译期定死的：`Auto7z.exe` 只走 `Console`，
`Auto7zGUI.exe` 只走 `Gui` 与 `ShellMenu`（`GUI_ENTRY` 编译开关，见 `App.xaml.cs`）。

- `Gui`：双击启动。主窗口在场，进度显示在主窗口提示区，问用户用对话框。
- `Console`：cmd 里敲命令。**借用父 cmd 的控制台**（`ConsoleAttach`），
  进度写控制台，Y/N 和密码也在控制台里输入。
- `ShellMenu`：右键菜单**和拖拽到 exe**。永远不建主窗口，
  进度用 `ProcessWindow` 显示，问用户用小对话框。

**命令行模式不弹界面**：命令行下完全不创建主窗口，做完就退出。
失败时也是往控制台写一行文字，**不弹窗** —— 弹窗会把用户的注意力
从控制台拽走，还会把流程堵住。

**密码框用 TextBox 不是 PasswordBox**：`PasswordBox` 不接受 IME 的组合输入，
中文密码打不进去。压缩包的密码本来就允许中文，能输进去比看不见更重要。
代价是密码在界面上是明文显示的。

**SHA256 计算只有一处实现**：`Services/Hash/HashingService.cs` 是本项目所有 SHA256 调用的唯一入口，
`SevenZipService.GenerateSHA256` 也是转手交给它。
不要在调用方内联第二份哈希循环：缓冲区大小与 `FileShare` 一旦跟这个类不一致，
就是一份谁也测不出来的静默分叉。

`HashingService` 对「读不到的文件」是**跳过而不是整体失败**（批量计算不会因为一个坏文件全废）。
代价是它自己不报错，所以调用方要负责比对条数：少算了就明确提示，别让用户拿到一份
不完整的 `.sha256` 却毫不知情。

`.sha256` 写成 **UTF-8 无 BOM**。GBK 遇到非中文字符集的文件名会乱码丢字，而 BOM 更麻烦 ——
不少校验解析软件会把带 BOM 的首行哈希当成无效内容，用户拿到的文件「看起来有值」却校验不过。

**大目录的大小是延迟统计的**：拖拽/右键进来时，界面线程只做存在性检查
（`PendingFile.CreateLazy`），统计目录字节数这一步移到任务线程上（`PendingFileBatch.EnsureSizes`）。
拖一个几万文件的目录进来，界面不会再冻住。
这个大小只用于分卷判断，晚一点算没有副作用。

**传参走共享内存**：右键菜单选上百个文件时命令行装不下（32767 字符上限），
所以文件列表走命名共享内存，命令行只带一个引用。
程序也靠这个共享内存形式认出"这是右键菜单来的"。
共享内存里存的是以 `\0` 分隔的 UTF-16 路径列表，映射名与事件名形如
`Auto7zShellMap<PID><序号>` / `Auto7zShellEvent<PID><序号>`，命令行只带
`#<映射名>:<字节数>:<事件名>` 这一段引用。

**数据目录分根与数据两层**：根目录普通模式是 `%LOCALAPPDATA%`，
便携模式是程序目录下的 `.config`；数据目录一律叫 `Auto7z`，挂在根目录下面。
目录搬动时按这个结构来，不会留下空壳目录。

**搬移目录的删除有边界校验**：搬移数据要递归删除源目录，
删除前先校验路径 —— 源目录必须位于便携根或 `%LOCALAPPDATA%` 根**之下**、
不等于根本身、目录名必须是 `Auto7z`（见 `Auto7zViewModel.IsSafeToDeleteRecursively`）。
校验不过就不删，宁可搬移失败也不误删别的东西。
这条守卫除了静态检查，还有一个运行时探针直接调用它、
拿真实越界路径（根目录、`C:\Windows`、`..` 逃逸等）验证它真的拦得住 ——
守卫「写了但不生效」也能查出来。

**便携模式由目录判定，且禁用右键菜单**：便携程序在别的电脑上跑，不该在系统里留注册表痕迹。
启动时只认「程序目录旁有没有 `.config` 目录」，不读配置键 —— 见「配置」一节。

便携模式下外壳扩展是**硬性禁用**的，而不只是"切换那一刻注销一次"：

| 入口 | 便携模式下的行为 |
|---|---|
| 启动时 | `UnregisterQuietlyIfPortable()` 尽力撤掉此前可能留下的注册（已提权才动手，不弹 UAC） |
| `-r` 注册 | 直接拒绝并打印原因，绝不写 HKLM |
| `SetLanguage` | 短路返回：此时菜单并未注册，写 HKCU 只会白留一条痕迹 |
| 勾选便携模式 | 迁移成功后注销右键菜单 |

最后一条尤其重要：**"本来就以便携方式启动"的进程不会走切换分支**（`.config` 已经在旁边了），
旧代码在这种情况下完全不管注册表，于是一条指向某个盘符路径的旧注册就一直活着 ——
U 盘拔掉之后资源管理器仍会去加载那个不存在的 dll，这是实打实的越界调用。

**崩溃之后谁来收尾：两层兜底，边界很干净**

程序被强杀（任务管理器「结束进程」/ `taskkill /F`）时，盘上会留下
`job.lock`、`TaskState.json` 与半截产物目录。清理这件事有两层，**互不重叠**：

| 层 | 在哪 | 管哪一段 | 什么时候失效 |
|---|---|---|---|
| 进程内 | `LostWakeupGuard` | 进程还活着，但后台线程结束后**唤醒 UI 的信号丢了**，`PushFrame` 永远不返回 | 进程本身死了就无效（定时器随进程消失） |
| 进程外 | `Auto7zWatchdog.exe` | 进程本身死了，而用户**再也没打开过程序** | 只在任务真有 `job.lock` 时才动手 |

启动恢复（`TaskStateService.CleanupStaleTask`）仍然是主路径 —— 看门狗只是
补上「崩溃之后没人再启动程序」这一个空洞，它自己不判断该删什么。

**`LostWakeupGuard` 的唯一判据是「worker 是否还活着」，不是「过了多久」。**
早先那版是一个从任务开始计时的 10 分钟一次性定时器，到点无条件放开等待，
把「兜底」实现成了「超时就放弃」：等待返回后调用方立刻关窗口，而 worker 仍在压缩 ——
进程在任务中途结束，`MarkTaskFinished` 又把状态写成 done、删掉锁与标记，
于是半套分卷在恢复侧等于「无残留」，永远清不掉。
10 分钟对 100 GB + mx=9 根本不够（实测吞吐约 2.5 MB/s，要 11 小时以上）。
任务跑多久都是它的正常耗时，只有「worker 已结束而唤醒没到」才是故障。

**看门狗是第三个入口，编法与前两个完全同构。**
它不是一个独立工程、也不是第二份源码 —— 它是 `Services/WatchdogRunner.cs`
里一个类，整份文件包在 `#if WATCHDOG_ENTRY` 里，所以它**不存在于**
`Auto7z.exe` 与 `Auto7zGUI.exe` 中（与 `Services/TestHooks.cs` 是同一套规矩）。
入口由 `Auto7z_WPF.Watchdog.csproj` 把 `App.xaml` 从 `ApplicationDefinition`
降级成 `Page` 来实现：WPF 不再自动生成 `Main`，只剩 `WatchdogRunner.Main` 一个。

这一段**不碰任何产品类型**（不用 `AppPaths` / `LogService` / `MigrationGate`，
数据目录与日志目录都由命令行参数传进来）。编译期它们同属一个程序集，
编译器不会拦这条约束，所以由 `behaviorcheck` 的 BC28 静态断言把守。
理由不是洁癖：看门狗的**全部意义**是在「产品已经不正常」时仍然能跑。
一旦它去读 `AppPaths`、或借 `LogService` 写日志，就顺带触发了那些类背后
一整条初始化链（搬迁写入闸、单实例、注册表探测），其中任何一环被上次崩溃
留在不确定状态，看门狗就跟着起不来 —— 而「起不来」恰恰是它唯一不该有的结局。

**看门狗是独立 exe、独立进程。**
它要能在「产品已经崩了」的状态下工作，就不能依赖产品进程里的任何东西
（线程、定时器、Dispatcher 回调都随进程一起消失）。
它与产品的全部契约只有命令行参数和磁盘上的 `job.lock`。

分工是单向的：

```
主程序（MarkTaskStarted 建锁成功之后）
    └─ Process.Start("Auto7zWatchdog.exe", --pid/--start/--data/--launcher)
          ├─ 核对 PID + 进程启动时间（识破 PID 重用）
          ├─ WaitForExit 阻塞等到主进程结束（无超时：11 小时的任务也要等）
          └─ 结束之后看 job.lock：
                ├─ 没有锁       → 正常收工，静默退出
                └─ 有锁且 PID 对得上 → Process.Start("Auto7z.exe -recover")
                                       然后自己也退出（不等待、不复活）
```

**无限递归断在三处，任何一处成立就够**：

1. 看门狗只在 `TaskStateService.MarkTaskStarted` 里启动 —— 恢复实例（`-recover`）
   跑完 `CleanupStaleTask` 就退出，永远走不到那里；
2. 看门狗给恢复实例设 `AUTO7Z_NO_WATCHDOG=1`，`WatchdogLauncher.IsSuppressed` 见到它一律不启动；
3. 看门狗拉起恢复实例之后自己退出，不为恢复实例再起一个看门狗。

恢复实例是最末端的叶子节点：它崩了就崩了，残留仍在盘上，下次正常启动照常清理 ——
与没有看门狗时完全一致，不会更差。

`-recover` 不是给人用的开关（它不在 `-h` 用法里，属于内部开关）。
用户自己双击 `Auto7zWatchdog.exe` 时，它会把同目录的 `Auto7zGUI.exe` 拉起来再退出 ——
它是一个 GUI 子系统的 exe，没有控制台也没有窗口，直接闪退会让用户以为程序坏了。

**仅 DEBUG 的测试便利代码（Release 构建里整段编掉）。** 目前有两处：

| 位置 | Release 中的状态 |
|---|---|
| `Services/TestHooks.cs`（整文件）+ `App.xaml.cs` 调用点 —— `--feed` 注入 | 不编译，类型不存在，命令行不识别 |
| `Auto7zViewModel.SkipShellMenuSync` 属性 + 那处判断 | 属性不存在，判断编掉，永远走正常注册流程 |

加任何测试便利设施前先问：**这条代码会出现在用户的 `Auto7zGUI.exe` 里吗？**
会，就必须包 `#if DEBUG`，或者改成测试侧反射实现。
反射探针（`guardprobe` / `hashprobe` 等）不受影响 —— 它们从测试进程侧
`Assembly.LoadFrom` 产品程序集，产品不需要为测试开任何口子。

## 测试

测试脚本在 `..\testtools\`，用 Python 3 直接跑，输出到控制台。

一键跑（推荐）：

```powershell
cd ..\testtools
python run_all_tests.py       # 全量：构建 → 22 个顶层套件 → 统一清理（推荐）
python run_regress.py         # 一键回归（59 项 / 355 条子断言）
python run_system_test.py     # 一键系统测试（20 项）
python run_bench.py           # 性能基准（不判失败）
```

`run_all_tests.py` 是唯一该用来收尾的入口：它先把 Debug/Release 与外壳扩展
一起构建，再串行跑完全部套件（互不抢单实例与配置），最后统一清理一次。
几个崩溃相关的套件单独跑也行，但**跨套件必须串行** —— 它们共用同一把测试锁。

上面 22 个是**顶层**套件。`crashrecover_test.py`、`ownership_check.py` 这类不在顶层清单里，
而是由 `run_regress.py` 内部再调一层（它的检查器表共 30 个脚本、355 条子断言），
所以它们同样属于全量范围，只是不单独占一个顶层条目。

**用 Debug 构建跑**：`--config Debug` 是默认值。依赖测试钩子的项
（便携模式的 T22、拖拽的 `ui_feed_test.ps1`）在 Release 里会明确跳过 ——
那不是失败，Release 本来就不带测试开关。

单跑某一套件（调试时用，参数见各脚本的 `-h`）：

```powershell
python watchdog_test.py           # 看门狗专项（28 项）
python taskkill_crash_test.py     # 强杀崩溃恢复（24 项）
python crashrecover_test.py       # 崩溃残留清理（14 项）
python watchdog_test.py --quick   # 只跑不涉及崩溃的场景（快）
```

每个脚本都按 `PROJECT / "bin" / "<config>" / "Auto7z.exe"` 定位被测程序，
`--config Release` 换构建、`--app <路径>` 指到别处。

本项目的 `Services/Hash/HashingService.cs` 有专门的运行时探针（`testtools\cs\hashprobe`，
已接进一键回归）：反射直调这个类，**对 18 种算法逐一**比对独立算出的标准摘要
（值、长度、`hash *name` 格式），另验目录递归、坏文件跳过、进度单调与取消响应；
并断言已删除的 `SHA256Service` 与非泛型 `RelayCommand` 都不在程序集里。

**为什么必须逐算法验**：产品支持 md5 / sha1 / sha2 家族 / sha3 家族 / BLAKE2 / BLAKE3 / CRC
共 18 种摘要，只验 SHA-256 的话其余 17 条计算路径一条都没被测到 —— 而哈希算错是**静默**的，
界面上不报错、校验文件照样生成，只有拿去比对才会发现对不上。

## 已知限制

- 命令行模式的合并询问要读控制台输入，管道环境读不到时按「合并」处理
- 命令行模式解压加密包时，密码也在控制台里问；管道环境读不到会当作「用户取消」
- 右键菜单是传统 `IContextMenu` 扩展，Windows 11 上在「显示更多选项」里
- 右键菜单注册要管理员权限，普通用户运行时会弹 UAC
- 密码框是明文显示的（为了支持中文输入，见「几个关键设计」）
- 文件被别的程序独占打开时压缩不会报 0：归档照常产出，但该文件被跳过，退出码给 1 并在控制台说明「未完全成功」
- 未知开关会被拒绝：`Auto7z.exe -X file` 打印「无法识别的选项」与用法，退出码 2，不产出压缩包
  （磁盘上真实存在、名字恰好以 `-` 开头的路径仍会被当成路径处理）
- 未知开关的判定是**白名单**：只有 `-a` / `-z` / `-uz` / `-r` / `-ur` / `-h` 会生效，
  其余形如开关的参数（含 `/x`、`--help`）一律按未知处理并一次性全部报出。
  两个命令行入口行为一致：`Auto7zGUI.exe -X file` 同样以退出码 2 拒绝，不再静默忽略。
  `-recover` 也是白名单成员，但它是内部开关（见「崩溃之后谁来收尾」），
  不出现在 `-h` 用法里，也不承诺跨版本兼容。
- 看门狗只在**任务真的建立了 `job.lock`** 之后才会被启动。所以：
  「程序开着但没在跑任务时被强杀」不会触发任何清理（本来也没有残留要清）；
  `Auto7zWatchdog.exe` 不在程序目录里时功能照常，只是少了「崩溃后自动再启动」这一层。
