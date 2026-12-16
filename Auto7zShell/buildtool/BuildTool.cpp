#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

#include <cstdio>
#include <cstring>
#include <cwctype>
#include <string>
#include <vector>

// 除 wmain 外全部收进匿名命名空间，避免和 CRT 或系统头里的符号撞名。
namespace
{
    bool g_outputFailed = false;
// 四个路径全从 exe 自身位置推出来，工具在哪儿被调用都不影响结果。
    struct BuildContext
    {
        std::wstring projectDir;
        std::wstring srcDir;
        std::wstring outDir;
        std::wstring vcvars;
        bool clean = false;
    };

    std::string ToConsoleBytes(const std::wstring &text)
    {
        UINT codePage = GetConsoleOutputCP();
        if (codePage == 0)
            codePage = CP_ACP;

        int size = WideCharToMultiByte(codePage, 0, text.c_str(), static_cast<int>(text.size()),
                                       nullptr, 0, nullptr, nullptr);
        if (size <= 0)
            return std::string();

        std::string result(static_cast<size_t>(size), '\0');
        WideCharToMultiByte(codePage, 0, text.c_str(), static_cast<int>(text.size()),
                            &result[0], size, nullptr, nullptr);
        return result;
    }

    bool WriteLineTo(HANDLE handle, const std::wstring &text)
    {
        std::wstring line = text + L"\n";

        DWORD written = 0;
        if (handle != nullptr && handle != INVALID_HANDLE_VALUE &&
            WriteConsoleW(handle, line.c_str(), static_cast<DWORD>(line.size()), &written, nullptr))
        {
            return written == line.size();
        }

        std::string bytes = ToConsoleBytes(line);
        FILE *stream = (handle == GetStdHandle(STD_ERROR_HANDLE)) ? stderr : stdout;
        bool wroteAll = fwrite(bytes.data(), 1, bytes.size(), stream) == bytes.size();
        bool flushed = fflush(stream) == 0;
        return wroteAll && flushed;
    }

    void PrintLine(const std::wstring &text = L"")
    {
        if (!WriteLineTo(GetStdHandle(STD_OUTPUT_HANDLE), text)) g_outputFailed = true;
    }

    void PrintErrorLine(const std::wstring &text)
    {
        if (!WriteLineTo(GetStdHandle(STD_ERROR_HANDLE), text)) g_outputFailed = true;
    }

    std::wstring JoinPath(const std::wstring &left, const wchar_t *right)
    {
        std::wstring result = left;
        if (!result.empty() && result.back() != L'\\' && result.back() != L'/')
            result += L'\\';
        result += right;
        return result;
    }

    std::wstring DirectoryOf(const std::wstring &path)
    {
        size_t pos = path.find_last_of(L"\\/:");
        if (pos == std::wstring::npos)
            return L".";
        if (pos == 0)
            return path.substr(0, 1);
        return path.substr(0, pos);
    }

    bool FileExists(const std::wstring &path)
    {
        DWORD attributes = GetFileAttributesW(path.c_str());
        return attributes != INVALID_FILE_ATTRIBUTES &&
               (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    bool DirectoryExists(const std::wstring &path)
    {
        DWORD attributes = GetFileAttributesW(path.c_str());
        return attributes != INVALID_FILE_ATTRIBUTES &&
               (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    }

    bool MakeDirectory(const std::wstring &path)
    {
        if (DirectoryExists(path))
            return true;

        std::wstring parent = DirectoryOf(path);
        if (!parent.empty() && parent != path && !DirectoryExists(parent))
        {
            if (!MakeDirectory(parent))
                return false;
        }
        return CreateDirectoryW(path.c_str(), nullptr) != 0 ||
               GetLastError() == ERROR_ALREADY_EXISTS;
    }

    bool RemoveDirectoryContent(const std::wstring &path)
    {
        std::wstring pattern = JoinPath(path, L"*");
        WIN32_FIND_DATAW findData = {};
        HANDLE find = FindFirstFileW(pattern.c_str(), &findData);
        if (find == INVALID_HANDLE_VALUE)
            return GetLastError() == ERROR_FILE_NOT_FOUND || GetLastError() == ERROR_NO_MORE_FILES;

        bool success = true;
        do
        {
            if (wcscmp(findData.cFileName, L".") == 0 || wcscmp(findData.cFileName, L"..") == 0)
                continue;

            std::wstring item = JoinPath(path, findData.cFileName);
            if (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
            {
                if (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)
                {
                    if (!RemoveDirectoryW(item.c_str()))
                    {
                        PrintErrorLine(L"删不掉重解析点: " + item);
                        success = false;
                    }
                    continue;
                }
                if (!RemoveDirectoryContent(item)) success = false;
                if (!RemoveDirectoryW(item.c_str()))
                {
                    PrintErrorLine(L"删不掉目录: " + item);
                    success = false;
                }
            }
            else
            {
                if (!SetFileAttributesW(item.c_str(), FILE_ATTRIBUTE_NORMAL))
                {
                    PrintErrorLine(L"清除只读属性失败: " + item);
                    success = false;
                    continue;
                }
                if (!DeleteFileW(item.c_str()))
                {
                    PrintErrorLine(L"删不掉文件: " + item);
                    success = false;
                }
            }
        } while (FindNextFileW(find, &findData));

        DWORD findError = GetLastError();
        FindClose(find);
        if (findError != ERROR_NO_MORE_FILES)
        {
            PrintErrorLine(L"枚举产物目录失败: " + path);
            success = false;
        }
        return success;
    }

    int RunCommand(const std::wstring &commandLine, const std::wstring &workingDir)
    {
        std::wstring full = L"cmd.exe /c \"" + commandLine + L"\"";

        STARTUPINFOW startup = {};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION process = {};

        std::vector<wchar_t> mutableCommand(full.begin(), full.end());
        mutableCommand.push_back(L'\0');

        if (!CreateProcessW(nullptr, mutableCommand.data(), nullptr, nullptr, FALSE,
                            // CREATE_NO_WINDOW 是为了不在每次构建时闪一个黑窗口。
                            CREATE_NO_WINDOW, nullptr,
                            workingDir.empty() ? nullptr : workingDir.c_str(),
                            &startup, &process))
        {
            return -1;
        }

        DWORD waitResult = WaitForSingleObject(process.hProcess, INFINITE);
        DWORD exitCode = 0;
        BOOL gotExitCode = GetExitCodeProcess(process.hProcess, &exitCode);
        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        if (waitResult != WAIT_OBJECT_0 || !gotExitCode)
        {
            // 拿不到子进程退出码时**不得**当作成功（那会把构建失败误报为成功）。
            PrintErrorLine(L"无法取得子进程退出码，构建结果不可信");
            return -1;
        }
        return static_cast<int>(exitCode);
    }

    std::wstring FindVcvars(const std::wstring &userGiven)
    {
        if (!userGiven.empty())
        {
            if (!FileExists(userGiven))
            {
                PrintErrorLine(L"指定的 vcvars64.bat 不存在: " + userGiven);
                return L"";
            }
            return userGiven;
        }

        static const wchar_t *kCandidates[] = {
            L"C:\\Program Files (x86)\\Microsoft Visual Studio\\18\\BuildTools\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files\\Microsoft Visual Studio\\18\\BuildTools\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files (x86)\\Microsoft Visual Studio\\2022\\BuildTools\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files\\Microsoft Visual Studio\\2022\\BuildTools\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files (x86)\\Microsoft Visual Studio\\2022\\Community\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files\\Microsoft Visual Studio\\2022\\Community\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files (x86)\\Microsoft Visual Studio\\2022\\Professional\\VC\\Auxiliary\\Build\\vcvars64.bat",
            L"C:\\Program Files (x86)\\Microsoft Visual Studio\\2022\\Enterprise\\VC\\Auxiliary\\Build\\vcvars64.bat",
        };

        for (const wchar_t *candidate : kCandidates)
        {
            if (FileExists(candidate))
                return candidate;
        }
        return L"";
    }

    void OpenDownloadPage()
    {
        ShellExecuteW(nullptr, L"open",
                      L"https://visualstudio.microsoft.com/downloads/#build-tools-for-visual-studio-2022",
                      nullptr, nullptr, SW_SHOWNORMAL);
    }

    void PrintMissingToolchain()
    {
        PrintErrorLine(L"需要 Visual Studio Build Tools 的 x64 工具链才能编译。");
        PrintErrorLine(L"下载地址:");
        PrintErrorLine(L"  https://visualstudio.microsoft.com/downloads/#build-tools-for-visual-studio-2022");
        PrintErrorLine(L"装的时候勾选「使用 C++ 的桌面开发」, 右边的工作负载选「MSVC 生成工具」,");
        PrintErrorLine(L"组件里保留「适用于 Windows 的 C++ MSVC 生成工具」与「Windows 11 SDK」。");
        PrintErrorLine(L"装完重开命令行再跑一次就行。");
        PrintErrorLine(L"已经装在别的位置的话, 用 --vcvars 指定 vcvars64.bat。");
        PrintErrorLine(L"正在打开下载页...");
        OpenDownloadPage();
    }

    void PrintUsage()
    {
        PrintLine(L"Auto7zShell 构建工具");
        PrintLine();
        PrintLine(L"  buildtool.exe                  构建外壳扩展");
        PrintLine(L"  buildtool.exe --clean          先清空产物目录再构建");
        PrintLine(L"  buildtool.exe --vcvars <路径>   指定 vcvars64.bat 的位置");
        PrintLine(L"  buildtool.exe --help           显示本说明");
        PrintLine();
        PrintLine(L"产物在 build\\Auto7zShell.dll。");
        PrintLine(L"构建完要把它拷到主程序旁边, 再跑一次 Auto7z.exe -r 注册。");
    }
}

int wmain(int argc, wchar_t **argv)
{
    BuildContext context;

    // **不能用固定 MAX_PATH 缓冲。** 项目放在长路径下时 GetModuleFileNameW 会截断，
    // 推出来的 projectDir 就是错的，随后只会报「找不到源码目录」。改为按需扩容。
    std::wstring exePath;
    {
        DWORD capacity = MAX_PATH;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            std::vector<wchar_t> buffer(capacity, L'\0');
            DWORD length = GetModuleFileNameW(nullptr, &buffer[0], capacity);
            if (length == 0) break;
            if (length < capacity)
            {
                exePath.assign(&buffer[0], length);
                break;
            }
            if (capacity > 0x10000) break;
            capacity *= 2;
        }
    }
    if (exePath.empty())
    {
        PrintErrorLine(L"无法确定构建工具自身路径");
        return 1;
    }
    context.projectDir = DirectoryOf(exePath);
    context.srcDir = JoinPath(context.projectDir, L"src");
    context.outDir = JoinPath(context.projectDir, L"build");

    for (int i = 1; i < argc; i++)
    {
        if (wcscmp(argv[i], L"--clean") == 0)
        {
            context.clean = true;
        }
        else if (wcscmp(argv[i], L"--vcvars") == 0 && i + 1 < argc)
        {
            context.vcvars = argv[++i];
        }
        else if (wcscmp(argv[i], L"--help") == 0 || wcscmp(argv[i], L"-h") == 0)
        {
            PrintUsage();
            return 0;
        }
        else
        {
            PrintLine(std::wstring(L"不认识的参数: ") + argv[i]);
            PrintUsage();
            return 1;
        }
    }

    if (!DirectoryExists(context.srcDir))
        context.projectDir = DirectoryOf(context.projectDir);
    context.srcDir = JoinPath(context.projectDir, L"src");
    context.outDir = JoinPath(context.projectDir, L"build");

    if (!DirectoryExists(context.srcDir))
    {
        PrintErrorLine(L"找不到源码目录: " + context.srcDir);
        return 1;
    }

    std::wstring vcvars = FindVcvars(context.vcvars);
    if (vcvars.empty())
    {
        PrintErrorLine(L"找不到 MSVC 的 x64 工具链");
        PrintMissingToolchain();
        return 1;
    }

    if (context.clean && DirectoryExists(context.outDir))
    {
        // 产物目录只应是 <projectDir>\build。多一道校验：exe 被单独拷到别处、
        // 旁边恰好有同名 build 目录时，不替别人清目录（递归删除必须有根边界）。
        //
        // **校验必须基于「实测的磁盘布局」，不能拿同一个表达式自比。**（D2-105）
        //
        // 上一轮 D2-032 的守卫是：
        //     std::wstring expectedOut = JoinPath(context.projectDir, L"build");
        //     if (wcscmp(context.outDir.c_str(), expectedOut.c_str()) != 0) ...
        // 而 `context.outDir` 本身就是由**同一句** `JoinPath(context.projectDir, L"build")`
        // 算出来的（见上方赋值），两者逐字符相同 —— `wcscmp` 永远返回 0，
        // **这道守卫提供零保护**。exe 被拷到别处、旁边恰好有个同名 build 目录时，
        // 那个目录会被递归清空。
        //
        // 真正能识别「这不是我们的项目」的是磁盘布局：`outDir` 的同级必须存在
        // 源码目录 `src\`，且里面确实有本工具要编译的那个源文件。
        // 两者都是从同一个 `projectDir` 推出来的路径，但**内容是否存在**是独立的
        // 事实 —— 一个被单独拷走的 exe 旁边不会凭空多出一个装着 ShellExtension.cpp 的 src。
        std::wstring expectedOut = JoinPath(context.projectDir, L"build");
        if (wcscmp(context.outDir.c_str(), expectedOut.c_str()) != 0)
        {
            PrintErrorLine(L"拒绝清空：产物目录不在预期的项目布局内");
            return 1;
        }

        if (!FileExists(JoinPath(context.srcDir, L"ShellExtension.cpp")))
        {
            PrintErrorLine(L"拒绝清空：产物目录旁边找不到 src\\ShellExtension.cpp，"
                           L"这不是本项目的构建目录");
            return 1;
        }

        PrintLine(L"清空产物目录...");
        if (!RemoveDirectoryContent(context.outDir))
        {
            PrintErrorLine(L"产物目录未能完整清理，停止构建");
            return 1;
        }
    }

    if (!MakeDirectory(context.outDir))
    {
        PrintErrorLine(L"建不了产物目录: " + context.outDir);
        return 1;
    }

    std::wstring source = JoinPath(context.srcDir, L"ShellExtension.cpp");
    std::wstring resource = JoinPath(context.srcDir, L"ShellResource.rc");
    std::wstring defFile = JoinPath(context.srcDir, L"ShellExtension.def");
    std::wstring object = JoinPath(context.outDir, L"ShellExtension.obj");
    std::wstring resFile = JoinPath(context.outDir, L"ShellResource.res");
    std::wstring dll = JoinPath(context.outDir, L"Auto7zShell.dll");

    std::wstring script =
        L"call \"" + vcvars + L"\" >nul && "
        // /utf-8 让 cl 按 UTF-8 读源码，中文字符串才不会被代码页截断；/MT 静态链接 CRT，DLL 拷到别的机器上不用再带运行库。
        L"cl /nologo /c /utf-8 /EHsc /O2 /MT /W3 /DUNICODE /D_UNICODE"
        // /Fo 显式指定目标文件位置，否则 cl 会按当前工作目录把 .obj 写在源码旁边。
        L" /I \"" + context.srcDir + L"\" /Fo\"" + object + L"\" \"" + source + L"\" && "
        // rc 默认按系统 ANSI 代码页读 .rc；ShellResource.rc 是 UTF-8（含中文菜单文字），
        // 不显式给 /c 65001 就会被当 GBK 解出乱码。此参数是修复右键菜单乱码的关键。
        L"rc /nologo /c 65001 /fo \"" + resFile + L"\" \"" + resource + L"\" && "
        L"link /nologo /DLL /OUT:\"" + dll + L"\""
        L" \"" + object + L"\" \"" + resFile + L"\""
        L" /DEF:\"" + defFile + L"\""
        L" ole32.lib shell32.lib advapi32.lib shlwapi.lib user32.lib gdi32.lib";

    PrintLine(L"编译并链接...");
    int result = RunCommand(script, context.srcDir);
    if (result != 0)
    {
        PrintErrorLine(L"构建失败");
        return 1;
    }

    PrintLine();
// 只有链接成功才会走到这里，失败时 cl 已经以非零退出码提前结束。
    PrintLine(L"构建完成: " + dll);
    return g_outputFailed ? 1 : 0;
}
