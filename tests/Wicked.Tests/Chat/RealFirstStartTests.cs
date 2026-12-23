using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Wicked.Core;
using Wicked.Tests.Models;

namespace Wicked.Tests.Chat;

/// <summary>
/// The first start as a new user has it: an empty profile, the real catalog, a real engine and model downloaded with the
/// buttons in the window, and a first answer. Skipped unless <c>WICKED_REAL_FIRST_START</c> names an empty folder for the
/// profile; it downloads several gigabytes. What happened when is in <c>report.txt</c> there.
/// </summary>
[Collection(RealEngineCollection.Name)]
public sealed class RealFirstStartTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task FromNoModelToAFirstAnswerWithNothingButTheButtons()
    {
        var folder = Environment.GetEnvironmentVariable("WICKED_REAL_FIRST_START");
        Assert.SkipUnless(folder is { Length: > 0 }, "set WICKED_REAL_FIRST_START to an empty folder to install a real model and chat with it");
        var paths = WickedPaths.Resolve(v => v == WickedPaths.HomeVariable ? Path.Combine(folder!, "profile") : null);
        paths.EnsureCreated();
        var report = Path.Combine(folder!, "report.txt");
        File.WriteAllText(report, "");
        var clock = Stopwatch.StartNew();
        void Say(string line) => File.AppendAllText(report, string.Create(CultureInfo.InvariantCulture, $"{clock.Elapsed.TotalSeconds,6:0.0} {line}\n"));

        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(paths);
            _ = shell.StartAsync();
            Ui.Pump(2);
            ModelsUi.Shot(window, "first-1-start");
            // A folder used before holds the model already: then only the chat is walked.
            if (!Ui.PumpUntil(() => shell.Chat.SelectedModel is not null, 3))
            {
                Input.Click(window, ChatUi.Control<Button>(window, "OpenModelsButton"));
                Assert.True(Ui.PumpUntil(() => shell.Models.Picks.Count > 0 && ModelsUi.Cards(window).Any(), 60), "no recommendations");
                Say("recommended: " + string.Join(" | ", shell.Models.Picks.Select(p => $"{p.Role} {p.Name} {p.Quant} {p.Details} - {p.Reason}")));
                Ui.Pump(0.5);
                ModelsUi.Shot(window, "first-2-models");

                var card = shell.Models.Picks.MinBy(p => p.Pick.Tier.Size)!;
                var box = ModelsUi.Card(window, card.Name);
                box.BringIntoView();
                Ui.Pump(0.3);
                Input.Click(window, ModelsUi.Labeled(box, "Install")!);
                Ui.Pump(4);
                ModelsUi.Shot(window, "first-3-installing");
                var said = "";
                var shot = false;
                Assert.True(Ui.PumpUntil(() =>
                {
                    var status = $"{card.Item.Status} | footer: {window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Name == "NoticeText")?.Text}";
                    var kind = new string([.. status.Where(c => !char.IsDigit(c))]);
                    if (kind != said) Say(status);
                    said = kind;
                    if (!shot && card.Item.Progress > 0.3) ModelsUi.Shot(window, "first-4-halfway");
                    shot |= card.Item.Progress > 0.3;
                    return shell.Chat.SelectedModel is not null && !card.Item.Busy;
                }, 1500), "the install did not finish: " + card.Item.Status);
                Say("installed; the chat uses " + shell.Chat.SelectedModel!.Name);
                Ui.Pump(1);
                ModelsUi.Shot(window, "first-5-installed");
            }

            // Fewer layers on the graphics card leave it more room, for a run beside other work.
            if (Environment.GetEnvironmentVariable("WICKED_REAL_GPU_LAYERS") is { Length: > 0 } layers)
            {
                var runtime = shell.Models.Services.Runtime;
                var id = shell.Chat.SelectedModel!.Id;
                var saved = runtime.SaveSettingsAsync(id, runtime.GetSettings(id) with { GpuLayers = layers, ContextSize = 16384 });
                Assert.True(Ui.PumpUntil(() => saved.IsCompleted, 20));
            }

            if (Environment.GetEnvironmentVariable("WICKED_REAL_NO_THINKING") == "1") Input.Click(window, ChatUi.Control<Avalonia.Controls.Primitives.ToggleButton>(window, "ThinkToggle"));
            var asked = shell.Chat.Messages.Count; // a folder used before opens its last chat again
            ChatUi.Send(window, "In one short sentence, what is a compiler?");
            Ui.Pump(1);
            ModelsUi.Shot(window, "first-6-waiting");
            Assert.True(Ui.PumpUntil(() => shell.Chat.Messages.Count == asked + 2 && !shell.Chat.IsStreaming, 240), "no answer");
            var reply = shell.Chat.Messages[^1];
            Say($"answer: {reply.Text} | error: {reply.Error}");
            ModelsUi.Shot(window, "first-7-answer");
            var unloaded = shell.Models.Services.Runtime.UnloadAsync(shell.Chat.SelectedModel!.Id);
            Ui.PumpUntil(() => unloaded.IsCompleted, 30);
            window.Close();
            Assert.True(string.IsNullOrEmpty(reply.Error), reply.Error);
            Assert.NotEmpty(reply.Text);
            return 0;
        });
    }
}
