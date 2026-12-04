using System.IO;
using Microsoft.Win32;
using Systema.Core;
using Systema.Services;
using static Systema.Services.SystemStabilityService;

namespace Systema.Tests;

/// <summary>
/// Turning No Telemetry Pro or "Disable suggestions &amp; nags" off puts back what was there before
/// (0.7.392, audit #49 and #64). No Telemetry Pro used to delete all of its policy values, wiping
/// any an organization or the user had set; the suggestions undo wrote 1 into all 21 of its values,
/// switching on silent installs of sponsored Store apps even where they'd been off. Both now record
/// each value's original the first time they write it, in their own store, and put exactly that back.
/// </summary>
public class FeatureOriginalsTests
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

    // ── Whether Systema changed a feature's values at all ──────────────────

    [Fact]
    public void FeatureRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Its originals are recorded", "An older version set it without records", "Systema hasn't changed it" },
                     FeatureOriginalsRules.RuleNames);

    [Theory]
    [InlineData(true,  false, false, "Recorded")]            // records win over everything
    [InlineData(true,  true,  true,  "Recorded")]
    [InlineData(false, true,  false, "OlderVersionSetIt")]   // it was on, but nothing recorded
    [InlineData(false, false, true,  "OlderVersionSetIt")]   // every value already at Systema's setting
    [InlineData(false, false, false, "NeverChanged")]        // uninstall on a PC that never used it
    public void FeatureRules_Decide(bool anyRecord, bool wasOn, bool allAtSystemas, string state) =>
        Assert.Equal(state, FeatureOriginalsRules.Decide(new FeatureOriginalsFacts(anyRecord, wasOn, allAtSystemas)).State.ToString());

    // ── One value, the whole way round, in a throwaway HKCU key ────────────

    [Fact]
    public void AValueGoesBackToExactlyWhatItWas()
    {
        string root  = $@"Software\SystemaTest-Originals-{Guid.NewGuid():N}";   // deleted whole afterwards
        string store = root + @"\Store";
        var v = new TweakValue(Hive.CurrentUser, root + @"\Policy", "AllowTelemetry", 0, RegistryValueKind.DWord, WindowsDefault: null);

        object? Live() { using var k = Registry.CurrentUser.OpenSubKey(v.Path); return k?.GetValue(v.Name); }
        void Set(object? x) => WriteValue(v, x, RegistryValueKind.DWord);
        void Apply(bool upgrading) { RecordOriginalIn(store, v, upgrading); WriteValue(v, v.Value, v.Kind); }

        try
        {
            // Wasn't there: applied, then removed again.
            Apply(upgrading: false);
            Assert.Equal(0, Live());
            Assert.Equal(RestoreOutcome.PutBack, RestoreValueIn(store, v));
            Assert.Null(Live());

            // An organization's 1: applied, then 1 again (it used to be deleted).
            Set(1);
            Apply(upgrading: false);
            Assert.Equal(RestoreOutcome.PutBack, RestoreValueIn(store, v));
            Assert.Equal(1, Live());

            // The user's own 0 from before: still theirs afterwards.
            Set(0);
            Apply(upgrading: false);
            Assert.Equal(RestoreOutcome.PutBack, RestoreValueIn(store, v));
            Assert.Equal(0, Live());

            // An older version set it without a record: Windows' default goes back, as before.
            Apply(upgrading: true);
            Assert.Equal(RestoreOutcome.WindowsDefault, RestoreValueIn(store, v));
            Assert.Null(Live());

            // Changed since: left alone.
            Set(1);
            Apply(upgrading: false);
            Set(5);
            Assert.Equal(RestoreOutcome.LeftAlone, RestoreValueIn(store, v));
            Assert.Equal(5, Live());

            // The first record wins: a re-apply never records Systema's own setting as the original.
            Set(1);
            Apply(upgrading: false);
            Apply(upgrading: false);
            Assert.Equal(RestoreOutcome.PutBack, RestoreValueIn(store, v));
            Assert.Equal(1, Live());
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }
    }

    [Fact]
    public void RemovingAValueNeverCreatesItsKey()
    {
        string root = $@"Software\SystemaTest-NoKey-{Guid.NewGuid():N}";
        var v = new TweakValue(Hive.CurrentUser, root + @"\Edge", "MetricsReportingEnabled", 0, RegistryValueKind.DWord, WindowsDefault: null);
        try
        {
            WriteValue(v, null, RegistryValueKind.DWord);
            using var k = Registry.CurrentUser.OpenSubKey(v.Path);
            Assert.Null(k);   // an empty Edge policy key is no use to anyone
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }
    }

    // ── No Telemetry Pro (#49) ──────────────────────────────────────────────

    [Fact]
    public void NoTelemetryPro_RecordsEveryPolicyItWrites_AndPutsThemBack()
    {
        var values = ServiceControlService.TelemetryValuesForTests;
        Assert.True(values.Count >= 40);
        Assert.All(values, v => Assert.Null(v.WindowsDefault));   // no record: removed, as every version did
        Assert.All(values, v => Assert.Equal(RegistryValueKind.DWord, v.Kind));

        string svc = Src("Services", "ServiceControlService.cs");
        string apply = Body(svc, "private static void ApplyTelemetryRegistry(bool wasOn)");
        int record = apply.IndexOf("RecordOriginalIn(SystemStabilityService.PolicyOriginalsKey, v, upgrading)", StringComparison.Ordinal);
        int write  = apply.IndexOf("WriteValue(v, v.Value, v.Kind)", StringComparison.Ordinal);
        Assert.True(record > 0 && write > record, "recorded before it's written");

        string restore = Body(svc, "private static void RestoreTelemetryRegistry(bool wasOn)");
        Assert.Contains("RestoreValueIn(SystemStabilityService.PolicyOriginalsKey, v)", restore);
        Assert.Contains("FeatureOriginalsState.NeverChanged", restore);
        Assert.DoesNotContain("DeleteValue(", restore);   // the blanket delete is gone
        Assert.DoesNotContain("SetTelemetryRegistry(", svc);
    }

    [Fact]
    public void TelemetryServiceRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Changed since No Telemetry Pro turned it off", "It was off before No Telemetry Pro", "No Telemetry Pro turned it off" },
                     TelemetryServiceRestoreRules.RuleNames);

    [Theory]
    [InlineData(false, false, "LeaveAsIs")]   // someone set it to Manual since: theirs
    [InlineData(false, true,  "LeaveAsIs")]
    [InlineData(true,  true,  "KeepOff")]     // DiagTrack the user had disabled stays disabled
    [InlineData(true,  false, "PutBack")]     // the captured start type, else Windows' default
    public void TelemetryServiceRules_Decide(bool stillOff, bool offBefore, string action) =>
        Assert.Equal(action, TelemetryServiceRestoreRules.Decide(new TelemetryServiceFacts(stillOff, offBefore)).Action.ToString());

    [Fact]
    public void AServiceAlreadyOffBeforeNoTelemetryPro_IsMarked_OnlyOnItsFirstApply()
    {
        string svc = Src("Services", "ServiceControlService.cs");
        Assert.Contains("else if (markAlreadyOff && !HasCapturedDefault(svcName)) MarkAlreadyOff(svcName);", svc);
        Assert.Contains("else if (markAlreadyOff && !HasCapturedDefault(name)) MarkAlreadyOff(name);", svc);

        string set = Body(svc, "public async Task<TweakResult> SetNoTelemetryProAsync(bool on)");
        Assert.Contains("DisableAllTelemetryServicesAsync(markAlreadyOff: !wasOn)", set);   // a re-apply's Disabled is ours
        Assert.Contains("SetExtraTelemetryServices(disable: true, markAlreadyOff: !wasOn)", set);
        Assert.Contains("RestoreTelemetryRegistry(wasOn)", set);
    }

    // ── Disable suggestions & nags (#64) ────────────────────────────────────

    [Fact]
    public void Suggestions_RecordsAll21Values_AndPutsThemBack()
    {
        var values = Win11CleanupService.SuggestionValuesForTests;
        Assert.Equal(21, values.Count);
        Assert.Contains(values, v => v.Name == "SilentInstalledAppsEnabled");   // sponsored Store apps
        Assert.All(values, v => Assert.Equal(1, v.WindowsDefault));
        Assert.All(values, v => Assert.Equal(0, v.Value));

        string win11 = Src("Services", "Win11CleanupService.cs");
        string disable = Body(win11, "public Task<TweakResult> DisableConsumerContentAsync()");
        int record = disable.IndexOf("RecordOriginalIn(SystemStabilityService.PolicyOriginalsKey, v, upgrading)", StringComparison.Ordinal);
        int write  = disable.IndexOf("WriteValue(v, v.Value, v.Kind)", StringComparison.Ordinal);
        Assert.True(record > 0 && write > record, "recorded before it's written");

        string restore = Body(win11, "public Task<TweakResult> RestoreConsumerContentAsync()");
        Assert.Contains("FeatureOriginalsState.NeverChanged", restore);   // uninstall runs it for everyone
        Assert.Contains("RestoreValueIn(SystemStabilityService.PolicyOriginalsKey, v)", restore);
        Assert.DoesNotContain("SetValue(v, 1", restore);                  // the blanket "on" is gone
    }

    [Fact]
    public void TheRecordsAreUndoData_AndUninstallUsesThemFirst()
    {
        Assert.Contains("PolicyDefaults", SettingsService.UndoDataSubkeys);
        Assert.Equal(@"Software\Systema\PolicyDefaults", PolicyOriginalsKey);
    }
}
