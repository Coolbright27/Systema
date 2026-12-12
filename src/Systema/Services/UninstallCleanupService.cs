// ════════════════════════════════════════════════════════════════════════════
// UninstallCleanupService.cs  ·  Restore all Windows settings on uninstall
// ════════════════════════════════════════════════════════════════════════════
//
// Called by the Inno Setup uninstaller via [UninstallRun] before files are
// deleted:
//
//   Systema.exe --cleanup
//
// Puts back every setting Systema changed: to exactly what it was before, where
// Systema recorded that (services, scheduled tasks, audio effect chains, spatial
// audio, vendor audio services, graphics scheduling, the Systema Engine tweaks,
// DNS), otherwise to the Windows default. All of those records live under
// HKCU\Software\Systema, so they are used FIRST and the key is deleted LAST;
// before 0.7.374 the key went without anything being undone, so those changes
// became permanent.
//
// Each step is individually try/catch'd — a failure in one step never prevents
// subsequent steps from running (best-effort cleanup).
//
// RELATED FILES
//   App.xaml.cs                — detects --cleanup arg, calls RunCleanup(), exits
//   installer/systema_setup.iss — [UninstallRun] entry that spawns this path
// ════════════════════════════════════════════════════════════════════════════

using System.Text.Json;
using Microsoft.Win32;

namespace Systema.Services;

/// <summary>
/// Headless (no WPF UI) cleanup that runs during Inno Setup uninstall.
/// Instantiates only the services it needs; no ViewModel or window code is touched.
/// </summary>
public static class UninstallCleanupService
{
    private static readonly LoggerService Log = LoggerService.Instance;

    public static void RunCleanup()
    {
        // The steps block on async work (.GetAwaiter().GetResult()) from the WPF startup thread.
        // With WPF's synchronization context in place, an awaited continuation inside them waits
        // for that very thread, which is blocked: the uninstaller would hang. With no context,
        // continuations run on the thread pool and every step finishes.
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { RunCleanupSteps(); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static void RunCleanupSteps()
    {
        Log.Info("UninstallCleanup", "=== Uninstall cleanup starting ===");

        // 0. A boost left running (Systema force-closed or killed mid-game): the full restore the
        //    next start would do, so Dell charging, Wi-Fi and Bluetooth come back too.
        TryStep("End any Game Boost left running", () =>
            new GameBoosterService(new ServiceControlService(), new SettingsService(),
                                   new ProcessLassoService(), new BatteryPauseService())
                .RecoverLeftoverBoostForUninstall());

        var serviceControl = new ServiceControlService();

        // 1. No Telemetry Pro — the full off path (policies, telemetry services, error reporting,
        //    scheduled tasks), and only when Systema turned it on: the old step here deleted
        //    telemetry policies across the board, including ones an organization or the user set.
        //    Runs before step 1b, since it uses the same recorded service originals.
        TryStep("Turn off No Telemetry Pro", () =>
        {
            if (new SettingsService().NoTelemetryProEnabled || serviceControl.IsNoTelemetryProEnabled())
                serviceControl.SetNoTelemetryProAsync(false).GetAwaiter().GetResult();
            else
                Log.Info("UninstallCleanup", "  No Telemetry Pro was off — nothing to undo");
        });

        // 1b. Every other service Systema disabled (Service cleanup, Auto Pilot, the Services page),
        //     back to its recorded start type.
        TryStep("Restore services Systema disabled", () =>
            Log.Info("UninstallCleanup", $"  {serviceControl.RestoreAllCapturedServices()} service(s) put back"));

        // 1c. Audio — effect chains (their APO lists exist only in Systema's copy), vendor audio
        //     services and startup agents, and spatial audio. Only where Systema turned them off:
        //     the restore resets every active device, which would undo a user's own choice.
        TryStep("Restore audio enhancements and spatial audio", () =>
        {
            var audio = new AudioService();
            if (audio.GetAllEnhancementsOffIntent()) audio.SetAllEnhancementsDisabledEverywhere(false);
            if (audio.GetSpatialOffIntent() || audio.IsSpatialAudioDisabled()) audio.SetSpatialAudioDisabled(false);
        });

        // 1d. Graphics scheduling (MMCSS Games / Playback / Capture / Window Manager) — the
        //     recorded originals, when Systema raised them.
        TryStep("Restore graphics scheduling", () =>
        {
            var gfx = new GraphicsTweaksService();
            if (gfx.HasSavedGraphicsScheduling() || gfx.IsGraphicsSchedulingBoosted())
                gfx.SetGraphicsSchedulingBoosted(false);
        });

        // 1e. All 13 Systema Engine tweaks, each back to what it was before Systema (or the Windows
        //     default where no record exists). Fast Startup goes back to how it was, and
        //     hibernation is never touched. This used to restore 4 of the 13 and force Fast
        //     Startup and hibernation on.
        TryStep("Restore Systema Engine tweaks", () =>
            new SystemStabilityService().RestoreEngineTweaksAsync().GetAwaiter().GetResult());

        // 1f. NVIDIA video encoding — the encoder DLLs renamed back (or a stale renamed copy
        //     dropped, when a driver update already put a fresh one in place).
        TryStep("Turn NVIDIA video encoding back on", () =>
            Log.Info("UninstallCleanup", $"  {NvidiaGpuService.EnableNvenc().Message}"));

        // 1g. Startup apps an older version hid in "Run-Disabled": back in the list, still off
        //     (Windows' own switch, so they can be turned on in Task Manager or Settings).
        TryStep("Bring back hidden startup entries", () =>
            StartupService.MigrateLegacyDisabledEntries(force: true));

        // 2. Visual effects — restore all 15 animation properties to Windows defaults
        TryStep("Restore animations to Windows defaults", () =>
            new AnimationService().ApplyWindowsDefault());

        // 3. Core parking — remove CPMINCORES overrides from all power schemes
        //    and delete the SystemaCoreParking scheduled task
        TryStep("Remove core parking enforcement", () =>
            new CoreParkingService().DisableForcedCoreParking().GetAwaiter().GetResult());

        // 4. Power plan — remove DC CPU cap (80%/99%) and set Balanced
        TryStep("Restore power plan to Balanced", () =>
        {
            var ps = new PowerPlanService();
            ps.RestoreMaxProcessorState();            // remove turbo/cap overrides
            ps.SetBalancedAsync().GetAwaiter().GetResult();
        });

        // 5. (Fast Startup and the other engine tweaks: step 1e.)

        // 6. NTFS last-access timestamps — re-enable via fsutil
        TryStep("Re-enable NTFS last-access timestamps", () =>
            new SystemStabilityService().EnableNtfsLastAccessAsync().GetAwaiter().GetResult());

        // 7. Windows Update: "Block preview updates" off. Its values go back to what they were, and
        //    the preview updates it hid are shown again (only those; one hidden by anyone else stays).
        TryStep("Remove Windows Update preview build block", () =>
            new WindowsUpdateTweaksService().AllowPreviewUpdatesAsync().GetAwaiter().GetResult());

        // Graphics tweaks (MPO / HAGS / windowed optimizations) are intentionally NOT
        // restored on uninstall — they're reflect-only mirrors of Windows' own settings,
        // so whatever the user has set is theirs to keep, not Systema's to undo.

        // 7b. Windows 11 cleanup — restore suggestions/nags and Start web search
        TryStep("Restore Windows suggestions and nags", () =>
            new Win11CleanupService().RestoreConsumerContentAsync().GetAwaiter().GetResult());
        TryStep("Restore Start web search", () =>
            new Win11CleanupService().RestoreWebSearchAsync().GetAwaiter().GetResult());

        // 8. DNS — each adapter back to the DNS it had before Systema (it used to force every
        //    adapter to automatic, wiping DNS the user had set themselves). Adapters whose DNS the
        //    user changed since are left alone.
        TryStep("Restore DNS", () => new DnsService().RestoreOriginalDns());

        // 9. StartWithWindows — delete the Systema Task Scheduler logon task + Run key fallback
        TryStep("Remove StartWithWindows task", () =>
            new SettingsService().StartWithWindows = false);

        // 10. Game Boost crash-recovery snapshot — if the app was removed while boost was
        //     active (force-kill + uninstall), restore the saved pre-boost system state
        TryStep("Restore any in-progress game boost settings", RestoreGameBoostStateFromDisk);

        // 11. Systema registry key — delete HKCU\Software\Systema (settings, first-run marker, and
        //     the undo records, which every step above has now used). Last on purpose.
        TryStep("Delete HKCU\\Software\\Systema", () =>
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Systema", throwOnMissingSubKey: false));

        Log.Info("UninstallCleanup", "=== Uninstall cleanup complete ===");
    }

    // ── Step runner ───────────────────────────────────────────────────────────

    private static void TryStep(string name, Action action)
    {
        try
        {
            action();
            Log.Info("UninstallCleanup", $"OK  — {name}");
        }
        catch (Exception ex)
        {
            Log.Warn("UninstallCleanup", $"SKIP — {name}: {ex.Message}");
        }
    }

    // ── Game Boost crash-recovery restore ─────────────────────────────────────

    /// <summary>
    /// Reads boost_state.json (written by GameBoosterService on boost activation as
    /// a write-ahead log). If the file is present it means the app was removed while
    /// a boost session was still active — we need to restore those settings manually.
    /// </summary>
    private static void RestoreGameBoostStateFromDisk()
    {
        var boostStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Systema", "boost_state.json");

        if (!File.Exists(boostStatePath))
        {
            Log.Info("UninstallCleanup", "No boost_state.json — nothing extra to restore");
            return;
        }

        Log.Info("UninstallCleanup", $"Found boost_state.json — restoring game boost settings");

        try
        {
            var json = File.ReadAllText(boostStatePath);
            using var doc  = JsonDocument.Parse(json);
            var       root = doc.RootElement;

            // Nagle algorithm — per-adapter TcpAckFrequency / TCPNoDelay
            RestoreRegistryList(root, "NagleRestore", Registry.LocalMachine);

            // NIC power saving — per-adapter PnPCapabilities
            RestoreRegistryList(root, "NicPowerRestore", Registry.LocalMachine);

            // Notifications (toasts)
            if (TryGetNullableInt(root, "NotificationsEnabled", out int notif))
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings", writable: true);
                key?.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", notif, RegistryValueKind.DWord);
                Log.Info("UninstallCleanup", "  Notifications restored");
            }

            // Power plan (game booster may have switched to High Performance)
            if (root.TryGetProperty("PowerPlanGuid", out var ppProp) &&
                ppProp.ValueKind == JsonValueKind.String)
            {
                var guid = ppProp.GetString();
                if (!string.IsNullOrWhiteSpace(guid))
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("powercfg", $"/setactive {guid}")
                    { UseShellExecute = false, CreateNoWindow = true };
                    System.Diagnostics.Process.Start(psi)?.WaitForExit(10_000);
                    Log.Info("UninstallCleanup", $"  Power plan restored to {guid}");
                }
            }

            // Game Bar / DVR
            if (TryGetNullableInt(root, "AppCaptureEnabled", out int capture))
            {
                using var k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\GameDVR", writable: true);
                k?.SetValue("AppCaptureEnabled", capture, RegistryValueKind.DWord);
            }
            if (TryGetNullableInt(root, "GameDvrEnabled", out int dvr))
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore", writable: true);
                k?.SetValue("GameDVR_Enabled", dvr, RegistryValueKind.DWord);
            }

            // Multimedia profile (SystemResponsiveness)
            if (TryGetNullableInt(root, "SystemResponsiveness", out int sr))
            {
                using var k = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                    writable: true);
                k?.SetValue("SystemResponsiveness", sr, RegistryValueKind.DWord);
                Log.Info("UninstallCleanup", "  SystemResponsiveness restored");
            }

            // Windows Search — if it was running before boost, restore it to Automatic
            if (root.TryGetProperty("SearchIndexingWasRunning", out var srProp) &&
                srProp.ValueKind == JsonValueKind.True)
            {
                using var k = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\WSearch", writable: true);
                k?.SetValue("Start", 2, RegistryValueKind.DWord);
                Log.Info("UninstallCleanup", "  WSearch re-enabled (was running before boost)");
            }

            // Clean up the snapshot file
            File.Delete(boostStatePath);
            Log.Info("UninstallCleanup", "  boost_state.json deleted");
        }
        catch (Exception ex)
        {
            Log.Warn("UninstallCleanup", $"RestoreGameBoostStateFromDisk failed: {ex.Message}");
        }
    }

    // ── JSON helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Iterates a JSON array of { Path, Name, Val? } registry restore entries and
    /// applies them: sets the DWORD if Val is non-null, deletes the value otherwise.
    /// </summary>
    private static void RestoreRegistryList(JsonElement root, string propertyName, RegistryKey hive)
    {
        if (!root.TryGetProperty(propertyName, out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return;

        int count = 0;
        foreach (var entry in list.EnumerateArray())
        {
            try
            {
                var path  = entry.GetProperty("Path").GetString();
                var name  = entry.GetProperty("Name").GetString();
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(name)) continue;

                using var key = hive.OpenSubKey(path, writable: true);
                if (key == null) continue;

                if (entry.TryGetProperty("Val", out var valProp) &&
                    valProp.ValueKind == JsonValueKind.Number)
                    key.SetValue(name, valProp.GetInt32(), RegistryValueKind.DWord);
                else
                    key.DeleteValue(name, throwOnMissingValue: false);

                count++;
            }
            catch (Exception ex)
            {
                Log.Warn("UninstallCleanup", $"{propertyName} entry restore failed: {ex.Message}");
            }
        }
        if (count > 0)
            Log.Info("UninstallCleanup", $"  {propertyName}: {count} value(s) restored");
    }

    /// <summary>Returns true and the integer value if the JSON property is a non-null number.</summary>
    private static bool TryGetNullableInt(JsonElement root, string property, out int value)
    {
        value = 0;
        if (!root.TryGetProperty(property, out var prop)) return false;
        if (prop.ValueKind == JsonValueKind.Null)          return false;
        if (prop.ValueKind != JsonValueKind.Number)        return false;
        value = prop.GetInt32();
        return true;
    }
}
