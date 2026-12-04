// DnsAdapterTests.cs
//
// #6  DNS 1.1.1.1 landed on the wrong adapters (picked by friendly name, so Tailscale, ZeroTier,
//     WireGuard, WSL and corporate VPNs named "Ethernet 2" got it), broke hotel login pages,
//     overrode Pi-hole, only set IPv4, and the check read a VPN adapter the apply skipped.
//     Now: real, present adapters only (the Windows physical-adapter flag), the network's own DNS
//     on networks that need it, IPv6 too, originals recorded for uninstall, and Auto Pilot never
//     replaces the user's own DNS or a work domain's.

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Systema.Core;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class DnsAdapterTests
{
    // ── Which adapters are real network hardware ────────────────────────────
    // Characteristics: NCF_VIRTUAL 0x1, NCF_PHYSICAL 0x4. IfType: 6 Ethernet, 71 Wi-Fi, 53 virtual.

    [Theory]
    // The dev laptop's real adapters (registry, 2026-11-28):
    [InlineData(0x84, @"PCI\VEN_8086&DEV_06F0&SUBSYS_00748086", 71, "Intel(R) Wi-Fi 6 AX201 160MHz", "Wi-Fi")]
    [InlineData(0x84, @"USB\VID_0BDA&PID_8153\001000001",        6, "Realtek USB GbE Family Controller", "Ethernet 2")]
    // Other people's PCs:
    [InlineData(0x84, @"PCI\VEN_10EC&DEV_8125",                  6, "Realtek Gaming 2.5GbE Family Controller", "Ethernet")]
    [InlineData(0x84, @"PCI\VEN_8086&DEV_2725",                 71, "Intel(R) Wi-Fi 6E AX210 160MHz", "Wi-Fi")]
    [InlineData(0x84, @"VMBUS\{f8615163-df3e-46c5-913f-f2d2f965ed0e}", 6, "Microsoft Hyper-V Network Adapter", "Ethernet")]   // inside a VM: its real connection
    [InlineData(0x84, @"PCI\VEN_15AD&DEV_07B0",                  6, "vmxnet3 Ethernet Adapter", "Ethernet0")]                // VMware guest
    public void RealAdaptersAreChanged(int chars, string instance, int ifType, string desc, string name) =>
        Assert.True(DnsService.IsPhysicalAdapter(chars, instance, ifType, desc, name));

    [Theory]
    // The dev laptop's virtual adapters:
    [InlineData(0x01, @"BTH\MS_BTHPAN\7&2B2B3F9C&0&2",       6, "Bluetooth Device (Personal Area Network)", "Bluetooth Network Connection 2")]
    [InlineData(0x09, @"ROOT\KDNIC\0000",                    6, "Microsoft Kernel Debug Network Adapter", "Ethernet (Kernel Debugger)")]
    [InlineData(0x09, @"{5d624f94-8850-40c3-a3fa-a4fd2080baf3}\VWIFIMP_WFD\5&1", 71, "Microsoft Wi-Fi Direct Virtual Adapter", "Local Area Connection* 11")]
    [InlineData(0x29, @"SWD\MSRRAS\MS_NDISWANIP",            6, "WAN Miniport (IP)", "Local Area Connection* 8")]
    // VPNs and virtual switches on other people's PCs, including ones named like real adapters:
    [InlineData(0x81, @"ROOT\NET\0000",                      6, "TAP-Windows Adapter V9", "Ethernet 2")]              // OpenVPN / corporate VPN
    [InlineData(0x01, @"SWD\Wintun\{6BA4E9C2}",             53, "Tailscale Tunnel", "Tailscale")]
    [InlineData(0x01, @"SWD\Wintun\{0A1B2C3D}",             53, "WireGuard Tunnel", "Ethernet 3")]
    [InlineData(0x01, @"ROOT\VMS_MP\0000",                   6, "Hyper-V Virtual Ethernet Adapter", "vEthernet (WSL)")]
    [InlineData(0x01, @"ROOT\ZTTAP300\0000",                 6, "ZeroTier Virtual Port", "Ethernet 4")]
    [InlineData(0x84, @"ROOT\NET\0001",                      6, "Some VPN Adapter", "Ethernet 5")]                   // claims physical, but software-made
    [InlineData(0x84, @"PCI\VEN_XXXX",                       6, "PANGP Virtual Ethernet Adapter", "Ethernet 6")]      // claims physical, named virtual
    [InlineData(0x84, @"USB\VID_XXXX",                     243, "Qualcomm Snapdragon X55 5G", "Cellular")]            // mobile broadband: left alone
    public void VirtualAndVpnAdaptersAreNever(int chars, string instance, int ifType, string desc, string name) =>
        Assert.False(DnsService.IsPhysicalAdapter(chars, instance, ifType, desc, name));

    [Fact]
    public void ReadingTheAdaptersNeverThrowsAndReturnsOnlyEthernetOrWifi()
    {
        var adapters = DnsService.GetPhysicalAdapters();
        Assert.All(adapters, a => Assert.Contains(a.IfType, new[] { 6, 71 }));
        Assert.All(adapters, a => Assert.StartsWith("{", a.Guid));
    }

    // ── Networks that need their own DNS ────────────────────────────────────

    [Theory]
    [InlineData("192.168.1.2",        "192.168.1.1")]    // a Pi-hole next to the router
    [InlineData("192.168.1.2 1.1.1.1","192.168.1.1")]    // Pi-hole with a public fallback
    [InlineData("10.0.0.5 10.0.0.6",  "10.0.0.1")]       // an office network's internal DNS
    [InlineData("172.16.5.5",         "172.16.0.1")]
    public void ALocalDnsServerThatIsntTheRouterIsTheNetworksOwn(string dhcpDns, string gateway) =>
        Assert.True(DnsService.NetworkHasOwnDnsServer(usesDhcp: true, dhcpDns, gateway));

    [Theory]
    [InlineData("192.168.1.1",        "192.168.1.1")]    // the router itself: an ordinary home network
    [InlineData("1.1.1.1 1.0.0.1",    "192.168.68.1")]   // the dev laptop's router hands out Cloudflare
    [InlineData("8.8.8.8 8.8.4.4",    "192.168.0.1")]    // the ISP's or Google's public servers
    [InlineData("172.32.0.1",         "192.168.0.1")]    // not a private range
    [InlineData("",                   "192.168.0.1")]
    public void TheRouterOrPublicServersAreNot(string dhcpDns, string gateway) =>
        Assert.False(DnsService.NetworkHasOwnDnsServer(usesDhcp: true, dhcpDns, gateway));

    [Fact]
    public void StaticAddressingHasNoNetworkDnsToRespect() =>
        Assert.False(DnsService.NetworkHasOwnDnsServer(usesDhcp: false, "192.168.1.2", "192.168.1.1"));

    // ── The reachability probe ──────────────────────────────────────────────

    [Fact]
    public void TheProbeIsAStandardDnsQuestion()
    {
        var q = DnsService.BuildDnsQuery(0xBEEF, "www.msftconnecttest.com");
        Assert.Equal(new byte[] { 0xBE, 0xEF, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 }, q[..12]);   // id, RD, 1 question
        Assert.Equal(3, q[12]);                                                                   // "www"
        Assert.Equal("www", System.Text.Encoding.ASCII.GetString(q, 13, 3));
        Assert.Equal(new byte[] { 0, 0, 1, 0, 1 }, q[^5..]);                                      // root, type A, class IN
        Assert.Equal(12 + 1 + 3 + 1 + 15 + 1 + 3 + 5, q.Length);
    }

    [Fact]
    public void OnlyAnAnswerToOurQuestionCounts()
    {
        var reply = new byte[12]; reply[0] = 0xBE; reply[1] = 0xEF; reply[2] = 0x81;
        Assert.True(DnsService.IsDnsResponseTo(reply, 12, 0xBEEF));
        Assert.False(DnsService.IsDnsResponseTo(reply, 12, 0xBEEE));   // someone else's answer
        reply[2] = 0x01;
        Assert.False(DnsService.IsDnsResponseTo(reply, 12, 0xBEEF));   // our own query echoed, not an answer
        Assert.False(DnsService.IsDnsResponseTo(reply, 11, 0xBEEF));   // too short
    }

    // ── Profiles ───────────────────────────────────────────────────────────

    [Fact]
    public void EveryProfileSetsIpv6Too()
    {
        foreach (var p in DnsService.Profiles.Where(p => !string.IsNullOrEmpty(p.Primary)))
        {
            Assert.True(IPAddress.TryParse(p.PrimaryV6, out var a) && a.AddressFamily == AddressFamily.InterNetworkV6, p.Name);
            Assert.True(IPAddress.TryParse(p.SecondaryV6, out var b) && b.AddressFamily == AddressFamily.InterNetworkV6, p.Name);
        }
    }

    [Fact]
    public void SystemasOwnProfilesAreRecognisedAndTheUsersOwnDnsIsNot()
    {
        Assert.True(DnsService.IsSystemaProfile("1.1.1.1,1.0.0.1"));
        Assert.True(DnsService.IsSystemaProfile("8.8.8.8 8.8.4.4"));
        Assert.False(DnsService.IsSystemaProfile("9.9.9.9,149.112.112.112"));   // Quad9, set by hand
        Assert.False(DnsService.IsSystemaProfile("192.168.1.2"));              // a Pi-hole set by hand
        Assert.False(DnsService.IsSystemaProfile(""));
    }

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p).Replace("\r\n", "\n");
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string Body(string src, string signature)
    {
        int start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        int open = src.IndexOf('{', start), depth = 0;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) return src[open..(i + 1)];
        }
        throw new InvalidOperationException($"unbalanced braces after {signature}");
    }

    private static readonly string Dns  = Read("src", "Systema", "Services", "DnsService.cs");
    private static readonly string Dash = Read("src", "Systema", "ViewModels", "DashboardViewModel.cs");

    /// <summary>The source without comments, for "never calls X" checks (comments may name X to say why).</summary>
    private static string CodeOnly(string src) =>
        string.Join("\n", src.Split('\n').Select(l => { int c = l.IndexOf("//", StringComparison.Ordinal); return c >= 0 ? l[..c] : l; }));

    [Fact]
    public void AdaptersAreReadWithoutEnumeratingNetworkDrivers()
    {
        Assert.DoesNotContain("GetAllNetworkInterfaces", CodeOnly(Dns));   // hangs / crashes inside some VPN and AV filter drivers
        Assert.Contains("CM_Locate_DevNodeW", Dns);              // presence, so ghost adapters drop out
        Assert.Contains("SetInterfaceDnsSettings", Dns);         // no netsh spawn per adapter
        Assert.Contains("validate=no", Dns);                     // the netsh fallback can't stall on a blocked network
    }

    [Fact]
    public void TheOriginalIsRecordedBeforeEveryWrite()
    {
        string apply = Body(Dns, "private TweakResult ApplyCore(DnsProfile profile, bool fromAutoPilot)");
        int record = apply.IndexOf("RecordOriginal(a);", StringComparison.Ordinal);
        int write  = apply.IndexOf("WriteDns(a, profile, out bool set6)", StringComparison.Ordinal);
        Assert.True(record > 0 && record < write);
        // An explicit "automatic" is the user's new setting: uninstall mustn't undo it.
        Assert.Contains("ForgetOriginal(a.Guid);", apply);

        string watch = Body(Dns, "private static void Evaluate()");
        Assert.Contains("RecordOriginal(a);", watch);
    }

    [Fact]
    public void AutoPilotLeavesTheUsersOwnDnsAndWorkDomainsAlone()
    {
        string apply = Body(Dns, "private TweakResult ApplyCore(DnsProfile profile, bool fromAutoPilot)");
        Assert.Contains("fromAutoPilot && !string.IsNullOrEmpty(a.StaticDns) && !IsSystemaProfile(a.StaticDns)", apply);
        Assert.Contains("if (fromAutoPilot && DomainJoined.Value)", Dns);

        // Both of Auto Pilot's DNS applies say so, and its check uses the same rules.
        Assert.Equal(2, Dash.Split("ApplyProfileAsync(cloudflare, fromAutoPilot: true)").Length - 1
                      + Dash.Split("ApplyProfileAsync(cf, fromAutoPilot: true)").Length - 1);
        Assert.Contains("_dnsService.CheckForAutoPilot(cf)", Dash);
    }

    [Fact]
    public void UninstallPutsEachAdaptersOwnDnsBack()
    {
        string uninstall = Read("src", "Systema", "Services", "UninstallCleanupService.cs");
        Assert.Contains("new DnsService().RestoreOriginalDns()", uninstall);
        Assert.DoesNotContain("ApplyProfileAsync(dhcp)", uninstall);   // it used to force every adapter to automatic

        string restore = Body(Dns, "public void RestoreOriginalDns()");
        Assert.Contains("if (!systemas && !string.IsNullOrEmpty(a.StaticDns)) continue;", restore);   // the user's since-change is theirs
    }

    [Fact]
    public void TheNetworkWatchStartsWithTheApp()
    {
        string app = Read("src", "Systema", "App.xaml.cs");
        Assert.Contains("dnsService.StartNetworkWatch();", app);
        string start = Body(Dns, "public void StartNetworkWatch()");
        Assert.Contains("NetworkChange.NetworkAddressChanged", start);
        Assert.DoesNotContain("NetworkAvailabilityChanged", CodeOnly(Dns));   // that one enumerates every adapter on each change
    }

    // ── The whole choice: IPv4 and IPv6, encrypted where Windows can (0.7.391) ──
    // The user, 2026-11-29: "DNS switcher should do both ipv4 and ipv6 and all so it's fully
    // whatever the user chooses". IPv6 was written, but a refusal was only logged, the result and
    // Auto Pilot's check looked at IPv4 alone, and the card showed IPv4 only.

    [Fact]
    public void AnAdapterCountsAsSetOnlyWhenBothFamiliesAre()
    {
        string check = Body(Dns, "public (bool IsDone, string Detail) CheckForAutoPilot(DnsProfile profile)");
        Assert.Contains("if (V6Done(a, profile)) { any = true; continue; }", check);
        Assert.Contains("but IPv6 isn't set on {a.Name} yet", check);

        string apply = Body(Dns, "private TweakResult ApplyCore(DnsProfile profile, bool fromAutoPilot)");
        Assert.Contains("PrimaryIs(a.StaticDns, profile.Primary) && V6Done(a, profile)", apply);   // "already set" means IPv6 too
        Assert.Contains("if (!set6) v6Missed.Add(a.Name);", apply);                                // a refusal is reported, not just logged
    }

    [Fact]
    public void AChangeClearsTheDnsCache_SoNoLookupKeepsTheOldServers()
    {
        string apply = Body(Dns, "private TweakResult ApplyCore(DnsProfile profile, bool fromAutoPilot)");
        int unlocked = apply.IndexOf("if (!automatic && profile.SupportsDoH) EnableDoH();", StringComparison.Ordinal);
        int flush    = apply.IndexOf("if (wrote) FlushResolverCache();", StringComparison.Ordinal);
        Assert.True(unlocked > 0 && flush > unlocked, "after the writes, outside the write lock");
        Assert.Contains("[DllImport(\"dnsapi.dll\", EntryPoint = \"DnsFlushResolverCache\")]", Dns);
    }

    [Fact]
    public void CloudflareStaysFirstAndRecommended()
    {
        Assert.Equal("Cloudflare (Recommended)", DnsService.Profiles[0].Name);
        Assert.Equal("1.1.1.1", DnsService.Profiles[0].Primary);
        Assert.True(DnsService.Profiles[0].SupportsDoH);
        string vm = Read("src", "Systema", "ViewModels", "ToolsViewModel.cs");
        Assert.Contains("SelectedDnsProfile = DnsProfiles.FirstOrDefault();", vm);
        string view = Read("src", "Systema", "Views", "ToolsView.xaml");
        Assert.Contains("Cloudflare (1.1.1.1) is recommended for most people.", view);
        Assert.Contains("RecommendKey=\"Dns\"", view);
        Assert.Contains("DnsService.Profiles.First(p => p.Primary == \"1.1.1.1\")", Dash);   // Auto Pilot's pick
    }

    [Fact]
    public void TheCardShowsBothFamilies()
    {
        string view = Read("src", "Systema", "Views", "ToolsView.xaml");
        Assert.Contains("Text=\"IPv4 DNS servers\"", view);
        Assert.Contains("Text=\"{Binding CurrentDnsV4, Mode=OneWay}\"", view);
        Assert.Contains("Text=\"IPv6 DNS servers\"", view);
        Assert.Contains("Text=\"{Binding CurrentDnsV6, Mode=OneWay}\"", view);
        Assert.Contains("Text=\"{Binding SelectedDnsSummary, Mode=OneWay}\"", view);
        Assert.DoesNotContain("Binding CurrentDns,", view);   // the IPv4-only line
    }

    // Registry value Dhcpv6DNSServers: 16-byte addresses end to end. These bytes are the dev PC's.
    [Fact]
    public void TheNetworksIpv6ServersAreRead()
    {
        byte[] one = IPAddress.Parse("2600:1700:7107:2810::1").GetAddressBytes();
        Assert.Equal(new[] { "2600:1700:7107:2810::1" }, DnsService.ParseV6Servers(one));

        byte[] two = one.Concat(IPAddress.Parse("2606:4700:4700::1111").GetAddressBytes()).ToArray();
        Assert.Equal(new[] { "2600:1700:7107:2810::1", "2606:4700:4700::1111" }, DnsService.ParseV6Servers(two));

        Assert.Empty(DnsService.ParseV6Servers(null));
        Assert.Single(DnsService.ParseV6Servers(two[..20]));   // a torn tail is ignored
    }

    private static readonly Func<string, DnsEncryptionDecision> CloudflareOnly =
        s => s.StartsWith("1.") || s.StartsWith("2606:4700")
            ? new DnsEncryptionDecision(true,  "Encrypted automatically")
            : new DnsEncryptionDecision(false, DnsEncryptionRules.NoWindowsAddress);

    [Fact]
    public void EachFamilyIsShownTheWayWindowsSettingsMarksIt()
    {
        Assert.Equal("1.1.1.1, 1.0.0.1 (Encrypted)",
                     DnsService.DescribeFamily(new[] { "1.1.1.1", "1.0.0.1" }, new[] { "192.168.1.254" }, false, CloudflareOnly));
        Assert.Equal("2606:4700:4700::1111, 2606:4700:4700::1001 (Encrypted)",
                     DnsService.DescribeFamily(new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" }, Array.Empty<string>(), false, CloudflareOnly));
        Assert.Equal("Automatic: 192.168.1.254 (Unencrypted)",
                     DnsService.DescribeFamily(Array.Empty<string>(), new[] { "192.168.1.254" }, false, CloudflareOnly));
        Assert.Equal("This network's own DNS: 192.168.1.2 (Unencrypted)",
                     DnsService.DescribeFamily(Array.Empty<string>(), new[] { "192.168.1.2" }, true, CloudflareOnly));
        Assert.Equal("Automatic", DnsService.DescribeFamily(Array.Empty<string>(), Array.Empty<string>(), false, CloudflareOnly));
        Assert.Equal("1.1.1.1 (Encrypted), 192.168.1.2 (Unencrypted)",
                     DnsService.Marked(new[] { "1.1.1.1", "192.168.1.2" }, CloudflareOnly));
    }

    [Fact]
    public void ThePickerSaysWhatAChoiceSets()
    {
        var cloudflare = DnsService.Profiles.Single(p => p.Primary == "1.1.1.1");
        Assert.Equal("IPv4 1.1.1.1 and 1.0.0.1, IPv6 2606:4700:4700::1111 and 2606:4700:4700::1001. Encrypted (DNS over HTTPS).",
                     DnsService.DescribeProfile(cloudflare, CloudflareOnly));

        var openDns = DnsService.Profiles.Single(p => p.Primary == "208.67.222.222");
        Assert.Equal("IPv4 208.67.222.222 and 208.67.220.220, IPv6 2620:119:35::35 and 2620:119:53::53. " +
                     "Not encrypted: Windows has no encrypted address for OpenDNS.",
                     DnsService.DescribeProfile(openDns, CloudflareOnly));

        var automatic = DnsService.Profiles.Single(p => string.IsNullOrEmpty(p.Primary));
        Assert.Equal("Automatic (DHCP)", automatic.Name);   // Windows Settings' own name for it
        Assert.Equal("Uses the DNS each network hands out, for IPv4 and IPv6.", DnsService.DescribeProfile(automatic, CloudflareOnly));
    }

    [Fact]
    public void TheResultSaysWhatWasSet_AndWhatWasnt()
    {
        var cloudflare = DnsService.Profiles.Single(p => p.Primary == "1.1.1.1");
        var none = Array.Empty<string>();
        var enc  = new DnsEncryptionDecision(true, "Encrypted automatically");

        Assert.Equal("DNS set to Cloudflare for IPv4 and IPv6, encrypted (DNS over HTTPS).",
                     DnsService.ResultMessage(cloudflare, true, none, false, none, enc));

        Assert.Equal("DNS set to Cloudflare for IPv4 and IPv6, encrypted (DNS over HTTPS). Windows didn't accept the IPv6 " +
                     "change on Wi-Fi, so IPv6 lookups there stay as they were.",
                     DnsService.ResultMessage(cloudflare, true, new[] { "Wi-Fi" }, false, none, enc));

        Assert.Equal("DNS set to Cloudflare for IPv4, encrypted (DNS over HTTPS). IPv6 is off on this PC's network " +
                     "adapters, so there's nothing to set for it.",
                     DnsService.ResultMessage(cloudflare, false, none, false, none, enc));

        var openDns = DnsService.Profiles.Single(p => p.Primary == "208.67.222.222");
        Assert.Equal("DNS set to OpenDNS for IPv4 and IPv6. Not encrypted: Windows has no encrypted address for OpenDNS.",
                     DnsService.ResultMessage(openDns, true, none, false, none, new DnsEncryptionDecision(false, DnsEncryptionRules.NoWindowsAddress)));

        var automatic = DnsService.Profiles.Single(p => string.IsNullOrEmpty(p.Primary));
        Assert.Equal("DNS is automatic again: each network's own DNS is used, for IPv4 and IPv6.",
                     DnsService.ResultMessage(automatic, true, none, false, none, default));
    }
}
