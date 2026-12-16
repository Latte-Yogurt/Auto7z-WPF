using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 右键菜单的注册与注销入口，实际注册动作由 Auto7zShell.dll 里的 DllRegisterServer 完成。
    /// </summary>
    public static class ShellRegistrationService
    {
        #region 常量与导出函数签名
        private const string ShellDllName = "Auto7zShell.dll";
        // 与 ShellExtension.cpp 里的 kClassId / kHandlerKeyName 必须保持一致：
        // 这里是「只读检查残留」用的，改了 C++ 侧而忘了改这里，判定就会失真。
        private const string ShellClsid = "{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}";
        private const string ShellHandlerName = "Auto7z";

        private const string SetMainExePathName = "DllSetMainExePath";
        private const string RemoveMainExePathName = "DllRemoveMainExePath";
        private const string RegisterServerName = "DllRegisterServer";
        private const string UnregisterServerName = "DllUnregisterServer";

        private const string RegSvr32Name = "regsvr32.exe";

        private const string SetLanguageName = "DllSetLanguage";


        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int RegisterDelegate();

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

            if (IsAdministrator())
            {
                bool ok = RegisterNow(dllPath);
                if (ok) NotifyShellChanged();
                return ok;
            }

            // 未提权时在本进程内调用只是白跑一趟：DllRegisterServer 里写 HKLM 的每一步都会被拒，
            // 但它照样返回 S_OK，看起来像注册成功。所以必须换成提权进程执行。
            bool registered = RunElevated(dllPath, true);
            if (registered) NotifyShellChanged();
            return registered;
        }

        /// <summary>撤销右键菜单；dll 缺失时按 HKLM 的实际残留如实判定，不谎报成功。</summary>
        /// <returns>注销是否成功。</returns>
        public static bool UnregisterWithElevation()
        {
            string dllPath = GetShellDllPath();
            if (dllPath == null)
            {
                // 没有 dll 就无法调 DllUnregisterServer 逐项清理注册表。
                // 但不能因此谎报成功：dll 缺失只说明这次没法清理，不代表注册表里没有旧记录。
                // 用户删了 dll、或从不含 dll 的构建里执行 -ur 时，注册项会继续指向一个
                // 不存在的文件，资源管理器每次加载右键菜单都要尝试加载它并失败。
                // 所以按 HKLM 的实际残留如实上报。
                return !HasRegistryResidue();
            }

            if (IsAdministrator())
            {
                bool ok = UnregisterNow(dllPath);
                NotifyShellChanged();
                return ok;
            }

            bool unregistered = RunElevated(dllPath, false);
            NotifyShellChanged();
            return unregistered;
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

            string dllPath = GetShellDllPath();
            if (dllPath == null) return;

            // 进程内注销只在已提权时才有意义（写 HKLM 需要管理员）；没提权就跳过，
            // 便携程序不该为了清一次陈旧注册而弹 UAC。
            if (!IsAdministrator()) return;

            try
            {
                if (!UnregisterNow(dllPath))
                {
                    new LogService().WriteLog(
                        "便携模式启动时自动注销右键菜单失败：注册表里可能仍留有指向本程序目录的旧登记项",
                        LogService.ErrorLevel.Warning);
                }
                NotifyShellChanged();
            }
            catch (Exception ex)
            {
                // 清理失败不影响便携模式本身：程序照常可用，只是注册表可能留有一条旧记录。
                // 但必须留痕 —— 早先这里静默吞掉，注册表残留没人知道。
                new LogService().WriteLog(
                    "便携模式启动时自动注销右键菜单异常：" + ex.Message
                    + "；注册表里可能仍留有旧登记项",
                    LogService.ErrorLevel.Warning);
            }
        }

        #endregion

        #region 提权执行

        private static bool RunElevated(string dllPath, bool register)
        {
            try
            {
                string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string tool = Path.Combine(system, RegSvr32Name);
                if (!File.Exists(tool)) return false;

                // 不加 /s：静默模式下 regsvr32 只弹一个不落痕迹的结果框、且不回传
                // DllUnregisterServer 的真实返回值 —— 实测即使一项注册表都没删掉，进程仍以 0 退出。
                // 于是「注销失败」被当成「已注销」，而注册表实际上原封不动。
                // 去掉 /s 后 ExitCode 才反映真实结果（失败时非 0），成功与否由调用方据此判断。
                string options = register ? string.Empty : "/u ";
                ProcessStartInfo startInfo = new ProcessStartInfo(tool, options + "\"" + dllPath + "\"")
                {
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using (Process process = Process.Start(startInfo))
                {
                    if (process == null) return false;
                    // 超时不等于失败：用户可能正在 UAC 提示上停留，regsvr32 还没拿到结果。
                    // 但必须先把进程收掉再返回，否则下面读 ExitCode 会抛异常，
                    // 而那个异常会被外层 catch 吞成「注册失败」，真实原因反而看不到。
                    if (!process.WaitForExit(60000))
                    {
                        try { process.Kill(); } catch { /* 有意忽略：进程可能恰好在超时这一刻自己退出 */ }
                        return false;
                    }

                    return process.ExitCode == 0;
                }
            }
            catch (Exception)
            {
                // 用户在 UAC 提示上点了取消会抛 Win32Exception，这里按注册失败上报即可。
                return false;
            }
        }

        /// <summary>把界面语言写进注册表，右键菜单据此显示对应语言的文字。</summary>
        /// <param name="language">语言代码，例如 zh-CN。</param>
        public static void SetLanguage(string language)
        {
            if (string.IsNullOrWhiteSpace(language)) return;

            // 便携模式下连这一步也要挡掉：写 HKCU 虽不需要提权，但那是「在系统里留痕」，
            // 与便携模式的承诺相违背；而且此时右键菜单并未注册，写了也没人读。
            if (IsBlockedByPortableMode) return;

            string dllPath = GetShellDllPath();
            if (dllPath == null) return;

            // **返回值必须检查。**（D2-101 / D2-211）
            //
            // 这是本类 6 个 `Invoke` 调用点里最后一个没被检查的 —— 其余 5 处
            // （RegisterNow 的预注销与注册、WriteMainExePath、UnregisterNow 的
            // 注销与清理主程序路径）上一轮都补上了返回值检查，只有这里漏了。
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

        #region 注册动作分解

        private static bool RegisterNow(string dllPath)
        {
            // 先注销一遍：旧版本可能残留着指向别处路径的 CLSID 与 Approved 项，
            // 直接覆盖只会让没人引用的旧键一直留着。
            // 预注销失败不阻断注册，但必须留痕 —— 否则残留的旧键没人知道。
            if (Invoke(dllPath, UnregisterServerName) != 0)
            {
                new LogService().WriteLog(
                    "注册前预注销未成功，旧 CLSID/Approved 项可能残留；继续注册",
                    LogService.ErrorLevel.Warning);
            }
            // 返回值必须检查：DllRegisterServer 逐项写注册表，任何一项被拒都返回失败但不抛异常，
            // 漏检就会把「一条都没写进去」当成注册成功。
            if (Invoke(dllPath, RegisterServerName) != 0) return false;

            if (!WriteMainExePath(dllPath))
            {
                // 主程序路径写不进去时外壳扩展只能退回「dll 同目录」猜测；
                // 注册仍算成功（菜单可用），但程序被改名/挪位后菜单可能启动失败。
                new LogService().WriteLog(
                    "右键菜单已注册，但主程序路径登记失败（DllSetMainExePath 返回非 0）；"
                    + "外壳扩展将退回按 dll 同目录查找主程序",
                    LogService.ErrorLevel.Warning);
            }
            return true;
        }

        private static bool WriteMainExePath(string dllPath)
        {
            string exePath = GetMainExePath();
            if (exePath == null) return true;
            return Invoke(dllPath, SetMainExePathName, exePath) == 0;
        }

        private static bool UnregisterNow(string dllPath)
        {
            // 注销必须检查 DllUnregisterServer 的返回值：它逐项删除注册表，任何一项删不掉
            // 都会返回失败（SELFREG_E_CLASS），漏检就会把「没注销干净」当成注销成功。
            if (Invoke(dllPath, UnregisterServerName) != 0) return false;
            if (Invoke(dllPath, RemoveMainExePathName) != 0)
            {
                new LogService().WriteLog(
                    "右键菜单已注销，但清理主程序路径登记失败（DllRemoveMainExePath 返回非 0）；"
                    + "注册表里可能仍留有 MainExePath",
                    LogService.ErrorLevel.Warning);
            }
            return true;
        }
        #endregion

        #region 控制台输出
        /// <summary>向控制台打印命令行用法，语言取自配置文件。</summary>
        public static void WriteUsage()
        {
            Console.WriteLine(BuildUsage(ResolveConsoleLanguage()));
        }

        private static string BuildUsage(string language)
        {
            // 控制台模式不使用 Application 对象，EnumText 的缓存和资源查找都靠不住，
            // 所以三套用法文案直接内联在代码里。
            if (string.Equals(language, "zh-CN", StringComparison.OrdinalIgnoreCase))
            {
                return string.Join(Environment.NewLine, new[]
                {
                    "Auto7z 命令行用法:",
                    "",
                    "  Auto7z.exe [选项] [文件或目录...]",
                    "",
                    "选项:",
                    "  -a            自动模式, 压缩包解压、其余文件压缩 (默认)",
                    "  -z            压缩模式",
                    "  -uz           解压模式",
                    "  -r            注册右键菜单 (需要管理员权限)",
                    "  -ur           注销右键菜单 (需要管理员权限)",
                    "  -h            显示本说明",
                    "",
                    "说明:",
                    "  不带选项直接给路径时, 按自动模式处理。",
                    "  命令行开关不区分大小写（-H 与 -h 等价）。",
                    "  命令行模式不弹界面, 进度输出到控制台, 任务做完进程自动退出。"
                });
            }

            if (string.Equals(language, "zh-TW", StringComparison.OrdinalIgnoreCase))
            {
                return string.Join(Environment.NewLine, new[]
                {
                    "Auto7z 命令列用法:",
                    "",
                    "  Auto7z.exe [選項] [檔案或目錄...]",
                    "",
                    "選項:",
                    "  -a            自動模式, 壓縮檔解壓、其餘檔案壓縮 (預設)",
                    "  -z            壓縮模式",
                    "  -uz           解壓模式",
                    "  -r            註冊右鍵選單 (需要系統管理員權限)",
                    "  -ur           取消註冊右鍵選單 (需要系統管理員權限)",
                    "  -h            顯示本說明",
                    "",
                    "說明:",
                    "  不帶選項直接給路徑時, 按自動模式處理。",
                    "  命令列開關不區分大小寫（-H 與 -h 等價）。",
                    "  命令列模式不彈介面, 進度輸出到主控台, 工作做完程式自動結束。"
                });
            }

            return string.Join(Environment.NewLine, new[]
            {
                "Auto7z command line usage:",
                "",
                "  Auto7z.exe [options] [files or folders...]",
                "",
                "Options:",
                "  -a            automatic mode: unpack archives, compress the rest (default)",
                "  -z            compress",
                "  -uz           unpack",
                "  -r            register the Explorer context menu (needs administrator)",
                "  -ur           unregister the Explorer context menu (needs administrator)",
                "  -h            show this help",
                "",
                "Notes:",
                "  With no option, the given paths are handled in automatic mode.",
                "  Switches are case-insensitive (-H is the same as -h).",
                "  Command line mode opens no window: progress goes to the console and the process exits when the task is done."
            });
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
                fallback = success ? "右键菜单注册成功" : "右键菜单注册失败，请以管理员身份运行";
            }
            else
            {
                key = success ? "Console_UnregisterOk" : "Console_UnregisterFailed";
                fallback = success ? "右键菜单已注销" : "右键菜单注销失败";
            }

            Console.WriteLine(GetConsoleText(key, fallback));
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

        private static string GetConsoleText(string key, string fallback)
        {
            // 没有 Application 就没有资源合并，这里按语言代码直接加载对应的 ResourceDictionary。
            string language = ResolveConsoleLanguage();
            try
            {
                var dictionary = new ResourceDictionary
                {
                    Source = new Uri($"Resources/Languages/{language}.xaml", UriKind.Relative)
                };

                var text = dictionary[key] as string;
                if (!string.IsNullOrEmpty(text)) return text;
            }
            catch
            {
                // 词典取不到时用中文兜底，控制台输出不该因为本地化失败而消失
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
        /// 控制台模式下没有 Application 对象，不能走 ConfigService 那套（它会触发日志与语言服务），
        /// 这里只把文件读出来取一个键。
        /// </summary>
        /// <param name="path">配置文件路径（主配置或 .bak 备份）。</param>
        /// <returns>语言代码；取不到时返回 null。</returns>
        private static string TryReadLanguageFromFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;

                var values = JsonConfig.Parse(File.ReadAllText(path, new System.Text.UTF8Encoding(false)));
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

            return false;
        }

        private static string GetShellDllPath()
        {
            string directory = Path.GetDirectoryName(typeof(ShellRegistrationService).Assembly.Location);
            if (string.IsNullOrEmpty(directory)) return null;

            string path = Path.Combine(directory, ShellDllName);
            return File.Exists(path) ? path : null;
        }

        private static string GetMainExePath()
        {
            string path = typeof(ShellRegistrationService).Assembly.Location;
            return string.IsNullOrEmpty(path) ? null : path;
        }

        private static int Invoke(string dllPath, string functionName, string argument = null)
        {
            // 不以 P/Invoke 静态声明这些导出函数，而在这里运行时取地址：
            // Auto7zShell.dll 只在注册注销时用得上，不该变成加载期的硬依赖。
            IntPtr module = LoadLibrary(dllPath);
            if (module == IntPtr.Zero) return -1;

            try
            {
                IntPtr function = GetProcAddress(module, functionName);
                if (function == IntPtr.Zero) return -1;

                if (argument == null)
                {
                    var entry = (RegisterDelegate)Marshal.GetDelegateForFunctionPointer(
                        function, typeof(RegisterDelegate));
                    return entry();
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
                SHChangeNotify(0x08000000, 0x0000, null, IntPtr.Zero);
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
