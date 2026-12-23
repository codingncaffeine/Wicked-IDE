using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.Core.Lsp;
using Wicked.Editor.Model;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests.Lsp;

/// <summary>
/// The language servers Wicked sets up by itself, in the real window, from Install to their first answers: Pyright,
/// rust-analyzer, csharp-ls and gopls. For each: the install the footer offers, the file taken by the server, an error
/// listed and gone once it is fixed, a suggestion, Go to Definition into another file, and a file that another program
/// makes and rewrites on disk known to the server without ever being opened.
/// Skipped unless <c>WICKED_REAL_SERVERS</c> names a folder to keep the installed servers in: the first run installs
/// into it (and needs the network), later runs find them there. A language whose tools are not on this machine (Go for
/// gopls, Node.js for Pyright) is skipped by itself.
/// </summary>
public sealed class RealServersTests
{
    /// <summary>A small project with one mistake in it, and what the walk does to it.</summary>
    /// <param name="Server">The server's id in the catalog.</param>
    /// <param name="Needs">A program the language's tools need on the PATH, or null.</param>
    /// <param name="Files">The project: relative paths and their text.</param>
    /// <param name="Open">The folders to click through and the file to open.</param>
    /// <param name="Wrong">The text that is the mistake, and what to type over it.</param>
    /// <param name="Says">A part of the error's message.</param>
    /// <param name="Suggest">What is typed on a new last line, and the suggestion that must be offered.</param>
    /// <param name="Definition">The text F12 is pressed in, and the file it leads to.</param>
    /// <param name="Made">A file made on disk, and the same file rewritten.</param>
    /// <param name="Use">Lines typed at the top of the opened file that use the new file, correctly.</param>
    /// <param name="Misuse">A line that is wrong while the new file reads as first made, and right once it is rewritten.</param>
    /// <param name="Saves">The server checks the file as it is on disk (a compiler run on save): each edit is saved with Ctrl+S.</param>
    /// <param name="Prepare">A command run in the project before it is opened (what making the project would have run), or null.</param>
    public sealed record Walk(string Server, string? Needs, (string Path, string Text)[] Files, string[] Open, (string Text, string Fix) Wrong, string Says,
        (string Typed, string Offered) Suggest, (string At, string Leads) Definition, (string Path, string First, string Rewritten) Made, string[] Use, string Misuse,
        bool Saves = false, string[]? Prepare = null)
    {
        public override string ToString() => Server;
    }

    public static TheoryData<Walk> Walks =>
    [
        new Walk("pyright", "node",
            [
                ("shop.py", "class Item:\n    def __init__(self, name: str, price: float) -> None:\n        self.name = name\n        self.price = price\n\n\ndef total(items: list[Item]) -> float:\n    return sum(item.price for item in items)\n"),
                ("main.py", "from shop import Item, total\n\nitems = [Item(\"Pencil\", 2.0)]\nwrong: int = \"text\"\nprint(total(items), wrong)\n"),
            ],
            ["main.py"], ("\"text\"", "7"), "is not assignable to declared type \"int\"", ("tot", "total"), ("total(items)", "shop.py"),
            ("extra.py", "EXTRA = 3\n", "EXTRA = \"now a string\"\n"), ["from extra import EXTRA", "print(EXTRA)"], "label: str = EXTRA"),
        new Walk("rust-analyzer", "cargo",
            [
                ("Cargo.toml", "[package]\nname = \"shop\"\nversion = \"0.1.0\"\nedition = \"2021\"\n\n[dependencies]\n"),
                ("src/shop.rs", "pub struct Item {\n    pub name: String,\n    pub price: f64,\n}\n\npub fn total(items: &[Item]) -> f64 {\n    items.iter().map(|item| item.price).sum()\n}\n"),
                ("src/main.rs", "mod shop;\nuse shop::{total, Item};\n\nfn main() {\n    let items = vec![Item { name: String::from(\"Pencil\"), price: 2.0 }];\n    let wrong: i32 = \"text\";\n    let sum = total(&items);\n    println!(\"{} {} {}\", sum, items[0].name, wrong);\n}\n"),
            ],
            ["src", "main.rs"], ("\"text\"", "7"), "mismatched types", ("fn other() { tot", "total"), ("total(&items)", "shop.rs"),
            ("src/extra.rs", "pub const EXTRA: i32 = 3;\n", "pub const EXTRA: &str = \"now a string\";\n"), ["mod extra;", "pub fn show() { println!(\"{}\", extra::EXTRA); }"], "pub const LABEL: &str = extra::EXTRA;", Saves: true),
        new Walk("csharp-ls", "dotnet",
            [
                ("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n</Project>\n"),
                ("Item.cs", "namespace Shop;\n\npublic sealed record Item(string Name, decimal Price);\n\npublic static class Prices\n{\n    public static decimal Total(IEnumerable<Item> items) => items.Sum(item => item.Price);\n}\n"),
                ("Program.cs", "using Shop;\n\nvar items = new[] { new Item(\"Pencil\", 2m) };\nint wrong = \"text\";\nConsole.WriteLine($\"{Prices.Total(items)} {wrong}\");\n"),
            ],
            ["Program.cs"], ("\"text\"", "7"), "Cannot implicitly convert type 'string' to 'int'", ("Console.WriteLine(Prices.Tot", "Total"), ("Total(items)", "Item.cs"),
            ("Extra.cs", "namespace Shop;\n\npublic static class Extra\n{\n    public const int Value = 3;\n}\n", "namespace Shop;\n\npublic static class Extra\n{\n    public const string Value = \"now a string\";\n}\n"),
            ["Console.WriteLine(Extra.Value);"], "string label = Extra.Value;", Prepare: ["dotnet", "restore"]),
        new Walk("gopls", "go",
            [
                ("go.mod", "module shop\n\ngo 1.22\n"),
                ("shop.go", "package main\n\ntype Item struct {\n\tName  string\n\tPrice float64\n}\n\nfunc total(items []Item) float64 {\n\tsum := 0.0\n\tfor _, item := range items {\n\t\tsum += item.Price\n\t}\n\treturn sum\n}\n"),
                ("main.go", "package main\n\nimport \"fmt\"\n\nfunc main() {\n\titems := []Item{{Name: \"Pencil\", Price: 2}}\n\tvar wrong int = \"text\"\n\tfmt.Println(total(items), wrong)\n}\n"),
            ],
            ["main.go"], ("\"text\"", "7"), "cannot use \"text\"", ("func other() { tot", "total"), ("total(items)", "shop.go"),
            ("extra.go", "package main\n\nconst Extra = 3\n", "package main\n\nconst Extra = \"now a string\"\n"), ["var shown = Extra"], "var label string = Extra"),
    ];

    private static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Any(dir => File.Exists(Path.Combine(dir, program)));

    /// <summary>Copies a folder with its links and its files' modes, so that the programs in it still run.</summary>
    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (new FileInfo(file).LinkTarget is { } link) File.CreateSymbolicLink(target, link);
            else File.Copy(file, target, overwrite: true);
            if (!OperatingSystem.IsWindows() && new FileInfo(file).LinkTarget is null) File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }

        foreach (var folder in Directory.EnumerateDirectories(from))
        {
            if (new DirectoryInfo(folder).LinkTarget is { } link) Directory.CreateSymbolicLink(Path.Combine(to, Path.GetFileName(folder)), link);
            else Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
        }
    }

    [Trait("Tier", "Window")]
    [Theory]
    [MemberData(nameof(Walks))]
    public async Task AServerWickedInstallsAnswersInTheWindow(Walk walk)
    {
        var kept = Environment.GetEnvironmentVariable("WICKED_REAL_SERVERS");
        Assert.SkipUnless(kept is { Length: > 0 }, "set WICKED_REAL_SERVERS to a folder that keeps the installed servers to try the real ones");
        Assert.SkipUnless(walk.Needs is null || OnPath(walk.Needs), $"{walk.Needs} is not installed on this machine");
        var spec = LanguageServerCatalog.ById(walk.Server)!;
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        foreach (var (path, text) in walk.Files)
        {
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        if (walk.Prepare is { } prepare)
        {
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(prepare[0], prepare[1..]) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var said = await made.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken) + await made.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await made.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(made.ExitCode == 0, $"{string.Join(' ', prepare)} failed: {said}");
        }

        // What an earlier run installed is put where Wicked keeps its servers; anything else is installed in the walk.
        var store = Path.Combine(kept!, "servers", spec.Id);
        var own = Path.Combine(profile.Paths.Data, "servers", spec.Id);
        if (Directory.Exists(store)) Copy(store, own);

        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var tab = OpenByClicks(window, shell, walk.Open);
            var doc = tab.Document;
            string State()
            {
                // What is listed, the text as it stands, and the end of the server's own log: enough to tell who is wrong.
                var listed = string.Join(" | ", shell.Language.Problems.Files.SelectMany(f => f.Items).Select(p => $"{Path.GetFileName(p.Path)}:{p.Line + 1} {(p.IsError ? "error" : "other")} {p.Message}"));
                var logs = Path.Combine(profile.Paths.Logs, "lsp");
                var log = Directory.Exists(logs) ? Directory.EnumerateFiles(logs).FirstOrDefault(f => Path.GetFileName(f).Contains(spec.Id, StringComparison.Ordinal)) : null;
                var tail = log is null ? "(no server log)" : string.Join("\n", File.ReadLines(log).TakeLast(30));
                var output = shell.Output.Channels.FirstOrDefault(c => c.Name.Contains("language server", StringComparison.Ordinal))?.Document.Text.ToString() ?? "";
                return $"[{listed}]\n--- notices\n{string.Join("\n", shell.Notices.All.Select(n => n.Text))}\n--- text\n{doc.Text}\n--- server log\n{tail}\n--- output\n{string.Join("\n", output.Split('\n').TakeLast(25))}";
            }

            int Errors() => shell.Language.Problems.Files.SelectMany(f => f.Items).Count(p => p.IsError);
            void Save()
            {
                if (!walk.Saves) return;
                var saved = shell.RunCommandAsync("workbench.action.files.save");
                Assert.True(Ui.PumpUntil(() => saved.IsCompleted && !tab.IsDirty, 10), "the file was not saved");
            }

            // Not installed yet: the install the footer offers, then the open file is taken by the new server.
            if (!Directory.Exists(store))
            {
                var install = shell.Language.InstallAsync(spec);
                Assert.True(Ui.PumpUntil(() => install.IsCompleted, 900), $"the install did not finish: {State()}");
                Assert.True(Directory.Exists(own), $"nothing was installed: {State()}");
            }

            Assert.True(Ui.PumpUntil(() => shell.Language.DocumentFor(tab)?.Client is not null, 120), $"no language server took the file: {State()}");
            // Kept for the next run only once it has started: a folder a failed install left is not a server.
            if (!Directory.Exists(store)) Copy(own, store);
            var client = shell.Language.DocumentFor(tab)!.Client!;
            TestContext.Current.SendDiagnosticMessage($"{spec.Id}: {client.ServerName}, asks for problems {client.PullsDiagnostics}");

            // The mistake is listed, on its line.
            var wrongLine = doc.Text.Position(doc.Text.ToString().IndexOf(walk.Wrong.Text, StringComparison.Ordinal)).Line;
            Assert.True(Ui.PumpUntil(() => shell.Language.Problems.Files.SelectMany(f => f.Items).Any(p => p.IsError && p.Line == wrongLine && p.Message.Contains(walk.Says, StringComparison.Ordinal)), 240),
                $"the mistake was not listed: {State()}");

            // Fixed in the editor: it goes without a save.
            var at = doc.Text.ToString().IndexOf(walk.Wrong.Text, StringComparison.Ordinal);
            doc.SetSelections([new Selection(at, at + walk.Wrong.Text.Length)]);
            Input.Click(window, tab.Editor!);
            doc.SetSelections([new Selection(at, at + walk.Wrong.Text.Length)]);
            window.KeyTextInput(walk.Wrong.Fix);
            Save();
            Assert.True(Ui.PumpUntil(() => Errors() == 0, 120), $"the problem stayed: {State()}");

            // A suggestion from the server on a new last line.
            var ui = shell.Language.UiFor(tab.Editor!)!;
            doc.SetSelections([Selection.Caret(doc.Text.Length)]);
            var before = doc.Text.ToString();
            foreach (var c in walk.Suggest.Typed)
            {
                window.KeyTextInput(c.ToString());
                Ui.Pump(0.08);
            }

            Assert.True(Ui.PumpUntil(() => ui.SuggestionsOpen && ui.Suggestions.Any(s => s.Label.StartsWith(walk.Suggest.Offered, StringComparison.Ordinal)), 60),
                $"{walk.Suggest.Offered} was not suggested: {string.Join(",", ui.Suggestions.Take(8).Select(s => s.Label))}\n{State()}");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);
            doc.Apply([new TextChange(before.Length, doc.Text.Length - before.Length, "")], [Selection.Caret(before.Length)]);
            Assert.Equal(before, doc.Text.ToString());

            // Go to Definition into the other file.
            doc.SetSelections([Selection.Caret(doc.Text.ToString().IndexOf(walk.Definition.At, StringComparison.Ordinal) + 2)]);
            Input.Chord(window, Key.F12, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.Title == walk.Definition.Leads, 60), $"F12 went to {shell.Workbench.ActiveTab?.Title}: {State()}");

            // A file made on disk by something else, never opened: using it is no mistake.
            var made = Path.Combine(root, walk.Made.Path.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllText(made, walk.Made.First);
            Ui.Pump(1.5);
            var back = shell.Workbench.OpenAsync(tab.Path!);
            Assert.True(Ui.PumpUntil(() => back.IsCompleted && shell.Workbench.ActiveTab == tab && tab.Editor!.IsAttachedToVisualTree(), 10));
            Ui.Pump(0.3);
            var end = doc.Text.Length;
            doc.Apply([new TextChange(end, 0, (doc.Text.ToString().EndsWith('\n') ? "" : "\n") + string.Join("\n", walk.Use) + "\n")], [Selection.Caret(end)]);
            Save();
            Ui.Pump(2);
            Assert.True(Ui.PumpUntil(() => Errors() == 0, 120), $"the new file is not known: {State()}");

            // A mistake against the new file shows that the server did read it.
            end = doc.Text.Length;
            doc.Apply([new TextChange(end, 0, walk.Misuse + "\n")], [Selection.Caret(end)]);
            Save();
            Assert.True(Ui.PumpUntil(() => Errors() >= 1, 120), $"a mistake against the new file was not seen: {State()}");

            // Another program rewrites that file (it is open in no tab): the server is told, and the mistake is one no longer.
            File.WriteAllText(made, walk.Made.Rewritten);
            if (walk.Saves)
            {
                // A server that checks with a compiler run does so when a file is saved, here as in any editor: the open
                // file is saved once more, and that run reads the rewritten file.
                Ui.Pump(1.5);
                end = doc.Text.Length;
                doc.Apply([new TextChange(end, 0, "\n")], [Selection.Caret(end)]);
                Save();
            }

            Assert.True(Ui.PumpUntil(() => Errors() == 0, 120), $"the change on disk did not reach the server: {State()}");
            window.Close();
            return 0;
        });
    }
}
