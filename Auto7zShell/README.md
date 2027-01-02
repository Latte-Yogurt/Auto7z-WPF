# Auto7zShell

[English](#english) | [中文](#zh-cn)

## English

**Auto7zShell 2.6.1 — Explorer context menu extension**

> **Do not run the existing legacy `buildtool.exe`, even with `--clean`. Do not run the historical probes directly on this host.**

This Windows Explorer extension offers **Compress with Auto7z** and **Extract with Auto7z** when you right-click files or folders. It supports Simplified Chinese, Traditional Chinese and English.

It is a standalone C++ COM component (`Auto7zShell.dll`). The main application initiates registration and unregistration (`-r` / `-ur`); functions exported by the component perform the registry operations.

> This guide covers the C++ side: the registry, menu items, argument protocol and scope.
> What the application does after launch — running without opening a main window, showing progress in a small progress window and asking questions in small dialogs —
> is the responsibility of the WPF application and is outside the scope of this guide.

## Directory layout

This layout illustrates the project structure. Only some expected outputs are shown under `build/`; the diagram does not mean a usable DLL is present. The “new tool” below means the implementation in `BuildTool.cpp`, not the old executable in the directory.

```
Auto7zShell/
├── buildtool/
│   ├── BuildTool.cpp      Build tool source
│   ├── buildtool.py       Compiles the build tool
│   └── buildtool.exe      Existing legacy binary, not updated; do not run it directly
├── README.md              This file
├── src/
│   ├── ShellExtension.cpp Component implementation
│   ├── ShellExtension.def Export table
│   ├── ShellProtocol.h    Argument protocol between the component and the application
│   └── ShellResource.rc   Menu strings in three languages and DLL version information
└── build/                 Build outputs
    ├── Auto7zShell.dll
    └── ShellResource.res
```

The new tool creates an exclusive staging directory named `.Auto7zShell-{GUID}` under the project directory. It builds there, then publishes to the sibling `build\` directory. Only five exact names are allowed in the output directory: `ShellExtension.obj`, `ShellResource.res`, `Auto7zShell.lib`, `Auto7zShell.exp` and `Auto7zShell.dll`. **These files, including all alternate data streams, are reserved for the tool.** Keep personal files elsewhere. The tool does not guarantee that it will detect or preserve named streams.

## Building

Build from this directory (`Auto7zShell\`). The target is Windows x64. You need the MSVC x64 C++ toolchain and the Windows SDK, plus Python 3 to compile the build tool from source.

> **The existing `buildtool.exe` lacks the new safeguards. Do not run it directly, even with `--clean`.** Work only in a trusted, exclusive source copy containing neither the old tool nor old outputs. Use a dedicated temporary directory and verify the toolchain and scripts first. The script uses a fixed temporary object name; do not run builds in parallel. Do not rely on a test scheduler to rebuild the tool automatically. At both steps, check the exit code and verify the identity and freshness of the outputs. Stop on failure; do not deploy any leftover files.

```bat
python buildtool\buildtool.py && ^
  buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

1. `buildtool.py` compiles the tool itself from `BuildTool.cpp`. It looks for Visual Studio 2022's `vcvars64.bat` in this order: Community, Professional, Enterprise, BuildTools, then BuildTools under `Program Files (x86)`. The script does not parse `--vcvars`. If the toolchain is elsewhere, adjust `VCVARS_CANDIDATES`.
2. `buildtool.exe` builds the component. Use `--vcvars` to specify the actual path. Automatic detection tries VS 18 BuildTools first, then the VS 2022 candidates. The output is `build\Auto7zShell.dll`. Deploy this build's DLL together with the matching new application in the same trusted directory. At runtime the registered path is checked first; see “Which application is launched?” below.

The `&&` in the example only checks the exit code, not output identity or freshness. The script writes the tool to its own directory and uses the fixed temporary object name `Auto7zBuildTool.obj`. The new tool locates the project from its own path. It must be named `buildtool.exe` and reside in `Auto7zShell\buildtool\` or `Auto7zShell\` on a fixed drive. It also checks the ancestor directories and the four source files under `src\`.

### Build tool options (`buildtool.exe` only)

| Argument | Effect |
|---|---|
| None | Build the component. |
| `--clean` | Validate the output directory and its entries, remove only the known outputs listed above, then build. The directory is not emptied recursively. |
| `--vcvars <path>` | Specify a trusted `vcvars64.bat`. The tool resolves a relative path against the caller's working directory once, then checks and passes the same absolute path to `cmd` running in `src\`. |
| `--help` | Show usage. |

Options are case-sensitive and parsed left to right. `--help` or `-h` stops parsing and returns 0 without validating a build. An unknown option or a trailing `--vcvars` with no value returns 1. `--vcvars` consumes the next argument even if it looks like an option. The last value wins; an empty string (`""`) selects automatic detection.

Automatic detection tries VS 18 BuildTools, then VS 2022 BuildTools and Community (each under `Program Files (x86)` before `Program Files`), then VS 2022 Professional and Enterprise under `Program Files (x86)`. A nonempty explicit path that cannot be resolved or does not point to an existing file **does not** trigger automatic detection. In that case, as when no candidate is found, the tool prints guidance, tries to open the download page and returns 1. Before cleanup or building it rejects a double quote, `%`, `!`, CR or LF in the supplied or resolved path. These checks do not authenticate the script.

The new tool uses handles to check the identity of the project, output root and files. It requires a link count of one for the files it pins and stops at reparse points, unknown output entries or boundaries it cannot verify. Cleanup and publication are not atomic as a group. A failure may leave a staging directory, partial outputs or an old DLL; inspect them manually. The tool and component use `/MT` but still depend on system libraries. Compilation does not verify signatures, provenance or compatibility across systems.

The tool checks the output inventory even without `--clean`. Subdirectories and read-only entries, for example, fail that check. Publication requires all five staged files. The tool overwrites existing outputs through handles it already holds and creates missing files exclusively. It then removes the staged files individually and removes the staging directory. The copy and registration hints in the help text do not replace output verification or authorization to act.

### If the toolchain is missing

If `buildtool.py` cannot find a candidate `vcvars64.bat`, it prints installation guidance, tries to open the download page and returns 1. Check the paths first if you are offline. The script prints the Chinese message in the Chinese section; this is an English translation, not literal program output:

```
Cannot find vcvars64.bat; cannot compile buildtool.exe.
You need Visual Studio 2022 (Community/Professional/Enterprise)
or Build Tools, with the x64 C++ toolchain installed.
Download: https://visualstudio.microsoft.com/downloads/
Select “Desktop development with C++” during installation and keep
“MSVC Build Tools for Windows” and “Windows 11 SDK” in the components.
After installation, reopen the command prompt and try again.
If already installed elsewhere, set the paths in VCVARS_CANDIDATES to the actual locations.
Opening the download page...
```

When installing Build Tools:

- Select “Desktop development with C++”.
- In the workload options on the right, select “MSVC Build Tools”.
- Keep “MSVC Build Tools for Windows” and “Windows 11 SDK” among the components.

### How the build tool works

For the component build, `buildtool.exe` sets up the environment, compiles the source and resources, and links the DLL **in one cmd session**:

```
call vcvars64.bat && cl ... && rc ... && link ...
```

Importing toolchain environment variables into the tool's own process would mean parsing `set` output, handling encoding and avoiding case-related errors. For example, `Path` and `PATH` are the same variable; deleting one can remove the value just set. Running vcvars, cl and link in the same cmd session lets them share the configured environment directly.

The same principle applies when `buildtool.py` compiles `buildtool.exe`: it combines `call vcvars64.bat && cl ...` into one `cmd.exe /c` command line. With separate invocations, the environment set by vcvars would exist only in its own session.

**Earlier description (not a guarantee that diagnostics are visible):**

On a failed build, the compiler output is shown rather than just a “build failed” message.

**Current behavior:** Both stages redirect standard output from `vcvars64.bat` to `nul`. The Python script otherwise inherits the standard streams; it reports a nonzero compilation exit code and returns 1. The new component build tool uses `cmd.exe /d /v:off /c` and `CREATE_NO_WINDOW`; it does not explicitly capture and replay compiler output. It waits for the child with `INFINITE`. Failure to wait or obtain the exit code, a nonzero command result, or failure to publish or clean up is reported as a failure.

For its own messages the new tool first tries `WriteConsoleW`. Its byte-stream fallback uses the console output code page, or `CP_ACP` if unavailable, not necessarily UTF-8. A detected conversion failure, short write or flush failure can make the build return 1 even after a completion message.

### Compiler options

| Option | Reason |
|---|---|
| `/utf-8` | Interpret the source as UTF-8 rather than relying on the local code page. |
| `rc /c 65001` | The `.rc` file is UTF-8. By default rc reads ANSI, which can corrupt Chinese menu text unless the code page is specified explicitly. |
| `/MT` | Link the CRT statically. |
| `/O2` | Enable optimization. |
| `/W3` | Set the warning level. |
| `/DUNICODE /D_UNICODE` | Select Unicode APIs. The component also handles ANSI verbs supplied by the shell. |
| `/EHsc` | Enable C++ exceptions. |

Linked libraries: `ole32.lib` (COM), `shell32.lib` (shell APIs), `advapi32.lib` (registry), `shlwapi.lib`, `user32.lib` (menus and icons) and `gdi32.lib` (drawing icons into bitmaps). The source also specifies `KtmW32.lib` and `version.lib` via `#pragma comment`. An offline check of the x64 DLL found imports from `ktmw32.dll` and `version.dll`. The build tool additionally requires `ntdll.lib`.

The import check was part of an earlier isolated build, not a certification of the existing binaries. The actual commands use `/Fo` and `/fo` for the object and resource paths respectively, and `/DLL`, `/OUT:`, `/IMPLIB:` and `/DEF:` for the link type, output, import library and export definition file.

### File encodings

| File | Encoding | Reason |
|---|---|---|
| `ShellExtension.cpp` | UTF-8 without BOM | `/utf-8` tells the compiler to read UTF-8. |
| `ShellProtocol.h` | UTF-8 without BOM | Same as above. |
| `ShellExtension.def` | ASCII | DLL export table. |
| **`ShellResource.rc`** | **UTF-8 without BOM** | **`rc /c 65001` tells rc to read UTF-8 so the Chinese menu text is not corrupted.** |
| `BuildTool.cpp` | UTF-8 without BOM | As with the other C++ source, `buildtool.py` uses `/utf-8` to compile it. |
| `buildtool.py` | UTF-8 without BOM | Python source with LF line endings. `/utf-8` applies only to the C++ it compiles, not to the script. |

Save edits to `ShellResource.rc` as **UTF-8 without BOM**. The build command selects that encoding with `/c 65001`.

Save `ShellExtension.cpp` and `BuildTool.cpp` as **UTF-8 without BOM** too. The compiler's `/utf-8` option specifies the encoding.

Save `buildtool.py` as **UTF-8 without BOM, with LF line endings**. Python 3 reads UTF-8 source, and LF is the repository convention. No additional rule is needed.

## Component interfaces

```
IContextMenu   Provides menu items and executes commands
IShellExtInit  Receives the selection from Explorer
```

Class ID: `{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}`

Exported functions (original ordinals 1–7 unchanged; `DllInstall` added at 8):

| Export | Purpose |
|---|---|
| `DllGetClassObject` | COM entry point that returns the class factory. |
| `DllCanUnloadNow` | COM entry point for checking whether the DLL can be unloaded. |
| `DllRegisterServer` | Registration without arguments: revalidate the existing entry for the same DLL or look for `Auto7z.exe` in this directory. Do not inherit an entry from another directory; reject ambiguity. |
| `DllUnregisterServer` | Explicit product-wide unregistration. Check the machine registration and reject mixed installations or unverifiable data. |
| `DllSetMainExePath` | Legacy ABI: validate and set a same-directory product entry for the registered DLL. This does not perform full registration. |
| `DllRemoveMainExePath` | Legacy ABI: remove only the entry subkey after checking the DLL path and the directory of any recorded entry. An absent subkey needs no removal. |
| `DllSetLanguage` | Save the application's current language under `HKCU\Software\Auto7z`. |
| `DllInstall` | Accept an explicit entry directly or through an elevated helper for registration or removal of this copy only; also support explicit product-wide removal. |

The row order is not the export order. `ShellExtension.def` marks `DllInstall` as `@8 PRIVATE`. For direct calls the application looks it up by name with `GetProcAddress`. `DllInstall` does not elevate itself. Installation takes the entry path. On removal, the entry path requests removal of this copy only; the exact string `Auto7z.UnregisterProduct` requests product-wide unregistration. `DllInstall`, `DllSetMainExePath` and `DllSetLanguage` return `E_INVALIDARG` for a null or empty string argument.

## Registry

The following describes interfaces for authorized deployment, not registration steps for this host. Machine-level reads and writes specify the 64-bit view (`KEY_WOW64_64KEY`).

The COM class, menu handlers and Approved list are written directly to the machine registry. The first two use `HKLM\Software\Classes`; Approved uses `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved`. All require administrator privileges to write. The implementation does not write through `HKEY_CLASSES_ROOT`, avoiding path and permission ambiguities in the merged view that includes HKCU.

**For registration, run `-r` from the intended copy.** If already elevated, the application calls `DllInstall` directly. Otherwise it passes the current entry via `regsvr32 /n /i:` for elevation. An old DLL without that export causes failure; there is no fallback to registration without arguments. The component checks the common directory, paths and product information, then registers and reads back the DLL and EXE paths in a transaction. Paths and version metadata do not verify signatures. Do not mix in old programs or load the DLL from a low-trust directory.

For explicit registration, the current `Auto7z` or `Auto7zGUI` entry assembly supplies its actual path. The entry may be renamed but must still end in `.exe`; the DLL must be named `Auto7zShell.dll`. The component requires local absolute paths with exactly matching parent directory strings, rejects reparse points at either file and checks the final paths by handle. It also requires a 64-bit entry binary whose version resource has `ProductName` set to `Auto7z_WPF` and `OriginalFilename` set to `Auto7z.exe` or `Auto7zGUI.exe`.

Unregistration requiring elevation uses `/n /u` and `/i:`. The application waits up to 60 seconds for the helper to exit. A timeout is reported as failure; the final state is unknown. In the normal `-r` / `-ur` branches the application returns 0 for success and 1 for failure. In the command-line pipeline, specifying both without `-h` is a conflict (exit code 2), not a request to perform both operations.

The parameterless `DllRegisterServer` cannot specify a renamed entry. With an existing custom entry, if the old and new DLL paths differ only in case or the `\\?\` prefix, or cannot be compared reliably, it refuses to guess. Use explicit `-r` from the intended application instead. Not all path aliases are treated as the same file.

Registration without arguments also refuses an existing entry with no DLL path. If the existing entry for the same DLL fails revalidation, the component does not silently switch to the default name.

### Registration is not allowed in portable mode

When a `.config` directory is present beside the program, the application rejects `-r` and stops synchronizing the language through `DllSetLanguage`. Machine registration stores absolute paths; moving a portable copy does not update them.

This is an application restriction after normal startup detects a `.config` directory (even an empty one), not a portable-mode check inside the DLL.

On a non-recovery portable startup, `UnregisterQuietlyIfPortable` does not prompt for UAC. It attempts cleanup only if already elevated. Automatic cleanup and unregistration when switching to portable mode require complete registration and exact matches for both DLL and entry. If ownership is uncertain, the registration is left alone. Explicit `-ur` and `DllUnregisterServer` are product-wide operations: they can remove a valid product registration from another directory and must not be used as unconditional automatic cleanup.

Mode-switch synchronization may request elevation. Switching to portable mode attempts to remove this copy's registration; leaving it attempts registration. The synchronization result is reported separately and cannot be inferred from the result of the mode change. Product-wide unregistration can handle a partial registration that passes inspection or one whose original files have moved. It need not fully match the current copy. If both registered DLL and EXE paths are present but their parent directory strings differ, removal is refused. If inspection confirms no registration remains, the DLL returns `S_FALSE` for removal of this copy only and `S_OK` for product-wide removal.

```
HKLM\Software\Classes\CLSID\{6C3F8A21-...}
    (Default)             = Auto7z Shell Extension
    InprocServer32
        (Default)         = <DLL path>
        ThreadingModel    = Apartment
    Auto7z
        MainExePath       = <validated entry in the same directory for this registration>

HKLM\Software\Classes\*\shellex\ContextMenuHandlers\Auto7z
HKLM\Software\Classes\Directory\shellex\ContextMenuHandlers\Auto7z
HKLM\Software\Classes\Folder\shellex\ContextMenuHandlers\Auto7z
    (Default)             = {6C3F8A21-...}

HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved
    {6C3F8A21-...}       = Auto7z Shell Extension
```

The language is stored separately as `REG_SZ`, where an ordinary user can write it:

```
HKCU\Software\Auto7z
    Language              = zh-CN
```

Machine registration uses Windows KTM registry transactions and checks the target state before committing. If transactions are unavailable, checks fail or the commit fails, the component does not fall back to nontransactional writes. After an error on a real system, the final state still needs verification. If the DLL is missing, the application also checks the CLSID value name in Approved. Reading that one item cannot prove complete uninstallation. The transaction does not cover deployment, the per-user language or Explorer's cache.

Inspection rejects unexpected values or subkeys in private keys. Each machine registration value found in the expected slots must be a nonempty `REG_SZ` with a single terminating NUL and no embedded NUL. Full registration must read back a complete state before commit. Full unregistration must confirm the relevant entries are gone before commit. Private keys are removed leaf by leaf; in the shared Approved key only the corresponding value is removed. The older `DllRemoveMainExePath` interface handles only the entry subkey and does not perform the full unregistration readback. With no DLL, the application's unregistration branch only reads the CLSID, three handlers and Approved value names in the 64-bit view. It reports success only if it finds no residue and treats read exceptions as possible residue.

### Registration scope and when changes take effect

- `HKLM\Software\Classes` and Approved are machine-wide. The application notifies the shell with `SHChangeNotify(SHCNE_ASSOCCHANGED)`. Sending the notification does not mean Explorer has loaded the new component.
- The language under `HKCU\Software\Auto7z` is per-user. Updating it neither requires writing to the machine CLSID nor proves the component is registered.

## Menu items

| Position | Text |
|---|---|
| 0 | `用 Auto7z 压缩` / `用 Auto7z 壓縮` / `Compress with Auto7z` |
| 1 | `用 Auto7z 解压` / `用 Auto7z 解壓` / `Extract with Auto7z` |

`ShellResource.rc` contains three sets of strings in its string table. The hundreds digit of the resource ID identifies the language:

| ID | Language |
|---|---|
| 101 / 102 | Simplified Chinese |
| 201 / 202 | Traditional Chinese |
| 301 / 302 | English |

`ReadConfiguredLanguage` checks `HKCU\Software\Auto7z\Language` first, then `%LOCALAPPDATA%\Auto7z\Auto7z.json`, then `.config\Auto7z\Auto7z.json` beside the DLL. It uses the first nonempty language value. `zh-CN` and `zh-TW` select Simplified and Traditional Chinese respectively. Other values or no value select English. If a selected string is missing, the component falls back to English resources 301/302, then to hard-coded English strings if that also fails.

If the registry value is missing, empty, unreadable or not `REG_SZ`, the component checks the configuration files. A `REG_SZ` larger than 1 MiB, with an odd byte count or with an embedded NUL selects English without consulting those files.

The DLL gets the local directory from `SHGetKnownFolderPath`. Its legacy fallback, `ReadLanguageFromConfig`, does not use the application's `AUTO7Z_DATA_ROOT` override or read `.bak` files. It reads at most 1 MiB as UTF-8 and scans for the first literal `"Language"` rather than parsing the whole JSON document. An unsupported escape such as `\uXXXX` in the value makes the scan return no value for that file. Language codes are compared case-insensitively. Even an unsupported first nonempty value stops the search.

The icon comes from the resolved main entry, which need not be the GUI executable ultimately launched. `ExtractIconExW` tries the small icon first and the large one if necessary. The icon is scaled and drawn into a menu bitmap. Menu text can still be inserted without an icon.

The target menu icon size is 16 × 16 pixels.

`LoadMainIcon` and `LoadMainMenuBitmap` reuse `g_mainIconCache` and `g_mainMenuBitmapCache`. Cache publication and activity counts share a lock. When COM object, server lock and pending handoff counts are all zero, `DllCanUnloadNow` detaches any cached handles under the lock, calls `ReleaseCachedGdiObjects` outside it, then rechecks activity and caches. A concurrent unload query during release returns `S_FALSE`. `DllMain` does not call GDI.

## Which application is launched?

Runtime resolution has two steps. Do not confuse them with how values are written at registration:

1. `GetMainExePath` prefers a nonempty `MainExePath` of type `REG_SZ` in HKLM, falling back to `Auto7z.exe` beside the DLL if unavailable. If neither is usable, resolution fails; there is no independent search for the GUI executable.
2. Once the main entry is resolved, prefer `Auto7zGUI.exe` **in that entry's directory**. Otherwise use the main entry itself. The application manages `Auto7zWatchdog.exe`; it is not a menu entry point.

These path checks require readable file attributes and a non-directory. They do not validate PE format, signatures or execution permissions, nor do they guarantee that a process can be created.

“Unavailable” means the path check failed. If the GUI was selected but `CreateProcessW` fails, the invocation fails; there is no second attempt with the main entry.

## Passing arguments

The selected file list **does not travel on the command line**. It is passed through named shared memory:

```
Auto7zGUI.exe #<map name>:<byte count>:<event name> [-z|-uz]
```

The component sends only these two mode switches: `-z` for compression and `-uz` for extraction (see `InvokeCommand` in `ShellExtension.cpp`).
The example shows the command line for the GUI entry. The mapping and event are named `Auto7zShellMap{GUID}` and `Auto7zShellEvent{GUID}` using two independent calls to `CoCreateGuid`. The first `wchar_t` in shared memory is 0, followed by UTF-16 paths separated by `\0`.

The brackets show the choice of mode; an actual menu invocation supplies exactly one of the two switches. `ShellProtocol.h` defines the component's prefixes and marker; the managed application parses the protocol independently. The mapping is limited to 64 MiB including the marker and each path's terminating `\0`. If naming or creation fails, or an object already exists, the component stops rather than reusing an existing object.

Normally `StartChildHandoff` starts a background thread that retains the handles and waits up to 30 seconds for the read event. `DllCanUnloadNow` includes pending handoffs in the unload check. If the child process has been created but the handoff thread cannot be started, the component attempts to terminate the child and waits synchronously for up to 30 seconds. `S_OK` from `InvokeCommand` confirms only that the child and handoff thread started. The event is only for releasing handoff resources, not an acknowledgment that compression or extraction succeeded.

The application recognizes the protocol by three fields after `#`, a nonempty mapping name and a positive byte count within the limit. It accepts an empty event field, though the component supplies a name. A matching argument is not reinterpreted as a path even if the mapping cannot be opened. Only a non-null list from `ReadPathMap` sets `fromShell`. The reader skips the first 2 bytes without validating the marker. If the last path is truncated, it may retain complete paths already read. Failure to signal the event does not invalidate data already read. The event, the single-instance queue acknowledgment (ACK) and the task result are distinct. The 30-second limit is neither a task timeout nor a guarantee of termination.

The managed handoff is separate from the DLL’s mapping protocol. It requires a matching Windows user, session, administrator role, data directory and program directory, then a READY reply before any paths are sent. Old V1 and unscoped V2 clients cannot hand off requests. Upgrade all three executables together. A positive ACK confirms a verified local queue write, not execution. The main window and small progress window process new batches serially. An interactive CLI task started first only saves incoming requests. After it exits or work is interrupted, open the main window without arguments in the same environment to review pending requests. Already claimed work is not replayed automatically. If the result is unknown, check the queue and output before retrying.

The process running the small progress window reports one exit code for all its batches. This is separate from a sender’s handoff result. The DLL does not wait for the task result or return it through `InvokeCommand`. See the [WPF exit-code rules](../Auto7z_WPF/README.md#results-and-log-levels).

The menu’s explicit `-z` or `-uz` stays with the batch on handoff. Starting `Auto7zGUI.exe` with paths but no mode switch is not a menu command. For how the main window chooses the mode in that case, see the [WPF guide](../Auto7z_WPF/README.md#operation-modes).

## Identifying command slots (`FindCommandSlot`)

`InvokeCommand` accepts two forms of verb: a string (`Auto7z.Extract` / `Auto7z.Compress`) or
`MAKEINTRESOURCE(index)` (0 = compress, 1 = extract). Two details matter in `FindCommandSlot`:

**`CMIC_MASK_UNICODE` in `fMask` does not guarantee that `lpVerbW` is populated**

When `lpVerbW` is null, fall back to `lpVerb` rather than treating the null wide pointer as slot 0. `InvokeCommand` returns `E_FAIL` for an unrecognized verb or unavailable slot. `GetCommandString` returns `E_INVALIDARG` for an unavailable slot. For a valid slot, it supports only verb retrieval and validation (ANSI or Unicode); other requests return `E_NOTIMPL`. When returning an ANSI verb, it also rejects a null buffer, zero length or a length greater than `INT_MAX`.

The wide verb is checked only when `cbSize` equals `sizeof(CMINVOKECOMMANDINFOEX)` and the flag is set. A non-null but unrecognized wide string does not trigger an ANSI retry. Two null pointers still encode ANSI `MAKEINTRESOURCE(0)`. `Initialize` and `QueryContextMenu` each invalidate previous slots on entry. Both `InvokeCommand` and `GetCommandString` must pass `ResolveCommandSlot`: the latest query for the current selection must have successfully inserted that slot.

**Reject out-of-range indices; do not wrap them**

An expression such as `id & 0x3` could wrap an invalid index back to a valid slot. `FindCommandSlot` rejects it directly with `> kCmdExtract`.

## Scope

The component filters by selected path. The table describes intended behavior from the source, not acceptance results on a live system:

| Target | Menu items? |
|---|---|
| Ordinary file | Yes |
| Ordinary folder | Yes |
| Drive root (`C:\`, `D:\`) | No |
| Item in the Recycle Bin | No |
| Virtual path such as This PC | No |

The check uses `GetFileAttributesW` and `GetVolumePathNameW`. Internal Recycle Bin files live under `$Recycle.Bin`; compressing them would serve no purpose.

`Initialize` reads paths only from the selection, not the folder background. It tries `CF_HDROP` first. Only if it obtains no paths does it use `RegisterClipboardFormatW` to obtain the format ID for `CFSTR_SHELLIDLIST`, check the CIDA and PIDLs, and try to resolve file system paths. If the `MAX_PATH` pass cannot resolve a PIDL, it retries `SHGetPathFromIDListEx` with room for 32,768 UTF-16 code units including the terminator, then skips any unresolved item.

The menu query filters out unusable paths, devices and paths containing a `$Recycle.Bin` component individually, so eligible items in a mixed selection can remain. A directory is excluded as a volume root only when the volume root is obtained and compares equal; exclusion is not guaranteed if lookup fails. No items are inserted when no paths qualify or `CMF_DEFAULTONLY` is set.

## Implementation notes

**`QueryInterface` must return the correct pointer for each interface**

`IContextMenu` and `IShellExtInit` can have different offsets in a multiple-inheritance object. Return the interface pointer corresponding to the requested IID.

**Comparing interface IDs**

`QueryInterface` uses `IsEqualIID` to compare interface identifiers, not pointer addresses.

**`QueryContextMenu` reports the command ID range used**

On success the result is the highest relative slot successfully inserted plus one, or 0 if none was inserted. If only extraction slot 1 was inserted, the result is still 2, not the item count of 1.

A null menu handle or `idCmdFirst > idCmdLast` returns `E_INVALIDARG`. The component attempts to insert the extraction item only if `idCmdLast - idCmdFirst >= kCmdExtract`. A failure HRESULT must not be interpreted as a slot range.

**`Initialize` distinguishes an empty selection from an exception**

An ordinary no-path branch can return `S_OK`; this does not mean a command is ready to run. `Initialize` returns `E_OUTOFMEMORY` for `std::bad_alloc` and `E_FAIL` for other caught exceptions. `InvokeCommand` rejects an empty path list. The menu's registry and configuration file reads use scoped handles; the known-folder buffer is also released on scope exit.

**Do not delete the menu bitmap after inserting an item**

`MIIM_BITMAP` does not copy the bitmap. The item still refers to the handle; deleting it leaves a blank icon.

**Use different positions for the two `InsertMenuItemW` calls**

Using the same `indexMenu` inserts the second item before the first, reversing their order. Pass `indexMenu + 1` on the second call.

## Checking the component

> **BLOCKED_SAFE (historical interfaces; for audit and adaptation only)**  
> The probes under `..\testtools\` are not steps to reproduce on this host. The original entry points may launch the real application, touch host data or use a registered path. Do not run them directly here. Do not use this host's real `%TEMP%`, registered entry or `MainExePath`, change the registry or restart Explorer. Neither a successful build nor probe output replaces actual registration, Explorer menu checks or end-to-end acceptance testing.  
> Any separate validation requires prior, separate authorization and a dedicated, recoverable isolated environment with isolated copies, exclusive TEMP and data roots, and isolated paths. An adapter must verify actual DLL/EXE image paths, PIDs, creation times and which processes belong to the run. Define input and output data boundaries first. Only after these conditions are met may commands be designed and executed separately. This guide retains only the purpose table, not commands to run on this host.

| Historical probe | Retained purpose only | What it cannot establish |
|---|---|---|
| `shellcheck` | Check menu object creation and menu text. | Registration, loading by Explorer or acceptance of the real context menu. |
| `scopeprobe` | Check scope decisions for files, folders and other targets. | Host session behavior, registration state or actual Explorer behavior. |
| `dataprobe` | **Only attempts** `Initialize → InvokeCommand` and prints the HRESULT of each call. | Successful calls or tasks, creation or content of an archive, the complete chain, process ownership or actual images. |
| `iconprobe` | Check for a bitmap on each returned menu item and sample its bytes for nonzero color data. | Correct icon rendering, real Explorer caching, registration or menu display. |

`dataprobe` actually skips `QueryContextMenu` and `GetCommandString`. A newly created object has no available slots. Even if `InvokeCommand` fails, the probe returns 0 if it reaches the end. The comparison of the returned range with the item count in `shellcheck` assumes a sample where both items are inserted; it is not a general equality. `shellcheck`, `scopeprobe` and `iconprobe` also return 0 if they reach the end, even if they have counted problems.

Even when running these probes in a separately authorized isolated environment, retain independent evidence of actual DLL/EXE image paths, PIDs, creation times, attribution to this run and data boundaries. Probe output cannot replace those checks.

## Troubleshooting checklist (review criteria, not instructions)

Use these criteria only to review evidence from authorized isolated checks. They are not steps to perform on this host:

1. The handlers, CLSID, `InprocServer32` and Approved entry should belong to the same isolated copy. Record the actual DLL path and `ThreadingModel=Apartment`. Do not change the registry on this host.
2. Record actual image paths, PIDs, creation times and launch attribution for the DLLs and EXEs involved in this run. Stop if these cannot be verified. File names or registered paths are not substitutes.
3. Check `HKCU\Software\Auto7z\Language` only as a language value. It proves neither machine registration nor that the menu is active.
4. Check that the DLL and Explorer have matching bitness. Do not treat `regsvr32` or other registration operations as default repairs.
5. Results from `shellcheck`, `scopeprobe`, `dataprobe` and `iconprobe` describe only the specific behavior each observed. Builds and probes cannot replace real registration or Explorer acceptance checks.
6. Include an Explorer cache refresh in validation only with separate authorization in a dedicated, recoverable environment. Do not restart Explorer on this host.
7. For unregistration, retain HRESULTs/logs and per-item cleanup results. Treat any failure as possible residue. Never claim that uninstallation necessarily leaves a clean system.

## Current verification limits

The historical checks below were limited to an isolated environment. They do not verify Auto7zShell 2.6.1 or report live testing on this host.

**Auto7z 2.6.0 — Official release.** An x64 DLL was compiled and linked in isolation, and 8 exports were checked offline. Warnings C4090, C4702, LNK4104 and LNK4222 remained. The new build tool source was compiled and linked separately; the old tool was neither run nor replaced. In-memory substitutes and ordinary directory fixtures cannot replace testing with real links, registry transactions, registration/unregistration, UAC, Explorer or multiple installations. The DLL was not loaded. The original probes remain subject to `BLOCKED_SAFE`.

## Decisions on design limitations

The following trade-offs from past release notes still apply. For the specific interfaces, scope of registration and limits of verification, see the guide above.

<!--
AI / Agent：**Retention rule:** Keep this section and the original numbering, order and decision records of all listed entries. Only factual corrections or additions at the end of this section are allowed. Record superseded practices separately under “Historical decisions”.
-->

### Menus and handoff

- **SH-01 Choose the entry point by invocation source (v2.0.0, v2.2.0).** A context menu invocation prefers the GUI entry in the same directory to avoid flashing a console window. Shared memory carries the path list; the mode switch indicates only whether to compress or extract. The application selects the small progress window flow based on the invocation source. The presence of a switch alone does not make this a terminal command.
- **SH-02 Never guess that an unknown command means compression (v2.2.0, v2.3.0, v2.5.8).** The Unicode flag does not guarantee a wide verb. If the wide verb is missing, fall back to ANSI and accept the canonical strings returned by the query. Check numbers against the SDK's relative slots and the actual menu range. Reject unknown strings, out-of-range values and unavailable slots. An ANSI null pointer and numeric index 0 have the same encoding, so null cannot be rejected unconditionally. Even if both pointers are null, preserve the meaning of a valid slot 0.
- **SH-03 Give the handoff a definite lifetime (v2.5.8).** Name shared objects with GUIDs, limit the mapping size and stop on naming or object creation failure. The DLL must not unload while the thread holds handoff resources. If the child has started but handoff cannot be established, attempt to terminate the child rather than leave it waiting for input that cannot be delivered. The handoff event does not acknowledge task success (see “Passing arguments”).
- **SH-04 Keep component errors out of the shell process (v2.3.0, v2.5.8).** Contain exceptions at COM entry points. A clipboard format name is not a format ID. Check sizes, offsets and PIDLs before accessing CIDA data. Identify the Recycle Bin by path component. Do not truncate long paths or registry values with short fixed buffers. Release cached GDI objects only when unloading is permitted; do not call GDI under the loader lock in `DllMain`.

### Registration and deployment

- **SH-05 Apply separate trust rules to launch paths and menu language (v2.1.0, v2.3.0, v2.5.8).** Language is a user preference and may be read from the same JSON as the application. Read and write the executable entry through the same machine-level 64-bit registry view, not the merged view that gives user entries precedence. This prevents a per-user registration from redirecting the machine-level launch target through that lookup. A path record alone is not proof of a signature.
- **SH-06 Do not report partial registration as success (v2.0.0, v2.3.0, v2.5.0, v2.5.8).** Registration and unregistration must target the same Approved location, check all applicable handlers and the associated class, server and Approved entries, and return the actual result to the caller. Confirmed absence can count as already clean; insufficient permissions and enumeration errors cannot. Machine registration follows the transaction boundaries described above.
- **SH-07 Portable copies should not register machine-level paths (v2.2.0).** Moving the copy invalidates absolute paths, so portable status matters at startup, during explicit registration and language synchronization, not just when switching modes. Current automatic cleanup applies only to a verifiable registration of this copy. Do not assume explicit unregistration is also limited to this copy.
- **SH-08 Replacing a file on disk does not mean the shell has switched to it (v2.2.0, v2.3.0).** An in-process DLL can remain mapped. Being able to open or rename it, registering successfully or sending an association-change notification proves neither that the old image has been released nor that the new menu has loaded.
- **SH-09 Never present a failed build as a deliverable (v2.3.0, v2.5.8).** Resource compilation must specify a code page. Check the child wait result, exit code, output writes and cleanup results. The earlier rule restricted recursive cleanup to the designated build directory without crossing reparse points; unique name generation must also be bounded. This does not justify reusing the old tool or an old DLL.
  **Current behavior (2026-12-28, `buildtool/BuildTool.cpp:100–102,225–287,346–365`):** The restriction on recursion above was an earlier constraint. The new `--clean` first verifies the inventory and calls `Remove` individually only for files present under the five reserved names. It does not recurse. The tool exclusively creates a new GUID staging directory and cleans up staged items after publication. Cleanup and publication are not atomic as a group.

## Historical decisions

These records describe choices that have changed or applied only at the time. They are not current advice on registration, uninstallation or operation. See “Decisions on design limitations” above for the current boundaries.

- **SHH-01 Exception to verb rejection.** To avoid misrouting extraction to compression, v2.2.0 emphasized rejecting unrecognized verbs. v2.3.0 clarified that this did not mean “fail when both pointers are null”: an ANSI null pointer also encodes a valid slot 0. v2.5.8 explicitly retained that encoding and the fallback to canonical ANSI strings. See SH-02 for the limits.
- **SHH-02 Registration no longer relies on per-item results alone.** v2.3.0 required all applicable handler registrations to succeed. v2.5.0 also required combining individual unregistration results and stopping recursion on a subkey that could not be deleted, to avoid false success or an infinite loop. Machine registration now uses transactions and verifies the state before commit. Do not reuse the old fixed item count or equate per-item success with a successful commit.
- **SHH-03 Installer and mapped images.** Since neither an exclusive open nor a rename proved the DLL could be deleted, v2.3.0 switched to the result of actual deletion to decide whether the image needed to be released. It also dropped the Restart Manager approach, which could not be invoked reliably at the time, prioritized restoring the desktop and deferred deletion when necessary. This records only the superseded checks and trade-offs of that period, not the current uninstallation process or operating advice.

## zh-CN

**Auto7zShell 2.6.1 —— 右键菜单外壳扩展**

> **禁止运行现存旧 `buildtool.exe`，包括 `--clean`。历史探针不可在当前宿主直接执行。**

Windows 资源管理器右键菜单扩展。右键文件或文件夹时提供「用 Auto7z 压缩」「用 Auto7z 解压」两项，支持简体中文、繁体中文和英文。

用 C++ 写成独立的 COM 组件（`Auto7zShell.dll`）。注册/注销命令由主程序入口（`-r` / `-ur`）发起，实际注册表操作由组件导出函数完成。

> 这份文档只讲 C++ 组件这一侧（注册表、菜单项、传参协议、作用范围）。
> 组件被拉起之后主程序怎么表现 —— 不弹主窗口、进度显示在小进度窗口、提问用小对话框 ——
> 属于 WPF 主程序那一侧，不在本文件范围内。

## 目录结构

下图为布局示意，`build/` 只列部分预期产物，不表示已有可用 DLL。下文“新版”指 `BuildTool.cpp` 所述实现，不是目录里的旧可执行文件。

```
Auto7zShell/
├── buildtool/
│   ├── BuildTool.cpp      构建工具源码
│   ├── buildtool.py       编译构建工具用
│   └── buildtool.exe      现存旧件，未更新，勿直接运行
├── README.md              本文件
├── src/
│   ├── ShellExtension.cpp 组件实现
│   ├── ShellExtension.def 导出表
│   ├── ShellProtocol.h    与主程序之间的传参约定
│   └── ShellResource.rc   三种语言的菜单文字和 DLL 版本信息
└── build/                 构建产物
    ├── Auto7zShell.dll
    └── ShellResource.res
```

新版在项目下新建独占的 `.Auto7zShell-{GUID}` 同级暂存目录，构建后再发布到 `build\`。输出目录只允许 `ShellExtension.obj`、`ShellResource.res`、`Auto7zShell.lib`、`Auto7zShell.exp`、`Auto7zShell.dll` 五个精确名称；**包括附属数据流在内均为工具独占**，不要存放个人文件。工具不保证发现或保留命名流。

## 构建

在本目录（`Auto7zShell\`）下构建。目标环境为 Windows x64，需要 MSVC x64 C++ 工具链与 Windows SDK；从源码编译构建工具还需要 Python 3。

> **现有 `buildtool.exe` 没有新版保护，禁止直接运行，包括 `--clean`。** 仅在可信、独占且不含旧工具和旧产物的源码副本中操作，使用独占临时目录，先核验工具链与脚本。脚本使用固定临时对象名，不能并行；不要依赖测试调度器自动重编。两步均须检查返回码、产物身份及新鲜性，失败时停止，不部署任何残留文件。

```bat
python buildtool\buildtool.py && ^
  buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

1. `buildtool.py` 用 `BuildTool.cpp` 编译构建工具本身。脚本按顺序探测 Visual Studio 2022 的 `vcvars64.bat`：Community、Professional、Enterprise、BuildTools，最后是 `Program Files (x86)` 下的 BuildTools。脚本不解析 `--vcvars`；工具链不在这些位置时需调整 `VCVARS_CANDIDATES`。
2. `buildtool.exe` 构建组件，可用 `--vcvars` 指定实际路径。自动探测时先找 VS 18 BuildTools，再尝试 VS 2022 的候选位置。产物是 `build\Auto7zShell.dll`。须将本次 DLL 与匹配的新版主程序成套部署到同一受信目录；运行时先查登记路径，详见下文“启动哪一份主程序”。

示例中的 `&&` 只判断退出码，不核对产物身份或新鲜性。脚本把工具写到自身目录，临时对象名固定为 `Auto7zBuildTool.obj`。新版工具从自身路径定位项目，要求在固定盘的 `Auto7zShell\buildtool\` 或 `Auto7zShell\` 下名为 `buildtool.exe`；还会检查祖先目录以及 `src\` 下的四个源文件。

### 构建工具（仅 `buildtool.exe`）

| 参数 | 作用 |
|---|---|
| 无 | 构建 |
| `--clean` | 先验证输出目录及子项，仅清理上述已知产物，再构建；不递归清空目录 |
| `--vcvars <路径>` | 指定可信的 `vcvars64.bat`。相对路径按调用者工作目录一次解析成绝对路径；校验后将同一绝对路径传给在 `src\` 下运行的 `cmd`。 |
| `--help` | 显示用法 |

选项区分大小写，从左向右解析。遇到 `--help` 或 `-h` 就显示用法并返回 0，不做构建校验；遇到未知参数或末尾缺值的 `--vcvars` 返回 1。`--vcvars` 把下一参数当作路径，即使它看起来像选项。多次指定以最后一次为准，空串（`""`）表示自动探测。

自动探测依次查 VS 18 BuildTools、VS 2022 的 BuildTools 和 Community（各先 `Program Files (x86)` 再 `Program Files`），最后查 `Program Files (x86)` 下的 VS 2022 Professional、Enterprise。非空的显式路径无法解析或未指向现有文件时**不会**改用自动探测；这种情况与未找到候选文件一样，工具会提示并尝试打开下载页，返回 1。清理或构建前，工具会拒绝原始路径或解析后路径中的双引号、`%`、`!`、回车和换行。这些检查不验证脚本来源。

新版通过句柄检查项目、输出根和文件身份，要求所固定的文件链接数为 1；遇到重解析点、未知输出项或无法确认的边界时停止。清理和发布不是整组原子操作，失败后可能留下暂存目录、部分产物或旧 DLL，须人工核查。工具与组件使用 `/MT`，仍依赖系统库。编译不等于签名、来源或跨系统兼容性验证。

即使不用 `--clean` 也会先核对输出清单；子目录、只读项等会使检查失败。发布要求暂存区五项齐全，通过已持有的句柄覆盖原件，缺项独占新建；发布后逐项清理暂存文件并移除暂存目录。帮助中的复制和注册提示不替代产物核验或操作授权。

### 缺少编译环境时

`buildtool.py` 找不到候选 `vcvars64.bat` 时会打印安装提示并尝试打开下载页，返回 1。离线环境请先核对路径：

```
找不到 vcvars64.bat，编译不了 buildtool.exe。
需要 Visual Studio 2022（Community/Professional/Enterprise）
或 Build Tools，并且装了 x64 的 C++ 工具链。
下载地址: https://visualstudio.microsoft.com/downloads/
装的时候勾选「使用 C++ 的桌面开发」，组件里保留
「适用于 Windows 的 C++ MSVC 生成工具」与「Windows 11 SDK」。
装完重开命令行再跑一次就行。
已经装在别的位置的话，把 VCVARS_CANDIDATES 里的路径改成实际的。
正在打开下载页...
```

装 Build Tools 时要勾的工作负载：

- 「使用 C++ 的桌面开发」
- 右侧工作负载选「MSVC 生成工具」
- 组件里保留「适用于 Windows 的 C++ MSVC 生成工具」与「Windows 11 SDK」

### 构建工具内部做了什么

组件构建（`buildtool.exe`）在**同一个 cmd 会话**里配置环境、编译源码和资源、链接 DLL：

```
call vcvars64.bat && cl ... && rc ... && link ...
```

之所以不把工具链的环境变量搬回自己的进程：那样要读 `set` 的输出、处理编码、还容易在变量名大小写上出岔子（`Path` 与 `PATH` 是同一项，删一次会把刚设好的也删掉）。让同一个 cmd 先跑 vcvars 再跑 cl 与 link，环境变量自然是对的。

`buildtool.py` 编 `buildtool.exe` 时同理：`call vcvars64.bat && cl ...` 拼成一条 `cmd.exe /c` 的命令行，分两次调用的话，vcvars 设好的环境只活在它自己的会话里。

**旧说明（不能据此保证看到诊断）：**

构建失败时会把编译器的输出显示出来，不会只丢一句「构建失败」。

**现行行为：** 两个阶段都把 `vcvars64.bat` 的标准输出重定向到 `nul`。除此之外，Python 脚本沿用标准流，编译命令返回非零时报告其退出码并返回 1。新版组件构建工具用 `cmd.exe /d /v:off /c` 和 `CREATE_NO_WINDOW`，不显式捕获、回放编译器输出。它以 `INFINITE` 等待子进程；等待或取退出码失败、命令返回非零、发布或清理失败均报失败。

新版工具自身的消息先尝试用 `WriteConsoleW` 输出。回退到字节流时使用控制台输出代码页，取不到则用 `CP_ACP`，不一定是 UTF-8。检测到编码转换失败、写入不完整或刷新失败时，即使已打印完成消息，构建仍可返回 1。

### 编译选项

| 选项 | 原因 |
|---|---|
| `/utf-8` | 按 UTF-8 解释源码，避免依赖本地代码页 |
| `rc /c 65001` | `.rc` 是 UTF-8，rc 默认按 ANSI 读；默认代码页不匹配时，中文菜单文字可能乱码 |
| `/MT` | 静态链接 CRT |
| `/O2` | 优化 |
| `/W3` | 警告级别 |
| `/DUNICODE /D_UNICODE` | 选择 Unicode 接口；同时处理外壳提供的 ANSI 谓词 |
| `/EHsc` | 启用 C++ 异常 |

链接的库：`ole32.lib`（COM）、`shell32.lib`（外壳 API）、`advapi32.lib`（注册表）、`shlwapi.lib`、`user32.lib`（菜单与图标）、`gdi32.lib`（把图标画成位图）。 源码还通过 `#pragma comment` 指定 `KtmW32.lib` 和 `version.lib`；已离线核对 x64 DLL 导入 `ktmw32.dll`、`version.dll`。构建工具另需 `ntdll.lib`。

这里的导入核对是既有隔离构建记录，并非对现存二进制的认证。实际命令用 `/Fo`、`/fo` 分别指定对象和资源位置，用 `/DLL`、`/OUT:`、`/IMPLIB:`、`/DEF:` 指定链接类型、输出、导入库和导出表。

### 文件编码

| 文件 | 编码 | 原因 |
|---|---|---|
| `ShellExtension.cpp` | UTF-8 无 BOM | 靠 `/utf-8` 让编译器按 UTF-8 读 |
| `ShellProtocol.h` | UTF-8 无 BOM | 同上 |
| `ShellExtension.def` | ASCII | DLL 导出表 |
| **`ShellResource.rc`** | **UTF-8 无 BOM** | **靠 `rc /c 65001` 让 rc 按 UTF-8 读，中文菜单文字不乱码** |
| `BuildTool.cpp` | UTF-8 无 BOM | 同上，`buildtool.py` 编译它时也带 `/utf-8` |
| `buildtool.py` | UTF-8 无 BOM | Python 源码，LF 换行；`/utf-8` 只作用于它编译的 C++，与之无关 |

改 `ShellResource.rc` 时存成 **UTF-8 无 BOM**，靠构建命令里的 `/c 65001` 识别。

`ShellExtension.cpp` / `BuildTool.cpp` 同样存成 **UTF-8 无 BOM**，由编译器的 `/utf-8` 开关指定编码。

`buildtool.py` 存成 **UTF-8 无 BOM + LF**：Python 3 按 UTF-8 读源码，LF 是仓库统一的换行，不需要任何额外约定。

## 组件接口

```
IContextMenu   菜单项、命令执行
IShellExtInit  接收资源管理器传来的选中项
```

类 ID：`{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}`

导出函数（原有序号 1–7 不变，新增 `DllInstall` 为 8）：

| 导出 | 作用 |
|---|---|
| `DllGetClassObject` | COM 入口，返回类工厂 |
| `DllCanUnloadNow` | COM 入口 |
| `DllRegisterServer` | 无参登记：重新验证同 DLL 的既有入口，或查找本目录的 `Auto7z.exe`；不继承其他目录的入口，歧义时拒绝 |
| `DllUnregisterServer` | 显式产品级注销；检查机器级登记，拒绝混装或无法确认的数据 |
| `DllSetMainExePath` | 兼容旧版 ABI：为登记路径匹配的 DLL 校验并设置同目录的产品入口，不执行完整注册 |
| `DllRemoveMainExePath` | 兼容旧版 ABI：核对 DLL 路径及已有入口的所在目录后，仅删除入口子键；子键不存在时无需删除 |
| `DllSetLanguage` | 记下主程序当前用的语言，写在 `HKCU\Software\Auto7z` |
| `DllInstall` | 直接或经提权辅助程序接收明确入口，执行注册、仅撤本副本或显式产品级注销 |

表格行序不是导出序号。`ShellExtension.def` 中 `DllInstall` 标为 `@8 PRIVATE`；主程序直接调用时用 `GetProcAddress` 按名称查找。`DllInstall` 本身不提权：安装时接收入口路径，卸载时传入口路径表示仅撤本副本，精确匹配 `Auto7z.UnregisterProduct` 才是产品级注销。`DllInstall`、`DllSetMainExePath` 和 `DllSetLanguage` 的字符串参数为空指针或空串时均返回 `E_INVALIDARG`。

## 注册表

以下说明授权部署时的接口，不是当前宿主的注册步骤。机器级读写指定 64 位视图（`KEY_WOW64_64KEY`）。

COM 类、菜单挂载点和 Approved 列表都直接写机器级注册表：前两类在 `HKLM\Software\Classes`，Approved 在 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved`（均需要管理员权限）。实现不把 `HKEY_CLASSES_ROOT` 当写入根键，避免 HKCU 合并视图造成路径/权限歧义。

**请从目标副本运行 `-r`。** 已提权时直接调用 `DllInstall`，需要提权时走 `regsvr32 /n /i:` 传入当前入口；旧 DLL 缺少该导出时会失败，不降级到无参注册。组件复核同目录、路径和产品信息，在事务中登记并回读 DLL 与 EXE。路径与版本信息不是签名验证，请勿混用旧程序或从低信任目录加载 DLL。

显式登记由当前 `Auto7z` 或 `Auto7zGUI` 入口程序集提供实际路径。入口可以改名，但仍须以 `.exe` 结尾；DLL 须名为 `Auto7zShell.dll`。组件要求本地绝对路径且父目录字符串完全相同，拒绝任一文件本身是重解析点，并通过句柄核对最终路径。入口还须为 64 位二进制，版本资源中 `ProductName` 为 `Auto7z_WPF`，`OriginalFilename` 为 `Auto7z.exe` 或 `Auto7zGUI.exe`。

需要提权的注销使用 `/n /u` 和 `/i:`；主程序等待辅助进程退出最多 60 秒，超时按失败报告，最终状态未知。正常进入 `-r` / `-ur` 分支时，主程序成功返回 0，失败返回 1。命令行管道中同时指定两者且不带 `-h` 时按冲突处理（退出码 2），不会依次执行这两项操作。

无参 `DllRegisterServer` 不能指定改名后的入口。已有自定义入口时，若新旧 DLL 路径仅大小写或 `\\?\` 前缀不同，或无法可靠比较，拒绝猜测；请改由目标主程序显式 `-r`。不支持把所有路径别名视作同一文件。

已有入口却缺少 DLL 路径时，无参登记也会拒绝；同一 DLL 的既有入口未通过复核时不会静默换成默认名。

### 便携模式下不允许注册

程序旁存在 `.config` 目录时，主程序拒绝 `-r`，不再通过 `DllSetLanguage` 同步语言。机器级注册记录的是绝对路径，移动便携副本不会随之更新。

这里说的是正常启动检测到 `.config` 目录（空目录也算）后主程序的限制，不是 DLL 自身的便携检测。

非恢复便携启动时，`UnregisterQuietlyIfPortable` 不弹 UAC，仅在已经提权时尝试清理。自动清理及切换便携时的注销要求登记完整、DLL 与入口均精确匹配；不确定时保留登记。显式 `-ur` 和 `DllUnregisterServer` 则是产品级操作，可撤销另一目录的有效产品登记，不可当作无条件的自动清理。

切换时的同步可能请求提权；进入便携模式尝试撤本副本，退出便携模式尝试注册。同步结果另报，不能由切换结果推出。产品级注销可处理通过检查的部分登记或原文件已移走的登记，不要求完整匹配当前副本；若登记的 DLL 与 EXE 路径俱在但父目录字符串不同，则拒绝。核实已无登记时，DLL 对仅撤本副本返回 `S_FALSE`，对产品级注销返回 `S_OK`。

```
HKLM\Software\Classes\CLSID\{6C3F8A21-...}
    (默认)                = Auto7z Shell Extension
    InprocServer32
        (默认)            = <dll 路径>
        ThreadingModel    = Apartment
    Auto7z
        MainExePath       = <本次登记已校验的同目录入口>

HKLM\Software\Classes\*\shellex\ContextMenuHandlers\Auto7z
HKLM\Software\Classes\Directory\shellex\ContextMenuHandlers\Auto7z
HKLM\Software\Classes\Folder\shellex\ContextMenuHandlers\Auto7z
    (默认)                = {6C3F8A21-...}

HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved
    {6C3F8A21-...}       = Auto7z Shell Extension
```

语言以 `REG_SZ` 保存在另一个位置，普通用户就能写：

```
HKCU\Software\Auto7z
    Language              = zh-CN
```

机器登记使用 Windows KTM 注册表事务，提交前核对目标状态；事务不可用、检查不通过或提交失败时不回退到非事务写入。真实系统出现错误仍须核实最终状态。主程序在 DLL 缺失时还会检查 Approved 中对应 CLSID 的值名；只读此项不能证明整体卸载成功。事务不覆盖部署、用户语言或 Explorer 缓存。

检查时拒绝私有键中的未知值或子键。机器登记中各预期位置已存在的值必须是非空 `REG_SZ`，只含一个结尾 NUL，不得内嵌 NUL。完整登记提交前须回读完整状态，整项注销提交前须确认相关项已清；私有键逐叶移除，共享的 Approved 只删对应值。旧接口 `DllRemoveMainExePath` 只处理入口子键，不执行整项注销的回读。缺少 DLL 时，主程序的注销分支只读检查 64 位视图的 CLSID、三个挂载点和 Approved 值名；未发现残留才报成功，读取异常按可能残留处理。

### 登记与生效范围

- `HKLM\Software\Classes` 和 Approved 是机器级登记。主程序通过 `SHChangeNotify(SHCNE_ASSOCCHANGED)` 通知外壳；发出通知不代表 Explorer 已加载新组件。
- `HKCU\Software\Auto7z` 的语言值按用户保存，更新它不需要写机器级 CLSID，也不证明组件已注册。

## 菜单项

| 位置 | 文字 |
|---|---|
| 0 | `用 Auto7z 压缩` / `用 Auto7z 壓縮` / `Compress with Auto7z` |
| 1 | `用 Auto7z 解压` / `用 Auto7z 解壓` / `Extract with Auto7z` |

文字在 `ShellResource.rc` 的字符串表里，三种语言各一套，id 的百位区分：

| id | 语言 |
|---|---|
| 101 / 102 | 简体中文 |
| 201 / 202 | 繁體中文 |
| 301 / 302 | English |

`ReadConfiguredLanguage` 先查 `HKCU\Software\Auto7z\Language`，再查 `%LOCALAPPDATA%\Auto7z\Auto7z.json`，最后查 DLL 旁的 `.config\Auto7z\Auto7z.json`，取首个非空语言值。`zh-CN`、`zh-TW` 分别选简繁中文，其余或未读到时选英文。指定字符串缺失时回退到英文资源 301/302，再失败则使用代码内的英文常量。

注册表值缺失、为空、读取失败或类型不是 `REG_SZ` 时，组件继续查配置文件。若 `REG_SZ` 超过 1 MiB、字节数为奇数或内嵌 NUL，则直接选英文，不再查配置文件。

DLL 通过 `SHGetKnownFolderPath` 获取本机目录。沿用的后备读取函数 `ReadLanguageFromConfig` 不使用主程序的 `AUTO7Z_DATA_ROOT` 改道设置，也不读 `.bak` 备份。它按 UTF-8 最多读取 1 MiB，只扫描首次出现的字面串 `"Language"`，不解析整份 JSON。值中若有 `\uXXXX` 等不支持的转义，该文件按未读到值处理。语言代码比较不区分大小写。首个非空值即使不受支持，也不会继续查下一份配置。

图标来自解析出的主入口，不要求与最终启动的 GUI 文件相同。`ExtractIconExW` 先取小图标，取不到再尝试大图标，缩放后画成菜单位图；取不到图标仍可插入菜单文字。

菜单图标目标尺寸为 16 × 16 像素。

`LoadMainIcon` / `LoadMainMenuBitmap` 复用 `g_mainIconCache` / `g_mainMenuBitmapCache`。缓存发布和活动计数共用一把锁。COM 对象、服务器锁和待交接任务都归零且有缓存时，`DllCanUnloadNow` 在锁内取出并清空缓存，在锁外调用 `ReleaseCachedGdiObjects` 释放句柄，再复核活动计数和缓存。释放期间的并发卸载查询返回 `S_FALSE`。`DllMain` 不调用 GDI。

## 启动哪一份主程序

运行时分两步解析，不要与注册时如何写值混淆：

1. `GetMainExePath` 优先使用 HKLM 登记的非空 `REG_SZ` 值 `MainExePath`，不可用时退回 DLL 同目录的 `Auto7z.exe`。两者均不可用时解析失败，不单独搜索 GUI。
2. 取得主入口后，优先启动**该入口所在目录**的 `Auto7zGUI.exe`，不可用时使用主入口本身。`Auto7zWatchdog.exe` 由主程序管理，不是菜单入口。

上述路径检查要求能读取文件属性且不是目录，不验证 PE 格式、签名或执行权限，也不能保证进程创建成功。

“不可用”指上述路径检查未通过。选定 GUI 后若 `CreateProcessW` 失败，本次调用失败，不再改试主入口。

## 传参方式

选中的文件列表**不走命令行**，走命名共享内存：

```
Auto7zGUI.exe #<映射名>:<字节数>:<事件名> [-z|-uz]
```

组件只会传这两个开关：压缩 `-z`、解压 `-uz`（见 `ShellExtension.cpp` 的 `InvokeCommand`）。
上例展示使用 GUI 入口时的命令行。映射名和事件名分别为 `Auto7zShellMap{GUID}` 和 `Auto7zShellEvent{GUID}`，由两次独立的 `CoCreateGuid` 生成。共享内存的首个 `wchar_t` 为 0，之后是以 `\0` 分隔的 UTF-16 路径。

方括号表示模式选择；每次菜单调用实际带其中一个开关。`ShellProtocol.h` 定义组件使用的前缀和标记，托管主程序独立解析协议。映射最多 64 MiB，含标记和每条路径的结尾 `\0`。命名失败、创建失败或对象已存在时停止，不复用旧对象。

正常交接由 `StartChildHandoff` 启动后台线程保留句柄，等待读取事件，最多 30 秒。`DllCanUnloadNow` 将待交接任务计入卸载条件。若子进程已创建但无法启动交接线程，组件会尝试终止该子进程并同步等待最多 30 秒。`InvokeCommand` 返回 `S_OK` 只表示子进程和交接线程已启动。事件仅用于释放交接资源，不是压缩或解压成功的回执。

主程序按 `#` 后三段、非空映射名和范围内的正字节数识别协议形态。事件名字段可为空，但组件实际会提供名称。匹配后即使映射打不开也不把该参数改当路径；仅当 `ReadPathMap` 返回的列表不是 `null` 时才置 `fromShell`。读取时跳过前 2 字节，不核验标记值。末条截断时可能保留已读出的完整路径。置位事件失败不撤销已读数据；事件、单实例入队回执（ACK）和任务结果是三件事。30 秒既不是任务时限，也不保证终止成功。

托管程序之间的交接不同于 DLL 的映射协议。Windows 用户、会话、管理员角色、数据目录和程序目录都匹配并收到 READY 后，才发送路径。旧 V1 和不带作用域的旧 V2 客户端不能交接，请一并升级三个可执行文件。成功 ACK 只确认请求已在本机写入队列并复核，不代表执行。主窗和小进度窗串行处理新批次；交互式命令行任务作为首实例时只代收。它退出或运行中断后，请在同一环境中不带参数打开主窗口核对待办。已领取的任务不会自动重放。结果不明时请先核对队列和输出，再决定是否重试。

小进度窗所在进程汇总本次所有批次的结果后给出一个退出码，与发送方的交接结果分开判断。DLL 不等待任务结果，也不通过 `InvokeCommand` 返回这一结果。详见 [WPF 退出码说明](../Auto7z_WPF/README.md#结果与日志级别)。

菜单明确指定的 `-z` 或 `-uz` 在交接后仍对该批生效。给 `Auto7zGUI.exe` 传入路径但不带模式开关，不属于菜单命令。这种情况下主窗如何选择模式，见 [WPF 应用说明](../Auto7z_WPF/README.md#操作模式)。

## 命令槽位怎么认（`FindCommandSlot`）

`InvokeCommand` 收到的谓词有两种写法：字符串（`Auto7z.Extract` / `Auto7z.Compress`）与
`MAKEINTRESOURCE(下标)`（0 = 压缩，1 = 解压）。识别逻辑在 `FindCommandSlot`，有两条容易踩的坑：

**`fMask` 带 `CMIC_MASK_UNICODE` 不代表 `lpVerbW` 一定有值**

`lpVerbW` 为空时要回退到 `lpVerb`，避免把空的宽字符指针误当作槽位 0。`InvokeCommand` 遇到无法解析的谓词或不可用的槽位时返回 `E_FAIL`。`GetCommandString` 对不可用的槽位返回 `E_INVALIDARG`；对有效槽位只支持获取谓词和验证（ANSI 或 Unicode），其他请求返回 `E_NOTIMPL`。返回 ANSI 谓词时还会拒绝空缓冲区、零长度和超过 `INT_MAX` 的长度。

仅当 `cbSize` 等于 `sizeof(CMINVOKECOMMANDINFOEX)` 且有该标志时才查宽谓词；非空但不匹配的宽字符串不会改试 ANSI。两个指针都空时仍按 ANSI 的 `MAKEINTRESOURCE(0)` 解释。`Initialize` 和 `QueryContextMenu` 一开始都会作废旧槽位。`InvokeCommand` 和 `GetCommandString` 都要通过 `ResolveCommandSlot`，要求当前选区的最近一次菜单查询已成功插入相应槽位。

**下标越界要拒绝，不能取模**

`id & 0x3` 之类的写法会把非法下标绕回合法槽位。`FindCommandSlot` 用的是 `> kCmdExtract` 直接拒绝。

## 作用范围

组件按选中路径筛选菜单适用范围；以下是源码判定目标，不是实机验收结果：

| 目标 | 有菜单项 |
|---|---|
| 普通文件 | 有 |
| 普通文件夹 | 有 |
| 盘符根目录（`C:\`、`D:\`） | 无 |
| 回收站里的项目 | 无 |
| 虚拟路径（此电脑等） | 无 |

判断靠 `GetFileAttributesW` 加 `GetVolumePathNameW`。回收站的内部文件在 `$Recycle.Bin` 下，压缩它们没有意义。

`Initialize` 只从选区取路径，不处理文件夹空白处。先读 `CF_HDROP`，没取到路径才用 `RegisterClipboardFormatW` 取得 `CFSTR_SHELLIDLIST` 的格式 ID，核对 CIDA 和 PIDL 后尝试转为文件系统路径。首轮用 `MAX_PATH` 容量未能解析 PIDL 时，再用可容纳 32,768 个 UTF-16 单元（含结尾零）的缓冲重试 `SHGetPathFromIDListEx`，仍无法解析才略过该项。

菜单查询逐项筛除不可用路径、设备和含 `$Recycle.Bin` 分量的路径；混选可保留合格项。只有成功取得卷根并比较相同时才按卷根排除；未取得卷根不保证排除。无可用路径或指定 `CMF_DEFAULTONLY` 时不插入。

## 几个实现上的要点

**`QueryInterface` 要按接口分别返回指针**

`IContextMenu` 和 `IShellExtInit` 在多重继承对象中的接口偏移可能不同，应按请求的 IID 返回对应的接口指针。

**接口 ID 比较**

`QueryInterface` 使用 `IsEqualIID` 比较接口标识，不比较指针地址。

**`QueryContextMenu` 报告使用的命令 ID 范围**

正常返回值为成功插入的最高相对槽位加一，未插入则为 0。若只有解压槽位 1 插入成功，也返回 2，而不是菜单项个数 1。

菜单句柄为空或 `idCmdFirst > idCmdLast` 时返回 `E_INVALIDARG`。只在 `idCmdLast - idCmdFirst >= kCmdExtract` 时尝试插入解压项；失败 HRESULT 不能按槽位范围解读。

**`Initialize` 区分没有可用项与异常**

常规无路径分支可返回 `S_OK`，不代表已有可执行命令。`Initialize` 捕获 `std::bad_alloc` 时返回 `E_OUTOFMEMORY`，捕获其他异常时返回 `E_FAIL`。`InvokeCommand` 会拒绝空路径列表。菜单读取注册表和配置文件所用的句柄以及已知目录缓冲区均在退出作用域时释放。

**菜单项位图不能在插入后删掉**

`MIIM_BITMAP` 不会复制位图，菜单项一直引用那个句柄。删掉之后菜单里就是空白图标。

**`InsertMenuItemW` 两次要用不同的位置**

用同一个 `indexMenu` 的话第二项会插到第一项前面，顺序就反了。第二次要传 `indexMenu + 1`。

## 检查组件是否正常

> **BLOCKED_SAFE（历史接口用法，仅供审计/适配参考）**  
> `..\testtools\` 下的探针不是当前宿主可照抄的操作步骤。原始入口可能拉起真实主程序、触碰宿主数据或使用已登记路径；严禁在当前宿主直接执行，严禁使用当前宿主的真实 `%TEMP%`、已登记入口/`MainExePath`、修改注册表或重启 Explorer。构建成功和探针输出都不能替代真实注册、Explorer 菜单或端到端验收。  
> 如需另行验证，必须先取得另授权，在专用、可恢复的隔离环境使用隔离副本、独占 TEMP/数据根和隔离路径；由适配器核对实际 DLL/EXE 映像路径、PID、创建时间及本轮启动归属，并先划清输入/输出数据边界。仅在这些条件满足后才能另设计并执行命令；本文件只保留用途表，不提供当前宿主执行命令。

| 历史探针 | 仅保留的用途 | 不能据此推出 |
|---|---|---|
| `shellcheck` | 检查组件能否创建菜单对象及菜单文字 | 不证明已注册、Explorer 已加载或真实右键菜单已验收 |
| `scopeprobe` | 检查文件/文件夹等范围判定 | 不证明宿主会话、注册状态或真实 Explorer 行为 |
| `dataprobe` | **仅尝试** `Initialize → InvokeCommand`，打印各调用的 HRESULT | 不证明调用/任务成功，不证明产出压缩包或内容，不证明完整链路、进程归属或实际映像 |
| `iconprobe` | 检查返回的各菜单项是否带位图，并抽查位图中是否有非零颜色数据 | 不证明图标绘制正确、真实 Explorer 缓存、注册或菜单显示 |

`dataprobe` 的实际调用跳过了 `QueryContextMenu` 和 `GetCommandString`；新建对象没有可用槽位，即使 `InvokeCommand` 失败，探针走到末尾也会返回 0。`shellcheck` 将返回范围和项数比较是针对两项都插入的样本，不是通用等式。`shellcheck`、`scopeprobe` 和 `iconprobe` 即使累计了问题，走到末尾也会返回 0。

上述探针如在另授权的隔离环境中执行，仍须把实际 DLL/EXE 映像路径、PID、创建时间、本轮归属和数据边界作为独立证据保存；不能用探针输出替代这些核对。

## 排查清单（非操作性判据）

在已授权的隔离证据中，仅按下面判据审阅，不把它们当作当前宿主操作步骤：

1. 挂载点、CLSID、`InprocServer32` 和 Approved 项应属于同一个隔离副本；记录实际 DLL 路径与 `ThreadingModel=Apartment`，不要在当前宿主改注册表。
2. 对参与本轮的 DLL/EXE 记录实际映像路径、PID、创建时间及启动归属；无法核实时停止，不以文件名或登记路径代替。
3. `HKCU\Software\Auto7z\Language` 只作为语言值核对；它不证明机器级注册或菜单已生效。
4. 核对 DLL 与 Explorer 位数匹配；不要把 `regsvr32` 或其它注册操作当作默认修复步骤。
5. `shellcheck`、`scopeprobe`、`dataprobe`、`iconprobe` 的结果只能说明各自探针观察到的局部行为；构建/探针不替代真实注册或 Explorer 验收。
6. 只有专用可恢复环境另获授权时，才可把 Explorer 缓存刷新纳入验证；当前宿主不得重启 Explorer。
7. 注销必须保留 HRESULT/日志和逐项清理结果；任何失败都按“可能残留”处理，不得表述为卸载后必然干净。

## 当前验证边界

以下既有记录仅限隔离检查，不代表 Auto7zShell 2.6.1 已通过验证，也不是对当前宿主的实测结论。

**Auto7z 2.6.0 正式版。** 已在隔离环境编译链接 x64 DLL，离线核对 8 个导出项；仍有 C4090、C4702、LNK4104、LNK4222 警告。新版构建工具源码已单独编译链接，未执行或替换旧工具。内存替身及普通目录夹具不能代替真实链接、注册表事务、注册/注销、UAC、Explorer 或多安装实测。未加载 DLL；原始探针仍受 `BLOCKED_SAFE` 限制。

## 设计局限决策

以下是历史发布说明中仍适用的取舍。具体接口、登记范围和验证边界见上文。

<!--
AI / Agent：**保留规则：** 保留本节及已登记条目的原编号、顺序和决策记录。只可据实更正或在本节末尾追加；已被替代的做法另记入“历史决策”。
-->

### 菜单与交接

- **SH-01 由调用来源决定入口（v2.0.0、v2.2.0）。** 右键优先走同目录图形入口，避免闪出控制台；路径列表由共享内存交接，模式开关只说明压缩还是解压。主程序按调用来源进入小进度窗流程，不因看见开关就按终端命令处理。
- **SH-02 不能把未知命令猜成压缩（v2.2.0、v2.3.0、v2.5.8）。** Unicode 标志不保证宽谓词有值；缺失时回退到 ANSI，接受查询返回的规范字符串。数字按 SDK 相对槽位和实际菜单范围核对，拒绝未知字符串、越界和不可用槽位。ANSI 空指针与数字索引 0 的编码相同，不能一概拒绝；即使两个指针都空，也要保留合法槽位 0 的语义。
- **SH-03 交接必须有明确寿命（v2.5.8）。** 共享对象用 GUID 命名，限制映射大小；名称或对象创建失败就停止。线程持有交接资源时 DLL 不能卸载；子进程已启动却无法建立交接时尝试终止子进程，不能让它继续等一份交不到的输入。交接事件不是任务成功回执（见“传参方式”）。
- **SH-04 外壳进程不能替组件承担错误（v2.3.0、v2.5.8）。** COM 入口隔离异常；剪贴板格式名不是格式 ID，访问 CIDA 前先核对大小、偏移和 PIDL。回收站按路径分量判断，长路径和注册表值不能靠固定短缓冲截断。缓存 GDI 对象留到可卸载时释放，不在 `DllMain` 的加载器锁内调用 GDI。

### 登记与部署

- **SH-05 启动路径和菜单语言分开信任（v2.1.0、v2.3.0、v2.5.8）。** 语言是用户偏好，可与主程序共读 JSON；可执行入口则读写同一机器级 64 位注册表视图，不经用户项优先的合并视图，避免用户级登记改写机器级启动目标。路径记录本身不是签名证明。
- **SH-06 部分登记不能报成功（v2.0.0、v2.3.0、v2.5.0、v2.5.8）。** 注册与注销对准同一 Approved 位置，检查所有适用挂载点及相关类、服务器和 Approved 项，并向调用者传回真实结果。确认本就不存在可算已清；权限不足、枚举失败不能这样算。机器登记按上文事务边界处理。
- **SH-07 便携副本不应登记机器级路径（v2.2.0）。** 移动副本会让绝对路径失效，所以不只在切换时处理，启动、显式注册和语言同步也要考虑便携状态。现行自动清理只针对可核实的本副本；不要把显式注销也当成局部操作。
- **SH-08 磁盘替换不是外壳生效（v2.2.0、v2.3.0）。** 进程内 DLL 可能仍被映射；能打开、能改名、登记成功或发出关联变更通知，都不能证明旧映像已经释放或新菜单已被加载。
- **SH-09 构建失败不能伪装成交付（v2.3.0、v2.5.8）。** 资源编译须明确代码页；子进程等待、退出码、输出写入和清理结果都要检查。递归清理只限预定构建目录，不穿过重解析点；唯一名生成也要有上限。不能据以复用旧工具或旧 DLL。
  **现状澄清（2026-12-28，`buildtool/BuildTool.cpp:100–102,225–287,346–365`）：** 原记录中的递归限制是旧约束。新版 `--clean` 先核对清单，只对五个保留文件名中实际存在的项逐个调用 `Remove`，不递归；独占新建 GUID 暂存目录，发布后再清理暂存项。清理和发布不是整组原子操作。

## 历史决策

以下记录已调整或只适用于当时的取舍，不是现行登记、卸载或操作建议。当前边界见上文“设计局限决策”。

- **SHH-01 谓词拒绝的例外。** v2.2.0 为避免解压被误派成压缩，强调无法识别就拒绝。v2.3.0 澄清这不能解释成“两指针为空就失败”：ANSI 空指针也编码合法的槽位 0。v2.5.8 明确保留该编码和规范 ANSI 字符串回退，边界见 SH-02。
- **SHH-02 登记不再靠逐项返回值兜底。** v2.3.0 要求适用挂载点全部成功，v2.5.0 又要求注销汇总各项结果、遇删不掉的子键停止递归，以免误报或死循环。现行机器级登记已改用事务并在提交前核对，不能沿用旧版固定项数或把逐项成功当作提交成功。
- **SHH-03 安装器与映射占用。** v2.3.0 因独占打开和改名都不能证明 DLL 可删除，改以实际删除结果决定是否需要释放映像；同时放弃当时无法可靠调用的 Restart Manager 路径，优先恢复桌面，必要时延后删除。此处只记录当时被替换的探测和取舍，不是当前卸载流程或操作建议。
