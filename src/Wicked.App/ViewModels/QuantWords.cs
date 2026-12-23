namespace Wicked.App.ViewModels;

/// <summary>
/// A quant's name in words: how much of the model's quality the file keeps. The number after the Q is roughly the bits kept
/// per weight, so it says most of it; the name itself stays beside the words for those who know it.
/// </summary>
public static class QuantWords
{
    public static string Of(string quant)
    {
        var name = quant.ToUpperInvariant();
        if (name.Contains("F32", StringComparison.Ordinal) || name.Contains("F16", StringComparison.Ordinal)) return "Full quality";
        var q = name.IndexOf('Q');
        return q < 0 || q + 1 >= name.Length ? "" : name[q + 1] switch
        {
            '8' => "Best quality",
            '6' or '5' => "High quality",
            '4' => "Good balance",
            '3' => "Lower quality",
            '2' or '1' => "Lowest quality",
            _ => "",
        };
    }

    public const string Explanation = "The same model comes in several sizes. A bigger file answers better but needs more memory; \"Good balance\" suits most PCs.";
}
