using System.IO;
using Systema.Services;

namespace Systema.Tests;

/// <summary>
/// The System tweaks page refreshes every second while it's open, and it used to start up to six
/// programs each time: schtasks (core parking task), fsutil (last-access) and powercfg four times
/// (sleep to hibernate, AC and DC, on and minutes). Home's Auto Pilot check asks some of the same
/// every 30 seconds. They now read the same answers in-process (0.7.383); the programs are only a
/// fallback when the in-process read fails.
/// </summary>
public class RefreshWithoutProgramsTests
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

    private static readonly string Stability = Src("Services", "SystemStabilityService.cs");

    // fsutil's DisableLastAccess: 0 user managed on, 1 user managed off, 2 system managed on,
    // 3 system managed off, stored as 0x80000000 + that (or a bare 0/1 on old setups).
    [Theory]
    [InlineData(0x80000000u, false)]
    [InlineData(0x80000001u, true)]    // this PC: "1 (User Managed, Last Access Time Updates DISABLED)"
    [InlineData(0x80000002u, false)]   // Windows' default since 1803
    [InlineData(0x80000003u, true)]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    public void LastAccess_ReadsLikeFsutil(uint value, bool disabled) =>
        Assert.Equal(disabled, SystemStabilityService.LastAccessDisabled(value));

    [Fact]
    public void LastAccess_ReadsTheRegistryBeforeAskingFsutil()
    {
        string body = Body(Stability, "public bool IsNtfsLastAccessDisabled()");
        int reg  = body.IndexOf("\"NtfsDisableLastAccessUpdate\"", StringComparison.Ordinal);
        int prog = body.IndexOf("\"fsutil.exe\"", StringComparison.Ordinal);
        Assert.True(reg > 0 && prog > reg);
    }

    [Theory]
    [InlineData("public bool IsSleepToHibernateEnabled()", "ac: false")]
    [InlineData("public int GetSleepToHibernateMinutes()", "ac: false")]
    [InlineData("public bool IsSleepToHibernateAcEnabled()", "ac: true")]
    [InlineData("public int GetSleepToHibernateAcMinutes()", "ac: true")]
    public void SleepToHibernate_ReadsThroughThePowerApi(string method, string rail)
    {
        string body = Body(Stability, method);
        Assert.Contains($"HibernateAfterSeconds({rail})", body);
        Assert.DoesNotContain("RunPowercfg(", body);
    }

    [Fact]
    public void HibernateAfter_TriesThePowerApiFirst()
    {
        string body = Body(Stability, "private static uint HibernateAfterSeconds(bool ac)");
        int api  = body.IndexOf("ReadHibernateAfterSeconds(ac)", StringComparison.Ordinal);
        int prog = body.IndexOf("RunPowercfg(", StringComparison.Ordinal);
        Assert.True(api > 0 && prog > api);

        // SUB_SLEEP / HIBERNATEIDLE ("Hibernate after"), checked against powercfg /query on the dev PC.
        Assert.Contains("new(\"238c9fa8-0aad-41ed-83f4-97be242c8f20\")", Stability);
        Assert.Contains("new(\"9d7815a6-7ee4-497e-8888-515a05f02364\")", Stability);
    }

    [Fact]
    public void CoreParkingTask_IsAskedThroughTheTaskSchedulerApi()
    {
        string body = Body(Src("Services", "CoreParkingService.cs"), "public bool IsCoreParkingEnforced()");
        Assert.Contains("new Microsoft.Win32.TaskScheduler.TaskService()", body);
        Assert.DoesNotContain("schtasks", body);
    }
}
