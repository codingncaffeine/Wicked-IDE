using System.Diagnostics;
using System.Globalization;
using System.Text;
using Wicked.App.Assistant;
using Wicked.Core;
using Wicked.Tests.Models;

namespace Wicked.Tests.Chat;

/// <summary>
/// A whole agent job in the window with a real model: an empty project, a request for an app, every step allowed. It checks
/// what Wicked answers for (the context, whole tool calls, files on disk, no error), not how good the model's app is.
/// Skipped unless <c>WICKED_REAL_AGENT</c> names a folder that holds <c>profile</c> (an engine and a model in its data
/// folder) and <c>project</c>. The model runs commands, so it belongs in a sandbox. The report is <c>report.txt</c> there.
/// </summary>
[Collection(RealEngineCollection.Name)]
public sealed class RealAgentTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task ARealModelBuildsAnAppFromAnEmptyFolder()
    {
        var folder = Environment.GetEnvironmentVariable("WICKED_REAL_AGENT");
        Assert.SkipUnless(folder is { Length: > 0 }, "set WICKED_REAL_AGENT to a folder with a profile and a project to run an agent job on a real model");
        var minutes = double.Parse(Environment.GetEnvironmentVariable("WICKED_REAL_AGENT_MINUTES") ?? "10", CultureInfo.InvariantCulture);
        var project = Path.Combine(folder!, "project");
        var report = Path.Combine(folder!, "report.txt");
        var home = Path.Combine(folder!, "profile");
        var paths = WickedPaths.Resolve(v => v == WickedPaths.HomeVariable ? home : null);
        paths.EnsureCreated();
        File.WriteAllText(report, "");
        var clock = Stopwatch.StartNew();
        void Say(string line) => File.AppendAllText(report, string.Create(CultureInfo.InvariantCulture, $"{clock.Elapsed.TotalSeconds,6:0.0} {line}\n"));

        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(paths);
            _ = shell.Models.StartAsync(allowNetwork: false);
            _ = shell.Chat.StartAsync("");
            var opened = shell.OpenFolderAndRememberAsync(project);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && shell.Workbench.Index is not null, 20), "the folder did not open");
            var chat = shell.Chat;
            Assert.True(Ui.PumpUntil(() => chat.HasSelectedModel && chat.AgentMode, 30), "no model, or not an agent");
            Say($"model {chat.SelectedModel!.Id}");

            chat.Draft = File.ReadAllText(Path.Combine(folder!, "request.txt")).Trim();
            chat.SendCommand.Execute(null);
            var seen = new Dictionary<AgentStep, StepState>();
            var end = DateTime.UtcNow.AddMinutes(minutes);
            var finished = false;
            var goOn = 3; // as a user would, when the agent stops at its step limit and says to ask it to go on
            while (DateTime.UtcNow < end && !finished)
            {
                Ui.Pump(0.25);
                foreach (var step in chat.Messages.Last().Steps.ToList())
                {
                    if (step.IsAsking) step.AllowCommand.Execute(null);
                    if (seen.TryGetValue(step, out var state) && state == step.State) continue;
                    seen[step] = step.State;
                    if (!step.IsRunning && !step.IsAsking) Say($"{step.State}: {step.Text}");
                }

                finished = !chat.IsStreaming && chat.Messages.Count > 1;
                if (!finished || goOn == 0 || chat.Messages.Last().Error?.Contains("ask it to go on", StringComparison.Ordinal) != true) continue;
                goOn--;
                finished = false;
                Say("go on");
                chat.Draft = "go on";
                chat.SendCommand.Execute(null);
                Ui.Pump(0.5);
            }

            var reply = chat.Messages.Last();
            if (!finished)
            {
                Say("STOPPED: out of time");
                var stopped = chat.StopAndWaitAsync();
                Ui.PumpUntil(() => stopped.IsCompleted, 20);
            }

            var context = shell.Models.Services!.Runtime.Models.FirstOrDefault(m => m.Id == chat.SelectedModel!.Id)?.ContextSize;
            var transcript = new StringBuilder();
            foreach (var message in chat.Messages.SelectMany(m => m.Transcript))
            {
                transcript.Append("\n== ").Append(message.Role).Append('\n').Append(message.Content).Append('\n');
                foreach (var call in message.ToolCalls ?? []) transcript.Append("-> ").Append(call.Name).Append(' ').Append(call.Arguments).Append('\n');
            }

            File.WriteAllText(Path.Combine(folder!, "transcript.txt"), transcript.ToString());
            Say($"context {context} | steps {reply.Steps.Count} | failed {reply.Steps.Count(s => s.State == StepState.Failed)} | finished {finished} | error: {reply.Error}");
            Say("answer: " + reply.Text.ReplaceLineEndings(" "));
            ModelsUi.Shot(window, "real-agent");
            var unloaded = shell.Models.Services!.Runtime.UnloadAsync(chat.SelectedModel!.Id);
            Ui.PumpUntil(() => unloaded.IsCompleted, 30);
            window.Close();

            Assert.True(context >= 16384, $"the context is {context}");
            Assert.True(string.IsNullOrEmpty(reply.Error), reply.Error);
            Assert.DoesNotContain(reply.Steps, s => s.Text.Contains("the call was not complete", StringComparison.Ordinal));
            Assert.Contains(reply.Steps, s => s.State == StepState.Done);
            Assert.True(finished, "the turn was still going when the time ran out");
            return 0;
        });
    }
}
