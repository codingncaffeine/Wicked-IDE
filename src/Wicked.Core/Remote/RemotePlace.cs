using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Wicked.Core.Remote;

/// <summary>Where a folder is: on another machine over SSH, or inside a running container.</summary>
/// <param name="Kind">"ssh", "podman" or "docker".</param>
/// <param name="Target">The host as ssh knows it (<c>user@host</c> or a name from its configuration), or the container's name.</param>
/// <param name="Port">The SSH port, or 0 for what ssh's configuration says.</param>
/// <param name="Root">The folder's absolute path there; empty while only the place itself is meant.</param>
public sealed record RemotePlace(string Kind, string Target, int Port, string Root)
{
    public bool IsSsh => Kind == "ssh";

    /// <summary>What the status bar calls it.</summary>
    public string Label => IsSsh ? $"SSH: {Target}" : $"Container: {Target}";

    public string Name => Root.TrimEnd('/') is { Length: > 0 } root ? root[(root.LastIndexOf('/') + 1)..] : Target; // not a path of this PC

    /// <summary>One line that names the place, kept beside its local copy: <c>ssh://user@host:22/path</c>, <c>podman://name/path</c>.</summary>
    public override string ToString() => $"{Kind}://{Target}{(Port > 0 ? ":" + Port.ToString(CultureInfo.InvariantCulture) : "")}{Root}";

    /// <summary>A short name for the folder that holds the local copy.</summary>
    public string Key => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ToString())))[..16];

    /// <summary>Reads what <see cref="ToString"/> writes, or a host as a user types it (<c>user@host</c>, <c>user@host:2222</c>); null when it is neither.</summary>
    public static RemotePlace? Parse(string text)
    {
        text = text.Trim();
        var kind = "ssh";
        var split = text.IndexOf("://", StringComparison.Ordinal);
        if (split >= 0)
        {
            kind = text[..split];
            text = text[(split + 3)..];
            if (kind is not ("ssh" or "podman" or "docker")) return null;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        var root = slash >= 0 ? text[slash..] : "";
        var target = slash >= 0 ? text[..slash] : text;
        var port = 0;
        var colon = target.LastIndexOf(':');
        // More than one colon without brackets is an IPv6 address, not a port.
        if (kind == "ssh" && colon > 0 && (target.IndexOf(':', StringComparison.Ordinal) == colon || target[colon - 1] == ']'))
        {
            if (!int.TryParse(target[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535) return null;
            target = target[..colon];
        }

        target = target.Replace("[", "", StringComparison.Ordinal).Replace("]", "", StringComparison.Ordinal);
        // A name that begins with a dash would be read as an option.
        if (target.Length == 0 || target[0] == '-' || target.Contains("@-", StringComparison.Ordinal) || target.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "'\"`$;&|<>()\\".Contains(c, StringComparison.Ordinal))) return null;
        return new RemotePlace(kind, target, port, root);
    }
}
