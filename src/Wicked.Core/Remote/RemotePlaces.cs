using System.Diagnostics;

namespace Wicked.Core.Remote;

/// <summary>The places this PC already knows: hosts in ssh's configuration, and running containers.</summary>
public static class RemotePlaces
{
    /// <summary>The names in <c>~/.ssh/config</c>, without patterns.</summary>
    public static IReadOnlyList<string> Hosts(string configFile)
    {
        try
        {
            if (!File.Exists(configFile)) return [];
            return [.. File.ReadLines(configFile).Select(l => l.Trim().Split([' ', '\t', '='], StringSplitOptions.RemoveEmptyEntries))
                .Where(w => w.Length > 1 && w[0].Equals("Host", StringComparison.OrdinalIgnoreCase))
                .SelectMany(w => w.Skip(1)).Where(h => h.IndexOfAny(['*', '?', '!']) < 0 && RemotePlace.Parse(h) is not null).Distinct()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Running containers of podman and docker, with the image each came from.</summary>
    public static async Task<IReadOnlyList<(RemotePlace Place, string Image)>> ContainersAsync(CancellationToken ct = default)
    {
        var lists = await Task.WhenAll(new[] { "podman", "docker" }.Select(async engine =>
        {
            try
            {
                using var process = await Task.Run(() => Process.Start(new ProcessStartInfo(engine, ["ps", "--format", "{{.Names}}\t{{.Image}}"]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true }), ct).ConfigureAwait(false);
                if (process is null) return [];
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
                var text = await process.StandardOutput.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length == 2)
                    .Select(p => (Place: RemotePlace.Parse($"{engine}://{p[0].Split(',')[0]}"), Image: p[1])).Where(p => p.Place is not null).Select(p => (p.Place!, p.Image)).ToArray();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return Array.Empty<(RemotePlace, string)>();
            }
        })).ConfigureAwait(false);
        // Where docker is podman under another name, both list the same containers.
        return [.. lists.SelectMany(l => l).DistinctBy(p => p.Item1.Target)];
    }
}
