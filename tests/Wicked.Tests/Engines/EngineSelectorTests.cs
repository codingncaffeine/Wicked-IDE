using Wicked.Core.Engines;
using Wicked.Core.Hardware;

namespace Wicked.Tests;

public sealed class EngineSelectorTests
{
    private static readonly EnginePlatform Linux = new(EngineOs.Linux, EngineArch.X64);
    private static readonly EnginePlatform Windows = new(EngineOs.Windows, EngineArch.X64);

    private static HardwareInfo Machine(params GpuInfo[] gpus) =>
        new(new CpuInfo("Test CPU", 16, true, false), 32L << 30, 16L << 30, gpus);

    private static GpuInfo Nvidia(string cuda) => new(GpuVendor.Nvidia, "NVIDIA GeForce", 16L << 30, 14L << 30, "615.78", Version.Parse(cuda), "10de:2c02");

    private static GpuInfo Amd() => new(GpuVendor.Amd, "AMD Radeon", 16L << 30, 16L << 30, null, null, "1002:744c");

    private static GpuInfo Intel() => new(GpuVendor.Intel, "Intel Arc", 8L << 30, null, null, null, "8086:56a0");

    [Theory]
    [InlineData("14.1", "ubuntu-cuda-13.5-x64", "ubuntu-cuda-13.5-x64")]
    [InlineData("13.5", "ubuntu-cuda-13.5-x64", "ubuntu-cuda-13.5-x64")]
    [InlineData("13.4", "ubuntu-cuda-12.8-x64", "ubuntu-cuda-12.8-x64")] // a driver runs the runtimes up to its own, not a newer one
    [InlineData("13.0", "ubuntu-cuda-12.8-x64", "ubuntu-cuda-12.8-x64")]
    [InlineData("12.9", "ubuntu-cuda-12.8-x64", "ubuntu-cuda-12.8-x64")]
    [InlineData("12.8", "ubuntu-cuda-12.8-x64", "ubuntu-cuda-12.8-x64")]
    [InlineData("12.6", "ubuntu-vulkan-x64", null)]
    [InlineData("11.8", "ubuntu-vulkan-x64", null)]
    public void LinuxNvidiaFollowsTheDriversCudaLevel(string cuda, string expectedMain, string? expectedCudart)
    {
        var choice = EngineSelector.Choose(Machine(Nvidia(cuda)), Linux);

        Assert.Equal(expectedMain, choice.Suffix);
        Assert.Equal(expectedCudart, choice.CudartSuffix);
    }

    [Theory]
    [InlineData("13.5", "win-cuda-13.5-x64")]
    [InlineData("13.4", "win-cuda-12.4-x64")]
    [InlineData("12.9", "win-cuda-12.4-x64")]
    [InlineData("12.4", "win-cuda-12.4-x64")]
    [InlineData("12.2", "win-vulkan-x64")]
    public void WindowsNvidiaPicksTheMatchingBuild(string cuda, string expected) =>
        Assert.Equal(expected, EngineSelector.Choose(Machine(Nvidia(cuda)), Windows).Suffix);

    [Fact]
    public void AmdAndIntelDefaultToVulkan()
    {
        Assert.Equal("ubuntu-vulkan-x64", EngineSelector.Choose(Machine(Amd()), Linux).Suffix);
        Assert.Equal("ubuntu-vulkan-x64", EngineSelector.Choose(Machine(Intel()), Linux).Suffix);
        Assert.Equal("win-vulkan-x64", EngineSelector.Choose(Machine(Amd()), Windows).Suffix);
    }

    [Fact]
    public void AmdGetsRocmOnlyWhenChosen()
    {
        var choice = EngineSelector.Choose(Machine(Amd()), Linux, EngineBackendKind.Rocm);

        Assert.Equal("ubuntu-rocm-10.0-x64", choice.Suffix);
        Assert.Equal("rocm-10.0", choice.Backend.Slug);
        Assert.Equal("ubuntu-vulkan-x64", EngineSelector.Candidates(Machine(Amd()), Linux, EngineBackendKind.Rocm)[1].Suffix);
    }

    [Fact]
    public void NoGpuMeansTheCpuBuild()
    {
        Assert.Equal("ubuntu-x64", EngineSelector.Choose(Machine(), Linux).Suffix);
        Assert.Equal("win-cpu-x64", EngineSelector.Choose(Machine(), Windows).Suffix);
        Assert.Equal("ubuntu-arm64", EngineSelector.Choose(Machine(), new(EngineOs.Linux, EngineArch.Arm64)).Suffix);
    }

    [Fact]
    public void MacUsesMetalOnAppleSilicon()
    {
        var choice = EngineSelector.Choose(Machine(), new(EngineOs.MacOs, EngineArch.Arm64));

        Assert.Equal("macos-arm64", choice.Suffix);
        Assert.Equal(EngineBackendKind.Metal, choice.Backend.Kind);
        Assert.Equal(".tar.gz", choice.Platform.ArchiveExtension);
    }

    [Fact]
    public void TheUserCanForceCpuOrVulkanOnANvidiaBox()
    {
        var hw = Machine(Nvidia("13.5"));

        Assert.Equal("ubuntu-x64", EngineSelector.Choose(hw, Linux, EngineBackendKind.Cpu).Suffix);
        Assert.Equal("ubuntu-vulkan-x64", EngineSelector.Choose(hw, Linux, EngineBackendKind.Vulkan).Suffix);
        Assert.Equal(["ubuntu-cuda-13.5-x64", "ubuntu-vulkan-x64", "ubuntu-x64"], EngineSelector.Candidates(hw, Linux).Select(c => c.Suffix));
    }

    [Fact]
    public void AnIntegratedAmdNextToANvidiaCardStillGetsCuda() =>
        Assert.Equal("ubuntu-cuda-13.5-x64", EngineSelector.Choose(Machine(Nvidia("13.5"), Amd()), Linux).Suffix);

    [Fact]
    public void PicksTheNewestReleaseThatHasTheBuild()
    {
        EngineAsset Asset(string name) => new(name, 1, new Uri("https://example.test/" + name), null);
        var newest = new EngineRelease("b12", 12, DateTimeOffset.UtcNow, true, [Asset("llama-b12-bin-ubuntu-x64.tar.gz")]);
        var older = new EngineRelease("b11", 11, DateTimeOffset.UtcNow, true,
            [Asset("llama-b11-bin-ubuntu-cuda-13.4-x64.tar.gz"), Asset("cudart-llama-b11-bin-ubuntu-cuda-13.4-x64.tar.gz")]);
        var cuda = EngineSelector.Choose(Machine(Nvidia("13.4")), Linux, releases: [newest, older]);

        Assert.Same(older, EngineReleases.Newest([newest, older], cuda));
        Assert.Null(EngineReleases.Newest([newest], cuda));
    }

    private static EngineRelease Release(int build, params string[] suffixes)
    {
        var assets = new List<EngineAsset>();
        foreach (var suffix in suffixes)
        {
            var name = $"llama-b{build}-bin-{suffix}.tar.gz";
            assets.Add(new EngineAsset(name, 1, new Uri("https://example.test/" + name), null));
            if (suffix.Contains("-cuda-", StringComparison.Ordinal)) assets.Add(new EngineAsset("cudart-" + name, 1, new Uri("https://example.test/cudart-" + name), null));
        }

        return new EngineRelease($"b{build}", build, DateTimeOffset.UtcNow, true, assets);
    }

    [Theory]
    [InlineData("13.5", "ubuntu-cuda-13.5-x64")]
    [InlineData("14.0", "ubuntu-cuda-13.5-x64")]
    [InlineData("13.4", "ubuntu-cuda-12.8-x64")]
    [InlineData("12.6", "ubuntu-vulkan-x64")]
    public void TheCudaBuildIsTheHighestRuntimeTheNewestReleaseHasThatTheDriverRuns(string driver, string expected)
    {
        // The project renamed its CUDA 13 builds from 13.4 to 13.5; with the name fixed in code, the choice fell through to
        // Vulkan on every NVIDIA card. The names are read from the release instead.
        var releases = new[] { Release(11803, "ubuntu-cuda-13.4-x64", "ubuntu-cuda-12.8-x64", "ubuntu-vulkan-x64", "ubuntu-x64"), Release(13638, "ubuntu-cuda-13.5-x64", "ubuntu-cuda-13.5-arm64", "ubuntu-cuda-12.8-x64", "ubuntu-vulkan-x64", "ubuntu-x64") };

        var choice = EngineSelector.Choose(Machine(Nvidia(driver)), Linux, releases: releases);

        Assert.Equal(expected, choice.Suffix);
        if (choice.Backend.Kind == EngineBackendKind.Cuda) Assert.Same(releases[1], EngineReleases.Newest(releases, choice));
    }

    [Fact]
    public void ARuntimeNameNobodyHasSeenYetIsFollowedWithoutAChangeHere()
    {
        var releases = new[] { Release(15000, "ubuntu-cuda-14.2-x64", "ubuntu-cuda-13.9-x64", "ubuntu-vulkan-x64", "ubuntu-x64") };

        Assert.Equal("ubuntu-cuda-14.2-x64", EngineSelector.Choose(Machine(Nvidia("14.2")), Linux, releases: releases).Suffix);
        Assert.Equal("ubuntu-cuda-13.9-x64", EngineSelector.Choose(Machine(Nvidia("14.1")), Linux, releases: releases).Suffix);
        Assert.Equal("cuda-13.9", EngineSelector.Choose(Machine(Nvidia("14.1")), Linux, releases: releases).Backend.Slug);
    }

    [Fact]
    public void AnOlderReleaseListStillGivesItsOwnNames()
    {
        var releases = new[] { Release(11803, "ubuntu-cuda-13.4-x64", "ubuntu-cuda-12.8-x64", "ubuntu-vulkan-x64", "ubuntu-x64") };

        Assert.Equal("ubuntu-cuda-13.4-x64", EngineSelector.Choose(Machine(Nvidia("13.5")), Linux, releases: releases).Suffix);
    }

    [Fact]
    public void WindowsCudartHasNoTagInItsName()
    {
        EngineAsset Asset(string name) => new(name, 1, new Uri("https://example.test/" + name), null);
        var release = new EngineRelease("b12", 12, DateTimeOffset.UtcNow, true,
            [Asset("llama-b12-bin-win-cuda-13.5-x64.zip"), Asset("cudart-llama-bin-win-cuda-13.5-x64.zip")]);
        var choice = EngineSelector.Choose(Machine(Nvidia("13.5")), Windows, releases: [release]);

        Assert.True(choice.IsAvailableIn(release));
        Assert.Equal("cudart-llama-bin-win-cuda-13.5-x64.zip", choice.FindCudart(release)!.Name);
    }
}
