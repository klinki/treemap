using AppKit;
using CoreGraphics;
using Foundation;

namespace Treemap.Host.MacOS;

/// <summary>
/// One painted cell as assistive technology sees it. Folders are buttons that open the
/// folder; files and space blocks are text. The frame is resolved on demand, so it stays
/// right when the window moves.
/// </summary>
internal sealed class TreemapCellElement : NSAccessibilityElement
{
    private readonly TreemapView _view;
    private readonly RectF _bounds;
    private readonly bool _isFolder;

    public TreemapCellElement(TreemapView view, in TweenedCell cell, string label)
    {
        _view = view;
        _bounds = cell.Bounds;
        _isFolder = cell.HasChildren;
        NodeId = cell.NodeId;

        AccessibilityParent = view;
        AccessibilityRole = _isFolder ? NSAccessibilityRoles.ButtonRole : NSAccessibilityRoles.StaticTextRole;
        AccessibilityLabel = label;
        if (!_isFolder)
        {
            // Static text is read from its value rather than its label.
            AccessibilityValue = new NSString(label);
        }
    }

    public int NodeId { get; }

    public override CGRect AccessibilityFrame
    {
        get => _view.ContentToScreen(_bounds);
        set => base.AccessibilityFrame = value;
    }

    /// <summary>Opens the cell's context menu, which VoiceOver users cannot right-click for.</summary>
    public override bool AccessibilityPerformShowMenu() => _view.ShowContextMenu(NodeId, _bounds);

    public override bool AccessibilityPerformPress() => _isFolder && _view.OpenFolder(NodeId);
}
