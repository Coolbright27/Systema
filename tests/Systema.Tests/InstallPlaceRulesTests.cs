// InstallPlaceRulesTests.cs
//
// #44  Only a copy in Program Files counted as installed, so a copy the installer had put anywhere
//      else ("Install for me only", a custom folder) asked "Install Systema on this PC?" on every
//      launch, and Yes made a second copy. Now a copy the installer put anywhere counts as
//      installed (Core/InstallPlaceRules.cs).

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Systema.Core;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class InstallPlaceRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "The Program Files copy", "Where the installer put it", "Next to its uninstaller", "A copy that was just downloaded",
    }, InstallPlaceRules.RuleNames.ToArray());

    private const string ProgramFilesExe = @"C:\Program Files\Systema\Systema.exe";

    [Theory]
    //          running exe                                              installer folder                              uninstaller → place            rule
    [InlineData(@"C:\Program Files\Systema\Systema.exe",                 "",                                           false, "Installed",      "The Program Files copy")]
    [InlineData(@"C:\PROGRAM FILES\SYSTEMA\systema.exe",                 "",                                           false, "Installed",      "The Program Files copy")]
    [InlineData(@"C:\Users\a\AppData\Local\Programs\Systema\Systema.exe", @"C:\Users\a\AppData\Local\Programs\Systema\", false, "Installed",     "Where the installer put it")]   // for me only
    [InlineData(@"D:\Apps\Systema\Systema.exe",                          @"D:\Apps\Systema",                           false, "Installed",      "Where the installer put it")]   // a custom folder
    [InlineData(@"D:\Apps\Systema\Systema.exe",                          "",                                           true,  "Installed",      "Next to its uninstaller")]
    [InlineData(@"C:\Users\a\Downloads\Systema.exe",                     @"C:\Program Files\Systema\",                 false, "JustDownloaded", "A copy that was just downloaded")]
    [InlineData(@"C:\Users\a\Downloads\Systema.exe",                     @"C:\Users\a\Downloads\Systema\",             false, "JustDownloaded", "A copy that was just downloaded")]
    public void Decide(string exe, string installerFolder, bool uninstallerBeside, string place, string rule)
    {
        var folders = installerFolder.Length == 0 ? Array.Empty<string>() : new[] { installerFolder };
        var d = InstallPlaceRules.Decide(new InstallPlaceFacts(exe, ProgramFilesExe, folders, uninstallerBeside));
        Assert.Equal((place, rule), (d.Place.ToString(), d.Rule));
    }

    [Fact]
    public void NoKnownPathIsAFreshDownload() =>
        Assert.Equal(InstallPlace.JustDownloaded,
            InstallPlaceRules.Decide(new InstallPlaceFacts(null, ProgramFilesExe, Array.Empty<string>(), false)).Place);

    private static string RepoFile(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    // The installer's uninstall record is named after its AppId; this must stay in step with it.
    [Fact]
    public void TheInstallerRecordMatchesTheInstallersAppId()
    {
        string iss = RepoFile("installer", "systema_setup.iss");
        var m = Regex.Match(iss, @"^AppId=\{(\{[0-9A-Fa-f-]+\})", RegexOptions.Multiline);
        Assert.True(m.Success, "AppId not found in systema_setup.iss");
        Assert.EndsWith($@"\{m.Groups[1].Value}_is1", SelfInstallService.InnoUninstallKey);
    }

    [Fact]
    public void TheLaunchQuestionAsksTheRules_ButInstallingStillCopiesToProgramFiles()
    {
        string svc = RepoFile("src", "Systema", "Services", "SelfInstallService.cs");
        Assert.Contains("var decision = InstallPlaceRules.Decide(CurrentPlace());", svc);
        Assert.Contains("if (!IsRunningFromInstallDir())", svc);
        Assert.Contains("hive.OpenSubKey(InnoUninstallKey)", svc);
        Assert.Contains("\"unins000.exe\"", svc);
    }
}
