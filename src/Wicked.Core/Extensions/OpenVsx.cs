using System.Security.Cryptography;
using System.Text.Json;

namespace Wicked.Core.Extensions;

/// <summary>An extension as Open VSX lists it: enough to show a row and to fetch its package.</summary>
/// <param name="Namespace">The publisher's name on the registry ("arcticicestudio").</param>
/// <param name="Name">The extension's name ("nord-visual-studio-code").</param>
/// <param name="DisplayName">What a row calls it.</param>
/// <param name="Description">The registry's one-line description.</param>
/// <param name="Version">The newest version, the one a download fetches.</param>
/// <param name="Downloads">How often it has been downloaded from the registry.</param>
/// <param name="Download">The <c>.vsix</c>.</param>
/// <param name="Sha256">Where the registry publishes the package's checksum; null when it publishes none.</param>
public sealed record OpenVsxExtension(string Namespace, string Name, string DisplayName, string Description, string Version, long Downloads, Uri Download, Uri? Sha256);

/// <summary>
/// The Open VSX registry (open-vsx.org, run by the Eclipse Foundation): the open home of VS Code extensions, and the
/// one an editor that is not Microsoft's may use (the Visual Studio Marketplace's terms keep it to their own products).
/// Searching and downloading only; nothing is sent but the words searched for.
/// </summary>
public sealed class OpenVsx(HttpClient http, Uri? api = null)
{
    /// <summary>The most a package may weigh on its way down; a theme is kilobytes, a grammar pack a few megabytes.</summary>
    public const long MaxDownloadBytes = 256L << 20;

    private readonly Uri _api = api ?? new Uri("https://open-vsx.org/api/");

    /// <summary>The categories worth offering: what Wicked can take from an extension without running it.</summary>
    public static IReadOnlyList<string> Categories { get; } = ["Themes", "Snippets", "Programming Languages", "Keymaps"];

    /// <summary>Extensions matching <paramref name="query"/>, most relevant first; <paramref name="category"/> narrows to one of Open VSX's categories.</summary>
    public async Task<IReadOnlyList<OpenVsxExtension>> SearchAsync(string query, string? category = null, int size = 30, CancellationToken ct = default)
    {
        // With nothing typed, the category's most downloaded come first: something to browse.
        var address = new Uri(_api, $"-/search?query={Uri.EscapeDataString(query.Trim())}&size={size}&sortBy={(query.Trim().Length == 0 ? "downloadCount" : "relevance")}&sortOrder=desc"
            + (string.IsNullOrEmpty(category) ? "" : "&category=" + Uri.EscapeDataString(category)));
        string body;
        try
        {
            using var response = await http.GetAsync(address, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new IOException($"Open VSX answered {(int)response.StatusCode} to the search");
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Open VSX could not be reached: {ex.Message}", ex);
        }

        return Parse(body);
    }

    /// <summary>The rows of a search answer; an entry without a name, a version or a package to download is left out.</summary>
    public static IReadOnlyList<OpenVsxExtension> Parse(string json)
    {
        var found = new List<OpenVsxExtension>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("extensions", out var list) || list.ValueKind != JsonValueKind.Array) return found;
            foreach (var e in list.EnumerateArray())
            {
                string Text(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var files = e.TryGetProperty("files", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
                Uri? File(string name) =>
                    files.ValueKind == JsonValueKind.Object && files.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(v.GetString(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri : null;
                if (Text("namespace").Length == 0 || Text("name").Length == 0 || Text("version").Length == 0 || File("download") is not { } download) continue;
                var downloads = e.TryGetProperty("downloadCount", out var n) && n.TryGetInt64(out var count) ? count : 0;
                found.Add(new OpenVsxExtension(Text("namespace"), Text("name"), Text("displayName") is { Length: > 0 } shown ? shown : Text("name"), Text("description"), Text("version"), downloads, download, File("sha256")));
            }
        }
        catch (JsonException ex)
        {
            throw new IOException($"Open VSX's answer could not be read: {ex.Message}", ex);
        }

        return found;
    }

    /// <summary>
    /// Downloads the extension's package into <paramref name="folder"/>. <c>Verified</c> is true when the registry published a
    /// sha256 for it and the file matched; a file that does not match is deleted and the download fails.
    /// </summary>
    public async Task<(string Path, bool Verified)> DownloadAsync(OpenVsxExtension extension, string folder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, $"{VsCodePackage.Slug(extension.Namespace)}.{VsCodePackage.Slug(extension.Name)}-{VsCodePackage.Slug(extension.Version.Replace('.', '-'))}.vsix");
        try
        {
            using (var response = await http.GetAsync(extension.Download, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new ExtensionInstallException($"Open VSX answered {(int)response.StatusCode} for {extension.DisplayName}");
                if (response.Content.Headers.ContentLength > MaxDownloadBytes) throw new ExtensionInstallException($"{extension.DisplayName} is larger than {MaxDownloadBytes >> 20} MB; it was not downloaded");
                var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                {
                    var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await using (target.ConfigureAwait(false))
                    {
                        var buffer = new byte[81920];
                        long total = 0;
                        int read;
                        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            total += read;
                            if (total > MaxDownloadBytes) throw new ExtensionInstallException($"{extension.DisplayName} is larger than {MaxDownloadBytes >> 20} MB; the download was stopped");
                            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        }
                    }
                }
            }

            if (extension.Sha256 is null) return (path, false);
            string published;
            using (var response = await http.GetAsync(extension.Sha256, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) return (path, false);
                published = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim().Split(' ', '\t', '\n')[0].ToLowerInvariant();
            }

            if (published.Length != 64) return (path, false);
            string actual;
            var file = File.OpenRead(path);
            await using (file.ConfigureAwait(false))
            {
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            }

            if (actual != published) throw new ExtensionInstallException($"{extension.DisplayName} did not match the checksum Open VSX publishes for it; nothing was installed");
            return (path, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or ExtensionInstallException)
        {
            TryDelete(path);
            if (ex is HttpRequestException) throw new ExtensionInstallException($"Open VSX could not be reached: {ex.Message}", ex);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not remove {path}: {ex.Message}");
        }
    }
}
