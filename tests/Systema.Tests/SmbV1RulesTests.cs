// SmbV1RulesTests.cs
//
// #33  Auto Pilot removed SMBv1 from every PC that had it, silently, and Home called that "no
//      downside". But Windows 10 and 11 don't install it and remove it by themselves when nothing
//      uses it, so a PC that still has it is almost always one that needs it (an old NAS drive, a
//      printer that scans to a folder). Now Auto Pilot never removes it; Home offers removing it as
//      an honest suggestion while it's installed (Core/SmbV1Rules.cs).

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class SmbV1RulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Not installed", "Removed, finishes after a restart", "Installed, so something may use it",
    }, SmbV1Rules.RuleNames.ToArray());

    [Theory]
    //          installed  waits   → rule                                   suggest removing
    [InlineData(false,     false,  "Not installed",                       false)]
    [InlineData(false,     true,   "Not installed",                       false)]
    [InlineData(true,      true,   "Removed, finishes after a restart",   false)]   // never DISM twice in one boot
    [InlineData(true,      false,  "Installed, so something may use it",  true)]
    public void Decide(bool installed, bool waitsForRestart, string rule, bool suggestRemoving)
    {
        var d = SmbV1Rules.Decide(new SmbV1Facts(installed, waitsForRestart));
        Assert.Equal((rule, suggestRemoving), (d.Rule, d.SuggestRemoving));
        Assert.DoesNotContain("—", d.Detail);
        Assert.False(string.IsNullOrEmpty(d.Detail));
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    private static readonly string Dash = Read("ViewModels", "DashboardViewModel.cs");

    [Fact]
    public void AutoPilotNeverRemovesSmbV1()
    {
        int run = Dash.IndexOf("private async Task RunAutoPilotAsync()", StringComparison.Ordinal);
        int end = Dash.IndexOf("BuildRecMeta()", run, StringComparison.Ordinal);
        Assert.True(run > 0 && end > run);
        Assert.DoesNotContain("RemoveSMBv1Async", Dash[run..end]);

        // Its checklist line reads done whatever the answer, with the rule's own words.
        Assert.Contains("var smb1 = SmbV1Rules.Decide(SmbV1Now());", Dash);
        Assert.Contains("Label  = \"SMBv1\",\n                    IsDone = true,\n                    Detail = smb1.Detail,", Dash);
    }

    [Fact]
    public void RemovingItIsAnHonestSuggestionWhileItsInstalled()
    {
        Assert.DoesNotContain("no downside", Dash);
        Assert.Contains("Label = \"Remove SMBv1\"", Dash);
        Assert.Contains("IsDone = !SmbV1Rules.Decide(SmbV1Now()).SuggestRemoving", Dash);
        Assert.Contains("[\"Remove SMBv1\"] = (", Dash);
        Assert.Contains("Remove it only if none of those are on your network.", Dash);

        // The Windows extras page says the same, without telling everyone to remove it.
        string features = Read("Services", "OptionalFeaturesService.cs");
        Assert.DoesNotContain("Remove this.", features);
        Assert.Contains("Remove it if nothing on your network needs it.", features);
    }
}
