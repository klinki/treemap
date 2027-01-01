using System.Reflection;
using Treemap;
using Xunit;

namespace Treemap.Host.WinForms.Tests;

/// <summary>
/// Covers high-DPI displays: the map is laid out in logical units, drawn over every
/// physical pixel, and input given in physical pixels still finds the cell under it.
/// </summary>
public class DisplayScaleTests
{
    [Fact]
    public void TheMapIsLaidOutInLogicalUnits() => StaRunner.Run(() =>
    {
        using TreemapForm form = CreateForm();
        form.SetUiScaleForTests(2f);
        form.FirePendingResizeForTests();

        Assert.Equal(320f, form.Controller.Viewport.Width);
        Assert.Equal(220f, form.Controller.Viewport.Height);
    });

    [Fact]
    public void ChangingScaleRelayoutsOnceAndOnlyWhenItChanged() => StaRunner.Run(() =>
    {
        using TreemapForm form = CreateForm();

        form.SetUiScaleForTests(2f);
        Assert.True(form.HasPendingResize);
        form.FirePendingResizeForTests();

        form.SetUiScaleForTests(2f);
        Assert.False(form.HasPendingResize);
    });

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void HoverFindsTheCellUnderThePhysicalPixel(float scale) => StaRunner.Run(() =>
    {
        using TreemapForm form = CreateForm();
        form.SetUiScaleForTests(scale);
        form.FirePendingResizeForTests();

        Point at = FormGeometry.CellCenter(form, 42);
        MethodInfo move = typeof(TreemapForm).GetMethod(
            "OnMouseMove", BindingFlags.Instance | BindingFlags.NonPublic)!;
        move.Invoke(form, [new MouseEventArgs(MouseButtons.None, 0, at.X, at.Y, 0)]);

        Assert.Equal(42, form.Controller.HoveredNodeId);
    });

    [Fact]
    public void TheScaledMapStillCoversTheWholeControl() => StaRunner.Run(() =>
    {
        using TreemapForm form = CreateForm();
        form.SetUiScaleForTests(2f);
        form.FirePendingResizeForTests();
        StaRunner.PumpUntil(() => !form.Controller.IsAnimating);

        using Bitmap bitmap = new(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));

        // Without the canvas scale the map would fill only the top-left quarter and leave
        // the backdrop here.
        int backdrop = Color.FromArgb(0x1E, 0x1E, 0x1E).ToArgb();
        Assert.NotEqual(backdrop, bitmap.GetPixel(form.Width * 3 / 4, form.Height * 3 / 4).ToArgb());
    });

    [Fact]
    public void HoveringNeverTakesFocusFromAFieldBeingEdited() => StaRunner.Run(() =>
    {
        using TextBox text = new();
        using ComboBox list = new();
        using Button button = new();

        Assert.False(TreemapForm.HoverMayTakeFocus(text));
        Assert.False(TreemapForm.HoverMayTakeFocus(list));
        Assert.True(TreemapForm.HoverMayTakeFocus(button));
        Assert.True(TreemapForm.HoverMayTakeFocus(null));
    });

    /// <summary>At 175% a fixed minimum let the wrapped toolbar squeeze the map out.</summary>
    [Theory]
    [InlineData(96, 720, 480)]
    [InlineData(168, 1260, 840)]
    [InlineData(288, 1920, 1040)]
    public void TheSmallestWindowGrowsWithTheScaleButFitsTheScreen(int dpi, int width, int height)
        => Assert.Equal(new Size(width, height), ScanShell.MinimumSizeFor(dpi, new Size(1920, 1040)));

    [Fact]
    public void TheShellUsesTheSmallestSizeForItsDisplay() => StaRunner.Run(() =>
    {
        using ScanShell shell = new();
        _ = shell.Handle;

        Size area = Screen.FromHandle(shell.Handle).WorkingArea.Size;
        Assert.Equal(ScanShell.MinimumSizeFor(shell.DeviceDpi, area), shell.MinimumSize);
    });

    /// <summary>The primary display's scale must not enlarge a window opening on another one.</summary>
    [Fact]
    public void TheShellKeepsItsDefaultSizeUntilItsDisplayIsKnown() => StaRunner.Run(() =>
    {
        using ScanShell shell = new();

        Assert.False(shell.IsHandleCreated);
        Assert.Equal(new Size(1100, 680), shell.ClientSize);
    });

    private static TreemapForm CreateForm()
    {
        SnapshotPublisher publisher = new(Trees.Folder(1, "empty"));
        publisher.Publish(Trees.WithMarker(42));

        TreemapForm form = new(publisher) { Size = new Size(640, 440) };
        _ = form.Handle;
        StaRunner.PumpUntil(() => !form.Controller.IsAnimating && !form.HasPendingResize);
        return form;
    }
}
