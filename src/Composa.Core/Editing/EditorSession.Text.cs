using Composa.Model;
using Composa.Rendering;
using Composa.Text;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private Layer? textLayer;
    private TextStyle? textOriginal;
    private bool textIsNew;

    public static IReadOnlyList<string> FontFamilies { get; } = SKFontManager.Default.FontFamilies
        .Where(TextStyle.IsFamilyName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The text being typed on the canvas, or null when none is open.</summary>
    public TextEditor? TextEdit { get; private set; }
    /// <summary>The layer the open text edit is writing to.</summary>
    public Layer? TextEditLayer => TextEdit != null ? textLayer : null;
    public bool IsEditingText => TextEdit != null;

    /// <summary>Draws text into a bitmap just large enough to hold it (or exactly its paragraph box).</summary>
    public static SKBitmap RenderText(TextStyle style, ColorDepth depth = ColorDepth.Eight, Composa.ColorManagement.RgbProfile? profile = null) => new TextLayout(style).Render(depth, profile);

    private SKBitmap RenderWorkingText(TextStyle style) => RenderText(style, document.WorkingDepth, document.Profile);

    /// <summary>Adds a live text layer with its text starting at a document point. Leaves the edit open when <paramref name="commit"/> is false.</summary>
    public Layer AddText(SKPoint at, TextStyle style, bool commit = true)
    {
        style = style.Clamped();
        var pixels = RenderWorkingText(style);
        var padding = style.UsesCompactFrame ? 0 : TextLayout.Padding;
        var layer = Layer.Raster(style.LayerName(), pixels, Math.Round(at.X) - padding, Math.Round(at.Y) - padding);
        layer.Text = style;
        Begin("Text");
        InsertAndReflow(layer);
        if (commit) Commit();
        EditingMask = false;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        return layer;
    }

    /// <summary>
    /// Re-renders a text layer with new settings, keeping its scale, rotation and flips. Point text grows from the edge
    /// its alignment reads from; a paragraph box keeps its top-left corner. Call inside Begin/Commit.
    /// </summary>
    public void SetText(Layer layer, TextStyle style)
    {
        if (layer.Pixels == null || PixelsLocked(layer)) return;
        var parent = AutoLayoutParent(layer);
        var bounds = LayoutBounds(layer);
        var baseline = parent?.AutoLayout?.Alignment == LayoutAlignment.Baseline ? LayoutBaseline(layer) : null;
        bool preservePlacement = style.Path == null && layer.SharedTextStyle != null && layer.Text is { } current && current.Text == style.Text
            && TextStyleDefinition.From(current).Differences(style) != StyleFields.None;
        SetTextCore(layer, style, preservePlacement);
        if (LayoutBounds(layer) != bounds || baseline is not null && LayoutBaseline(layer) != baseline) ReflowLayoutAncestors(layer);
    }

    private void SetTextCore(Layer layer, TextStyle style, bool preservePlacement = false)
    {
        if (layer.Pixels == null || PixelsLocked(layer)) return;
        style = style.Clamped();
        var before = AffectedArea(layer);
        var old = layer.Pixels;
        var transform = layer.Transform;
        var keepMask = preservePlacement || layer.Text?.UsesCompactFrame != style.UsesCompactFrame;
        var mask = keepMask && layer.Mask != null ? layer.MaskMatrix : (SKMatrix?)null;
        if ((style.AutoBoxHeight || style.Path != null || style.IsVertical || style.UsesCompactFrame) && TextEdit is { } editor && textLayer == layer && editor.Style == style)
            ReplaceTextAppearance(layer, style, editor.Layout.Render(document.WorkingDepth, document.Profile), resizeLegacyMask: !keepMask);
        else ReplaceTextAppearance(layer, style, RenderWorkingText(style), resizeLegacyMask: !keepMask);
        if (preservePlacement)
        {
            layer.Transform = style.UsesCompactFrame ? layer.Transform with { Distort = transform.Distort }
                : layer.Transform with { X = transform.X, Y = transform.Y, Distort = transform.Distort };
        }
        if (mask is { } placement && layer.MaskMatrix != placement) layer.PlaceMask(placement);
        if (pendingBefore != null && !ReferenceEquals(old, PendingCanvas?.Find(layer.Id)?.Pixels)) { Pixels.Invalidate(old); old.Dispose(); }
        Invalidate(Geometry.Union(before, AffectedArea(layer)));
    }

    private static void ReplaceTextAppearance(Layer layer, TextStyle style, SKBitmap pixels, bool resizeLegacyMask = true)
    {
        var t = layer.Transform;
        var old = layer.Pixels!;
        var originalStyle = layer.Text;
        if (style.Path != null && originalStyle is { Path: not null })
        {
            var offset = TextLayout.PathOriginFor(style) - TextLayout.PathOriginFor(originalStyle);
            var map = SKMatrix.CreateTranslation(offset.X, offset.Y).PostConcat(layer.Matrix);
            var pathMask = layer.Mask == null ? (SKMatrix?)null : layer.MaskMatrix;
            layer.Transform = LayerTransform.FromMatrix(map, pixels.Width, pixels.Height);
            layer.Pixels = pixels;
            if (layer.Name == originalStyle.LayerName()) layer.Name = style.LayerName();
            layer.Text = style;
            if (pathMask is { } maskMatrix && layer.MaskMatrix != maskMatrix) layer.PlaceMask(maskMatrix);
            return;
        }
        double scaleX = t.Width / old.Width, scaleY = t.Height / old.Height;
        var unit = style.IsBox ? 0f : style.Alignment switch { TextAlignment.Center => 0.5f, TextAlignment.Right => 1f, _ => 0f };
        var compactPoint = !style.IsBox && originalStyle is { IsBox: false, Path: null, IsVertical: false }
            && (style.UsesCompactFrame || originalStyle.UsesCompactFrame);
        SKPoint Anchor(TextStyle pointStyle, int width, int height) => style.IsVertical && !style.IsBox
            ? new(width, unit * height) : compactPoint ? TextLayout.PointOriginFor(pointStyle, unit) : new(unit * width, 0);
        var anchorBefore = layer.Matrix.MapPoint(Anchor(originalStyle ?? style, old.Width, old.Height));
        // A text layer is named after its text until someone names it by hand (or it is a copy); that name then stays.
        if (layer.Text == null || layer.Name == layer.Text.LayerName()) layer.Name = style.LayerName();
        layer.Text = style;
        layer.Pixels = pixels;
        layer.Transform = t with { Width = pixels.Width * scaleX, Height = pixels.Height * scaleY, Distort = null };
        var anchorAfter = layer.Matrix.MapPoint(Anchor(style, pixels.Width, pixels.Height));
        var moved = layer.Transform with { X = layer.Transform.X + anchorBefore.X - anchorAfter.X, Y = layer.Transform.Y + anchorBefore.Y - anchorAfter.Y };
        // Freshly drawn glyphs are only sharp when they sit on the pixel grid at their own size.
        if (moved.Rotation == 0 && Math.Abs(moved.Width - pixels.Width) < 0.01 && Math.Abs(moved.Height - pixels.Height) < 0.01)
            moved = moved with { X = Math.Round(moved.X), Y = Math.Round(moved.Y), Width = pixels.Width, Height = pixels.Height };
        layer.Transform = moved;
        if (resizeLegacyMask && layer.MaskTransform == null && layer.Mask is { } mask && (mask.Width != pixels.Width || mask.Height != pixels.Height))
            layer.Mask = Resample(mask, pixels.Width, pixels.Height);
    }

    // Only RenderView consults this replacement. Save, export, undo and the active draft keep their original state.
    private Layer? fontSample;
    public void ShowFontSample(Layer original, TextStyle style, SKBitmap pixels)
    {
        ClearFontSample();
        var copy = original.Clone();
        ReplaceTextAppearance(copy, style, pixels);
        fontSample = copy;
        NotifyCanvasChanged(Geometry.Union(AffectedArea(original), AffectedArea(copy)));
    }

    public void ClearFontSample()
    {
        if (fontSample is not {} sample) return;
        fontSample = null;
        var area = AffectedArea(sample);
        if (document.Find(sample.Id) is {} live) area = Geometry.Union(area, AffectedArea(live));
        NotifyCanvasChanged(area);
        if (sample.Pixels is {} pixels) { Pixels.Invalidate(pixels); pixels.Dispose(); }
    }

    /// <summary>After scaling, text is redrawn at the matching font size instead of being stretched.</summary>
    private void RescaleText(Layer layer)
    {
        if (layer.Text is not { Path: null } style || layer.Pixels is not { } pixels) return;
        double factorX = layer.Transform.Width / pixels.Width, factorY = layer.Transform.Height / pixels.Height;
        double blockScale = style.IsVertical ? factorX : factorY, inlineScale = style.IsVertical ? factorY : factorX;
        if (Math.Abs(blockScale - 1) < 0.01 && (!style.IsBox || Math.Abs(inlineScale - 1) < 0.01) || layer.Transform.Distort != null) return;
        var resized = style.IsBox ? style.Scaled(factorX, factorY) : style.Scaled(blockScale);
        var center = layer.Transform.Center;
        var rendered = RenderWorkingText(resized);
        layer.Text = resized;
        layer.Transform = layer.Transform with { X = center.X - rendered.Width / 2.0, Y = center.Y - rendered.Height / 2.0, Width = rendered.Width, Height = rendered.Height };
        ReplaceLivePixels(layer, rendered);
    }

    // ---- Editing on the canvas ------------------------------------------------------------------------------------

    /// <summary>The topmost visible text layer whose box holds the point; the gaps between letters count too.</summary>
    public Layer? TextLayerAt(SKPoint point)
    {
        foreach (var layer in document.AllLayers().Reverse())
        {
            if (layer.Text == null || layer.Pixels == null || !document.IsEffectivelyVisible(layer) || !layer.Matrix.TryInvert(out var inverse)) continue;
            var local = inverse.MapPoint(point);
            if (local.X < 0 || local.Y < 0 || local.X > layer.Pixels.Width || local.Y > layer.Pixels.Height) continue;
            if (layer.Text.Path == null || Pixels.ContentBounds(layer.Pixels).Contains((int)local.X, (int)local.Y)) return layer;
        }
        return null;
    }

    /// <summary>
    /// Starts new point text at a clicked document point: no box of its own, so what is typed decides how big the layer
    /// is. The click lands on the first baseline, as Photoshop's does, so the letters rise from where the pointer was.
    /// </summary>
    public TextEditor BeginText(SKPoint at, bool vertical = false)
    {
        FinishText();
        var style = TextDefaults.AsDefaults() with { IsVertical = vertical, Color = (uint)Foreground | 0xFF000000 };
        var layout = new TextLayout(style);
        var anchor = style.UsesCompactFrame ? new SKPoint(at.X, at.Y - layout.Lines[0].Baseline)
            : vertical ? at - layout.LocalPoint(TextLayout.Padding, layout.Lines[0].Baseline) + new SKPoint(TextLayout.Padding, TextLayout.Padding)
            : new(at.X, at.Y - layout.Ascent);
        var layer = AddText(anchor, style, commit: false);
        return OpenTextEditor(layer, isNew: true);
    }

    /// <summary>Starts new paragraph text that wraps inside a dragged-out box.</summary>
    public TextEditor BeginText(SKRect box, bool vertical = false)
    {
        FinishText();
        var style = (TextDefaults.AsDefaults() with
        {
            IsVertical = vertical, Color = (uint)Foreground | 0xFF000000,
            BoxWidth = Math.Max(TextStyle.MinBox, Math.Round(box.Width)), BoxHeight = Math.Max(TextStyle.MinBox, Math.Round(box.Height))
        }).Clamped();
        var padding = style.UsesCompactFrame ? 0 : TextLayout.Padding;
        var layer = AddText(new SKPoint(box.Left + padding, box.Top + padding), style, commit: false);
        return OpenTextEditor(layer, isNew: true);
    }

    public bool CanCreateTextOnPath(Layer layer) =>
        layer is { Shape: not null, Pixels: not null, HasWarp: false }
        && layer.Matrix.Persp0 == 0 && layer.Matrix.Persp1 == 0
        && (layer.Shape.Path == null || layer.Shape.Path.Nodes.Skip(1).All(n => !n.StartsContour && !n.StartsUnion));

    /// <summary>Finds the topmost visible vector contour hit in document space.</summary>
    public (Layer Layer, double Start)? TextPathSourceAt(SKPoint point, float tolerance)
    {
        foreach (var layer in document.AllLayers().Reverse())
        {
            if (!CanCreateTextOnPath(layer) || !document.IsEffectivelyVisible(layer)
                || EditableShapePath(layer) is not { } outline || layer.Pixels is not { } pixels) continue;
            var matrix = SKMatrix.CreateScale(pixels.Width, pixels.Height).PostConcat(layer.Matrix);
            var (segment, t) = outline.NearestSegment(matrix, point, tolerance);
            if (segment >= 0) return (layer, segment + t);
        }
        return null;
    }

    /// <summary>Starts a text layer on a copy of a shape's outline in document coordinates.</summary>
    public Layer? BeginTextOnPath(Layer shape, double start = 0)
    {
        if (!CanCreateTextOnPath(shape) || document.Find(shape.Id) != shape
            || EditableShapePath(shape) is not { } outline || shape.Pixels is not { } source) return null;
        FinishText();
        var matrix = shape.Matrix;
        SKPoint Point(double x, double y) => matrix.MapPoint((float)(x * source.Width), (float)(y * source.Height));
        BezierNode Map(BezierNode n)
        {
            var at = Point(n.X, n.Y); var incoming = Point(n.InX, n.InY); var outgoing = Point(n.OutX, n.OutY);
            return new(at.X, at.Y, incoming.X, incoming.Y, outgoing.X, outgoing.Y);
        }
        var path = new TextPath(outline with { Nodes = outline.Nodes.Select(Map).ToArray() }).WithStart(start);
        if (!path.IsValid()) return null;
        var style = TextDefaults.AsDefaults() with { Path = path, Color = (uint)Foreground | 0xFF000000 };
        var layout = new TextLayout(style);
        if (!DocumentLimits.FitsSurface(layout.Width, layout.Height, document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4))
            return null;
        var layer = Layer.Raster(style.LayerName(), layout.Render(document.WorkingDepth, document.Profile), layout.PathOrigin.X, layout.PathOrigin.Y);
        layer.Text = style;
        SelectLayer(shape.Id);
        Begin("Text on Path");
        InsertAndReflow(layer);
        Invalidate(AffectedArea(layer));
        OpenTextEditor(layer, isNew: true);
        return layer;
    }

    /// <summary>Opens an existing text layer for typing. Returns null for anything that is not live text.</summary>
    public TextEditor? EditText(Layer layer)
    {
        if (layer.Text == null || layer.Pixels == null || PixelsLocked(layer) || document.Find(layer.Id) != layer) return null;
        if (TextEdit != null && textLayer == layer) return TextEdit;
        FinishText();
        SelectLayer(layer.Id);
        Begin("Edit Text");
        return OpenTextEditor(layer, isNew: false);
    }

    private TextEditor OpenTextEditor(Layer layer, bool isNew)
    {
        textLayer = layer;
        textIsNew = isNew;
        textOriginal = layer.Text;
        EditingMask = false;
        var editor = new TextEditor(layer.Text!);
        editor.Changed += SyncTextLayer;
        TextEdit = editor;
        tool = layer.Text!.Path != null ? Tool.TextOnPath : layer.Text.IsVertical ? Tool.VerticalText : Tool.Text;
        LayersChanged?.Invoke();
        return editor;
    }

    private void SyncTextLayer()
    {
        if (TextEdit is not { } editor || textLayer is not { } layer || document.Find(layer.Id) != layer) return;
        if (layer.Text != editor.Style) SetText(layer, editor.Style);
        TextChanged?.Invoke();
    }

    /// <summary>Raised while typing, after the layer has been redrawn, and when the caret moves: the bar's color follows the letter at the caret.</summary>
    public event Action? TextChanged;

    /// <summary>
    /// Ends the open text edit, keeping what was typed. New text that is still empty is thrown away, and an edit that
    /// changed nothing leaves no undo step. Returns false when no edit was open.
    /// </summary>
    public bool FinishText()
    {
        if (TextEdit is not { } editor || textLayer is not { } layer) return false;
        editor.EndPathStartDrag(keep: false);
        var (isNew, original) = (textIsNew, textOriginal);
        CloseTextEditor();
        var style = editor.Style;
        if (isNew && style.Text.Trim().Length == 0) Cancel();
        else if (!isNew && style == original) Cancel();
        else
        {
            if (document.Find(layer.Id) == layer && layer.Text != style) SetText(layer, style);
            Commit();
            TextDefaults = style.AsDefaults() with { CompactFrame = TextDefaults.CompactFrame };
        }
        InvalidateAll();
        LayersChanged?.Invoke();
        return true;
    }

    /// <summary>Ends the open text edit and puts the layer back as it was (removing a new one).</summary>
    public void CancelText()
    {
        if (TextEdit == null) return;
        CloseTextEditor();
        Cancel();
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    private void CloseTextEditor()
    {
        if (TextEdit is { } editor) editor.Changed -= SyncTextLayer;
        TextEdit = null;
        textLayer = null;
        textOriginal = null;
    }

    /// <summary>
    /// The style the Type tool's bar shows and edits: the text being typed, otherwise the active text layer (which
    /// this opens for editing), otherwise the defaults new text will take.
    /// </summary>
    public TextStyle CurrentTextStyle => TextEdit?.Style ?? ActiveLayer?.Text ?? TextDefaults;

    private const string StyleEditName = "Change Text Style";
    /// <summary>The last bar change made to a text layer that was not open for typing, and the revision it left.</summary>
    private (Guid LayerId, int Revision)? styleEdit;

    /// <summary>
    /// Changes a setting in the Type tool's bar: of the text being typed, otherwise of the active text layer, otherwise
    /// of the defaults new text takes. A text layer is restyled in place, without opening it for typing: the bar's
    /// field keeps the keyboard, and the change is only to the style, so nothing selects the text. Every keystroke in
    /// a field is a change of its own, so a run of them on one layer undoes as one step.
    /// </summary>
    public TextStyle InspectedTextStyle => TextEdit is { } e ? e.Style.WithFormat(e.Style.FormatAt(e.HasSelection ? e.SelectionStart : Math.Max(0, e.Caret - 1))) : CurrentTextStyle;

    public void FormatText(Func<TextStyle, TextStyle> change, bool paragraph = false, bool block = false)
    {
        var edit = TextEdit;
        ChangeTextStyle(style => style.FormatRange(block ? 0 : edit?.SelectionStart ?? 0, block ? 0 : edit?.SelectionEnd ?? 0, change, paragraph));
    }

    public void ChangeTextStyle(Func<TextStyle, TextStyle> change)
    {
        if (TextEdit is { } editor) { editor.ChangeStyle(change); return; }
        if (ActiveLayer is not { Text: { } current } live) { TextDefaults = change(TextDefaults).Clamped().AsDefaults(); return; }
        if (PixelsLocked(live)) return;
        var selection = SelectedRoots();
        if (selection.Count > 1 && selection.All(l => l.Text != null))
        {
            if (selection.Any(PixelsLocked)) return;
            var changes = selection.Select(l => (Layer: l, Style: change(l.Text!).Clamped()))
                .Where(item => item.Style != item.Layer.Text).ToArray();
            if (changes.Length == 0) return;
            Apply(StyleEditName, () =>
            {
                foreach (var item in changes) SetText(item.Layer, item.Style);
            });
            styleEdit = null;
            TextChanged?.Invoke();
            return;
        }
        var style = change(current).Clamped();
        if (style == current) return;
        Apply(StyleEditName, () => SetText(live, style));
        // Exactly one revision on: the commit above, with no other edit (or undo) between the two changes.
        if (styleEdit is { } last && last.LayerId == live.Id && last.Revision == Revision - 1) FoldLastStep(StyleEditName);
        styleEdit = (live.Id, Revision);
        TextDefaults = style.AsDefaults() with { CompactFrame = TextDefaults.CompactFrame };
        TextChanged?.Invoke();
    }

    /// <summary>The color the Type bar's swatch shows: the letter at the caret while typing, otherwise the style's own.</summary>
    public uint CurrentTextColor => TextEdit?.ColorAtCaret ?? CurrentTextStyle.Color;

    public VectorGradient? CurrentTextGradient => TextEdit is { } edit
        ? edit.Style.GradientAt(edit.HasSelection ? edit.SelectionStart : Math.Max(0, edit.Caret - 1))
        : CurrentTextStyle.FillGradient;

    public double CurrentTextSize => TextEdit?.SizeAtCaret ?? CurrentTextStyle.Size;
    public void SetTextSize(double size)
    {
        if (TextEdit is { } editor) { editor.SetSize(size); return; }
        ChangeTextStyle(st => st.WithSize(size, 0, 0));
    }

    /// <summary>The face at the selected letters' first while typing, the text's own otherwise.</summary>
    public TextFace CurrentTextFace => TextEdit?.FaceAtCaret ?? CurrentTextStyle.Face;

    /// <summary>The family the Type bar's font menu shows: null while the selected letters mix families, so the menu can say so.</summary>
    public string? CurrentUniformTextFamily => TextEdit != null ? TextEdit.UniformFamilyInSelection : CurrentTextStyle.FontFamily;

    public TextFace? CurrentUniformTextFace => TextEdit != null ? TextEdit.UniformFaceInSelection : CurrentTextStyle.UniformFaceIn(0, CurrentTextStyle.Text.Length);

    /// <summary>
    /// A font family or style change in the Type bar: on the selected letters of the text being typed (all of them
    /// when nothing is selected), or on the whole of a selected text layer, or on the next text.
    /// </summary>
    public void SetTextFace(Func<TextFace, TextFace> change)
    {
        if (TextEdit is { } editor) { editor.SetFace(change); return; }
        ChangeTextStyle(st => st.WithFace(change, 0, 0));
    }

    /// <summary>
    /// A color picked in the Type bar (or as the foreground while typing): paints the selected letters of the text
    /// being typed, or all of the text when nothing is selected or no text is open, which drops its per-letter colors.
    /// </summary>
    public void SetTextColor(uint color) => SetTextPaint(color, null);

    public void SetTextPaint(uint color, VectorGradient? gradient)
    {
        if (TextEdit is { } editor) { editor.SetPaint(color, gradient); return; }
        ChangeTextStyle(st => st.WithPaint(color, gradient, 0, 0));
    }

    /// <summary>Puts back the colors the text had when a picker opened, letter for letter as long as the wording is still the same.</summary>
    public void RestoreTextColors(TextStyle original) =>
        ChangeTextStyle(st => st with { Color = original.Color, FillGradient = original.FillGradient, ColorRuns = original.Text == st.Text ? original.ColorRuns : null });

    /// <summary>
    /// Shows a style on a text layer that is not open for typing while a dialog is still choosing it. Call between a
    /// <see cref="Begin"/> and a <see cref="Cancel"/>: the dialog's outcome then goes through
    /// <see cref="ChangeTextStyle"/> like any bar change, so the preview itself leaves no undo step.
    /// </summary>
    public void PreviewTextStyle(Layer layer, Func<TextStyle, TextStyle> change)
    {
        if (!HasPendingEdit || TextEdit != null || layer.Text is not { } current || document.Find(layer.Id) != layer) return;
        var selection = SelectedRoots();
        if (selection.Count > 1 && selection.Contains(layer) && selection.All(l => l.Text != null))
        {
            if (selection.Any(PixelsLocked)) return;
            foreach (var target in selection)
                SetText(target, change(target.Text!).Clamped());
        }
        else
        {
            var style = change(current).Clamped();
            if (style == current) return;
            SetText(layer, style);
        }
        TextChanged?.Invoke();
    }

    /// <summary>
    /// Resizes the open text's box (turning point text into a box of that size first), in layer pixels. The point of
    /// the layer at the anchor fractions (0 to 1 across its pixels) stays where it is, so dragging one edge leaves the
    /// opposite one in place.
    /// </summary>
    public void SetTextBox(double width, double height, double anchorX = 0, double anchorY = 0)
    {
        if (TextEdit is not { Style.Path: null } editor || textLayer is not { Pixels: { } old } layer) return;
        var before = layer.Matrix.MapPoint((float)(anchorX * old.Width), (float)(anchorY * old.Height));
        editor.ChangeStyle(s => s with { BoxWidth = Math.Max(TextStyle.MinBox, Math.Round(width)), BoxHeight = Math.Max(TextStyle.MinBox, Math.Round(height)) });
        if (layer.Pixels is not { } pixels || (anchorX == 0 && anchorY == 0)) return;
        var after = layer.Matrix.MapPoint((float)(anchorX * pixels.Width), (float)(anchorY * pixels.Height));
        if (Math.Abs(after.X - before.X) < 1e-3 && Math.Abs(after.Y - before.Y) < 1e-3) return;
        var area = AffectedArea(layer);
        layer.Transform = layer.Transform with { X = layer.Transform.X + before.X - after.X, Y = layer.Transform.Y + before.Y - after.Y };
        Invalidate(Geometry.Union(area, AffectedArea(layer)));
    }

    /// <summary>Paints a text layer's letters in a color, keeping it editable text. Used by Fill with Foreground/Background.</summary>
    public bool RecolorText(Layer layer, SKColor color)
    {
        if (layer.Text is not { } style) return false;
        var tinted = style.WithColor((uint)color, 0, 0);
        if (tinted == style) return true;
        if (TextEdit != null && textLayer == layer) { TextEdit.ChangeStyle(_ => tinted); return true; }
        Apply("Fill Text", () => SetText(layer, tinted));
        LayersChanged?.Invoke();
        return true;
    }
}
