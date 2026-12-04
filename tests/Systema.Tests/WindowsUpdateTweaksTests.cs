// ════════════════════════════════════════════════════════════════════════════
// WindowsUpdateTweaksTests.cs
//
// "Block preview updates" (0.7.393). The user: "make it actually stop preview updates (safely and
// create a restore point which it KEEPS and which can be undone since this has broken windows
// before)". It now writes only what Windows' own policy files define (WindowsUpdate.admx, read on
// the dev PC): "Enable optional updates" off (SetAllowOptionalContent = 0, "Don't receive optional
// updates"), "Manage preview builds" off (ManagePreviewBuildsPolicyValue = 1), and "Get the latest
// updates" off. Before, it wrote a bare AllowOptionalContent = 0, the policy's drop-down without its
// switch, which never stopped the monthly previews; an even older version added Windows Update for
// Business deferral values to force it, which broke Windows Update (0x80004002).
//
// RELATED FILES
//   Services/WindowsUpdateTweaksService.cs  — the block
//   Core/PreviewBlockRules.cs               — restore point first, Insider PCs, old leftovers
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
        Assert.Equal(("SetAllowOptionalContent", (object)0),        (WindowsUpdateTweaksService.OptionalUpdatesOff.Name, WindowsUpdateTweaksService.OptionalUpdatesOff.Value));
        Assert.Equal(("ManagePreviewBuildsPolicyValue", (object)1), (WindowsUpdateTweaksService.PreviewBuildsOff.Name,   WindowsUpdateTweaksService.PreviewBuildsOff.Value));
        Assert.Equal(("IsContinuousInnovationOptedIn", (object)0),  (WindowsUpdateTweaksService.LatestUpdatesOff.Name,   WindowsUpdateTweaksService.LatestUpdatesOff.Value));
        Assert.True(WindowsUpdateTweaksService.PreviewBuildsOff.IsSystemas(0));   // the old block's 0 is still Systema's
        Assert.All(WindowsUpdateTweaksService.AllValues, v => Assert.Null(v.WindowsDefault));   // no record: removed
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
    [InlineData("AllowOptionalContent")]   // the bare drop-down, without its switch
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

    // The card is honest about Windows Update's "managed" note.
    [Fact]
    public void TheCard_SaysWhatItDoes()
    {
        string view = Src("Views", "ToolsView.xaml");
        Assert.Contains("(\"Enable optional updates\" and \"Manage preview builds\", both off)", view);
        Assert.Contains("restore point and keeps it", view);
        Assert.Contains("Windows Update says some settings are managed by your organization", view);
    }
}
