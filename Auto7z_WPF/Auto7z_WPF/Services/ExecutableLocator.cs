// 新文件：Services/ExecutableLocator.cs
// 用途：按约定文件名优先、版本资源内部名回退的顺序在目录里找 exe，容忍用户改名。
//
// 为什么要它：
//   看门狗定位（WatchdogLauncher）与人工双击重定向（WatchdogRunner）早先都写死了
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
    /// 用目标名在目录里找可执行文件，优先约定文件名，未命中再查版本资源。
    ///
    /// ## 为什么不能只按文件名
    ///
    /// 三个 exe 的文件名（<c>Auto7z.exe</c> / <c>Auto7zGUI.exe</c> /
    /// <c>Auto7zWatchdog.exe</c>）是<b>约定</b>，用户可以改名。
    /// 本项目预期版本资源的内部名去掉末尾 .exe 后对应程序集名，
    /// 单纯改文件名不会改掉该字段。
    ///
    /// 用户改名有多种现实来源：解压工具给重名文件加 <c> (1)</c>、
    /// 杀软隔离后放回并改名、用户手工改成 <c>Auto7zWatchdog_bak.exe</c>。
    /// 这些情况下「看门狗还在，只是名字变了」，硬编码会把它当成不存在。
    ///
    /// ## 查找顺序（先精确后宽泛）
    ///
    /// <list type="number">
    /// <item><b>精确名</b>：<c>目录\{assemblyName}.exe</c> 存在就直接用。
    ///   命中即返回，不枚举目录或读取版本资源。</item>
    /// <item><b>逐个读版本资源</b>：同目录其它 <c>*.exe</c>，读它的
    ///   <c>InternalName</c>，去掉末尾 .exe 后忽略大小写与目标名匹配。</item>
    /// </list>
    ///
    /// ## 为什么回退时用 <c>InternalName</c> 而不是产品名
    ///
    /// <c>AssemblyName</c> 由 <c>csproj</c> 的 <c>&lt;AssemblyName&gt;</c> 决定，
    /// 三个入口分别是 <c>Auto7z</c> / <c>Auto7zGUI</c> / <c>Auto7zWatchdog</c>，
    /// 与产品名（<c>Auto7z_WPF</c>）不同 —— 三个 exe 的产品名一样，靠它分不开。
    /// 文件名则会被改名破坏。
    ///
    /// ## 性能
    ///
    /// 只在<b>精确名未命中</b>时才扫目录，读取文件版本资源（不加载目标程序集、
    /// 不执行目标代码）。
    /// 主程序启动看门狗时会查找；若需补试，也可能再次查找。
    /// </summary>
    public static class ExecutableLocator
    {
        /// <summary>
        /// 按 <paramref name="assemblyName"/> 查找约定文件名，未命中再匹配内部名。
        /// </summary>
        /// <param name="directory">要搜索的目录（通常是程序所在目录）。</param>
        /// <param name="assemblyName">
        /// 目标程序集名，<b>不含扩展名</b>（如 <c>Auto7zWatchdog</c>）。
        /// 回退时不比对 <c>FileVersionInfo.ProductName</c>，
        /// 而是取版本资源的 <c>InternalName</c>，见 <see cref="ReadAssemblyName"/>。
        /// </param>
        /// <returns>返回命中路径；要获得绝对路径请传入绝对目录。未找到或查找失败时返回 <c>null</c>。</returns>
        public static string Find(string directory, string assemblyName)
        {
            if (string.IsNullOrWhiteSpace(directory)) return null;
            if (string.IsNullOrWhiteSpace(assemblyName)) return null;

            try
            {
                if (!Directory.Exists(directory)) return null;

                // 第一步：精确名。命中时不枚举目录或读取版本资源。
                string exact = Path.Combine(directory, assemblyName + ".exe");
                if (File.Exists(exact)) return exact;

                // 第二步：精确名未命中时逐个读版本资源。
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
                // 查找失败不应抛出到启动流程。
                // 精确名存在时会直接返回，能否启动由调用方另行处理。
            }

            return null;
        }

        /// <summary>
        /// 读 exe 版本资源中的内部名，去掉末尾 .exe，读不到时返回 <c>null</c>。
        ///
        /// ## 为什么不用 <c>Assembly.LoadFrom</c>
        ///
        /// 那会把目标程序集<b>加载进本进程</b>，
        /// 可能带来锁文件或与已加载的同名程序集冲突等副作用。
        /// 这里只需要一个字符串，<c>FileVersionInfo</c> 读版本资源就够，
        /// 它不执行目标里的任何代码。
        ///
        /// ## 取的是哪个字段
        ///
        /// <c>FileVersionInfo.ProductName</c> 是「产品名」，三个 exe 都叫
        /// <c>Auto7z_WPF</c>，分不开；本项目预期 <c>InternalName</c>
        /// 去掉末尾 .exe 后对应目标程序集名。
        /// 这里只读版本信息，不核对 CLR 程序集清单。
        /// </summary>
        /// <param name="path">exe 的路径。</param>
        /// <returns>去掉末尾 .exe 的内部名；读不到或字段为空白时返回 <c>null</c>。</returns>
        public static string ReadAssemblyName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                string name = info.InternalName;

                // 不区分托管与非托管程序；版本资源缺少 InternalName 时跳过，
                // 有值时只去掉末尾的 .exe（忽略大小写）。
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
