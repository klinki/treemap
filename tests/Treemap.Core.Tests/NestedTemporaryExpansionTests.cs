using Treemap;
using Xunit;

namespace Treemap.Core.Tests;

/// <summary>
/// Nested temporary expansion: single-click drill-down past level 1 must keep
/// ancestors open and show exactly one extra level beneath the clicked target, while
/// unrelated branches keep the global depth. The layout takes a precomputed ancestor path
/// (focus-to-target inclusive, O(depth)); the controller supplies it via snapshot
/// parent links (see BuildAncestorPath) with a single extra generation. Direct Compute
/// callers may still pass any TemporaryExtraDepth they want (including 2); those paths
/// keep the generic max(global, targetDepth) + extra semantics. Callers with no path keep
/// the legacy shallow fallback.
/// </summary>
public class NestedTemporaryExpansionTests
{
    // / (1) -> Users (2) -> david (3) -> Library (4) -> Caches (5) -> nested (6) -> files.
    // Sibling subtrees: Preferences under Library, Documents under david, shared
    // under Users, Applications under root. Sizes balance so every branch stays
    // renderable with MinCellSize 0.
    private static TreemapNode NestedTree() => TreeBuilder.Drive(1, "/",
        TreeBuilder.Folder(2, "Users",
            TreeBuilder.Folder(3, "david",
                TreeBuilder.Folder(4, "Library",
                    TreeBuilder.Folder(5, "Caches",
                        TreeBuilder.Folder(6, "nested",
                            TreeBuilder.File(7, "f1.bin", 500),
                            TreeBuilder.File(8, "f2.bin", 500))),
                    TreeBuilder.Folder(9, "Preferences",
                        TreeBuilder.File(10, "pref.bin", 500))),
                TreeBuilder.Folder(11, "Documents",
                    TreeBuilder.File(12, "doc.bin", 1000))),
            TreeBuilder.Folder(13, "shared",
                TreeBuilder.File(14, "s.bin", 1000))),
        TreeBuilder.Folder(20, "Applications",
            TreeBuilder.File(21, "app1.bin", 1750),
            TreeBuilder.File(22, "app2.bin", 1750)));

    private static readonly RectF Bounds = new(0, 0, 1000, 1000);

    private static LayoutOptions BaseOptions() => new()
    {
        MinCellSize = 0f,
        MaxDepth = 1,
        InnerPadding = 0f,
        ShowHeaders = true,
        HeaderHeight = 22f,
    };

    private static TreemapSnapshot SnapshotOf(TreemapNode root)
    {
        SnapshotPublisher publisher = new(root);
        return publisher.Publish(root);
    }

    private static LayoutOptions WithPath(LayoutOptions baseOptions, TreemapSnapshot snapshot, int focusRootId, int targetId)
    {
        // Mirrors the controller's single-click policy: exactly one extra generation.
        // Direct layout callers may still pass 2 or more (see the generic-cap tests below).
        int[]? path = SquarifyLayout.BuildAncestorPath(snapshot, focusRootId, targetId);
        Assert.NotNull(path);
        return baseOptions.With(
            temporaryExpandedNodeId: targetId,
            temporaryExtraDepth: 1,
            temporaryExpandedAncestorIds: path);
    }

    private static bool LayoutHas(LayoutResult layout, int nodeId) => layout.TryGetIndex(nodeId, out _);

    private static int LayoutDepth(LayoutResult layout, int nodeId)
    {
        Assert.True(layout.TryGetIndex(nodeId, out int index), $"node {nodeId} missing from layout");
        return layout.Depths[index];
    }

    private static int MaxLayoutDepth(LayoutResult layout)
    {
        int max = 0;
        for (int i = 0; i < layout.Count; i++)
        {
            max = Math.Max(max, layout.Depths[i]);
        }

        return max;
    }

    [Fact]
    public void BuildAncestorPathIsFocusToTargetInclusive()
    {
        TreemapSnapshot snapshot = SnapshotOf(NestedTree());

        int[]? path = SquarifyLayout.BuildAncestorPath(snapshot, focusRootId: 1, expandedNodeId: 4);

        Assert.NotNull(path);
        Assert.Equal(new[] { 1, 2, 3, 4 }, path);
    }

    [Fact]
    public void BuildAncestorPathReturnsNullWhenTargetOutsideFocus()
    {
        TreemapSnapshot snapshot = SnapshotOf(NestedTree());

        // 21 lives under Applications (20), not under Users (2).
        Assert.Null(SquarifyLayout.BuildAncestorPath(snapshot, focusRootId: 2, expandedNodeId: 21));
        Assert.Null(SquarifyLayout.BuildAncestorPath(snapshot, focusRootId: 1, expandedNodeId: 9999));
        Assert.Null(SquarifyLayout.BuildAncestorPath(snapshot, 1, -1));
    }

    [Fact]
    public void SuccessiveNestedTargetsStayVisibleWithOneExtraLevelBeneath()
    {
        TreemapNode root = NestedTree();
        TreemapSnapshot snapshot = SnapshotOf(root);

        // Each click targets one level deeper; the target must stay visible and its
        // immediate children must appear, while grandchildren stay hidden until the
        // child itself is clicked. Global depth stays at 1 throughout.
        var chain = new (int Target, int[] ExpectedChildren, int[] HiddenGrandchildren)[]
        {
            (2, [3, 13], [4, 11, 14]),   // Users -> david, shared; Library/Documents/s.bin hidden
            (3, [4, 11], [5, 9, 12]),    // david -> Library, Documents; Caches/Preferences/doc hidden
            (4, [5, 9], [6, 10]),        // Library -> Caches, Preferences; nested/pref file hidden
            (5, [6], [7, 8]),            // Caches -> nested; files hidden until nested is clicked
            (6, [7, 8], []),             // nested -> files
        };

        foreach ((int target, int[] children, int[] hidden) in chain)
        {
            LayoutOptions options = WithPath(BaseOptions(), snapshot, focusRootId: 1, targetId: target);
            LayoutResult layout = SquarifyLayout.Compute(root, Bounds, options);

            Assert.Equal(1, options.MaxDepth);
            Assert.True(LayoutHas(layout, target), $"target {target} vanished after clicking it");
            foreach (int child in children)
            {
                Assert.True(LayoutHas(layout, child), $"child {child} of target {target} missing");
            }

            foreach (int grandchild in hidden)
            {
                Assert.False(LayoutHas(layout, grandchild), $"grandchild {grandchild} of target {target} leaked with single-level policy");
            }

            // Ancestors keep headers so the drill path stays clickable.
            foreach (int ancestor in PathTo(snapshot, 1, target))
            {
                if (ancestor == target)
                {
                    continue;
                }

                if (layout.TryGetIndex(ancestor, out int ai))
                {
                    Assert.False(layout.HeaderBounds[ai].IsEmpty, $"ancestor {ancestor} lost its header on the way to {target}");
                }
            }

            // Unrelated root branch keeps the global budget: Applications (20) is
            // visible but its files stay collapsed at detail 1.
            Assert.True(LayoutHas(layout, 20), "unrelated Applications branch vanished");
            Assert.False(LayoutHas(layout, 21), $"unrelated app file leaked while targeting {target}");
            Assert.False(LayoutHas(layout, 22), $"unrelated app file leaked while targeting {target}");

            int targetDepth = LayoutDepth(layout, target);
            Assert.True(MaxLayoutDepth(layout) <= Math.Min(64, Math.Max(1, targetDepth) + 1),
                $"target {target} exceeded targetDepth+1");
        }
    }

    [Fact]
    public void MissingPathKeepsLegacyShallowFallback()
    {
        // Direct callers that supply no ancestor path keep the old behavior: only
        // the target id gets the extra budget, so a deep target is unreachable and
        // its ancestors collapse. Documented fallback; the controller always
        // supplies the path for nested drill-down. Generic extra depth (2 here) is
        // still honored for direct callers; the single-click policy (1) lives in the
        // controller, not in the layout.
        TreemapNode root = NestedTree();
        LayoutOptions legacy = BaseOptions().With(
            temporaryExpandedNodeId: 4,
            temporaryExtraDepth: 2);

        LayoutResult layout = SquarifyLayout.Compute(root, Bounds, legacy);

        // Library (4) is at layout depth 3, beyond the legacy extended limit 1+2=3,
        // so it collapses away instead of expanding: the pre-fix symptom.
        Assert.False(LayoutHas(layout, 5), "legacy fallback should not reach Caches without a path");
    }

    [Fact]
    public void SiblingBranchSelectionResetsDeepExpansion()
    {
        TreemapNode root = NestedTree();
        TreemapSnapshot snapshot = SnapshotOf(root);

        LayoutResult deep = SquarifyLayout.Compute(
            root, Bounds, WithPath(BaseOptions(), snapshot, 1, 5));
        Assert.True(LayoutHas(deep, 6), "Caches child nested should show while deep");

        LayoutResult sibling = SquarifyLayout.Compute(
            root, Bounds, WithPath(BaseOptions(), snapshot, 1, 20));
        Assert.True(LayoutHas(sibling, 21), "sibling Applications child should show after reselect");
        Assert.False(LayoutHas(sibling, 6), "previous deep nested branch should collapse after sibling click");
        Assert.False(LayoutHas(sibling, 5), "previous deep Caches branch should collapse after sibling click");
    }

    [Fact]
    public void InvalidPathIsIgnoredWithoutCrashing()
    {
        TreemapNode root = NestedTree();
        LayoutOptions wrongRoot = BaseOptions().With(
            temporaryExpandedNodeId: 4,
            temporaryExtraDepth: 2,
            temporaryExpandedAncestorIds: [999, 2, 3, 4]);
        LayoutResult a = SquarifyLayout.Compute(root, Bounds, wrongRoot);
        Assert.False(LayoutHas(a, 5), "path starting at the wrong root must fall back, not expand");

        LayoutOptions wrongTarget = BaseOptions().With(
            temporaryExpandedNodeId: 4,
            temporaryExtraDepth: 2,
            temporaryExpandedAncestorIds: [1, 2, 3, 5]);
        LayoutResult b = SquarifyLayout.Compute(root, Bounds, wrongTarget);
        Assert.False(LayoutHas(b, 5), "path ending at the wrong target must fall back, not expand");

        LayoutOptions huge = BaseOptions().With(
            temporaryExpandedNodeId: 4,
            temporaryExtraDepth: int.MaxValue,
            temporaryExpandedAncestorIds: [1, 2, 3, 4]);
        LayoutResult c = SquarifyLayout.Compute(root, Bounds, huge);
        Assert.True(MaxLayoutDepth(c) <= 64, "huge extra must still cap at 64");
    }

    [Fact]
    public void DeepChainWithPathStaysBoundedAt64()
    {
        TreemapNode leaf = TreeBuilder.File(5000, "leaf.bin", 100);
        for (int depth = 90; depth >= 2; depth--)
        {
            leaf = TreeBuilder.Folder(1000 + depth, $"d{depth}", leaf);
        }

        TreemapNode root = TreeBuilder.Drive(1, "/", leaf);
        TreemapSnapshot snapshot = SnapshotOf(root);
        int deepTarget = 1000 + 60;
        int[]? path = SquarifyLayout.BuildAncestorPath(snapshot, 1, deepTarget);
        Assert.NotNull(path);

        LayoutOptions options = BaseOptions().With(
            temporaryExpandedNodeId: deepTarget,
            temporaryExtraDepth: 2,
            temporaryExpandedAncestorIds: path);
        LayoutResult layout = SquarifyLayout.Compute(root, Bounds, options);

        Assert.True(MaxLayoutDepth(layout) <= 64, "path-aware expansion must cap at 64");
    }

    private static int[] PathTo(TreemapSnapshot snapshot, int focusRootId, int targetId)
    {
        List<int> ids = [];
        int current = targetId;
        int guard = snapshot.NodeCount + 1;
        while (guard-- > 0)
        {
            ids.Add(current);
            if (current == focusRootId)
            {
                break;
            }

            if (!snapshot.TryGetParent(current, out int parent))
            {
                break;
            }

            current = parent;
        }

        ids.Reverse();
        return ids.ToArray();
    }

    // ---- Controller regression (wired: Relayout supplies the ancestor path) ----

    private static TreemapController NestedController(out TreemapSnapshot snapshot)
    {
        TreemapNode root = NestedTree();
        SnapshotPublisher publisher = new(root);
        snapshot = publisher.Publish(root);
        TreemapController controller = new(publisher, new LayoutOptions
        {
            MaxDepth = 1,
            MinCellSize = 0f,
            InnerPadding = 0f,
            ShowHeaders = true,
        });
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);
        return controller;
    }

    private static bool FrameHas(TreemapController controller, int nodeId)
    {
        foreach (TweenedCell cell in controller.CurrentFrame)
        {
            if (cell.NodeId == nodeId)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void ControllerSuccessiveClicksKeepNestedBranchOpen()
    {
        TreemapController controller = NestedController(out _);

        foreach (int target in new[] { 2, 3, 4, 5, 6 })
        {
            Assert.True(controller.ExpandNodeTemporarily(target), $"target {target} should take the expansion");
            controller.Relayout(animate: false);

            Assert.Equal(target, controller.TemporaryExpandedNodeId);
            Assert.Equal(1, controller.DetailDepth);
            Assert.True(FrameHas(controller, target), $"clicked node {target} collapsed");
        }

        // After drilling to nested (6), its files and every ancestor stay visible,
        // while the unrelated Applications files stay collapsed at global depth 1.
        Assert.True(FrameHas(controller, 7), "nested file f1 should show after drilling to nested");
        Assert.True(FrameHas(controller, 8), "nested file f2 should show after drilling to nested");
        Assert.True(FrameHas(controller, 2), "Users ancestor should stay");
        Assert.True(FrameHas(controller, 3), "david ancestor should stay");
        Assert.True(FrameHas(controller, 4), "Library ancestor should stay");
        Assert.True(FrameHas(controller, 5), "Caches ancestor should stay");
        Assert.False(FrameHas(controller, 21), "unrelated app file must stay collapsed at detail 1");
        Assert.False(FrameHas(controller, 22), "unrelated app file must stay collapsed at detail 1");
    }

    [Fact]
    public void ControllerSiblingClickResetsNestedExpansion()
    {
        TreemapController controller = NestedController(out _);

        controller.ExpandNodeTemporarily(5);
        controller.Relayout(animate: false);
        Assert.True(FrameHas(controller, 6), "nested should show while Caches expanded");

        Assert.True(controller.ExpandNodeTemporarily(20));
        controller.Relayout(animate: false);

        Assert.Equal(20, controller.TemporaryExpandedNodeId);
        Assert.True(FrameHas(controller, 21), "sibling Applications child should show after reselect");
        Assert.False(FrameHas(controller, 6), "deep nested branch should collapse after sibling click");
    }

    [Fact]
    public void ControllerSingleClickRevealsExactlyOneExtraLevel()
    {
        // Single drill-down reveals one level: Users shows david (not Library), david shows
        // Library (not Caches), Library shows its immediate children (not grandchildren).
        // Global detail, focus, camera and history stay unchanged throughout.
        TreemapController controller = NestedController(out _);
        float zoomBefore = controller.Camera.Zoom;
        PointF panBefore = controller.Camera.Pan;

        Assert.True(controller.ExpandNodeTemporarily(2));
        controller.Relayout(animate: false);
        Assert.Equal(1, controller.DetailDepth);
        Assert.Equal(1, controller.FocusRootNodeId);
        Assert.False(controller.CanGoBack);
        Assert.False(controller.CanGoForward);
        Assert.True(FrameHas(controller, 2), "Users should stay");
        Assert.True(FrameHas(controller, 3), "first click Users should reveal david");
        Assert.True(FrameHas(controller, 13), "first click Users should reveal shared");
        Assert.False(FrameHas(controller, 4), "first click must not yet reveal Library (grandchild)");
        Assert.False(FrameHas(controller, 11), "first click must not yet reveal Documents (grandchild)");
        Assert.False(FrameHas(controller, 21), "unrelated app file must stay hidden");
        Assert.Equal(zoomBefore, controller.Camera.Zoom, precision: 4);
        Assert.Equal(panBefore.X, controller.Camera.Pan.X, precision: 2);

        Assert.True(controller.ExpandNodeTemporarily(3));
        controller.Relayout(animate: false);
        Assert.Equal(1, controller.DetailDepth);
        Assert.Equal(1, controller.FocusRootNodeId);
        Assert.False(controller.CanGoBack);
        Assert.True(FrameHas(controller, 4), "second click david should reveal Library");
        Assert.True(FrameHas(controller, 11), "second click david should reveal Documents");
        Assert.False(FrameHas(controller, 5), "second click must not yet reveal Caches (grandchild)");
        Assert.False(FrameHas(controller, 9), "second click must not yet reveal Preferences (grandchild)");
        Assert.True(FrameHas(controller, 2), "Users ancestor should stay");
        Assert.False(FrameHas(controller, 21), "unrelated app file must stay hidden");

        Assert.True(controller.ExpandNodeTemporarily(4));
        controller.Relayout(animate: false);
        Assert.Equal(1, controller.DetailDepth);
        Assert.Equal(1, controller.FocusRootNodeId);
        Assert.True(FrameHas(controller, 5), "third click Library should reveal Caches");
        Assert.True(FrameHas(controller, 9), "third click Library should reveal Preferences");
        Assert.False(FrameHas(controller, 6), "third click must not yet reveal nested (grandchild)");
        Assert.False(FrameHas(controller, 10), "third click must not yet reveal pref file (grandchild)");
        Assert.True(FrameHas(controller, 2), "Users ancestor should stay");
        Assert.True(FrameHas(controller, 3), "david ancestor should stay");
        Assert.False(FrameHas(controller, 21), "unrelated app file must stay hidden");
    }

    [Fact]
    public void ControllerSingleClickAtGlobalDepth2AddsOneExtraGenerationOnly()
    {
        // Deliberate global detail 2 already shows Users children; one click on Users adds a
        // single extra generation (Library/Documents) but never two (Caches stays hidden).
        TreemapNode root = NestedTree();
        SnapshotPublisher publisher = new(root);
        publisher.Publish(root);
        TreemapController controller = new(publisher, new LayoutOptions
        {
            MaxDepth = 2,
            MinCellSize = 0f,
            InnerPadding = 0f,
            ShowHeaders = true,
        });
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);

        Assert.True(FrameHas(controller, 3), "global depth 2 should already show david");
        Assert.True(FrameHas(controller, 21), "global depth 2 should show Applications files");
        Assert.False(FrameHas(controller, 4), "global depth 2 should not yet show Library");

        Assert.True(controller.ExpandNodeTemporarily(2));
        controller.Relayout(animate: false);

        Assert.Equal(2, controller.DetailDepth);
        Assert.True(FrameHas(controller, 4), "one click at depth 2 should reveal Library");
        Assert.True(FrameHas(controller, 11), "one click at depth 2 should reveal Documents");
        Assert.False(FrameHas(controller, 5), "one click at depth 2 must not reveal Caches (two generations down)");
        Assert.False(FrameHas(controller, 9), "one click at depth 2 must not reveal Preferences");
        Assert.True(FrameHas(controller, 21), "unrelated branch must retain global depth 2");
    }
}
