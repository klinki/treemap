using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Prepared-display mode contracts for <see cref="TreemapController"/>: in the Mac
/// opt-in mode the display getters never project inline and keep returning the last
/// adopted immutable display until a new preparation is adopted, while legacy
/// synchronous mode keeps updating as before. No AppKit is touched here.
/// </summary>
public sealed class ControllerPreparedDisplayTests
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

    private static TreemapNode ReplacementRoot() => TreemapNode.Create(
        20, "new-root", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(21, "new.txt", NodeKind.File, 400, 400),
        });

    [Fact]
    public void Deferred_OldProjection_Readable_AfterPublish_UntilAdopt()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);
        controller.EnablePreparedDisplayMode();

        Assert.Same(publisher.Current, controller.DisplaySnapshot);
        Assert.Equal(3L, controller.DisplayFileCount);

        const string pattern = "*.txt";
        string normalized = TreemapController.NormalizeFileFilter(pattern);
        (TreemapSnapshot Display, long FileCount) prepared =
            TreemapController.PrepareFilteredDisplay(publisher.Current, normalized);
        Assert.True(controller.TryAdoptPreparedDisplay(
            publisher.Current, normalized, prepared.Display, prepared.FileCount));
        Assert.True(controller.ApplyFileFilter(pattern));

        TreemapSnapshot shown = controller.DisplaySnapshot;
        Assert.Same(prepared.Display, shown);
        Assert.Equal(2L, controller.DisplayFileCount);

        // A new publication must not rebuild inline: the old projection stays readable.
        publisher.Publish(ReplacementRoot(), "/new");
        Assert.Same(shown, controller.DisplaySnapshot);
        Assert.Equal(2L, controller.DisplayFileCount);
        Assert.Equal("*.txt", controller.FilterPattern);

        // Adopting the newest preparation moves the display forward without a UI walk.
        (TreemapSnapshot Display, long FileCount) prepared2 =
            TreemapController.PrepareFilteredDisplay(publisher.Current, normalized);
        Assert.True(controller.TryAdoptPreparedDisplay(
            publisher.Current, normalized, prepared2.Display, prepared2.FileCount));
        controller.Relayout(animate: false);

        Assert.Same(prepared2.Display, controller.DisplaySnapshot);
        Assert.Equal(1L, controller.DisplayFileCount);
    }

    [Fact]
    public void Deferred_NewRoot_Relayout_PreservesAdoptedProjection()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);
        controller.EnablePreparedDisplayMode();

        const string pattern = "*.txt";
        string normalized = TreemapController.NormalizeFileFilter(pattern);
        (TreemapSnapshot Display, long FileCount) first =
            TreemapController.PrepareFilteredDisplay(publisher.Current, normalized);
        Assert.True(controller.TryAdoptPreparedDisplay(
            publisher.Current, normalized, first.Display, first.FileCount));
        Assert.True(controller.ApplyFileFilter(pattern));
        controller.Relayout(animate: false);

        publisher.Publish(ReplacementRoot(), "/new-source");
        TreemapSnapshot source = publisher.Current;
        (TreemapSnapshot Display, long FileCount) prepared =
            TreemapController.PrepareFilteredDisplay(source, normalized);
        Assert.True(controller.TryAdoptPreparedDisplay(
            source, normalized, prepared.Display, prepared.FileCount));

        controller.Relayout(animate: false);

        Assert.Same(prepared.Display, controller.DisplaySnapshot);
        Assert.Equal(20, controller.FocusRootNodeId);
        Assert.Equal(1L, controller.DisplayFileCount);
    }

    [Fact]
    public void Deferred_Unfiltered_Preview_KeepsOldCount_UntilAdopt()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);
        controller.EnablePreparedDisplayMode();

        TreemapSnapshot shown = controller.DisplaySnapshot;
        Assert.Equal(3L, controller.DisplayFileCount);

        publisher.Publish(ReplacementRoot(), "/new");
        Assert.Same(shown, controller.DisplaySnapshot);
        Assert.Equal(3L, controller.DisplayFileCount);

        (TreemapSnapshot Display, long FileCount) prepared =
            TreemapController.PrepareFilteredDisplay(publisher.Current, string.Empty);
        Assert.Same(publisher.Current, prepared.Display);
        Assert.True(controller.TryAdoptPreparedDisplay(
            publisher.Current, string.Empty, prepared.Display, prepared.FileCount));
        controller.Relayout(animate: false);

        Assert.Same(publisher.Current, controller.DisplaySnapshot);
        Assert.Equal(1L, controller.DisplayFileCount);
    }

    [Fact]
    public void Deferred_StaleAdopt_IsRejected_AndKeepsCurrent()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);
        controller.EnablePreparedDisplayMode();

        const string pattern = "*.txt";
        string normalized = TreemapController.NormalizeFileFilter(pattern);
        (TreemapSnapshot Display, long FileCount) first =
            TreemapController.PrepareFilteredDisplay(publisher.Current, normalized);
        Assert.True(controller.TryAdoptPreparedDisplay(
            publisher.Current, normalized, first.Display, first.FileCount));
        Assert.True(controller.ApplyFileFilter(pattern));
        TreemapSnapshot shown = controller.DisplaySnapshot;

        TreemapSnapshot staleSource = publisher.Current;
        publisher.Publish(ReplacementRoot(), "/new");

        Assert.False(controller.TryAdoptPreparedDisplay(
            staleSource, normalized, first.Display, first.FileCount));
        Assert.Same(shown, controller.DisplaySnapshot);
        Assert.Equal(2L, controller.DisplayFileCount);
    }

    [Fact]
    public void Sync_Mode_Still_Rebuilds_OnNewPublication()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapController controller = Controller(publisher);
        Assert.False(controller.IsPreparedDisplayMode);

        Assert.True(controller.ApplyFileFilter("*.txt"));
        controller.Relayout(animate: false);
        TreemapSnapshot shown = controller.DisplaySnapshot;
        Assert.Equal(2L, controller.DisplayFileCount);

        publisher.Publish(ReplacementRoot(), "/new-source");

        // Legacy synchronous mode projects the new tree inline on next read.
        TreemapSnapshot rebuilt = controller.DisplaySnapshot;
        Assert.NotSame(shown, rebuilt);
        Assert.Equal(1L, controller.DisplayFileCount);
    }

    [Fact]
    public void Prepare_WithCancelledToken_Throws()
    {
        SnapshotPublisher publisher = Publisher();
        TreemapSnapshot source = publisher.Current;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => TreemapController.PrepareFilteredDisplay(source, "*.txt", cts.Token));
        Assert.Throws<OperationCanceledException>(
            () => TreemapController.PrepareFilteredDisplay(source, string.Empty, cts.Token));
    }
}
