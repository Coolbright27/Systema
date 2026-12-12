// UndoDataTests.cs
//
// #12  Uninstall and "Reset all settings" deleted HKCU\Software\Systema, which holds the ONLY
//      record of what Windows had before Systema changed it (service start types, scheduled
//      tasks, audio effect chains, spatial audio, vendor audio services, graphics scheduling),
//      without undoing anything first, so those changes became permanent. Uninstall also left
//      9 of the 13 engine tweaks, the disabled services, the NVENC DLLs renamed and most No
//      Telemetry Pro policies. Now Reset keeps the records, and uninstall uses every one of them
//      before deleting the key.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class UndoDataTests
{
    private static string SrcRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, "src", "Systema");
            if (Directory.Exists(p)) return p;
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new DirectoryNotFoundException("src/Systema");
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { SrcRoot() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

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

    // ── The list of undo data ──────────────────────────────────────────────

    [Fact]
    public void EverySubkeyThatStoresOriginalsIsKeptByReset()
    {
        // Every HKCU\Software\Systema\<X> the code uses, except the two that are preferences.
        var preferences = new[] { "TaskSleep", "AutoPilot" };
        var used = Directory.GetFiles(SrcRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"Software\\Systema\\(\w+)", RegexOptions.IgnoreCase)
                                  .Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !preferences.Contains(n, StringComparer.OrdinalIgnoreCase))
            .ToList();

        Assert.Contains("ServiceDefaults", used);   // the scan itself works
        foreach (var name in used)
            Assert.Contains(name, SettingsService.UndoDataSubkeys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheRecordedValuesAreKeptToo()
    {
        foreach (var v in new[] { "DnsOriginals", "DnsIntentPrimary", "UltimatePlanGuid", "PlanBeforeOptimization", "BatteryPlanInEffect",
                                  "MmProfileSavedActive", "MmProfileSavedPriority", "MmProfileSavedSchedCategory",
                                  "MmProfileSavedSfioPriority", "SmbV1RemovalBootTicks" })
            Assert.Contains(v, SettingsService.UndoDataValues);
    }

    [Fact]
    public void ResetClearsPreferencesAndKeepsTheRecords()
    {
        // On a throwaway key, never the real settings. Its own parent: PowerPlanUltimateTests deletes
        // the whole Software\SystemaTests tree when it finishes, and test classes run in parallel.
        string path = $@"Software\SystemaResetTests\{Guid.NewGuid():N}";
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(path, writable: true))
            {
                key.SetValue("AutoPilotModeEnabled", 1, RegistryValueKind.DWord);       // a preference
                key.SetValue("GameBoosterEnabled", 1, RegistryValueKind.DWord);         // a preference
                key.SetValue("DnsOriginals", "{\"{X}\":{\"V4\":\"\",\"V6\":\"\"}}");     // undo data
                key.SetValue("UltimatePlanGuid", "e9a42b02-d5df-448d-aa00-03f14749eb61"); // undo data
                using (var ts = key.CreateSubKey("TaskSleep"))       ts.SetValue("FasterShutdownEnabled", 1);
                using (var sd = key.CreateSubKey("ServiceDefaults")) sd.SetValue("XblAuthManager", 3);
                using (var au = key.CreateSubKey("Audio"))           au.SetValue("SpatialEfx_{id}", "{clsid}");
                using (var ed = key.CreateSubKey("EngineDefaults"))  ed.SetValue(@"LocalMachine\SYSTEM\x\HiberbootEnabled", 0);

                int removed = SettingsService.ResetPreferencesKeepingUndoData(key);
                Assert.Equal(3, removed);   // two preference values and the TaskSleep subkey
            }

            using var after = Registry.CurrentUser.OpenSubKey(path)!;
            Assert.Null(after.GetValue("AutoPilotModeEnabled"));
            Assert.Null(after.GetValue("GameBoosterEnabled"));
            Assert.Null(after.OpenSubKey("TaskSleep"));
            Assert.NotNull(after.GetValue("DnsOriginals"));
            Assert.NotNull(after.GetValue("UltimatePlanGuid"));
            Assert.Equal(3, after.OpenSubKey("ServiceDefaults")!.GetValue("XblAuthManager"));
            Assert.NotNull(after.OpenSubKey("Audio")!.GetValue("SpatialEfx_{id}"));
            Assert.NotNull(after.OpenSubKey("EngineDefaults"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            try
            {
                using var parent = Registry.CurrentUser.OpenSubKey(@"Software\SystemaResetTests");
                if (parent != null && parent.SubKeyCount == 0 && parent.ValueCount == 0)
                    Registry.CurrentUser.DeleteSubKey(@"Software\SystemaResetTests", throwOnMissingSubKey: false);
            }
            catch { /* another run may still be using it */ }
        }
    }

    // ── Reset ──────────────────────────────────────────────────────────────

    [Fact]
    public void ResetKeepsTheRecordsAndEndsAnyBoostFirst()
    {
        string vm    = Read("ViewModels", "SettingsViewModel.cs");
        string reset = Body(vm, "private async Task ResetAllSettingsAsync()");
        Assert.DoesNotContain(@"DeleteSubKeyTree(", reset);
        Assert.Contains("SettingsService.ResetPreferencesKeepingUndoData()", reset);

        // Any boost (a game-started one too), and its recovery file stays while it's still ending.
        int end   = reset.IndexOf("_gameBooster.EndBoostForExit(", StringComparison.Ordinal);
        int files = reset.IndexOf("TryDeleteAppDataState(steps, keepBoostState: !boostEnded);", StringComparison.Ordinal);
        Assert.True(end > 0 && files > end);
        string code = string.Join("\n", reset.Split('\n').Select(l => { int c = l.IndexOf("//", StringComparison.Ordinal); return c >= 0 ? l[..c] : l; }));
        Assert.DoesNotContain("DisableManualBoostAsync", code);   // only ended a manual boost
    }

    // ── Uninstall ──────────────────────────────────────────────────────────

    [Fact]
    public void UninstallUndoesEverythingBeforeDeletingTheRecords()
    {
        string src = Read("Services", "UninstallCleanupService.cs");
        string run = Body(src, "private static void RunCleanupSteps()");

        string[] order =
        {
            "RecoverLeftoverBoostForUninstall()",            // a boost left running: charging, radios...
            "SetNoTelemetryProAsync(false)",                 // uses the service records, so before...
            "RestoreAllCapturedServices()",                  // ...every other service Systema disabled
            "SetAllEnhancementsDisabledEverywhere(false)",   // audio effect chains + vendor services
            "SetSpatialAudioDisabled(false)",
            "SetGraphicsSchedulingBoosted(false)",
            "RestoreEngineTweaksAsync()",                    // all 13, Fast Startup as it was
            "NvidiaGpuService.EnableNvenc()",
            "StartupService.MigrateLegacyDisabledEntries(force: true)",
            "new DnsService().RestoreOriginalDns()",
            @"DeleteSubKeyTree(@""Software\Systema""",       // LAST: the records go only after use
        };
        int prev = -1;
        foreach (var step in order)
        {
            int at = run.IndexOf(step, StringComparison.Ordinal);
            Assert.True(at > prev, $"'{step}' must come after the step before it");
            prev = at;
        }
    }

    [Fact]
    public void UninstallNoLongerForcesDefaultsOverWhatPeopleHad()
    {
        string src = Read("Services", "UninstallCleanupService.cs");
        string run = Body(src, "private static void RunCleanupSteps()");
        Assert.DoesNotContain("RestoreTelemetryAsync", run);   // blanket-deleted telemetry policies an organization set
        Assert.DoesNotContain("EnableFastStartupAsync", run);  // forced Fast Startup + hibernation on
        Assert.Contains("NoTelemetryProEnabled || serviceControl.IsNoTelemetryProEnabled()", run);
        Assert.Contains("audio.GetAllEnhancementsOffIntent()", run);   // only devices Systema changed
        Assert.Contains("gfx.HasSavedGraphicsScheduling() || gfx.IsGraphicsSchedulingBoosted()", run);
    }

    [Fact]
    public void UninstallCantDeadlockOnItsOwnAsyncSteps()
    {
        string src = Read("Services", "UninstallCleanupService.cs");
        string cleanup = Body(src, "public static void RunCleanup()");
        Assert.True(cleanup.IndexOf("SynchronizationContext.SetSynchronizationContext(null);", StringComparison.Ordinal)
                  < cleanup.IndexOf("RunCleanupSteps();", StringComparison.Ordinal));
    }

    [Fact]
    public void ServicesComeBackOnlyIfTheyStillHoldSystemasSetting()
    {
        // Manual (what Service cleanup sets now) or Disabled (older versions, No Telemetry Pro, the
        // Services page). Set to Automatic by someone since, or already back to its original: left alone.
        string svc = Read("Services", "ServiceControlService.cs");
        string all = Body(svc, "public int RestoreAllCapturedServices()");
        int resolve = all.IndexOf("ResolveRestoreStart(name)", StringComparison.Ordinal);
        int guard   = all.IndexOf("if (start is not (3 or 4) || start == target) continue;", StringComparison.Ordinal);
        Assert.True(resolve > 0 && guard > resolve, "every record is used up, but only a service still holding Systema's setting is written");
    }

    [Fact]
    public void TurningNvencBackOnNeverOverwritesANewerDriverDll()
    {
        // A driver update put a newer file back: the older renamed copy is removed, never moved back over it.
        var d = Systema.Core.NvencDllRules.Decide(new Systema.Core.NvencDllFacts(TurningOff: false, ActiveExists: true, OffExists: true));
        Assert.Equal(Systema.Core.NvencDllAction.RemoveOldCopy, d.Action);

        string nv = Read("Services", "NvidiaGpuService.cs");
        Assert.Contains("ApplyNvenc(turningOff: false, out int done)", Body(nv, "public static TweakResult EnableNvenc()"));
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"NvencDllAction\.RemoveOldCopy\s+=> DeleteStaleDll\(off\)"),
                       Body(nv, "private static TweakResult ApplyNvenc("));
    }
}
