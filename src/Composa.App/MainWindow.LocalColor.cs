using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly Canvas colorOverlay = new() { IsVisible = false };
    private Action<bool>? finishColor;
    private Action<SKColor>? sampleColor;
    private Control? colorAnchor;

    private sealed class ColorEdit(MainWindow window, EditorSession target, string? history)
    {
        private readonly int revision = target.Revision;
        private readonly Guid? layer = target.ActiveLayer?.Id;
        private readonly HashSet<Guid> selected = target.Document.SelectedLayerIds.ToHashSet();
        private readonly object? text = target.TextEdit;
        private readonly (bool, bool, string?, Composa.Model.RgbChannels) plane =
            (target.IsEditingMask, target.IsEditingSmartFilterMask, target.EditingAlphaChannel, target.EditingRgbChannels);
        private readonly object document = target.Document;
        private bool began, closed;
        public bool Current => !closed && window.session == target && target.Document == document &&
            target.Revision == revision && target.ActiveLayer?.Id == layer && target.TextEdit == text &&
            plane == (target.IsEditingMask, target.IsEditingSmartFilterMask, target.EditingAlphaChannel, target.EditingRgbChannels) &&
            selected.SetEquals(target.Document.SelectedLayerIds) && (!began || target.IsInteracting);

        public void Preview(Action change)
        {
            if (!Current) return;
            if (!began && history != null)
            {
                if (target.IsInteracting) return;
                target.BeginCanvasPropertyEdit(history);
                began = true;
            }
            change();
        }

        public void Finish(bool accept, Action<bool>? completed)
        {
            var current = Current;
            closed = true;
            if (began && target.Revision == revision && target.Document == document && target.IsInteracting)
            {
                // A programmatic selection change has already moved the user's focus.
                // Restoring a document snapshot here would also restore the old selection.
                if (accept || !current) target.Commit();
                else target.Cancel();
                target.NotifyLayersChanged();
            }
            if (current) completed?.Invoke(accept);
        }
    }

    private bool CanPickColor => session != null && finishColor == null && finishFilterWorkspace == null &&
        !IsDragging && (!session.IsInteracting || session.IsEditingText || session.Tool == Tool.Gradient);

    private WorkingColorPicker ColorPicker(EditorSession target, SKColor initial) =>
        new(initial, target.Document.Profile, DisplayProfile, compact: true, colorMode: target.Document.ColorMode);

    private Task PickColor(bool foreground) =>
        PickToolColor(foreground ? foregroundSwatch : backgroundSwatch, foreground, textSwatch: false);

    private Task PickToolColor(Control anchor, bool foreground, bool textSwatch)
    {
        if (!CanPickColor || session is not { } target) return Task.CompletedTask;
        var typing = foreground ? target.TextEdit : null;
        var layer = foreground && typing == null && (textSwatch || RailTool(target.Tool) == Tool.Text) &&
            !target.IsEditingMask && !target.IsEditingChannel && target.ActiveLayer is { Text: not null } active &&
            !target.PixelsLocked(active) && target.SelectedRoots().All(l => l.Text != null && !target.PixelsLocked(l)) ? active : null;
        var original = target.CurrentTextStyle;
        var edit = new ColorEdit(this, target, layer != null ? "Change Text Style" : null);
        var first = textSwatch ? new SKColor(target.CurrentTextColor) : foreground ? target.Foreground : target.Background;
        if (textSwatch)
        {
            var ink = (uint)first;
            var gradient = target.CurrentTextGradient;
            var content = VectorPaintDialog.Build(this, "Text", ink, gradient, (color, fill) => edit.Preview(() =>
            {
                ink = fill == null ? color | 0xFF000000 : color;
                gradient = fill;
                if (typing != null) typing.PreviewColor(original, ink, gradient);
                else if (layer != null) target.PreviewTextStyle(layer, st => st.WithPaint(ink, gradient, 0, 0));
                if (anchor is ColorSwatch swatch) swatch.Background = PaintSwatchBrush(target, ink, gradient);
                if (gradient == null) foregroundSwatch.Background = new SolidColorBrush(new SKColor(ink).ToDisplay(target.Document.Profile, DisplayProfile));
            }), true, out var sample);
            return ShowLocalColor(anchor, "Text Color", content, sample, edit, accepted =>
            {
                typing?.FinishColor(original, accepted);
                if (!accepted) return;
                if (gradient == null) target.Foreground = new SKColor(ink);
                if (typing == null && target.ActiveLayer?.Text == null) target.SetTextPaint(ink, gradient);
            }, PaintLayout.Width);
        }
        var picker = ColorPicker(target, first);
        picker.Changed += color => edit.Preview(() =>
        {
            if (typing != null) typing.PreviewColor(original, (uint)color);
            else if (layer != null) target.PreviewTextStyle(layer, st => st.WithColor((uint)color, 0, 0));
            var paint = new SolidColorBrush(color.ToDisplay(target.Document.Profile, DisplayProfile));
            (foreground ? foregroundSwatch : backgroundSwatch).Background = paint;
            if (anchor is ColorSwatch swatch) swatch.Background = paint;
        });
        return ShowLocalColor(anchor, foreground ? "Foreground Color" : "Background Color",
            picker, picker.Set, edit, accepted =>
            {
                if (typing != null) typing.FinishColor(original, accepted);
                if (!accepted) return;
                if (foreground) target.Foreground = picker.Color;
                else target.Background = picker.Color;
            });
    }

    private Task ShowLocalColor(Control anchor, string title, Control content, Action<SKColor> sample, ColorEdit edit,
        Action<bool>? completed = null, double width = 272)
    {
        var target = session!;
        var priorFocus = FocusManager?.GetFocusedElement() as Control;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = Ui.TextButton("Cancel", () => finishColor?.Invoke(false));
        var apply = Ui.TextButton("Apply", () => finishColor?.Invoke(true), accent: true);
        foreach (var button in new[] { cancel, apply })
        {
            button.Height = PanelParameter.ControlHeight;
            button.MinHeight = 0;
            button.Padding = Palette.CapsuleTextPadding;
        }
        var footer = Ui.Row(8, cancel, apply);
        footer.HorizontalAlignment = HorizontalAlignment.Right;
        var scroll = new ScrollViewer
        {
            Name = "ColorPickerScroll", HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content
        };
        var panel = new Grid { Name = "LocalColorPicker", RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8 };
        var pipette = Ui.IconButton(Icons.Eyedropper, "Sample a color from the canvas", () =>
        {
            if (!edit.Current) return;
            sampleColor = sample;
            canvas.SetFilterPicker(true);
            colorOverlay.IsVisible = false;
            canvas.Focus();
        }, 16);
        pipette.Name = "LocalColorEyedropper";
        pipette.MinHeight = 0;
        pipette.Width = pipette.Height = 26;
        pipette.Padding = default;
        panel.Children.Add(PaintLayout.Columns("*,Auto", 8, Ui.Label(Locale.T(title), weight: FontWeight.SemiBold), pipette));
        Grid.SetRow(scroll, 1);
        Grid.SetRow(footer, 2);
        panel.Children.Add(scroll);
        panel.Children.Add(footer);
        var card = new Border
        {
            Name = "ColorPickerCard", Background = Palette.Panel,
            Padding = new Thickness(12), CornerRadius = Palette.MenuRadius,
            BoxShadow = Palette.PopupShadow, Width = width + 26, Child = panel, Focusable = true
        };
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
        void Position(object? sender, EventArgs args)
        {
            if (!edit.Current || anchor.TranslatePoint(default, colorOverlay) is not { } at)
            {
                Close(true);
                return;
            }
            var area = colorOverlay.Bounds.Size;
            if (area.Width <= 0 || area.Height <= 0) return;
            card.MaxHeight = Math.Max(1, area.Height - 16);
            var w = card.Width;
            var h = card.Bounds.Height;
            var toolbar = toolOptionsHost.IsVisualAncestorOf(anchor);
            double x = toolbar ? at.X - w / 2 : at.X + anchor.Bounds.Width + 8;
            double y = toolbar ? at.Y + anchor.Bounds.Height + 8 : at.Y - 16;
            if (!toolbar && x + w > area.Width - 8) x = at.X - w - 8;
            if (inspectorHost.IsVisualAncestorOf(anchor) && inspectorHost.TranslatePoint(default, colorOverlay) is { } edge)
                x = edge.X > area.Width / 2 ? edge.X - w - 8 : edge.X + inspectorHost.Bounds.Width + 8;
            if (area.Width < 700 && h > area.Height - at.Y - anchor.Bounds.Height && toolbar && at.X < area.Width / 2)
                x = at.X + anchor.Bounds.Width + 8;
            x = Math.Clamp(x, 8, Math.Max(8, area.Width - w - 8));
            y = Math.Clamp(y, 8, Math.Max(8, area.Height - h - 8));
            // Keep the edited text visible while judging a colour. Prefer the smallest
            // displacement that still leaves the source swatch accessible.
            if (target.TextEditLayer is { } text && h > 0)
            {
                var b = text.Bounds;
                var start = canvas.TranslatePoint(canvas.ToScreen(new(b.Left, b.Top)), colorOverlay);
                var end = canvas.TranslatePoint(canvas.ToScreen(new(b.Right, b.Bottom)), colorOverlay);
                if (start is { } a && end is { } z && new Rect(x, y, w, h).Intersects(new Rect(a, z)))
                {
                    var source = new Rect(at, anchor.Bounds.Size);
                    var origin = new Point(x, y);
                    var best = double.PositiveInfinity;
                    void Consider(double left, double top)
                    {
                        if (left < 8 || top < 8 || left + w > area.Width - 8 || top + h > area.Height - 8 ||
                            new Rect(left, top, w, h).Intersects(source)) return;
                        var distance = Math.Abs(left - origin.X) + Math.Abs(top - origin.Y);
                        if (distance >= best) return;
                        (x, y, best) = (left, top, distance);
                    }
                    Consider(z.X + 8, origin.Y);
                    Consider(a.X - w - 8, origin.Y);
                    Consider(origin.X, z.Y + 8);
                    Consider(origin.X, a.Y - h - 8);
                }
            }
            Avalonia.Controls.Canvas.SetLeft(card, x);
            Avalonia.Controls.Canvas.SetTop(card, y);
        }
        void Validate()
        {
            if (!edit.Current) Close(true);
        }
        void Close(bool accept)
        {
            if (finishColor != Close) return;
            if (finishPropertiesSubEditor == Close) finishPropertiesSubEditor = null;
            finishColor = null;
            if (sampleColor != null) canvas.SetFilterPicker(false);
            sampleColor = null;
            colorAnchor = null;
            LayoutUpdated -= Position;
            target.LayersChanged -= Validate;
            target.HistoryChanged -= Validate;
            target.ChannelsChanged -= Validate;
            if (accept && FocusManager?.GetFocusedElement() is PaintValueField field) field.CommitValue();
            edit.Finish(accept, completed);
            colorOverlay.Children.Clear();
            colorOverlay.IsVisible = false;
            if (session == target)
            {
                UpdateColors();
                refreshOptions?.Invoke();
                if (target.IsEditingText || priorFocus?.IsEffectivelyVisible != true || !priorFocus.Focus()) canvas.Focus();
            }
            done.TrySetResult();
        }
        if (finishFilterWorkspace != null) finishPropertiesSubEditor = Close;
        finishColor = Close;
        colorAnchor = anchor;
        colorOverlay.Children.Add(card);
        colorOverlay.IsVisible = true;
        LayoutUpdated += Position;
        target.LayersChanged += Validate;
        target.HistoryChanged += Validate;
        target.ChannelsChanged += Validate;
        card.Focus();
        return done.Task;
    }

    private void ReturnFromColorSample()
    {
        if (sampleColor == null) return;
        sampleColor = null;
        canvas.SetFilterPicker(false);
        colorOverlay.IsVisible = true;
        colorOverlay.Children[0].Focus();
    }

    private void LocalColorKey(KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Enter) ||
            colorOverlay.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.IsDropDownOpen)) return;
        e.Handled = true;
        if (sampleColor != null) { ReturnFromColorSample(); return; }
        // Commit the focused entry on focus loss, leaving the palette itself as the
        // next Enter target. This also handles the in-place editor of a gradient slider.
        if (e.Key == Key.Enter && e.Source is TextBox)
        {
            colorOverlay.Children[0].Focus();
            return;
        }
        finishColor?.Invoke(e.Key == Key.Enter);
    }

    private void LocalColorPointer(object? sender, PointerPressedEventArgs e)
    {
        if (finishColor == null || e.Source is not Visual source || TopLevel.GetTopLevel(source) != this ||
            colorOverlay.IsVisualAncestorOf(source) || source is ComboBoxItem || source.FindAncestorOfType<ComboBoxItem>() != null ||
            colorOverlay.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.IsDropDownOpen)) return;
        if (sampleColor is { } sampleOnce && source == canvas &&
            e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed && session is { } target)
        {
            e.Handled = true;
            var p = canvas.ToDocument(e.GetPosition(canvas));
            int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
            if (target.Document.Bounds.Contains(x, y) && target.SampleColor(x, y) is { Alpha: > 0 } sample)
                sampleOnce(sample);
            ReturnFromColorSample();
            return;
        }
        if (source == colorAnchor) e.Handled = true;
        finishColor(true);
    }
}
