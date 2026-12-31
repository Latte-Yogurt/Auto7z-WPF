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
#include <climits>
#include <ktmw32.h>
#pragma comment(lib, "KtmW32.lib")
#pragma comment(lib, "version.lib")

// 主要内部实现放在匿名命名空间以避免重名；对外的 Dll* 导出见 ShellExtension.def。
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

// 主入口优先取有效的登记路径，否则退回 DLL 同目录的默认文件；再在入口旁查找图形版。
const wchar_t kMainExeName[] = L"Auto7z.exe";

const wchar_t kGuiExeName[] = L"Auto7zGUI.exe";

const wchar_t kHandlerKeyName[] = L"Auto7z";

HMODULE g_module = nullptr;

// 不同 STA 共享活动计数和缓存。用同一把不可重入锁保护它们；锁内不调外部 API、
// 不创建或销毁 GDI 对象，也不等待交接。单个 COM 对象自己的引用计数仍使用 Interlocked。
SRWLOCK g_activityLock = SRWLOCK_INIT;
struct ActivityGuard
{
    ActivityGuard() noexcept { AcquireSRWLockExclusive(&g_activityLock); }
    ~ActivityGuard() { ReleaseSRWLockExclusive(&g_activityLock); }
    ActivityGuard(const ActivityGuard &) = delete;
    ActivityGuard &operator=(const ActivityGuard &) = delete;
};

LONG g_refCount = 0;
LONG g_lockCount = 0;

// 待交接的子进程数计入 DllCanUnloadNow 的判定，否则资源管理器会在子进程还没取数据时卸载组件。
LONG g_pendingHandoffs = 0;
bool g_releasingCache = false;

void ChangeActivity(LONG &counter, LONG delta) noexcept
{
    ActivityGuard guard;
    counter += delta;
}

bool IsIdleLocked() noexcept
{
    return g_refCount == 0 && g_lockCount == 0 && g_pendingHandoffs == 0;
}

// 栈作用域持有资源，C++ 分配失败时也会释放。
struct ScopedHandle
{
    HANDLE value;
    explicit ScopedHandle(HANDLE handle) : value(handle) {}
    ScopedHandle(const ScopedHandle &) = delete;
    ScopedHandle &operator=(const ScopedHandle &) = delete;
    ~ScopedHandle() { if (value != nullptr && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
};
struct ScopedRegistryKey
{
    HKEY value = nullptr;
    ScopedRegistryKey() = default;
    ScopedRegistryKey(const ScopedRegistryKey &) = delete;
    ScopedRegistryKey &operator=(const ScopedRegistryKey &) = delete;
    ~ScopedRegistryKey() { if (value) RegCloseKey(value); }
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
inline void AddObjectRef() { ChangeActivity(g_refCount, 1); }
inline void ReleaseObjectRef() { ChangeActivity(g_refCount, -1); }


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
// 所以机器级登记统一用 HKLM + KEY_WOW64_64KEY，与 ProductKey 的事务读写保持一致。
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

// 从组件自身的加载位置推目录，在登记路径不可用时供同目录回退查找。
//
// **改成动态缓冲（BUG-05）。** 早先这里是
//     bool GetModuleDirectory(wchar_t *buffer, size_t bufferChars)
// 由调用方传 `wchar_t[MAX_PATH]`。安装目录超过 260 字符时：
//   · GetModuleFileNameW 返回被截断的长度，
//   · `length >= bufferChars` 成立 → 本函数返回 false，
//   · 于是「按同目录找主程序」整条回退路径失效，右键菜单直接不出现。
// 即便本函数内部改用动态缓冲也没用 —— 截断发生在「写进调用方固定数组」那一步。
// 现在返回 std::wstring，容量随实际长度扩容，260 字符不再是上限。
std::wstring ModulePath()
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

        if (length < capacity) return std::wstring(&buffer[0], length);

        // 被截断：容量翻倍。
        // 从 MAX_PATH（260）起最多调用 8 次，最后一次的缓冲容量为 33,280 个 wchar_t。
        if (capacity > 0x10000) break;
        capacity *= 2;
    }

    return std::wstring();
}

std::wstring GetModuleDirectory()
{
    std::wstring path = ModulePath();
    auto slash = path.find_last_of(L'\\');
    return slash == std::wstring::npos ? std::wstring() : path.substr(0, slash);
}

// 优先读取登记的主程序路径；改名或移动后须更新登记，旧值不会自动跟随。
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
// 注册侧（DllInstall / DllRegisterServer）写的都是 HKLM，读侧必须对齐，
// 并显式带 KEY_WOW64_64KEY 选择 64 位视图，与机器级登记的写入侧一致。
bool ReadRegisteredExePath(std::wstring &path)
{
    ScopedRegistryKey key;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, GetMainExeValueKey().c_str(), 0,
                      KEY_READ | KEY_WOW64_64KEY, &key.value) != ERROR_SUCCESS)
        return false;

    DWORD type = 0;
    DWORD size = 0;

    // 第一步：只问需要多少字节（缓冲区传 nullptr）。
    LONG probe = RegQueryValueExW(key.value, L"MainExePath", nullptr, &type, nullptr, &size);
    if (probe != ERROR_SUCCESS || type != REG_SZ || size < 2 * sizeof(wchar_t))
        return false;

    // size 是字节数。REG_SZ 必然按 wchar_t 对齐，奇数说明数据本身不可信。
    if ((size % sizeof(wchar_t)) != 0) return false;

    // 多分配一个字符做保险：注册表里的字符串理论上可能不带 NUL 终止符，
    // 显式多留一格并补 NUL，避免 assign 时越界读。
    std::vector<wchar_t> buffer(size / sizeof(wchar_t) + 1, L'\0');
    DWORD bufferBytes = static_cast<DWORD>(buffer.size() * sizeof(wchar_t));

    LONG result = RegQueryValueExW(key.value, L"MainExePath", nullptr, &type,
                                   reinterpret_cast<BYTE *>(&buffer[0]), &bufferBytes);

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
    ScopedRegistryKey key;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kLanguageValueKey, 0, KEY_READ | KEY_WOW64_64KEY, &key.value) != ERROR_SUCCESS)
        return L"";

    // 先探测字节数；两次查询间若增长，重新探测。无值、空值或读取失败才继续查配置。
    // 非空但损坏或过大的 REG_SZ 按不支持的语言处理，不让后备配置覆盖它。
    constexpr DWORD maxBytes = 1024 * 1024;
    for (int attempt = 0; attempt < 4; ++attempt)
    {
        DWORD type = 0, bytes = 0;
        if (RegQueryValueExW(key.value, L"Language", nullptr, &type, nullptr, &bytes) != ERROR_SUCCESS ||
            type != REG_SZ || bytes == 0) return L"";
        if (bytes > maxBytes || bytes % sizeof(wchar_t) != 0) return L"en-US";

        std::vector<wchar_t> buffer(bytes / sizeof(wchar_t) + 1);
        DWORD size = bytes;
        LONG result = RegQueryValueExW(key.value, L"Language", nullptr, &type,
                                       reinterpret_cast<BYTE *>(buffer.data()), &size);
        if (result == ERROR_MORE_DATA) continue;
        if (result != ERROR_SUCCESS || type != REG_SZ) return L"";
        if (size > bytes || size % sizeof(wchar_t) != 0) return L"en-US";

        // RegQueryValueExW 不保证尾 NUL。只在实际返回数据后补零，不接受中间截断的伪前缀。
        size_t length = size / sizeof(wchar_t);
        buffer[length] = L'\0';
        while (length && buffer[length - 1] == L'\0') --length;
        if (wmemchr(buffer.data(), L'\0', length)) return L"en-US";
        return std::wstring(buffer.data(), length);
    }
    return L"";
}


std::wstring ReadLanguageFromConfig(const std::wstring &path);

// 按 HKCU、本机目录、DLL 旁便携目录取首个非空值；不支持的值使用英文。
std::wstring ReadConfiguredLanguage()
{
    std::wstring fromRegistry = ReadLanguageFromRegistry();
    if (!fromRegistry.empty()) return fromRegistry;

    std::vector<std::wstring> candidates;

    // 使用系统分配的完整已知目录路径，不依赖固定 MAX_PATH 缓冲。
    std::wstring localAppData;
    PWSTR knownFolder = nullptr;
    HRESULT status = SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DEFAULT, nullptr, &knownFolder);
    std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> folder(knownFolder, &CoTaskMemFree);
    if (SUCCEEDED(status) && folder) localAppData.assign(folder.get());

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
    ScopedHandle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                  nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (file.value == INVALID_HANDLE_VALUE || file.value == nullptr) return L"";

    DWORD size = GetFileSize(file.value, nullptr);
    if (size == INVALID_FILE_SIZE || size == 0 || size > 1024 * 1024) return L"";

    std::vector<char> buffer(static_cast<size_t>(size) + 1, 0);
    DWORD read = 0;
    if (!ReadFile(file.value, buffer.data(), size, &read, nullptr)) return L"";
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

bool IsEntryFile(const std::wstring &path)
{
    DWORD attributes = GetFileAttributesW(path.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
}

// 注册表里的路径要先用 GetFileAttributes 验活，登记项可能是从旧机器搬过来的死路径。
//
// **用 std::wstring 输出路径（BUG-05）。** 早先是 `bool GetMainExePath(wchar_t*, size_t)`，
// 调用方一律传 `wchar_t[MAX_PATH]`：安装路径超过 260 字符时 `wcscpy_s` 返回截断错误，
// 本函数返回 false，右键菜单整条路径失效。现在仍返回 bool，但改用可扩容的输出参数，
// 「路径有多长」不再由调用方预先猜。
bool GetMainExePath(std::wstring &result)
{
    result.clear();

    std::wstring registered;
    if (ReadRegisteredExePath(registered))
    {
        if (IsEntryFile(registered))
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

    if (!IsEntryFile(path)) return false;

    result = path;
    return true;
}

// 把控制台版路径换成同目录的 GUI 版路径。
//
// **用 std::wstring 输出路径（BUG-05）**：bool 表示拼接是否成功，不再依赖调用方的固定缓冲。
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

// 命中时复用缓存，避免每次弹出菜单都抽取图标；并发创建或小图标不可用时可能多次抽取。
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

// 仅由活动菜单对象借用缓存，直到该对象释放前都不能回收。创建可能回调外部代码，
// 因此锁外创建，锁内择一发布，锁外销毁竞争中未被采用的句柄。
template<class Handle, class Create, class Destroy>
Handle LoadCachedGdiObject(Handle &cache, Create create, Destroy destroy)
{
    {
        ActivityGuard guard;
        if (cache != nullptr) return cache;
    }

    Handle candidate = create();
    Handle result;
    {
        ActivityGuard guard;
        if (cache == nullptr) cache = candidate;
        result = cache;
    }
    if (candidate != nullptr && candidate != result) destroy(candidate);
    return result;
}

HICON g_mainIconCache = nullptr;

HICON LoadMainIcon()
{
    return LoadCachedGdiObject(g_mainIconCache, LoadMainIconOnce, DestroyIcon);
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
    return LoadCachedGdiObject(g_mainMenuBitmapCache,
        [] { return IconToBitmap(LoadMainIcon(), kMenuIconSize); }, DeleteObject);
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
            // aoffset 是相对当前介质起点的字节偏移；缺少边界检查可能导致
            // 读取偏移表或遍历 PIDL 时越过已锁定的缓冲区。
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

                    std::vector<wchar_t> pathBuffer;
                    for (UINT i = 0; parent != nullptr && i < cida->cidl; i++)
                    {
                        if (cida->aoffset[i + 1] < headerBytes
                            || !IsBoundedPidl(base, mediumBytes, cida->aoffset[i + 1])) continue;

                        PCUIDLIST_RELATIVE child = reinterpret_cast<PCUIDLIST_RELATIVE>(
                            const_cast<BYTE *>(base + cida->aoffset[i + 1]));

                        PIDLIST_ABSOLUTE full = ILCombine(parent, child);
                        if (full == nullptr) continue;
                        std::unique_ptr<ITEMIDLIST, PidlDeleter> releasePidl(full);

                        // Ex 只返回 BOOL，短缓冲失败不能断定 PIDL 不可解析。保留首轮 W 回退，
                        // 再用可容纳 32767 个 UTF-16 单元与尾 NUL 的缓冲试 Ex；仍失败才略过该项。
                        for (DWORD capacity : {static_cast<DWORD>(MAX_PATH), 32768UL})
                        {
                            if (pathBuffer.size() < capacity) pathBuffer.resize(capacity);
                            pathBuffer[0] = L'\0';
                            if (!SHGetPathFromIDListEx(full, pathBuffer.data(), capacity, GPFIDL_DEFAULT)
                                && !(capacity == MAX_PATH && SHGetPathFromIDListW(full, pathBuffer.data())))
                                continue;

                            size_t length = wcsnlen_s(pathBuffer.data(), capacity);
                            if (length > 0 && length < capacity)
                            {
                                paths.emplace_back(pathBuffer.data(), length);
                                break;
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

// 写进共享内存的是一串以 \0 分隔的 UTF-16 路径；主程序按命令行识别协议并跳过首个标记字符。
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
    ChangeActivity(g_pendingHandoffs, -1);
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

// 成功后等待线程接管事件和映射；失败时由调用方先请求终止并等待子进程，再按作用域释放句柄。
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

    ChangeActivity(g_pendingHandoffs, 1);

    uintptr_t thread = _beginthreadex(nullptr, 0, WaitForChildHandoff, handoff, 0, nullptr);
    if (thread == 0)
    {
        ChangeActivity(g_pendingHandoffs, -1);
        FreeLibrary(handoff->module);
        delete handoff;
        return false;
    }

    CloseHandle(reinterpret_cast<HANDLE>(thread));
    return true;
}

// 先定位主入口，再优先使用其同目录下的 Auto7zGUI.exe；找不到图形版则使用已定位的入口。
bool LaunchAuto7z(const std::vector<std::wstring> &paths, const wchar_t *modeSwitch)
{
    if (paths.empty()) return false;

    std::wstring exePath;
    if (!GetMainExePath(exePath)) return false;

    std::wstring guiPath;
    if (BuildGuiExePath(exePath, guiPath) && IsEntryFile(guiPath))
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

    // Initialize 同步读取选区并解析路径；文件属性筛选留到 QueryContextMenu，不在这里启动任务。
    // 只认 dataObject：本组件不对文件夹空白处出菜单（空白处没有选中项，压缩/解压无从谈起），
    // 因此不再注册 Directory\Background 挂载点，也不处理 pidlFolder。
    STDMETHODIMP Initialize(PCIDLIST_ABSOLUTE pidlFolder, LPDATAOBJECT dataObject, HKEY hkeyProgID) override try
    {
        InvalidateCommandSlots();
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

    // 成功时返回已插入的最高相对槽位加一；仅解压项也返回 2，未插入则返回 0。
    STDMETHODIMP QueryContextMenu(HMENU menu, UINT indexMenu, UINT idCmdFirst, UINT idCmdLast, UINT flags) override try
    {
        InvalidateCommandSlots();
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
        // 别的扩展的 ID（菜单命令 ID 区间由宿主分配，与 DLL 内字符串资源 ID 无关）。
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
        if (buffer == nullptr || bufferChars == 0 || bufferChars > static_cast<UINT>(INT_MAX)) return E_INVALIDARG;

        {
            const wchar_t *verb = (slot == kCmdExtract) ? kVerbExtract : kVerbCompress;
            int written = WideCharToMultiByte(CP_ACP, 0, verb, -1, buffer,
                                              static_cast<int>(bufferChars), nullptr, nullptr);
            return (written > 0) ? S_OK : E_FAIL;
        }
    }

private:
    void InvalidateCommandSlots() noexcept
    {
        m_hasQueriedCommands = false;
        m_hasCompressCommand = false;
        m_hasExtractCommand = false;
    }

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
            // 这里改按 lpVerb 解码；两者都为空时按槽位 0 解码，执行前还要核对该槽位是否已授予。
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
    // 所以 ANSI 的 lpVerb == NULL 按第 0 项（压缩）解码；Unicode 的 lpVerbW 为空时
    // 也回退到这条 ANSI 路径。两条路径都拒绝未知谓词和越界下标，
    // ANSI 转换也可能失败。即使解码成功，InvokeCommand 仍须通过
    // ResolveCommandSlot 核对实际获授的槽位。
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
        ChangeActivity(g_lockCount, lock ? 1 : -1);
        return S_OK;
    }

private:
    LONG m_refCount;
};


// DllSetLanguage 用此函数写 HKCU 的语言值，按返回值报告成败。
//
// 这里显式选择 64 位视图，与 ReadLanguageFromRegistry 一致。
// 机器级 COM、挂载点与 Approved 登记不走此函数，而由 Registration 和 ProductKey
// 在事务内访问 HKLM 的 64 位视图，供 64 位资源管理器使用。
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

// 仅在注册/注销时使用此约束；运行期仍按已登记路径、同目录回退的顺序查找。
// 只接受规范本地绝对路径（包括长路径形式），不猜相对目录、设备名、UNC 或 ADS。
bool LocalPath(const std::wstring &path)
{
    const size_t drive = path.compare(0, 4, L"\\\\?\\") == 0 ? 4 : 0;
    if (path.size() < drive + 4 || path.size() > 32767 || path[drive + 1] != L':' ||
        path[drive + 2] != L'\\' || path.find_first_of(L"/\":*?<>|", drive + 2) != std::wstring::npos ||
        !((path[drive] >= L'A' && path[drive] <= L'Z') || (path[drive] >= L'a' && path[drive] <= L'z')))
        return false;
    for (size_t start = drive + 3; start < path.size(); )
    {
        auto end = path.find(L'\\', start);
        if (end == std::wstring::npos) end = path.size();
        if (end == start || path[end - 1] == L'.' || path[end - 1] == L' ') return false;
        start = end + 1;
    }
    return path.back() != L'\\';
}

std::wstring Parent(const std::wstring &path)
{
    return path.substr(0, path.find_last_of(L'\\') + 1);
}

bool IsDllPath(const std::wstring &path)
{
    return LocalPath(path) && _wcsicmp(path.c_str() + Parent(path).size(), L"Auto7zShell.dll") == 0;
}

bool IsExePath(const std::wstring &path)
{
    return LocalPath(path) && _wcsicmp(path.c_str() + path.size() - 4, L".exe") == 0;
}

// 路径必须与系统解析到的文件一致；拒绝链接/别名、目录及不明身份。
// 在整个事务中持有只共享读的文件句柄，不能只检查名字或一次 GetFileAttributes。
struct PinnedFile
{
    HANDLE file = INVALID_HANDLE_VALUE;
    PinnedFile() = default;
    PinnedFile(const PinnedFile &) = delete;
    PinnedFile &operator=(const PinnedFile &) = delete;
    ~PinnedFile() { if (file != INVALID_HANDLE_VALUE) CloseHandle(file); }

    bool Open(const std::wstring &path)
    {
        file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                           FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        BY_HANDLE_FILE_INFORMATION info = {};
        if (file == INVALID_HANDLE_VALUE || GetFileType(file) != FILE_TYPE_DISK ||
            !GetFileInformationByHandle(file, &info) ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) return false;
        const std::wstring expected = path.compare(0, 4, L"\\\\?\\") == 0 ? path : L"\\\\?\\" + path;
        std::vector<wchar_t> finalPath(expected.size() + 1);
        DWORD n = GetFinalPathNameByHandleW(file, finalPath.data(), static_cast<DWORD>(finalPath.size()),
                                            FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
        return n == expected.size() && CompareStringOrdinal(expected.c_str(), -1, finalPath.data(), -1, TRUE) == CSTR_EQUAL;
    }
};

// 允许用户改名，但只认本产品的两种主入口，不接受看门狗、目录或任意邻近 EXE。
// 版本资源是部署身份检查，不是数字签名；安装目录本身必须可信。
bool IsProductEntry(const std::wstring &path)
{
    DWORD kind = 0, ignored = 0;
    if (!GetBinaryTypeW(path.c_str(), &kind) || kind != SCS_64BIT_BINARY) return false;
    DWORD size = GetFileVersionInfoSizeW(path.c_str(), &ignored);
    if (!size || size > 1024 * 1024) return false;
    std::vector<BYTE> data(size);
    if (!GetFileVersionInfoW(path.c_str(), 0, size, data.data())) return false;
    struct Translation { WORD language, codePage; };
    void *raw = nullptr;
    UINT bytes = 0;
    if (!VerQueryValueW(data.data(), L"\\VarFileInfo\\Translation", &raw, &bytes) ||
        !raw || bytes < sizeof(Translation)) return false;
    const auto &translation = *static_cast<const Translation *>(raw);
    auto matches = [&](LPCWSTR field, LPCWSTR expected) {
        wchar_t key[96];
        if (FAILED(StringCchPrintfW(key, 96, L"\\StringFileInfo\\%04x%04x\\%s",
                                    translation.language, translation.codePage, field))) return false;
        void *value = nullptr;
        UINT chars = 0;
        return VerQueryValueW(data.data(), key, &value, &chars) && value && chars == wcslen(expected) + 1 &&
               !memcmp(value, expected, chars * sizeof(wchar_t));
    };
    return matches(L"ProductName", L"Auto7z_WPF") &&
           (matches(L"OriginalFilename", kMainExeName) || matches(L"OriginalFilename", kGuiExeName));
}

// 登记、按归属注销和旧导出共用同一组事务键；拒绝退到非事务式的先查后删。
struct RegistrationTransaction
{
    HANDLE tx = CreateTransaction(nullptr, nullptr, 0, 0, 0, 0, nullptr);
    RegistrationTransaction() = default;
    RegistrationTransaction(const RegistrationTransaction &) = delete;
    RegistrationTransaction &operator=(const RegistrationTransaction &) = delete;
    ~RegistrationTransaction()
    {
        if (tx == INVALID_HANDLE_VALUE) return;
        RollbackTransaction(tx);
        CloseHandle(tx);
    }
    HRESULT Commit()
    {
        if (!CommitTransaction(tx)) return SELFREG_E_CLASS;
        CloseHandle(tx);
        tx = INVALID_HANDLE_VALUE;
        return S_OK;
    }
};

struct Slot
{
    LPCWSTR name;
    std::wstring expected;
    std::wstring actual;
    bool present = false;
    Slot(LPCWSTR n, const std::wstring &v) : name(n), expected(v) {}

    bool Read(HKEY key)
    {
        DWORD type = 0, bytes = 0;
        LONG status = RegQueryValueExW(key, name, nullptr, &type, nullptr, &bytes);
        if (status == ERROR_FILE_NOT_FOUND) return true;
        if (status != ERROR_SUCCESS || type != REG_SZ || bytes < 2 * sizeof(wchar_t) ||
            bytes > 32768 * sizeof(wchar_t) || bytes % sizeof(wchar_t)) return false;
        std::vector<wchar_t> data(bytes / sizeof(wchar_t));
        DWORD size = bytes;
        if (RegQueryValueExW(key, name, nullptr, &type, reinterpret_cast<BYTE *>(data.data()), &size) != ERROR_SUCCESS ||
            type != REG_SZ || size != bytes || data.back() || wcslen(data.data()) + 1 != data.size()) return false;
        present = true;
        actual.assign(data.data());
        return expected.empty() || expected == actual;
    }
};

struct ProductKey
{
    std::wstring path;
    std::vector<Slot> slots;
    bool present = false;
    DWORD children = 0;
    ProductKey(const std::wstring &p, std::initializer_list<Slot> s) : path(p), slots(s) {}

    bool Inspect(HKEY root, HANDLE tx, bool shared = false)
    {
        ScopedRegistryKey key;
        LONG status = RegOpenKeyTransactedW(root, path.c_str(), REG_OPTION_OPEN_LINK,
            KEY_QUERY_VALUE | KEY_SET_VALUE | KEY_WOW64_64KEY, &key.value, tx, nullptr);
        if (status == ERROR_FILE_NOT_FOUND) return true;
        if (status != ERROR_SUCCESS) return false;
        DWORD values = 0;
        if (RegQueryInfoKeyW(key.value, nullptr, nullptr, nullptr, &children, nullptr, nullptr,
                            &values, nullptr, nullptr, nullptr, nullptr) != ERROR_SUCCESS) return false;
        DWORD found = 0;
        for (auto &slot : slots)
        {
            if (!slot.Read(key.value)) return false;
            if (slot.present) ++found;
        }
        present = !shared || found != 0;
        // Approved 是共享键，只认精确值名。其余私有键出现未知值一律不动。
        return shared || values == found;
    }

    bool Complete() const
    {
        for (const auto &slot : slots) if (!slot.present) return false;
        return present;
    }

    bool Write(HKEY root, HANDLE tx) const
    {
        ScopedRegistryKey key;
        if (RegCreateKeyTransactedW(root, path.c_str(), 0, nullptr, REG_OPTION_NON_VOLATILE,
                KEY_SET_VALUE | KEY_WOW64_64KEY, nullptr, &key.value, nullptr, tx, nullptr) != ERROR_SUCCESS) return false;
        for (const auto &slot : slots)
        {
            if (slot.expected.empty() || RegSetValueExW(key.value, slot.name, 0, REG_SZ,
                    reinterpret_cast<const BYTE *>(slot.expected.c_str()),
                    static_cast<DWORD>((slot.expected.size() + 1) * sizeof(wchar_t))) != ERROR_SUCCESS) return false;
        }
        return true;
    }

    bool Remove(HKEY root, HANDLE tx, bool shared = false) const
    {
        if (!present) return true;
        // 使用同一事务再次核对即将删除的键。私有键逐叶移除；绝不枚举递归删树。
        ProductKey now = *this;
        now.present = false;
        for (auto &slot : now.slots) { slot.expected = slot.actual; slot.present = false; }
        if (!now.Inspect(root, tx, shared) || !now.present || (!shared && now.children)) return false;
        for (size_t i = 0; i < slots.size(); ++i)
            if (now.slots[i].present != slots[i].present) return false;
        if (!shared) return RegDeleteKeyTransactedW(root, path.c_str(), KEY_WOW64_64KEY, 0, tx, nullptr) == ERROR_SUCCESS;
        ScopedRegistryKey key;
        return RegOpenKeyTransactedW(root, path.c_str(), REG_OPTION_OPEN_LINK, KEY_SET_VALUE | KEY_WOW64_64KEY,
                   &key.value, tx, nullptr) == ERROR_SUCCESS && RegDeleteValueW(key.value, slots[0].name) == ERROR_SUCCESS;
    }
};

struct Registration
{
    wchar_t clsid[64] = {};
    static std::wstring ClassPath(wchar_t *id)
    {
        FormatClassId(id, 64);
        return std::wstring(kClassesPrefix) + L"CLSID\\" + id;
    }
    ProductKey klass{ClassPath(clsid), {{nullptr, kClassName}}};
    ProductKey inproc{klass.path + L"\\InprocServer32", {{nullptr, L""}, {L"ThreadingModel", L"Apartment"}}};
    ProductKey main{GetMainExeValueKey(), {{L"MainExePath", L""}}};
    ProductKey approved{L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved", {{clsid, kClassName}}};
    std::vector<ProductKey> handlers;
    Registration()
    {
        for (LPCWSTR type : {L"*", L"Directory", L"Folder"})
            handlers.push_back({std::wstring(kClassesPrefix) + type + L"\\shellex\\ContextMenuHandlers\\" + kHandlerKeyName,
                                {{nullptr, clsid}}});
    }
    Registration(const Registration &) = delete;
    Registration &operator=(const Registration &) = delete;
    const std::wstring &Dll() const { return inproc.slots[0].actual; }
    const std::wstring &Exe() const { return main.slots[0].actual; }

    bool Inspect(HANDLE tx)
    {
        if (!klass.Inspect(HKEY_LOCAL_MACHINE, tx) || !inproc.Inspect(HKEY_LOCAL_MACHINE, tx) ||
            !main.Inspect(HKEY_LOCAL_MACHINE, tx) || !approved.Inspect(HKEY_LOCAL_MACHINE, tx, true) ||
            klass.children != static_cast<DWORD>(inproc.present + main.present) || inproc.children || main.children ||
            (!Dll().empty() && !IsDllPath(Dll())) || (!Exe().empty() && !IsExePath(Exe()))) return false;
        for (auto &handler : handlers)
            if (!handler.Inspect(HKEY_LOCAL_MACHINE, tx) || handler.children) return false;
        return true;
    }

    bool Empty() const
    {
        for (const auto &handler : handlers) if (handler.present) return false;
        return !klass.present && !inproc.present && !main.present && !approved.present;
    }

    bool Complete() const
    {
        for (const auto &handler : handlers) if (!handler.Complete()) return false;
        return klass.Complete() && inproc.Complete() && main.Complete() && approved.Complete();
    }

    bool Write(HANDLE tx, const std::wstring &dll, const std::wstring &exe)
    {
        main.slots[0].expected = exe;
        inproc.slots[0].expected = dll;
        if (!klass.Write(HKEY_LOCAL_MACHINE, tx) || !main.Write(HKEY_LOCAL_MACHINE, tx) ||
            !inproc.Write(HKEY_LOCAL_MACHINE, tx) || !approved.Write(HKEY_LOCAL_MACHINE, tx)) return false;
        for (const auto &handler : handlers) if (!handler.Write(HKEY_LOCAL_MACHINE, tx)) return false;
        return true;
    }

    bool Remove(HANDLE tx) const
    {
        for (const auto &handler : handlers) if (!handler.Remove(HKEY_LOCAL_MACHINE, tx)) return false;
        return approved.Remove(HKEY_LOCAL_MACHINE, tx, true) && main.Remove(HKEY_LOCAL_MACHINE, tx) &&
               inproc.Remove(HKEY_LOCAL_MACHINE, tx) && klass.Remove(HKEY_LOCAL_MACHINE, tx);
    }
};

}

void ReleaseCachedGdiObjects(HICON icon, HBITMAP bitmap)
{
    if (icon != nullptr) DestroyIcon(icon);
    if (bitmap != nullptr) DeleteObject(bitmap);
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

// 对象引用、锁计数和待交接计数都归零才可能卸载；释放缓存后还要复核活动状态。
extern "C" HRESULT STDAPICALLTYPE DllCanUnloadNow()
{
    HICON icon;
    HBITMAP bitmap;
    {
        ActivityGuard guard;
        if (g_releasingCache || !IsIdleLocked()) return S_FALSE;
        if (!g_mainIconCache && !g_mainMenuBitmapCache) return S_OK;
        g_releasingCache = true;
        icon = g_mainIconCache;
        bitmap = g_mainMenuBitmapCache;
        g_mainIconCache = nullptr;
        g_mainMenuBitmapCache = nullptr;
    }

    // 销毁期间的新对象只能取得新缓存；并发卸载查询不得抢先报告空闲。
    ReleaseCachedGdiObjects(icon, bitmap);
    ActivityGuard guard;
    g_releasingCache = false;
    return IsIdleLocked() && !g_mainIconCache && !g_mainMenuBitmapCache ? S_OK : S_FALSE;
}

// DllInstall 的完整路径由本次授权显式提供；无参注册只能使用本安装可证明的入口。
// 对可能损坏的旧登记，显式 -r 可修复入口；无参注册不猜同一 DLL 的改名目标。
namespace {
enum class Change { Register, RemoveOwn, RemoveProduct, SetEntry, RemoveEntry };

HRESULT ChangeRegistration(Change change, LPCWSTR requested)
{
    const std::wstring dll = ModulePath();
    PinnedFile module, entry;
    if (!IsDllPath(dll) || !module.Open(dll)) return SELFREG_E_CLASS;
    RegistrationTransaction txn;
    if (txn.tx == INVALID_HANDLE_VALUE) return SELFREG_E_CLASS;
    Registration old;
    if (!old.Inspect(txn.tx)) return SELFREG_E_CLASS;

    const bool remove = change == Change::RemoveOwn || change == Change::RemoveProduct;
    if (remove && old.Empty()) return change == Change::RemoveOwn ? S_FALSE : S_OK;
    if (change == Change::RemoveProduct)
    {
        // 允许用户明确卸载另一目录或已移走的产品；不猜混装、陌生键和值的归属。
        if (!old.Dll().empty() && !old.Exe().empty() && Parent(old.Dll()) != Parent(old.Exe()))
            return SELFREG_E_CLASS;
    }
    else if (change == Change::RemoveEntry)
    {
        if (!old.main.present) return S_OK;
        if (old.Dll() != dll || (!old.Exe().empty() && Parent(old.Exe()) != Parent(dll)) ||
            !old.main.Remove(HKEY_LOCAL_MACHINE, txn.tx)) return SELFREG_E_CLASS;
        return txn.Commit();
    }
    else
    {
        std::wstring exe;
        if (requested) exe = requested;
        else if (change == Change::Register)
        {
            // 独立 regsvr32 不从另一安装继承路径。已有同 DLL 的自定义入口须重新验明；
            // 孤立路径、同目录改名目标失效/混装时，要求从目标主程序显式 -r。
            if (!old.Exe().empty() && old.Dll() != dll)
            {
                if (old.Dll().empty()) return SELFREG_E_CLASS;
                // 仅大小写或长路径前缀不同不能证明是另一安装，也不能证明同一文件。
                // 两条 DLL 路径均已通过 IsDllPath；有歧义或比较失败时要求显式 -r。
                auto withoutPrefix = [](const std::wstring &path) {
                    return path.c_str() + (path.compare(0, 4, L"\\\\?\\") == 0 ? 4 : 0);
                };
                const int order = CompareStringOrdinal(withoutPrefix(old.Dll()), -1, withoutPrefix(dll), -1, TRUE);
                if (order != CSTR_LESS_THAN && order != CSTR_GREATER_THAN) return SELFREG_E_CLASS;
            }
            exe = old.Dll() == dll && !old.Exe().empty() ? old.Exe() : Parent(dll) + kMainExeName;
        }
        if (!IsExePath(exe) || Parent(exe) != Parent(dll) || !entry.Open(exe) || !IsProductEntry(exe))
            return E_INVALIDARG;
        if (change == Change::RemoveOwn)
        {
            if (!old.Complete() || old.Dll() != dll || old.Exe() != exe)
                return HRESULT_FROM_WIN32(ERROR_NOT_OWNER);
        }
        else if (change == Change::SetEntry)
        {
            if (old.Dll() != dll) return SELFREG_E_CLASS;
            old.main.slots[0].expected = exe;
            if (!old.main.Write(HKEY_LOCAL_MACHINE, txn.tx)) return SELFREG_E_CLASS;
        }
        else if (!old.Write(txn.tx, dll, exe)) return SELFREG_E_CLASS;

        if (!remove)
        {
            Registration check;
            if (!check.Inspect(txn.tx) || check.Dll() != dll || check.Exe() != exe ||
                (change == Change::Register && !check.Complete())) return SELFREG_E_CLASS;
            return txn.Commit();
        }
    }

    Registration check;
    if (!old.Remove(txn.tx) || !check.Inspect(txn.tx) || !check.Empty()) return SELFREG_E_CLASS;
    return txn.Commit();
}

HRESULT ApplyRegistration(Change change, LPCWSTR requested = nullptr) try
{
    return ChangeRegistration(change, requested);
}
catch (const std::bad_alloc &) { return E_OUTOFMEMORY; }
catch (...) { return E_FAIL; }
}

// 同时供主程序直接调用和 regsvr32 /n [/u] /i:"..." 调用。该操作本身不提权。
extern "C" HRESULT STDAPICALLTYPE DllInstall(BOOL install, LPCWSTR command)
{
    if (!command || !*command) return E_INVALIDARG;
    if (!install && wcscmp(command, L"Auto7z.UnregisterProduct") == 0)
        return ApplyRegistration(Change::RemoveProduct);
    return ApplyRegistration(install ? Change::Register : Change::RemoveOwn, command);
}

extern "C" HRESULT STDAPICALLTYPE DllRegisterServer()
{
    return ApplyRegistration(Change::Register);
}

extern "C" HRESULT STDAPICALLTYPE DllUnregisterServer()
{
    return ApplyRegistration(Change::RemoveProduct);
}

// 保留旧版 ABI；不允许延迟到达的旧安装单独覆盖/清除另一安装的新入口。
extern "C" HRESULT STDAPICALLTYPE DllSetMainExePath(LPCWSTR path)
{
    if (!path || !*path) return E_INVALIDARG;
    return ApplyRegistration(Change::SetEntry, path);
}

extern "C" HRESULT STDAPICALLTYPE DllRemoveMainExePath()
{
    return ApplyRegistration(Change::RemoveEntry);
}

// 语言值写在 HKCU，组件下次建菜单时按它挑字符串资源。
extern "C" HRESULT STDAPICALLTYPE DllSetLanguage(LPCWSTR language)
{
    if (language == nullptr || *language == L'\0') return E_INVALIDARG;

    if (!WriteStringValue(HKEY_CURRENT_USER, kLanguageValueKey, L"Language", language))
        return SELFREG_E_CLASS;

    return S_OK;
}
