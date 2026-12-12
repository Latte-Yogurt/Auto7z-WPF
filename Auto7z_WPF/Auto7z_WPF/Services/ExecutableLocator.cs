// 新文件：Services/ExecutableLocator.cs
// 用途：按「程序集名」而不是「文件名」在目录里找 exe，容忍用户改名。
//
// 为什么要它：
//   看门狗定位（WatchdogLauncher）与人工双击重定向（WatchdogRunner）都写死了
//   Auto7zWatchdog.exe / Auto7zGUI.exe / Auto7z.exe。用户一旦改名（例如
//   "Auto7zWatchdog (1).exe"、杀软改名、绿色版解压工具改名），硬编码就找不到，
//   看门狗静默不启动 —— 而那正是它唯一该起作用的场景。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 按 <c>AssemblyName</c> 在目录里找可执行文件，<b>不依赖文件名</b>。
    ///
    /// ## 为什么不能只按文件名
    ///
    /// 三个 exe 的文件名（<c>Auto7z.exe</c> / <c>Auto7zGUI.exe</c> /
    /// <c>Auto7zWatchdog.exe</c>）是<b>约定</b>，不是<b>事实</b>。事实写在
    /// PE 头的程序集名里，由 <c>&lt;AssemblyName&gt;</c> 在编译期钉死，
    /// 改名不会改掉它。
    ///
    /// 用户改名有多种现实来源：解压工具给重名文件加 <c> (1)</c>、
    /// 杀软隔离后放回并改名、用户手工改成 <c>Auto7zWatchdog_bak.exe</c>。
    /// 这些情况下「看门狗还在，只是名字变了」，硬编码会把它当成不存在。
    ///
    /// ## 查找顺序（先精确后宽泛）
    ///
    /// <list type="number">
    /// <item><b>精确名</b>：<c>目录\{assemblyName}.exe</c> 存在就直接用。
    ///   命中即返回，零开销 —— 这是绝大多数正常部署的路径。</item>
    /// <item><b>逐个读 PE 头</b>：同目录其它 <c>*.exe</c>，读它的
    ///   <c>AssemblyName</c>，等于目标就命中。改名、<c> (1)</c> 后缀都能找到。</item>
    /// </list>
    ///
    /// ## 为什么用 <c>AssemblyName</c> 而不是产品名或文件名
    ///
    /// <c>AssemblyName</c> 由 <c>csproj</c> 的 <c>&lt;AssemblyName&gt;</c> 决定，
    /// 三个入口分别是 <c>Auto7z</c> / <c>Auto7zGUI</c> / <c>Auto7zWatchdog</c>，
    /// 与产品名（<c>Auto7z</c>）不同 —— 三个 exe 的产品名一样，靠它分不开。
    /// 文件名则会被改名破坏。
    ///
    /// ## 性能
    ///
    /// 只在<b>精确名未命中</b>时才扫目录，且每个文件只读 PE 头（不加载程序集、
    /// 不 JIT、不执行任何托管代码），一个目录里几十个 exe 的开销可以忽略。
    /// 它只在「建锁成功之后」跑一次，不在热路径上。
    /// </summary>
    public static class ExecutableLocator
    {
        /// <summary>
        /// 在指定目录里找程序集名为 <paramref name="assemblyName"/> 的 exe。
        /// </summary>
        /// <param name="directory">要搜索的目录（通常是程序所在目录）。</param>
        /// <param name="assemblyName">
        /// 目标程序集名，<b>不含扩展名</b>（如 <c>Auto7zWatchdog</c>）。
        /// 精确匹配 <c>FileVersionInfo.ProductName</c> 之外的那个名字 ——
        /// 实际取的是 <c>AssemblyName</c>，见 <see cref="ReadAssemblyName"/>。
        /// </param>
        /// <returns>找到时返回完整路径；找不到、目录不可用或参数非法时返回 <c>null</c>。</returns>
        public static string Find(string directory, string assemblyName)
        {
            if (string.IsNullOrWhiteSpace(directory)) return null;
            if (string.IsNullOrWhiteSpace(assemblyName)) return null;

            try
            {
                if (!Directory.Exists(directory)) return null;

                // 第一步：精确名。正常部署下 99% 走这里，不产生任何额外 IO。
                string exact = Path.Combine(directory, assemblyName + ".exe");
                if (File.Exists(exact)) return exact;

                // 第二步：逐个读 PE 头。只有改名/缺失时才走到。
                string[] candidates = Directory.GetFiles(directory, "*.exe");
                foreach (string candidate in candidates)
                {
                    // 跳过精确名（上面已判过不存在，这里只是防御）。
                    if (string.Equals(Path.GetFileName(candidate),
                                      assemblyName + ".exe",
                                      StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string actual = ReadAssemblyName(candidate);
                    if (actual == null) continue;

                    if (string.Equals(actual, assemblyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception)
            {
                // 目录枚举失败（权限、路径过长、磁盘错误）时返回 null：
                // 调用方必须把「找不到」与「找到但坏了」同样处理成「本次不起看门狗」，
                // 绝不能因此抛出 —— 定位器处在建锁之后的关键路径上。
            }

            return null;
        }

        /// <summary>
        /// 读 exe 的程序集名（<c>AssemblyName</c>），读不到时返回 <c>null</c>。
        ///
        /// ## 为什么不用 <c>Assembly.LoadFrom</c>
        ///
        /// 那会把目标程序集<b>加载进本进程</b>并触发 JIT / 模块初始化，
        /// 副作用不可控（可能弹窗、可能锁文件、可能与已加载的同名程序集冲突）。
        /// 这里只需要一个字符串，<c>FileVersionInfo</c> 读 PE 头就够，
        /// 它不执行目标里的任何代码。
        ///
        /// ## 取的是哪个字段
        ///
        /// <c>FileVersionInfo.ProductName</c> 是「产品名」，三个 exe 都叫
        /// <c>Auto7z</c>，分不开；<c>InternalName</c> 才是程序集名
        /// （MSBuild 把 <c>&lt;AssemblyName&gt;</c> 写进这一栏）。
        /// 因此这里读 <c>InternalName</c>。
        /// </summary>
        /// <param name="path">exe 的完整路径。</param>
        /// <returns>程序集名；文件不是 PE、读不到或没有该字段时返回 <c>null</c>。</returns>
        public static string ReadAssemblyName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                string name = info.InternalName;

                // 非托管 exe（资源管理器里的其它程序）没有 InternalName，
                // 或者它带扩展名（某些编译器会写成 "foo.exe"）—— 统一去掉扩展名再比。
                if (string.IsNullOrWhiteSpace(name)) return null;

                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(0, name.Length - 4);
                }

                return name;
            }
            catch (Exception)
            {
                // 读不到（无权限、文件被占用、不是 PE、损坏）一律当作「不是它」。
                return null;
            }
        }
    }
}
