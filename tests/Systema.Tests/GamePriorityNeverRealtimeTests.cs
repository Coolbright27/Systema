using System.IO;
using Systema.Core;
using Systema.Services;

namespace Systema.Tests;

/// <summary>
/// The game gets the highest priority, never Realtime (user, 2026-11-30), and Launch Boost's
/// "I/O High" finally works (0.7.387). Launch Boost gives a launching app GPU Realtime for 40 s and
/// then puts its originals back; if that app was the game, "Raise game priority" would have recorded
/// Realtime as its original, and Launch Boost's restore would have dragged the game to Normal
/// mid-boost. I/O High was refused (0xC0000061) because nothing switched on the privilege it needs.
/// </summary>
public class GamePriorityNeverRealtimeTests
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

    // ── What's put back is never Realtime ───────────────────────────────────

    [Theory]
    [InlineData(0x100u, 0x20u)]    // Realtime → Normal
    [InlineData(0x80u,  0x80u)]    // High stays High
    [InlineData(0x20u,  0x20u)]
    public void TheRecordedCpuClass_IsNeverRealtime(uint found, uint recorded) =>
        Assert.Equal(recorded, GamePriorityService.NeverRealtime(found));

    [Theory]
    [InlineData(5,    2)]          // Launch Boost's GPU Realtime → Normal
    [InlineData(4,    4)]
    [InlineData(2,    2)]
    [InlineData(null, null)]
    public void TheRecordedGpuLevel_IsNeverRealtime(int? found, int? recorded) =>
        Assert.Equal(recorded, GamePriorityService.NeverRealtimeGpu(found));

    [Fact]
    public void TheGame_IsClaimedBeforeAnythingChanges_AndReleasedAtTheEnd()
    {
        string svc = Src("Services", "GamePriorityService.cs");
        string raiseOne = Body(svc, "private bool RaiseOne(int pid, string name, string why)");
        Assert.Contains("var original = new Original(name, NeverRealtime(GetPriorityClass(h)), ReadIo(h), ReadMemory(h), NeverRealtimeGpu(ReadGpu(h)), h);", raiseOne);
        int record = raiseOne.IndexOf("_raised[pid] = original;", StringComparison.Ordinal);
        int claim  = raiseOne.IndexOf("BoostedGameRegistry.MarkRaisedGame(pid);", StringComparison.Ordinal);
        int raise  = raiseOne.IndexOf("ApplyHigh(h);", StringComparison.Ordinal);
        Assert.True(record > 0 && claim > record && raise > claim, "recorded and claimed before anything changes");
        Assert.Contains("BoostedGameRegistry.ClearRaisedGames();", Body(svc, "public void Restore()"));
    }

    // The game's levels, in one place: the first raise and the keeper both use it.
    [Fact]
    public void ApplyHigh_IsTheHighestBelowRealtime_OnEveryResource()
    {
        string apply = Body(Src("Services", "GamePriorityService.cs"), "private static (bool Cpu, bool Eco, int GpuRc) ApplyHigh(IntPtr h)");
        Assert.Contains("SetPriorityClass(h, HIGH_PRIORITY_CLASS)", apply);
        Assert.Contains("SetEfficiencyModeOff(h)", apply);
        Assert.Contains("int io   = IO_PRIORITY_HIGH;", apply);
        Assert.Contains("MemoryPriority = MEMORY_PRIORITY_NORMAL", apply);
        Assert.Contains("SafeSetGpu(h, D3DKMT_PRIORITY_HIGH)", apply);
        Assert.DoesNotContain("0x100", apply);
    }

    [Fact]
    public void TheRegistry_KnowsTheRaisedGames()
    {
        const int pid = 987_654_321;
        Assert.False(BoostedGameRegistry.IsRaisedGame(pid));
        BoostedGameRegistry.MarkRaisedGame(pid);
        Assert.True(BoostedGameRegistry.IsRaisedGame(pid));
        BoostedGameRegistry.ClearRaisedGames();
        Assert.False(BoostedGameRegistry.IsRaisedGame(pid));
    }

    // ── Launch Boost leaves a raised game alone ─────────────────────────────

    [Theory]
    [InlineData("private void ApplyLaunchBoost(int pid, string name, TaskSleepSettings s, DateTime expiryUtc)")]
    [InlineData("private void ReassertLaunchBoost(int pid, TaskSleepSettings s)")]
    [InlineData("private void RestoreLaunchBoost(int pid, LaunchBoostEntry e)")]
    public void LaunchBoost_StandsBackFromARaisedGame(string method)
    {
        string body = Body(Src("Services", "TaskSleepService.LaunchBoost.cs"), method);
        int check = body.IndexOf("Systema.Core.BoostedGameRegistry.IsRaisedGame(pid)", StringComparison.Ordinal);
        int open  = body.IndexOf("OpenProcess(", StringComparison.Ordinal);
        Assert.True(check > 0 && open > check, "checked before the process is even opened");
    }

    // A race: the game claimed while its launch boost was being applied. The GPU line asks again.
    [Fact]
    public void LaunchBoost_AsksAgainBeforeItsGpuRealtime()
    {
        string apply = Body(Src("Services", "TaskSleepService.LaunchBoost.cs"),
                            "private void ApplyLaunchBoost(int pid, string name, TaskSleepSettings s, DateTime expiryUtc)");
        Assert.Contains("if (s.LaunchBoostGpu && !_gpuBoostDisabledForSession && !Systema.Core.BoostedGameRegistry.IsRaisedGame(pid))", apply);
    }

    // The nap engine knows a game by name or library folder only. A raised game it didn't know
    // would be napped (Idle, efficiency mode, CPU cap) the moment you alt-tab.
    [Fact]
    public void TheNapEngine_NeverNapsARaisedGame()
    {
        string rules = Src("Services", "TaskSleepService.SkipRules.cs");
        int game   = rules.IndexOf("new(\"Game or anti-cheat\", SkipTag.Permanent", StringComparison.Ordinal);
        int raised = rules.IndexOf("new(\"Raised by Game Boost\", SkipTag.Permanent, c => BoostedGameRegistry.IsRaisedGame(c.Proc.Id))", StringComparison.Ordinal);
        int user   = rules.IndexOf("new(\"Windows service\", SkipTag.UserSetting", StringComparison.Ordinal);
        Assert.True(game > 0 && raised > game && user > raised, "right after the game rule, ahead of every rule a user can change");
    }

    // Minecraft for Windows drops itself to Normal each time it comes to the front (seen live on
    // 2026-11-30: Normal → High → Normal → High). A pass 20 s in couldn't hold it; the keeper looks
    // every second for the whole boost, on the handle kept open, and the rules decide.
    [Fact]
    public void TheKeeper_HoldsTheGameAtHigh_ForTheWholeBoost()
    {
        string svc = Src("Services", "GamePriorityService.cs");
        Assert.Equal(1000, GamePriorityService.KeepEveryMs);
        Assert.Contains("_keeper ??= new System.Threading.Timer(_ => Keep(), null, KeepEveryMs, KeepEveryMs);",
                        Body(svc, "public void BeginSession()"));

        string keep = Body(svc, "private void Keep()");
        Assert.Contains("if (!Monitor.TryEnter(_gate)) return;", keep);   // never queues thread-pool threads
        Assert.Contains("if (!_open) return;", keep);
        Assert.Contains("GamePriorityRules.DecideKeep(new GameKeepFacts(Closed: closed, AtHigh: now == HIGH_PRIORITY_CLASS))", keep);
        Assert.Contains("ApplyHigh(o.Handle);", keep);
        Assert.Contains("BoostedGameRegistry.UnmarkRaisedGame(pid);", keep);   // a closed one is let go
        Assert.DoesNotContain("OpenProcess(", keep);                           // the kept handle, not a new one each second

        // A later pass leaves what's raised to the keeper.
        Assert.Contains("if (_raised.ContainsKey(pid)) continue;", Body(svc, "public int Raise(int gamePid, string gameName)"));
        Assert.DoesNotContain("KeepRaised(", svc);
    }

    // The keeper stops before anything is put back, so it can't raise the game again after the boost.
    [Fact]
    public void TheKeeper_StopsBeforeTheOriginalsArePutBack()
    {
        string restore = Body(Src("Services", "GamePriorityService.cs"), "public void Restore()");
        int closed  = restore.IndexOf("_open = false;", StringComparison.Ordinal);
        int stopped = restore.IndexOf("keeper?.Dispose();", StringComparison.Ordinal);
        int putBack = restore.IndexOf("SetPriorityClass(h, o.CpuClass);", StringComparison.Ordinal);
        Assert.True(closed > 0 && stopped > closed && putBack > stopped);
        Assert.Contains("finally { CloseHandle(h); }", restore);
    }

    // ── The network step ───────────────────────────────────────────────────

    // Windows refuses a QoS policy name with \ ( ) / # * [ ] in it ("Invalid parameter"), checked
    // on the dev PC: "Policy name may not contain any of the following symbols". 0.7.385-0.7.388
    // named it "... (Minecraft.Windows.exe)", so the network step never worked.
    [Theory]
    [InlineData("Minecraft.Windows.exe", "Systema - Raise game priority - Minecraft.Windows.exe")]
    [InlineData("Game (x64).exe",        "Systema - Raise game priority - Game _x64_.exe")]
    [InlineData("a\\b/c#d*e[f]g.exe",    "Systema - Raise game priority - a_b_c_d_e_f_g.exe")]
    public void TheNetworkPolicyName_IsOneWindowsAccepts(string program, string expected)
    {
        string name = GamePriorityService.NetworkPolicyName(program);
        Assert.Equal(expected, name);
        Assert.True(name.IndexOfAny(@"\()/#*[]".ToCharArray()) < 0);
        Assert.StartsWith(GamePriorityService.NetworkPolicyPrefix, name);   // still removed by prefix
    }

    [Fact]
    public void TheNetworkPolicy_UsesThatName()
    {
        string raise = Body(Src("Services", "GamePriorityService.cs"), "private void RaiseNetwork(string program)");
        Assert.Contains("string policy = NetworkPolicyName(program);", raise);
        Assert.Contains("inst[\"Name\"]                      = policy;", raise);
        Assert.Contains("NetworkPolicyNames(\"ActiveStore\").Contains(policy)", raise);
        Assert.DoesNotContain("({program})", raise);
    }

    // ── Launch Boost's I/O High works ───────────────────────────────────────

    [Fact]
    public void LaunchBoost_SwitchesOnThePrivilege_ForIoHigh()
    {
        string lb = Src("Services", "TaskSleepService.LaunchBoost.cs");
        Assert.DoesNotContain("SetIoPriorityLevel(h, IO_PRIORITY_HIGH)", lb);   // the call Windows refused
        string set = Body(lb, "private static void SetIoPriorityHigh(IntPtr h)");
        Assert.Contains("Systema.Core.TokenPrivileges.Enable(\"SeIncreaseBasePriorityPrivilege\")", set);
        Assert.Contains("Launch Boost: Windows refused I/O priority High", set);   // a refusal left is logged
    }
}
