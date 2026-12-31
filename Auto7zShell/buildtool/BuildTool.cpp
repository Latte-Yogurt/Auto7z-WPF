#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

#include <cstdio>
#include <climits>
#include <cstring>
#include <objbase.h>
#include <winternl.h>
#include <array>
#include <deque>
#pragma comment(lib, "ntdll.lib")
#include <string>
#include <vector>

// 除 wmain 外全部收进匿名命名空间，避免和 CRT 或系统头里的符号撞名。
namespace
{
    bool g_outputFailed = false;
    // 项目、源码和输出路径取自工具位置；显式相对 vcvars 路径按调用者目录解释。
    struct BuildContext
    {
        std::wstring projectDir;
        std::wstring srcDir;
        std::wstring outDir;
        std::wstring vcvars;
        bool clean = false;
    };

    bool ToConsoleBytes(const std::wstring &text, std::string &result)
    {
        if (text.empty() || text.size() > INT_MAX) return false;
        UINT codePage = GetConsoleOutputCP();
        if (codePage == 0)
            codePage = CP_ACP;

        int size = WideCharToMultiByte(codePage, 0, text.c_str(), static_cast<int>(text.size()),
                                       nullptr, 0, nullptr, nullptr);
        if (size <= 0)
            return false;

        result.resize(static_cast<size_t>(size));
        return WideCharToMultiByte(codePage, 0, text.c_str(), static_cast<int>(text.size()),
                                   &result[0], size, nullptr, nullptr) == size;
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

        std::string bytes;
        if (!ToConsoleBytes(line, bytes) || bytes.empty()) return false;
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

    // 只接受本工具实际生成的五个平面产物，不按扩展名删除，不递归，也不改属性。
    const wchar_t *const kProducts[] = {
        L"ShellExtension.obj", L"ShellResource.res", L"Auto7zShell.lib", L"Auto7zShell.exp", L"Auto7zShell.dll"};
    using Inventory = std::array<ULONGLONG, _countof(kProducts)>;

    bool SamePath(const std::wstring &a, const std::wstring &b)
    {
        return CompareStringOrdinal(a.c_str(), -1, b.c_str(), -1, TRUE) == CSTR_EQUAL;
    }

    // 每个分量都相对已持有的父句柄打开。OPEN_REPARSE_POINT 只保护末级，不能一次打开多级。
    // 除卷根外，不共享写/删除；文件清单还要和目录枚举得到的文件 ID 相符。
    struct Node
    {
        HANDLE handle = INVALID_HANDLE_VALUE;
        std::wstring path;
        bool directory = false;
        DWORD volume = 0;
        ULONGLONG id = 0;

        Node() = default;
        Node(const Node &) = delete;
        Node &operator=(const Node &) = delete;
        ~Node() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }

        bool Check() const
        {
            BY_HANDLE_FILE_INFORMATION info = {};
            if (handle == INVALID_HANDLE_VALUE || GetFileType(handle) != FILE_TYPE_DISK ||
                !GetFileInformationByHandle(handle, &info) ||
                info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DEVICE) ||
                ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) != directory ||
                (!directory && info.nNumberOfLinks != 1) || info.dwVolumeSerialNumber != volume ||
                ((ULONGLONG(info.nFileIndexHigh) << 32) | info.nFileIndexLow) != id || !id)
                return false;

            std::vector<wchar_t> buffer(path.size() + 6);
            DWORD n = GetFinalPathNameByHandleW(handle, buffer.data(), static_cast<DWORD>(buffer.size()),
                                               FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
            return n && n < buffer.size() && SamePath(buffer.data(), L"\\\\?\\" + path);
        }

        bool Bind(const std::wstring &expected, bool isDir, const Node *parent, ULONGLONG expectedId = 0)
        {
            BY_HANDLE_FILE_INFORMATION info = {};
            if (handle == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(handle, &info)) return false;
            path = expected;
            directory = isDir;
            volume = info.dwVolumeSerialNumber;
            id = (ULONGLONG(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
            return (!parent || volume == parent->volume) && (!expectedId || id == expectedId) && Check();
        }

        bool Open(const Node &parent, const std::wstring &name, bool isDir, DWORD access,
                  ULONG disposition = FILE_OPEN, ULONGLONG expectedId = 0)
        {
            if (handle != INVALID_HANDLE_VALUE || !parent.directory || !parent.Check() || name.empty() ||
                name.size() > 255 || name.find_first_of(L"\\/:") != std::wstring::npos ||
                name.back() == L'.' || name.back() == L' ')
                return false;
            UNICODE_STRING leaf = {};
            leaf.Buffer = const_cast<wchar_t *>(name.c_str());
            leaf.Length = leaf.MaximumLength = static_cast<USHORT>(name.size() * sizeof(wchar_t));
            OBJECT_ATTRIBUTES attrs = {};
            InitializeObjectAttributes(&attrs, &leaf, OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE, parent.handle, nullptr);
            IO_STATUS_BLOCK io = {};
            HANDLE opened = INVALID_HANDLE_VALUE;
            const ULONG options = FILE_OPEN_REPARSE_POINT | FILE_SYNCHRONOUS_IO_NONALERT |
                                  (isDir ? FILE_DIRECTORY_FILE : FILE_NON_DIRECTORY_FILE);
            if (NtCreateFile(&opened, access | FILE_READ_ATTRIBUTES | SYNCHRONIZE, &attrs, &io, nullptr,
                             FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, disposition, options, nullptr, 0) != 0)
                return false;
            handle = opened;
            return Bind(JoinPath(parent.path, name.c_str()), isDir, &parent, expectedId);
        }

        bool Remove()
        {
            FILE_DISPOSITION_INFO remove = {TRUE};
            if (!Check() || !SetFileInformationByHandle(handle, FileDispositionInfo, &remove, sizeof(remove)))
                return false;
            HANDLE old = handle;
            handle = INVALID_HANDLE_VALUE;
            return CloseHandle(old) != FALSE;
        }
    };

    // 在目录句柄上枚举，不再解析路径。必须读到正常 EOF；任何未知项都在首次删除/覆盖前拒绝。
    bool Scan(const Node &dir, Inventory &ids)
    {
        if (!dir.directory || !dir.Check()) return false;
        ids.fill(0);
        alignas(FILE_ID_BOTH_DIR_INFO) BYTE buf[16384];
        auto query = FileIdBothDirectoryRestartInfo;
        size_t count = 0;
        while (GetFileInformationByHandleEx(dir.handle, query, buf, sizeof(buf)))
        {
            query = FileIdBothDirectoryInfo;
            DWORD offset = 0;
            for (;;)
            {
                constexpr size_t header = offsetof(FILE_ID_BOTH_DIR_INFO, FileName);
                if (++count > ids.size() + 2 || offset > sizeof(buf) - header) return false;
                auto entry = reinterpret_cast<const FILE_ID_BOTH_DIR_INFO *>(buf + offset);
                DWORD length = entry->FileNameLength;
                if (!length || length % sizeof(wchar_t) || length > sizeof(buf) - offset - header) return false;
                std::wstring name(entry->FileName, length / sizeof(wchar_t));
                if (name != L"." && name != L"..")
                {
                    if (entry->FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT |
                                                 FILE_ATTRIBUTE_DEVICE | FILE_ATTRIBUTE_READONLY)) return false;
                    size_t i = 0;
                    while (i < ids.size() && name != kProducts[i]) ++i;
                    if (i == ids.size() || ids[i] || !entry->FileId.QuadPart) return false;
                    ids[i] = entry->FileId.QuadPart;
                }
                DWORD next = entry->NextEntryOffset;
                if (!next) break;
                if (next % 8 || next < header + length || next > sizeof(buf) - offset) return false;
                offset += next;
            }
        }
        return GetLastError() == ERROR_NO_MORE_FILES;
    }

    struct Products
    {
        Node dir;
        Node files[_countof(kProducts)];
        Inventory ids = {};

        bool Check() const
        {
            Inventory now;
            if (!Scan(dir, now) || now != ids) return false;
            for (size_t i = 0; i < ids.size(); ++i)
                if (ids[i] && !files[i].Check()) return false;
            return true;
        }

        bool Capture(DWORD access, bool requireAll = false)
        {
            if (!Scan(dir, ids)) return false;
            for (size_t i = 0; i < ids.size(); ++i)
            {
                if (!ids[i] && !requireAll) continue;
                if (!ids[i] || !files[i].Open(dir, kProducts[i], false, access, FILE_OPEN, ids[i])) return false;
            }
            return Check();
        }

        bool Clear()
        {
            if (!Check()) return false;
            for (size_t i = 0; i < ids.size(); ++i)
            {
                if (!ids[i]) continue;
                if (!Check() || !files[i].Remove()) return false;
                ids[i] = 0;
            }
            return Check();
        }

        bool Publish(const Products &stage)
        {
            // 不把已检查过的路径交给 cl/rc/link 重开。仅经持有的原件句柄覆盖，缺失的名字只准独占新建。
            if (!Check() || !stage.Check()) return false;
            for (size_t i = 0; i < ids.size(); ++i)
            {
                if (!stage.ids[i]) return false;
                if (ids[i]) continue;
                if (!files[i].Open(dir, kProducts[i], false, GENERIC_WRITE, FILE_CREATE)) return false;
                ids[i] = files[i].id;
            }
            BYTE buffer[65536];
            for (size_t i = 0; i < ids.size(); ++i)
            {
                if (!Check() || !stage.Check()) return false;
                DWORD n, written;
                for (;;)
                {
                    if (!ReadFile(stage.files[i].handle, buffer, sizeof(buffer), &n, nullptr)) return false;
                    if (!n) break;
                    if (!WriteFile(files[i].handle, buffer, n, &written, nullptr) || written != n) return false;
                }
                if (!SetEndOfFile(files[i].handle)) return false;
            }
            return Check();
        }
    };

    struct Workspace
    {
        std::deque<Node> pins; // 保持卷根、每一级祖先、工具与源码的身份直到发布结束。
        Node *project = nullptr;
        Products output, stage;

        bool Check() const
        {
            for (const Node &pin : pins)
                if (!pin.Check()) return false;
            return project != nullptr;
        }

        bool Pin(const Node &parent, const std::wstring &name, bool directory)
        {
            pins.emplace_back();
            return pins.back().Open(parent, name, directory, directory ? FILE_TRAVERSE : GENERIC_READ);
        }

        bool Locate(std::wstring exe, BuildContext &context)
        {
            if (exe.compare(0, 4, L"\\\\?\\") == 0) exe.erase(0, 4);
            if (exe.size() < 4 || exe.substr(1, 2) != L":\\" || exe.find_first_of(L"/\"%!&|<>^:", 2) != std::wstring::npos ||
                !SamePath(exe, JoinPath(DirectoryOf(exe), L"buildtool.exe"))) return false;
            std::wstring drive = exe.substr(0, 3);
            if (GetDriveTypeW(drive.c_str()) != DRIVE_FIXED) return false;
            std::wstring tool = DirectoryOf(exe);
            bool nested = SamePath(tool, JoinPath(DirectoryOf(tool), L"buildtool"));
            context.projectDir = nested ? DirectoryOf(tool) : tool;
            if (!SamePath(context.projectDir, JoinPath(DirectoryOf(context.projectDir), L"Auto7zShell"))) return false;

            pins.emplace_back();
            Node &root = pins.back();
            root.handle = CreateFileW(drive.c_str(), FILE_READ_ATTRIBUTES | FILE_TRAVERSE,
                                      FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                      FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (!root.Bind(drive, true, nullptr)) return false;
            for (size_t pos = 3; pos < context.projectDir.size(); )
            {
                size_t end = context.projectDir.find(L'\\', pos);
                if (!Pin(pins.back(), context.projectDir.substr(pos, end - pos), true)) return false;
                if (end == std::wstring::npos) break;
                pos = end + 1;
            }
            project = &pins.back();
            if (!SamePath(project->path, context.projectDir) || (nested && !Pin(*project, L"buildtool", true)) ||
                !Pin(pins.back(), L"buildtool.exe", false) || !Pin(*project, L"src", true)) return false;
            Node &src = pins.back();
            for (auto name : {L"ShellExtension.cpp", L"ShellResource.rc", L"ShellExtension.def", L"ShellProtocol.h"})
                if (!Pin(src, name, false)) return false;
            context.srcDir = src.path;
            context.outDir = JoinPath(project->path, L"build");
            return Check();
        }

        bool Prepare(bool clean)
        {
            if (!Check() || !output.dir.Open(*project, L"build", true, FILE_LIST_DIRECTORY, FILE_OPEN_IF) ||
                !output.Capture(clean ? DELETE : GENERIC_WRITE) || !Check()) return false;
            if (clean && !output.Clear()) return false;

            // 工具链只接收新建、不可复用的同级暂存目录。若失败保留现场，不按路径兜底删除。
            GUID guid;
            wchar_t name[40];
            Inventory empty;
            return Check() && SUCCEEDED(CoCreateGuid(&guid)) && StringFromGUID2(guid, name, _countof(name)) &&
                   stage.dir.Open(*project, std::wstring(L".Auto7zShell-") + name, true,
                                  FILE_LIST_DIRECTORY | DELETE, FILE_CREATE) &&
                   Scan(stage.dir, empty) && empty == Inventory{} && output.Check();
        }

        bool Finish()
        {
            return Check() && stage.Capture(GENERIC_READ | DELETE, true) && output.Publish(stage) &&
                   stage.Clear() && stage.dir.Remove() && Check() && output.Check();
        }
    };

    int RunCommand(const std::wstring &commandLine, const std::wstring &workingDir)
    {
        std::wstring full = L"cmd.exe /d /v:off /c \"" + commandLine + L"\"";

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
            // 子进程在 src 下运行。仅在当前进程按调用者目录解析一次，校验与调用用同一路径。
            std::vector<wchar_t> path(32768);
            DWORD length = GetFullPathNameW(userGiven.c_str(), static_cast<DWORD>(path.size()), path.data(), nullptr);
            if (length == 0 || length >= path.size())
            {
                PrintErrorLine(L"无法解析指定的 vcvars64.bat 路径: " + userGiven);
                return L"";
            }
            std::wstring absolute(path.data(), length);
            if (!FileExists(absolute))
            {
                PrintErrorLine(L"指定的 vcvars64.bat 不存在: " + userGiven);
                return L"";
            }
            return absolute;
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
        PrintLine(L"  buildtool.exe --clean          仅清理已知产物再构建");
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

    Workspace workspace;
    if (!workspace.Locate(exePath, context))
    {
        PrintErrorLine(L"拒绝构建：工具或源码布局不符、路径不可验证或存在重解析点: " + exePath);
        return 1;
    }

    std::wstring vcvars = FindVcvars(context.vcvars);
    if (vcvars.empty())
    {
        PrintErrorLine(L"找不到 MSVC 的 x64 工具链");
        PrintMissingToolchain();
        return 1;
    }

    if (context.vcvars.find_first_of(L"\"%!\r\n") != std::wstring::npos ||
        vcvars.find_first_of(L"\"%!\r\n") != std::wstring::npos)
    {
        PrintErrorLine(L"拒绝构建：工具链路径含不安全的命令行字符");
        return 1;
    }
    if (context.clean) PrintLine(L"检查并清理已知产物...");
    if (!workspace.Prepare(context.clean))
    {
        PrintErrorLine(L"拒绝构建：产物目录不可验证、含未知项、重解析点或无法安全准备: " + context.outDir);
        return 1;
    }

    std::wstring source = JoinPath(context.srcDir, L"ShellExtension.cpp");
    std::wstring resource = JoinPath(context.srcDir, L"ShellResource.rc");
    std::wstring defFile = JoinPath(context.srcDir, L"ShellExtension.def");
    const std::wstring &stage = workspace.stage.dir.path;
    std::wstring object = JoinPath(stage, L"ShellExtension.obj");
    std::wstring resFile = JoinPath(stage, L"ShellResource.res");
    std::wstring importLib = JoinPath(stage, L"Auto7zShell.lib");
    std::wstring dll = JoinPath(stage, L"Auto7zShell.dll");

    std::wstring script =
        L"call \"" + vcvars + L"\" >nul && "
        // /utf-8 让 cl 按 UTF-8 读源码，中文字符串才不会被代码页截断；/MT 静态链接 CRT，DLL 拷到别的机器上不用再带运行库。
        L"cl /nologo /c /utf-8 /EHsc /O2 /MT /W3 /DUNICODE /D_UNICODE"
        // /Fo 显式指定目标文件位置，否则 cl 会按当前工作目录把 .obj 写在源码旁边。
        L" /I \"" + context.srcDir + L"\" /Fo\"" + object + L"\" \"" + source + L"\" && "
        // rc 默认按系统 ANSI 代码页读 .rc；ShellResource.rc 是 UTF-8（含中文菜单文字），
        // 显式给 /c 65001，避免默认代码页不匹配（如按 GBK 解码）导致右键菜单乱码。
        L"rc /nologo /c 65001 /fo \"" + resFile + L"\" \"" + resource + L"\" && "
        L"link /nologo /DLL /OUT:\"" + dll + L"\""
        L" \"" + object + L"\" \"" + resFile + L"\""
        L" /IMPLIB:\"" + importLib + L"\""
        L" /DEF:\"" + defFile + L"\""
        L" ole32.lib shell32.lib advapi32.lib shlwapi.lib user32.lib gdi32.lib";

    PrintLine(L"编译并链接...");
    int result = RunCommand(script, context.srcDir);
    if (result != 0 || !workspace.Finish())
    {
        PrintErrorLine(L"构建、发布或清理失败；请人工核对暂存目录: " + stage);
        return 1;
    }

    PrintLine();
    PrintLine(L"构建完成: " + JoinPath(context.outDir, L"Auto7zShell.dll"));
    return g_outputFailed ? 1 : 0;
}
