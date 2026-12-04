using System.IO;
using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Windows 11 keeps "Windows 10" in its ProductName, so the crash window and CrashGuard's
/// previous-session report said "Windows 10" on Windows 11 while the diagnostic report (which used
/// the build number) didn't. All three share Core/WindowsVersion.cs now (0.7.383).
/// </summary>
public class WindowsVersionTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray()));
    }

    [Theory]
    [InlineData("Windows 10 Pro", "25H2", "26300", "Windows 11 Pro 25H2 (Build 26300)")]         // this PC
    [InlineData("Windows 10 Home", "24H2", "26100", "Windows 11 Home 24H2 (Build 26100)")]
    [InlineData("Windows 10 Pro", "21H2", "22000", "Windows 11 Pro 21H2 (Build 22000)")]         // the first 11
    [InlineData("Windows 10 Home", "22H2", "19045", "Windows 10 Home 22H2 (Build 19045)")]        // really 10
    [InlineData("Windows Server 2022 Datacenter", "21H2", "20348", "Windows Server 2022 Datacenter 21H2 (Build 20348)")]
    [InlineData(null, null, "26100", "Windows 11 (Build 26100)")]
    [InlineData("Windows 10 Pro", "", "", "Windows 10 Pro")]
    public void TheNameComesFromTheBuild(string? product, string? display, string? build, string expected) =>
        Assert.Equal(expected, WindowsVersion.Describe(product, display, build));

    [Theory]
    [InlineData("Core", "CrashGuard.cs")]
    [InlineData("Views", "CrashReportWindow.xaml.cs")]
    [InlineData("Services", "LoggerService.cs")]
    public void EveryReport_UsesTheSameName(string folder, string file)
    {
        string src = Src(folder, file);
        Assert.Contains("WindowsVersion.Describe()", src);
        Assert.DoesNotContain("GetValue(\"ProductName\")", src);
    }
}
