using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace OpenRdpGuard.Helpers
{
    public class FirewallComManager
    {
        private readonly string _ruleName;
        private readonly string? _tcpAllowRuleName;
        private readonly string? _udpAllowRuleName;
        private static readonly string[] RemoteDesktopGroupKeywords = { "Remote Desktop", "远程桌面" };

        private const int HResultFileNotFound = unchecked((int)0x80070002);

        public const int ProtocolAny = 256;
        public const int ProtocolTcp = 6;
        public const int ProtocolUdp = 17;
        public const int DirectionIn = 1;
        public const int ActionBlock = 0;
        public const int ActionAllow = 1;
        public const int ProfileAll = int.MaxValue;

        public FirewallComManager(string ruleName)
        {
            _ruleName = ruleName;
        }

        public FirewallComManager(string blockRuleName, string tcpAllowRuleName, string udpAllowRuleName)
        {
            _ruleName = blockRuleName;
            _tcpAllowRuleName = tcpAllowRuleName;
            _udpAllowRuleName = udpAllowRuleName;
        }

        public bool RuleExists()
        {
            return FindRule() != null;
        }

        public void DeleteRuleIfExists()
        {
            var rule = FindRule();
            if (rule != null)
            {
                var name = rule.Name;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    GetPolicy().Rules.Remove(name);
                }
            }
        }

        public void UpsertBlockRule(string remoteAddresses)
        {
            var policy = GetPolicy();
            var rule = FindRule();
            if (rule == null)
            {
                rule = CreateRule();
                rule.Name = _ruleName;
                rule.Direction = DirectionIn;
                rule.Action = ActionBlock;
                rule.Enabled = true;
                rule.Protocol = ProtocolAny;
                rule.Profiles = ProfileAll;
                policy.Rules.Add(rule);
            }

            rule.RemoteAddresses = remoteAddresses;
        }

        public List<string> GetRemoteAddresses()
        {
            var rule = FindRule();
            if (rule == null)
            {
                return new List<string>();
            }

            var raw = rule.RemoteAddresses ?? string.Empty;
            return SplitRemoteAddresses(raw);
        }

        public void DeleteAllowRules()
        {
            if (string.IsNullOrWhiteSpace(_tcpAllowRuleName) || string.IsNullOrWhiteSpace(_udpAllowRuleName))
            {
                return;
            }

            DeleteRuleIfExists(_tcpAllowRuleName);
            DeleteRuleIfExists(_udpAllowRuleName);
        }

        public void UpsertAllowRule(string ruleName, int protocol, int port, string remoteAddresses, bool enabled)
        {
            var policy = GetPolicy();
            var rule = FindRule(ruleName);
            if (rule == null)
            {
                rule = CreateRule();
                rule.Name = ruleName;
                rule.Direction = DirectionIn;
                rule.Action = ActionAllow;
                rule.Enabled = true;
                rule.Protocol = protocol;
                rule.Profiles = ProfileAll;
                policy.Rules.Add(rule);
            }

            rule.Protocol = protocol;
            rule.LocalPorts = port.ToString();
            rule.RemoteAddresses = NormalizeRemoteAddresses(remoteAddresses);
            rule.Enabled = enabled;
        }

        public List<string> GetRemoteAddressesFromTcpAllowRule()
        {
            if (string.IsNullOrWhiteSpace(_tcpAllowRuleName))
            {
                return new List<string>();
            }

            var rule = FindRule(_tcpAllowRuleName!);
            if (rule == null)
            {
                return new List<string>();
            }

            var raw = rule.RemoteAddresses ?? string.Empty;
            return SplitRemoteAddresses(raw);
        }

        public void SetRemoteDesktopRulesEnabled(bool enabled)
        {
            foreach (var rule in EnumerateRules())
            {
                if (IsRemoteDesktopRule(rule))
                {
                    rule.Enabled = enabled;
                }
            }
        }

        public void SetAllowRulesEnabled(bool enabled)
        {
            if (string.IsNullOrWhiteSpace(_tcpAllowRuleName) || string.IsNullOrWhiteSpace(_udpAllowRuleName))
            {
                return;
            }

            SetRuleEnabled(_tcpAllowRuleName!, enabled);
            SetRuleEnabled(_udpAllowRuleName!, enabled);
        }

        public bool AreAllowRulesEnabled()
        {
            if (string.IsNullOrWhiteSpace(_tcpAllowRuleName) || string.IsNullOrWhiteSpace(_udpAllowRuleName))
            {
                return false;
            }

            var tcp = FindRule(_tcpAllowRuleName!);
            var udp = FindRule(_udpAllowRuleName!);
            if (tcp == null || udp == null)
            {
                return false;
            }

            return tcp.Enabled && udp.Enabled;
        }

        private INetFwRule? FindRule()
        {
            return FindRule(_ruleName);
        }

        private INetFwRule? FindRule(string ruleName)
        {
            if (string.IsNullOrWhiteSpace(ruleName))
            {
                return null;
            }

            var rules = GetPolicy().Rules;
            if (rules == null)
            {
                return null;
            }

            try
            {
                return rules.Item(ruleName);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (COMException ex) when (ex.HResult == HResultFileNotFound)
            {
                return null;
            }
        }

        private void DeleteRuleIfExists(string ruleName)
        {
            var rule = FindRule(ruleName);
            if (rule != null)
            {
                var name = rule.Name;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    GetPolicy().Rules.Remove(name);
                }
            }
        }

        private void SetRuleEnabled(string ruleName, bool enabled)
        {
            var rule = FindRule(ruleName);
            if (rule != null)
            {
                rule.Enabled = enabled;
            }
        }

        private static bool IsRemoteDesktopRule(INetFwRule rule)
        {
            var serviceName = rule.ServiceName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(serviceName) &&
                string.Equals(serviceName, "TermService", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var grouping = rule.Grouping ?? string.Empty;
            return RemoteDesktopGroupKeywords.Any(k => grouping.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static INetFwPolicy2 GetPolicy()
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type == null)
            {
                throw new InvalidOperationException("Firewall COM component not available.");
            }
            return (INetFwPolicy2)Activator.CreateInstance(type)!;
        }

        private static INetFwRule CreateRule()
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FWRule");
            if (type == null)
            {
                throw new InvalidOperationException("Firewall COM rule component not available.");
            }
            return (INetFwRule)Activator.CreateInstance(type)!;
        }

        private static string NormalizeRemoteAddresses(string remoteAddresses)
        {
            if (string.IsNullOrWhiteSpace(remoteAddresses))
            {
                return "*";
            }

            if (string.Equals(remoteAddresses, "Any", StringComparison.OrdinalIgnoreCase))
            {
                return "*";
            }

            return remoteAddresses;
        }

        private static List<string> SplitRemoteAddresses(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new List<string>();
            }

            return raw
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(ip => ip.Trim())
                .Where(ip => !string.IsNullOrWhiteSpace(ip) && !ip.Equals("Any", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private static IEnumerable<INetFwRule> EnumerateRules()
        {
            var policy = GetPolicy();
            var rules = policy?.Rules;
            if (rules == null)
            {
                yield break;
            }

            object? rawEnum = rules.GetNewEnum();
            if (rawEnum == null)
            {
                yield break;
            }

            if (rawEnum is IEnumVARIANT enumVariant)
            {
                var fetchedPtr = Marshal.AllocCoTaskMem(sizeof(int));
                try
                {
                    var items = new object?[1];
                    while (true)
                    {
                        Marshal.WriteInt32(fetchedPtr, 0);
                        var hr = enumVariant.Next(1, items, fetchedPtr);
                        var fetched = Marshal.ReadInt32(fetchedPtr);
                        if (hr < 0 || fetched == 0)
                        {
                            break;
                        }

                        if (items[0] is INetFwRule rule)
                        {
                            yield return rule;
                        }

                        items[0] = null;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(fetchedPtr);
                }

                yield break;
            }

            if (rawEnum is IEnumerator enumerator)
            {
                while (enumerator.MoveNext())
                {
                    if (enumerator.Current is INetFwRule rule)
                    {
                        yield return rule;
                    }
                }
            }
        }

        [ComImport]
        [Guid("98325047-C671-4174-8D81-DEFCD3F03186")]
        [InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetFwPolicy2
        {
            int CurrentProfileTypes { get; }

            [return: MarshalAs(UnmanagedType.VariantBool)]
            bool get_FirewallEnabled(int profileType);
            void set_FirewallEnabled(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool enabled);

            object? get_ExcludedInterfaces(int profileType);
            void set_ExcludedInterfaces(int profileType, object? interfaces);

            [return: MarshalAs(UnmanagedType.VariantBool)]
            bool get_BlockAllInboundTraffic(int profileType);
            void set_BlockAllInboundTraffic(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool block);

            [return: MarshalAs(UnmanagedType.VariantBool)]
            bool get_NotificationsDisabled(int profileType);
            void set_NotificationsDisabled(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool disabled);

            [return: MarshalAs(UnmanagedType.VariantBool)]
            bool get_UnicastResponsesToMulticastBroadcastDisabled(int profileType);
            void set_UnicastResponsesToMulticastBroadcastDisabled(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool disabled);

            INetFwRules Rules { get; }
        }

        [ComImport]
        [Guid("9C4C6277-5027-441E-AFAE-CA1F542DA009")]
        [InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetFwRules
        {
            int Count { get; }
            void Add(INetFwRule rule);
            void Remove([MarshalAs(UnmanagedType.BStr)] string name);
            INetFwRule Item([MarshalAs(UnmanagedType.BStr)] string name);

            [DispId(-4)]
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object GetNewEnum();
        }

        [ComImport]
        [Guid("AF230D27-BABA-4E42-ACED-F524F22CFCE2")]
        [InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetFwRule
        {
            string? Name { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? Description { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? ApplicationName { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? ServiceName { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            int Protocol { get; set; }
            string? LocalPorts { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? RemotePorts { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? LocalAddresses { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? RemoteAddresses { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            string? IcmpTypesAndCodes { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            int Direction { get; set; }
            object? Interfaces { get; set; }
            string? InterfaceTypes { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            bool Enabled { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
            string? Grouping { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
            int Profiles { get; set; }
            bool EdgeTraversal { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
            int Action { get; set; }
        }
    }
}
