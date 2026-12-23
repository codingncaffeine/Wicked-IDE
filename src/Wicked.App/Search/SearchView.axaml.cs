using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Wicked.App.Search;

/// <summary>The Search panel: Enter searches at once, a click on a match opens it, on a file folds it.</summary>
public partial class SearchView : UserControl
{
    public SearchView()
    {
        InitializeComponent();
        // In either box: Enter searches at once, Ctrl+Alt+Enter replaces everything found (what the button's tip promises),
        // and Alt+C, Alt+W and Alt+R switch the three options, as their tips say.
        void OnBoxKey(object? sender, KeyEventArgs e)
        {
            if (DataContext is not SearchViewModel vm) return;
            if (e.Key == Key.Enter && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt))
            {
                e.Handled = true;
                if (vm.ShowReplace && vm.ReplaceAllCommand.CanExecute(null)) vm.ReplaceAllCommand.Execute(null);
            }
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                _ = vm.RunAsync();
            }
            else if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.C or Key.W or Key.R)
            {
                e.Handled = true;
                if (e.Key == Key.C) vm.MatchCase = !vm.MatchCase;
                else if (e.Key == Key.W) vm.WholeWord = !vm.WholeWord;
                else vm.UseRegex = !vm.UseRegex;
            }
        }

        SearchQuery.AddHandler(KeyDownEvent, OnBoxKey, RoutingStrategies.Tunnel);
        SearchReplace.AddHandler(KeyDownEvent, OnBoxKey, RoutingStrategies.Tunnel);
        SearchResults.AddHandler(PointerReleasedEvent, (_, _) => Choose(), RoutingStrategies.Bubble, handledEventsToo: true);
        SearchResults.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Choose();
            e.Handled = true;
        };
    }

    /// <summary>The query box takes the keyboard with its text selected (Ctrl+Shift+F), as in VS Code.</summary>
    public void FocusQuery()
    {
        SearchQuery.Focus();
        SearchQuery.SelectAll();
    }

    private void Choose()
    {
        if (DataContext is not SearchViewModel vm) return;
        switch (SearchResults.SelectedItem)
        {
            case SearchMatchRow match:
                vm.OpenCommand.Execute(match);
                break;
            case SearchFileRow file:
                vm.ToggleCommand.Execute(file);
                break;
        }
    }
}
