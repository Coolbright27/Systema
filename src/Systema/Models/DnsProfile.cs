// ════════════════════════════════════════════════════════════════════════════
// DnsProfile.cs  ·  Named DNS configuration: IPv4 and IPv6 server pairs
// ════════════════════════════════════════════════════════════════════════════
//
// A provider's name, its IPv4 primary and secondary servers, and its IPv6 pair.
// DnsService ships the built-in list (Cloudflare first, the recommended one) and
// applies the chosen one to both families on the PC's real network adapters.
//
// RELATED FILES
//   DnsService.cs          — owns the profile list and applies profiles
//   ToolsViewModel.cs      — the DNS card's picker is bound to DnsProfile items
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Models;

public class DnsProfile
{
    public string Name { get; set; } = string.Empty;
    public string Primary { get; set; } = string.Empty;
    public string Secondary { get; set; } = string.Empty;
    /// <summary>The same provider's IPv6 servers. Set too, or a network that hands out IPv6 DNS
    /// (most home routers now) keeps answering lookups over IPv6.</summary>
    public string PrimaryV6 { get; set; } = string.Empty;
    public string SecondaryV6 { get; set; } = string.Empty;
    public bool SupportsDoH { get; set; }
}
