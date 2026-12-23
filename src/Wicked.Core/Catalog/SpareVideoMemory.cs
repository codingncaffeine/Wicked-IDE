using System.Globalization;
using Wicked.Core.Hardware;

namespace Wicked.Core.Catalog;

/// <summary>
/// The video memory left free once a model is loaded: the recommended share of the card, or the user's own amount. The fit
/// badges, the recommendations and the engine's settings all read it from here, so a card's promise matches what loads.
/// </summary>
public static class SpareVideoMemory
{
    private const long Gib = 1L << 30;

    /// <summary>
    /// A sixth of the card, from 1 to 3 GiB. The engine's own default is 1 GiB on any card, and with that a 14B model left 1 GB
    /// of 16 (measured 2026-12-23), too little for a desktop on the same card.
    /// </summary>
    public static long Recommended(long cardBytes) => Math.Clamp(cardBytes / 6, Gib, 3 * Gib);

    /// <summary>The most that may be kept free: what remains still has to hold a small model beside the desktop.</summary>
    public static long Most(long cardBytes) => Math.Max(Recommended(cardBytes), cardBytes - Recommender.DesktopShare(cardBytes) - Recommender.GpuModeVram);

    /// <summary>The bytes kept free on a card: the user's amount in GB, or the recommended one when there is none or the card cannot give it.</summary>
    public static long For(long cardBytes, double? chosenGb) =>
        chosenGb is { } gb && Refusal(cardBytes, gb) is null ? (long)(gb * Gib) : Recommended(cardBytes);

    /// <summary>Why an amount cannot be used on this card, in words for the user; null when it can.</summary>
    public static string? Refusal(long cardBytes, double gb)
    {
        if (double.IsNaN(gb) || gb < 0) return "The amount cannot be less than 0 GB.";
        var most = Math.Floor(Most(cardBytes) * 10.0 / Gib) / 10;
        return gb <= most ? null
            : $"This card has {Gb(cardBytes)} GB. Keeping {gb.ToString("0.##", CultureInfo.InvariantCulture)} GB free would leave too little for a model; the most is {most.ToString("0.#", CultureInfo.InvariantCulture)} GB.";
    }

    /// <summary>"2.7".</summary>
    public static string Gb(long bytes) => ((double)bytes / Gib).ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>The bytes kept free on this machine's main card; 0 without one.</summary>
    public static long On(HardwareInfo hardware) => hardware.PrimaryGpu?.VramTotal is > 0 and var card ? For(card, hardware.KeepFreeGb) : 0;
}
