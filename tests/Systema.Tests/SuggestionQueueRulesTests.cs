using System.IO;
using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Home's suggestions (0.7.384). Turning Auto Pilot on emptied them, including the extras Auto Pilot
/// never applies, so those were never seen (audit #21); with nothing to show, Home credited Auto
/// Pilot even when it was off (audit #46); and "Not now" hid a suggestion for good.
/// </summary>
public class SuggestionQueueRulesTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void Rules_AreInThisOrder() =>
        Assert.Equal(new[] { "Already done", "You dismissed it", "Auto Pilot handles it", "Worth suggesting" },
                     SuggestionQueueRules.RuleNames);

    [Theory]
    //          done   dismissed autoPilotItem autoPilotOn → show  rule
    [InlineData(true,  false,    false,        false,        false, "Already done")]
    [InlineData(false, true,     false,        true,         false, "You dismissed it")]
    [InlineData(false, false,    true,         true,         false, "Auto Pilot handles it")]
    [InlineData(false, false,    true,         false,        true,  "Worth suggesting")]   // Auto Pilot off: its items show
    [InlineData(false, false,    false,        true,         true,  "Worth suggesting")]   // an extra, with Auto Pilot on
    public void WhatShows(bool done, bool dismissed, bool autoPilotItem, bool autoPilotOn, bool show, string rule) =>
        Assert.Equal(new SuggestionQueueDecision(show, rule),
                     SuggestionQueueRules.Decide(new SuggestionQueueFacts(done, dismissed, autoPilotItem, autoPilotOn)));

    [Fact]
    public void AllSet_CreditsAutoPilotOnlyWhenItsOn()
    {
        Assert.StartsWith("Auto Pilot is keeping your PC tuned.", SuggestionQueueRules.AllSetText(true));
        Assert.DoesNotContain("Auto Pilot", SuggestionQueueRules.AllSetText(false));
    }

    [Fact]
    public void Home_AsksTheRulesForEveryItem()
    {
        string vm = Src("ViewModels", "DashboardViewModel.cs");
        int s = vm.IndexOf("private void RebuildRecommendationsFromChecklist()", StringComparison.Ordinal);
        string body = vm[s..vm.IndexOf("private void SyncCurrentRec()", s, StringComparison.Ordinal)];
        Assert.DoesNotContain("if (!AutoPilotModeEnabled)", body);   // the gate that emptied the feed
        Assert.Contains("SuggestionQueueRules.Decide(new SuggestionQueueFacts(", body);
        Assert.Contains("_extraRecs.Select(item => (Item: item, IsAutoPilotItem: false))", body);
        Assert.Contains("AllSetText = SuggestionQueueRules.AllSetText(AutoPilotModeEnabled);", body);

        string view = Src("Views", "DashboardView.xaml");
        Assert.Contains("<TextBlock Text=\"{Binding AllSetText}\"", view);
        Assert.DoesNotContain("Auto Pilot is keeping your PC tuned", view);
        Assert.DoesNotContain("Content=\"Not now\"", view);                                  // it hid it for good
        Assert.Contains("<Button Content=\"Dismiss\"", view);
    }
}
