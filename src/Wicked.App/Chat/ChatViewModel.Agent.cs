using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Wicked.App.Assistant;
using Wicked.Core;
using Wicked.Core.Chat;

namespace Wicked.App.Chat;

/// <summary>
/// Agent mode (D18): the model gets the workspace's tools, and a turn runs until it stops calling them — each call shown as
/// a step in the reply, the ones that change something waiting on the user's consent. The calls and their answers ride
/// with the turn, so the next question has them.
/// </summary>
public sealed partial class ChatViewModel
{
    public const int MaxAgentSteps = 30;

    private const string AgentInstructions = """
        You are the coding agent of Wicked, an IDE, working in the user's project on their own computer. Use the tools to
        look before you change anything: list and search the files, read the parts that matter, then make small, exact
        edits with edit_file. Run commands (builds, tests) with run_command when they help you check your work. Keep going
        until the task is done or you need the user, then say briefly what you did and what is left. Never invent file
        contents: read them.
        """;

    /// <summary>
    /// Plan mode: the same agent with its hands tied. It may look and may not touch, and it answers with a plan the user
    /// reads before anything changes.
    /// </summary>
    private const string PlanInstructions = """
        You are the coding agent of Wicked, an IDE, working in Plan mode in the user's project on their own computer. In
        this mode you may only look: list and search the files and read the parts that matter. You cannot edit, create
        or run anything yet. Work out how to do what the user asks, then answer with a short numbered plan: which files
        change and what changes in each, which commands will check the work, and what you are unsure of. Do not write
        out the full code of the changes. The user reads the plan, and then lets you carry it out.
        """;

    /// <summary>The tools that only look, which are all a plan may use.</summary>
    public static readonly IReadOnlySet<string> PlanTools = new HashSet<string>(StringComparer.Ordinal) { "read_file", "list_files", "search_text", "search_code", "get_problems", "read_skill", "read_web_page", "search_web" };

    /// <summary>What the Run button under a plan sends.</summary>
    public const string RunPlanText = "Carry out the plan above.";

    /// <summary>Plan first: the agent reads and proposes, and changes nothing until its plan is run. Only with Agent on.</summary>
    [ObservableProperty]
    private bool _planMode;

    /// <summary>The Plan chip shows beside Agent while Agent is on.</summary>
    public bool CanPlan => ShowsAgentToggle && AgentMode;

    /// <summary>"Run this plan" under a plan: Plan goes off and the agent is told to carry the plan out, with every tool.</summary>
    internal async Task RunPlanAsync(ChatMessageViewModel plan)
    {
        if (IsStreaming || !CanUseAgent) return;
        plan.IsPlan = false;
        PlanMode = false;
        AgentMode = true;
        Draft = RunPlanText;
        await SendCommand.ExecuteAsync(null);
    }

    /// <summary>Told to the model in Ask mode while a project is open, so a request to write files sends the user to Agent.</summary>
    private const string AskInstructions = """
        This chat is in Ask mode: you cannot read, create or change the project's files. When asked to create or change
        files, say so in one line and suggest switching on Agent (the Agent chip under the message box), which lets you
        make the changes in the project yourself.
        """;

    /// <summary>Ask (a chat) or Agent (the model may read, search, edit and run in the project, asking first for changes).</summary>
    [ObservableProperty]
    private bool _agentMode;

    /// <summary>The user's mode (D30): Agent until they turn it off, kept while no project is open to use it in.</summary>
    private bool _agentWanted = true;

    partial void OnAgentModeChanged(bool value)
    {
        if (CanUseAgent) _agentWanted = value;
        OnPropertyChanged(nameof(CanPlan));
        WelcomeChanged();
    }

    /// <summary>A project came or went: Agent follows it, in the mode the user last chose.</summary>
    private void FollowAgentAvailability()
    {
        AgentMode = CanUseAgent && _agentWanted;
        WelcomeChanged(); // a folder can come with Agent left off
    }

    public bool CanUseAgent => _host.Agent is not null;

    /// <summary>The open file goes with the question (the composer's chip); a click leaves it out.</summary>
    [ObservableProperty]
    private bool _includeActiveFile = true;

    /// <summary>The chip's text: the file in front of the user, or nothing.</summary>
    public string? ActiveFileName => _host.ActiveFileName;

    public bool HasActiveFile => ActiveFileName is not null;

    internal void ActiveFileChanged()
    {
        OnPropertyChanged(nameof(ActiveFileName));
        OnPropertyChanged(nameof(HasActiveFile));
        OnPropertyChanged(nameof(Starters));
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ToggleAgentMode() => AgentMode = !AgentMode && CanUseAgent;

    /// <summary>The steps of a turn, shown in its message (posted to the UI thread).</summary>
    private sealed class MessageSteps(ChatMessageViewModel message) : IAgentSteps
    {
        /// <summary>The model's words that no step has taken yet: the next one shows them above itself.</summary>
        public IReadOnlyList<MdBlock> Said { get; set; } = [];

        /// <summary>Where they end in the reply's text.</summary>
        public int SaidTo { get; set; }

        public Task<AgentStep> AddAsync(string icon, string text) => Dispatcher.UIThread.InvokeAsync(() =>
        {
            var step = new AgentStep(icon, text) { Said = Said, SaidTo = Said.Count > 0 ? SaidTo : 0 };
            if (Said.Count > 0) message.Blocks = []; // they are above the step now; the next frame holds what comes after
            Said = [];
            step.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentStep.State)) message.StepsChanged();
            };
            message.Steps.Add(step);
            message.StepsChanged();
            return step;
        }).GetTask();

        public Task UpdateAsync(Action change) => Dispatcher.UIThread.InvokeAsync(change).GetTask();

        public Task ChangedAsync(AgentFileChange change) => Dispatcher.UIThread.InvokeAsync(() => message.RecordChange(change)).GetTask();
    }

    /// <summary>What the next question tells the model first (the user took a turn's changes back), then nothing again.</summary>
    private string _noteForModel = "";

    /// <summary>"Undo all" on a reply: every file the turn changed goes back, and the model is told with the next question.</summary>
    internal async Task UndoChangesAsync(ChatMessageViewModel message)
    {
        if (_host.Agent is not { } tools || !message.CanUndoChanges) return;
        if (IsStreaming) await StopAndWaitAsync();
        var said = await tools.UndoAsync(message.Changes);
        message.ChangesTakenBack(said.Length > 0 ? said : "Nothing was left to put back.");
        _noteForModel = "Note: the user took back the file changes of an earlier turn of yours. " + said + " Read a file again before you rely on what it holds.\n\n";
    }

    /// <summary>
    /// One agent turn. <paramref name="contextSize"/> is the context the model is loaded with when that is known already (the
    /// engine's own count replaces it after the first round): the conversation is kept inside it by dropping old tool output.
    /// </summary>
    private Task<TurnResult> AgentPumpAsync(ChatRequest request, ChatMessageViewModel target, IAgentTools tools, int? contextSize, CancellationToken ct, bool plan = false) => Task.Run(async () =>
    {
        var renderer = new StreamRenderer(target.PostFrame);
        renderer.Start();
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        ChatUsage? usage = null;
        var reason = "stop";
        string? error = null;
        var clock = Stopwatch.StartNew();
        var steps = new MessageSteps(target);
        try
        {
            var workspace = await tools.DescribeAsync(ct).ConfigureAwait(false);
            if (tools is WorkspaceAgentTools workspaceTools) await workspaceTools.AskForProjectServersAsync(steps, ct).ConfigureAwait(false);
            // The tools as they stand once the workspace has been looked at (its skills and its servers add theirs). A
            // plan is made with the ones that only look; the model is not shown the others.
            IReadOnlyList<ChatTool> offered = plan ? [.. tools.Definitions.Where(t => PlanTools.Contains(t.Name))] : tools.Definitions;
            var messages = new List<ChatMessage>();
            var system = request.Messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Content;
            messages.Add(new ChatMessage(ChatRole.System, (plan ? PlanInstructions : AgentInstructions) + "\n" + workspace + (system is { Length: > 0 } ? "\n" + system : "")));
            messages.AddRange(request.Messages.Where(m => m.Role != ChatRole.System));
            // Earlier turns ride along with their tool calls: make room before the first request, by estimate.
            if (contextSize is > 0)
            {
                var start = AgentContext.Estimate(messages) + offered.Sum(t => AgentContext.Estimate(t.Description) + AgentContext.Estimate(t.Parameters.GetRawText()));
                if (start > contextSize.Value * AgentContext.Full) AgentContext.Trim(messages, start - (int)(contextSize.Value * AgentContext.Target), keepLast: 1);
            }

            for (var round = 0; round < MaxAgentSteps; round++)
            {
                var calls = new SortedDictionary<int, (string? Id, string? Name, StringBuilder Arguments)>();
                var said = new StringBuilder();
                for (var attempt = 0; ; attempt++)
                {
                    // Whether anything of this round's reply has been shown: a reply that broke off before that can be asked for again unseen.
                    var shown = false;
                    try
                    {
                        await foreach (var chunk in _services.Chat.StreamAsync(request with { Messages = messages, Tools = offered }, ct).WithCancellation(ct).ConfigureAwait(false))
                        {
                            switch (chunk)
                            {
                                case ContentDelta delta:
                                    shown = true;
                                    said.Append(delta.Text);
                                    content.Append(delta.Text);
                                    renderer.AppendContent(delta.Text);
                                    break;
                                case ReasoningDelta delta:
                                    shown = true;
                                    reasoning.Append(delta.Text);
                                    renderer.AppendReasoning(delta.Text);
                                    break;
                                case ToolCallDelta call:
                                    shown = true;
                                    if (!calls.TryGetValue(call.Index, out var entry)) calls[call.Index] = entry = (null, null, new StringBuilder());
                                    calls[call.Index] = (call.Id ?? entry.Id, call.Name ?? entry.Name, entry.Arguments.Append(call.Arguments));
                                    break;
                                case ChatUsage u:
                                    usage = u;
                                    break;
                                case ChatFinished finished:
                                    reason = finished.Reason;
                                    break;
                            }
                        }

                        break;
                    }
                    catch (ChatException ex) when (ex.OutputUnreadable && !shown && attempt < ChatException.UnreadableRetries && !ct.IsCancellationRequested)
                    {
                        // The model began a step in a form the engine could not read: the same request again, which it answers differently.
                    }
                }

                var window = usage?.ContextSize ?? contextSize;
                // Cut off at a length limit: the last call is half written, so none of them is run, and the turn says why.
                if (reason == "length")
                {
                    error = AgentContext.CutOffReason(usage, window);
                    break;
                }

                // No calls: the model has answered.
                if (calls.Count == 0 || reason == "canceled") break;
                // A call whose arguments are not a JSON object is not run, and is kept as an empty one: the engine refuses a
                // conversation that shows it a call it cannot parse, which would end every later turn of this chat.
                var broken = new HashSet<string>(StringComparer.Ordinal);
                var made = calls.Select((kv, i) =>
                {
                    var id = kv.Value.Id ?? $"call_{round}_{i}";
                    var arguments = kv.Value.Arguments.Length == 0 ? "{}" : kv.Value.Arguments.ToString();
                    if (AgentContext.IsJsonObject(arguments)) return new ChatToolCall(id, kv.Value.Name ?? "", arguments);
                    broken.Add(id);
                    return new ChatToolCall(id, kv.Value.Name ?? "", "{}");
                }).ToList();
                var asked = new ChatMessage(ChatRole.Assistant, said.ToString(), ToolCalls: made);
                messages.Add(asked);
                if (said.Length > 0)
                {
                    steps.Said = [.. steps.Said, .. renderer.Cut()];
                    steps.SaidTo = content.Length;
                }

                await Dispatcher.UIThread.InvokeAsync(() => target.Transcript.Add(asked));
                var added = 0;
                foreach (var call in made)
                {
                    string answer;
                    if (broken.Contains(call.Id))
                    {
                        var step = await steps.AddAsync("Icon.CircleAlert", $"{call.Name}: the call was not complete").ConfigureAwait(false);
                        await steps.UpdateAsync(() => step.State = StepState.Failed).ConfigureAwait(false);
                        answer = $"The arguments of this {call.Name} call were not a complete JSON object, so nothing was done. Send the call again, whole.";
                    }
                    else if (plan && !PlanTools.Contains(call.Name))
                    {
                        // A model may call a tool it was not offered (it saw it in an earlier turn): in a plan, nothing but looking runs.
                        var step = await steps.AddAsync("Icon.CircleAlert", $"{call.Name}: not in Plan mode").ConfigureAwait(false);
                        await steps.UpdateAsync(() => step.State = StepState.Denied).ConfigureAwait(false);
                        answer = "This is Plan mode: nothing may be edited, created or run. Finish the plan; the user will let you carry it out afterwards.";
                    }
                    else
                    {
                        answer = AgentContext.Cap(await tools.RunAsync(call, steps, ct).ConfigureAwait(false), window);
                    }

                    var told = new ChatMessage(ChatRole.Tool, answer, ToolCallId: call.Id);
                    messages.Add(told);
                    added += AgentContext.Estimate(told);
                    await Dispatcher.UIThread.InvokeAsync(() => target.Transcript.Add(told));
                }

                // What the engine counted for this round, plus the answers just added, is the next request: when that nears
                // the context, old tool output goes (this round's stays).
                if (window is > 0 && usage is not null)
                {
                    var next = usage.PromptTokens + usage.CompletionTokens + added;
                    if (next > window.Value * AgentContext.Full) AgentContext.Trim(messages, next - (int)(window.Value * AgentContext.Target), keepLast: made.Count + 1);
                }

                if (said.Length > 0) content.Append("\n\n");

                if (round == MaxAgentSteps - 1) error = $"The agent stopped after {MaxAgentSteps} rounds of tools; ask it to go on.";
            }
        }
        catch (OperationCanceledException)
        {
            reason = "canceled";
        }
        catch (ChatException ex)
        {
            error = ex.Message;
            reason = "error";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Log.Error("An agent turn failed", ex);
            error = $"The agent failed: {ex.Message}";
            reason = "error";
        }

        var frame = await renderer.CompleteAsync().ConfigureAwait(false);
        // Words whose step never came (the turn was stopped there) are still shown.
        if (steps.Said.Count > 0) frame = frame with { Content = [.. steps.Said, .. frame.Content] };
        return new TurnResult(content.ToString().TrimEnd(), reasoning.ToString(), usage, reason, error, frame, clock.Elapsed);
    });
}
