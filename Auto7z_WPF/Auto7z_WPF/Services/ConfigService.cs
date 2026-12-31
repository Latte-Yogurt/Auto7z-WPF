using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Threading;
using Auto7z_WPF.Models;
using static Auto7z_WPF.Services.ConfigFileReader;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 应用配置的读写入口。配置是标准 JSON：顶层一个对象，每个设置项对应一个键。
    /// 键序固定、缩进两格，用户可以手工编辑，任何现代 JSON 解析器都能读。
    /// </summary>
    public partial class ConfigService
    {
        // 临时文件名里的进程内自增序号：同一进程连续写配置时不会再撞到上一次的临时文件。
        private static long _tempSequence;

        // 进程只有一个活动数据根。迁移闸固定根，另用所有实例共享的锁串行化整段
        // 读取、恢复、补键和发布；不能把共享的写入许可当成读改写互斥。
        private static readonly object _transactions = new object();
        private static long _revision;

        // 不给 AppConfig 增加磁盘字段。只跟踪仍被调用方持有的对象的上次设置值，
        // 以便 Load → 编辑 → Save 期间其他实例成功更新的键不被旧快照覆盖。
        private static readonly ConditionalWeakTable<AppConfig, Dictionary<string, string>> _snapshots =
            new ConditionalWeakTable<AppConfig, Dictionary<string, string>>();

        // 配置相关文件名的后缀。集中一处，避免同一个字面量在五处各写一遍 ——
        // 改一处漏一处会让「备份文件叫 .bak、回滚却去找 .backup」这种错静默发生。
        //
        // 这些是**磁盘上的文件名契约**，不是给用户看的文本，因此不进语言词典：
        // 它们要跨语言保持一致（换界面语言不该让备份文件改名）。
        private const string BrokenSuffix = ".broken-";
        private const string TempSuffix = ".tmp.";
        private const string RollbackSuffix = ".rollback.";

        public string ConfigPath => AppPaths.ConfigFilePath;

        /// <summary>
        /// 上一代配置的备份路径。
        ///
        /// 与 <see cref="TaskStateService"/> 的 `TaskState.json.bak` 对称：
        /// 写侧由 `File.Replace` 的第三个参数产出，读侧在解析失败时回退到这里。
        ///
        /// 早先这里只有写侧、没有读侧 —— 于是 `.bak` 是一个**没有任何读取方**的文件：
        /// 主配置被写坏时程序走的是「改名留证 + 重建默认值」，
        /// 而旁边那份完好的上一代配置从头到尾没人看一眼。
        /// </summary>
        public string BackupPath => ConfigPath + BackupSuffix;

        #region 键表
        // 键表集中定义已知键的顺序和布尔标记，供写回与缺键补齐使用。
        // 读写映射另见 ApplyValues、Capture，缺键默认值见 DefaultValue。
        private static readonly ConfigKey[] _keys =
        {
            new ConfigKey("Language", false),
            new ConfigKey("Volume", false),
            new ConfigKey("Format", false),
            new ConfigKey("Password", false),
            new ConfigKey("Zstd", true),
            new ConfigKey("GenerateSHA256", true),
            new ConfigKey("ChecksumAlgorithm", false),
            new ConfigKey("AutoSave", true),
            new ConfigKey("IsTopMost", true),
            // IsPortable 不再是受管配置项。启动时由 AppPaths 探测程序旁的 .config 目录，
            // 避免历史键值与实际使用的目录冲突。
            new ConfigKey("RuntimeMode", false),
            new ConfigKey("OutputPath", false),
            new ConfigKey("IsSolidMode", true),
            new ConfigKey("IsEncFileName", true),
            new ConfigKey("CompressionLevel", false),
            new ConfigKey("UnzipPassword", false),
            new ConfigKey("ErrorLevel", false),
            new ConfigKey("OperationMode", false),
            new ConfigKey("ThemeMode", false),
            new ConfigKey("ThemeColor", false)
        };

        private sealed class ConfigKey
        {
            public readonly string Name;

            // 布尔键在写出时按原生 true/false，而不是带引号的 "True"。
            public readonly bool IsBoolean;

            public ConfigKey(string name, bool isBoolean)
            {
                Name = name;
                IsBoolean = isBoolean;
            }
        }
        #endregion

        #region 配置加载与保存
        /// <summary>
        /// 读配置。缺失时尝试初建，损坏时优先恢复备份，无可用配置时回退默认值；
        /// 单个键解析失败只回落该键的默认值，不整份作废。
        /// </summary>
        public AppConfig Load()
        {
            TryLoad(out AppConfig config);
            return config;
        }

        // 返回值表示能否用这份配置自动写回。读取失败仍可启动；回滚写盘失败时
        // 仍按有效备份运行，但不能通过普通保存把损坏的主文件轮替进 .bak。
        internal bool TryLoad(out AppConfig config)
        {
            bool permitted = MigrationGate.TryEnterWrite();
            try
            {
                lock (_transactions)
                {
                    bool canSave = LoadSnapshot(out config, permitted);
                    // 即使不能自动回写或 VM 仍是默认值，也重新确认当前根的日志策略。
                    LogService.RefreshConfiguration();
                    return canSave;
                }
            }
            finally { if (permitted) MigrationGate.ExitWrite(); }
        }

        private bool LoadSnapshot(out AppConfig config, bool permitted)
        {
            config = new AppConfig();
            try
            {
                string path = ConfigPath;
                var values = LoadValues(path, out bool canSave, out string original, out _, permitted);
                if (values == null) return false;

                // 就地补齐旧版配置，写盘失败也不必重读，更不能丢掉已读到的有效值。
                bool changed = FillMissingKeys(values);
                ApplyValues(config, values);
                if (changed && canSave && !SaveDocument(path, BuildDocument(values), original))
                    Failure("fill"); // 有效快照仍可用，不能因补键未落盘而丢弃。
                if (canSave) _snapshots.Add(config, Capture(config));
                return canSave;
            }
            catch (Exception ex)
            {
                config = new AppConfig();
                return Failure("load", ex);
            }
        }

        private static Dictionary<string, string> Capture(AppConfig config)
        {
            var values = new Dictionary<string, string>(_keys.Length, StringComparer.OrdinalIgnoreCase);
            Set(values, "Language", config.Language);
            Set(values, "Volume", config.Volume);
            Set(values, "Format", ArchiveFormatMap.ToSwitchValue(config.Format));
            Set(values, "Password", config.Password);
            Set(values, "Zstd", config.Zstd.ToString());
            Set(values, "GenerateSHA256", config.GenerateSHA256.ToString());
            Set(values, "ChecksumAlgorithm", config.ChecksumAlgorithm);
            Set(values, "AutoSave", config.AutoSave.ToString());
            Set(values, "IsTopMost", config.IsTopMost.ToString());
            Set(values, "RuntimeMode", config.RuntimeMode.ToString());
            Set(values, "OutputPath", config.OutputPath ?? string.Empty);
            Set(values, "IsSolidMode", config.IsSolidMode.ToString());
            Set(values, "IsEncFileName", config.IsEncFileName.ToString());
            Set(values, "CompressionLevel", config.CompressionLevel.ToString());
            Set(values, "UnzipPassword", config.UnzipPassword);
            Set(values, "ErrorLevel", config.ErrorLevel.ToString());
            Set(values, "OperationMode", config.OperationMode.ToString());
            Set(values, "ThemeMode", config.ThemeMode);
            Set(values, "ThemeColor", config.ThemeColor);
            return values;
        }

        public bool Save(AppConfig config) => SaveChanges(config, null);

        // 界面每次新建快照，显式传上次读入或成功提交的设置；普通 Save 沿用对象基准。
        internal bool SaveChanges(AppConfig config, AppConfig previous)
        {
            if (config == null) return Failure("save-input");
            long revision = Interlocked.Read(ref _revision);
            if (!MigrationGate.TryEnterWrite()) return Failure("write-gate");
            try
            {
                lock (_transactions)
                {
                    Dictionary<string, string> baseline;
                    if (previous != null) baseline = Capture(previous);
                    else _snapshots.TryGetValue(config, out baseline);
                    // 全新对象没有可比较的基准，保留整份保存语义，但排队期间有提交就拒绝盲写。
                    if (baseline == null && revision != _revision) return Failure("save-conflict");

                    string path = ConfigPath;
                    var values = LoadValues(path, out bool canSave, out string original, out bool initialized);
                    if (values == null || !canSave) return false;
                    // 本次首建的默认文件不是别人的更新，仍应保存整份设置。已有文档按
                    // 读侧口径比较：未编辑且磁盘有效值已变化的键让给新一代，其他键照常规范化。
                    Dictionary<string, string> current = null;
                    if (baseline != null && !initialized)
                    {
                        var disk = new AppConfig();
                        ApplyValues(disk, values);
                        current = Capture(disk);
                    }
                    var settings = Capture(config);
                    foreach (var pair in settings)
                    {
                        if (current != null && pair.Value == baseline[pair.Key] && pair.Value != current[pair.Key])
                            continue;
                        Set(values, pair.Key, pair.Value);
                    }
                    if (!SaveDocument(path, BuildDocument(values), original)) return false;
                    if (previous == null)
                    {
                        _snapshots.Remove(config);
                        _snapshots.Add(config, settings);
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                return Failure("save", ex);
            }
            finally { MigrationGate.ExitWrite(); }
        }

        /// <summary>指定更新一个键，保存时按统一规则重建配置文档。</summary>
        public bool Update(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key)) return Failure("update-input");
            if (!MigrationGate.TryEnterWrite()) return Failure("write-gate");
            try
            {
                lock (_transactions)
                {
                    string path = ConfigPath;
                    var values = LoadValues(path, out bool canSave, out string original, out _);
                    if (values == null || !canSave) return false;

                    Set(values, key, value);
                    return SaveDocument(path, BuildDocument(values), original);
                }
            }
            catch (Exception ex)
            {
                return Failure("update", ex);
            }
            finally { MigrationGate.ExitWrite(); }
        }
        #endregion

        #region 配置文档读写
        // 只记录固定阶段、类型和 HRESULT。异常正文可能包含路径、原配置或用户输入。
        private static bool Failure(string stage, Exception error = null)
        {
            string reason = error == null ? string.Empty : $" {error.GetType().Name} (0x{error.HResult:X8})";
            string message = "Config failure: " + stage + reason;
            new LogService().WriteLog(message, LogService.ErrorLevel.Error);
            return false;
        }

        private static Dictionary<string, string> LoadValues(string path, out bool canSave,
            out string original, out bool initialized, bool permitted = true)
        {
            initialized = false;
            original = null;
            canSave = false;
            string stage = "primary-read";
            try
            {
                using (var source = OpenIfPresent(path))
                {
                    if (source == null)
                    {
                        if (!permitted || !CreateDefaultConfig(path, out string defaults))
                        {
                            Failure(permitted ? "default" : "default-gate");
                            return null;
                        }
                        using (var created = OpenIfPresent(path))
                        {
                            var initial = ReadValues(created, out original);
                            canSave = initial != null && string.Equals(original, defaults, StringComparison.Ordinal);
                            initialized = canSave;
                            if (!canSave) Failure("default-read");
                            return initial;
                        }
                    }

                    var parsed = ReadValues(source, out original);
                    if (parsed != null)
                    {
                        canSave = permitted;
                        if (!permitted) Failure("load-gate");
                        return parsed;
                    }

                    // 在读备份、取写闸、核身份和复制期间保留损坏主件的同一只读句柄。
                    // 备份被独占等 I/O 失败时，连留证也不开始。
                    stage = "backup-read";
                    JsonConfig.Document recovered;
                    using (var backup = OpenIfPresent(path + BackupSuffix, allowReplace: false)) recovered = ReadValues(backup, out _);
                    bool fromBackup = recovered != null;
                    if (!fromBackup)
                    {
                        recovered = new JsonConfig.Document();
                        FillMissingKeys(recovered);
                    }

                    // 闸关闭仍可按有效备份启动，但不留证、不修复、不授权后续自动保存。
                    if (!permitted)
                    {
                        Failure("rollback-gate");
                        return fromBackup ? recovered : null;
                    }
                    stage = "rollback";
                    original = BuildDocument(recovered);
                    canSave = WriteRollback(path, source, original, out string evidence);
                    if (evidence != null && fromBackup)
                    {
                        string message = canSave
                            ? EnumText.GetErrorText("Log_ConfigRecoveredFromBackup",
                                "配置主文件损坏，已用备份 .bak 回滚覆盖；损坏的原文件已留证为 {0}。", evidence)
                            : EnumText.GetErrorText("Log_ConfigRollbackFailed",
                                "备份可用但回滚写盘失败，本次按备份内容运行；损坏的原文件已留证为 {0}。", evidence);
                        new LogService().WriteLog(message, canSave ? LogService.ErrorLevel.Warning : LogService.ErrorLevel.Error);
                    }
                    else if (canSave)
                    {
                        string result = fromBackup ? "配置主文件损坏，已用备份回滚。" : "配置主文件与备份均不可用，已重建默认配置。";
                        new LogService().WriteLog(result + (evidence == null ? "留证失败。" : "原文件已留证为 " + evidence),
                            LogService.ErrorLevel.Warning);
                    }
                    // 备份可用但发布失败时仍用备份启动，禁止自动把坏件轮替进 .bak。
                    return canSave || fromBackup ? recovered : null;
                }
            }
            catch (Exception ex)
            {
                canSave = false;
                Failure(stage, ex);
                return null;
            }
        }
        #endregion

        #region 损坏留证与回滚写入
        /// <summary>
        /// 把解析失败的原配置**复制**留证（`Auto7z.json.broken-{哈希令牌}`），返回证据文件名。
        ///
        /// 不静默覆盖：用户下次看到「设置全没了」时，至少还有一份原始文件可查。
        /// 留证失败不影响主流程 —— 重建配置比留下证据更重要（返回 null 表示没留成）。
        ///
        /// **后缀为什么用哈希令牌而不是时间戳。**
        ///
        /// 早先用 `DateTime.Now.ToString("yyyyMMdd-HHmmss")`，精度只到**秒**。
        /// 同一秒内连续两次损坏时，第二次算出的文件名与第一次相同，
        /// 当时的 `if (File.Exists(backup)) return backup;` 会让它**跳过留证** ——
        /// 第二份损坏内容就此丢失，而它恰恰可能是根因所在的那一份。
        /// 秒级精度在「配置反复被写坏」这种故障里完全不够用：程序启动一次就会
        /// 触发一次读写，两次启动间隔常常小于一秒。
        ///
        /// 现在复用 <see cref="FileSystemHelper.BuildHashToken"/> —— 也就是产物目录名
        /// 尾巴用的同一套算法：时间戳（`DateTime.UtcNow.Ticks`）+ 进程内自增序号
        /// 经 SHA-256，再取 16 位 base64url。Ticks 是 100 纳秒刻度，
        /// 自增序号可降低同进程内重名的概率；留证文件仍须独占新建，不能覆盖同名文件。
        ///
        /// 复用而非另写一份的理由：那个算法带着三条不变量（不产出 `_`、
        /// base64url 映射、定长补齐），各写一份必然漂移。
        /// </summary>
        private static string PreserveBrokenConfig(string path, string root, FileStream source)
        {
            try
            {
                string evidence = path + BrokenSuffix + FileSystemHelper.BuildHashToken();
                source.Position = 0;
                using (CreateNewFile(evidence, root, output => source.CopyTo(output)))
                    return Path.GetFileName(evidence);
            }
            catch (Exception ex)
            {
                Failure("evidence", ex);
                return null;
            }
        }

        private static bool WriteRollback(string path, FileStream source,
            string content, out string evidence)
        {
            evidence = null;
            if (!MigrationGate.TryEnterWrite()) return Failure("rollback-gate");
            try
            {
                string root = AppPaths.DataDirectory;
                CheckConfigPath(path, root);
                using (DataFileGuard.PinDirectory(root, Path.GetDirectoryName(path)))
                using (var original = DataFileGuard.PinFile(path, root, source.SafeFileHandle))
                {
                    evidence = PreserveBrokenConfig(path, root, source);
                    // 原流共享删除但不共享写；保留到 Replace 完成，不让同一对象在留证后被改写。
                    Publish(path, root, content, original, rollback: true);
                    return true;
                }
            }
            catch (Exception ex)
            {
                return Failure("rollback", ex);
            }
            finally { MigrationGate.ExitWrite(); }
        }
        #endregion

        #region 文档构建与原子写入
        // 把键值表按固定键序写成 JSON 文本；不在键表里的扩展键排到最后并保持相对顺序。
        private static string BuildDocument(Dictionary<string, string> values)
        {
            var entries = new List<KeyValuePair<string, string>>(_keys.Length + 8);
            var isBoolean = new List<bool>(_keys.Length + 8);

            foreach (var key in _keys)
            {
                // 缺键按默认值写出：调用方可能只填了部分键。
                string value = values.TryGetValue(key.Name, out string existing) ? existing : DefaultValue(key.Name);

                // **布尔键解析失败时写默认值，而不是让写侧落 false。**（D2-218）
                //
                // `JsonConfig.BuildWithExtensions` 对布尔键的写法是
                // `bool.TryParse(value, out flag) && flag ? "true" : "false"` ——
                // 解析失败就落 `false`。而读侧 `ParseBool` 的口径恰好相反：
                // 「布尔解析失败时保持默认值而不是当作 false，否则拼错的 true 会静默改掉行为」。
                //
                // 两侧口径相反的后果：手改的配置 `"Zstd": "yes"` 在内存里按默认值
                // `true` 生效（读侧），而任何一次经 `BuildDocument` 的写盘
                // （`Load` 的缺键补齐、`Update` 改别的键）都会把它写成 `false` ——
                // **下一次启动读到的就是 false**，用户的行为被静默改掉。
                //
                // 这里在进 `JsonConfig.BuildWithExtensions` 之前先按读侧口径归一，两侧就一致了。
                if (key.IsBoolean && !bool.TryParse((value ?? string.Empty).Trim(), out _))
                {
                    value = DefaultValue(key.Name);
                }

                // 缺键补齐、单键更新和备份恢复也经过这里，写出的主题值与读取时使用同一规则。
                if (key.Name == "ThemeMode") value = AppConfig.NormalizeThemeMode(value);
                if (key.Name == "ThemeColor") value = AppConfig.NormalizeThemeColor(value);

                entries.Add(new KeyValuePair<string, string>(key.Name, value));
                isBoolean.Add(key.IsBoolean);
            }

            foreach (var pair in values)
            {
                if (IsKnownKey(pair.Key)) continue;
                entries.Add(pair);
                isBoolean.Add(false);
            }

            return JsonConfig.BuildWithExtensions(entries, isBoolean, _keys.Length, values as JsonConfig.Document);
        }

        // 迁移前取得的旧路径即使恰好是新根的子目录，也不是新根对应的配置。
        private static void CheckConfigPath(string path, string root)
        {
            string expected = Path.Combine(root, AppPaths.ConfigFileName);
            if (!string.Equals(Path.GetFullPath(expected), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
                || !FileSystemHelper.IsWithinFilesystemBoundary(path, root))
                throw new UnauthorizedAccessException();
        }

        // 初建没有旧一代；即使别的写者抢先创建，也只能 Move，绝不轮替其新件。
        private static bool WriteConfigAtomically(string configPath, string content)
        {
            return SaveDocument(configPath, content, null);
        }

        // 普通写入只允许替换刚才解析过的有效一代；内容相同不轮替。
        private static bool SaveDocument(string configPath, string content, string expected)
        {
            if (!MigrationGate.TryEnterWrite()) return Failure("write-gate");
            string stage = "write-boundary";
            try
            {
                string root = AppPaths.DataDirectory;
                CheckConfigPath(configPath, root);
                using (DataFileGuard.PinDirectory(root, Path.GetDirectoryName(configPath)))
                {
                    stage = "write-read";
                    using (var current = OpenIfPresent(configPath))
                    {
                        if (current != null)
                        {
                            string existing = JsonConfig.ReadText(current);
                            if (string.Equals(existing, content, StringComparison.Ordinal)) return true;
                            if (JsonConfig.Parse(existing) == null) return Failure("write-invalid");
                            if (!string.Equals(existing, expected, StringComparison.Ordinal)) return Failure("write-conflict");
                        }
                        else if (expected != null) return Failure("write-conflict");

                        stage = "publish";
                        using (var original = current == null ? null : DataFileGuard.PinFile(configPath, root, current.SafeFileHandle))
                            Publish(configPath, root, content, original, rollback: false);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                return Failure(stage, ex);
            }
            finally { MigrationGate.ExitWrite(); }
        }

        // CreateNew 失败绝不打开或删除同名文件。写入始终通过新建句柄；另持零访问句柄
        // 防止关闭写流后文件 ID 被复用，供发布和失败清理时与路径对象核对。
        private static SafeFileHandle CreateNewFile(string path, string root, Action<FileStream> write)
        {
            DataFileGuard.CheckPath(path, root);
            SafeFileHandle created = null;
            try
            {
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = DataFileGuard.PinFile(path, root, output.SafeFileHandle);
                    write(output);
                    output.Flush();
                    DataFileGuard.CheckFile(path, root, created);
                }
                return created;
            }
            catch
            {
                using (created)
                    if (created != null) CleanupUnpublished(path, root, created);
                throw;
            }
        }

        private static void CleanupUnpublished(string path, string root, SafeFileHandle created)
        {
            try { DataFileGuard.DeleteUnpublished(path, root, created); }
            catch (Exception ex)
            {
                Failure("cleanup", ex);
            }
        }

        private static void Publish(string path, string root, string content, SafeFileHandle original, bool rollback)
        {
            string temp = path + (rollback ? RollbackSuffix : TempSuffix) + Process.GetCurrentProcess().Id
                + "." + Interlocked.Increment(ref _tempSequence);
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(content);
            using (var created = CreateNewFile(temp, root, output => output.Write(bytes, 0, bytes.Length)))
            {
                try
                {
                    string backup = rollback ? null : path + BackupSuffix;
                    DataFileGuard.CheckPath(path, root);
                    if (original != null)
                    {
                        if (backup != null) DataFileGuard.CheckPath(backup, root);
                        DataFileGuard.CheckFile(path, root, original);
                    }
                    DataFileGuard.CheckFile(temp, root, created);
                    if (original == null) File.Move(temp, path);
                    else File.Replace(temp, path, backup, ignoreMetadataErrors: true);
                    Interlocked.Increment(ref _revision);
                }
                catch
                {
                    CleanupUnpublished(temp, root, created);
                    throw;
                }
            }
        }
        #endregion

        #region 键值应用与容错
        // 操作模式（自动 / 压缩 / 解压）与运行模式、压缩等级不同：它**不在这里解析**。
        //
        // 这份映射本来在本类里另写过一份（认枚举名 + 小写 + 中文），而命令行侧
        // `ShellCommandService.ParseOperationMode` 也有一份（只认开关）。两份的输入域
        // 不同却表达同一份知识，加一种写法就得记得改两处 —— 典型的耦合回潮，
        // 已由 archcheck 的 A3 规则钉住。
        //
        // 现在统一从 `ShellCommandService.ParseOperationMode` 取（它是超集，
        // 同时认开关、枚举名、小写与中英文），本类不再持有第二份实现。
        // 该方法的兜底方向是 Auto，与这里的默认值 "Auto" 一致。

        // 把键值表灌进 AppConfig，逐键做校验与回落。
        private static void ApplyValues(AppConfig config, Dictionary<string, string> values)
        {
            config.Language = GetValue(values, "Language", LanguageService.FallbackLanguage, LanguageService.GetSupportedLanguages());
            // 缺键仍用默认大小；用户主动清空表示不分卷，重启后也应保留。
            config.Volume = GetValue(values, "Volume", "2000", null, preserveWhitespace: true).Trim();
            config.Format = ParseFormat(GetValue(values, "Format", "7z", null));
            config.Password = GetValue(values, "Password", string.Empty, null, preserveWhitespace: true);
            config.Zstd = ParseBool(values, "Zstd", true);
            config.GenerateSHA256 = ParseBool(values, "GenerateSHA256", true);
            config.ChecksumAlgorithm = ParseChecksumAlgorithm(GetValue(values, "ChecksumAlgorithm", HashAlgorithms.Default.Id, null));
            config.AutoSave = ParseBool(values, "AutoSave", true);
            config.IsTopMost = ParseBool(values, "IsTopMost", false);
            // 便携模式不在配置里读：旧文件即使残留 IsPortable 键也不会被采信，
            // 历史键仍可作为扩展项保留；启动时的模式由 AppPaths.DetectPortableFromDisk 判定。
            config.RuntimeMode = ParseRuntimeMode(GetValue(values, "RuntimeMode", "Balanced", null));
            config.OutputPath = GetValue(values, "OutputPath", string.Empty, null);
            config.IsSolidMode = ParseBool(values, "IsSolidMode", false);
            config.IsEncFileName = ParseBool(values, "IsEncFileName", false);
            config.CompressionLevel = ParseCompressionLevel(GetValue(values, "CompressionLevel", CompressionLevelPreset.Normal.ToString(), null));
            config.UnzipPassword = GetValue(values, "UnzipPassword", string.Empty, null, preserveWhitespace: true);
            config.ErrorLevel = ParseErrorLevel(GetValue(values, "ErrorLevel", "Warning", null));
            // 模式映射走全项目唯一入口，本类不再持有第二份实现（见上方说明）。
            config.OperationMode = ShellCommandService.ParseOperationMode(
                GetValue(values, "OperationMode", "Auto", null));
            config.ThemeMode = AppConfig.NormalizeThemeMode(GetValue(values, "ThemeMode", AppConfig.DefaultThemeMode, null));
            config.ThemeColor = AppConfig.NormalizeThemeColor(GetValue(values, "ThemeColor", AppConfig.DefaultThemeColor, null));
        }
        #endregion

        #region 节点写回
        private static void Set(Dictionary<string, string> values, string key, string value)
        {
            if (values is JsonConfig.Document document) document.Tokens.Remove(key);
            values[key] = value ?? string.Empty;
        }

        private static bool IsKnownKey(string key)
        {
            foreach (var candidate in _keys)
            {
                if (candidate.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
        #endregion

        #region 默认配置重建
        // 仅用于初建。损坏文件由 WriteRollback 恢复，避免覆盖已有备份。
        private static bool CreateDefaultConfig(string configPath, out string defaults)
        {
            var values = new Dictionary<string, string>(_keys.Length, StringComparer.OrdinalIgnoreCase);
            FillMissingKeys(values);

            // 与 SaveDocument 走同一个出口：临时名唯一（PID + 序号），且先过路径边界校验。
            defaults = BuildDocument(values);
            return WriteConfigAtomically(configPath, defaults);
        }
        #endregion
    }
}
