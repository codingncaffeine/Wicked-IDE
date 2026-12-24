using System.Text.Json;

namespace Wicked.Core.Remote;

/// <summary>
/// A debug adapter that runs where the folder really is speaks of files as they are called there. What Wicked sends it
/// names the files of the copy as the other side knows them, and what it answers names them as they are called here: the
/// path of every source, and the folder in what the program printed (a stack trace, for its links).
/// </summary>
public static class RemoteDap
{
    /// <summary>The two rewrites for a connection to an adapter in <paramref name="folder"/>: what goes out, and what comes in.</summary>
    public static (Func<JsonElement, JsonElement> Out, Func<JsonElement, JsonElement> In) For(RemoteFolder folder) => (message => There(folder, message), message => Here(folder, message));

    /// <summary>A request's arguments on their way out: every text that names a file of the copy names it as it is called there.</summary>
    public static JsonElement There(RemoteFolder folder, JsonElement message) => Map(message, (_, text) => folder.Translate(text));

    /// <summary>
    /// An answer or an event on its way in. A request of the adapter's own (to start the program in a terminal) is left as
    /// it is: what it names is for the other side, where the terminal runs too. What is given back never shares the
    /// document the message was read into, which its reader lets go of.
    /// </summary>
    public static JsonElement Here(RemoteFolder folder, JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || (message.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "request")) return message.Clone();
        return Map(message, (name, text) => name switch
        {
            "path" when text.StartsWith('/') => folder.ToLocal(text), // not a path of this PC
            "output" => folder.TextHere(text),
            _ => text,
        });
    }

    private static JsonElement Map(JsonElement message, Func<string?, string, string> text)
    {
        if (message.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return message.Clone();
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true })) Write(writer, null, message, text);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void Write(Utf8JsonWriter writer, string? name, JsonElement value, Func<string?, string, string> text)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Name, property.Value, text);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                // The words of a list go by the list's name (a program's arguments).
                foreach (var item in value.EnumerateArray()) Write(writer, name, item, text);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(text(name, value.GetString()!));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
