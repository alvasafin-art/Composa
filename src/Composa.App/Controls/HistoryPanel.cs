using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;

namespace Composa.App.Controls;

/// <summary>
/// The document's history, oldest first: every state it can go back or forward to, named after the step that led to
/// it. A click goes to a state; pressing and dragging along the list scrubs through the states with the canvas
/// following, as a slider field is dragged. The states Redo would bring back are dimmed until an edit drops them, and
/// the state in the file carries a disk. The list never takes the keyboard: Ctrl+Z and Ctrl+Shift+Z step through it,
/// and the canvas keeps its arrow keys.
/// </summary>
public sealed class HistoryPanel : UserControl
{
    public const double RowHeight = 24;

    private EditorSession? session;
    private readonly StackPanel rows = new() { Background = Brushes.Transparent };
    private readonly ScrollViewer scroll;
    private readonly TextBlock dropped = new() { Text = Locale.T("Older steps are no longer kept"), Foreground = Palette.Secondary, FontSize = 12, Margin = new Thickness(14, 0, 14, 6), IsVisible = false };
    private readonly record struct RowState(History.Step Step, bool First, bool Current, bool Ahead, bool Saved);
    private Control? scrollTarget;
    private bool scrollPosted;
    private bool scrubbing;
    private (EditorSession Owner, int Revision, long Target)? pending;
    private bool pendingPosted;

    /// <summary>A click or scrub asks for a state by its index in <see cref="History.Steps"/>; the window decides whether now is a time to move.</summary>
    public event Action<int>? GoToRequested;

    public HistoryPanel()
    {
        scroll = new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var panel = new DockPanel();
        DockPanel.SetDock(dropped, Dock.Top);
        panel.Children.Add(dropped);
        panel.Children.Add(scroll);
        Content = panel;

        // The pointer is captured by the list itself, which outlives the rows it rebuilds as the states change under a scrub.
        rows.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(rows).Properties.IsLeftButtonPressed || IndexAt(e.GetPosition(rows).Y) is not { } index) return;
            scrubbing = true;
            e.Pointer.Capture(rows);
            Request(index);
            e.Handled = true;
        };
        rows.PointerMoved += (_, e) =>
        {
            if (scrubbing && IndexAt(e.GetPosition(rows).Y) is { } index) Request(index);
        };
        rows.PointerReleased += (_, e) =>
        {
            if (!scrubbing) return;
            scrubbing = false;
            e.Pointer.Capture(null);
        };
        rows.PointerCaptureLost += (_, _) => scrubbing = false;
    }

    public EditorSession? Session
    {
        get => session;
        set
        {
            if (session == value) return;
            if (session != null) session.HistoryChanged -= Rebuild;
            rows.Children.Clear();
            scrollTarget = null;
            pending = null;
            session = value;
            if (session != null) session.HistoryChanged += Rebuild;
            Rebuild();
        }
    }

    /// <summary>The row under a point of the list, the first or last one beyond its ends, so a scrub past them stops at the ends.</summary>
    private int? IndexAt(double y)
    {
        if (rows.Children.Count == 0) return null;
        return Math.Clamp((int)Math.Floor(y / RowHeight), 0, rows.Children.Count - 1);
    }

    /// <summary>
    /// Asks for a state once the input and the frame in hand are dealt with, so a fast scrub over a large document
    /// moves once per frame to where the pointer is by then, instead of through every row it crossed.
    /// </summary>
    private void Request(int index)
    {
        if (session == null || index >= rows.Children.Count) return;
        pending = (session, session.Revision, ((HistoryRow)rows.Children[index]).State.Step.Id);
        if (pendingPosted) return;
        pendingPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            pendingPosted = false;
            if (pending is not { } request) return;
            pending = null;
            if (session != request.Owner || session.Revision != request.Revision) return;
            var steps = session.History.Steps;
            for (var i = 0; i < steps.Count; i++)
                if (steps[i].Id == request.Target && i != session.History.CurrentIndex)
                {
                    GoToRequested?.Invoke(i);
                    break;
                }
        }, DispatcherPriority.Background);
    }

    private void Rebuild()
    {
        dropped.IsVisible = session?.History.EarlierStepsDropped == true;
        if (session == null) return;
        var steps = session.History.Steps;
        var current = session.History.CurrentIndex;
        // When the oldest step expires, its successor becomes the base. Keep the surviving
        // rows attached so a brush stroke at the history limit does not recreate the list.
        var first = 0;
        while (first < rows.Children.Count && ((HistoryRow)rows.Children[first]).State.Step.Id < steps[0].Id) first++;
        if (first > 0) rows.Children.RemoveRange(0, first);
        if (rows.Children.Count > steps.Count) rows.Children.RemoveRange(steps.Count, rows.Children.Count - steps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            var state = new RowState(steps[i], i == 0, i == current, i > current, session.IsSavedState(steps[i].Id));
            if (i == rows.Children.Count) rows.Children.Add(new HistoryRow(state));
            else if (rows.Children[i] is HistoryRow row && row.State.Step.Id == state.Step.Id) row.Update(state);
            else rows.Children[i] = new HistoryRow(state);
        }
        scrollTarget = rows.Children[current];
        if (scrollPosted) return;
        scrollPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            scrollPosted = false;
            if (scrollTarget?.TranslatePoint(default, rows) is not { } point) return;
            // Scroll only the history list. A new history entry must not move the enclosing dock.
            var offset = scroll.Offset.Y;
            if (point.Y < offset) scroll.Offset = new Vector(0, point.Y);
            else if (point.Y + RowHeight > offset + scroll.Viewport.Height)
                scroll.Offset = new Vector(0, point.Y + RowHeight - scroll.Viewport.Height);
        }, DispatcherPriority.Loaded);
    }

    private sealed class HistoryRow : Border
    {
        private static readonly Cursor Hand = new(StandardCursorType.Hand);
        private readonly TextBlock name = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, FontSize = 13
        };
        private readonly Grid grid = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        private Border? savedMark;
        internal RowState State { get; private set; }

        public HistoryRow(RowState state)
        {
            Height = RowHeight;
            Margin = new Thickness(6, 0);
            CornerRadius = Palette.FieldRadius;
            Padding = Palette.CompactCapsulePadding;
            Cursor = Hand;
            Child = grid;
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);
            Update(state);
            PointerEntered += (_, _) => UpdateBackground();
            PointerExited += (_, _) => UpdateBackground();
        }

        internal void Update(RowState next)
        {
            if (State == next) return;
            var firstUpdate = Tag == null;
            if (firstUpdate || State.Step != next.Step)
            {
                Tag = next.Step;
                name.Text = Locale.T(next.Step.Name);
                ToolTip.SetTip(name, name.Text);
            }
            if (firstUpdate || State.Current != next.Current)
                name.FontWeight = next.Current ? FontWeight.SemiBold : FontWeight.Normal;
            if (firstUpdate || State.Ahead != next.Ahead || State.Current != next.Current)
            {
                name.Foreground = next.Ahead ? Palette.Weak : next.Current ? Palette.Foreground : Palette.Subheading;
                name.FontStyle = next.Ahead ? FontStyle.Italic : FontStyle.Normal;
            }
            if (firstUpdate || State.First != next.First || State.Ahead != next.Ahead || State.Step.Name != next.Step.Name)
            {
                var icon = Icons.Create(next.First ? Icons.Document : IconFor(next.Step.Name), 14, next.Ahead ? Palette.Weak : Palette.Secondary);
                if (firstUpdate) grid.Children.Insert(0, icon);
                else grid.Children[0] = icon;
            }
            if (next.Saved != State.Saved)
            {
                if (next.Saved)
                {
                    // The icon ignores the pointer, so the tip belongs to its outer box.
                    savedMark ??= new Border { Background = Brushes.Transparent, Child = Icons.Create(Icons.Disk, 12, Palette.Secondary), Margin = new Thickness(6, 0, 0, 0) };
                    Locale.Tip(savedMark, "This is the state in the file");
                    Grid.SetColumn(savedMark, 2);
                    grid.Children.Add(savedMark);
                }
                else if (savedMark != null) grid.Children.Remove(savedMark);
            }
            State = next;
            UpdateBackground();
        }

        private void UpdateBackground() => Background = State.Current ? Palette.Selected : IsPointerOver ? Palette.Hover : Brushes.Transparent;
    }

    private static readonly HashSet<string> AdjustmentNames = Enum.GetValues<AdjustmentKind>().Select(k => Adjustment.Create(k).DisplayName).Append("Auto Levels").ToHashSet();
    private static readonly HashSet<string> FilterNames = Enum.GetValues<FilterKind>().Select(FilterSettings.DisplayName).ToHashSet();
    private static readonly string[] EffectNames = Enum.GetValues<LayerEffectKind>().Select(LayerEffects.DisplayName).ToArray();

    /// <summary>
    /// The icon for a step, from its name. The names are the ones the Edit menu shows after Undo, so they already say
    /// what kind of step each is; a name nothing here knows is a layer step.
    /// </summary>
    public static Icons.Icon IconFor(string name) => name switch
    {
        "Auto Layout" or "Change Auto Layout" or "Change Layout Gap" or "Change Layout Size" or "Reorder Layout" or "Disable Auto Layout" => Icons.LayoutRows,
        "Replace Layout Image" => Icons.Image,
        "Insert Library Element" => Icons.Folder,
        "Save Layer Style" or "Apply Layer Style" or "Edit Shared Style" or "Reset Style Override" or "Unlink Layer Style" or "Delete Layer Style" => Icons.Effects,
        "Brush" or "Brush Strokes" => Icons.Brush,
        "Paint Bucket" => Icons.Bucket,
        "Shape Color" or "Shape Properties" => Icons.Shape,
        "Eraser" => Icons.Eraser,
        "Clone Stamp" => Icons.Stamp,
        "Healing Brush" => Icons.HealingBrush,
        "Patch" => Icons.Patch,
        "Spot Healing Brush" or "Content-Aware Fill" or "New Retouch Layer" => Icons.Heal,
        "Combine Shapes" or "Vector Mask" or "Delete Vector Mask" or "New Path" or "Edit Path" or "Edit Text Curve" => Icons.Line,
        "Add Smart Filter" or "Change Smart Filter" or "Delete Smart Filter" or "Smart Filter Blending" or "Reorder Smart Filters" or "Reorder Layer Effects" => Icons.Effects,
        "Liquify" or "Change Viewpoint" => Icons.Liquify,
        "Blur" or "Fill" => Icons.Drop,
        "Smudge" => Icons.Smudge,
        "Dodge" => Icons.Dodge,
        "Burn" => Icons.Burn,
        "Gradient" => Icons.Gradient,
        "Rectangle" => Icons.Rectangle,
        "Rounded Rectangle" => Icons.RoundedRectangle,
        "Ellipse" => Icons.Ellipse,
        "Line" => Icons.Line,
        "Rectangular Marquee" => Icons.Marquee,
        "Elliptical Marquee" => Icons.MarqueeEllipse,
        "Lasso" => Icons.Lasso,
        "Magic Wand" => Icons.Wand,
        "Selection Brush" => Icons.SelectionBrush,
        "Assistant edit" or "Run Script" => Icons.Effects,
        "Blending Options" => Icons.Layers,
        "8 Bits/Channel" or "16 Bits/Channel" => Icons.Adjust,
        "Assign Color Profile" or "Convert Color Profile" => Icons.Adjust,
        "Color mode" => Icons.Adjust,
        "Layout Grid" => Icons.LayoutSquares,
        "Object Selection" or "Select Subject" => Icons.ObjectSelect,
        "Select and Mask" => Icons.Mask,
        "Move Selection Pixels" or "Duplicate Selection" => Icons.Move,
        "Deselect" => Icons.Packed("deselect"),
        "Color Range" => Icons.Marquee,
        "Crop" or "Trim" or "Canvas Size" or "Image Size" or "Reveal All" => Icons.Crop,
        "Duplicate and Move" or "Move" or "Nudge" or "Scale" or "Rotate" or "Distort" or "Transform" or "Warp" or "Align Objects" or "Distribute Horizontal Gaps" or "Distribute Vertical Gaps" => Icons.Move,
        _ when name.StartsWith("Select", StringComparison.Ordinal) || name.EndsWith("Selection", StringComparison.Ordinal) => Icons.Marquee,
        _ when name.Contains("Text", StringComparison.Ordinal) => Icons.Text,
        _ when name.Contains("Guide", StringComparison.Ordinal) => Icons.Ruler,
        _ when name.Contains("Mask", StringComparison.Ordinal) => Icons.Mask,
        _ when name.StartsWith("Rotate Canvas", StringComparison.Ordinal) || name.StartsWith("Flip Canvas", StringComparison.Ordinal) => Icons.Crop,
        _ when name.StartsWith("Rotate Layer", StringComparison.Ordinal) || name.StartsWith("Flip Layer", StringComparison.Ordinal) => Icons.Move,
        // Blurs and noise are adjustment layers too, but as a step of their own name they are always the filter: a new
        // adjustment layer is "New Adjustment Layer".
        _ when FilterNames.Contains(name) || EffectNames.Any(effect => name.EndsWith(effect, StringComparison.Ordinal)) => Icons.Effects,
        _ when name.Contains("Adjustment", StringComparison.Ordinal) || AdjustmentNames.Contains(name) => Icons.Adjust,
        _ when name.Contains("Channel", StringComparison.Ordinal) => Icons.Mask,
        _ => Icons.Layers
    };
}
