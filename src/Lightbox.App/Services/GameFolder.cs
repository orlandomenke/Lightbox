namespace Lightbox.App.Services;

/// <summary>
/// Whether a folder may be a linked game's (Q303): local folders only.
/// </summary>
/// <remarks>
/// <para>
/// <b>Asked before anything touches the folder.</b> On Windows, merely asking
/// whether <c>\\host\share</c> exists opens a network connection that
/// authenticates with the artist's credentials — the familiar hash-capture
/// route — and the clips docker and the write-back dialog look at their folder
/// the moment they are shown. So the answer comes from the string and the
/// drive table alone, never from a file-system call on the path itself.
/// </para>
/// <para>
/// Refused: a path that is not fully qualified, a UNC path (<c>\\host\share</c>,
/// <c>//host/share</c>), a device path (<c>\\?\</c>, <c>\\.\</c>), and a drive
/// letter mapped to a network share. A studio keeping its game on a share maps
/// a local copy or syncs it.
/// </para>
/// </remarks>
public static class GameFolder
{
    /// <summary>Why <paramref name="folder"/> cannot be a game folder, or null when it can.</summary>
    public static string? Problem(string? folder)
    {
        var f = folder?.Trim() ?? "";
        if (f.Length == 0) return "No folder was given.";
        if (f.StartsWith(@"\\", StringComparison.Ordinal) || f.StartsWith("//", StringComparison.Ordinal))
            return $"{f} is on a network share or is a device path. Game folders must be on this computer — Lightbox never connects out to read one.";
        if (!Path.IsPathFullyQualified(f))
            return $"{f} is not a full path to a folder on this computer.";
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (Path.GetPathRoot(f) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network)
                    return $"{f} is on a network drive. Game folders must be on this computer — Lightbox never connects out to read one.";
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return $"{f} is not a folder on this computer.";
            }
        }
        return null;
    }
}
