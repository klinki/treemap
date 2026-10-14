using AppKit;

namespace Treemap.Host.MacOS;

/// <summary>
/// Entry point: parses launch arguments, optionally runs the headless
/// fixture self-check, and otherwise opens the scan window and runs the
/// AppKit event loop until it closes.
/// </summary>
internal static class Program
{
    /// <param name="args">
    /// An optional root to scan plus <c>--self-check [output.png]</c> (renders a
    /// synthetic fixture to PNG and exits without showing UI), in any order.
    /// Without a root nothing is scanned until the user picks one, so the program
    /// never walks a whole drive on its own.
    /// </param>
    private static int Main(string[] args)
    {
        LaunchArgs launch = LaunchArgs.Parse(args);

        if (launch.SelfCheck)
        {
            return SelfCheck.Run(launch.SelfCheckOutput);
        }

        NSApplication.Init();
        NSApplication.SharedApplication.ActivationPolicy = NSApplicationActivationPolicy.Regular;
        var appDelegate = new AppDelegate(launch);
        NSApplication.SharedApplication.Delegate = appDelegate;
        NSApplication.Main(args);
        GC.KeepAlive(appDelegate);
        return 0;
    }
}
