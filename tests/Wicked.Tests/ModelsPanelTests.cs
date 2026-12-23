using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;

namespace Wicked.Tests;

/// <summary>The Models panel on a fresh profile, offline: this machine described, two or three picks with an Install each.</summary>
public sealed class ModelsPanelTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheModelsPanelRecommendsTwoOrThreeModelsForThisMachine()
    {
        using var profile = new TempProfile();
        var shot = Environment.GetEnvironmentVariable("WICKED_SCREENSHOT_MODELS");
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            _ = shell.Models.StartAsync(allowNetwork: false);
            Input.Click(window, window.FindControl<Button>("RailModels")!);
            Assert.True(Ui.PumpUntil(() => shell.Models.Ready && shell.Models.Picks.Count > 0, 20), "no recommendations appeared");

            Assert.InRange(shell.Models.Picks.Count, 2, 3);
            Assert.DoesNotContain("Looking", shell.Models.HardwareText);
            var cards = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("pick") && b.IsEffectivelyVisible).ToList();
            // A card per chat pick, and one for the code completion model when one fits beside the coding pick.
            Assert.Equal(shell.Models.Picks.Count + shell.Models.CompletionPicks.Count, cards.Count);
            Assert.All(cards, card => Assert.Contains(card.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && (b.Content as string) == "Install"));
            Assert.All(shell.Models.Picks, p => Assert.False(string.IsNullOrWhiteSpace(p.Reason)));

            Ui.Pump(0.3);
            if (!string.IsNullOrEmpty(shot))
            {
                using var frame = window.CaptureRenderedFrame();
                frame?.Save(shot, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }

            window.Close();
            return 0;
        });
    }

    [Fact]
    public void AMissingOpenSslIsNamedAsThePackageToInstallNotAsAnAlgorithm()
    {
        var missing = new InvalidOperationException("outer", new PlatformNotSupportedException("OpenSSL is required for algorithm 'ECDsaOpenSsl' but could not be found or loaded."));

        Assert.StartsWith("OpenSSL is not installed on this system (libssl3 on Debian and Ubuntu", Wicked.App.ViewModels.ModelsViewModel.Unavailable(missing), StringComparison.Ordinal);
        Assert.Equal("The disk is full", Wicked.App.ViewModels.ModelsViewModel.Unavailable(new IOException("The disk is full")));
    }
}
