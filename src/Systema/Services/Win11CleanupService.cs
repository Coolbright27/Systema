// ════════════════════════════════════════════════════════════════════════════
// Win11CleanupService.cs  ·  Silences Windows 11 consumer nags + web search
// ════════════════════════════════════════════════════════════════════════════
//
// Two independent, fully-reversible cleanups — both written entirely under HKCU
// (no admin token required, so the toggles always succeed):
//
//   1. Consumer-content nags  → ContentDeliveryManager suggestions, lock-screen
//      "fun facts"/spotlight tips, "Finish setting up your device" (SCOOBE),
//      tips & tricks notifications, Start "recommendations", and OneDrive ads in
//      File Explorer. Makes the desktop calm/clean (macOS-style) instead of
//      constantly suggesting apps and content.
//
//   2. Web/Bing search in Start → DisableSearchBoxSuggestions policy + Bing
//      toggles so the Start menu only searches local apps/files, with no Bing
//      round-trip and no web clutter.
//
// Both are re-asserted on app launch (see App.xaml.cs) when their matching
// setting is on — that is the "reinforcement" so a Windows feature update can't
// quietly bring the nags back. Turning the nags cleanup off (or uninstalling) puts
// each value back to what it was before Systema: the original is recorded the first
// time a value is written (SystemStabilityService.RecordOriginalIn, PolicyDefaults).
// Web search's restore still writes Windows' defaults.
//
// RELATED FILES
//   ToolsViewModel.cs            — the two System Tweaks toggles
//   Views/ToolsView.xaml         — the two cards
//   SettingsService.cs           — DisableSuggestionsEnabled / DisableWebSearchEnabled
//   UninstallCleanupService.cs   — restores both on uninstall
// ════════════════════════════════════════════════════════════════════════════

using Microsoft.Win32;
using Systema.Core;

namespace Systema.Services;

public class Win11CleanupService
{
    private static readonly LoggerService Log = LoggerService.Instance;

    private const string CdmKey    = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string EngageKey = @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement";
    private const string AdvKey    = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string SearchKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string ExplorerPolicyKey = @"Software\Policies\Microsoft\Windows\Explorer";

    // Every ContentDeliveryManager value we drive to 0 to silence suggestions,
    // spotlight tips, pre-installed app pushes, and "tips & tricks" toasts.
    // All of these default to 1 (enabled) on a fresh Windows 11 install.
    private static readonly string[] CdmValues =
    {
        "ContentDeliveryAllowed",
        "FeatureManagementEnabled",
        "OemPreInstalledAppsEnabled",
        "PreInstalledAppsEnabled",
        "PreInstalledAppsEverEnabled",
        "SilentInstalledAppsEnabled",
        "SoftLandingEnabled",                 // tips & tricks notifications
        "RotatingLockScreenOverlayEnabled",   // lock-screen "fun facts"
        "SystemPaneSuggestionsEnabled",       // Start menu app suggestions
        "SubscribedContentEnabled",
        "SubscribedContent-310093Enabled",    // Windows welcome experience
        "SubscribedContent-338387Enabled",    // lock-screen spotlight tips
        "SubscribedContent-338388Enabled",    // Start suggestions
        "SubscribedContent-338389Enabled",    // Settings / notification tips
        "SubscribedContent-338393Enabled",    // suggested content in Settings
        "SubscribedContent-353694Enabled",
        "SubscribedContent-353696Enabled",
        "SubscribedContent-353698Enabled",    // timeline suggestions
    };

    // Every value "Disable suggestions & nags" sets, as a recorded value. The first time it writes one it
    // keeps what was there (or that nothing was) in PolicyDefaults, and turning it off puts exactly
    // that back. It used to write 1 into all of them, which switched on silent installs of sponsored
    // Store apps (SilentInstalledAppsEnabled) and the rest even where the PC or the user had them off.
    // A value changed since is left alone. With no record (an older version set it), Windows' own
    // default (1) goes back, as before.
    private static readonly SystemStabilityService.TweakValue[] SuggestionValues =
        CdmValues.Select(name => Off(CdmKey, name))
                 .Append(Off(EngageKey, "ScoobeSystemSettingEnabled"))
                 .Append(Off(AdvKey,    "Start_IrisRecommendations"))      // Start "recommended" feed
                 .Append(Off(AdvKey,    "ShowSyncProviderNotifications"))  // OneDrive ads in Explorer
                 .ToArray();

    private static SystemStabilityService.TweakValue Off(string path, string name) =>
        new(SystemStabilityService.Hive.CurrentUser, path, name, 0, RegistryValueKind.DWord, WindowsDefault: 1);

    /// <summary>The values "Disable suggestions &amp; nags" manages (tests read the list).</summary>
    internal static IReadOnlyList<SystemStabilityService.TweakValue> SuggestionValuesForTests => SuggestionValues;

    /// <summary>The saved choice before this apply or restore: callers save it only after success.</summary>
    private static bool WasOn()
    {
        try { return new SettingsService().DisableSuggestionsEnabled; }
        catch { return false; }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  #3 — Consumer-content nags
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>True when the representative nag values are all silenced.</summary>
    public bool IsConsumerContentDisabled()
    {
        try
        {
            using var cdm = Registry.CurrentUser.OpenSubKey(CdmKey);
            bool cdmOk =
                cdm?.GetValue("ContentDeliveryAllowed")        is int a && a == 0 &&
                cdm?.GetValue("SystemPaneSuggestionsEnabled")  is int s && s == 0 &&
                cdm?.GetValue("SubscribedContent-338393Enabled") is int c && c == 0;
            if (!cdmOk) return false;

            using var eng = Registry.CurrentUser.OpenSubKey(EngageKey);
            if (eng?.GetValue("ScoobeSystemSettingEnabled") is not int e || e != 0) return false;

            using var adv = Registry.CurrentUser.OpenSubKey(AdvKey);
            return adv?.GetValue("Start_IrisRecommendations") is int r && r == 0;
        }
        catch (Exception ex)
        {
            Log.Warn("Win11Cleanup", $"IsConsumerContentDisabled read failed: {ex.Message}");
            return false;
        }
    }

    public Task<TweakResult> DisableConsumerContentAsync() => Task.Run(() =>
    {
        try
        {
            // Before anything is written: is a value already at 0 Systema's own from an older version
            // (Core/FeatureOriginalsRules.cs)? Then it's recorded as unknown, and Windows' default
            // goes back for it later, as before.
            var  known    = SystemStabilityService.FeatureOriginals(SystemStabilityService.PolicyOriginalsKey, SuggestionValues, WasOn());
            bool upgrading = known.State == FeatureOriginalsState.OlderVersionSetIt;

            foreach (var v in SuggestionValues)
            {
                SystemStabilityService.RecordOriginalIn(SystemStabilityService.PolicyOriginalsKey, v, upgrading);
                SystemStabilityService.WriteValue(v, v.Value, v.Kind);
            }

            Log.Info("Win11Cleanup", "Consumer-content nags disabled");
            return TweakResult.Ok("Windows suggestions, tips, spotlight, and setup nags are now off. " +
                                  "Sign out / restart for every surface to refresh.");
        }
        catch (Exception ex)
        {
            Log.Error("Win11Cleanup", "DisableConsumerContent failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    public Task<TweakResult> RestoreConsumerContentAsync() => Task.Run(() =>
    {
        try
        {
            // Uninstall runs this for everyone: where Systema never changed them, nothing is touched.
            var known = SystemStabilityService.FeatureOriginals(SystemStabilityService.PolicyOriginalsKey, SuggestionValues, WasOn());
            if (known.State == FeatureOriginalsState.NeverChanged)
            {
                Log.Info("Win11Cleanup", $"Consumer-content nags left as they are ({known.Rule})");
                return TweakResult.Ok("Windows suggestions and tips are as they were: Systema hadn't changed them.");
            }

            // Each value goes back to what it was before Systema (SystemStabilityService.PlanRestore):
            // the recorded original, removed if it wasn't there, Windows' default (1) when an older
            // version set it without a record, or left alone if it was changed since.
            var outcomes = SuggestionValues
                .Select(v => SystemStabilityService.RestoreValueIn(SystemStabilityService.PolicyOriginalsKey, v))
                .GroupBy(o => o)
                .Select(g => $"{g.Count()} {SystemStabilityService.Describe(g.Key)}");

            Log.Info("Win11Cleanup", $"Consumer-content nags restored: {string.Join(", ", outcomes)}");
            return TweakResult.Ok("Windows suggestions and tips are back to how they were before Systema.");
        }
        catch (Exception ex)
        {
            Log.Error("Win11Cleanup", "RestoreConsumerContent failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    // ════════════════════════════════════════════════════════════════════════
    //  #4 — Web/Bing results in Start search
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>True when the Start-menu web/Bing results policy is in force.</summary>
    public bool IsWebSearchDisabled()
    {
        try
        {
            using var pol = Registry.CurrentUser.OpenSubKey(ExplorerPolicyKey);
            return pol?.GetValue("DisableSearchBoxSuggestions") is int v && v == 1;
        }
        catch (Exception ex)
        {
            Log.Warn("Win11Cleanup", $"IsWebSearchDisabled read failed: {ex.Message}");
            return false;
        }
    }

    public Task<TweakResult> DisableWebSearchAsync() => Task.Run(() =>
    {
        try
        {
            using (var pol = Registry.CurrentUser.CreateSubKey(ExplorerPolicyKey, writable: true))
            {
                if (pol == null) return TweakResult.Fail("Could not open Explorer policy key.");
                pol.SetValue("DisableSearchBoxSuggestions", 1, RegistryValueKind.DWord);
            }
            using (var search = Registry.CurrentUser.CreateSubKey(SearchKey, writable: true))
            {
                search?.SetValue("BingSearchEnabled", 0, RegistryValueKind.DWord);
                search?.SetValue("CortanaConsent",    0, RegistryValueKind.DWord);
            }

            Log.Info("Win11Cleanup", "Start-menu web/Bing search disabled");
            return TweakResult.Ok("Start search now returns local apps and files only — no Bing/web results. " +
                                  "Restart Explorer (or sign out) for it to take effect.");
        }
        catch (Exception ex)
        {
            Log.Error("Win11Cleanup", "DisableWebSearch failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    public Task<TweakResult> RestoreWebSearchAsync() => Task.Run(() =>
    {
        try
        {
            using (var pol = Registry.CurrentUser.OpenSubKey(ExplorerPolicyKey, writable: true))
            {
                if (pol != null)
                {
                    pol.DeleteValue("DisableSearchBoxSuggestions", throwOnMissingValue: false);
                    // Drop the policy key if it is now empty so GP doesn't treat it as managed.
                    if (pol.ValueCount == 0 && pol.SubKeyCount == 0)
                    {
                        try { Registry.CurrentUser.DeleteSubKey(ExplorerPolicyKey, throwOnMissingSubKey: false); }
                        catch (Exception ex) { Log.Warn("Win11Cleanup", $"Delete empty Explorer policy key failed: {ex.Message}"); }
                    }
                }
            }
            using (var search = Registry.CurrentUser.OpenSubKey(SearchKey, writable: true))
                search?.SetValue("BingSearchEnabled", 1, RegistryValueKind.DWord);

            Log.Info("Win11Cleanup", "Start-menu web/Bing search restored to default");
            return TweakResult.Ok("Start search web results restored to default.");
        }
        catch (Exception ex)
        {
            Log.Error("Win11Cleanup", "RestoreWebSearch failed", ex);
            return TweakResult.FromException(ex);
        }
    });
}
