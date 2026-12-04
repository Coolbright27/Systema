// NapReleaseTests.cs
//
// #43  When Systema was killed instead of closed, every app it had capped stayed at ~1% CPU until
//      that app restarted: a Job Object cap can't be lifted once its owner is gone. It was killed
//      by the crash guard's restart of a hung window, by a new launch taking over from an
//      unresponsive copy, by Systema installing over a running copy, and by an installer's
//      force-close at the end of a session. Now the running copy listens for a release request on
//      its own thread, everything about to kill it asks first, and session end lifts caps first.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class NapReleaseTests
{
    // Never the real names: a test run must not make the Systema running on this PC release its caps.
    private static string TestPrefix() => $@"Local\SystemaTests.ReleaseNaps.{Guid.NewGuid():N}";

    [Fact]
    public void AListeningCopyReleasesAndConfirms()
    {
        string prefix = TestPrefix();
        int released = 0;
        Assert.True(NapReleaseSignal.ListenOn(prefix, () => Interlocked.Increment(ref released)));

        Assert.True(NapReleaseSignal.RequestAndWait(prefix, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref released));

        // And again (a second killer, or a retry).
        Assert.True(NapReleaseSignal.RequestAndWait(prefix, TimeSpan.FromSeconds(5)));
        Assert.Equal(2, Volatile.Read(ref released));
    }

    [Fact]
    public void WithNobodyListeningTheKillerProceedsAtOnce()
    {
        var started = DateTime.UtcNow;
        Assert.False(NapReleaseSignal.RequestAndWait(TestPrefix(), TimeSpan.FromSeconds(5)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));   // no copy running, or one that predates this
    }

    [Fact]
    public void AReleaseThatThrowsStillAnswers()
    {
        string prefix = TestPrefix();
        NapReleaseSignal.ListenOn(prefix, () => throw new InvalidOperationException("engine already gone"));
        Assert.True(NapReleaseSignal.RequestAndWait(prefix, TimeSpan.FromSeconds(5)));
    }

    // ── Every kill path asks first ──────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    private static void AskedBefore(string src, string request, string kill)
    {
        int r = src.IndexOf(request, StringComparison.Ordinal);
        int k = src.IndexOf(kill, r < 0 ? 0 : r, StringComparison.Ordinal);
        Assert.True(r >= 0, $"'{request}' not found");
        Assert.True(k > r, $"'{kill}' must come after the release request");
    }

    [Fact]
    public void TheCrashGuardsRestartAsksFirst() =>
        AskedBefore(Read("src", "Systema", "Core", "CrashGuard.cs"),
                    "NapReleaseSignal.RequestAndWait(TimeSpan.FromSeconds(5));", "System.Diagnostics.Process.Start(");

    [Fact]
    public void TakingOverFromAnUnresponsiveCopyAsksFirst() =>
        AskedBefore(Read("src", "Systema", "Services", "HeartbeatService.cs"),
                    "NapReleaseSignal.RequestAndWait(TimeSpan.FromSeconds(4))", "p.Kill(entireProcessTree: true);");

    [Fact]
    public void InstallingOverARunningCopyAsksFirst() =>
        AskedBefore(Read("src", "Systema", "Services", "SelfInstallService.cs"),
                    "NapReleaseSignal.RequestAndWait(TimeSpan.FromSeconds(4));", "p.Kill();");

    [Fact]
    public void SessionEndLiftsCapsBeforeAnythingSlower()
    {
        string app = Read("src", "Systema", "App.xaml.cs");
        int start = app.IndexOf("protected override void OnSessionEnding(", StringComparison.Ordinal);
        int naps  = app.IndexOf("RestoreNapsOnShutdown();", start, StringComparison.Ordinal);
        int boost = app.IndexOf("EndBoostBeforeExit(", start, StringComparison.Ordinal);
        Assert.True(naps > start && naps < boost, "caps first: a boost left behind is undone at the next start, a cap is not");

        Assert.Contains("NapReleaseSignal.Listen(RestoreNapsOnShutdown);", app);
    }
}
