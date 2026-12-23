using Wicked.Core;
using Wicked.Core.Remote;

namespace Wicked.Tests.Remote;

/// <summary>
/// "Another machine" for the tests: a program in ssh's place that takes ssh's arguments, drops the options and runs the
/// command here, in a home folder of its own. With WICKED_REMOTE set to a place (<c>podman://name/tmp/x</c>,
/// <c>ssh://host:2222/tmp/x</c>) the same tests run against that instead; it needs a shell command in
/// WICKED_REMOTE_SH that runs a script there.
/// </summary>
internal sealed class RemoteRig : IDisposable
{
    private static readonly Lazy<string> Program = new(() =>
    {
        var folder = Path.Combine(Path.GetTempPath(), $"wk-ssh-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ssh");
        File.WriteAllText(path, """
            #!/bin/sh
            # ssh for the tests: -N holds the shared connection, anything else runs the last argument.
            for a in "$@"; do
              case $a in ControlPath=*) socket=${a#ControlPath=};; esac
              [ "$a" = -N ] && hold=1
              last=$a
            done
            [ "$last" = nowhere ] && { echo "ssh: Could not resolve hostname nowhere" >&2; exit 255; }
            for f in "${0%/*}"/down.*; do
              [ -f "$f" ] && case $last in *"$(cat "$f")"*) echo "ssh: connect to host box port 22: Connection refused" >&2; exit 255;; esac
            done
            if [ -n "$hold" ] && [ "$last" = locked@box ]; then
              [ "$SSH_ASKPASS_REQUIRE" = force ] && [ "$("$SSH_ASKPASS" "locked@box's password: ")" = "open sesame" ] || { echo "locked@box: Permission denied (password)." >&2; exit 255; }
            fi
            if [ -n "$hold" ]; then : > "$socket"; exec sleep 600; fi
            # A home of its own: a shell there must not read or write the files of whoever runs the tests.
            HOME=${0%/*}/home; export HOME; mkdir -p "$HOME"; cd "$HOME"
            exec sh -c "$last"
            """.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(folder, true);
        return path;
    });

    private readonly TempProfile _profile = new();

    public RemoteRig(string name = "it's a project")
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the stand-in for the other machine is a shell script");
        if (Environment.GetEnvironmentVariable("WICKED_REMOTE") is { Length: > 0 } real)
        {
            if (Environment.GetEnvironmentVariable("WICKED_SSH") is { Length: > 0 } ssh) RemoteShell.SshProgram = ssh;
            Place = RemotePlace.Parse($"{real}/{Guid.NewGuid():n}/{name}")!;
        }
        else
        {
            RemoteShell.SshProgram = Program.Value;
            Place = new RemotePlace("ssh", "tester@box", 0, Path.Combine(_profile.Root, "there", name));
        }

        Sh("mkdir -p \"$ROOT\"");
    }

    public RemotePlace Place { get; }

    public WickedPaths Paths => _profile.Paths;

    /// <summary>Runs a script at the place, in the folder, as another person at work there would.</summary>
    public string Sh(string script)
    {
        var line = $"ROOT={RemoteShell.Quote(Place.Root)}; mkdir -p \"$ROOT\"; cd \"$ROOT\" || exit 1\n{script}";
        var runner = Environment.GetEnvironmentVariable("WICKED_REMOTE_SH");
        var info = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(runner is { Length: > 0 } ? $"{runner} sh" : "sh");
        using var process = System.Diagnostics.Process.Start(info)!;
        process.StandardInput.Write(line.ReplaceLineEndings("\n") + "\n");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    /// <summary>Takes the other machine away, or brings it back.</summary>
    public void Down(bool down)
    {
        var note = Path.Combine(Path.GetDirectoryName(Program.Value)!, "down." + Path.GetFileName(_profile.Root));
        if (down) File.WriteAllText(note, _profile.Root);
        else File.Delete(note);
    }

    public Task<RemoteFolder> OpenAsync() => RemoteFolder.OpenAsync(Place, Paths, null, null, TestContext.Current.CancellationToken);

    public void Dispose()
    {
        if (Place.Root.Length > 1) Sh("cd /; rm -rf \"$ROOT\"");
        // Files fetched to read are read-only.
        _profile.Dispose();
    }
}
