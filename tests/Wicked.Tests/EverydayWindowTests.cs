using System.Diagnostics;
using Avalonia.Controls;
using Wicked.App.Shell;
using Wicked.App.Views;
using Wicked.Core.Settings;
using Wicked.Tests.Tasks;

namespace Wicked.Tests;

/// <summary>Small things met every day: the window comes back as it was left, Git says how much has changed, every panel tab can be reached.</summary>
public sealed class EverydayWindowTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheWindowComesBackAtTheSizeAndStateItWasClosedIn()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            window.Width = 1200;
            window.Height = 800;
            Ui.Pump(0.2);
            window.WindowState = WindowState.Maximized;
            Ui.Pump(0.2);
            window.Close();
            Assert.True(Ui.PumpUntil(() => !window.IsVisible, 10), "did not close");

            var session = SessionState.ReadAsync(shell.Paths.SessionFile, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal((1200.0, 800.0, true), (session.WindowWidth, session.WindowHeight, session.WindowMaximized));
            var again = new MainWindow();
            again.RestoreSize(session);
            Assert.Equal((1200.0, 800.0, WindowState.Maximized), (again.Width, again.Height, again.WindowState));
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheRailSaysHowManyFilesChangedAndANarrowPanelStillReachesEveryTab()
    {
        using var profile = new TempProfile();
        using var box = new Sandbox();
        box.Write("a.txt", "a\n");
        box.Write("b.txt", "b\n");
        using (var git = Process.Start(new ProcessStartInfo("git", ["init", "-q", box.Root]))!) await git.WaitForExitAsync(TestContext.Current.CancellationToken);
        await Ui.Run(() =>
        {
            var (window, shell) = WorkbenchWindowTests.OpenWorkbench(profile, box.Root);
            var count = window.FindControl<Border>("GitCount")!;
            Assert.True(Ui.PumpUntil(() => count.IsVisible && ((TextBlock)count.Child!).Text == "2", 15), "no count of changed files");

            // Search opens ready to type in.
            Input.Click(window, window.FindControl<Button>("RailSearch")!);
            Assert.True(Ui.PumpUntil(() => window.FocusManager?.GetFocusedElement() is TextBox { Name: "SearchQuery" }, 5), $"the keyboard is in {window.FocusManager?.GetFocusedElement()}");

            shell.BottomPanel.Show(PanelIds.Terminal);
            window.Width = 1100;
            var more = window.FindControl<Button>("PanelMore")!;
            Assert.True(Ui.PumpUntil(() => more.IsEffectivelyVisible, 5), "tabs are out of reach and nothing says so");
            window.Width = 2200;
            Assert.True(Ui.PumpUntil(() => !more.IsVisible, 5), "still offered when every tab fits");
            window.Close();
            return 0;
        });
    }

    [Fact]
    public void FilesOfDifferentKindsLookDifferent()
    {
        var looks = new[] { "a.cs", "a.py", "a.js", "a.json", "README.md", "a.png", "a.sh", ".gitignore", "App.csproj" }.Select(n => (FileIcons.KeyOf(n), FileIcons.TintOf(n))).ToList();
        Assert.Equal(looks.Count, looks.Distinct().Count());
    }
}
