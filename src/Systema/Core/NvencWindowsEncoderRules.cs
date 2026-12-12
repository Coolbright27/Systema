// ════════════════════════════════════════════════════════════════════════════
// NvencWindowsEncoderRules.cs  ·  "NVIDIA encoding" off, layer 2: Windows' own video encoders
// ════════════════════════════════════════════════════════════════════════════
//
// Renaming the encoder files in System32 (layer 1, Core/NvencDllRules.cs) stops apps that use
// NVIDIA's encoder directly (OBS, ffmpeg tools). But Windows has its own video encoders (Media
// Foundation), and NVIDIA registers H.264 and HEVC ones there (and AV1 on cards that have it),
// loaded straight from the driver's folder, which has its own copy of the encoder. Read on the dev
// PC, 2026-12-06: Discord, Edge and the Claude app all had "NVIDIA H.264 Encoder MFT"
// (nvEncMFTH264x.dll) loaded, Edge from 40 minutes AFTER encoding was turned off. The user: "just
// fix it so windows encoders cant use nvidia either when its off and add layers".
//
// So while it's off, NVIDIA's entries are taken out of Windows' video encoder lists (64-bit and
// 32-bit), and apps asking Windows for a hardware encoder get Intel's (or AMD's) instead, which sit
// in the same lists. Only the list entries go: NVIDIA's files and their registration stay as they
// are, and each entry is saved exactly before it's removed, so turning encoding on puts it back.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (NvencToggleTests). Services/NvidiaGpuService.cs reads the lists and does the registry work.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>One entry in Windows' video encoder list.</summary>
internal readonly record struct WindowsEncoderFacts(
    /// <summary>Registered as a hardware encoder (MFTFlags has MFT_ENUM_FLAG_HARDWARE).</summary>
    bool Hardware,
    /// <summary>Its name, e.g. "NVIDIA H.264 Encoder MFT".</summary>
    string Name,
    /// <summary>The file Windows loads for it, e.g. "nvEncMFTH264x.dll".</summary>
    string FileName);

internal readonly record struct WindowsEncoderDecision(bool Nvidias, string Rule);

/// <summary>An entry Systema took out of a list, when turning encoding back on.</summary>
internal readonly record struct PutBackFacts(
    /// <summary>The entry is already back in the list (a driver update put it back).</summary>
    bool AlreadyListed,
    /// <summary>Windows still has the encoder's registration (the driver that provides it is installed).</summary>
    bool EncoderStillRegistered,
    /// <summary>The encoder's file is still there.</summary>
    bool FileStillThere);

internal enum PutBackAction { PutBack, AlreadyBack, DriverGone }

internal readonly record struct PutBackDecision(PutBackAction Action, string Rule);

internal static class NvencWindowsEncoderRules
{
    /// <summary>Media Foundation's video encoder category (MFT_CATEGORY_VIDEO_ENCODER).</summary>
    internal const string VideoEncoderCategory = "f79eac7d-e545-4387-bdee-d647d7bde42a";

    /// <summary>MFT_ENUM_FLAG_HARDWARE, in an encoder's MFTFlags.</summary>
    internal const int HardwareFlag = 0x4;

    // ── Which entries are NVIDIA's ───────────────────────────────────────────

    private sealed record Rule(string Name, Func<WindowsEncoderFacts, bool> Applies, bool Nvidias);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Not a hardware encoder           → not NVIDIA's (Microsoft's software encoders always stay)
    ///   2. NVIDIA's encoder file            → NVIDIA's (nvEncMFT*.dll: H.264, HEVC, AV1)
    ///   3. Named as NVIDIA's                → NVIDIA's (a renamed file in a future driver)
    ///   4. Another maker's hardware encoder → not NVIDIA's (Intel Quick Sync, AMD, ...: these are what
    ///                                         apps use instead)
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Not a hardware encoder",           f => !f.Hardware,                                                                   false),
        new("NVIDIA's encoder file",            f => (f.FileName ?? "").StartsWith("nvEncMFT", StringComparison.OrdinalIgnoreCase), true),
        new("Named as NVIDIA's",                f => (f.Name ?? "").StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase),        true),
        new("Another maker's hardware encoder", _ => true,                                                                          false),
    };

    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static WindowsEncoderDecision Decide(WindowsEncoderFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Nvidias, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }

    // ── Putting an entry back ────────────────────────────────────────────────

    private sealed record PutBackRule(string Name, Func<PutBackFacts, bool> Applies, PutBackAction Action);

    /// <summary>
    /// FIRST MATCH WINS, for each entry Systema took out:
    ///   1. Already back in the list        → nothing to do (a driver update put it back)
    ///   2. The driver no longer provides it → don't list it (it would point Windows at nothing)
    ///   3. Otherwise                        → put it back exactly as it was
    /// </summary>
    private static readonly PutBackRule[] PutBackRules =
    {
        new("Already back in the list",         f => f.AlreadyListed,                                  PutBackAction.AlreadyBack),
        new("The driver no longer provides it", f => !f.EncoderStillRegistered || !f.FileStillThere,  PutBackAction.DriverGone),
        new("Put it back as it was",            _ => true,                                             PutBackAction.PutBack),
    };

    public static IEnumerable<string> PutBackRuleNames => PutBackRules.Select(r => r.Name);

    public static PutBackDecision DecidePutBack(PutBackFacts f)
    {
        foreach (var rule in PutBackRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(PutBackAction.AlreadyBack, "");   // unreachable
    }

    // ── The note naming apps to restart ──────────────────────────────────────

    /// <summary>
    /// Apps that loaded NVIDIA's encoder before it was turned off keep it until they restart. Pure.
    /// </summary>
    internal static string RestartNote(IReadOnlyList<string> apps) => apps.Count switch
    {
        0 => "",
        1 => $"Restart {apps[0]} so it switches too: it loaded NVIDIA's encoder before it was turned off.",
        2 => $"Restart {apps[0]} and {apps[1]} so they switch too: they loaded NVIDIA's encoder before it was turned off.",
        _ => $"Restart {string.Join(", ", apps.Take(apps.Count - 1))} and {apps[^1]} so they switch too: they loaded NVIDIA's encoder before it was turned off.",
    };
}
