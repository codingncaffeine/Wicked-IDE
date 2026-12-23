using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Wicked.Core.Lsp;

namespace Wicked.Core.Remote;

/// <summary>
/// The remote folders open in this process. Whatever starts a program asks here first: one that would run in a local copy
/// runs where the folder really is.
/// </summary>
public static class RemoteFolders
{
    private static ImmutableArray<RemoteFolder> _open = [];

    internal static void Add(RemoteFolder folder) => ImmutableInterlocked.Update(ref _open, open => open.Add(folder));

    internal static void Remove(RemoteFolder folder) => ImmutableInterlocked.Update(ref _open, open => open.Remove(folder));

    /// <summary>The remote folder a path of this PC belongs to, or null for an ordinary one.</summary>
    public static RemoteFolder? For(string? path) => string.IsNullOrEmpty(path) ? null : _open.FirstOrDefault(f => f.Contains(path));

    /// <summary>Points a program at the other side when its working folder is a local copy; see <see cref="RemoteFolder.Redirect"/>.</summary>
    public static RemoteFolder? Redirect(ProcessStartInfo info, bool stoppable = false)
    {
        var folder = For(info.WorkingDirectory);
        folder?.Redirect(info, stoppable);
        return folder;
    }

    /// <summary>A redirected program was ended here: what it started there ends too. Nothing for an ordinary program.</summary>
    public static void Ended(ProcessStartInfo info)
    {
        if (info.Environment.TryGetValue("WICKED_RUN", out var run) && run is not null && _open.FirstOrDefault(f => f.Folder == info.WorkingDirectory) is { } folder) _ = folder.EndAsync(run);
    }

    /// <summary>
    /// Makes both sides the same before a program that reads the folder starts, or after one that may have changed it. A
    /// connection that is gone is no reason to fail here: the program itself says so.
    /// </summary>
    public static async Task SettleAsync(string? path, CancellationToken ct = default)
    {
        if (For(path) is not { } folder) return;
        try
        {
            await folder.SyncAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Remote: {folder.Place}: {ex.Message}");
        }
    }

    /// <summary>A message to a language server with this PC's file addresses made the other side's, or the other way around.</summary>
    internal static JsonElement Map(JsonElement message, Func<string, string> address)
    {
        if (message.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return message;
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true })) Write(writer, message, address);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value, Func<string, string> address)
    {
        static bool IsFile(string? text) => text?.StartsWith("file://", StringComparison.Ordinal) == true;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    // An edit of several files has their addresses as names.
                    writer.WritePropertyName(IsFile(property.Name) ? address(property.Name) : property.Name);
                    Write(writer, property.Value, address);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Write(writer, item, address);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when value.GetString() is { } text && IsFile(text):
                writer.WriteStringValue(address(text));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    /// <summary>The address there of a file here.</summary>
    internal static string AddressThere(RemoteFolder folder, string address)
    {
        var (file, rest) = Split(address);
        return LspPaths.ToPath(file) is { } path && folder.ToRemote(path) is { } remote ? "file://" + string.Join('/', remote.Split('/').Select(Uri.EscapeDataString)) + rest : address; // not a path of this PC
    }

    /// <summary>The address here of a file there.</summary>
    internal static string AddressHere(RemoteFolder folder, string address)
    {
        var (file, rest) = Split(address);
        var path = Uri.UnescapeDataString(file["file://".Length..]);
        return path.StartsWith('/') ? LspPaths.ToUri(folder.ToLocal(path)) + rest : address; // not a path of this PC
    }

    private static (string File, string Fragment) Split(string address)
    {
        var hash = address.IndexOf('#', StringComparison.Ordinal);
        return hash < 0 ? (address, "") : (address[..hash], address[hash..]);
    }
}
