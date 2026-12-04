using System.IO;
using Systema.Core;
using Systema.Services;

namespace Systema.Tests;

/// <summary>
/// Turning Core Efficiency off puts back every plan it changed, not just the active one (0.7.383).
/// The watch wrote its values into each plan that became active (Balanced, Power Saver under Max
/// life, a PC maker's plan), and off used to reset only the plan you were on. The "every scheme"
/// code wrote to the registry, which Windows refuses, and had a typo besides.
/// </summary>
public class CoreEfficiencyOffRulesTests
{
    private static string Src(params string[] parts)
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

    private static Lazy<bool> Never => new(() => throw new InvalidOperationException("read when it didn't need to be"));

    // ── Each plan ───────────────────────────────────────────────────────────

    [Fact]
    public void PlanRules_AreInThisOrder() =>
        Assert.Equal(new[]
        {
            "High Performance or Ultimate stays at full speed",
            "Systema kept this plan's own values",
            "The plan still has Core Efficiency's values",
            "Not changed by Core Efficiency",
        }, CoreEfficiencyOffRules.PlanRuleNames);

    [Fact]
    public void HighPerformanceAndUltimate_StayAtFullSpeed_EvenWithRecords()
    {
        var d = CoreEfficiencyOffRules.DecidePlan(new PlanOffFacts(IsPerformancePlan: true, HasRecordedValues: true, Never));
        Assert.Equal(PlanOffAction.LeaveAlone, d.Action);
        Assert.Equal("High Performance or Ultimate stays at full speed", d.Rule);
    }

    [Fact]
    public void APlanWithKeptValues_IsPutBack_WithoutReadingIt()
    {
        var d = CoreEfficiencyOffRules.DecidePlan(new PlanOffFacts(false, HasRecordedValues: true, Never));
        Assert.Equal(PlanOffAction.PutBack, d.Action);
        Assert.Equal("Systema kept this plan's own values", d.Rule);
    }

    // Plans written before 0.7.383 have no records, but still carry the values.
    [Fact]
    public void APlanStillCarryingTheValues_IsPutBack()
    {
        var d = CoreEfficiencyOffRules.DecidePlan(new PlanOffFacts(false, false, new Lazy<bool>(() => true)));
        Assert.Equal(PlanOffAction.PutBack, d.Action);
        Assert.Equal("The plan still has Core Efficiency's values", d.Rule);
    }

    [Fact]
    public void AnyOtherPlan_IsLeftAlone()
    {
        var d = CoreEfficiencyOffRules.DecidePlan(new PlanOffFacts(false, false, new Lazy<bool>(() => false)));
        Assert.Equal(PlanOffAction.LeaveAlone, d.Action);
        Assert.Equal("Not changed by Core Efficiency", d.Rule);
    }

    // ── Each value of a plan being put back ─────────────────────────────────

    [Fact]
    public void SettingRules_AreInThisOrder() =>
        Assert.Equal(new[]
        {
            "Nothing of Core Efficiency's here",
            "Changed since Core Efficiency set it",
            "The plan's own value from before",
            "Min cores goes back to 5",
            "Windows' default for this plan",
            "No default to go back to",
        }, CoreEfficiencyOffRules.SettingRuleNames);

    private static SettingOffDecision Setting(int? live, int ce = 0, int? recorded = null, int? off = null, int? def = null) =>
        CoreEfficiencyOffRules.DecideSetting(new SettingOffFacts(live, ce, recorded, off, def));

    [Fact]
    public void AValueThePlanDoesntSet_IsLeftAlone() =>
        Assert.Equal(new SettingOffDecision(null, "Nothing of Core Efficiency's here"), Setting(live: null, recorded: 33, def: 33));

    [Fact]
    public void AValueSomeoneChangedSince_IsLeftAlone() =>
        Assert.Equal(new SettingOffDecision(null, "Changed since Core Efficiency set it"), Setting(live: 33, ce: 50, recorded: 20, def: 33));

    [Fact]
    public void ThePlansOwnValue_GoesBack_BeforeTheOffValue() =>
        Assert.Equal(new SettingOffDecision(50, "The plan's own value from before"), Setting(live: 0, ce: 0, recorded: 50, off: 5, def: 100));

    [Fact]
    public void UnknownMinCores_GoesBackTo5_NotWindowsDefault100() =>
        Assert.Equal(new SettingOffDecision(5, "Min cores goes back to 5"), Setting(live: 0, ce: 0, off: 5, def: 100));

    // Class 1 (the P-cores on a hybrid chip) has no off value: 5 would raise it above Windows' 0.
    [Fact]
    public void OtherUnknownValues_GoBackToWindowsDefault() =>
        Assert.Equal(new SettingOffDecision(0, "Windows' default for this plan"), Setting(live: 0, ce: 0, off: null, def: 0));

    [Fact]
    public void WithNoDefault_SystemaDoesntInventOne() =>
        Assert.Equal(new SettingOffDecision(null, "No default to go back to"), Setting(live: 1, ce: 1));

    // ── Recognising Core Efficiency's plans ─────────────────────────────────

    private const string Epp = "epp", Boost = "boost", MinCores = "min";
    private static readonly (string Guid, int Ac, int Dc)[] Values = { (MinCores, 0, 0), (Boost, 4, 4), (Epp, 25, 58) };
    private static readonly string[] Markers = { Epp, Boost };

    private static bool Carries(Dictionary<(string, bool), int> plan) =>
        CoreEfficiencyOffRules.HasCoreEfficiencyValues(Values, Markers,
            (guid, ac) => plan.TryGetValue((guid, ac), out var v) ? v : null);

    [Fact]
    public void AnUntouchedPlan_SetsNothing_SoItNeverMatches() => Assert.False(Carries(new()));

    [Fact]
    public void BothMarkersOnBothRails_Match() =>
        Assert.True(Carries(new() { [(Epp, true)] = 25, [(Epp, false)] = 58, [(Boost, true)] = 4, [(Boost, false)] = 4 }));

    // Another app reset one parking value: the plan still carries the markers, and the value it
    // reset is left alone by "Changed since Core Efficiency set it".
    [Fact]
    public void OtherValuesDontDecideIt() =>
        Assert.True(Carries(new() { [(Epp, true)] = 25, [(Epp, false)] = 58, [(Boost, true)] = 4, [(Boost, false)] = 4, [(MinCores, true)] = 100 }));

    [Fact]
    public void AMarkerSomeoneChanged_MeansNotOurs() =>
        Assert.False(Carries(new() { [(Epp, true)] = 33, [(Epp, false)] = 58, [(Boost, true)] = 4, [(Boost, false)] = 4 }));

    [Fact]
    public void TheRealMarkers_AreEnergyPreferenceAndEfficientBoost()
    {
        string svc = Src("Services", "CoreParkingService.cs");
        Assert.Contains("private static readonly string[] CoreEfficiencyMarkers = { CpEppPolicyGuid, CpBoostModeGuid };", svc);
    }

    // ── The plan's own values ───────────────────────────────────────────────

    [Fact]
    public void Capture_KeepsThePlansValues_AndCoreEfficiencysOwnAsUnknown()
    {
        var live = new Dictionary<(string, bool), int> { [(MinCores, true)] = 100, [(MinCores, false)] = 0, [(Epp, true)] = 33 };
        var kept = PlanOriginals.Capture(Values, (guid, ac) => live.TryGetValue((guid, ac), out var v) ? v : null);

        Assert.Equal(new int?[] { 100, null }, kept[MinCores]);   // DC 0 == Core Efficiency's 0: unknown
        Assert.Equal(new int?[] { null, null }, kept[Boost]);     // not set: Windows' default
        Assert.Equal(new int?[] { 33, null }, kept[Epp]);
    }

    // ── What an older version wrote (0.7.401) ───────────────────────────────
    //
    // Energy preference went from 50/70 to 25/58. A plan that hasn't been active since the update
    // still holds 50/70, and off must take that as Core Efficiency's, not as a choice of yours.

    private static readonly (string Guid, int Ac, int Dc)[] Earlier = { (Epp, 50, 70) };

    private static SettingOffDecision OlderSetting(int live, int ce, int? recorded = null, int? def = null) =>
        CoreEfficiencyOffRules.DecideSetting(new SettingOffFacts(live, ce, recorded, null, def, LiveIsAnOlderValue: true));

    [Fact]
    public void AnOlderVersionsValue_GoesBackToThePlansOwn() =>
        Assert.Equal(new SettingOffDecision(33, "The plan's own value from before"), OlderSetting(live: 50, ce: 25, recorded: 33, def: 33));

    [Fact]
    public void AnOlderVersionsValue_WithNoRecord_GoesBackToWindowsDefault() =>
        Assert.Equal(new SettingOffDecision(50, "Windows' default for this plan"), OlderSetting(live: 70, ce: 58, def: 50));

    [Fact]
    public void AValueNoVersionWrote_IsStillLeftAlone() =>
        Assert.Equal(new SettingOffDecision(null, "Changed since Core Efficiency set it"), Setting(live: 40, ce: 25, recorded: 33, def: 33));

    private static bool CarriesWithEarlier(Dictionary<(string, bool), int> plan) =>
        CoreEfficiencyOffRules.HasCoreEfficiencyValues(Values, Markers,
            (guid, ac) => plan.TryGetValue((guid, ac), out var v) ? v : null, Earlier);

    [Fact]
    public void APlanStillHoldingTheOlderValues_IsRecognised()
    {
        var older = new Dictionary<(string, bool), int> { [(Epp, true)] = 50, [(Epp, false)] = 70, [(Boost, true)] = 4, [(Boost, false)] = 4 };
        Assert.True(CarriesWithEarlier(older));
        Assert.False(Carries(older));   // without the list it wouldn't be
    }

    // Core Efficiency writes both rails together, so half old and half new was changed by someone.
    [Fact]
    public void HalfOldHalfNew_IsNotRecognised() =>
        Assert.False(CarriesWithEarlier(new() { [(Epp, true)] = 50, [(Epp, false)] = 58, [(Boost, true)] = 4, [(Boost, false)] = 4 }));

    // Rail by rail: AC 50 is what an older version wrote, but DC 50 is Windows' own on battery
    // (the older version wrote 70 there), so it's the plan's own value and kept.
    [Fact]
    public void Capture_TakesAnOlderVersionsValuesAsUnknown_RailByRail()
    {
        var live = new Dictionary<(string, bool), int> { [(Epp, true)] = 50, [(Epp, false)] = 50 };
        var kept = PlanOriginals.Capture(Values, (guid, ac) => live.TryGetValue((guid, ac), out var v) ? v : null, Earlier);
        Assert.Equal(new int?[] { null, 50 }, kept[Epp]);
    }

    [Fact]
    public void TheServiceUsesTheOlderValues_InAllThreePlaces()
    {
        string svc = Src("Services", "CoreParkingService.cs");
        Assert.Contains("(CpEppPolicyGuid, 50, 70),   // energy preference before 0.7.401", svc);
        Assert.Contains("(guid, ac) => ReadSchemeValue(plan, guid, ac), EarlierValues)", Body(svc, "private static int PutBackPlans()"));
        Assert.Contains("LiveIsAnOlderValue:", Body(svc, "private static int PutBackValue(string plan, string guid, bool ac, int coreEfficiencyValue, int? recorded)"));
        string keep = Body(svc, "private static void KeepPlanValues(string plan, (string Guid, int Ac, int Dc)[] values)");
        Assert.Contains("PlanOriginals.Capture(values, read, EarlierValues)", keep);
    }

    [Fact]
    public void Records_RoundTrip_AndBadOnesReadAsNone()
    {
        var all = PlanOriginals.Parse("");
        Assert.Empty(all);
        all["381b4222-f694-41f0-9685-ff5bb260df2e"] = new() { [MinCores] = new int?[] { 100, null } };

        var back = PlanOriginals.Parse(PlanOriginals.Format(all));
        Assert.Equal(new int?[] { 100, null }, back["381B4222-F694-41F0-9685-FF5BB260DF2E"][MinCores]);   // any case

        Assert.Empty(PlanOriginals.Parse("{not json"));
        Assert.Equal("", PlanOriginals.Format(PlanOriginals.Parse("")));
    }

    [Fact]
    public void Records_AreUndoData() =>
        Assert.Contains(nameof(SettingsService.CoreEfficiencyOriginals), SettingsService.UndoDataValues);

    // ── Wiring ──────────────────────────────────────────────────────────────

    [Fact]
    public void ThePlansOwnValues_AreKeptBeforeTheFirstWrite()
    {
        string svc   = Src("Services", "CoreParkingService.cs");
        string apply = Body(svc, "private static int ApplyViaPowercfg(int minCoresPercent)");
        int keep  = apply.IndexOf("if (!performance) KeepPlanValues(active, values);", StringComparison.Ordinal);
        int write = apply.IndexOf("RunPowercfg(", StringComparison.Ordinal);
        Assert.True(keep > 0 && write > keep);

        string kept = Body(svc, "private static void KeepPlanValues(string plan, (string Guid, int Ac, int Dc)[] values)");
        // First record wins, per setting: a plan already kept only gets the settings it has no
        // record of yet (the three waking settings added in 0.7.400), read before their first write.
        Assert.Contains("var notYetKept = values.Where(v => !had.ContainsKey(v.Guid)).ToArray();", kept);
        Assert.Contains("if (notYetKept.Length == 0) return;", kept);
        Assert.Contains("PlanOriginals.Capture(notYetKept, read, EarlierValues)", kept);
        Assert.Contains("WindowsIdentity.GetCurrent().IsSystem) return;", kept); // not the SYSTEM boot task
    }

    [Fact]
    public void Off_GoesOverEveryPlan_ThenClearsTheRecords()
    {
        string svc = Src("Services", "CoreParkingService.cs");
        string off = Body(svc, "private static int PutBackPlans()");
        Assert.Contains("foreach (string plan in PlansOnThisPc())", off);
        Assert.Contains("CoreEfficiencyOffRules.DecidePlan(", off);
        Assert.Contains("settings.CoreEfficiencyOriginals = \"\";", off);

        string value = Body(svc, "private static int PutBackValue(string plan, string guid, bool ac, int coreEfficiencyValue, int? recorded)");
        Assert.Contains("CoreEfficiencyOffRules.DecideSetting(", value);
        Assert.Contains("if (d.Write is not int value || value == live) return 0;", value);   // no needless writes

        // The message counts real plans, not refused registry deletes ("removed across 0 scheme(s)").
        string disable = Body(svc, "public Task<TweakResult> DisableForcedCoreParking()");
        Assert.Contains("power plans put back", disable);
        Assert.DoesNotContain("scheme(s)", disable);
    }

    [Fact]
    public void TheCardSaysOffPutsThePlansBack() =>
        Assert.Contains("Turning it off puts back every power plan it changed.",
                        System.Text.RegularExpressions.Regex.Replace(Src("Views", "ToolsView.xaml"), @"\s+", " "));
}
