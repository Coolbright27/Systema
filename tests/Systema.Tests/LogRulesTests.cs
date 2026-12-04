// LogRulesTests.cs
//
// The user, 2026-11-29: make the log hold more (800 lines), show errors, and add a switch to turn
// it off, on by default, under "Copy diagnostic report", with that button greyed out while the log
// is off. What's kept and written is Core/LogRules.cs. The report used to hold 200 lines and 10
// errors, and never showed warnings, which is how most problems are logged.
//
// These tests never flip the real logger: it's one shared instance writing to this PC's log.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class LogRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "The log is turned off", "The log is on",
    }, LogRules.RuleNames.ToArray());

    [Theory]
    [InlineData(false, false, false, "The log is turned off")]
    [InlineData(true,  true,  true,  "The log is on")]
    public void Decide(bool logOn, bool keep, bool write, string rule)
    {
        var d = LogRules.Decide(new LogFacts(logOn));
        Assert.Equal((keep, write, rule), (d.Keep, d.Write, d.Rule));
    }

    [Fact]
    public void AReportHolds800LinesAndTheErrorsAndWarnings()
    {
        Assert.Equal(800, LogRules.ReportLines);
        Assert.Equal(25,  LogRules.ReportErrors);
        Assert.Equal(50,  LogRules.ReportWarnings);
    }

    // ── Pinned in the source ────────────────────────────────────────────────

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

    private static readonly string Logger = Read("Services", "LoggerService.cs");

    [Fact]
    public void EveryLineGoesThroughTheRules_AndTodayStillHearsIt()
    {
        string log = Body(Logger, "public void Log(LogLevel level, string source, string message, Exception? ex = null)");
        int decide = log.IndexOf("var decision = _decision;", StringComparison.Ordinal);
        int keep   = log.IndexOf("if (decision.Keep)", StringComparison.Ordinal);
        int write  = log.IndexOf("if (decision.Write)", StringComparison.Ordinal);
        int feed   = log.IndexOf("var listeners = EntryLogged;", StringComparison.Ordinal);
        Assert.True(decide > 0 && keep > decide && write > keep && feed > write);
        // The Today list hears every line whatever the log does: nothing gates the listeners.
        Assert.DoesNotContain("if (decision", log[feed..]);

        Assert.Contains("if (!_decision.Write) return;", Body(Logger, "public void LogChange(string action, string detail)"));
    }

    [Fact]
    public void TheLogIsReadBeforeTheFirstLine_FromTheSettingTheSwitchSaves()
    {
        Assert.Contains("private volatile LogDecision _decision = LogRules.Decide(new LogFacts(ReadLogSetting()));", Logger);
        Assert.Equal(nameof(SettingsService.LoggingEnabled), LoggerService.LogSettingName);
        Assert.Contains($"private const string RegistryKey = @\"{LoggerService.SettingsKey}\";", Read("Services", "SettingsService.cs"));
        Assert.Contains("ReadBool(nameof(LoggingEnabled), defaultValue: true)", Read("Services", "SettingsService.cs"));   // on by default
    }

    [Fact]
    public void TheReportsHoldWhatTheRulesSay()
    {
        Assert.Contains("public string GetDiagnosticsReport(int errorCount = LogRules.ReportErrors, int warningCount = LogRules.ReportWarnings,", Logger);
        Assert.Contains("var warnings = GetLastWarnings(warningCount);", Logger);
        Assert.Contains("GetRecentLog(LogRules.ReportLines)", Body(Logger, "public string GenerateCrashReport(Exception? ex, string context = \"Unhandled Exception\")"));
        Assert.Contains("LoggerService.Instance.GetDiagnosticsReport();", Read("Views", "DiagnosticsReportWindow.xaml.cs"));
        Assert.DoesNotContain("errorCount: 10, logLines: 200", Read("Views", "DiagnosticsReportWindow.xaml.cs"));
    }

    [Fact]
    public void TheSwitchSitsUnderTheReport_AndGreysItsButtonOut()
    {
        string page = Read("Views", "SettingsView.xaml");
        int report = page.IndexOf("Header=\"Diagnostic report\"", StringComparison.Ordinal);
        int keep   = page.IndexOf("Header=\"Keep a log\"", StringComparison.Ordinal);
        int reset  = page.IndexOf("Header=\"Reset all settings\"", StringComparison.Ordinal);
        Assert.True(report > 0 && keep > report && reset > keep, "Keep a log goes right under the diagnostic report");
        Assert.Contains("IsChecked=\"{Binding LoggingEnabled, Mode=TwoWay}\"", page[keep..reset]);
        Assert.Contains("{Binding IsLogOff, Converter={StaticResource GlobalBoolToVis}}", page[report..keep]);

        string vm = Read("ViewModels", "SettingsViewModel.cs");
        Assert.Contains("[RelayCommand(CanExecute = nameof(LoggingEnabled))]\n    private void OpenDiagnostics()", vm);
        Assert.Contains("[NotifyCanExecuteChangedFor(nameof(OpenDiagnosticsCommand))]", vm);
        Assert.Contains("LoggerService.Instance.Enabled = value;", Body(vm, "partial void OnLoggingEnabledChanged(bool value)"));
        Assert.Contains("_loggingEnabled           = _settings.LoggingEnabled;", vm);
    }

    [Fact]
    public void TheActivityLogShowsErrorsAndWarnings()
    {
        string window = Read("Views", "DiagnosticsReportWindow.xaml.cs");
        Assert.Contains("LogLevel.Error => all.Where(e => e.Level >= LogLevel.Error)", window);   // fatal errors too
        Assert.Contains("int warnCount  = all.Count(e => e.Level == LogLevel.Warning);", window);
    }
}
