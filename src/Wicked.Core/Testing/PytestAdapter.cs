using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Wicked.Core.Testing;

/// <summary>
/// Python projects that use pytest: tests listed with <c>pytest --collect-only -q</c>, run by node id, results read from the
/// JUnit XML file pytest writes. pytest is run where the project is (the folder with its pyproject.toml, setup.py,
/// requirements or virtual environment, the opened folder when nothing says), also when all that marks a Python project
/// is a tests folder with test files in it, and it is taken from the project's virtual environment before the PATH.
/// </summary>
public sealed partial class PytestAdapter : ITestAdapter
{
    private static readonly string[] Local = [Path.Combine(".venv", "bin"), Path.Combine("venv", "bin"), Path.Combine(".venv", "Scripts"), Path.Combine("venv", "Scripts")];

    [GeneratedRegex(@"^(?<f>[^\s:]+\.py)::(?<rest>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex NodeId();

    public string Name => "pytest";

    /// <summary>What makes a folder the place a Python project is run from.</summary>
    private static readonly string[] ProjectFiles = ["pyproject.toml", "setup.py", "setup.cfg", "requirements.txt", "Pipfile", "tox.ini", "pytest.ini"];

    /// <summary>
    /// pytest for a project: from its own virtual environment, in its folder or a folder above it up to the workspace's
    /// folder (a project inside a larger one shares that one's), else from the PATH.
    /// </summary>
    private static async Task<string?> PytestAsync(TestWorkspace ws, string folder, CancellationToken ct)
    {
        var top = ws.Root;
        // A folder somewhere else has its virtual environment there (it is not copied here), and the other side's names.
        var remote = ws.Remote;
        var name = remote is null && OperatingSystem.IsWindows() ? "pytest.exe" : "pytest";
        var candidates = new List<string>();
        for (var dir = folder; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            candidates.AddRange(Local.Select(local => Path.Combine(dir, local, name)));
            if (dir == top || !dir.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.Ordinal)) break;
        }

        if (remote is null) return candidates.FirstOrDefault(File.Exists) ?? ws.Tools.Find(name, folder);
        try
        {
            return await remote.FindProgramAsync([.. candidates, name], ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null; // the connection is gone: the panel says pytest was not found, and Refresh asks again
        }
    }

    /// <summary>The folder a set of test files belongs to: the nearest one at or above them (up to <paramref name="top"/>) that is a Python project, else <paramref name="top"/>.</summary>
    private static string ProjectOf(string folder, string top)
    {
        for (var dir = folder; !string.IsNullOrEmpty(dir) && (dir == top || dir.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.Ordinal)); dir = Path.GetDirectoryName(dir))
        {
            if (ProjectFiles.Any(f => File.Exists(Path.Combine(dir, f))) || Local.Any(l => Directory.Exists(Path.Combine(dir, l)))) return dir;
        }

        return top;
    }

    public async Task<IReadOnlyList<TestNode>> DiscoverAsync(TestWorkspace ws, CancellationToken ct)
    {
        var roots = new List<string>();
        foreach (var folder in AdapterSupport.Folders(ws.Root, 2))
        {
            // Its own pytest settings make a folder a project by itself; test files alone belong to the project around them.
            var configured = new[] { "pytest.ini", "tox.ini", "setup.cfg" }.Any(m => File.Exists(Path.Combine(folder, m)))
                || (File.Exists(Path.Combine(folder, "pyproject.toml")) && File.ReadAllText(Path.Combine(folder, "pyproject.toml")).Contains("pytest", StringComparison.Ordinal));
            var tests = File.Exists(Path.Combine(folder, "conftest.py")) || Directory.GetFiles(folder, "test_*.py").Length > 0 || Directory.GetFiles(folder, "*_test.py").Length > 0;
            if (!configured && !tests) continue;
            var root = configured ? folder : ProjectOf(folder, ws.Root);
            if (roots.Any(r => r == root || root.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal))) continue;
            // One run from the folder above lists what the folders below it would have listed again.
            roots.RemoveAll(r => r.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            roots.Add(root);
        }

        var nodes = new List<TestNode>();
        foreach (var folder in roots)
        {
            var project = new TestNode("pytest:" + folder, Path.GetFileName(folder), TestKind.Project) { Adapter = this, ProjectPath = folder };
            nodes.Add(project);
            if (await PytestAsync(ws, folder, ct).ConfigureAwait(false) is not { } pytest)
            {
                // Python tests are here and nothing can run them: said, instead of a panel that claims there are no tests.
                project.State = TestState.Failed;
                project.Message = "This folder has Python tests, but pytest is not installed. Install it in the project's virtual environment (python -m pip install pytest) or on the PATH, then refresh.";
                continue;
            }

            var result = await ToolRunner.RunAsync(ws.Tools, pytest, ["--collect-only", "-q", "-p", "no:cacheprovider"], folder, null, ct).ConfigureAwait(false);
            ParseCollect(project, result.Lines);
            if (project.Children.Count == 0 && result.ExitCode is not (0 or 5))
            {
                project.State = TestState.Failed;
                project.Message = string.Join('\n', result.Lines.Where(l => l.Length > 0).TakeLast(12));
            }
        }

        return nodes;
    }

    /// <summary>"tests/test_a.py::TestC::test_x[1]" lines as project → file → class → test.</summary>
    public static void ParseCollect(TestNode project, IEnumerable<string> lines)
    {
        var byId = new Dictionary<string, TestNode>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var m = NodeId().Match(line.Trim());
            if (!m.Success) continue;
            var file = m.Groups["f"].Value;
            var parts = m.Groups["rest"].Value.Split("::");
            var parent = AdapterSupport.Group(project, byId, project.Id + "|" + file, file);
            for (var i = 0; i < parts.Length - 1; i++)
            {
                parent = AdapterSupport.Group(parent, byId, project.Id + "|" + file + "::" + string.Join("::", parts.Take(i + 1)), parts[i]);
            }

            parent.Add(new TestNode(project.Id + "|" + line.Trim(), parts[^1], TestKind.Test) { Key = line.Trim(), File = Path.Combine(project.ProjectPath, file) });
        }
    }

    public async Task RunAsync(TestWorkspace ws, TestRunRequest request, ITestRunSink sink, CancellationToken ct)
    {
        var project = request.Project;
        var tests = request.All ? project.Leaves.ToList() : [.. request.Tests.SelectMany(t => t.Leaves).DistinctBy(l => l.Id)];
        var pytest = await PytestAsync(ws, project.ProjectPath, ct).ConfigureAwait(false);
        if (pytest is null)
        {
            foreach (var t in tests) sink.Result(new TestResult(t.Id, TestState.Failed, Message: "pytest is not installed"));
            return;
        }

        var xml = ws.ResultPath("junit-" + Guid.NewGuid().ToString("N")[..8] + ".xml");
        try
        {
            var args = new List<string> { "-p", "no:cacheprovider", "--junitxml=" + xml, "-q" };
            if (!request.All) args.AddRange(tests.Select(t => t.Key));
            var run = await ToolRunner.RunAsync(ws.Tools, pytest, args, project.ProjectPath, sink.Output, ct).ConfigureAwait(false);
            if (await ws.ReadResultAsync(xml, ct).ConfigureAwait(false) is not { } written)
            {
                var why = run.StartError ?? string.Join('\n', run.Lines.Where(l => l.Length > 0).TakeLast(12));
                foreach (var t in tests) sink.Result(new TestResult(t.Id, TestState.Failed, Message: why));
                return;
            }

            foreach (var r in ReadJUnit(XDocument.Parse(written), tests)) sink.Result(r);
        }
        finally
        {
            await ws.DiscardAsync(xml).ConfigureAwait(false);
        }
    }

    /// <summary>The key pytest's JUnit file uses for a test: its module path, classes and name, dotted.</summary>
    public static string JUnitKey(string nodeId)
    {
        var parts = nodeId.Split("::");
        var module = Regex.Replace(parts[0], @"\.py$", "", RegexOptions.CultureInvariant).Replace('/', '.').Replace('\\', '.'); // not a path
        return string.Join('.', new[] { module }.Concat(parts.Skip(1)));
    }

    public static IEnumerable<TestResult> ReadJUnit(XDocument doc, IEnumerable<TestNode> tests)
    {
        var byKey = tests.GroupBy(t => JUnitKey(t.Key)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var c in doc.Descendants("testcase"))
        {
            var key = ((string?)c.Attribute("classname") ?? "") + "." + (string?)c.Attribute("name");
            if (!byKey.TryGetValue(key, out var node)) continue;
            TimeSpan? duration = double.TryParse((string?)c.Attribute("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? TimeSpan.FromSeconds(s) : null;
            var failure = c.Element("failure") ?? c.Element("error");
            var skipped = c.Element("skipped");
            if (failure is not null)
            {
                var text = failure.Value.Trim();
                var lines = text.Split('\n');
                var location = lines.LastOrDefault(l => Regex.IsMatch(l, @"^\S+\.py:\d+")) ?? lines.FirstOrDefault(l => Regex.IsMatch(l, @"\.py:\d+"));
                yield return new TestResult(node.Id, TestState.Failed, duration, (string?)failure.Attribute("message") ?? lines.FirstOrDefault(), text.Length == 0 ? location : text);
            }
            else
            {
                yield return new TestResult(node.Id, skipped is not null ? TestState.Skipped : TestState.Passed, duration, (string?)skipped?.Attribute("message"));
            }
        }
    }

    public Task<(string File, int Line)?> LocateAsync(TestNode node, CancellationToken ct) => Task.Run(() =>
    {
        if (node.Kind == TestKind.Project) return ((string File, int Line)?)null;
        var root = node.Root.ProjectPath;
        if (node.Kind == TestKind.Group && node.Parent?.Kind == TestKind.Project) return (Path.Combine(root, node.Name), 1);
        var file = node.Kind == TestKind.Test ? node.File : null;
        if (file is null || !File.Exists(file)) return null;
        var name = Regex.Replace(node.Name, @"\[.*\]$", "", RegexOptions.CultureInvariant);
        var lines = File.ReadAllLines(file);
        var rx = new Regex($@"\bdef\s+{Regex.Escape(name)}\b", RegexOptions.CultureInvariant);
        for (var i = 0; i < lines.Length; i++)
        {
            if (rx.IsMatch(lines[i])) return (file, i + 1);
        }

        return (file, 1);
    }, ct);
}
