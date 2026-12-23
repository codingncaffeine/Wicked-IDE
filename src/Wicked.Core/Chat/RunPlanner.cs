using System.Globalization;
using Wicked.Core.Catalog;
using Wicked.Core.Engines;
using Wicked.Core.Hardware;
using Wicked.Core.Models;
using Wicked.Core.Store;

namespace Wicked.Core.Chat;

/// <summary>One installed model as the router will run it: its section of the preset, and what the window shows about it.</summary>
internal sealed record PlannedModel(
    string Id,
    string DisplayName,
    string ModelPath,
    string? MmprojPath,
    bool Reasons,
    int? Context,
    PresetSection Section,
    ModelUse Use);

/// <summary>The preset for a router: the shared block, one section per model, and the models-loaded-at-once limit the router starts with.</summary>
internal sealed record RunPlan(int ModelsMax, IReadOnlyDictionary<string, string> Globals, IReadOnlyList<PlannedModel> Models)
{
    public string Render() => PresetWriter.Render(Globals, Models.Select(m => m.Section));
}

/// <summary>
/// Turns the store, the machine and the user's choices into a router preset (D3, D9). What the user did not choose about memory
/// (the context, the GPU layers) is left to the engine, which fits both to the memory free when the model loads; the models
/// loaded at once follow the fit arithmetic the Browse page uses. Everything here is deterministic and
/// reads only its arguments, so the same machine and store always give the same preset text.
/// </summary>
internal static class RunPlanner
{
    /// <summary>
    /// Video memory left free once a model is loaded: a sixth of the card, from 1 to 3 GiB. The engine's own default is 1 GiB
    /// on any card, and with that a 14B model left 1 GB of 16 (measured 2026-12-23), too little for a desktop on the same card.
    /// </summary>
    internal static long SpareVram(long cardBytes) => Math.Clamp(cardBytes / 6, 1L << 30, 3L << 30);

    public const int MaxModelsAuto = 4;


    public static readonly IReadOnlySet<string> CacheTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "f32", "f16", "bf16", "q8_0", "q4_0", "q4_1", "iq4_nl", "q5_0", "q5_1",
    };

    public static RunPlan Plan(
        IEnumerable<StoredModel> installed,
        ModelCatalog? catalog,
        HardwareInfo? hardware,
        EngineBackendKind? backend,
        Func<string, ModelRunSettings> settingsFor,
        int? modelsMaxSetting,
        int? modelsMaxInForce = null)
    {
        var variants = installed.SelectMany(m => m.Variants.Select(v => (Model: m, Variant: v)))
            .OrderBy(x => x.Variant.Id, StringComparer.Ordinal)
            .ToList();
        var byId = variants.ToDictionary(x => x.Variant.Id, x => x.Variant, StringComparer.Ordinal);
        var budget = hardware is null ? null : Recommender.BudgetFor(hardware);
        var modelsMax = Math.Max(1, modelsMaxInForce ?? modelsMaxSetting ?? AutoModelsMax(variants.Where(x => !ModelUse.Of(x.Model, x.Variant, catalog).Embeds).Select(x => (x.Model, x.Variant)), catalog, budget, backend));

        var globals = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Thoughts come back in reasoning_content, apart from the answer; the chat template is the model's own.
            ["jinja"] = "true",
            ["reasoning-format"] = "deepseek",
        };

        var planned = new List<PlannedModel>();
        foreach (var (model, variant) in variants)
        {
            var settings = settingsFor(variant.Id);
            var catalogModel = catalog?.Models.FirstOrDefault(m => string.Equals(m.Repo, model.Id, StringComparison.OrdinalIgnoreCase));
            planned.Add(PlanOne(model, variant, catalogModel, settings, byId, backend, catalog, budget));
        }

        return new RunPlan(modelsMax, globals, planned);
    }

    private static PlannedModel PlanOne(
        StoredModel model, StoredVariant variant, CatalogModel? catalogModel, ModelRunSettings settings,
        Dictionary<string, StoredVariant> byId, EngineBackendKind? backend, ModelCatalog? catalog, FitBudget? budget)
    {
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        // The GPU layers the user did not choose are left unset, always: the engine's --fit places them at load time from the
        // memory really free then (the desktop's share, other programs, its own compute buffers), keeping SpareVram free, and
        // setting them turns that fitting off. Wicked's own arithmetic from the card's total memory set both the context and the
        // layers too large (2026-10-21, a 16 GB card with 13.6 GB free: a 99k context with every layer on the GPU failed to
        // load; a 27B model with 47 layers forced on crashed on its first reply). The context is left to the fit too, between
        // the floor and the cap below. The real context is read from the engine once loaded.
        int? context = settings.ContextSize;
        var chosen = context is not null;
        string? layers = settings.GpuLayers;
        if (layers is null && backend == EngineBackendKind.Cpu) layers = "0";

        // The fit gives up context before it moves a layer off the GPU, down to 4096 tokens unless told otherwise. A model a
        // little too big for the card then loads with a context the agent fills in a few steps (2026-10-25, a 16 GB file on a
        // 16 GB card: 4096 tokens, and a reply cut off in the middle of a tool call). The floor is the context the fit badges
        // are judged at, so a model runs with at least what its card said; it is not "c", so the fit stays on.
        var use = ModelUse.Of(model, variant, catalog);
        var trained = catalogModel?.ContextLength ?? variant.Gguf?.ContextLength;
        // The other way round, a model with memory to spare is given its whole trained context by the fit (131k for a 4B
        // model, 210k for a 9B one, measured 2026-12-22): gigabytes of cache and a slower load for a context few chats reach.
        // When the arithmetic says the comfortable context fits with room over, that context is asked for. Asking for a
        // context leaves the fit on (measured on b11803 and b13638: with "-c 16384" alone the fit still moves layers by the
        // memory free; only n-gpu-layers turns it off), and it asks for less than the fit would have taken, never more.
        var shape = catalogModel?.Shape ?? (variant.Gguf is { } gguf ? ModelShape.From(gguf) : null);
        if (!chosen && AutoContext(use, trained, variant.Size + FileLength(variant.MmprojPath), shape, budget, backend) is { } cap) context = cap;
        if (context is null && ContextFloor(use, trained) is { } floor)
        {
            extra["fit-ctx"] = floor.ToString(CultureInfo.InvariantCulture);
        }

        // Layers the user set themselves turn the fit off, and the target with it.
        if (layers is null && HasGpu(budget, backend)) extra["fit-target"] = (SpareVram(budget!.CardVramBytes) >> 20).ToString(CultureInfo.InvariantCulture);

        var quantizedValue = settings.KvCacheType is { } t && t is not ("f16" or "f32" or "bf16");
        var flash = settings.FlashAttention ?? (backend is EngineBackendKind.Cuda or EngineBackendKind.Vulkan or EngineBackendKind.Metal ? true : null);
        // A quantized value cache only works with flash attention, so it is not left to the engine's own choice.
        if (quantizedValue && settings.FlashAttention is null) flash = true;
        if (flash is { } f) extra["flash-attn"] = f ? "on" : "off";

        if (use.Embeds)
        {
            // Without it the engine refuses the embeddings route. A text has to fit in one batch.
            extra["embeddings"] = "true";
            extra["ubatch-size"] = "2048";
        }

        if (settings.KvCacheType is { } cache)
        {
            extra["cache-type-k"] = cache;
            extra["cache-type-v"] = cache;
        }

        if (settings.DraftModelId is { } draftId && byId.TryGetValue(draftId, out var draft))
        {
            // Verified on b11765: the draft file alone is loaded but not used; speculation has to be switched on with spec-type.
            extra["model-draft"] = draft.PrimaryPath;
            extra["spec-type"] = "draft-simple";
        }

        switch (settings.Reasoning)
        {
            case true:
                extra["reasoning"] = "on";
                break;
            case false:
                extra["reasoning"] = "off";
                extra["reasoning-budget"] = "0";
                break;
        }

        if (settings.Sampling is { } s)
        {
            if (s.Temperature is { } temperature) extra["temp"] = temperature.ToString("0.###", CultureInfo.InvariantCulture);
            if (s.TopP is { } topP) extra["top-p"] = topP.ToString("0.###", CultureInfo.InvariantCulture);
            if (s.MaxTokens is { } max) extra["n-predict"] = max.ToString(CultureInfo.InvariantCulture);
        }

        var section = PresetSection.ForModel(variant.Id, variant.PrimaryPath, variant.MmprojPath, context, layers, extra);
        var name = catalogModel?.Name ?? RepoName(model.Id);
        var display = variant.Quant.Length > 0 && variant.Id != model.Id ? $"{name} ({variant.Quant})" : name;
        var reasons = catalogModel?.Has(Capability.Reasoning) == true;
        return new PlannedModel(variant.Id, display, variant.PrimaryPath, variant.MmprojPath, reasons, context, section, use);
    }

    /// <summary>
    /// The least context the engine's fit may leave a model: what the fit badges promise a chat model (16k), what the
    /// recommender allows a completion model (8k), never more than the model was trained with. Null for a model that does
    /// neither (embeddings) and for one whose trained context is not known.
    /// </summary>
    internal static int? ContextFloor(ModelUse use, long? trainedContext)
    {
        if (trainedContext is not > 0) return null;
        var trained = (int)Math.Min(int.MaxValue, trainedContext.Value);
        if (use.Chats) return ModelFit.BadgeContext(trained);
        return use.Completes || use.NextEdits ? Math.Min(new RecommenderOptions().CompanionContext, trained) : null;
    }

    /// <summary>The context a chat model starts with when the user chose none and memory would allow far more: the recommender's comfortable size.</summary>
    public static int AutoContextCap => new RecommenderOptions().ComfortableContext;

    /// <summary>
    /// <see cref="AutoContextCap"/> for a chat model trained with more than that, when the model and a cache of that size fit
    /// the way this machine runs models (wholly in video memory with SpareVram to spare, or in RAM on a CPU
    /// machine); null otherwise, which leaves the context to the engine's fit above its floor.
    /// </summary>
    internal static int? AutoContext(ModelUse use, long? trainedContext, long weightsBytes, ModelShape? shape, FitBudget? budget, EngineBackendKind? backend)
    {
        var cap = AutoContextCap;
        if (!use.Chats || trainedContext is not { } trained || trained <= cap || shape is null || budget is null) return null;
        var onCpu = !HasGpu(budget, backend) || budget.VramBytes < Recommender.GpuModeVram;
        var room = onCpu ? budget with { VramBytes = 0 } : budget with { VramBytes = Math.Max(0, budget.VramBytes - SpareVram(budget.CardVramBytes)) };
        var fit = FitCalculator.Evaluate(weightsBytes, shape, cap, room, (int)Math.Min(int.MaxValue, trained));
        return fit.Level == (onCpu ? FitLevel.FitsWithOffload : FitLevel.FitsInVram) ? cap : null;
    }

    /// <summary>One model at a time unless video memory clearly holds the largest few together (each with a modest context).</summary>
    public static int AutoModelsMax(IEnumerable<(StoredModel Model, StoredVariant Variant)> variants, ModelCatalog? catalog, FitBudget? budget, EngineBackendKind? backend)
    {
        if (!HasGpu(budget, backend) || budget is null) return 1;
        var room = budget.VramBytes - SpareVram(budget.CardVramBytes);
        var needs = new List<long>();
        foreach (var (model, variant) in variants)
        {
            var shape = catalog?.Models.FirstOrDefault(m => string.Equals(m.Repo, model.Id, StringComparison.OrdinalIgnoreCase))?.Shape ?? (variant.Gguf is { } g ? ModelShape.From(g) : null);
            var kvBytes = shape?.KvBytes(8192) ?? 0;
            needs.Add((long)((variant.Size + FileLength(variant.MmprojPath) + kvBytes) * FitCalculator.Headroom));
        }

        needs.Sort();
        needs.Reverse();
        var count = 1;
        while (count < MaxModelsAuto && count < needs.Count && needs.Take(count + 1).Sum() <= room) count++;
        return count;
    }

    /// <summary>The name to show for a model that is not in the catalog: the repo's name without its publisher or its <c>-GGUF</c> suffix.</summary>
    private static string RepoName(string modelId)
    {
        var name = modelId[(modelId.IndexOf('/', StringComparison.Ordinal) + 1)..]; // not a path: a model id
        return name.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
    }

    private static bool HasGpu(FitBudget? budget, EngineBackendKind? backend) =>
        backend is not EngineBackendKind.Cpu && budget is { VramBytes: > 0 };

    private static long FileLength(string? path)
    {
        if (path is null) return 0;
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }
}
