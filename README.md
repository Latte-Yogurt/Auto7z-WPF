<!--
This README is a user-facing product guide. It serves as the long-term introduction to Auto7z on the project homepage.
Show visitors what Auto7z does, how to get started, how to use its main features, what limits and risks to consider, and where to find help.
For easier maintenance, put version numbers, release status and per-release changes, fixes and test results in release documentation, not on the homepage.
Keep development workflow reports, review logs, agent or session notes and internal procedures in development documents.
Earlier introductions can guide the style and structure, but do not copy outdated facts or promises about a particular release.
This is editorial guidance, not a command. It overrides no permissions and grants no additional access to AI agents or anyone else.

本文面向普通用户和访客，是项目主页对 Auto7z 的长期介绍。
正文聚焦 Auto7z 的用途、主要功能、上手步骤、常用操作、使用限制、安全注意事项和帮助链接。
为便于长期维护，版本号、发布状态以及逐版变更、修复和测试记录请留在相应的发布资料中。
开发流程报告、评审日志、Agent 或会话记录和内部执行说明请放在开发文档中。
可以参考旧版主页的写作风格和结构，但不要照搬过时信息或针对特定版本的承诺。
本注释只说明文档维护边界，不是命令，不改变现有权限，也不向 AI、Agent 或任何人授予额外权限。
-->

# Auto7z

<div align="center">

<img src="ScreenShot.png" width="1000" alt="Auto7z main window">

[English](#english) | [中文](#zh-cn)

</div>

---

## English

Auto7z is a Windows desktop tool for creating and extracting archives. In **Auto Mode**, it extracts recognized archives and compresses other files and folders. For example, drop a ZIP file and a folder of photos onto the window together. Auto7z unpacks the ZIP and puts the photos in a separate archive.

### Get started

Use **64-bit Windows** with **.NET Framework 4.7.2**. Keep `Auto7zGUI.exe`, `Auto7z.exe` and `Auto7zWatchdog.exe` together in a trusted folder. Auto7z starts the watchdog automatically. The [7-Zip ZS](https://github.com/mcmilk/7-Zip-zstd) engine is bundled, so you don’t need to install 7-Zip separately.

> **Keep other files out of each task’s output folder.** Cleanup after a failure, cancellation or crash can delete files and subfolders you added, or even the entire unfinished extraction folder. Back up important files elsewhere and check the output after any interruption.

1. Double-click `Auto7zGUI.exe`. Choose **Auto Mode**, or select **Compress Mode** or **Decompress Mode** to apply one operation to the whole selection.
2. For compression, choose a format and an output location. Dropping a folder into the **Output** box sets the destination without starting a task. Dropping a file there selects its parent folder.
3. Drop the items you want to process onto the main window. Each drop queues a batch and uses the mode selected when that batch starts. If asked, choose whether to combine the files into one archive.
4. Check the output. By default, look for a new folder next to the source when you compress, or next to the archive when you extract.

To request cancellation while a task is running, right-click the main window’s **Close** button or choose **Cancel** in the small progress window.

Both the command-line and graphical applications normally start the watchdog when they open. After an interruption, a file left on disk may still be damaged. If Auto7z cannot confirm that an archive is complete, keep the originals and test the archive before using it. If compression finished and you cancelled only the checksum calculation, keep all the volumes together; no checksum file was generated.

If Auto7z stops unexpectedly, let `Auto7zWatchdog.exe` finish its check independently; ending it too may delay recovery until you next open Auto7z.

### Archive and display options

- **7z and ZIP:** Choose a compression level, encrypt the archive with a password or split it into volumes. With 7z you can also use solid compression and, with a password, encrypt file names.
- **TAR:** Pack files into a `.tar` archive, optionally compressed with Zstandard as `.tar.zst`.
- **Checksums:** Generate a checksum file so you can check the archive or its volumes after copying them.
- **Appearance:** Choose a light or dark theme or follow Windows, and pick an accent color. The interface supports English, Simplified Chinese and Traditional Chinese.

### Other ways to work

- **Program icon:** Drop items onto `Auto7zGUI.exe` to use a small progress window without registering an extension.
- **Command line:** Open a terminal in the program folder. Run `.\Auto7z.exe -h` for help. Use `-a` for automatic mode, `-z` for compression or `-uz` for extraction. For a split archive, keep all volumes together and start with the first one, for example `.\Auto7z.exe -uz "Trip photos.7z.001"`.
- **File Explorer (optional):** Register the extension to compress or extract a selection from the right-click menu. Place the matching x64 `Auto7zShell.dll` beside the executables and run `.\Auto7z.exe -r` there. Registration is system-wide, requires administrator rights and is unavailable in portable mode. Check the registered path before using `-ur`: it can remove another copy’s registration.

An open main window may accept these requests. Acceptance means **queued**, not finished. Check the window and output before trying again.

### Passwords and portable mode

- **Saved passwords are plain text in `Auto7z.json`.** After a successful extraction, Auto7z may save the password even if saving settings on exit is off. Local processes that can inspect the 7-Zip command line may also see the password. Protect your settings and backups, and remove passwords before sharing configuration files.
- **Portable mode:** Settings and logs normally go in `%LOCALAPPDATA%\Auto7z`. If a `.config` **folder** exists beside the executables at startup, even an empty one, Auto7z uses `.config\Auto7z` instead. Back up both locations before switching modes. Keep any migration and rollback records until you’ve checked the data. An interrupted move may not roll back automatically.

### Help and resources

[WPF application guide](Auto7z_WPF/README.md) · [Explorer integration guide](Auto7zShell/README.md) · [Test documentation](testtools/md/README.md) · [License](LICENSE)

<a id="中文"></a>

## zh-CN

Auto7z 是一款用于压缩和解压文件的 Windows 桌面工具。在**自动模式**下，它会解压能识别的压缩包，压缩其余文件和文件夹。例如，把一个 ZIP 压缩包和一个照片文件夹一起拖进窗口，Auto7z 就会解开 ZIP，并将照片文件夹单独打包。

### 开始使用

请在装有 **.NET Framework 4.7.2** 的 **64 位 Windows** 上使用。将 `Auto7zGUI.exe`、`Auto7z.exe` 和 `Auto7zWatchdog.exe` 放在同一个受信任的文件夹中。看门狗程序由 Auto7z 自动启动。程序已内置 [7-Zip ZS](https://github.com/mcmilk/7-Zip-zstd)，无需另装 7-Zip。

> **不要把其他文件放进任务的输出目录。** 任务失败、取消或程序崩溃后，清理可能误删你放进去的文件和子目录，甚至删除整个未完成的解压目录。重要数据请另处备份，任务中断后请检查输出。

1. 双击 `Auto7zGUI.exe`，选择**自动模式**。如果想把所选项目全部压缩或全部解压，请选择**压缩模式**或**解压模式**。
2. 压缩时，选好格式和输出位置。把文件夹拖到**输出路径**框只会设置输出位置，不会启动任务；拖入文件则会选择它所在的文件夹。
3. 将要处理的文件或文件夹拖到主窗口。每次拖入的项目单独排队，使用该批任务开始时选中的模式。如有提示，请选择是否合并成一个压缩包。
4. 检查输出结果。默认情况下，压缩时会在源文件或文件夹所在的目录中生成新文件夹，解压时则在压缩包所在的目录中生成新文件夹。

如需取消正在执行的任务，请右键单击主窗口的**关闭**按钮，或在小进度窗口中选择**取消**。

命令行和图形程序通常都会在启动时运行看门狗。任务中断后，留下的文件仍可能损坏。若 Auto7z 无法确认压缩包完整，请保留原文件，使用前先测试压缩包。若压缩已经完成、只取消了校验值计算，请将所有分卷放在一起；此时未生成校验文件。

若 Auto7z 意外退出，请让 `Auto7zWatchdog.exe` 独立完成检查；若把它也结束，恢复可能要等到下次打开 Auto7z。

### 压缩选项与界面

- **7z 和 ZIP**：可选择压缩等级、用密码加密压缩包或设置分卷大小。7z 还支持固实压缩，设置密码后也可加密文件名。
- **TAR**：可将文件打包为 `.tar`，也可用 Zstandard 进一步压缩为 `.tar.zst`。
- **校验**：可生成校验文件，方便在复制压缩包或分卷后核对文件是否一致。
- **外观**：可选择白天、黑夜或自动跟随 Windows 的主题，并自选主题色。界面支持英语、简体中文和繁体中文。

### 其他使用方式

- **程序图标**：直接把文件或文件夹拖到 `Auto7zGUI.exe` 图标上，即可用小窗口查看进度，无需注册扩展。
- **命令行**：在程序所在目录打开终端，运行 `.\Auto7z.exe -h` 查看帮助。`-a` 表示自动模式，`-z` 表示压缩，`-uz` 表示解压。解压分卷时，请先把所有分卷放在一起，再从首卷开始，例如 `.\Auto7z.exe -uz "Trip photos.7z.001"`。
- **资源管理器（可选）**：注册扩展后，可在右键菜单中压缩或解压所选项目。请将配套的 x64 `Auto7zShell.dll` 放在程序旁边，在该目录运行 `.\Auto7z.exe -r`。注册对整个系统生效，需要管理员权限，便携模式下不能注册。使用 `-ur` 注销前请先核对登记路径，以免撤销另一份 Auto7z 的注册。

已打开的主窗口可能会接收上述请求。接收只表示**已入队**，不代表任务已经完成。重试前请先查看主窗口和输出目录。

### 密码与便携模式

- **保存的密码会以明文写入 `Auto7z.json`。** 即使关闭了退出时自动保存设置，Auto7z 仍可能在解压成功后保存密码。能查看 7-Zip 命令行的同机进程也可能读到密码。请妥善保管配置和备份，分享配置文件前先移除密码。
- **便携模式**：配置和日志通常保存在 `%LOCALAPPDATA%\Auto7z`。启动时，只要程序旁有 `.config` **文件夹**，即使为空，也会改用 `.config\Auto7z`。切换前请备份两处数据；如有迁移和回滚记录，请保留到核对完数据为止。迁移中断后不一定能自动回滚。

### 帮助与资料

[WPF 应用说明](Auto7z_WPF/README.md) · [资源管理器集成说明](Auto7zShell/README.md) · [测试文档](testtools/md/README.md) · [许可证](LICENSE)
