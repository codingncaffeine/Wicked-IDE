using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Wicked.App.Editor;
using Wicked.App.Shell;
using Wicked.Tests.Models;

namespace Wicked.Tests.Themes;

/// <summary>The window's areas are told apart and its tabs look like tabs, in every theme that comes with Wicked.</summary>
public sealed class WindowShapeTests
{
    private static readonly string[] Names = ["Nordic", "Nordic Light", "Wicked Dark", "Wicked Light", "Ember", "Neon", "Paper", "High Contrast"];

    private static uint Drawn(IBrush? brush) => ((ISolidColorBrush)brush!).Color.ToUInt32();

    private static Rect Place(Visual v, Visual window) => new(v.TranslatePoint(default, window)!.Value, v.Bounds.Size);

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TabsStandOnAStripAndTheOpenOneJoinsWhatIsBelow()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.cs"), "namespace Demo;\n\npublic sealed class Shelf\n{\n    public int Count { get; set; }\n}\n");
        File.WriteAllText(Path.Combine(root, "notes.md"), "# Notes\n");
        await Ui.Run(() =>
        {
            var (window, shell) = WorkbenchWindowTests.OpenWorkbench(profile, root);
            var services = EditorServices.Ready.Result;
            try
            {
                foreach (var file in new[] { "notes.md", "a.cs" })
                {
                    var opening = shell.Workbench.OpenAsync(Path.Combine(root, file));
                    Assert.True(Ui.PumpUntil(() => opening.IsCompleted, 10));
                    shell.Workbench.ActiveTab!.IsPreview = false;
                }

                shell.BottomPanel.Show(PanelIds.Problems);
                Ui.Pump(0.3);
                IEnumerable<T> All<T>(string kind) where T : Control => window.GetVisualDescendants().OfType<T>().Where(c => c.Classes.Contains(kind) && c.IsEffectivelyVisible);
                foreach (var name in Names)
                {
                    shell.Themes.Apply(shell.Themes.Find(name), services);
                    Ui.Pump(0.1);
                    var strip = All<Border>("tabstrip").First(s => s.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("tab")));
                    var tabs = strip.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("tab")).ToList();
                    Assert.Equal(2, tabs.Count);
                    var open = tabs.Single(t => t.Classes.Contains("active"));
                    var closed = tabs.Single(t => !t.Classes.Contains("active"));
                    if (name != "High Contrast") Assert.True(Drawn(open.Background) != Drawn(strip.Background), $"{name}: the open tab has the color of the strip");
                    Assert.All(tabs, t => Assert.NotEqual(Drawn(strip.Background), Drawn(t.BorderBrush)));
                    Assert.Equal(Place(strip, window).Bottom, Place(open, window).Bottom); // over the strip's line, down to the page
                    Assert.Equal(Place(strip, window).Bottom - 1, Place(closed, window).Bottom);
                    Assert.True(open.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("tabmark")).IsVisible);
                    Assert.False(closed.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("tabmark")).IsVisible);

                    // The areas: an outline each, and heads that line up.
                    foreach (var area in All<Border>("panel"))
                    {
                        Assert.NotEqual(Drawn(window.FindControl<Grid>("TitleBar")!.Background), Drawn(area.BorderBrush));
                        Assert.NotEqual(Drawn(area.Background), Drawn(area.BorderBrush));
                    }

                    var heads = All<Border>("areahead").Append(strip).Select(h => Place(h, window)).ToList();
                    Assert.Equal(3, heads.Count);
                    Assert.All(heads, h => Assert.Equal((heads[0].Top, heads[0].Bottom), (h.Top, h.Bottom)));
                    ModelsUi.Shot(window, "shape-" + name.Replace(' ', '-').ToLowerInvariant());
                }

                shell.Themes.Apply(shell.Themes.Find("Nordic"), services);
                shell.BottomPanel.Show(PanelIds.Terminal);
                var terminal = shell.RunCommandAsync("workbench.action.terminal.new");
                Assert.True(Ui.PumpUntil(() => terminal.IsCompleted && shell.Terminal.ActiveTerminal?.Session is not null, 20), "no terminal");
                Ui.Pump(0.6);
                ModelsUi.Shot(window, "shape-terminal");
                foreach (var side in new[] { App.ViewModels.SidePanel.Models, App.ViewModels.SidePanel.Debug, App.ViewModels.SidePanel.SourceControl, App.ViewModels.SidePanel.Extensions })
                {
                    shell.Panel = side;
                    Ui.Pump(0.3);
                    ModelsUi.Shot(window, "shape-side-" + side.ToString().ToLowerInvariant());
                }

                // Too narrow for every tab: the one a command opens is brought into the row.
                window.Width = 900;
                Ui.Pump(0.3);
                shell.BottomPanel.Show(PanelIds.ApiLog);
                var row = window.FindControl<ScrollViewer>("PanelTabsScroll")!;
                Assert.True(Ui.PumpUntil(() => All<Button>("paneltab").Any(b => b.Classes.Contains("active") && Place(row, window).Inflate(1).Contains(Place(b, window))), 5), "the open tab is out of sight");
                ModelsUi.Shot(window, "shape-narrow");
                window.Width = 1440;

                Assert.True(shell.Navigate("panel/models"));
                shell.Models.OpenBrowseCommand.Execute(null);
                Ui.Pump(0.3);
                ModelsUi.Shot(window, "shape-browse");
                shell.Models.Browse.Close();
            }
            finally
            {
                shell.Themes.Apply(shell.Themes.Find("Wicked Dark"), services); // what a window no test has themed draws with
                services.Apply(new Wicked.Core.Settings.WickedSettings());
                window.Close();
            }

            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheOpenTabInSettingsIsTheSectionShown()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            shell.SettingsOpen = true;
            Button? Open() => window.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(p => p.Name == "SettingsTabs")?.Children.OfType<Button>().SingleOrDefault(b => b.Classes.Contains("active"));
            Assert.True(Ui.PumpUntil(() => Open()?.Name == "JumpEditor", 5), "no tab is open");
            var row = window.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "SettingsTabs");
            var strip = Place(window.GetVisualDescendants().OfType<ScrollViewer>().First(p => p.Name == "SettingsTabsScroll"), window);
            Assert.True(Place(row.Children[^1], window).Right <= strip.Right, $"the tabs end at {Place(row.Children[^1], window).Right}, the row at {strip.Right}");
            foreach (var name in new[] { "JumpRuntime", "JumpServer", "JumpFiles" })
            {
                Input.Click(window, row.Children.OfType<Button>().Single(b => b.Name == name));
                Assert.True(Ui.PumpUntil(() => Open()?.Name == name, 5), $"{name} was pressed, {Open()?.Name} is open");
                Ui.Pump(0.2);
                Assert.Equal(name, Open()?.Name);
                Assert.Equal(name["Jump".Length..], Avalonia.Automation.AutomationProperties.GetName(Open()!)); // what a screen reader says
                if (name == "JumpRuntime") ModelsUi.Shot(window, "shape-settings");
            }

            window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "SettingsSections").Offset = default;
            Assert.True(Ui.PumpUntil(() => Open()?.Name == "JumpEditor", 5), "the tabs do not follow the scrolling");
            Input.Click(window, row.Children.OfType<Button>().Single(b => b.Name == "JumpAll"));
            Assert.True(Ui.PumpUntil(() => Open()?.Name == "JumpAll", 5), $"{Open()?.Name} is open");
            window.Close();
            return 0;
        });
    }

    /// <summary>
    /// A drop-down list that reaches the bottom of the window, or runs past it, is not the window's edge: the pointer over
    /// its last entries does not resize the window. The window's own content at the edge still does.
    /// </summary>
    [Trait("Tier", "Window")]
    [Fact]
    public async Task APopUpOverTheWindowsEdgeIsNotTakenForTheEdge()
    {
        await Ui.Run(() =>
        {
            var list = new ComboBox { ItemsSource = Enumerable.Range(1, 40).Select(i => $"Theme {i}").ToList(), SelectedIndex = 0, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
            var own = new Border { Background = Avalonia.Media.Brushes.Gray };
            var window = new Window { Width = 600, Height = 400, WindowDecorations = WindowDecorations.None, Content = new DockPanel { Children = { list, own } } };
            DockPanel.SetDock(list, Dock.Top);
            window.Show();
            Ui.Pump(0.2);
            var bottom = new Point(300, window.Bounds.Height - 2);
            Assert.Equal(WindowEdge.South, Wicked.App.Shell.WindowFrame.EdgeFor(window, own, bottom));
            // Past the window there is no edge, whatever the event came from.
            Assert.Null(Wicked.App.Shell.WindowFrame.EdgeFor(window, own, new Point(300, window.Bounds.Height + 200)));

            list.IsDropDownOpen = true;
            Assert.True(Ui.PumpUntil(() => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(list).OfType<ComboBoxItem>().Any(i => i.IsEffectivelyVisible), 5), "the list did not open");
            var entry = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(list).OfType<ComboBoxItem>().First(i => i.IsEffectivelyVisible);
            Assert.Null(Wicked.App.Shell.WindowFrame.EdgeFor(window, entry, bottom));
            Assert.Null(Wicked.App.Shell.WindowFrame.EdgeFor(window, entry, new Point(300, window.Bounds.Height + 200)));
            list.IsDropDownOpen = false;
            window.Close();
            return 0;
        });
    }
}
