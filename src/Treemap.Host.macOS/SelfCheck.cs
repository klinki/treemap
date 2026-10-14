using SkiaSharp;
using Treemap.Skia;

namespace Treemap.Host.MacOS;

/// <summary>
/// Headless fixture self-check for verifier automation: builds a small synthetic
/// tree, exercises layout, navigation and filtering through the same controller
/// and renderer the window uses, and writes one PNG. It is reached only via the
/// <c>--self-check</c> flag and never appears in product UI.
/// </summary>
internal static class SelfCheck
{
    public static int Run(string? outputPath)
    {
        try
        {
            return RunCore(outputPath);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"SELFCHECK FAIL: {exception}");
            return 1;
        }
    }

    private static int RunCore(string? outputPath)
    {
        TreemapNode root = FixtureRoot();
        var publisher = new SnapshotPublisher(root, "/selfcheck");
        publisher.Publish(root, "/selfcheck");

        var controller = new TreemapController(publisher, new LayoutOptions
        {
            MinCellSize = 2f,
            InnerPadding = 1.5f,
            MaxDepth = TreemapController.MinDetailDepth,
            ShowHeaders = true,
            ShowFreeSpace = true,
            ShowUnknownSpace = true,
        });
        controller.SetViewport(new RectF(0, 0, 800, 600));
        controller.Relayout(animate: false);

        int settledCells = controller.CurrentFrame.Count;
        Console.WriteLine($"SELFCHECK settled-cells={settledCells}");
        if (settledCells <= 0)
        {
            Console.Error.WriteLine("SELFCHECK FAIL: empty layout frame.");
            return 1;
        }

        // Same-source navigation the toolbar drives: drill into B, step back.
        if (!controller.FocusNode(3))
        {
            Console.Error.WriteLine("SELFCHECK FAIL: FocusNode(3) refused.");
            return 1;
        }

        controller.Relayout(animate: false);
        int focusedCells = controller.CurrentFrame.Count;
        Console.WriteLine($"SELFCHECK focused-cells={focusedCells} focus={controller.FocusRootNodeId}");
        if (!controller.GoBack() || controller.FocusRootNodeId != root.Id)
        {
            Console.Error.WriteLine("SELFCHECK FAIL: GoBack did not restore the root.");
            return 1;
        }

        controller.Relayout(animate: false);

        // Filename filtering the filter row drives: three *.txt files expected.
        if (!controller.ApplyFileFilter("*.txt"))
        {
            Console.Error.WriteLine("SELFCHECK FAIL: ApplyFileFilter reported no change.");
            return 1;
        }

        controller.Relayout(animate: false);
        long matches = controller.DisplayFileCount;
        Console.WriteLine($"SELFCHECK filter-matches={matches}");
        if (matches != 3)
        {
            Console.Error.WriteLine($"SELFCHECK FAIL: expected 3 matches, saw {matches}.");
            return 1;
        }

        controller.ApplyFileFilter(string.Empty);
        controller.Relayout(animate: false);

        // Render the settled map through the production renderer.
        string pngPath = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine("artifacts", "verification", "mac-selfcheck.png")
            : outputPath;
        string? directory = Path.GetDirectoryName(Path.GetFullPath(pngPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using (var bitmap = new SKBitmap(800, 600, SKColorType.Bgra8888, SKAlphaType.Premul))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x1E, 0x1E, 0x1E));
            TreemapCamera camera = controller.Camera;
            canvas.Translate(camera.Pan.X, camera.Pan.Y);
            canvas.Scale(camera.Zoom);

            using var renderer = new TreemapRenderer(TreemapPalette.Default)
            {
                NameResolver = id => publisher.Current.TryGetNode(id, out TreemapNode node)
                    ? node.Name
                    : id.ToString(),
            };
            var state = new RenderState
            {
                HighlightShadow = true,
                ShowLabels = true,
                MinFontSize = 6f,
                BaseFontSize = 12f,
                FontFamily = "Helvetica Neue",
            };
            renderer.Draw(canvas, controller.CurrentFrame, state);
            canvas.Flush();

            using SKImage image = SKImage.FromBitmap(bitmap)
                ?? throw new InvalidOperationException("Skia could not snapshot the self-check bitmap.");
            using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("Skia could not encode the self-check image.");
            using var stream = File.Open(pngPath, FileMode.Create, FileAccess.Write);
            encoded.SaveTo(stream);
        }

        long pngBytes = new FileInfo(pngPath).Length;
        Console.WriteLine($"SELFCHECK png={Path.GetFullPath(pngPath)} bytes={pngBytes}");
        if (pngBytes <= 0)
        {
            Console.Error.WriteLine("SELFCHECK FAIL: empty PNG.");
            return 1;
        }

        Console.WriteLine("SELFCHECK PASS");
        return 0;
    }

    private static TreemapNode FixtureRoot()
    {
        var a = TreemapNode.Create(2, "A", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(4, "a1.txt", NodeKind.File, 1000, 1000),
            TreemapNode.Create(5, "a2.bin", NodeKind.File, 2000, 2000),
        });
        var c = TreemapNode.Create(6, "C", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            TreemapNode.Create(8, "c1.txt", NodeKind.File, 4000, 4000),
        });
        var b = TreemapNode.Create(3, "B", NodeKind.Folder, 0, 0, null, 0, new TreemapNode[] { c });

        return TreemapNode.Create(1, "selfcheck", NodeKind.Folder, 0, 0, null, 0, new[]
        {
            a,
            b,
            TreemapNode.Create(7, "top.txt", NodeKind.File, 500, 500),
            TreemapNode.Create(1001, "Free space", NodeKind.FreeSpace, 10_000, 10_000),
            TreemapNode.Create(1002, "Unaccounted space", NodeKind.UnknownSpace, 500, 500),
        });
    }
}
