using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Systema.Controls;
using Systema.Models;
using Systema.Services;
using Systema.Views;

namespace Systema.Tests;

/// <summary>
/// The DNS card (0.7.391) lists what's in use for both families, the way Windows Settings lists an
/// adapter's DNS ("IPv4 DNS servers", "IPv6 DNS servers", each marked Encrypted or Unencrypted), and
/// says what the picked choice sets. It used to show one IPv4 line. Rendered off-screen from the real
/// page; set SYSTEMA_RENDER_PREVIEW to a folder to also save dark and light PNGs of the card.
/// </summary>
[Collection(nameof(PageRenderCollection))]
public class DnsCardRenderTests
{
    [Fact]
    public void TheCard_ListsIpv4AndIpv6_AndWhatTheChoiceSets()
    {
        PageRender.OnSta(() =>
        {
            PageRender.UseTheme();
            var page = new ToolsView { DataContext = FakeToolsPage.Sample() };
            var card = Card(PageRender.Host(page));
            var texts = PageRender.Texts(card);

            Assert.Contains("Current DNS on Wi-Fi", texts);
            Assert.Contains("IPv4 DNS servers", texts);
            Assert.Contains(FakeToolsPage.V4, texts);
            Assert.Contains("IPv6 DNS servers", texts);
            Assert.Contains(FakeToolsPage.V6, texts);
            Assert.Contains(FakeToolsPage.Summary, texts);
            Assert.Contains("Cloudflare (Recommended)", texts);   // the picker starts on the recommended one

            // Each value sits beside its label, on the same line, the way Settings lists them.
            foreach (var (label, value) in new[] { ("IPv4 DNS servers", FakeToolsPage.V4), ("IPv6 DNS servers", FakeToolsPage.V6) })
            {
                var l = Text(card, label);
                var v = Text(card, value);
                Point lp = l.TranslatePoint(new Point(0, 0), card), vp = v.TranslatePoint(new Point(0, 0), card);
                Assert.Equal(lp.Y, vp.Y, 1);
                Assert.True(vp.X >= lp.X + l.ActualWidth, $"{value} is beside {label}");
            }
        });
    }

    [Fact]
    public void Preview()
    {
        if (PageRender.PreviewDir is not { } dir) return;
        PageRender.OnSta(() =>
        {
            foreach (var (palette, file) in new[] { ("Palette.Dark.xaml", "dns-card-dark.png"), ("Palette.Light.xaml", "dns-card-light.png") })
            {
                PageRender.UseTheme(palette);
                var page = new ToolsView { DataContext = FakeToolsPage.Sample() };
                PageRender.SavePng(Card(PageRender.Host(page)), Path.Combine(dir, file));
            }
        });
    }

    // A failed repair on System tweaks says why, under the card's status line (0.7.392, audit #59).
    [Fact]
    public void AFailedRepair_ShowsItsNote()
    {
        PageRender.OnSta(() =>
        {
            PageRender.UseTheme();
            string note = Systema.ViewModels.ToolsViewModel.RepairNote("Access is denied.");
            var page = new ToolsView { DataContext = new FakeToolsPage { PreviewRepairNote = note } };
            var card = Card(PageRender.Host(page), "Block preview updates");
            var shown = PageRender.Tree(card).OfType<TextBlock>().First(t => t.Text == note);
            Assert.Equal(Visibility.Visible, shown.Visibility);
            Assert.Contains("Preview updates are allowed", PageRender.Texts(card));   // the real state, beside it

            if (PageRender.PreviewDir is { } dir)
                PageRender.SavePng(card, Path.Combine(dir, "repair-note-dark.png"));
        });
    }

    private static SettingsCard Card(FrameworkElement root, string header = "DNS switcher") =>
        PageRender.Tree(root).OfType<SettingsCard>().First(c => c.Header as string == header);

    private static TextBlock Text(FrameworkElement root, string text) =>
        PageRender.Tree(root).OfType<TextBlock>().First(t => t.Text == text);
}

/// <summary>The DNS card's half of ToolsViewModel, with what the dev PC showed (Cloudflare on Wi-Fi).</summary>
public sealed class FakeToolsPage
{
    public const string V4      = "1.1.1.1, 1.0.0.1 (Encrypted)";
    public const string V6      = "2606:4700:4700::1111, 2606:4700:4700::1001 (Encrypted)";
    public const string Summary = "IPv4 1.1.1.1 and 1.0.0.1, IPv6 2606:4700:4700::1111 and 2606:4700:4700::1001. Encrypted (DNS over HTTPS).";

    public ObservableCollection<DnsProfile> DnsProfiles { get; } = new(DnsService.Profiles);
    public DnsProfile? SelectedDnsProfile { get; set; }
    public string CurrentDnsAdapter  { get; set; } = "Current DNS on Wi-Fi";
    public string CurrentDnsV4       { get; set; } = V4;
    public string CurrentDnsV6       { get; set; } = V6;
    public string SelectedDnsSummary { get; set; } = Summary;
    public bool   IsDnsLoading       { get; set; }
    public bool   IsAutoPilotActive  { get; set; }

    // "Block preview updates" with a failed repair (0.7.392)
    public bool   BlockPreviewUpdates     { get; set; }
    public bool   IsPreviewUpdatesLoading { get; set; }
    public string PreviewRepairNote       { get; set; } = "";
    public bool   HasPreviewRepairNote    => PreviewRepairNote.Length > 0;

    public static FakeToolsPage Sample()
    {
        var f = new FakeToolsPage();
        f.SelectedDnsProfile = f.DnsProfiles[0];
        return f;
    }
}
