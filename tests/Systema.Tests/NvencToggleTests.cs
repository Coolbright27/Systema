using System.IO;
using Xunit;

namespace Systema.Tests;

/// <summary>
/// The NVENC encoding redirect feature disables NVIDIA's video encoder DLLs so apps
/// fall back to the iGPU encoder. These tests pin the structural expectations:
///   - The DLL paths are correct Windows system paths
///   - The service has the detection, enable and disable methods
///   - The toggle only shows when both NVENC DLLs and a non-NVIDIA GPU are present
///   - The view binds to the right properties
/// </summary>
public class NvencToggleTests
{
    private static string RepoRoot()
    {
        var dir = Path.GetDirectoryName(typeof(NvencToggleTests).Assembly.Location)!;
        return Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", ".."));
    }

    private static string ReadSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(RepoRoot(), Path.Combine(parts)));

    // ── Service has all the required methods ────────────────────────────────

    [Fact]
    public void Service_HasNvencMethods()
    {
        string src = ReadSource("src", "Systema", "Services", "NvidiaGpuService.cs");
        Assert.Contains("IsNvencPresent()", src);
        Assert.Contains("IsNvencEnabled()", src);
        Assert.Contains("DisableNvenc()", src);
        Assert.Contains("EnableNvenc()", src);
        Assert.Contains("HasNonNvidiaGpu()", src);
    }

    [Fact]
    public void Service_TargetsTheCorrectDlls()
    {
        string src = ReadSource("src", "Systema", "Services", "NvidiaGpuService.cs");
        Assert.Contains("nvEncodeAPI64.dll", src);
        Assert.Contains("nvEncodeAPI.dll", src);
        Assert.Contains(".off", src);
    }

    [Fact]
    public void Service_TakesOwnershipBeforeRenaming()
    {
        string src = ReadSource("src", "Systema", "Services", "NvidiaGpuService.cs");
        int takeown = src.IndexOf("takeown");
        int icacls  = src.IndexOf("icacls");
        int move    = src.IndexOf("File.Move(from, to)");
        Assert.True(takeown > 0, "must take ownership from TrustedInstaller");
        Assert.True(icacls > takeown, "must grant admin access after takeown");
        Assert.True(move > icacls, "must rename after granting access");
    }

    [Fact]
    public void Service_HandlesLockedDllGracefully()
    {
        string src = ReadSource("src", "Systema", "Services", "NvidiaGpuService.cs");
        Assert.Contains("0x80070020", src);
        Assert.Contains("Close apps that record or stream", src);
    }

    // ── What happens to each encoder file (Core/NvencDllRules.cs) ───────────
    //
    // 2026-12-05, the dev PC: a driver update had put fresh encoder files back next to the older
    // ".off" copies, so turning encoding off had to deal with the old copy first. It was owned by
    // TrustedInstaller with no access for administrators, and the delete failed every time.

    [Fact]
    public void FileRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Turning off: the encoder file isn't there", "Turning off: an older renamed copy is in the way",
                             "Turning off", "Turning on: nothing was renamed",
                             "Turning on: a driver update already put a newer file back", "Turning on" },
                     Systema.Core.NvencDllRules.RuleNames);

    [Theory]
    [InlineData(true,  false, false, "Nothing")]
    [InlineData(true,  false, true,  "Nothing")]                  // already off
    [InlineData(true,  true,  false, "RenameToOff")]
    [InlineData(true,  true,  true,  "ClearOldCopyThenRename")]   // the dev PC's case
    [InlineData(false, true,  false, "Nothing")]                  // already on
    [InlineData(false, false, false, "Nothing")]
    [InlineData(false, true,  true,  "RemoveOldCopy")]            // never the old file back over the new driver's
    [InlineData(false, false, true,  "RenameBack")]
    public void FileRules_Decide(bool turningOff, bool active, bool off, string action) =>
        Assert.Equal(action, Systema.Core.NvencDllRules.Decide(new Systema.Core.NvencDllFacts(turningOff, active, off)).Action.ToString());

    [Fact]
    public void AnOldCopyInTheWay_IsTakenOwnershipOfBeforeItsRemoved()
    {
        string src = ReadSource("src", "Systema", "Services", "NvidiaGpuService.cs").Replace("\r\n", "\n");
        string Method(string signature)
        {
            int at = src.IndexOf(signature);
            Assert.True(at > 0, $"{signature} not found");
            return src[at..src.IndexOf("\n    }", at)];
        }

        string delete = Method("private static TweakResult DeleteStaleDll(string path)");
        int takeown = delete.IndexOf("takeown"), icacls = delete.IndexOf("icacls"), gone = delete.IndexOf("File.Delete(path)");
        Assert.True(takeown > 0 && icacls > takeown && gone > icacls, "ownership, then access, then the delete");

        string clear = Method("private static TweakResult ClearOldCopyThenRename(");
        Assert.True(clear.IndexOf("DeleteStaleDll(off)") < clear.IndexOf("RenameDll(active, off)"), "the old copy goes first");

        // The rename never deletes what's at the new name itself: that skipped taking ownership of it.
        Assert.DoesNotContain("File.Delete(to)", Method("private static TweakResult RenameDll(string from, string to)"));
        Assert.Contains("NvencDllRules.Decide(", Method("private static TweakResult ApplyNvenc("));
    }

    [Fact]
    public void ReEnforce_FailureIsAWarning()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("_log.Warn(\"NvidiaGpuViewModel\", $\"NVENC re-enforce failed:", src);
    }

    // ── Layer 2: Windows' own video encoders (Core/NvencWindowsEncoderRules.cs) ─
    //
    // 2026-12-06, the dev PC: with the encoder files renamed, Discord, Edge and the Claude app still
    // had "NVIDIA H.264 Encoder MFT" loaded from the driver's folder (Edge from 40 minutes after
    // encoding was turned off). The user: "fix it so windows encoders cant use nvidia either".

    [Fact]
    public void WindowsEncoderRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Not a hardware encoder", "NVIDIA's encoder file", "Named as NVIDIA's", "Another maker's hardware encoder" },
                     Systema.Core.NvencWindowsEncoderRules.RuleNames);

    // The dev PC's video encoder list, as Windows had it.
    [Theory]
    [InlineData(true,  "NVIDIA H.264 Encoder MFT",                       "nvEncMFTH264x.dll",     true,  "NVIDIA's encoder file")]
    [InlineData(true,  "NVIDIA HEVC Encoder MFT",                        "nvEncMFThevc.dll",      true,  "NVIDIA's encoder file")]   // the 32-bit list
    [InlineData(true,  "NVIDIA AV1 Encoder MFT",                         "nvav1enc.dll",          true,  "Named as NVIDIA's")]       // a future file name
    [InlineData(true,  "Intel® Quick Sync Video H.264 Encoder MFT", "mfx_mft_h264ve_64.dll", false, "Another maker's hardware encoder")]
    [InlineData(true,  "Intel® Hardware H265 Encoder MFT",          "mfx_mft_h265ve_64.dll", false, "Another maker's hardware encoder")]
    [InlineData(false, "H264 Encoder MFT",                               "mfh264enc.dll",         false, "Not a hardware encoder")]  // Windows' software encoder
    [InlineData(false, "Microsoft MPEG-2 Video Encoder MFT",             "msmpeg2enc.dll",        false, "Not a hardware encoder")]
    public void WindowsEncoderRules_TakeOutOnlyNvidias(bool hardware, string name, string file, bool nvidias, string rule)
    {
        var d = Systema.Core.NvencWindowsEncoderRules.Decide(new Systema.Core.WindowsEncoderFacts(hardware, name, file));
        Assert.Equal((nvidias, rule), (d.Nvidias, d.Rule));
    }

    [Theory]
    [InlineData(true,  true,  true,  "AlreadyBack")]   // a driver update put it back
    [InlineData(false, false, true,  "DriverGone")]    // never list an encoder Windows can't load
    [InlineData(false, true,  false, "DriverGone")]
    [InlineData(false, true,  true,  "PutBack")]
    public void PuttingAnEntryBack_OnlyWhenTheDriverStillProvidesIt(bool listed, bool registered, bool file, string action) =>
        Assert.Equal(action, Systema.Core.NvencWindowsEncoderRules.DecidePutBack(new Systema.Core.PutBackFacts(listed, registered, file)).Action.ToString());

    [Fact]
    public void Layer2_IsSavedFirst_OnlyTheListEntryGoes_AndOffMeansEveryLayer()
    {
        string src = ReadSource("src", "Systema", "Services", "NvidiaGpuService.cs").Replace("\r\n", "\n");
        string Method(string signature)
        {
            int at = src.IndexOf(signature);
            Assert.True(at > 0, $"{signature} not found");
            return src[at..src.IndexOf("\n    }", at)];
        }

        string hide = Method("private static int HideNvidiaWindowsEncoders(");
        int saved = hide.IndexOf("// saved first..."), taken = hide.IndexOf("// ...then taken out");
        Assert.True(saved > 0 && taken > saved, "saved exactly before it's taken out");
        Assert.Contains("DeleteSubKey(entry, throwOnMissingSubKey: false)", hide);   // never a whole tree

        // Off: both layers, then read back. On: both come back.
        string off = Method("public static TweakResult DisableNvenc()");
        int files = off.IndexOf("ApplyNvenc(turningOff: true"), list = off.IndexOf("HideNvidiaWindowsEncoders("), back = off.IndexOf("bool held = !IsNvencEnabled();");
        Assert.True(files > 0 && list > files && back > list, "files, then Windows' lists, then read back");
        Assert.Contains("ShowNvidiaWindowsEncoders()", Method("public static TweakResult EnableNvenc()"));
        Assert.Contains("NvidiaWindowsEncodersListed()", src[src.IndexOf("public static bool IsNvencEnabled()")..]);

        // NVIDIA's files and their COM registration are never written: only Windows' list entries.
        Assert.DoesNotContain("DriverStore", src);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"CLSID[^\n]*writable:\s*true"), src);
    }

    [Fact]
    public void TheRemovedList_RoundTrips_AndIsKeptThroughReset()
    {
        var list = new List<Systema.Services.NvidiaGpuService.RemovedEncoder>
        {
            new("64", "60F44560-5A20-4857-BFEF-D29773CB8040", "NVIDIA H.264 Encoder MFT",
                new List<Systema.Services.NvidiaGpuService.SavedValue> { new("", "String", "") }),
            new("32", "966F107C-8EA2-425D-B822-E4A71BEF01D7", "NVIDIA HEVC Encoder MFT",
                new List<Systema.Services.NvidiaGpuService.SavedValue>()),
        };
        string json = Systema.Services.NvidiaGpuService.FormatRemovedList(list);
        Assert.Equal(json, Systema.Services.NvidiaGpuService.FormatRemovedList(Systema.Services.NvidiaGpuService.ParseRemovedList(json)));
        Assert.Empty(Systema.Services.NvidiaGpuService.ParseRemovedList(""));
        Assert.Empty(Systema.Services.NvidiaGpuService.ParseRemovedList("{not json"));
        Assert.Contains(nameof(Systema.Services.SettingsService.NvencWindowsEncodersRemoved), Systema.Services.SettingsService.UndoDataValues);
    }

    [Fact]
    public void AppsThatStillHoldIt_AreNamed()
    {
        Assert.Equal("", Systema.Core.NvencWindowsEncoderRules.RestartNote(new List<string>()));
        Assert.Equal("Restart Discord so it switches too: it loaded NVIDIA's encoder before it was turned off.",
                     Systema.Core.NvencWindowsEncoderRules.RestartNote(new[] { "Discord" }));
        Assert.Equal("Restart Discord and Microsoft Edge so they switch too: they loaded NVIDIA's encoder before it was turned off.",
                     Systema.Core.NvencWindowsEncoderRules.RestartNote(new[] { "Discord", "Microsoft Edge" }));
        Assert.StartsWith("Restart Claude, Discord and Microsoft Edge so",
                          Systema.Core.NvencWindowsEncoderRules.RestartNote(new[] { "Claude", "Discord", "Microsoft Edge" }));

        string vm = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("if (!value) SayWhichAppsToRestart();", vm);
        Assert.Contains("await Task.Run(NvidiaGpuService.AppsHoldingNvidiaEncoder)", vm);   // off the UI thread
    }

    [Fact]
    public void Reset_PutsBackEveryLayer_WhateverTheToggleShowed()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        int reset = src.IndexOf("private void ResetNvenc()");
        string body = src[reset..src.IndexOf("\n    }", reset)];
        Assert.DoesNotContain("IsNvencEnabled()", body);   // a partly-off state still gets the rest put back
        Assert.Contains("NvidiaGpuService.EnableNvenc()", body);
    }

    // ── ViewModel gates the toggle on iGPU + NVENC presence ─────────────────

    [Fact]
    public void ViewModel_GatesToggleOnBothConditions()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("IsNvencPresent()", src);
        Assert.Contains("HasNonNvidiaGpu()", src);
        Assert.Contains("IsNvencToggleAvailable", src);
    }

    [Fact]
    public void ViewModel_ReadsRealStateFromFileSystem()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("IsNvencEnabled()", src);
        Assert.Contains("NvencEnabled", src);
    }

    [Fact]
    public void ViewModel_RevertOnFailure()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("NvencEnabled = !value", src);
    }

    // ── View only shows when the toggle is available ────────────────────────

    [Fact]
    public void View_SectionGatedOnToggleAvailable()
    {
        string xaml = ReadSource("src", "Systema", "Views", "NvidiaView.xaml");
        Assert.Contains("IsNvencToggleAvailable", xaml);
        Assert.Contains("NvencEnabled", xaml);
        Assert.Contains("Video encoding", xaml);
    }

    [Fact]
    public void View_ShowsIGpuNameInDescription()
    {
        string xaml = ReadSource("src", "Systema", "Views", "NvidiaView.xaml");
        Assert.Contains("IGpuName", xaml);
    }

    [Fact]
    public void View_HasBetaBadge()
    {
        string xaml = ReadSource("src", "Systema", "Views", "NvidiaView.xaml");
        Assert.Contains("Badge=\"Beta\"", xaml);
        Assert.Contains("NVIDIA encoding", xaml);
    }

    [Fact]
    public void View_WarnsAboutAppRestart()
    {
        string xaml = ReadSource("src", "Systema", "Views", "NvidiaView.xaml");
        Assert.Contains("Restart encoding apps", xaml);
    }

    [Fact]
    public void View_HasResetButton()
    {
        string xaml = ReadSource("src", "Systema", "Views", "NvidiaView.xaml");
        Assert.Contains("ResetNvencCommand", xaml);
        Assert.Contains("Reset to default", xaml);
    }

    // ── Re-enforcement on startup ───────────────────────────────────────────

    [Fact]
    public void ViewModel_HasReEnforceMethod()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("ReEnforceNvenc(SettingsService", src);
    }

    [Fact]
    public void ReEnforce_OnlyActsWhenSavedPreferenceIsDisabled()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        int method = src.IndexOf("public static void ReEnforceNvenc");
        Assert.True(method > 0);
        string body = src[method..src.IndexOf("\n    }", method)];
        Assert.Contains("saved != true", body);
        Assert.Contains("IsNvencEnabled()", body);
    }

    [Fact]
    public void Startup_CallsReEnforceWhenPreferenceIsSet()
    {
        string app = ReadSource("src", "Systema", "App.xaml.cs");
        Assert.Contains("NvencEncodingDisabled == true", app);
        Assert.Contains("ReEnforceNvenc(settingsService)", app);
    }

    // ── Toggle saves the preference ─────────────────────────────────────────

    [Fact]
    public void Toggle_SavesPreference()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        Assert.Contains("_settings.NvencEncodingDisabled = !value", src);
    }

    [Fact]
    public void Reset_ClearsPreferenceAndReEnables()
    {
        string src = ReadSource("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
        int reset = src.IndexOf("private void ResetNvenc()");
        Assert.True(reset > 0);
        string body = src[reset..src.IndexOf("\n    }", reset)];
        Assert.Contains("NvencEncodingDisabled = null", body);
        Assert.Contains("EnableNvenc()", body);
    }

    // ── Settings stores nullable tri-state ───────────────────────────────────

    [Fact]
    public void Settings_HasNullableNvencPreference()
    {
        string src = ReadSource("src", "Systema", "Services", "SettingsService.cs");
        Assert.Contains("bool? NvencEncodingDisabled", src);
    }

    // ── Search index includes the feature ───────────────────────────────────

    [Fact]
    public void SearchIndex_HasNvencEntry()
    {
        string src = ReadSource("src", "Systema", "Core", "SettingsSearchIndex.cs");
        Assert.Contains("nvenc", src);
        Assert.Contains("encoding", src);
    }
}
