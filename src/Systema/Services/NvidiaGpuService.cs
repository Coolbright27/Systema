// ════════════════════════════════════════════════════════════════════════════
// NvidiaGpuService.cs  ·  Read / detect / write / revert NVIDIA dGPU power settings
// ════════════════════════════════════════════════════════════════════════════
//
// Settings live under the display-adapter class key, same as Intel:
//   HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-...}\####
//
// SAFETY (mirrors IntelGpuService — this machine was Code-43 bricked by Intel writes):
//   • Only PHYSICALLY-PRESENT NVIDIA adapters are ever written to (resolved via
//     Win32_VideoController → Enum\<pnp>\Driver → class subkey). Ghost/leftover
//     instances from an image migration are never touched.
//   • Only the documented PowerMizer values below are written or deleted — nothing
//     that disables hardware (no MSI, no scheduling, no device-disable flags), so a
//     bad write can't Code-43 the driver; the worst case is "ignored / more power".
//   • Reset / RevertAll DELETE the managed values, restoring the driver default — a
//     full, clean self-heal.
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text.Json;
using Microsoft.Win32;
using Systema.Core;

namespace Systema.Services;

/// <summary>A single NVIDIA display adapter matched under the display-class key.</summary>
public sealed class NvidiaAdapter
{
    public string SubKey { get; init; } = "";
    public string FullPath { get; init; } = "";
    public string DriverDesc { get; init; } = "";
    /// <summary>True when this adapter maps to a device that is physically present.</summary>
    public bool IsActive { get; init; }
}

public class NvidiaGpuService
{
    private const string DisplayClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly LoggerService _log = LoggerService.Instance;

    private readonly RegistryKey _hive;
    public NvidiaGpuService(RegistryKey? hive = null) => _hive = hive ?? Registry.LocalMachine;

    // ── PowerMizer (the ONLY values this service reads / writes / deletes) ──
    // Together these select the GPU's power-management state. Absent = driver default
    // (Optimal / Adaptive — idles down to save power). Present = "Prefer maximum
    // performance" (stays clocked up). PerfLevelSrc 0x2222 = max for both power sources.
    public const string PerfLevelSrc      = "PerfLevelSrc";
    public const string PowerMizerEnable  = "PowerMizerEnable";
    public const string PowerMizerLevel   = "PowerMizerLevel";    // on battery
    public const string PowerMizerLevelAC = "PowerMizerLevelAC";  // on AC

    private const int PerfLevelSrcMax = 0x2222;   // prefer max performance, AC + battery

    public static readonly IReadOnlyList<string> ManagedValueNames = new[]
    {
        PerfLevelSrc, PowerMizerEnable, PowerMizerLevel, PowerMizerLevelAC
    };

    // ── Pure helpers ────────────────────────────────────────────────────────────

    public static bool IsNvidiaAdapter(string? driverDesc, string? providerName) =>
        Contains(driverDesc, "nvidia") || Contains(providerName, "nvidia");
    private static bool Contains(string? s, string token) =>
        !string.IsNullOrWhiteSpace(s) && s.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;

    public static int? ParseValue(object? raw) => raw switch
    {
        null      => null,
        int i     => i,
        uint u    => unchecked((int)u),
        long l    => (int)l,
        string s when int.TryParse(s.Trim(), out int sv) => sv,
        _         => null
    };

    // ── Detection ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Enumerates PHYSICALLY-PRESENT NVIDIA display-class adapters. Non-present (ghost)
    /// instances are dropped when presence is resolvable. The present adapter is first.
    /// </summary>
    public List<NvidiaAdapter> DetectNvidiaAdapters()
    {
        var result = new List<NvidiaAdapter>();
        var presentSubs = GetPresentAdapterSubKeys();
        string? firstPresent = presentSubs.Count > 0
            ? presentSubs.OrderBy(x => x, StringComparer.Ordinal).First() : null;
        try
        {
            using var classKey = _hive.OpenSubKey(DisplayClassPath, writable: false);
            if (classKey == null)
            {
                _log.Warn("NvidiaGpuService", $"Display-class key not found: {DisplayClassPath}");
                return result;
            }

            foreach (string sub in classKey.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                try
                {
                    using var adapterKey = classKey.OpenSubKey(sub, writable: false);
                    if (adapterKey == null) continue;

                    string driverDesc   = adapterKey.GetValue("DriverDesc")   as string ?? "";
                    string providerName = adapterKey.GetValue("ProviderName") as string ?? "";
                    if (!IsNvidiaAdapter(driverDesc, providerName)) continue;

                    // Drop NON-PRESENT (ghost) instances when presence is known.
                    if (presentSubs.Count > 0 && !presentSubs.Contains(sub))
                    {
                        _log.Info("NvidiaGpuService", $"Skipping non-present NVIDIA adapter {sub}: '{driverDesc}'");
                        continue;
                    }

                    bool isActive = presentSubs.Count > 0 && presentSubs.Contains(sub);
                    result.Add(new NvidiaAdapter
                    {
                        SubKey = sub,
                        FullPath = $@"{DisplayClassPath}\{sub}",
                        DriverDesc = driverDesc,
                        IsActive = isActive
                    });
                    _log.Info("NvidiaGpuService", $"NVIDIA adapter detected at {sub}: '{driverDesc}'{(isActive ? " [PRESENT]" : "")}");
                }
                catch (Exception ex)
                {
                    _log.Warn("NvidiaGpuService", $"Could not read adapter subkey '{sub}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error("NvidiaGpuService", "DetectNvidiaAdapters failed", ex);
        }

        result.Sort((a, b) => string.CompareOrdinal(a.SubKey, b.SubKey));
        if (firstPresent != null)
        {
            int idx = result.FindIndex(a => string.Equals(a.SubKey, firstPresent, StringComparison.OrdinalIgnoreCase));
            if (idx > 0)
            {
                var act = result[idx];
                result.RemoveAt(idx);
                result.Insert(0, act);
            }
        }

        if (result.Count == 0)
            _log.Info("NvidiaGpuService", "No NVIDIA display adapter found — NVIDIA panel will stay hidden.");
        return result;
    }

    /// <summary>The display-class subkeys of every physically-present NVIDIA GPU.</summary>
    public HashSet<string> GetPresentAdapterSubKeys()
    {
        var subs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_VideoController");
            foreach (ManagementObject mo in s.Get())
            {
                string name = mo["Name"]?.ToString() ?? "";
                string pnp  = mo["PNPDeviceID"]?.ToString() ?? "";
                if (name.IndexOf("nvidia", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (string.IsNullOrEmpty(pnp)) continue;

                using var dev = _hive.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{pnp}", writable: false);
                if (dev == null) continue;

                if (dev.GetValue("Driver") is string drv && drv.Length >= 4)
                {
                    int slash = drv.LastIndexOf('\\');
                    string sub = slash >= 0 ? drv[(slash + 1)..] : drv;
                    if (sub.Length == 4 && sub.All(char.IsDigit))
                    {
                        subs.Add(sub);
                        _log.Info("NvidiaGpuService", $"Present NVIDIA GPU '{name}' → adapter subkey {sub} (pnp {pnp})");
                    }
                }
            }
        }
        catch (Exception ex) { _log.Warn("NvidiaGpuService", $"GetPresentAdapterSubKeys failed: {ex.Message}"); }
        return subs;
    }

    /// <summary>Adapters writes apply to: the present one(s), or the primary as the safe fallback.</summary>
    public static IReadOnlyList<NvidiaAdapter> WriteTargets(IReadOnlyList<NvidiaAdapter> adapters)
    {
        if (adapters == null || adapters.Count == 0) return Array.Empty<NvidiaAdapter>();
        var active = adapters.Where(a => a.IsActive).ToList();
        if (active.Count > 0) return active;
        return new[] { adapters[0] };
    }

    // ── Read ────────────────────────────────────────────────────────────────────

    public string[] GetValueNames(string adapterFullPath)
    {
        try
        {
            using var key = _hive.OpenSubKey(adapterFullPath, writable: false);
            return key?.GetValueNames() ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            _log.Warn("NvidiaGpuService", $"GetValueNames failed for {adapterFullPath}: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    public int? ReadValue(string adapterFullPath, string valueName)
    {
        try
        {
            using var key = _hive.OpenSubKey(adapterFullPath, writable: false);
            return ParseValue(key?.GetValue(valueName));
        }
        catch (Exception ex)
        {
            _log.Warn("NvidiaGpuService", $"ReadValue {valueName} failed for {adapterFullPath}: {ex.Message}");
            return null;
        }
    }

    public Dictionary<string, int> ReadProfile(string adapterFullPath)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in ManagedValueNames)
            if (ReadValue(adapterFullPath, name) is int v) map[name] = v;
        return map;
    }

    /// <summary>True when "Prefer maximum performance" is currently in force (PerfLevelSrc = max).</summary>
    public bool IsMaxPerformance(string adapterFullPath) =>
        ReadValue(adapterFullPath, PerfLevelSrc) == PerfLevelSrcMax;

    // ── Write / Reset (present adapters only, managed values only) ────────────────

    public TweakResult WriteValue(IReadOnlyList<NvidiaAdapter> adapters, string valueName, int value)
    {
        if (!ManagedValueNames.Contains(valueName))
            return TweakResult.Fail($"Refused to write unmanaged value '{valueName}'.");

        var targets = WriteTargets(adapters);
        if (targets.Count == 0) return TweakResult.Fail("No NVIDIA adapter to write to.");

        int written = 0;
        foreach (var a in targets)
        {
            try
            {
                using var key = _hive.OpenSubKey(a.FullPath, writable: true);
                if (key == null) { _log.Warn("NvidiaGpuService", $"Adapter key not writable: {a.FullPath}"); continue; }
                key.SetValue(valueName, value, RegistryValueKind.DWord);
                written++;
                _log.Info("NvidiaGpuService", $"Set {valueName}={value} on adapter {a.SubKey} ('{a.DriverDesc}')");
            }
            catch (Exception ex)
            {
                _log.Error("NvidiaGpuService", $"WriteValue {valueName} on {a.SubKey} failed", ex);
            }
        }
        return written > 0
            ? TweakResult.Ok($"{valueName} applied to {written} NVIDIA GPU(s).")
            : TweakResult.Fail($"Could not write {valueName} to any NVIDIA GPU.");
    }

    public TweakResult ResetValue(IReadOnlyList<NvidiaAdapter> adapters, string valueName)
    {
        if (!ManagedValueNames.Contains(valueName))
            return TweakResult.Fail($"Refused to delete unmanaged value '{valueName}'.");

        var targets = WriteTargets(adapters);
        if (targets.Count == 0) return TweakResult.Fail("No NVIDIA adapter to reset.");

        int cleared = 0;
        foreach (var a in targets)
        {
            try
            {
                using var key = _hive.OpenSubKey(a.FullPath, writable: true);
                if (key == null) continue;
                key.DeleteValue(valueName, throwOnMissingValue: false);
                cleared++;
            }
            catch (Exception ex)
            {
                _log.Error("NvidiaGpuService", $"ResetValue {valueName} on {a.SubKey} failed", ex);
            }
        }
        return cleared > 0 ? TweakResult.Ok($"{valueName} reset to driver default.") : TweakResult.Fail($"Could not reset {valueName}.");
    }

    /// <summary>
    /// GPU power management. on = idle power saving (driver default — deletes the override).
    /// off = "Prefer maximum performance" — writes PerfLevelSrc + PowerMizer for BOTH AC and
    /// battery (the safe reinforcement, like Intel's RC6 + RC6_DC pair). Fully reversible.
    /// </summary>
    public TweakResult SetPowerSaving(IReadOnlyList<NvidiaAdapter> adapters, bool on)
    {
        if (on) return RevertAll(adapters);   // back to driver default (adaptive — saves power)

        // Prefer maximum performance — write AC + battery together.
        WriteValue(adapters, PowerMizerEnable, 1);
        WriteValue(adapters, PowerMizerLevel, 1);
        WriteValue(adapters, PowerMizerLevelAC, 1);
        var r = WriteValue(adapters, PerfLevelSrc, PerfLevelSrcMax);
        return r.Success
            ? TweakResult.Ok("GPU set to prefer maximum performance (idle power saving off).")
            : r;
    }

    // NOTE: "Power management mode" (the dropdown in the NVIDIA app's global settings) is NOT
    // here. It is a driver PROFILE setting — PREFERRED_PSTATE, written through NVAPI DRS in
    // NvapiService — and it applies immediately with no restart. The PowerMizer values above are
    // a separate, older registry mechanism that needs a reboot. Don't add a second power-mode
    // control here; they would fight.

    // ── NVENC DLL control (video encoding redirect) ────────────────────────────
    //
    // The NVIDIA encoder is exposed to applications through two DLLs:
    //   System32\nvEncodeAPI64.dll   (64-bit apps: Discord, OBS, etc.)
    //   SysWOW64\nvEncodeAPI.dll     (32-bit apps)
    //
    // Renaming them to .off makes LoadLibrary fail, so apps fall back to the
    // next available encoder (Intel Quick Sync, AMD AMF, or software). This is
    // the same technique the user's StopNvidiaEncoding.bat uses. Reversible by
    // renaming back. Driver updates restore the originals automatically, next to
    // the .off copies, which are then the older driver's files: what to do with
    // each file in each direction is Core/NvencDllRules.cs.
    //
    // Off works in layers (the user, 2026-12-06: "fix it so windows encoders cant use nvidia
    // either when its off and add layers"):
    //   1. The encoder files renamed: apps that use NVIDIA's encoder directly (OBS, ffmpeg tools).
    //   2. NVIDIA's entries taken out of Windows' own video encoder lists (Media Foundation), which
    //      load NVIDIA's encoder from the driver's folder, not System32: screen sharing, calls and
    //      recording in Discord, browsers, Game Bar (Core/NvencWindowsEncoderRules.cs). Saved
    //      exactly first, put back when it's turned on. NVIDIA's files and registration stay.
    //   3. Both put back at every start if a driver update brought either back (ReEnforceNvenc).
    // Then it's read back, and apps that loaded NVIDIA's encoder before it went off are named, so
    // they can be restarted (they keep what they loaded until then).

    private static readonly string NvEnc64     = Path.Combine(Environment.SystemDirectory, "nvEncodeAPI64.dll");
    private static readonly string NvEnc64Off  = NvEnc64 + ".off";
    private static readonly string NvEnc32     = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "nvEncodeAPI.dll");
    private static readonly string NvEnc32Off  = NvEnc32 + ".off";

    /// <summary>Each encoder file and its renamed name: 64-bit first, then 32-bit.</summary>
    private static readonly (string Active, string Off)[] EncoderFiles = { (NvEnc64, NvEnc64Off), (NvEnc32, NvEnc32Off) };

    /// <summary>True when NVENC DLLs exist in either active or disabled state.</summary>
    public static bool IsNvencPresent() =>
        File.Exists(NvEnc64) || File.Exists(NvEnc64Off);

    /// <summary>
    /// True when NVIDIA's encoder can still be reached: an encoder file in its normal place, or one
    /// of NVIDIA's encoders in Windows' video encoder lists. Off means every layer holds.
    /// </summary>
    public static bool IsNvencEnabled() =>
        File.Exists(NvEnc64) || File.Exists(NvEnc32) || NvidiaWindowsEncodersListed();

    /// <summary>
    /// True when the system has a non-NVIDIA display adapter that could handle encoding
    /// (Intel iGPU with Quick Sync, AMD APU with AMF, etc.).
    /// </summary>
    public static bool HasNonNvidiaGpu()
    {
        try
        {
            using var s = new ManagementObjectSearcher(
                "SELECT Name FROM Win32_VideoController");
            foreach (ManagementObject mo in s.Get())
            {
                string name = mo["Name"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (name.IndexOf("nvidia", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (name.IndexOf("Microsoft Basic", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (name.IndexOf("Microsoft Remote", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Warn("NvidiaGpuService", $"HasNonNvidiaGpu check failed: {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// Disable NVENC, in layers (see the section header): the encoder files renamed, then NVIDIA's
    /// entries taken out of Windows' video encoder lists, then read back. Apps fall back to the
    /// iGPU encoder.
    /// </summary>
    public static TweakResult DisableNvenc()
    {
        // Layer 1: the encoder files (Core/NvencDllRules.cs).
        var r = ApplyNvenc(turningOff: true, out int done);
        if (!r.Success) return r;

        // Layer 2: Windows' own video encoders (Core/NvencWindowsEncoderRules.cs).
        int taken = HideNvidiaWindowsEncoders(out string problem);

        // Read back: off means nothing of NVIDIA's encoder can be reached any more.
        bool held = !IsNvencEnabled();
        _log.Info("NvidiaGpuService",
            $"NVENC off: {done} encoder file(s) renamed, {taken} Windows encoder entr(ies) taken out; {(held ? "nothing left to reach it" : "STILL REACHABLE")}");
        if (!held)
            return TweakResult.Ok(
                "NVIDIA encoding is off for apps that use it directly, but Windows' own encoders can still use it" +
                (problem.Length > 0 ? $" ({problem})" : "") + ". Systema tries again when it next starts.");
        if (done == 0 && taken == 0) return TweakResult.Ok("NVIDIA encoding was already off.");
        return TweakResult.Ok("NVIDIA video encoding is off. Apps will use your other GPU to encode.");
    }

    /// <summary>
    /// Re-enable NVENC by restoring the encoder DLLs to their original names.
    /// <para>
    /// When a driver update has already put a fresh encoder DLL back next to Systema's renamed
    /// copy, the fresh one matches the installed driver and the .off copy is the OLD one. That
    /// stale copy is deleted instead of moved back: moving it used to overwrite the new driver's
    /// DLL with the old version (Core/NvencDllRules.cs).
    /// </para>
    /// </summary>
    public static TweakResult EnableNvenc()
    {
        var r = ApplyNvenc(turningOff: false, out int done);
        if (!r.Success) return r;
        int back = ShowNvidiaWindowsEncoders();   // layer 2 back as it was; never throws
        if (done == 0 && back == 0) return TweakResult.Ok("NVIDIA encoding was already on.");
        _log.Info("NvidiaGpuService", $"NVENC re-enabled ({done} DLL(s) restored or tidied, {back} Windows encoder entr(ies) put back).");
        return TweakResult.Ok("NVIDIA video encoding is back on.");
    }

    // ── Layer 2: Windows' own video encoders (Core/NvencWindowsEncoderRules.cs) ──

    /// <summary>Windows' video encoder lists: for 64-bit apps, then 32-bit apps.</summary>
    private static readonly (string View, string Root)[] EncoderLists =
    {
        ("64", @"SOFTWARE\Classes"),
        ("32", @"SOFTWARE\Classes\WOW6432Node"),
    };

    private static string CategoryPath(string root) =>
        $@"{root}\MediaFoundation\Transforms\Categories\{NvencWindowsEncoderRules.VideoEncoderCategory}";

    /// <summary>One value of a list entry, kept exactly (kind and data) so it goes back as it was.</summary>
    internal sealed record SavedValue(string Name, string Kind, string Data);

    /// <summary>A list entry Systema took out (SettingsService.NvencWindowsEncodersRemoved).</summary>
    internal sealed record RemovedEncoder(string View, string Id, string Name, List<SavedValue> Values);

    /// <summary>An entry in one of Windows' video encoder lists, and whether it's NVIDIA's.</summary>
    internal sealed record ListedEncoder(string View, string Root, string Id, string Name, string FileName, WindowsEncoderDecision Decision);

    /// <summary>Every entry in both lists. Registry reads only; never throws.</summary>
    internal static List<ListedEncoder> ReadWindowsEncoders()
    {
        var all = new List<ListedEncoder>();
        foreach (var (view, root) in EncoderLists)
        {
            try
            {
                using var list = Registry.LocalMachine.OpenSubKey(CategoryPath(root));
                if (list == null) continue;
                foreach (string entry in list.GetSubKeyNames())
                {
                    string id = entry.Trim('{', '}');
                    string name = "", file = "";
                    int flags = 0;
                    try
                    {
                        using (var t = Registry.LocalMachine.OpenSubKey($@"{root}\MediaFoundation\Transforms\{id}"))
                        {
                            name  = t?.GetValue("") as string ?? "";
                            flags = t?.GetValue("MFTFlags") is int f ? f : 0;
                        }
                        file = Path.GetFileName(EncoderFilePath(root, id));
                    }
                    catch { /* an unreadable entry reads as nobody's: left alone */ }
                    var d = NvencWindowsEncoderRules.Decide(new WindowsEncoderFacts(
                        (flags & NvencWindowsEncoderRules.HardwareFlag) != 0, name, file));
                    all.Add(new ListedEncoder(view, root, entry, name, file, d));
                }
            }
            catch (Exception ex) { _log.Warn("NvidiaGpuService", $"Reading Windows' {view}-bit video encoder list failed: {ex.Message}"); }
        }
        return all;
    }

    /// <summary>The file Windows loads for an encoder (its COM registration), or "".</summary>
    private static string EncoderFilePath(string root, string id)
    {
        using var c = Registry.LocalMachine.OpenSubKey($@"{root}\CLSID\{{{id.Trim('{', '}')}}}\InProcServer32");
        return Environment.ExpandEnvironmentVariables(c?.GetValue("") as string ?? "");
    }

    /// <summary>True while any of NVIDIA's encoders is in one of Windows' video encoder lists.</summary>
    public static bool NvidiaWindowsEncodersListed() => ReadWindowsEncoders().Any(e => e.Decision.Nvidias);

    /// <summary>
    /// Layer 2: takes NVIDIA's entries out of Windows' video encoder lists. Each is saved exactly
    /// BEFORE it's removed, so even a crash in between can't lose one. Only the list entry goes:
    /// NVIDIA's files and registration are never touched. Returns how many it took out;
    /// <paramref name="problem"/> says why one couldn't be ("" when none).
    /// </summary>
    private static int HideNvidiaWindowsEncoders(out string problem)
    {
        problem = "";
        var saved = ReadRemovedList();
        int taken = 0;
        foreach (var e in ReadWindowsEncoders().Where(e => e.Decision.Nvidias))
        {
            string entry = $@"{CategoryPath(e.Root)}\{e.Id}";
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(entry))
                {
                    if (key == null) continue;
                    var values = key.GetValueNames().Select(n => SaveValue(key, n)).ToList();
                    saved.RemoveAll(r => r.View == e.View && string.Equals(r.Id, e.Id, StringComparison.OrdinalIgnoreCase));
                    saved.Add(new RemovedEncoder(e.View, e.Id, e.Name, values));
                }
                SaveRemovedList(saved);                                                    // saved first...
                Registry.LocalMachine.DeleteSubKey(entry, throwOnMissingSubKey: false);    // ...then taken out
                taken++;
                _log.Info("NvidiaGpuService", $"Took \"{e.Name}\" out of Windows' {e.View}-bit video encoder list ({e.Decision.Rule})");
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                _log.Warn("NvidiaGpuService", $"Taking \"{e.Name}\" out of Windows' {e.View}-bit video encoder list failed: {ex.Message}");
            }
        }
        return taken;
    }

    /// <summary>
    /// Puts back exactly the entries Systema took out (Core/NvencWindowsEncoderRules.cs). Never
    /// throws: one that can't be put back stays saved and is tried again next time. Returns how many.
    /// </summary>
    private static int ShowNvidiaWindowsEncoders()
    {
        var saved = ReadRemovedList();
        if (saved.Count == 0) return 0;
        var keep = new List<RemovedEncoder>();
        int back = 0;
        foreach (var r in saved)
        {
            string? root = EncoderLists.Where(l => l.View == r.View).Select(l => l.Root).FirstOrDefault();
            if (root == null) continue;
            try
            {
                string entry = $@"{CategoryPath(root)}\{r.Id}";
                bool listed, registered;
                using (var k = Registry.LocalMachine.OpenSubKey(entry)) listed = k != null;
                using (var t = Registry.LocalMachine.OpenSubKey($@"{root}\MediaFoundation\Transforms\{r.Id.Trim('{', '}')}")) registered = t != null;
                string file = EncoderFilePath(root, r.Id);

                var d = NvencWindowsEncoderRules.DecidePutBack(new PutBackFacts(listed, registered, file.Length > 0 && File.Exists(file)));
                if (d.Action == PutBackAction.PutBack)
                {
                    using var key = Registry.LocalMachine.CreateSubKey(entry, writable: true);
                    foreach (var v in r.Values) PutValue(key, v);
                    back++;
                }
                _log.Info("NvidiaGpuService", $"\"{r.Name}\" in Windows' {r.View}-bit video encoder list: {d.Rule}");
            }
            catch (Exception ex)
            {
                keep.Add(r);
                _log.Warn("NvidiaGpuService", $"Putting \"{r.Name}\" back in Windows' {r.View}-bit video encoder list failed: {ex.Message}");
            }
        }
        SaveRemovedList(keep);
        return back;
    }

    private static SavedValue SaveValue(RegistryKey key, string name)
    {
        var kind = key.GetValueKind(name);
        object? data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        string text = data switch
        {
            byte[] bytes   => Convert.ToBase64String(bytes),
            string[] lines => string.Join("\0", lines),
            null           => "",
            _              => Convert.ToString(data, CultureInfo.InvariantCulture) ?? "",
        };
        return new SavedValue(name, kind.ToString(), text);
    }

    private static void PutValue(RegistryKey key, SavedValue v)
    {
        var kind = Enum.TryParse(v.Kind, out RegistryValueKind k) ? k : RegistryValueKind.String;
        object data = kind switch
        {
            RegistryValueKind.Binary      => Convert.FromBase64String(v.Data),
            RegistryValueKind.MultiString => v.Data.Split('\0'),
            RegistryValueKind.DWord       => int.Parse(v.Data, CultureInfo.InvariantCulture),
            RegistryValueKind.QWord       => long.Parse(v.Data, CultureInfo.InvariantCulture),
            _                             => v.Data,
        };
        key.SetValue(v.Name, data, kind == RegistryValueKind.Unknown || kind == RegistryValueKind.None ? RegistryValueKind.String : kind);
    }

    /// <summary>SettingsService.NvencWindowsEncodersRemoved as a list; anything unreadable reads as empty. Pure.</summary>
    internal static List<RemovedEncoder> ParseRemovedList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<RemovedEncoder>();
        try
        {
            return (JsonSerializer.Deserialize<List<RemovedEncoder>>(json) ?? new())
                .Where(r => !string.IsNullOrEmpty(r?.Id) && !string.IsNullOrEmpty(r?.View))
                .Select(r => r with { Values = r.Values ?? new List<SavedValue>() })
                .ToList();
        }
        catch { return new List<RemovedEncoder>(); }
    }

    internal static string FormatRemovedList(IReadOnlyCollection<RemovedEncoder> list) =>
        list.Count == 0 ? "" : JsonSerializer.Serialize(list);

    private static List<RemovedEncoder> ReadRemovedList()
    {
        try { return ParseRemovedList(new SettingsService().NvencWindowsEncodersRemoved); }
        catch { return new List<RemovedEncoder>(); }
    }

    private static void SaveRemovedList(IReadOnlyCollection<RemovedEncoder> list) =>
        new SettingsService().NvencWindowsEncodersRemoved = FormatRemovedList(list);

    /// <summary>
    /// Running apps that have NVIDIA's encoder loaded (a file starting "nvEnc"). Ones that loaded it
    /// before encoding was turned off keep it until they restart. Friendly names where Windows has
    /// them ("Microsoft Edge", "Discord"). Takes a second or two: call it off the UI thread.
    /// </summary>
    public static List<string> AppsHoldingNvidiaEncoder()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    bool holds = false;
                    foreach (ProcessModule m in p.Modules)
                        if (m.ModuleName.StartsWith("nvEnc", StringComparison.OrdinalIgnoreCase)) { holds = true; break; }
                    if (!holds) continue;
                    string friendly = "";
                    try { friendly = p.MainModule?.FileVersionInfo.FileDescription?.Trim() ?? ""; } catch { }
                    names.Add(friendly.Length > 0 ? friendly : p.ProcessName);
                }
                catch { /* protected or exiting processes can't be read */ }
            }
        }
        return names.ToList();
    }

    /// <summary>
    /// Each encoder file, as Core/NvencDllRules.cs decides. Stops at the first failure and returns
    /// it; <paramref name="done"/> counts the files acted on.
    /// </summary>
    private static TweakResult ApplyNvenc(bool turningOff, out int done)
    {
        done = 0;
        foreach (var (active, off) in EncoderFiles)
        {
            var d = NvencDllRules.Decide(new NvencDllFacts(turningOff, File.Exists(active), File.Exists(off)));
            TweakResult r = d.Action switch
            {
                NvencDllAction.RenameToOff            => RenameDll(active, off),
                NvencDllAction.ClearOldCopyThenRename => ClearOldCopyThenRename(active, off),
                NvencDllAction.RenameBack             => RenameDll(off, active),
                NvencDllAction.RemoveOldCopy          => DeleteStaleDll(off),
                _                                     => TweakResult.Ok(""),
            };
            if (!r.Success) return r;
            if (d.Action == NvencDllAction.Nothing) continue;
            done++;
            _log.Info("NvidiaGpuService", $"{Path.GetFileName(active)}: {d.Rule}");
        }
        return TweakResult.Ok("");
    }

    /// <summary>
    /// Turning off with an older renamed copy in the way (a driver update put a fresh file back):
    /// the old copy goes first, then the fresh file is renamed in its place.
    /// </summary>
    private static TweakResult ClearOldCopyThenRename(string active, string off)
    {
        var cleared = DeleteStaleDll(off);
        return cleared.Success ? RenameDll(active, off) : cleared;
    }

    /// <summary>
    /// Deletes a renamed encoder DLL that a driver update has already replaced. It can be owned by
    /// TrustedInstaller with no access for administrators, so ownership is taken first, exactly as
    /// for a rename.
    /// </summary>
    private static TweakResult DeleteStaleDll(string path)
    {
        try
        {
            RunCmd("takeown", $"/f \"{path}\"");
            RunCmd("icacls", $"\"{path}\" /grant *S-1-5-32-544:F");
            File.SetAttributes(path, FileAttributes.Normal);   // a read-only flag would refuse the delete too
            File.Delete(path);
            _log.Info("NvidiaGpuService", $"Removed stale {Path.GetFileName(path)}: the driver already has a newer encoder DLL in place.");
            return TweakResult.Ok($"Removed {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            _log.Warn("NvidiaGpuService", $"Removing stale {path} failed: {ex.Message}");
            return TweakResult.Fail($"Could not remove the old {Path.GetFileName(path)} left by an earlier driver: {ex.Message}");
        }
    }

    private static TweakResult RenameDll(string from, string to)
    {
        try
        {
            // The DLLs are owned by TrustedInstaller. Take ownership and grant admin
            // full control before renaming, same as the user's batch script does.
            // Anything already at the new name was dealt with first (Core/NvencDllRules.cs).
            RunCmd("takeown", $"/f \"{from}\"");
            RunCmd("icacls", $"\"{from}\" /grant *S-1-5-32-544:F");

            File.Move(from, to);
            return TweakResult.Ok($"Renamed {Path.GetFileName(from)}");
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            _log.Warn("NvidiaGpuService", $"NVENC DLL in use: {from} — {ex.Message}");
            return TweakResult.Fail(
                "An app is using the NVIDIA encoder right now. Close apps that record or stream " +
                "(Discord, OBS, ShadowPlay, etc.) and try again.");
        }
        catch (Exception ex)
        {
            _log.Error("NvidiaGpuService", $"RenameDll {from} failed", ex);
            return TweakResult.Fail($"Could not rename {Path.GetFileName(from)}: {ex.Message}");
        }
    }

    private static void RunCmd(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        });
        p?.WaitForExit(5000);
    }

    public TweakResult RevertAll(IReadOnlyList<NvidiaAdapter> adapters)
    {
        var targets = WriteTargets(adapters);
        if (targets.Count == 0) return TweakResult.Fail("No NVIDIA adapter to revert.");

        int cleared = 0;
        foreach (var a in targets)
        {
            try
            {
                using var key = _hive.OpenSubKey(a.FullPath, writable: true);
                if (key == null) continue;
                foreach (string name in ManagedValueNames) key.DeleteValue(name, throwOnMissingValue: false);
                cleared++;
                _log.Info("NvidiaGpuService", $"Reverted all NVIDIA power settings on adapter {a.SubKey}.");
            }
            catch (Exception ex)
            {
                _log.Error("NvidiaGpuService", $"RevertAll on {a.SubKey} failed", ex);
            }
        }
        return cleared > 0
            ? TweakResult.Ok("All NVIDIA settings reverted to driver defaults.")
            : TweakResult.Fail("Could not revert NVIDIA settings.");
    }
}
