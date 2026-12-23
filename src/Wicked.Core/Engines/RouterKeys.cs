using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Wicked.Core.Engines;

/// <summary>
/// The keys of the routers this process talks to. A router is started with a key of its own (random, made for that run, given
/// through the environment so it is in no command line and no log), and it and the model instances it starts refuse every
/// request without it: nothing else on the machine, a page in a web browser included, can use the models or load and unload
/// them. The owner writes the key to <c>router.json</c> (readable by the user alone) for the other Wicked processes.
/// </summary>
public static class RouterKeys
{
    /// <summary>The variable llama-server reads its key from.</summary>
    public const string Variable = "LLAMA_API_KEY";

    private static readonly ConcurrentDictionary<int, string> Keys = new();

    /// <summary>A new key: 256 random bits.</summary>
    public static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The key of the router on a loopback port; null or empty forgets it (a router gone, or one started without a key).</summary>
    public static void Set(int port, string? key)
    {
        if (key is { Length: > 0 }) Keys[port] = key;
        else Keys.TryRemove(port, out _);
    }

    public static string? For(int port) => Keys.TryGetValue(port, out var key) ? key : null;

    /// <summary>Puts the key on a request to a router of ours; any other request is left as it is.</summary>
    public static void Authorize(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Headers.Authorization is null && request.RequestUri is { IsLoopback: true } uri && For(uri.Port) is { } key)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }
}
