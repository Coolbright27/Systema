// SuggestionResultRulesTests.cs
//
// #20  Applying a Home suggestion said "Applied" whatever happened, and a failure only went to the
//      log. Now the suggestion's own check runs again after the apply, and Core/SuggestionResultRules.cs
//      decides what Home says.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class SuggestionResultRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "The change failed", "It's in place now", "It didn't stick", "Couldn't check it",
    }, SuggestionResultRules.RuleNames.ToArray());

    [Theory]
    [InlineData("Access is denied.", null,  "NotApplied",  "The change failed")]
    [InlineData("Access is denied.", true,  "NotApplied",  "The change failed")]   // an error wins, even if it reads done
    [InlineData(null,                true,  "Applied",     "It's in place now")]
    [InlineData(null,                false, "NotApplied",  "It didn't stick")]
    [InlineData(null,                null,  "Unconfirmed", "Couldn't check it")]
    public void Decide(string? error, bool? doneNow, string outcome, string rule)
    {
        var d = SuggestionResultRules.Decide(new SuggestionFacts(error, doneNow));
        Assert.Equal((outcome, rule), (d.Outcome.ToString(), d.Rule));
    }

    [Fact]
    public void HomeSaysWhatReallyHappened()
    {
        const string title = "Block Windows preview updates";
        (string, StatusKind) Say(string? error, bool? done) =>
            SuggestionResultRules.Message(SuggestionResultRules.Decide(new SuggestionFacts(error, done)), title, error);

        Assert.Equal(($"Applied: {title}", StatusKind.Done), Say(null, true));
        Assert.Equal(($"Couldn't apply \"{title}\": Access is denied.", StatusKind.Problem), Say("Access is denied.", null));

        var (stuck, stuckKind) = Say(null, false);
        Assert.Equal(StatusKind.Problem, stuckKind);
        Assert.Contains("It's still not set, so it stays in your suggestions.", stuck);

        var (unknown, unknownKind) = Say(null, null);
        Assert.Equal(StatusKind.Done, unknownKind);
        Assert.Contains("couldn't check that it worked", unknown);

        foreach (var text in new[] { Say(null, true).Item1, Say("x", null).Item1, stuck, unknown })
            Assert.DoesNotContain("—", text);
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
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

    [Fact]
    public void HomeSaysAppliedOnlyAfterTheSuggestionsOwnCheck()
    {
        string apply = Body(Read("ViewModels", "DashboardViewModel.cs"), "private async Task ApplyRecommendation(Recommendation? rec)");
        Assert.DoesNotContain("StatusMessage = $\"Applied: {rec.Title}\";", apply);

        int applyAt  = apply.IndexOf("await meta.Apply();", StringComparison.Ordinal);
        int checkAt  = apply.IndexOf("await CheckAutoPilotStatusAsync(withExtras: true);", StringComparison.Ordinal);
        int decideAt = apply.IndexOf("SuggestionResultRules.Decide(new SuggestionFacts(error, doneNow))", StringComparison.Ordinal);
        Assert.True(applyAt > 0 && checkAt > applyAt && decideAt > checkAt, "apply, then check again, then decide");
        Assert.Contains("check.Items.Concat(check.Extras", apply);   // suggestion-only extras are checked too
    }
}
