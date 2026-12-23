using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Wicked.App.Assistant;
using Wicked.Core;
using Wicked.Core.Acp;

namespace Wicked.App.Chat;

/// <summary>Something an outside agent lets its user choose, as a drop-down in the composer.</summary>
public sealed partial class OutsideOption : ObservableObject
{
    private readonly Action<string, string> _chosen;

    public OutsideOption(AcpOption option, Action<string, string> chosen)
    {
        ArgumentNullException.ThrowIfNull(option);
        (Id, Name, Choices, _chosen) = (option.Id, option.Name, option.Choices, chosen);
        _choice = option.Choices.FirstOrDefault(c => c.Value == option.Current);
    }

    public string Id { get; }

    public string Name { get; }

    public IReadOnlyList<AcpChoice> Choices { get; }

    [ObservableProperty]
    private AcpChoice? _choice;

    partial void OnChoiceChanged(AcpChoice? value)
    {
        if (value is not null) _chosen(Id, value.Value);
    }
}

/// <summary>Turns answered by a coding agent of the user's own, in place of a local model.</summary>
public sealed partial class ChatViewModel
{
    private const int EarlierCap = 20_000;

    /// <summary>The agents found on this PC, under the models in the picker.</summary>
    public ObservableCollection<ModelChoice> OutsideAgents { get; } = [];

    public bool HasOutsideAgents => OutsideAgents.Count > 0;

    public ObservableCollection<OutsideOption> OutsideOptions { get; } = [];

    public bool IsOutside => SelectedModel?.Outside is not null;

    public bool ShowsPrompt => !IsOutside;

    public bool ShowsAgentToggle => CanUseAgent && !IsOutside;

    public bool ShowsOutsideOptions => IsOutside && OutsideOptions.Count > 0;

    /// <summary>The line under "Ask anything".</summary>
    public string WelcomeText => SelectedModel is { Outside: not null } m
        ? $"{m.Name} uses its own account and model, so your code may leave this PC. Enter sends, Shift+Enter starts a new line."
        : AgentMode ? "Everything runs on this PC. The model can read and change this project, and it asks before it changes anything."
        : CanUseAgent ? "Everything runs on this PC. Turn on Agent below to let the model work on this project's files."
        : "Everything runs on this PC. Open a folder to let the model work on its files.";

    /// <summary>What an empty chat offers to begin with; none for a coding agent of another maker, which has its own ways.</summary>
    public IReadOnlyList<string> Starters => SelectedModel?.Outside is not null ? []
        : !AgentMode ? ["Explain how something works", "Write a small script for me"]
        : ActiveFileName is { } file ? ["Explain what this project does", $"Look for bugs in {file}", "Add a feature to this project"]
        : ["Explain what this project does", "Look for bugs in this project", "Add a feature to this project"];

    private void WelcomeChanged()
    {
        OnPropertyChanged(nameof(WelcomeText));
        OnPropertyChanged(nameof(Starters));
    }

    private void WireOutside()
    {
        if (_host.Outside is { } outside) outside.OptionsChanged += options => Dispatcher.UIThread.Post(() => ShowOptions(options));
    }

    /// <summary>Looks for the agents again (the picker opened, or a chat came back that used one).</summary>
    public async Task FindOutsideAgentsAsync()
    {
        if (_host.Outside is not { } outside) return;
        var found = await outside.FindAsync();
        for (var i = OutsideAgents.Count - 1; i >= 0; i--)
        {
            if (found.All(a => a.Id != OutsideAgents[i].Id)) OutsideAgents.RemoveAt(i);
        }

        foreach (var agent in found)
        {
            if (OutsideAgents.FirstOrDefault(c => c.Id == agent.Id) is { } known) known.Outside = agent;
            else OutsideAgents.Add(new ModelChoice(agent.Id, this) { Name = agent.Name, Outside = agent });
        }

        OnPropertyChanged(nameof(HasOutsideAgents));
        RefreshModels();
    }

    partial void OnSelectedModelChanged(ModelChoice? value)
    {
        if (value?.Outside is null) OutsideOptions.Clear();
        OnPropertyChanged(nameof(IsOutside));
        OnPropertyChanged(nameof(ShowsPrompt));
        OnPropertyChanged(nameof(ShowsAgentToggle));
        OnPropertyChanged(nameof(ShowsOutsideOptions));
        OnPropertyChanged(nameof(CanPlan));
        WelcomeChanged();
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(ShowsInstalling));
        OnPropertyChanged(nameof(ShowsNoModel));
    }

    /// <summary>The user picked an agent: it starts now, so what it lets them choose is there before the first question.</summary>
    private async Task PrepareOutsideAsync(AcpAgent agent)
    {
        if (_host.Outside is not { } outside) return;
        if (outside.Folder is null)
        {
            ComposerNote = $"Open a folder first: {agent.Name} works in one.";
            return;
        }

        try
        {
            // A chat already going starts its session with the next question, which brings what was said.
            await outside.PrepareAsync(agent, Messages.Count == 0 ? _conversationId : Guid.Empty);
        }
        catch (Exception ex) when (ex is AcpException or IOException or OperationCanceledException)
        {
            if (SelectedModel?.Id == agent.Id) ComposerNote = ex.Message;
        }
    }

    private void ShowOptions(IReadOnlyList<AcpOption> options)
    {
        OutsideOptions.Clear();
        if (IsOutside)
        {
            foreach (var option in options) OutsideOptions.Add(new OutsideOption(option, (id, value) => _ = ChooseAsync(id, value)));
        }

        OnPropertyChanged(nameof(ShowsOutsideOptions));
    }

    private async Task ChooseAsync(string option, string value)
    {
        try
        {
            if (_host.Outside is { } outside) await outside.ChooseAsync(option, value);
        }
        catch (AcpException ex)
        {
            ComposerNote = ex.Message;
        }
    }

    /// <summary>What was said before, for an agent that was not there to hear it: the newest that fits.</summary>
    private string Earlier(int count)
    {
        var parts = new List<string>();
        var length = 0;
        foreach (var m in Messages.Take(count).Reverse())
        {
            if (m.Text.Length == 0) continue;
            var part = $"{(m.IsUser ? "User" : "Assistant")}: {m.Text}";
            if (length + part.Length > EarlierCap) break;
            length += part.Length;
            parts.Insert(0, part);
        }

        return parts.Count == 0 ? "" : $"Earlier in this conversation:\n\n{string.Join("\n\n", parts)}\n\nNow:\n\n";
    }

    private Task<TurnResult> OutsidePumpAsync(AcpAgent agent, OutsideAgents outside, ChatMessageViewModel target, CancellationToken ct)
    {
        // The question is the last message but one; this reply is the last.
        var heard = Messages.Count - 2;
        var question = Messages[heard].SentText ?? Messages[heard].Text;
        var earlier = Earlier(heard);
        var conversation = _conversationId;
        if (outside.UnsavedFiles() is { Count: > 0 } unsaved)
        {
            ComposerNote = $"{string.Join(", ", unsaved.Take(3))}{(unsaved.Count > 3 ? $" and {unsaved.Count - 3} more" : "")} {(unsaved.Count == 1 ? "has" : "have")} unsaved changes that {agent.Name} may not see.";
        }

        return Task.Run(async () =>
        {
            var renderer = new StreamRenderer(target.PostFrame);
            renderer.Start();
            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var reason = "stop";
            string? error = null;
            var clock = Stopwatch.StartNew();
            try
            {
                var ended = await outside.AskAsync(agent, conversation, heard, earlier, question, new MessageSteps(target),
                    text =>
                    {
                        content.Append(text);
                        renderer.AppendContent(text);
                    },
                    text =>
                    {
                        reasoning.Append(text);
                        renderer.AppendReasoning(text);
                    },
                    (used, size) => Dispatcher.UIThread.Post(() => ShowContext((int)Math.Min(int.MaxValue, used), (int)Math.Min(int.MaxValue, size))), ct).ConfigureAwait(false);
                (reason, error) = ended switch
                {
                    "cancelled" => ("canceled", null),
                    "refusal" => ("error", $"{agent.Name} declined to answer."),
                    "max_tokens" => ("length", null),
                    "max_turn_requests" => ("error", $"{agent.Name} stopped at its own limit of steps; ask it to go on."),
                    _ => ("stop", (string?)null),
                };
            }
            catch (OperationCanceledException)
            {
                reason = "canceled";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                Log.Warn($"A turn of {agent.Name} failed: {ex.Message}");
                error = ex.Message;
                reason = "error";
            }

            var frame = await renderer.CompleteAsync().ConfigureAwait(false);
            return new TurnResult(content.ToString().TrimEnd(), reasoning.ToString(), null, reason, error, frame, clock.Elapsed);
        });
    }
}
