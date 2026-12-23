using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.Editor.Model;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests.Lsp;

/// <summary>
/// A project on TypeScript 7 in the real window, served by the project's own compiler (<c>tsc --lsp</c>): its errors show
/// and go, a suggestion and Go to Definition answer, and a file made on disk is known to the server without opening it.
/// Skipped unless <c>WICKED_REAL_TYPESCRIPT</c> names a folder with <c>node_modules/typescript</c> 7 or later installed
/// (<c>npm install typescript</c> in an empty folder makes one); the test works on a copy of it.
/// </summary>
public sealed class RealTypeScriptTests
{
    private const string Shop = """
        export interface Item {
            name: string;
            price: number;
        }

        export function total(items: Item[]): number {
            return items.reduce((sum, item) => sum + item.price, 0);
        }

        """;

    private const string Main = """
        import { total, Item } from "./shop.js";

        const items: Item[] = [{ name: "Pencil", price: 2 }];
        const wrong: number = "text";
        console.log(total(items), wrong);

        """;

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            // The programs in .bin are links into the packages: kept as links, so the compiler still finds its package.
            if (new FileInfo(file).LinkTarget is { } link) File.CreateSymbolicLink(target, link);
            else File.Copy(file, target);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }

        foreach (var folder in Directory.EnumerateDirectories(from)) Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AProjectOnTypeScript7GetsErrorsSuggestionsAndDefinitionsFromItsOwnCompiler()
    {
        var source = Environment.GetEnvironmentVariable("WICKED_REAL_TYPESCRIPT");
        Assert.SkipUnless(source is { Length: > 0 } && Directory.Exists(Path.Combine(source, "node_modules", "typescript")),
            "set WICKED_REAL_TYPESCRIPT to a folder with TypeScript 7 or later in its node_modules to try the real server");
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Copy(Path.Combine(source!, "node_modules"), Path.Combine(root, "node_modules"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "package.json"), """{ "name": "sample", "version": "1.0.0", "private": true, "type": "module" }""");
        File.WriteAllText(Path.Combine(root, "tsconfig.json"), """{ "compilerOptions": { "target": "es2022", "module": "nodenext", "strict": true, "noEmit": true }, "include": ["src"] }""");
        File.WriteAllText(Path.Combine(root, "src", "shop.ts"), Shop);
        File.WriteAllText(Path.Combine(root, "src", "main.ts"), Main);

        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var tab = OpenByClicks(window, shell, "src", "main.ts");
            var doc = tab.Document;
            string Problems()
            {
                // What is listed, the text as it stands, and the end of the server's own log: enough to tell who is wrong.
                var listed = string.Join(" | ", shell.Language.Problems.Files.SelectMany(f => f.Items).Select(p => $"{Path.GetFileName(p.Path)}:{p.Line + 1} {p.Message}"));
                var log = Path.Combine(profile.Paths.Logs, "lsp", "lsp-typescript.log");
                var tail = File.Exists(log) ? string.Join("\n", File.ReadLines(log).TakeLast(25)) : "(no server log)";
                return $"[{listed}]\n--- text\n{doc.Text}\n--- server log\n{tail}";
            }

            // The project's own compiler is the server.
            Assert.True(Ui.PumpUntil(() => shell.Language.DocumentFor(tab)?.Client is not null, 60), "no language server took the file");
            var client = shell.Language.DocumentFor(tab)!.Client!;
            Assert.Equal("typescript", client.ServerName);
            Assert.True(client.PullsDiagnostics);

            // The type error is listed and marked.
            Assert.True(Ui.PumpUntil(() => shell.Language.Problems.Errors == 1, 60), $"problems: {Problems()}");
            var problem = shell.Language.Problems.Files.SelectMany(f => f.Items).Single(p => p.IsError);
            Assert.Equal(3, problem.Line);
            Assert.Contains("not assignable to type 'number'", problem.Message, StringComparison.Ordinal);

            // Fixed in the editor: it goes without a save.
            var at = doc.Text.ToString().IndexOf("\"text\"", StringComparison.Ordinal);
            doc.SetSelections([new Selection(at, at + "\"text\"".Length)]);
            window.KeyTextInput("7");
            Assert.True(Ui.PumpUntil(() => shell.Language.Problems.Errors == 0, 30), $"the problem stayed: {Problems()}");

            // A suggestion from the server, and Go to Definition into the other file.
            var ui = shell.Language.UiFor(tab.Editor!)!;
            doc.SetSelections([Selection.Caret(doc.Text.Length)]);
            foreach (var c in "tot")
            {
                window.KeyTextInput(c.ToString());
                Ui.Pump(0.08);
            }

            Assert.True(Ui.PumpUntil(() => ui.SuggestionsOpen && ui.Suggestions.Any(s => s.Label == "total"), 30), $"no suggestion of total: {string.Join(",", ui.Suggestions.Take(8).Select(s => s.Label))}");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);
            for (var i = 0; i < 3; i++) Input.Chord(window, Key.Back, RawInputModifiers.None);
            var call = doc.Text.ToString().IndexOf("total(items)", StringComparison.Ordinal) + 2;
            doc.SetSelections([Selection.Caret(call)]);
            Input.Chord(window, Key.F12, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.Title == "shop.ts", 30), $"F12 went to {shell.Workbench.ActiveTab?.Title}");

            // A file made on disk by something else, never opened: the server hears of it from Wicked, so importing it is no error.
            File.WriteAllText(Path.Combine(root, "src", "extra.ts"), "export const extra = 3;\n");
            Ui.Pump(1.5);
            var back = shell.Workbench.OpenAsync(Path.Combine(root, "src", "main.ts"));
            Assert.True(Ui.PumpUntil(() => back.IsCompleted && shell.Workbench.ActiveTab == tab && tab.Editor!.IsAttachedToVisualTree(), 10));
            Ui.Pump(0.3);
            Input.Click(window, tab.Editor!);
            Assert.True(Ui.PumpUntil(() => tab.Editor!.IsFocused, 5), "the editor did not take the keyboard");
            doc.SetSelections([Selection.Caret(0)]);
            void Line(string text)
            {
                window.KeyTextInput(text);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Ui.Pump(0.1);
            }

            Line("import { extra } from \"./extra.js\";");
            Line("console.log(extra);");
            Assert.StartsWith("import { extra } from \"./extra.js\";\nconsole.log(extra);\n", doc.Text.ToString(), StringComparison.Ordinal);
            Ui.Pump(2);
            Assert.True(Ui.PumpUntil(() => shell.Language.Problems.Errors == 0, 30), $"the new file is not known: {Problems()}");

            // A mistake against the new file shows that the server did read it: a file it did not know would make extra
            // anything at all, and nothing could be wrong with it.
            Line("const n: string = extra;");
            Assert.True(Ui.PumpUntil(() => shell.Language.Problems.Errors == 1, 30), $"problems: {Problems()}");
            Assert.Contains("'number' is not assignable to type 'string'", shell.Language.Problems.Files.SelectMany(f => f.Items).Single(p => p.IsError).Message, StringComparison.Ordinal);

            // Another program rewrites that file (it is open in no tab): the server is told, and the mistake is one no longer.
            File.WriteAllText(Path.Combine(root, "src", "extra.ts"), "export const extra = \"now a string\";\n");
            Assert.True(Ui.PumpUntil(() => shell.Language.Problems.Errors == 0, 30), $"the change on disk did not reach the server: {Problems()}");
            window.Close();
            return 0;
        });
    }
}
