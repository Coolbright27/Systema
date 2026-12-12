// ════════════════════════════════════════════════════════════════════════════
// NvidiaDriverRulesTests.cs
//
// 2026-12-10: Systema was the only thing holding the dev laptop's NVIDIA T1200 awake (74 MB on it
// with no window open). It asked the driver about 7 times at every start, every minute all day (the
// laptop power-mode check), on every battery-level notification, every 1 to 5 seconds while the
// NVIDIA page was open and every 30 seconds while Home was open; and NVIDIA's library, bound with
// DllImport, stayed loaded in Systema for good. The user closed Systema and the GPU slept: "in a rule
// based way make it call nvidia less and only if needed remember everything should be rule based not
// constantly checking the driver that's not efficent".
//
// RELATED FILES
//   Core/NvidiaDriverRules.cs        — when Systema talks to the driver at all
//   Services/NvidiaDriverState.cs    — what it remembers, and the settings-file facts
//   Services/NvapiService.cs         — one session per conversation, library released after
// ════════════════════════════════════════════════════════════════════════════

using System.IO;
using System.Text.RegularExpressions;
using Systema.Core;

namespace Systema.Tests;

public class NvidiaDriverRulesTests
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

    // ── 1. Reading the driver again ─────────────────────────────────────────

    [Fact]
    public void ReadRules_AreInThisOrder() =>
        Assert.Equal(new[] { "You asked Systema to look again", "Nothing read from this driver yet", "A different NVIDIA driver is installed",
                             "Only Systema's own write since", "NVIDIA's settings changed since Systema last read them", "Nothing changed" },
                     NvidiaDriverRules.ReadRuleNames);

    [Theory]
    [InlineData(false, false, false, false, false, "UseWhatsKnown")]   // the usual case: no driver call
    [InlineData(true,  false, false, false, false, "Read")]            // Re-detect
    [InlineData(false, true,  false, false, false, "Read")]            // first run, or after Reset
    [InlineData(false, false, true,  false, false, "Read")]            // a driver update
    [InlineData(false, false, false, true,  true,  "AdoptOwnWrite")]   // Systema's own write: no read
    [InlineData(false, false, false, true,  false, "Read")]            // the NVIDIA app changed something
    [InlineData(false, false, true,  true,  true,  "Read")]            // a new driver outranks an own write
    public void ReadRules_Decide(bool asked, bool nothing, bool driver, bool settings, bool ownWrite, string action) =>
        Assert.Equal(action, NvidiaDriverRules.DecideRead(new NvidiaReadFacts(asked, nothing, driver, settings, ownWrite)).Action.ToString());

    // ── 2. NVIDIA's settings files changed ──────────────────────────────────

    [Theory]
    [InlineData(false, false, "Nothing")]
    [InlineData(false, true,  "Nothing")]
    [InlineData(true,  true,  "AdoptOwnWrite")]            // never reacts to its own write
    [InlineData(true,  false, "SomeoneElseChangedThem")]
    public void SettingsChangeRules_Decide(bool changed, bool ownWrite, string action) =>
        Assert.Equal(action, NvidiaDriverRules.DecideSettingsChange(new SettingsChangeFacts(changed, ownWrite)).Action.ToString());

    [Fact]
    public void SettingsChangeRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Nothing changed after all", "Only Systema's own write", "Someone else changed them" },
                     NvidiaDriverRules.SettingsChangeRuleNames);

    // ── 3. A laptop's saved power mode ──────────────────────────────────────

    [Fact]
    public void KeepRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Not a laptop", "Only the battery level changed", "No saved mode for this power source",
                             "What Systema knows is out of date", "The driver already holds the saved mode", "Put the saved mode back" },
                     NvidiaDriverRules.KeepRuleNames);

    [Theory]
    [InlineData(false, "PowerSourceChanged",    true,  true,  false, "Nothing")]            // desktops: set once from the page
    [InlineData(true,  "BatteryLevelOnly",      true,  false, false, "Nothing")]            // battery % changes never call the driver
    [InlineData(true,  "PowerSourceChanged",    false, true,  false, "Nothing")]            // a source never chosen is left alone
    [InlineData(true,  "NvidiaSettingsChanged", true,  false, false, "ReadThenDecide")]     // read once, then decide
    [InlineData(true,  "Startup",               true,  false, true,  "ReadThenDecide")]
    [InlineData(true,  "PowerSourceChanged",    true,  true,  true,  "Nothing")]            // same mode on both sources: no call
    [InlineData(true,  "Startup",               true,  true,  true,  "Nothing")]            // the usual start: no call
    [InlineData(true,  "PowerSourceChanged",    true,  true,  false, "PutSavedModeBack")]   // one write
    public void KeepRules_Decide(bool laptop, string trigger, bool saved, bool current, bool matches, string action) =>
        Assert.Equal(action, NvidiaDriverRules.DecideKeep(new PowerModeKeepFacts(
            laptop, Enum.Parse<PowerModeTrigger>(trigger), saved, current, matches)).Action.ToString());

    // ── Nothing asks the driver on a timer or on every refresh ──────────────

    [Fact]
    public void NoPageAsksTheDriverDirectly_WhatsKnownIsUsedInstead()
    {
        string nvVm = Src("ViewModels", "NvidiaGpuViewModel.cs");
        string dash = Src("ViewModels", "DashboardViewModel.cs");

        // Reads go through NvidiaDriverState (and its read rules); only writes call NVAPI directly.
        foreach (string read in new[] { "_nvapi.GetMaxFrameRate(", "_nvapi.IsAvailable(", "_nvapi.GetPowerMode(",
                                        "_nvapi.GetGpuArchitecture(", "_nvapi.GetDriverVersion(" })
        {
            Assert.DoesNotContain(read, nvVm);
            Assert.DoesNotContain(read, dash);
        }

        // The NVIDIA page's every-tick refresh reads the driver only through the rules, off the UI thread.
        string refresh = Body(nvVm, "public async Task RefreshAsync()");
        Assert.Contains("await RefreshFromDriverAsync();", refresh);
        Assert.Contains("await Task.Run(() => NvidiaDriverState.Get(userAsked));", Body(nvVm, "private async Task RefreshFromDriverAsync("));

        // Loading the page uses what's known: no driver call on the UI thread.
        Assert.Contains("NvidiaDriverState.Peek().Known", Body(nvVm, "private void LoadPowerModes()"));
        Assert.Contains("NvidiaDriverState.Peek().Known", Body(nvVm, "private void LoadFpsCap()"));
    }

    [Fact]
    public void EveryConversationIsOneSession_AndTheLibraryIsReleasedAfter()
    {
        string nv = Src("Services", "NvapiService.cs");

        // No DllImport of NVIDIA's library: it would stay loaded in Systema for good.
        Assert.DoesNotMatch(new Regex(@"DllImport\(""nvapi64\.dll"""), nv);

        string session = Body(nv, "private static T Session<T>(");
        int load = session.IndexOf("NativeLibrary.TryLoad(\"nvapi64.dll\"", StringComparison.Ordinal);
        int init = session.IndexOf("Fn<Init_t>(ID_Init)()", StringComparison.Ordinal);
        int unload = session.IndexOf("Fn<Unload_t>(ID_Unload)()", StringComparison.Ordinal);
        int free = session.IndexOf("NativeLibrary.Free(library);", StringComparison.Ordinal);
        Assert.True(load > 0 && init > load && unload > init && free > unload, "load, initialize, unload, release");
        Assert.Contains("DllImportSearchPath.System32", session);   // the driver's own copy only

        // Initialize/unload happen nowhere else.
        Assert.Single(Regex.Matches(nv, @"Fn<Init_t>\(ID_Init\)\(\)"));

        // Reads are batched into one session.
        Assert.Contains("internal static NvidiaKnown ReadAll()", nv);

        // A write is remembered, after the session is released (so the knowledge lock and the session
        // lock are never held the other way round).
        foreach (var (method, note) in new[] { ("public TweakResult SetPowerMode(uint pstate)", "NvidiaDriverState.NoteWrite(powerMode: pstate);"),
                                               ("public TweakResult SetMaxFrameRate(int fps)", "NvidiaDriverState.NoteWrite(fpsCap:") })
        {
            string body = Body(nv, method);
            int s = body.IndexOf("Session(", StringComparison.Ordinal), n = body.IndexOf(note, StringComparison.Ordinal);
            Assert.True(s > 0 && n > s, $"{method}: one session, then remembered");
        }
    }

    [Fact]
    public void WhatChangedIsReadWithoutTouchingTheGpu()
    {
        string state = Src("Services", "NvidiaDriverState.cs");

        // NVIDIA's settings database only: the lock file never changes and nvAppTimestamps is the
        // NVIDIA app noting launches, so neither may count as a settings change.
        string stamp = Body(state, "internal static long SettingsStampNow()");
        Assert.Contains("\"nvdrsdb\"", stamp);
        Assert.Contains("\"nvdrssel.bin\"", stamp);
        Assert.DoesNotContain("nvAppTimestamps\"", stamp);
        Assert.Contains("File.GetLastWriteTimeUtc(f)", stamp);

        Assert.Contains("GetValue(\"DriverVersion\")", Body(state, "internal static string DriverVersionNow()"));

        // The rules decide every read, and Peek never reads.
        Assert.Contains("NvidiaDriverRules.DecideRead(", Body(state, "public static NvidiaKnown Get(bool userAsked = false)"));
        Assert.DoesNotContain("NvapiService", Body(state, "public static (NvidiaKnown? Known, bool Current) Peek()"));

        // Windows reports changes; nothing polls. The one timer only waits out a burst of writes.
        Assert.Contains("new FileSystemWatcher(SettingsFolder)", state);
        Assert.Contains("_settle.Change(SettleDelay, Timeout.InfiniteTimeSpan);", state);   // fires once, then stops
        Assert.Contains("NvidiaDriverRules.DecideSettingsChange(", Body(state, "private static void SettingsSettled()"));

        // A write with nothing known leaves it that way, so half a picture is never trusted.
        Assert.Contains("if (_known == null) return;", Body(state, "public static void NoteWrite("));
    }

    [Fact]
    public void WhatsKnownSurvivesARestart_SoAnOrdinaryStartAsksNothing()
    {
        Assert.Contains("public string NvidiaDriverKnown", Src("Services", "SettingsService.cs"));
        string state = Src("Services", "NvidiaDriverState.cs");
        Assert.Contains("new SettingsService().NvidiaDriverKnown", state);
        Assert.Contains("JsonSerializer.Serialize(_known)", state);
    }
}
