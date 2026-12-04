// ════════════════════════════════════════════════════════════════════════════
// DnsEncryptionRules.cs  ·  Whether Windows encrypts lookups to a DNS server
// ════════════════════════════════════════════════════════════════════════════
//
// The DNS card marks each server it lists "(Encrypted)" or "(Unencrypted)", the way Windows
// Settings does, and says before you apply whether a choice will be. Windows encrypts lookups on
// its own (DNS over HTTPS) when automatic encryption is on, which Systema turns on with a profile
// that supports it, and it knows that server's encrypted address. Its built-in list has Cloudflare,
// Google and Quad9, IPv4 and IPv6 (registry: Dnscache\Parameters\DohWellKnownServers); OpenDNS
// isn't on it. Checked on the dev PC with Cloudflare set: the DNS client service (Dnscache) held
// HTTPS connections to 1.1.1.1 and 2606:4700:4700::1001, and "netsh dns show global" said
// "DoH settings: auto enabled".
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (DnsEncryptionRulesTests). Services/DnsService.cs reads the facts.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct DnsEncryptionFacts(
    /// <summary>A Windows policy (Group Policy "Configure DNS over HTTPS") forbids encrypted DNS.</summary>
    bool PolicyForbids,
    /// <summary>Windows knows this server's encrypted address (its built-in list).</summary>
    bool WindowsKnowsServer,
    /// <summary>Automatic encryption is on (EnableAutoDoh = 2), or a policy allows or requires it.</summary>
    bool AutomaticOn);

internal readonly record struct DnsEncryptionDecision(bool Encrypted, string Rule);

internal static class DnsEncryptionRules
{
    private sealed record Rule(string Name, Func<DnsEncryptionFacts, bool> Applies, bool Encrypted);

    // The names the DNS card turns into its "Not encrypted: ..." reason.
    public const string PolicyTurnsItOff = "A Windows policy turns it off";
    public const string NoWindowsAddress = "Windows has no encrypted address for it";

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. A Windows policy turns it off            → unencrypted
    ///   2. Windows has no encrypted address for it  → unencrypted (OpenDNS, a router, a Pi-hole)
    ///   3. Encrypted automatically                  → encrypted
    ///   4. Encryption is off                        → unencrypted
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new(PolicyTurnsItOff,          f => f.PolicyForbids,        false),
        new(NoWindowsAddress,          f => !f.WindowsKnowsServer, false),
        new("Encrypted automatically", f => f.AutomaticOn,          true),
        new("Encryption is off",       _ => true,                   false),
    };

    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static DnsEncryptionDecision Decide(DnsEncryptionFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Encrypted, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }
}
