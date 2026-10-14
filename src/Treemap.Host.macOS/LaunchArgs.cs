namespace Treemap.Host.MacOS;

/// <summary>
/// Parsed process launch arguments. The host never scans on launch unless an
/// explicit startup path is supplied: without a root the window opens idle and
/// waits for the user to pick a folder.
/// </summary>
public sealed record LaunchArgs(string? StartupPath, bool SelfCheck, string? SelfCheckOutput)
{
    /// <summary>Headless fixture render used by verifier automation, not product UI.</summary>
    public const string SelfCheckFlag = "--self-check";

    /// <summary>
    /// Splits launch arguments into an optional root plus the self-check flag with
    /// its optional output path, in any order. Unknown <c>--</c> flags are ignored
    /// so Windows-only flags (such as <c>--no-elevation</c>) never break a Mac launch.
    /// </summary>
    public static LaunchArgs Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? root = null;
        bool selfCheck = false;
        string? output = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, SelfCheckFlag, StringComparison.OrdinalIgnoreCase))
            {
                selfCheck = true;

                // An optional bare path directly after the flag names the PNG output.
                if (i + 1 < args.Length
                    && !string.IsNullOrWhiteSpace(args[i + 1])
                    && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    output = args[i + 1];
                    i++;
                }
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                // Ignored: cross-platform flags owned by another host.
            }
            else if (root is null && !string.IsNullOrWhiteSpace(arg))
            {
                root = arg;
            }
        }

        return new LaunchArgs(root, selfCheck, output);
    }
}
