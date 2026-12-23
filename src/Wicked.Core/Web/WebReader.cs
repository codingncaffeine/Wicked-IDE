using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wicked.Core.Http;

namespace Wicked.Core.Web;

/// <summary>A page as text: where it was, its title and what it says.</summary>
public sealed record WebPage(Uri Address, string Title, string Text);

public sealed record WebResult(string Title, string Address, string Summary);

/// <summary>A page or a search that did not come, with a reason that can be shown and told to the model.</summary>
public sealed class WebReadException(string message) : Exception(message);

/// <summary>
/// Reads public web pages for the agent. The address comes from a model, which may have it from a page or a file someone
/// else wrote, so this never reaches this PC or the local network, sends nothing but the address itself, and does not
/// follow a redirect to another site: the caller is told where it leads and asks again.
/// </summary>
public sealed class WebReader : IDisposable
{
    private const int MaxBytes = 3 * 1024 * 1024;
    private const int MaxHops = 5;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(25);

    private readonly HttpClient _pages;
    private readonly HttpClient _search;

    /// <param name="inner">Stands in for the network in tests, for pages and searches both.</param>
    public WebReader(HttpMessageHandler? inner = null)
    {
        _pages = WickedHttp.CreateClient(inner ?? PublicOnly(), inner is null ? null : () => false, redirects: false);
        _search = inner is null ? WickedHttp.Shared : WickedHttp.CreateClient(inner, () => false);
    }

    /// <summary>The address as the agent may open it, or the reason it may not.</summary>
    public static Uri Check(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new WebReadException($"{address} is not a web address; give the whole address, beginning with https://.");
        if (uri.UserInfo.Length > 0) throw new WebReadException("An address with a user name or password in it is not opened.");
        var host = uri.IdnHost.TrimEnd('.');
        if (uri.IsLoopback || !host.Contains('.', StringComparison.Ordinal) && !host.Contains(':', StringComparison.Ordinal)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host.Trim('[', ']'), out var ip) && !IsPublic(ip))
        {
            throw new WebReadException($"{uri.Host} is on this PC or the local network; only public web pages can be read.");
        }

        return uri;
    }

    public async Task<WebPage> ReadAsync(string address, CancellationToken ct)
    {
        var uri = Check(address);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("Accept", "text/html, text/plain, text/markdown, application/json;q=0.9, */*;q=0.1");
                using var response = await _pages.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    var target = Check((location.IsAbsoluteUri ? location : new Uri(uri, location)).AbsoluteUri);
                    if (hop >= MaxHops) throw new WebReadException($"{address} redirects too many times.");
                    // Only the step up to https on the same host counts as the same site.
                    if (target.IdnHost != uri.IdnHost || target.Scheme != uri.Scheme && target.Scheme != Uri.UriSchemeHttps || target.Scheme == uri.Scheme && target.Port != uri.Port)
                        throw new WebReadException($"{uri.AbsoluteUri} redirects to another site: {target.AbsoluteUri}. Ask for that address if you want it.");
                    uri = target;
                    continue;
                }

                if (!response.IsSuccessStatusCode) throw new WebReadException($"{uri.Host} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "text/html";
                var html = type is "text/html" or "application/xhtml+xml";
                if (!html && !type.StartsWith("text/", StringComparison.Ordinal) && !type.EndsWith("json", StringComparison.Ordinal) && !type.EndsWith("xml", StringComparison.Ordinal))
                    throw new WebReadException($"{uri.AbsoluteUri} is not a page of text ({type}).");
                var body = Decode(await BytesAsync(response, limit.Token).ConfigureAwait(false), response.Content.Headers.ContentType?.CharSet);
                if (!html) return new WebPage(uri, "", body.Replace("\r\n", "\n", StringComparison.Ordinal));
                var (title, text) = HtmlText.Read(body, uri);
                return new WebPage(uri, title, text);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WebReadException($"{uri.Host} did not answer in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new WebReadException((ex.InnerException as WebReadException)?.Message ?? $"{uri.Host} could not be read: {ex.Message}");
        }
    }

    /// <summary>Asks the SearXNG server the user set up (which may well be on their own network) and gives its first results.</summary>
    public async Task<IReadOnlyList<WebResult>> SearchAsync(string server, string query, CancellationToken ct)
    {
        if (!Uri.TryCreate(server.Trim().TrimEnd('/') + "/search?format=json&q=" + Uri.EscapeDataString(query), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) // not a path
            throw new WebReadException("The search server's address in the settings is not a web address.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _search.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            // SearXNG ships with its JSON answers switched off, and says 403.
            if (response.StatusCode == HttpStatusCode.Forbidden) throw new WebReadException($"{uri.Host} refused the search. A SearXNG server answers programs only when \"json\" is in the search formats of its settings.yml.");
            if (!response.IsSuccessStatusCode) throw new WebReadException($"{uri.Host} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            using var json = JsonDocument.Parse(await BytesAsync(response, limit.Token).ConfigureAwait(false));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                throw new WebReadException($"{uri.Host} did not answer as a SearXNG server does.");
            static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            return [.. results.EnumerateArray().Select(r => new WebResult(Text(r, "title"), Text(r, "url"), Text(r, "content"))).Where(r => r.Address.Length > 0).Take(8)];
        }
        catch (JsonException)
        {
            throw new WebReadException($"{uri.Host} did not answer as a SearXNG server does.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WebReadException($"{uri.Host} did not answer in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new WebReadException($"{uri.Host} could not be reached: {ex.Message}");
        }
    }

    /// <summary>Whether an address belongs to the public internet: not this PC, a private network, a link or a reserved range.</summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 or >= 224
                || b[0] == 100 && b[1] is >= 64 and <= 127
                || b[0] == 169 && b[1] == 254
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 192 && b[1] == 0 && b[2] == 0
                || b[0] == 198 && b[1] is 18 or 19);
        }

        // Global unicast is 2000::/3. Of that, 6to4 and Teredo carry an IPv4 address inside, which could be a private one.
        return (b[0] & 0xE0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }

    /// <summary>
    /// Connections go only to public addresses, checked on the address really dialed: a public name can point at a private
    /// one. Behind a proxy the proxy is dialed, wherever it is, and looks the name up itself.
    /// </summary>
    private static SocketsHttpHandler PublicOnly() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, ct) =>
        {
            var wanted = context.InitialRequestMessage.RequestUri;
            var direct = wanted is not null && string.Equals(context.DnsEndPoint.Host.Trim('[', ']'), wanted.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);
            var found = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
            var usable = direct ? [.. found.Where(IsPublic)] : found;
            if (usable.Length == 0) throw new WebReadException($"{context.DnsEndPoint.Host} is on this PC or the local network; only public web pages can be read.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(usable, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>The body, up to a limit that counts what it unpacks to.</summary>
    private static async Task<byte[]> BytesAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (body.Length < MaxBytes && await stream.ReadAsync(buffer, ct).ConfigureAwait(false) is > 0 and var n) body.Write(buffer, 0, n);
        return body.ToArray();
    }

    private static string Decode(byte[] body, string? charset)
    {
        if (charset is null)
        {
            // A page may name its encoding itself, near the top.
            var head = Encoding.ASCII.GetString(body, 0, Math.Min(body.Length, 2048));
            var at = head.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) charset = new string([.. head[(at + 8)..].TrimStart('"', '\'').TakeWhile(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        }

        var encoding = Encoding.UTF8;
        if (charset is { Length: > 0 })
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"', '\''));
            }
            catch (ArgumentException)
            {
                encoding = charset.StartsWith("windows-125", StringComparison.OrdinalIgnoreCase) ? Encoding.Latin1 : Encoding.UTF8;
            }
        }

        return encoding.GetString(body);
    }

    public void Dispose()
    {
        _pages.Dispose();
        if (_search != WickedHttp.Shared) _search.Dispose();
    }
}
