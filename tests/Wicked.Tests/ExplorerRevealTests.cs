using Avalonia.Controls;
using Wicked.App.Workbench;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests;

/// <summary>The Explorer follows the file in front, except into the folders nobody wants unfolded.</summary>
public sealed class ExplorerRevealTests
{
    private static IEnumerable<string> Shown(Window window) => Rows(window).Select(r => ((ExplorerNode)r.DataContext!).Name);

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFileInNodeModulesOpensWithoutUnfoldingTheTreeAndTheSettingsSayWhichFoldersAreLeftAlone()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        foreach (var folder in new[] { "src", Path.Combine("node_modules", "lib"), "vendor", "docs" }) Directory.CreateDirectory(Path.Combine(root, folder));
        File.WriteAllText(Path.Combine(root, "src", "app.js"), "import lib from 'lib';\n");
        File.WriteAllText(Path.Combine(root, "node_modules", "lib", "index.js"), "export default 1;\n");
        File.WriteAllText(Path.Combine(root, "vendor", "x.js"), "var x;\n");
        File.WriteAllText(Path.Combine(root, "docs", "guide.md"), "# Guide\n");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var bench = shell.Workbench;

            // A file of the project: its folder opens and the file is selected, as before.
            var app = bench.OpenAsync(Path.Combine(root, "src", "app.js"));
            Assert.True(Ui.PumpUntil(() => app.IsCompleted && bench.Revealed?.Name == "app.js" && Shown(window).Contains("app.js"), 5), "the project's own file was not shown in the Explorer");

            // Go to Definition lands in node_modules: the file opens, and the tree stays as it was.
            var lib = bench.OpenAsync(Path.Combine(root, "node_modules", "lib", "index.js"));
            Assert.True(Ui.PumpUntil(() => lib.IsCompleted && bench.ActiveTab?.Title == "index.js", 5), "the library file did not open");
            Ui.Pump(0.4);
            Assert.DoesNotContain("lib", Shown(window));
            Assert.DoesNotContain("index.js", Shown(window));
            Assert.Equal("app.js", bench.Revealed?.Name);

            // Asked for by name, it is shown all the same.
            var reveal = shell.RunCommandAsync("workbench.files.action.showActiveFileInExplorer");
            Assert.True(Ui.PumpUntil(() => reveal.IsCompleted && bench.Revealed?.Name == "index.js" && Shown(window).Contains("index.js"), 5), "Reveal Active File in Explorer View did not show the library file");

            // A folder of the user's own choosing is left alone too.
            var custom = shell.UpdateSettingsAsync(s => s with { ExplorerAutoRevealExclude = new() { ["**/node_modules"] = true, ["**/vendor"] = true, ["**/docs"] = false } });
            Assert.True(Ui.PumpUntil(() => custom.IsCompleted, 5));
            var vendor = bench.OpenAsync(Path.Combine(root, "vendor", "x.js"));
            Assert.True(Ui.PumpUntil(() => vendor.IsCompleted && bench.ActiveTab?.Title == "x.js", 5), "the vendor file did not open");
            Ui.Pump(0.4);
            Assert.DoesNotContain("x.js", Shown(window));
            // A pattern set to false is not applied.
            var guide = bench.OpenAsync(Path.Combine(root, "docs", "guide.md"));
            Assert.True(Ui.PumpUntil(() => guide.IsCompleted && Shown(window).Contains("guide.md"), 5), "a pattern set to false kept a file out of the Explorer");

            // With the Explorer told not to follow at all, no file unfolds anything.
            var off = shell.UpdateSettingsAsync(s => s with { ExplorerAutoReveal = false, ExplorerAutoRevealExclude = [] });
            Assert.True(Ui.PumpUntil(() => off.IsCompleted, 5));
            bench.ActiveGroup.Activate(vendor.Result!);
            Ui.Pump(0.4);
            Assert.DoesNotContain("x.js", Shown(window));
            window.Close();
            return 0;
        });
    }
}
