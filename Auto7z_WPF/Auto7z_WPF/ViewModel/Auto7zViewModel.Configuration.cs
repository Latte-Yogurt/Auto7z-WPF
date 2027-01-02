using System;
using System.IO;
using System.Threading;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        #region 配置装载
        // 只串行化快照与提交。不要在锁内调度 UI、触发属性通知或显示反馈。
        private readonly object _configCommit = new object();
        private AppConfig _lastSavedConfig;

        public void LoadConfig()
        {
            AppConfig config;
            lock (_configCommit)
            {
                _hasConfigSnapshot = _configService.TryLoad(out config);
                _lastSavedConfig = _hasConfigSnapshot ? config : null;
            }

            Volume = config.Volume;
            Format = config.Format;
            Password = config.Password;
            Zstd = config.Zstd;
            AutoSave = config.AutoSave;
            GenerateSHA256 = config.GenerateSHA256;
            ChecksumAlgorithmId = config.ChecksumAlgorithm;
            IsTopMost = config.IsTopMost;
            // 便携状态以目录事实为准（构造函数已按磁盘探测过），不再从配置里读。
            _isPortable = AppPaths.IsPortable;
            RuntimeMode = config.RuntimeMode;
            OutputPath = config.OutputPath;
            IsSolidMode = config.IsSolidMode;
            IsEncFileName = config.IsEncFileName;
            CompressionLevel = config.CompressionLevel;
            UnzipPassword = config.UnzipPassword;
            CurrentLanguage = config.Language;
            CurrentOperationMode = config.OperationMode;
            ErrorLevel = config.ErrorLevel;
            ThemeMode = config.ThemeMode;
            ThemeColor = config.ThemeColor;


            _mainText = GetDefaultModeText();
        }


        #endregion
        #region 便携模式切换
        // 失败后日志根仍是源目录。只暂存本轮首次失败的目标模式和原始诊断，
        // 待该目标真正提交后尝试一次；不向源目录补写，也不无限积压重复失败。
        private Tuple<bool, string> _pendingMigrationError;

        private void TryLogMigrationError()
        {
            var pending = Volatile.Read(ref _pendingMigrationError);
            if (pending == null || !MigrationGate.TryEnterWrite()) return;
            try
            {
                // 普通写入许可覆盖目标核对和日志调用，避免中间再次切换到源目录。
                if (_isPortable != pending.Item1 || AppPaths.IsPortable != pending.Item1) return;
                if (Interlocked.CompareExchange(ref _pendingMigrationError, null, pending) == pending)
                    _logService.WriteLog("此前迁移失败（延迟记录，行首时间为写入时间）：" + pending.Item2, LogService.ErrorLevel.Error);
            }
            finally { MigrationGate.ExitWrite(); }
        }

        public bool SetPortableMode(bool portable)
        {
            if (portable == _isPortable) return true;

            // **任务运行期间禁止切换模式。**（P1-1，RC 阻断项）
            //
            // 为什么这条必须挡在最前面，而不是「靠闸门兜住」：
            //
            //   1. 任务 active 时产物目录里有 `.auto7z-owner`，job.lock 也在
            //   2. 搬迁先复制数据目录，再删源；复制期间任务可能刚好结束
            //   3. 任务结束后，产物目录会被用户当作「已经生成好的压缩包」
            //   4. 若此时状态与锁被搬成一份「active + 有效锁 + PID 已退出」的组合，
            //      下次启动就会按「上次崩溃」递归删除那个目录 —— 删的是成功产物
            //
            // 第 4 步是本轮报告里指出的数据丢失路径。`MarkTaskFinished` 那边
            // 已经改成「拿不到闸就整体不动」，但两道防线都要有：
            // 光是让收尾可被安全跳过，仍会留下一个「任务在搬家中结束」的状态，
            // 而用户在任务跑着的时候本来也不该能切模式。
            //
            // 返回 false 让调用方把复选框翻回去，界面不会显示一个没生效的开关。
            if (IsBusy)
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Log_PortableBlockedByTask",
                        "有任务正在执行，不能切换便携模式；请等任务结束后再试。"),
                    LogService.ErrorLevel.Warning);
                return false;
            }

            // 在闸门内观察便携目录，开闸后再提示。
            string portableRootNotEmpty = null;
            DataDirectoryMover.MigrationWarning migrationWarning;
            bool moved;

            // **搬迁与模式切换必须是一个事务，闸门要罩住整段**（BUG-03）。
            //
            // 早先闸门只包在 DataDirectoryMover 内部：文件搬完、源目录删掉，
            // 闸门当场就开了，而「改 _isPortable / AppPaths.IsPortable / 重置日志路径」
            // 还在后面几行。中间这个窗口里，后台线程会按**旧模式**算日志路径：
            //
            //   1. 数据迁移成功，原 .config/Auto7z 被删除
            //   2. 闸门自动打开
            //   3. AppPaths.IsPortable 仍然是 true
            //   4. 后台日志线程写日志 → 按旧模式重新创建 .config/Auto7z/Logs
            //   5. ViewModel 才执行 AppPaths.IsPortable = false
            //
            // 而便携判定看的是 `.config` 目录是否存在（AppPaths.DetectPortableFromDisk）。
            // 第 4 步把旧目录又建出来了，于是**下次启动又被判成便携模式** ——
            // 用户点了「取消便携」，当前运行期间看着成功，重启却回到便携。
            //
            // 现在由调用方在更外层持闸，把「搬文件」与「提交模式」放进同一个隔离区。
            // MigrationGate 是可重入的：搬迁类内部再持一次只是加深度，
            // 真正开闸发生在下面这个 using 结束处 —— 即模式已经提交完之后。
            string modeName = portable ? EnumText.GetResourceText("PortableCheckBox", "Portable")
                                       : EnumText.GetResourceText("InstalledMode", "Installed");
            using (MigrationGate.SuspendWrites())
            {
                // 只有搬迁和便携标识都提交后才切换内存状态；部分清源失败需保留恢复提示。
                moved = portable ? DataDirectoryMover.MoveToPortable()
                                 : DataDirectoryMover.MoveToLocal();

                migrationWarning = DataDirectoryMover.LastMigrationDetails;
                if (moved)
                {
                    // 搬运已经在闸门内完成，下面几步必须**也在闸门内**做完，
                    // 否则又会打开上面那个「旧模式写回旧目录」的窗口。
                    _isPortable = portable;
                    // 先设模式（它会作废缓存的数据目录），再重置日志句柄 ——
                    // LogService 的日志路径是从 AppPaths.DataDirectory 现算的，顺序反了就会
                    // 把句柄重置到旧目录上。这两个动作以前被塞在 AppPaths.IsPortable 的 setter 里，
                    // 造成 AppPaths ↔ LogService 循环依赖，现在由调用方显式串起来。
                    AppPaths.IsPortable = portable;
                    LogService.ResetLogFiles();

                    // 取消便携之后要确认 .config 真的没了：便携判定看的就是这个目录，
                    // 它还留着的话下次启动会被判回便携、把数据又搬回来，等于取消不掉。
                    // 目录里还有别的文件时不能强删（不是本程序的东西），只能如实告警。
                    //
                    // 这一步放在闸门内是刻意的：它决定「下次启动算不算便携」，
                    // 属于模式提交的一部分，不该在闸门外被别人抢着把目录建回来。
                    if (!portable && Directory.Exists(AppPaths.GetPortableRootDirectory()))
                    {
                        portableRootNotEmpty = AppPaths.GetPortableRootDirectory();
                    }
                }
            }

            // 错误格式化、日志和等待用户关窗都不能占着搬迁独占闸。
            if (!moved)
            {
                string message = MessageService.FormatError(
                    EnumText.GetErrorText("Err_PortableMoveFailed", "切换{0}失败：数据目录没能移动", modeName));
                string diagnostic = message;
                if (migrationWarning != null)
                {
                    diagnostic += Environment.NewLine + migrationWarning.Diagnostic;
                    message += Environment.NewLine + migrationWarning.ForDisplay(EnumText.GetErrorText);
                }
                Interlocked.CompareExchange(ref _pendingMigrationError, Tuple.Create(portable, diagnostic), null);
                TryLogMigrationError();
                if (CurrentRunMode == Models.RunMode.Console) WriteConsoleLine(message);
                else _messageService.ShowErrorMessage(message, logTimeout: false);
                return false;
            }

            TryLogMigrationError();
            if (migrationWarning != null)
                ReportWarningText(migrationWarning.ForDisplay(EnumText.GetErrorText), migrationWarning.Diagnostic);

            // 只在开闸后保存一次；加载失败时不能用临时默认值覆盖刚迁移的文件。
            if (_hasConfigSnapshot && !SaveConfig())
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Err_ConfigSaveFailed", "保存配置失败，详情见日志。"),
                    LogService.ErrorLevel.Warning);
            }

            _logService.WriteLog(
                EnumText.GetErrorText("Log_PortableSwitched", "已切换到{0}，数据目录：{1}",
                    modeName, AppPaths.DataDirectory), LogService.ErrorLevel.Info);

            if (portableRootNotEmpty != null)
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Log_PortableRootNotEmpty",
                        "已切到普通模式，但 {0} 里还有其它文件，未删除；下次启动仍会被判为便携模式",
                        portableRootNotEmpty),
                    LogService.ErrorLevel.Warning);

                // **这次切换不能报成功。**（D2-203）
                //
                // 便携判定只看 `.config` 目录在不在（`AppPaths.DetectPortableFromDisk`）。
                // 它还在，就意味着：
                //   · 本进程已把 `AppPaths.IsPortable` 置为 false，此后写 `%LOCALAPPDATA%`；
                //   · 而**下次启动**会重新判成便携，去读那棵**已经被搬空**的
                //     `.config\Auto7z` —— `ConfigService` 找不到配置 → `CreateDefaultConfig`
                //     → **用户设置被静默重置**（真数据其实躺在 `%LOCALAPPDATA%`，
                //     但程序永远不去那里找）。
                //
                // 早先只写一条 Warning 然后 `return true`，界面显示「已切到普通模式」——
                // 用户看到成功，重启后设置全没了，且界面上没有任何提示。
                //
                // 按「未完成」上报：调用方（`IsPortable` setter → `CheckBox_Portable_CheckedChanged`）
                // 会把复选框翻回去，界面与磁盘状态一致，用户知道这次没切成。
                // 真正的数据搬迁本身是成功的（数据已在 `%LOCALAPPDATA%`），
                // 失败的只是「清掉 `.config`」这一步 —— 因此**不能**把它报成
                // 「搬迁失败」那种会触发回滚的失败。
                ReportError(
                    EnumText.GetErrorText("Err_PortableRootNotEmpty",
                        "数据已搬到普通模式，但 {0} 里还有其它文件、无法删除；"
                        + "下次启动仍会被判为便携模式。请手动移走该目录里的其它文件后重试。",
                        portableRootNotEmpty));
                return false;
            }

            // 模式已提交；单独报告后续外壳同步的实际结果，不因同步失败回滚数据。
            bool shellSyncOk = portable
                ? ShellRegistrationService.UnregisterWithElevation()
                : ShellRegistrationService.RegisterWithElevation();
            ReportShellSyncResult(portable, shellSyncOk);

            return true;
        }

        #endregion

        // 便携数据目录的搬迁实现已提取到 Services.DataDirectoryMover。
        //
        // 那块逻辑全是 static、不碰实例状态，只依赖 AppPaths 与文件系统，
        // 属于「文件系统搬迁」这个独立职责（核心风险是删到哪里，
        // 而不是界面怎么显示）。本类只负责「该不该搬」的判定与副作用
        // （写日志、重新注册外壳）。
        //
        // 这里保留这段说明而不是留一个空的 #region：
        // 空的 region 会让读者以为代码丢了，而这段交代能直接回答
        // 「搬迁逻辑去哪了」。

        #region 配置保存与关闭收尾
        /// <summary>
        /// 把当前设置写进配置文件。返回是否真的写成功 ——
        /// 手工保存（Ctrl+S）要靠这个结果区分「已保存」与「保存失败」，
        /// 静默失败会让用户以为配置已经落盘。
        /// </summary>
        public bool SaveConfig()
        {
            lock (_configCommit) return SaveCurrentSettings();
        }

        private bool SaveCurrentSettings()
        {
            var config = new AppConfig
            {
                Language = CurrentLanguage,
                Volume = Volume,
                Format = Format,
                Password = Password,
                Zstd = Zstd,
                GenerateSHA256 = GenerateSHA256,
                ChecksumAlgorithm = ChecksumAlgorithmId,
                AutoSave = AutoSave,
                IsTopMost = IsTopMost,
                RuntimeMode = RuntimeMode,
                OutputPath = OutputPath,
                IsSolidMode = IsSolidMode,
                IsEncFileName = IsEncFileName,
                CompressionLevel = CompressionLevel,
                UnzipPassword = UnzipPassword,
                ErrorLevel = ErrorLevel,
                OperationMode = CurrentOperationMode,
                ThemeMode = ThemeMode,
                ThemeColor = ThemeColor
            };

            if (!_configService.SaveChanges(config, _lastSavedConfig)) return false;
            _lastSavedConfig = config;
            // 显式保存成功后，这份设置有了可信的落盘基准，允许后续自动保存。
            _hasConfigSnapshot = true;
            return true;
        }

        public void SaveAutoSaveSetting(bool autoSave)
        {
            // 返回值必须检查：写不进去时用户下次启动看到的是旧的开关，
            // 而界面上显示的是他刚选的那个值 —— 不留日志就完全无从追查。
            lock (_configCommit)
            {
                if (_configService.Update("AutoSave", autoSave.ToString()))
                {
                    if (_lastSavedConfig != null) _lastSavedConfig.AutoSave = autoSave;
                    return;
                }
            }
            _logService.WriteLog(
                EnumText.GetErrorText("Err_ConfigSaveFailed", "保存配置失败，详情见日志。"),
                LogService.ErrorLevel.Error);
        }

        /// <summary>
        /// 手工保存（Ctrl+S）。与「关闭时自动保存」的区别只在反馈：
        /// 这里无论成功与否都要给用户一个结论，自动保存则只有日志。
        ///
        /// 成功走单按键提示框（标题「提示」、正文「已保存配置」），
        /// 失败走错误提示框 —— 「已保存」这句话一旦说错，用户会以为配置已经落盘，
        /// 下次启动却发现设置回到了旧值。
        /// </summary>
        public void SaveConfigWithFeedback()
        {
            bool saved = SaveConfig();

            if (saved)
            {
                // 正文与日志共用同一句文案：界面说什么，日志里就是什么，事后对照不会对不上。
                string message = EnumText.GetResourceText("ConfigSaved", "配置已保存");
                _messageService.ShowInfo(message, out string log);
                _logService.WriteLog(log, LogService.ErrorLevel.Info);
                return;
            }

            ReportError(EnumText.GetErrorText("Err_ConfigSaveFailed", "保存配置失败，详情见日志。"));
        }

        public void OnClosing()
        {
            CancelCurrentTask();

            _sevenZipService.KillRunningProcesses();

            // 出错时保留取消和进程收尾，但不要在文件解除占用后写回临时默认值或开关。
            if (!_hasConfigSnapshot) return;

            if (AutoSave)
            {
                if (!SaveConfig())
                {
                    _logService.WriteLog(
                        EnumText.GetErrorText("Err_ConfigSaveFailed", "保存配置失败，详情见日志。"),
                        LogService.ErrorLevel.Error);
                }
            }
            else
            {
                SaveAutoSaveSetting(false);
            }
        }


        #endregion
    }
}
