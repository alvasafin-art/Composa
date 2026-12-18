using Avalonia;
using TopLevel = Avalonia.Controls.TopLevel;
using Avalonia.Input;
using Composa.Editing;
using Composa.Model;
using Composa.Painting;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private enum Drag { None, Pan, Marquee, MoveSelection, MovePixels, Lasso, SelectionBrush, Crop, Stroke, Gradient, Shape, Transform, Eyedropper, ZoomScrub, TextBox, TextSelect, TextResize, TextPathStart, Guide, AiRectangle, PromptRegion, Patch, PenNode, PenLasso, PenErase, WarpNode, SmartMockup, SceneDepth, SceneCamera, Harmonize, SceneModel, ShapeParameter, Shadow, LayoutGap, LayoutReorder, Filter, Artboard, ArtboardCopy, ArtboardMove, ArtboardResize }
    private bool brushPreparationRequested;
    public event Action<Point>? PaintShapeRequested;
    public Func<bool>? AiToolsAvailable { get; set; }
    public event Action<Composa.AI.AiTaskKind>? AiSelectionCompleted;
    public event Action<SKRectI, SelectionMode>? AiObjectSelectionRequested;
    public event Action<int, int, SelectionMode>? ObjectSelectionPointRequested;
    public Func<bool>? ObjectSelectionAvailable { get; set; }

    private Drag drag;
    private MouseButton dragButton;
    private bool recapture;

    /// <summary>True while the pointer is dragging out an edit; commands wait until it finishes.</summary>
    public bool IsDragging => drag is not (Drag.None or Drag.Pan) && !(drag == Drag.Lasso && session?.LassoKind == LassoKind.Polygonal);
    private Point pressScreen, cursorScreen;
    private SKPoint pressDocument, currentDocument;
    private bool cursorInside;
    private SelectionMode dragMode;
    private KeyModifiers dragModifiers;
    /// <summary>Shift was let go during a marquee drag, so pressing it again squares the marquee (see <see cref="ConstrainsMarquee"/>).</summary>
    private bool shiftReleased;
    /// <summary>A Ctrl-drag with another tool is moving layers: Photoshop's temporary Move tool.</summary>
    private bool temporaryMove;
    private bool libraryCopyOver;
    internal Func<EditorSession, Point, bool>? IsLibraryCopyTarget { get; set; }
    internal event Action<bool>? LibraryCopyCueChanged;
    internal event Action<EditorSession>? LibraryCopyRequested;
    /// <summary>Ctrl is held over the canvas with another tool, so the cursor promises a move.</summary>
    private bool controlHover;
    private Guid? moveGroupScope;
    private Guid? moveHover;
    private Guid? pendingAlignmentAnchor;
    private bool pendingMoveDoubleClick;
    private Point pressTopLevel;
    private bool altHover;
    private bool useEyedropperCursor;
    private readonly List<SKPoint> polygon = [];
    private SKRect? cropRect;
    private bool cropFramePristine;
    private SKRect cropStart;
    private TransformHandle handle;
    private int distortCorner = -1;
    private bool distortEdge;
    private bool IsResizeDrag => UpdatesTransformModifiers && distortCorner < 0 && !distortEdge;
    private bool UpdatesTransformModifiers => drag == Drag.Transform &&
        handle is not (TransformHandle.None or TransformHandle.Move or TransformHandle.Rotate);
    private bool spaceDown;
    private bool previewPan;
    internal bool PreviewPan
    {
        get => previewPan;
        set { previewPan = value; UpdateCursor(); }
    }
    private double scrubZoom;
    private readonly List<(SKPoint From, SKPoint To)> guides = [];
    /// <summary>Where a marquee or shape starts and where its corner is now, after snapping; the press and pointer positions otherwise.</summary>
    private SKPoint snapFrom, snapTo;
    /// <summary>How far a selection outline being dragged has moved, after Shift's axis lock and snapping, and the outline's bounds when the drag began.</summary>
    private SKPointI selectionOffset;
    private SKRect selectionBox;
    private Layer? gradientLayer;
    private SKBitmap? gradientOriginal;
    private int gradientRevision;
    private SKPoint gradientFrom, gradientTo;
    private bool gradientPending, gradientMovesStart;
    private bool drawingGradientLayer, gradientLayerEdit, gradientLayerFailed;

    /// <summary>The gradient is still open only while the session's edit is; any other command will have committed it.</summary>
    private bool HasPendingGradient => gradientPending && session is { IsInteracting: true } && session.Revision == gradientRevision &&
        gradientLayer != null && gradientOriginal != null;

    // The adjustable mask/channel pixels are already in the document. Give them their own
    // history id before saving, so a later undo cannot look identical to the saved state.
    internal void CommitGradientForSave(EditorSession target)
    {
        if (session == target && !IsDragging && HasPendingGradient) SettleGradient(keep: true);
    }

    private void SettleGradient(bool keep)
    {
        if (HasPendingGradient) { if (keep) session!.Commit(); else session!.Cancel(); }
        if (gradientLayerEdit && session is { IsInteracting: true } target)
        {
            if (keep) { target.Commit(); target.NotifyLayersChanged(); }
            else target.Cancel();
        }
        gradientPending = false;
        gradientOriginal = null;
        gradientLayer = null;
        drawingGradientLayer = gradientLayerEdit = gradientLayerFailed = false;
        InvalidateCanvas();
    }

    private (SKPoint From, SKPoint To)? ActiveGradientEndpoints()
    {
        if (session is not { Tool: Tool.Gradient, IsEditingMask: false, IsEditingComponent: false } target ||
            target.ActiveLayer is not { PlacedGradient.Endpoints: { } endpoints, Pixels: { } pixels } layer ||
            target.PixelsLocked(layer)) return null;
        var (from, to) = endpoints.InPixels(pixels.Width, pixels.Height);
        return (layer.Matrix.MapPoint(from), layer.Matrix.MapPoint(to));
    }

    public bool HasCrop => CropRect != null;
    public SKRect? CropRect => artboardDrawing || drag == Drag.Artboard ? null : cropRect;

    internal void PreviewExpansion(SKRectI frame)
    {
        if (session?.Tool != Tool.Crop || frame.IsEmpty) return;
        cropRect = new SKRect(frame.Left, frame.Top, frame.Right, frame.Bottom);
        cropFramePristine = false;
        InvalidateCanvas();
        ToolStateChanged?.Invoke();
    }

    public void ResetCropToCanvas()
    {
        if (session?.Tool != Tool.Crop) return;
        cropRect = SKRect.Create(0, 0, session.Document.Width, session.Document.Height);
        cropFramePristine = true;
        Fit();
        ToolStateChanged?.Invoke();
    }

    private bool IsBrushTool => session?.Tool is Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.HealingBrush or Tool.CloneStamp or Tool.Smear or Tool.SelectionBrush or Tool.RemoveObject;

    public void ToolChanged()
    {
        transformSelection = null;
        if (session?.Tool != Tool.PromptRegion) activePromptRegion = null;
        if (session?.Tool != Tool.Pen)
        {
            FinishPen();
            PenMode = PenEditMode.Draw;
        }
        CancelInteraction();
        if (session?.Tool != Tool.Crop) { cropRect = null; cropFramePristine = false; }
        // With a selection, the crop starts at its bounds, as Photoshop's does: C, then Enter, crops to it.
        else if (cropRect == null && session.Selection is { } selection && SelectionMask.Bounds(selection) is { IsEmpty: false } bounds)
            cropRect = ConstrainCrop(new SKRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
        else if (cropRect == null && session != null)
        { cropRect = ConstrainCrop(SKRect.Create(0, 0, session.Document.Width, session.Document.Height)); cropFramePristine = true; }
        UpdateCursor();
        InvalidateCanvas();
    }

    /// <summary>The crop bar's ratio changed: the box, when there is one, is reshaped around its center to match.</summary>
    public void ChangeCropRatio()
    {
        if (cropRect is { } crop) cropRect = ConstrainCrop(cropFramePristine && session != null
            ? SKRect.Create(0, 0, session.Document.Width, session.Document.Height) : crop);
        InvalidateCanvas();
        ToolStateChanged?.Invoke();
    }

    /// <summary>Reshapes a box to the chosen ratio about its center, kept to the width or height that still fits the canvas.</summary>
    private SKRect ConstrainCrop(SKRect box)
    {
        if (session?.CropAspect is not { } aspect || box.Width < 1 || box.Height < 1) return box;
        var width = box.Width;
        var height = (float)(width / aspect);
        if (height > session.Document.Height) { height = session.Document.Height; width = (float)(height * aspect); }
        if (width > session.Document.Width) { width = session.Document.Width; height = (float)(width / aspect); }
        var shaped = SKRect.Create(box.MidX - width / 2, box.MidY - height / 2, width, height);
        // Slid back inside the canvas when the reshaping pushed it out.
        var dx = Math.Max(0, -shaped.Left) - Math.Max(0, shaped.Right - session.Document.Width);
        var dy = Math.Max(0, -shaped.Top) - Math.Max(0, shaped.Bottom - session.Document.Height);
        shaped.Offset(dx, dy);
        return shaped;
    }

    public void CancelInteraction()
    {
        bool restoreCrop = session?.Tool == Tool.Crop && (artboardDrawing || drag == Drag.Artboard);
        artboardDrawing = false;
        ClearArtboardCopy();
        ClearArtboardMove();
        ClearArtboardResize();
        ShowLibraryCopyCue(false);
        CloseLayoutGapEditor();
        dragUpdateQueued = false;
        lastMoveHover = null;
        if (session == null) { drag = Drag.None; return; }
        switch (drag)
        {
            case Drag.PromptRegion: break; // Geometry follows currentDocument; commit once on release.
            case Drag.LayoutGap or Drag.LayoutReorder: EndLayoutGesture(keep: false); break;
            case Drag.Shadow: EndShadow(keep: false); break;
            case Drag.ShapeParameter: session.Cancel(); adjustingShape = null; break;
            case Drag.WarpNode: EndWarpPoint(keep: false); break;
            case Drag.SmartMockup: EndMockupPointer(keep: false); break;
            case Drag.SceneDepth: EndDepthPointer(keep: false); break;
            case Drag.Filter: EndFilterPointer?.Invoke(false); break;
            case Drag.SceneCamera: EndCameraPointer(keep: false); break;
            case Drag.Harmonize: EndHarmonizePointer(keep: false); break;
            case Drag.SceneModel: EndModelPointer(keep: false); break;
            case Drag.TextPathStart: session.TextEdit?.EndPathStartDrag(keep: false); break;
            case Drag.Stroke: session.CancelStroke(); break;
            case Drag.Patch: session.CancelPreview(); break;
            case Drag.PenNode: if (!penDraftDrag) session.Cancel(); penLayer = null; penOriginal = null; penCornerDrag = null; penDraft.Clear(); break;
            case Drag.PenErase: EndPenErase(keep: false); break;
            case Drag.SelectionBrush: drag = Drag.None; session.CancelSelectionBrush(); break;
            case Drag.Transform: session.CancelTransform(); break;
            case Drag.MovePixels: session.EndMovePixels(keep: false); break;
            case Drag.Gradient: gradientPending = true; SettleGradient(keep: false); break;
        }
        if (drag != Drag.Gradient) SettleGradient(keep: true);
        // Text being typed stays open: only Escape, Ctrl+Enter or another action ends it.
        drag = Drag.None;
        temporaryMove = false;
        polygon.Clear();
        guides.Clear();
        InvalidateCanvas();
        if (restoreCrop) ToolStateChanged?.Invoke();
    }

    private void UpdateCursor()
    {
        var type = StandardCursorType.Arrow;
        useEyedropperCursor = false;
        if (session != null)
        {
            if (spaceDown || drag == Drag.Pan || FilterWorkspaceActive && previewPan && !filterPicker) type = StandardCursorType.Hand;
            else if (artboardDrawing || drag == Drag.Artboard) type = StandardCursorType.Cross;
            else if (drag is Drag.ArtboardCopy or Drag.ArtboardMove) type = StandardCursorType.SizeAll;
            else if (drag == Drag.ArtboardResize && artboardResize is { } resize) type = TransformCursor(resize.Handle);
            else if (session.Tool == Tool.Artboard)
                type = !altHover && HitArtboardEdge(cursorScreen) is { } edge ? TransformCursor(edge.Handle)
                    : PickArtboard(cursorScreen, true, out _, true) != null ? StandardCursorType.SizeAll : StandardCursorType.Cross;
            else if (filterPicker)
            { useEyedropperCursor = true; type = StandardCursorType.Cross; }
            else if (sceneModelDraft != null || geometryHarmonize != null || cameraPose != null || depthDraft != null || mockup != null || session.WarpEdit != null) type = StandardCursorType.Cross;
            else if (!controlHover && HitShapeFrame(cursorScreen) is var shapeHandle &&
                shapeHandle is not (TransformHandle.None or TransformHandle.Move)) type = TransformCursor(shapeHandle);
            else if (temporaryMove || (controlHover && drag == Drag.None && session.Tool != Tool.Pen && !CanTransformShape()))
                type = StandardCursorType.SizeAll;
            else if (session.ColorRange != null) type = StandardCursorType.Cross; // Every click picks a color while the panel is open.
            else if (session.Tool == Tool.Eyedropper || session.Tool == Tool.Brush && (drag == Drag.Eyedropper || drag == Drag.None && altHover))
            { useEyedropperCursor = true; type = StandardCursorType.Cross; }
            else if (session.ActiveArtboard != null && IsBrushTool && brushOutsideArtboard) type = StandardCursorType.No;
            else type = session.Tool switch
            {
                Tool.Hand => StandardCursorType.Hand,
                Tool.PromptRegion => PromptRegionCursor(),
                Tool.Marquee or Tool.Lasso or Tool.Wand or Tool.Crop or Tool.Gradient or Tool.Shape or Tool.Bucket or Tool.Pen or Tool.Patch => StandardCursorType.Cross,
                Tool.Text or Tool.TextOnPath or Tool.VerticalText => StandardCursorType.Ibeam,
                Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.HealingBrush or Tool.CloneStamp or Tool.Smear or Tool.SelectionBrush or Tool.RemoveObject => StandardCursorType.None,
                Tool.Zoom => StandardCursorType.Cross,
                _ => StandardCursorType.Arrow
            };
        }
        canvasCursorType = type;
        ApplyCanvasCursor(updateStandard: true);
    }

    private bool filterPicker;
    internal void SetFilterPicker(bool active)
    {
        filterPicker = active;
        UpdateCursor();
    }

    private static SelectionMode ModeFor(KeyModifiers modifiers)
    {
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        var alt = modifiers.HasFlag(KeyModifiers.Alt);
        return shift && alt ? SelectionMode.Intersect : shift ? SelectionMode.Add : alt ? SelectionMode.Subtract : SelectionMode.Replace;
    }

    private bool InsideSelection(SKPoint p)
    {
        var selection = session?.Selection;
        int x = (int)p.X, y = (int)p.Y;
        return selection != null && x >= 0 && y >= 0 && x < selection.Width && y < selection.Height && selection.GetPixel(x, y).Alpha >= 128;
    }

    // ---- Pointer ------------------------------------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        lastMoveHover = null;
        base.OnPointerPressed(e);
        // A context click must not capture the pointer or take focus from a text edit.
        // Space+button is still the existing pan gesture.
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed && !point.Properties.IsLeftButtonPressed &&
            !point.Properties.IsMiddleButtonPressed && !spaceDown)
            return;
        Focus();
        if (session == null || drag != Drag.None && !(drag == Drag.Lasso && session.LassoKind == LassoKind.Polygonal)) return;
        if (!FilterWorkspaceActive && sceneModelDraft == null && geometryHarmonize == null && cameraPose == null && depthDraft == null && session.Tool == Tool.RemoveObject && AiToolsAvailable?.Invoke() != true)
        { Problem?.Invoke(Locale.T("Check the Remove Object connection in AI Settings and wait for the current operation to finish.")); return; }
        if (!FilterWorkspaceActive && sceneModelDraft == null && geometryHarmonize == null && cameraPose == null && depthDraft == null && session.Tool == Tool.Wand && session.WandMode == WandMode.Object
            && ObjectSelectionAvailable?.Invoke() == false)
        { Problem?.Invoke(Locale.T("Wait for selection to finish or check the Object Selection connection in AI Settings.")); return; }
        brushCursorPointer = e.Pointer.Type;
        pressScreen = cursorScreen = point.Position;
        pressTopLevel = e.GetPosition(TopLevel.GetTopLevel(this));
        pendingMoveDoubleClick = false;
        pressDocument = currentDocument = ToDocument(point.Position);
        dragButton = point.Properties.IsMiddleButtonPressed ? MouseButton.Middle : point.Properties.IsRightButtonPressed ? MouseButton.Right : MouseButton.Left;
        dragModifiers = e.KeyModifiers;
        e.Pointer.Capture(this);

        if (point.Properties.IsMiddleButtonPressed || spaceDown ||
            FilterWorkspaceActive && previewPan && !filterPicker && point.Properties.IsLeftButtonPressed || (!FilterWorkspaceActive && sceneModelDraft == null && geometryHarmonize == null && cameraPose == null && depthDraft == null && session.Tool == Tool.Hand && point.Properties.IsLeftButtonPressed))
        {
            drag = Drag.Pan;
            UpdateCursor();
            return;
        }
        if (FilterWorkspaceActive)
        {
            FilterPointerAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            if (point.Properties.IsLeftButtonPressed && StartFilterPointer?.Invoke(pressDocument) == true) drag = Drag.Filter;
            else e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (sceneModelDraft != null) { BeginModelPointer(); e.Handled = true; return; }
        if (geometryHarmonize != null) { BeginHarmonizePointer(); e.Handled = true; return; }
        if (cameraPose != null) { BeginCameraPointer(); e.Handled = true; return; }
        if (depthDraft != null) { BeginDepthPointer(); e.Handled = true; return; }
        if (mockup != null) { BeginMockupPointer(e.KeyModifiers.HasFlag(KeyModifiers.Control)); e.Handled = true; return; }
        if (session.WarpEdit != null) { BeginWarpPoint(point.Position); e.Handled = true; return; }
        if (e.KeyModifiers == KeyModifiers.None && BeginShadow(point.Position)) { e.Handled = true; return; }
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        // While Select > Color Range is open every click picks a color, whatever the tool: Shift adds it, Alt takes it away.
        if (session.ColorRange != null)
        {
            session.SampleColorRange((int)Math.Floor(pressDocument.X), (int)Math.Floor(pressDocument.Y), alt ? ColorRangeSample.Remove : shift ? ColorRangeSample.Add : null);
            e.Pointer.Capture(null);
            return;
        }

        snapFrom = snapTo = pressDocument;
        selectionOffset = SKPointI.Empty;
        // A press on a ruler drags a new guide out of it; with the Move tool a press on a guide moves it.
        if (BeginGuideDrag(point.Position)) { InvalidateCanvas(); return; }
        if (OverRuler(point.Position)) return;
        if (session.Tool == Tool.Artboard && !artboardDrawing && HitArtboardEdge(point.Position) is { } edge)
        {
            if (alt) BeginArtboardCopy(edge.Board, e.Pointer);
            else BeginArtboardResize(edge.Board, edge.Handle, e.Pointer);
            e.Handled = true;
            return;
        }
        if (session.Tool == Tool.Artboard && !artboardDrawing &&
            PickArtboard(point.Position, true, out _, includeActive: true) is { } picked)
        {
            if (alt && session.ActiveArtboard != null) BeginArtboardCopy(picked, e.Pointer);
            else BeginArtboardMove(picked, e.Pointer);
            e.Handled = true;
            return;
        }
        if (artboardDrawing || session.Tool == Tool.Artboard)
        {
            if (CanCreateArtboard?.Invoke() == false)
            {
                Problem?.Invoke(Locale.T("Create artboards in the parent document."));
                e.Pointer.Capture(null);
                e.Handled = true;
                return;
            }
            drag = Drag.Artboard;
            artboardDrawing = false;
            e.Handled = true;
            InvalidateCanvas();
            return;
        }
        var placesObject = session.Tool is Tool.Shape or Tool.Text or Tool.VerticalText or Tool.Pen;
        if (session.ActiveArtboard is { } activeBoard &&
            PickArtboard(point.Position, session.Tool == Tool.Move || placesObject, out var title,
                includeActive: !activeBoard.IsPasteboard && EmptyArtboard(activeBoard)) is { } board)
        {
            // An empty board has no layers to pick with Move. Let its surface act like the title.
            var movePage = title || !placesObject && EmptyArtboard(board);
            if (movePage && alt)
            {
                BeginArtboardCopy(board, e.Pointer);
                e.Handled = true;
                return;
            }
            if (movePage)
            {
                BeginArtboardMove(board, e.Pointer);
                e.Handled = true;
                return;
            }
            session.SelectArtboard(board.Id);
            pressDocument = currentDocument = ToDocument(point.Position);
            snapFrom = snapTo = pressDocument;
        }

        else if (session.ActiveArtboard is { } surface && session.Tool is Tool.Move or Tool.Text or Tool.VerticalText &&
            (surface.IsPasteboard || !session.Document.Bounds.Contains((int)Math.Floor(pressDocument.X), (int)Math.Floor(pressDocument.Y))))
        {
            foreach (var outside in session.Pasteboards.Reverse())
            {
                var local = new SKPoint(pressDocument.X + surface.X - outside.X, pressDocument.Y + surface.Y - outside.Y);
                var hit = PickLayer(outside.Contents.Layers, local, (float)zoom, control, [], null, 0);
                if (hit == null) continue;
                if (surface.Id != outside.Id && session.SelectArtboard(outside.Id))
                {
                    session.SelectLayer(hit.Id);
                    pressDocument = currentDocument = ToDocument(point.Position);
                    snapFrom = snapTo = pressDocument;
                }
                break;
            }
        }

        // Ctrl-drag moves the current layers whatever tool is chosen, as Photoshop's temporary Move tool does. Two
        // Ctrl presses already mean something and keep it: the Marquee's Ctrl-drag inside a selection moves its
        // pixels, and Ctrl on a crop frame's handles adjusts the crop without snapping.
        var movingPixels = session.Tool == Tool.Marquee && session.CanMovePixels && InsideSelection(pressDocument);
        var adjustingCrop = session.Tool == Tool.Crop && cropRect is { } cropFrame && HitFrame(Corners(cropFrame), point.Position, allowRotate: false) != TransformHandle.None;
        var shapeHandle = HitShapeFrame(point.Position);
        var onShapeHandle = shapeHandle is not (TransformHandle.None or TransformHandle.Move);
        if (control && CanTransformShape() && TryEditSelectedPath(alt, insert: false, clicks: 1, nodesOnly: true))
        {
            InvalidateCanvas();
            return;
        }
        if (control && session.Tool is not (Tool.Move or Tool.Pen) && !movingPixels && !adjustingCrop && !onShapeHandle)
            BeginTemporaryMove();
        else switch (session.Tool)
        {
            case Tool.Move:
                // A double-click on live text opens it for typing, without switching to the Type tool first.
                pendingMoveDoubleClick = e.ClickCount >= 2 && !shift;
                var moveHandle = ShowTransformControls && CurrentFrame() is { } moveFrame
                    ? HitFrame(moveFrame, pressScreen, allowRotate: true) : TransformHandle.None;
                if (!control && (moveHandle is TransformHandle.None or TransformHandle.Move) && BeginShapeParameter(point.Position, alt)) break;
                if (!control && !shift && !alt && BeginLayoutGesture(point.Position, moveHandle is TransformHandle.None or TransformHandle.Move)) break;
                if ((transformSelection == null || moveHandle == TransformHandle.None) && session.CanMovePixels && InsideSelection(pressDocument) && session.BeginMovePixels(duplicate: alt)) drag = Drag.MovePixels;
                else BeginMove(control, e.ClickCount, moveHandle);
                break;
            case Tool.PromptRegion:
                BeginRegionDrag(point.Position, e.ClickCount);
                UpdateCursor();
                break;
            case Tool.Marquee:
                dragMode = ModeFor(e.KeyModifiers & ~KeyModifiers.Control);
                // Adding to no selection is replacing, so a Shift held from the start squares the marquee instead of choosing a mode.
                if (session.Selection == null && dragMode == SelectionMode.Add) dragMode = SelectionMode.Replace;
                shiftReleased = false;
                if (control && InsideSelection(pressDocument) && session.BeginMovePixels(duplicate: alt)) { drag = Drag.MovePixels; break; }
                drag = dragMode == SelectionMode.Replace && InsideSelection(pressDocument) ? Drag.MoveSelection : Drag.Marquee;
                if (drag == Drag.Marquee) snapFrom = snapTo = SnapCorner(pressDocument, control: false);
                break;
            case Tool.Lasso:
                dragMode = polygon.Count == 0 ? ModeFor(e.KeyModifiers) : dragMode;
                if (session.LassoKind == LassoKind.Freehand)
                {
                    if (dragMode == SelectionMode.Replace && InsideSelection(pressDocument)) { drag = Drag.MoveSelection; break; }
                    polygon.Clear();
                    polygon.Add(pressDocument);
                    drag = Drag.Lasso;
                }
                else
                {
                    drag = Drag.Lasso;
                    var closes = polygon.Count > 2 && Distance(ToScreen(polygon[0]), point.Position) < 8;
                    if (e.ClickCount >= 2 || closes) FinishPolygon();
                    else polygon.Add(pressDocument);
                }
                break;
            case Tool.Wand when session.WandMode == WandMode.Wand:
                session.SelectWand((int)Math.Floor(pressDocument.X), (int)Math.Floor(pressDocument.Y), ModeFor(e.KeyModifiers));
                break;
            case Tool.Wand:
                dragMode = ModeFor(e.KeyModifiers);
                drag = Drag.AiRectangle;
                snapFrom = snapTo = pressDocument;
                ToolStateChanged?.Invoke();
                break;
            case Tool.Bucket:
                session.BucketFill(pressDocument);
                break;
            case Tool.Patch:
                if (session.Selection is { } repair && pressDocument.X >= 0 && pressDocument.Y >= 0 && pressDocument.X < repair.Width && pressDocument.Y < repair.Height
                    && repair.GetPixel((int)pressDocument.X, (int)pressDocument.Y).Alpha > 0 && session.BeginPatch()) drag = Drag.Patch;
                else { drag = Drag.Marquee; dragMode = Composa.Selections.SelectionMode.Replace; snapFrom = snapTo = pressDocument; }
                break;
            case Tool.Pen:
                PenPress(alt, control, shift, e.ClickCount);
                break;
            case Tool.SelectionBrush or Tool.RemoveObject:
                var selectionMode = session.Tool == Tool.RemoveObject ? SelectionMode.Replace : alt ? SelectionMode.Subtract : shift ? SelectionMode.Add : session.SelectionBrushMode;
                session.BeginSelectionBrush(pressDocument, selectionMode);
                drag = Drag.SelectionBrush;
                break;
            case Tool.Crop:
                cropFramePristine = false;
                handle = cropRect is { } crop ? HitFrame(Corners(crop), point.Position, allowRotate: false) : TransformHandle.None;
                if (handle == TransformHandle.None)
                {
                    cropRect = null;
                    handle = TransformHandle.BottomRight;
                    var start = SnapCorner(new SKPoint(Snap(pressDocument.X), Snap(pressDocument.Y)), control, 8);
                    cropStart = SKRect.Create(start.X, start.Y, 0, 0);
                }
                else cropStart = cropRect!.Value;
                drag = Drag.Crop;
                break;
            case Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.CloneStamp or Tool.HealingBrush or Tool.Smear:
                if (alt && session.Tool is Tool.CloneStamp or Tool.HealingBrush) { session.SetCloneSource(pressDocument); InvalidateCanvas(); break; }
                if (alt && session.Tool == Tool.Brush) { PickColor(background: false); drag = Drag.Eyedropper; break; }
                if (session.Tool == Tool.Brush && session.ActiveLayer is { Shape: not null } shape &&
                    !session.IsEditingMask && !session.IsEditingComponent && !session.PixelsLocked(shape) &&
                    session.Document.IsEffectivelyVisible(shape) && PaintShapeRequested != null)
                {
                    e.Pointer.Capture(null);
                    PaintShapeRequested(point.Position);
                    break;
                }
                session.ViewZoom = UnitsPerPixel;
                if (session.BeginStroke(pressDocument, out var problem, lineFromLast: shift && session.LastStrokeEnd != null,
                    pressure: e.Pointer.Type == PointerType.Pen ? point.Properties.Pressure : 1, backgroundFrames: true)) drag = Drag.Stroke;
                else if (problem != null) Problem?.Invoke(problem);
                break;
            case Tool.Gradient:
                if (HasPendingGradient)
                {
                    var nearStart = Distance(ToScreen(gradientFrom), point.Position) <= 10;
                    if (nearStart || Distance(ToScreen(gradientTo), point.Position) <= 10)
                    {
                        gradientMovesStart = nearStart;
                        drag = Drag.Gradient;
                        break;
                    }
                }
                SettleGradient(keep: true);
                gradientMovesStart = false;
                gradientFrom = gradientTo = pressDocument;
                if (session.IsEditingMask || session.IsEditingComponent)
                {
                    if (session.EditableLayer is not { } target) { Problem?.Invoke("Select a pixel layer or a mask to draw a gradient on."); break; }
                    gradientOriginal = session.BeginGradient(target);
                    gradientRevision = session.Revision;
                    gradientLayer = target;
                }
                else
                {
                    drawingGradientLayer = true;
                    if (ActiveGradientEndpoints() is { } ends)
                    {
                        gradientLayer = session.ActiveLayer;
                        var nearStart = Distance(ToScreen(ends.From), point.Position) <= 10;
                        if (nearStart || Distance(ToScreen(ends.To), point.Position) <= 10)
                        {
                            gradientMovesStart = nearStart;
                            (gradientFrom, gradientTo) = ends;
                        }
                    }
                    else if (session.ActiveLayer?.PlacedGradient != null)
                    {
                        drawingGradientLayer = false;
                        break;
                    }
                }
                drag = Drag.Gradient;
                break;
            case Tool.Shape:
                if (onShapeHandle) { BeginMove(control, e.ClickCount, shapeHandle); break; }
                if (!control && BeginShapeParameter(point.Position, alt)) break;
                penSelectedLayer = null;
                drag = Drag.Shape;
                snapFrom = snapTo = SnapCorner(pressDocument, control: false);
                break;
            case Tool.Text or Tool.TextOnPath or Tool.VerticalText:
                BeginTextPress(shift, e.ClickCount);
                break;
            case Tool.Eyedropper:
                PickColor(alt);
                drag = Drag.Eyedropper;
                break;
            case Tool.Zoom:
                drag = Drag.ZoomScrub;
                scrubZoom = zoom;
                break;
        }
        // The outline does not change while it is dragged, so its bounds are found once for snapping.
        if (drag == Drag.MoveSelection && session.Selection is { } outline) selectionBox = (SKRect)SelectionMask.Bounds(outline);
        if (drag == Drag.Eyedropper) UpdateCursor();
        else if (drag == Drag.Stroke) InvalidateBrushCursor();
        else InvalidateCanvas();
    }

    private bool dragUpdateQueued, dragShift;
    private (SKPointI Pixel, KeyModifiers Modifiers)? lastMoveHover;

    private void QueueDragUpdate(bool shift)
    {
        dragShift = shift;
        if (dragUpdateQueued) return;
        dragUpdateQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (dragUpdateQueued) ApplyDragUpdate(dragShift);
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    private void ApplyDragUpdate(bool shift)
    {
        dragUpdateQueued = false;
        if (session == null) return;
        switch (drag)
        {
            case Drag.Patch: session.PreviewPatch(currentDocument - pressDocument); break;
            case Drag.MovePixels:
                float mx = currentDocument.X - pressDocument.X, my = currentDocument.Y - pressDocument.Y;
                if (shift) { if (Math.Abs(mx) > Math.Abs(my)) my = 0; else mx = 0; }
                session.MovePixelsBy((int)Math.Round(mx), (int)Math.Round(my));
                break;
            case Drag.Gradient:
                if (drawingGradientLayer && (gradientLayerFailed || !gradientLayerEdit && Distance(pressScreen, ToScreen(currentDocument)) <= 2)) break;
                if (gradientMovesStart) gradientFrom = ConstrainAngle(gradientTo, currentDocument, shift);
                else gradientTo = ConstrainAngle(gradientFrom, currentDocument, shift);
                if (drawingGradientLayer)
                {
                    if (gradientLayer == null)
                    {
                        gradientLayer = session.BeginGradientLayer(gradientFrom, gradientTo);
                        gradientLayerEdit = gradientLayer != null;
                        gradientLayerFailed = !gradientLayerEdit;
                    }
                    else
                    {
                        if (!gradientLayerEdit) { session.Begin("Gradient"); gradientLayerEdit = true; }
                        session.MoveGradientEndpoints(gradientLayer, gradientFrom, gradientTo);
                    }
                }
                else if (gradientLayer != null && gradientOriginal != null)
                    session.DrawGradient(gradientLayer, gradientOriginal, gradientFrom, gradientTo);
                break;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        var delta = position - cursorScreen;
        cursorScreen = position;
        cursorInside = true;
        brushCursorPointer = e.Pointer.Type;
        if (session == null) return;
        currentDocument = ToDocument(position);
        if (drag is Drag.Artboard or Drag.ArtboardCopy or Drag.ArtboardMove or Drag.ArtboardResize)
        {
            if (drag == Drag.ArtboardCopy) UpdateArtboardCopy();
            InvalidateCanvas();
            e.Handled = true;
            return;
        }
        if (FilterWorkspaceActive && drag != Drag.Pan)
        {
            FilterPointerAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            if (drag == Drag.Filter) MoveFilterPointer?.Invoke(currentDocument);
            HoverFilterPointer?.Invoke(currentDocument);
            if (DrawFilterHandles != null) InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (drag == Drag.SceneModel) { ContinueModelPointer(currentDocument); e.Handled = true; return; }
        if (drag == Drag.SceneDepth && depthDraft?.Kind == Composa.Model.SceneDepthKind.SceneLight)
        {
            ContinueDepthPointer(currentDocument);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (DepthBrushActive && drag == Drag.None)
        {
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (drag == Drag.SmartMockup && mockup?.Current.Shape != null)
        { UpdateMockupPointer(currentDocument, e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; return; }
        if (drag == Drag.Harmonize) { ContinueHarmonizePointer(currentDocument); e.Handled = true; return; }
        if (drag == Drag.SceneCamera)
        {
            ContinueCameraPointer(currentDocument);
            e.Handled = true;
            return;
        }
        QueueBrushPreparation();
        PointerAt?.Invoke(new SKPointI((int)Math.Floor(currentDocument.X), (int)Math.Floor(currentDocument.Y)));
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        snapTo = currentDocument;

        switch (drag)
        {
            case Drag.LayoutGap: UpdateLayoutGesture(position); break;
            case Drag.LayoutReorder:
                ShowLibraryCopyCue(IsOverLibraryCopyTarget(position));
                if (!libraryCopyOver) UpdateLayoutGesture(position);
                break;
            case Drag.Shadow: UpdateShadow(currentDocument); break;
            case Drag.ShapeParameter: UpdateShapeParameter(); break;
            case Drag.Pan: PanBy(delta); break;
            case Drag.Patch or Drag.MovePixels or Drag.Gradient:
                QueueDragUpdate(shift);
                break;
            case Drag.PenNode: PenMove(alt, shift); break;
            case Drag.PenErase: ErasePenTo(currentDocument); break;
            case Drag.Marquee or Drag.Shape or Drag.AiRectangle: snapTo = SnapCorner(currentDocument, e.KeyModifiers.HasFlag(KeyModifiers.Control)); break;
            case Drag.MoveSelection: selectionOffset = SnappedSelectionOffset(shift, e.KeyModifiers.HasFlag(KeyModifiers.Control)); break;
            case Drag.Stroke:
                session.ViewZoom = UnitsPerPixel;
                ContinueBrushDrag(e);
                break;
            case Drag.SelectionBrush:
                foreach (var p in e.GetIntermediatePoints(this)) session.ContinueSelectionBrush(ToDocument(p.Position));
                break;
            case Drag.Lasso when session.LassoKind == LassoKind.Freehand:
            case Drag.PenLasso:
                if (polygon.Count == 0 || Distance(ToScreen(polygon[^1]), position) >= 2) polygon.Add(currentDocument);
                break;
            case Drag.Crop: DragCrop(shift, alt); break;
            case Drag.Transform:
                ShowLibraryCopyCue(IsOverLibraryCopyTarget(position));
                if (!libraryCopyOver) DragTransform(shift, alt, e.KeyModifiers.HasFlag(KeyModifiers.Control));
                break;
            case Drag.WarpNode: DragWarpPoint(shift); break;
            case Drag.SmartMockup: UpdateMockupPointer(currentDocument, shift); break;
            case Drag.SceneDepth: ContinueDepthPointer(currentDocument); break;
            case Drag.Eyedropper: PickColor(alt && session.Tool == Tool.Eyedropper); break;
            case Drag.ZoomScrub:
                if (Math.Abs(position.X - pressScreen.X) > 4)
                    ZoomTo(scrubZoom * Math.Pow(2, (position.X - pressScreen.X) / 120), pressScreen, rescale: true);
                break;
            case Drag.TextSelect: DragTextSelection(); break;
            case Drag.TextPathStart: DragTextPathStart(currentDocument); break;
            case Drag.TextResize: DragTextBox(e.KeyModifiers.HasFlag(KeyModifiers.Control)); break;
            case Drag.Guide: DragGuide(); break;
            case Drag.None when session.Tool == Tool.Move:
                UpdateMoveCursor(position);
                var hover = (new SKPointI((int)MathF.Floor(currentDocument.X), (int)MathF.Floor(currentDocument.Y)), e.KeyModifiers);
                if (lastMoveHover != hover)
                {
                    lastMoveHover = hover;
                    UpdateLayoutHover(position);
                    UpdateMoveHover(position, e.KeyModifiers);
                }
                break;
            case Drag.None when session.Tool is Tool.Text or Tool.TextOnPath or Tool.VerticalText:
                UpdateTextCursor(position);
                break;
        }
        if (session.Tool is Tool.Move or Tool.Shape || hoveredParameter >= 0) UpdateShapeHint(position);
        if (drag == Drag.None) SetModifierHover(e.KeyModifiers.HasFlag(KeyModifiers.Control), alt);
        if ((session.Tool is Tool.PromptRegion or Tool.Shape or Tool.Artboard) && drag == Drag.None) UpdateCursor();
        if (drag == Drag.Marquee && !shift) shiftReleased = true;
        dragModifiers = e.KeyModifiers;
        // Pixel damage from ContinueStroke already invalidates the canvas. When a
        // sample only moves the cursor, keep the document frame that is on screen.
        if (IsBrushTool && drag is Drag.None or Drag.Stroke)
        {
            if (session.ActiveArtboard != null)
            {
                var radius = session.Brush.CursorRadius(session.BrushPressure);
                var sx = currentDocument.X - Math.Clamp(currentDocument.X, 0, session.Document.Width);
                var sy = currentDocument.Y - Math.Clamp(currentDocument.Y, 0, session.Document.Height);
                var outside = sx * sx + sy * sy > radius * radius;
                if (outside != brushOutsideArtboard) { brushOutsideArtboard = outside; UpdateCursor(); }
            }
            InvalidateBrushCursor();
        }
        // Idle cursor changes are handled by the cursor itself. The canvas only
        // needs a new overlay while a gesture or a polygonal outline is changing.
        else if (drag is not (Drag.None or Drag.Pan) || drag == Drag.None && polygon.Count > 0)
            InvalidateCanvas();
    }

    private void ContinueBrushDrag(PointerEventArgs e)
    {
        var isPen = e.Pointer.Type == PointerType.Pen;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            var current = e.GetCurrentPoint(this);
            session!.ContinueStroke(ConstrainAngle(ToDocument(current.Position), true), isPen ? current.Properties.Pressure : 1);
            return;
        }
        var points = e.GetIntermediatePoints(this);
        if (points.Count == 1)
        {
            var point = points[0];
            session!.ContinueStroke(ToDocument(point.Position), isPen ? point.Properties.Pressure : 1);
            return;
        }

        Span<(SKPoint Point, float Pressure)> samples = points.Count <= 64
            ? stackalloc (SKPoint, float)[points.Count] : new (SKPoint, float)[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            samples[i] = (ToDocument(point.Position), isPen ? point.Properties.Pressure : 1);
        }
        session!.ContinueStrokeSamples(samples);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        // Only the button that started a drag ends it; a stray right or middle click mid-stroke changes nothing.
        if (session == null) return;
        if (drag != Drag.None && e.InitialPressMouseButton != dragButton)
        {
            // Avalonia drops pointer capture on any button-up; the drag takes it back instead of being cancelled.
            recapture = true;
            return;
        }
        if (drag == Drag.None && e.InitialPressMouseButton == MouseButton.Right) return;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (drag is Drag.AiRectangle or Drag.Shape or Drag.ShapeParameter or Drag.PromptRegion)
        {
            // A fast drag can release beyond the last delivered move event.
            cursorScreen = e.GetPosition(this);
            currentDocument = ToDocument(cursorScreen);
            if (drag == Drag.ShapeParameter) UpdateShapeParameter();
            else if (drag != Drag.PromptRegion) snapTo = SnapCorner(currentDocument, e.KeyModifiers.HasFlag(KeyModifiers.Control));
        }
        var releasePosition = e.GetPosition(this);
        if (drag == Drag.Filter) MoveFilterPointer?.Invoke(ToDocument(releasePosition));
        if (drag is Drag.Gradient or Drag.MovePixels or Drag.Patch && (dragUpdateQueued || releasePosition != cursorScreen))
        {
            currentDocument = ToDocument(releasePosition);
            ApplyDragUpdate(shift);
        }
        if (drag == Drag.SmartMockup && releasePosition != cursorScreen) UpdateMockupPointer(ToDocument(releasePosition), shift);
        if (drag == Drag.SceneDepth && releasePosition != cursorScreen) ContinueDepthPointer(ToDocument(releasePosition));
        if (drag == Drag.SceneModel && releasePosition != cursorScreen) ContinueModelPointer(ToDocument(releasePosition));
        if (drag == Drag.Harmonize && releasePosition != cursorScreen) ContinueHarmonizePointer(ToDocument(releasePosition));
        if (drag == Drag.SceneCamera && releasePosition != cursorScreen) ContinueCameraPointer(ToDocument(releasePosition));
        var moved = Distance(pressTopLevel, e.GetPosition(TopLevel.GetTopLevel(this))) > 2;
        var copyToLibrary = moved && IsOverLibraryCopyTarget(releasePosition);
        var wasOverLibrary = libraryCopyOver;
        ShowLibraryCopyCue(false);
        if (drag == Drag.Crop && moved && (releasePosition != cursorScreen || e.KeyModifiers != dragModifiers))
        {
            cursorScreen = releasePosition;
            currentDocument = ToDocument(cursorScreen);
            dragModifiers = e.KeyModifiers;
            DragCrop(shift, alt);
        }
        if (drag == Drag.Transform && moved && !copyToLibrary && (wasOverLibrary || releasePosition != cursorScreen ||
            UpdatesTransformModifiers && e.KeyModifiers != dragModifiers && Distance(pressScreen, releasePosition) > 2))
        {
            cursorScreen = releasePosition;
            currentDocument = ToDocument(cursorScreen);
            DragTransform(shift, alt, e.KeyModifiers.HasFlag(KeyModifiers.Control));
        }
        if ((drag is Drag.PenNode or Drag.WarpNode or Drag.TextResize && releasePosition != cursorScreen)
            || (drag == Drag.WarpNode && warpShift != shift))
        {
            cursorScreen = e.GetPosition(this);
            currentDocument = ToDocument(cursorScreen);
            if (Distance(pressScreen, cursorScreen) > 2)
            {
                if (drag == Drag.PenNode) PenMove(alt, shift);
                else if (drag == Drag.WarpNode) DragWarpPoint(shift);
                else DragTextBox(e.KeyModifiers.HasFlag(KeyModifiers.Control));
            }
        }
        if (drag == Drag.Stroke && session.CurrentBrushMode is BrushMode.Paint or BrushMode.Erase
            && e.GetPosition(this) is var release && release != cursorScreen)
        {
            cursorScreen = release;
            currentDocument = ToDocument(release);
            // Button-up can carry a new position and zero pen pressure. Extend it
            // using the latest pressure received while the tip was still down.
            session.ContinueStroke(ConstrainAngle(currentDocument, shift), session.BrushPressure);
        }
        if ((drag is Drag.LayoutGap or Drag.LayoutReorder) && !copyToLibrary) UpdateLayoutGesture(releasePosition);
        if (drag == Drag.PenErase) ErasePenTo(ToDocument(releasePosition));
        if (drag == Drag.PenLasso) polygon.Add(ToDocument(releasePosition));
        var finished = drag;
        if (!(drag == Drag.Lasso && session.LassoKind == LassoKind.Polygonal)) drag = Drag.None;
        var wasTemporaryMove = temporaryMove;
        temporaryMove = false;
        e.Pointer.Capture(null);

        switch (finished)
        {
            case Drag.Artboard:
                FinishArtboardDraw(ToDocument(releasePosition));
                if (session.Tool == Tool.Crop) ToolStateChanged?.Invoke();
                break;
            case Drag.ArtboardResize: FinishArtboardResize(ToDocument(releasePosition), moved); break;
            case Drag.ArtboardMove: FinishArtboardMove(ToDocument(releasePosition), moved); break;
            case Drag.ArtboardCopy: FinishArtboardCopy(ToDocument(releasePosition), moved); break;
            case Drag.LayoutGap or Drag.LayoutReorder:
                EndLayoutGesture(keep: !copyToLibrary);
                if (copyToLibrary) LibraryCopyRequested?.Invoke(session);
                break;
            case Drag.Shadow: UpdateShadow(ToDocument(releasePosition)); EndShadow(keep: true); break;
            case Drag.ShapeParameter:
                if (adjustingShape?.Shape != originalShape) session.Commit(); else session.Cancel();
                adjustingShape = null; break;
            case Drag.WarpNode: guides.Clear(); EndWarpPoint(keep: true); break;
            case Drag.SmartMockup: EndMockupPointer(keep: true); break;
            case Drag.SceneDepth: EndDepthPointer(keep: true); break;
            case Drag.Filter: EndFilterPointer?.Invoke(true); break;
            case Drag.SceneCamera: EndCameraPointer(keep: true); break;
            case Drag.Harmonize: EndHarmonizePointer(keep: true); break;
            case Drag.SceneModel: EndModelPointer(keep: true); break;
            case Drag.Pan: UpdateCursor(); break;
            case Drag.Stroke: session.EndStroke(); QueueBrushPreparation(); break;
            case Drag.PenNode:
                guides.Clear();
                if (!penDraftDrag && penLayer != null)
                {
                    if (moved || penConverted) session.CommitPathPreview();
                    else session.Cancel();
                }
                penLayer = null; penOriginal = null; penCornerDrag = null; break;
            case Drag.PenLasso: EndPenLasso(shift, alt); break;
            case Drag.PenErase: EndPenErase(keep: true); break;
            case Drag.Patch:
                if (moved) { session.PreviewPatch(currentDocument - pressDocument, final: true); session.CommitPreview(); }
                else session.CancelPreview();
                break;
            case Drag.SelectionBrush:
                session.EndSelectionBrush();
                if (session.Tool == Tool.RemoveObject && session.Selection != null) AiSelectionCompleted?.Invoke(Composa.AI.AiTaskKind.RemoveObject);
                break;
            case Drag.PromptRegion:
                FinishRegionDrag();
                UpdateCursor();
                break;
            case Drag.AiRectangle:
                if (moved)
                {
                    var search = MarqueeRect(false, false);
                    var area = SKRectI.Intersect(session.Document.Bounds, new SKRectI((int)Math.Floor(search.Left), (int)Math.Floor(search.Top), (int)Math.Ceiling(search.Right), (int)Math.Ceiling(search.Bottom)));
                    // Box prompts support addition and subtraction. Alt wins when both modifiers are down.
                    if (!area.IsEmpty) AiObjectSelectionRequested?.Invoke(area,
                        dragMode == SelectionMode.Intersect ? SelectionMode.Subtract : dragMode);
                }
                else
                {
                    int x = (int)Math.Floor(pressDocument.X), y = (int)Math.Floor(pressDocument.Y);
                    if (ObjectSelectionPointRequested != null) ObjectSelectionPointRequested(x, y, dragMode);
                    else session.SelectObject(x, y, dragMode);
                }
                break;
            case Drag.Marquee:
                guides.Clear();
                if (!moved) { if (dragMode == SelectionMode.Replace) session.Deselect(); break; }
                var rect = MarqueeRect(ConstrainsMarquee(e.KeyModifiers), false);
                if (session.MarqueeKind == MarqueeKind.Ellipse) session.SelectEllipse(rect, dragMode); else session.SelectRect(rect, dragMode);
                break;
            case Drag.MoveSelection:
                guides.Clear();
                if (moved) session.MoveSelection(selectionOffset.X, selectionOffset.Y);
                else session.Deselect();
                break;
            case Drag.Lasso when session.LassoKind == LassoKind.Freehand:
                if (polygon.Count > 2) session.SelectPolygon(polygon.ToList(), dragMode);
                else if (dragMode == SelectionMode.Replace) session.Deselect();
                polygon.Clear();
                break;
            case Drag.Crop:
                guides.Clear();
                if (cropRect is { } crop && (crop.Width < 1 || crop.Height < 1)) cropRect = null;
                ToolStateChanged?.Invoke();
                break;
            case Drag.MovePixels: session.EndMovePixels(keep: moved); break;
            case Drag.Transform:
                guides.Clear();
                if (copyToLibrary)
                {
                    var source = session;
                    source.CancelTransform();
                    LibraryCopyRequested?.Invoke(source);
                }
                else if (moved) session.CommitTransform(); else session.CancelTransform();
                if (!moved && pendingAlignmentAnchor is { } anchor) session.SetAlignmentAnchor(anchor);
                break;
            case Drag.Gradient:
                if (drawingGradientLayer) SettleGradient(keep: true);
                // A gradient painted into a mask or channel keeps its pixel edit open for handle adjustments.
                else if (moved || gradientPending) gradientPending = true;
                else { gradientPending = true; SettleGradient(keep: false); }
                ToolStateChanged?.Invoke();
                break;
            case Drag.Shape:
                guides.Clear();
                if (!moved) { CreateShapeRequested?.Invoke(snapFrom); break; }
                if (session.ShapeKind == ShapeKind.Line) session.AddLine(snapFrom, LineEnd(shift));
                else session.AddShape(MarqueeRect(shift, alt));
                break;
            case Drag.ZoomScrub:
                if (!moved) ZoomTo(alt ? zoom / 1.5 : zoom * 1.5, pressScreen);
                break;
            case Drag.TextBox: FinishTextBoxDrag(moved); break;
            case Drag.TextPathStart:
                DragTextPathStart(ToDocument(releasePosition));
                session.TextEdit?.EndPathStartDrag(keep: true);
                UpdateTextCursor(releasePosition);
                break;
            case Drag.TextResize: guides.Clear(); break;
            case Drag.Guide: FinishGuideDrag(e.GetPosition(this)); break;
        }
        if (pendingMoveDoubleClick && !moved && (finished is Drag.None or Drag.Transform or Drag.LayoutReorder) && session.Tool == Tool.Move)
        {
            if (BeginDoubleMove(e.KeyModifiers.HasFlag(KeyModifiers.Control), shift))
            {
                drag = Drag.None;
                UpdateCursor();
            }
        }
        pendingMoveDoubleClick = false;
        pendingAlignmentAnchor = null;
        if (drag == Drag.None)
        {
            SetModifierHover(e.KeyModifiers.HasFlag(KeyModifiers.Control), alt);
            if (session.Tool == Tool.Move) UpdateMoveHover(releasePosition, e.KeyModifiers);
        }
        if (wasTemporaryMove || finished is Drag.Eyedropper or Drag.Artboard or Drag.ArtboardMove or Drag.ArtboardResize) UpdateCursor();
        if (finished == Drag.Stroke) InvalidateBrushCursor();
        else InvalidateCanvas();
    }

    private bool IsOverLibraryCopyTarget(Point position) => !temporaryMove && session is { Tool: Tool.Move, IsEditingMask: false, IsEditingChannel: false } source
        && (drag == Drag.LayoutReorder || drag == Drag.Transform && handle == TransformHandle.Move && source.Transform != null)
        && IsLibraryCopyTarget?.Invoke(source, position) == true;

    private void ShowLibraryCopyCue(bool show)
    {
        if (!show && !libraryCopyOver) return;
        libraryCopyOver = show;
        LibraryCopyCueChanged?.Invoke(show);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (recapture)
        {
            recapture = false;
            e.Pointer.Capture(this);
            return;
        }
        // Losing the pointer mid-drag (the window lost focus, a popup opened) must not leave an edit hanging open.
        if (IsDragging || drag == Drag.Pan) { CancelInteraction(); UpdateCursor(); }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        lastMoveHover = null;
        base.OnPointerExited(e);
        cursorInside = false;
        HoverFilterPointer?.Invoke(null);
        if (DrawFilterHandles != null) InvalidateVisual();
        if (moveHover != null) { moveHover = null; InvalidateCanvas(); }
        SetModifierHover(control: false, alt: false);
        brushPreparationRequested = false;
        session?.DiscardPreparedBrushDab();
        PointerAt?.Invoke(null);
        if (DepthBrushActive) InvalidateVisual();
        if (IsBrushTool) InvalidateBrushCursor();
        else if (layoutGapIndex >= 0)
        {
            layoutGapIndex = -1;
            InvalidateCanvas();
        }
    }

    private void QueueBrushPreparation()
    {
        if (!cursorInside || drag != Drag.None || brushPreparationRequested
            || session?.Tool is not (Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.HealingBrush or Tool.CloneStamp)) return;
        brushPreparationRequested = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (cursorInside && drag == Drag.None) session?.PrepareFirstBrushDab();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (session == null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            ZoomTo(zoom * Math.Pow(1.2, e.Delta.Y), e.GetPosition(this), rescale: true);
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) PanBy(new Vector(e.Delta.Y * 60, 0));
        else PanBy(new Vector(e.Delta.X * 60, e.Delta.Y * 60));
        currentDocument = ToDocument(e.GetPosition(this));
        e.Handled = true;
    }

    private void PickColor(bool background)
    {
        if (session == null) return;
        int x = (int)Math.Floor(currentDocument.X), y = (int)Math.Floor(currentDocument.Y);
        if (x < 0 || y < 0 || x >= session.Document.Width || y >= session.Document.Height) return;
        var color = session.SampleColor(x, y);
        if (background) session.Background = color.WithAlpha(255); else session.Foreground = color.WithAlpha(255);
        ToolStateChanged?.Invoke();
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static float Snap(float value) => MathF.Round(value);

    private static SKPoint ConstrainAngle(SKPoint from, SKPoint to, bool constrain)
    {
        if (!constrain) return to;
        float dx = to.X - from.X, dy = to.Y - from.Y;
        return MathF.Abs(dx) >= MathF.Abs(dy) ? new SKPoint(to.X, from.Y) : new SKPoint(from.X, to.Y);
    }

    private SKPoint ConstrainAngle(SKPoint to, bool constrain) => ConstrainAngle(pressDocument, to, constrain);

    /// <summary>
    /// Whether Shift squares the marquee being dragged. A Shift held before the press chose the Add or Intersect mode
    /// and keeps meaning that; letting it go and pressing it again mid-drag squares the marquee, as it does in
    /// Photoshop. Any other Shift squares it right away.
    /// </summary>
    private bool ConstrainsMarquee(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Shift) && (dragMode is not (SelectionMode.Add or SelectionMode.Intersect) || shiftReleased);

    /// <summary>A line's far end: snapped to the targets, or held to 90 degrees from its start when Shift asks for that instead.</summary>
    private SKPoint LineEnd(bool shift) => shift ? ConstrainAngle(snapFrom, currentDocument, true) : snapTo;

    /// <summary>
    /// A marquee or shape corner pulled onto the View > Snap To targets (canvas and layer edges, grid, guides) unless
    /// Ctrl is held, recording the lines to draw. The pointer position itself when snapping is off.
    /// </summary>
    private SKPoint SnapCorner(SKPoint point, bool control, double tolerance = 6)
    {
        guides.Clear();
        if (session == null || !session.View.Snap || control) return point;
        var (snapped, snapX, snapY) = session.SnapPoint(point, (float)(tolerance / UnitsPerPixel));
        DrawSnapLines(snapX, snapY);
        return snapped;
    }

    private SKPoint SnapLayoutHandle(SKPoint point, SKPoint? direction = null)
    {
        guides.Clear();
        if (session == null) return point;
        var (snapped, x, y) = session.SnapLayoutPoint(point, (float)(6 / UnitsPerPixel), direction);
        DrawSnapLines(x, y);
        return snapped;
    }

    private void DrawSnapLines(float? snapX, float? snapY)
    {
        if (snapX is { } x) guides.Add((new SKPoint(x, -100000), new SKPoint(x, 100000)));
        if (snapY is { } y) guides.Add((new SKPoint(-100000, y), new SKPoint(100000, y)));
    }

    /// <summary>
    /// How far the selection outline has been dragged: Shift keeps it on one axis, and the outline's edges snap to the
    /// targets as a drawn marquee does unless Ctrl is held.
    /// </summary>
    private SKPointI SnappedSelectionOffset(bool shift, bool control)
        => SnappedOutlineOffset(selectionBox, shift, control);

    private SKPointI SnappedOutlineOffset(SKRect box, bool shift, bool control, bool includeBoxCenters = true)
    {
        guides.Clear();
        float dx = MathF.Round(currentDocument.X - pressDocument.X), dy = MathF.Round(currentDocument.Y - pressDocument.Y);
        bool horizontal = true, vertical = true;
        if (shift) { if (Math.Abs(dx) >= Math.Abs(dy)) { dy = 0; vertical = false; } else { dx = 0; horizontal = false; } }
        if (session != null && session.View.Snap && !control)
        {
            var (snappedX, snappedY, snapX, snapY) = session.SnapSelectionMove(box, dx, dy,
                (float)((includeBoxCenters ? 6 : 8) / UnitsPerPixel), horizontal, vertical, includeBoxCenters);
            dx = snappedX; dy = snappedY;
            DrawSnapLines(snapX, snapY);
        }
        return new SKPointI((int)MathF.Round(dx), (int)MathF.Round(dy));
    }

    /// <summary>The rectangle dragged from the press point, optionally square and/or grown from its center.</summary>
    private SKRect MarqueeRect(bool square, bool fromCenter)
    {
        float dx = Snap(snapTo.X) - Snap(snapFrom.X), dy = Snap(snapTo.Y) - Snap(snapFrom.Y);
        if (square)
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            dx = side * (dx < 0 ? -1 : 1);
            dy = side * (dy < 0 ? -1 : 1);
        }
        float x = Snap(snapFrom.X), y = Snap(snapFrom.Y);
        var rect = fromCenter ? new SKRect(x - dx, y - dy, x + dx, y + dy) : new SKRect(x, y, x + dx, y + dy);
        return rect.Standardized;
    }

    // ---- Crop ---------------------------------------------------------------------------------------------------

    private void DragCrop(bool shift, bool alt)
    {
        if (session == null) return;
        var start = cropStart;
        float left = start.Left, top = start.Top, right = start.Right, bottom = start.Bottom;
        var control = dragModifiers.HasFlag(KeyModifiers.Control);
        if (handle == TransformHandle.Move)
        {
            var delta = SnappedOutlineOffset(start, shift, control, includeBoxCenters: false);
            cropRect = SKRect.Create(start.Left + delta.X, start.Top + delta.Y, start.Width, start.Height);
            return;
        }

        var pointer = new SKPoint(Snap(currentDocument.X), Snap(currentDocument.Y));
        guides.Clear();
        var (snapped, snapX, snapY) = !control && session.View.Snap
            ? session.SnapPoint(pointer, (float)(8 / UnitsPerPixel))
            : (pointer, null, null);
        var movesLeft = handle is TransformHandle.TopLeft or TransformHandle.Left or TransformHandle.BottomLeft;
        var movesRight = handle is TransformHandle.TopRight or TransformHandle.Right or TransformHandle.BottomRight;
        var movesTop = handle is TransformHandle.TopLeft or TransformHandle.Top or TransformHandle.TopRight;
        var movesBottom = handle is TransformHandle.BottomLeft or TransformHandle.Bottom or TransformHandle.BottomRight;
        if (movesLeft) left = snapped.X;
        if (movesRight) right = snapped.X;
        if (movesTop) top = snapped.Y;
        if (movesBottom) bottom = snapped.Y;
        // The bar's ratio always holds; without one, Shift keeps the box's proportions (a fresh box becomes square).
        var ratio = session.CropAspect ?? (shift ? start.Width > 0 && start.Height > 0 ? start.Width / (double)start.Height : 1 : null);
        if (ratio is { } aspect)
        {
            // The edge opposite the handle stays put; the pointer's edge sets the size along its own axis.
            float anchorX = movesLeft ? start.Right : start.Left, anchorY = movesTop ? start.Bottom : start.Top;
            float draggedX = movesLeft ? left : right, draggedY = movesTop ? top : bottom;
            float w = Math.Abs(draggedX - anchorX), h = Math.Abs(draggedY - anchorY);
            if ((movesLeft || movesRight) && !movesTop && !movesBottom)
            {
                h = (float)(w / aspect);
                left = draggedX >= anchorX ? anchorX : anchorX - w; right = left + w;
                top = start.MidY - h / 2; bottom = top + h;
            }
            else if ((movesTop || movesBottom) && !movesLeft && !movesRight)
            {
                w = (float)(h * aspect);
                top = draggedY >= anchorY ? anchorY : anchorY - h; bottom = top + h;
                left = start.MidX - w / 2; right = left + w;
            }
            else
            {
                if (w / aspect > h) h = (float)(w / aspect); else w = (float)(h * aspect);
                if (!control && session.View.Snap)
                {
                    var corner = new SKPoint(draggedX >= anchorX ? anchorX + w : anchorX - w,
                        draggedY >= anchorY ? anchorY + h : anchorY - h);
                    var (_, x, y) = session.SnapPoint(corner, (float)(8 / UnitsPerPixel));
                    var xDistance = x is { } sx ? Math.Abs(sx - corner.X) : double.PositiveInfinity;
                    var yDistance = y is { } sy ? Math.Abs(sy - corner.Y) * aspect : double.PositiveInfinity;
                    if (x.HasValue && xDistance <= yDistance)
                    {
                        w = Math.Abs(x.Value - anchorX);
                        h = (float)(w / aspect);
                        snapX = x;
                    }
                    else if (y.HasValue)
                    {
                        h = Math.Abs(y.Value - anchorY);
                        w = (float)(h * aspect);
                        snapY = y;
                    }
                }
                left = draggedX >= anchorX ? anchorX : anchorX - w; right = left + w;
                top = draggedY >= anchorY ? anchorY : anchorY - h; bottom = top + h;
            }
        }
        if (alt)
        {
            // Symmetric cropping: the opposite edge mirrors the dragged one.
            float cx = start.Width > 0 ? start.MidX : start.Left, cy = start.Height > 0 ? start.MidY : start.Top;
            if (left != start.Left) right = 2 * cx - left; else if (right != start.Right) left = 2 * cx - right;
            if (top != start.Top) bottom = 2 * cy - top; else if (bottom != start.Bottom) top = 2 * cy - bottom;
        }
        var box = new SKRect(left, top, right, bottom).Standardized;
        cropRect = box;
        DrawSnapLines((movesLeft || movesRight) && (snapX == box.Left || snapX == box.Right) ? snapX : null,
            (movesTop || movesBottom) && (snapY == box.Top || snapY == box.Bottom) ? snapY : null);
    }

    public void ApplyCrop()
    {
        if (session == null || CropRect is not { } crop) return;
        var rect = new SKRectI((int)Math.Round(crop.Left), (int)Math.Round(crop.Top), (int)Math.Round(crop.Right), (int)Math.Round(crop.Bottom));
        cropRect = null;
        if (rect.Width >= 1 && rect.Height >= 1) session.Crop(rect);
        Fit();
        ToolStateChanged?.Invoke();
    }

    public void CancelCrop()
    {
        cropRect = null;
        InvalidateCanvas();
        ToolStateChanged?.Invoke();
    }

    // ---- Move / transform ---------------------------------------------------------------------------------------

    private static SKPoint[] Corners(SKRect r) => [new(r.Left, r.Top), new(r.Right, r.Top), new(r.Right, r.Bottom), new(r.Left, r.Bottom)];

    /// <summary>The transform frame for the current selection, as document-space corners, or null.</summary>
    private SKPoint[]? CurrentFrame()
    {
        if (session == null) return null;
        if (session.Transform is { } edit) return edit.Corners();
        if (SelectedLayoutGroup() != null) return null;
        if (session.IsEditingChannel && session.Selection is { } channelSelection) return Corners(SelectionMask.Bounds(channelSelection));
        if (session.IndependentMaskTarget is { Mask: { } mask } maskLayer)
            return maskLayer.MaskTransform?.FrameCorners() ?? MaskCorners(maskLayer, mask);
        var targets = session.TransformTargets();
        if (targets.Count == 0) return null;
        if (targets.Count == 1)
        {
            // A distorted layer's handles sit on its corners, wherever they were dragged to.
            var target = targets[0];
            return target.ControlTransform.FrameCorners();
        }
        var bounds = SKRect.Empty;
        foreach (var layer in targets) bounds = bounds.IsEmpty ? layer.ControlBounds : SKRect.Union(bounds, layer.ControlBounds);
        return Corners(bounds);
    }

    private bool CanTransformShape() => session?.Tool == Tool.Shape && session is { IsEditingMask: false, IsEditingChannel: false } &&
        session.ActiveLayer is { Shape: not null } layer && session.Document.SelectedLayerIds.Count == 1 && !session.PixelsLocked(layer);

    private TransformHandle HitShapeFrame(Point position) => CanTransformShape() && CurrentFrame() is { } frame
        ? HitFrame(frame, position, allowRotate: true, rotateFromCorners: false) : TransformHandle.None;

    private static SKPoint[] MaskCorners(Layer layer, SKBitmap mask) =>
        [layer.MaskMatrix.MapPoint(0, 0), layer.MaskMatrix.MapPoint(mask.Width, 0), layer.MaskMatrix.MapPoint(mask.Width, mask.Height), layer.MaskMatrix.MapPoint(0, mask.Height)];

    private static SKPoint RotationGrip(SKPoint a, SKPoint b, SKPoint opposite)
    {
        var mid = new SKPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        float dx = b.Y - a.Y, dy = a.X - b.X;
        if (dx * (opposite.X - mid.X) + dy * (opposite.Y - mid.Y) > 0) { dx = -dx; dy = -dy; }
        float scale = 23 / Math.Max(.01f, MathF.Sqrt(dx * dx + dy * dy));
        return new(mid.X + dx * scale, mid.Y + dy * scale);
    }

    /// <summary>Which handle of a frame (document-space corners) is under a screen point.</summary>
    private TransformHandle HitFrame(SKPoint[] corners, Point screen, bool allowRotate, bool rotateFromCorners = true)
    {
        var points = corners.Select(ToScreen).ToArray();
        Point Mid(int a, int b) => new((points[a].X + points[b].X) / 2, (points[a].Y + points[b].Y) / 2);
        (Point P, TransformHandle H)[] handles =
        [
            (points[0], TransformHandle.TopLeft), (points[1], TransformHandle.TopRight), (points[2], TransformHandle.BottomRight), (points[3], TransformHandle.BottomLeft),
            (Mid(0, 1), TransformHandle.Top), (Mid(1, 2), TransformHandle.Right), (Mid(2, 3), TransformHandle.Bottom), (Mid(3, 0), TransformHandle.Left)
        ];
        foreach (var (p, h) in handles) if (Distance(p, screen) <= 7) return h;
        if (allowRotate)
        {
            SKPoint P(int i) => new((float)points[i].X, (float)points[i].Y);
            var grip = RotationGrip(P(0), P(1), P(2));
            if (Distance(new Point(grip.X, grip.Y), screen) <= 9) return TransformHandle.Rotate;
        }
        var inside = Contains(points, screen);
        if (inside) return TransformHandle.Move;
        if (allowRotate && rotateFromCorners) foreach (var p in points) if (Distance(p, screen) <= 26) return TransformHandle.Rotate;
        return TransformHandle.None;
    }

    private static bool Contains(Point[] polygon, Point p)
    {
        var inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            if (polygon[i].Y > p.Y != polygon[j].Y > p.Y && p.X < (polygon[j].X - polygon[i].X) * (p.Y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y) + polygon[i].X)
                inside = !inside;
        return inside;
    }

    private void UpdateMoveCursor(Point position)
    {
        var type = StandardCursorType.Arrow;
        if (RulerAt(position) is { } axis) type = axis == GuideAxis.Vertical ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth;
        else
        {
            var hit = ShowTransformControls && CurrentFrame() is { } frame
                ? HitFrame(frame, position, allowRotate: true) : TransformHandle.None;
            if (hit is not (TransformHandle.None or TransformHandle.Move))
                type = TransformCursor(hit);
            else if (HitGuide(position) is { } guide)
                type = guide.Axis == GuideAxis.Vertical ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth;
            else if (hit == TransformHandle.Move) type = StandardCursorType.SizeAll;
        }
        SetCanvasStandardCursor(type);
    }

    private static StandardCursorType TransformCursor(TransformHandle handle) => handle switch
    {
        TransformHandle.TopLeft or TransformHandle.BottomRight => StandardCursorType.TopLeftCorner,
        TransformHandle.TopRight or TransformHandle.BottomLeft => StandardCursorType.TopRightCorner,
        TransformHandle.Top or TransformHandle.Bottom => StandardCursorType.SizeNorthSouth,
        TransformHandle.Left or TransformHandle.Right => StandardCursorType.SizeWestEast,
        TransformHandle.Rotate => StandardCursorType.Cross,
        _ => StandardCursorType.Arrow
    };

    internal bool PickIndividualLayers
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            moveGroupScope = moveHover = null;
            InvalidateCanvas();
        }
    }

    internal void EnterSelectedLayerGroup(Guid layerId)
    {
        if (session?.Document.ActiveLayerId != layerId) return;
        moveGroupScope = PickIndividualLayers ? null : session.Document.ParentOf(layerId)?.Id;
        moveHover = null;
        InvalidateCanvas();
    }

    private Layer? MoveGroupScope => moveGroupScope is { } id ? session?.Document.Find(id) : null;

    /// <summary>Promotes the top visible hit to the immediate child of the current group scope.</summary>
    private Layer? MoveLayerAt(SKPoint point, bool pickChild)
    {
        if (session == null) return null;
        if (session.ActiveArtboard != null && !(point.X >= 0 && point.Y >= 0 &&
            point.X < session.Document.Width && point.Y < session.Document.Height)) return null;
        pickChild |= PickIndividualLayers;
        return PickLayer(session.Document.Layers, point, (float)zoom, pickChild, [], pickChild ? null : MoveGroupScope, 0);
    }

    private static Layer? PickLayer(List<Layer> layers, SKPoint point, float scale, bool pickChild,
        List<Layer> parents, Layer? scope, int scopeDepth)
    {
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            var layer = layers[i];
            if (!layer.Visible) continue;
            // Live text is picked by its editable box, including spaces and thin glyphs. Keep stack order:
            // an opaque layer above the text still wins, and layer/group masks still constrain the hit.
            if (layer.Pixels != null && layer.Bounds.Contains(point) && PickCoverage(layer, point, scale, parents) > 12)
                return pickChild || parents.Count == scopeDepth ? layer : parents[scopeDepth];
            if (!pickChild && layer != scope && layer.AutoLayout != null && layer.Opacity > 0 &&
                EditorSession.LayoutBounds(layer).Contains(point))
                return parents.Count == scopeDepth ? layer : parents[scopeDepth];
            if (layer.Children.Count == 0) continue;
            parents.Add(layer);
            var child = PickLayer(layer.Children, point, scale, pickChild, parents, scope,
                layer == scope ? parents.Count : scopeDepth);
            parents.RemoveAt(parents.Count - 1);
            if (child != null) return child;
        }
        return null;
    }

    private bool BeginDoubleMove(bool control, bool shift)
    {
        if (session == null || shift || session.Document.SelectedLayerIds.Count > 1) return false;
        var hit = MoveLayerAt(pressDocument, control);
        if (!control && hit?.IsGroup == true)
        {
            var direct = MoveLayerAt(pressDocument, true);
            if (direct != null && direct.Id == session.Document.ActiveLayerId && direct.Text != null)
                return BeginLiveTextEdit(direct, shift);
            moveGroupScope = hit.Id;
            session.SelectLayer(MoveLayerAt(pressDocument, false)?.Id ?? hit.Id);
            moveHover = null;
            return true;
        }
        return hit?.Text != null && BeginLiveTextEdit(hit, shift);
    }

    private Layer? MoveTarget(SKPoint point, TransformHandle handle, bool direct, bool extend)
    {
        if (session == null) return null;
        if (!PickIndividualLayers && !direct && !extend && session.Document.SelectedLayerIds.Count == 1 &&
            session.ActiveLayer is { IsGroup: true } group && group != MoveGroupScope &&
            (handle == TransformHandle.Move || group.AutoLayout != null && EditorSession.LayoutBounds(group).Contains(point)))
            return group;
        return MoveLayerAt(point, direct);
    }

    private bool SelectionInsideMoveGroup(Guid group)
    {
        if (session?.ActiveLayer is not { } active) return false;
        if (active.Id == group) return true;
        for (var parent = session.Document.ParentOf(active.Id); parent != null; parent = session.Document.ParentOf(parent.Id))
            if (parent.Id == group) return true;
        return false;
    }

    private void UpdateMoveHover(Point position, KeyModifiers modifiers)
    {
        if (session == null) return;
        // Warp owns pointer picking and draws its own overlay. Picking a Move
        // target here would synchronously rasterize the material on release.
        if (session.WarpEdit != null)
        {
            if (moveHover != null) { moveHover = null; InvalidateCanvas(); }
            return;
        }
        var frame = ShowTransformControls && CurrentFrame() is { } current
            ? HitFrame(current, position, allowRotate: true) : TransformHandle.None;
        bool direct = modifiers.HasFlag(KeyModifiers.Control), extend = modifiers.HasFlag(KeyModifiers.Shift);
        var target = !spaceDown && !OverRuler(position) && frame is TransformHandle.None or TransformHandle.Move &&
            session.IndependentMaskTarget == null && !session.IsEditingChannel &&
            !(frame == TransformHandle.Move && transformSelection != null && !direct && !extend) &&
            !(session.CanMovePixels && InsideSelection(currentDocument))
            ? (AutoSelect || direct || MoveGroupScope != null ? MoveTarget(ToDocument(position), frame, direct, extend) : session.ActiveLayer) : null;
        var id = target?.Id;
        if (id == moveHover) return;
        moveHover = id;
        InvalidateCanvas();
    }

    private static double PickCoverage(Layer layer, SKPoint point, float scale, List<Layer> parents)
    {
        var alpha = layer.HitCoverage(point, scale) * 255 * layer.Opacity;
        if (alpha == 0) return 0;
        for (var i = parents.Count - 1; i >= 0; i--)
        {
            var parent = parents[i];
            alpha *= parent.Opacity;
            if (parent.RenderMask() is { } parentMask)
            {
                if (!parent.MaskMatrix.TryInvert(out var maskInverse)) return 0;
                var maskPoint = maskInverse.MapPoint(point);
                int px = (int)Math.Floor(maskPoint.X), py = (int)Math.Floor(maskPoint.Y);
                alpha *= (px >= 0 && py >= 0 && px < parentMask.Width && py < parentMask.Height ? parentMask.GetPixel(px, py).Alpha : parent.MaskDefault) / 255.0;
            }
        }
        return alpha;
    }

    /// <summary>
    /// The window reports key presses and releases so the cursor can change while the pointer is stationary.
    /// A modifier key's own events carry the modifier state from before the key
    /// changed, so the key itself decides.
    /// </summary>
    public void ModifierKeyChanged(Key key, KeyModifiers modifiers, bool down)
    {
        if (drag != Drag.None)
        {
            // Update the resize and its guides even when the pointer is stationary.
            var flag = key switch
            {
                Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
                Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
                Key.LeftCtrl or Key.RightCtrl when IsResizeDrag || drag == Drag.Crop => KeyModifiers.Control,
                _ => KeyModifiers.None
            };
            if (flag == KeyModifiers.None) return;
            dragModifiers = down ? dragModifiers | flag : dragModifiers & ~flag;
            if (drag == Drag.Marquee && flag == KeyModifiers.Shift && !down) shiftReleased = true;
            if (drag == Drag.Transform && (UpdatesTransformModifiers || flag == KeyModifiers.Shift) &&
                Distance(pressScreen, cursorScreen) > 2)
                DragTransform(dragModifiers.HasFlag(KeyModifiers.Shift), dragModifiers.HasFlag(KeyModifiers.Alt),
                    dragModifiers.HasFlag(KeyModifiers.Control));
            if (drag == Drag.Crop && Distance(pressScreen, cursorScreen) > 2)
                DragCrop(dragModifiers.HasFlag(KeyModifiers.Shift), dragModifiers.HasFlag(KeyModifiers.Alt));
            if (drag == Drag.SmartMockup && flag == KeyModifiers.Shift && Distance(pressScreen, cursorScreen) > 2)
                UpdateMockupPointer(currentDocument, down);
            if (drag is Drag.Gradient or Drag.MovePixels && flag == KeyModifiers.Shift && Distance(pressScreen, cursorScreen) > 2)
                ApplyDragUpdate(down);
            if (drag == Drag.PenNode && flag == KeyModifiers.Shift && Distance(pressScreen, cursorScreen) > 2)
                PenMove(dragModifiers.HasFlag(KeyModifiers.Alt), dragModifiers.HasFlag(KeyModifiers.Shift));
            InvalidateCanvas();
            return;
        }
        var control = key is Key.LeftCtrl or Key.RightCtrl ? down : modifiers.HasFlag(KeyModifiers.Control);
        if (mockup != null && mockupControl != control)
        {
            mockupControl = control;
            InvalidateCanvas();
        }
        var alt = key is Key.LeftAlt or Key.RightAlt ? down : modifiers.HasFlag(KeyModifiers.Alt);
        if (cursorInside && session?.Tool == Tool.Move && key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
        {
            var flag = key is Key.LeftCtrl or Key.RightCtrl ? KeyModifiers.Control : KeyModifiers.Shift;
            UpdateMoveHover(cursorScreen, down ? modifiers | flag : modifiers & ~flag);
        }
        SetModifierHover(control, alt);
    }

    private void SetModifierHover(bool control, bool alt)
    {
        var move = control && cursorInside && session != null && session.Tool != Tool.Move;
        var sample = alt && cursorInside && session?.Tool == Tool.Brush;
        if (move == controlHover && sample == altHover) return;
        var shapeModeChanged = controlHover != move && session?.Tool == Tool.Shape;
        controlHover = move;
        altHover = sample;
        if (shapeModeChanged) InvalidateCanvas();
        UpdateCursor();
    }

    /// <summary>
    /// Ctrl-drag with any other tool moves the current layers without switching tools. Like a plain Move-tool drag, a
    /// press on another layer's pixels that misses the current frame moves that layer instead; handles are not offered.
    /// </summary>
    private void BeginTemporaryMove()
    {
        if (session == null) return;
        handle = TransformHandle.Move;
        distortCorner = -1;
        distortEdge = false;
        var hit = MoveLayerAt(pressDocument, pickChild: true);
        if (hit != null)
        {
            if (session.Document.SelectedLayerIds.Count != 1 || session.Document.ActiveLayerId != hit.Id)
                session.SelectLayer(hit.Id);
            EnterSelectedLayerGroup(hit.Id);
        }
        if (session.BeginTransform("Move", duplicate: dragModifiers.HasFlag(KeyModifiers.Alt)) == null)
        {
            Problem?.Invoke("Select a layer with pixels to move.");
            return;
        }
        temporaryMove = true;
        drag = Drag.Transform;
        UpdateCursor();
    }

    internal bool SelectingMoveTarget { get; private set; }

    private void BeginMove(bool control, int clicks, TransformHandle moveHandle)
    {
        if (session == null) return;
        pendingAlignmentAnchor = null;
        handle = moveHandle;
        distortCorner = -1;
        distortEdge = false;
        var onHandle = handle is not (TransformHandle.None or TransformHandle.Move);
        var outsideCanvas = !session.Document.Bounds.Contains((int)Math.Floor(pressDocument.X), (int)Math.Floor(pressDocument.Y));
        var keepFrame = handle == TransformHandle.Move && (transformSelection != null || outsideCanvas)
            && !control && !dragModifiers.HasFlag(KeyModifiers.Shift);
        if (!onHandle && !keepFrame && session.IndependentMaskTarget == null && !session.IsEditingChannel)
        {
            bool extend = dragModifiers.HasFlag(KeyModifiers.Shift);
            var hit = MoveTarget(pressDocument, handle, control, extend);
            var pick = AutoSelect || control || clicks >= 2 || MoveGroupScope != null;
            if (hit == null && (outsideCanvas || pick))
            {
                session.ClearLayerSelection();
                return;
            }
            if (hit != null && pick)
            {
                var previous = SelectingMoveTarget;
                SelectingMoveTarget = session.Tool == Tool.Move && clicks == 1 && !control && !extend && !dragModifiers.HasFlag(KeyModifiers.Alt);
                try
                {
                    if (!session.Document.SelectedLayerIds.Contains(hit.Id) || extend ||
                        control && session.Document.SelectedLayerIds.Count != 1)
                        session.SelectLayer(hit.Id, extend: extend);
                    else if (!control && clicks == 1 && !dragModifiers.HasFlag(KeyModifiers.Alt) && session.AlignableObjectCount > 1)
                        pendingAlignmentAnchor = hit.Id;
                    else if (hit.Id == session.Document.ActiveLayerId) session.RevealActiveLayer();
                }
                finally { SelectingMoveTarget = previous; }
            }
            if (control && !extend && hit != null) EnterSelectedLayerGroup(hit.Id);
            if (control && dragModifiers == KeyModifiers.Control && BeginLayoutReorder()) return;
            handle = TransformHandle.Move;
        }
        else if (!onHandle) handle = TransformHandle.Move;
        else if (control && handle is TransformHandle.TopLeft or TransformHandle.TopRight or TransformHandle.BottomRight or TransformHandle.BottomLeft)
        {
            // Ctrl at pointer-down selects distortion for this gesture.
            distortCorner = handle switch { TransformHandle.TopLeft => 0, TransformHandle.TopRight => 1, TransformHandle.BottomRight => 2, _ => 3 };
        }
        else if (control && handle is TransformHandle.Top or TransformHandle.Right or TransformHandle.Bottom or TransformHandle.Left)
            distortEdge = true;
        if (session.BeginTransform(handle == TransformHandle.Move ? "Move" : handle == TransformHandle.Rotate ? "Rotate"
            : distortCorner >= 0 || distortEdge ? "Distort" : "Scale", duplicate: handle == TransformHandle.Move && dragModifiers.HasFlag(KeyModifiers.Alt)) == null)
        {
            Problem?.Invoke("Select a layer with pixels to move.");
            return;
        }
        drag = Drag.Transform;
    }

    private void DragTransform(bool shift, bool alt, bool control)
    {
        if (session?.Transform is not { } edit) return;
        guides.Clear();
        switch (handle)
        {
            case TransformHandle.Move:
                // Selecting a group can reflow the toolbar, moving the canvas under a
                // stationary pointer. Measure a translation in stable window coordinates.
                var root = TopLevel.GetTopLevel(this);
                var screen = root != null ? this.TranslatePoint(cursorScreen, root) ?? cursorScreen : cursorScreen;
                float dx = (float)((screen.X - pressTopLevel.X) / UnitsPerPixel);
                float dy = (float)((screen.Y - pressTopLevel.Y) / UnitsPerPixel);
                var horizontal = Math.Abs(dx) >= Math.Abs(dy);
                if (shift) { if (horizontal) dy = 0; else dx = 0; }
                dx = MathF.Round(dx); dy = MathF.Round(dy);
                // Ctrl is what started a temporary move, so it cannot also mean "no snapping" there.
                if (!control || temporaryMove) SnapMove(edit, ref dx, ref dy, shift ? horizontal : null);
                edit.MoveBy(dx, dy);
                break;
            case TransformHandle.Rotate:
                edit.RotateTo(pressDocument, currentDocument, shift);
                break;
            default:
                if (distortCorner >= 0)
                {
                    var (x, y) = edit.DistortCorner(distortCorner, currentDocument, perspective: shift && alt,
                        snapTolerance: (float)(6 / UnitsPerPixel), keepConvex: true);
                    DrawSnapLines(x, y);
                }
                else if (distortEdge)
                {
                    var (x, y) = edit.DistortEdge(handle, currentDocument - pressDocument, skew: shift, fromCenter: alt,
                        snapTolerance: (float)(6 / UnitsPerPixel), keepConvex: true);
                    DrawSnapLines(x, y);
                }
                else
                {
                    var (x, y) = edit.Resize(handle, currentDocument, free: shift, fromCenter: alt,
                        snapTolerance: control ? 0 : (float)(6 / UnitsPerPixel), pointerStart: pressDocument);
                    DrawSnapLines(x, y);
                }
                break;
        }
        TransformPreviewChanged?.Invoke();
    }

    /// <summary>Pulls a move onto the View > Snap To targets (canvas, layers, grid, guides), recording the lines to draw.</summary>
    private void SnapMove(TransformEdit edit, ref float dx, ref float dy, bool? horizontal)
    {
        if (session == null || !session.View.Snap) return;
        var threshold = (float)(6 / UnitsPerPixel);
        var rotate = SKMatrix.CreateRotationDegrees((float)edit.StartRotation, edit.StartFrame.MidX, edit.StartFrame.MidY);
        var box = rotate.MapRect(edit.StartFrame);
        var (snappedX, snappedY, snapX, snapY) = session.SnapMove(box, edit.MovingLayerIds, dx, dy, threshold);
        if (horizontal != false) dx = snappedX;
        if (horizontal != true) dy = snappedY;
        DrawSnapLines(horizontal == false ? null : snapX, horizontal == true ? null : snapY);
    }

    // ---- Keyboard -----------------------------------------------------------------------------------------------

    private void FinishPolygon()
    {
        if (session == null) return;
        if (polygon.Count > 2) session.SelectPolygon(polygon.ToList(), dragMode);
        polygon.Clear();
        drag = Drag.None;
    }

    /// <summary>Tool keys that depend on what the canvas is doing. Returns true when the key was used.</summary>
    public bool HandleKeyDown(KeyEventArgs e)
    {
        if (sceneModelDraft != null && ModelKey(e)) return true;
        if (geometryHarmonize != null && HarmonizeKey(e)) return true;
        if (cameraPose != null && HandleCameraKey(e)) return true;
        if (depthDraft != null && HandleDepthKey(e)) return true;
        if (mockup != null && HandleMockupKey(e)) return true;
        // A draft owns the canvas. Unused keys may still reach window commands, but must
        // never edit the underlying document through the current painting/move tool.
        if (sceneModelDraft != null || geometryHarmonize != null || cameraPose != null || depthDraft != null || mockup != null)
        {
            if (e.Key != Key.Space) return false;
            if (!spaceDown) { spaceDown = true; UpdateCursor(); }
            return true;
        }
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None && drag == Drag.None
            && session?.Tool == Tool.PromptRegion && ActiveRegion() is { } region)
        {
            session.DeletePromptRegion(region.Number);
            return true;
        }
        if (session == null) return false;
        if (session.WarpEdit != null)
        {
            if (e.Key == Key.Escape) { FinishWarp(keep: false); return true; }
            if (e.Key == Key.Enter) { if (!IsDragging) FinishWarp(keep: true); return true; }
            if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { UndoWarpPoint(e.KeyModifiers.HasFlag(KeyModifiers.Shift)); return true; }
            if (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control) { UndoWarpPoint(redo: true); return true; }
            if (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && e.Key is Key.Left or Key.Right or Key.Up or Key.Down) { NudgeWarpPoint(e); return true; }
        }
        if (session.TextEdit is { } editor) return HandleTextKey(editor, e);
        if (session.Tool == Tool.Pen)
        {
            if (e.Key == Key.Escape) { CancelInteraction(); penDraft.Clear(); ClearPenSelection(); InvalidateCanvas(); return true; }
            if (e.Key is Key.LeftAlt or Key.RightAlt && drag == Drag.None && penDraft.Count > 0 && cursorInside)
            {
                var last = penDraft[^1];
                if (SKPoint.Distance(ToDocument(cursorScreen), new SKPoint((float)last.X,(float)last.Y))*UnitsPerPixel < 9)
                {
                    penDraft[^1] = last with { OutX = last.X, OutY = last.Y };
                    InvalidateCanvas(); return true;
                }
            }
            if (e.Key == Key.Enter) { FinishPen(); return true; }
            if (drag == Drag.None && e.KeyModifiers == KeyModifiers.None && e.Key is Key.Back or Key.Delete && penDraft.Count > 0) { DeleteDraftPoint(); return true; }
        }
        if (session.Tool is Tool.Pen or Tool.Shape && drag == Drag.None && e.KeyModifiers == KeyModifiers.None && e.Key is Key.Back or Key.Delete && DeletePenNode()) return true;
        if (session.ColorRange != null && drag == Drag.None)
        {
            // The panel's OK and Cancel, reached from the canvas too.
            if (e.Key == Key.Escape) { session.CancelColorRange(); return true; }
            if (e.Key == Key.Enter) { session.CommitColorRange(); return true; }
        }
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (HasPendingGradient && drag == Drag.None)
        {
            // Undo while a gradient is still adjustable takes the gradient back, as it would once applied.
            if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control) { SettleGradient(keep: false); return true; }
            if (e.Key == Key.Escape) { SettleGradient(keep: false); return true; }
            if (e.Key == Key.Enter) { SettleGradient(keep: true); return true; }
        }
        // Mid-drag only Escape (cancel) and Space (pan) mean anything; everything else waits for the drag to end.
        if (IsDragging && e.Key is not (Key.Escape or Key.Space)) return true;
        if (e.Key == Key.Escape && drag is Drag.Transform or Drag.Artboard or Drag.ArtboardCopy or Drag.ArtboardMove or Drag.ArtboardResize)
        {
            CancelInteraction();
            UpdateCursor();
            return true;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return false;
        switch (e.Key)
        {
            case Key.Space:
                if (!spaceDown) { spaceDown = true; UpdateCursor(); }
                return true;
            case Key.Escape:
                if (artboardDrawing)
                {
                    CancelInteraction();
                    UpdateCursor();
                    return true;
                }
                if (drag != Drag.None || polygon.Count > 0) { CancelInteraction(); return true; }
                if (cropRect != null) { CancelCrop(); return true; }
                if (session.Tool == Tool.Move && MoveGroupScope is { } scope)
                {
                    moveGroupScope = session.Document.ParentOf(scope.Id)?.Id;
                    moveHover = null;
                    session.SelectLayer(scope.Id);
                    return true;
                }
                return false;
            case Key.Enter:
                if (artboardDrawing) return true;
                if (polygon.Count > 0) { FinishPolygon(); InvalidateCanvas(); return true; }
                if (cropRect != null) { ApplyCrop(); return true; }
                return false;
            case Key.Back or Key.Delete when polygon.Count > 0 && !shift:
                polygon.RemoveAt(polygon.Count - 1);
                if (polygon.Count == 0) drag = Drag.None;
                InvalidateCanvas();
                return true;
            case Key.OemOpenBrackets or Key.OemCloseBrackets when IsBrushTool:
                var grow = e.Key == Key.OemCloseBrackets;
                if (session.Tool is Tool.SelectionBrush or Tool.RemoveObject) session.SelectionBrushSize = NextBrushSize(session.SelectionBrushSize, grow, 2500);
                else if (shift) session.Brush = session.Brush with { Hardness = Math.Clamp(session.Brush.Hardness + (grow ? 0.25 : -0.25), 0, 1) };
                else session.Brush = session.Brush with { Size = NextBrushSize(session.Brush.Size, grow, Composa.Painting.BrushSettings.MaxEditorDiameter) };
                ToolStateChanged?.Invoke();
                InvalidateBrushCursor();
                return true;
            case Key.Left or Key.Right or Key.Up or Key.Down:
                var step = shift ? 10 : 1;
                int dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0, dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
                if (session.Tool == Tool.Move) session.Nudge(dx, dy);
                else if (session.Tool is Tool.Marquee or Tool.Lasso or Tool.Wand && session.Selection != null) session.MoveSelection(dx, dy);
                else return false;
                return true;
        }
        if (e.Key is >= Key.D0 and <= Key.D9 && !shift)
        {
            var value = e.Key == Key.D0 ? 1.0 : (e.Key - Key.D0) / 10.0;
            if (IsBrushTool && session.Tool is not (Tool.SelectionBrush or Tool.RemoveObject)) session.Brush = session.Brush with { Opacity = value };
            else if (session.Tool == Tool.Gradient)
            {
                if (!session.IsEditingMask && !session.IsEditingComponent && session.ActiveLayer is { PlacedGradient: { } gradient } placed)
                    session.ChangeGradientLayer(placed, gradient, value);
                else session.GradientOpacity = value;
            }
            else if (session.Tool == Tool.Move && session.ActiveLayer != null)
                session.ChangeSelectedOpacity(value);
            else return false;
            ToolStateChanged?.Invoke();
            return true;
        }
        return false;
    }

    public void HandleKeyUp(KeyEventArgs e)
    {
        if (e.Key != Key.Space || !spaceDown) return;
        spaceDown = false;
        UpdateCursor();
    }

    private static double NextBrushSize(double size, bool grow, double maximum)
    {
        var step = size < 10 ? 1 : size < 50 ? 5 : size < 100 ? 10 : size < 300 ? 25 : 50;
        return Math.Clamp(grow ? size + step : size - (size <= 10 ? 1 : size <= 50 ? 5 : size <= 100 ? 10 : size <= 300 ? 25 : 50), 1, maximum);
    }
}
