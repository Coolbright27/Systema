// EngineOriginalsTests.cs
//
// #13  Turning the engine off (or uninstalling) forced Fast Startup AND hibernation back on,
//      whatever the PC had before, and every engine tweak's "off" wrote a Windows default over
//      whatever the user had. Now each tweak records the value it replaces the first time and
//      puts exactly that back, never touching hibernation; a value changed since is left alone.
//      The 5-minute reinforce no longer rewrites anything for switches that are off.

using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Systema.Services;
using Xunit;
using static Systema.Services.SystemStabilityService;

namespace Systema.Tests;

public class EngineOriginalsTests
{
    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p).Replace("\r\n", "\n");
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new FileNotFoundException(string.Join('/', parts));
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

    /// <summary>Source without comments, for "never does X" checks (comments may name X to say why).</summary>
    private static string CodeOnly(string src) =>
        string.Join("\n", src.Split('\n').Select(l => { int c = l.IndexOf("//", StringComparison.Ordinal); return c >= 0 ? l[..c] : l; }));

    /// <summary>A member's text from its signature to where the next member starts. Works for
    /// expression-bodied members (=> ...), which have no braces of their own.</summary>
    private static string Member(string src, string signature)
    {
        int start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        var next = new System.Text.RegularExpressions.Regex(@"\n    (///|public |private |internal |// ──)");
        var m = next.Match(src, start + signature.Length);
        return m.Success ? src[start..m.Index] : src[start..];
    }

    private static readonly TweakValue Sample =
        new(Hive.CurrentUser, @"Control Panel\Desktop", "HungAppTimeout", "1000", RegistryValueKind.String, "5000");

    // ── What gets recorded ─────────────────────────────────────────────────

    [Fact]
    public void TheRecordIsWhatWasThereOrThatNothingWas()
    {
        foreach (bool upgrading in new[] { false, true })
        {
            Assert.Equal(AbsentMarker, RecordFor(null, 0, upgrading));
            Assert.Equal(1, RecordFor(1, 0, upgrading));                 // Fast Startup was on: HiberbootEnabled=1
            Assert.Equal("4000", RecordFor("4000", "1000", upgrading));
        }
    }

    [Fact]
    public void OnAFreshInstallAValueAlreadyLikeSystemasIsTheUsersOwn()
    {
        // A dual-booter who had Fast Startup off before ever installing Systema: that 0 is THEIRS.
        Assert.Equal(0, RecordFor(0, 0, upgradingWithoutRecords: false));
        Assert.Equal("1", RecordFor("1", 1, upgradingWithoutRecords: false));
    }

    [Fact]
    public void RightAfterAnUpgradeAValueLikeSystemasIsProbablyAnOlderVersions()
    {
        // An older version applied the tweak and kept no record: not "the original".
        Assert.Equal(UnknownMarker, RecordFor(0, 0, upgradingWithoutRecords: true));
        Assert.Equal(UnknownMarker, RecordFor("1", 1, upgradingWithoutRecords: true));   // DWORD 1 and "1" are the same setting
    }

    [Fact]
    public void ValuesCompareBySettingNotByStoredType()
    {
        Assert.True(SameValue(1, "1"));
        Assert.True(SameValue(-1, -1));                   // NetworkThrottlingIndex 0xFFFFFFFF
        Assert.False(SameValue(null, 0));
        Assert.False(SameValue("2000", "20000"));
    }

    // ── What turning a tweak off does ──────────────────────────────────────

    [Fact]
    public void OffPutsBackTheRecordedOriginal()
    {
        var (outcome, data) = PlanRestore(live: "1000", record: "4000", Sample);
        Assert.Equal(RestoreOutcome.PutBack, outcome);
        Assert.Equal("4000", data);
    }

    [Fact]
    public void OffRemovesAValueThatDidntExistBefore()
    {
        var (outcome, data) = PlanRestore(live: "1000", record: AbsentMarker, Sample);
        Assert.Equal(RestoreOutcome.PutBack, outcome);
        Assert.Null(data);
    }

    [Fact]
    public void WithoutAUsableRecordOffWritesTheWindowsDefault()
    {
        Assert.Equal((RestoreOutcome.WindowsDefault, (object?)"5000"), PlanRestore("1000", null, Sample));
        Assert.Equal((RestoreOutcome.WindowsDefault, (object?)"5000"), PlanRestore("1000", UnknownMarker, Sample));
    }

    [Fact]
    public void AValueChangedSinceIsLeftAlone()
    {
        // The user (or Windows) set something else after Systema: theirs to keep, record or not.
        Assert.Equal(RestoreOutcome.LeftAlone, PlanRestore("3000", "4000", Sample).Outcome);
        Assert.Equal(RestoreOutcome.LeftAlone, PlanRestore(null, "4000", Sample).Outcome);
        Assert.Equal(RestoreOutcome.LeftAlone, PlanRestore("3000", null, Sample).Outcome);
    }

    // ── Fast Startup and hibernation ───────────────────────────────────────

    [Fact]
    public void FastStartupGoesBackToHowItWasAndHibernationIsNeverTouched()
    {
        Assert.Equal("HiberbootEnabled", FastStartupOff.Name);
        Assert.Equal(0, FastStartupOff.Value);
        Assert.Equal(1, FastStartupOff.WindowsDefault);   // only when there's no record of what it was

        string src = Read("src", "Systema", "Services", "SystemStabilityService.cs");
        // "/hibernate off" broke Sleep → Hibernate and must never run (comments may name it).
        Assert.DoesNotContain("/hibernate off", CodeOnly(src));
        // Fast Startup's switch never touches hibernation either way. (Sleep → Hibernate is a
        // separate feature the user turns on, and that one needs hibernation, so it may enable it.)
        foreach (var sig in new[] { "public Task<TweakResult> EnableFastStartupAsync()",
                                    "public Task<TweakResult> DisableFastStartupAsync()" })
        {
            string member = CodeOnly(Member(src, sig));
            Assert.DoesNotContain("/hibernate", member);   // the powercfg switch, in either direction
            Assert.DoesNotContain("powercfg", member);
        }
        Assert.Contains("RestoreTweak(", Member(src, "public Task<TweakResult> EnableFastStartupAsync()"));
    }

    [Fact]
    public void ADualBootersFastStartupComesBackOff()
    {
        // Fresh install on a PC with Fast Startup already off: recorded as 0, and turning the engine
        // off puts 0 back. Fast Startup stays off; hibernation was never involved.
        object record = RecordFor(live: 0, FastStartupOff.Value, upgradingWithoutRecords: false);
        Assert.Equal((RestoreOutcome.PutBack, (object?)0), PlanRestore(live: 0, record, FastStartupOff));
    }

    [Fact]
    public void FastStartupThatWasOnComesBackOn()
    {
        object record = RecordFor(live: 1, FastStartupOff.Value, upgradingWithoutRecords: false);
        Assert.Equal((RestoreOutcome.PutBack, (object?)1), PlanRestore(live: 0, record, FastStartupOff));

        // Never set at all on that PC (Windows' default is no value): the value goes away again.
        object none = RecordFor(live: null, FastStartupOff.Value, upgradingWithoutRecords: false);
        Assert.Equal((RestoreOutcome.PutBack, (object?)null), PlanRestore(live: 0, none, FastStartupOff));
    }

    [Fact]
    public void TheUpgradeCheckLooksForAnOlderVersionsEngineSettings()
    {
        string src = Read("src", "Systema", "Services", "SystemStabilityService.cs");
        string record = Body(src, "private static void RecordOriginal(TweakValue v)");
        // Decided before the store is created, or the first record would hide the upgrade.
        int decided = record.IndexOf("UpgradingWithoutRecords.Value", StringComparison.Ordinal);
        int stored  = record.IndexOf("RecordOriginalIn(OriginalsKey, v, upgrading)", StringComparison.Ordinal);
        Assert.True(decided > 0 && stored > decided);
        Assert.Contains("CreateSubKey(storeKey", Body(src, "internal static void RecordOriginalIn(string storeKey, TweakValue v, bool upgradingWithoutRecords)"));

        // Other features keep their records apart: in the engine's store they'd make this check
        // think the engine's own records already existed on a first run after upgrading.
        Assert.Contains(@"PolicyOriginalsKey = @""Software\Systema\PolicyDefaults""", src);

        // The names older versions saved the engine switches under (TaskSleepViewModel.SaveSettings).
        string vm = Read("src", "Systema", "ViewModels", "TaskSleepViewModel.cs");
        foreach (var n in new[] { "ForegroundBoostEnabled", "FasterShutdownEnabled", "FastStartupOffEnabled" })
        {
            Assert.Contains($"key.SetValue(\"{n}\"", vm);
            Assert.Contains($"\"{n}\"", src);
        }
    }

    // ── Every engine tweak goes through the record ─────────────────────────

    [Fact]
    public void EveryEngineTweakRecordsAndRestoresThroughTheSamePath()
    {
        string src = Read("src", "Systema", "Services", "SystemStabilityService.cs");
        string[] disables =
        {
            "DisableForegroundBoostAsync", "DisableMaxResponsivenessAsync", "DisableInstantAppFocusAsync",
            "DisableInstantStartupAppsAsync", "DisableNetworkThrottlingOffAsync", "DisablePowerThrottlingOffAsync",
            "DisableFastAppCloseAsync", "DisableKeepKernelInRamAsync", "DisableFasterShutdownAsync",
            "DisableServiceShutdownFastAsync", "DisableBackgroundAppsOffAsync", "DisableInputHookTimeoutAsync",
        };
        foreach (var d in disables)
        {
            string body = Member(src, $"public Task<TweakResult> {d}()");
            Assert.True(body.Contains("RestoreTweak(") || body.Contains("RestoreValue("), $"{d} must put back the recorded original");
            Assert.DoesNotContain(".SetValue(", body);   // no hard-coded default written over the user's value
        }

        // Uninstall's one call covers all 13, Fast Startup included.
        string all = Body(src, "public async Task RestoreEngineTweaksAsync()");
        foreach (var d in disables) Assert.Contains(d, all);
        Assert.Contains("EnableFastStartupAsync", all);
    }

    [Fact]
    public void TheReinforceOnlyTouchesSwitchesThatAreOn()
    {
        string vm = Read("src", "Systema", "ViewModels", "TaskSleepViewModel.cs");
        string apply = Body(vm, "private Task ApplyResponsivenessAsync()");
        // Only Enable* calls, plus Fast Startup's own "off" tweak, and the live-state reads
        // (Is...Disabled) that decide whether anything needs writing at all.
        string rest = System.Text.RegularExpressions.Regex.Replace(apply, @"Is\w+Disabled\(\)", "")
                                                       .Replace("DisableFastStartupAsync", "");
        Assert.DoesNotContain("Disable", rest);
        Assert.DoesNotContain("EnableFastStartupAsync", apply);   // never turns Fast Startup back on by itself
    }
}
