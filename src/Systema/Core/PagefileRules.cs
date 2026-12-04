// ════════════════════════════════════════════════════════════════════════════
// PagefileRules.cs  ·  What Auto Pilot does with the page file, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// Systema only read the first line of Windows' page-file list, and always wrote back a single
// page file on C:. So a page file someone had moved to another drive (usually to keep a small
// C: from filling up) read as "not set" when it was on "Windows decides" or smaller than the
// recommendation, and Auto Pilot replaced it with one on C:. The free-space check also counted
// the current C: page file as used space, so it could refuse a size that would fit (audit #56).
//
// Now Windows' whole list is read (PagefileList), and these rules decide. FIRST MATCH WINS, and
// the rule's name is the reason. Pure, so every rule is unit-tested (PagefileRulesTests). The
// Memory page's own Apply changes only the system drive's page file and keeps the others.
//
// RELATED FILES
//   Services/MemoryService.cs          — reads the facts, writes Windows' list
//   ViewModels/DashboardViewModel.cs   — Auto Pilot's line, its pass, and the Home suggestion
//   ViewModels/MemoryViewModel.cs      — the Memory page's page file row
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>One line of Windows' page-file list (PagingFiles), like "D:\pagefile.sys 16384 16384".</summary>
internal readonly record struct PagefileEntry(char Drive, string Path, int InitialMb, int MaximumMb)
{
    /// <summary>"?:\pagefile.sys": Windows manages the page file on every drive.</summary>
    public bool AnyDrive => Drive == '?';

    /// <summary>"Windows decides" for this drive (no sizes, or 0 0).</summary>
    public bool SystemManaged => InitialMb <= 0 && MaximumMb <= 0;

    /// <summary>On a real drive other than <paramref name="systemDrive"/>.</summary>
    public bool OnOtherDrive(char systemDrive) => !AnyDrive && char.ToUpperInvariant(Drive) != char.ToUpperInvariant(systemDrive);
}

/// <summary>Reading and writing Windows' page-file list.</summary>
internal static class PagefileList
{
    /// <summary>The list's lines as entries. A line that can't be read is skipped.</summary>
    public static List<PagefileEntry> Parse(IEnumerable<string>? lines)
    {
        var list = new List<PagefileEntry>();
        foreach (var raw in lines ?? Enumerable.Empty<string>())
        {
            var parts = (raw ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].Length < 3 || parts[0][1] != ':') continue;
            int init = parts.Length >= 3 && int.TryParse(parts[1], out int i) ? i : 0;
            int max  = parts.Length >= 3 && int.TryParse(parts[2], out int m) ? m : 0;
            list.Add(new PagefileEntry(char.ToUpperInvariant(parts[0][0]), parts[0], init, max));
        }
        return list;
    }

    /// <summary>One entry in Windows' own format.</summary>
    public static string Format(PagefileEntry e) => e.AnyDrive ? e.Path : $"{e.Path} {e.InitialMb} {e.MaximumMb}";

    /// <summary>
    /// The list to write when a size is set on the system drive (0 = Windows decides there):
    ///   1. Page files on other drives are kept: they were put there on purpose.
    ///   2. "Windows decides" with nothing on other drives is Windows' own default, managed for
    ///      every drive.
    ///   3. Otherwise the system drive's line is set and the "manage every drive" switch goes off.
    /// </summary>
    public static (List<string> Lines, bool AutomaticForAllDrives) NewList(IReadOnlyList<PagefileEntry> existing,
                                                                           char systemDrive, int initialMb, int maximumMb)
    {
        var others = existing.Where(e => e.OnOtherDrive(systemDrive)).ToList();
        if (initialMb <= 0 && maximumMb <= 0 && others.Count == 0)
            return (new List<string> { @"?:\pagefile.sys" }, true);

        var lines = new List<string>
        {
            initialMb <= 0 && maximumMb <= 0
                ? $@"{systemDrive}:\pagefile.sys 0 0"
                : $@"{systemDrive}:\pagefile.sys {initialMb} {maximumMb}",
        };
        lines.AddRange(others.Select(Format));
        return (lines, false);
    }

    /// <summary>The page file in words for the Memory page: "16 GB fixed on C:", "Windows decides
    /// on D:", "16 GB fixed on C:, Windows decides on D:".</summary>
    public static string Describe(IReadOnlyList<PagefileEntry> entries, bool automaticForAllDrives)
    {
        if (automaticForAllDrives || entries.Any(e => e.AnyDrive)) return "Windows decides";
        if (entries.Count == 0) return "None";
        return string.Join(", ", entries.Select(e => e.SystemManaged
            ? $"Windows decides on {e.Drive}:"
            : $"{Gb(e.InitialMb)} fixed on {e.Drive}:"));
    }

    private static string Gb(int mb) => mb % 1024 == 0 ? $"{mb / 1024} GB" : $"{mb / 1024.0:0.#} GB";
}

/// <summary>What the rules know about this PC's page file.</summary>
internal readonly record struct PagefileFacts(
    /// <summary>Windows' list now.</summary>
    IReadOnlyList<PagefileEntry> Entries,
    /// <summary>"Automatically manage paging file size for all drives" is on.</summary>
    bool AutomaticForAllDrives,
    /// <summary>The drive Windows is on ('C').</summary>
    char SystemDrive,
    /// <summary>The size Systema recommends for this PC's RAM.</summary>
    int RecommendedMb,
    long RamMb,
    /// <summary>Room on the system drive for a page file: free space plus what its current page
    /// file already takes, since that space comes back when it's replaced.</summary>
    long RoomMb);

internal enum PagefileAction
{
    /// <summary>Done: nothing to change.</summary>
    Nothing,
    /// <summary>Done: left as it is on purpose (the detail says why).</summary>
    LeaveAlone,
    /// <summary>Set the recommended size on the system drive.</summary>
    Apply,
}

/// <summary>Auto Pilot's answer: what to do, the size to set, and the checklist line.</summary>
internal readonly record struct PagefileDecision(PagefileAction Action, string Rule, int SizeMb, string Detail)
{
    public bool IsDone => Action != PagefileAction.Apply;
}

internal static class PagefileRules
{
    /// <summary>A page file this close to the recommendation counts as big enough.</summary>
    public const int SlackMb = 512;
    /// <summary>Room kept free on the system drive beyond the page file itself.</summary>
    public const int HeadroomMb = 2048;

    private sealed record Rule(string Name, Func<PagefileFacts, bool> Applies, PagefileAction Action,
                               Func<PagefileFacts, string> Detail);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. On another drive               → left where you put it (also covers more than one)
    ///   2. Already big enough             → nothing to do
    ///   3. Not enough room on the drive   → left as it is, and the line says why
    ///   4. Set the recommended size       → set it on the system drive
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("On another drive",
            f => f.Entries.Any(e => e.OnOtherDrive(f.SystemDrive)),
            PagefileAction.LeaveAlone,
            f => $"{PagefileList.Describe(f.Entries, false)}, left where you put it"),

        new("Already big enough",
            f => SystemDriveFixedMb(f) is int mb && mb >= f.RecommendedMb - SlackMb,
            PagefileAction.Nothing,
            f => $"{Gb(SystemDriveFixedMb(f)!.Value)} on {f.SystemDrive}: (based on your {RamGb(f.RamMb)} RAM)"),

        new("Not enough room on the drive",
            f => f.RoomMb < f.RecommendedMb + HeadroomMb,
            PagefileAction.LeaveAlone,
            f => $"Left as it is: not enough free space on {f.SystemDrive}: for {Gb(f.RecommendedMb)}"),

        new("Set the recommended size",
            _ => true,
            PagefileAction.Apply,
            f => $"Set to {Gb(f.RecommendedMb)} on {f.SystemDrive}: (based on your {RamGb(f.RamMb)} RAM)"),
    };

    /// <summary>Installed RAM as people know it: 16200 MB is "16 GB".</summary>
    private static string RamGb(long mb) => $"{Math.Round(mb / 1024.0)} GB";

    /// <summary>The fixed size on the system drive, null when it isn't a fixed one there.</summary>
    private static int? SystemDriveFixedMb(PagefileFacts f)
    {
        if (f.AutomaticForAllDrives) return null;
        var mine = f.Entries.Where(e => !e.AnyDrive && !e.OnOtherDrive(f.SystemDrive)).ToList();
        return mine.Count == 1 && !mine[0].SystemManaged ? mine[0].InitialMb : null;
    }

    private static string Gb(long mb) => mb % 1024 == 0 ? $"{mb / 1024} GB" : $"{mb / 1024.0:0.#} GB";

    /// <summary>The rule names, in order (pinned by PagefileRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static PagefileDecision Decide(PagefileFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name, f.RecommendedMb, rule.Detail(f));
        return new(PagefileAction.Nothing, "", f.RecommendedMb, "");   // unreachable: the last rule always applies
    }
}
