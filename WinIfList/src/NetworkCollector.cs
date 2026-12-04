using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WinIfList
{
    public static class NetworkCollector
    {
        private static readonly Regex GuidRegex = new Regex(
            @"\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?",
            RegexOptions.Compiled);

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                if (identity == null)
                {
                    return false;
                }
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static CollectionResult CollectAll()
        {
            CollectionResult result = new CollectionResult();
            result.IsAdmin = IsRunningAsAdministrator();

            Dictionary<string, AdapterInfo> byGuid = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, NetworkInterfaceType> niTypes = new Dictionary<string, NetworkInterfaceType>(StringComparer.OrdinalIgnoreCase);

            CollectDotNetInterfaces(byGuid, niTypes);
            CollectMsftNetAdapters(byGuid);
            CollectAdapterVlanAdvancedProperties(byGuid);
            CollectWin32NetAdapterConfig(byGuid);
            CollectNetConnectionProfiles(byGuid);
            CollectNetIpInterfaceMtu(byGuid);
            CollectWifiInterfaces(byGuid);

            List<AdapterInfo> adapters = new List<AdapterInfo>(byGuid.Values);
            foreach (AdapterInfo adapter in adapters)
            {
                NetworkInterfaceType? niType = null;
                NetworkInterfaceType foundType;
                if (!string.IsNullOrEmpty(adapter.Id) && niTypes.TryGetValue(adapter.Id, out foundType))
                {
                    niType = foundType;
                }
                adapter.Category = ClassifyAdapter(adapter, niType);
                adapter.IsLoopbackOrTunnel = (adapter.Category == AdapterCategory.LoopbackOrTunnel);
                adapter.StatusText = ComputeAdapterStatusText(adapter);
                if (string.IsNullOrEmpty(adapter.ConnectivityText))
                {
                    adapter.ConnectivityText = adapter.IsUp ? "-" : "未接続";
                }
            }

            result.Adapters = adapters;

            if (result.IsAdmin)
            {
                string hvError;
                List<HyperVSwitchInfo> switches = CollectHyperVSwitches(out hvError);
                result.Switches = switches;
                if (!string.IsNullOrEmpty(hvError))
                {
                    result.HyperVLoaded = false;
                    result.HyperVWarning = string.Format(
                        "Hyper-V 仮想スイッチ構成の取得中に問題が発生したため、フラット一覧で表示しています。({0})",
                        hvError);
                    result.RootNodes = BuildFlatList(adapters);
                }
                else
                {
                    result.HyperVLoaded = true;
                    result.HyperVWarning = string.Empty;
                    result.RootNodes = BuildNestedTree(adapters, switches);
                }
            }
            else
            {
                result.HyperVLoaded = false;
                result.HyperVWarning =
                    "管理者権限で実行されていないため、Hyper-V 仮想スイッチとのネスト関係を取得できません。フラット一覧で表示しています。";
                result.RootNodes = BuildFlatList(adapters);
            }

            return result;
        }

        private static void CollectDotNetInterfaces(
            Dictionary<string, AdapterInfo> byGuid,
            Dictionary<string, NetworkInterfaceType> niTypes)
        {
            NetworkInterface[] nis;
            try
            {
                nis = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch
            {
                return;
            }

            foreach (NetworkInterface ni in nis)
            {
                string id = NormalizeGuid(ni.Id);
                if (string.IsNullOrEmpty(id))
                {
                    id = "NAME:" + ni.Name;
                }

                AdapterInfo info;
                if (!byGuid.TryGetValue(id, out info))
                {
                    info = new AdapterInfo();
                    info.Id = id;
                    byGuid[id] = info;
                }

                info.Name = ni.Name ?? string.Empty;
                info.Description = ni.Description ?? string.Empty;
                info.OperationalStatus = ni.OperationalStatus.ToString();
                info.IsUp = (ni.OperationalStatus == OperationalStatus.Up);
                info.StatusText = TranslateOperationalStatus(ni.OperationalStatus);
                info.SpeedBps = ni.Speed;
                info.SpeedText = info.IsUp ? DisplayHelpers.FormatSpeed(ni.Speed) : "-";

                niTypes[id] = ni.NetworkInterfaceType;

                try
                {
                    PhysicalAddress pa = ni.GetPhysicalAddress();
                    if (pa != null)
                    {
                        byte[] bytes = pa.GetAddressBytes();
                        if (bytes != null && bytes.Length > 0)
                        {
                            info.MacAddress = FormatMacBytes(bytes);
                            info.NormalizedMac = NormalizeMac(info.MacAddress);
                        }
                    }
                }
                catch
                {
                }

                try
                {
                    IPInterfaceProperties ipProps = ni.GetIPProperties();
                    if (ipProps != null)
                    {
                        foreach (UnicastIPAddressInformation ua in ipProps.UnicastAddresses)
                        {
                            if (ua.Address == null)
                            {
                                continue;
                            }
                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                            {
                                string ipStr = ua.Address.ToString();
                                if (ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                                {
                                    info.IsApipa = true;
                                }
                                int prefix = ua.PrefixLength;
                                string entry = (prefix > 0 && prefix <= 32)
                                    ? string.Format("{0}/{1}", ipStr, prefix)
                                    : ipStr;
                                info.IPv4Addresses.Add(entry);
                                info.HasIpConfig = true;
                            }
                            else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6)
                            {
                                string v6Str = ua.Address.ToString();
                                int pctIdx = v6Str.IndexOf('%');
                                if (pctIdx >= 0)
                                {
                                    v6Str = v6Str.Substring(0, pctIdx);
                                }
                                int prefix = ua.PrefixLength;
                                string entry = (prefix > 0 && prefix <= 128)
                                    ? string.Format("{0}/{1}", v6Str, prefix)
                                    : v6Str;
                                info.IPv6Addresses.Add(entry);
                                info.HasIpConfig = true;
                            }
                        }

                        foreach (GatewayIPAddressInformation gw in ipProps.GatewayAddresses)
                        {
                            if (gw.Address != null)
                            {
                                string gwStr = gw.Address.ToString();
                                if (gwStr != "0.0.0.0" && gwStr != "::")
                                {
                                    info.Gateways.Add(gwStr);
                                }
                            }
                        }

                        foreach (System.Net.IPAddress dns in ipProps.DnsAddresses)
                        {
                            if (dns != null)
                            {
                                info.DnsServers.Add(dns.ToString());
                            }
                        }

                        if (string.IsNullOrEmpty(info.DhcpServer) && ipProps.DhcpServerAddresses != null)
                        {
                            foreach (System.Net.IPAddress dhcpAddr in ipProps.DhcpServerAddresses)
                            {
                                if (dhcpAddr != null)
                                {
                                    info.DhcpServer = dhcpAddr.ToString();
                                    break;
                                }
                            }
                        }

                        if (info.IPv6Addresses.Count > 1)
                        {
                            info.IPv6Addresses.Sort(CompareIPv6Addresses);
                        }

                        if (ni.Supports(NetworkInterfaceComponent.IPv4))
                        {
                            try
                            {
                                IPv4InterfaceProperties v4Props = ipProps.GetIPv4Properties();
                                if (v4Props != null)
                                {
                                    info.IsDhcpEnabled = v4Props.IsDhcpEnabled;
                                    info.InterfaceIndex = v4Props.Index;
                                    if (v4Props.Mtu > 0 && !info.MtuIPv4.HasValue)
                                    {
                                        info.MtuIPv4 = v4Props.Mtu;
                                    }
                                }
                            }
                            catch
                            {
                            }
                        }

                        if (ni.Supports(NetworkInterfaceComponent.IPv6))
                        {
                            try
                            {
                                IPv6InterfaceProperties v6Props = ipProps.GetIPv6Properties();
                                if (v6Props != null)
                                {
                                    if (!info.InterfaceIndex.HasValue && v6Props.Index > 0)
                                    {
                                        info.InterfaceIndex = v6Props.Index;
                                    }
                                    if (v6Props.Mtu > 0 && !info.MtuIPv6.HasValue)
                                    {
                                        info.MtuIPv6 = v6Props.Mtu;
                                    }
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private static void CollectMsftNetAdapters(Dictionary<string, AdapterInfo> byGuid)
        {
            try
            {
                ManagementScope scope = new ManagementScope(@"root\StandardCimv2");
                ObjectQuery query = new ObjectQuery(
                    "SELECT Name, InterfaceDescription, InterfaceGuid, InterfaceIndex, " +
                    "HardwareInterface, Virtual, ConnectorPresent, NdisPhysicalMedium, " +
                    "InterfaceAdminStatus, InterfaceOperationalStatus, PermanentAddress, Hidden, VlanID FROM MSFT_NetAdapter");

                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        string guidRaw = GetStringProp(obj, "InterfaceGuid");
                        string id = NormalizeGuid(guidRaw);
                        if (string.IsNullOrEmpty(id))
                        {
                            continue;
                        }

                        bool isHidden = GetBoolProp(obj, "Hidden", false);
                        AdapterInfo info;
                        if (!byGuid.TryGetValue(id, out info))
                        {
                            if (isHidden)
                            {
                                continue;
                            }
                            info = new AdapterInfo();
                            info.Id = id;
                            info.Name = GetStringProp(obj, "Name");
                            info.Description = GetStringProp(obj, "InterfaceDescription");
                            int opStatus = GetIntProp(obj, "InterfaceOperationalStatus", 2);
                            info.IsUp = (opStatus == 1);
                            info.OperationalStatus = TranslateMsftOpStatus(opStatus);
                            info.StatusText = info.OperationalStatus;
                            byGuid[id] = info;
                        }

                        if (string.IsNullOrEmpty(info.Name))
                        {
                            info.Name = GetStringProp(obj, "Name");
                        }
                        if (string.IsNullOrEmpty(info.Description))
                        {
                            info.Description = GetStringProp(obj, "InterfaceDescription");
                        }

                        int ifIndex = GetIntProp(obj, "InterfaceIndex", -1);
                        if (ifIndex > 0 && !info.InterfaceIndex.HasValue)
                        {
                            info.InterfaceIndex = ifIndex;
                        }

                        info.IsHardware = GetBoolProp(obj, "HardwareInterface", info.IsHardware);
                        info.IsVirtual = GetBoolProp(obj, "Virtual", info.IsVirtual);
                        info.IsHidden = isHidden;
                        info.NdisPhysicalMedium = GetIntProp(obj, "NdisPhysicalMedium", info.NdisPhysicalMedium);

                        int adminStatus = GetIntProp(obj, "InterfaceAdminStatus", 1);
                        if (adminStatus == 2)
                        {
                            info.AdminDisabled = true;
                        }
                        int msftOp = GetIntProp(obj, "InterfaceOperationalStatus", -1);
                        if (msftOp == 6)
                        {
                            info.IsNotPresent = true;
                        }

                        int vlanId = GetIntProp(obj, "VlanID", 0);
                        if (vlanId > 0 && string.IsNullOrEmpty(info.VlanId))
                        {
                            info.VlanId = vlanId.ToString();
                        }

                        if (obj["ConnectorPresent"] != null)
                        {
                            info.ConnectorPresent = GetBoolProp(obj, "ConnectorPresent", false);
                        }

                        if (string.IsNullOrEmpty(info.MacAddress))
                        {
                            string permAddr = GetStringProp(obj, "PermanentAddress");
                            string formatted = FormatMacString(permAddr);
                            if (!string.IsNullOrEmpty(formatted))
                            {
                                info.MacAddress = formatted;
                                info.NormalizedMac = NormalizeMac(formatted);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore if MSFT_NetAdapter is unavailable
            }
        }

        private static void CollectWin32NetAdapterConfig(Dictionary<string, AdapterInfo> byGuid)
        {
            try
            {
                ManagementScope scope = new ManagementScope(@"root\cimv2");
                ObjectQuery query = new ObjectQuery(
                    "SELECT InterfaceIndex, SettingID, DHCPEnabled, DHCPServer, DHCPLeaseObtained, DHCPLeaseExpires " +
                    "FROM Win32_NetworkAdapterConfiguration WHERE SettingID IS NOT NULL");

                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        string id = NormalizeGuid(GetStringProp(obj, "SettingID"));
                        if (string.IsNullOrEmpty(id))
                        {
                            continue;
                        }

                        AdapterInfo info;
                        if (!byGuid.TryGetValue(id, out info))
                        {
                            continue;
                        }

                        if (!info.InterfaceIndex.HasValue)
                        {
                            int idx = GetIntProp(obj, "InterfaceIndex", -1);
                            if (idx > 0)
                            {
                                info.InterfaceIndex = idx;
                            }
                        }

                        if (obj["DHCPEnabled"] != null && !info.IsDhcpEnabled.HasValue)
                        {
                            info.IsDhcpEnabled = GetBoolProp(obj, "DHCPEnabled", false);
                        }

                        string dhcpServer = GetStringProp(obj, "DHCPServer");
                        if (!string.IsNullOrEmpty(dhcpServer) &&
                            dhcpServer != "255.255.255.255" &&
                            dhcpServer != "0.0.0.0")
                        {
                            info.DhcpServer = dhcpServer;
                        }

                        string leaseObt = FormatWmiDateTime(GetStringProp(obj, "DHCPLeaseObtained"));
                        if (!string.IsNullOrEmpty(leaseObt))
                        {
                            info.DhcpLeaseObtained = leaseObt;
                        }

                        string leaseExp = FormatWmiDateTime(GetStringProp(obj, "DHCPLeaseExpires"));
                        if (!string.IsNullOrEmpty(leaseExp))
                        {
                            info.DhcpLeaseExpires = leaseExp;
                        }
                    }
                }
            }
            catch
            {
                // Ignore if Win32_NetworkAdapterConfiguration query fails
            }
        }

        private static void CollectNetConnectionProfiles(Dictionary<string, AdapterInfo> byGuid)
        {
            Dictionary<int, AdapterInfo> byIndex = new Dictionary<int, AdapterInfo>();
            Dictionary<string, AdapterInfo> byName = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (AdapterInfo adapter in byGuid.Values)
            {
                if (adapter.InterfaceIndex.HasValue)
                {
                    byIndex[adapter.InterfaceIndex.Value] = adapter;
                }
                if (!string.IsNullOrEmpty(adapter.Name))
                {
                    byName[adapter.Name] = adapter;
                }
            }

            try
            {
                ManagementScope scope = new ManagementScope(@"root\StandardCimv2");
                ObjectQuery query = new ObjectQuery(
                    "SELECT Name, InterfaceAlias, InterfaceIndex, NetworkCategory, IPv4Connectivity, IPv6Connectivity " +
                    "FROM MSFT_NetConnectionProfile");

                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        int ifIndex = GetIntProp(obj, "InterfaceIndex", -1);
                        string alias = GetStringProp(obj, "InterfaceAlias");

                        AdapterInfo target = null;
                        if (ifIndex > 0)
                        {
                            byIndex.TryGetValue(ifIndex, out target);
                        }
                        if (target == null && !string.IsNullOrEmpty(alias))
                        {
                            byName.TryGetValue(alias, out target);
                        }
                        if (target == null)
                        {
                            continue;
                        }

                        string profileName = GetStringProp(obj, "Name");
                        int netCat = GetIntProp(obj, "NetworkCategory", -1);
                        int v4Conn = GetIntProp(obj, "IPv4Connectivity", 0);
                        int v6Conn = GetIntProp(obj, "IPv6Connectivity", 0);
                        int maxConn = Math.Max(v4Conn, v6Conn);

                        target.ProfileName = profileName;
                        if (netCat >= 0)
                        {
                            target.NetworkCategoryCode = netCat;
                            target.NetworkCategoryText = TranslateNetworkCategory(netCat);
                        }

                        string connLabel = TranslateConnectivity(maxConn);
                        if (!string.IsNullOrEmpty(profileName) &&
                            !string.Equals(profileName, "識別されていないネットワーク", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(profileName, "Unidentified network", StringComparison.OrdinalIgnoreCase))
                        {
                            target.ConnectivityText = string.Format("{0} ({1})", connLabel, profileName);
                        }
                        else
                        {
                            target.ConnectivityText = connLabel;
                        }
                    }
                }
            }
            catch
            {
                // Ignore if MSFT_NetConnectionProfile is unavailable
            }
        }

        private static void CollectAdapterVlanAdvancedProperties(Dictionary<string, AdapterInfo> byGuid)
        {
            Dictionary<string, AdapterInfo> byName = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (AdapterInfo adapter in byGuid.Values)
            {
                if (!string.IsNullOrEmpty(adapter.Name))
                {
                    byName[adapter.Name] = adapter;
                }
            }

            try
            {
                ManagementScope scope = new ManagementScope(@"root\StandardCimv2");
                ObjectQuery query = new ObjectQuery(
                    "SELECT Name, RegistryKeyword, DisplayValue, RegistryValue FROM MSFT_NetAdapterAdvancedPropertySettingData");

                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        string keyword = GetStringProp(obj, "RegistryKeyword");
                        if (!string.Equals(keyword, "VlanID", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(keyword, "VlanId", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(keyword, "RegVlanID", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string name = GetStringProp(obj, "Name");
                        AdapterInfo target;
                        if (string.IsNullOrEmpty(name) || !byName.TryGetValue(name, out target))
                        {
                            continue;
                        }

                        if (!string.IsNullOrEmpty(target.VlanId))
                        {
                            continue;
                        }

                        string dispVal = GetStringProp(obj, "DisplayValue").Trim();
                        int parsed;
                        if (int.TryParse(dispVal, out parsed) && parsed > 0)
                        {
                            target.VlanId = parsed.ToString();
                            continue;
                        }

                        string[] regVals = obj["RegistryValue"] as string[];
                        if (regVals != null && regVals.Length > 0 && int.TryParse(regVals[0], out parsed) && parsed > 0)
                        {
                            target.VlanId = parsed.ToString();
                        }
                    }
                }
            }
            catch
            {
                // Ignore if advanced property setting data is unavailable
            }
        }

        private static void CollectNetIpInterfaceMtu(Dictionary<string, AdapterInfo> byGuid)
        {
            Dictionary<int, AdapterInfo> byIndex = new Dictionary<int, AdapterInfo>();
            Dictionary<string, AdapterInfo> byName = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (AdapterInfo adapter in byGuid.Values)
            {
                if (adapter.InterfaceIndex.HasValue)
                {
                    byIndex[adapter.InterfaceIndex.Value] = adapter;
                }
                if (!string.IsNullOrEmpty(adapter.Name))
                {
                    byName[adapter.Name] = adapter;
                }
            }

            try
            {
                ManagementScope scope = new ManagementScope(@"root\StandardCimv2");
                ObjectQuery query = new ObjectQuery(
                    "SELECT InterfaceIndex, InterfaceAlias, AddressFamily, NlMtu FROM MSFT_NetIPInterface");

                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, query))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        int ifIndex = GetIntProp(obj, "InterfaceIndex", -1);
                        string alias = GetStringProp(obj, "InterfaceAlias");

                        AdapterInfo target = null;
                        if (ifIndex > 0)
                        {
                            byIndex.TryGetValue(ifIndex, out target);
                        }
                        if (target == null && !string.IsNullOrEmpty(alias))
                        {
                            byName.TryGetValue(alias, out target);
                        }
                        if (target == null)
                        {
                            continue;
                        }

                        int family = GetIntProp(obj, "AddressFamily", 0);
                        int mtu = GetIntProp(obj, "NlMtu", 0);
                        if (mtu <= 0)
                        {
                            continue;
                        }

                        if (family == 2)
                        {
                            target.MtuIPv4 = mtu;
                        }
                        else if (family == 23)
                        {
                            target.MtuIPv6 = mtu;
                        }
                    }
                }
            }
            catch
            {
                // Ignore if MSFT_NetIPInterface is unavailable
            }
        }

        private static void CollectWifiInterfaces(Dictionary<string, AdapterInfo> byGuid)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "netsh.exe";
                psi.Arguments = "wlan show interfaces";
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;

                byte[] rawBytes;
                using (Process proc = Process.Start(psi))
                using (MemoryStream ms = new MemoryStream())
                {
                    proc.StandardOutput.BaseStream.CopyTo(ms);
                    proc.WaitForExit(5000);
                    rawBytes = ms.ToArray();
                }

                string output;
                try
                {
                    output = new UTF8Encoding(false, true).GetString(rawBytes);
                }
                catch
                {
                    try
                    {
                        int oemCp = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
                        output = Encoding.GetEncoding(oemCp).GetString(rawBytes);
                    }
                    catch
                    {
                        output = Encoding.Default.GetString(rawBytes);
                    }
                }

                List<WifiInfo> wifiList = ParseNetshWlanOutput(output);
                if (wifiList.Count == 0)
                {
                    return;
                }

                Dictionary<string, AdapterInfo> byName = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (AdapterInfo adapter in byGuid.Values)
                {
                    if (!string.IsNullOrEmpty(adapter.Name))
                    {
                        byName[adapter.Name] = adapter;
                    }
                }

                foreach (WifiInfo w in wifiList)
                {
                    AdapterInfo target = null;
                    string normGuid = NormalizeGuid(w.Guid);
                    if (!string.IsNullOrEmpty(normGuid))
                    {
                        byGuid.TryGetValue(normGuid, out target);
                    }
                    if (target == null && !string.IsNullOrEmpty(w.Name))
                    {
                        byName.TryGetValue(w.Name, out target);
                    }
                    if (target != null)
                    {
                        target.Wifi = w;
                    }
                }
            }
            catch
            {
                // Ignore if WLAN AutoConfig service is absent or netsh fails
            }
        }

        public static List<WifiInfo> ParseNetshWlanOutput(string output)
        {
            List<WifiInfo> list = new List<WifiInfo>();
            if (string.IsNullOrWhiteSpace(output))
            {
                return list;
            }

            WifiInfo current = null;
            string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();
                int colonIdx = trimmed.IndexOf(':');
                if (colonIdx <= 0)
                {
                    continue;
                }

                string key = trimmed.Substring(0, colonIdx).Trim();
                string val = trimmed.Substring(colonIdx + 1).Trim();

                if (string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "名前", StringComparison.OrdinalIgnoreCase))
                {
                    if (current != null && current.HasAnyData())
                    {
                        FinalizeWifiInfo(current);
                        list.Add(current);
                    }
                    current = new WifiInfo();
                    current.Name = val;
                    continue;
                }

                if (current == null)
                {
                    continue;
                }

                if (string.Equals(key, "GUID", StringComparison.OrdinalIgnoreCase))
                {
                    current.Guid = val;
                }
                else if (string.Equals(key, "State", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "状態", StringComparison.OrdinalIgnoreCase))
                {
                    current.State = val;
                }
                else if (string.Equals(key, "SSID", StringComparison.OrdinalIgnoreCase))
                {
                    current.Ssid = val;
                }
                else if (string.Equals(key, "AP BSSID", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "BSSID", StringComparison.OrdinalIgnoreCase))
                {
                    current.Bssid = val;
                }
                else if (string.Equals(key, "Band", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "バンド", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "帯域", StringComparison.OrdinalIgnoreCase))
                {
                    current.Band = val;
                }
                else if (string.Equals(key, "Channel", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "チャネル", StringComparison.OrdinalIgnoreCase))
                {
                    current.Channel = val;
                }
                else if (string.Equals(key, "Radio type", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "無線の種類", StringComparison.OrdinalIgnoreCase))
                {
                    current.RadioType = val;
                }
                else if (string.Equals(key, "Authentication", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "認証", StringComparison.OrdinalIgnoreCase))
                {
                    current.Authentication = val;
                }
                else if (string.Equals(key, "Cipher", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "暗号", StringComparison.OrdinalIgnoreCase))
                {
                    current.Cipher = val;
                }
                else if (string.Equals(key, "Receive rate (Mbps)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "受信速度 (Mbps)", StringComparison.OrdinalIgnoreCase))
                {
                    current.ReceiveRateMbps = val;
                }
                else if (string.Equals(key, "Transmit rate (Mbps)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "送信速度 (Mbps)", StringComparison.OrdinalIgnoreCase))
                {
                    current.TransmitRateMbps = val;
                }
                else if (string.Equals(key, "Signal", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "シグナル", StringComparison.OrdinalIgnoreCase))
                {
                    current.SignalPercent = val;
                }
                else if (string.Equals(key, "Rssi", StringComparison.OrdinalIgnoreCase))
                {
                    current.RssiDbm = val;
                }
            }

            if (current != null && current.HasAnyData())
            {
                FinalizeWifiInfo(current);
                list.Add(current);
            }

            return list;
        }

        private static void FinalizeWifiInfo(WifiInfo w)
        {
            if (string.IsNullOrEmpty(w.Band) && !string.IsNullOrEmpty(w.Channel))
            {
                int ch;
                if (int.TryParse(w.Channel, out ch))
                {
                    if (ch >= 1 && ch <= 14)
                    {
                        w.Band = "2.4 GHz";
                    }
                    else if (ch >= 32 && ch <= 177)
                    {
                        w.Band = "5 GHz";
                    }
                }
            }
        }

        private static string ComputeAdapterStatusText(AdapterInfo adapter)
        {
            if (adapter.AdminDisabled)
            {
                return "無効";
            }
            if (adapter.IsNotPresent || string.Equals(adapter.OperationalStatus, "NotPresent", StringComparison.OrdinalIgnoreCase))
            {
                return "未装着";
            }
            if (adapter.IsUp)
            {
                return adapter.IsApipa ? "有効 (APIPA)" : "有効";
            }
            return "未接続";
        }

        private static string TranslateConnectivity(int code)
        {
            switch (code)
            {
                case 4:
                    return "インターネット";
                case 3:
                    return "ローカル ネットワーク";
                case 2:
                    return "サブネット";
                case 1:
                    return "アクセスなし";
                case 0:
                default:
                    return "切断";
            }
        }

        private static string TranslateNetworkCategory(int category)
        {
            switch (category)
            {
                case 0:
                    return "パブリック";
                case 1:
                    return "プライベート";
                case 2:
                    return "ドメイン";
                default:
                    return "-";
            }
        }

        public static List<HyperVSwitchInfo> CollectHyperVSwitches(out string errorMessage)
        {
            errorMessage = string.Empty;
            Dictionary<string, HyperVSwitchInfo> switchesById = new Dictionary<string, HyperVSwitchInfo>(StringComparer.OrdinalIgnoreCase);

            // 1. Read Hyper-V WMI root\virtualization\v2
            try
            {
                ManagementScope scope = new ManagementScope(@"root\virtualization\v2");
                scope.Connect();

                // Switches
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch")))
                using (ManagementObjectCollection swResults = searcher.Get())
                {
                    foreach (ManagementObject swObj in swResults)
                    {
                        string swId = NormalizeGuid(GetStringProp(swObj, "Name"));
                        if (string.IsNullOrEmpty(swId))
                        {
                            continue;
                        }

                        HyperVSwitchInfo sw = new HyperVSwitchInfo();
                        sw.SwitchId = swId;
                        sw.Name = GetStringProp(swObj, "ElementName");
                        sw.SwitchType = HyperVSwitchType.Private;
                        switchesById[swId] = sw;
                    }
                }

                // External Ethernet Ports (bound physical NICs)
                Dictionary<string, string> extPortGuidByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> extPortNameByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> extPortMacByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                using (ManagementObjectSearcher extSearcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT __PATH, DeviceID, Name, ElementName, PermanentAddress FROM Msvm_ExternalEthernetPort")))
                using (ManagementObjectCollection extResults = extSearcher.Get())
                {
                    foreach (ManagementObject extObj in extResults)
                    {
                        string path = GetStringProp(extObj, "__PATH");
                        string devId = GetStringProp(extObj, "DeviceID");
                        string guid = NormalizeGuid(devId);
                        string name = GetStringProp(extObj, "ElementName");
                        if (string.IsNullOrEmpty(name))
                        {
                            name = GetStringProp(extObj, "Name");
                        }
                        string mac = FormatMacString(GetStringProp(extObj, "PermanentAddress"));

                        if (!string.IsNullOrEmpty(path))
                        {
                            extPortGuidByPath[path] = guid;
                            extPortNameByPath[path] = name;
                            extPortMacByPath[path] = mac;
                        }
                    }
                }

                // Internal Ethernet Ports (host vEthernet adapters)
                Dictionary<string, string> intPortGuidByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (ManagementObjectCollection intResults = extSearcherSafe(scope,
                    "SELECT __PATH, DeviceID, Name, ElementName FROM Msvm_InternalEthernetPort"))
                {
                    if (intResults != null)
                    {
                        foreach (ManagementObject intObj in intResults)
                        {
                            string path = GetStringProp(intObj, "__PATH");
                            string devId = GetStringProp(intObj, "DeviceID");
                            string guid = NormalizeGuid(devId);
                            if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
                            {
                                intPortGuidByPath[path] = guid;
                            }
                        }
                    }
                }

                // Virtual Machines (Msvm_ComputerSystem)
                Dictionary<string, string> vmNameByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> vmStateByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (ManagementObjectCollection vmResults = extSearcherSafe(scope,
                    "SELECT Name, ElementName, EnabledState FROM Msvm_ComputerSystem"))
                {
                    if (vmResults != null)
                    {
                        foreach (ManagementObject vmObj in vmResults)
                        {
                            string vmGuid = NormalizeGuid(GetStringProp(vmObj, "Name"));
                            if (string.IsNullOrEmpty(vmGuid))
                            {
                                continue;
                            }
                            vmNameByGuid[vmGuid] = GetStringProp(vmObj, "ElementName");
                            vmStateByGuid[vmGuid] = TranslateVmEnabledState(GetIntProp(vmObj, "EnabledState", 0));
                        }
                    }
                }

                // VLAN settings per port allocation (Msvm_EthernetSwitchPortVlanSettingData)
                Dictionary<string, string> vlanByPortAllocId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (ManagementObjectCollection vlanResults = extSearcherSafe(scope,
                    "SELECT InstanceID, OperationMode, AccessVlanId, NativeVlanId, TrunkVlanIdArray FROM Msvm_EthernetSwitchPortVlanSettingData"))
                {
                    if (vlanResults != null)
                    {
                        foreach (ManagementObject vlanObj in vlanResults)
                        {
                            string vlanInstId = GetStringProp(vlanObj, "InstanceID");
                            string portAllocKey = StripLastPathSegment(vlanInstId);
                            if (string.IsNullOrEmpty(portAllocKey))
                            {
                                continue;
                            }
                            string vlanText = FormatHyperVVlanSetting(vlanObj);
                            if (!string.IsNullOrEmpty(vlanText))
                            {
                                vlanByPortAllocId[portAllocKey] = vlanText;
                            }
                        }
                    }
                }

                // Port allocation settings link switch <-> external/internal port AND VM NIC <-> switch
                using (ManagementObjectSearcher allocSearcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT InstanceID, ElementName, HostResource FROM Msvm_EthernetPortAllocationSettingData")))
                using (ManagementObjectCollection allocResults = allocSearcher.Get())
                {
                    foreach (ManagementObject allocObj in allocResults)
                    {
                        string instId = GetStringProp(allocObj, "InstanceID");
                        string elemName = GetStringProp(allocObj, "ElementName");
                        string ownerId = ExtractSwitchIdFromInstanceId(instId);
                        if (string.IsNullOrEmpty(ownerId))
                        {
                            continue;
                        }

                        string[] hostRes = allocObj["HostResource"] as string[];
                        if (hostRes == null)
                        {
                            continue;
                        }

                        string portVlan;
                        vlanByPortAllocId.TryGetValue(instId, out portVlan);

                        HyperVSwitchInfo sw;
                        if (switchesById.TryGetValue(ownerId, out sw))
                        {
                            foreach (string hr in hostRes)
                            {
                                if (string.IsNullOrEmpty(hr))
                                {
                                    continue;
                                }

                                string extGuid;
                                if (TryLookupByPathOrId(extPortGuidByPath, hr, out extGuid))
                                {
                                    sw.SwitchType = HyperVSwitchType.External;
                                    if (string.IsNullOrEmpty(sw.ExternalNicGuid) && !string.IsNullOrEmpty(extGuid))
                                    {
                                        sw.ExternalNicGuid = extGuid;
                                    }
                                    string extName;
                                    if (TryLookupByPathOrId(extPortNameByPath, hr, out extName) && !string.IsNullOrEmpty(extName))
                                    {
                                        sw.ExternalNicName = extName;
                                    }
                                    string extMac;
                                    if (TryLookupByPathOrId(extPortMacByPath, hr, out extMac) && !string.IsNullOrEmpty(extMac))
                                    {
                                        sw.ExternalNicMac = extMac;
                                    }
                                }
                                else
                                {
                                    string intGuid;
                                    if (TryLookupByPathOrId(intPortGuidByPath, hr, out intGuid))
                                    {
                                        if (sw.SwitchType == HyperVSwitchType.Private)
                                        {
                                            sw.SwitchType = HyperVSwitchType.Internal;
                                        }
                                        if (!string.IsNullOrEmpty(intGuid) && !sw.InternalNicGuids.Contains(intGuid))
                                        {
                                            sw.InternalNicGuids.Add(intGuid);
                                        }
                                        if (!string.IsNullOrEmpty(portVlan) && string.IsNullOrEmpty(sw.HostVlanText))
                                        {
                                            sw.HostVlanText = portVlan;
                                        }
                                    }
                                }
                            }
                            continue;
                        }

                        // Check if this allocation belongs to a VM NIC connected to a switch
                        string vmName;
                        if (vmNameByGuid.TryGetValue(ownerId, out vmName))
                        {
                            foreach (string hr in hostRes)
                            {
                                string hrGuid = NormalizeGuid(hr);
                                HyperVSwitchInfo targetSwitch;
                                if (!string.IsNullOrEmpty(hrGuid) && switchesById.TryGetValue(hrGuid, out targetSwitch))
                                {
                                    HyperVVmConnectionInfo vmConn = new HyperVVmConnectionInfo();
                                    vmConn.VmId = ownerId;
                                    vmConn.VmName = vmName;
                                    string vmState;
                                    vmConn.VmStateText = vmStateByGuid.TryGetValue(ownerId, out vmState) ? vmState : "不明";
                                    vmConn.NicName = elemName;
                                    vmConn.VlanText = portVlan ?? string.Empty;
                                    targetSwitch.ConnectedVms.Add(vmConn);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch (ManagementException mex)
            {
                // If Hyper-V WMI namespace is not installed on this edition/machine, treat as 0 switches
                if (mex.ErrorCode == ManagementStatus.InvalidNamespace)
                {
                    return new List<HyperVSwitchInfo>();
                }
                errorMessage = mex.Message;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }

            // 2. Supplement / merge from vmsmp registry (reliable for unplugged external NICs & Default Switch / WSL)
            MergeVmsmpRegistry(switchesById);

            return new List<HyperVSwitchInfo>(switchesById.Values);
        }

        private static ManagementObjectCollection extSearcherSafe(ManagementScope scope, string queryStr)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(queryStr)))
                {
                    return s.Get();
                }
            }
            catch
            {
                return null;
            }
        }

        private static void MergeVmsmpRegistry(Dictionary<string, HyperVSwitchInfo> switchesById)
        {
            try
            {
                using (RegistryKey switchListKey = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\vmsmp\parameters\SwitchList"))
                {
                    if (switchListKey != null)
                    {
                        foreach (string subName in switchListKey.GetSubKeyNames())
                        {
                            string swId = NormalizeGuid(subName);
                            if (string.IsNullOrEmpty(swId))
                            {
                                continue;
                            }

                            using (RegistryKey subKey = switchListKey.OpenSubKey(subName))
                            {
                                if (subKey == null)
                                {
                                    continue;
                                }
                                string friendly = subKey.GetValue("FriendlyName") as string;
                                HyperVSwitchInfo sw;
                                if (!switchesById.TryGetValue(swId, out sw))
                                {
                                    sw = new HyperVSwitchInfo();
                                    sw.SwitchId = swId;
                                    sw.Name = friendly ?? subName;
                                    sw.SwitchType = HyperVSwitchType.Private;
                                    switchesById[swId] = sw;
                                }
                                else if (string.IsNullOrEmpty(sw.Name) && !string.IsNullOrEmpty(friendly))
                                {
                                    sw.Name = friendly;
                                }
                            }
                        }
                    }
                }

                using (RegistryKey nicListKey = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\vmsmp\parameters\NicList"))
                {
                    if (nicListKey != null)
                    {
                        foreach (string subName in nicListKey.GetSubKeyNames())
                        {
                            using (RegistryKey subKey = nicListKey.OpenSubKey(subName))
                            {
                                if (subKey == null)
                                {
                                    continue;
                                }
                                string swId = NormalizeGuid(subKey.GetValue("SwitchName") as string);
                                if (string.IsNullOrEmpty(swId))
                                {
                                    continue;
                                }

                                HyperVSwitchInfo sw;
                                if (!switchesById.TryGetValue(swId, out sw))
                                {
                                    continue;
                                }

                                object nicTypeObj = subKey.GetValue("NicType");
                                int nicType = nicTypeObj != null ? Convert.ToInt32(nicTypeObj) : 0;
                                string friendly = subKey.GetValue("FriendlyName") as string;

                                if (nicType == 2)
                                {
                                    // External physical NIC bound to switch
                                    sw.SwitchType = HyperVSwitchType.External;
                                    string extGuid = NormalizeGuid(subName);
                                    if (string.IsNullOrEmpty(sw.ExternalNicGuid) && !string.IsNullOrEmpty(extGuid))
                                    {
                                        sw.ExternalNicGuid = extGuid;
                                    }
                                    if (string.IsNullOrEmpty(sw.ExternalNicName) && !string.IsNullOrEmpty(friendly))
                                    {
                                        sw.ExternalNicName = friendly;
                                    }
                                }
                                else if (nicType == 1)
                                {
                                    // Host virtual NIC (vEthernet)
                                    if (sw.SwitchType == HyperVSwitchType.Private)
                                    {
                                        sw.SwitchType = HyperVSwitchType.Internal;
                                    }
                                    string devGuid = NormalizeGuid(subKey.GetValue("DeviceGuid") as string);
                                    if (!string.IsNullOrEmpty(devGuid) && !sw.InternalNicGuids.Contains(devGuid))
                                    {
                                        sw.InternalNicGuids.Add(devGuid);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Registry may be unreadable on non-Hyper-V systems
            }
        }

        public static List<DisplayNode> BuildFlatList(List<AdapterInfo> adapters)
        {
            List<AdapterInfo> sorted = new List<AdapterInfo>(adapters);
            sorted.Sort(CompareAdapters);

            List<DisplayNode> nodes = new List<DisplayNode>();
            foreach (AdapterInfo adapter in sorted)
            {
                nodes.Add(CreateAdapterNode(adapter, 0));
            }
            return nodes;
        }

        public static List<DisplayNode> BuildNestedTree(
            List<AdapterInfo> adapters,
            List<HyperVSwitchInfo> switches)
        {
            Dictionary<string, AdapterInfo> adapterByGuid = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (AdapterInfo a in adapters)
            {
                if (!string.IsNullOrEmpty(a.Id))
                {
                    adapterByGuid[a.Id] = a;
                }
            }

            HashSet<string> placedAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<HyperVSwitchInfo>> switchesByPhysicalId =
                new Dictionary<string, List<HyperVSwitchInfo>>(StringComparer.OrdinalIgnoreCase);
            List<HyperVSwitchInfo> orphanExternalSwitches = new List<HyperVSwitchInfo>();
            List<HyperVSwitchInfo> nonExternalSwitches = new List<HyperVSwitchInfo>();

            foreach (HyperVSwitchInfo sw in switches)
            {
                if (sw.SwitchType == HyperVSwitchType.External)
                {
                    AdapterInfo parentNic = FindExternalPhysicalAdapter(adapters, adapterByGuid, sw);
                    if (parentNic != null)
                    {
                        List<HyperVSwitchInfo> list;
                        if (!switchesByPhysicalId.TryGetValue(parentNic.Id, out list))
                        {
                            list = new List<HyperVSwitchInfo>();
                            switchesByPhysicalId[parentNic.Id] = list;
                        }
                        list.Add(sw);
                    }
                    else
                    {
                        orphanExternalSwitches.Add(sw);
                    }
                }
                else
                {
                    nonExternalSwitches.Add(sw);
                }
            }

            List<DisplayNode> roots = new List<DisplayNode>();

            // 1. Physical adapters that host External Hyper-V switches, and remaining adapters sorted cleanly
            List<AdapterInfo> sortedAdapters = new List<AdapterInfo>(adapters);
            sortedAdapters.Sort(CompareAdapters);

            // First emit physical adapters (including those with external switches attached)
            foreach (AdapterInfo adapter in sortedAdapters)
            {
                List<HyperVSwitchInfo> hostedSwitches;
                if (switchesByPhysicalId.TryGetValue(adapter.Id, out hostedSwitches))
                {
                    DisplayNode physNode = CreateAdapterNode(adapter, 0);
                    placedAdapterIds.Add(adapter.Id);

                    foreach (HyperVSwitchInfo sw in hostedSwitches)
                    {
                        DisplayNode swNode = CreateSwitchNode(sw, 1);
                        AttachInternalVethernets(swNode, sw, adapters, adapterByGuid, placedAdapterIds, 2);
                        physNode.Children.Add(swNode);
                    }
                    roots.Add(physNode);
                }
            }

            // 2. External switches whose physical NIC is currently unplugged/missing -> create placeholder parent
            foreach (HyperVSwitchInfo sw in orphanExternalSwitches)
            {
                string physLabel = !string.IsNullOrEmpty(sw.ExternalNicName)
                    ? string.Format("{0} (未装着)", sw.ExternalNicName)
                    : "物理 NIC (未装着 / 未接続)";

                DisplayNode placeholder = new DisplayNode();
                placeholder.NodeKind = NodeKind.OfflinePhysicalPlaceholder;
                placeholder.Depth = 0;
                placeholder.Label = physLabel;
                placeholder.Category = AdapterCategory.PhysicalEthernet;
                placeholder.StatusText = "未装着";
                placeholder.IsUp = false;

                DisplayNode swNode = CreateSwitchNode(sw, 1);
                AttachInternalVethernets(swNode, sw, adapters, adapterByGuid, placedAdapterIds, 2);
                placeholder.Children.Add(swNode);
                roots.Add(placeholder);
            }

            // 3. Internal and Private Hyper-V switches
            nonExternalSwitches.Sort(delegate(HyperVSwitchInfo a, HyperVSwitchInfo b)
            {
                int cmp = ((int)a.SwitchType).CompareTo((int)b.SwitchType);
                if (cmp != 0)
                {
                    return cmp;
                }
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            foreach (HyperVSwitchInfo sw in nonExternalSwitches)
            {
                DisplayNode swNode = CreateSwitchNode(sw, 0);
                AttachInternalVethernets(swNode, sw, adapters, adapterByGuid, placedAdapterIds, 1);
                roots.Add(swNode);
            }

            // 4. All remaining unplaced adapters
            foreach (AdapterInfo adapter in sortedAdapters)
            {
                if (!placedAdapterIds.Contains(adapter.Id))
                {
                    roots.Add(CreateAdapterNode(adapter, 0));
                    placedAdapterIds.Add(adapter.Id);
                }
            }

            return roots;
        }

        private static void AttachInternalVethernets(
            DisplayNode swNode,
            HyperVSwitchInfo sw,
            List<AdapterInfo> adapters,
            Dictionary<string, AdapterInfo> adapterByGuid,
            HashSet<string> placedAdapterIds,
            int childDepth)
        {
            List<AdapterInfo> matched = new List<AdapterInfo>();

            foreach (string nicGuid in sw.InternalNicGuids)
            {
                AdapterInfo found;
                if (adapterByGuid.TryGetValue(nicGuid, out found) && !placedAdapterIds.Contains(found.Id))
                {
                    matched.Add(found);
                }
            }

            // Fallback match by vEthernet (<SwitchName>)
            if (matched.Count == 0 && !string.IsNullOrEmpty(sw.Name))
            {
                string expectedName = string.Format("vEthernet ({0})", sw.Name);
                foreach (AdapterInfo a in adapters)
                {
                    if (!placedAdapterIds.Contains(a.Id) &&
                        string.Equals(a.Name, expectedName, StringComparison.OrdinalIgnoreCase))
                    {
                        matched.Add(a);
                    }
                }
            }

            matched.Sort(CompareAdapters);
            foreach (AdapterInfo child in matched)
            {
                child.BoundSwitch = sw;
                child.BoundSwitchName = sw.Name;
                child.BoundSwitchType = sw.GetSwitchTypeJapanese();
                if (string.IsNullOrEmpty(child.VlanId) && !string.IsNullOrEmpty(sw.HostVlanText))
                {
                    child.VlanId = sw.HostVlanText;
                }
                swNode.Children.Add(CreateAdapterNode(child, childDepth));
                placedAdapterIds.Add(child.Id);
            }
        }

        private static AdapterInfo FindExternalPhysicalAdapter(
            List<AdapterInfo> adapters,
            Dictionary<string, AdapterInfo> adapterByGuid,
            HyperVSwitchInfo sw)
        {
            if (!string.IsNullOrEmpty(sw.ExternalNicGuid))
            {
                AdapterInfo byId;
                if (adapterByGuid.TryGetValue(sw.ExternalNicGuid, out byId))
                {
                    return byId;
                }
            }

            string swMac = NormalizeMac(sw.ExternalNicMac);
            if (!string.IsNullOrEmpty(swMac))
            {
                foreach (AdapterInfo a in adapters)
                {
                    if ((a.Category == AdapterCategory.PhysicalEthernet || a.Category == AdapterCategory.PhysicalWifi) &&
                        string.Equals(a.NormalizedMac, swMac, StringComparison.OrdinalIgnoreCase))
                    {
                        return a;
                    }
                }
            }

            if (!string.IsNullOrEmpty(sw.ExternalNicName))
            {
                foreach (AdapterInfo a in adapters)
                {
                    if ((a.Category == AdapterCategory.PhysicalEthernet || a.Category == AdapterCategory.PhysicalWifi) &&
                        string.Equals(a.Description, sw.ExternalNicName, StringComparison.OrdinalIgnoreCase))
                    {
                        return a;
                    }
                }
            }

            return null;
        }

        private static DisplayNode CreateAdapterNode(AdapterInfo adapter, int depth)
        {
            DisplayNode node = new DisplayNode();
            node.NodeKind = NodeKind.Adapter;
            node.Depth = depth;
            node.Label = adapter.Name;
            node.Category = adapter.Category;
            node.StatusText = adapter.StatusText;
            node.IsUp = adapter.IsUp;
            node.IsApipa = adapter.IsApipa;
            node.Adapter = adapter;
            return node;
        }

        private static DisplayNode CreateSwitchNode(HyperVSwitchInfo sw, int depth)
        {
            DisplayNode node = new DisplayNode();
            node.NodeKind = NodeKind.HyperVSwitch;
            node.Depth = depth;
            node.Label = string.Format("[Hyper-V Switch] {0}", sw.Name);
            node.Category = sw.GetCategory();
            node.StatusText = sw.GetSwitchTypeJapanese();
            node.IsUp = true;
            node.IsApipa = false;
            node.Switch = sw;
            return node;
        }

        public static List<DisplayNode> FlattenForDisplay(
            List<DisplayNode> roots,
            bool showDown,
            bool showLoopbackTunnel,
            string searchText)
        {
            return FlattenForDisplay(roots, showDown, showLoopbackTunnel, searchText, null);
        }

        public static List<DisplayNode> FlattenForDisplay(
            List<DisplayNode> roots,
            bool showDown,
            bool showLoopbackTunnel,
            string searchText,
            HashSet<AdapterCategory> enabledCategories)
        {
            string query = string.IsNullOrWhiteSpace(searchText) ? string.Empty : searchText.Trim();
            List<DisplayNode> visibleRoots = new List<DisplayNode>();

            foreach (DisplayNode root in roots)
            {
                List<DisplayNode> filtered = FilterNodeRecursive(root, showDown, showLoopbackTunnel, query, enabledCategories);
                visibleRoots.AddRange(filtered);
            }

            List<DisplayNode> output = new List<DisplayNode>();
            for (int i = 0; i < visibleRoots.Count; i++)
            {
                AppendWithPrefixes(visibleRoots[i], string.Empty, true, i == visibleRoots.Count - 1, output);
            }
            return output;
        }

        private static List<DisplayNode> FilterNodeRecursive(
            DisplayNode node,
            bool showDown,
            bool showLoopbackTunnel,
            string query,
            HashSet<AdapterCategory> enabledCategories)
        {
            List<DisplayNode> visibleChildren = new List<DisplayNode>();
            foreach (DisplayNode child in node.Children)
            {
                List<DisplayNode> filteredChildren = FilterNodeRecursive(
                    child,
                    showDown,
                    showLoopbackTunnel,
                    query,
                    enabledCategories);
                visibleChildren.AddRange(filteredChildren);
            }

            if (!MatchesCategoryAndStatus(node, showDown, showLoopbackTunnel, enabledCategories))
            {
                return visibleChildren;
            }

            bool selfMatchesQuery = MatchesSearchQuery(node, query);
            if (!selfMatchesQuery && visibleChildren.Count == 0)
            {
                return new List<DisplayNode>();
            }

            DisplayNode copy = new DisplayNode();
            copy.NodeKind = node.NodeKind;
            copy.Depth = node.Depth;
            copy.Label = node.Label;
            copy.Category = node.Category;
            copy.StatusText = node.StatusText;
            copy.IsUp = node.IsUp;
            copy.IsApipa = node.IsApipa;
            copy.Adapter = node.Adapter;
            copy.Switch = node.Switch;
            copy.Children = visibleChildren;
            return new List<DisplayNode> { copy };
        }

        private static bool MatchesCategoryAndStatus(
            DisplayNode node,
            bool showDown,
            bool showLoopbackTunnel,
            HashSet<AdapterCategory> enabledCategories)
        {
            bool isLoopbackOrTunnel =
                (node.Adapter != null && node.Adapter.IsLoopbackOrTunnel) ||
                node.Category == AdapterCategory.LoopbackOrTunnel;

            if (isLoopbackOrTunnel)
            {
                if (!showLoopbackTunnel)
                {
                    return false;
                }
                if (!showDown && !node.IsUp)
                {
                    return false;
                }
                return true;
            }

            if (!showDown)
            {
                if ((node.NodeKind == NodeKind.Adapter && node.Adapter != null && !node.Adapter.IsUp) ||
                    node.NodeKind == NodeKind.OfflinePhysicalPlaceholder)
                {
                    return false;
                }
            }

            if (enabledCategories != null && !enabledCategories.Contains(node.Category))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesSearchQuery(DisplayNode node, string query)
        {
            if (string.IsNullOrEmpty(query))
            {
                return true;
            }

            if (ContainsIgnoreCase(node.Label, query) ||
                ContainsIgnoreCase(node.StatusText, query) ||
                ContainsIgnoreCase(DisplayHelpers.GetCategoryDisplayName(node.Category), query))
            {
                return true;
            }

            if (node.Adapter != null)
            {
                AdapterInfo a = node.Adapter;
                if (ContainsIgnoreCase(a.Description, query) ||
                    ContainsIgnoreCase(a.MacAddress, query) ||
                    ContainsIgnoreCase(a.GetAllIpsMultiline(), query) ||
                    ContainsIgnoreCase(a.GetGatewaySummary(), query) ||
                    ContainsIgnoreCase(a.ConnectivityText, query) ||
                    ContainsIgnoreCase(a.NetworkCategoryText, query) ||
                    ContainsIgnoreCase(a.ProfileName, query) ||
                    ContainsIgnoreCase(a.SpeedText, query) ||
                    ContainsIgnoreCase(a.DhcpServer, query) ||
                    ContainsIgnoreCase(a.VlanId, query) ||
                    (a.Wifi != null && ContainsIgnoreCase(a.Wifi.Ssid, query)) ||
                    ContainsIgnoreCase(a.BoundSwitchName, query))
                {
                    return true;
                }
            }

            if (node.Switch != null)
            {
                if (ContainsIgnoreCase(node.Switch.ExternalNicName, query) ||
                    ContainsIgnoreCase(node.Switch.SwitchId, query))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AppendWithPrefixes(
            DisplayNode node,
            string indent,
            bool isRoot,
            bool isLast,
            List<DisplayNode> output)
        {
            if (isRoot)
            {
                node.TreePrefix = string.Empty;
            }
            else
            {
                node.TreePrefix = indent + (isLast ? "└─ " : "├─ ");
            }

            output.Add(node);

            string childIndent = isRoot ? "  " : indent + (isLast ? "   " : "│  ");
            for (int i = 0; i < node.Children.Count; i++)
            {
                AppendWithPrefixes(
                    node.Children[i],
                    childIndent,
                    false,
                    i == node.Children.Count - 1,
                    output);
            }
        }

        private static AdapterCategory ClassifyAdapter(AdapterInfo adapter, NetworkInterfaceType? niType)
        {
            string name = adapter.Name ?? string.Empty;
            string desc = adapter.Description ?? string.Empty;

            if (niType.HasValue && (niType.Value == NetworkInterfaceType.Loopback || niType.Value == NetworkInterfaceType.Tunnel))
            {
                return AdapterCategory.LoopbackOrTunnel;
            }
            if (ContainsIgnoreCase(desc, "Loopback") ||
                ContainsIgnoreCase(desc, "Teredo") ||
                ContainsIgnoreCase(desc, "6to4") ||
                ContainsIgnoreCase(desc, "IP-HTTPS") ||
                ContainsIgnoreCase(name, "Loopback"))
            {
                return AdapterCategory.LoopbackOrTunnel;
            }

            if (name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                ContainsIgnoreCase(desc, "Hyper-V Virtual Ethernet Adapter"))
            {
                return AdapterCategory.HyperVVirtualAdapter;
            }

            if (adapter.NdisPhysicalMedium == 10 ||
                ContainsIgnoreCase(desc, "Bluetooth") ||
                ContainsIgnoreCase(name, "Bluetooth"))
            {
                return AdapterCategory.Bluetooth;
            }

            if ((niType.HasValue && niType.Value == NetworkInterfaceType.Ppp) ||
                ContainsIgnoreCase(desc, "VPN") ||
                ContainsIgnoreCase(name, "VPN") ||
                ContainsIgnoreCase(desc, "WireGuard") ||
                ContainsIgnoreCase(desc, "OpenVPN") ||
                ContainsIgnoreCase(desc, "TAP-Windows") ||
                ContainsIgnoreCase(desc, "Wintun") ||
                ContainsIgnoreCase(desc, "AnyConnect") ||
                ContainsIgnoreCase(desc, "Forti") ||
                ContainsIgnoreCase(desc, "GlobalProtect") ||
                ContainsIgnoreCase(desc, "Tailscale") ||
                ContainsIgnoreCase(desc, "ZeroTier") ||
                ContainsIgnoreCase(desc, "WAN Miniport"))
            {
                return AdapterCategory.Vpn;
            }

            if (ContainsIgnoreCase(desc, "VMware") ||
                ContainsIgnoreCase(desc, "VirtualBox") ||
                ContainsIgnoreCase(desc, "VMnet") ||
                (adapter.IsVirtual && !adapter.IsHardware))
            {
                return AdapterCategory.VirtualOther;
            }

            if ((niType.HasValue && niType.Value == NetworkInterfaceType.Wireless80211) ||
                adapter.NdisPhysicalMedium == 9 ||
                name.StartsWith("Wi-Fi", StringComparison.OrdinalIgnoreCase) ||
                ContainsIgnoreCase(desc, "Wi-Fi") ||
                ContainsIgnoreCase(desc, "Wireless") ||
                ContainsIgnoreCase(desc, "802.11"))
            {
                return AdapterCategory.PhysicalWifi;
            }

            return AdapterCategory.PhysicalEthernet;
        }

        private static int CompareAdapters(AdapterInfo a, AdapterInfo b)
        {
            int catCmp = ((int)a.Category).CompareTo((int)b.Category);
            if (catCmp != 0)
            {
                return catCmp;
            }
            int upCmp = b.IsUp.CompareTo(a.IsUp);
            if (upCmp != 0)
            {
                return upCmp;
            }
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        private static string TranslateOperationalStatus(OperationalStatus status)
        {
            switch (status)
            {
                case OperationalStatus.Up:
                    return "Up";
                case OperationalStatus.Down:
                    return "Down";
                case OperationalStatus.NotPresent:
                    return "未装着";
                case OperationalStatus.Dormant:
                    return "休止";
                case OperationalStatus.LowerLayerDown:
                    return "下位層Down";
                case OperationalStatus.Testing:
                    return "テスト中";
                default:
                    return status.ToString();
            }
        }

        private static string TranslateMsftOpStatus(int opStatus)
        {
            switch (opStatus)
            {
                case 1:
                    return "Up";
                case 2:
                    return "Down";
                case 5:
                    return "下位層Down";
                case 6:
                    return "未装着";
                case 7:
                    return "休止";
                default:
                    return "Unknown";
            }
        }

        private static bool TryLookupByPathOrId(
            Dictionary<string, string> dict,
            string hostResource,
            out string value)
        {
            if (dict.TryGetValue(hostResource, out value))
            {
                return true;
            }
            string hrGuid = NormalizeGuid(hostResource);
            foreach (KeyValuePair<string, string> kvp in dict)
            {
                if (string.Equals(kvp.Key, hostResource, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
                if (!string.IsNullOrEmpty(hrGuid) &&
                    kvp.Key.IndexOf(hrGuid.Trim('{', '}'), StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    value = kvp.Value;
                    return true;
                }
            }
            value = string.Empty;
            return false;
        }

        private static string ExtractSwitchIdFromInstanceId(string instanceId)
        {
            if (string.IsNullOrEmpty(instanceId))
            {
                return string.Empty;
            }
            // Typical InstanceID: Microsoft:<SwitchGuid>\<PortGuid> or Microsoft:{<SwitchGuid>}\...
            int colonIdx = instanceId.IndexOf(':');
            string afterColon = colonIdx >= 0 ? instanceId.Substring(colonIdx + 1) : instanceId;
            int slashIdx = afterColon.IndexOf('\\');
            string firstPart = slashIdx >= 0 ? afterColon.Substring(0, slashIdx) : afterColon;
            return NormalizeGuid(firstPart);
        }

        public static string NormalizeGuid(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }
            Match m = GuidRegex.Match(input);
            if (!m.Success)
            {
                return string.Empty;
            }
            try
            {
                Guid g = new Guid(m.Value);
                return g.ToString("B").ToUpperInvariant();
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string FormatMacBytes(byte[] bytes)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(':');
                }
                sb.Append(bytes[i].ToString("X2"));
            }
            return sb.ToString();
        }

        private static string FormatMacString(string raw)
        {
            string norm = NormalizeMac(raw);
            if (norm.Length != 12)
            {
                return raw ?? string.Empty;
            }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 12; i += 2)
            {
                if (i > 0)
                {
                    sb.Append(':');
                }
                sb.Append(norm.Substring(i, 2));
            }
            return sb.ToString();
        }

        private static string NormalizeMac(string mac)
        {
            if (string.IsNullOrEmpty(mac))
            {
                return string.Empty;
            }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < mac.Length; i++)
            {
                char c = mac[i];
                if ((c >= '0' && c <= '9') ||
                    (c >= 'a' && c <= 'f') ||
                    (c >= 'A' && c <= 'F'))
                {
                    sb.Append(char.ToUpperInvariant(c));
                }
            }
            return sb.ToString();
        }

        private static string FormatWmiDateTime(string dmtf)
        {
            if (string.IsNullOrEmpty(dmtf))
            {
                return string.Empty;
            }
            try
            {
                DateTime dt = ManagementDateTimeConverter.ToDateTime(dmtf);
                return dt.ToString("yyyy/MM/dd HH:mm:ss");
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetStringProp(ManagementBaseObject obj, string propName)
        {
            try
            {
                object val = obj[propName];
                return val != null ? val.ToString() : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool GetBoolProp(ManagementBaseObject obj, string propName, bool defaultValue)
        {
            try
            {
                object val = obj[propName];
                return val != null ? Convert.ToBoolean(val) : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static int GetIntProp(ManagementBaseObject obj, string propName, int defaultValue)
        {
            try
            {
                object val = obj[propName];
                return val != null ? Convert.ToInt32(val) : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static bool ContainsIgnoreCase(string source, string value)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(value))
            {
                return false;
            }
            return source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int CompareIPv6Addresses(string a, string b)
        {
            bool aLinkLocal = a.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase);
            bool bLinkLocal = b.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase);
            if (aLinkLocal != bLinkLocal)
            {
                return aLinkLocal ? 1 : -1;
            }
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        public static List<DisplayNode> SortNodes(List<DisplayNode> roots, int columnIndex, bool ascending)
        {
            List<DisplayNode> copies = new List<DisplayNode>();
            foreach (DisplayNode node in roots)
            {
                DisplayNode copy = CloneNodeShallow(node);
                if (node.Children.Count > 0)
                {
                    copy.Children = SortNodes(node.Children, columnIndex, ascending);
                }
                copies.Add(copy);
            }

            copies.Sort(delegate(DisplayNode a, DisplayNode b)
            {
                int cmp = CompareDisplayNodesByColumn(a, b, columnIndex, ascending);
                if (cmp != 0)
                {
                    return cmp;
                }
                return string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
            });

            return copies;
        }

        private static DisplayNode CloneNodeShallow(DisplayNode node)
        {
            DisplayNode copy = new DisplayNode();
            copy.NodeKind = node.NodeKind;
            copy.Depth = node.Depth;
            copy.TreePrefix = node.TreePrefix;
            copy.Label = node.Label;
            copy.Category = node.Category;
            copy.StatusText = node.StatusText;
            copy.IsUp = node.IsUp;
            copy.IsApipa = node.IsApipa;
            copy.Adapter = node.Adapter;
            copy.Switch = node.Switch;
            return copy;
        }

        private static int CompareDisplayNodesByColumn(DisplayNode a, DisplayNode b, int columnIndex, bool ascending)
        {
            int dir = ascending ? 1 : -1;
            switch (columnIndex)
            {
                case 0: // タスク名
                    return dir * string.Compare(a.Label ?? string.Empty, b.Label ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                case 1: // IPアドレス/マスク
                    return CompareIpColumn(a, b, ascending);

                case 2: // GW
                    return CompareGatewayColumn(a, b, ascending);

                case 3: // MAC
                    {
                        string ma = (a.Adapter != null) ? a.Adapter.NormalizedMac : string.Empty;
                        string mb = (b.Adapter != null) ? b.Adapter.NormalizedMac : string.Empty;
                        return CompareOptionalString(ma, mb, ascending);
                    }

                case 4: // デバイス名
                    return CompareOptionalString(GetDeviceNameForSort(a), GetDeviceNameForSort(b), ascending);

                case 5: // 状態
                    {
                        int ra = GetStatusRank(a);
                        int rb = GetStatusRank(b);
                        int rCmp = ra.CompareTo(rb);
                        if (rCmp != 0)
                        {
                            return dir * rCmp;
                        }
                        return dir * string.Compare(a.StatusText ?? string.Empty, b.StatusText ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    }

                case 6: // 接続
                    return CompareOptionalString(GetConnectivityForSort(a), GetConnectivityForSort(b), ascending);

                case 7: // ネットワークのカテゴリ
                    {
                        string ca = (a.Adapter != null && a.Adapter.NetworkCategoryText != "-") ? a.Adapter.NetworkCategoryText : string.Empty;
                        string cb = (b.Adapter != null && b.Adapter.NetworkCategoryText != "-") ? b.Adapter.NetworkCategoryText : string.Empty;
                        return CompareOptionalString(ca, cb, ascending);
                    }

                case 8: // リンク速度
                    return CompareSpeedColumn(a, b, ascending);

                case 9: // DHCP サーバー
                    return CompareDhcpServerColumn(a, b, ascending);

                case 10: // VLAN ID
                    return CompareVlanColumn(a, b, ascending);

                default:
                    return 0;
            }
        }

        private static int CompareSpeedColumn(DisplayNode a, DisplayNode b, bool ascending)
        {
            long sa = (a.Adapter != null && a.Adapter.IsUp && a.Adapter.SpeedBps > 0) ? a.Adapter.SpeedBps : 0;
            long sb = (b.Adapter != null && b.Adapter.IsUp && b.Adapter.SpeedBps > 0) ? b.Adapter.SpeedBps : 0;
            if (sa == 0 && sb == 0)
            {
                return 0;
            }
            if (sa == 0)
            {
                return 1;
            }
            if (sb == 0)
            {
                return -1;
            }
            int dir = ascending ? 1 : -1;
            return dir * sa.CompareTo(sb);
        }

        private static int CompareDhcpServerColumn(DisplayNode a, DisplayNode b, bool ascending)
        {
            string sa = (a.Adapter != null) ? a.Adapter.DhcpServer : string.Empty;
            string sb = (b.Adapter != null) ? b.Adapter.DhcpServer : string.Empty;
            if (string.IsNullOrEmpty(sa) && string.IsNullOrEmpty(sb))
            {
                return 0;
            }
            if (string.IsNullOrEmpty(sa))
            {
                return 1;
            }
            if (string.IsNullOrEmpty(sb))
            {
                return -1;
            }
            uint va, vb;
            bool hasA = TryParseFirstIPv4Uint(new List<string> { sa }, out va);
            bool hasB = TryParseFirstIPv4Uint(new List<string> { sb }, out vb);
            int dir = ascending ? 1 : -1;
            if (hasA && hasB)
            {
                int cmp = va.CompareTo(vb);
                if (cmp != 0)
                {
                    return dir * cmp;
                }
            }
            return dir * string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        }

        private static int CompareVlanColumn(DisplayNode a, DisplayNode b, bool ascending)
        {
            string va = (a.Adapter != null) ? a.Adapter.VlanId : (a.Switch != null ? a.Switch.HostVlanText : string.Empty);
            string vb = (b.Adapter != null) ? b.Adapter.VlanId : (b.Switch != null ? b.Switch.HostVlanText : string.Empty);
            if (string.IsNullOrEmpty(va) && string.IsNullOrEmpty(vb))
            {
                return 0;
            }
            if (string.IsNullOrEmpty(va))
            {
                return 1;
            }
            if (string.IsNullOrEmpty(vb))
            {
                return -1;
            }
            int na, nb;
            int dir = ascending ? 1 : -1;
            if (int.TryParse(va, out na) && int.TryParse(vb, out nb))
            {
                int cmp = na.CompareTo(nb);
                if (cmp != 0)
                {
                    return dir * cmp;
                }
            }
            return dir * string.Compare(va, vb, StringComparison.OrdinalIgnoreCase);
        }

        private static string StripLastPathSegment(string instanceId)
        {
            if (string.IsNullOrEmpty(instanceId))
            {
                return string.Empty;
            }
            int idx = instanceId.LastIndexOf('\\');
            return idx > 0 ? instanceId.Substring(0, idx) : string.Empty;
        }

        private static string TranslateVmEnabledState(int state)
        {
            switch (state)
            {
                case 2:
                    return "実行中";
                case 3:
                    return "オフ";
                case 6:
                    return "保存済み";
                case 9:
                    return "一時停止";
                case 10:
                    return "開始中";
                case 32768:
                    return "一時停止中";
                case 32769:
                    return "保存済み";
                default:
                    return string.Format("状態({0})", state);
            }
        }

        private static string FormatHyperVVlanSetting(ManagementBaseObject vlanObj)
        {
            int mode = GetIntProp(vlanObj, "OperationMode", 0);
            if (mode == 1) // Access
            {
                int accessId = GetIntProp(vlanObj, "AccessVlanId", 0);
                return accessId > 0 ? accessId.ToString() : string.Empty;
            }
            if (mode == 2) // Trunk
            {
                int nativeId = GetIntProp(vlanObj, "NativeVlanId", 0);
                ushort[] trunkIds = vlanObj["TrunkVlanIdArray"] as ushort[];
                List<string> parts = new List<string>();
                if (trunkIds != null)
                {
                    foreach (ushort tid in trunkIds)
                    {
                        parts.Add(tid.ToString());
                    }
                }
                if (parts.Count > 0)
                {
                    return nativeId > 0
                        ? string.Format("Trunk(N:{0} / {1})", nativeId, string.Join(",", parts.ToArray()))
                        : string.Format("Trunk({0})", string.Join(",", parts.ToArray()));
                }
                return nativeId > 0 ? string.Format("Trunk(N:{0})", nativeId) : "Trunk";
            }
            if (mode == 3) // Private
            {
                return "PVLAN";
            }
            return string.Empty;
        }

        private static int CompareIpColumn(DisplayNode a, DisplayNode b, bool ascending)
        {
            string sa = GetPrimaryIpKey(a);
            string sb = GetPrimaryIpKey(b);
            if (string.IsNullOrEmpty(sa) && string.IsNullOrEmpty(sb))
            {
                return 0;
            }
            if (string.IsNullOrEmpty(sa))
            {
                return 1;
            }
            if (string.IsNullOrEmpty(sb))
            {
                return -1;
            }

            uint va, vb;
            bool hasV4A = TryParseFirstIPv4Uint(a.Adapter != null ? a.Adapter.IPv4Addresses : null, out va);
            bool hasV4B = TryParseFirstIPv4Uint(b.Adapter != null ? b.Adapter.IPv4Addresses : null, out vb);

            int dir = ascending ? 1 : -1;
            if (hasV4A && hasV4B)
            {
                int cmp = va.CompareTo(vb);
                if (cmp != 0)
                {
                    return dir * cmp;
                }
            }
            else if (hasV4A != hasV4B)
            {
                return dir * (hasV4A ? -1 : 1);
            }

            return dir * string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        }

        private static int CompareGatewayColumn(DisplayNode a, DisplayNode b, bool ascending)
        {
            List<string> ga = (a.Adapter != null) ? a.Adapter.Gateways : null;
            List<string> gb = (b.Adapter != null) ? b.Adapter.Gateways : null;
            string sa = (ga != null && ga.Count > 0) ? ga[0] : string.Empty;
            string sb = (gb != null && gb.Count > 0) ? gb[0] : string.Empty;

            if (string.IsNullOrEmpty(sa) && string.IsNullOrEmpty(sb))
            {
                return 0;
            }
            if (string.IsNullOrEmpty(sa))
            {
                return 1;
            }
            if (string.IsNullOrEmpty(sb))
            {
                return -1;
            }

            uint va, vb;
            bool hasV4A = TryParseFirstIPv4Uint(ga, out va);
            bool hasV4B = TryParseFirstIPv4Uint(gb, out vb);

            int dir = ascending ? 1 : -1;
            if (hasV4A && hasV4B)
            {
                int cmp = va.CompareTo(vb);
                if (cmp != 0)
                {
                    return dir * cmp;
                }
            }
            return dir * string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        }

        private static int CompareOptionalString(string a, string b, bool ascending)
        {
            bool emptyA = string.IsNullOrEmpty(a) || a == "-";
            bool emptyB = string.IsNullOrEmpty(b) || b == "-";
            if (emptyA && emptyB)
            {
                return 0;
            }
            if (emptyA)
            {
                return 1;
            }
            if (emptyB)
            {
                return -1;
            }
            int dir = ascending ? 1 : -1;
            return dir * string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetPrimaryIpKey(DisplayNode node)
        {
            if (node.Adapter == null)
            {
                return string.Empty;
            }
            if (node.Adapter.IPv4Addresses.Count > 0)
            {
                return node.Adapter.IPv4Addresses[0];
            }
            if (node.Adapter.IPv6Addresses.Count > 0)
            {
                return node.Adapter.IPv6Addresses[0];
            }
            return string.Empty;
        }

        private static bool TryParseFirstIPv4Uint(List<string> list, out uint value)
        {
            value = 0;
            if (list == null || list.Count == 0)
            {
                return false;
            }
            string raw = list[0];
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }
            int slashIdx = raw.IndexOf('/');
            string ipOnly = slashIdx >= 0 ? raw.Substring(0, slashIdx) : raw;
            System.Net.IPAddress addr;
            if (!System.Net.IPAddress.TryParse(ipOnly, out addr) ||
                addr.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }
            byte[] bytes = addr.GetAddressBytes();
            value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            return true;
        }

        private static string GetDeviceNameForSort(DisplayNode node)
        {
            if (node.Adapter != null)
            {
                return node.Adapter.Description ?? string.Empty;
            }
            if (node.NodeKind == NodeKind.HyperVSwitch)
            {
                return DisplayHelpers.GetCategoryDisplayName(node.Category);
            }
            return node.Label ?? string.Empty;
        }

        private static string GetConnectivityForSort(DisplayNode node)
        {
            if (node.Adapter != null)
            {
                return node.Adapter.ConnectivityText ?? string.Empty;
            }
            if (node.NodeKind == NodeKind.HyperVSwitch)
            {
                return "仮想スイッチ";
            }
            return node.StatusText ?? string.Empty;
        }

        private static int GetStatusRank(DisplayNode node)
        {
            if (node.NodeKind == NodeKind.HyperVSwitch)
            {
                return 2;
            }
            if (node.NodeKind == NodeKind.OfflinePhysicalPlaceholder)
            {
                return 5;
            }
            if (node.IsUp)
            {
                return node.IsApipa ? 1 : 0;
            }
            if (node.Adapter != null && node.Adapter.AdminDisabled)
            {
                return 4;
            }
            if (node.Adapter != null && node.Adapter.IsNotPresent)
            {
                return 5;
            }
            return 3;
        }

        public static bool RunSelfTest(out string report)
        {
            StringBuilder sb = new StringBuilder();
            bool passed = true;

            try
            {
                AdapterInfo phys1 = new AdapterInfo();
                phys1.Id = "{11111111-1111-1111-1111-111111111111}";
                phys1.Name = "イーサネット 10";
                phys1.Description = "Realtek USB 2.5GbE Family Controller";
                phys1.Category = AdapterCategory.PhysicalEthernet;
                phys1.IsHardware = true;
                phys1.IsUp = true;
                phys1.StatusText = "Up";

                AdapterInfo vethExt = new AdapterInfo();
                vethExt.Id = "{22222222-2222-2222-2222-222222222222}";
                vethExt.Name = "vEthernet (ExternalSw)";
                vethExt.Description = "Hyper-V Virtual Ethernet Adapter";
                vethExt.Category = AdapterCategory.HyperVVirtualAdapter;
                vethExt.IsVirtual = true;
                vethExt.IsUp = true;
                vethExt.StatusText = "Up";

                AdapterInfo vethUnplugged = new AdapterInfo();
                vethUnplugged.Id = "{33333333-3333-3333-3333-333333333333}";
                vethUnplugged.Name = "vEthernet (Bridge)";
                vethUnplugged.Description = "Hyper-V Virtual Ethernet Adapter #2";
                vethUnplugged.Category = AdapterCategory.HyperVVirtualAdapter;
                vethUnplugged.IsVirtual = true;
                vethUnplugged.IsUp = false;
                vethUnplugged.StatusText = "Down";

                AdapterInfo vethInt = new AdapterInfo();
                vethInt.Id = "{44444444-4444-4444-4444-444444444444}";
                vethInt.Name = "vEthernet (Default Switch)";
                vethInt.Description = "Hyper-V Virtual Ethernet Adapter";
                vethInt.Category = AdapterCategory.HyperVVirtualAdapter;
                vethInt.IsVirtual = true;
                vethInt.IsUp = true;
                vethInt.StatusText = "Up";

                List<AdapterInfo> synthAdapters = new List<AdapterInfo> { phys1, vethExt, vethUnplugged, vethInt };

                HyperVSwitchInfo swExt = new HyperVSwitchInfo();
                swExt.SwitchId = "{AAAA1111-1111-1111-1111-111111111111}";
                swExt.Name = "ExternalSw";
                swExt.SwitchType = HyperVSwitchType.External;
                swExt.ExternalNicGuid = phys1.Id;
                swExt.InternalNicGuids.Add(vethExt.Id);

                HyperVSwitchInfo swUnplugged = new HyperVSwitchInfo();
                swUnplugged.SwitchId = "{BBBB2222-2222-2222-2222-222222222222}";
                swUnplugged.Name = "Bridge";
                swUnplugged.SwitchType = HyperVSwitchType.External;
                swUnplugged.ExternalNicGuid = "{99999999-9999-9999-9999-999999999999}";
                swUnplugged.ExternalNicName = "Realtek Gaming USB 2.5GbE #2";
                swUnplugged.InternalNicGuids.Add(vethUnplugged.Id);

                HyperVSwitchInfo swInt = new HyperVSwitchInfo();
                swInt.SwitchId = "{CCCC3333-3333-3333-3333-333333333333}";
                swInt.Name = "Default Switch";
                swInt.SwitchType = HyperVSwitchType.Internal;
                swInt.InternalNicGuids.Add(vethInt.Id);

                List<HyperVSwitchInfo> synthSwitches = new List<HyperVSwitchInfo> { swExt, swUnplugged, swInt };

                List<DisplayNode> tree = BuildNestedTree(synthAdapters, synthSwitches);
                List<DisplayNode> flatTree = FlattenForDisplay(tree, true, true, string.Empty);

                // Expect: phys1 -> swExt -> vethExt (3), placeholder -> swUnplugged -> vethUnplugged (3), swInt -> vethInt (2) => 8 nodes
                if (tree.Count != 3 || flatTree.Count != 8)
                {
                    passed = false;
                    sb.AppendLine(string.Format("FAIL: Expected 3 roots and 8 flattened nodes, got {0} roots and {1} nodes.", tree.Count, flatTree.Count));
                }
                else if (tree[0].Children.Count != 1 || tree[0].Children[0].Children.Count != 1)
                {
                    passed = false;
                    sb.AppendLine("FAIL: Physical -> External Switch -> vEthernet nesting mismatch.");
                }
                else if (tree[1].NodeKind != NodeKind.OfflinePhysicalPlaceholder || tree[1].Children.Count != 1 || tree[1].Children[0].Children.Count != 1)
                {
                    passed = false;
                    sb.AppendLine("FAIL: Offline placeholder -> External Switch -> vEthernet nesting mismatch.");
                }
                else
                {
                    sb.AppendLine("PASS: Synthetic Hyper-V nesting (connected external, unplugged external placeholder, internal switch).");
                }

                // Test category filtering and child promotion when Hyper-V switches are hidden
                HashSet<AdapterCategory> noSwitchCategories = new HashSet<AdapterCategory>
                {
                    AdapterCategory.PhysicalEthernet,
                    AdapterCategory.PhysicalWifi,
                    AdapterCategory.HyperVVirtualAdapter,
                    AdapterCategory.VirtualOther,
                    AdapterCategory.Vpn,
                    AdapterCategory.Bluetooth
                };
                List<DisplayNode> promotedNodes = FlattenForDisplay(tree, true, true, string.Empty, noSwitchCategories);
                int switchNodeCount = 0;
                int vethNodeCount = 0;
                foreach (DisplayNode pn in promotedNodes)
                {
                    if (pn.NodeKind == NodeKind.HyperVSwitch)
                    {
                        switchNodeCount++;
                    }
                    else if (pn.Adapter != null && pn.Adapter.Category == AdapterCategory.HyperVVirtualAdapter)
                    {
                        vethNodeCount++;
                    }
                }
                if (switchNodeCount != 0 || vethNodeCount != 3)
                {
                    passed = false;
                    sb.AppendLine(string.Format("FAIL: Category filter promotion expected 0 switches and 3 vEthernet nodes, got {0} switches and {1} vEthernet.", switchNodeCount, vethNodeCount));
                }
                else
                {
                    sb.AppendLine("PASS: Category filter hides Hyper-V switches while promoting visible child vEthernet nodes.");
                }

                List<DisplayNode> flatFallback = BuildFlatList(synthAdapters);
                if (flatFallback.Count != 4)
                {
                    passed = false;
                    sb.AppendLine(string.Format("FAIL: Flat fallback expected 4 nodes, got {0}.", flatFallback.Count));
                }
                else
                {
                    sb.AppendLine("PASS: Flat fallback list count == 4.");
                }

                // Test multi-line IPv4 + IPv6 formatting (1 address per line)
                phys1.IPv4Addresses.Add("10.0.0.10/24");
                phys1.IPv4Addresses.Add("10.0.0.11/24");
                phys1.IPv6Addresses.Add("2001:db8::1/64");
                phys1.IPv6Addresses.Add("fe80::1/64");
                phys1.IsDhcpEnabled = false;
                string multiIp = phys1.GetAllIpsMultiline();
                string[] multiLines = multiIp.Split(new string[] { Environment.NewLine }, StringSplitOptions.None);
                if (multiLines.Length != 4 || multiLines[0] != "10.0.0.10/24 (静的)" || multiLines[2] != "2001:db8::1/64")
                {
                    passed = false;
                    sb.AppendLine("FAIL: GetAllIpsMultiline formatting mismatch: " + multiIp);
                }
                else
                {
                    sb.AppendLine("PASS: Multi-line IPv4+IPv6 formatting (1 address per line).");
                }

                // Test numeric IPv4 sorting and tree preservation
                vethExt.IPv4Addresses.Add("10.0.0.2/24");
                vethExt.IsDhcpEnabled = true;
                vethInt.IPv4Addresses.Add("10.0.0.20/24");
                vethInt.IsDhcpEnabled = false;

                List<DisplayNode> sortedByIpAsc = SortNodes(flatFallback, 1, true);
                if (sortedByIpAsc[0].Adapter != vethExt || sortedByIpAsc[1].Adapter != phys1 || sortedByIpAsc[2].Adapter != vethInt)
                {
                    passed = false;
                    sb.AppendLine("FAIL: Numeric IPv4 ascending sort order mismatch.");
                }
                else
                {
                    sb.AppendLine("PASS: Numeric IPv4 ascending sort (10.0.0.2 < 10.0.0.10 < 10.0.0.20 < empty).");
                }

                List<DisplayNode> sortedTreeDesc = SortNodes(tree, 0, false);
                if (sortedTreeDesc.Count != 3 || sortedTreeDesc[0].Children.Count != 1)
                {
                    passed = false;
                    sb.AppendLine("FAIL: Tree sort failed to preserve parent-child nesting.");
                }
                else
                {
                    sb.AppendLine("PASS: Tree-preserving column sort keeps Hyper-V parent-child nesting intact.");
                }

                // Test Speed (col 8), DHCP Server (col 9), VLAN ID (col 10) sort
                phys1.SpeedBps = 2500000000L;
                phys1.DhcpServer = "10.0.0.1";
                phys1.VlanId = "20";
                vethExt.SpeedBps = 10000000000L;
                vethExt.DhcpServer = "10.0.0.2";
                vethExt.VlanId = "5";

                List<DisplayNode> bySpeedDesc = SortNodes(flatFallback, 8, false);
                List<DisplayNode> byDhcpAsc = SortNodes(flatFallback, 9, true);
                List<DisplayNode> byVlanAsc = SortNodes(flatFallback, 10, true);
                if (bySpeedDesc[0].Adapter != vethExt || byDhcpAsc[0].Adapter != phys1 || byVlanAsc[0].Adapter != vethExt)
                {
                    passed = false;
                    sb.AppendLine("FAIL: Speed / DHCP Server / VLAN ID sort mismatch.");
                }
                else
                {
                    sb.AppendLine("PASS: Speed / DHCP Server / VLAN ID numeric sorting verified.");
                }

                // Test netsh wlan output parser (English & Japanese)
                string sampleWlan =
                    "    Name                   : Wi-Fi 6\r\n" +
                    "    GUID                   : 05fefe19-42a7-44d3-b780-bc28648bb91b\r\n" +
                    "    State                  : connected\r\n" +
                    "    SSID                   : Test-SSID\r\n" +
                    "    Band                   : 5 GHz\r\n" +
                    "    Channel                : 100\r\n" +
                    "    Receive rate (Mbps)    : 573.5\r\n" +
                    "    Transmit rate (Mbps)   : 573.5\r\n" +
                    "    Signal                 : 100%\r\n" +
                    "    Rssi                   : -39\r\n" +
                    "\r\n" +
                    "    名前                   : Wi-Fi JP\r\n" +
                    "    GUID                   : 11111111-2222-3333-4444-555555555555\r\n" +
                    "    状態                   : 接続されました\r\n" +
                    "    SSID                   : JP-Net\r\n" +
                    "    チャネル               : 6\r\n" +
                    "    受信速度 (Mbps)        : 144.4\r\n" +
                    "    送信速度 (Mbps)        : 144.4\r\n" +
                    "    シグナル               : 88%\r\n";
                List<WifiInfo> parsedWifi = ParseNetshWlanOutput(sampleWlan);
                if (parsedWifi.Count != 2 || parsedWifi[0].Band != "5 GHz" || parsedWifi[1].Band != "2.4 GHz" || parsedWifi[1].SignalPercent != "88%")
                {
                    passed = false;
                    sb.AppendLine("FAIL: netsh wlan parser mismatch.");
                }
                else
                {
                    sb.AppendLine("PASS: netsh wlan parser handles both English and Japanese blocks.");
                }
            }
            catch (Exception ex)
            {
                passed = false;
                sb.AppendLine("FAIL: Exception during synthetic self-test: " + ex);
            }

            report = sb.ToString();
            return passed;
        }
    }
}
