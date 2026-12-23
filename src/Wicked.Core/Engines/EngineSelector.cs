using Wicked.Core.Hardware;

namespace Wicked.Core.Engines;

/// <summary>
/// Picks the llama.cpp build for a machine (D4). A pure, table-driven function of the hardware, the platform, an
/// optional user override and the releases on offer, so it is unit-tested row by row. The first candidate is the choice;
/// the rest are what to try when a release lacks it (a release can ship without some builds).
/// </summary>
/// <remarks>
/// The CUDA builds are named after the CUDA runtime they were built with, and the project moves that on (13.4 became
/// 13.5 late in 2026). A fixed name stops matching the day it does, and the next candidate, Vulkan, quietly takes an
/// NVIDIA card over. So the CUDA build is chosen from the names the newest release really has: the highest runtime the
/// driver supports (a driver runs every runtime up to its own version, not a newer one).
/// </remarks>
public static class EngineSelector
{
    /// <summary>The CUDA runtimes of the project's builds when no release list is at hand (as of b13638).</summary>
    private static readonly Version[] KnownCuda = [new(13, 5), new(12, 8), new(12, 4)];

    public static EngineChoice Choose(HardwareInfo hardware, EnginePlatform platform, EngineBackendKind? preferred = null, IEnumerable<EngineRelease>? releases = null) =>
        Candidates(hardware, platform, preferred, releases)[0];

    public static IReadOnlyList<EngineChoice> Candidates(HardwareInfo hardware, EnginePlatform platform, EngineBackendKind? preferred = null, IEnumerable<EngineRelease>? releases = null)
    {
        var runtimes = CudaRuntimes(platform, releases);
        var list = new List<EngineChoice>();
        void Add(EngineChoice? choice)
        {
            if (choice is not null && list.All(c => c.Suffix != choice.Suffix)) list.Add(choice);
        }

        var cuda = hardware.Gpus.Where(g => g.Vendor == GpuVendor.Nvidia).Select(g => g.CudaDriverVersion).Where(v => v is not null).Max();
        var hasNvidia = hardware.Gpus.Any(g => g.Vendor == GpuVendor.Nvidia);
        var hasGpu = hardware.Gpus.Count > 0;

        if (platform.Os == EngineOs.MacOs)
        {
            Add(platform.Arch == EngineArch.Arm64
                ? Make(platform, new(EngineBackendKind.Metal), "macos-arm64", null, "Apple Silicon runs on Metal")
                : Make(platform, new(EngineBackendKind.Cpu), "macos-x64", null, "Intel Mac: CPU build"));
            return list;
        }

        switch (preferred)
        {
            case EngineBackendKind.Cpu:
                Add(Cpu(platform, "CPU build chosen in settings"));
                break;
            case EngineBackendKind.Vulkan:
                Add(Vulkan(platform, "Vulkan build chosen in settings"));
                break;
            case EngineBackendKind.Rocm:
                Add(Rocm(platform, "ROCm build chosen in settings"));
                break;
            case EngineBackendKind.Cuda:
                Add(CudaFor(platform, cuda, runtimes, "CUDA build chosen in settings"));
                break;
        }

        if (hasNvidia && cuda is not null)
        {
            Add(CudaFor(platform, cuda, runtimes, $"NVIDIA driver supports CUDA {cuda.ToString(2)}"));
        }

        if (hasGpu) Add(Vulkan(platform, hasNvidia ? "Vulkan fallback for the NVIDIA GPU" : "Vulkan works on AMD, Intel and other GPUs"));
        Add(Cpu(platform, hasGpu ? "CPU fallback" : "No supported GPU found: CPU build"));
        return list;
    }

    /// <summary>The newest CUDA build the driver can run: the highest runtime on offer that is not above the driver's own; any, when the driver's is not known.</summary>
    private static EngineChoice? CudaFor(EnginePlatform p, Version? driverCuda, IReadOnlyList<Version> runtimes, string reason)
    {
        var fitting = runtimes.Where(v => driverCuda is null || v <= driverCuda).ToList();
        return fitting.Count == 0 ? null : Cuda(p, fitting.Max()!.ToString(2), reason);
    }

    /// <summary>
    /// The CUDA runtimes this platform's builds come in: read from the names in the newest release that has any
    /// (<c>llama-b13638-bin-ubuntu-cuda-13.5-x64.tar.gz</c>), else the ones known when this was written.
    /// </summary>
    internal static IReadOnlyList<Version> CudaRuntimes(EnginePlatform p, IEnumerable<EngineRelease>? releases)
    {
        var head = $"-bin-{(p.Os == EngineOs.Windows ? "win" : "ubuntu")}-cuda-";
        var tail = $"-{p.ArchName}{p.ArchiveExtension}";
        foreach (var release in (releases ?? []).OrderByDescending(r => r.Build))
        {
            var found = new List<Version>();
            foreach (var asset in release.Assets)
            {
                if (!asset.Name.StartsWith("llama-", StringComparison.Ordinal) || !asset.Name.EndsWith(tail, StringComparison.Ordinal)) continue;
                var at = asset.Name.IndexOf(head, StringComparison.Ordinal);
                if (at < 0) continue;
                var text = asset.Name[(at + head.Length)..^tail.Length];
                if (Version.TryParse(text, out var version) && version.ToString(2) == text) found.Add(version);
            }

            if (found.Count > 0) return found;
        }

        // As of b13638: 13.5 everywhere, 12.8 on Linux x64, 12.4 on Windows x64.
        return [.. KnownCuda.Where(v => v.Major == 13 || p.Arch == EngineArch.X64 && v.Minor == (p.Os == EngineOs.Windows ? 4 : 8))];
    }

    private static EngineChoice Cuda(EnginePlatform p, string version, string reason)
    {
        var tail = $"{(p.Os == EngineOs.Windows ? "win" : "ubuntu")}-cuda-{version}-{p.ArchName}";
        return Make(p, new(EngineBackendKind.Cuda, version), tail, tail, reason);
    }

    private static EngineChoice Vulkan(EnginePlatform p, string reason) =>
        Make(p, new(EngineBackendKind.Vulkan), $"{(p.Os == EngineOs.Windows ? "win" : "ubuntu")}-vulkan-{p.ArchName}", null, reason);

    private static EngineChoice? Rocm(EnginePlatform p, string reason) =>
        p.Arch == EngineArch.X64 ? Make(p, new(EngineBackendKind.Rocm, "10.0"), $"{(p.Os == EngineOs.Windows ? "win" : "ubuntu")}-rocm-10.0-x64", null, reason) : null;

    private static EngineChoice Cpu(EnginePlatform p, string reason) =>
        Make(p, new(EngineBackendKind.Cpu), p.Os == EngineOs.Windows ? $"win-cpu-{p.ArchName}" : $"ubuntu-{p.ArchName}", null, reason);

    private static EngineChoice Make(EnginePlatform p, EngineBackend backend, string suffix, string? cudart, string reason) =>
        new(backend, p, suffix, cudart, reason);
}
