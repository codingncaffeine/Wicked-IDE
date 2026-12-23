using System.Diagnostics;
using System.Text;

namespace Wicked.Core.Remote;

/// <summary>Something on the other side failed; the message is for the user.</summary>
public sealed class RemoteException(string message) : IOException(message);

/// <summary>What the other side has to work with, asked once when a folder is opened.</summary>
/// <param name="FindPrints">Its <c>find</c> has <c>-printf</c> (GNU): fast, with times finer than a second.</param>
/// <param name="BsdStat">Its <c>stat</c> takes <c>-f</c> (macOS and the BSDs) and not <c>-c</c>.</param>
/// <param name="Path">The PATH a login shell has there, or null to leave it as it is.</param>
public sealed record RemoteAbilities(bool FindPrints, bool BsdStat, string? Path);

/// <summary>
/// Runs POSIX shell scripts at a <see cref="RemotePlace"/> with the system's own <c>ssh</c>, <c>podman</c> or <c>docker</c>,
/// so the user's keys, hosts and settings apply. Nothing is installed there: <c>sh</c>, <c>find</c>, <c>stat</c> and
/// <c>tar</c> are enough. Over SSH one connection is opened first and shared by everything after it.
/// </summary>
public sealed class RemoteShell : IDisposable
{
    private readonly IReadOnlyDictionary<string, string?> _variables;
    private readonly string? _socket;
    private Process? _master;

    /// <param name="place">Where.</param>
    /// <param name="variables">Added to ssh's environment: where it asks for a password.</param>
    /// <param name="runtime">A private folder for the shared connection's socket.</param>
    public RemoteShell(RemotePlace place, IReadOnlyDictionary<string, string?>? variables, string runtime)
    {
        Place = place;
        _variables = variables ?? new Dictionary<string, string?>();
        // A socket's path has a limit of about a hundred characters, and Windows' ssh cannot share a connection.
        var socket = Path.Combine(runtime, $"ssh-{Environment.ProcessId:x}-{Guid.NewGuid().ToString("n")[..6]}");
        if (place.IsSsh && !OperatingSystem.IsWindows() && Encoding.UTF8.GetByteCount(socket) < 80) _socket = socket;
    }

    public RemotePlace Place { get; }

    /// <summary>The program for ssh; tests put their own here.</summary>
    internal static string SshProgram { get; set; } = "ssh";

    public static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>The program and arguments that run <paramref name="script"/> there.</summary>
    public (string File, IReadOnlyList<string> Args) Command(string script, bool terminal)
    {
        if (!Place.IsSsh) return (Place.Kind, ["exec", terminal ? "-it" : "-i", Place.Target, "sh", "-c", script]);
        List<string> args = [terminal ? "-tt" : "-T", .. Options()];
        if (_socket is not null) args.AddRange(["-o", $"ControlPath={_socket}", "-o", "ControlMaster=no"]);
        args.AddRange(["--", Place.Target, "exec sh -c " + Quote(script)]);
        return (SshProgram, args);
    }

    private IEnumerable<string> Options()
    {
        if (Place.Port > 0) yield return $"-p{Place.Port}";
        foreach (var option in new[] { "RemoteCommand=none", "ClearAllForwardings=yes", "ConnectTimeout=20", "ServerAliveInterval=15", "ServerAliveCountMax=3" })
        {
            yield return "-o";
            yield return option;
        }
    }

    public ProcessStartInfo StartInfo(string script)
    {
        var (file, args) = Command(script, terminal: false);
        return Info(file, args);
    }

    private ProcessStartInfo Info(string file, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(file, args) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        Prepare(info.Environment);
        return info;
    }

    /// <summary>Adds what ssh needs to ask for a password.</summary>
    public void Prepare(IDictionary<string, string?> environment)
    {
        foreach (var (key, value) in _variables)
        {
            if (value is null) environment.Remove(key);
            else environment[key] = value;
        }
    }

    /// <summary>Opens the shared connection (asking for a password once) and finds out what is there.</summary>
    public async Task<RemoteAbilities> ConnectAsync(CancellationToken ct)
    {
        await ShareAsync(ct).ConfigureAwait(false);
        const string probe = """
            for t in find stat tar cksum; do command -v $t >/dev/null 2>&1 || { echo "$t is missing" >&2; exit 90; }; done
            if find . -maxdepth 0 -printf '%C@' >/dev/null 2>&1; then echo prints; fi
            if stat -c %s . >/dev/null 2>&1; then echo gnu; else echo bsd; fi
            """;
        // Programs a user installs are often on the PATH of a login shell only. A container's PATH comes from its image,
        // and a login shell there would lose it.
        const string login = "\n(\"${SHELL:-/bin/sh}\" -lc 'printf \"\\nWICKED_PATH=%s\\n\" \"$PATH\"' </dev/null 2>/dev/null) || true";
        var output = await TextAsync(probe + (Place.IsSsh ? login : ""), ct).ConfigureAwait(false);
        var lines = output.Split('\n');
        var path = lines.LastOrDefault(l => l.StartsWith("WICKED_PATH=", StringComparison.Ordinal))?["WICKED_PATH=".Length..];
        return new RemoteAbilities(lines.Contains("prints"), lines.Contains("bsd"), path is { Length: > 0 } ? path : null);
    }

    /// <summary>
    /// The connection the others go through: a program of our own that ends with the folder. Without it every command
    /// connects by itself, which works the same with a key.
    /// </summary>
    public async Task ShareAsync(CancellationToken ct)
    {
        if (_socket is null || _master is { HasExited: false }) return;
        _master?.Dispose();
        Directory.CreateDirectory(Path.GetDirectoryName(_socket)!);
        var said = new StringBuilder();
        var master = new Process { StartInfo = Info(SshProgram, ["-N", "-T", .. Options(), "-o", $"ControlPath={_socket}", "-o", "ControlMaster=yes", "-o", "Compression=yes", "--", Place.Target]) };
        master.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 }) lock (said) said.AppendLine(e.Data);
        };
        try
        {
            await Task.Run(master.Start, ct).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            master.Dispose();
            throw new RemoteException("The ssh program was not found. Install OpenSSH and try again.");
        }

        _master = master;
        master.StandardInput.Close();
        master.BeginErrorReadLine();
        master.BeginOutputReadLine();
        // The password prompts happen here, so the wait is a person's.
        for (var waited = 0; !File.Exists(_socket); waited++)
        {
            if (master.HasExited)
            {
                await master.WaitForExitAsync(ct).ConfigureAwait(false);
                lock (said) throw new RemoteException(Reason(said.ToString(), master.ExitCode));
            }

            if (waited > 6000) throw new RemoteException($"{Place.Target} did not answer in time.");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs a script and gives its output; a failure throws with what it said.</summary>
    public async Task<string> TextAsync(string script, CancellationToken ct)
    {
        var text = "";
        await RunAsync(script, null, async output =>
        {
            using var reader = new StreamReader(output, new UTF8Encoding(false));
            text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return text;
    }

    /// <summary>Runs a script, writing its input and reading its output as they go.</summary>
    public async Task RunAsync(string script, Func<Stream, Task>? write, Func<Stream, Task> read, CancellationToken ct)
    {
        using var process = new Process { StartInfo = StartInfo(script) };
        try
        {
            await Task.Run(process.Start, ct).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new RemoteException($"The program {process.StartInfo.FileName} was not found.");
        }

        await using var stop = ct.Register(() => End(process)).ConfigureAwait(false);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var writing = Task.Run(async () =>
        {
            try
            {
                if (write is not null) await write(process.StandardInput.BaseStream).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException) when (process.HasExited || write is not null)
            {
                // It stopped reading; its exit code says why.
            }
        }, CancellationToken.None);
        try
        {
            await read(process.StandardOutput.BaseStream).ConfigureAwait(false);
            await writing.ConfigureAwait(false);
        }
        catch
        {
            End(process);
            throw;
        }

        var said = await error.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new RemoteException(Reason(said, process.ExitCode));
    }

    private static void End(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>The last line that says something: banners come first, the reason last.</summary>
    private string Reason(string error, int exit)
    {
        var line = error.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.StartsWith("mux_client", StringComparison.Ordinal) && !l.StartsWith("ControlSocket", StringComparison.Ordinal));
        return line ?? $"{Place.Target} ended the command with code {exit}.";
    }

    public void Dispose()
    {
        if (_master is not { } master) return;
        _master = null;
        End(master);
        master.Dispose();
        try
        {
            if (_socket is not null) File.Delete(_socket);
        }
        catch (IOException)
        {
            // The runtime folder is cleared at sign-out.
        }
    }
}
