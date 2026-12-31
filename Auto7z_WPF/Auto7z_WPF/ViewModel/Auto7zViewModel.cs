using System;
using System.Threading;
using System.Windows.Input;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel : WindowChromeViewModel
    {
        #region 状态字段与构造
        private readonly ConfigService _configService;
        private bool _hasConfigSnapshot;
        private readonly SevenZipService _sevenZipService;
        private readonly MessageService _messageService;
        private readonly LogService _logService;
        private readonly LanguageService _languageService;

        private string _fullTitle;
        private string _copyRightText;
        private bool _isModePanelVisible;
        private bool _isEggMode;
        private int _eggClickCount;
        private OperationMode _currentOperationMode = OperationMode.Auto;
        private string _mainText = string.Empty;
        private bool _isBusy;

        private string _volume = "2000";
        private ArchiveFormat _format = ArchiveFormat.SevenZip;
        private string _password = string.Empty;
        private bool _zstd = true;
        private bool _autoSave = true;
        private bool _generateSHA256 = true;

        // 校验文件用的算法。存的是算法目录里的标识（sha256、sha3-256、blake3 …），
        // 而不是枚举：算法目录是数据驱动的，加一个算法不该改配置契约。
        //
        // 初值取 HashAlgorithms.Default.Id，不写死字符串：默认算法只在 HashAlgorithms 定义一次。
        private string _checksumAlgorithmId = HashAlgorithms.Default.Id;

        private bool _isTopMost;
        private RuntimeModePreset _runtimeMode = RuntimeModePreset.Balanced;
        private string _outputPath = string.Empty;
        private string _currentLanguage = LanguageService.FallbackLanguage;
        private string _themeMode = AppConfig.DefaultThemeMode;
        private string _themeColor = AppConfig.DefaultThemeColor;
        private LogService.ErrorLevel _errorLevel = LogService.ErrorLevel.Warning;

        private int _lastConsolePercent = -1;

        /// <summary>
        /// 本次任务是否已经往控制台写过「准备中…」。
        ///
        /// 与 <see cref="_lastConsolePercent"/> 分开：准备阶段没有有意义的百分比
        /// （恒为 0），塞进那套去重逻辑里会被后续真正的 0% 顶掉或顶掉它。
        /// 每进入一次 7-Zip 进度就复位，使同一批里的下一项还能再报一次。
        /// </summary>
        private bool _consolePreparingWritten;

        private bool _awaitingPassword;

        private bool _isPortable;

        private bool _isSolidMode;
        private bool _isEncFileName;
        private CompressionLevelPreset _compressionLevel = CompressionLevelPreset.Normal;

        private string _unzipPassword = string.Empty;

        private PendingFileBatch _pendingBatch = new PendingFileBatch(null);
        private CancellationTokenSource _cancellation;

        // 批量解压时外层进度条已到达的百分比：只前进不回退，免得每套归档都从 0% 重来。
        private int _batchReportedPercent;

        private ICommand _toggleModePanelCommand;

        private string _progressTextTemplate;
        private string _sha256ProgressTextTemplate;

        private string _consoleCompressTemplate;
        private string _consoleExtractTemplate;
        private string _consoleSHA256Template;

        private string _autoModeText;
        private string _zipModeText;
        private string _unzipModeText;

        private string _resultText = string.Empty;
        private bool _isResultFailed;
        private bool _isResultWarning;


        public Auto7zViewModel()
        {
            // 便携与否由 AppPaths 按磁盘事实决定，不读配置里的键：配置可能自相矛盾，
            // 而「数据目录在哪」只有一个答案。旧版本留下的 IsPortable 键既不读也不写，忽略即可。
            AppPaths.IsPortable = AppPaths.DetectPortableFromDisk();

            bool dataDirReady = AppPaths.EnsureDataDirectory();

            _configService = new ConfigService();
            _sevenZipService = new SevenZipService();
            _messageService = new MessageService();
            _logService = new LogService();
            if (!dataDirReady)
            {
                _logService.WriteLog(
                    "数据目录创建失败（可能只读、被占用或磁盘已满）：本次运行将无法持久化配置与日志，"
                    + "设置改动可能丢失；数据目录：" + AppPaths.DataDirectory,
                    LogService.ErrorLevel.Warning);
            }
            _languageService = new LanguageService();
            LanguageService.ObserveResources((s, e) => OnLanguageChanged());

            // 标题栏三个命令（关闭 / 最小化 / 关于）由基类 WindowChromeViewModel
            // 在自己的构造函数里建好 —— 这里不需要再做任何事。
            // 手工保存：只有主窗口绑了 Ctrl+S，其余窗口拿到同一个 ViewModel 也能执行，
            // 但它们不会显示这个快捷键 —— 命令本身不做「当前窗口」判断，判断留给 XAML。
            SaveConfigCommand = new RelayCommand<object>(_ => SaveConfigWithFeedback());

            EggClickCommand = new RelayCommand<object>(_ =>
            {
                if (IsEggMode) return;
                _eggClickCount++;
                if (_eggClickCount >= 7) IsEggMode = true;
            });

            SelectOperationModeCommand = new RelayCommand<string>(modeText =>
            {
                if (Enum.TryParse(modeText, out OperationMode mode) && Enum.IsDefined(typeof(OperationMode), mode))
                {
                    CurrentOperationMode = mode;
                    IsModePanelVisible = false;
                }
            });

            _autoModeText = EnumText.ToText(OperationMode.Auto);
            _zipModeText = EnumText.ToText(OperationMode.Zip);
            _unzipModeText = EnumText.ToText(OperationMode.UnZip);
            _mainText = _autoModeText;
            RefreshProgressTemplates();
        }

        private void RefreshProgressTemplates()
        {
            _progressTextTemplate = EnumText.GetResourceText("ProgressText", "7z: {0}%");
            _sha256ProgressTextTemplate = EnumText.GetResourceText("SHA256ProgressText", "Checksum: {0}%");
            _consoleCompressTemplate = EnumText.GetResourceText("Console_ProgressCompress", "7z processed...{0}%");
            _consoleExtractTemplate = EnumText.GetResourceText("Console_ProgressExtract", "7z processed...{0}%");
            _consoleSHA256Template = EnumText.GetResourceText("Console_ProgressSHA256", "Checksum: {0}%");
        }

        #endregion

        public event EventHandler OutputPathInvalidated;

        public event EventHandler TaskCompleted;
    }
}
