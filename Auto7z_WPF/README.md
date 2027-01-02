# Auto7z WPF

[English](#english-guide) | [中文](#zh-cn)

## English guide

**Auto7z 2.6.1 — current source version** (`AssemblyVersion` / `AssemblyFileVersion`: `2.6.1.0`)

This directory contains the Auto7z WPF application, the command-line entry point and the watchdog. This guide complements the user guide at the repository root. It describes the current source, build and behavior. Outstanding regression and desktop acceptance tests do not count as release approval.

**Retention rule: Never delete the Chinese or English “Decisions on design limitations” section at the end of its language block. Only correct outdated or inaccurate entries on evidence, or append entries in both languages together.** Even an ordinary compression failure or cancellation can delete unrelated files added to the output directory (DL-11). Do not use task output directories for storage. Crash recovery can also remove unrelated data (DL-12, DL-13). Back up important files elsewhere.

## Building Auto7z

Requirements: Windows x64, Visual Studio 2022 or later and the .NET desktop development workload with .NET Framework 4.7.2 support. Building the Explorer context menu extension also requires the x64 C++ toolchain from Visual Studio Build Tools. The project has no NuGet dependencies. The assemblies include the 7-Zip ZS binaries `7z.exe` and `7z.dll` as resources.

Run this command in the directory containing `Auto7z_WPF.sln`:

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    Auto7z_WPF.sln /t:Build /p:Configuration=Release /p:Platform="Any CPU"
```

All three projects in the solution compile the same source:

| Project | Output | Subsystem and purpose |
|---|---|---|
| `Auto7z_WPF\Auto7z_WPF.csproj` | `Auto7z.exe` | Console; command-line entry point |
| `Auto7z_WPF\Auto7z_WPF.Gui.csproj` | `Auto7zGUI.exe` | GUI; double-click, context menu and drag-and-drop entry point |
| `Auto7z_WPF\Auto7z_WPF.Watchdog.csproj` | `Auto7zWatchdog.exe` | GUI; recovery helper launched by the application at startup (formerly after task locking; see WH-08) |

`Any CPU` is the solution platform name. The actual `PlatformTarget` is `x64` in both Debug and Release.

`Auto7z_WPF.csproj` explicitly lists 108 C# files as `Compile` items. Add new source files there, not separately in each wrapper.

The two wrapper projects import `Auto7z_WPF.csproj`. Together with the imported project they set the output type, assembly name, compilation constants, icon and intermediate directory for each entry point. Both wrappers set their icons **after** the import. The watchdog project also builds `App.xaml` as a `Page` rather than an `ApplicationDefinition` so WPF does not generate a second `Main`. Output goes to `Auto7z_WPF\bin\<Configuration>\`. The watchdog does not duplicate the application logic. `Services\WatchdogRunner.cs` provides its entry point only when `WATCHDOG_ENTRY` is defined.

The context menu extension is in `Auto7zShell` at the repository root. **The existing `buildtool.exe` is outdated. Do not run it.** Use a trusted copy reserved for this build, with no old tool or build outputs, and a private temporary directory. Verify the toolchain and the script before starting in the solution directory. The first step uses the Windows Python 3 launcher:

```bat
py -3 ..\Auto7zShell\buildtool\buildtool.py
```

Check for exit code `0` and verify that this step created the expected `buildtool.exe` before continuing:

```bat
..\Auto7zShell\buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

`--vcvars` belongs to the second step only. **Stop if either step fails. Never reuse an existing DLL.** Verify the new outputs, then deploy `..\Auto7zShell\build\Auto7zShell.dll` and all three executables together in one trusted directory. `-r` explicitly passes this copy’s entry point to the new `DllInstall`. Automatic cleanup in portable mode can unregister only this copy; an explicit `-ur` can unregister across copies. See the [Shell maintenance guide](../Auto7zShell/README.md).

## Source layout

This is a selection, not a complete inventory. Paths are relative to the `Auto7z_WPF\` directory containing this README:

```text
Auto7z_WPF/
├── Auto7z_WPF.sln
└── Auto7z_WPF/
    ├── Auto7z_WPF.csproj
    ├── Auto7z_WPF.Gui.csproj
    ├── Auto7z_WPF.Watchdog.csproj
    ├── App.xaml(.cs)                 Startup, entry routing, single-instance handling and recovery
    ├── Models/                       Enums, pending inputs and progress values
    ├── Services/                     Configuration, archive planning, 7-Zip, logs, task state, shell and cancellation
    │   ├── ArchiveBatchPlan.cs       Automatic dispatch and planning for missing archives and continuation volumes
    │   ├── ArchiveFormatMap.cs       Output formats and file signature detection
    │   ├── ArchiveReceipt.cs         Monitoring archive writes, file-set receipts and marker handling
    │   ├── ArchiveVerifier.cs        Archive checks for delivery and recovery
    │   ├── ConfigService.cs          JSON configuration I/O and recovery
    │   ├── ConfigService.Values.cs   Value parsing, missing keys and defaults
    │   ├── FileSystemHelper.cs       File operations and output directory name generation
    │   ├── FileSystemHelper.ProductNaming.cs  Localized labels and output name recognition
    │   ├── PasswordPromptService.cs  Password prompt results and limits on logging
    │   ├── RequestQueue.cs           Paths and mode stored per request
    │   ├── HandoffStore.cs           Local inbox for requests from other instances
    │   ├── SevenZipComponents.cs     Writing embedded components to disk and checking usability
    │   ├── ShellCommandService.cs    Command-line parsing and mode mapping
    │   ├── ShellMenuTaskRunner.cs    Context menu and drop tasks without a main window
    │   ├── SevenZipService.cs        7-Zip commands, volumes, processes and output
    │   ├── StartupRoute.cs           Console routing and attachment criteria only
    │   ├── TaskStateService.cs       Task locks, state and post-crash cleanup
    │   └── Hash/                     Algorithm registry, cores and hashing API
    │       ├── HashingService.cs     Hash calculation and manifest workflow
    │       ├── ChecksumWriter.cs     Line formatting and atomic manifest writes
    │       └── HashBatchResult.cs    Batch results and stale manifest outcomes
    ├── ViewModel/
    │   ├── MainWindowViewModel.cs     Main window state and request queue
    │   ├── AboutWindowViewModel.cs
    │   ├── MessageWindowViewModel.cs
    │   ├── PasswordWindowViewModel.cs
    │   ├── ProcessWindowViewModel.cs
    │   ├── ThemeColorPickerViewModel.cs
    │   ├── Auto7zViewModel.cs
    │   ├── Auto7zViewModel.Configuration.cs
    │   ├── Auto7zViewModel.Properties.cs
    │   ├── Auto7zViewModel.Results.cs  Result row and console task summaries
    │   ├── Auto7zViewModel.Progress.cs
    │   ├── Auto7zViewModel.Tasks.cs
    │   ├── Auto7zViewModel.Compression.cs
    │   ├── Auto7zViewModel.ArchiveOutputs.cs
    │   ├── Auto7zViewModel.Extraction.cs
    │   └── Auto7zViewModel.Feedback.cs
    ├── Views/
    │   ├── MainWindow.xaml(.cs)       Main window, drag and drop, queue, results and cancellation
    │   ├── MainWindow.Appearance.cs   Theme mode, colors and resource updates
    │   ├── AboutWindow.xaml(.cs)
    │   ├── MessageWindow.xaml(.cs)
    │   ├── PasswordWindow.xaml(.cs)
    │   ├── ProcessWindow.xaml(.cs)    Progress window for context menu and drop tasks
    │   ├── ThemeColorPicker.xaml(.cs)
    │   └── Theming/                   Appearance and WindowTheme
    ├── Resources/Languages/           en-US, zh-CN and zh-TW dictionaries
    ├── Resources/WindowDirectory/     WPF window resource dictionaries
    ├── Resources/Modules/             Embedded 7z.dll and 7z.exe
    └── Properties/AssemblyInfo.cs     Version 2.6.1.0
```

`Auto7zViewModel` is a partial class. Its task, compression, extraction, result display, feedback, progress and configuration logic is spread across `ViewModel/Auto7zViewModel.*.cs`. The windows and their code-behind are in `Views/`.

Other useful files in `Services/` include `WatchdogLauncher.cs` and `WatchdogRunner.cs` (watchdog), `SingleInstanceService.cs` (handoff), `AppPaths.cs` (data paths), `LogService.cs` (logs), `DataDirectoryMover.cs` (migration) and `ConsoleTaskRunner.cs` (console tasks).

**Maintenance changes verified on 2026-12-30.** In `Views/TabFocus.cs`, the four private static readonly fields `VisibleKey`, `MouseVisualEnabledKey`, `LastPointerProperty` and `NavigationKeyProperty` became `_visibleKey`, `_mouseVisualEnabledKey`, `_lastPointerProperty` and `_navigationKeyProperty`. Public dependency property names and registration strings did not change.

In `Services/TaskStateService.cs`, the output ownership and cleanup region grew from 303 to 325 lines. Only region markers changed in the subsequent split into three peer regions: ownership checks (92 lines), limited cleanup (125) and fallback fragment recognition and cleanup (112). That split preserved member bodies and order. These counts refer to the 2026-12-30 snapshot, not the current file; the guideline remains 150 lines.

## Entry points and execution

- Start `Auto7zGUI.exe` without arguments to open the main window. `Auto7z.exe [options] [files or directories...]` is the console entry point. Local command-line tasks report progress and prompt in the console.
- **Console output:** Auto7z handles `stdout` and `stderr` separately. Each stream redirected to a file or pipe uses UTF-8 without a BOM and flushes automatically, including for help, progress, prompts, unknown or conflicting options and other diagnostics. A stream still connected to the console uses its existing output code page. The code page and font can limit what the console displays. Redirection itself does not change exit codes.
- In the main window, choose the mode and set any passwords **before** dropping files or directories onto the task area. Dropping submits a request immediately. Dropping a valid directory onto the output path box instead sets the destination; for a file, it uses the parent directory.
- The context menu extension passes selected paths through named shared memory to avoid the command-line length limit. You can drop items directly onto `Auto7zGUI.exe` without the extension. Local context menu and drop tasks run in `ShellMenu` mode with a `ProcessWindow` and small dialogs, not a main window.
- The two executables are not interchangeable. With paths, the GUI normally treats the invocation as a drop. A mode switch alongside the shell’s shared-memory argument does not turn it into a console task. For normal invocations, both entry points reject unknown switches and conflicting mode switches before handling explicit help (`-h`); help takes precedence over running or forwarding a task even if paths are present.
- **Single-instance handoff (2027-01-01 update to DL-02).** `SingleInstanceService` matches the Windows SID, session, administrator role, effective data directory and program directory before sending paths. Directory names are normalized as strings, not resolved to physical identities. Only the default nonportable data directory retains the old mutex and pipe names; other names derive from the scope. All require a matching scope and `AUTO7Z_ACK_READY`. Old V1 and unscoped V2 clients are rejected; there is no V1 fallback. Update all three executables together.
- A positive ACK means **the incoming request was saved and verified**, not that the task ran. The sender can query a ticket without resending paths. The listener remembers only the last 1024 accepted IDs in memory; a missing ticket does not prove rejection. Only an unsent or explicitly rejected request can be taken over locally after reacquiring the mutex. An uncertain result after writing means exit `1`, no automatic replay. Check the queue and output before resubmitting.
- The main window and `ShellMenu` process new batches in FIFO order, one at a time. A multi-selection is one batch. Adjacent requests stay separate even if their modes match. The main window defers the next batch while busy, switching portable mode or showing a blocking dialog. For a right-click task, a drop onto the program icon or a GUI launch with paths, `ShellMenu` queues the first batch before starting its listener. While processing it can accept further requests, including CLI handoffs. Each batch has its own progress and cancellation state. Checking for an empty queue and stopping admissions share one lock.
- In an interactive Windows session, the first CLI instance can save later requests while running its own valid task. It never executes those requests, borrows the script’s input for them or waits for their results. Its exit code still reflects its own task. A noninteractive CLI does not provide this service.
- **Pending requests:** Open the main window without arguments in the original scope. Review paths before choosing **Continue** (current settings; reviewed batches precede new arrivals), **Discard** (this request only, not the inputs) or **Keep for later** (default; Esc or closing also keeps this and all unreviewed batches). Only this window reviews old `Pending` records. A claim is saved before dispatch. `Claimed` records without a known result are never automatically replayed, even if an interruption happened before execution. Check the original session and outputs. This limits automatic dispatch to at most once; it does not guarantee execution or survival of power loss.
- Holding the mutex does not guarantee readiness. The client shares a 25-second wait budget across connection, negotiation, transfer, ACK and ticket lookup. The server starts a separate 25-second budget per connection. These are not hard deadlines for callbacks, synchronous OS I/O, `WaitForPipeDrain` or process exit. If drain completion cannot be confirmed, the listener can stop accepting requests and retain the mutex.
- A local drop into the main window and a plain `Auto7zGUI.exe` launch with paths but no mode switch both leave the mode unspecified. The main window uses the visible selection **when that batch starts**, not when it arrives. This also applies after keeping and later continuing a pending request. Submitting a request does not freeze all settings. If several items are to be compressed, Auto7z may ask whether to combine them in one archive.
- `App.xaml.cs` uses `StartupRoute` to classify the invocation before selecting the data root. Recovery-only instances then return early. Both `Auto7z.exe` and `Auto7zGUI.exe` call `WatchdogLauncher.Start()` before dispatching Debug input, console commands or single-instance requests. They no longer wait for `job.lock`. At task registration `TaskStateService` calls only `RetryIfNeeded()`: at most one retry if the first `TryLaunch()` returned `false` (including a nonzero relay exit). Suppression, a missing executable or a timeout waiting for the relay does not trigger a retry.
- `Auto7zWatchdog.exe` runs the monitor itself; it does not start a monitor for itself or delete outputs. After the watched process exits, only a matching lock triggers `-recover` (DL-10). The recovery instance returns before the launch point, and `WatchdogRunner` also sets `AUTO7Z_NO_WATCHDOG=1` for it. Without a match it exits without requesting recovery. If it confirms that `job.lock` is absent, it may log `WD.NO_LOCK` for `active` or `cleaning`, or `WD.EXIT` otherwise. The absence of a log entry does not prove that monitoring failed to start.
- `Auto7zWatchdog.exe` runs independently, not as a child of the monitored application. Both main entry points use the system `cmd.exe` as a one-shot launcher (`/d /e:on /v:on /c start "" /b`). It exits immediately after starting the watchdog. Windows retains the exited launcher’s PID as the watchdog’s parent PID (PPID). After a normal shutdown with no matching lock the watchdog exits on its own. If the main process is forcibly terminated and a lock matches, the watchdog asks the original entry point to run `-recover` once, then exits. Without a match it does not request recovery.

### Operation modes

`OperationMode` is a main window setting that can be saved. `ShellCommandService.ParseOperationMode` maps `-a`, `-z` and `-uz` to `Auto`, `Zip` and `UnZip` respectively. It also accepts enum names, case variants and names in Simplified or Traditional Chinese. Unrecognized mode values fall back to `Auto`.

An unspecified GUI mode is not an explicit `-a`. In Compress Mode the main window packs an incoming ZIP file; in Decompress Mode it does not switch to compression for an ordinary folder. An explicit switch fixes the mode for that batch without changing the main window selection. A CLI task defaults to `-a` even on handoff. The small progress window defaults to `Auto` without a switch. Explorer menu commands specify `-z` or `-uz`. Pending requests already stored with `-a` remain automatic.

The fallback for unrecognized mode values does not accept unknown command-line switches. Known switches take precedence. If an otherwise unrecognized switch-like argument names an existing file or directory, it is treated as a path.

Automatic mode checks file signatures first. It extracts archives individually and sends ordinary files and directories to compression, so a mixed batch can produce both kinds of work. Only `7z`, `zip` and `tar` are selectable archive formats. Recognizing or extracting rar, gz, bz2, xz, zst and other formats does not make them independent output choices. Zstd can further compress tar to `.tar.zst`.

For an input selected for extraction, Auto7z plans a second pass to unpack an inner tar only if the logical name has a compressed-tar suffix **and** the detected format is either unknown or a single stream (gz, bz2, xz or zst). A `.tgz` with a ZIP signature does not trigger a second pass just because of its extension.

In `Auto` mode, a compressed-tar suffix alone does not send an ordinary, non-split file with no recognized signature to extraction.

### Missing inputs, missing volumes and batches

- Preflight counts missing or inaccessible paths it rejects in `LastRejectedInputCount`. Processing continues if usable inputs remain, but a local CLI task does not report full success in this case.
- While the mode is unspecified, handoff preflight checks the input but keeps the selected path (for example, `split.zip.002`) or a logical name that resolves to an existing first volume. It does not substitute `.001` before dispatch.
- In `Auto` and `UnZip`, a logical name that does not itself exist can still resolve to an existing `.001` first volume. `ArchiveBatchPlan` checks again for `.001` at execution time, so it can pick up a volume added after preflight. It does not wait for downloads. It deduplicates by first-volume path when that volume is found. `Zip` keeps the selected volumes, whether chosen in the main window or specified with `-z`.
- In automatic mode, if a continuation volume lacks its first volume, the expected first volume is added to `Missing` only once and only if the base name identifies a supported archive, including rar, single-stream formats and compressed tar. Names such as photo.002 and `report.2024` do not indicate missing volumes just because of their numeric suffixes. `.001` itself and sets with an existing first volume follow the split-volume rules.
- A missing archive or first volume triggers a warning and marks the task as failed. Other valid items can still proceed. If all remaining inputs are missing, the task fails.

### Split volumes

`Volume` is a text value in MB, default `2000`. `tar` never splits. A blank value means unset and produces no split; `0` explicitly disables splitting. A valid size must contain only digits and convert to bytes without overflow. Signs, decimals, thousands separators, values outside the range of `long` and byte conversion overflow are invalid. Compression continues without splitting and logs a `Warning` rather than passing an overflowing `-v` to 7-Zip. Auto7z adds `-v` only when the measured input size strictly exceeds the valid volume size.

For formats that support splitting, the parser trims surrounding whitespace and accepts only ASCII digits. It counts 1 MB as 1,048,576 bytes. The measurement is a threshold check, not a complete inventory. Unreadable subtrees can lead to a warning and an underestimate.

## Passwords, errors and cancellation

### Passwords

Extraction allows at most three attempts per archive, **including the first call**, not three additional retries. The first attempt uses `UnzipPassword` if set. Auto7z prompts only if it detects a password request or a wrong password and another attempt is available. The first prompt simply asks for a password. A retry prompt reports a wrong password only if that error is detected on the second or a later attempt. `PasswordWindow` uses a plain-text `TextBox` to support Chinese input. Protect stored passwords as sensitive configuration data.

The following outcomes are distinct:

- Confirming an empty string triggers a retry; it does not dismiss the prompt as cancelled. **Command-line limitation:** `SevenZipService` omits the password argument for both empty and unset passwords. This is not the same as explicitly passing an empty password to 7-Zip.
- Clicking Cancel, pressing Esc, closing the password window or an interaction failure returns `null`. Unless the task token has been cancelled, Auto7z skips just this archive, records a failure and continues with the others.
- Auto7z adopts a newly entered, nonempty extraction password only after verification. It does not save the compression `Password` as the extraction password.
- If the task token is cancelled while the password window is open, the window closes and the entire batch stops.

A nonempty password is passed to `7z.exe` via `-p` only for formats that support encryption. `tar` omits it. The configuration stores passwords in plain text. Other users with sufficient local privileges may also see the command-line argument (DL-21). Once the extraction command succeeds, Auto7z tries to save a newly verified nonempty password to `UnzipPassword` immediately, even if automatic saving on exit is off (DL-22). It skips an unchanged value and checks for intervening edits before saving.

### Results and log levels

`CommandResult.Outcome` distinguishes success, partial success, failure, cancellation and timeout. After cancellation, timeout and failure have been ruled out, exit code `1` means `Partial`. It does not prove that an archive exists. For compression, a warning can be shown as completion only after the delivery checks below pass. The result row has three states (success, warning, failure); a warning can still mean `LastTaskFailed` is true and the local CLI returns `1`.

`ErrorLevel` has no UI control. All product entry points, including the relay, watchdog and recovery, use `LogService.WriteLog(message, level)` with the same filtering and single-line format. Each process reads the level from its active data directory; it does not monitor the file for changes. At `Info`, routine messages go to `Logs\Auto7z_yyyy-MM-dd.log` and warnings and errors to `Logs\Auto7z_Issue_yyyy-MM-dd.log`. The default `Warning` records only warnings and errors; `Error` records only errors. Neither setting adds routine messages to either file. Files are created only as needed.

**Paths in logs (2026-12-31).** To help diagnose invalid inputs, the single standard logger keeps Windows drive/UNC paths, Unicode and spaces, plus the text that follows a path. `SingleLine` escapes only CR, LF, VT, FF, the C0 separators U+001C/U+001D/U+001E, and U+0085/U+2028/U+2029 (for example, `\r\n`) so one message cannot start another record; it does not replace a real path in the log with a `[path]` summary. **Review logs before sharing:** file names, user names and network shares may be visible. Task error boxes and console results retain short prompts, while ordinary logs retain the original business message. Command diagnostics use fixed summaries and do not copy passwords, command lines, raw 7-Zip output or process exception messages. If the program detects that its own `7z.exe` is missing, the log can include the checked component path. All product entry points, including the relay, watchdog and recovery, use `LogService.WriteLog(message, level)`; no caller-specific watchdog or audit writer remains.

For incomplete output, recovery uses a fresh `recoveryId` to link the grounds for cleanup (`decision`) and the observed result (`outcome`). Both warnings include the output directory and are filtered out at `Error`. Not finding the directory afterwards does not prove that this run deleted it.

**Superseded by DL-43 (2026-12-31).** The old watchdog channel could write routine messages at `Warning` and warnings at `Error`. Recovery once used a separate audit channel that kept the full target path. Older copies may still behave this way.

Auto7z CLI exit codes are separate from 7-Zip exit codes. A successful handoff does not mean the receiver has completed the task.

| Code | Meaning |
|---|---|
| `0` | Help displayed normally, registration or unregistration succeeded, the local task succeeded, or the request was accepted without any preflight skips |
| `1` | Failure, cancellation, skipped inputs or entries, failed registration or unregistration, or a failed or uncertain handoff without local takeover |
| `2` | No task ran: unknown or conflicting switches, missing arguments or no usable input |

**Small-window exit code (DL-02, DL-03, DL-18).** `App.xaml.cs` → `RunFromShellMenu` combines the results of all batches in the receiving process, not the sender’s ACK or the DLL’s `InvokeCommand` result. Any failed or cancelled task, batch exception, interrupted wait, batch still queued at shutdown or unconfirmed claim or completion returns `1`. With any usable input, skipping even a whole other batch also returns `1`. Otherwise, all-success returns `0` and no usable input across all batches returns `2`. A later success does not erase an earlier failure.

Auto7z starts optional checksums only after confirming compression and closing the job for that output. Cancelling just the calculation keeps the archive and all volumes. If cancelled before commit, `ChecksumWriter` tries to remove only its own unpublished temporary file, not an existing manifest at the final path. It does not roll back a completed replacement. That cancellation alone does not make the completed compression fail (DL-30). Cancelling while 7-Zip is still writing is different (DL-11).

### Batch cancellation and duplicate feedback

- Left-clicking Close exits immediately when idle. Otherwise the main window stops accepting requests under the same lock used for admission. It requests cancellation only of the batch running on the first close request, waits for any startup, portable mode switch or blocking dialog, then drains accepted batches before closing. Repeated close requests do not cancel later batches. Prompts may still need answers. Right-clicking Close only requests cancellation of the current task without exiting; that action has no keyboard or UI Automation equivalent.
- The progress window’s Cancel button, title-bar close button and keyboard activation fallback all use `RequestCancel()`. Closing is intercepted while the task runs and allowed only after cleanup. Esc in the password window does not take this batch cancellation path.
- If the small window’s dispatcher frame exits unexpectedly while its worker is still running, the instance stops accepting requests, requests cancellation and retains the mutex until that worker finishes. It reports batches not started or still being committed. Check the main window for saved, unclaimed requests. The local first batch and drops directly onto the main window are not saved in the inbox.
- `CancelCurrentTask()` requests that the current child process stop. No further archives in the batch are started. If extraction of the inner tar is cancelled, the cancellation path runs after cleanup. `Auto7zViewModel.Tasks.cs` resets `_cancelFeedbackReported` for each batch. `Auto7zViewModel.Feedback.cs` uses it to suppress repeated feedback only when the batch token is cancelled. It does not guarantee exactly one report for every `Cancelled` result.

## Themes and configuration

The theme settings are `ThemeMode` and `ThemeColor`:

| Key | Default | Meaning |
|---|---|---|
| `ThemeMode` | `Light` | `Light` forces light mode; `Dark` forces dark mode; `Auto` follows the current Windows appearance |
| `ThemeColor` | `#1C71D8` | Accent color in `#RRGGBB` form; normalized to uppercase on save, with invalid values falling back to the default |

The main window offers presets, a custom color picker, a preview and a reset to defaults. `ConfigService` normalizes theme values on read and write. `Views/MainWindow.Appearance.cs` and `Views/Theming/` apply the palette to the main and secondary windows, taking the system high-contrast setting into account. `Auto` follows the system’s light or dark mode without overwriting the user’s selection with the resolved value.

Configuration locations:

- Normal mode: `%LOCALAPPDATA%\Auto7z\Auto7z.json`.
- Portable mode: a `.config` directory beside the executables enables this mode. The data directory is `.config\Auto7z\` under the program directory.
- Test tools can set `AUTO7Z_DATA_ROOT` to a valid absolute path to redirect normal-mode data to a controlled root. Relative or invalid values are ignored.

`AppPaths` appends `Auto7z` to the selected root. The portable-mode tip refers to the default local path; the unwritable installation directory warning reports the actual data directory.

`HandoffStore` uses `HandoffQueue` under that directory on verified local NTFS, with exclusive access and a user-only access list. Pending paths and mode are **not encrypted**; no passwords or configuration are copied. Protect this folder and any leftover temporary files. Limits include 128 live records, 1024 recent terminal records, 32768 paths per batch, an 8 MiB transport limit and a 16 MiB snapshot. An unavailable or unverified inbox cannot acknowledge incoming work; local work can still run.

Resolve pending requests before switching data directories. Active or unresolved work, a damaged inbox or leftover temporary files can block migration. The mover does not copy or merge inboxes. It can retire a verified source inbox containing only terminal records. Restart after changing roots to accept requests in the new location.

**Receiving during a switch (DL-02, DL-09).** `MainWindowViewModel.TogglePortableAsync` detaches the inbox before migration. If the move returns `false` or throws, `RequestQueue.TryResumeAfterMigration` checks that the in-memory mode agrees with the `.config` directory and that the current scope matches the original listener. Only reopening the original inbox under those conditions restores admissions. If closing the old inbox throws or receiving cannot resume, the main window warns that the queue is unavailable and requests a restart. A successful move leaves the old listener unable to accept requests. Resuming the queue does not guarantee that data was rolled back.

The presence of the `.config` directory, not `IsPortable`, determines portable mode. `ConfigService` writes JSON using a temporary file and replacement, preserving unknown extension keys. If the primary configuration is corrupt, it tries `.bak`. If both are corrupt, it rebuilds defaults without rotating the damaged primary into the old backup.

For moves that require source cleanup, DataDirectoryMover stops if it encounters source links or cannot establish that it is safe to continue. Conflicting originals go to a rollback area. A pending record is written to disk before source cleanup. If switching modes fails, it attempts to restore only the items recorded as deleted by this move, not to copy the entire tree back. When the outcome cannot be verified, it preserves the destination, originals and records and blocks affected moves. **First back up both sides and any sibling `.Auto7z.auto7z-pending` and `.Auto7z.auto7z-rollback` entries.** A plan is not a record of completed operations. Neither rollback after power loss nor automatic repair is guaranteed.

A missing primary configuration is different from a corrupt one: if the main file is absent, `ConfigService` first tries to create a default file. Do not rely on deleting the primary to restore `.bak`.

The watchdog looks first for the task lock in the data directory selected by portable mode. The alternate location additionally requires the start times from the lock and the monitored process information to be present and match. Logs follow the directory of the matched lock. If a lock or state file is in use at finalization, `TaskStateService` keeps the task identity so the same process can recheck and retry. An old backup cannot substitute for confirmation of completion. Persistent contention, a lock from another task or insufficient evidence can still prevent takeover. Do not edit lock files. Simulating a stale PID while preventing lock deletion can leave explicit recovery unfinished.

This lookup order applies when the watchdog receives both data roots. With legacy single-root arguments, it checks only the supplied data directory.

## Outputs and verification

Each task uses a separate output directory. The pattern below shows the English labels:

```text
[source name]_[compressed|extracted]_[16-character hash token]
```

For compression, the source name comes from the first input in the batch; for extraction, it comes from the logical archive name. `FolderTag_Compress` and `FolderTag_Extract` supply the middle label in the current language. Cleanup recognizes labels in all three languages. The directory name is only the first check. `TaskStateService` also checks the ownership marker. A name that looks like generated output is not evidence that deletion is safe. A matching marker does not establish the origin of every file. After a crash, a separate, limited cleanup rule may apply if the marker is completely absent (DL-13).

The 16-character token is derived from a timestamp and a process-local sequence number. It is not a hash of the source contents.

**Keep other files out of extraction directories too.** On an extraction failure or cancellation, `CleanupUnfinished` may attempt to remove the unfinished output directory recursively after path safety checks. This path does not require the matching ownership marker used for ordinary compression failure. Files added to the directory can be lost.

- **Recovery after interruption:** `TaskStateService` assesses top-level archive candidates using `ArchiveVerifier` results where applicable. It keeps outputs classified as `Complete` or `Unknown`. Even an `Incomplete` verdict requires other cleanup conditions to be met. A `files-v1:` file-set receipt may be recorded during writing. It is not a content hash, and legacy cleanup does not require the plan, receipt and current snapshot to agree. This is not an automatic integrity test after every compression. Some files may remain for manual inspection; unrelated files added to the directory may also be deleted (DL-11 through DL-13).
- **Changed extensions:** Only when recovery of a `Compress` job still finds `Incomplete` does `ProtectRenamedArchive` check other safe top-level files for supported signatures and run a separate `7z t` without a password. One verified single-file archive is enough to preserve the output, not to prove every item succeeded. The extra check allows up to 128 entries and two tests sharing a 12-second budget, not a hard I/O deadline. Unverifiable encryption, suspected missing volumes, temporary files alone or uncertain identity mean keep for review. Ordinary failure, cancellation, ownership and cleanup scope are unchanged.
- **7-Zip child receipt:** Registration rechecks the current job and process identity, writes and reads back the primary state, and can try up to three times. Cancellation stops retries, not the initial attempt. A missing receipt is not proof that the child exited or permission to terminate it.
- **Checksum manifest:** `Services/Hash/HashingService.cs` computes hashes. The algorithm catalog is in `HashAlgorithms.cs`. A split set shares one manifest. Progress resets for each manifest. Unreadable inputs are missing entries. If the length or last-write time changes during reading, the line is kept but flagged separately in `HashBatchResult`. Either makes the manifest incomplete. When collection or hashing returns an incomplete result with no rows, Auto7z tries to remove any stale manifest and reports one of three outcomes: absent, removed or unconfirmed. An empty request to the public API does not trigger that cleanup.
- **Split sets:** `SevenZipService.CollectChecksumFiles` skips temporary and invalid volume names. It checks the observed sequence for gaps, duplicate numbers, excess leading zeros and numbers outside the supported range. It cannot infer a missing last volume. Incomplete collection counts as failure even if the readable entries produce a list.
- **Manifest errors (DL-14, DL-30):** On a non-cancellation exception during collection, hashing or writing, `ViewModel/Auto7zViewModel.ArchiveOutputs.cs` sets `LastTaskFailed` and calls `ReportChecksumWarning` (`Warning` subject to filtering, plus `stdout` in console mode). The archive and volumes stay in place. `Auto7zViewModel.Compression.cs` reports partial success with a warning; the local CLI returns `1`. Do not assume an older list was removed. This differs from skipped checksums after unconfirmed job closure and from checksum-only cancellation.
- **Embedded components:** `SevenZipComponents` checks the target for reparse points, creates a new temporary file exclusively, then moves it into place or replaces the target. Usability checks look for a nonempty file and compare its length with the expected length when available. They do not compare bytes or verify signatures.

`GenerateSHA256` is the switch for writing a manifest. `Auto7zViewModel.ArchiveOutputs.cs` calls `HashingService.WriteChecksumManifest` with the selected algorithm; the default is `sha256`. If probing an existing component throws an exception, the usability check may still accept the file. This does not establish its integrity.

### State-file cleanup and archive delivery (verified fixes, 2026-12-30)

- **State files, not task outputs.** `RecoverUnderLock()` calls `CleanupStaleTempFiles()` first, including with no job lock, empty state or `done`. Under the migration gate it looks only at top-level `TaskState.json.tmp.<PID>` in a verified local data directory. It skips noncanonical or current PIDs and requires another PID to be confirmed dead both before opening the file and while holding it exclusively. Live or uncertain writers, busy files, links and unverified boundaries are left alone.
- **Failed writes.** `WriteStateAtomic` attempts to remove its own unpublished temporary file on failure. `TryDeleteStateTemp()` compares volume and file ID with the creation handle before marking the same exclusively opened object for deletion. It must not delete a different file now using that name. The former PID-based `TryDeleteTmp` is historical (WH-10). `WriteStateAtomic` only attempts this cleanup for a temporary file created by that write, never after a skipped or successful write.
- **Delivery.** For every step, `AcceptCompressionOutput()` requires a successful command, the expected file or first volume and `ArchiveVerifier.CheckCompressionOutput()` returning `ArchiveIntegrity.Intact`. A warning (`Partial`), truncated command output, pending cancellation or an abnormal `.7z` start header, including an unfilled placeholder, calls for `7z t` on that output when safe. The check supplies no password. A suspect header alone never authorizes deletion.
- **Diagnostics.** For `7z t` exit code 2 the verifier checks diagnostic line prefixes, not arbitrary substrings of echoed paths. Directories named `password` or `Password123` no longer mask explicit damage. Genuine password or access errors take precedence; a file in use, timeout, missing component or unrecognized language without a known damage diagnostic still means `Unknown`.
- **Failure or cancellation.** `Unknown` fails delivery, keeps the output for manual review and cannot authorize cleanup. `Incomplete` can lead to cleanup, not unconditional deletion. `CleanupFailedCompression` now evaluates the set even if an archive exists. It retains `ProductSetVerdict.Complete` and `Unknown`; only `Incomplete` with rechecked task, state, lock, path, generated name and owner marker permits broad directory cleanup. The marker does not prove individual file ownership. A job can end and release its lock despite leftovers; do not rely on another automatic attempt.
- **Before checksums (2027-01-01).** `_compressionStageSucceeded` resets for each compression batch and is set only after all steps pass. Failure or `Unknown` still fails delivery and cannot produce a manifest. After releasing the input list, `Auto7zViewModel.Compression.cs` calls `TryFinishBeforeChecksum()` if checksums are enabled. Before enumerating outputs, `TaskStateService` must close that specific job, write and recheck `done` in the primary state file and confirm removal of the original lock and owner marker. An old backup or `done` alone is insufficient.
- **Unconfirmed closure or cancellation.** If closure cannot be confirmed, Auto7z skips checksums and writes no new manifest. It reports a `Warning` (subject to log filtering and availability) and, in console mode, a console message. That alone neither deletes the archive nor marks compression as failed; partial results remain partial. A crash before closure or an exit with the job still active after failed commits can still trigger the existing recovery and cleanup rules. Cancelling only an unfinished checksum reports that no new manifest was generated and keeps all volumes (DL-30).

## Testing and verification limits

**Auto7z 2.6.1 — current source version.** Independent isolated checks covered handoff and closing with a real WPF dispatcher, hidden windows and substitute workers. Separate checks used real 7-Zip on synthetic inputs for job closure, checksum cancellation and selected recovery cases. Neither these checks nor the earlier results below establish full regression, desktop or Explorer acceptance, or release approval.

The integrated sources built in Debug and Release. Additional isolated probes covered scoped pipes, durable requests and selected changed-extension cases. They do not establish live multi-session, UAC, legacy-client interoperability or physical power-loss behavior.

**The original test entry points remain blocked for safety (VB-02). Do not run them on an everyday host.** The `run_regress.py` and `run_system_test.py` suites under `testtools/` have not been run in full. They may terminate other processes by image name or trigger registration, UAC and other system actions. A dedicated copy, private TEMP and isolated `AUTO7Z_DATA_ROOT` alone are insufficient. Control system side effects and verify the PID, actual image path and creation time before terminating a process. See the [test lifecycle requirements](../testtools/md/TEST_LIFECYCLE.md).

After four early rounds of allowlisted checks, the revised version was retested in isolation. All three projects were built for the target framework in both Debug and Release. Library checks covered the revised path boundaries, volume name matching, configuration recovery, the in-memory queue and file moves in synthetic directories. That library run did not launch the product and cannot replace full-package testing. Dynamic regression coverage remains incomplete for inner tar cancellation, password and split-volume combinations, actual forced termination and watchdog recovery, permissions and reparse points. The historical record reports 290 library checks across both configurations and 136 targeted checks of the revised task-state logic as passed.

The main window’s DragOver handling can still access the disk synchronously and stall on slow drives or network paths. The live GUI, screen readers, DPI and multiple displays, themes and high contrast, Explorer context menus and drag and drop, registration and unregistration, UAC, installation, signing, dependencies and rollback still need verification.

**Additional isolated evidence, 2026-12-30.** The dedicated temporary-file regression passed 68 checks in each of Debug and Release (136 total, separate from the earlier 136 above). Nonportable Release recovery was checked by file state, not exit code alone. Five watchdog comparison groups covered startup, interruption of a monitored task, entry points, suppression and normal exit. An isolated interruption did trigger recovery; it does not establish why an earlier incident left no log. These results do not establish full desktop, portable crash or forced-termination coverage. See the [test guide](../testtools/md/README.md) for limits.

**Isolated checks, 2026-12-31.** Standard Debug and Release builds of all three entry points completed without warnings or errors. Separate builds with XML documentation enabled still reported missing documentation (`CS1591`, `CS1573`). Library checks with synthetic directory names exposed a limit in legacy name recognition (see the WH-05 clarification below). These checks did not exercise the live UI or crash cleanup.

**Isolated checks, 2027-01-01.** File and pipe captures checked raw bytes and exit codes; private consoles covered CP936 and CP65001, including mixed redirection. Tests using the application assemblies without visible windows verified queued mode changes, explicit switches, restart and review, split-volume contents and small-window processing. These checks did not validate the fixes in live windows, real drag and drop or Explorer.

## Historical decisions

These choices were superseded or specific to a migration. The current limits follow under “Decisions on design limitations”.

- **WH-01 Distribution and upgrades.** v2.0.0 split one entry into GUI and console entries. Shortcuts and installers needed changes, prompting a major version bump. The two-executable list in v2.0.1 became incomplete when v2.5.5 added the watchdog. In contrast, v2.5.3 only aligned version resources and repaired test tools, so only the patch number changed.
- **WH-02 Mixed batches and warnings.** v2.2.0–2.3.0 temporarily retained silent `0` returns for some missing paths in mixed batches for script compatibility. v2.4.0 reported skips and returned `1` so bad input would not look like full success. v2.5.0 used failure coloring for partial success. v2.5.1 introduced a separate warning state.
- **WH-03 Configuration migration.** The v2.1.0 move to JSON kept key names and defaults but did not import legacy XML. Early versions rebuilt defaults directly on corruption. v2.5.8 started trying a valid backup first to preserve prior settings. The old `IsPortable` flag could disagree with actual directories and stopped deciding portable mode in v2.2.0.
- **WH-04 SHA256 implementation.** v2.1.0 preferred CNG for throughput with managed fallback if unavailable. v2.3.0 addressed small-file metadata costs by collecting sizes during enumeration and reusing instances instead of increasing parallelism. v2.4.0 removed the old service wrapper. The current core calls `SHA256.Create()` without guaranteeing a specific provider or the historical throughput.
- **WH-05 Output directory names.** For readability v2.5.2 replaced opaque 43-character names with a source name, task label and 16-character tail. The source part was then capped at 50 characters. Current code truncates to the space left in the full name. New tails omit underscores but recognition still accepts old tails containing them.
- **WH-06 Failed checks and stale locks.** v2.5.5 treated checks failing for lack of a password as fragments. Current checks classify recognized password diagnostics as `Unknown`. That release kept locks for uncertain outputs until the next startup. To prevent indefinite blocking, v2.5.8 called for keeping the output and releasing stale locks after confirming `done` on disk. That historical requirement is not a guarantee across all current recovery paths.
- **WH-07 Which files may be deleted.** To avoid a partial set looking complete, v2.5.4 required marker verification before whole-directory cleanup and kept outputs without a marker. v2.5.5 added a limited fallback because the marker could disappear first. Its integrity-based scope for unmarked archives no longer applies either. The v2.5.8 description of preserving ordinary and unrelated files is not a current guarantee. Broad cleanup risks are accepted; a directory marker is not per-file proof. See DL-11 through DL-13 for ordinary failure, crashes and absent markers.
- **WH-08 Monitoring begins at startup (verified change, 2026-12-30).** Waiting for task registration left an interval with no monitor. Both main entries now start monitoring before routing. A matching lock is still required for takeover, not for launch (`App.xaml.cs`, `WatchdogLauncher.cs`, `WatchdogRunner.cs`).
- **WH-09 A warning is not delivery (verified fix, 2026-12-30).** With a placeholder header, exit 1 and an output file used to yield `Partial` and `Succeeded=true`. Normal finalization could then write `done`, remove `job.lock` and claim a damaged archive was intact. The per-step gate in `Auto7zViewModel.Compression.cs` now separates delivery from job closure.
- **WH-10 State-file temporary cleanup (superseded implementation, 2026-12-30).** The reference to `TryDeleteTmp` under “Failed writes” is historical. The old code also tried to remove the current PID’s temporary name after skipping or completing a write. A PID in a name does not identify the file. `TaskStateService.WriteStateAtomic` no longer does that. On write failure it calls `TryDeleteStateTemp` only for a temporary file newly created by this write, and requires a matching object identity before removal. This corrects the implementation under DL-24 and DL-27; this is separate from startup checks for stale state files and archive cleanup. Evidence: the two methods and isolated identity and file-contention checks.

**Earlier corrections, indexed here on 2026-12-30.** WH-08 already superseded DL-39’s launch-after-lock description; WH-09 already superseded treating a command warning as proof of delivery (DL-03/DL-18). The no-candidate example in DL-11 is not an exclusive condition (`CleanupFailedCompression`). These earlier corrections do not retire the current limits.

## Decisions on design limitations

<!--
AI / Agent：**Retention rule: Never delete either language section, its heading, this rule or any recorded entry. Only correct outdated or inaccurate entries on evidence, or append new entries at the end of both sections. Keep both languages equivalent and preserve IDs, subjects, order and decision history. Never renumber, reuse IDs or reorder entries. Record status, date and evidence for corrections or resolutions. Retain the original record even after closure.**
-->

DL records design trade-offs. KI tracks known issues and VB tracks verification limits. Neither KI nor VB means permanent acceptance of a defect or a commitment to release.

- **DL-01 Build and deployment.** Target Windows x64, VS 2022+ and .NET Framework 4.7.2. Shell also requires x64 C++. Do not run the outdated `buildtool.exe` or reuse an old DLL. Build in the order above using a trusted, exclusive copy and a private temporary directory. Stop on failure, verify and deploy with all three entry points built from the same source. `-r` specifies this entry point. Automatic portable cleanup affects only this copy; explicit `-ur` can unregister across copies.
- **DL-02 Handoff and queue.** ACK means queued, not completed. Holding the mutex does not imply a listener. New receivers keep only the latest 1024 accepted IDs in memory, with no deduplication across restarts. Local takeover of an unsent or explicitly rejected request requires reacquiring the mutex. If the result is unknown after writing, exit `1` without replay and check the output first. Older senders may replay. A selection forms one batch; adjacent requests stay separate. Active tasks, portable mode changes and blocking dialogs defer the next batch.
- **DL-03 Results and logs.** CLI `0` can mean local success, help, successful registration or handoff without skipped input. `1` includes failure, cancellation, skips or uncertain handoff without takeover. `2` means no task ran. A 7-Zip exit of `1` with output is partial success, distinct from the app’s exit codes. Commands can succeed, partially succeed, fail, be cancelled or time out. Result rows show only success, warning or failure. `ErrorLevel` has three levels, defaults to `Warning` and has no UI control. Issue logs are in `Logs` under the data directory.
- **DL-04 Inputs and formats.** Unknown modes fall back to Auto. Headers take precedence and mixed batches can split. A second compressed-tar pass requires a matching suffix and either no detected format or a single-stream format. Selectable formats are 7z, zip and tar (tar can be further compressed to `.tar.zst`). Recognition does not imply creation. Rejected paths affect the result. Missing archives or first volumes trigger warnings and failure, but valid items may proceed. Execution rechecks `.001` without waiting for downloads and deduplicates by first volume. Explicit Zip keeps selected parts. A numeric suffix alone does not establish a missing volume.
- **DL-05 Volumes.** `Volume` defaults to 2000 MB. Tar never splits, blank means unset and `0` disables splitting. Non-digit values or overflow in the number or byte conversion produce a `Warning` and no split. Total size must strictly exceed a valid threshold.
- **DL-06 Passwords.** Each archive gets at most three attempts, including the first. Try the existing extraction password first and prompt only if needed and another attempt is available. Plain-text entry supports Chinese; protect stored passwords. Confirming an empty string retries but omits the password argument, just like an unset password. Closing, pressing Esc, cancelling input or an interaction failure skips and fails just that archive unless the task token is cancelled, which stops the batch. Only verified nonempty new extraction passwords are adopted. The compression password is not a substitute.
- **DL-07 Cancellation.** Left-clicking the main close button exits. Right-clicking requests cancellation only, with no equivalent keyboard or UI Automation action. Cancelling or closing the progress window requests batch cancellation and waits for cleanup. Batch cancellation requests termination of the current child process and starts no further archives. Inner tar extraction cleans up first. Duplicate feedback is suppressed only for a cancelled batch token, not for every cancellation result.
- **DL-08 Appearance and configuration.** Defaults are `Light` and `#1C71D8`. Auto does not persist the resolved system appearance. Invalid accent colors revert to default. The `.config` directory beside the program, not `IsPortable`, determines portable mode. In normal mode `AUTO7Z_DATA_ROOT` requires a valid absolute path. Saving uses a temporary file and replacement, preserving unknown keys. A damaged primary configuration falls back to `.bak`. If both fail, defaults are rebuilt without replacing the backup with the damaged primary.
- **DL-09 Data migration.** Back up both sides and any sibling `.Auto7z.auto7z-pending` and `.Auto7z.auto7z-rollback` first. Source links or uncertain safety stop moves that require source cleanup. Conflicting originals go to the rollback area. Pending items are recorded before source cleanup. On failure, restore only items recorded as removed by this move. Uncertainty preserves the destination, originals and records and blocks affected moves. A plan is not a completion record. Power-loss rollback and automatic repair are not guaranteed.
- **DL-10 Watchdog and locks.** The watchdog is not a manual entry point. It requests recovery and does not delete outputs directly. Portable mode determines which lock location is tried first; the alternate requires both start times to be present and match. Logs follow the matched location. The same process can recheck and retry normal finalization after contention; this does not mean the watchdog keeps reading the lock. An old backup cannot confirm completion. Persistent contention, a foreign lock or missing required evidence can prevent takeover. Do not edit locks: simulating a stale PID while blocking lock deletion can leave explicit recovery unfinished.

- **DL-11 Accidental deletion on ordinary compression failure or cancellation (CALL-015, accepted design limitation).** Independent review confirmed that ordinary compression failure or cancellation can trigger broad legacy cleanup even without a crash. The decision is to retain this behavior and accept the risk of data loss. **The file-set receipt need not match the current snapshot.** If the active job, lock, state, path, generated directory name and job ownership marker check out and there is no top-level archive candidate, cleanup can delete unrelated user files (including same-name files) and subdirectory contents in the output directory along with fragments. For example, `readme.txt` added later beside `big.7z.001.tmp` can also be deleted. A directory marker cannot establish ownership of each file. The program cannot reliably identify user additions. **Do not add files to task output directories. Back up important data elsewhere.**
- **DL-12 Broad cleanup after a crash.** Lock, process identity, applicable child-process and path checks remain. Outputs judged `Complete` or `Unknown` are kept. Only an `Incomplete` verdict permits cleanup. Having no applicable top-level candidate can also yield this verdict. An intermediate `.tar` in Tar+Zstd compression is not a final deliverable. With a matching marker, legacy cleanup can recursively delete unrelated content, additions made after assessment and even useful extracted files. The job can be marked done and unlocked despite leftovers. Another automatic attempt is not guaranteed; inspect leftovers manually. Recovery is not an automatic integrity test after every compression.
- **DL-13 Missing marker after a crash.** If an ownership marker is detected but mismatches or cannot be verified, outputs are retained without fallback. Only a wholly absent marker and passing all other checks can permit limited top-level cleanup by filename: `.7z`, `.zip`, `.tar`, `.gz`, `.zst`, `.xz` or `.bz2` followed by `.tmp` or `.NNN`, or any name followed by `.NNN.tmp` (NNN is exactly three ASCII digits, including `000`). This is nonrecursive and does not cover all `.tmp` files. User files with matching names are also at risk. Ordinary failure or cancellation requires a matching job marker at entry.
- **DL-14 Verification limits.** Split volumes share a checksum manifest. Progress resets per manifest; unreadable inputs count as missing. A `files-v1:` file-set receipt is not a content hash. Embedded components use reparse-point checks and exclusive temporary-file creation, but availability checks only test for nonempty files and expected length when available, not byte equality or signatures.

- **KI-01 Drag responsiveness.** Main-window `DragOver` may still perform synchronous disk access and stall on slow drives or network paths.
- **VB-01 Version and historical evidence.** [Corrected 2026-12-29 user-finalization:2.6.0] Auto7z 2.6.0 is the official release. The 290 dual-configuration library checks and 136 task-state checks were isolated historical checks. They do not validate later changes or replace full-package, desktop or release acceptance testing. The original record below predates finalization and does not describe the current release status. **History:** 2.6.0 remains an unpublished candidate (PARTIAL). The 290 dual-configuration library checks and 136 task-state checks describe a previous isolated run. They do not validate subsequent changes or replace full-package, desktop or release acceptance testing.
- **VB-02 Unverified scenarios and restricted entry points.** Original test entry points remain `BLOCKED_SAFE`. Do not run them on an everyday host. An exclusive copy, TEMP and data root alone do not isolate process, registration and elevation side effects. Check the PID, actual image path and creation time before terminating a process. Inner tar cancellation, password/volume combinations, real forced termination and watchdog recovery, permissions and reparse points, GUI, screen readers, DPI/multiple displays, themes and high contrast, Explorer context menus and drag-and-drop, registration/unregistration and UAC, installation, signing, dependencies and rollback still require verification.

- **DL-15 Why separate entries.** The console entry lets `cmd` wait and retains interaction. The GUI entry avoids a console flash. Local menu and drop tasks use a small progress window. Origin decides routing: a mode switch after a shared-memory reference does not make it a terminal invocation. Distinct icons identify the three same-source entries. Double-clicking the watchdog redirects to the GUI rather than appearing to fail silently (v2.0.0, v2.2.0, v2.5.5).
- **DL-16 No silent reinterpretation of commands.** Keep questions, progress and errors in the parent console instead of modal dialogs nobody can dismiss. Resolve relative inputs before deriving output paths. Treat an existing file as a path if its name does not match a known switch. Both entries report all unknown switches rather than turning a typo into a compression request (v2.0.0–2.2.0).
- **DL-17 One interpretation of modes.** v2.5.6 placed switch definitions, the allowlist and their meanings together in `ShellCommandService`. The shared parser retains switches, enum names, English and both Chinese variants for hand-edited settings to prevent silent divergence. Its Auto fallback does not admit unknown CLI switches. The merge did not establish a measurable reliability gain.
- **DL-18 Partial success must survive later successes.** Output does not prove every input was included. Report partial skips in local tasks and return `1` so scripts can tell. Assess compression and extraction separately in mixed batches, retain earlier failures and reset for the next task. The UI distinguishes warnings (v2.1.1, v2.4.0–2.5.1, v2.5.8).
- **DL-19 A size estimate is not proof of completeness.** v2.4.0 and v2.5.0 shared the split rule across estimation, checks and command construction. Distinguish blank from explicitly off and warn once per task about invalid values, not on every UI refresh. Size only informs splitting: count, report and skip unreadable subtrees rather than abort compression, even if this underestimates size. A manifest must not silently omit inputs.
- **DL-20 Resolve sets before formats.** v2.2.0 and v2.5.8: normally only the first part carries the signature. Auto detection and extraction group by logical name and locate the first part instead of recompressing continuations or extracting just the first archive. Normalize volume names before recognizing compressed tar, including short suffixes. Numeric extensions alone are not proof. Recovery uses operation and format to distinguish regular `.tar` output from a Tar+Zstd intermediate and accommodates older states missing those fields.
- **DL-21 Password visibility is a trade-off.** v2.0.0 and v2.5.0–2.5.1 chose visible input and `7z.exe` command-line arguments for Chinese IME support and to avoid standard input character limitations, accepting that local observers with sufficient access may see arguments. Passwords must stay out of logs. Settings also store plaintext; clearing both keys clears the values in the current configuration. The local tool is not a credential manager. 7-Zip encrypts the archive. Shared or enterprise deployments would require reassessing DPAPI and migration.
- **DL-22 Submitting a password proves nothing.** v2.5.1 and v2.5.8: all three task entry paths try to remember a new nonempty password immediately after successful extraction, without waiting for main-window close or autosave. Update only `UnzipPassword`, never the compression `Password`. Preserve leading and trailing spaces in console passwords.
- **DL-23 Configuration format and error scope.** Standard JSON supports general-purpose readers. An invalid setting value resets just that key. Trailing object commas and malformed numbers are syntax errors and must not pass as valid settings. Valid fractions and exponents remain parseable (v2.1.0, v2.5.8).
- **DL-24 Identical content already satisfies a save.** v2.5.0 and v2.5.8: skip identical configuration and task-state writes to preserve timestamps and useful backup generations. A necessary configuration write uses a distinct temporary name and atomic replacement. Single-instance operation is no guarantee of exclusive temporary names.
- **DL-25 Separate rollback from diagnosis.** v2.5.8 calls for attempting a copy, not a move, before recovery so the primary stays in place and original bytes can be retained even on successful rollback. Replace atomically without rotating corruption into `.bak`. Reuse the hash token for evidence names to avoid same-second collisions and competing uniqueness rules. Console language lookup can also consult the backup. Recovery does not change the format. Evidence does not establish the cause of corruption.
- **DL-26 Portable state cannot certify itself.** A stored flag can disagree with the actual directories, so use the adjacent `.config` directory. Prevent reentry and check for outside files before moving. Reverse migration locks the destination separately. Keep diagnostics out of the source and limit source cleanup to the application’s data directory. Failure handling uses the records and conditions in DL-09, not guaranteed rollback (v2.0.0, v2.2.0, v2.5.8).
- **DL-27 No implicit path approval.** v2.5.0 requires an explicit root for configuration and task-state writes, temporary residue removal and old-log deletion. Normalize and compare at a directory separator boundary so similarly prefixed siblings do not qualify. Refuse unresolvable paths. Configuration writes and log deletions also check filesystem boundaries. Omitting a root must not disable the check.
- **DL-28 Keep a fallback when updating components.** v2.5.0: length can identify some outdated binaries and avoid repeat copies, not establish trust. A failed replacement should keep the old file and report an error, never delete first and move later. Report and preserve a directory occupying the expected path rather than assuming the file is absent.
- **DL-29 Useful partial manifests must not look complete.** v2.2.0 and v2.5.0: one manifest per logical set, still one line for a single archive. Enumeration errors are not normal completion. Write available lines. If length or modification time changes during reading, keep the digest, identify suspect entries separately from read failures and mark the result incomplete. Unavailable metadata alone does not prove a change. With no rows, write no new manifest, attempt to remove the stale one and distinguish absent, removed and unconfirmed.
- **DL-30 Cancel only unfinished work.** v2.5.4: when a complete archive is already on disk and only optional hashing remains, cancelling hashing keeps every volume, attempts to remove the partial manifest and reports that it was not generated. That cancellation alone does not negate completed compression. Cancellation while 7-Zip is still writing differs; see DL-07 and DL-11.
- **DL-31 One source for the default algorithm.** Configuration defaults, missing-key fallback and the UI share a single default. Updating only some copies could silently put stored settings and actual computation at odds (v2.4.0).
- **DL-32 Readable directories do not prove ownership.** v2.5.2 captured source names while input context was still available, localized the middle label by actual subtask rather than selected mode and recognized all three languages. Replace illegal characters individually for readability and do not split surrogate pairs when truncating (v2.5.8). The fixed-length tail uses time and a process-local counter, not the source name, to distinguish repeat tasks. A name cannot identify who supplied each file.
- **DL-33 Disk contracts are not translations.** Unlike user-facing folder labels, v2.5.8 kept `.bak`, `.broken-`, `.tmp.` and `.rollback.` as code constants. Switching languages must not change how backups, evidence, temporary files or rollback files are recognized.
- **DL-34 Drag by input, not a layout allowlist.** v2.5.7 arms on press and waits for movement reaching the system threshold before dragging, preserving release events. Walk ancestors to detect controls and custom interactive areas, stopping at the window so its own shortcuts do not disable dragging everywhere. This does not establish a link between mode changes or saves and later launch problems, or resolve KI-01.
- **DL-35 Keyboard activation follows focus and existing commands.** v2.5.1 and v2.5.7 align Tab with visual order. Enter must not turn a focused No or Cancel into confirmation. Enter and Space on custom targets preferentially run the same mouse command, falling back to press and release events only without a binding. Navigation metadata is not an appearance change and does not imply keyboard equivalents for every mouse action (DL-07).
- **DL-36 Feedback must reach the user.** v2.3.0–2.5.5 use three language resources for user text, leave format names untranslated, wrap long tips and allow labels to expand. Preparation can take time: all three task paths share a real progress stage rather than a window's initial label. Errors, warnings, information and questions use distinct Windows scheme sounds without extra audio assets.
- **DL-37 A live task is not a shutdown wait.** v2.5.1, v2.5.4–2.5.5 and v2.5.8: the progress-window fallback handles a missed wakeup after worker exit. A fixed deadline must not cut off a live long task. During shutdown a termination request is not confirmation. Use a bounded monotonic wait and log unconfirmed PIDs rather than freeze the window indefinitely.
- **DL-38 Establish protection before writing output.** Put the lock and task state ahead of output (v2.3.0, v2.5.8). Register and finalize each output separately. Refuse to start if active state cannot be written and verified or the marker cannot be created exclusively and verified. Never overwrite a marker. Settle the prior item before starting the next. Recovery removes only matching job markers. A detected reparse-point marker precludes the missing-marker fallback (DL-13).
- **DL-39 The watchdog only triggers shared recovery.** v2.5.5 added a separate process in case the user never reopens the application. It starts only after locking, requests application recovery if the main process exits with a lock remaining, and makes no deletion decisions. Recovery does not spawn another watchdog. Terminating the entire process tree can remove the watchdog too, deferring another attempt to next startup. No resident service or scheduled task was added for this case. See DL-10 for current takeover conditions.
- **DL-40 Output assessment and job closure are separate.** Recovery checks candidates with `7z t`. Counts, lengths or lingering state cannot prove damage. Losing a good archive costs more, so keep on access failures, timeouts, missing components or recognized password diagnostics. Candidate checks can briefly back off. Delay a second assessment of an initial incomplete verdict only with candidates, not temporary files alone. Recovery may close the job and release the lock despite indeterminate output or incomplete cleanup. Another automatic assessment is not guaranteed (principles from v2.5.5 and v2.5.8; current DL-12).
- **DL-41 Leave evidence without blocking.** v2.0.0, v2.5.1, v2.5.4–2.5.5 and v2.5.8: product entries share log naming. Report manual save results and log close-time save failures without modal dialogs. Report missing protection. Log recovery deletion grounds before acting and the outcome afterwards so interruptions leave clues. Background warnings should not block. Try trace output when persistent logging is unavailable; disk records are not guaranteed.
- **DL-42 When to test the whole archive.** Avoid decoding ordinary, unambiguous exit-0 output twice; for `.7z` also check that the start header was filled in. A suspect header or command result requires a full test when safe. Fast acceptance is not a guarantee that every byte was checked. Keeping a fragment costs space; deleting a good archive can lose hours of work. When in doubt, retain it without claiming success (2026-12-30, `ArchiveVerifier.CheckCompressionOutput`).

**Corrections and scope, 2026-12-30 — verified; original records retained.** DL-39 describes the former launch time; see WH-08 and `App.xaml.cs`. DL-03 and DL-18 describe command warnings, not proof of delivery (WH-09). For DL-11, no top-level candidate is no longer the only case: a confirmed incomplete set can also qualify (`TaskStateService.CleanupFailedCompression`). DL-12, DL-13 and DL-40 still govern recovery; `done` does not certify an archive. DL-07 and DL-30 distinguish cancellation during compression from cancellation after successful delivery (`Auto7zViewModel.ArchiveOutputs.cs`). For VB-02, the targeted evidence above narrows, but does not close, the outstanding coverage.

**Watchdog process tree, 2026-12-30 — verified correction to DL-39; original record retained.** Once the launcher exits, the independent watchdog is outside the main process’s live descendant tree. Ending the main process alone or following only live parent links to end its tree no longer terminates the watchdog through that link. `WatchdogLauncher.TryLaunch` never falls back to direct creation if the launcher fails. Startup timing (WH-08), lock matching (DL-10) and the rule that recovery starts no watchdog are unchanged.

**Verification limits.** `run_watchdog_independent.py` checked the kernel PPID against a single Toolhelp snapshot of the live main process and watchdog, and verified recovery after forcibly terminating only the main process with a matching lock. Task Manager’s **Apps** grouping and **End process tree** command were not checked in the UI. A separate parent chain does not mean the watchdog has left the Windows Job. Terminating the watchdog as well, ending the entire Job or signing out may still defer recovery until the next launch.

- **C09-04 Crash recovery cannot establish per-file ownership (DL-13, retained by decision, 2026-12-30).** The current 7-Zip integration cannot rely on a custom suffix such as `.7z.TMP.<PID>` being recognized as an ownership tag on each fragment. A directory marker is not per-file proof either. **Broad cleanup remains intentional.** `Complete` and `Unknown` keep the output. Only `Incomplete` can reach cleanup, subject to the other checks. A matching marker can allow recursive deletion of mixed-in files. Only a completely absent marker can allow the limited, nonrecursive DL-13 fallback (`.000` can match; `.1000` cannot). A mismatched or unverifiable marker never authorizes that fallback. Ordinary compression failure or cancellation requires a matching marker even at the final check (`TaskStateService.SelectCleanupScope`).

**Recovery logs — R-05, 2026-12-30: diagnostics improved; cleanup rules unchanged.** `CleanupConfirmedResidue` distinguishes a missing marker from a mismatched or uncertain one. It reports the observed directory state separately from whether `done` was newly written, its recheck and the lock-removal attempt. A prior `done` does not prove delivery. A recheck can read a backup; a later absence does not prove this run deleted anything. Twelve comparisons with test doubles found the same recovery actions in the same order before and after the logging change. This was not a live crash test. The separate fallback when finalization cannot acquire the mutex was not verified: do not rely on its warning as proof that the marker was removed or that the next launch will retain every file.

**Command results (DL-03, DL-18), 2026-12-31 — command semantics confirmed; original records retained.** `SevenZipService.WaitForProcess` and `CommandResult.Outcome` classify a successful command with exit code `1` as `Partial` without checking for a file. `AcceptCompressionOutput` checks existence and integrity separately (WH-09).

**Legacy directory names (WH-05, DL-32), 2026-12-31 — legacy name limitation reproduced with synthetic inputs; unresolved.** New 16-character tokens exclude `_`. The recognizer allows `_` in older tokens, but `FileSystemHelper.TryGetGeneratedFolderTag` selects the last matching label before checking token length. It can reject a name such as `s_compressed_A_extracted_1234`. On rejection, `TaskStateService.DeleteOutputDirectoryCore` retains the directory. The frequency in real legacy data is unknown. This does not reduce the risks in DL-11 through DL-13 for names that pass.

- **DL-43 One standard entry point per operation across the project (decision adopted, 2026-12-31).** All project code, including the application, native extension, build tools and tests, must use the standard interface for each operation. Remove caller-specific allowlist interfaces. No service, module or test may skip shared checks, alter the result or perform the operation directly through a special flag, private helper or fallback. If an operation needs more context, extend the shared interface and validate that context there. Adapters may translate inputs, not waive the rules. Limits on valid inputs, default-deny rules and safeguards against unsafe deletion still apply. **Why:** with `Warning` selected, the relay and watchdog produced `WD.RELAY`, `WD.START` and `WD.EXIT` as `INFO` in the normal log. Separate filtering made the setting unreliable and obscured the cause. This decision supersedes that exception. Only `Info` admits routine messages; at `Warning` or `Error`, only qualifying issues may be logged. This is a project-wide rule, not a claim that every path has been tested.

**Handoff correction (DL-02, 2027-01-01, implemented).** The earlier memory-only limitation describes ticket lookup, not current admission. `SingleInstanceService`, `HandoffStore` and `RequestQueue` require a scoped handshake and verified storage for external requests. Active and recent terminal tickets prevent duplicate admission of the same ID, not a fresh submission of the same paths. Older unscoped senders are not compatible. Scope matching routes requests; it is not peer authentication or encryption.

**Console output correction (DL-16, 2027-01-01, implemented).** Help, task output and argument errors used to mix encodings when redirected. `ConsoleAttach.BindOutputStreams` now selects the encoding per stream before diagnostics; `WriteConsoleText` uses the same writer. Redirected streams use UTF-8 without a BOM, not the interactive console code page. Isolated captures verified both streams, including a nonempty error stream.

**Queued mode correction (DL-02, DL-17, 2027-01-01, implemented; live windows pending).** `App.TakeOverOrExit` no longer inserts `-a` for ordinary GUI paths without a mode. `ArchiveBatchPlan` preserves the selected volume until dispatch; `StartTaskForFiles` uses the main window selection at that point. Isolated queue and archive checks distinguished an unspecified mode from explicit `-a`, including after restart. The shared mode parser and the CLI and small-window defaults are unchanged.

## zh-CN

**Auto7z 2.6.1 当前源码版本**（`AssemblyVersion` / `AssemblyFileVersion`：`2.6.1.0`）

这是 Auto7z 的 WPF 程序、命令行入口和看门狗入口所在目录。它与仓库根目录的用户说明配套；本文件只记录当前源码、构建和行为契约，不把未完成的回归或桌面验收写成发布结论。

**保留规则：各语言区末尾的中英文「设计局限决策」不得删除，只允许有据更正过时或不实的条目，或双语同步追加。** 普通压缩失败或取消也可能误删混入的文件（DL-11）；不要把任务输出目录当作存储目录。

崩溃恢复也可能误删混入内容（DL-12、DL-13）。重要数据请另处备份。

## 构建

要求：Windows x64、Visual Studio 2022（或更新版本）、.NET Framework 4.7.2 桌面开发工作负载；编译右键菜单扩展还需要 Visual Studio Build Tools 的 x64 C++ 工具链。项目不依赖 NuGet；7-Zip ZS 的 `7z.exe` 与 `7z.dll` 作为资源随程序集打包。

在本目录（包含 `Auto7z_WPF.sln`）执行：

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    Auto7z_WPF.sln /t:Build /p:Configuration=Release /p:Platform="Any CPU"
```

解决方案有三个工程，均编译同一份源码：

| 工程 | 产物 | 子系统与用途 |
|---|---|---|
| `Auto7z_WPF\Auto7z_WPF.csproj` | `Auto7z.exe` | Console；命令行入口 |
| `Auto7z_WPF\Auto7z_WPF.Gui.csproj` | `Auto7zGUI.exe` | GUI；双击、右键菜单和拖拽入口 |
| `Auto7z_WPF\Auto7z_WPF.Watchdog.csproj` | `Auto7zWatchdog.exe` | GUI；程序启动时拉起的恢复辅助进程（原为任务建锁后，见 WH-08） |

`Any CPU` 是解决方案平台名，Debug 和 Release 的实际 `PlatformTarget` 均为 `x64`。

`Auto7z_WPF.csproj` 通过 `Compile` 显式列出 108 个 C# 文件。新增源文件时在这个主工程登记，不要在两个 wrapper 中分别添加。

两个 wrapper 工程导入 `Auto7z_WPF.csproj`，配合主工程为各入口设置输出类型、程序集名、编译常量、图标和中间目录。两者都在导入**之后**设置图标；看门狗工程还将 `App.xaml` 从 `ApplicationDefinition` 改作 `Page`，避免 WPF 再生成一个 `Main`。输出目录是 `Auto7z_WPF\bin\<Configuration>\`。看门狗不是第二份业务实现；`Services\WatchdogRunner.cs` 仅在 `WATCHDOG_ENTRY` 下提供它的入口。

右键菜单扩展位于仓库根的 `Auto7zShell`。**现有 `buildtool.exe` 未更新，不得直接使用。** 仅在不含旧工具和旧产物的可信独占副本中，准备独占临时目录，核对工具链及下述脚本后，从本目录执行。第一步使用 Windows 的 Python 3 启动器：

```bat
py -3 ..\Auto7zShell\buildtool\buildtool.py
```

确认退出码为 `0`，并核实 `buildtool.exe` 确为这一步新生成的预期工具，再执行：

```bat
..\Auto7zShell\buildtool\buildtool.exe --vcvars "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
```

`--vcvars` 只属于第二步。任一步失败均停止，不能复用现存 DLL。核实本次产物后，将 `..\Auto7zShell\build\Auto7zShell.dll` 与三个程序成套部署到同一受信目录。`-r` 通过新版 `DllInstall` 显式传入本次入口；便携自动清理只撤本副本，显式 `-ur` 可跨副本注销。详见 [Shell 维护说明](../Auto7zShell/README.md)。

## 源码布局

下图仅为选摘，不是完整文件清单。

路径均相对于本 README 所在的 `Auto7z_WPF\` 目录：

```text
Auto7z_WPF/
├── Auto7z_WPF.sln
└── Auto7z_WPF/
    ├── Auto7z_WPF.csproj
    ├── Auto7z_WPF.Gui.csproj
    ├── Auto7z_WPF.Watchdog.csproj
    ├── App.xaml(.cs)                 启动、入口分流、单实例与恢复
    ├── Models/                       枚举、待处理输入、进度值
    ├── Services/                     配置、归档计划、7-Zip、日志、任务状态、外壳、取消
    │   ├── ArchiveBatchPlan.cs       自动分派与缺失归档/续卷计划
    │   ├── ArchiveFormatMap.cs       输出格式与文件头识别
    │   ├── ArchiveReceipt.cs         压缩写入观测、文件集凭据与标记处理
    │   ├── ArchiveVerifier.cs        压缩交付与恢复时的归档检查
    │   ├── ConfigService.cs          JSON 配置读写与恢复
    │   ├── ConfigService.Values.cs   配置值解析、缺键补齐与默认值
    │   ├── FileSystemHelper.cs       文件操作与产物目录名生成
    │   ├── FileSystemHelper.ProductNaming.cs  本地化标签与产物目录名识别
    │   ├── PasswordPromptService.cs  密码交互结果与日志边界
    │   ├── RequestQueue.cs           按请求保存路径与模式
    │   ├── HandoffStore.cs           保存其他实例转交请求的本地收件箱
    │   ├── SevenZipComponents.cs     内置组件落地与可用性检查
    │   ├── ShellCommandService.cs    命令行解析和模式映射
    │   ├── ShellMenuTaskRunner.cs    右键/拖拽无主窗口任务
    │   ├── SevenZipService.cs        7-Zip 命令、分卷、进程与输出
    │   ├── StartupRoute.cs           只判断命令行分流与附加控制台的条件
    │   ├── TaskStateService.cs       任务锁、状态和崩溃残留清理
    │   └── Hash/                     算法登记、核心实现和统一哈希入口
    │       ├── HashingService.cs     哈希计算与清单流程
    │       ├── ChecksumWriter.cs     清单行格式与原子写入
    │       └── HashBatchResult.cs    批次结果与旧清单清理状态
    ├── ViewModel/
    │   ├── MainWindowViewModel.cs     主窗状态和请求队列
    │   ├── AboutWindowViewModel.cs
    │   ├── MessageWindowViewModel.cs
    │   ├── PasswordWindowViewModel.cs
    │   ├── ProcessWindowViewModel.cs
    │   ├── ThemeColorPickerViewModel.cs
    │   ├── Auto7zViewModel.cs
    │   ├── Auto7zViewModel.Configuration.cs
    │   ├── Auto7zViewModel.Properties.cs
    │   ├── Auto7zViewModel.Results.cs  结果行与控制台任务摘要
    │   ├── Auto7zViewModel.Progress.cs
    │   ├── Auto7zViewModel.Tasks.cs
    │   ├── Auto7zViewModel.Compression.cs
    │   ├── Auto7zViewModel.ArchiveOutputs.cs
    │   ├── Auto7zViewModel.Extraction.cs
    │   └── Auto7zViewModel.Feedback.cs
    ├── Views/
    │   ├── MainWindow.xaml(.cs)       主窗口、拖放、队列、结果和取消
    │   ├── MainWindow.Appearance.cs   主题模式/颜色和资源刷新
    │   ├── AboutWindow.xaml(.cs)
    │   ├── MessageWindow.xaml(.cs)
    │   ├── PasswordWindow.xaml(.cs)
    │   ├── ProcessWindow.xaml(.cs)    右键/拖拽进度窗
    │   ├── ThemeColorPicker.xaml(.cs)
    │   └── Theming/                   Appearance、WindowTheme
    ├── Resources/Languages/           en-US、zh-CN、zh-TW 词典
    ├── Resources/WindowDirectory/     WPF 窗口资源字典
    ├── Resources/Modules/             内置 7z.dll、7z.exe
    └── Properties/AssemblyInfo.cs     版本 2.6.1.0
```

`Auto7zViewModel` 是一个 partial 类型。任务、压缩、解压、结果展示、反馈、进度、配置等逻辑分布在 `ViewModel/Auto7zViewModel.*.cs`。窗口及其后台代码位于 `Views/`。

`Services/` 下还可参阅 `WatchdogLauncher.cs` 和 `WatchdogRunner.cs`（看门狗）、`SingleInstanceService.cs`（交接）、`AppPaths.cs`（数据路径）、`LogService.cs`（日志）、`DataDirectoryMover.cs`（搬迁）及 `ConsoleTaskRunner.cs`（控制台任务）。

**维护变更（2026-12-30 已核对）。** `Views/TabFocus.cs` 的四个私有静态只读字段 `VisibleKey`、`MouseVisualEnabledKey`、`LastPointerProperty`、`NavigationKeyProperty` 分别改为 `_visibleKey`、`_mouseVisualEnabledKey`、`_lastPointerProperty`、`_navigationKeyProperty`。公开依赖属性名和注册字符串不变。

`Services/TaskStateService.cs` 的「产物归属与有限清理」区域从 303 行增至 325 行。随后只改区域标记，拆为同层的产物归属判定（92 行）、有限清理（125 行）、降级残片识别与清理（112 行）。该次拆分未改成员体与顺序。行数指 2026-12-30 的快照，不是当前文件的统计；仍按 150 行约定检查。

## 入口与运行方式

- 无参数启动 `Auto7zGUI.exe` 打开主窗口；`Auto7z.exe [选项] [文件或目录...]` 是控制台入口，本地执行时进度和提问走控制台。
- **控制台输出：** 程序分别判断 `stdout` 和 `stderr` 的去向。重定向到文件或管道的流使用不带 BOM 的 UTF-8 并自动刷新，涵盖帮助、进度、提问、未知或冲突选项提示及其他诊断。仍连接控制台的流沿用其输出代码页，可显示的字符受代码页和字体限制。重定向本身不改变退出码。
- 在主窗口中，先选择模式、按需填写密码，再把文件或目录拖入任务区域；松手即提交请求。拖到输出路径框则不同：可用目录会设为输出路径，文件则取其所在目录。
- 右键菜单扩展用命名共享内存传递选中路径，避免命令行长度限制。直接拖到 `Auto7zGUI.exe` 不需要扩展。右键/拖拽任务在本地以 `ShellMenu` 方式运行时使用 `ProcessWindow` 和小对话框，不打开主窗口。
- 两个程序不能互换使用。GUI 带路径启动通常按拖放处理，右键共享内存参数后带模式开关也不会因此改走控制台。常规调用中，两入口先拒绝未知开关或冲突的模式开关；显式帮助（`-h`）优先于运行或转交任务，即使同时给了路径。
- **单实例交接（2027-01-01 对 DL-02 的更新）。** `SingleInstanceService` 在发送路径前核对 Windows SID、会话、管理员角色、实际数据目录和程序目录。目录只规范化路径字符串，不解析物理身份。只有非便携默认数据目录沿用旧互斥体和管道名，其他名称按作用域派生。所有交接都须匹配作用域并收到 `AUTO7Z_ACK_READY`。拒绝旧 V1 和无作用域的旧 V2 客户端，不回退到 V1。请一并更新三个可执行文件。
- 成功 ACK **只表示外来请求已落盘并复核**，不代表任务已执行。发送端可只查票，不重发路径。监听端只在内存中保留最近 1024 个已接收 ID，查不到不证明未提交。仅未发送或明确拒绝的请求可在重获互斥权后本地接管。写入后结果仍不明则退出 `1`，不自动重放。重新提交前请先核对队列和输出。
- 主窗和 `ShellMenu` 都按入队顺序逐批串行处理新请求。一次多选是一批，相邻请求即使模式相同也不合包。主窗在任务忙、切换便携模式或有阻塞对话框时不启动下一批。右键菜单、拖到程序图标或 GUI 带路径启动进入 `ShellMenu` 时，先将首批入队再启动监听。处理期间可以接收后续请求，包括命令行转交；各批进度和取消状态互相独立。判空和停止接收共用一把锁。
- 在交互式 Windows 会话中，命令行首实例执行自身有效任务时可代收后续请求，不执行这些请求，不借用脚本输入处理它们，也不等待其结果。退出码仍只反映自身任务。非交互式命令行不提供代收。
- **待处理队列：** 在原作用域不带参数打开主窗口，核对路径后选择**继续**（按当前设置执行，优先于核对期间的新请求）、**丢弃**（仅此请求，不删输入）或**保留**（默认；Esc 或关闭也保留本批及其后未询问的批次）。仅主窗口核对旧 `Pending` 记录。派发前先落盘记录领取；结果不明的 `Claimed` 不自动重放，即使在实际执行前中断也一样。请核对原会话和输出。自动分派至多一次，不保证实际执行或断电不丢失。
- 持有互斥权不等于接收端已就绪。客户端连接、握手、传输、ACK 和查票共用 25 秒等待预算，服务端每次连接另计 25 秒。这不是回调、同步系统 I/O、`WaitForPipeDrain` 或进程退出的硬时限。若无法确认管道排空，监听端可能停收并保留互斥权。
- 直接拖入主窗，或普通启动 `Auto7zGUI.exe` 传入路径但不带模式开关，队列都会保留“未指定模式”。主窗采用**该批出队启动时**界面上选中的模式，而不是接收时的模式。待办先保留、以后再继续也适用。提交不表示所有设置都会冻结。需要压缩多项时，程序可能询问是否合并成一个归档。
- `App.xaml.cs` 先通过 `StartupRoute` 判断启动方式，再确定数据根；仅恢复实例随后提前返回。`Auto7z.exe` 和 `Auto7zGUI.exe` 都在处理 Debug 注入、命令行或单实例请求前调用 `WatchdogLauncher.Start()`，不再等 `job.lock`。任务登记时 `TaskStateService` 只调用 `RetryIfNeeded()`：首次 `TryLaunch()` 返回 `false`（包括中继非零退出）时最多补试一次；主动抑制、缺少程序或等待中继超时均不补试。
- `Auto7zWatchdog.exe` 本身执行监视，不为自己再起看门狗，也不直接删除产物。受监视进程退出后，只有匹配的锁才触发 `-recover`（DL-10）。恢复实例在启动点之前返回，`WatchdogRunner` 还为它设置 `AUTO7Z_NO_WATCHDOG=1`。未命中锁时退出，不请求恢复。若确认 `job.lock` 不存在，状态为 `active` 或 `cleaning` 时可能记录 `WD.NO_LOCK`，其他情况可能记录 `WD.EXIT`。不能仅凭缺少日志断定看门狗未启动。
- `Auto7zWatchdog.exe` 独立运行，不再是受监视主进程的子进程。两个主入口均用系统 `cmd.exe` 作一次性中继（`/d /e:on /v:on /c start "" /b`）。中继创建看门狗后随即退出，Windows 记录的看门狗父 PID（PPID）仍指向已退出的中继。主进程正常退出且无匹配锁时，看门狗自行退出。若主进程被强制结束且有匹配锁，看门狗请求原入口执行一次 `-recover`，随后退出；无匹配锁则不请求恢复。

### 操作模式

`OperationMode` 是主窗口可选、可持久化的操作模式。`ShellCommandService.ParseOperationMode` 将 `-a`、`-z`、`-uz` 映射为 `Auto`、`Zip`、`UnZip`，也接受枚举名、大小写变体和简繁中文名称，未识别的模式值回到 `Auto`。

图形入口未指定模式不等于显式 `-a`。主窗选中压缩模式时会打包传来的 ZIP；选中解压模式时，不会因为传来普通目录而改做压缩。显式开关固定该批的模式，不改变主窗选择。命令行任务默认 `-a`，转交时也一样；小进度窗无开关时默认 `Auto`。资源管理器菜单明确指定 `-z` 或 `-uz`。已经按 `-a` 保存的待办仍用自动模式。

未识别的模式值回到自动模式，不代表放行未知命令行开关。已知开关优先；未命中的疑似开关若是实际存在的文件或目录，则按路径处理。

自动模式优先探测文件头；归档逐个解压，普通文件和目录交给压缩，混合批次可拆成两类任务。可选归档格式只有 `7z`、`zip`、`tar`；能识别或解压 rar、gz、bz2、xz、zst 等不代表能独立选择这些输出格式。tar 可再用 Zstd 压成 `.tar.zst`。

只有名称符合压缩 tar 后缀，且未探得格式或探得单流类型（gz、bz2、xz、zst）时，才按压缩 tar 规划二次解压。例如有 ZIP 文件头的 `.tgz` 不会仅凭扩展名继续解内层 tar。

上述二次解压判定针对已进入解压计划的输入；`Auto` 下，未识别出文件头的普通非分卷文件不会仅凭压缩 tar 后缀转入解压。

### 缺失输入、缺卷和批次

- 预检拒绝不存在或不可访问的路径并计入 `LastRejectedInputCount`。仍有可用项时继续处理；在本地运行的命令行任务不会因此报告全部成功。
- 模式尚未指定时，交接预检仍核对输入，但保留选中的路径（如 `split.zip.002`）或可解析到已有首卷的逻辑名，不提前替换为 `.001`。
- `Auto` 和 `UnZip` 下，即使逻辑名本身未落地，也可能解析到已有的 `.001` 首卷。`ArchiveBatchPlan` 在执行时再找一次 `.001`，可接纳预检后补齐的卷，但不等待下载。找到首卷时按首卷路径归并去重。无论从主窗选择压缩还是指定 `-z`，`Zip` 都保留选中的卷。
- 自动模式遇到缺首卷的续卷，只有主名可识别为受支持的归档（包括 rar、单流或压缩 tar 等）才把预期首卷去重记入 `Missing`。`photo.002`、`report.2024` 不会仅因数字后缀报缺卷；`.001` 自身或已有首卷的情况另按分卷规则处理。
- 缺失的归档或首卷会触发警告并标记失败，不影响其余有效项继续处理；若只剩缺失项，任务失败。

### 分卷设置

`Volume` 是 MB 文本，默认 `2000`。`tar` 永不分卷；空白表示未配置、不分卷；`0` 是用户明确关闭分卷；纯数字且换算不溢出才是有效分卷大小。符号、小数、千分位、超出 `long` 或字节换算溢出的值均为非法：本次按不分卷继续，并写 `Warning`，不会向 7-Zip 下发溢出的 `-v`。只有输入总大小确实超过有效分卷大小时才添加 `-v`。

对支持分卷的格式，解析时先去掉两端空白，只接受 ASCII 数字，1 MB 按 1,048,576 字节换算。体积统计只为判断是否超过阈值，并非完整清点；读不到的子树可能导致警告和低估。

## 密码、错误和取消契约

### 密码

每个归档最多尝试三次，**包括第一次调用**，不是再重试三次。首次使用现有 `UnzipPassword`（如有）；检测到需要密码或密码错误且仍可重试时才提问。首次提示输入密码，只有第二次及以后仍检测到密码错误时才显示错误提示。`PasswordWindow` 使用明文 `TextBox` 以支持中文输入；保存的密码也应当作敏感配置保护。

密码结果必须区分：

- 确认空串会进入重试，不等于关闭。**命令层限制：** `SevenZipService` 对空串和未设置密码都省略密码参数，不能据此声称已向 7-Zip 显式传递空密码。
- 取消按钮、Esc、关闭密码窗或交互失败返回 `null`。任务令牌未取消时只跳过当前归档并标记失败，继续其余项。
- 仅在验证成功后才采纳新输入的非空解压密码，不把压缩侧 `Password` 当作解压密码保存。
- 等待密码期间若任务令牌取消，关闭密码窗并终止整批。

仅在格式支持加密时，非空密码才通过 `-p` 传给 `7z.exe`；`tar` 不传。配置以明文保存密码，同机有相应权限者还可能看到命令行参数（DL-21）。解压命令成功后，程序即尝试将新验证的非空密码写入 `UnzipPassword`，即使已关闭退出时自动保存（DL-22）。值相同时跳过，保存前还会核对期间是否有新编辑。

### 结果与日志级别

`CommandResult.Outcome` 将 7-Zip 命令结果分为成功、部分成功、失败、取消和超时。排除取消、超时和失败后，退出码 `1` 表示 `Partial`，并不证明归档已生成。压缩还须通过下文的交付检查，才能按带警告的完成状态显示。结果行分成功、警告、失败三态；显示警告时，`LastTaskFailed` 仍可能为真，本地命令行仍可能返回 `1`。

`ErrorLevel` 是配置项，界面没有对应控件。所有产品入口（含中继、看门狗和恢复）都通过 `LogService.WriteLog(message, level)` 写日志，采用相同的过滤规则和单行格式。各进程从当前数据目录读取等级，不实时跟踪配置改动。设为 `Info` 时，常规信息写入 `Logs\Auto7z_yyyy-MM-dd.log`，警告和错误写入 `Logs\Auto7z_Issue_yyyy-MM-dd.log`。默认 `Warning` 只记录警告和错误，`Error` 只记录错误；这两档均不向任一文件追加常规信息。文件按需创建。

**日志中的路径（2026-12-31）。** 为便于排查无效输入，统一日志入口保留 Windows 盘符/UNC 路径、中文和空格，以及路径后的原业务文字。`SingleLine` 只将 CR、LF、VT、FF、C0 分隔符 U+001C/U+001D/U+001E 及 U+0085/U+2028/U+2029 转义为可见文本（如 `\r\n`），避免一条消息伪造下一行；日志中的真实路径不会被替换成 `[path]` 摘要。**分享日志前请检查**：其中可能包含文件名、用户名和网络共享路径。任务错误框和控制台结果保留短提示，普通日志保留原业务消息。命令诊断使用固定摘要，不照抄密码、命令行、7-Zip 原始输出或进程异常正文。程序检查到自身的 `7z.exe` 缺失时，日志可显示所检查的组件路径。应用、中继、看门狗和恢复均调用 `LogService.WriteLog(message, level)`，不再保留调用方专用的看门狗或审计写入器。

恢复时若判定产物残缺，程序用本次新生成的 `recoveryId` 关联清理依据（`decision`）和观察到的处置结果（`outcome`）。两条警告均包含产物目录，`Error` 档会滤掉它们。事后未检出目录不证明是本次删除。

**已由 DL-43 取代（2026-12-31）。** 旧看门狗通道可在 `Warning` 档写常规信息，在 `Error` 档写警告；恢复曾用专用审计通道保留完整目标路径。旧副本仍可能有此表现。

本程序的退出码与 7-Zip 退出码分开判断。下表中注册操作也包括注销。

命令行退出码（转交成功也不表示接收端任务完成）：

| 码 | 契约 |
|---|---|
| `0` | 帮助正常显示、注册操作成功、本地任务成功，或已交接且预检未跳过输入 |
| `1` | 失败、取消、跳过输入/条目、注册/注销失败，或交接失败/结果不明且未接管 |
| `2` | 没有运行任务：未知/冲突开关、参数缺失，或没有可用输入 |

**小窗退出码（DL-02、DL-03、DL-18）。** `App.xaml.cs` 的 `RunFromShellMenu` 汇总接收进程内的所有批次，不是发送方的入队回执，也不是 DLL 的 `InvokeCommand` 返回值。任一任务失败或取消、批次异常、等待中断、关闭队列时仍有批次未处理，或请求领取、结案无法确认，均返回 `1`。只要存在有效输入，其他输入被跳过（包括整批跳过）也返回 `1`。排除这些情况后，全部成功返回 `0`，所有批次均无可用输入返回 `2`。后续成功不会抹去先前失败。

确认压缩完成且本项输出的任务正常收尾后，才开始可选的校验值计算。只取消这一步，会保留归档及全部卷。提交前取消时，`ChecksumWriter` 只尝试移除自己尚未发布的临时文件，不删除最终路径上的既有清单；已完成的替换不回滚。不单凭这一步取消判压缩失败（DL-30）。这不同于在 7-Zip 仍写盘时取消（DL-11）。

### 整批取消与幂等性

- 左键单击主窗关闭按钮，空闲时立即退出。否则先在与入队相同的锁内停止接收新请求，只对首次关窗时正在运行的批次请求取消。等待批次启动、便携模式切换或阻塞对话框结束后，处理完已接收的后续批次再关窗。重复关窗不会取消后续批次，仍可能需要回答提示。右键只请求取消当前任务，不退出程序；目前没有等价的键盘或 UI 自动化入口。
- 进度窗的取消按钮、标题栏关闭按钮及其键盘激活回退都走 `RequestCancel()`；运行时拦截关窗，任务收尾后才放行。密码窗 Esc 不走这条整批取消路径。
- 若小窗的消息循环意外提前退出而工作线程仍在运行，实例会停止接收新请求、请求取消当前批次，并保留单实例互斥权直到该线程结束。程序会报告尚未启动或正在提交的批次。已保存但未领取的请求请到主窗口核对。本地首批和直接拖进主窗口的批次不写入收件箱。
- 整批取消经 `CancelCurrentTask()` 请求停止当前子进程，不再启动后续归档。内层 tar 解压收到取消时也在清理后进入取消分支。`Auto7zViewModel.Tasks.cs` 每批复位 `_cancelFeedbackReported`。`Auto7zViewModel.Feedback.cs` 仅在批令牌已取消时用它抑制同批重复反馈，并不保证所有 `Cancelled` 结果都只报告一次。

## 主题与配置

主题配置键是 `ThemeMode` 和 `ThemeColor`：

| 键 | 默认值 | 语义 |
|---|---|---|
| `ThemeMode` | `Light` | `Light` 强制亮色；`Dark` 强制暗色；`Auto` 读取 Windows 当前外观 |
| `ThemeColor` | `#1C71D8` | `#RRGGBB` 强调色；保存时规范化为大写，非法值回落默认色 |

主窗外观设置支持预设色、自定义选色、预览和恢复默认。`ConfigService` 读写时规范化主题值。`Views/MainWindow.Appearance.cs` 和 `Views/Theming/` 将配色应用到主窗及辅助窗，传入系统高对比度状态；`Auto` 跟随系统明暗，不把计算出的明暗结果写回用户选择。

配置文件：

- 普通模式：`%LOCALAPPDATA%\Auto7z\Auto7z.json`
- 便携模式：程序所在目录内存在 `.config` 目录时启用，数据目录为程序目录下 `.config\Auto7z\`
- 测试工具可将 `AUTO7Z_DATA_ROOT` 设为绝对路径，把普通模式数据重定向到受控根目录；相对或非法值忽略。

`AppPaths` 在所选根目录下再加一层 `Auto7z`。便携模式提示提到的是默认本地路径；安装目录不可写警告列出实际使用的数据目录。

`HandoffStore` 使用该目录下的 `HandoffQueue`，要求可核验的本地 NTFS、独占访问和仅当前用户可访问的权限表。待处理的路径和模式**不加密**，不复制密码或配置。请保护好此目录及残留临时文件。上限包括 128 条活动记录、1024 条近期终态记录、每批 32768 个路径、传输 8 MiB 和快照 16 MiB。收件箱不可用或无法核实时，不会确认接收外来任务；本地任务仍可运行。

切换数据目录前请先处理待办。活动或未决任务、收件箱损坏或残留临时文件都可能阻止迁移。搬迁器不复制或合并收件箱，可清退已核验且只含终态记录的源收件箱。更换数据根后须重启，才能在新位置接收请求。

**切换期间的收件（DL-02、DL-09）。** `MainWindowViewModel.TogglePortableAsync` 在迁移前分离收件箱。若迁移返回 `false` 或抛出异常，`RequestQueue.TryResumeAfterMigration` 会核对内存中的模式与磁盘上的 `.config` 目录是否一致、当前作用域是否仍匹配原监听端。两项均通过且原收件箱重新打开成功才恢复接收。关闭原收件箱抛出异常或无法恢复收件时，主窗会提示队列不可用并要求重启。迁移成功后旧监听端保持停收。恢复收件不等于数据已回滚。

`IsPortable` 不决定便携状态，以 `.config` 目录是否存在为准。`ConfigService` 通过临时文件和替换保存 JSON，保留未知扩展键；主文件损坏时尝试 `.bak`，两者都坏时重建默认配置，不用坏主文件轮替旧备份。`DataDirectoryMover` 在需要清理源目录的搬迁中遇到源链接或无法安全判断时中止；冲突旧件进入回滚区，清源前先落盘待核记录。切换失败仅按清单补回本次删除项，不整树反向复制。无法确认时保留目标、旧件与记录，并阻止相关迁移。先备份两侧及同级的 `.Auto7z.auto7z-pending`、`.Auto7z.auto7z-rollback`（如有）；计划不等于已完成清单，不保证断电回滚或自动修复。

主配置缺失与损坏不同：文件不存在时，`ConfigService` 先尝试创建默认文件，不应靠删除主文件来恢复 `.bak`。

看门狗按便携状态优先查对应数据目录的任务锁；查备选目录时还要求启动时间齐备且匹配。日志跟随命中的锁所在数据目录。 `TaskStateService` 在收尾遇锁或状态文件占用时保留任务身份，允许同进程复核后重试；不以旧备份替代完成确认。持续占用、外来锁或证据不全仍会阻止接管。不要手改锁文件：模拟过期 PID 并同时阻止删锁时，显式恢复可能停在中间状态。

上述查找顺序适用于同时传入两个数据根的情况；旧版单根参数只查传入的数据目录。

## 产物与校验

每个任务使用独立的输出目录：

以下示例使用简体中文标签：

```text
<源名>_<压缩文件|解压文件>_<16 位哈希>
```

源名在压缩侧取本批第一个输入项，在解压侧取归档逻辑名；中段词由 `FolderTag_Compress` / `FolderTag_Extract` 按当前语言生成，识别清理时接受三种语言。目录名只是第一道门，`TaskStateService` 还会检查所有权标记；不要把“名字看起来像产物”当作可删除证据。标记匹配不证明每个文件的来源；崩溃恢复在完全缺少标记时另有有限清理规则（DL-13）。

16 位尾记由时间戳和进程内序号生成，不是源文件内容的哈希。

**解压目录也不要混放其他文件。** 解压失败或取消时，`CleanupUnfinished` 可能在路径安全检查后尝试递归删除未完成的输出目录；这条路径不以普通压缩失败时的所有权标记匹配为前提，混入的文件也可能丢失。

- **中断恢复**：`TaskStateService` 根据顶层归档候选和适用的 `ArchiveVerifier` 检查结果判定产物。完整或无法判定时保留；判为残缺也要满足清理条件。写入期间可能记录 `files-v1:` 文件集凭据，它不是内容哈希；旧式清理不要求计划、凭据和当前快照一致。这不是每次压缩后的自动完整性测试。可能留下需人工核查的文件，也可能误删混入内容（DL-11 至 DL-13）。
- **扩展名变化**：仅在恢复 `Compress` 任务且原判据最终仍为 `Incomplete` 时，`ProtectRenamedArchive` 才按内容签名补查其他安全的顶层文件，并单独执行不带口令的 `7z t`。确认一个完整单包即可保留输出，不证明全部交付成功。补查最多 128 个条目、两次测试，共用 12 秒预算，不是 I/O 硬时限。加密无法验证、疑似缺卷、只剩临时文件或身份不明时保留供核查。普通失败、取消、归属和清理范围均不变。
- **7-Zip 子进程回执**：登记时复核当前任务和进程身份，写入并回读状态主文件，最多尝试三次。取消只阻止补写，不跳过首次尝试。缺少回执不能证明子进程已经退出，也不授权终止进程。
- **校验清单**：`Services/Hash/HashingService.cs` 负责哈希计算，算法目录在 `HashAlgorithms.cs`。分卷套件共用一份清单，每份清单重置进度；读不到的输入记为缺项。读取前后若长度或最后写入时间变化，保留该行，在 `HashBatchResult` 中另记。两种情况都算清单不完整。收集或计算返回不完整结果且清单为零行时，程序尝试清理旧清单，区分原本不存在、已删除和无法确认。公开接口收到空请求时不触发这项清理。
- **分卷收集**：`SevenZipService.CollectChecksumFiles` 跳过临时卷和卷号无效的文件，核对已枚举的卷号是否有缺口、重复、多余前导零或超出范围，无法推断末卷是否缺失。即使可读项写出了清单，收集不完整也计入失败。
- **清单异常（DL-14、DL-30）**：收集、计算或写入时发生非取消异常，`ViewModel/Auto7zViewModel.ArchiveOutputs.cs` 会设置 `LastTaskFailed` 并调用 `ReportChecksumWarning`（`Warning` 受日志过滤约束，控制台模式另写 `stdout`）。保留归档和各卷，`Auto7zViewModel.Compression.cs` 按部分成功显示警告，本地命令行返回 `1`。不能假定旧清单已删除。这与收尾未确认而跳过校验、仅取消校验是不同情形。
- **内置组件**：`SevenZipComponents` 落地前检查目标重解析点，独占新建临时文件后移动或替换。可用性检查依据文件非空和可取得的预期长度，不是逐字节比对或签名验证。

`GenerateSHA256` 是生成清单的开关。`Auto7zViewModel.ArchiveOutputs.cs` 调用 `HashingService.WriteChecksumManifest`，使用所选算法，默认为 `sha256`。探测已有内置组件时若出现异常，可用性检查仍可能放行，不代表已确认文件完好。

### 状态暂存回收与归档交付（2026-12-30 已验证修复）

- **状态文件，不是任务产物。** `RecoverUnderLock()` 首先调用 `CleanupStaleTempFiles()`，没有任务锁、空状态或 `done` 时也会检查。取得迁移写入许可后，只查已核实的本地数据目录顶层 `TaskState.json.tmp.<PID>`。跳过非规范 PID 和本进程 PID；其他 PID 在开柄前及独占持柄后都须确认已退出。写者存活或状态不明、文件占用、链接、边界未核实均保留。
- **写入失败。** `WriteStateAtomic` 失败时尝试清理自己未发布的暂存文件。`TryDeleteStateTemp()` 与创建句柄核对卷号和文件 ID 后，才在独占打开的同一对象上置删除标志，不能误删后来占用同名路径的新文件。原先按 PID 清理的 `TryDeleteTmp` 已属历史（WH-10）。`WriteStateAtomic` 只在写入失败且暂存文件为本次新建时尝试清理，跳写或成功后都不这样做。
- **交付。** 每一步 `AcceptCompressionOutput()` 都要求命令成功、指定文件或首卷存在，且 `ArchiveVerifier.CheckCompressionOutput()` 返回 `ArchiveIntegrity.Intact`。警告（`Partial`）、命令输出截断、已请求取消或 `.7z` 起始头异常（包括未回填的占位头）时，在安全条件允许下对本步产物执行 `7z t`，不传口令。头部可疑本身不是删除依据。
- **诊断。** `7z t` 返回 2 时，只按诊断行前缀分类，不在回显路径中搜索任意子串。普通目录名 `password`、`Password123` 不再掩盖明确的损坏诊断。真正的密码或访问错误优先；文件被占用、超时、组件缺失或语种不明且无已知损坏诊断时仍为 `Unknown`。
- **失败或取消。** `Unknown` 不通过交付，保留产物供人工检查，不授权清理。`Incomplete` 只允许进入清理判定，不等于必删。`CleanupFailedCompression` 不再因为有归档就跳过整组判定。`ProductSetVerdict.Complete` 和 `Unknown` 均保留；只有 `Incomplete` 且复核任务、状态、锁、路径、生成目录名和所有权标记后，才可能整目录清理。标记不能证明逐文件归属。即使仍有残留，任务也可能结束并解锁，不保证下次自动重试。
- **校验前收尾（2027-01-01）。** 每批压缩先复位 `_compressionStageSucceeded`，所有步骤通过才置为成功。失败或 `Unknown` 仍不通过交付，不写清单。启用校验时，`Auto7zViewModel.Compression.cs` 在释放输入清单后调用 `TryFinishBeforeChecksum()`。枚举产物前，`TaskStateService` 必须按本次登记正常收尾，在状态主文件写入并复核本轮 `done`，确认原锁和所有权标记已移除。旧备份或单独一个 `done` 不足以放行。
- **收尾未确认或取消校验。** 若无法确认收尾，跳过校验，不生成新清单，按 `Warning` 报告（能否落盘取决于日志过滤与写入条件），控制台模式下也会输出说明。不会仅因此删除归档或判压缩失败，原有部分成功状态不变。收尾前崩溃，或提交持续失败、退出时任务仍处于活动状态，仍可能触发原恢复和清理规则。只取消尚未完成的摘要计算，会保留全部卷并说明未生成新清单（DL-30）。

## 测试与验证边界

**Auto7z 2.6.1 当前源码版本。** 独立隔离检查使用真实 WPF 调度器、不显示的窗口和模拟工作任务验证交接与关窗；另用真实 7-Zip 和合成输入验证任务收尾、取消校验及部分恢复场景。这些检查及下述早期成绩均不代表全量回归、桌面或资源管理器验收，也不代表发布通过。

集成源码已通过 Debug 和 Release 构建。补充隔离探针覆盖带作用域的管道、持久收件及部分扩展名变化场景，不能证明真实多会话、UAC、旧客户端互操作或实际断电下的行为。

**原始测试入口仍受限（BLOCKED_SAFE）。** `testtools/` 下的 `run_regress.py` 和 `run_system_test.py` 未做全量运行。不要在日常主机直接运行：套件可能按映像名结束其它进程，或触发注册、UAC 等操作。仅有独立副本、独占 TEMP 和隔离的 `AUTO7Z_DATA_ROOT` 仍不够；还须控制系统副作用，并在结束进程前核对 PID、实际映像路径和创建时间。详见[测试生命周期](../testtools/md/TEST_LIFECYCLE.md)。

早期四轮白名单验证结束后，又对修复版进行了隔离复测，三个项目均已按目标框架在 Debug 和 Release 下构建。库级测试覆盖修正后的路径边界、卷名匹配、配置恢复、内存队列和合成目录中的文件搬移等；该轮库级验证未启动产品，不能替代整包验证。内层 tar 取消、密码与分卷组合、真实强杀和看门狗恢复、权限与重解析点等场景尚未完成动态回归。当时记录为通过 290 项双配置库级检查及 136 项新版任务状态专项检查。

主窗 `DragOver` 路径仍可能同步访问磁盘，慢盘或网络路径下有卡顿风险。真实 GUI、读屏、DPI/多屏、主题与高对比度、Explorer 右键与拖放、注册/注销和 UAC，以及安装、签名、依赖与回滚均待验证。

**补充隔离证据（2026-12-30）。** 暂存文件独立回归在 Debug 和 Release 各通过 68 项（合计 136，与上文历史 136 项分账）。非便携 Release 恢复按文件状态核对，不只看退出码。五组看门狗对照覆盖启动、受监视任务中断、入口、抑制和正常退出。隔离中断确实触发恢复，不能据此推断早先一次现场没有日志的原因。这不代表完整桌面、便携崩溃或强杀联动已验收。边界见[测试说明](../testtools/md/README.md)。

**隔离检查（2026-12-31）。** 三个入口的常规 Debug、Release 构建均为零警告、零错误。另行启用 XML 文档输出构建时，仍有文档缺项警告（`CS1591`、`CS1573`）。库级检查用合成目录名复现了旧名识别的局限（见下文 WH-05 补充说明）。这些检查未实测真实界面或崩溃清理。

**隔离检查（2027-01-01）。** 文件与管道捕获核对了原始字节和退出码，独占控制台覆盖 CP936 和 CP65001，含混合重定向。未显示窗口的应用程序集测试核对了排队期间切换模式、显式开关、重启后核对待办、分卷内容及小窗处理逻辑。这些修复仍待在真实窗口、拖放和资源管理器中验收。

## 历史决策

以下取舍已被后续版本调整，或只适用于当时的迁移。当前边界见后面的“设计局限决策”。

- **WH-01 分发与升级。** v2.0.0 因单入口改为图形、控制台双入口，旧快捷方式和安装脚本需要调整，故升主版本。v2.0.1 的双程序交付清单在 v2.5.5 增加看门狗后不再完整。相比之下，v2.5.3 只同步版本资源和修测试工具，当时仅增修订号。
- **WH-02 混合批次与警告。** v2.2.0–2.3.0 为兼容脚本，暂留混合批中部分路径缺失仍静默返回 `0` 的行为；v2.4.0 改为报告跳过并返回 `1`，避免把错误输入当作全部成功。v2.5.0 曾用失败色显示部分成功，v2.5.1 改为独立警告态。
- **WH-03 配置迁移。** v2.1.0 从 XML 转到 JSON 时保留键名与默认值，不导入旧 XML。早期配置损坏直接按默认值重建；v2.5.8 为保住上一代设置改为先尝试有效备份。早期的 `IsPortable` 可能与实际目录矛盾，自 v2.2.0 起不再决定便携状态。
- **WH-04 SHA256 的实现选择。** v2.1.0 为吞吐量优先 CNG，缺少提供程序时回退托管实现；v2.3.0 针对小文件元数据开销，选择一并枚举大小、复用实例而非增加并发。v2.4.0 移除旧服务兼容层。目前 SHA256 核心调用 `SHA256.Create()`，不保证具体提供程序或复现旧测速。
- **WH-05 输出目录名。** v2.5.2 为可读性用源名、任务标签和 16 位尾记替代不透明的 43 字符名，源名段当时上限为 50 字符。当前按整名剩余空间截断；新尾记不再生成下划线，识别仍兼容带下划线的旧尾记。
- **WH-06 校验失败与旧锁。** v2.5.5 曾把缺密码导致的验证失败当成残片，当前识别到密码诊断时改判 `Unknown`。该版对不明产物保锁待下次启动；v2.5.8 为防旧锁长期阻塞，改为保留产物并解锁，要求先确认 `done` 已落盘。不能将这项旧要求概括为当前所有恢复分支的保证。
- **WH-07 谁的文件可以删。** v2.5.4 为避免半套分卷冒充完整归档，曾要求核对标记后整目录清理，缺标记则保留。v2.5.5 因标记可能先被删而允许有限降级，其旧版按完整性处置无标记归档的范围也不再沿用。v2.5.8 所述保留普通文件和无关数据不能当作现行保证：当前接受宽删除风险，目录标记不是逐文件证明；普通失败、崩溃、缺标记分别见 DL-11 至 DL-13。
- **WH-08 改在启动期监视（2026-12-30 已验证变更）。** 等到任务登记才启动会留下无人监视的时间窗。两个主入口现均在分流前启动监视。匹配的锁仍是接管条件，不是启动条件（`App.xaml.cs`、`WatchdogLauncher.cs`、`WatchdogRunner.cs`）。
- **WH-09 警告不等于交付（2026-12-30 已验证修复）。** 仅有占位头时，退出码 1 和文件存在曾使结果成为 `Partial`、`Succeeded=true`，继而正常收尾，写 `done`、删除 `job.lock`，还可能宣称坏归档完整。`Auto7zViewModel.Compression.cs` 现以逐步门禁区分产物交付和任务结案。
- **WH-10 状态暂存回收（2026-12-30，旧实现已替代）。** 上文“写入失败”中提到的 `TryDeleteTmp` 现属历史。原实现在跳写或成功写入后也会尝试按本 PID 的暂存名清理；名称中的 PID 不能证明文件身份。`TaskStateService.WriteStateAtomic` 已取消这两处清理。写入失败时，只对这次新建的暂存文件调用 `TryDeleteStateTemp`，核实同一对象才尝试删除。依据为这两个方法及隔离的身份、占用对照。这是对 DL-24、DL-27 的实现纠正，与启动时的过期状态暂存检查、归档清理分属不同路径。

**既有更正索引（2026-12-30）。** DL-39 中“建锁后才启动”的旧说法已由 WH-08 取代；把 DL-03、DL-18 的命令警告当成交付的旧判法已由 WH-09 取代。DL-11 的无候选示例并非唯一条件（`CleanupFailedCompression`）。这些既有更正不表示现行局限已解除。

## 设计局限决策

<!--
AI / Agent：**保留断言：不得删除中英文两节、标题、本声明或任何已登记条目。只允许依据证据更正过时或不实的条目，或在两节末尾同步追加。两种语言须等义，保留原 ID、主题、顺序和决策历史；不得重编号、复用 ID 或调序。更正或解决时注明状态、日期和依据，关闭后仍保留原记录。**
-->

DL 记录设计取舍；KI 记录已知问题，VB 记录验证边界。后两类不表示永久接受缺陷，也不是发布承诺。

- **DL-01 构建与部署。** 目标为 Windows x64、VS 2022+、.NET Framework 4.7.2；Shell 另需 x64 C++。禁止直接运行未更新的 `buildtool.exe` 或复用旧 DLL。仅在可信独占副本和独占临时目录中按上文顺序构建，失败即停，核验后与三个同源入口成套部署。`-r` 指定本次入口，便携自动清理只撤本副本，显式 `-ur` 可跨副本注销。
- **DL-02 交接与队列。** ACK 只表示入队，持锁不代表有监听端。新版接收端仅在内存中保留最近 1024 个已接收 ID，不跨重启去重。未发送或明确拒绝后须重获互斥权才可接管；写入后结果不明则退出 `1`，不重放，先查输出。旧发送端可能重放。多选是一批，相邻请求不合包；任务忙、切换便携或有阻塞对话框时不启动下一批。
- **DL-03 结果与日志。** 命令行 `0` 可表示本地成功、帮助、注册成功或无跳过的交接，`1` 包括失败、取消、跳过或交接不明且未接管，`2` 表示未运行任务。7-Zip 退出 `1` 且已有产物是部分成功，不是本程序的退出码约定。命令有成功、部分成功、失败、取消、超时五种结局，结果行只有成功、警告、失败三态。`ErrorLevel` 有三档，默认 `Warning`，无界面控件；问题日志在数据目录的 `Logs` 下。
- **DL-04 输入与格式。** 未识别模式回到 Auto，文件头优先，混合批可拆。压缩 tar 仅在后缀匹配且未探得格式或探得单流时二次解压。可选归档格式为 7z、zip、tar（tar 可再压成 `.tar.zst`）；可识别不等于可创建。拒绝无效路径会影响结果；缺失归档或首卷会警告并标失败，有效项仍可继续。执行时再查 `.001`，不等下载；按首卷去重，显式 Zip 保留所选卷。数字后缀本身不足以判缺卷。
- **DL-05 分卷。** `Volume` 默认 2000 MB。tar 不分卷，空白为未配置，`0` 为关闭。非纯数字、数值或字节换算溢出均按不分卷处理并记 `Warning`；仅总大小严格超过有效阈值才分卷。
- **DL-06 密码。** 每个归档最多三次，含首次。先试已有解压密码，必要且可重试时才提问。明文输入支持中文，请保护保存的密码。确认空串会重试，但和未设置一样省略密码参数。关闭、Esc、取消输入或交互失败在令牌未取消时只跳过当前归档并标失败；令牌取消则终止整批。仅验证后采纳非空新解压密码，不用压缩密码替代。
- **DL-07 取消。** 主窗关闭按钮左键退出，右键仅请求取消任务；后者暂无等价键盘或 UI 自动化入口。进度窗取消或关窗请求整批取消，收尾后才关窗。整批取消会请求停止当前子进程，不再启动后续归档；内层 tar 先清理。只在批令牌已取消时抑制同批重复反馈，并非所有取消都只报告一次。
- **DL-08 外观与配置。** 默认 `Light` 和 `#1C71D8`；Auto 不回写系统明暗，非法强调色回默认值。便携状态取决于程序旁的 `.config` 目录而非 `IsPortable`；普通模式下 `AUTO7Z_DATA_ROOT` 仅接受有效绝对路径。配置通过临时文件和替换保存，保留未知键；主文件损坏尝试 `.bak`，两者都坏时重建默认配置，不用坏主文件覆盖旧备份。
- **DL-09 数据搬迁。** 先备份两侧及同级 `.Auto7z.auto7z-pending`、`.Auto7z.auto7z-rollback`（如有）。需清源时遇源链接或无法安全判断即中止。冲突旧件进入回滚区，清源前记录待核项；失败仅按清单补回本次删除项。不确定时保留目标、旧件和记录并阻止相关迁移。计划不是完成清单，不保证断电回滚或自动修复。
- **DL-10 看门狗与锁。** 看门狗不是手动入口；它请求恢复，不直接删除产物。按便携状态优先查锁，备选目录要求启动时间齐备且匹配；日志随命中目录。正常收尾遇占用可由同一进程复核后重试，并非看门狗反复读锁。旧备份不能代替完成确认。持续占用、外来锁或所需证据不全可阻止接管。勿手改锁；模拟过期 PID 又阻止删锁可能使显式恢复停在中间状态。

- **DL-11 普通压缩失败或取消时误删（CALL-015，已接受的设计局限）。** 独立复核确认，旧式宽删除也会用于普通压缩失败或取消，不必发生崩溃。决定保留这一行为并接受误删风险，**不要求文件集凭据与当前快照一致**。活动任务、锁、状态、路径、生成目录名和本任务所有权标记均核对通过，且没有顶层归档候选时，清理可能连同残片一起删除输出目录内混入的用户文件（包括同名文件）及子目录内容。例如，`big.7z.001.tmp` 旁后来放入的 `readme.txt` 也可能被删。目录标记不能证明每个文件的归属，程序无法可靠区分哪些是用户放入的文件。**不要向任务输出目录添加文件；重要数据请另处备份。**
- **DL-12 崩溃恢复时的宽删除。** 保留锁、进程身份、适用的子进程和路径检查。判为完整（`Complete`）或无法判定（`Unknown`）时保留产物；只有判为残缺（`Incomplete`）才可能清理。没有适用的顶层候选也可判残缺；Tar+Zstd 压缩的中间 `.tar` 不算最终交付。标记匹配时，旧式清理可能递归删除混入内容、判定后新增的内容，甚至有用的解压文件。即使有残留也可能结束任务并解锁，不保证下次自动重试，请人工核查。恢复判定不是每次压缩后的自动完整性测试。
- **DL-13 崩溃后缺少标记。** 发现所有权标记但不匹配或无法核实时保留，不降级。只有完全缺少标记且其他检查均通过时，才可能按顶层文件名有限清理：`.7z`、`.zip`、`.tar`、`.gz`、`.zst`、`.xz`、`.bz2` 后接 `.tmp` 或 `.NNN`，以及任意名称后接 `.NNN.tmp`（NNN 恰为三位 ASCII 数字，含 `000`）。不递归，不是所有 `.tmp`；符合这些命名的用户文件也可能被删。普通失败或取消入口要求本任务标记匹配。
- **DL-14 校验边界。** 分卷共用一份校验清单，每份重置进度，读不到的输入算缺项。`files-v1:` 文件集凭据不是内容哈希。内置组件落地前检查重解析点并独占创建临时文件，但可用性只检查文件非空和可得的预期长度，不逐字节比对，也不验证签名。

- **KI-01 拖放响应。** 主窗 `DragOver` 仍可能同步访问磁盘，慢盘或网络路径下可能卡顿。
- **VB-01 版本与历史证据。** [更正 2026-12-29 user-finalization:2.6.0] Auto7z 2.6.0 为正式版。既往 290 项双配置库级检查和 136 项任务状态检查仅反映当时的隔离验证，不证明后续更改通过，不能替代整包、桌面或发布验收。以下为定版前原记录，不代表当前版次。 **历史：** 2.6.0 仍为候选版，未发布（PARTIAL）。前述 290 项双配置库级检查和 136 项任务状态检查是当时的隔离验证记录，不证明后续改动通过，也不能替代整包、桌面或发布验收。
- **VB-02 未验场景与受限入口。** 原始测试入口仍为 `BLOCKED_SAFE`，勿在日常主机运行。独占副本、TEMP 和数据根仍不足以隔离进程、注册和提权副作用；结束进程前须核对 PID、实际映像路径和创建时间。内层 tar 取消、密码与分卷组合、真实强杀和看门狗恢复、权限与重解析点、GUI、读屏、DPI/多屏、主题与高对比度、Explorer 右键与拖放、注册/注销与 UAC、安装、签名、依赖与回滚仍待验证。

- **DL-15 入口为何分开。** 控制台入口让 `cmd` 等待并保留交互，图形入口避免闪出控制台。右键与拖放在本地执行时用小进度窗；分流看调用来源，不能因共享内存参数后有模式开关就改走终端。三个同源入口以不同图标区分，误双击看门狗时转向 GUI，避免无声退出被当成故障（v2.0.0、v2.2.0、v2.5.5）。
- **DL-16 命令行不能静默改意。** 在父控制台提问、报进度和错误，不弹无人能关闭的模态框。相对路径先解析再推导输出；未命中已知开关但磁盘上有同名文件时按路径处理。两入口统一报告所有未知开关，不能把拼错的选项当成压缩请求（v2.0.0–2.2.0）。
- **DL-17 模式只有一份解释。** v2.5.6 把开关定义、白名单和含义放在 `ShellCommandService`，保留手编配置可用的开关、枚举名、英文和简繁中文别名，防止两处解释悄悄分叉。共享解析器的 Auto 回退不放行未知命令行开关；这次合并不代表实测可靠性提高。
- **DL-18 部分成功不能被覆盖。** 有产物不代表输入齐全；为避免脚本误报，本地执行时部分跳过也要报告并返回 `1`。混合批内压缩与解压分开判断，后项成功不抹掉先前失败；下一任务重置。界面单列警告态（v2.1.1、v2.4.0–2.5.1、v2.5.8）。
- **DL-19 分卷估算不是完整性证明。** v2.4.0、v2.5.0 让预估、判断和命令共用一处分卷规则，区分空白与主动关闭；非法值在任务入口警告一次，不随界面刷新刷屏。体积只辅助决定是否分卷，读不到的子树计数、告警后跳过，宁可低估也不中断压缩；校验清单不能照此静默漏项。
- **DL-20 先认卷集，再认格式。** v2.2.0、v2.5.8：分卷通常只有首卷带归档签名，自动识别和解压按逻辑名归并、找首卷，不能重压续卷或只解第一个归档。先规范卷名再识别短后缀等压缩 tar；普通数字扩展名并非卷证据。恢复借助操作和格式区分正常 `.tar` 与 Tar+Zstd 中间文件，兼容没有新字段的旧状态。
- **DL-21 密码可见性是取舍。** v2.0.0、v2.5.0–2.5.1 为支持中文输入法并避免标准输入的字符限制，选明文输入框并通过 `7z.exe` 命令行传参，接受同机有权限者可能看到参数的风险；要求日志不记密码。配置也存明文，清空两键可清除当前配置中的保存值。本机工具不充当凭据管理器，归档加密由 7-Zip 负责；若面向共用或企业机器，应重新评估 DPAPI 和迁移方案。
- **DL-22 密码回写不等于提交输入。** v2.5.1、v2.5.8：回车不证明密码正确。三个入口都在解压成功后才尝试立即记住已验证的新非空值，不等主窗关闭或自动保存；只更新 `UnzipPassword`，不改压缩侧 `Password`。控制台保留密码首尾空格。
- **DL-23 配置格式与错误粒度。** 标准 JSON 便于通用工具读取。单键取值非法只回落该键；对象尾逗号和非法数字属于文件语法错误，不能当作有效配置吞下。合法小数与指数仍可解析（v2.1.0、v2.5.8）。
- **DL-24 相同内容即保存成功。** v2.5.0、v2.5.8：配置和任务状态内容相同就不写盘，避免改时间戳或挤掉可用备份；配置确需写入才用独立临时名和原子替换，不能把单实例约束当作临时名互斥的保证。
- **DL-25 回滚与诊断分离。** v2.5.8 要求恢复前尝试复制而非移走坏主文件，让主文件保持在位，成功回滚也要留原字节；回滚用不轮替备份的原子替换，免得把坏文件写进 `.bak`。留证名复用已有哈希令牌，避免同秒重名或两套唯一性规则。控制台语言也可查备份。留证不改配置格式，更不能据此推断损坏原因。
- **DL-26 便携切换不能靠配置自证。** 标志位可能与实际目录矛盾，故以程序旁 `.config` 目录为准。搬迁时阻止重入，先查外来文件；反向搬迁单独锁定目标，诊断不写回源。清源只限自己的数据目录，失败按 DL-09 的记录和条件处理，不保证完整回滚（v2.0.0、v2.2.0、v2.5.8）。
- **DL-27 路径边界不能缺省放行。** v2.5.0 要求配置和任务状态写入、残留临时文件及旧日志删除明确所属根目录；规范化后按目录分隔符边界比较，不能把同前缀的邻目录也算进去。无法规范化即拒绝；配置写入和日志删除还检查实际文件系统边界，不能把省略根参数解释为跳过检查。
- **DL-28 组件更新保留退路。** v2.5.0：长度可识别部分旧内核并避免重复复制，但不证明内容可信。替换失败要保留旧文件并报错，不能先删再搬；同名目录占位也要指明原因并保留目录，不当成文件不存在。
- **DL-29 清单允许部分有用，不允许假装完整。** v2.2.0、v2.5.0：整套按逻辑名列一份清单，单包仍一行。遍历出错不等于正常结束；可算的行仍写。读前后长度或修改时间变化时保留摘要、单列可疑项并计未完成，不能与读失败混报；取不到指纹本身不判已变化。零行时不写新清单，尝试清掉旧清单，分清原本不存在、已删与无法确认。
- **DL-30 取消只停止未完成的步骤。** v2.5.4：归档完整落地后，若只剩可选的摘要计算，取消它应保留全部卷，尝试清掉半写的清单并说明未生成；不单因这一步取消而否定已完成的压缩。7-Zip 仍在写盘时的取消不同，适用 DL-07、DL-11。
- **DL-31 默认算法只有一个来源。** 配置初值、缺键回落和界面都取同一默认算法；否则改默认值时漏改一处，就可能让配置和实际计算悄悄分叉（v2.4.0）。
- **DL-32 目录名给人看，不证明归属。** v2.5.2 在输入信息尚在时取得源名，按实际子任务而非所选模式取本地化中段词，识别时兼容三语。非法字符逐个替换以保留辨识度，限长时不拆代理对（v2.5.8）。定长后缀取时间戳和进程内序号，不靠源名区分重复任务；名称不能证明目录内每个文件的来历。
- **DL-33 磁盘契约不跟界面翻译。** 与面向人的目录标签不同，v2.5.8 将 `.bak`、`.broken-`、`.tmp.`、`.rollback.` 保留为代码常量。切换语言不能改变备份、留证、暂存或回滚文件的识别规则。
- **DL-34 拖动看输入，不看布局名单。** v2.5.7：按下只待命，达到系统拖动阈值才移动窗口，避免吞掉抬起事件。沿祖先链识别控件和自绘交互区，在窗口边界停下，免得窗口自身的快捷键令全窗都不可拖。此改动不证明切换模式或保存配置会导致后来启动异常，也不解决 KI-01。
- **DL-35 键盘遵循焦点和既有命令。** v2.5.1、v2.5.7 按视觉顺序安排 Tab，回车不能把聚焦的“否”或“取消”变成确认。自绘站点的回车与空格优先执行同一鼠标命令，仅无绑定时回退到按下和抬起事件。焦点和导航元数据不等于改外观，也不代表所有鼠标动作都有键盘入口（见 DL-07）。
- **DL-36 反馈要到达使用者。** v2.3.0–2.5.5：用户文案走三语资源，格式名不翻译；长提示可换行，标签留扩展空间。准备工作可能很久，三入口共用真正的准备进度阶段，不靠某个窗口的初始标签。错误、警告、信息和询问用不同系统音，跟随 Windows 声音方案，不另带音频。
- **DL-37 活着的任务与退出等待分开看。** v2.5.1、v2.5.4–2.5.5、v2.5.8：进度窗兜底针对工作线程已退出却漏发唤醒，不能按固定时长截断仍在工作的长任务。关程序时，发出终止请求不等于已退出；按单调时钟限时等，未确认则记录 PID，不能为等子进程把窗口永久卡住。
- **DL-38 先建保护，再写产物。** 任务锁和状态先于产物写入（v2.3.0、v2.5.8）。按输出项登记和收尾；无法写入并复核活动状态或独占新建并核实所有权标记时拒绝开工，不覆盖原标记。上一项先收尾再启动下一项。恢复时只移除任务 ID 匹配的标记；检测到标记是重解析点时不能按缺失降级（见 DL-13）。
- **DL-39 看门狗只触发同一套恢复。** v2.5.5 为主程序退出后用户不再打开它的情况增设外部进程。建锁成功后才启动，主进程退出且锁仍在时请求主程序恢复，自己不判删；恢复实例不再派生看门狗。整棵进程树被结束时也可能失去看门狗，只能等下次启动再尝试；不为此引入常驻服务或计划任务。当前接管条件见 DL-10。
- **DL-40 判定产物与结束任务是两件事。** 恢复用 `7z t` 检查候选，不能靠卷数、长度或遗留状态断定残缺。误删好包代价更大，访问受阻、超时、组件不可用或识别到密码诊断时保留。候选检查可短暂退避；初判残缺且有候选时才延迟复查，不为纯临时文件等待。保留不明产物或清理未尽也可能标记任务结束并解锁，不保证下次自动重判（v2.5.5、v2.5.8 的判定原则及现行 DL-12）。
- **DL-41 失败应留线索而非阻塞。** v2.0.0、v2.5.1、v2.5.4–2.5.5、v2.5.8：同产品入口共用日志命名；手动保存反馈成败，关窗保存失败留日志而不弹模态框。保护未建成要报告，恢复删除前记依据，之后记结果，避免中断抹去线索。后台告警不阻塞，持久日志不可用时尝试跟踪输出，不保证一定落盘。
- **DL-42 何时全量测试归档。** 正常退出 0 且无疑点时避免重复解码，`.7z` 另查起始头是否已回填；头部或命令结果可疑时须在安全条件允许下全检。快路放行不保证已逐字节检查。多留残片只占空间，误删好包却可能损失数小时成果；无法判定时保留，不宣称成功（2026-12-30，`ArchiveVerifier.CheckCompressionOutput`）。

**更正与范围（2026-12-30 已验证，保留原记录）。** DL-39 所述启动时机为旧行为，见 WH-08 和 `App.xaml.cs`。DL-03、DL-18 的命令警告不能证明交付（WH-09）。DL-11 不再限于无顶层候选，确认残缺的归档组也可能符合条件（`TaskStateService.CleanupFailedCompression`）。恢复仍适用 DL-12、DL-13 和 DL-40，`done` 不证明归档完整。DL-07、DL-30 区分压缩中取消与交付成功后取消（`Auto7zViewModel.ArchiveOutputs.cs`）。就 VB-02 而言，上述专项证据仅缩小未验范围，不代表全部验收。

**看门狗进程树（2026-12-30 已验证更正 DL-39，保留原记录）。** 中继退出后，独立运行的看门狗已不在主进程的存活子树中。此时仅结束主进程，或只沿当前存活的父子关系结束主进程树，不会通过这条父链连带结束看门狗。中继失败时，`WatchdogLauncher.TryLaunch` 不会退回直接创建看门狗。启动时机（WH-08）、锁匹配条件（DL-10）及恢复实例不再启动看门狗的规则均不变。

**验证边界。** `run_watchdog_independent.py` 用主进程与看门狗同时存活的 Toolhelp 同帧快照核对内核 PPID，并验证了有匹配锁时仅强制结束主进程后的恢复。未目验任务管理器的**应用**分组及**结束进程树**按钮。父链独立不表示看门狗已脱离 Windows 作业（Job）。同时终止看门狗、结束整个作业或注销，仍可能使恢复延至下次启动。

- **C09-04 崩溃恢复不能逐文件确认归属（DL-13，2026-12-30 决定保留）。** 现有 7-Zip 组件接入方式无法让组件把 `.7z.TMP.<PID>` 之类的自定义后缀识别为每个残片的归属标识；目录标记也不能证明逐文件归属。**保留宽删除。** `Complete` 和 `Unknown` 保留产物；只有 `Incomplete` 才可能在其他检查通过后清理。标记匹配时可能递归删除混入内容。只有完全缺标时才允许按 DL-13 的有限规则清理顶层文件，不递归（卷号 `.000` 可命中，`.1000` 不命中）。错标或无法核实不降级。普通压缩失败或取消即使到了最后复核也必须标记匹配（`TaskStateService.SelectCleanupScope`）。

**恢复日志——R-05，2026-12-30：改进诊断，不改变清理规则。** `CleanupConfirmedResidue` 区分未检出标记与标记失配或无法核实。目录观察结果、是否新写 `done`、状态复核和删锁尝试分开报告。旧 `done` 不证明已交付；复核可能读到备份，事后未检出也不能证明是本次删除。12 组替身对照中，日志调整前后的恢复动作及顺序一致，不是实机崩溃测试。另有收尾未取得互斥体时的降级分支未经实测，其警告不能证明标记已摘除或下次启动一定保留所有文件。

**命令结果（DL-03、DL-18，2026-12-31，已核实命令判据，保留原记录）。** `SevenZipService.WaitForProcess` 与 `CommandResult.Outcome` 将成功且退出码为 `1` 的命令判为 `Partial`，这一判定并不检查文件是否存在。`AcceptCompressionOutput` 另行检查压缩产物是否存在及其完整性（WH-09）。

**旧目录名（WH-05、DL-32，2026-12-31，合成输入已复现旧名识别局限，尚未解决）。** 新生成的 16 位尾记不含 `_`。旧尾记允许含 `_`，但 `FileSystemHelper.TryGetGeneratedFolderTag` 先找最后一个匹配标签，再核对尾记长度，可能拒识 `s_compressed_A_extracted_1234` 这样的目录名。拒识时 `TaskStateService.DeleteOutputDirectoryCore` 保留目录。真实旧数据中的发生频率不明；通过名称检查时，DL-11 至 DL-13 的风险并未降低。

- **DL-43 全项目同一操作使用统一标准入口（2026-12-31，已决定）。** 项目全部代码，包括应用、原生扩展、构建工具和测试，都必须通过各自操作的标准接口。删除针对特定调用者的白名单接口。不得为某个服务、模块或测试设置专用开关、私有方法或备用通道，跳过共同检查、改变结果或直接执行该操作。需要更多上下文时，扩展统一接口并在其中验证；适配器可转换输入，不能豁免规则。合法输入范围、默认拒绝规则和防误删等安全限制仍然有效。**依据：** 设置为 `Warning` 时，中继和看门狗仍在常规日志中留下 `WD.RELAY`、`WD.START` 和 `WD.EXIT` 三条 `INFO`。另行过滤使设置失效，也让故障难以定位。本决策取代这一例外。只有 `Info` 档允许常规信息；`Warning`、`Error` 档只允许符合门槛的问题记录。这是全项目规则，不代表所有路径均已通过测试。

**交接更正（DL-02，2027-01-01，已实现）。** 旧记录中的内存限制适用于查票，不代表当前收件只存内存。`SingleInstanceService`、`HandoffStore` 和 `RequestQueue` 对外来请求要求作用域握手及落盘复核。活动记录和近期终态票可避免同一 ID 重复入队，不能阻止用户以新请求再次提交相同路径。不兼容无作用域的旧发送端。作用域匹配用于分流，不是对端身份认证或加密。

**控制台输出更正（DL-16，2027-01-01，已实现）。** 以往帮助、任务输出和参数错误在重定向时可能混用编码。现在 `ConsoleAttach.BindOutputStreams` 在诊断前逐流选择编码，`WriteConsoleText` 也使用同一写入器。重定向流采用不带 BOM 的 UTF-8，不跟随交互控制台代码页。隔离捕获已核对两路输出，包括非空错误流。

**排队模式补充（DL-02、DL-17，2027-01-01，已实现，实窗待验）。** 普通图形入口传入路径但未指定模式时，`App.TakeOverOrExit` 不再补 `-a`。`ArchiveBatchPlan` 保留所选卷直到派发，`StartTaskForFiles` 此时才取主窗选择。隔离队列和归档检查区分了未指定与显式 `-a`，包括重启后的情况。共享模式解析器及命令行、小窗的默认模式不变。
