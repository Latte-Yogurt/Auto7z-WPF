using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace Auto7z_WPF.Services
{
    /// <summary>部署嵌入组件。任务执行与启动恢复共享路径和同一套健康检查。</summary>
    internal static class SevenZipComponents
    {
        private static readonly string _assemblyName = Assembly.GetExecutingAssembly().GetName().Name;

        // 资源名须与工程中的逻辑路径一致；需要提取却找不到资源时，返回失败并传出异常。
        private const string ExeResourcePath = "Resources/Modules/7z.exe";
        private const string DllResourcePath = "Resources/Modules/7z.dll";

        private static readonly Dictionary<string, long> _resourceLengths = new Dictionary<string, long>();
        private static readonly object _resourceLengthLock = new object();

        internal static string ComponentsDirectory => AppPaths.ComponentsDirectory;

        /// <summary>7z.exe 的绝对路径。</summary>
        internal static string SevenZipExePath => Path.Combine(ComponentsDirectory, "7z.exe");

        /// <summary>7z.dll 的绝对路径。</summary>
        internal static string SevenZipDllPath => Path.Combine(ComponentsDirectory, "7z.dll");

        internal static bool EnsureComponents(out Exception error)
        {
            error = null;
            try
            {
                string directory = ComponentsDirectory;
                Directory.CreateDirectory(directory);
                string exe = SevenZipExePath;
                string dll = SevenZipDllPath;
                ExtractResourceIfMissing(ExeResourcePath, exe);
                ExtractResourceIfMissing(DllResourcePath, dll);
                return File.Exists(exe) && File.Exists(dll);
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
        }

        #region 组件释放与健康检查

        private static void ExtractResourceIfMissing(string resourcePath, string outputPath)
        {
            if (File.Exists(outputPath) && (File.GetAttributes(outputPath) & FileAttributes.ReparsePoint) != 0)
                throw TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_ComponentLink", "组件路径为链接，未使用或替换：{0}", outputPath)), "Err_ComponentLink");
            if (IsComponentUsable(resourcePath, outputPath)) return;

            var resourceStream = GetResourceStream(resourcePath);
            if (resourceStream == null)
            {
                throw TaskErrors.Mark(new FileNotFoundException(EnumText.GetErrorText("Err_ResourceMissing", "资源未找到: {0}", resourcePath)), "Err_ResourceMissing");
            }

            // 先将资源写入本次独占的临时文件。不论复制、探测还是替换失败，都收回它。
            string tempPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool created = false;
            try
            {
                using (resourceStream)
                using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    resourceStream.CopyTo(file);
                    file.Flush(true);
                }

                CommitComponent(tempPath, outputPath);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { File.Delete(tempPath); }
                    catch (Exception ex)
                    {
                        try
                        {
                            new LogService().WriteLog($"组件临时文件清理失败：{ex.GetType().Name} (0x{ex.HResult:X8})",
                                LogService.ErrorLevel.Warning);
                        }
                        catch { /* 诊断失败不能掩盖原始部署异常。 */ }
                    }
                }
            }
        }

        private static void CommitComponent(string tempPath, string outputPath)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(outputPath);
            }
            catch (FileNotFoundException)
            {
                File.Move(tempPath, outputPath);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                File.Move(tempPath, outputPath);
                return;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_ComponentLink", "组件路径为链接，未使用或替换：{0}", outputPath)), "Err_ComponentLink");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_ComponentPathOccupied",
                    "组件位置被同名目录占用，无法写入 {0}。请移走该目录后重试。", outputPath)), "Err_ComponentPathOccupied");
            }

            // 旧组件被占用时不能先删后移。替换失败必须让旧文件原样留在原处。
            try
            {
                File.Replace(tempPath, outputPath, null);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_ComponentReplaceFailed",
                    "无法替换组件 {0}：旧文件已保留。请关闭正在使用它的程序后重试。", outputPath), ex), "Err_ComponentReplaceFailed");
            }
        }

        #endregion

        #region 组件资源流读取

        /// <summary>
        /// 从程序集的 .g.resources 清单里取资源流，未命中或读取失败时返回 null。
        /// </summary>
        private static Stream GetResourceStream(string resourcePath)
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();

                // 不走 pack:// URI：那套解析依赖 WPF 资源系统与 Application 的初始化时序，
                // 在没有 Application 的上下文里会抛异常而不是返回 null，直读清单则任何时机都能用。
                using (Stream listStream = assembly.GetManifestResourceStream(_assemblyName + ".g.resources"))
                {
                    if (listStream == null) return null;

                    using (var reader = new System.Resources.ResourceReader(listStream))
                    {
                        // 先只取键，命中才加载值；遍历 DictionaryEntry 会顺带反序列化无关图片和模块。
                        var entries = reader.GetEnumerator();
                        while (entries.MoveNext())
                        {
                            if (!(entries.Key is string name)) continue;
                            if (!string.Equals(name, resourcePath, StringComparison.OrdinalIgnoreCase)) continue;

                            // 在 using 之内 return 一个 Stream 看起来可疑：外层两个 using 会在
                            // 本方法返回时 Dispose，那个 Stream 是否还能读取决于 ResourceReader 的实现。
                            //
                            // 实测确认可用（当年的一次性探针脚本 streamlife.cs，不在版本库内，未随仓库保留）：ResourceReader 对
                            // .g.resources 里的 Stream 条目返回的是**内存流**，生命周期不依赖
                            // 外层 listStream / reader。实测在 using 之外仍能读到完整的
                            // 557568 字节且首两字节是 PE 的 MZ 头。
                            //
                            // 这条依赖是 .NET Framework 的实现细节，没有文档承诺。所以调用方
                            // ExtractResourceIfMissing 必须**在 using(stream) 内**用完整份数据
                            // （它确实这么做了），不能把 Stream 存起来稍后再读。
                            return entries.Value as Stream;
                        }
                    }
                }
            }
            catch
            {
                return null;
            }

            return null;
        }

        private static bool IsComponentUsable(string resourcePath, string outputPath)
        {
            if (!File.Exists(outputPath)) return false;

            try
            {
                var fileInfo = new FileInfo(outputPath);
                if (fileInfo.Length <= 0) return false;

                long expected = GetEmbeddedResourceLength(resourcePath);
                return expected <= 0 || expected == fileInfo.Length;
            }
            // 探测失败时按可用处理：宁可沿用现有文件，也不要因一次读取异常就反复重写组件。
            //
            // 但这是一个**有意的保守选择**，代价是「无法确认」被当成「可用」：
            // 若组件其实已损坏，后续 7z 调用才会以别的方式失败，现场很难回溯到这里。
            // 仅报告阶段、异常类型和错误码，不传路径或异常原文。
            catch (Exception ex)
            {
                try
                {
                    new LogService().WriteLog($"组件健康检查未完成，按可用处理：{ex.GetType().Name} (0x{ex.HResult:X8})",
                        LogService.ErrorLevel.Warning);
                }
                catch { /* 诊断失败不改变组件可用性判断。 */ }
                return true;
            }
        }

        #endregion

        #region 组件资源长度查询

        private static long GetEmbeddedResourceLength(string resourcePath)
        {
            // 长度按资源缓存；首次并发查询可能重复读取：
            // 嵌入资源在本进程生命周期内不会改变，重复读取 5 MB 资源纯属浪费。
            lock (_resourceLengthLock)
            {
                if (_resourceLengths.TryGetValue(resourcePath, out long cached)) return cached;
            }

            long length = -1;
            try
            {
                using (Stream stream = GetResourceStream(resourcePath))
                {
                    if (stream != null) length = stream.Length;
                }
            }
            catch
            {
                length = -1;
            }

            lock (_resourceLengthLock)
            {
                _resourceLengths[resourcePath] = length;
            }

            return length;
        }
        #endregion
    }
}
