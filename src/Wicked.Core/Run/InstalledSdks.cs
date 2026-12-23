namespace Wicked.Core.Run;

/// <summary>Which .NET SDK a "dotnet" typed here would use, read from its folder without running it.</summary>
public static class InstalledSdks
{
    /// <summary>The newest .NET SDK beside the <c>dotnet</c> on the PATH, or null when there is none. Call it from a worker.</summary>
    public static Version? Dotnet(string? path)
    {
        foreach (var folder in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var program = new FileInfo(Path.Combine(folder, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
                if (!program.Exists) continue;
                var home = Path.GetDirectoryName(program.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? program.FullName)!;
                var sdks = Path.Combine(home, "sdk");
                if (!Directory.Exists(sdks)) return null;
                return Directory.GetDirectories(sdks).Select(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null).Max();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A folder of the PATH that cannot be read holds nothing to run.
            }
        }

        return null;
    }
}
