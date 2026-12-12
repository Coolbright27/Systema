// ════════════════════════════════════════════════════════════════════════════
// WindowsUpdateTweaksTests.cs
//
// "Block preview updates". The user, 2026-11-30: "make it actually stop preview updates (safely
// and create a restore point which it KEEPS and which can be undone since this has broken windows
// before)". And 2026-12-04: "the stop previews setting isnt stopping windows previews and is even
// allowing the 'Get updates as soon as they're available' option which installs previews", then
// "research how to block preview updates so theres layers to stop it". 0.7.402 blocks in layers:
//   1. "Enable optional updates": Enabled, "Don't receive optional updates" (AllowOptionalContent 0
//      with its switch SetAllowOptionalContent 1). Disabled (0.7.393 to 0.7.401) is Windows' default
//      on a PC nobody manages and left the switch usable on the dev PC.
//   2. "Get the latest updates as soon as they're available" off, and kept off by a guard.
//   3. Preview updates waiting in Windows Update hidden, and shown again exactly when it's off.
//   4. "Manage preview builds" Disabled, except on an Insider PC.
// An even older version added Windows Update for Business deferral values to force it, which broke
// Windows Update (0x80004002): never written.
//
// RELATED FILES
//   Services/WindowsUpdateTweaksService.cs  — the block and its guard
//   Core/PreviewBlockRules.cs               — every decision, as ordered rules
// ════════════════════════════════════════════════════════════════════════════

using System.IO;
using System.Text.RegularExpressions;
using Systema.Core;
using Systema.Services;
using static Systema.Services.SystemStabilityService;

namespace Systema.Tests;

public class WindowsUpdateTweaksTests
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

    private static string Service => Src("Services", "WindowsUpdateTweaksService.cs");

    // ── What it writes: Windows' own settings, nothing else ─────────────────

    [Fact]
    public void ItWritesWindowsOwnSettings()
    {
        Assert.Equal(("AllowOptionalContent", (object)0),           (WindowsUpdateTweaksService.OptionalUpdatesNone.Name,   WindowsUpdateTweaksService.OptionalUpdatesNone.Value));
        Assert.Equal(("SetAllowOptionalContent", (object)1),        (WindowsUpdateTweaksService.OptionalUpdatesSwitch.Name, WindowsUpdateTweaksService.OptionalUpdatesSwitch.Value));
        Assert.Equal(("ManagePreviewBuildsPolicyValue", (object)1), (WindowsUpdateTweaksService.PreviewBuildsOff.Name,      WindowsUpdateTweaksService.PreviewBuildsOff.Value));
        Assert.Equal(("IsContinuousInnovationOptedIn", (object)0),  (WindowsUpdateTweaksService.LatestUpdatesOff.Name,      WindowsUpdateTweaksService.LatestUpdatesOff.Value));
        Assert.True(WindowsUpdateTweaksService.OptionalUpdatesSwitch.IsSystemas(0));   // 0.7.393 to 0.7.401's "Disabled" is still Systema's
        Assert.True(WindowsUpdateTweaksService.PreviewBuildsOff.IsSystemas(0));        // the old block's 0 is still Systema's
        Assert.All(WindowsUpdateTweaksService.AllValues, v => Assert.Null(v.WindowsDefault));   // no record: removed
    }

    // The old block wrote the drop-down alone, which Windows doesn't act on. Now the choice always
    // goes with its switch on, and is written first, so the switch never points at nothing.
    [Fact]
    public void TheChoiceIsAlwaysWrittenWithItsSwitch()
    {
        var names = WindowsUpdateTweaksService.AllValues.Select(v => v.Name).ToList();
        int choice = names.IndexOf("AllowOptionalContent"), sw = names.IndexOf("SetAllowOptionalContent");
        Assert.True(choice >= 0 && sw > choice, "the choice, then its switch");
        Assert.Equal((object)1, WindowsUpdateTweaksService.OptionalUpdatesSwitch.Value);
    }

    // These broke Windows Update on non-managed PCs (0x80004002): never written, by any path.
    [Theory]
    [InlineData("DeferQualityUpdates")]
    [InlineData("DeferQualityUpdatesPeriodInDays")]
    [InlineData("DeferFeatureUpdates")]
    [InlineData("DeferFeatureUpdatesPeriodInDays")]
    [InlineData("PauseQualityUpdates")]
    [InlineData("PauseFeatureUpdates")]
    [InlineData("BranchReadinessLevel")]
    [InlineData("TargetReleaseVersion")]
    public void NeverWrites(string value)
    {
        Assert.DoesNotMatch(new Regex($@"SetValue\s*\(\s*""{value}"""), Service);
        Assert.DoesNotContain(WindowsUpdateTweaksService.AllValues, v => v.Name == value);
    }

    // Policies Systema didn't write are an organization's or the user's: never deleted wholesale.
    [Fact]
    public void ItNeverDeletesPoliciesThatArentSystemas()
    {
        Assert.DoesNotContain("ScrubLegacyWufbPolicyKeys", Service);
        Assert.DoesNotContain("DisableWindowsUpdateAccess", Service);
        Assert.DoesNotMatch(new Regex(@"DeleteValue\s*\(\s*""(Defer|Pause)"), Service);
        Assert.Equal(new[] { ("ManagePreviewBuilds", 1), ("BranchReadinessLevel", 16), ("AllowOptionalContent", 0) },
                     WindowsUpdateTweaksService.OldBlockValues);
    }

    // Today's block writes AllowOptionalContent = 0 too, so the old block is only the old block when
    // the switch isn't there (it never wrote it), and its leftovers go before today's values are written.
    [Fact]
    public void TheOldBlock_IsOnlyTheOldBlockWithoutTheSwitch()
    {
        Assert.Contains("key.GetValue(OptionalUpdatesSwitch.Name) == null", Body(Service, "private static bool OldBlockThere()"));

        string write = Body(Service, "private TweakResult WriteBlock()");
        int remove = write.IndexOf("if (old.Remove) RemoveOldBlock();", StringComparison.Ordinal);
        int record = write.IndexOf("RecordOriginalIn(PolicyOriginalsKey, v, upgrading)", StringComparison.Ordinal);
        Assert.True(remove > 0 && record > remove, "the old block's leftovers go first");
    }

    // ── A restore point first, kept ─────────────────────────────────────────

    [Fact]
    public void RestorePointRules_AreInThisOrder() =>
        Assert.Equal(new[] { "A restore point from before it is kept", "Windows made a restore point just now",
                             "Windows made one in the last 24 hours", "No restore point to go back to" },
                     PreviewBlockRules.RestorePointRuleNames);

    [Theory]
    [InlineData(true,  null,              "UseKept")]
    [InlineData(false, "Created",         "KeepNewOne")]
    [InlineData(false, "AlreadyOneToday", "KeepTodaysOne")]   // made before this change, so it still undoes it
    [InlineData(false, "NotMade",         "DontBlock")]       // System Protection off
    [InlineData(false, "Refused",         "DontBlock")]
    public void RestorePointRules_Decide(bool kept, string? asked, string action)
    {
        RestorePointOutcome? outcome = asked == null ? null : Enum.Parse<RestorePointOutcome>(asked);
        Assert.Equal(action, PreviewBlockRules.DecideRestorePoint(new PreviewRestorePointFacts(kept, outcome)).Action.ToString());
    }

    [Fact]
    public void NothingIsWritten_UntilThereIsARestorePoint()
    {
        string block = Body(Service, "public async Task<TweakResult> BlockPreviewUpdatesAsync()");
        int decide = block.IndexOf("PreviewBlockRules.DecideRestorePoint(", StringComparison.Ordinal);
        int stop   = block.IndexOf("if (point.Action == PreviewRestorePointAction.DontBlock)", StringComparison.Ordinal);
        int write  = block.IndexOf("await Task.Run(WriteBlock)", StringComparison.Ordinal);
        Assert.True(decide > 0 && stop > decide && write > stop, "the restore point is decided, and a missing one stops it, before any write");
        Assert.Contains("CreateForChangeAsync(RestorePointDescription)", block);
        Assert.Contains("PreviewBlockRestorePoint = FormatKept(newPoint)", block);   // kept
    }

    [Fact]
    public void TheKeptRestorePoint_IsRemembered_AndNamedOnTheCard()
    {
        var p = new RestorePointStamp(42, new DateTime(2026, 11, 30, 15, 42, 0, DateTimeKind.Local));
        Assert.Equal(p, WindowsUpdateTweaksService.ParseKept(WindowsUpdateTweaksService.FormatKept(p)));
        Assert.Null(WindowsUpdateTweaksService.ParseKept(""));
        Assert.Null(WindowsUpdateTweaksService.ParseKept("not|a date"));

        Assert.Contains(nameof(SettingsService.PreviewBlockRestorePoint), SettingsService.UndoDataValues);   // Reset keeps it
        string view = Src("Views", "ToolsView.xaml");
        Assert.Contains("Text=\"{Binding PreviewRestorePointNote, Mode=OneWay}\"", view);
        Assert.DoesNotContain("DeleteRestorePoint", Service);   // Systema never deletes restore points
    }

    // ── Insider PCs, and the old block ──────────────────────────────────────

    [Theory]
    [InlineData(true,  false, "This PC is in the Windows Insider Program")]   // blocking would strand it
    [InlineData(false, true,  "Not in the Insider Program")]
    public void PreviewBuilds_AreLeftAloneOnAnInsiderPc(bool insider, bool block, string rule)
    {
        var d = PreviewBlockRules.DecidePreviewBuilds(new PreviewBuildsFacts(insider));
        Assert.Equal((block, rule), (d.Block, d.Rule));
    }

    [Theory]
    [InlineData(true,  true,  "Systema's old block is still there")]
    [InlineData(false, false, "Not Systema's")]   // any one of them alone may be an organization's
    public void TheOldBlocksLeftovers_GoOnlyWhenTheyreSystemas(bool allThree, bool remove, string rule)
    {
        var d = PreviewBlockRules.DecideOldBlock(new OldPreviewBlockFacts(allThree));
        Assert.Equal((remove, rule), (d.Remove, d.Rule));
    }

    // ── Layer 2: "Get the latest updates as soon as they're available", kept off ─

    [Fact]
    public void LatestSwitchRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Block preview updates is off", "The switch is off",
                             "Something keeps turning it back on", "The switch was turned on" },
                     PreviewBlockRules.LatestSwitchRuleNames);

    [Theory]
    [InlineData(false, true,  0, "Leave")]        // the user's switch again
    [InlineData(true,  false, 0, "Leave")]        // already off (Systema's own write lands here too)
    [InlineData(true,  true,  0, "TurnOff")]
    [InlineData(true,  true,  4, "TurnOff")]
    [InlineData(true,  true,  5, "StopForNow")]   // another program fighting: no endless registry war
    public void LatestSwitchRules_Decide(bool blockOn, bool switchOn, int lately, string action) =>
        Assert.Equal(action, PreviewBlockRules.DecideLatestSwitch(new LatestSwitchFacts(blockOn, switchOn, lately)).Action.ToString());

    [Fact]
    public void TheSwitchIsWatched_AndGuardedWithoutUndoingATurnOff()
    {
        string loop = Body(Service, "private void GuardLoop()");
        Assert.Contains("KeepLatestUpdatesSwitchOff();", loop);
        Assert.Contains("ArmWatch(watched, switchChanged)", loop);   // asked again after every change

        // Turning the block off puts the switch back as it was: the guard waits for it and then sees it's off.
        string keep = Body(Service, "private void KeepLatestUpdatesSwitchOff()");
        Assert.Contains("Gate.Wait(", keep);
        Assert.Contains("PreviewBlockRules.DecideLatestSwitch(", keep);
        Assert.Contains("_turnedOff = true;", Body(Service, "public async Task<TweakResult> AllowPreviewUpdatesAsync()"));
        Assert.Matches(new Regex(@"private bool BlockOn\(\) => [^\n]*!_turnedOff"), Service);
    }

    // ── Layer 3: which waiting updates are hidden ────────────────────────────

    private const string Updates  = PreviewBlockRules.UpdatesClass;
    private const string Security = PreviewBlockRules.SecurityUpdatesClass;
    private const string Defs     = PreviewBlockRules.DefinitionUpdatesClass;
    private const string Rollups  = "28bc880e-0592-4cbf-8f95-c79b17911d5f";
    private const string Upgrades = "3689bdc8-b205-4af4-8d4a-a63924c5e9d5";

    [Fact]
    public void HideRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Already installed", "Already hidden", "A driver", "A Microsoft Defender or Windows Security update",
                             "A security, critical or definition update", "A Windows Insider build", "Not filed under Updates",
                             "An optional non-security update", "Named as a preview", "Anything else" },
                     PreviewBlockRules.HideRuleNames);

    // Titles and IDs as Windows Update reported them on the dev PC, plus the shapes previews take.
    [Theory]
    // The monthly preview, offered automatically (the switch was on): hidden by its name.
    [InlineData("2026-11 Preview Update (KB5132057) (26300.10075)", false, false, 1, false, "",          Updates,  "", true,  "Named as a preview")]
    // The same, offered as optional, in any language: hidden as an optional non-security update.
    [InlineData("2026-12 Vorschauupdate (KB5140001) (26300.10200)", false, false, 1, true,  "",          Updates,  "", true,  "An optional non-security update")]
    [InlineData("2026-11 .NET Framework Preview Update (KB5137006)", false, false, 1, true, "",          Updates,  "", true,  "An optional non-security update")]
    [InlineData("2026-11 Cumulative Update Preview for Windows 11", false, false, 1, false, "",          Updates,  "", true,  "Named as a preview")]
    // Never hidden.
    [InlineData("2026-11 Preview Update (KB5132057) (26300.10075)", true,  false, 1, false, "",          Updates,  "", false, "Already installed")]
    [InlineData("2026-12 Preview Update (KB5140001)",               false, true,  1, true,  "",          Updates,  "", false, "Already hidden")]
    [InlineData("Contoso - Display - 31.0.101.5590",                false, false, 2, true,  "",          Updates,  "", false, "A driver")]
    [InlineData("Update for Windows Security platform - KB5007651 (Version 10.0.29680.1000) - Current Channel (Preview)",
                                                                    false, false, 1, false, "",          Defs,     PreviewBlockRules.SecurityAppProduct, false, "A Microsoft Defender or Windows Security update")]
    [InlineData("Update for Windows Defender Antivirus antimalware platform - KB4052623 (Version 4.18.2001.10)",
                                                                    false, false, 1, true,  "",          Updates,  PreviewBlockRules.DefenderProduct,    false, "A Microsoft Defender or Windows Security update")]
    [InlineData("2026-12 Security Update (KB5140002) (26300.10100)", false, false, 1, false, "Critical", Security, "", false, "A security, critical or definition update")]
    [InlineData("2026-12 Update (KB5140003)",                       false, false, 1, true,  "Important", Updates, "", false, "A security, critical or definition update")]
    [InlineData("Windows 11 Insider Preview 27999.1000 (rs_prerelease)", false, false, 1, false, "",     Upgrades, "", false, "A Windows Insider build")]
    [InlineData("Windows Malicious Software Removal Tool x64 - v5.147 (KB890830)", false, false, 1, false, "", Rollups, "", false, "Not filed under Updates")]
    [InlineData("Windows 11, version 26H2",                         false, false, 1, false, "",          Upgrades, "", false, "Not filed under Updates")]
    [InlineData("2026-12 Update for Windows 11 (KB5140004)",        false, false, 1, false, "",          Updates,  "", false, "Anything else")]
    public void HideRules_Decide(string title, bool installed, bool hidden, int type, bool browseOnly, string msrc,
                                 string classId, string productId, bool hide, string rule)
    {
        var ids = productId.Length > 0 ? new[] { classId, productId } : new[] { classId };
        var d = PreviewBlockRules.DecideHide(PreviewBlockRules.FactsFor(title, installed, hidden, type, browseOnly, msrc, ids));
        Assert.Equal((hide, rule), (d.Hide, d.Rule));
    }

    [Theory]
    [InlineData("2026-11 Preview Update (KB5132057) (26300.10075)", true)]
    [InlineData("2024-01 Cumulative Update Preview for .NET Framework 3.5 and 4.8.1", true)]
    [InlineData("Windows 11 Insider Preview 27999.1000 (rs_prerelease)", false)]   // an Insider build, not a monthly preview
    [InlineData("Update for Windows Security platform - Current Channel (Preview)", false)]
    [InlineData("2026-12 Cumulative Update for Windows 11 (KB5140005)", false)]
    [InlineData("Previewer app update", false)]   // "preview" as a whole word only
    public void NamesPreview_OnlyForMonthlyPreviews(string title, bool expected) =>
        Assert.Equal(expected, PreviewBlockRules.NamesPreview(title));

    // Each hidden update is noted before it's hidden, read offline, and only Systema's are shown again.
    [Fact]
    public void Hiding_IsNotedFirst_Offline_AndUndoneExactly()
    {
        string hide = Body(Service, "private static int HidePreviewUpdatesCore()");
        int noted = hide.IndexOf("// noted first...", StringComparison.Ordinal);
        int hid   = hide.IndexOf("// ...then hidden", StringComparison.Ordinal);
        Assert.True(noted > 0 && hid > noted, "noted before hidden, so a crash can't leave one hidden for good");
        Assert.Contains("PreviewBlockRules.DecideHide(", hide);

        Assert.Contains("Put(searcher, \"Online\", false);", Body(Service, "private static void ForEachInLastResults("));   // nothing downloaded or sent

        string show = Body(Service, "private static int ShowHiddenPreviewUpdatesCore()");
        Assert.Contains("if (!ids.Contains(w.Id)) return;", show);   // one hidden by anyone else stays hidden

        string allow = Body(Service, "public async Task<TweakResult> AllowPreviewUpdatesAsync()");
        int shownAgain = allow.IndexOf("ShowHiddenPreviewUpdatesCore()", StringComparison.Ordinal);
        int never      = allow.IndexOf("FeatureOriginalsState.NeverChanged", StringComparison.Ordinal);
        Assert.True(shownAgain > 0 && never > shownAgain, "shown again whatever the policy values say");

        Assert.Contains(nameof(SettingsService.PreviewUpdatesHidden), SettingsService.UndoDataValues);   // Reset keeps it, uninstall uses it
    }

    [Fact]
    public void TheHiddenList_RoundTrips_AndReadsGarbageAsEmpty()
    {
        var list = new List<WindowsUpdateTweaksService.HiddenPreview>
        {
            new("71ab9cfc-4bdf-48b7-b7ad-7f4ce4605cd7", "KB5132057", "2026-11 Preview Update (KB5132057) (26300.10075)"),
            new("0b7c4c11-2f36-4a2e-9d43-5e8c2f1a9b10", "KB5137006", "2026-11 .NET Framework Preview Update (KB5137006)"),
        };
        Assert.Equal(list, WindowsUpdateTweaksService.ParseHiddenList(WindowsUpdateTweaksService.FormatHiddenList(list)));
        Assert.Empty(WindowsUpdateTweaksService.ParseHiddenList(""));
        Assert.Empty(WindowsUpdateTweaksService.ParseHiddenList("{not json"));
        Assert.Equal("", WindowsUpdateTweaksService.FormatHiddenList(new List<WindowsUpdateTweaksService.HiddenPreview>()));
    }

    [Fact]
    public void TheCardNamesWhatsHidden()
    {
        var one   = new WindowsUpdateTweaksService.HiddenPreview("a", "KB1", "2026-12 Preview Update (KB1)");
        var two   = new WindowsUpdateTweaksService.HiddenPreview("b", "KB2", "2026-12 .NET Framework Preview Update (KB2)");
        var three = new WindowsUpdateTweaksService.HiddenPreview("c", "KB3", "2027-01 Preview Update (KB3)");
        Assert.Equal("", WindowsUpdateTweaksService.HiddenPreviewsText(new List<WindowsUpdateTweaksService.HiddenPreview>()));
        Assert.Equal("Hidden so it can't install: 2026-12 Preview Update (KB1).", WindowsUpdateTweaksService.HiddenPreviewsText(new[] { one }));
        Assert.Equal("Hidden so they can't install: 2026-12 Preview Update (KB1) and 2026-12 .NET Framework Preview Update (KB2).",
                     WindowsUpdateTweaksService.HiddenPreviewsText(new[] { one, two }));
        Assert.EndsWith("and 1 more.", WindowsUpdateTweaksService.HiddenPreviewsText(new[] { one, two, three }));

        Assert.Contains("Text=\"{Binding PreviewHiddenNote, Mode=OneWay}\"", Src("Views", "ToolsView.xaml"));
    }

    // ── The regular check ───────────────────────────────────────────────────

    [Fact]
    public void GuardRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Block preview updates is off and nothing it hid is left", "A game is running",
                             "Turned off, but updates it hid are still hidden", "A layer is missing",
                             "Look for preview updates to hide" },
                     PreviewBlockRules.GuardRuleNames);

    [Theory]
    [InlineData(false, false, true,  true,  true,  "Nothing")]          // off: no work, game or not
    [InlineData(true,  false, true,  false, true,  "WaitForGame")]      // never Windows Update work mid-game
    [InlineData(false, true,  true,  true,  true,  "WaitForGame")]
    [InlineData(false, true,  false, true,  true,  "ShowHiddenAgain")]  // the first try at turning it off failed
    [InlineData(true,  false, false, false, true,  "PutLayersBack")]    // e.g. a PC upgrading from 0.7.401's "Disabled"
    [InlineData(true,  false, false, false, false, "LookForPreviews")]  // a failed repair waits its turn; hiding goes on
    [InlineData(true,  true,  false, true,  true,  "LookForPreviews")]
    public void GuardRules_Decide(bool blockOn, bool hiddenListed, bool game, bool layers, bool repairDue, string action) =>
        Assert.Equal(action, PreviewBlockRules.DecideGuardPass(new PreviewGuardFacts(blockOn, hiddenListed, game, layers, repairDue)).Action.ToString());

    [Fact]
    public void AFailedRepair_BacksOff()
    {
        Assert.Equal(TimeSpan.Zero,          PreviewBlockRules.RepairRetryDelay(0));
        Assert.Equal(TimeSpan.FromHours(1),  PreviewBlockRules.RepairRetryDelay(1));
        Assert.Equal(TimeSpan.FromHours(3),  PreviewBlockRules.RepairRetryDelay(2));
        Assert.Equal(TimeSpan.FromHours(6),  PreviewBlockRules.RepairRetryDelay(3));
        Assert.Equal(TimeSpan.FromHours(24), PreviewBlockRules.RepairRetryDelay(9));
    }

    [Fact]
    public void TheGuard_StartsWithTheApp_ReadsTheChoiceLive_AndNeverTurnsItOff()
    {
        Assert.Contains("wuTweaksService.StartGuard(() => settingsService.BlockPreviewUpdatesEnabled, () => gameboosterService.BoostActive);",
                        Src("App.xaml.cs"));
        Assert.Contains("PreviewBlockRules.DecideGuardPass(", Body(Service, "private void RegularPass()"));
        Assert.DoesNotMatch(new Regex(@"BlockPreviewUpdatesEnabled\s*="), Service);   // the saved choice is only ever the user's flip
        Assert.True(WindowsUpdateTweaksService.FirstPassDelay >= TimeSpan.FromMinutes(1), "off the startup path");
        Assert.True(WindowsUpdateTweaksService.PassInterval   >= TimeSpan.FromHours(1),   "a few times a day, not constantly");
    }

    // ── Undone exactly ──────────────────────────────────────────────────────

    [Fact]
    public void TurningItOff_PutsBackExactlyWhatWasThere()
    {
        string allow = Body(Service, "public async Task<TweakResult> AllowPreviewUpdatesAsync()");
        Assert.Contains("FeatureOriginalsState.NeverChanged", allow);   // uninstall runs it for everyone
        Assert.Contains("RestoreValueIn(PolicyOriginalsKey, v)", allow);
        Assert.Contains("DeletePolicyKeyIfEmpty();", allow);           // an empty policy key reads as managed
        Assert.DoesNotContain("SetValue(", allow);

        string write = Body(Service, "private TweakResult WriteBlock()");
        int record = write.IndexOf("RecordOriginalIn(PolicyOriginalsKey, v, upgrading)", StringComparison.Ordinal);
        int set    = write.IndexOf("WriteValue(v, v.Value, v.Kind)", StringComparison.Ordinal);
        Assert.True(record > 0 && set > record, "recorded before it's written");
        Assert.Contains("bool held = IsPreviewUpdatesBlocked();", write);   // read back
    }

    // The card says what it does, in layers, and is honest about Windows Update's "managed" note.
    [Fact]
    public void TheCard_SaysWhatItDoes()
    {
        string view = Src("Views", "ToolsView.xaml");
        Assert.Contains("It works in layers: Windows is told not to", view);
        Assert.Contains("is kept off, and any preview update waiting in Windows Update is hidden so it", view);
        Assert.Contains("restore point and keeps it", view);
        Assert.Contains("hidden updates included", view);
        Assert.Contains("Windows Update says some settings are managed by your organization", view);
        Assert.DoesNotContain("—", view);   // no em dashes in UI copy
    }
}
