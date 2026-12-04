using System;
using System.Collections.Generic;

namespace WinIfList
{
    public enum AdapterCategory
    {
        PhysicalEthernet = 0,
        PhysicalWifi = 1,
        HyperVSwitchExternal = 2,
        HyperVSwitchInternal = 3,
        HyperVSwitchPrivate = 4,
        HyperVVirtualAdapter = 5,
        VirtualOther = 6,
        Vpn = 7,
        Bluetooth = 8,
        LoopbackOrTunnel = 9
    }

    public enum NodeKind
    {
        Adapter,
        HyperVSwitch,
        OfflinePhysicalPlaceholder
    }

    public enum HyperVSwitchType
    {
        External,
        Internal,
        Private
    }

    public class AdapterInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public int? InterfaceIndex { get; set; }
        public AdapterCategory Category { get; set; }
        public string OperationalStatus { get; set; }
        public string StatusText { get; set; }
        public bool IsUp { get; set; }
        public bool IsHardware { get; set; }
        public bool IsVirtual { get; set; }
        public bool? ConnectorPresent { get; set; }
        public bool IsHidden { get; set; }
        public bool AdminDisabled { get; set; }
        public bool IsNotPresent { get; set; }
        public int NdisPhysicalMedium { get; set; }
        public long SpeedBps { get; set; }
        public string SpeedText { get; set; }
        public string MacAddress { get; set; }
        public string NormalizedMac { get; set; }
        public List<string> IPv4Addresses { get; set; }
        public List<string> IPv6Addresses { get; set; }
        public List<string> Gateways { get; set; }
        public List<string> DnsServers { get; set; }
        public bool? IsDhcpEnabled { get; set; }
        public string DhcpServer { get; set; }
        public string DhcpLeaseObtained { get; set; }
        public string DhcpLeaseExpires { get; set; }
        public string ProfileName { get; set; }
        public string ConnectivityText { get; set; }
        public int? NetworkCategoryCode { get; set; }
        public string NetworkCategoryText { get; set; }
        public bool IsApipa { get; set; }
        public bool HasIpConfig { get; set; }
        public bool IsLoopbackOrTunnel { get; set; }
        public string BoundSwitchName { get; set; }
        public string BoundSwitchType { get; set; }
        public string VlanId { get; set; }
        public int? MtuIPv4 { get; set; }
        public int? MtuIPv6 { get; set; }
        public WifiInfo Wifi { get; set; }
        public HyperVSwitchInfo BoundSwitch { get; set; }

        public AdapterInfo()
        {
            IPv4Addresses = new List<string>();
            IPv6Addresses = new List<string>();
            Gateways = new List<string>();
            DnsServers = new List<string>();
            Name = string.Empty;
            Description = string.Empty;
            OperationalStatus = string.Empty;
            StatusText = string.Empty;
            SpeedText = "-";
            MacAddress = string.Empty;
            NormalizedMac = string.Empty;
            DhcpServer = string.Empty;
            DhcpLeaseObtained = string.Empty;
            DhcpLeaseExpires = string.Empty;
            ProfileName = string.Empty;
            ConnectivityText = string.Empty;
            NetworkCategoryText = "-";
            BoundSwitchName = string.Empty;
            BoundSwitchType = string.Empty;
            VlanId = string.Empty;
        }

        public string GetIPv4Summary()
        {
            if (IPv4Addresses == null || IPv4Addresses.Count == 0)
            {
                return "-";
            }
            return string.Join(", ", IPv4Addresses.ToArray());
        }

        public string GetIPv4WithDhcpText()
        {
            string ip = GetIPv4Summary();
            string dhcp = GetDhcpText();
            if (ip == "-")
            {
                return dhcp != "-" ? string.Format("- ({0})", dhcp) : "-";
            }
            return dhcp != "-" ? string.Format("{0} ({1})", ip, dhcp) : ip;
        }

        public string GetAllIpsMultiline()
        {
            List<string> lines = new List<string>();
            string dhcp = GetDhcpText();

            if (IPv4Addresses != null)
            {
                for (int i = 0; i < IPv4Addresses.Count; i++)
                {
                    string v4 = IPv4Addresses[i];
                    if (i == 0 && dhcp != "-")
                    {
                        lines.Add(string.Format("{0} ({1})", v4, dhcp));
                    }
                    else
                    {
                        lines.Add(v4);
                    }
                }
            }

            if (IPv6Addresses != null)
            {
                for (int i = 0; i < IPv6Addresses.Count; i++)
                {
                    lines.Add(IPv6Addresses[i]);
                }
            }

            if (lines.Count == 0)
            {
                return "-";
            }

            return string.Join(Environment.NewLine, lines.ToArray());
        }

        public string GetAllIpsPlainMultiline()
        {
            List<string> lines = new List<string>();
            if (IPv4Addresses != null)
            {
                lines.AddRange(IPv4Addresses);
            }
            if (IPv6Addresses != null)
            {
                lines.AddRange(IPv6Addresses);
            }
            if (lines.Count == 0)
            {
                return string.Empty;
            }
            return string.Join(Environment.NewLine, lines.ToArray());
        }

        public string GetGatewaySummary()
        {
            if (Gateways == null || Gateways.Count == 0)
            {
                return "-";
            }
            return string.Join(Environment.NewLine, Gateways.ToArray());
        }

        public string GetDhcpText()
        {
            if (IsLoopbackOrTunnel)
            {
                return "-";
            }
            if (!IsDhcpEnabled.HasValue)
            {
                return "-";
            }
            return IsDhcpEnabled.Value ? "DHCP" : "静的";
        }

        public string GetVlanDisplay()
        {
            return string.IsNullOrEmpty(VlanId) ? "-" : VlanId;
        }

        public string GetMtuSummary()
        {
            if (MtuIPv4.HasValue && MtuIPv6.HasValue)
            {
                if (MtuIPv4.Value == MtuIPv6.Value)
                {
                    return string.Format("{0} (IPv4/IPv6)", MtuIPv4.Value);
                }
                return string.Format("IPv4: {0} / IPv6: {1}", MtuIPv4.Value, MtuIPv6.Value);
            }
            if (MtuIPv4.HasValue)
            {
                return string.Format("IPv4: {0}", MtuIPv4.Value);
            }
            if (MtuIPv6.HasValue)
            {
                return string.Format("IPv6: {0}", MtuIPv6.Value);
            }
            return "-";
        }
    }

    public class WifiInfo
    {
        public string Name { get; set; }
        public string Guid { get; set; }
        public string State { get; set; }
        public string Ssid { get; set; }
        public string Bssid { get; set; }
        public string Band { get; set; }
        public string Channel { get; set; }
        public string RadioType { get; set; }
        public string Authentication { get; set; }
        public string Cipher { get; set; }
        public string ReceiveRateMbps { get; set; }
        public string TransmitRateMbps { get; set; }
        public string SignalPercent { get; set; }
        public string RssiDbm { get; set; }

        public WifiInfo()
        {
            Name = string.Empty;
            Guid = string.Empty;
            State = string.Empty;
            Ssid = string.Empty;
            Bssid = string.Empty;
            Band = string.Empty;
            Channel = string.Empty;
            RadioType = string.Empty;
            Authentication = string.Empty;
            Cipher = string.Empty;
            ReceiveRateMbps = string.Empty;
            TransmitRateMbps = string.Empty;
            SignalPercent = string.Empty;
            RssiDbm = string.Empty;
        }

        public bool HasAnyData()
        {
            return !string.IsNullOrEmpty(State) ||
                !string.IsNullOrEmpty(Ssid) ||
                !string.IsNullOrEmpty(SignalPercent) ||
                !string.IsNullOrEmpty(Band) ||
                !string.IsNullOrEmpty(ReceiveRateMbps) ||
                !string.IsNullOrEmpty(TransmitRateMbps);
        }
    }

    public class HyperVVmConnectionInfo
    {
        public string VmId { get; set; }
        public string VmName { get; set; }
        public string VmStateText { get; set; }
        public string NicName { get; set; }
        public string VlanText { get; set; }

        public HyperVVmConnectionInfo()
        {
            VmId = string.Empty;
            VmName = string.Empty;
            VmStateText = string.Empty;
            NicName = string.Empty;
            VlanText = string.Empty;
        }
    }

    public class HyperVSwitchInfo
    {
        public string SwitchId { get; set; }
        public string Name { get; set; }
        public HyperVSwitchType SwitchType { get; set; }
        public string ExternalNicGuid { get; set; }
        public string ExternalNicName { get; set; }
        public string ExternalNicMac { get; set; }
        public List<string> InternalNicGuids { get; set; }
        public List<HyperVVmConnectionInfo> ConnectedVms { get; set; }
        public string HostVlanText { get; set; }

        public HyperVSwitchInfo()
        {
            SwitchId = string.Empty;
            Name = string.Empty;
            ExternalNicGuid = string.Empty;
            ExternalNicName = string.Empty;
            ExternalNicMac = string.Empty;
            InternalNicGuids = new List<string>();
            ConnectedVms = new List<HyperVVmConnectionInfo>();
            HostVlanText = string.Empty;
        }

        public AdapterCategory GetCategory()
        {
            if (SwitchType == HyperVSwitchType.External)
            {
                return AdapterCategory.HyperVSwitchExternal;
            }
            if (SwitchType == HyperVSwitchType.Internal)
            {
                return AdapterCategory.HyperVSwitchInternal;
            }
            return AdapterCategory.HyperVSwitchPrivate;
        }

        public string GetSwitchTypeJapanese()
        {
            if (SwitchType == HyperVSwitchType.External)
            {
                return "外部 (ブリッジ)";
            }
            if (SwitchType == HyperVSwitchType.Internal)
            {
                return "内部";
            }
            return "プライベート";
        }
    }

    public class DisplayNode
    {
        public NodeKind NodeKind { get; set; }
        public int Depth { get; set; }
        public string TreePrefix { get; set; }
        public string Label { get; set; }
        public AdapterCategory Category { get; set; }
        public string StatusText { get; set; }
        public bool IsUp { get; set; }
        public bool IsApipa { get; set; }
        public AdapterInfo Adapter { get; set; }
        public HyperVSwitchInfo Switch { get; set; }
        public List<DisplayNode> Children { get; set; }

        public DisplayNode()
        {
            TreePrefix = string.Empty;
            Label = string.Empty;
            StatusText = string.Empty;
            Children = new List<DisplayNode>();
        }
    }

    public class CollectionResult
    {
        public bool IsAdmin { get; set; }
        public bool HyperVLoaded { get; set; }
        public string HyperVWarning { get; set; }
        public List<AdapterInfo> Adapters { get; set; }
        public List<HyperVSwitchInfo> Switches { get; set; }
        public List<DisplayNode> RootNodes { get; set; }

        public CollectionResult()
        {
            HyperVWarning = string.Empty;
            Adapters = new List<AdapterInfo>();
            Switches = new List<HyperVSwitchInfo>();
            RootNodes = new List<DisplayNode>();
        }
    }

    public static class DisplayHelpers
    {
        public static string GetCategoryDisplayName(AdapterCategory category)
        {
            switch (category)
            {
                case AdapterCategory.PhysicalEthernet:
                    return "物理 (有線)";
                case AdapterCategory.PhysicalWifi:
                    return "物理 (Wi-Fi)";
                case AdapterCategory.HyperVSwitchExternal:
                    return "Hyper-V 外部スイッチ";
                case AdapterCategory.HyperVSwitchInternal:
                    return "Hyper-V 内部スイッチ";
                case AdapterCategory.HyperVSwitchPrivate:
                    return "Hyper-V プライベート";
                case AdapterCategory.HyperVVirtualAdapter:
                    return "Hyper-V vEthernet";
                case AdapterCategory.VirtualOther:
                    return "仮想アダプター";
                case AdapterCategory.Vpn:
                    return "VPN";
                case AdapterCategory.Bluetooth:
                    return "Bluetooth";
                case AdapterCategory.LoopbackOrTunnel:
                    return "Loopback / Tunnel";
                default:
                    return "その他";
            }
        }

        public static string FormatSpeed(long bps)
        {
            if (bps <= 0)
            {
                return "-";
            }
            if (bps >= 1000000000L)
            {
                double gbps = bps / 1000000000.0;
                if (Math.Abs(gbps - Math.Round(gbps)) < 0.05)
                {
                    return string.Format("{0:0} Gbps", gbps);
                }
                return string.Format("{0:0.#} Gbps", gbps);
            }
            if (bps >= 1000000L)
            {
                double mbps = bps / 1000000.0;
                return string.Format("{0:0.#} Mbps", mbps);
            }
            if (bps >= 1000L)
            {
                double kbps = bps / 1000.0;
                return string.Format("{0:0} Kbps", kbps);
            }
            return string.Format("{0} bps", bps);
        }
    }
}
