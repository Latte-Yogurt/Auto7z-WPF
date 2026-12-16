#include "ShellProtocol.h"

#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <ole2.h>
#include <olectl.h>
#include <strsafe.h>
#include <process.h>
#include <new>
#include <string>
#include <vector>
#include <memory>
#include <cstddef>

// 全部实现收在匿名命名空间里，对外只留 Dll* 导出符号，免得和主程序或别的扩展重名。
namespace {

// 这个 CLSID 同时写进注册表与主程序的注册流程，改了必须重新注册，否则资源管理器仍按旧号找组件。
const CLSID kClassId = {
    0x6C3F8A21,
    0x4B7D,
    0x4E5A,
    {0x9A, 0x2C, 0x3D, 0x71, 0x0E, 0x5B, 0x88, 0x41}};

const wchar_t kClassName[] = L"Auto7z Shell Extension";

// 谓词名是脚本与 GetCommandString 认的稳定标识，不随界面语言变化。
const wchar_t kVerbCompress[] = L"Auto7z.Compress";
const wchar_t kVerbExtract[] = L"Auto7z.Extract";

// 字符串资源按语言分段：101 段简体、201 段繁体、301 段英文，运行时按配置挑一组。
const int kStringCompressZhCN = 101;
const int kStringExtractZhCN = 102;
const int kStringCompressZhTW = 201;
const int kStringExtractZhTW = 202;
const int kStringCompressEnUS = 301;
const int kStringExtractEnUS = 302;

const int kStringCompressDefault = kStringCompressEnUS;
const int kStringExtractDefault = kStringExtractEnUS;

const UINT kCmdCompress = 0;
const UINT kCmdExtract = 1;

// 子进程迟迟不来读共享内存时的兜底上限，超时即无条件释放，免得句柄跟着资源管理器常驻。
const DWORD kHandoffTimeoutMs = 30000;

// 主程序与图形入口都按同目录查找，外壳扩展只负责把路径拼成绝对路径。
const wchar_t kMainExeName[] = L"Auto7z.exe";

const wchar_t kGuiExeName[] = L"Auto7zGUI.exe";

const wchar_t kHandlerKeyName[] = L"Auto7z";

HMODULE g_module = nullptr;

// 这三个计数由多个线程并发修改，读写一律走 Interlocked，避免读到撕裂的中间值。
LONG g_refCount = 0;

LONG g_lockCount = 0;

// 待交接的子进程数计入 DllCanUnloadNow 的判定，否则资源管理器会在子进程还没取数据时卸载组件。
LONG g_pendingHandoffs = 0;
// 栈作用域持有资源，C++ 分配失败时也会释放。
struct ScopedHandle
{
    HANDLE value;
    explicit ScopedHandle(HANDLE handle) : value(handle) {}
    ~ScopedHandle() { if (value != nullptr) CloseHandle(value); }
};
struct ScopedMedium
{
    STGMEDIUM *value;
    bool locked = false;
    explicit ScopedMedium(STGMEDIUM *medium) : value(medium) {}
    ~ScopedMedium()
    {
        if (locked) GlobalUnlock(value->hGlobal);
        ReleaseStgMedium(value);
    }
};
struct PidlDeleter
{
    void operator()(ITEMIDLIST *pidl) const { ILFree(pidl); }
};

// 对象引用计数在构造函数与析构函数里配对增减，DllCanUnloadNow 靠它判断是否已无活动对象。
inline void AddObjectRef() { InterlockedIncrement(&g_refCount); }
inline void ReleaseObjectRef() { InterlockedDecrement(&g_refCount); }

inline LONG ReadLong(volatile LONG *value)
{
    return InterlockedCompareExchange(value, 0, 0);
}


// 注册表只认「{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}」这种带花括号的写法，C++ 的 CLSID 常量不能直接写进去。
void FormatClassId(wchar_t *buffer, size_t bufferChars)
{
    _snwprintf_s(buffer, bufferChars, _TRUNCATE,
                 L"{%08lX-%04X-%04X-%02X%02X-%02X%02X%02X%02X%02X%02X}",
                 kClassId.Data1, kClassId.Data2, kClassId.Data3,
                 kClassId.Data4[0], kClassId.Data4[1], kClassId.Data4[2], kClassId.Data4[3],
                 kClassId.Data4[4], kClassId.Data4[5], kClassId.Data4[6], kClassId.Data4[7]);
}

// 不要用 HKEY_CLASSES_ROOT：它是 HKLM\Software\Classes 与 HKCU\Software\Classes 的
// 合并视图，且 **HKCU 优先**。本组件要注册的都是机器级的 COM 与外壳挂载点，
// 走 HKCR 会带来两个后果：
//   1) 写：理论上可能落到 HKCU 视图，等于「注册成功」但只有当前用户看得到；
//   2) 读：会被低权限用户提前种下的 HKCU 影子键劫持（见 ReadRegisteredExePath）。
// 所以这里统一用 HKLM + KEY_WOW64_64KEY，与 RegCreateKeyEx 里的访问标志对齐。
const HKEY kMachineHive = HKEY_LOCAL_MACHINE;

const HKEY kMachineClasses = HKEY_LOCAL_MACHINE;

// 挂载点与 CLSID 都在 Software\Classes 之下，用 HKLM 时要显式补上这一段前缀。
const wchar_t kClassesPrefix[] = L"Software\\Classes\\";

// MainExePath 挂在 CLSID 之下而不是类名之下：它是本组件的私有登记项，卸载时随 CLSID 一并删除。
// 根键从 HKCR 换成 HKLM 之后，路径必须自己带上 Software\Classes 这一段。
std::wstring GetMainExeValueKey()
{
    wchar_t clsid[64];
    FormatClassId(clsid, 64);
    return std::wstring(kClassesPrefix) + L"CLSID\\" + clsid + L"\\Auto7z";
}

// 从组件自身的加载位置推目录，组件被拷到哪里都按同目录找主程序。
//
// **改成动态缓冲（BUG-05）。** 早先这里是
//     bool GetModuleDirectory(wchar_t *buffer, size_t bufferChars)
// 由调用方传 `wchar_t[MAX_PATH]`。安装目录超过 260 字符时：
//   · GetModuleFileNameW 返回被截断的长度，
//   · `length >= bufferChars` 成立 → 本函数返回 false，
//   · 于是「按同目录找主程序」整条回退路径失效，右键菜单直接不出现。
// 即便本函数内部改用动态缓冲也没用 —— 截断发生在「写进调用方固定数组」那一步。
// 现在返回 std::wstring，容量随实际长度扩容，260 字符不再是上限。
std::wstring GetModuleDirectory()
{
    // 先按 MAX_PATH 起试，不够就翻倍。
    // GetModuleFileNameW 的两个返回值含义必须分开看：
    //   · 返回 0               → 真失败
    //   · 返回值 == 缓冲容量   → 可能被截断，必须扩容重来（不是「刚好装满」）
    DWORD capacity = MAX_PATH;
    for (int attempt = 0; attempt < 8; attempt++)
    {
        std::vector<wchar_t> buffer(capacity, L'\0');
        DWORD length = GetModuleFileNameW(g_module, &buffer[0], capacity);

        if (length == 0) return std::wstring();

        if (length < capacity)
        {
            std::wstring full(&buffer[0], length);
            std::wstring::size_type separator = full.find_last_of(L'\\');
            if (separator == std::wstring::npos) return std::wstring();
            return full.substr(0, separator);
        }

        // 被截断：容量翻倍。
        // 8 次翻倍足以覆盖到 65536 字符，远超 NTFS 的 32767 上限，实际用不尽。
        if (capacity > 0x10000) break;
        capacity *= 2;
    }

    return std::wstring();
}

// 优先读注册时登记的主程序路径，这样主程序被改名或挪动后仍能用注册表里的真值。
//
// **同样改成动态缓冲（BUG-05）。** 早先写死
//     wchar_t buffer[MAX_PATH];
//     DWORD size = sizeof(buffer);
// 值比 MAX_PATH 长时 RegQueryValueExW 返回 ERROR_MORE_DATA，这里直接当失败
// → 已登记的路径被无视，回退到「dll 同目录」的猜测。现在先问长度再分配。
//
// **必须读 HKLM 而不是 HKCR**：HKCR 是 HKLM\Software\Classes 与 HKCU\Software\Classes
// 的合并视图，且 HKCU 优先。而 HKCU 下的这个键普通用户自己就能写 —— 于是任何低权限
// 进程都能把 MainExePath 改成任意 exe，等这个外壳扩展在**提权后的**资源管理器里被
// 加载、被点一下菜单时，那个任意 exe 就以高完整性级别跑起来了。这是一条完整的提权链。
// 注册侧（RegisterHandlers / DllRegisterServer）写的都是 HKLM，读侧必须对齐，
// 并且显式带 KEY_WOW64_64KEY，保证 32/64 位视图落到同一个物理键上。
bool ReadRegisteredExePath(std::wstring &path)
{
    HKEY key = nullptr;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, GetMainExeValueKey().c_str(), 0,
                      KEY_READ | KEY_WOW64_64KEY, &key) != ERROR_SUCCESS)
        return false;

    DWORD type = 0;
    DWORD size = 0;

    // 第一步：只问需要多少字节（缓冲区传 nullptr）。
    LONG probe = RegQueryValueExW(key, L"MainExePath", nullptr, &type, nullptr, &size);
    if (probe != ERROR_SUCCESS || type != REG_SZ || size < 2 * sizeof(wchar_t))
    {
        RegCloseKey(key);
        return false;
    }

    // size 是字节数。REG_SZ 必然按 wchar_t 对齐，奇数说明数据本身不可信。
    if ((size % sizeof(wchar_t)) != 0)
    {
        RegCloseKey(key);
        return false;
    }

    // 多分配一个字符做保险：注册表里的字符串理论上可能不带 NUL 终止符，
    // 显式多留一格并补 NUL，避免 assign 时越界读。
    std::vector<wchar_t> buffer(size / sizeof(wchar_t) + 1, L'\0');
    DWORD bufferBytes = static_cast<DWORD>(buffer.size() * sizeof(wchar_t));

    LONG result = RegQueryValueExW(key, L"MainExePath", nullptr, &type,
                                   reinterpret_cast<BYTE *>(&buffer[0]), &bufferBytes);
    RegCloseKey(key);

    if (result != ERROR_SUCCESS || type != REG_SZ) return false;

    // 无论注册表里带不带终止符，都按缓冲区末位收尾，再按 C 串语义取。
    buffer.back() = L'\0';
    if (buffer[0] == L'\0') return false;

    path.assign(&buffer[0]);
    return !path.empty();
}

// 语言写在 HKCU 而不是 HKLM：普通用户自己就有写权限，切换语言不必提权。
const wchar_t kLanguageValueKey[] = L"Software\\Auto7z";

std::wstring ReadLanguageFromRegistry()
{
    HKEY key = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kLanguageValueKey, 0, KEY_READ | KEY_WOW64_64KEY, &key) != ERROR_SUCCESS)
        return L"";

    // **语言值不能用固定 32 字符缓冲。** 值超过 31 字符时 RegQueryValueExW 返回
    // ERROR_MORE_DATA，直接回落英文；这里先问长度再按需扩容。
    std::wstring language;
    {
        DWORD capacity = 32;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            std::vector<wchar_t> buffer(capacity, L'\0');
            DWORD type = 0;
            DWORD size = static_cast<DWORD>(buffer.size() * sizeof(wchar_t));
            LONG result = RegQueryValueExW(key, L"Language", nullptr, &type,
                                           reinterpret_cast<BYTE *>(&buffer[0]), &size);
            if (result == ERROR_SUCCESS && type == REG_SZ)
            {
                size_t length = wcslen(&buffer[0]);
                language.assign(&buffer[0], length);
                break;
            }
            if (result != ERROR_MORE_DATA) break;

            if (capacity > 0x10000) break;
            capacity *= 2;
        }
    }
    RegCloseKey(key);

    return language;
}


std::wstring ReadLanguageFromConfig(const std::wstring &path);

// 回退顺序固定：先读 HKCU 的值，再读便携目录与本机目录的配置文件，最后才用英文。
std::wstring ReadConfiguredLanguage()
{
    std::wstring fromRegistry = ReadLanguageFromRegistry();
    if (!fromRegistry.empty()) return fromRegistry;

    std::vector<std::wstring> candidates;

    // **动态缓冲（BUG-05）。** SHGetFolderPathW 只接受固定长度缓冲，
    // 但这里可以先用 MAX_PATH 试，被截断（返回 S_FALSE 或字符串恰好填满）再扩容。
    // 早先写死 MAX_PATH 且不检查返回值：用户名很长时 %LOCALAPPDATA% 被截断，
    // 拼出来的配置文件路径就是错的，语言永远回落到英文。
    std::wstring localAppData;
    PWSTR knownFolder = nullptr;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DEFAULT, nullptr, &knownFolder))
        && knownFolder != nullptr)
    {
        localAppData.assign(knownFolder);
        CoTaskMemFree(knownFolder);
    }

    if (!localAppData.empty())
    {
        std::wstring localConfig = localAppData + L"\\Auto7z\\Auto7z.json";
        candidates.push_back(localConfig);
    }

    std::wstring directory = GetModuleDirectory();
    if (!directory.empty())
    {
        std::wstring portableConfig = directory + L"\\.config\\Auto7z\\Auto7z.json";
        candidates.push_back(portableConfig);
    }

    for (const std::wstring &path : candidates)
    {
        std::wstring language = ReadLanguageFromConfig(path);
        if (!language.empty()) return language;
    }

    return L"";
}

// 这里只做一次极简扫描：找 "Language" 键的字符串值，不引入完整 JSON 解析器，组件体积与启动开销都更小。
std::wstring ReadLanguageFromConfig(const std::wstring &path)
{
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                              nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return L"";

    DWORD size = GetFileSize(file, nullptr);
    if (size == INVALID_FILE_SIZE || size == 0 || size > 1024 * 1024)
    {
        CloseHandle(file);
        return L"";
    }

    std::vector<char> buffer(static_cast<size_t>(size) + 1, 0);
    DWORD read = 0;
    if (!ReadFile(file, buffer.data(), size, &read, nullptr))
    {
        CloseHandle(file);
        return L"";
    }
    CloseHandle(file);
    buffer[read] = 0;

    int length = MultiByteToWideChar(CP_UTF8, 0, buffer.data(), static_cast<int>(read), nullptr, 0);
    if (length <= 0) return L"";

    std::wstring text(static_cast<size_t>(length), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, buffer.data(), static_cast<int>(read), &text[0], length);

    const std::wstring key = L"\"Language\"";
    size_t position = text.find(key);
    if (position == std::wstring::npos) return L"";

    size_t colon = text.find(L':', position + key.size());
    if (colon == std::wstring::npos) return L"";

    size_t valueStart = colon + 1;
    while (valueStart < text.size() && (text[valueStart] == L' ' || text[valueStart] == L'\t' ||
                                        text[valueStart] == L'\r' || text[valueStart] == L'\n'))
    {
        valueStart++;
    }

    if (valueStart >= text.size() || text[valueStart] != L'"') return L"";

    valueStart++;
    std::wstring value;
    for (size_t i = valueStart; i < text.size(); i++)
    {
        wchar_t ch = text[i];

        if (ch == L'"') return value;

        if (ch == L'\\')
        {
            if (i + 1 >= text.size()) return L"";
            wchar_t escape = text[++i];
            switch (escape)
            {
                case L'"': value.push_back(L'"'); break;
                case L'\\': value.push_back(L'\\'); break;
                case L'/': value.push_back(L'/'); break;
                default: return L"";
            }
            continue;
        }

        if (ch == L'\r' || ch == L'\n') return L"";

        value.push_back(ch);
    }

    return L"";
}

// 注册表里的路径要先用 GetFileAttributes 验活，登记项可能是从旧机器搬过来的死路径。
//
// **返回 std::wstring（BUG-05）。** 早先是 `bool GetMainExePath(wchar_t*, size_t)`，
// 调用方一律传 `wchar_t[MAX_PATH]`：安装路径超过 260 字符时 `wcscpy_s` 返回截断错误，
// 本函数返回 false，右键菜单整条路径失效。改成返回 std::wstring 后，
// 「路径有多长」不再由调用方预先猜。
bool GetMainExePath(std::wstring &result)
{
    result.clear();

    std::wstring registered;
    if (ReadRegisteredExePath(registered))
    {
        if (GetFileAttributesW(registered.c_str()) != INVALID_FILE_ATTRIBUTES)
        {
            result = registered;
            return true;
        }
    }

    std::wstring directory = GetModuleDirectory();
    if (directory.empty()) return false;

    // 用 std::wstring 拼接而不是 PathCombineW + 固定数组：
    // PATHCCH_* 系列虽好，但引入它要额外的链接设置；
    // 这里只有「目录 + 反斜杠 + 文件名」一种形态，手动拼接更直白。
    std::wstring path = directory;
    if (!path.empty() && path.back() != L'\\') path += L'\\';
    path += kMainExeName;

    if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES) return false;

    result = path;
    return true;
}

// 把控制台版路径换成同目录的 GUI 版路径。
//
// **返回 std::wstring（BUG-05）**：同样是为了不再依赖调用方的固定缓冲。
// 早先的实现有 `directoryChars + 名称长度 > bufferChars` 的显式长度检查，
// 表面上是安全的，但那个检查在路径接近 260 字符时会直接返回 false，
// 于是「有 GUI 版」这件事被静默忽略 —— 用户看到的是黑窗口。
bool BuildGuiExePath(const std::wstring &consoleExe, std::wstring &result)
{
    result.clear();

    std::wstring::size_type slash = consoleExe.find_last_of(L'\\');
    if (slash == std::wstring::npos) return false;

    result = consoleExe.substr(0, slash + 1);
    result += kGuiExeName;
    return true;
}


// 菜单图标取 16 像素：资源管理器的小图标槽位就是这个尺寸，大图会被拉伸成毛边。
const int kMenuIconSize = 16;

// 图标只抽取一次并缓存：每次弹出右键菜单都调 ExtractIconEx 会明显拖慢菜单出现。
HICON LoadMainIconOnce()
{
    std::wstring exePath;
    if (!GetMainExePath(exePath)) return nullptr;

    HICON iconSmall = nullptr;
    if (ExtractIconExW(exePath.c_str(), 0, nullptr, &iconSmall, 1) > 0 && iconSmall != nullptr)
        return iconSmall;

    HICON iconLarge = nullptr;
    if (ExtractIconExW(exePath.c_str(), 0, &iconLarge, nullptr, 1) > 0 && iconLarge != nullptr)
        return iconLarge;

    return nullptr;
}

// 缓存在 DllCanUnloadNow 确认空闲时释放，DllMain 不调用 GDI。
HICON g_mainIconCache = nullptr;

HICON LoadMainIcon()
{
    if (g_mainIconCache == nullptr) g_mainIconCache = LoadMainIconOnce();
    return g_mainIconCache;
}

HBITMAP IconToBitmap(HICON icon, int size)
{
    if (icon == nullptr) return nullptr;

    HDC screen = GetDC(nullptr);
    if (screen == nullptr) return nullptr;

    HDC memory = CreateCompatibleDC(screen);
    HBITMAP bitmap = nullptr;
    HGDIOBJ oldBitmap = nullptr;

    if (memory != nullptr)
    {
        bitmap = CreateCompatibleBitmap(screen, size, size);
        if (bitmap != nullptr)
        {
            oldBitmap = SelectObject(memory, bitmap);

            RECT rect = {0, 0, size, size};
            FillRect(memory, &rect, (HBRUSH)GetStockObject(WHITE_BRUSH));

            SetStretchBltMode(memory, HALFTONE);
            SetBrushOrgEx(memory, 0, 0, nullptr);
            DrawIconEx(memory, 0, 0, icon, size, size, 0, nullptr, DI_NORMAL);

            SelectObject(memory, oldBitmap);
        }
        DeleteDC(memory);
    }

    ReleaseDC(nullptr, screen);
    return bitmap;
}

HBITMAP g_mainMenuBitmapCache = nullptr;

HBITMAP LoadMainMenuBitmap()
{
    if (g_mainMenuBitmapCache == nullptr)
        g_mainMenuBitmapCache = IconToBitmap(LoadMainIcon(), kMenuIconSize);
    return g_mainMenuBitmapCache;
}


// 只对真实存在的文件与文件夹出菜单：回收站、设备节点与盘符根目录都不该出现压缩 / 解压项。
bool IsRecycleBinPath(const wchar_t *path)
{
    if (path == nullptr) return false;
    std::wstring normalized(path);
    while (!normalized.empty() && (normalized.back() == L'\\' || normalized.back() == L'/')) normalized.pop_back();
    size_t pos = 0;
    while ((pos = normalized.find_first_of(L"\\/", pos)) != std::wstring::npos)
    {
        size_t next = normalized.find_first_not_of(L"\\/", pos);
        if (next == std::wstring::npos) break;
        size_t end = normalized.find_first_of(L"\\/", next);
        std::wstring component = normalized.substr(next, end == std::wstring::npos ? end : end - next);
        if (_wcsicmp(component.c_str(), L"$Recycle.Bin") == 0) return true;
        pos = end;
    }
    return false;
}

bool IsRealFileOrFolder(const wchar_t *path)
{
    if (path == nullptr || path[0] == 0) return false;

    if (IsRecycleBinPath(path)) return false;

    DWORD attributes = GetFileAttributesW(path);
    if (attributes == INVALID_FILE_ATTRIBUTES) return false;

    if (attributes & FILE_ATTRIBUTE_DEVICE) return false;

    if (attributes & FILE_ATTRIBUTE_DIRECTORY)
    {
        // **动态缓冲（BUG-05）。** GetVolumePathNameW 只接受固定长度缓冲。
        // 路径接近 260 字符时它会返回 FALSE（缓冲不够），
        // 于是「这个目录是不是盘符根本身」这条判断被跳过，
        // 盘符根就被当成可压缩的对象放进了菜单。
        std::wstring volumeRoot;
        {
            DWORD capacity = MAX_PATH;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                std::vector<wchar_t> buffer(capacity, L'\0');
                if (GetVolumePathNameW(path, &buffer[0], capacity) != 0)
                {
                    size_t length = wcslen(&buffer[0]);
                    if (length + 1 < capacity)
                    {
                        volumeRoot.assign(&buffer[0], length);
                        break;
                    }
                }

                if (capacity > 0x10000) break;
                capacity *= 2;
            }
        }

        if (!volumeRoot.empty())
        {
            size_t length = volumeRoot.size();
            while (length > 0 && (volumeRoot[length - 1] == L'\\' || volumeRoot[length - 1] == L'/'))
                length--;

            size_t pathLength = wcslen(path);
            while (pathLength > 0 && (path[pathLength - 1] == L'\\' || path[pathLength - 1] == L'/'))
                pathLength--;

            if (length == pathLength && _wcsnicmp(volumeRoot.c_str(), path, length) == 0)
                return false;
        }
        return true;
    }

    return true;
}

bool IsBoundedPidl(const BYTE *base, SIZE_T size, UINT offset)
{
    if (base == nullptr || offset > size || size - offset < sizeof(USHORT)) return false;

    SIZE_T position = offset;
    while (position <= size - sizeof(USHORT))
    {
        USHORT itemBytes = 0;
        memcpy(&itemBytes, base + position, sizeof(itemBytes));
        if (itemBytes == 0) return true;
        if (itemBytes < sizeof(USHORT) || itemBytes > size - position) return false;
        position += itemBytes;
    }
    return false;
}

// 先取 CF_HDROP，取不到再退回 CFSTR_SHELLIDLIST：前者覆盖绝大多数选区，后者兜住虚拟命名空间里的条目。
bool ReadSelectedPaths(IDataObject *dataObject, std::vector<std::wstring> &paths)
{
    if (dataObject == nullptr) return false;

    FORMATETC format = {CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
    STGMEDIUM medium = {};
    if (SUCCEEDED(dataObject->GetData(&format, &medium)))
    {
        ScopedMedium release(&medium);
        HDROP drop = static_cast<HDROP>(GlobalLock(medium.hGlobal));
        release.locked = drop != nullptr;
        if (drop != nullptr)
        {
            UINT count = DragQueryFileW(drop, 0xFFFFFFFF, nullptr, 0);
            for (UINT i = 0; i < count; i++)
            {
                UINT length = DragQueryFileW(drop, i, nullptr, 0);
                if (length == 0) continue;

                std::wstring buffer(length + 1, L'\0');
                if (DragQueryFileW(drop, i, &buffer[0], length + 1) == 0) continue;

                buffer.resize(wcslen(buffer.c_str()));
                paths.push_back(buffer);
            }
        }
        if (!paths.empty()) return true;
    }

    // CFSTR_SHELLIDLIST 是**剪贴板格式名**，不是格式 ID。取 ID 必须走
    // RegisterClipboardFormatW，直接把字符串指针强转成 CLIPFORMAT 只会拿到
    // 指针的低 16 位，与真实 ID 毫无关系 —— 结果是这个回退分支从来没命中过，
    // 虚拟命名空间里的条目（也就是注释承诺要兜住的那一类）一直被静默丢掉。
    CLIPFORMAT idListFormatId = static_cast<CLIPFORMAT>(
        RegisterClipboardFormatW(CFSTR_SHELLIDLIST));

    if (idListFormatId != 0)
    {
        FORMATETC idListFormat = {idListFormatId, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
        if (SUCCEEDED(dataObject->GetData(&idListFormat, &medium)))
        {
            ScopedMedium release(&medium);
            const CIDA *cida = nullptr;
            SIZE_T mediumBytes = GlobalSize(medium.hGlobal);
            const BYTE *base = static_cast<const BYTE *>(GlobalLock(medium.hGlobal));
            release.locked = base != nullptr;
            if (base != nullptr) cida = reinterpret_cast<const CIDA *>(base);

            // 三重校验，缺一不可：
            //   1) 缓冲区至少容得下 CIDA 头（cidl + aoffset[1]）；
            //   2) cidl 的每个元素都要有对应的 aoffset[i+1]，总长不能越过缓冲区；
            //   3) 每个 aoffset 指向的 IDLIST 起点必须落在缓冲区内。
            // 少了这些校验，一个「格式对但内容不是 CIDA」的 medium 会让下面
            // 按 aoffset 取值时越界读，把属于别的进程的内存当成指针用。
            if (cida != nullptr
                && mediumBytes >= sizeof(CIDA) + sizeof(UINT)
                && cida->cidl > 0
                && cida->cidl < 0x10000)
            {
                SIZE_T needed = offsetof(CIDA, aoffset) + (static_cast<SIZE_T>(cida->cidl) + 1) * sizeof(UINT);
                if (needed <= mediumBytes)
                {
                    SIZE_T headerBytes = needed;
                    PCIDLIST_ABSOLUTE parent = nullptr;
                    if (cida->aoffset[0] >= headerBytes
                        && IsBoundedPidl(base, mediumBytes, cida->aoffset[0]))
                    {
                        parent = reinterpret_cast<PCIDLIST_ABSOLUTE>(
                            const_cast<BYTE *>(base + cida->aoffset[0]));
                    }

                    for (UINT i = 0; parent != nullptr && i < cida->cidl; i++)
                    {
                        if (cida->aoffset[i + 1] < headerBytes
                            || !IsBoundedPidl(base, mediumBytes, cida->aoffset[i + 1])) continue;

                        PCUIDLIST_RELATIVE child = reinterpret_cast<PCUIDLIST_RELATIVE>(
                            const_cast<BYTE *>(base + cida->aoffset[i + 1]));

                        PIDLIST_ABSOLUTE full = ILCombine(parent, child);
                        if (full == nullptr) continue;
                        std::unique_ptr<ITEMIDLIST, PidlDeleter> releasePidl(full);

                        // **动态缓冲（BUG-05）。** SHGetPathFromIDListW 只接受
                        // MAX_PATH 长度的缓冲，且**路径超长时直接返回 FALSE**
                        // —— 深目录里的条目会静默消失，用户选中了却什么都没发生。
                        // 这里先按 MAX_PATH 试，失败就翻倍重试；真正超长时
                        // 再考虑 SHGetPathFromIDListLongPath（Win8+ 才有，
                        // 本组件要保持对旧系统的兼容，因此用重试而不是换 API）。
                        {
                            DWORD capacity = MAX_PATH;
                            bool got = false;
                            for (int attempt = 0; attempt < 4 && !got; attempt++)
                            {
                                std::vector<wchar_t> buffer(capacity, L'\0');

                                // **SHGetPathFromIDListW 的容量同样写死在 API 契约里（MAX_PATH）**，
                                // 传更大的缓冲也不会写得更长。改用 Ex 版（显式接收容量）才真的
                                // 支持超过 260 字符的深路径；旧 API 只作老系统回退。
                                if (SHGetPathFromIDListEx(full, &buffer[0], capacity, GPFIDL_DEFAULT))
                                {
                                    size_t length = wcslen(&buffer[0]);
                                    if (length > 0)
                                    {
                                        paths.push_back(std::wstring(&buffer[0], length));
                                        got = true;
                                    }
                                }
                                else if (capacity == MAX_PATH && SHGetPathFromIDListW(full, &buffer[0]))
                                {
                                    size_t length = wcslen(&buffer[0]);
                                    if (length > 0)
                                    {
                                        paths.push_back(std::wstring(&buffer[0], length));
                                        got = true;
                                    }
                                }

                                if (capacity > 0x10000) break;
                                capacity *= 2;
                            }
                        }

                        // releasePidl 负责异常路径与正常路径的释放。
                    }
                }
            }

            // release 负责解锁并释放 STGMEDIUM。
        }
    }

    return !paths.empty();
}


// 使用系统生成的 GUID，避免以 PID 和序号构造的名称被同会话进程预先占用。
bool MakeRandomName(wchar_t *buffer, size_t bufferChars, const wchar_t *prefix)
{
    if (buffer == nullptr || bufferChars == 0 || prefix == nullptr) return false;

    GUID id = {};
    if (CoCreateGuid(&id) != S_OK) return false;

    wchar_t text[40] = {};
    if (StringFromGUID2(id, text, static_cast<int>(sizeof(text) / sizeof(text[0]))) == 0)
    {
        buffer[0] = L'\0';
        return false;
    }
    int written = _snwprintf_s(buffer, bufferChars, _TRUNCATE, L"%s%s", prefix, text);
    return written >= 0 && buffer[0] != L'\0';
}

// 写进共享内存的是一串以 \0 分隔的 UTF-16 路径，首字符是协议标记，主程序据此判断参数来源。
bool CreatePathMap(const std::vector<std::wstring> &paths,
                   std::wstring &mapName, std::wstring &eventName, size_t &totalBytes,
                   HANDLE &mappingHandle, HANDLE &eventHandle)
{
    const size_t maxChars = (64u * 1024u * 1024u) / sizeof(wchar_t);
    size_t totalChars = 1;
    for (const std::wstring &path : paths)
    {
        if (path.size() >= maxChars - totalChars) return false;
        totalChars += path.size() + 1;
    }

    if (totalChars > (64u * 1024u * 1024u) / sizeof(wchar_t)) return false;
    totalBytes = totalChars * sizeof(wchar_t);

    wchar_t rawMapName[128];
    wchar_t rawEventName[128];
    if (!MakeRandomName(rawMapName, 128, SHELL_MAP_NAME_PREFIX)
        || !MakeRandomName(rawEventName, 128, SHELL_EVENT_NAME_PREFIX)) return false;

    // 字符串分配在创建内核句柄前完成，异常不会泄漏句柄。
    mapName.assign(rawMapName);
    eventName.assign(rawEventName);

    HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE,
                                        static_cast<DWORD>(totalBytes >> 32),
                                        static_cast<DWORD>(totalBytes & 0xFFFFFFFF),
                                        rawMapName);
    if (mapping == nullptr) return false;
    if (GetLastError() == ERROR_ALREADY_EXISTS)
    {
        CloseHandle(mapping);
        return false;
    }

    HANDLE event = CreateEventW(nullptr, TRUE, FALSE, rawEventName);
    if (event == nullptr || GetLastError() == ERROR_ALREADY_EXISTS)
    {
        if (event != nullptr) CloseHandle(event);
        CloseHandle(mapping);
        return false;
    }

    void *view = MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, totalBytes);
    if (view == nullptr)
    {
        CloseHandle(event);
        CloseHandle(mapping);
        return false;
    }

    wchar_t *cursor = static_cast<wchar_t *>(view);
    *cursor++ = SHELL_MAP_MARKER;
    for (const std::wstring &path : paths)
    {
        size_t chars = path.size() + 1;
        memcpy(cursor, path.c_str(), chars * sizeof(wchar_t));
        cursor += chars;
    }
    UnmapViewOfFile(view);

    mappingHandle = mapping;
    eventHandle = event;
    return true;
}

// 交接线程只负责在超时内等子进程把数据读走，等不到也要释放，不能让句柄跟着资源管理器一起变老。
struct ChildHandoff
{
    HANDLE eventHandle;
    HANDLE mappingHandle;
    HMODULE module;
};

unsigned __stdcall WaitForChildHandoff(void *parameter)
{
    ChildHandoff *handoff = static_cast<ChildHandoff *>(parameter);

    WaitForSingleObject(handoff->eventHandle, kHandoffTimeoutMs);
    CloseHandle(handoff->eventHandle);
    CloseHandle(handoff->mappingHandle);

    HMODULE module = handoff->module;
    delete handoff;
    InterlockedDecrement(&g_pendingHandoffs);
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

// 建交接线程失败时把已建好的内核对象立刻释放，否则这次失败的右键会永久泄漏一份映射。
bool StartChildHandoff(HANDLE eventHandle, HANDLE mappingHandle)
{
    ChildHandoff *handoff = new (std::nothrow) ChildHandoff();
    if (handoff == nullptr) return false;

    handoff->eventHandle = eventHandle;
    handoff->mappingHandle = mappingHandle;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            reinterpret_cast<LPCWSTR>(reinterpret_cast<void *>(&WaitForChildHandoff)),
            &handoff->module))
    {
        delete handoff;
        return false;
    }

    InterlockedIncrement(&g_pendingHandoffs);

    uintptr_t thread = _beginthreadex(nullptr, 0, WaitForChildHandoff, handoff, 0, nullptr);
    if (thread == 0)
    {
        InterlockedDecrement(&g_pendingHandoffs);
        FreeLibrary(handoff->module);
        delete handoff;
        return false;
    }

    CloseHandle(reinterpret_cast<HANDLE>(thread));
    return true;
}

// 有 Auto7zGUI.exe 就走图形入口，它不创建控制台；只有控制台版本时退回 Auto7z.exe。
bool LaunchAuto7z(const std::vector<std::wstring> &paths, const wchar_t *modeSwitch)
{
    if (paths.empty()) return false;

    std::wstring exePath;
    if (!GetMainExePath(exePath)) return false;

    std::wstring guiPath;
    if (BuildGuiExePath(exePath, guiPath) &&
        GetFileAttributesW(guiPath.c_str()) != INVALID_FILE_ATTRIBUTES)
    {
        exePath = guiPath;
    }

    std::wstring mapName;
    std::wstring eventName;
    size_t totalBytes = 0;
    HANDLE mappingHandle = nullptr;
    HANDLE eventHandle = nullptr;
    if (!CreatePathMap(paths, mapName, eventName, totalBytes, mappingHandle, eventHandle))
        return false;

    ScopedHandle releaseMapping(mappingHandle);
    ScopedHandle releaseEvent(eventHandle);

    wchar_t sizeText[32];
    _snwprintf_s(sizeText, 32, _TRUNCATE, L"%llu", static_cast<unsigned long long>(totalBytes));

    std::wstring commandLine;
    commandLine += L'"';
    commandLine += exePath;
    commandLine += L'"';
    commandLine += L' ';
    commandLine += SHELL_MAP_PREFIX;
    commandLine += mapName;
    commandLine += L':';
    commandLine += sizeText;
    commandLine += L':';
    commandLine += eventName;
    if (modeSwitch != nullptr && *modeSwitch != L'\0')
    {
        commandLine += L' ';
        commandLine += modeSwitch;
    }

    std::vector<wchar_t> mutableCommand(commandLine.begin(), commandLine.end());
    mutableCommand.push_back(L'\0');

    STARTUPINFOW startup = {};
    startup.cb = sizeof(startup);
    startup.dwFlags = STARTF_USESHOWWINDOW;
    startup.wShowWindow = SW_SHOWNORMAL;

    PROCESS_INFORMATION process = {};
    BOOL created = CreateProcessW(exePath.c_str(), &mutableCommand[0], nullptr, nullptr, FALSE,
                                  0, nullptr, nullptr, &startup, &process);
    if (!created)
    {
        return FALSE;
    }

    CloseHandle(process.hThread);

    if (!StartChildHandoff(eventHandle, mappingHandle))
    {
        TerminateProcess(process.hProcess, 1);
        WaitForSingleObject(process.hProcess, kHandoffTimeoutMs);
        CloseHandle(process.hProcess);
        return FALSE;
    }
    CloseHandle(process.hProcess);
    releaseMapping.value = nullptr;
    releaseEvent.value = nullptr;

    return TRUE;
}


// 一个对象同时实现 IContextMenu 与 IShellExtInit，选区在 Initialize 一次拿全，之后不再反复查资源管理器。
class CShellContextMenu : public IContextMenu, public IShellExtInit
{
public:
    CShellContextMenu() : m_refCount(1)
    {
        AddObjectRef();
    }

    virtual ~CShellContextMenu()
    {
        ReleaseObjectRef();
    }

    // 多重继承下两个接口在对象里的偏移不同，QueryInterface 必须按接口分别取地址，否则资源管理器会调错函数并静默禁用扩展。
    STDMETHODIMP QueryInterface(REFIID interfaceId, void **object) override
    {
        if (object == nullptr) return E_POINTER;
        *object = nullptr;

        if (IsEqualIID(interfaceId, IID_IUnknown))
        {
            *object = static_cast<IContextMenu *>(this);
            AddRef();
            return S_OK;
        }
        if (IsEqualIID(interfaceId, IID_IShellExtInit))
        {
            *object = static_cast<IShellExtInit *>(this);
            AddRef();
            return S_OK;
        }
        if (IsEqualIID(interfaceId, IID_IContextMenu))
        {
            *object = static_cast<IContextMenu *>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        LONG remaining = InterlockedDecrement(&m_refCount);
        if (remaining == 0) delete this;
        return static_cast<ULONG>(remaining);
    }

    // Initialize 只记录选区，不做任何耗时操作：它跑在资源管理器的界面线程上。
    // 只认 dataObject：本组件不对文件夹空白处出菜单（空白处没有选中项，压缩/解压无从谈起），
    // 因此不再注册 Directory\Background 挂载点，也不处理 pidlFolder。
    STDMETHODIMP Initialize(PCIDLIST_ABSOLUTE pidlFolder, LPDATAOBJECT dataObject, HKEY hkeyProgID) override try
    {
        (void)hkeyProgID;
        (void)pidlFolder;

        m_paths.clear();

        if (dataObject != nullptr)
        {
            std::vector<std::wstring> selected;
            if (ReadSelectedPaths(dataObject, selected) && !selected.empty())
            {
                m_paths.swap(selected);
            }
        }

        return S_OK;
    }
    catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }

    // 返回值是「加进去的菜单项个数」而不是 S_OK，返回 0 等于告诉资源管理器这里没有菜单项。
    STDMETHODIMP QueryContextMenu(HMENU menu, UINT indexMenu, UINT idCmdFirst, UINT idCmdLast, UINT flags) override try
    {
        m_hasQueriedCommands = false;
        m_hasCompressCommand = false;
        m_hasExtractCommand = false;
        if (menu == nullptr || idCmdFirst > idCmdLast) return E_INVALIDARG;

        std::vector<std::wstring> usable;
        for (const std::wstring &path : m_paths)
        {
            if (IsRealFileOrFolder(path.c_str())) usable.push_back(path);
        }
        if (usable.empty()) return static_cast<HRESULT>(0);

        if ((flags & CMF_DEFAULTONLY) != 0) return static_cast<HRESULT>(0);

        m_paths.swap(usable);

        wchar_t compress[64] = {};
        wchar_t extract[64] = {};
        int compressId = kStringCompressDefault;
        int extractId = kStringExtractDefault;

        std::wstring language = ReadConfiguredLanguage();
        if (_wcsicmp(language.c_str(), L"zh-CN") == 0)
        {
            compressId = kStringCompressZhCN;
            extractId = kStringExtractZhCN;
        }
        else if (_wcsicmp(language.c_str(), L"zh-TW") == 0)
        {
            compressId = kStringCompressZhTW;
            extractId = kStringExtractZhTW;
        }

        // 资源缺失时 LoadStringW 返回 0 且把缓冲写成空串 —— 菜单里就会出现两个空项。
        // 退回内置英文默认段，至少菜单可读。
        //
        // **回退本身的返回值也必须检查。**（D2-104）
        //
        // 上一轮 D2-028 只补了「主资源缺失 → 回退」这一层，回退那次调用却没有判返回值。
        // 若默认段（301/302）也缺失，`compress` / `extract` 仍是零初始化空串 ——
        // **又出现两个空菜单项**，原缺陷只是下沉了一层。
        // 现在回退仍失败时改用编译期常量，保证菜单项文字永远非空。
        if (LoadStringW(g_module, compressId, compress, 64) == 0
            && LoadStringW(g_module, kStringCompressDefault, compress, 64) == 0)
        {
            wcscpy_s(compress, 64, L"Compress with Auto7z");
        }
        if (LoadStringW(g_module, extractId, extract, 64) == 0
            && LoadStringW(g_module, kStringExtractDefault, extract, 64) == 0)
        {
            wcscpy_s(extract, 64, L"Extract with Auto7z");
        }

        UINT highest = 0;

        MENUITEMINFOW item = {};
        item.cbSize = sizeof(item);
        item.fMask = MIIM_STRING | MIIM_ID;
        item.hSubMenu = nullptr;

        HBITMAP bitmap = LoadMainMenuBitmap();
        if (bitmap != nullptr)
        {
            item.fMask |= MIIM_BITMAP;
            item.hbmpItem = bitmap;
        }

        item.wID = idCmdFirst + kCmdCompress;
        item.dwTypeData = compress;
        if (InsertMenuItemW(menu, indexMenu, TRUE, &item))
        {
            highest = kCmdCompress + 1;
            m_hasCompressCommand = true;
        }

        // 第二项只有在调用方授予的 ID 区间容得下时才插入，否则会越界占用
        // 别的扩展的 ID（资源的 ID 空间由宿主统一分配，越界等于破坏别人的菜单）。
        //
        // **比较必须防整数回绕。**（D2-107）
        //
        // 上一轮 D2-031 的守卫写的是 `idCmdFirst + kCmdExtract <= idCmdLast`。
        // 两者都是 `UINT`：`idCmdFirst == 0xFFFFFFFF` 时 `+ 1` 回绕成 0，
        // 于是 `0 <= idCmdLast` **恒真**，守卫形同虚设 —— 接着
        // `item.wID = idCmdFirst + kCmdExtract` 同样回绕成 0，
        // **占用了别的扩展的 ID 空间**。
        //
        // 改用不溢出的写法：先判 `idCmdLast` 相对 `idCmdFirst` 的余量。
        // `idCmdFirst > idCmdLast` 已在函数开头拒绝，这里两边相减不会下溢。
        if (idCmdLast - idCmdFirst >= kCmdExtract)
        {
            item.wID = idCmdFirst + kCmdExtract;
            item.dwTypeData = extract;
            if (InsertMenuItemW(menu, indexMenu + 1, TRUE, &item))
            {
                highest = kCmdExtract + 1;
                m_hasExtractCommand = true;
            }
        }

        m_hasQueriedCommands = m_hasCompressCommand || m_hasExtractCommand;
        return static_cast<HRESULT>(highest);
    }
    catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }

    // 压缩与解压只是模式开关不同，两者的启动与传参路径完全共用。
    STDMETHODIMP InvokeCommand(LPCMINVOKECOMMANDINFO info) override try
    {
        if (info == nullptr) return E_INVALIDARG;
        if (m_paths.empty()) return E_FAIL;

        UINT slot = kCmdCompress;
        if (FindCommandSlot(info, &slot) != S_OK
            || ResolveCommandSlot(slot, &slot) != S_OK) return E_FAIL;

        const wchar_t *modeSwitch = (slot == kCmdExtract) ? L"-uz" : L"-z";
        if (!LaunchAuto7z(m_paths, modeSwitch))
        {
            return E_FAIL;
        }
        return S_OK;
    }
    catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
    catch (...) { return E_FAIL; }

    // 谓词名要能被脚本与资源管理器的「验证」查询命中，因此按 A / W 两种形态各答一次。
    STDMETHODIMP GetCommandString(UINT_PTR id, UINT type, UINT *reserved, LPSTR buffer, UINT bufferChars) override
    {
        (void)reserved;

        // Windows SDK 规定 id 是相对 idCmdFirst 的菜单项偏移，不是绝对命令 ID。
        // 只接受本扩展授予的两个槽位，越界直接拒绝。
        UINT slot = kCmdCompress;
        if (ResolveCommandSlot(id, &slot) != S_OK) return E_INVALIDARG;

        if (type & GCS_UNICODE)
        {
            if (type != GCS_VERBW && type != GCS_VALIDATEW) return E_NOTIMPL;

            const wchar_t *verb = (slot == kCmdExtract) ? kVerbExtract : kVerbCompress;
            if (type == GCS_VALIDATEW) return S_OK;

            if (buffer == nullptr || bufferChars == 0) return E_INVALIDARG;
            return StringCchCopyW(reinterpret_cast<wchar_t *>(buffer), bufferChars, verb);
        }

        if (type == GCS_VALIDATEA) return S_OK;
        if (type != GCS_VERBA) return E_NOTIMPL;

        {
            const wchar_t *verb = (slot == kCmdExtract) ? kVerbExtract : kVerbCompress;
            int written = WideCharToMultiByte(CP_ACP, 0, verb, -1, buffer,
                                              static_cast<int>(bufferChars), nullptr, nullptr);
            return (written > 0) ? S_OK : E_FAIL;
        }
    }

private:
    HRESULT ResolveCommandSlot(UINT_PTR id, UINT *slot)
    {
        if (slot == nullptr) return E_POINTER;
        if (!m_hasQueriedCommands
            || (id == kCmdCompress && !m_hasCompressCommand)
            || (id == kCmdExtract && !m_hasExtractCommand)
            || id > kCmdExtract) return E_INVALIDARG;
        *slot = static_cast<UINT>(id);
        return S_OK;
    }

    // 调用方可能传字符串谓词，也可能传菜单项下标，两种都要认；下标越界即视为无效命令。
    HRESULT FindCommandSlot(LPCMINVOKECOMMANDINFO info, UINT *slot)
    {
        LPCMINVOKECOMMANDINFOEX infoEx = nullptr;
        if (info->cbSize == sizeof(CMINVOKECOMMANDINFOEX) &&
            (info->fMask & CMIC_MASK_UNICODE) != 0)
        {
            infoEx = reinterpret_cast<LPCMINVOKECOMMANDINFOEX>(info);

            // lpVerbW 是 NULL 时不能落到下标分支：LOWORD(NULL) 等于 0，会被当成「压缩」，
            // 于是点「解压」也压缩。调用方置了 Unicode 位却只填了 ANSI 的 lpVerb 时就是这种形态，
            // 这里改按 lpVerb 判，两者都拿不到有效槽位就失败关闭。
            if (infoEx->lpVerbW == nullptr) return FindAnsiCommandSlot(info->lpVerb, slot);

            if (!IS_INTRESOURCE(infoEx->lpVerbW))
            {
                if (wcscmp(infoEx->lpVerbW, kVerbExtract) == 0)
                {
                    *slot = kCmdExtract;
                    return S_OK;
                }
                if (wcscmp(infoEx->lpVerbW, kVerbCompress) == 0)
                {
                    *slot = kCmdCompress;
                    return S_OK;
                }
                return E_FAIL;
            }

            UINT index = LOWORD(reinterpret_cast<ULONG_PTR>(infoEx->lpVerbW));
            if (index > kCmdExtract) return E_FAIL;
            *slot = index;
            return S_OK;
        }

        return FindAnsiCommandSlot(info->lpVerb, slot);
    }

    // ANSI 调用既接受菜单槽位，也接受 GetCommandString 返回的规范谓词。
    //
    // 注意：这里**不能**把 nullptr 当成「无效命令」。在 ANSI 形态下，调用方就是用
    // lpVerb = MAKEINTRESOURCE(0) 来表示「第 0 项」，而 MAKEINTRESOURCE(0) 的值
    // 恰好等于 nullptr —— 索引 0 与空指针在 Win32 的这套编码里本来就无法区分。
    // 于是 lpVerb == NULL 的唯一合理含义就是「压缩」，这是菜单项 0 的正常调用，
    // 不是「调用方什么都没给」。真正的失败关闭发生在 Unicode 分支：那里
    // lpVerbW 与 lpVerb 都为空时按第 0 项处理同样是既定语义，而字符串谓词无法
    // 匹配到任何槽位时才返回 E_FAIL（见 FindCommandSlot）。
    HRESULT FindAnsiCommandSlot(LPCSTR verb, UINT *slot)
    {
        if (!IS_INTRESOURCE(verb))
        {
            wchar_t wideVerb[32];
            if (MultiByteToWideChar(CP_ACP, 0, verb, -1, wideVerb, ARRAYSIZE(wideVerb)) == 0)
                return E_FAIL;
            if (wcscmp(wideVerb, kVerbExtract) == 0) *slot = kCmdExtract;
            else if (wcscmp(wideVerb, kVerbCompress) == 0) *slot = kCmdCompress;
            else return E_FAIL;
            return S_OK;
        }

        UINT value = LOWORD(reinterpret_cast<ULONG_PTR>(verb));
        if (value > kCmdExtract) return E_FAIL;

        *slot = value;
        return S_OK;
    }

    std::vector<std::wstring> m_paths;
    LONG m_refCount;
    bool m_hasCompressCommand = false;
    bool m_hasExtractCommand = false;
    bool m_hasQueriedCommands = false;
};

// 类工厂负责按 CLSID 造出菜单对象，聚合请求一律拒绝，本组件不支持聚合。
class CShellClassFactory : public IClassFactory
{
public:
    CShellClassFactory() : m_refCount(1)
    {
        AddObjectRef();
    }

    virtual ~CShellClassFactory()
    {
        ReleaseObjectRef();
    }

    STDMETHODIMP QueryInterface(REFIID interfaceId, void **object) override
    {
        if (object == nullptr) return E_POINTER;
        *object = nullptr;

        if (IsEqualIID(interfaceId, IID_IUnknown) || IsEqualIID(interfaceId, IID_IClassFactory))
        {
            *object = static_cast<IClassFactory *>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        LONG remaining = InterlockedDecrement(&m_refCount);
        if (remaining == 0) delete this;
        return static_cast<ULONG>(remaining);
    }

    STDMETHODIMP CreateInstance(IUnknown *outer, REFIID interfaceId, void **object) override
    {
        if (object == nullptr) return E_POINTER;
        *object = nullptr;

        if (outer != nullptr) return CLASS_E_NOAGGREGATION;

        CShellContextMenu *instance = new (std::nothrow) CShellContextMenu();
        if (instance == nullptr) return E_OUTOFMEMORY;

        HRESULT result = instance->QueryInterface(interfaceId, object);
        instance->Release();
        return result;
    }

    STDMETHODIMP LockServer(BOOL lock) override
    {
        if (lock) InterlockedIncrement(&g_lockCount);
        else InterlockedDecrement(&g_lockCount);
        return S_OK;
    }

private:
    LONG m_refCount;
};


// 注册表写入集中在这一处，成功与否用返回值表达，调用方据此决定是否上报注册失败。
//
// 一律带 KEY_WOW64_64KEY：组件是 x64 的，注册表写点必须落在 64 位视图里。
// 否则 32 位进程调用 DllRegisterServer 时会被重定向到 Wow6432Node，
// 64 位资源管理器去正规视图里找 CLSID 自然找不到，菜单静默消失。
bool WriteStringValue(HKEY root, const wchar_t *path, const wchar_t *name, const wchar_t *value)
{
    HKEY key = nullptr;
    LONG result = RegCreateKeyExW(root, path, 0, nullptr, REG_OPTION_NON_VOLATILE,
                                  KEY_WRITE | KEY_WOW64_64KEY, nullptr, &key, nullptr);
    if (result != ERROR_SUCCESS) return false;

    result = RegSetValueExW(key, name, 0, REG_SZ,
                            reinterpret_cast<const BYTE *>(value),
                            static_cast<DWORD>((wcslen(value) + 1) * sizeof(wchar_t)));
    RegCloseKey(key);
    return result == ERROR_SUCCESS;
}

// 递归删除要自下而上：先清空子键再删自己，否则 RegDeleteKey 会因为还有子键而失败。
// 返回 true 表示「已删除或本来就不存在」，false 表示「存在但删不掉」。
bool DeleteKeyTree(HKEY root, const wchar_t *path)
{
    HKEY key = nullptr;
    LONG openResult = RegOpenKeyExW(root, path, 0, KEY_WRITE | KEY_READ | KEY_WOW64_64KEY, &key);
    // 键本来就不存在等于「已经注销」，按成功处理；打不开（权限等）才是失败。
    if (openResult == ERROR_FILE_NOT_FOUND) return true;
    if (openResult != ERROR_SUCCESS) return false;

    {   // 子键名最长 255 字符，缓冲留 256 并每轮复位长度：RegEnumKeyEx 失败时会
        // 把需要的长度写回 subNameChars，不复位会让下一轮带着错误长度继续枚举。
        wchar_t subName[256];
        while (true)
        {
            DWORD subNameChars = 256;
            LONG enumerated = RegEnumKeyExW(key, 0, subName, &subNameChars, nullptr, nullptr, nullptr, nullptr);
            if (enumerated == ERROR_NO_MORE_ITEMS) break;

            // ERROR_MORE_DATA 表示名字比缓冲长。本产品不会创建这种子键，但也不能就此
            // 当成「枚举结束」：那样后面的子键全被漏掉，父键必然删不掉，
            // 注销就退化成一次没人知道的半清理。按失败处理，把问题暴露出去。
            if (enumerated != ERROR_SUCCESS)
            {
                RegCloseKey(key);
                return false;
            }

            // 递归失败必须立刻停下：删不掉的子键仍然是索引 0 的那个子键，
            // 继续下一轮会取到同一个名字、再递归一次 —— 在权限不足或键被占用时
            // 这就是一个不会结束的循环，最终只能靠调用方的超时把整个进程杀掉。
            if (!DeleteKeyTree(root, (std::wstring(path) + L"\\" + subName).c_str()))
            {
                RegCloseKey(key);
                return false;
            }
        }
    }

    RegCloseKey(key);
    LONG deleteResult = RegDeleteKeyExW(root, path, KEY_WOW64_64KEY, 0);
    return deleteResult == ERROR_SUCCESS || deleteResult == ERROR_FILE_NOT_FOUND;
}

bool DeleteRegValueWithoutWriteAccess(HKEY root, const wchar_t *subKeyPath, const wchar_t *valueName);

// 只删值不删键：值可能被别的组件共用，键本身留给后续注册继续使用。
// 返回值要能区分「本来就没有」与「有但删不掉」：前者是正常的注销结果，后者必须上报，
// 否则会留下一个 Approved 项指向已不存在的组件。
//
// 这里**不能**只凭「打不开写权限」就判失败：Approved 键的写权限只给管理员，
// 普通账户注销时连打开都会拿到 ERROR_ACCESS_DENIED，而那个值其实压根不存在 ——
// 把这种情况报成失败，会让本来干净的系统被谎报为「注销不干净」。
bool DeleteRegValue(HKEY root, const wchar_t *subKeyPath, const wchar_t *valueName)
{
    HKEY key = nullptr;
    // 与写入侧对齐：写入一律带 KEY_WOW64_64KEY，删除也必须落在 64 位视图里。
    LONG openResult = RegOpenKeyExW(root, subKeyPath, 0, KEY_SET_VALUE | KEY_WOW64_64KEY, &key);

    // 键不存在，值自然也不存在，按成功处理。
    if (openResult == ERROR_FILE_NOT_FOUND) return true;

    if (openResult == ERROR_ACCESS_DENIED) return DeleteRegValueWithoutWriteAccess(root, subKeyPath, valueName);

    if (openResult != ERROR_SUCCESS) return false;

    LONG deleteResult = RegDeleteValueW(key, valueName);
    RegCloseKey(key);

    return deleteResult == ERROR_SUCCESS || deleteResult == ERROR_FILE_NOT_FOUND;
}

// 没有写权限时的退路：只确认「这个值到底在不在」。
// 键本身在 HKLM 下，读权限是敞开的；读得到就足以判断，读不到就如实报失败。
bool DeleteRegValueWithoutWriteAccess(HKEY root, const wchar_t *subKeyPath, const wchar_t *valueName)
{
    HKEY key = nullptr;
    if (RegOpenKeyExW(root, subKeyPath, 0, KEY_QUERY_VALUE | KEY_WOW64_64KEY, &key) != ERROR_SUCCESS) return false;

    LONG queryResult = RegQueryValueExW(key, valueName, nullptr, nullptr, nullptr, nullptr);
    RegCloseKey(key);

    // 读得到「没有这个值」：本来就不存在，无需删除，这算成功。
    if (queryResult == ERROR_FILE_NOT_FOUND) return true;

    // 值确实在，却没有写权限删它 —— 这才是真正的失败。
    return false;
}

// 挂载点是产品的注册契约：文件、文件夹、Folder 三类，缺一个都算失败。
// 不注册 Directory\Background：文件夹空白处没有选中项，压缩/解压无从谈起。
// 注册时三个挂载点必须**全部**写入成功，注销时必须**全部**清除干净，缺一个都算失败。
bool RegisterHandlers(bool set)
{
    static const wchar_t *kTypes[] = {L"*", L"Directory", L"Folder"};
    const int kTypeCount = static_cast<int>(sizeof(kTypes) / sizeof(kTypes[0]));

    wchar_t clsid[64];
    FormatClassId(clsid, 64);

    int succeeded = 0;
    for (const wchar_t *type : kTypes)
    {
        std::wstring path = std::wstring(L"Software\\Classes\\")
            + type + L"\\shellex\\ContextMenuHandlers\\" + kHandlerKeyName;
        if (set)
        {
            if (WriteStringValue(kMachineClasses, path.c_str(), nullptr, clsid))
            {
                succeeded++;
            }
            else
            {
                OutputDebugStringW(L"Auto7z: 菜单挂载点写入失败\r\n");
            }
        }
        else
        {
            if (DeleteKeyTree(kMachineClasses, path.c_str()))
            {
                succeeded++;
            }
            else
            {
                OutputDebugStringW(L"Auto7z: 菜单挂载点删除失败\r\n");
            }
        }
    }

    return succeeded == kTypeCount;
}

}


void ReleaseCachedGdiObjects()
{
    if (g_mainIconCache != nullptr)
    {
        DestroyIcon(g_mainIconCache);
        g_mainIconCache = nullptr;
    }
    if (g_mainMenuBitmapCache != nullptr)
    {
        DeleteObject(g_mainMenuBitmapCache);
        g_mainMenuBitmapCache = nullptr;
    }
}

// DllMain 只存模块句柄并关掉线程通知，不做任何可能死锁的活。
extern "C" BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;

    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

// 类对象按 CLSID 精确匹配，不认识的 CLSID 一律报 CLASS_E_CLASSNOTAVAILABLE。
extern "C" HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID classId, REFIID interfaceId, void **object)
{
    if (object == nullptr) return E_POINTER;
    *object = nullptr;

    if (!IsEqualIID(classId, kClassId)) return CLASS_E_CLASSNOTAVAILABLE;

    CShellClassFactory *factory = new (std::nothrow) CShellClassFactory();
    if (factory == nullptr) return E_OUTOFMEMORY;

    HRESULT result = factory->QueryInterface(interfaceId, object);

    factory->Release();
    return result;
}

// 对象引用、锁计数与待交接句柄都归零才允许卸载，缺一项都会让下次右键找不到已加载的组件。
extern "C" HRESULT STDAPICALLTYPE DllCanUnloadNow()
{
    bool idle = ReadLong(&g_refCount) == 0
             && ReadLong(&g_lockCount) == 0
             && ReadLong(&g_pendingHandoffs) == 0;

    if (idle) ReleaseCachedGdiObjects();
    return idle ? S_OK : S_FALSE;
}

// 注册要写 CLSID、Approved 列表与三个挂载点；任何一步失败都整次按失败上报。
// 全部落在 HKLM\Software\Classes 之下（见 kMachineHive 的说明），不用 HKCR。
extern "C" HRESULT STDAPICALLTYPE DllRegisterServer() try
{
    // **动态缓冲（BUG-05）。** 早先是
    //     wchar_t dllPath[MAX_PATH];
    //     DWORD n = GetModuleFileNameW(g_module, dllPath, MAX_PATH);
    //     if (n == 0 || n >= MAX_PATH) return SELFREG_E_CLASS;
    // 组件被装到超过 260 字符的路径时，注册**整体失败**，
    // 而且失败原因（路径太长）完全不可见 —— 用户只看到「注册没成功」。
    std::wstring dllPath;
    {
        DWORD capacity = MAX_PATH;
        bool ok = false;
        for (int attempt = 0; attempt < 8 && !ok; attempt++)
        {
            std::vector<wchar_t> buffer(capacity, L'\0');
            DWORD length = GetModuleFileNameW(g_module, &buffer[0], capacity);

            if (length == 0) break;

            if (length < capacity)
            {
                dllPath.assign(&buffer[0], length);
                ok = true;
                break;
            }

            if (capacity > 0x10000) break;
            capacity *= 2;
        }

        if (!ok || dllPath.empty()) return SELFREG_E_CLASS;
    }

    wchar_t clsid[64];
    FormatClassId(clsid, 64);

    std::wstring classPath = std::wstring(kClassesPrefix) + L"CLSID\\" + clsid;
    if (!WriteStringValue(kMachineHive, classPath.c_str(), nullptr, kClassName))
        return SELFREG_E_CLASS;

    std::wstring inprocPath = classPath + L"\\InprocServer32";
    if (!WriteStringValue(kMachineHive, inprocPath.c_str(), nullptr, dllPath.c_str()))
        return SELFREG_E_CLASS;

    // ThreadingModel 写失败同样是注册失败：缺了它 COM 会假设 Single，
    // 而本组件是 Apartment，行为会悄悄变成每次调用都走主线程。
    if (!WriteStringValue(kMachineHive, inprocPath.c_str(), L"ThreadingModel", L"Apartment"))
        return SELFREG_E_CLASS;

    if (!WriteStringValue(HKEY_LOCAL_MACHINE,
                          L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved",
                          clsid, kClassName))
    {
        return SELFREG_E_CLASS;
    }

    if (!RegisterHandlers(true)) return SELFREG_E_CLASS;

    std::wstring exePath;
    if (GetMainExePath(exePath))
    {
        // 登记主程序路径失败不影响「菜单能不能用」——LaunchAuto7z 会用 dll 同目录回退，
        // 所以这里只记调试输出，不把整次注册判死。
        if (!WriteStringValue(kMachineHive, GetMainExeValueKey().c_str(), L"MainExePath", exePath.c_str()))
            OutputDebugStringW(L"Auto7z: 主程序路径登记失败，将回退到 dll 同目录查找\r\n");
    }

    return S_OK;
}
catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
catch (...) { return E_FAIL; }

// 注销的顺序与注册相反：先摘挂载点再删 CLSID，避免中途失败留下指向不存在组件的菜单。
// 返回值如实反映处理结果，不再恒为 S_OK —— 删不掉却报成功，调用方会以为系统已经干净。
//
// 这里**每一**步的返回值都参与最终判定。早先只检查了挂载点：挂载点删干净、
// 但 CLSID 或 Approved 项删不掉时依旧返回 S_OK，调用方拿到 0 就报告「已注销」，
// 而注册表里还留着指向本组件的残留 —— 这正是本轮要消灭的「虚假成功」。
extern "C" HRESULT STDAPICALLTYPE DllUnregisterServer() try
{
    // 三项都跑完再下结论，不短路：注销是「尽量清干净」的操作，
    // 因为前一项失败就跳过后面几项，会让残留比实际需要的更多。
    bool mountsCleared = RegisterHandlers(false);

    wchar_t clsid[64];
    FormatClassId(clsid, 64);

    std::wstring classPath = std::wstring(kClassesPrefix) + L"CLSID\\" + clsid;
    bool inprocCleared = DeleteKeyTree(kMachineHive, (classPath + L"\\InprocServer32").c_str());
    bool classCleared = DeleteKeyTree(kMachineHive, classPath.c_str());
    bool approvedCleared = DeleteRegValue(HKEY_LOCAL_MACHINE,
                                          L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved",
                                          clsid);

    if (!mountsCleared || !inprocCleared || !classCleared || !approvedCleared)
    {
        // 留下可追踪的记录：调用方只能看到 SELFREG_E_CLASS，分不清是哪一项卡住的。
        OutputDebugStringW(L"Auto7z: 注销未完全成功（挂载点/CLSID/InprocServer32/Approved 至少一项清理失败）\r\n");
        return SELFREG_E_CLASS;
    }

    return S_OK;
}
catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
catch (...) { return E_FAIL; }

// 主程序把自身路径写进登记项，外壳扩展启动子进程时优先用它，便携拷贝也能跟着走。
extern "C" HRESULT STDAPICALLTYPE DllSetMainExePath(LPCWSTR path) try
{
    if (path == nullptr || *path == L'\0') return E_INVALIDARG;

    if (!WriteStringValue(kMachineHive, GetMainExeValueKey().c_str(), L"MainExePath", path))
        return SELFREG_E_CLASS;
    return S_OK;
}
catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
catch (...) { return E_FAIL; }

// 语言值写在 HKCU，组件下次建菜单时按它挑字符串资源。
extern "C" HRESULT STDAPICALLTYPE DllSetLanguage(LPCWSTR language)
{
    if (language == nullptr || *language == L'\0') return E_INVALIDARG;

    if (!WriteStringValue(HKEY_CURRENT_USER, kLanguageValueKey, L"Language", language))
        return SELFREG_E_CLASS;

    return S_OK;
}

// 清掉登记项与它所在的键：留着空键会让后续查询读到空路径。
//
// 返回值必须如实反映：「删不掉却报 S_OK」正是 DllUnregisterServer 上方注释
// 批评的那种虚假成功 —— 调用方拿到 0 就报告「已清理」，而注册表里还留着
// 一个指向旧主程序的 MainExePath，下次右键仍会去启动那个已经不存在的 exe。
//
// 两步分开判：值的删除走 DeleteRegValue（它区分「本来就没有」与「删不掉」），
// 键的删除单独判 —— 键里可能还有别的值，删不掉不算致命，但同样要如实报出来。
extern "C" HRESULT STDAPICALLTYPE DllRemoveMainExePath() try
{
    std::wstring valuePath = GetMainExeValueKey();

    bool valueGone = DeleteRegValue(kMachineHive, valuePath.c_str(), L"MainExePath");

    // 键删不掉可能是「里面还有别的值」或「根本没权限」，两种都不该报成功：
    // 前者说明我们留下了残骸，后者说明我们连状态都清不干净。
    // ERROR_FILE_NOT_FOUND 视为成功（键本来就不存在）。
    LONG keyResult = RegDeleteKeyExW(kMachineHive, valuePath.c_str(), KEY_WOW64_64KEY, 0);
    bool keyGone = (keyResult == ERROR_SUCCESS || keyResult == ERROR_FILE_NOT_FOUND);

    if (!valueGone || !keyGone)
    {
        OutputDebugStringW(L"Auto7z: 清理主程序路径登记未完全成功（值或键删除失败）\r\n");
        return SELFREG_E_CLASS;
    }

    return S_OK;
}
catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
catch (...) { return E_FAIL; }
