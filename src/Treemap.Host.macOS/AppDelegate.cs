using AppKit;
using Foundation;
using ObjCRuntime;

namespace Treemap.Host.MacOS;

/// <summary>
/// Application delegate: builds the native menu bar, opens the main window, and
/// quits when the last window closes. No scan starts here unless the launch
/// arguments carried an explicit startup path.
/// </summary>
[Register("TreemapAppDelegate")]
public sealed class AppDelegate : NSApplicationDelegate
{
    private readonly LaunchArgs _launch;
    private MainWindowController? _mainWindow;

    public AppDelegate(LaunchArgs launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        _launch = launch;
    }

    public override void DidFinishLaunching(NSNotification notification)
    {
        var controller = new MainWindowController(_launch.StartupPath);
        _mainWindow = controller;

        BuildMainMenu(controller);
        controller.Window.Center();
        controller.Show();
        NSApplication.SharedApplication.Activate();
    }

    public override bool ApplicationShouldTerminateAfterLastWindowClosed(NSApplication sender) => true;

    public override void WillTerminate(NSNotification notification)
    {
        _mainWindow?.Dispose();
        _mainWindow = null;
    }

    private static void BuildMainMenu(MainWindowController controller)
    {
        var mainMenu = new NSMenu();

        // Application menu: About, separator, Quit ⌘Q.
        var appMenuItem = new NSMenuItem();
        mainMenu.AddItem(appMenuItem);
        var appMenu = new NSMenu();
        appMenuItem.Submenu = appMenu;
        appMenu.AddItem(new NSMenuItem("About Treemap", new Selector("orderFrontStandardAboutPanel:"), ""));
        appMenu.AddItem(NSMenuItem.SeparatorItem);
        appMenu.AddItem(new NSMenuItem("Quit Treemap", new Selector("terminate:"), "q"));

        // Edit menu: standard first-responder selectors so Cut/Copy/Paste work
        // in the path and filter fields with no extra code.
        var editMenuItem = new NSMenuItem { Title = "Edit" };
        mainMenu.AddItem(editMenuItem);
        var editMenu = new NSMenu("Edit");
        editMenuItem.Submenu = editMenu;
        editMenu.AddItem(new NSMenuItem("Undo", new Selector("undo:"), "z"));
        var redo = new NSMenuItem("Redo", new Selector("redo:"), "z");
        redo.KeyEquivalentModifierMask = NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask;
        editMenu.AddItem(redo);
        editMenu.AddItem(NSMenuItem.SeparatorItem);
        editMenu.AddItem(new NSMenuItem("Cut", new Selector("cut:"), "x"));
        editMenu.AddItem(new NSMenuItem("Copy", new Selector("copy:"), "c"));
        editMenu.AddItem(new NSMenuItem("Paste", new Selector("paste:"), "v"));
        editMenu.AddItem(new NSMenuItem("Select All", new Selector("selectAll:"), "a"));

        // View menu: navigation and detail, validated against the controller.
        var viewMenuItem = new NSMenuItem { Title = "View" };
        mainMenu.AddItem(viewMenuItem);
        viewMenuItem.Submenu = controller.CreateViewMenu();

        // Window menu: the standard window commands.
        var windowMenuItem = new NSMenuItem { Title = "Window" };
        mainMenu.AddItem(windowMenuItem);
        var windowMenu = new NSMenu("Window");
        windowMenuItem.Submenu = windowMenu;
        windowMenu.AddItem(new NSMenuItem("Minimize", new Selector("performMiniaturize:"), "m"));
        windowMenu.AddItem(new NSMenuItem("Close", new Selector("performClose:"), "w"));

        NSApplication.SharedApplication.MainMenu = mainMenu;
    }
}
