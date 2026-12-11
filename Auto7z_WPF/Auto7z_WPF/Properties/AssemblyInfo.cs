using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;

// 版本号必须是四段 2.1.0.0：AssemblyVersion 只认这种形式，
// 写成 2.1.0 会在编译期报错，而发行说明里那个 v2.1.0 只是显示用的短写法。
[assembly: AssemblyTitle("Auto7z_WPF")]
[assembly: AssemblyDescription("")]
[assembly: AssemblyConfiguration("")]
[assembly: AssemblyCompany("")]
[assembly: AssemblyProduct("Auto7z_WPF")]
[assembly: AssemblyCopyright("Copyright ©  2024 LatteYogurt , All rights reserved.")]
[assembly: AssemblyTrademark("")]
[assembly: AssemblyCulture("")]

// 关掉 ComVisible：本程序集不导出任何 COM 类型，
// 真正被资源管理器加载的是独立的 Auto7zShell.dll。
[assembly: ComVisible(false)]

// ThemeInfo 指向本程序集自己的资源字典，WPF 才能在找不到窗体资源时回收
// 到 UIResource.xaml 里的模板；写成 None 会让侧栏与标题栏退回系统默认外观。
[assembly: ThemeInfo(
    ResourceDictionaryLocation.None,
    ResourceDictionaryLocation.SourceAssembly
)]


// 2.1.1 → 2.2.0：功能性变化（四个 P0 缺陷修复 + 三个 P0 热修 + 便携判定重构 +
// 外壳扩展测试补全）。2.2.0 尚未发布，处在开发者内测阶段，热修直接并入本版，
// 不另立修订号 —— 未发布的版本没有向后兼容包袱，把缺陷记在同一个版本里更清楚。
//
// 2.2.0 → 2.3.0：本轮又把「配置废弃键清理失效」「外壳扩展 HKCU 路径劫持」
// 「目录背景右键永不出现」这几条功能性缺陷修掉，并重写了安装脚本，
// 属于功能变化，按惯例进位到次版本号。
//
// 2.3.0 → 2.3.1：修复「强制结束进程留下分卷残片」（崩溃残留清理），
// 移除无意义的文件夹空白处右键菜单与废弃键清理逻辑，属于功能变化。
//
// 2.3.1 → 2.4.0 / 2.4.0 → 2.5.0：这两版的改动都是「把静默错误变成可见错误」这条主线下的
// 功能性修复，按惯例各进一次次版本号。2.5.0 的内容见 Auto7z_ReleaseFix.md。
//
// 2.5.0 → 2.5.1：本轮只修交互缺陷，没有新增功能 —— Ctrl+S 是把「关窗时才保存」这条已有
// 能力的入口补上（SaveConfig 早就存在、只是按需调不到），回车确认与 Tab 顺序都是修补
// 既有的键盘行为。因此按修复进位到修订号。内容见 Auto7z_ReleaseFix.md。
//
// 2.5.1 → 2.5.2：产物目录名从「纯哈希乱码」改成可读的
// 「<源名>_<压缩文件|解压文件>_<哈希>」。目录仍是每任务独立、仍不与并发任务相撞，
// 只是把「压的是什么/在做什么」写进了名字本身。这属于体验性改进而非功能扩展
// （产物位置、清理逻辑、并发语义都没变），按惯例进位到修订号。
//
// 2.5.2 → 2.5.3：本轮没有功能变化，也没有行为变化 —— 是一次纯工程收口：
// 把产物目录名的中段词接进三语词典之后的收尾补齐（测试侧按名字识别产物目录的
// 判据改为从源码解析常量，不再抄字面量），并统一版本资源。按惯例进位到修订号。
// 内容见 Auto7z_ReleaseFix.md。
//
// 2.5.3 → 2.5.4：两处**产物丢失**修复（都是「压完了却什么都没有」这一族症状）：
//   ① 外壳菜单入口的兜底定时器会在任务中途无条件结束流程 —— 慢任务（大文件/极限档）
//      因此被杀在 10 分钟处，留下半套分卷；含取消语义的误判一并修掉；
//   ② 压缩完成后、生成校验值时取消，会把**已经完整落地的归档**连同清单一起删掉。
// 另新增两个测试工具（超大文件 30~150 GB 稳定性、细粒度全组合矩阵 + 故障注入）。
// 两处修复都改变了「失败/取消时产物如何处置」的行为，按惯例进位到修订号。
// 内容见 Auto7z_ReleaseFix.md。
//
// 2.5.4 → 2.5.5：两条与 2.5.4 同一族的收尾修复，都是「现场有、测试没覆盖到」：
//   ① **准备阶段没有任何反馈。** 大文件在真正开压前要扫体积、建目录、提取组件，
//      这段时间界面停在模式名上、命令行一行不输出，用户以为程序没反应。
//      右键菜单入口恰好「看起来有」，因为那是 ProcessWindow 的 XAML 初始文案，
//      不是进度事件 —— 所以只有会建那个窗口的入口才有这句话。
//      现在 Preparing 成为一个真正的进度阶段，GUI / 命令行 / 进度窗三路一致。
//   ② **崩溃恢复会删掉已经完成的归档。** 强杀落在「压缩已写完、正在算校验值」
//      这个窗口时，归档完整可用，但状态仍是 active、锁还在 —— 恢复侧把它当
//      「半套分卷」整目录删除。v2.5.4 只修了「用户点取消」这条路径，
//      **崩溃这条路径上同一个错误原封不动**。现在删除前先让 7-Zip 判定完整性，
//      并区分「确认残片 / 确认完整 / 查不清」三态，查不清一律保留。
//   另新增 taskkill 强杀测试套件（现场是任务管理器结束进程，与 proc.kill() 不等价，
//   缺的正是这一层覆盖）与 progprep 文案探针。
// 两处都改变了用户可见行为，按惯例进位到修订号。内容见 Auto7z_ReleaseFix.md。
[assembly: AssemblyVersion("2.5.5.0")]
[assembly: AssemblyFileVersion("2.5.5.0")]
[assembly: Guid("F5D3B688-37B2-4259-B9CE-C8B4B0E2E8CD")]
