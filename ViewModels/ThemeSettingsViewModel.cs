using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenRdpGuard.Services;

namespace OpenRdpGuard.ViewModels
{
    public partial class ThemeSettingsViewModel : ObservableObject
    {
        private readonly IAppSettingsService _settingsService;
        private readonly IThemeService _themeService;
        private readonly IAutoStartService _autoStartService;
        private bool _isInitializing;

        [ObservableProperty]
        private string _currentThemeText = "浅色";

        [ObservableProperty]
        private bool _isAutoStartEnabled;

        [ObservableProperty]
        private string _autoStartStatusText = "未开启";

        public ThemeSettingsViewModel(
            IAppSettingsService settingsService,
            IThemeService themeService,
            IAutoStartService autoStartService)
        {
            _settingsService = settingsService;
            _themeService = themeService;
            _autoStartService = autoStartService;

            UpdateText();
            LoadAutoStartState();
        }

        private void LoadAutoStartState()
        {
            _isInitializing = true;
            try
            {
                IsAutoStartEnabled = _autoStartService.IsAutoStartEnabled();
                AutoStartStatusText = _autoStartService.GetAutoStartStatusText();
            }
            finally
            {
                _isInitializing = false;
            }
        }

        partial void OnIsAutoStartEnabledChanged(bool value)
        {
            if (_isInitializing)
            {
                return;
            }

            var result = _autoStartService.SetAutoStartEnabled(value);
            if (!result.Success)
            {
                _isInitializing = true;
                try
                {
                    IsAutoStartEnabled = _autoStartService.IsAutoStartEnabled();
                }
                finally
                {
                    _isInitializing = false;
                }
                AutoStartStatusText = result.Message;
                return;
            }

            AutoStartStatusText = _autoStartService.GetAutoStartStatusText();
        }

        private void UpdateText()
        {
            var theme = _settingsService.GetTheme();
            CurrentThemeText = theme switch
            {
                AppTheme.Dark => "深色",
                AppTheme.System => "跟随系统",
                _ => "浅色"
            };
        }

        [RelayCommand]
        private void SetLight()
        {
            _settingsService.SetTheme(AppTheme.Light);
            _themeService.ApplyTheme(AppTheme.Light);
            UpdateText();
        }

        [RelayCommand]
        private void SetDark()
        {
            _settingsService.SetTheme(AppTheme.Dark);
            _themeService.ApplyTheme(AppTheme.Dark);
            UpdateText();
        }

        [RelayCommand]
        private void SetSystem()
        {
            _settingsService.SetTheme(AppTheme.System);
            _themeService.ApplyTheme(AppTheme.Light);
            UpdateText();
        }
    }
}
