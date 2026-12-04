using System.IO;
using Systema.Core;
using Systema.ViewModels;

namespace Systema.Tests;

/// <summary>
/// System tweaks (0.7.392, audit #59): "Block preview updates", "Disable suggestions &amp; nags" and
/// "Disable web search in Start" are put back when something outside Systema changes them. One failed
/// repair used to save "off" as your choice, so it never tried again and the switch read off. Now your
/// choice changes only when you flip the switch (or something else turns the setting on), and a failed
/// repair waits out Auto Pilot's spacing with a note on the card.
/// </summary>
public class TweakRepairRulesTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void Rules_AreInThisOrder() =>
        Assert.Equal(new[] { "Being changed right now", "As you chose", "Something else turned it on",
                             "Putting it back failed recently", "Changed outside Systema" },
                     TweakRepairRules.RuleNames);

    [Theory]
    //          chosen live   busy   due
    [InlineData(true,  false, true,  true,  "Nothing")]         // the switch's own apply is running
    [InlineData(true,  true,  false, true,  "Nothing")]         // as you chose
    [InlineData(false, false, false, true,  "Nothing")]
    [InlineData(false, true,  false, true,  "FollowWindows")]   // turned on elsewhere: the switch follows
    [InlineData(true,  false, false, false, "Wait")]            // failed recently: wait, say why
    [InlineData(true,  false, false, true,  "Repair")]          // changed outside Systema: put it back
    public void Rules_Decide(bool chosen, bool live, bool busy, bool due, string action) =>
        Assert.Equal(action, TweakRepairRules.Decide(new TweakRepairFacts(chosen, live, busy, due)).Action.ToString());

    // Never "off" for you: no rule turns a choice off, and the page never saves off on its own.
    [Fact]
    public void YourChoiceIsNeverTurnedOffByARefresh()
    {
        Assert.DoesNotContain(Enum.GetNames<TweakRepairAction>(), n => n.Contains("Off", StringComparison.Ordinal));

        string vm = Src("ViewModels", "ToolsViewModel.cs");
        Assert.DoesNotContain("_settings.BlockPreviewUpdatesEnabled = previewBlocked", vm);
        Assert.DoesNotContain("_settings.DisableSuggestionsEnabled = suggestionsOff", vm);
        Assert.DoesNotContain("_settings.DisableWebSearchEnabled = webSearchOff", vm);
        Assert.Contains("if (preview.FollowOn) _settings.BlockPreviewUpdatesEnabled = true;", vm);
        Assert.Contains("if (suggestions.FollowOn) _settings.DisableSuggestionsEnabled = true;", vm);
        Assert.Contains("if (webSearch.FollowOn) _settings.DisableWebSearchEnabled = true;", vm);

        // A repair is read back to see whether it held, and waits out Auto Pilot's spacing.
        Assert.Contains("bool held  = result.Success && await Task.Run(readLive);", vm);
        Assert.Contains("DashboardViewModel.HealRetryDelay(past.Attempts)", vm);
    }

    [Fact]
    public void AFailedRepair_SaysWhyOnTheCard()
    {
        string note = ToolsViewModel.RepairNote("Access is denied.");
        Assert.Equal("Something outside Systema changed this back, and putting it back didn't work: Access is denied. " +
                     "Systema will try again later.", note);
        Assert.DoesNotContain("—", note);   // no em dashes in what people read

        string view = Src("Views", "ToolsView.xaml");
        foreach (var name in new[] { "Preview", "Suggestions", "WebSearch" })
        {
            Assert.Contains($"Text=\"{{Binding {name}RepairNote, Mode=OneWay}}\"", view);
            Assert.Contains($"Visibility=\"{{Binding Has{name}RepairNote, Converter={{StaticResource BoolToVis}}}}\"", view);
        }
    }
}
