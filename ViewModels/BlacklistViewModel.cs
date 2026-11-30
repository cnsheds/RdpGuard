using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenRdpGuard.Models;
using OpenRdpGuard.Services;
using OpenRdpGuard.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace OpenRdpGuard.ViewModels
{
    public partial class BlacklistViewModel : ObservableObject, IDisposable
    {
        private readonly IFirewallService _firewallService;
        private readonly ILogService _logService;
        private readonly IConnectionService _connectionService;
        private readonly IAppSettingsService _appSettingsService;

        private readonly object _windowLock = new();
        private readonly List<LoginAttempt> _windowAttempts = new();
        private readonly HashSet<long> _seenRecordIds = new();
        private readonly SemaphoreSlim _scanLock = new(1, 1);

        private bool _isInitializing;
        private bool _suppressMonitoringChange;
        private string? _watcherErrorMessage;

        [ObservableProperty]
        private ObservableCollection<string> _blockedIps = new();

        [ObservableProperty]
        private string _ipToAdd = string.Empty;

        [ObservableProperty]
        private ObservableCollection<int> _scanOptions = new() { 1, 6, 12, 24 };

        [ObservableProperty]
        private int _selectedScanHours = 24;

        [ObservableProperty]
        private string? _selectedBlockedIp;

        [ObservableProperty]
        private int _blockedCount;

        [ObservableProperty]
        private bool _isMonitoring;

        [ObservableProperty]
        private string _monitoringSummary = string.Empty;

        [ObservableProperty]
        private bool _smartSubnetBlockingEnabled = true;

        public BlacklistViewModel(
            IFirewallService firewallService,
            ILogService logService,
            IConnectionService connectionService,
            IAppSettingsService appSettingsService)
        {
            _firewallService = firewallService;
            _logService = logService;
            _connectionService = connectionService;
            _appSettingsService = appSettingsService;

            _logService.LoginAttemptReceived += OnLoginAttemptReceived;
            _logService.WatcherError += OnWatcherError;

            _isInitializing = true;
            LoadSettings();
            _isInitializing = false;

            UpdateMonitoringSummary();
            _ = RefreshList();

            if (IsMonitoring)
            {
                _ = StartMonitoringAsync(showErrorDialog: false);
            }
        }

        [RelayCommand]
        private async Task RefreshList()
        {
            var ips = await _firewallService.GetBlockedIpsAsync();
            await UpdateBlockedListOnUiThreadAsync(ips);
        }

        [RelayCommand]
        private async Task AddIp()
        {
            if (string.IsNullOrWhiteSpace(IpToAdd)) return;

            var targetIp = IpToAdd.Trim();
            if (_firewallService.IsLocalIp(targetIp))
            {
                ShowNoticeDialog("为了防止误封，本机 IP 不允许加入黑名单。");
                return;
            }

            var added = await _firewallService.BlockIpAsync(targetIp);
            if (added)
            {
                await _connectionService.KillConnectionsByRemoteIpAsync(new[] { targetIp });
            }

            IpToAdd = string.Empty;
            await RefreshList();
        }

        [RelayCommand]
        private async Task RemoveSelected()
        {
            if (string.IsNullOrWhiteSpace(SelectedBlockedIp)) return;
            await _firewallService.UnblockIpAsync(SelectedBlockedIp);
            await RefreshList();
        }

        [RelayCommand]
        private async Task ScanAndBlock()
        {
            await ScanAndBlockInternalAsync(showErrorDialog: true, mergeWithWindow: IsMonitoring);
        }

        [RelayCommand]
        private async Task CheckBlacklistConnections()
        {
            var ips = await _firewallService.GetBlockedIpsAsync();
            await _connectionService.KillConnectionsByRemoteIpAsync(ips);
        }

        private async Task StartMonitoringAsync(bool showErrorDialog)
        {
            _watcherErrorMessage = null;

            if (!_logService.StartWatching(out var error))
            {
                _watcherErrorMessage = "未以管理员运行，无法开启实时日志监控";
                if (showErrorDialog)
                {
                    ShowNoticeDialog("未以管理员运行，无法开启实时日志监控。");
                    _suppressMonitoringChange = true;
                    IsMonitoring = false;
                    _suppressMonitoringChange = false;
                    _appSettingsService.SetBlacklistMonitoringEnabled(false);
                }

                UpdateMonitoringSummary();
                return;
            }

            UpdateMonitoringSummary();
            await ScanAndBlockInternalAsync(showErrorDialog, mergeWithWindow: true);
        }

        private void StopMonitoring()
        {
            _logService.StopWatching();
            _watcherErrorMessage = null;

            lock (_windowLock)
            {
                _windowAttempts.Clear();
                _seenRecordIds.Clear();
            }
        }

        private async Task ScanAndBlockInternalAsync(bool showErrorDialog, bool mergeWithWindow)
        {
            if (!await _scanLock.WaitAsync(0))
            {
                return;
            }

            try
            {
                var windowHours = SelectedScanHours;
                var attempts = await _logService.GetLoginAttemptsAsync(TimeSpan.FromHours(windowHours));
                if (!string.IsNullOrWhiteSpace(_logService.LastError))
                {
                    if (showErrorDialog)
                    {
                        ShowNoticeDialog("未以管理员运行，将无法读取 Security 日志中的失败登录记录。");
                    }
                    return;
                }

                List<LoginAttempt> evaluationSource;
                if (mergeWithWindow)
                {
                    lock (_windowLock)
                    {
                        var cutoff = DateTime.Now - TimeSpan.FromHours(windowHours);
                        foreach (var attempt in attempts)
                        {
                            if (attempt.Timestamp < cutoff)
                            {
                                continue;
                            }

                            if (attempt.RecordId.HasValue && !_seenRecordIds.Add(attempt.RecordId.Value))
                            {
                                continue;
                            }

                            _windowAttempts.Add(attempt);
                        }

                        PruneWindowLocked(DateTime.Now, windowHours);
                        evaluationSource = _windowAttempts.ToList();
                    }
                }
                else
                {
                    evaluationSource = attempts;
                }

                var (targetsToBlock, ipsToKill) = EvaluateAllOffenders(evaluationSource);
                if (targetsToBlock.Count > 0)
                {
                    await _firewallService.BlockIpsAsync(targetsToBlock);
                }

                if (ipsToKill.Count > 0)
                {
                    await _connectionService.KillConnectionsByRemoteIpAsync(ipsToKill);
                }

                await RefreshList();
            }
            finally
            {
                _scanLock.Release();
            }
        }

        private void OnLoginAttemptReceived(LoginAttempt attempt)
        {
            if (!IsMonitoring)
            {
                return;
            }

            var targetsToBlock = new List<string>();
            var ipsToKill = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (_windowLock)
            {
                if (!IsMonitoring)
                {
                    return;
                }

                if (attempt.RecordId.HasValue && !_seenRecordIds.Add(attempt.RecordId.Value))
                {
                    return;
                }

                _windowAttempts.Add(attempt);
                PruneWindowLocked(DateTime.Now, SelectedScanHours);

                if (attempt.IsSuccess)
                {
                    return;
                }

                var ip = attempt.IpAddress;
                var ipFailedCount = 0;
                var ipSuccessCount = 0;

                foreach (var item in _windowAttempts)
                {
                    if (!string.Equals(item.IpAddress, ip, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (item.IsSuccess)
                    {
                        ipSuccessCount++;
                    }
                    else
                    {
                        ipFailedCount++;
                    }
                }

                if (ipFailedCount > 3 && ipSuccessCount <= 1 && !_firewallService.IsLocalIp(ip))
                {
                    targetsToBlock.Add(ip);
                    ipsToKill.Add(ip);
                }

                if (SmartSubnetBlockingEnabled)
                {
                    var prefix16 = TryGetIpv4Prefix16(ip);
                    var prefix24 = TryGetIpv4Prefix24(ip);
                    if (!string.IsNullOrWhiteSpace(prefix16) && !string.IsNullOrWhiteSpace(prefix24))
                    {
                        var hasPrefix16Success = _windowAttempts.Any(a =>
                            a.IsSuccess &&
                            string.Equals(TryGetIpv4Prefix16(a.IpAddress), prefix16, StringComparison.Ordinal));

                        if (!hasPrefix16Success)
                        {
                            var prefix24FailedIps = _windowAttempts
                                .Where(a => !a.IsSuccess &&
                                            string.Equals(TryGetIpv4Prefix24(a.IpAddress), prefix24, StringComparison.Ordinal))
                                .Select(a => a.IpAddress)
                                .Distinct(StringComparer.Ordinal)
                                .ToList();

                            if (prefix24FailedIps.Count > 3)
                            {
                                targetsToBlock.Add($"{prefix24}.0/24");
                                foreach (var failedIp in prefix24FailedIps)
                                {
                                    ipsToKill.Add(failedIp);
                                }
                            }
                        }
                    }
                }
            }

            if (targetsToBlock.Count > 0)
            {
                _ = BlockRealtimeTargetsAsync(targetsToBlock, ipsToKill.ToList());
            }
        }

        private async Task BlockRealtimeTargetsAsync(List<string> targetsToBlock, List<string> ipsToKill)
        {
            try
            {
                var newlyBlocked = await _firewallService.BlockIpsAsync(targetsToBlock);
                if (newlyBlocked.Count == 0)
                {
                    return;
                }

                if (ipsToKill.Count > 0)
                {
                    await _connectionService.KillConnectionsByRemoteIpAsync(ipsToKill);
                }

                await RefreshList();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error blocking realtime target: {ex.Message}");
            }
        }

        private void OnWatcherError(string error)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                return;
            }

            _ = dispatcher.InvokeAsync(() =>
            {
                _watcherErrorMessage = $"实时日志监听异常：{error}";
                UpdateMonitoringSummary();
            });
        }

        private (List<string> TargetsToBlock, List<string> IpsToKill) EvaluateAllOffenders(List<LoginAttempt> attempts)
        {
            var successCounts = attempts.Where(a => a.IsSuccess)
                .GroupBy(a => a.IpAddress, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var failedAttempts = attempts.Where(a => !a.IsSuccess).ToList();
            var offenders = failedAttempts
                .GroupBy(a => a.IpAddress, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 3)
                .Where(g => !successCounts.TryGetValue(g.Key, out var successCount) || successCount <= 1)
                .Select(g => g.Key)
                .Where(ip => !_firewallService.IsLocalIp(ip))
                .ToList();

            var rangeOffenders = new List<(string Cidr, List<string> Ips)>();
            if (SmartSubnetBlockingEnabled)
            {
                var successPrefix16Set = attempts
                    .Where(a => a.IsSuccess)
                    .Select(a => TryGetIpv4Prefix16(a.IpAddress))
                    .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
                    .ToHashSet(StringComparer.Ordinal);

                var suspiciousFailedRanges = failedAttempts
                    .Select(a =>
                    {
                        var prefix16 = TryGetIpv4Prefix16(a.IpAddress);
                        var prefix24 = TryGetIpv4Prefix24(a.IpAddress);
                        return new { a.IpAddress, Prefix16 = prefix16, Prefix24 = prefix24 };
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x.Prefix16) && !string.IsNullOrWhiteSpace(x.Prefix24))
                    .GroupBy(x => new { x.Prefix16, x.Prefix24 })
                    .Where(g => g.Select(x => x.IpAddress).Distinct(StringComparer.Ordinal).Count() > 3)
                    .Where(g => !successPrefix16Set.Contains(g.Key.Prefix16!))
                    .ToList();

                rangeOffenders = suspiciousFailedRanges
                    .Select(g => (
                        Cidr: $"{g.Key.Prefix24}.0/24",
                        Ips: g.Select(x => x.IpAddress).Distinct(StringComparer.Ordinal).ToList()
                    ))
                    .ToList();
            }

            var targetsToBlock = new List<string>(offenders);
            var ipsToKill = new HashSet<string>(offenders, StringComparer.OrdinalIgnoreCase);

            foreach (var range in rangeOffenders)
            {
                targetsToBlock.Add(range.Cidr);
                foreach (var ip in range.Ips)
                {
                    ipsToKill.Add(ip);
                }
            }

            return (targetsToBlock, ipsToKill.ToList());
        }

        private void PruneWindowLocked(DateTime now, int windowHours)
        {
            var cutoff = now - TimeSpan.FromHours(Math.Max(1, windowHours));
            _windowAttempts.RemoveAll(attempt =>
            {
                if (attempt.Timestamp < cutoff)
                {
                    if (attempt.RecordId.HasValue)
                    {
                        _seenRecordIds.Remove(attempt.RecordId.Value);
                    }
                    return true;
                }

                return false;
            });
        }

        private async Task UpdateBlockedListOnUiThreadAsync(List<string> ips)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                BlockedIps = new ObservableCollection<string>(ips);
                BlockedCount = BlockedIps.Count;
                return;
            }

            await dispatcher.InvokeAsync(() =>
            {
                BlockedIps = new ObservableCollection<string>(ips);
                BlockedCount = BlockedIps.Count;
            });
        }

        private static void ShowNoticeDialog(string message)
        {
            var dispatcher = Application.Current?.Dispatcher;
            void Show()
            {
                var dialog = new ConfirmDialog("提示", message, showCancel: false);
                dialog.Owner = Application.Current?.MainWindow;
                dialog.ShowDialog();
            }

            if (dispatcher == null || dispatcher.CheckAccess())
            {
                Show();
            }
            else
            {
                dispatcher.Invoke(Show);
            }
        }

        private static string? TryGetIpv4Prefix16(string ip)
        {
            if (!TryParseIpv4(ip, out var bytes))
            {
                return null;
            }

            return $"{bytes[0]}.{bytes[1]}";
        }

        private static string? TryGetIpv4Prefix24(string ip)
        {
            if (!TryParseIpv4(ip, out var bytes))
            {
                return null;
            }

            return $"{bytes[0]}.{bytes[1]}.{bytes[2]}";
        }

        private static bool TryParseIpv4(string ip, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            bytes = address.GetAddressBytes();
            return bytes.Length == 4;
        }

        private void LoadSettings()
        {
            var savedHours = _appSettingsService.GetBlacklistScanHours();
            if (ScanOptions.Contains(savedHours))
            {
                SelectedScanHours = savedHours;
            }

            IsMonitoring = _appSettingsService.GetBlacklistMonitoringEnabled();
            SmartSubnetBlockingEnabled = _appSettingsService.GetBlacklistSmartSubnetBlockingEnabled();
        }

        partial void OnIsMonitoringChanged(bool value)
        {
            if (_isInitializing || _suppressMonitoringChange)
            {
                return;
            }

            _appSettingsService.SetBlacklistMonitoringEnabled(value);
            if (value)
            {
                _ = StartMonitoringAsync(showErrorDialog: true);
            }
            else
            {
                StopMonitoring();
                UpdateMonitoringSummary();
            }
        }

        partial void OnSelectedScanHoursChanged(int value)
        {
            if (_isInitializing)
            {
                return;
            }

            _appSettingsService.SetBlacklistScanHours(value);
            UpdateMonitoringSummary();

            if (IsMonitoring)
            {
                _ = ScanAndBlockInternalAsync(showErrorDialog: false, mergeWithWindow: true);
            }
        }

        partial void OnSmartSubnetBlockingEnabledChanged(bool value)
        {
            if (_isInitializing)
            {
                return;
            }

            _appSettingsService.SetBlacklistSmartSubnetBlockingEnabled(value);
        }

        private void UpdateMonitoringSummary()
        {
            if (!string.IsNullOrWhiteSpace(_watcherErrorMessage))
            {
                MonitoringSummary = _watcherErrorMessage;
                return;
            }

            var status = IsMonitoring ? "实时日志监控已开启" : "实时日志监控已关闭";
            MonitoringSummary = $"已保存：统计窗口 {SelectedScanHours} 小时，{status}";
        }

        public void Dispose()
        {
            _logService.LoginAttemptReceived -= OnLoginAttemptReceived;
            _logService.WatcherError -= OnWatcherError;
            StopMonitoring();
            _scanLock.Dispose();
        }
    }
}
