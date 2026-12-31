using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        #region 标题与模式文案
        public string FullTitle
        {
            get => _fullTitle;
            set => SetProperty(ref _fullTitle, value);
        }

        public string CopyRightText
        {
            get => _copyRightText;
            set => SetProperty(ref _copyRightText, value);
        }

        public string MainText
        {
            get => _mainText;
            set => SetProperty(ref _mainText, value);
        }

        public string GetDefaultModeText()
        {
            return GetCachedModeText(CurrentOperationMode);
        }

        private string GetCachedModeText(OperationMode mode)
        {
            switch (mode)
            {
                case OperationMode.Zip: return _zipModeText ?? EnumText.ToText(mode);
                case OperationMode.UnZip: return _unzipModeText ?? EnumText.ToText(mode);
                case OperationMode.Auto:
                default: return _autoModeText ?? EnumText.ToText(mode);
            }
        }

        private void OnLanguageChanged()
        {
            _autoModeText = EnumText.ToText(OperationMode.Auto);
            _zipModeText = EnumText.ToText(OperationMode.Zip);
            _unzipModeText = EnumText.ToText(OperationMode.UnZip);
            RefreshProgressTemplates();

            if (!IsBusy)
            {
                MainText = GetDefaultModeText();
            }

            RefreshTitle();
        }

        #endregion

        #region 压缩与运行参数属性

        public string Volume
        {
            get => _volume;
            set => SetProperty(ref _volume, value);
        }

        public ArchiveFormat Format
        {
            get => _format;
            set => SetProperty(ref _format, value);
        }

        public string Password
        {
            get => _password;
            set
            {
                if (SetProperty(ref _password, value))
                {
                    OnPropertyChanged(nameof(ZipPasswordInputText));
                }
            }
        }

        public bool Zstd
        {
            get => _zstd;
            set => SetProperty(ref _zstd, value);
        }

        public bool AutoSave
        {
            get => _autoSave;
            set => SetProperty(ref _autoSave, value);
        }

        public bool GenerateSHA256
        {
            get => _generateSHA256;
            set => SetProperty(ref _generateSHA256, value);
        }

        /// <summary>
        /// 校验算法标识。界面上是下拉框里的显示名，配置里存这个标识：
        /// 显示名会跟语言走，标识不会，所以配置契约必须落在标识上。
        /// </summary>
        public string ChecksumAlgorithmId
        {
            get => _checksumAlgorithmId;
            set
            {
                // 未知标识一律回落到默认算法：配置被手改成乱码时不该让校验功能失效。
                string normalized = HashAlgorithms.ById(value)?.Id ?? HashAlgorithms.Default.Id;
                if (normalized == _checksumAlgorithmId) return;

                if (SetProperty(ref _checksumAlgorithmId, normalized))
                {
                    OnPropertyChanged(nameof(ChecksumAlgorithm));
                }
            }
        }

        /// <summary>当前校验算法。取不到（标识非法）时退回默认算法，调用方不必判空。</summary>
        public HashAlgorithmInfo ChecksumAlgorithm
        {
            get => HashAlgorithms.ById(_checksumAlgorithmId) ?? HashAlgorithms.Default;
        }

        // 输入框与配置、压缩任务共享同一个值，避免两份密码在载入或编辑时失步。
        public string ZipPasswordInputText
        {
            get => Password;
            set => Password = value;
        }

        public bool IsTopMost
        {
            get => _isTopMost;
            set => SetProperty(ref _isTopMost, value);
        }

        public bool IsPortable
        {
            get => _isPortable;
            set
            {
                if (value == _isPortable) return;

                if (SetPortableMode(value)) return;

                OnPropertyChanged(nameof(IsPortable));
            }
        }

        public RuntimeModePreset RuntimeMode
        {
            get => _runtimeMode;
            set => SetProperty(ref _runtimeMode, value);
        }

        public string OutputPath
        {
            get => _outputPath;
            set => SetProperty(ref _outputPath, value);
        }

        public string CurrentLanguage
        {
            get => _currentLanguage;
            set => SetProperty(ref _currentLanguage, value);
        }

        internal string ThemeMode
        {
            get => _themeMode;
            set
            {
                string normalized = AppConfig.NormalizeThemeMode(value);
                if (SetProperty(ref _themeMode, normalized))
                {
                    _logService?.WriteLog(EnumText.GetErrorText("Log_ThemeModeChanged",
                        "主题模式已应用：{0}", normalized), LogService.ErrorLevel.Info);
                }
            }
        }

        internal string ThemeColor
        {
            get => _themeColor;
            set
            {
                string normalized = AppConfig.NormalizeThemeColor(value);
                if (SetProperty(ref _themeColor, normalized))
                {
                    _logService?.WriteLog(EnumText.GetErrorText("Log_ThemeColorChanged",
                        "主题颜色已应用：{0}", normalized), LogService.ErrorLevel.Info);
                }
            }
        }

        // 等级由配置加载统一确认；属性是否发生通知不影响进程门槛。
        public LogService.ErrorLevel ErrorLevel
        {
            get => _errorLevel;
            private set => SetProperty(ref _errorLevel, value);
        }


        #endregion
        #region 压缩细节与模式属性
        public bool IsSolidMode
        {
            get => _isSolidMode;
            set => SetProperty(ref _isSolidMode, value);
        }

        public bool IsEncFileName
        {
            get => _isEncFileName;
            set => SetProperty(ref _isEncFileName, value);
        }

        public CompressionLevelPreset CompressionLevel
        {
            get => _compressionLevel;
            set => SetProperty(ref _compressionLevel, value);
        }

        public string UnzipPassword
        {
            get => _unzipPassword;
            set => SetProperty(ref _unzipPassword, value);
        }


        public bool IsAutoModeSelected => CurrentOperationMode == OperationMode.Auto;
        public bool IsZipModeSelected => CurrentOperationMode == OperationMode.Zip;
        public bool IsUnZipModeSelected => CurrentOperationMode == OperationMode.UnZip;
        public string CurrentOperationModeName => CurrentOperationMode.ToString();

        public OperationMode CurrentOperationMode
        {
            get => _currentOperationMode;
            set
            {
                if (SetProperty(ref _currentOperationMode, value))
                {
                    OnPropertyChanged(nameof(IsAutoModeSelected));
                    OnPropertyChanged(nameof(IsZipModeSelected));
                    OnPropertyChanged(nameof(IsUnZipModeSelected));
                    OnPropertyChanged(nameof(CurrentOperationModeName));

                    if (!IsBusy)
                    {
                        MainText = GetDefaultModeText();
                    }
                }
            }
        }

        public bool IsModePanelVisible
        {
            get => _isModePanelVisible;
            set => SetProperty(ref _isModePanelVisible, value);
        }

        public bool IsEggMode
        {
            get => _isEggMode;
            private set => SetProperty(ref _isEggMode, value);
        }


        #endregion
    }
}
