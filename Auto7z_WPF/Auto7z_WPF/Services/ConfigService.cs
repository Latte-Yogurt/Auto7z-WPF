using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 应用配置的读写入口。配置是标准 JSON：顶层一个对象，每个设置项对应一个键。
    /// 键序固定、缩进两格，用户可以手工编辑，任何现代 JSON 解析器都能读。
    /// </summary>
    public class ConfigService
    {
        // 临时文件名里的进程内自增序号：同一进程连续写配置时不会再撞到上一次的临时文件。
        private static long _tempSequence;

        // 配置相关文件名的后缀。集中一处，避免同一个字面量在五处各写一遍 ——
        // 改一处漏一处会让「备份文件叫 .bak、回滚却去找 .backup」这种错静默发生。
        //
        // 这些是**磁盘上的文件名契约**，不是给用户看的文本，因此不进语言词典：
        // 它们要跨语言保持一致（换界面语言不该让备份文件改名）。
        private const string BackupSuffix = ".bak";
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
        // 键表集中在一处：读取、写回、缺键补齐、默认值全部从这张表推导，
        // 四处各写一份默认值必然漏改一处而静默漂移。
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
            // IsPortable 不再是一个配置项：便携与否由 AppPaths 按「程序目录旁有没有数据目录」
            // 判定，写进配置只会制造「配置说在便携、目录却指向普通」这种自相矛盾的状态。
            new ConfigKey("RuntimeMode", false),
            new ConfigKey("OutputPath", false),
            new ConfigKey("IsSolidMode", true),
            new ConfigKey("IsEncFileName", true),
            new ConfigKey("CompressionLevel", false),
            new ConfigKey("UnzipPassword", false),
            new ConfigKey("ErrorLevel", false),
            new ConfigKey("OperationMode", false)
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
        /// 读配置。文件缺失或损坏时落一份默认文件并返回默认值；
        /// 单个键解析失败只回落该键的默认值，不整份作废。
        /// </summary>
        public AppConfig Load()
        {
            var config = new AppConfig();

            // 读取失败不抛给调用方：程序必须始终能启动。
            try
            {
                var values = LoadValues();
                if (values == null) return config;

                // 缺键补齐：读回来的键数少于键表就说明文件是旧版或手改少了，
                // 补一份完整的写回，保证磁盘与代码一致。
                // 不再做废弃键清理：历史键（ScreenWidth/IsPortable 等）对程序没有任何影响，
                // 保留它们既不读也不写，还能让用户看到旧文件的原貌。
                if (HasMissingKeys(values))
                {
                    SaveDocument(BuildDocument(values));
                    values = LoadValues();
                    if (values == null) return config;
                }

                ApplyValues(config, values);
            }
            catch (Exception ex)
            {
                // 读取失败保持默认值；但必须留痕 —— 早先这里是静默 catch，
                // 「设置全没了」在日志里查不到任何原因（只能靠猜）。
                new LogService().WriteLog(
                    "加载配置时发生意外异常，本次以默认配置运行：" + ex.GetType().Name + ": " + ex.Message,
                    LogService.ErrorLevel.Warning);
            }

            return config;
        }

        public bool Save(AppConfig config)
        {
            if (config == null) return false;

            try
            {
                // 以现有文件为基底再覆盖已知键：用户手工加的扩展键得以保留。
                var values = LoadValues() ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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

                return SaveDocument(BuildDocument(values));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>只改单个键，其余内容原样保留。</summary>
        public bool Update(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;

            try
            {
                var values = LoadValues();
                if (values == null) return false;

                Set(values, key, value);
                return SaveDocument(BuildDocument(values));
            }
            catch (Exception)
            {
                return false;
            }
        }
        #endregion

        #region 配置文档读写
        // 读完整份配置为键值表；文件不存在时先落默认文件，损坏时重建。
        private Dictionary<string, string> LoadValues()
        {
            if (!File.Exists(ConfigPath))
            {
                if (!CreateDefaultConfig(ConfigPath)) return null;
            }

            string text;
            try
            {
                text = File.ReadAllText(ConfigPath, new System.Text.UTF8Encoding(false));
            }
            catch (IOException)
            {
                // **读不出来 ≠ 文件损坏。**
                //
                // IOException 覆盖的是「文件被独占 / 共享冲突 / 网络盘瞬时不可用」，
                // 与「内容解析不了」是两回事。早先这一支与解析失败同路处理，
                // 会走到下面的 forceOverwrite: true —— 于是用户全部设置
                // （语言、输出目录、密码、格式）被**静默**重置为默认值并落盘。
                //
                // 现在：保留磁盘文件、本次用内存默认值（调用方拿到 null 就返回默认配置），
                // 下次启动再读一次即可恢复。绝不覆盖用户数据。
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }

            var parsed = JsonConfig.Parse(text);
            if (parsed != null) return parsed;

            // —— 主配置解析失败：先留证，再用 .bak 回滚，最后才考虑重建 ——
            //
            // **这个顺序的每一段都不能换位**，原因见下。
            var recovered = TryLoadBackup();

            // 第一步：把损坏内容复制留证（`Auto7z.json.broken-{时间戳}`）。
            //
            // 必须是**复制**而不是移动：移动会让主文件短暂不存在，
            // 后续写盘就会走「目标不存在」的分支，把恢复动作变成一次普通新建 ——
            // 那条路径不碰 `.bak`，看起来更安全，实则让「主文件消失」这个
            // 中间状态暴露在崩溃窗口里（此刻断电，用户既没有主文件也没有证据）。
            //
            // 复制则让主文件始终在位，整个恢复过程任何时刻断电都至少有一份可读文件。
            string evidence = PreserveBrokenConfig();

            // 第二步：.bak 可用就用它**原地回滚**覆盖主文件。
            if (recovered != null)
            {
                // **这一步绝对不能走 SaveDocument。**
                //
                // SaveDocument → File.Replace(temp, config, config + ".bak")
                // 会把「当前主文件」（此时是那份损坏内容）挪去 `.bak` ——
                // 于是唯一一份完好备份被坏内容顶掉，用户设置彻底没救。
                //
                // 回滚的语义是「把 .bak 的内容写回主文件」，`.bak` 本身应当**原样保留**：
                // 它仍是上一代配置，下一次正常保存时才会被自然轮替。
                // 所以这里直接覆盖写主文件，绕开所有会轮替 `.bak` 的路径。
                if (WriteRollback(ConfigPath, recovered))
                {
                    new LogService().WriteLog(
                        EnumText.GetErrorText("Log_ConfigRecoveredFromBackup",
                            "配置主文件损坏，已用备份 .bak 回滚覆盖；"
                            + "损坏的原文件已留证为 {0}。",
                            evidence ?? "(留证失败)"),
                        LogService.ErrorLevel.Warning);
                }
                else
                {
                    new LogService().WriteLog(
                        EnumText.GetErrorText("Log_ConfigRollbackFailed",
                            "配置主文件损坏，备份 .bak 可用但回滚写盘失败；"
                            + "本次已按 .bak 内容在内存中运行，损坏的原文件已留证为 {0}。",
                            evidence ?? "(留证失败)"),
                        LogService.ErrorLevel.Warning);
                }
                return recovered;
            }

            // 第三步：没有可用备份，只能重建默认值。
            //
            // 主文件此刻仍在（第一步是复制不是移动），`forceOverwrite: true`
            // 会让它被默认配置覆盖 —— 而证据已经在第一步存好了。
            if (!CreateDefaultConfig(ConfigPath, forceOverwrite: true)) return null;

            // 主文件与 .bak 都不可用时才会走到这里。重建默认值是数据重置，必须留痕：
            // 早先这条路径一行日志都不写，用户看到「设置被重置」却查不到原因。
            new LogService().WriteLog(
                "配置主文件与备份 .bak 均不可用，已重建默认配置；损坏的原文件已留证为 "
                + (evidence ?? "(留证失败)"),
                LogService.ErrorLevel.Warning);

            try
            {
                return JsonConfig.Parse(File.ReadAllText(ConfigPath, new System.Text.UTF8Encoding(false)));
            }
            catch (Exception ex)
            {
                new LogService().WriteLog(
                    "重建默认配置后仍无法读回，本次以默认配置运行：" + ex.Message,
                    LogService.ErrorLevel.Warning);
                return null;
            }
        }

        #endregion
        #region 配置内容比对与备份读取
        /// <summary>
        /// 磁盘上的配置内容是否与 <paramref name="content"/> 逐字节相同。
        ///
        /// 比较的是**最终要落盘的文本**（UTF-8 无 BOM），与 <see cref="JsonConfig.WriteFile"/>
        /// 的写法一致，因此「相同」就等于「写下去什么都不会变」。
        ///
        /// 读不出来时返回 false（宁可多写一次，也不要因为读失败而跳过保存）。
        /// </summary>
        private static bool ContentEquals(string path, string content)
        {
            try
            {
                string existing = File.ReadAllText(path, new System.Text.UTF8Encoding(false));
                return string.Equals(existing, content, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 读上一代配置（`Auto7z.json.bak`）。不可用时返回 null，绝不抛。
        ///
        /// 与 <see cref="TaskStateService"/> 的 `LoadState()` 第二级回退同构：
        /// 文件不存在 / 读不出来 / 解析失败，三种情形一律返回 null。
        ///
        /// **只读，不删除。** 回退成功后 `.bak` 保持原样，
        /// 它会在下一次真正的内容变更时被正常轮替掉。
        /// </summary>
        private Dictionary<string, string> TryLoadBackup()
        {
            try
            {
                if (!File.Exists(BackupPath)) return null;

                string text = File.ReadAllText(BackupPath, new System.Text.UTF8Encoding(false));
                return JsonConfig.Parse(text);
            }
            catch
            {
                // 备份也读不出来：交给调用方走重建。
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
        /// 下面那句 `if (File.Exists(backup)) return backup;` 会让它**跳过留证** ——
        /// 第二份损坏内容就此丢失，而它恰恰可能是根因所在的那一份。
        /// 秒级精度在「配置反复被写坏」这种故障里完全不够用：程序启动一次就会
        /// 触发一次读写，两次启动间隔常常小于一秒。
        ///
        /// 现在复用 <see cref="FileSystemHelper.BuildHashToken"/> —— 也就是产物目录名
        /// 尾巴用的同一套算法：时间戳（`DateTime.UtcNow.Ticks`）+ 进程内自增序号
        /// 经 SHA-256，再取 16 位 base64url。Ticks 是 100 纳秒刻度，
        /// 加上自增序号后同一进程内**保证唯一**，跨进程也有 95.6 bit 的碰撞余量。
        ///
        /// 复用而非另写一份的理由：那个算法带着三条不变量（不产出 `_`、
        /// base64url 映射、定长补齐），各写一份必然漂移。
        /// </summary>
        private string PreserveBrokenConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return null;

                string backup = ConfigPath + BrokenSuffix + FileSystemHelper.BuildHashToken();

                // 逐字节复制：证据必须是**原始损坏内容**，不能经过任何解析/重写。
                // overwrite: false —— 哈希令牌理论上不会撞，但真撞了也宁可报错
                // 而不是悄悄覆盖掉前一份证据。
                File.Copy(ConfigPath, backup, overwrite: false);
                return backup;
            }
            catch
            {
                // 留证失败不阻断主流程：程序必须能启动。
                return null;
            }
        }

        /// <summary>
        /// 用备份内容**原地回滚**覆盖主配置，且不触碰 `.bak`。
        ///
        /// 与 <see cref="SaveDocument"/> 的区别只有一点，但它是决定性的：
        /// 这里不传 `File.Replace` 的备份参数，因此当前主文件（损坏内容）
        /// 被直接覆盖丢弃 —— 它已经在 <see cref="PreserveBrokenConfig"/> 里存过证了。
        ///
        /// 而 `SaveDocument` 会把当前主文件挪去 `.bak`，
        /// 把唯一一份完好备份换成坏内容，用户设置就彻底没救了。
        ///
        /// 写法上仍走「临时文件 + 原子替换」：先写同目录临时文件，
        /// 再用 `File.Replace` 的两参数重载（不产生备份）原子换上去。
        /// 两参数重载同样保证「要么全新、要么全旧」，不会留下半截文件。
        /// </summary>
        private bool WriteRollback(string configPath, Dictionary<string, string> values)
        {
            if (!MigrationGate.TryEnterWrite()) return false;

            try
            {
                string allowedRoot = AppPaths.DataDirectory;
                if (!FileSystemHelper.IsWithinFilesystemBoundary(configPath, allowedRoot))
                {
                    return false;
                }

                string tempPath = configPath + RollbackSuffix + Process.GetCurrentProcess().Id
                    + "." + Interlocked.Increment(ref _tempSequence);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                    JsonConfig.WriteFile(tempPath, BuildDocument(values), allowedRoot);

                    // 两参数重载：destinationBackupFileName 为 null → 不产生/不轮替 .bak。
                    if (File.Exists(configPath))
                    {
                        File.Replace(tempPath, configPath, null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tempPath, configPath);
                    }

                    return true;
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 有意忽略：临时文件删不掉不影响回滚结果 */ }
                    return false;
                }
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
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
                // `JsonConfig.Build` 对布尔键的写法是
                // `bool.TryParse(value, out flag) && flag ? "true" : "false"` ——
                // 解析失败就落 `false`。而读侧 `ParseBool` 的口径恰好相反：
                // 「布尔解析失败时保持默认值而不是当作 false，否则拼错的 true 会静默改掉行为」。
                //
                // 两侧口径相反的后果：手改的配置 `"Zstd": "yes"` 在内存里按默认值
                // `true` 生效（读侧），而任何一次经 `BuildDocument` 的写盘
                // （`Load` 的缺键补齐、`Update` 改别的键）都会把它写成 `false` ——
                // **下一次启动读到的就是 false**，用户的行为被静默改掉。
                //
                // 这里在进 `JsonConfig.Build` 之前先按读侧口径归一，两侧就一致了。
                if (key.IsBoolean && !bool.TryParse((value ?? string.Empty).Trim(), out _))
                {
                    value = DefaultValue(key.Name);
                }

                entries.Add(new KeyValuePair<string, string>(key.Name, value));
                isBoolean.Add(key.IsBoolean);
            }

            foreach (var pair in values)
            {
                if (IsKnownKey(pair.Key)) continue;
                entries.Add(pair);
                isBoolean.Add(false);
            }

            return JsonConfig.Build(entries, isBoolean);
        }

        // 先写临时文件再原子替换：写到一半崩溃不会留下半截 JSON。
        //
        // 临时名必须唯一（PID + 序号）：早先固定用 ConfigPath + ".tmp"，进程内唯一没有问题，
        // 但它同时踩到两个坑 —— 两个实例（单实例互斥体失效、或将来把保存移到后台线程）
        // 会互相覆盖对方的临时文件，其中一个 File.Replace 过去的就是另一个的半截内容。
        // 唯一名让「谁写的是谁的」不再需要靠外部保证。
        private bool SaveDocument(string content)
        {
            return WriteConfigAtomically(ConfigPath, content);
        }

        // 配置写盘的唯一出口：写入闸 + 边界校验 + 唯一临时名 + 原子替换。
        private static bool WriteConfigAtomically(string configPath, string content)
        {
            // **先取写入闸，再写配置**（BUG-01）。
            //
            // 配置文件是搬迁的对象之一。写进去的内容若落在「已复制、未删除」的窗口里，
            // 目标文件里就没有它，而源文件随后被删 —— 用户刚改的设置回到旧值。
            //
            // 早先这里判的是布尔量，判完到真正写盘之间搬迁可能已经开始；
            // 现在改成真的持锁，搬迁方必须等这次写入落盘才能开始复制。
            //
            // 返回 false 而不是静默成功：调用方（SaveConfig）会把它报成「保存失败」，
            // 用户能看到，而不是以为已经存好。搬迁完成后 ViewModel 会补一次保存。
            if (!MigrationGate.TryEnterWrite()) return false;

            try
            {
                // 边界校验：目标必须**实际**落在数据目录之内。
                //
                // 用 IsWithinFilesystemBoundary 而不是纯字符串的 IsUnderDirectory：
                // 数据目录本身可能是指向别处的重解析点（AUTO7Z_DATA_ROOT 指到联接上，
                // 或用户的 %LOCALAPPDATA%\Auto7z 被搬走并替换成 Junction）。
                // 那时「字符串在数据目录内」为真，而实际写入落在另一块磁盘上。
                // 配置写入是本程序最高频的落盘动作之一，值得多花几次属性查询。
                string allowedRoot = AppPaths.DataDirectory;
                if (!FileSystemHelper.IsWithinFilesystemBoundary(configPath, allowedRoot))
                {
                    return false;
                }

                string tempPath = configPath + TempSuffix + Process.GetCurrentProcess().Id
                    + "." + Interlocked.Increment(ref _tempSequence);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(configPath));

                    // **内容没变就不写。**
                    //
                    // 退出时的自动保存是最高频的一次写：用户什么都没改，
                    // 配置也会被原样写一遍。而 `File.Replace` 会把旧文件挪去 `.bak`，
                    // 于是 `.bak` 被刷成「和主文件逐字节相同」的副本 ——
                    // 上一份**真正不同**的配置就这样被一个空操作挤掉了。
                    //
                    // 这直接摧毁了 `.bak` 的恢复价值：主文件损坏时，
                    // 备份里躺着的正是那份损坏内容的前一代（也就是同样的坏内容）。
                    //
                    // 所以这里先比一次字节：相同就直接返回成功。
                    // 对调用方语义完全不变（配置已经是目标状态），
                    // 但不再产生无意义的写入、不再轮替掉有效备份、也不再刷 mtime。
                    if (File.Exists(configPath) && ContentEquals(configPath, content))
                    {
                        return true;
                    }

                    JsonConfig.WriteFile(tempPath, content, allowedRoot);

                    if (File.Exists(configPath))
                    {
                        // **必须留 .bak。**
                        //
                        // 第三个参数是「备份文件路径」，早先传的是 null —— 于是
                        // File.Replace 直接把旧配置丢掉：一份被写坏/被外力改坏的配置
                        // 没有任何回退点。配置里有语言、输出目录、密码、压缩格式，
                        // 覆盖即永久。
                        //
                        // 传 .bak 之后，Windows 会把旧文件原子改名成 .bak；
                        // 这样即使新内容有问题，用户与支持人员手上还有上一份。
                        File.Replace(tempPath, configPath, configPath + BackupSuffix, true);
                    }
                    else
                    {
                        File.Move(tempPath, configPath);
                    }

                    return true;
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 有意忽略：残留的临时文件删不掉不影响配置写入结果 */ }
                    return false;
                }
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
        }
        #endregion

        #region 键值应用与容错
        // 把键值表灌进 AppConfig，逐键做校验与回落。
        private static void ApplyValues(AppConfig config, Dictionary<string, string> values)
        {
            config.Language = GetValue(values, "Language", LanguageService.FallbackLanguage, LanguageService.GetSupportedLanguages());
            config.Volume = GetValue(values, "Volume", "2000", null);
            config.Format = ParseFormat(GetValue(values, "Format", "7z", null));
            config.Password = GetValue(values, "Password", string.Empty, null);
            config.Zstd = ParseBool(values, "Zstd", true);
            config.GenerateSHA256 = ParseBool(values, "GenerateSHA256", true);
            config.ChecksumAlgorithm = ParseChecksumAlgorithm(GetValue(values, "ChecksumAlgorithm", HashAlgorithms.Default.Id, null));
            config.AutoSave = ParseBool(values, "AutoSave", true);
            config.IsTopMost = ParseBool(values, "IsTopMost", false);
            // 便携模式不在配置里读：旧文件即使残留 IsPortable 键也不会被采信，
            // 该键既不读也不写（历史键对程序无影响，直接忽略），真正的事实来自 AppPaths.DetectPortableFromDisk。
            config.RuntimeMode = ParseRuntimeMode(GetValue(values, "RuntimeMode", "Balanced", null));
            config.OutputPath = GetValue(values, "OutputPath", string.Empty, null);
            config.IsSolidMode = ParseBool(values, "IsSolidMode", false);
            config.IsEncFileName = ParseBool(values, "IsEncFileName", false);
            config.CompressionLevel = ParseCompressionLevel(GetValue(values, "CompressionLevel", CompressionLevelPreset.Normal.ToString(), null));
            config.UnzipPassword = GetValue(values, "UnzipPassword", string.Empty, null);
            config.ErrorLevel = ParseErrorLevel(GetValue(values, "ErrorLevel", "Warning", null));
            // 模式映射走全项目唯一入口，本类不再持有第二份实现（见上方说明）。
            config.OperationMode = ShellCommandService.ParseOperationMode(
                GetValue(values, "OperationMode", "Auto", null));
        }

        // 取值统一做空值与白名单校验，非法内容回落到默认值，调用方不必再判空。
        private static string GetValue(Dictionary<string, string> values, string key, string defaultValue, string[] validValues)
        {
            string value = values.TryGetValue(key, out string raw) ? raw : null;
            if (string.IsNullOrWhiteSpace(value)) return defaultValue;

            value = value.Trim();

            if (validValues != null && !Array.Exists(validValues, v => v.Equals(value, StringComparison.OrdinalIgnoreCase)))
            {
                return defaultValue;
            }

            return value;
        }

        private static bool ParseBool(Dictionary<string, string> values, string key, bool defaultValue)
        {
            string value = values.TryGetValue(key, out string raw) ? raw : null;
            if (string.IsNullOrWhiteSpace(value)) return defaultValue;

            // 布尔解析失败时保持默认值而不是当作 false，否则拼错的 true 会静默改掉行为。
            if (bool.TryParse(value.Trim(), out bool result))
            {
                return result;
            }

            return defaultValue;
        }
        #endregion

        #region 格式与枚举解析
        // 无法识别的格式只记一条警告并继续按 7z 处理，配置异常不该阻断启动。
        private static ArchiveFormat ParseFormat(string text)
        {
            ArchiveFormat? parsed = ArchiveFormatMap.Parse(text);
            if (parsed.HasValue) return parsed.Value;

            new LogService().WriteLog(
                EnumText.GetErrorText("Log_UnknownFormat", "配置中的压缩格式无法识别，已按 7z 处理：{0}", text ?? string.Empty),
                LogService.ErrorLevel.Warning);

            return ArchiveFormat.SevenZip;
        }

        // 校验算法标识：认得出就用规范标识（sha256 / SHA-256 / sha2-256 都归到 sha256），
        // 认不出回落默认。规范化放在这里，配置里同一个算法就只有一种写法。
        private static string ParseChecksumAlgorithm(string text)
        {
            HashAlgorithmInfo info = HashAlgorithms.ByName(text ?? string.Empty);
            return info != null ? info.Id : HashAlgorithms.Default.Id;
        }

        private static LogService.ErrorLevel ParseErrorLevel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return LogService.ErrorLevel.Warning;

            switch (text.Trim().ToLowerInvariant())
            {
                case "info": return LogService.ErrorLevel.Info;
                case "warning": return LogService.ErrorLevel.Warning;
                case "error": return LogService.ErrorLevel.Error;
            }

            return LogService.ErrorLevel.Warning;
        }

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

        // 运行模式与压缩等级的文本先认枚举名（英文），再交给 EnumText 按当前语言反查，最后回落默认值。
        private static RuntimeModePreset ParseRuntimeMode(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return RuntimeModePreset.Balanced;

            switch (text.Trim())
            {
                case "低占用":
                case "低佔用":
                case "Low":
                    return RuntimeModePreset.Low;
                case "高性能":
                case "高效能":
                case "High":
                    return RuntimeModePreset.High;
                case "均衡":
                case "Balanced":
                    return RuntimeModePreset.Balanced;
            }

            return EnumText.ParseRuntimeMode(text);
        }

        private static CompressionLevelPreset ParseCompressionLevel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return CompressionLevelPreset.Normal;

            switch (text.Trim())
            {
                case "存储":
                case "存儲":
                case "Store":
                    return CompressionLevelPreset.Store;
                case "极限":
                case "極限":
                case "Ultra":
                    return CompressionLevelPreset.Ultra;
                case "标准":
                case "標準":
                case "Normal":
                    return CompressionLevelPreset.Normal;
            }

            return EnumText.ParseCompressionLevel(text);
        }
        #endregion

        #region 节点写回
        private static void Set(Dictionary<string, string> values, string key, string value)
        {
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

        private static bool HasMissingKeys(Dictionary<string, string> values)
        {
            foreach (var key in _keys)
            {
                if (!values.ContainsKey(key.Name)) return true;
            }

            return false;
        }
        #endregion

        #region 默认配置重建
        private static string DefaultValue(string key)
        {
            switch (key)
            {
                case "Language": return LanguageService.ResolveSystemLanguage();
                case "Volume": return "2000";
                case "Format": return "7z";
                case "Password": return string.Empty;
                case "Zstd": return bool.TrueString;
                case "GenerateSHA256": return bool.TrueString;
                case "ChecksumAlgorithm": return HashAlgorithms.Default.Id;
                case "AutoSave": return bool.TrueString;
                case "IsTopMost": return bool.FalseString;
                case "RuntimeMode": return RuntimeModePreset.Balanced.ToString();
                case "OutputPath": return string.Empty;
                case "IsSolidMode": return bool.FalseString;
                case "IsEncFileName": return bool.FalseString;
                case "CompressionLevel": return CompressionLevelPreset.Normal.ToString();
                case "UnzipPassword": return string.Empty;
                case "ErrorLevel": return "Warning";
                case "OperationMode": return OperationMode.Auto.ToString();
                default: return string.Empty;
            }
        }

        // 重建用于文件缺失与文件损坏两种情况；损坏时必须覆盖写入，否则修不好的旧文件会一直被读到。
        private static bool CreateDefaultConfig(string configPath, bool forceOverwrite = false)
        {
            if (File.Exists(configPath) && !forceOverwrite) return true;

            var values = new Dictionary<string, string>(_keys.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var key in _keys)
            {
                values[key.Name] = DefaultValue(key.Name);
            }

            // 与 SaveDocument 走同一个出口：临时名唯一（PID + 序号），且先过路径边界校验。
            return WriteConfigAtomically(configPath, BuildDocument(values));
        }
        #endregion
    }
}
