// FrameGenerationHagsTests.cs
//
// #38  Home suggested turning Hardware-accelerated GPU scheduling off on every PC, and the Graphics
//      card said "Recommended: Off". DLSS Frame Generation needs it, so on a GeForce RTX 40 or 50
//      following the advice greyed Frame Generation out in games. Now on those cards the card says
//      "Recommended: On" and Home asks only about windowed game optimizations.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class FrameGenerationHagsTests
{
    [Theory]
    [InlineData("NVIDIA GeForce RTX 4070 Laptop GPU",                 true)]
    [InlineData("NVIDIA GeForce RTX 4090",                            true)]
    [InlineData("NVIDIA GeForce RTX 4060 Ti",                         true)]
    [InlineData("NVIDIA GeForce RTX 4080 SUPER",                      true)]
    [InlineData("NVIDIA GeForce RTX 5080",                            true)]
    [InlineData("NVIDIA GeForce RTX 5050 Laptop GPU",                 true)]
    [InlineData("NVIDIA RTX 4000 Ada Generation",                     true)]
    [InlineData("NVIDIA RTX 2000 Ada Generation Laptop GPU",          true)]
    [InlineData("NVIDIA RTX PRO 6000 Blackwell Workstation Edition",  true)]
    [InlineData("NVIDIA GeForce RTX 3080",                            false)]
    [InlineData("NVIDIA GeForce RTX 3050 Laptop GPU",                 false)]
    [InlineData("NVIDIA GeForce GTX 1660 SUPER",                      false)]
    [InlineData("NVIDIA Quadro RTX 4000",                             false)]   // Turing
    [InlineData("NVIDIA RTX A4000",                                   false)]   // Ampere
    [InlineData("",                                                   false)]
    [InlineData(null,                                                 false)]
    public void CardsWithFrameGeneration(string? name, bool expected) =>
        Assert.Equal(expected, RecommendationRules.HasFrameGeneration(name));

    [Fact]
    public void TheGraphicsCardsPillFollowsTheGpu()
    {
        var frameGen = new PcProfile(IsLaptop: false, RamMb: 32_768, HasNvidiaGpu: true, HasIntelIgpu: false,
                                     IsHybridCpu: false, HasFrameGenerationGpu: true);
        var other    = frameGen with { HasFrameGenerationGpu = false };

        Assert.True(RecommendationRules.WantsHagsOn(frameGen));
        Assert.False(RecommendationRules.WantsHagsOn(other));
        Assert.Equal("Recommended: On",  RecommendationRules.For("Hags", frameGen).Badge);
        Assert.Contains("Frame Generation", RecommendationRules.For("Hags", frameGen).Why);
        Assert.Equal("Recommended: Off", RecommendationRules.For("Hags", other).Badge);
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void HomeOnlyAsksAboutWindowedOptimizationsOnThoseCards()
    {
        string home = Read("ViewModels", "DashboardViewModel.cs");
        Assert.Contains("RecommendationRules.WantsHagsOn(pc)", home);
        Assert.Contains("Label = \"Windowed game optimizations\"", home);

        // Its fix turns off windowed optimizations only, never GPU scheduling.
        int meta = home.IndexOf("[\"Windowed game optimizations\"] = (", StringComparison.Ordinal);
        Assert.True(meta > 0, "the checklist item has no fix");
        int next = home.IndexOf("}),", meta, StringComparison.Ordinal);
        string fix = home[meta..next];
        Assert.Contains("SetWindowedOptimizations(false)", fix);
        Assert.DoesNotContain("SetHags", fix);
    }

    [Fact]
    public void TheProfileReadsTheNvidiaCardsName()
    {
        string rules = Read("Core", "RecommendationRules.cs");
        Assert.Contains("frameGen = adapters.Any(a => RecommendationRules.HasFrameGeneration(a.DriverDesc));", rules);
    }
}
