// GameBoostMemoryTests.cs
//
// #30  Game Boost's memory cleanup ended with a standby-list purge whose command values were wrong:
//      1 is "capture and reset accessed bits" and 2 is MemoryEmptyWorkingSets, which trims EVERY
//      process, dwm and the game included. It never ran (the privilege it needs is never turned
//      on), while the log said "System standby list purged". Made to work, it would only throw
//      away Windows' file cache, the game's just-loaded files with it, for nothing: standby memory
//      is already given to the game the moment it asks. So it's gone; the trim stays.

using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Systema.Tests;

public class GameBoostMemoryTests
{
    private static string Booster()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(dir, "src", "Systema", "Services", "GameBoosterService.cs"));
    }

    private static string Code(string src) =>
        string.Join("\n", src.Replace("\r\n", "\n").Split('\n')
                             .Select(l => { int c = l.IndexOf("//", StringComparison.Ordinal); return c >= 0 ? l[..c] : l; }));

    [Fact]
    public void TheBoostNoLongerPurgesTheStandbyList()
    {
        string code = Code(Booster());
        Assert.DoesNotContain("NtSetSystemInformation", code);
        Assert.DoesNotContain("SystemMemoryListInformation", code);
        Assert.DoesNotContain("MemoryPurgeStandbyList", code);
        Assert.DoesNotContain("standby list purged", code);   // the log line that claimed it ran
    }

    [Fact]
    public void TheTrimItselfStays()
    {
        string code = Code(Booster());
        Assert.Contains("EmptyWorkingSet(h);", code);
        Assert.Contains("TrimSkipReason(facts) != null", code);
    }
}
