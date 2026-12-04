// StartupRulesTests.cs
//
// #34  "Turn them all off" (Memory & startup > Speed up your startup) turned off every High-impact
//      startup app, OneDrive, Dropbox, Google Drive and iCloud included, so files quietly stopped
//      syncing. And the list missed the Startup folders and the machine's 32-bit Run key, so apps
//      started from there couldn't be seen or turned off. Now apps that keep files synced or backed
//      up are left on (Core/StartupRules.cs), and the list reads every place Task Manager does.

using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Systema.Core;
using Systema.Models;
using Systema.Services;
using Xunit;
using Xunit.Abstractions;

namespace Systema.Tests;

public class StartupRulesTests
{
    private readonly ITestOutputHelper _out;
    public StartupRulesTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Already off", "Keeps your files synced or backed up", "Slows your startup", "Anything else",
    }, StartupRules.RuleNames.ToArray());

    [Theory]
    [InlineData(@"""C:\Users\a\AppData\Local\Microsoft\OneDrive\OneDrive.exe"" /background",                 true,  "High",   "LeaveOn", "Keeps your files synced or backed up")]
    [InlineData(@"""C:\Program Files (x86)\Dropbox\Client\Dropbox.exe"" /systemstartup",                     true,  "High",   "LeaveOn", "Keeps your files synced or backed up")]
    [InlineData(@"""C:\Program Files\Google\Drive File Stream\97.0.1.0\GoogleDriveFS.exe"" --crash_handler", true,  "High",   "LeaveOn", "Keeps your files synced or backed up")]
    [InlineData(@"""C:\Program Files (x86)\Common Files\Apple\Internet Services\iCloudServices.exe""",       true,  "High",   "LeaveOn", "Keeps your files synced or backed up")]
    [InlineData(@"""C:\Program Files (x86)\Steam\steam.exe"" -silent",                                       true,  "High",   "TurnOff", "Slows your startup")]
    [InlineData(@"""C:\Users\a\AppData\Local\Discord\Update.exe"" --processStart Discord.exe",               true,  "High",   "TurnOff", "Slows your startup")]
    [InlineData(@"""C:\Program Files\WindowsApps\Microsoft.GamingApp\XboxPcApp.exe""",                       true,  "High",   "TurnOff", "Slows your startup")]   // the "box" in Xbox isn't Box
    [InlineData(@"""C:\Users\a\AppData\Local\Microsoft\OneDrive\OneDrive.exe"" /background",                 false, "High",   "Nothing", "Already off")]
    [InlineData(@"""C:\Program Files\MEGAsync\MEGAsync.exe""",                                               true,  "Medium", "Nothing", "Anything else")]
    [InlineData(@"""C:\Program Files\Realtek\RtkAudUService64.exe""",                                        true,  "Low",    "Nothing", "Anything else")]
    public void TurnAllOff(string command, bool enabled, string impact, string action, string rule)
    {
        var d = StartupRules.ForTurnAllOff(new StartupFacts(command, enabled, Enum.Parse<StartupImpact>(impact)));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Box\Box\Box.exe", true)]
    [InlineData(@"C:\Program Files\Nextcloud\nextcloud.exe", true)]
    [InlineData(@"C:\Program Files\Backblaze\bzbui.exe -autorun", true)]
    [InlineData(@"C:\Users\a\AppData\Local\Microsoft\OneDrive\OneDriveStandaloneUpdater.exe", false)]   // the updater, not the sync app
    [InlineData(@"C:\Program Files\Spotify\Spotify.exe", false)]
    [InlineData("", false)]
    public void KnowsWhichAppsKeepFilesInSync(string command, bool keeps) =>
        Assert.Equal(keeps, StartupRules.KeepsFilesInSync(command));

    private static string Read(params string[] parts)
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

    [Fact]
    public void TheCardAndTheButtonAskTheRules()
    {
        string vm = Read("ViewModels", "MemoryViewModel.cs");
        Assert.Contains("StartupRules.ForTurnAllOff(i).Action == StartupTurnOffAction.TurnOff", vm);
        Assert.Contains("StartupRules.ForTurnAllOff(i).Action == StartupTurnOffAction.LeaveOn", vm);
        Assert.Contains("foreach (var item in HeavyEnabled.ToList())", Body(vm, "private async Task DisableHeavyStartupAsync()"));
        Assert.DoesNotContain("ImpactLabel == \"High\"", vm);

        string page = Read("Views", "MemoryView.xaml");
        Assert.Contains("{Binding KeptOnNames, Mode=OneWay}", page);
        Assert.Contains("Left on so your files keep syncing: ", page);
    }

    // ── Every place Task Manager lists ──────────────────────────────────────

    [Fact]
    public void TheListReadsEveryPlaceTaskManagerDoes()
    {
        string svc = Read("Services", "StartupService.cs");
        string get = Body(svc, "public List<StartupItem> GetStartupItems()");
        Assert.Contains("GetRegistryStartupItems(RegistryHive.CurrentUser,  RegistryView.Default)", get);
        Assert.Contains("GetRegistryStartupItems(RegistryHive.LocalMachine, RegistryView.Default)", get);
        Assert.Contains("GetRegistryStartupItems(RegistryHive.LocalMachine, RegistryView.Registry32)", get);
        Assert.Contains("Environment.SpecialFolder.Startup,", get);
        Assert.Contains("Environment.SpecialFolder.CommonStartup,", get);

        // Windows' own record keys, as Task Manager writes them.
        Assert.Equal(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32",         StartupService.ApprovedRun32Path);
        Assert.Equal(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", StartupService.ApprovedFolderPath);
    }

    [Fact]
    public void TurningOneOffUsesWindowsOwnSwitchForEachPlace()
    {
        string toggle = Body(Read("Services", "StartupService.cs"), "public TweakResult SetStartupItemEnabled(StartupItem item, bool enabled)");
        Assert.Contains("is32 ? ApprovedRun32Path : ApprovedRunPath", toggle);
        Assert.Contains("RegistryView.Registry32", toggle);
        Assert.Contains("item.Source == StartupItemSource.StartupFolder", toggle);
        Assert.Contains("hive.CreateSubKey(ApprovedFolderPath, writable: true)", toggle);
        Assert.DoesNotContain("File.Delete", toggle);   // a Startup-folder file is never removed
        Assert.DoesNotContain("File.Move", toggle);
    }

    // Reads only: the Startup folders and Windows' records for them. Lists what it found in the
    // test output, so the real list on a PC can be compared with Task Manager's.
    [Fact]
    public void TheStartupFoldersAreReadTheWayTaskManagerShowsThem()
    {
        foreach (var (folder, hive) in new[]
                 {
                     (Environment.SpecialFolder.Startup,       Registry.CurrentUser),
                     (Environment.SpecialFolder.CommonStartup, Registry.LocalMachine),
                 })
        {
            var items = StartupService.GetStartupFolderItems(folder, hive);
            foreach (var i in items)
            {
                _out.WriteLine($"{folder}: {i.Name} [{(i.IsEnabled ? "on" : "off")}, {i.ImpactLabel}] {i.Command}");
                Assert.Equal(StartupItemSource.StartupFolder, i.Source);
                Assert.False(string.IsNullOrWhiteSpace(i.Name));
                Assert.False(string.Equals(i.Name, "desktop", StringComparison.OrdinalIgnoreCase));   // desktop.ini is a hidden system file
                Assert.True(File.Exists(i.RegistryKey));
                Assert.Equal(folder == Environment.SpecialFolder.CommonStartup, StartupService.IsInCommonStartup(i.RegistryKey));
            }
        }

        foreach (var i in StartupService.GetRegistryStartupItems(RegistryHive.LocalMachine, RegistryView.Registry32))
        {
            _out.WriteLine($"32-bit Run: {i.Name} [{(i.IsEnabled ? "on" : "off")}] {i.Command}");
            Assert.Contains("WOW6432Node", i.RegistryKey);
        }
    }
}
