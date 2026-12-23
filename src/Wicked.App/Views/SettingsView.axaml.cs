using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Wicked.App.ViewModels;

namespace Wicked.App.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _model;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.SectionRequested -= Show;
            _model = DataContext as SettingsViewModel;
            if (_model is null) return;
            _model.SectionRequested += Show;
            _model.FolderPicker = PickFolderAsync;
            _model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.IsSearching)) MarkSection();
            };
        };
        SettingsSections.ScrollChanged += (_, _) => MarkSection();
        SettingsSections.LayoutUpdated += (_, _) =>
        {
            if (_marked || SettingsSections.Extent.Height <= 0) return;
            _marked = true;
            MarkSection();
        };
    }

    private void OnJump(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string section }) return;
        _model?.ShowSectionsCommand.Execute(null);
        Show(section);
    }

    /// <summary>A setting's "…": copy its id, or the line settings.json would hold (VS Code's gear menu).</summary>
    private void OnSettingMore(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SettingRow row } button || _model is null) return;
        var copyId = new MenuItem { Header = "Copy Setting ID" };
        copyId.Click += (_, _) => _ = CopyAsync(row.Key);
        var items = new List<MenuItem> { copyId };
        if (!row.Info.Secret)
        {
            var copyJson = new MenuItem { Header = "Copy Setting as JSON" };
            copyJson.Click += (_, _) => _ = CopyAsync(_model.SettingJson(row));
            items.Add(copyJson);
        }

        items.Add(new MenuItem { Header = "Reset Setting", IsEnabled = row.IsModified, Command = row.ResetCommand });
        new ContextMenu { ItemsSource = items }.Open(button);
    }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
    }

    /// <summary>Scrolls a section's heading to the top; the token box takes the keyboard when the section is Models (that is what sends people there).</summary>
    private void Show(string section) => Dispatcher.UIThread.Post(() =>
    {
        var name = "Section" + char.ToUpperInvariant(section[0]) + section[1..];
        // To the top: merely in view would leave a section's heading on the bottom edge with everything in it out of sight.
        if (this.FindControl<Control>(name) is { } heading && this.FindControl<ScrollViewer>("SettingsSections") is { Content: Visual page } scroller && heading.TranslatePoint(default, page) is { } at)
        {
            scroller.Offset = new Vector(0, at.Y);
            _jumped = (section, scroller.Offset.Y);
            MarkSection();
        }

        if (section == "models") this.FindControl<TextBox>("TokenBox")?.Focus();
    }, DispatcherPriority.Loaded);

    private bool _marked;

    /// <summary>The section a tab was pressed for and where that scrolled to: the last ones cannot reach the top, and are the one shown all the same.</summary>
    private (string Section, double Offset)? _jumped;

    /// <summary>The open tab is the section at the top of what is shown, also while scrolling by hand.</summary>
    private void MarkSection()
    {
        if (this.FindControl<ScrollViewer>("SettingsSections") is not { Content: Visual page } scroller || this.FindControl<StackPanel>("SettingsTabs") is not { } row) return;
        var top = scroller.Offset.Y;
        if (_jumped is { } jumped && Math.Abs(jumped.Offset - top) > 1) _jumped = null;
        string? open = null;
        foreach (var tab in row.Children.OfType<Button>())
        {
            if (tab.Tag is not string section) continue;
            var heading = this.FindControl<Control>("Section" + char.ToUpperInvariant(section[0]) + section[1..]);
            if (heading?.TranslatePoint(default, page) is { } at && at.Y <= top + 8) open = section;
        }

        open = _model?.IsSearching == true ? null : _jumped?.Section ?? open;
        foreach (var tab in row.Children.OfType<Button>())
        {
            if (tab.Tag is not string section) continue;
            var opened = section == open && !tab.Classes.Contains("active");
            tab.Classes.Set("active", section == open);
            if (opened) tab.BringIntoView(); // with a wide font the row can be longer than the dialog
        }
    }

    private async Task<string?> PickFolderAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return null;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Where should new models go?", AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
