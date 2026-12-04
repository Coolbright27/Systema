// ════════════════════════════════════════════════════════════════════════════
// DnsService.cs  ·  DNS profiles on the PC's real network adapters
// ════════════════════════════════════════════════════════════════════════════
//
// Applies a named DNS profile (Cloudflare, Google, OpenDNS, or automatic) to the
// PC's real network adapters, and keeps it sensible as the PC moves between
// networks.
//
// WHICH ADAPTERS
//   Only real network hardware that is present: the Windows "physical adapter"
//   flag (NCF_PHYSICAL) plus device presence, never the adapter's name. Picking
//   by name let 1.1.1.1 land on Tailscale, ZeroTier, WireGuard, WSL/Hyper-V and
//   corporate VPN adapters (often just "Ethernet 2"), which broke intranet names
//   and MagicDNS; and ghost adapters (old USB adapters, reinstalled cards) kept a
//   stale address that made them look connected.
//
// STEPPING ASIDE
//   Static DNS is per adapter, not per network, so a laptop carries 1.1.1.1 to
//   every network it joins. On two kinds of network that is wrong, and Systema
//   uses the network's own DNS there while connected:
//     * one that blocks outside DNS: hotel and airport Wi-Fi before you log in,
//       where the login page could never load (checked with one tiny DNS query
//       to the profile's server, from that adapter);
//     * one that hands out its own local DNS server: Pi-hole, AdGuard Home, an
//       office network with internal names.
//   It comes back when the network allows it. The watch is event-driven
//   (address changes) plus a 1-minute recheck only while a login page is pending.
//
// LEAVING PEOPLE'S OWN SETTINGS ALONE
//   Auto Pilot never replaces DNS the user set themselves, or DNS on a PC joined
//   to a work domain. Each adapter's original DNS is recorded the first time
//   Systema changes it, and uninstall puts it back.
//
// HOW IT WRITES
//   SetInterfaceDnsSettings (Windows 10 2004+): one call per adapter and family,
//   no process spawned; the result is read back and netsh is the fallback.
//   IPv4 and IPv6 are both set, or a router handing out IPv6 DNS kept answering.
//   A choice is the whole of it: an adapter only counts as set (for Auto Pilot too)
//   when both families are, the result says where Windows refused IPv6, the DNS
//   cache is cleared so no lookup keeps using the old servers, and lookups are
//   encrypted (DNS over HTTPS) wherever Windows knows the server's encrypted address
//   (Core/DnsEncryptionRules.cs). The card shows each family, marked the way Windows
//   Settings marks it: "(Encrypted)" or "(Unencrypted)".
//
// Reads stay registry-only (no NetworkInterface enumeration): see the class note.
//
// RELATED FILES
//   Models/DnsProfile.cs        — profile data shape
//   ToolsViewModel.cs           — DNS card on the System tweaks page
//   DashboardViewModel.cs       — Auto Pilot's DNS item and heal
//   UninstallCleanupService.cs  — puts the originals back
// ════════════════════════════════════════════════════════════════════════════

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Systema.Core;
using Systema.Models;

namespace Systema.Services;

/// <summary>
/// DNS profile switching service.
///
/// IMPORTANT — why NetworkInterface is NOT used here:
/// NetworkInterface.GetAllNetworkInterfaces() calls into native iphlpapi.dll which triggers
/// third-party VPN/AV/EDR network-filter drivers. On some machines this causes:
///   • An indefinite hang (driver waits for a response that never comes)
///   • An AccessViolationException inside native driver code — uncatchable by .NET,
///     kills the process with no error dialog.
/// All adapter reads use the registry (network class + Tcpip keys) and the PnP manager for
/// presence, which never touch network driver code. Only NetworkChange.NetworkAddressChanged is
/// used, which is a socket notification and enumerates nothing.
/// </summary>
public class DnsService
{
    private static readonly LoggerService Log = LoggerService.Instance;

    // Registry paths
    private const string TcpipInterfacesPath  = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    private const string Tcpip6InterfacesPath = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces";
    private const string Tcpip6BindPath       = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Linkage";
    private const string NetworkAdaptersPath  = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    private const string NetworkClassPath     = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    public static readonly List<DnsProfile> Profiles = new()
    {
        new DnsProfile { Name = "Cloudflare (Recommended)", Primary = "1.1.1.1",        Secondary = "1.0.0.1",
                         PrimaryV6 = "2606:4700:4700::1111", SecondaryV6 = "2606:4700:4700::1001", SupportsDoH = true  },
        new DnsProfile { Name = "Google",                   Primary = "8.8.8.8",        Secondary = "8.8.4.4",
                         PrimaryV6 = "2001:4860:4860::8888", SecondaryV6 = "2001:4860:4860::8844", SupportsDoH = true  },
        new DnsProfile { Name = "OpenDNS",                  Primary = "208.67.222.222", Secondary = "208.67.220.220",
                         PrimaryV6 = "2620:119:35::35",      SecondaryV6 = "2620:119:53::53",      SupportsDoH = false },
        // Empty Primary = automatic, for both families. Named the way Windows Settings names it.
        new DnsProfile { Name = "Automatic (DHCP)",         Primary = "",               Secondary = "",                SupportsDoH = false },
    };

    /// <summary>The profile whose primary IPv4 server is <paramref name="primary"/>, or null.</summary>
    internal static DnsProfile? ProfileFor(string? primary) =>
        string.IsNullOrEmpty(primary) ? null : Profiles.FirstOrDefault(p => p.Primary == primary);

    /// <summary>True when a static NameServer value is one of Systema's own profiles.</summary>
    internal static bool IsSystemaProfile(string? nameServer) =>
        Profiles.Any(p => !string.IsNullOrEmpty(p.Primary) && PrimaryIs(nameServer, p.Primary));

    // ── The adapters ──────────────────────────────────────────────────────────

    /// <summary>One real network adapter, read from the registry.</summary>
    internal sealed record NetAdapter(
        string  Guid,          // "{...}", the interface GUID
        string  Name,          // "Wi-Fi"
        string  Description,   // "Intel(R) Wi-Fi 6 AX201 160MHz"
        int     IfType,        // 6 Ethernet, 71 Wi-Fi
        string? IPv4,          // current address, null when it has none
        string? Gateway,       // IPv4 default gateway, null when none
        string? StaticDns,     // NameServer (IPv4), null/"" when automatic
        string? DhcpDns,       // DhcpNameServer: what the network hands out
        bool    UsesDhcp,
        bool    HasIPv6);

    private const int NCF_VIRTUAL  = 0x1;
    private const int NCF_PHYSICAL = 0x4;

    // Names and descriptions that mean a VPN, tunnel or virtual switch even when a driver
    // claims to be physical. A second guard behind NCF_PHYSICAL, never the only one.
    // Deliberately NOT "Hyper-V" or "VMware": inside a virtual machine the network card is
    // called "Microsoft Hyper-V Network Adapter" or "vmxnet3", and it is that PC's real
    // connection. The HOST's virtual switches say "Virtual" / "vEthernet", which are matched.
    private static readonly Regex VirtualName = new(
        @"\b(VPN|TAP|PIA)\b|Tunnel|Virtual|Loopback|WireGuard|Wintun|Tailscale|ZeroTier|Hamachi|" +
        @"Radmin|SoftEther|OpenVPN|NordLynx|Mullvad|ProtonVPN|ExpressVPN|Surfshark|Windscribe|" +
        @"Private Internet Access|AnyConnect|GlobalProtect|PANGP|Fortinet|FortiClient|Pulse Secure|" +
        @"Ivanti|Juniper|SonicWall|Check Point|Zscaler|vEthernet|Npcap|Kernel Debug|Bluetooth|Wi-Fi Direct",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True for real network hardware: the driver declares a physical adapter (NCF_PHYSICAL, not
    /// NCF_VIRTUAL), it's Ethernet or Wi-Fi, the device comes from a hardware bus rather than being
    /// software-created (ROOT\, SWD\), and nothing in its name says VPN or virtual. Pure, so the
    /// rules are testable against real adapter data.
    /// </summary>
    internal static bool IsPhysicalAdapter(int characteristics, string? deviceInstanceId, int ifType,
                                           string? description, string? name)
    {
        if ((characteristics & NCF_PHYSICAL) == 0 || (characteristics & NCF_VIRTUAL) != 0) return false;
        if (ifType != 6 && ifType != 71) return false;   // Ethernet and Wi-Fi only
        if (string.IsNullOrEmpty(deviceInstanceId)) return false;
        if (deviceInstanceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) ||
            deviceInstanceId.StartsWith(@"SWD\",  StringComparison.OrdinalIgnoreCase)) return false;
        if (VirtualName.IsMatch(description ?? "") || VirtualName.IsMatch(name ?? "")) return false;
        return true;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    private const uint DN_STARTED = 0x00000008;

    /// <summary>True when the device is plugged in and running. A ghost adapter (an old USB
    /// adapter, a reinstalled card) isn't present; a disabled one isn't started.</summary>
    private static bool IsDevicePresent(string deviceInstanceId)
    {
        try
        {
            return CM_Locate_DevNodeW(out uint dev, deviceInstanceId, 0) == 0 &&
                   CM_Get_DevNode_Status(out uint status, out _, dev, 0) == 0 &&
                   (status & DN_STARTED) != 0;
        }
        catch { return false; }
    }

    /// <summary>A device instance key under a device class: four digits ("0000"). Pure.</summary>
    internal static bool IsInstanceKey(string name) => name.Length == 4 && name.All(char.IsAsciiDigit);

    /// <summary>The real, present network adapters with TCP/IP, from the registry. Never throws.</summary>
    internal static List<NetAdapter> GetPhysicalAdapters()
    {
        var list = new List<NetAdapter>();
        try
        {
            using var cls  = Registry.LocalMachine.OpenSubKey(NetworkClassPath);
            using var tcp  = Registry.LocalMachine.OpenSubKey(TcpipInterfacesPath);
            using var net  = Registry.LocalMachine.OpenSubKey(NetworkAdaptersPath);
            using var bind = Registry.LocalMachine.OpenSubKey(Tcpip6BindPath);
            if (cls == null || tcp == null) return list;
            var v6Bound = (bind?.GetValue("Bind") as string[]) ?? Array.Empty<string>();

            foreach (var sub in cls.GetSubKeyNames())
            {
                // Adapters are the numbered keys ("0000"). The class key also has "Configuration"
                // (no adapter) and "Properties", which Windows protects: opening it threw, and the
                // warning was logged on every read, every 5 s while System tweaks was open, pushing
                // real warnings out of the diagnostic report.
                if (!IsInstanceKey(sub)) continue;
                try
                {
                    using var dev = cls.OpenSubKey(sub);
                    if (dev?.GetValue("NetCfgInstanceId") is not string guid) continue;

                    int     chars = dev.GetValue("Characteristics") is int c ? c : 0;
                    string? inst  = dev.GetValue("DeviceInstanceID") as string;
                    int     type  = dev.GetValue("*IfType") is int t ? t : 0;
                    string  desc  = dev.GetValue("DriverDesc") as string ?? "";
                    string? name;
                    using (var conn = net?.OpenSubKey($@"{guid}\Connection")) name = conn?.GetValue("Name") as string;

                    if (!IsPhysicalAdapter(chars, inst, type, desc, name) || !IsDevicePresent(inst!)) continue;

                    using var ifKey = tcp.OpenSubKey(guid);
                    if (ifKey == null) continue;   // no TCP/IP on it (bound to a virtual switch, say)

                    bool    dhcp = ifKey.GetValue("EnableDHCP") is int e && e == 1;
                    string? ipv4 = dhcp ? Clean(ifKey.GetValue("DhcpIPAddress") as string)
                                        : (ifKey.GetValue("IPAddress") as string[])?.Select(Clean).FirstOrDefault(a => a != null);
                    string? gw   = FirstClean(ifKey.GetValue(dhcp ? "DhcpDefaultGateway" : "DefaultGateway") as string[]);

                    list.Add(new NetAdapter(guid, name ?? desc, desc, type, ipv4, gw,
                        (ifKey.GetValue("NameServer") as string)?.Trim(),
                        (ifKey.GetValue("DhcpNameServer") as string)?.Trim(),
                        dhcp,
                        v6Bound.Any(b => b.EndsWith(guid, StringComparison.OrdinalIgnoreCase))));
                }
                catch (Exception ex) { Log.Warn("DnsService", $"Reading adapter {sub} failed: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn("DnsService", $"Adapter enumeration failed: {ex.Message}"); }
        return list;

        static string? Clean(string? ip) => string.IsNullOrWhiteSpace(ip) || ip.Trim() == "0.0.0.0" ? null : ip.Trim();
        static string? FirstClean(string[]? ips) => ips?.Select(Clean).FirstOrDefault(a => a != null);
    }

    // ── Reading the current state ─────────────────────────────────────────────

    /// <summary>True when the first server in a NameServer value ("1.1.1.1,1.0.0.1") is <paramref name="primary"/>.</summary>
    internal static bool PrimaryIs(string? nameServer, string primary)
    {
        var parts = (nameServer ?? "").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts[0].Equals(primary.Trim(), StringComparison.Ordinal);
    }

    private static string[] Servers(string? value) =>
        (value ?? "").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// True when the network hands out a DNS server on the local network that isn't the router
    /// itself: a Pi-hole, AdGuard Home, or an office network's internal DNS. A home router hands
    /// out its own address (or the ISP's public servers), which doesn't count.
    /// </summary>
    internal static bool NetworkHasOwnDnsServer(bool usesDhcp, string? dhcpDns, string? gateway)
    {
        if (!usesDhcp) return false;
        foreach (var s in Servers(dhcpDns))
        {
            if (!IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
            if (gateway != null && s == gateway.Trim()) continue;
            if (IsPrivateV4(ip)) return true;
        }
        return false;
    }

    internal static bool IsPrivateV4(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>The adapter the card describes: the one on a network, else the first.</summary>
    private static NetAdapter? MainAdapter(List<NetAdapter> adapters) =>
        adapters.FirstOrDefault(x => x.IPv4 != null && x.Gateway != null) ?? adapters.FirstOrDefault();

    /// <summary>
    /// Auto Pilot's short form: the main connected adapter's IPv4 servers, or that they come from
    /// the network. Registry only, safe on any thread. The DNS card uses <see cref="GetCurrentStatus"/>.
    /// </summary>
    public string GetCurrentDns()
    {
        var a = MainAdapter(GetPhysicalAdapters());
        if (a == null) return "No network adapter";

        if (!string.IsNullOrEmpty(a.StaticDns)) return string.Join(", ", Servers(a.StaticDns).Take(2));
        string from = string.Join(", ", Servers(a.DhcpDns).Take(2));
        bool   aside = SteppedAside.ContainsKey(a.Guid);
        return aside ? $"Automatic on this network{(from.Length > 0 ? $" ({from})" : "")}"
                     : $"Automatic{(from.Length > 0 ? $" ({from})" : "")}";
    }

    // ── What the DNS card shows ───────────────────────────────────────────────
    //
    // Both families, the way Windows Settings lists an adapter's DNS: "IPv4 DNS servers" and "IPv6
    // DNS servers", each server marked "(Encrypted)" or "(Unencrypted)". IPv6 matters as much as
    // IPv4: a router that hands out its own IPv6 DNS (most do now) answers every IPv6 lookup unless
    // IPv6 is set too.

    /// <summary>The main adapter's DNS, per family, ready to show. <see cref="Profile"/> is the
    /// Systema profile in use there, or null.</summary>
    public sealed record DnsStatus(string? Adapter, string V4, string V6, DnsProfile? Profile);

    /// <summary>What the DNS card shows. Registry only, safe on any thread.</summary>
    public DnsStatus GetCurrentStatus()
    {
        var a = MainAdapter(GetPhysicalAdapters());
        if (a == null) return new DnsStatus(null, "No network adapter", "No network adapter", null);

        var  encryption = EncryptionCheck();
        bool aside      = SteppedAside.ContainsKey(a.Guid);
        string v4 = DescribeFamily(Servers(a.StaticDns), Servers(a.DhcpDns), aside, encryption);
        string v6 = a.HasIPv6 ? DescribeFamily(StaticV6(a), NetworkV6(a), aside, encryption) : "Off on this adapter";
        var profile = Profiles.FirstOrDefault(p => !string.IsNullOrEmpty(p.Primary) && PrimaryIs(a.StaticDns, p.Primary));
        return new DnsStatus(a.Name, v4, v6, profile);
    }

    /// <summary>
    /// One family's line: its own servers, or "Automatic" with what the network hands out (on a
    /// network Systema steps aside for, that network's own). Pure.
    /// </summary>
    internal static string DescribeFamily(string[] own, string[] fromNetwork, bool networksOwn,
                                          Func<string, DnsEncryptionDecision> encryption)
    {
        if (own.Length > 0) return Marked(own.Take(2).ToArray(), encryption);
        string how = networksOwn ? "This network's own DNS" : "Automatic";
        return fromNetwork.Length == 0 ? how : $"{how}: {Marked(fromNetwork.Take(2).ToArray(), encryption)}";
    }

    /// <summary>Servers with Windows Settings' marks: once at the end when they agree, else each. Pure.</summary>
    internal static string Marked(string[] servers, Func<string, DnsEncryptionDecision> encryption)
    {
        var encrypted = servers.Select(s => encryption(s).Encrypted).ToArray();
        static string Mark(bool e) => e ? "(Encrypted)" : "(Unencrypted)";
        return encrypted.All(e => e == encrypted[0])
            ? $"{string.Join(", ", servers)} {Mark(encrypted[0])}"
            : string.Join(", ", servers.Select((s, i) => $"{s} {Mark(encrypted[i])}"));
    }

    /// <summary>
    /// What a profile sets, for the line under the picker: both families' servers and whether
    /// Windows will encrypt lookups to them once it's applied.
    /// </summary>
    public static string DescribeProfile(DnsProfile profile) =>
        DescribeProfile(profile, EncryptionCheck(turningOn: profile.SupportsDoH));

    internal static string DescribeProfile(DnsProfile p, Func<string, DnsEncryptionDecision> encryption)
    {
        if (string.IsNullOrEmpty(p.Primary))
            return "Uses the DNS each network hands out, for IPv4 and IPv6.";
        string text = string.IsNullOrEmpty(p.PrimaryV6)
            ? $"IPv4 {Both(p.Primary, p.Secondary)}."
            : $"IPv4 {Both(p.Primary, p.Secondary)}, IPv6 {Both(p.PrimaryV6, p.SecondaryV6)}.";
        var d = encryption(p.Primary);
        return d.Encrypted ? $"{text} Encrypted (DNS over HTTPS)." : $"{text} Not encrypted: {WhyNotEncrypted(d, ShortName(p))}.";

        static string Both(string first, string second) => string.IsNullOrEmpty(second) ? first : $"{first} and {second}";
    }

    private static string WhyNotEncrypted(DnsEncryptionDecision d, string provider) => d.Rule switch
    {
        DnsEncryptionRules.PolicyTurnsItOff => "a Windows policy on this PC keeps DNS unencrypted",
        DnsEncryptionRules.NoWindowsAddress => $"Windows has no encrypted address for {provider}",
        _                                   => "encrypted DNS is off in Windows",
    };

    /// <summary>The adapter's own IPv6 DNS servers (none when automatic).</summary>
    private static string[] StaticV6(NetAdapter a)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{Tcpip6InterfacesPath}\{a.Guid}");
            return Servers(key?.GetValue("NameServer") as string);
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>The IPv6 DNS servers the network handed out by DHCPv6.</summary>
    private static string[] NetworkV6(NetAdapter a)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{Tcpip6InterfacesPath}\{a.Guid}");
            return ParseV6Servers(key?.GetValue("Dhcpv6DNSServers") as byte[]);
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Dhcpv6DNSServers holds 16-byte IPv6 addresses end to end (read on the dev PC:
    /// 16 bytes, the router's 2600:1700:7107:2810::1). Pure.</summary>
    internal static string[] ParseV6Servers(byte[]? raw)
    {
        if (raw == null) return Array.Empty<string>();
        var list = new List<string>();
        for (int i = 0; i + 16 <= raw.Length; i += 16)
            list.Add(new IPAddress(raw.AsSpan(i, 16)).ToString());
        return list.ToArray();
    }

    // ── Encryption (DNS over HTTPS) ───────────────────────────────────────────

    private const string DnscacheParametersPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters";
    private const string DnsClientPolicyPath    = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient";

    /// <summary>
    /// Reads Windows' encryption facts once (policy, automatic encryption, the servers it knows an
    /// encrypted address for) and returns a per-server check that Core/DnsEncryptionRules.cs
    /// decides. <paramref name="turningOn"/>: for a profile about to be applied, which turns
    /// automatic encryption on. Registry only; never throws.
    /// </summary>
    internal static Func<string, DnsEncryptionDecision> EncryptionCheck(bool turningOn = false)
    {
        int? policy = null;
        bool auto   = false;
        var  known  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using (var p = Registry.LocalMachine.OpenSubKey(DnsClientPolicyPath))
                policy = p?.GetValue("DoHPolicy") is int v ? v : null;   // 1 prohibit, 2 allow, 3 require
            using var dc = Registry.LocalMachine.OpenSubKey(DnscacheParametersPath);
            auto = dc?.GetValue("EnableAutoDoh") is int e && e == 2;
            using var list = dc?.OpenSubKey("DohWellKnownServers");
            foreach (var name in list?.GetSubKeyNames() ?? Array.Empty<string>()) known.Add(Normal(name));
        }
        catch { /* unreadable: every server reads as unencrypted, which is the safe thing to say */ }

        bool forbids   = policy == 1;
        bool automatic = auto || turningOn || policy is 2 or 3;
        return server => DnsEncryptionRules.Decide(new DnsEncryptionFacts(
            PolicyForbids:      forbids,
            WindowsKnowsServer: known.Contains(Normal(server)),
            AutomaticOn:        automatic));

        static string Normal(string s) => IPAddress.TryParse(s.Trim(), out var ip) ? ip.ToString() : s.Trim();
    }

    // ── Domain-joined PCs ─────────────────────────────────────────────────────

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr nameBuffer, out int bufferType);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private const int NetSetupDomainName = 3;

    /// <summary>A PC joined to a work domain needs its domain's DNS for sign-in and internal
    /// names, so Auto Pilot leaves DNS alone there.</summary>
    private static readonly Lazy<bool> DomainJoined = new(() =>
    {
        try
        {
            if (NetGetJoinInformation(null, out IntPtr name, out int type) != 0) return false;
            NetApiBufferFree(name);
            return type == NetSetupDomainName;
        }
        catch { return false; }
    });

    // ── Auto Pilot's check ────────────────────────────────────────────────────

    /// <summary>
    /// Auto Pilot's DNS item: done when every real adapter has the profile, or is one Systema
    /// rightly leaves alone (the user's own DNS, a network that needs its own, a domain PC).
    /// Uses the same adapters and rules as the apply, so the two can't disagree.
    /// </summary>
    public (bool IsDone, string Detail) CheckForAutoPilot(DnsProfile profile)
    {
        if (string.IsNullOrEmpty(profile.Primary)) return (false, "");
        if (DomainJoined.Value) return (true, "Kept your organization's DNS (this PC is on a work domain)");

        var adapters = GetPhysicalAdapters();
        if (adapters.Count == 0) return (true, "No network adapter to set");

        string label = $"{ShortName(profile)} ({profile.Primary})";
        bool any = false, aside = false, own = false, user = false;
        foreach (var a in adapters)
        {
            // Set means both families: IPv4 alone leaves IPv6 lookups on the router's DNS.
            if (PrimaryIs(a.StaticDns, profile.Primary))
            {
                if (V6Done(a, profile)) { any = true; continue; }
                return (false, $"{label} on IPv4, but IPv6 isn't set on {a.Name} yet");
            }
            if (SteppedAside.ContainsKey(a.Guid))                                     { aside = true; continue; }
            if (!string.IsNullOrEmpty(a.StaticDns) && !IsSystemaProfile(a.StaticDns)) { user = true; continue; }
            // Only for a connected adapter: a disconnected one still holds the last network's data.
            if (a.IPv4 != null && a.Gateway != null &&
                NetworkHasOwnDnsServer(a.UsesDhcp, a.DhcpDns, a.Gateway))             { own = true; continue; }
            return (false, $"Current: {GetCurrentDns()}");
        }

        if (aside) return (true, $"{label}. Paused on this network until it allows outside DNS");
        if (own)   return (true, $"{label}. This network's own DNS is used here (Pi-hole or office network)");
        if (user && !any) return (true, "Kept your own DNS settings");
        return (true, label);
    }

    /// <summary>True when Auto Pilot's DNS item is done (see <see cref="CheckForAutoPilot"/>).</summary>
    public bool IsProfileApplied(DnsProfile profile) => CheckForAutoPilot(profile).IsDone;

    private static string ShortName(DnsProfile p) =>
        p.Name.Replace(" (Recommended)", "", StringComparison.Ordinal);

    // ── Applying ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Applies <paramref name="profile"/> to every real adapter (automatic DNS for the "System
    /// Default" profile). On a connected network that needs its own DNS, that adapter is left on
    /// the network's DNS for now and the watch switches it over later.
    /// <paramref name="fromAutoPilot"/>: leave alone DNS the user set themselves, and a PC on a
    /// work domain. The DNS card (an explicit choice) replaces them.
    /// </summary>
    public async Task<TweakResult> ApplyProfileAsync(DnsProfile profile, bool fromAutoPilot = false)
    {
        // Validate before doing anything.
        if (!string.IsNullOrEmpty(profile.Primary) && !IPAddress.TryParse(profile.Primary.Trim(), out _))
            return TweakResult.Fail("Primary DNS address is invalid.");

        if (fromAutoPilot && DomainJoined.Value)
            return TweakResult.Ok("DNS left as it is: this PC uses its organization's DNS.");

        Log.Info("DnsService", $"Applying DNS profile: {profile.Name} ({profile.Primary}){(fromAutoPilot ? " for Auto Pilot" : "")}");

        // Large-stack thread: the netsh fallback spawns processes, which AV/EDR hooks can make deep.
        return await ThreadHelper.RunOnLargeStackAsync(() => ApplyCore(profile, fromAutoPilot));
    }

    private TweakResult ApplyCore(DnsProfile profile, bool fromAutoPilot)
    {
        try
        {
            var adapters = GetPhysicalAdapters();
            if (adapters.Count == 0)
                return TweakResult.Fail("No network adapter Systema can set DNS on was found.");

            bool automatic = string.IsNullOrEmpty(profile.Primary);
            var  set = new List<string>(); var kept = new List<string>(); var aside = new List<string>(); var failed = new List<string>();
            var  v6Missed = new List<string>();   // IPv4 right, but Windows didn't take the IPv6 servers
            bool wrote = false, anyV6 = false;

            lock (WriteGate)
            {
                _settingsStore.DnsIntentPrimary = automatic ? "" : profile.Primary;

                foreach (var a in adapters)
                {
                    anyV6 |= a.HasIPv6;
                    if (automatic)
                    {
                        // An explicit "automatic": that is now this adapter's setting, so uninstall
                        // mustn't bring back what it had before Systema. Forget the record.
                        SteppedAside.TryRemove(a.Guid, out _);
                        ForgetOriginal(a.Guid);
                        if (string.IsNullOrEmpty(a.StaticDns) && !HasStaticV6(a)) { set.Add(a.Name); continue; }
                        wrote = true;
                        if (WriteDns(a, null, out bool cleared6)) { set.Add(a.Name); if (!cleared6) v6Missed.Add(a.Name); }
                        else failed.Add(a.Name);
                        continue;
                    }

                    if (fromAutoPilot && !string.IsNullOrEmpty(a.StaticDns) && !IsSystemaProfile(a.StaticDns))
                    { kept.Add(a.Name); continue; }   // the user's own DNS

                    if (PrimaryIs(a.StaticDns, profile.Primary) && V6Done(a, profile) && !SteppedAside.ContainsKey(a.Guid))
                    { set.Add(a.Name); continue; }    // already set (IPv6 too)

                    RecordOriginal(a);   // before any write, so uninstall can put it back

                    string? reason = a.IPv4 != null && a.Gateway != null ? WhyStepAside(a, profile) : null;
                    if (reason != null)
                    {
                        SteppedAside[a.Guid] = reason;
                        if (IsSystemaProfile(a.StaticDns)) { WriteDns(a, null); wrote = true; }
                        aside.Add(a.Name);
                        continue;
                    }

                    wrote = true;
                    if (WriteDns(a, profile, out bool set6))
                    {
                        set.Add(a.Name);
                        SteppedAside.TryRemove(a.Guid, out _);
                        if (!set6) v6Missed.Add(a.Name);
                    }
                    else failed.Add(a.Name);
                }
            }

            if (!automatic && profile.SupportsDoH) EnableDoH();
            if (wrote) FlushResolverCache();   // or answers kept from the old servers carry on being used
            ArmRecheck();

            Log.Info("DnsService", $"DNS {(automatic ? "automatic" : profile.Name)}: set on [{string.Join(", ", set)}]" +
                (v6Missed.Count > 0 ? $", IPv6 NOT taken on [{string.Join(", ", v6Missed)}]"        : "") +
                (aside.Count  > 0 ? $", network's own DNS for now on [{string.Join(", ", aside)}]" : "") +
                (kept.Count   > 0 ? $", user's own DNS kept on [{string.Join(", ", kept)}]"         : "") +
                (failed.Count > 0 ? $", FAILED on [{string.Join(", ", failed)}]"                    : ""));

            if (failed.Count > 0 && set.Count == 0 && aside.Count == 0)
                return TweakResult.Fail($"Windows didn't accept the DNS change on {string.Join(", ", failed)}.");
            return TweakResult.Ok(ResultMessage(profile, anyV6, v6Missed, aside.Count > 0, kept,
                                                automatic ? default : EncryptionCheck()(profile.Primary)));
        }
        catch (Exception ex)
        {
            Log.Error("DnsService", "Failed to apply DNS profile", ex);
            return TweakResult.FromException(ex);
        }
    }

    /// <summary>
    /// What the card says after an apply: which families were set, whether lookups are encrypted,
    /// and anything that isn't as chosen (IPv6 Windows refused, a network using its own DNS, the
    /// user's own DNS kept). Pure.
    /// </summary>
    internal static string ResultMessage(DnsProfile profile, bool anyIpv6, IReadOnlyList<string> v6Missed,
                                         bool steppedAside, IReadOnlyList<string> kept, DnsEncryptionDecision encryption)
    {
        string msg;
        if (string.IsNullOrEmpty(profile.Primary))
            msg = anyIpv6 ? "DNS is automatic again: each network's own DNS is used, for IPv4 and IPv6."
                          : "DNS is automatic again: each network's own DNS is used.";
        else
        {
            string name = ShortName(profile);
            msg = $"DNS set to {name} for {(anyIpv6 ? "IPv4 and IPv6" : "IPv4")}" +
                  (encryption.Encrypted ? ", encrypted (DNS over HTTPS)." : $". Not encrypted: {WhyNotEncrypted(encryption, name)}.");
            if (!anyIpv6) msg += " IPv6 is off on this PC's network adapters, so there's nothing to set for it.";
        }
        if (v6Missed.Count > 0)
            msg += $" Windows didn't accept the IPv6 change on {string.Join(", ", v6Missed)}, so IPv6 lookups there stay as they were.";
        if (steppedAside)
            msg += " The network you're on needs its own DNS, so Windows uses it here until it doesn't.";
        if (kept.Count > 0)
            msg += $" Your own DNS on {string.Join(", ", kept)} was kept.";
        return msg;
    }

    /// <summary>
    /// Why this connected adapter should use the network's DNS right now, or null: the network
    /// hands out its own DNS server, or it won't let a DNS query reach the profile's servers.
    /// Null too when the adapter turns out not to be on a network after all (its address is a
    /// leftover from the last one), since there's nothing to decide until it is.
    /// </summary>
    private static string? WhyStepAside(NetAdapter a, DnsProfile profile)
    {
        if (NetworkHasOwnDnsServer(a.UsesDhcp, a.DhcpDns, a.Gateway)) return StepAsideNetworkDns;
        if (a.IPv4 != null && Probe(a.IPv4, profile) == ProbeResult.Blocked) return StepAsideBlocked;
        return null;
    }

    private const string StepAsideBlocked    = "blocks outside DNS";
    private const string StepAsideNetworkDns = "has its own DNS server";

    // ── Writing DNS ───────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DNS_INTERFACE_SETTINGS
    {
        public uint  Version;
        public ulong Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Domain;
        [MarshalAs(UnmanagedType.LPWStr)] public string? NameServer;
        [MarshalAs(UnmanagedType.LPWStr)] public string? SearchList;
        public uint  RegistrationEnabled;
        public uint  RegisterAdapterName;
        public uint  EnableLLMNR;
        public uint  QueryAdapterName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ProfileNameServer;
    }

    private const uint  DNS_INTERFACE_SETTINGS_VERSION1 = 1;
    private const ulong DNS_SETTING_IPV6       = 0x0001;
    private const ulong DNS_SETTING_NAMESERVER = 0x0002;

    // Windows 10 2004+ (iphlpapi). Writes the adapter's DNS and tells the DNS client at once.
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetInterfaceDnsSettings(Guid interfaceGuid, ref DNS_INTERFACE_SETTINGS settings);

    private static bool WriteDns(NetAdapter a, DnsProfile? profile) => WriteDns(a, profile, out _);

    /// <summary>
    /// Sets an adapter's DNS to <paramref name="profile"/>'s servers, IPv4 and IPv6 (where IPv6 is
    /// on), or both back to automatic when null. Each family is read back from the registry; netsh
    /// is the fallback. Returns whether IPv4 ended up right; <paramref name="v6Ok"/> says whether
    /// IPv6 did too (true when IPv6 doesn't apply), so the result can say when it didn't.
    /// </summary>
    private static bool WriteDns(NetAdapter a, DnsProfile? profile, out bool v6Ok)
    {
        string v4 = profile == null ? "" : Join(profile.Primary, profile.Secondary);
        string v6 = profile == null ? "" : Join(profile.PrimaryV6, profile.SecondaryV6);

        bool ok4 = WriteFamily(a, v4, ipv6: false);
        v6Ok = true;
        if (a.HasIPv6 && (profile == null || v6.Length > 0))
        {
            v6Ok = WriteFamily(a, v6, ipv6: true);
            if (!v6Ok)
                Log.Warn("DnsService", $"IPv6 DNS on {a.Name} couldn't be {(v6.Length > 0 ? "set" : "cleared")}; IPv4 is {(ok4 ? "fine" : "not set either")}");
        }
        return ok4;

        static string Join(string first, string second) =>
            string.Join(",", new[] { first, second }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool DnsFlushResolverCacheNative();

    /// <summary>Clears Windows' DNS cache (what "ipconfig /flushdns" does), so every lookup from now
    /// on goes to the servers just chosen instead of answers kept from the old ones.</summary>
    private static void FlushResolverCache()
    {
        try
        {
            if (!DnsFlushResolverCacheNative())
                Log.Info("DnsService", "Windows didn't clear its DNS cache; old answers expire on their own.");
        }
        catch (Exception ex) { Log.Info("DnsService", $"Clearing the DNS cache failed ({ex.Message}); old answers expire on their own."); }
    }

    private static bool WriteFamily(NetAdapter a, string servers, bool ipv6)
    {
        if (!System.Guid.TryParse(a.Guid, out var guid)) return false;
        try
        {
            var s = new DNS_INTERFACE_SETTINGS
            {
                Version    = DNS_INTERFACE_SETTINGS_VERSION1,
                Flags      = DNS_SETTING_NAMESERVER | (ipv6 ? DNS_SETTING_IPV6 : 0),
                NameServer = servers,
            };
            uint rc = SetInterfaceDnsSettings(guid, ref s);
            if (rc == 0 && ReadsBack(a.Guid, servers, ipv6)) return true;
            Log.Info("DnsService", $"SetInterfaceDnsSettings on {a.Name} ({(ipv6 ? "IPv6" : "IPv4")}) returned {rc}; trying netsh");
        }
        catch (EntryPointNotFoundException) { /* older Windows: netsh below */ }
        catch (Exception ex) { Log.Info("DnsService", $"SetInterfaceDnsSettings on {a.Name} failed ({ex.Message}); trying netsh"); }

        WriteViaNetsh(a.Name, servers, ipv6);
        return ReadsBack(a.Guid, servers, ipv6);
    }

    /// <summary>True when the registry holds exactly <paramref name="servers"/> as the static list
    /// ("" = automatic, i.e. no static list).</summary>
    private static bool ReadsBack(string guid, string servers, bool ipv6)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{(ipv6 ? Tcpip6InterfacesPath : TcpipInterfacesPath)}\{guid}");
            var now  = Servers(key?.GetValue("NameServer") as string);
            var want = Servers(servers);
            return now.SequenceEqual(want, StringComparer.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void WriteViaNetsh(string adapterName, string servers, bool ipv6)
    {
        string family = ipv6 ? "ipv6" : "ipv4";
        string name   = adapterName.Replace("\"", "\\\"");   // never let a name break out of its quotes
        var    list   = Servers(servers);
        if (list.Length == 0)
        {
            RunNetsh($"interface {family} set dnsservers name=\"{name}\" source=dhcp");
            return;
        }
        // validate=no: otherwise netsh tries to reach each server first, which stalls on a network that blocks it.
        RunNetsh($"interface {family} set dnsservers name=\"{name}\" source=static address={list[0]} register=primary validate=no");
        for (int i = 1; i < list.Length; i++)
            RunNetsh($"interface {family} add dnsservers name=\"{name}\" address={list[i]} index={i + 1} validate=no");
    }

    private static void RunNetsh(string args)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("netsh", args) { UseShellExecute = false, CreateNoWindow = true });
            proc?.WaitForExit(5_000);
        }
        catch (Exception ex) { Log.Warn("DnsService", $"netsh {args} failed: {ex.Message}"); }
    }

    /// <summary>True when IPv6 DNS already matches the profile, or doesn't apply (IPv6 off on this
    /// adapter, or a profile without IPv6 servers).</summary>
    private static bool V6Done(NetAdapter a, DnsProfile profile)
    {
        if (!a.HasIPv6 || string.IsNullOrEmpty(profile.PrimaryV6)) return true;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{Tcpip6InterfacesPath}\{a.Guid}");
            return PrimaryIs(key?.GetValue("NameServer") as string, profile.PrimaryV6);
        }
        catch { return true; }
    }

    private static bool HasStaticV6(NetAdapter a)
    {
        if (!a.HasIPv6) return false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{Tcpip6InterfacesPath}\{a.Guid}");
            return Servers(key?.GetValue("NameServer") as string).Length > 0;
        }
        catch { return false; }
    }

    private static void EnableDoH()
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(
                @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters", true);
            key.SetValue("EnableAutoDoh", 2, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Warn("DnsService", $"EnableDoH failed: {ex.Message}"); }
    }

    // ── Originals (undo data) ─────────────────────────────────────────────────

    internal sealed record OriginalDns(string V4, string V6);

    private static readonly SettingsService _settingsStore = new();   // registry-backed, safe to share
    private static readonly object WriteGate = new();

    internal static Dictionary<string, OriginalDns> ReadOriginals()
    {
        try
        {
            string json = _settingsStore.DnsOriginals;
            return string.IsNullOrWhiteSpace(json)
                ? new(StringComparer.OrdinalIgnoreCase)
                : new(JsonSerializer.Deserialize<Dictionary<string, OriginalDns>>(json) ?? new(), StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>
    /// Records an adapter's DNS before Systema first changes it. A static list that is already one
    /// of Systema's profiles was set by an older version, so the original is taken to be automatic,
    /// which is what every version put back before.
    /// </summary>
    private static void RecordOriginal(NetAdapter a)
    {
        var all = ReadOriginals();
        if (all.ContainsKey(a.Guid)) return;   // first record wins

        string v4 = IsSystemaProfile(a.StaticDns) ? "" : string.Join(",", Servers(a.StaticDns));
        string v6 = "";
        if (a.HasIPv6)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"{Tcpip6InterfacesPath}\{a.Guid}");
                string cur = string.Join(",", Servers(key?.GetValue("NameServer") as string));
                bool systemas = Profiles.Any(p => !string.IsNullOrEmpty(p.PrimaryV6) && PrimaryIs(cur, p.PrimaryV6));
                v6 = systemas ? "" : cur;
            }
            catch { }
        }
        all[a.Guid] = new OriginalDns(v4, v6);
        _settingsStore.DnsOriginals = JsonSerializer.Serialize(all);
    }

    private static void ForgetOriginal(string guid)
    {
        var all = ReadOriginals();
        if (all.Remove(guid)) _settingsStore.DnsOriginals = all.Count == 0 ? "" : JsonSerializer.Serialize(all);
    }

    /// <summary>
    /// Uninstall: puts back each adapter's DNS from before Systema, but only while Systema's change
    /// is still in place (a profile, or automatic after stepping aside); DNS the user has set since
    /// is theirs. An adapter on a Systema profile with no record (an older version set it) goes to
    /// automatic. Then forgets the profile and the records.
    /// </summary>
    public void RestoreOriginalDns()
    {
        lock (WriteGate)
        {
            var originals = ReadOriginals();
            foreach (var a in GetPhysicalAdapters())
            {
                bool systemas = IsSystemaProfile(a.StaticDns);
                if (originals.TryGetValue(a.Guid, out var o))
                {
                    if (!systemas && !string.IsNullOrEmpty(a.StaticDns)) continue;   // the user changed it since
                    WriteFamily(a, o.V4, ipv6: false);
                    if (a.HasIPv6) WriteFamily(a, o.V6, ipv6: true);
                    Log.Info("DnsService", $"Uninstall: {a.Name} DNS put back to {(o.V4.Length > 0 ? o.V4 : "automatic")}");
                }
                else if (systemas)
                {
                    WriteDns(a, null);
                    Log.Info("DnsService", $"Uninstall: {a.Name} DNS set back to automatic");
                }
            }
            _settingsStore.DnsOriginals    = "";
            _settingsStore.DnsIntentPrimary = "";
            SteppedAside.Clear();
        }
    }

    // ── Watching the network ──────────────────────────────────────────────────
    //
    // Only while a profile is kept. On every address change (debounced) each connected adapter is
    // checked: step aside where the network needs its own DNS, come back where it allows the
    // profile. A login page is waited out with a 1-minute recheck that only runs while needed.

    /// <summary>Adapters on the network's own DNS for now, by GUID, with why.</summary>
    private static readonly ConcurrentDictionary<string, string> SteppedAside = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Adapters whose missing IPv6 servers the watch has tried to add this session.</summary>
    private static readonly HashSet<string> V6Completed = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object WatchGate = new();
    private static bool   _watching;
    private static System.Threading.Timer? _debounce;
    private static System.Threading.Timer? _recheck;
    private static int    _evaluating;
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>Starts the network watch (once per process). Cheap when no profile is kept.</summary>
    public void StartNetworkWatch()
    {
        lock (WatchGate)
        {
            if (_watching) return;
            _watching = true;
            NetworkChange.NetworkAddressChanged += (_, _) => ScheduleEvaluation(TimeSpan.FromSeconds(5));
        }
        // Upgrades: versions before 0.7.374 set the profile without remembering it, so adopt the
        // one already on the adapters, or the watch would never step aside for those PCs.
        _ = Task.Run(() =>
        {
            try
            {
                if (string.IsNullOrEmpty(_settingsStore.DnsIntentPrimary))
                {
                    var onAdapter = GetPhysicalAdapters()
                        .Select(a => Profiles.FirstOrDefault(p => !string.IsNullOrEmpty(p.Primary) && PrimaryIs(a.StaticDns, p.Primary)))
                        .FirstOrDefault(p => p != null);
                    if (onAdapter != null)
                    {
                        _settingsStore.DnsIntentPrimary = onAdapter.Primary;
                        Log.Info("DnsService", $"DNS: {ShortName(onAdapter)} found on this PC's adapters; the network watch keeps it from now on");
                    }
                }
            }
            catch (Exception ex) { Log.Warn("DnsService", $"DNS profile adoption failed: {ex.Message}"); }
        });
        ScheduleEvaluation(TimeSpan.FromSeconds(15));   // once after startup settles
    }

    private static void ScheduleEvaluation(TimeSpan delay)
    {
        lock (WatchGate)
        {
            _debounce ??= new System.Threading.Timer(_ => Evaluate());
            _debounce.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private static void ArmRecheck()
    {
        lock (WatchGate)
        {
            bool waiting = SteppedAside.Values.Contains(StepAsideBlocked);
            if (waiting) { _recheck ??= new System.Threading.Timer(_ => Evaluate()); _recheck.Change(RecheckEvery, RecheckEvery); }
            else _recheck?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>One pass over the connected adapters. Never two at once; never throws.</summary>
    private static void Evaluate()
    {
        if (Interlocked.CompareExchange(ref _evaluating, 1, 0) != 0) return;
        try
        {
            var profile = ProfileFor(_settingsStore.DnsIntentPrimary);
            if (profile == null) { SteppedAside.Clear(); ArmRecheck(); return; }

            foreach (var a in GetPhysicalAdapters())
            {
                if (a.IPv4 == null || a.Gateway == null) continue;   // not on a network right now

                bool ours  = PrimaryIs(a.StaticDns, profile.Primary);
                bool aside = SteppedAside.TryGetValue(a.Guid, out string? was);
                if (!ours && !aside) continue;   // not one Systema manages right now

                string? reason = WhyStepAside(a, profile);
                lock (WriteGate)
                {
                    if (reason != null)
                    {
                        RecordOriginal(a);   // first record wins, so this is a no-op once recorded
                        if (ours && WriteDns(a, null))
                            Log.Info("DnsService", $"DNS: the network on {a.Name} {reason}, so its own DNS is used while connected");
                        SteppedAside[a.Guid] = reason;
                    }
                    else if (aside)
                    {
                        RecordOriginal(a);
                        if (WriteDns(a, profile))
                        {
                            SteppedAside.TryRemove(a.Guid, out _);
                            Log.Info("DnsService", $"DNS: {ShortName(profile)} is back on {a.Name} (the network {was} no longer)");
                        }
                    }
                    else if (!V6Done(a, profile) && V6Completed.Add(a.Guid))
                    {
                        // Set for IPv4 by an older version, which didn't do IPv6: finish it, once
                        // per session (if Windows refuses IPv6 here, no point retrying every change).
                        RecordOriginal(a);
                        if (WriteDns(a, profile, out bool v6Ok) && v6Ok)
                            Log.Info("DnsService", $"DNS: {ShortName(profile)} IPv6 servers added on {a.Name}");
                    }
                }
            }
        }
        catch (Exception ex) { Log.Warn("DnsService", $"Network check failed: {ex.Message}"); }
        finally
        {
            ArmRecheck();
            Interlocked.Exchange(ref _evaluating, 0);
        }
    }

    // ── The reachability probe ────────────────────────────────────────────────
    // One standard DNS question (A record for Windows' own connectivity-check name) sent to the
    // profile's server from the adapter's own address. Any answer at all means the network lets
    // DNS through; silence means it doesn't (or there's no route). ~20 ms when it works, up to
    // 4 s when it doesn't. Nothing is installed or changed by it.

    private const string ProbeHost = "www.msftconnecttest.com";

    /// <summary>A minimal DNS query: header with recursion desired, one question, type A, class IN.</summary>
    internal static byte[] BuildDnsQuery(ushort id, string host)
    {
        var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in host.TrimEnd('.').Split('.'))
        {
            bytes.Add((byte)label.Length);
            bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        bytes.AddRange(new byte[] { 0, 0, 1, 0, 1 });
        return bytes.ToArray();
    }

    /// <summary>True when <paramref name="reply"/> is a DNS response (QR bit set) to query <paramref name="id"/>.</summary>
    internal static bool IsDnsResponseTo(byte[] reply, int length, ushort id) =>
        length >= 12 && reply[0] == (byte)(id >> 8) && reply[1] == (byte)id && (reply[2] & 0x80) != 0;

    internal enum ProbeResult { Reachable, Blocked, NotConnected }

    private static ProbeResult Probe(string localIPv4, DnsProfile profile)
    {
        foreach (var server in new[] { profile.Primary, profile.Secondary })
        {
            if (string.IsNullOrEmpty(server)) continue;
            var r = ProbeOnce(localIPv4, server, TimeSpan.FromSeconds(2));
            if (r != ProbeResult.Blocked) return r;   // an answer, or not on a network at all
        }
        return ProbeResult.Blocked;
    }

    private static ProbeResult ProbeOnce(string localIPv4, string server, TimeSpan timeout)
    {
        Socket socket;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Parse(localIPv4), 0));   // from this adapter
        }
        catch { return ProbeResult.NotConnected; }   // the address isn't on this PC now: a leftover

        using (socket)
        {
            try
            {
                socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
                ushort id = (ushort)Random.Shared.Next(1, 0xFFFF);
                socket.SendTo(BuildDnsQuery(id, ProbeHost), new IPEndPoint(IPAddress.Parse(server), 53));

                var buffer   = new byte[512];
                var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
                while (Environment.TickCount64 < deadline)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = socket.ReceiveFrom(buffer, ref from);
                    if (IsDnsResponseTo(buffer, n, id)) return ProbeResult.Reachable;
                }
            }
            catch { /* timeout or no route */ }
        }
        return ProbeResult.Blocked;
    }
}
