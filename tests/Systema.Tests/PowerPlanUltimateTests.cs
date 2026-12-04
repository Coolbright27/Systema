// PowerPlanUltimateTests.cs
//
// The "Ultimate Performance" pile-up. `powercfg /list` hides High Performance and Ultimate on
// Modern Standby laptops, so the old lookup never saw the copy it had just made and ran
// /duplicatescheme again on every Performance Mode switch: the dev laptop collected 2,017 hidden
// copies (2026-11-27). These pin the rules that make a pile-up impossible, and run the cleanup that
// removes one against a scratch HKCU registry (never the machine's real power schemes).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class PowerPlanUltimateTests : IDisposable
{
    private const string Root = @"Software\SystemaTests\PowerSchemes";

    // Exactly what Windows' Ultimate template carries, and so every untouched copy of it.
    private const string TemplateName = @"@%SystemRoot%\system32\powrprof.dll,-19,Ultimate Performance";
    private const string TemplateDesc = @"@%SystemRoot%\system32\powrprof.dll,-18,Provides ultimate performance on higher end PCs.";

    private const string CopyA    = "000e343b-1b75-4cb1-b23f-5bc1389be8c0";
    private const string CopyB    = "00222dcd-2f83-4c87-961a-286a5d51805e";
    private const string CopyC    = "004d8075-f2c4-4793-8c73-81a9cfe67541";
    private const string UserPlan = "2393b04c-d344-4836-a4a2-03956688450f";   // a plan someone named themselves
    private const string Renamed  = "11111111-2222-3333-4444-555555555555";   // a copy the user renamed
    private const string Template = "e9a42b02-d5df-448d-aa00-03f14749eb61";   // the template's own GUID
    private const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";

    private readonly RegistryKey _schemes;

    public PowerPlanUltimateTests()
    {
        Registry.CurrentUser.DeleteSubKeyTree(Root, throwOnMissingSubKey: false);
        _schemes = Registry.CurrentUser.CreateSubKey(Root, writable: true)!;

        AddScheme(_schemes, CopyB, TemplateName, TemplateDesc);   // out of order on purpose
        AddScheme(_schemes, CopyA, TemplateName, TemplateDesc);
        AddScheme(_schemes, CopyC.ToUpperInvariant(), TemplateName.ToUpperInvariant(), TemplateDesc);
        AddScheme(_schemes, UserPlan, "My Ultimate Performance", "Tuned by me.");
        AddScheme(_schemes, Renamed, "Gaming", TemplateDesc);
        AddScheme(_schemes, Template, TemplateName, TemplateDesc);
        AddScheme(_schemes, Balanced, @"@%SystemRoot%\system32\powrprof.dll,-15,Balanced",
                  @"@%SystemRoot%\system32\powrprof.dll,-14,Automatically balances performance.");
        _schemes.CreateSubKey("not-a-guid")!.Dispose();
    }

    public void Dispose()
    {
        _schemes.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\SystemaTests", throwOnMissingSubKey: false);
    }

    private static void AddScheme(RegistryKey root, string guid, string name, string description)
    {
        using var k = root.CreateSubKey(guid, writable: true)!;
        k.SetValue("FriendlyName", name, RegistryValueKind.ExpandString);
        k.SetValue("Description", description, RegistryValueKind.ExpandString);
    }

    private bool Exists(string guid)
    {
        using var k = _schemes.OpenSubKey(guid);
        return k != null;
    }

    // ── Recognising a copy ─────────────────────────────────────────────────

    [Fact]
    public void OnlyUntouchedCopiesOfTheTemplateAreFound()
    {
        var copies = PowerPlanService.FindUltimateCopies(_schemes, TemplateName, TemplateDesc);

        // Sorted, lower case. Not the user's own "Ultimate" plan, not a renamed copy, not the
        // template GUID, not a built-in plan, not a stray non-GUID key.
        Assert.Equal(new[] { CopyA, CopyB, CopyC }, copies);
    }

    [Fact]
    public void WithoutTheTemplateNothingCountsAsACopy()
    {
        Assert.Empty(PowerPlanService.FindUltimateCopies(_schemes, null, null));
        Assert.False(PowerPlanService.IsUltimateCopy(TemplateName, TemplateDesc, null, null));
        Assert.False(PowerPlanService.IsUltimateCopy(TemplateName, TemplateDesc, "", ""));
    }

    [Fact]
    public void ACopyMustMatchBothNameAndDescription()
    {
        Assert.True(PowerPlanService.IsUltimateCopy(TemplateName, TemplateDesc, TemplateName, TemplateDesc));
        Assert.True(PowerPlanService.IsUltimateCopy(TemplateName.ToLowerInvariant(), TemplateDesc, TemplateName, TemplateDesc));
        Assert.False(PowerPlanService.IsUltimateCopy("Gaming", TemplateDesc, TemplateName, TemplateDesc));
        Assert.False(PowerPlanService.IsUltimateCopy(TemplateName, "Mine.", TemplateName, TemplateDesc));
        Assert.False(PowerPlanService.IsUltimateCopy("Ultimate Performance", TemplateDesc, TemplateName, TemplateDesc));
        Assert.False(PowerPlanService.IsUltimateCopy(null, null, TemplateName, TemplateDesc));
    }

    // ── Which copy is kept ─────────────────────────────────────────────────

    [Fact]
    public void TheActiveCopyIsKeptFirstThenTheRecordedOneThenTheFirst()
    {
        var copies = new List<string> { CopyA, CopyB, CopyC };

        Assert.Equal(CopyC, PowerPlanService.PickUltimateToKeep(copies, CopyC.ToUpperInvariant(), CopyB));
        Assert.Equal(CopyB, PowerPlanService.PickUltimateToKeep(copies, Balanced, CopyB));
        Assert.Equal(CopyA, PowerPlanService.PickUltimateToKeep(copies, Balanced, null));
        Assert.Equal(CopyA, PowerPlanService.PickUltimateToKeep(copies, null, PowerPlanService.UltimateCreationPending));
        Assert.Null(PowerPlanService.PickUltimateToKeep(new List<string>(), CopyA, CopyB));
    }

    // ── The cleanup ────────────────────────────────────────────────────────

    private Func<string, bool> DeletesFrom(RegistryKey root, List<string> log) => guid =>
    {
        log.Add(guid);
        root.DeleteSubKeyTree(guid, throwOnMissingSubKey: false);
        return true;
    };

    [Fact]
    public void CleanupKeepsOneCopyAndTouchesNothingElse()
    {
        var deleted = new List<string>();
        var r = PowerPlanService.RemoveDuplicateUltimateCopies(
            _schemes, TemplateName, TemplateDesc, activeGuid: Balanced, recordedGuid: CopyB, DeletesFrom(_schemes, deleted));

        Assert.Equal(CopyB, r.Keep);
        Assert.Equal(2, r.Removed);
        Assert.Equal(0, r.Failed);
        Assert.Equal(1, r.Left);
        Assert.Equal(new[] { CopyA, CopyC }, deleted);

        Assert.True(Exists(CopyB));
        Assert.True(Exists(UserPlan));
        Assert.True(Exists(Renamed));
        Assert.True(Exists(Template));
        Assert.True(Exists(Balanced));
        Assert.True(Exists("not-a-guid"));
    }

    [Fact]
    public void CleanupNeverDeletesTheActivePlan()
    {
        var deleted = new List<string>();
        var r = PowerPlanService.RemoveDuplicateUltimateCopies(
            _schemes, TemplateName, TemplateDesc, activeGuid: CopyA, recordedGuid: CopyB, DeletesFrom(_schemes, deleted));

        Assert.Equal(CopyA, r.Keep);                 // the active copy wins over the recorded one
        Assert.DoesNotContain(CopyA, deleted);
        Assert.True(Exists(CopyA));
        Assert.Equal(new[] { CopyB, CopyC }, deleted);
    }

    [Fact]
    public void CleanupDoesNothingWithOneCopyOrNone()
    {
        using var single = Registry.CurrentUser.CreateSubKey(@"Software\SystemaTests\Single", writable: true)!;
        AddScheme(single, CopyA, TemplateName, TemplateDesc);
        AddScheme(single, Balanced, "Balanced", "Built in.");

        var deleted = new List<string>();
        var r = PowerPlanService.RemoveDuplicateUltimateCopies(
            single, TemplateName, TemplateDesc, Balanced, null, DeletesFrom(single, deleted));

        Assert.Null(r.Keep);
        Assert.Equal(1, r.Left);
        Assert.Empty(deleted);
    }

    [Fact]
    public void CleanupStopsAfterFiveRefusalsInARow()
    {
        using var many = Registry.CurrentUser.CreateSubKey(@"Software\SystemaTests\Many", writable: true)!;
        for (int i = 1; i <= 12; i++)
            AddScheme(many, $"{i:x8}-0000-0000-0000-000000000000", TemplateName, TemplateDesc);

        int calls = 0;
        var r = PowerPlanService.RemoveDuplicateUltimateCopies(
            many, TemplateName, TemplateDesc, null, null, _ => { calls++; return false; });

        Assert.Equal(5, calls);          // gave up instead of grinding through thousands
        Assert.Equal(5, r.Failed);
        Assert.Equal(0, r.Removed);
        Assert.Equal(12, r.Left);
    }

    // ── Reading the new copy's GUID ────────────────────────────────────────

    [Fact]
    public void TheNewGuidIsReadFromDuplicateSchemeOutputInAnyLanguage()
    {
        Assert.Equal("5f6b8c4e-1d2a-4b3c-9d8e-7f6a5b4c3d2e",
            PowerPlanService.ParseNewSchemeGuid("Power Scheme GUID: 5f6b8c4e-1d2a-4b3c-9d8e-7f6a5b4c3d2e  (Ultimate Performance)"));
        Assert.Equal("5f6b8c4e-1d2a-4b3c-9d8e-7f6a5b4c3d2e",
            PowerPlanService.ParseNewSchemeGuid("GUID du mode de gestion de l'alimentation : 5F6B8C4E-1D2A-4B3C-9D8E-7F6A5B4C3D2E  (Performances optimales)"));
        Assert.Null(PowerPlanService.ParseNewSchemeGuid($"Power Scheme GUID: {Template}  (Ultimate Performance)"));
        Assert.Null(PowerPlanService.ParseNewSchemeGuid(""));
        Assert.Null(PowerPlanService.ParseNewSchemeGuid("Invalid Parameters -- try \"/?\" for help"));
    }

    // ── Modern Standby detection ───────────────────────────────────────────

    [Fact]
    public void ModernStandbyIsReadFromTheAoAcByte()
    {
        var caps = new byte[76];
        Assert.False(PowerPlanService.IsAoAc(caps));
        caps[PowerPlanService.AoAcOffset] = 1;
        Assert.True(PowerPlanService.IsAoAc(caps));
        Assert.False(PowerPlanService.IsAoAc(new byte[PowerPlanService.AoAcOffset]));   // too short to say
        Assert.Equal(20, PowerPlanService.AoAcOffset);   // SYSTEM_POWER_CAPABILITIES.AoAc
    }

    // ── The rules, pinned in the source ────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p);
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

    private static readonly string Service = Read("src", "Systema", "Services", "PowerPlanService.cs");

    [Fact]
    public void DuplicateSchemeRunsInOnePlaceOnlyAndNeverOnModernStandbyOrTwice()
    {
        // The only /duplicatescheme call in the file (the string literal, not the comments that
        // explain it) is inside CreateUltimateOnce.
        Assert.Equal(1, Service.Split("\"/duplicatescheme").Length - 1);
        string create = Body(Service, "private static string? CreateUltimateOnce()");
        Assert.Contains("RunPowercfgCapture($\"/duplicatescheme", create);

        // It bails on Modern Standby and on any existing record, and writes its record BEFORE
        // duplicating, so even an attempt it can't read back blocks a second one.
        Assert.Contains("if (IsModernStandby()) return null;", create);
        Assert.Contains("if (!string.IsNullOrEmpty(settings.UltimatePlanGuid)) return null;", create);
        int record = create.IndexOf("settings.UltimatePlanGuid = UltimateCreationPending;", StringComparison.Ordinal);
        int dup    = create.IndexOf("/duplicatescheme", StringComparison.Ordinal);
        Assert.True(record > 0 && record < dup, "the record must be written before /duplicatescheme runs");
    }

    [Fact]
    public void NothingDecidesWhatExistsFromPowercfgList()
    {
        // `powercfg /list` hides High Performance and Ultimate on Modern Standby: never ask it.
        Assert.DoesNotContain("\"/list\"", Service);
        Assert.Contains("Registry.LocalMachine.OpenSubKey(PowerSchemesRoot)", Body(Service, "private static string? FindExistingUltimateGuid()"));
    }

    [Fact]
    public void EverySwitchToAPerformancePlanIsReadBack()
    {
        string activate = Body(Service, "private static PerfPlan ActivateUltimateOrHigh()");
        Assert.Contains("TrySetActive(", activate);
        Assert.DoesNotContain("RunPowercfg(", activate);
        Assert.Contains("if (!IsModernStandby())", activate);

        string trySet = Body(Service, "private static bool TrySetActive(string guid)");
        Assert.Contains("ActiveSchemeGuid()", trySet);

        // SetHighPerformanceAsync reports a refusal instead of claiming success.
        Assert.Contains("TweakResult.Fail(\"Windows didn't switch to High Performance", Body(Service, "public Task<TweakResult> SetHighPerformanceAsync()"));
    }

    [Fact]
    public void ThePileUpIsClearedAtStartup()
    {
        var app = Read("src", "Systema", "App.xaml.cs");
        Assert.Contains("PowerPlanService.RemoveDuplicateUltimatePlans();", app);
    }

    [Fact]
    public void AutoPilotJudgesThePowerPlanByGuidNotByName()
    {
        var dash = Read("src", "Systema", "ViewModels", "DashboardViewModel.cs");
        Assert.Contains("bool isHighPerf = _powerPlan.IsHighPerformanceActive();", dash);
        Assert.DoesNotContain("plan.Contains(\"Ultimate\"", dash);
    }
}
