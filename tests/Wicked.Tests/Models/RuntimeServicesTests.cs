using Wicked.Core.Engines;
using Wicked.Core.Models;
using Wicked.Tests.Models;

namespace Wicked.Tests;

/// <summary>The Runtime page's operations: what the engine reports, the backend override, updating to a newer build, and rolling back.</summary>
public sealed class RuntimeServicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheRuntimeReportsTheEngineItsDevicesAndTheBackendChoices()
    {
        Assert.SkipUnless(StandIns.CanRunEngine, "the stand-in engine is a shell script");
        using var profile = new TempProfile();
        await using var hub = await HubStandIn.StartAsync(app => StandIns.MapGitHub(app, 999));
        await using var services = StandIns.Services(profile, hub.Server);
        await services.InitializeAsync(allowNetwork: false, Ct);
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Cpu));

        Assert.Null((await services.GetRuntimeAsync(Ct)).Current);
        await services.EnsureEngineAsync(Ct);
        var runtime = await services.GetRuntimeAsync(Ct);

        Assert.Equal("b999-cpu", runtime.Current!.Id);
        Assert.Equal(999, runtime.Report!.Version!.Build);
        var device = Assert.Single(runtime.Report.Devices);
        Assert.Equal("Test GPU", device.Name);
        Assert.Equal(8192L * 1024 * 1024, device.TotalBytes);
        Assert.Equal(EngineBackendKind.Cpu, runtime.Preferred);
        Assert.Equal(EngineBackendKind.Cpu, runtime.Choices[0].Backend.Kind);
        Assert.Null(runtime.Previous);
    }

    [Fact]
    public async Task ANewerBuildIsOfferedInstalledAndRolledBack()
    {
        Assert.SkipUnless(StandIns.CanRunEngine, "the stand-in engine is a shell script");
        using var profile = new TempProfile();
        var shown = new[] { 999 };
        await using var hub = await HubStandIn.StartAsync(app => StandIns.MapGitHub(app, [999, 1000], () => shown));
        await using var services = StandIns.Services(profile, hub.Server);
        await services.InitializeAsync(allowNetwork: false, Ct);
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Cpu));
        await services.EnsureEngineAsync(Ct);

        Assert.Null(await services.CheckEngineUpdateAsync(Ct)); // up to date

        shown = [999, 1000];
        var update = await services.CheckEngineUpdateAsync(Ct);
        Assert.Equal("b1000-cpu", update!.Id);
        Assert.Equal("b999-cpu", update.From!.Id);

        await services.UpdateEngineAsync(update, Ct);
        var runtime = await services.GetRuntimeAsync(Ct);
        Assert.Equal("b1000-cpu", runtime.Current!.Id);
        Assert.Equal("b999-cpu", runtime.Previous!.Id); // kept for rollback
        Assert.Equal(1000, runtime.Report!.Version!.Build);
        Assert.Equal("b1000-cpu", services.State.Engine!.Id);
        Assert.Null(await services.CheckEngineUpdateAsync(Ct));

        await services.RollbackEngineAsync();
        Assert.Equal("b999-cpu", (await services.GetRuntimeAsync(Ct)).Current!.Id);
        Assert.Equal("b999-cpu", services.State.Engine!.Id);
    }

    [Fact]
    public async Task AModelThatNeedsANewerEngineGetsItInstalledFirstAndAnyOtherLeavesTheEngineAlone()
    {
        Assert.SkipUnless(StandIns.CanRunEngine, "the stand-in engine is a shell script");
        using var profile = new TempProfile();
        var shown = new[] { 999 };
        await using var hub = await HubStandIn.StartAsync(app => StandIns.MapGitHub(app, [999, 1000], () => shown));
        await using var services = StandIns.Services(profile, hub.Server);
        await services.InitializeAsync(allowNetwork: false, Ct);
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Cpu));
        await services.EnsureEngineAsync(Ct);
        shown = [999, 1000];
        var model = Wicked.Core.Catalog.ModelCatalog.Parse(Wicked.Core.Catalog.CatalogService.ReadEmbedded().Json).Models.First();

        // A model any engine loads, and one this engine is new enough for: nothing is installed, though a newer build is out.
        Assert.Equal("b999-cpu", (await services.EnsureEngineForAsync(model with { MinEngine = null }, Ct)).Id);
        Assert.Equal("b999-cpu", (await services.EnsureEngineForAsync(model with { MinEngine = 999 }, Ct)).Id);
        Assert.Null(services.Engines.Previous);

        // A model of a kind only build 1000 knows: the engine is updated first, the old build kept for rollback.
        Assert.Equal("b1000-cpu", (await services.EnsureEngineForAsync(model with { MinEngine = 1000 }, Ct)).Id);
        Assert.Equal("b1000-cpu", services.State.Engine!.Id);
        Assert.Equal("b999-cpu", services.Engines.Previous!.Id);
    }

    [Fact]
    public async Task AModelNoBuildOutYetCanLoadIsRefusedInWordsAndTheEngineStays()
    {
        Assert.SkipUnless(StandIns.CanRunEngine, "the stand-in engine is a shell script");
        using var profile = new TempProfile();
        await using var hub = await HubStandIn.StartAsync(app => StandIns.MapGitHub(app, 999, 1000));
        await using var services = StandIns.Services(profile, hub.Server);
        await services.InitializeAsync(allowNetwork: false, Ct);
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Cpu));
        await services.EnsureEngineAsync(Ct);
        var model = Wicked.Core.Catalog.ModelCatalog.Parse(Wicked.Core.Catalog.CatalogService.ReadEmbedded().Json).Models.First();

        var refused = await Assert.ThrowsAsync<EngineInstallException>(() => services.EnsureEngineForAsync(model with { MinEngine = 2000 }, Ct));

        Assert.Contains("needs llama.cpp build b2000 or newer", refused.Message, StringComparison.Ordinal);
        Assert.Equal("b1000-cpu", services.State.Engine!.Id);
    }

    [Theory]
    [InlineData("E llama_model_load: error loading model: unknown model architecture: 'inkling2_loop'", true)]
    [InlineData("E llama_model_load: error loading model: error loading model vocabulary: unknown pre-tokenizer type: 'qwen4'", true)]
    [InlineData("E CUDA error: out of memory", false)]
    public void AnEngineTooOldForAModelIsToldApartFromEveryOtherFailure(string engineOutput, bool tooOld) =>
        Assert.Equal(tooOld, Wicked.Core.Chat.ModelRuntime.NeedsNewerEngine(engineOutput));

    [Fact]
    public async Task ChoosingAnotherBackendOffersThatBuildAndNeverDowngrades()
    {
        Assert.SkipUnless(StandIns.CanRunEngine, "the stand-in engine is a shell script");
        using var profile = new TempProfile();
        var shown = new[] { 1000 };
        await using var hub = await HubStandIn.StartAsync(app => StandIns.MapGitHub(app, [999, 1000], () => shown));
        await using var services = StandIns.Services(profile, hub.Server);
        await services.InitializeAsync(allowNetwork: false, Ct);
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Cpu));
        await services.EnsureEngineAsync(Ct);

        // The user picks Vulkan: the same build for that backend is the "update".
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Vulkan));
        var update = await services.CheckEngineUpdateAsync(Ct);
        Assert.Equal("b1000-vulkan", update!.Id);
        await services.UpdateEngineAsync(update, Ct);
        var runtime = await services.GetRuntimeAsync(Ct);
        Assert.Equal("b1000-vulkan", runtime.Current!.Id);
        Assert.Equal("b1000-cpu", runtime.Previous!.Id);

        // An older build of the same backend is not an update.
        shown = [999];
        Assert.Null(await services.CheckEngineUpdateAsync(Ct));
    }
}
