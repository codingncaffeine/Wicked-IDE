using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Wicked.Core;
using Wicked.Core.Extensions;

namespace Wicked.Tests.Extensions;

/// <summary>A VS Code extension package made for a test: what a theme and language extension really ships.</summary>
internal static class Vsix
{
    public const string Package = """
        {
          "name": "Toy-Lang", "publisher": "Sample Maker", "displayName": "%displayName%", "description": "%description%",
          "version": "2.3.1", "engines": { "vscode": "^1.80.0" },
          "main": "./out/main.js",
          "repository": { "type": "git", "url": "https://example.test/toy-lang" },
          "contributes": {
            "themes": [ { "label": "Dusk", "uiTheme": "vs-dark", "path": "./themes/dusk.json" } ],
            "languages": [ { "id": "toy", "extensions": [ ".toy", ".ty" ], "filenames": [ "Toyfile" ], "configuration": "./language-configuration.json" } ],
            "grammars": [
              { "language": "toy", "scopeName": "source.toy", "path": "./syntaxes/toy.tmLanguage.json" },
              { "scopeName": "markdown.toy.codeblock", "path": "./syntaxes/inject.json", "injectTo": [ "text.html.markdown" ] }
            ],
            "snippets": [ { "language": "toy", "path": "./snippets/toy.json" } ],
            "keybindings": [
              { "command": "editor.action.commentLine", "key": "ctrl+;", "mac": "cmd+;", "when": "editorTextFocus && editorLangId == toy" },
              { "command": "toy.run", "key": "f9" },
              { "command": "toy.nokey" }
            ],
            "configurationDefaults": { "editor.tabSize": 3, "[toy]": { "editor.wordWrap": "on" } },
            "commands": [ { "command": "toy.run", "title": "Run Toy" } ],
            "viewsContainers": { "activitybar": [] }
          }
        }
        """;

    public const string Strings = """{ "displayName": "Toy Language", "description": { "message": "Colors, snippets and a theme for Toy." } }""";

    public const string Theme = """
        { "name": "Dusk", "type": "dark", "colors": { "editor.background": "#221133", "foreground": "#EEDDFF", "titleBar.activeBackground": "#110022" },
          "tokenColors": [ { "scope": "keyword", "settings": { "foreground": "#FF88CC" } } ] }
        """;

    /// <summary>Writes the package to <paramref name="path"/>; <paramref name="package"/> replaces its package.json.</summary>
    public static string Write(string path, string? package = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        Add("[Content_Types].xml", "<Types/>");
        Add("extension.vsixmanifest", "<PackageManifest/>");
        Add("extension/package.json", package ?? Package);
        Add("extension/package.nls.json", Strings);
        Add("extension/themes/dusk.json", Theme);
        Add("extension/syntaxes/toy.tmLanguage.json", """{ "scopeName": "source.toy", "patterns": [ { "match": "\\b(let|fn)\\b", "name": "keyword.control.toy" } ] }""");
        Add("extension/syntaxes/inject.json", "{}");
        Add("extension/language-configuration.json", """{ "comments": { "lineComment": "#" } }""");
        Add("extension/snippets/toy.json", """{ "Function": { "prefix": "fn", "body": [ "fn ${1:name}() {", "\t$0", "}" ] } }""");
        Add("extension/out/main.js", "throw new Error('Wicked must never run this');");
        return path;
    }
}

public sealed class VsCodeExtensionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void APackagesPartsThatAreNotCodeBecomeAManifestAndTheRestIsNamed()
    {
        var (result, problem) = VsCodePackage.Convert(Vsix.Package, VsCodePackage.ReadStrings(Vsix.Strings));

        Assert.Null(problem);
        var m = result!.Manifest;
        // Names as Wicked's manifests allow them; the shown name and the description from the package's strings file.
        Assert.Equal(("sample-maker", "toy-lang", "2.3.1", "Toy Language", "Colors, snippets and a theme for Toy."), (m.Publisher, m.Id, m.Version, m.Name, m.Description));
        Assert.Equal("https://example.test/toy-lang", m.Homepage);
        Assert.Equal("vscode", m.ImportedFrom);
        Assert.Null(m.Main); // its code is never named, so never loaded

        Assert.Equal(new ThemeContribution { Label = "Dusk", Path = "themes/dusk.json" }, Assert.Single(m.Contributes.Themes));
        var grammar = Assert.Single(m.Contributes.Grammars);
        Assert.Equal(("toy", "source.toy", "syntaxes/toy.tmLanguage.json", "language-configuration.json"), (grammar.Language, grammar.ScopeName, grammar.Path, grammar.Configuration));
        Assert.Equal([".toy", ".ty"], grammar.Extensions);
        Assert.Equal(["Toyfile"], grammar.FileNames);
        Assert.Equal(new SnippetContribution { Language = "toy", Path = "snippets/toy.json" }, Assert.Single(m.Contributes.Snippets));
        Assert.Equal(
            [new KeybindingContribution { Command = "editor.action.commentLine", Key = OperatingSystem.IsMacOS() ? "cmd+;" : "ctrl+;", When = "editorTextFocus && editorLangId == toy" },
             new KeybindingContribution { Command = "toy.run", Key = "f9" }],
            m.Contributes.Keybindings);
        Assert.Equal(["editor.tabSize"], m.Contributes.Settings.Keys);

        Assert.Equal(["its code", "commands", "views containers", "1 grammar that is not for a language of its own"], result.LeftOut);
        Assert.Equal(result.LeftOut, m.LeftOut);
        // What was made is a manifest Wicked's own reader accepts.
        var (read, why) = ExtensionManifest.Parse(System.Text.Json.JsonSerializer.Serialize(m));
        Assert.Null(why);
        Assert.Equal(m.FullId, read!.FullId);
    }

    [Theory]
    [InlineData("""{ "name": "runner", "publisher": "p", "version": "1.0.0", "main": "./out/x.js", "contributes": { "commands": [ { "command": "a", "title": "A" } ] } }""", "nothing Wicked can use without running its code (it offers its code, commands)")]
    [InlineData("""{ "name": "empty", "publisher": "p", "version": "1.0.0" }""", "nothing in it that Wicked can use")]
    [InlineData("""{ "name": "x", "version": "1.0.0", "contributes": { "themes": [ { "path": "a.json" } ] } }""", "no \"name\" or no \"publisher\"")]
    [InlineData("""{ "name": "x", "publisher": "p", "version": "soon", "contributes": { "themes": [ { "path": "a.json" } ] } }""", "no version such as 1.2.3")]
    [InlineData("""{ "name": "x", "publisher": "p", "version": "1.0.0", "contributes": { "themes": [ { "path": "../../outside.json" } ] } }""", "nothing in it that Wicked can use")]
    [InlineData("{ not json", "could not be read")]
    public void APackageWickedCannotUseSaysWhy(string package, string expected)
    {
        var (result, problem) = VsCodePackage.Convert(package);

        Assert.Null(result);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVsixInstallsItsThemeGrammarSnippetsAndKeysAndNeverItsCode()
    {
        using var scratch = new ScratchFolder();
        var bridge = new FakeBridge();
        await using var manager = new ExtensionManager(scratch.Sub("extensions"), bridge, new NoticeBoard());
        var vsix = Vsix.Write(Path.Combine(scratch.Sub("downloads"), "toy.vsix"));
        InstallRequest? asked = null;

        var installed = await manager.InstallFromZipAsync(vsix, request =>
        {
            asked = request;
            return Task.FromResult(true);
        }, Ct);

        Assert.NotNull(installed);
        Assert.Equal("sample-maker.toy-lang", installed.Id);
        Assert.False(installed.RunsCode);
        Assert.NotEqual(ExtensionState.Failed, installed.State);
        Assert.Contains("its code", asked!.Manifest.LeftOut!);
        var folder = installed.Folder;
        Assert.Equal("sample-maker.toy-lang-2.3.1", Path.GetFileName(folder));
        Assert.Equal([Path.Combine(folder, "themes", "dusk.json")], bridge.Themes);
        Assert.Equal([Path.Combine(folder, "snippets", "toy.json")], bridge.Snippets);
        var grammar = Assert.Single(bridge.Grammars);
        Assert.Equal(("toy", "source.toy", Path.Combine(folder, "syntaxes", "toy.tmLanguage.json")), (grammar.LanguageId, grammar.Scope, grammar.Path));
        Assert.Equal([".toy", ".ty"], grammar.Extensions);
        Assert.Contains("editor.action.commentLine=ctrl+; when editorTextFocus && editorLangId == toy", bridge.Keybindings);
        Assert.Empty(bridge.Commands); // nothing of its code ran, so nothing of its commands exists

        // It comes back after a restart as any installed extension does, from the manifest written beside its files.
        await using var again = new ExtensionManager(scratch.Sub("extensions"), new FakeBridge(), new NoticeBoard());
        await again.LoadAsync(Ct);
        Assert.Equal("Toy Language", Assert.Single(again.Installed).Name);
    }

    [Fact]
    public async Task AVsixThatIsOnlyCodeIsRefusedWithTheReason()
    {
        using var scratch = new ScratchFolder();
        await using var manager = new ExtensionManager(scratch.Sub("extensions"), new FakeBridge(), new NoticeBoard());
        var vsix = Vsix.Write(Path.Combine(scratch.Sub("downloads"), "code.vsix"),
            """{ "name": "runner", "publisher": "p", "version": "1.0.0", "main": "./out/main.js", "contributes": { "commands": [ { "command": "a", "title": "A" } ] } }""");

        var ex = await Assert.ThrowsAsync<ExtensionInstallException>(() => manager.InstallFromZipAsync(vsix, ExtensionKit.Yes, Ct));

        Assert.Contains("nothing Wicked can use without running its code", ex.Message, StringComparison.Ordinal);
        Assert.Empty(manager.Installed);
        Assert.DoesNotContain(Directory.EnumerateDirectories(scratch.Sub("extensions")), d => !Path.GetFileName(d).StartsWith('.'));
    }

    /// <summary>A stand-in for the registry: one extension, its package and the checksum published for it.</summary>
    internal static async Task<LocalServer> RegistryAsync(string vsixPath, string? publishedSha = null) =>
        await LocalServer.StartAsync(app =>
        {
            app.MapGet("/api/-/search", (HttpContext http) =>
            {
                var query = http.Request.Query["query"].ToString();
                var category = http.Request.Query["category"].ToString();
                var host = $"{http.Request.Scheme}://{http.Request.Host}";
                var hit = query.Length == 0 || "toy language dusk".Contains(query, StringComparison.OrdinalIgnoreCase);
                var extensions = hit && category is "" or "Themes"
                    ? $$"""
                        [ { "namespace": "Sample Maker", "name": "Toy-Lang", "displayName": "Toy Language", "description": "Colors, snippets and a theme for Toy.", "version": "2.3.1",
                            "downloadCount": 78444, "files": { "download": "{{host}}/files/toy.vsix", "sha256": "{{host}}/files/toy.sha256" } },
                          { "namespace": "broken", "name": "no-files", "version": "1.0.0" } ]
                        """
                    : "[]";
                return Results.Text($$"""{ "offset": 0, "totalSize": 1, "extensions": {{extensions}} }""", "application/json");
            });
            app.MapGet("/files/toy.vsix", () => Results.File(File.ReadAllBytes(vsixPath), "application/octet-stream"));
            app.MapGet("/files/toy.sha256", () => Results.Text(publishedSha ?? ExtensionKit.Sha256(vsixPath)));
        });

    [Fact]
    public async Task OpenVsxIsSearchedAndAnExtensionInstalledFromItIsCheckedAgainstItsChecksum()
    {
        using var scratch = new ScratchFolder();
        var vsix = Vsix.Write(Path.Combine(scratch.Sub("served"), "toy.vsix"));
        await using var server = await RegistryAsync(vsix);
        using var http = new HttpClient();
        var registry = new OpenVsx(http, server.Url("/api/"));

        // An entry with no package to download is not a row; a search in another category finds nothing.
        var found = Assert.Single(await registry.SearchAsync("toy", "Themes", ct: Ct));
        Assert.Equal(("Sample Maker", "Toy-Lang", "Toy Language", "2.3.1", 78444L), (found.Namespace, found.Name, found.DisplayName, found.Version, found.Downloads));
        Assert.Empty(await registry.SearchAsync("toy", "Keymaps", ct: Ct));
        Assert.Single(await registry.SearchAsync("", null, ct: Ct));

        var bridge = new FakeBridge();
        await using var manager = new ExtensionManager(scratch.Sub("extensions"), bridge, new NoticeBoard(), http: http);
        InstallRequest? asked = null;
        var installed = await manager.InstallFromOpenVsxAsync(found, request =>
        {
            asked = request;
            return Task.FromResult(true);
        }, Ct, registry);

        Assert.Equal("sample-maker.toy-lang", installed!.Id);
        Assert.True(asked!.Verified);
        Assert.Equal("open-vsx.org/Sample Maker/Toy-Lang", asked.Source);
        Assert.Single(bridge.Themes);
        // The downloaded package does not stay behind.
        Assert.DoesNotContain(Directory.EnumerateDirectories(scratch.Sub("extensions")), d => Path.GetFileName(d).StartsWith(".staging", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APackageThatDoesNotMatchItsPublishedChecksumIsNotInstalled()
    {
        using var scratch = new ScratchFolder();
        var vsix = Vsix.Write(Path.Combine(scratch.Sub("served"), "toy.vsix"));
        await using var server = await RegistryAsync(vsix, publishedSha: new string('0', 64));
        using var http = new HttpClient();
        var registry = new OpenVsx(http, server.Url("/api/"));
        var found = Assert.Single(await registry.SearchAsync("toy", "Themes", ct: Ct));
        await using var manager = new ExtensionManager(scratch.Sub("extensions"), new FakeBridge(), new NoticeBoard(), http: http);
        var asked = false;

        var ex = await Assert.ThrowsAsync<ExtensionInstallException>(() => manager.InstallFromOpenVsxAsync(found, _ =>
        {
            asked = true;
            return Task.FromResult(true);
        }, Ct, registry));

        Assert.Contains("did not match the checksum", ex.Message, StringComparison.Ordinal);
        Assert.False(asked, "the user was asked about a package that had already failed its check");
        Assert.Empty(manager.Installed);
    }

    [Fact]
    public void ASearchAnswerInTheRegistrysRealShapeReads()
    {
        // The shape open-vsx.org answered with on 2026-12-22, cut to two entries.
        var rows = OpenVsx.Parse("""
            { "offset": 0, "totalSize": 32, "extensions": [
              { "deprecated": false, "description": "A pair of color themes.", "displayName": "Sample Themes", "downloadCount": 7569,
                "files": { "download": "https://open-vsx.org/api/someone/sample-themes/1.0.10/file/someone.sample-themes-1.0.10.vsix",
                           "icon": "https://open-vsx.org/api/someone/sample-themes/1.0.10/file/icon.png",
                           "sha256": "https://open-vsx.org/api/someone/sample-themes/1.0.10/file/someone.sample-themes-1.0.10.sha256" },
                "name": "sample-themes", "namespace": "someone", "timestamp": "2026-08-09T15:18:59.021968Z", "url": "https://open-vsx.org/api/someone/sample-themes", "version": "1.0.10" },
              { "name": "unnamed-display", "namespace": "other", "version": "0.1.0", "files": { "download": "ftp://not-web/x.vsix" } }
            ] }
            """);

        var row = Assert.Single(rows);
        Assert.Equal("Sample Themes", row.DisplayName);
        Assert.Equal(7569, row.Downloads);
        Assert.EndsWith(".vsix", row.Download.AbsolutePath, StringComparison.Ordinal);
        Assert.EndsWith(".sha256", row.Sha256!.AbsolutePath, StringComparison.Ordinal);
    }
}
