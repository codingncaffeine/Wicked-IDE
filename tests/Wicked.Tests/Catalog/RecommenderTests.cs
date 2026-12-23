using Wicked.Core.Catalog;
using Wicked.Core.Hardware;

namespace Wicked.Tests;

/// <summary>
/// The expectation table was worked out by hand from the formula (weights + cache at the context, times 1.10, against the
/// memory), not copied from the program's output. See <see cref="CatalogTestData"/> for the models; the cache costs 128 KiB per
/// token for the dense ones, so 16k of context is 2 GiB.
/// </summary>
public sealed class RecommenderTests
{
    private static readonly ModelCatalog Catalog = CatalogTestData.Catalog();

    private static string Summary(IReadOnlyList<Pick> picks) => string.Join(" | ", picks.Select(p =>
        $"{string.Join("+", new[] { p.Kind }.Concat(p.AlsoFor))}:{p.Model.Id}:{p.Tier.Quant}:{p.Context}{(p.Companion is { } c ? "+" + c.Model.Id : "")}"));

    [Theory]
    // The budget is the card less the desktop's share (the larger of 1.5 GiB or a tenth) and what stays free once a model is
    // loaded (a sixth, 1 to 3 GiB): 8 → 5.17, 10.8 → 7.5, 12 → 8.5, 16 → 11.73, 24 → 18.6 GiB. Counting the whole card called
    // models "fits" that crashed on a 16 GB card (2026-10-21).
    // 8 GiB: the 4B with 32k needs 6.27 at Q8 and 5.17 (a hair over) at Q6, so Q4 (4.4); nothing fits beside it.
    [InlineData(8.0, 16L, "Everyday+Coding:small:Q4_K_M:32768 | Fast:tiny:Q8_0:32768")]
    // 10.8 GiB: the 4B at Q8 (6.27) leaves too little for fim-small (2.17); at Q6 both fit, and the 4B keeps its 32k.
    [InlineData(10.8, 32L, "Everyday+Coding:small:Q6_K:32768+fim-small | Fast:tiny:Q8_0:32768")]
    // 12 GiB: the 4B at Q8 with fim-small; the 14B would have 24 of 32 layers on the GPU, too few for the Big pick.
    [InlineData(12.0, 32L, "Everyday+Coding:small:Q8_0:32768+fim-small | Fast:tiny:Q8_0:32768")]
    // 16 GiB: the 14B at Q4 needs 11.0 at 16k; there is no room beside it and no smaller quant good enough.
    [InlineData(16.0, 64L, "Everyday+Coding:mid-new:Q4_K_M:16384 | Fast:tiny:Q8_0:32768")]
    // 24 GiB: the MoE at Q4 needs 20.35 and the 32B 22.0 (27 of 32 layers on the GPU); the 14B at Q6 has room for 32k (16.5), 16k beside fim-small.
    [InlineData(24.0, 64L, "Everyday+Coding:mid-new:Q6_K:16384+fim-small | Fast:tiny:Q8_0:32768")]
    public void PicksForPlantedGpus(double vram, long ram, string expected) =>
        Assert.Equal(expected, Summary(Recommender.Recommend(CatalogTestData.Machine(vram, ram), Catalog)));

    [Fact]
    public void ACpuOnlyBoxGetsTheMixtureOfExpertsModelAndASmallFastOne()
    {
        // 36 GiB of RAM leaves a 25 GiB budget: the MoE at Q4 (20.35 needed) fits with 32k of room; the dense models are over the 9B-active limit.
        var picks = Recommender.Recommend(CatalogTestData.Machine(null, 36), Catalog);

        Assert.Equal("Everyday+Coding:coder-moe:Q4_K_M:32768 | Fast:tiny:Q8_0:32768", Summary(picks));
        Assert.Contains("Runs on your CPU", picks[0].Reason, StringComparison.Ordinal);
        Assert.Contains("completes code", picks[0].Reason, StringComparison.Ordinal);
        Assert.Null(picks[0].Companion);
    }

    [Fact]
    public void AnAppleChipUsesItsUnifiedMemoryOnceWithNoOffload()
    {
        // 24 GiB of GPU memory (a 32 GB Mac) less the 3 that stay free, and no extra RAM budget: 21 holds the 14B at Q8 with 32k (19.8) and the MoE with 16k (20.35).
        var picks = Recommender.Recommend(CatalogTestData.Machine(24, 32, GpuVendor.Apple), Catalog);

        Assert.Equal("Everyday:mid-new:Q8_0:32768 | Coding:coder-moe:Q4_K_M:16384 | Fast:tiny:Q8_0:32768", Summary(picks));
    }

    [Theory]
    // Integrated graphics that report a little memory of their own (0.5, 2 GiB) and a 3 GiB card: under the 2 GiB a model
    // may use once the desktop has its share, so the machine is judged by its RAM, exactly as one with no card. Before,
    // a model small enough for that sliver of video memory (the tiny one) was dropped for fitting too well.
    [InlineData(0.5)]
    [InlineData(2.0)]
    [InlineData(3.0)]
    public void ACardTooSmallToCountIsJudgedByItsRamLikeAMachineWithoutOne(double vram)
    {
        // A 0.2 GiB model beside the others: small enough to sit whole in what a 3 GiB card has left, which is what got it dropped.
        var nano = CatalogTestData.Model("nano", new(2026, 5, 1), new(Fast: 95), CatalogTestData.Small, new(0.3), [Capability.Chat, Capability.Tools], 32768, CatalogTestData.Tier("Q8_0", 0.2));
        var catalog = Catalog with { Families = [.. Catalog.Families, new CatalogFamily("nano", "Nano", "Tests", null, [nano])] };
        var none = Summary(Recommender.Recommend(CatalogTestData.Machine(null, 36), catalog));
        var small = Recommender.Recommend(CatalogTestData.Machine(vram, 36), catalog);

        Assert.Equal("Everyday+Coding:coder-moe:Q4_K_M:32768 | Fast:nano:Q8_0:32768", none);
        Assert.Equal(none, Summary(small));
        Assert.All(small, p => Assert.Contains("Runs on your CPU", p.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void ACardThatHoldsOnlyOneTinyModelIsJudgedByItsRamWhenThatOffersMore()
    {
        // 4 GiB leaves 2.5 for a model: only the tiny one fits there, one card where the same machine without the card gets two.
        var picks = Recommender.Recommend(CatalogTestData.Machine(4, 36), Catalog);

        Assert.Equal("Everyday+Coding:coder-moe:Q4_K_M:32768 | Fast:tiny:Q8_0:32768", Summary(picks));
        Assert.All(picks, p => Assert.DoesNotContain("GPU", p.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void AGpuWithoutKnownMemoryCountsAsCpuOnly()
    {
        var hardware = CatalogTestData.Machine(null, 36) with
        {
            Gpus = [new GpuInfo(GpuVendor.Intel, "Integrated", null, null, null, null, null)],
        };

        Assert.Equal("Everyday+Coding:coder-moe:Q4_K_M:32768 | Fast:tiny:Q8_0:32768", Summary(Recommender.Recommend(hardware, Catalog)));
    }

    [Fact]
    public void ADenseModelWithAFifthOfItsLayersOnTheCpuIsNotOfferedAsTheBiggerPick()
    {
        // 20 GiB of VRAM, 18 of them usable: "big" at Q4 needs 22.0, so it offloads; 18 / (22/32) = 26 of 32 layers (81%) stay on
        // the GPU. Measured, a dense model in that state answers at 6 to 10 tokens a second: it is not recommended, and the
        // quick model takes the third card. (With 30 or 31 of 32 layers on the GPU it is: the 12 and 24 GiB rows above.)
        var picks = Recommender.Recommend(CatalogTestData.Machine(20, 64), Catalog);

        Assert.DoesNotContain(picks, p => p.Kind == PickKind.Big);
        Assert.Equal("mid-new", picks[0].Model.Id);
        Assert.Equal("tiny", picks.Single(p => p.Kind == PickKind.Fast).Model.Id);
    }

    [Fact]
    public void AMixtureOfExpertsModelIsTheBiggerPickOnlyWithAtLeastHalfOfItOnTheGpu()
    {
        // A 16 GiB card (14.4 usable) with 64 GiB of RAM. Measured on such a machine: a 17 GiB mixture-of-experts file answered at
        // 38 tokens a second, a 32 GiB one at 1.5. Both score above the everyday pick; only the first is offered.
        var chat = new[] { Capability.Chat, Capability.Tools };
        var half = CatalogTestData.Model("moe-17", new(2026, 11, 1), new(Everyday: 91, Coding: 92), CatalogTestData.Moe, new(26, 5), chat, 131072, CatalogTestData.Tier("Q4_K_M", 17));
        var third = CatalogTestData.Model("moe-32", new(2026, 12, 1), new(Everyday: 95, Coding: 96), CatalogTestData.Moe, new(35, 3), chat, 131072, CatalogTestData.Tier("Q4_K_M", 32));
        var catalog = CatalogTestData.Catalog();
        catalog = catalog with { Families = [catalog.Families[0] with { Models = [.. catalog.Families[0].Models, half, third] }] };

        var picks = Recommender.Recommend(CatalogTestData.Machine(16, 64), catalog);

        var big = picks.Single(p => p.Kind == PickKind.Big);
        Assert.Equal("moe-17", big.Model.Id);
        Assert.InRange(big.Fit.GpuLayers, 24, 47); // at least half of the 48 layers, not all of them
        // On a card that holds half of the larger one too, the higher score wins.
        var roomy = Recommender.Recommend(CatalogTestData.Machine(24, 64), catalog);
        Assert.Equal("moe-32", roomy.Single(p => p.Kind == PickKind.Big).Model.Id);
    }

    [Fact]
    public void TheNewerReleaseWinsATieAndThenTheIdDoes()
    {
        var picks = Recommender.Recommend(CatalogTestData.Machine(16, 64), Catalog);
        Assert.Equal("mid-new", picks[0].Model.Id);

        var sameDay = CatalogTestData.Catalog() with
        {
            Families = [CatalogTestData.Catalog().Families[0] with { Models = [.. CatalogTestData.Catalog().Families[0].Models.Select(m => m.Id == "mid-new" ? m with { Released = new DateOnly(2026, 3, 1) } : m)] }],
        };
        Assert.Equal("mid", Recommender.Recommend(CatalogTestData.Machine(16, 64), sameDay)[0].Model.Id);
    }

    [Fact]
    public void ReasonsNameTheGpuAndTheContext()
    {
        var picks = Recommender.Recommend(CatalogTestData.Machine(12, 32), Catalog);

        Assert.Equal("Fits your 12 GB GPU with room for 32k context, leaving room for the code completion model below", picks[0].Reason);
        Assert.StartsWith("Small and quick: fits your 12 GB GPU with room for 64k context", picks[1].Reason, StringComparison.Ordinal);
        Assert.Equal("fim-small", picks[0].Companion!.Model.Id);
        Assert.Equal(PickKind.Completion, picks[0].Companion!.Kind);
        Assert.StartsWith("Fills in code as you type in the editor", picks[0].Companion!.Reason, StringComparison.Ordinal);
        Assert.EndsWith("It cannot chat.", picks[0].Companion!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelsWithoutChatAreNeverChatPicksAndEmbeddingsAreIgnored()
    {
        var embed = CatalogTestData.Model("embed", new(2026, 9, 1), new(Everyday: 99, Coding: 99, Fast: 99), CatalogTestData.Small, new(0.3), [Capability.Embeddings], 8192, CatalogTestData.Tier("Q8_0", 0.3));
        var withEmbed = Catalog with { Families = [.. Catalog.Families, new("e", "E", "E", null, [embed])] };

        var picks = Recommender.Recommend(CatalogTestData.Machine(16, 64), withEmbed);

        Assert.DoesNotContain(picks, p => p.Model.Id is "embed" or "fim-small" or "fim-mid");
    }

    [Fact]
    public void WhenNoChatModelFitsTheCompletionModelThatFitsIsAPickOfItsOwn()
    {
        // Only the 14B and 32B chat models: neither fits a 6 GiB card (4.5 GiB to use), so there is no chat pick; fim-small
        // (1.6 GiB) fits alone, fim-mid (8 GiB) does not.
        var bigOnly = Catalog with { Families = [.. Catalog.Families.Select(f => f with { Models = [.. f.Models.Where(m => m.Id is "big" or "mid" or "fim-small" or "fim-mid")] })] };

        var picks = Recommender.Recommend(CatalogTestData.Machine(6, 16), bigOnly);

        Assert.Equal("Completion:fim-small:Q8_0:8192", Summary(picks));
        Assert.EndsWith("It cannot chat or work as the agent.", picks[0].Reason, StringComparison.Ordinal);
        // With a coding pick the completion model rides beside it, never as a pick of its own.
        Assert.DoesNotContain(Recommender.Recommend(CatalogTestData.Machine(16, 64), Catalog), p => p.Kind == PickKind.Completion);
    }

    [Fact]
    public void ATinyMachineStillGetsAnAnswerOrNothingNeverAnException()
    {
        Assert.Empty(Recommender.Recommend(CatalogTestData.Machine(null, 2), Catalog));
        Assert.NotEmpty(Recommender.Recommend(CatalogTestData.Machine(null, 8), Catalog));
    }

    [Fact]
    public void BudgetsFollowTheHardware()
    {
        var gpu = Recommender.BudgetFor(CatalogTestData.Machine(16, 64));
        // A tenth for the desktop, and a sixth that stays free once a model is loaded.
        Assert.Equal(16 * CatalogTestData.Gib / 6, gpu.SpareVramBytes);
        Assert.Equal(16 * CatalogTestData.Gib - 16 * CatalogTestData.Gib / 10 - gpu.SpareVramBytes, gpu.VramBytes);
        Assert.Equal(16 * CatalogTestData.Gib, gpu.CardVramBytes);
        Assert.Equal(8 * CatalogTestData.Gib - 3 * CatalogTestData.Gib / 2 - 8 * CatalogTestData.Gib / 6, Recommender.BudgetFor(CatalogTestData.Machine(8, 16)).VramBytes); // at least 1.5 GiB for the desktop
        // The user's own amount takes the place of the recommended one.
        Assert.Equal(16 * CatalogTestData.Gib - 16 * CatalogTestData.Gib / 10 - 5 * CatalogTestData.Gib, Recommender.BudgetFor(CatalogTestData.Machine(16, 64) with { KeepFreeGb = 5 }).VramBytes);
        Assert.Equal(46 * CatalogTestData.Gib, gpu.RamBytes);
        Assert.Equal(0, Recommender.BudgetFor(CatalogTestData.Machine(24, 32, GpuVendor.Apple)).RamBytes);
        Assert.Equal(0, Recommender.BudgetFor(CatalogTestData.Machine(null, 1)).RamBytes);
    }
}
