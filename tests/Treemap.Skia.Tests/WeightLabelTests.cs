using SkiaSharp;
using Treemap;
using Treemap.Skia;
using Xunit;

namespace Treemap.Skia.Tests;

/// <summary>
/// Renderer weight contract: labels use the carried layout weight when present
/// (including an explicit zero) and the legacy allocated-or-apparent rule only
/// for manually-built frames. All assertions go through the production helpers
/// the drawing code itself calls, not OCR.
/// </summary>
public class WeightLabelTests
{
    private static TweenedCell FrameCell(int id, long logical, long physical, long? weight) => new()
    {
        NodeId = id,
        Bounds = new RectF(0, 0, 100, 100),
        Alpha = 1f,
        Depth = 1,
        Kind = NodeKind.File,
        ColorGroup = 0,
        AreaFraction = 0.5f,
        HasChildren = false,
        IsEntering = false,
        ParentIndex = -1,
        HeaderBounds = default,
        LogicalSize = logical,
        PhysicalSize = physical,
        LayoutWeight = weight,
    };

    [Fact]
    public void KnownZeroWeightLabelsAsZeroInsteadOfApparent()
    {
        TweenedCell sparse = FrameCell(2, logical: 1_000_000, physical: 0, weight: 0);

        Assert.Equal(0, TreemapRenderer.EffectiveDisplaySize(sparse));
        Assert.Equal(SizeFormat.FormatBytes(0), TreemapRenderer.FormatCellSize(sparse));
        Assert.NotEqual(
            SizeFormat.FormatBytes(SizeFormat.DisplaySize(sparse.LogicalSize, sparse.PhysicalSize)),
            TreemapRenderer.FormatCellSize(sparse));
    }

    [Fact]
    public void MissingWeightFallsBackToLegacyRule()
    {
        TweenedCell legacy = FrameCell(3, logical: 1_000_000, physical: 0, weight: null);

        Assert.Equal(
            SizeFormat.DisplaySize(legacy.LogicalSize, legacy.PhysicalSize),
            TreemapRenderer.EffectiveDisplaySize(legacy));
        Assert.Equal(
            SizeFormat.FormatBytes(SizeFormat.DisplaySize(legacy.LogicalSize, legacy.PhysicalSize)),
            TreemapRenderer.FormatCellSize(legacy));
    }

    [Fact]
    public void LayoutCellHelperMatchesFrameHelper()
    {
        LayoutCell sparse = new()
        {
            NodeId = 2,
            Bounds = new RectF(0, 0, 10, 10),
            Depth = 1,
            Kind = NodeKind.File,
            ColorGroup = 0,
            AreaFraction = 1f,
            HasChildren = false,
            ParentIndex = -1,
            LogicalSize = 1_000,
            PhysicalSize = 0,
            LayoutWeight = 0,
        };
        LayoutCell legacy = new()
        {
            NodeId = 3,
            Bounds = new RectF(0, 0, 10, 10),
            Depth = 1,
            Kind = NodeKind.File,
            ColorGroup = 0,
            AreaFraction = 1f,
            HasChildren = false,
            ParentIndex = -1,
            LogicalSize = 1_000,
            PhysicalSize = 0,
        };

        Assert.Equal(0, TreemapRenderer.EffectiveDisplaySize(sparse));
        Assert.Equal("0 B", TreemapRenderer.FormatCellSize(sparse));
        Assert.Equal(1_000, TreemapRenderer.EffectiveDisplaySize(legacy));
        Assert.Null(legacy.LayoutWeight);
    }

    [Fact]
    public void RawPartsHelperUsesWeightWhenPresent()
    {
        Assert.Equal(0, TreemapRenderer.EffectiveDisplaySize(1_000, 0, 0));
        Assert.Equal(1_000, TreemapRenderer.EffectiveDisplaySize(1_000, 0, null));
        Assert.Equal(4096, TreemapRenderer.EffectiveDisplaySize(5, 4096, 4096));
    }

    [Fact]
    public void SparseOnlyTreeRendersItsZeroWeightRootWithoutThrowing()
    {
        TreemapNode sparse = TreemapNode.Create(2, "sparse.bin", NodeKind.File, 1_000_000, 0, null, 0, null, layoutWeight: 0);
        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, [sparse]);
        LayoutResult layout = SquarifyLayout.Compute(root, new RectF(0, 0, 400, 300));

        Assert.True(layout.TryGetIndex(1, out int rootIndex));
        Assert.Equal(0, layout.LayoutWeights[rootIndex]);

        using SKBitmap bitmap = new(400, 300);
        using SKCanvas canvas = new(bitmap);
        using TreemapRenderer renderer = new();
        renderer.NameResolver = _ => "root";

        Exception? thrown = Record.Exception(() => renderer.DrawLayout(canvas, layout, new RenderState()));
        Assert.Null(thrown);
        Assert.Equal("0 B", TreemapRenderer.FormatCellSize(layout.GetCell(rootIndex)));
    }

    [Fact]
    public void SettledLayoutWeightsReachTheDrawnFrame()
    {
        TreemapNode weighted = TreemapNode.Create(2, "weighted.bin", NodeKind.File, 1_000, 500, null, 0, null, layoutWeight: 300);
        TreemapNode real = TreemapNode.Create(3, "real.bin", NodeKind.File, 500, 500, null, 0);
        TreemapNode root = TreemapNode.Create(1, "root", NodeKind.Folder, 0, 0, null, 0, [weighted, real]);
        LayoutResult layout = SquarifyLayout.Compute(root, new RectF(0, 0, 400, 300));

        TreemapAnimator animator = new();
        animator.Snap(layout);

        foreach (TweenedCell cell in animator.CurrentFrame)
        {
            Assert.Equal(
                TreemapRenderer.EffectiveDisplaySize(cell),
                cell.LayoutWeight ?? SizeFormat.DisplaySize(cell.LogicalSize, cell.PhysicalSize));
            if (cell.NodeId == 2)
            {
                Assert.Equal(300L, TreemapRenderer.EffectiveDisplaySize(cell));
            }
        }
    }
}
