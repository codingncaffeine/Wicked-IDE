using Wicked.Core.Catalog;
using Wicked.Core.Chat;
using Wicked.Core.Engines;
using Wicked.Core.Hardware;
using Wicked.Core.Store;

namespace Wicked.Tests.Chat;

public sealed class RunPlannerTests
{
    private const long Gib = 1L << 30;

    private static GgufInfo Gguf(int layers = 32, int kvHeads = 8, int context = 40960) =>
        new("llama", "Test", context, layers, 4096, 32, kvHeads, 128, 128, null, null, null, 15);

    private static StoredModel Model(string repo, string quant, long size, GgufInfo? gguf, string? mmproj = null)
    {
        var path = $"/m/{repo}/{quant}.gguf";
        var variant = new StoredVariant($"{repo}:{quant}", quant, [new StoredFile(path, size, null)], size, mmproj, gguf);
        return new StoredModel(repo, $"/m/{repo}", null, [variant], size);
    }

    private static HardwareInfo Machine(long vram, long ram = 64 * Gib) =>
        new(new CpuInfo("Test CPU", 16, true, false), ram, ram / 2, vram == 0 ? [] : [new GpuInfo(GpuVendor.Nvidia, "Test GPU", vram, vram, "600", new Version(13, 4), "10de:0000")]);

    private static string Render(IEnumerable<StoredModel> models, HardwareInfo? hardware, EngineBackendKind? backend, Func<string, ModelRunSettings>? settings = null, int? max = null) =>
        RunPlanner.Plan(models, null, hardware, backend, settings ?? (_ => new ModelRunSettings()), max).Render();

    [Theory]
    [InlineData(4, 1024)]
    [InlineData(8, 1365)]
    [InlineData(16, 2730)]
    [InlineData(48, 3072)]
    public void ALoadedModelLeavesTheDesktopItsShareOfTheCard(int cardGib, long spareMib) =>
        Assert.Equal(spareMib, SpareVideoMemory.Recommended((long)cardGib << 30) >> 20);

    [Fact]
    public void TheUsersAmountReachesTheEngineTheContextAndTheNumberOfModels()
    {
        StoredModel[] models = [Model("a/chat", "Q4_K_M", 6 * Gib, Gguf(context: 131_072)), Model("a/other", "Q4_K_M", 2 * Gib, Gguf(context: 131_072))];
        RunPlan With(double? gb) => RunPlanner.Plan(models, null, Machine(16 * Gib) with { KeepFreeGb = gb }, EngineBackendKind.Cuda, _ => new ModelRunSettings(), null);
        string Chat(double? gb) => PresetWriter.Render(null, [With(gb).Models[0].Section]);

        Assert.Contains("fit-target = 2730\n", Chat(null), StringComparison.Ordinal);
        Assert.Contains("\nc = 32768\n", Chat(null), StringComparison.Ordinal);
        Assert.Contains("fit-target = 512\n", Chat(0.5), StringComparison.Ordinal);
        // Six GB free: the comfortable context no longer fits, so the engine fits the context itself.
        Assert.Contains("fit-target = 6144\n", Chat(6), StringComparison.Ordinal);
        Assert.DoesNotContain("\nc =", Chat(6), StringComparison.Ordinal);
        Assert.Equal(2, With(0).ModelsMax);
        Assert.Equal(1, With(6).ModelsMax);
        // An amount this card cannot give is not used.
        Assert.Contains("fit-target = 2730\n", Chat(40), StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticDefaultsOnACudaCardLeaveTheLayersToTheEngineAndAskForTheComfortableContext()
    {
        // The engine's --fit places the layers from the memory free when the model loads; Wicked setting them turns that off,
        // and its arithmetic from the card's total memory set them too large (a 99k context and every layer on a card that had
        // 13.6 of its 16 GB free failed to load). A model with memory to spare (5 GiB on a 16 GiB card, trained with 40k) is
        // asked for the comfortable 32k instead of everything it was trained with; that leaves the fit on.
        var text = Render([Model("a/chat", "Q4_K_M", 5 * Gib, Gguf())], Machine(16 * Gib), EngineBackendKind.Cuda);

        Assert.Equal("""
            version = 1

            [*]
            jinja = true
            reasoning-format = deepseek

            [a/chat:Q4_K_M]
            c = 32768
            fit-target = 2730
            flash-attn = on
            model = /m/a/chat/Q4_K_M.gguf
            """.Replace("\r", "", StringComparison.Ordinal) + "\n", text.Replace("\r", "", StringComparison.Ordinal));
    }

    [Fact]
    public void TheEnginesFitMayNotShrinkAChatModelsContextBelowWhatItsBadgePromised()
    {
        // The fit gives up context before it moves a layer off the GPU, down to 4096 tokens unless told otherwise: a 16 GB
        // model on a 16 GB card loaded with 4096 and an agent's reply was cut off in the middle of a tool call. The floor is
        // the context the fit badges are judged at; "c" itself stays unset, so the engine still fits to the memory free.
        var text = Render([Model("a/big", "Q4_K_M", 16 * Gib, Gguf(layers: 64, context: 262_144))], Machine(16 * Gib), EngineBackendKind.Cuda);

        Assert.Contains("fit-ctx = 16384\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\nc =", text, StringComparison.Ordinal);
        Assert.DoesNotContain("n-gpu-layers", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheContextFloorIsNeverMoreThanTheModelWasTrainedWithAndGoesWhenTheUserChoosesAContext()
    {
        var small = Render([Model("a/small", "Q4_K_M", 2 * Gib, Gguf(context: 8192))], Machine(16 * Gib), EngineBackendKind.Cuda);
        Assert.Contains("fit-ctx = 8192\n", small, StringComparison.Ordinal);

        var chosen = Render([Model("a/chat", "Q4_K_M", 5 * Gib, Gguf())], Machine(16 * Gib), EngineBackendKind.Cuda, _ => new ModelRunSettings(ContextSize: 4096));
        Assert.Contains("\nc = 4096\n", chosen, StringComparison.Ordinal);
        Assert.DoesNotContain("fit-ctx", chosen, StringComparison.Ordinal);
    }

    [Fact]
    public void ACompletionModelGetsTheSmallerFloorAndAModelThatDoesNeitherGetsNone()
    {
        Assert.Equal(16384, RunPlanner.ContextFloor(new Wicked.Core.Catalog.ModelUse(true, false), 262_144));
        Assert.Equal(16384, RunPlanner.ContextFloor(new Wicked.Core.Catalog.ModelUse(true, true), 262_144));
        Assert.Equal(8192, RunPlanner.ContextFloor(new Wicked.Core.Catalog.ModelUse(false, true), 32_768));
        Assert.Equal(2048, RunPlanner.ContextFloor(new Wicked.Core.Catalog.ModelUse(false, true), 2048));
        Assert.Null(RunPlanner.ContextFloor(new Wicked.Core.Catalog.ModelUse(false, false), 262_144));
        Assert.Null(RunPlanner.ContextFloor(new Wicked.Core.Catalog.ModelUse(true, false), null));
    }

    [Fact]
    public void ACpuEngineGetsNoGpuLayersAndNoFlashAttentionChoice()
    {
        var text = Render([Model("a/chat", "Q4_K_M", 5 * Gib, Gguf())], Machine(16 * Gib), EngineBackendKind.Cpu);

        Assert.Contains("n-gpu-layers = 0\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("flash-attn", text, StringComparison.Ordinal);
        Assert.DoesNotContain("fit-target", text, StringComparison.Ordinal);
        // On the CPU the fit would take all 40k the model was trained with: RAM holds the comfortable context, so that is asked for.
        Assert.Contains("\nc = 32768\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheComfortableContextIsAskedForOnlyWhereItFitsWithRoomOverAndOnlyOfAChatModelTrainedWithMore()
    {
        string One(long size, int trained, long vram = 16 * Gib, string repo = "a/chat") =>
            Render([Model(repo, "Q4_K_M", size, Gguf(context: trained))], Machine(vram), EngineBackendKind.Cuda);

        // 6 GiB with a 4 GiB cache at 32k is 11 GiB with headroom: it fits the 11.7 a 16 GiB card has after the desktop's share and what stays free.
        Assert.Contains("\nc = 32768\n", One(6 * Gib, 131_072), StringComparison.Ordinal);
        // 7 GiB does not: the engine fits the context itself, above the floor, as before.
        var tight = One(7 * Gib, 131_072);
        Assert.DoesNotContain("\nc =", tight, StringComparison.Ordinal);
        Assert.Contains("fit-ctx = 16384\n", tight, StringComparison.Ordinal);
        // The same 6 GiB model on a 12 GiB card: left to the fit.
        Assert.DoesNotContain("\nc =", One(6 * Gib, 131_072, vram: 12 * Gib), StringComparison.Ordinal);
        // Trained with no more than the comfortable size: nothing to cap.
        Assert.DoesNotContain("\nc =", One(5 * Gib, 32_768), StringComparison.Ordinal);
        Assert.DoesNotContain("\nc =", One(5 * Gib, 8192), StringComparison.Ordinal);
        // The layers are never written, whatever the context.
        Assert.DoesNotContain("n-gpu-layers", One(6 * Gib, 131_072) + tight, StringComparison.Ordinal);
    }

    [Fact]
    public void AModelTooBigForVideoMemoryIsLeftToTheEngineToOffload()
    {
        // A 20 GiB model on a 16 GiB card: the engine keeps as many layers on the GPU as the free memory holds and the rest in RAM.
        var text = Render([Model("a/big", "Q4_K_M", 20 * Gib, Gguf(layers: 64))], Machine(16 * Gib), EngineBackendKind.Cuda);

        Assert.DoesNotContain("n-gpu-layers", text, StringComparison.Ordinal);
        Assert.DoesNotContain("c =", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AHugeTrainedContextIsNeverWrittenTheComfortableOneIs()
    {
        var text = Render([Model("a/chat", "Q4_K_M", 2 * Gib, Gguf(context: 1_048_576))], Machine(24 * Gib), EngineBackendKind.Cuda);

        Assert.Contains("\nc = 32768\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("1048576", text, StringComparison.Ordinal);
        Assert.DoesNotContain("n-gpu-layers", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheUsersChoicesWinAndEveryOneIsWrittenWithTheEnginesOwnName()
    {
        var chat = Model("a/chat", "Q4_K_M", 5 * Gib, Gguf());
        var draft = Model("a/draft", "Q8_0", 1 * Gib, Gguf());
        var settings = new ModelRunSettings(
            ContextSize: 8192, GpuLayers: "20", KvCacheType: "q8_0", FlashAttention: false, DraftModelId: "a/draft:Q8_0", Reasoning: false,
            Sampling: new ChatSampling(Temperature: 0.7, TopP: 0.95, MaxTokens: 512));

        var text = Render([chat, draft], Machine(16 * Gib), EngineBackendKind.Cuda, id => id == "a/chat:Q4_K_M" ? settings : new ModelRunSettings());

        Assert.Equal("""
            [a/chat:Q4_K_M]
            c = 8192
            cache-type-k = q8_0
            cache-type-v = q8_0
            flash-attn = off
            model = /m/a/chat/Q4_K_M.gguf
            model-draft = /m/a/draft/Q8_0.gguf
            n-gpu-layers = 20
            n-predict = 512
            reasoning = off
            reasoning-budget = 0
            spec-type = draft-simple
            temp = 0.7
            top-p = 0.95
            """.Replace("\r", "", StringComparison.Ordinal), SectionOf(text, "a/chat:Q4_K_M"));
    }

    [Fact]
    public void AQuantizedValueCacheTurnsFlashAttentionOnEvenWhereTheEngineWouldChoose()
    {
        var text = Render([Model("a/chat", "Q4_K_M", 5 * Gib, Gguf())], Machine(0), EngineBackendKind.Vulkan, _ => new ModelRunSettings(KvCacheType: "q4_0"));

        Assert.Contains("flash-attn = on\n", text, StringComparison.Ordinal);
        Assert.Contains("cache-type-v = q4_0\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReasoningOnIsWrittenAndAutomaticIsLeftToTheTemplate()
    {
        var model = Model("a/chat", "Q4_K_M", 5 * Gib, Gguf());

        var on = Render([model], Machine(16 * Gib), EngineBackendKind.Cuda, _ => new ModelRunSettings(Reasoning: true));
        var auto = Render([model], Machine(16 * Gib), EngineBackendKind.Cuda);

        Assert.Contains("reasoning = on\n", on, StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning =", auto, StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning-budget", on, StringComparison.Ordinal);
    }

    [Fact]
    public void AProjectorFileIsPassedAndAnUnknownDraftIsDropped()
    {
        var vision = Model("a/vision", "Q4_K_M", 4 * Gib, Gguf(), mmproj: "/m/a/vision/mmproj-F16.gguf");

        var text = Render([vision], Machine(16 * Gib), EngineBackendKind.Cuda, _ => new ModelRunSettings(DraftModelId: "gone/model:Q4"));

        Assert.Contains("mmproj = /m/a/vision/mmproj-F16.gguf\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("model-draft", text, StringComparison.Ordinal);
        Assert.DoesNotContain("spec-type", text, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAShapeOrAMachineTheEngineIsLeftToFitItself()
    {
        var unknown = Model("local/mystery", "", 3 * Gib, null);

        var noShape = Render([unknown], Machine(16 * Gib), EngineBackendKind.Cuda);
        var noMachine = Render([Model("a/chat", "Q4_K_M", 5 * Gib, Gguf())], null, null);

        Assert.DoesNotContain("c =", noShape, StringComparison.Ordinal);
        Assert.DoesNotContain("n-gpu-layers", noShape, StringComparison.Ordinal);
        Assert.DoesNotContain("c =", noMachine, StringComparison.Ordinal);
        Assert.DoesNotContain("n-gpu-layers", noMachine, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelsMaxIsOneUnlessVideoMemoryClearlyHoldsMore()
    {
        var small = new[] { Model("a/one", "Q4_K_M", 2 * Gib, Gguf()), Model("a/two", "Q4_K_M", 2 * Gib, Gguf()), Model("a/three", "Q4_K_M", 2 * Gib, Gguf()) };
        var big = new[] { Model("a/one", "Q4_K_M", 9 * Gib, Gguf()), Model("a/two", "Q4_K_M", 9 * Gib, Gguf()) };

        int Max(IEnumerable<StoredModel> models, HardwareInfo? hw, EngineBackendKind? backend, int? setting = null, int? inForce = null) =>
            RunPlanner.Plan(models, null, hw, backend, _ => new ModelRunSettings(), setting, inForce).ModelsMax;

        Assert.Equal(3, Max(small, Machine(24 * Gib), EngineBackendKind.Cuda));
        Assert.Equal(1, Max(big, Machine(16 * Gib), EngineBackendKind.Cuda));
        Assert.Equal(1, Max(small, Machine(24 * Gib), EngineBackendKind.Cpu));
        Assert.Equal(1, Max(small, Machine(0), null));
        Assert.Equal(2, Max(small, Machine(24 * Gib), EngineBackendKind.Cuda, setting: 2));
        Assert.Equal(2, Max(small, Machine(24 * Gib), EngineBackendKind.Cuda, setting: 1, inForce: 2)); // the running router's number holds until it restarts
    }

    [Fact]
    public void WithSeveralModelsLoadedEachIsFittedByTheEngineToWhatIsFreeWhenItLoads()
    {
        var model = Model("a/chat", "Q4_K_M", 5 * Gib, Gguf());

        foreach (var max in new int?[] { 1, 3 })
        {
            var text = Render([model], Machine(16 * Gib), EngineBackendKind.Cuda, max: max);
            Assert.DoesNotContain("n-gpu-layers", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheSameInputsAlwaysGiveTheSameText()
    {
        var models = new[] { Model("b/two", "Q4_K_M", 3 * Gib, Gguf()), Model("a/one", "Q8_0", 4 * Gib, Gguf()) };

        Assert.Equal(Render(models, Machine(16 * Gib), EngineBackendKind.Cuda), Render([.. models.Reverse()], Machine(16 * Gib), EngineBackendKind.Cuda));
    }

    private static string SectionOf(string preset, string name)
    {
        var start = preset.IndexOf($"[{name}]", StringComparison.Ordinal);
        var end = preset.IndexOf("\n\n[", start, StringComparison.Ordinal);
        return preset[start..(end < 0 ? preset.Length : end)].TrimEnd('\n').Replace("\r", "", StringComparison.Ordinal);
    }
}
