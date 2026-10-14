using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Pure controller contracts the Mac view relies on: pinch zoom factors raise
/// camera changes with the anchor stationary, and filtered projections can be
/// prepared off-thread and adopted on the UI thread with stale work dropped.
/// No AppKit is touched here.
/// </summary>
public sealed class ControllerInteractionTests
{
    private static SnapshotPublisher Publisher()
    {
        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(2, "docs", NodeKind.Folder, 0, 0, null, 0, new[]
            {
                TreemapNode.Create(4, "a.txt", NodeKind.File, 1000, 1000),
                TreemapNode.Create(5, "b.bin", NodeKind.File, 2000, 2000),
            }),
            TreemapNode.Create(3, "top.txt", NodeKind.File, 500, 500),
        });
        var publisher = new SnapshotPublisher(root, "/src");
        publisher.Publish(root, "/src");
        return publisher;
    }

    private static TreemapController Controller(SnapshotPublisher publisher)
    {
        var controller = new TreemapController(publisher);
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);
        return controller;
    }

    [Fact]
    public void PinchZoom_RaisesCameraChange_AndKeepsAnchorStationary()
    {
        TreemapController controller = Controller(Publisher());
        ChangeKind seen = ChangeKind.None;
        controller.Changed += kind => seen |= kind;

        var anchor = new PointF(400, 300);
        PointF before = controller.Camera.ScreenToContent(anchor);
        float zoomBefore = controller.Camera.Zoom;

        controller.PinchZoom(1.2f, anchor.X, anchor.Y);

        Assert.True(controller.Camera.Zoom > zoomBefore);
        Assert.True((seen & ChangeKind.Camera) != 0);

        PointF after = controller.Camera.ScreenToContent(anchor);
        Assert.Equal(before.X, after.X, precision: 3);
        Assert.Equal(before.Y, after.Y, precision: 3);
    }

    [Fact]
    public void PinchZoom_IgnoresNonPositive_AndClampsToMax()
    {
        TreemapController controller = Controller(Publisher());
        float zoomBefore = controller.Camera.Zoom;

        controller.PinchZoom(1f, 10, 10);
        controller.PinchZoom(0f, 10, 10);
        controller.PinchZoom(-2f, 10, 10);
        controller.PinchZoom(float.NaN, 10, 10);
        Assert.Equal(zoomBefore, controller.Camera.Zoom);

        controller.PinchZoom(1_000_000f, 10, 10);
        Assert.Equal(controller.Camera.MaxZoom, controller.Camera.Zoom);
    }

    [Fact]
    public void FilterPrepare_Adopt_MatchesSynchronousProjection()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);

        const string pattern = "*.txt";
        string normalized = TreemapController.NormalizeFileFilter(pattern);
        Assert.Equal("*.txt", normalized);

        (TreemapSnapshot Display, long FileCount) prepared =
            TreemapController.PrepareFilteredDisplay(publisher.Current, normalized);

        Assert.Equal(2L, prepared.FileCount);

        Assert.True(controller.TryAdoptPreparedDisplay(
            publisher.Current, normalized, prepared.Display, prepared.FileCount));
        Assert.True(controller.ApplyFileFilter(pattern));

        Assert.Same(prepared.Display, controller.DisplaySnapshot);
        Assert.Equal(2L, controller.DisplayFileCount);
    }

    [Fact]
    public void FilterAdopt_StaleSource_IsDropped()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);

        TreemapSnapshot first = publisher.Current;
        (TreemapSnapshot Display, long FileCount) prepared =
            TreemapController.PrepareFilteredDisplay(first, "*.txt");

        TreemapNode changed = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(9, "other.bin", NodeKind.File, 10, 10),
        });
        publisher.Publish(changed, "/src");

        Assert.False(controller.TryAdoptPreparedDisplay(
            first, "*.txt", prepared.Display, prepared.FileCount));
        Assert.NotSame(prepared.Display, controller.DisplaySnapshot);
    }

    [Fact]
    public void NormalizeFileFilter_BlankAndStar_Clear()
    {
        Assert.Equal(string.Empty, TreemapController.NormalizeFileFilter(null));
        Assert.Equal(string.Empty, TreemapController.NormalizeFileFilter("   "));
        Assert.Equal(string.Empty, TreemapController.NormalizeFileFilter("*"));
        Assert.Equal("*.txt", TreemapController.NormalizeFileFilter("  *.txt  "));
    }

    [Fact]
    public void PreparedProjection_SurvivesRelayoutForNewScanSource()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);
        controller.ApplyFileFilter("*.txt");
        controller.Relayout(animate: false);

        TreemapNode replacement = TreemapNode.Create(20, "new-root", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(21, "new.txt", NodeKind.File, 400, 400),
        });
        publisher.Publish(replacement, "/new-source");
        TreemapSnapshot source = publisher.Current;
        var prepared = TreemapController.PrepareFilteredDisplay(source, "*.txt");
        Assert.True(controller.TryAdoptPreparedDisplay(source, "*.txt", prepared.Display, prepared.FileCount));

        controller.Relayout(animate: false);

        Assert.Same(prepared.Display, controller.DisplaySnapshot);
        Assert.Equal(replacement.Id, controller.FocusRootNodeId);
        Assert.Equal(1, controller.DisplayFileCount);
    }
}
