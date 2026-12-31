using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 右键菜单的注册与注销入口，由 Auto7zShell.dll 在同一次授权中核验入口和登记归属。
    /// </summary>
    public static class ShellRegistrationService
    {
        #region 常量与导出函数签名
        private const string ShellDllName = "Auto7zShell.dll";
        // 与 ShellExtension.cpp 里的 kClassId / kHandlerKeyName 必须保持一致：
        // 这里是「只读检查残留」用的，改了 C++ 侧而忘了改这里，判定就会失真。
        private const string ShellClsid = "{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}";
        private const string ShellHandlerName = "Auto7z";

        private const string InstallName = "DllInstall";
        // -ur 是用户明确要求撤销产品登记，不要求来自同一目录。绝不用于便携模式切换/启动。
        private const string ProductRemoval = "Auto7z.UnregisterProduct";

        private const string RegSvr32Name = "regsvr32.exe";
        private const int RegistrationTimeoutMs = 60000;
        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_IDLIST = 0x0000;

        private const string SetLanguageName = "DllSetLanguage";


        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int InstallDelegate([MarshalAs(UnmanagedType.Bool)] bool install,
            [MarshalAs(UnmanagedType.LPWStr)] string command);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetPathDelegate([MarshalAs(UnmanagedType.LPWStr)] string path);

        #endregion

        #region 注册与注销入口
        /// <summary>
        /// 便携模式下禁止注册右键菜单。
        ///
        /// 外壳扩展是进程内的 COM 组件，注册写在 HKLM、指向一个绝对路径的 dll。
        /// 便携程序的全部意义是「拷走就能用、不在系统里留痕」，一旦注册：
        /// 注册表就钉住了某台机器上的某个盘符路径，U 盘拔掉之后资源管理器
        /// 仍会去加载那个不存在的 dll —— 这是实打实的越界调用。
        /// 所以便携模式下一律不注册，也不改语言键。
        /// </summary>
        public static bool IsBlockedByPortableMode => AppPaths.IsPortable;

        /// <summary>登记右键菜单，未提权时自行拉起提权进程。</summary>
        /// <returns>注册是否成功。</returns>
        public static bool RegisterWithElevation()
        {
            if (IsBlockedByPortableMode)
            {
                WritePortableBlocked();
                return false;
            }

            string dllPath = GetShellDllPath();
            if (dllPath == null)
            {
                WriteShellDllMissing();
                return false;
            }

            return ChangeRegistration(dllPath, true, false);
        }

        /// <summary>切换便携模式只撤自己的登记；不使用产品级卸载。</summary>
        public static bool UnregisterWithElevation() => Unregister(false);

        /// <summary>只供显式 -ur 使用；仍由 DLL 检查产品键、值和挂载点。</summary>
        internal static bool UnregisterProductWithElevation() => Unregister(true);

        private static bool Unregister(bool product)
        {
            string dllPath = GetShellDllPath();
            // 缺 DLL 不能执行注销；只有确认没有任何残留时才能报告成功。
            return dllPath == null ? !HasRegistryResidue() : ChangeRegistration(dllPath, false, product);
        }

        private static bool ChangeRegistration(string dllPath, bool install, bool product)
        {
            string command = product ? ProductRemoval : GetMainExePath(dllPath);
            if (command == null) return false;
            bool ok;
            if (IsAdministrator())
            {
                int hr = Invoke(dllPath, InstallName, command, install);
                if (!install && hr == 1) return true; // S_FALSE：已无登记
                ok = hr == 0;
            }
            else ok = RunElevated(dllPath, install, command);
            if (ok) NotifyShellChanged();
            return ok;
        }

        /// <summary>
        /// 便携模式启动时调用：把此前可能注册过的右键菜单撤掉。
        ///
        /// 与切换模式时的注销分开，是因为「本来就是便携启动」的进程不会走切换分支 ——
        /// .config 已经在旁边了，启动即便携，之前那次注册就一直留在注册表里，
        /// 指向一个随时会被拷走的 dll。这里不弹 UAC、失败也不打扰用户：
        /// 清理是尽力而为的收尾，不该阻断便携模式本身的使用。
        /// </summary>
        public static void UnregisterQuietlyIfPortable()
        {
            if (!AppPaths.IsPortable) return;

            if (!IsAdministrator()) return; // 不弹 UAC
            try
            {
                string dllPath = GetShellDllPath();
                if (dllPath == null) return;
                string exe = GetMainExePath(dllPath);
                // 不回退到旧 DLL 的全局注销，也不在检查后另调一次删路径接口。
                int hr = exe == null ? -1 : Invoke(dllPath, InstallName, exe, false);
                if (hr == 0) NotifyShellChanged();
                else if (hr != 1) LogCleanupSkipped(); // S_FALSE：无须清理
            }
            catch (Exception)
            {
                LogCleanupSkipped();
            }
        }

        private static void LogCleanupSkipped()
        {
            try
            {
                new LogService().WriteLog("未能确认本副本的完整右键菜单登记或安全撤销，已跳过自动清理。",
                    LogService.ErrorLevel.Warning);
            }
            catch (Exception)
            {
                /* 日志故障也不能阻断启动；不记录路径、注册表数据或异常正文。 */
            }
        }

        #endregion

        #region 提权执行

        private static bool RunElevated(string dllPath, bool install, string command)
        {
            try
            {
                string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                if (string.IsNullOrEmpty(system)) return false;
                string tool = Path.Combine(system, RegSvr32Name);
                if (!File.Exists(tool)) return false;

                // /n 只执行 DllInstall；旧组件没有此导出时明确失败，不得先运行无参注册/注销。
                // 参数为已验证的绝对文件路径或固定卸载标识，不经 cmd、环境变量或可写中间文件。
                string options = (install ? "/n " : "/n /u ") + "/i:\"" + command + "\" ";
                var startInfo = new ProcessStartInfo(tool, options + "\"" + dllPath + "\"")
                {
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using (Process process = Process.Start(startInfo))
                {
                    if (process == null) return false;
                    if (!process.WaitForExit(RegistrationTimeoutMs))
                    {
                        WriteRegistrationTimeout();
                        return false;
                    }
                    return process.ExitCode == 0;
                }
            }
            catch (Exception)
            {
                return false;
            } // 包括用户拒绝 UAC
        }

        /// <summary>把界面语言写进注册表，右键菜单据此显示对应语言的文字。</summary>
        /// <param name="language">语言代码，例如 zh-CN。</param>
        public static void SetLanguage(string language)
        {
            if (string.IsNullOrWhiteSpace(language)) return;

            // 便携模式下连这一步也要挡掉：写 HKCU 虽不需要提权，但那是「在系统里留痕」，
            // 与便携模式的承诺相违背；禁止新写入不代表此前的登记已被撤净。
            if (IsBlockedByPortableMode) return;

            string dllPath = GetShellDllPath();
            if (dllPath == null) return;

            // **返回值必须检查。**（D2-101 / D2-211）
            //
            // `Invoke` 在 `LoadLibrary` 失败、`GetProcAddress` 失败、委托调用抛异常
            // 三种情形下都返回 -1。漏检的后果是：界面语言**已经切换**
            // （`ApplyLanguage` 先调 `SwitchLanguage` 再调本方法），而
            // `DllSetLanguage` 写 HKCU 失败 → 右键菜单仍按**旧语言**取字符串资源 ——
            // **界面与右键菜单语言不一致，且日志里一个字都没有**。
            if (Invoke(dllPath, SetLanguageName, language) != 0)
            {
                new LogService().WriteLog(
                    "右键菜单语言写入注册表失败（DllSetLanguage 返回非 0）；"
                    + "界面语言已切换，但右键菜单仍显示旧语言",
                    LogService.ErrorLevel.Warning);
            }
        }

        #endregion

        #region 控制台输出
        /// <summary>向控制台打印命令行用法，语言依次尝试主配置、备份和系统语言。</summary>
        public static void WriteUsage()
        {
            // 与注册结果共用不依赖窗口的词典加载路径。XML 的换行统一还原为平台换行。
            string usage = GetConsoleText("Console_Usage", "Auto7z.exe [-a|-z|-uz|-r|-ur|-h] [path...]");
            Console.WriteLine(usage.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
        }

        #endregion

        #region 结果与提示输出
        /// <summary>打印注册或注销的结果，资源缺失时退回内置中文。</summary>
        /// <param name="success">操作是否成功。</param>
        /// <param name="registering">true 表示本次是注册，false 表示注销。</param>
        public static void WriteRegistrationResult(bool success, bool registering)
        {
            string key;
            string fallback;
            if (registering)
            {
                key = success ? "Console_RegisterOk" : "Console_RegisterFailed";
                fallback = success ? "右键菜单注册成功" : "右键菜单注册失败";
            }
            else
            {
                key = success ? "Console_UnregisterOk" : "Console_UnregisterFailed";
                fallback = success ? "右键菜单已注销" : "右键菜单注销失败";
            }

            Console.WriteLine(GetConsoleText(key, fallback));
        }

        private static void WriteRegistrationTimeout()
        {
            string message = GetConsoleText("Console_RegistrationTimeout", "等待右键菜单登记操作超时，最终状态未知。");
            new LogService().WriteLog(message, LogService.ErrorLevel.Error);
            Console.WriteLine(message);
        }

        /// <summary>缺少 Auto7zShell.dll 时的统一提示。</summary>
        public static void WriteShellDllMissing()
        {
            Console.WriteLine(GetConsoleText("Console_ShellDllMissing",
                "找不到 " + ShellDllName + "，无法注册"));
        }

        /// <summary>便携模式下拒绝注册右键菜单的提示。</summary>
        public static void WritePortableBlocked()
        {
            Console.WriteLine(GetConsoleText("Console_PortableNoShellMenu",
                "便携模式下不注册右键菜单：拷走即可使用，程序不在系统里留痕"));
        }

        internal static string GetConsoleText(string key, string fallback)
        {
            // 没有 Application 就没有资源合并，这里按语言代码直接加载对应的 ResourceDictionary。
            string language = ResolveConsoleLanguage();
            try
            {
                var dictionary = new LanguageService().LoadLanguageDictionary(language);

                var text = dictionary[key] as string;
                if (!string.IsNullOrEmpty(text)) return text;
            }
            catch
            {
                // 词典取不到时使用调用方提供的备用文本，避免控制台输出缺失。
            }

            return fallback;
        }

        private static string ResolveConsoleLanguage()
        {
            // 主配置与 `.bak` 都试：主配置损坏时控制台仍应沿用上一次生效的语言，
            // 而不是一律退回系统语言。这与 ConfigService 读侧「解析失败回退备份」的
            // 口径一致（见 ConfigService.BackupPath 的注释）。
            string language = TryReadLanguageFromFile(AppPaths.ConfigFilePath);
            if (LanguageService.IsSupported(language)) return language;

            language = TryReadLanguageFromFile(AppPaths.ConfigFilePath + ".bak");
            if (LanguageService.IsSupported(language)) return language;

            return LanguageService.ResolveSystemLanguage();
        }

        /// <summary>
        /// 从指定的配置文件里读出 <c>Language</c> 键；文件不存在、读不出或格式不对时返回 null。
        ///
        /// 控制台用法也可能由 WPF 启动入口输出；这里不依赖 Application 的合并词典，
        /// 这里只把文件读出来取一个键。
        /// </summary>
        /// <param name="path">配置文件路径（主配置或 .bak 备份）。</param>
        /// <returns>语言代码；取不到时返回 null。</returns>
        private static string TryReadLanguageFromFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;

                Dictionary<string, string> values;
                using (var input = File.OpenRead(path)) values = JsonConfig.Parse(JsonConfig.ReadText(input));
                return values != null && values.TryGetValue("Language", out string raw) ? LanguageService.Normalize(raw) : null;
            }
            catch
            {
                // 配置损坏时返回 null，由调用方继续尝试备份或退回系统语言。
                return null;
            }
        }
        #endregion

        #region DLL 调用与系统交互
        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 检查 HKLM 里是否还残留 Auto7z 的右键菜单注册项。
        ///
        /// 只读检测，不需要管理员权限。用于「dll 缺失、无法自行注销」时如实判断结果，
        /// 避免把「没清理掉」报成「已注销」。
        /// </summary>
        private static bool HasRegistryResidue()
        {
            string[] keys =
            {
                @"Software\Classes\CLSID\" + ShellClsid,
                @"Software\Classes\*\shellex\ContextMenuHandlers\" + ShellHandlerName,
                @"Software\Classes\Directory\shellex\ContextMenuHandlers\" + ShellHandlerName,
                @"Software\Classes\Folder\shellex\ContextMenuHandlers\" + ShellHandlerName
            };

            foreach (string key in keys)
            {
                try
                {
                    using (var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                        Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                    using (var sub = baseKey.OpenSubKey(key))
                    {
                        if (sub != null) return true;
                    }
                }
                catch
                {
                    // 读取失败当作「无法确认」→ 保守认为有残留，宁可让用户手动确认。
                    return true;
                }
            }

            // Approved 是共享键，只检查本扩展的值名，不依赖值类型或内容。
            try
            {
                using (var root = Microsoft.Win32.RegistryKey.OpenBaseKey(
                    Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
                using (var approved = root.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved"))
                {
                    return approved != null && Array.Exists(approved.GetValueNames(),
                        n => string.Equals(n, ShellClsid, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch
            {
                return true;
            }
        }

        private static string GetShellDllPath()
        {
            string directory = Path.GetDirectoryName(typeof(ShellRegistrationService).Assembly.Location);
            if (string.IsNullOrEmpty(directory)) return null;

            string path = Path.Combine(directory, ShellDllName);
            return File.Exists(path) ? path : null;
        }

        private static string GetMainExePath(string dllPath)
        {
            try
            {
                var assembly = typeof(ShellRegistrationService).Assembly;
                if (assembly != System.Reflection.Assembly.GetEntryAssembly()) return null;
                string name = assembly.GetName().Name;
                if (name != "Auto7z" && name != "Auto7zGUI") return null;
                string path = assembly.Location;
                if (string.IsNullOrEmpty(path) || path.IndexOf('"') >= 0 || !Path.IsPathRooted(path)
                    || Path.GetFullPath(path) != path || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || Path.Combine(Path.GetDirectoryName(path), ShellDllName) != dllPath
                    || !File.Exists(path) || !File.Exists(dllPath)
                    || ((File.GetAttributes(path) | File.GetAttributes(dllPath)) & FileAttributes.ReparsePoint) != 0)
                    return null;
                return path; // 允许改名；DLL 在有权限的执行端再次检查文件身份、路径和产品信息。
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int Invoke(string dllPath, string functionName, string argument, bool install = false)
        {
            // 不以 P/Invoke 静态声明这些导出函数，而在这里运行时取地址：
            // 注册、注销和设置菜单语言时按需加载 Auto7zShell.dll，避免加载期硬依赖。
            IntPtr module = LoadLibrary(dllPath);
            if (module == IntPtr.Zero) return -1;

            try
            {
                IntPtr function = GetProcAddress(module, functionName);
                if (function == IntPtr.Zero) return -1;

                if (functionName == InstallName)
                {
                    var entry = (InstallDelegate)Marshal.GetDelegateForFunctionPointer(
                        function, typeof(InstallDelegate));
                    return entry(install, argument);
                }

                var entryWithArg = (SetPathDelegate)Marshal.GetDelegateForFunctionPointer(
                    function, typeof(SetPathDelegate));
                return entryWithArg(argument);
            }
            catch (Exception)
            {
                return -1;
            }
            finally
            {
                FreeLibrary(module);
            }
        }

        private static void NotifyShellChanged()
        {
            try
            {
                // 只写注册表不会让已经开着的资源管理器重新枚举处理程序，
                // 不广播的话用户得重启 explorer.exe 才能看见菜单。
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, null, IntPtr.Zero);
            }
            catch (Exception)
            {
                // 通知失败不影响注册结果
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string fileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr module);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string procedureName);
        #endregion
    }
}
