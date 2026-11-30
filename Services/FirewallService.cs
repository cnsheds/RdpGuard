using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using OpenRdpGuard.Helpers;

namespace OpenRdpGuard.Services
{
    public interface IFirewallService
    {
        Task<bool> BlockIpAsync(string ip);
        Task<List<string>> BlockIpsAsync(IEnumerable<string> ips);
        Task<bool> UnblockIpAsync(string ip);
        Task<List<string>> GetBlockedIpsAsync();
        bool IsLocalIp(string ip);
        bool IsManaged();
    }

    public class FirewallService : IFirewallService
    {
        private const string RuleName = FirewallRuleNames.BlockRule;
        private readonly SemaphoreSlim _syncLock = new(1, 1);
        private List<string> _blockedIps = new();
        private bool _isLoaded;
        private readonly FirewallComManager _comManager = new FirewallComManager(RuleName);

        public FirewallService()
        {
        }

        public bool IsLocalIp(string ip)
        {
            if (!IPAddress.TryParse(ip, out var target))
            {
                return false;
            }

            try
            {
                var localAddresses = NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                    .Select(ua => ua.Address)
                    .ToList();

                return localAddresses.Any(addr => addr.Equals(target));
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> BlockIpAsync(string ip)
        {
            var added = await BlockIpsAsync(new[] { ip });
            return added.Count > 0;
        }

        public async Task<List<string>> BlockIpsAsync(IEnumerable<string> ips)
        {
            var candidates = ips
                .Where(ip => !string.IsNullOrWhiteSpace(ip))
                .Select(ip => ip.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(ip => !IsLocalIp(ip))
                .ToList();

            if (candidates.Count == 0)
            {
                return new List<string>();
            }

            await _syncLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    EnsureLoadedLocked();

                    var added = new List<string>();
                    foreach (var ip in candidates)
                    {
                        if (!_blockedIps.Contains(ip, StringComparer.OrdinalIgnoreCase))
                        {
                            _blockedIps.Add(ip);
                            added.Add(ip);
                        }
                    }

                    if (added.Count > 0)
                    {
                        SyncFirewallRuleLocked();
                    }

                    return added;
                });
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public async Task<bool> UnblockIpAsync(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
            {
                return false;
            }

            var target = ip.Trim();
            await _syncLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    EnsureLoadedLocked();

                    var removedCount = _blockedIps.RemoveAll(existing =>
                        string.Equals(existing, target, StringComparison.OrdinalIgnoreCase));

                    if (removedCount > 0)
                    {
                        SyncFirewallRuleLocked();
                        return true;
                    }

                    return false;
                });
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public bool IsManaged()
        {
            try
            {
                return _comManager.RuleExists();
            }
            catch
            {
                return false;
            }
        }

        private void EnsureLoadedLocked()
        {
            if (_isLoaded)
            {
                return;
            }

            try
            {
                _blockedIps = _comManager.GetRemoteAddresses();
            }
            catch
            {
                _blockedIps = new List<string>();
            }

            _isLoaded = true;
        }

        private void SyncFirewallRuleLocked()
        {
            if (_blockedIps.Count == 0)
            {
                _comManager.DeleteRuleIfExists();
                return;
            }

            var ipList = string.Join(",", _blockedIps);
            _comManager.UpsertBlockRule(ipList);
        }

        public async Task<List<string>> GetBlockedIpsAsync()
        {
            await _syncLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    try
                    {
                        _blockedIps = _comManager.GetRemoteAddresses();
                        _isLoaded = true;
                        return _blockedIps.ToList();
                    }
                    catch
                    {
                        return new List<string>();
                    }
                });
            }
            finally
            {
                _syncLock.Release();
            }
        }
    }
}
