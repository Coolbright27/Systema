using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Whether Windows encrypts lookups to a DNS server (DNS over HTTPS), for the DNS card's
/// "(Encrypted)" / "(Unencrypted)" marks. Windows encrypts on its own when automatic encryption is
/// on and it knows the server's encrypted address: Cloudflare, Google and Quad9 (IPv4 and IPv6) are
/// built in, OpenDNS isn't. Seen on the dev PC: Dnscache holding HTTPS connections to Cloudflare.
/// </summary>
public class DnsEncryptionRulesTests
{
    [Fact]
    public void Rules_AreInThisOrder() =>
        Assert.Equal(new[] { "A Windows policy turns it off", "Windows has no encrypted address for it",
                             "Encrypted automatically", "Encryption is off" },
                     DnsEncryptionRules.RuleNames);

    [Theory]
    [InlineData(true,  true,  true,  false, "A Windows policy turns it off")]            // policy wins over everything
    [InlineData(false, false, true,  false, "Windows has no encrypted address for it")]  // OpenDNS, a router, a Pi-hole
    [InlineData(false, true,  true,  true,  "Encrypted automatically")]                  // Cloudflare with auto on
    [InlineData(false, true,  false, false, "Encryption is off")]
    public void Decides(bool policyForbids, bool known, bool automatic, bool encrypted, string rule)
    {
        var d = DnsEncryptionRules.Decide(new DnsEncryptionFacts(policyForbids, known, automatic));
        Assert.Equal((encrypted, rule), (d.Encrypted, d.Rule));
    }

    [Fact]
    public void TheNamesTheCardExplains_AreTheRulesOwn()
    {
        Assert.Contains(DnsEncryptionRules.PolicyTurnsItOff, DnsEncryptionRules.RuleNames);
        Assert.Contains(DnsEncryptionRules.NoWindowsAddress, DnsEncryptionRules.RuleNames);
    }
}
