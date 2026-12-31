namespace Treemap.Host.MacOS;

/// <summary>
/// Detects whether macOS privacy protection is hiding folders from this app. There is no
/// API for this, so it opens the system privacy database and closes it again. Its file
/// permissions let everyone read it, so only a missing Full Disk Access grant refuses.
/// </summary>
public static class FullDiskAccess
{
    /// <summary>System Settings, at Privacy &amp; Security &gt; Full Disk Access.</summary>
    public const string SettingsUrl =
        "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles";

    /// <summary>
    /// True only when macOS refused the probe. A missing file or any other failure says
    /// nothing about access, so it is not reported as a missing grant.
    /// </summary>
    public static bool IsMissing(string? probePath = null)
    {
        string path = probePath ?? "/Library/Application Support/com.apple.TCC/TCC.db";

        try
        {
            using FileStream stream = new(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
