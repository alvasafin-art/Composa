using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>Modal windows block the editor. Temporarily show its canvas inside the
/// picker, leaving the current draft, focus scope and parent transaction intact.</summary>
internal static class DialogCanvasSampler
{
    internal static MainWindow? Editor(Window owner)
    {
        for (Window? window = owner; window != null; window = window.Owner as Window)
            if (window is MainWindow editor) return editor;
        return null;
    }

    internal static Func<bool> Attach(Window owner, StackPanel body, string title, RgbProfile profile, Action<SKColor> choose)
    {
        // Enter in a field commits that value first. A subsequent Enter on the
        // palette accepts the whole edit in both flyouts and modal windows.
        body.Focusable = true;
        body.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.Source is not TextBox) return;
            e.Handled = true;
            body.Focus();
        }, RoutingStrategies.Tunnel);
        var heading = Ui.Label(Locale.T(title), weight: FontWeight.SemiBold);
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        if (Editor(owner) is not { Session: { } target } editor)
        {
            body.Children.Insert(0, heading);
            return static () => false;
        }
        var document = target.Document;
        bool Current() => editor.Session == target && target.Document == document;
        var open = Ui.IconButton(Icons.Eyedropper, "Eyedropper", () => { });
        open.Name = "DialogColorEyedropper";
        open.Padding = default;
        open.MinWidth = open.Width = open.MinHeight = open.Height = 28;
        body.Children.Insert(0, PaintLayout.Columns("*,Auto", 6, heading, open));
        var controls = body.Children.ToArray();
        Control? sampling = null;
        bool Restore()
        {
            if (sampling == null) return false;
            body.Children.Remove(sampling);
            sampling = null;
            foreach (var control in controls) control.IsVisible = true;
            open.Focus();
            return true;
        }
        open.Click += (_, _) =>
        {
            if (sampling != null || !Current()) return;
            var surface = new SampleView(target, editor.DisplayProfile, Current, color =>
            {
                if (sampling == null || !Current()) return;
                Restore();
                choose(document.Profile.ConvertColor(color, profile));
            })
            {
                Name = "DialogCanvasSample",
                Height = Math.Clamp(body.Bounds.Height - 65, 140, 340)
            };
            var back = Ui.IconButton(Icons.ChevronLeft, "Back to editor", () => Restore());
            var zoomOut = Ui.IconButton(Icons.ZoomOut, "Zoom Out", () => surface.Zoom(.5));
            var zoomIn = Ui.IconButton(Icons.ZoomIn, "Zoom In", () => surface.Zoom(2));
            var fit = Ui.TextButton("Fit", surface.Fit);
            fit.MinHeight = fit.Height = 28;
            fit.Name = "DialogSampleFit";
            foreach (var button in new[] { back, zoomOut, zoomIn })
            {
                button.MinWidth = button.Width = button.MinHeight = button.Height = 28;
                button.Padding = default;
            }
            var hint = PaintLayout.Caption(Locale.T("Click the canvas to sample"));
            hint.TextWrapping = TextWrapping.Wrap;
            sampling = Ui.Column(5, PaintLayout.Columns("Auto,*,Auto", 4, back,
                Ui.Label(Locale.T("Eyedropper"), weight: FontWeight.SemiBold),
                Ui.Row(3, zoomOut, fit, zoomIn)),
                new Border { CornerRadius = Palette.FieldRadius, ClipToBounds = true, Child = surface }, hint);
            foreach (var control in controls) control.IsVisible = false;
            body.Children.Add(sampling);
            surface.Focus();
        };
        body.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (sampling == null || e.Key is not (Key.Escape or Key.Enter)) return;
            e.Handled = true;
            Restore();
        }, RoutingStrategies.Tunnel);
        return Restore;
    }

    // Render only the preview viewport. Sample the original document coordinate,
    // never a scaled screen color, a checker tile, a handle or an overlay.
    internal sealed class SampleView : Control
    {
        private readonly EditorSession target;
        private readonly RgbProfile display;
        private readonly Func<bool> current;
        private readonly Action<SKColor> choose;
        private Bitmap? preview;
        private Rect frame;
        private double scale, zoom = 1;
        private Point origin;
        private Point? start;
        private Point startOrigin;

        internal SampleView(EditorSession target, RgbProfile display, Func<bool> current, Action<SKColor> choose)
        {
            this.target = target;
            this.display = display;
            this.current = current;
            this.choose = choose;
            Focusable = true;
            Cursor = new Cursor(StandardCursorType.Cross);
            SizeChanged += (_, _) => Fit();
            DetachedFromVisualTree += (_, _) => { preview?.Dispose(); preview = null; };
            PointerWheelChanged += (_, e) =>
            {
                Zoom(e.Delta.Y > 0 ? 2 : .5, e.GetPosition(this));
                e.Handled = true;
            };
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                start = e.GetPosition(this);
                startOrigin = origin;
                e.Pointer.Capture(this);
                e.Handled = true;
            };
            PointerMoved += (_, e) =>
            {
                if (start is not { } down || scale <= 0) return;
                var delta = e.GetPosition(this) - down;
                if (delta.X * delta.X + delta.Y * delta.Y < 9) return;
                origin = startOrigin - delta / scale;
                Refresh();
            };
            PointerReleased += (_, e) =>
            {
                if (start is not { } down) return;
                var at = e.GetPosition(this);
                start = null;
                e.Pointer.Capture(null);
                e.Handled = true;
                var delta = at - down;
                if (delta.X * delta.X + delta.Y * delta.Y < 9) Sample(at);
            };
            PointerCaptureLost += (_, _) => start = null;
        }

        internal void Fit()
        {
            zoom = 1;
            origin = default;
            Refresh();
        }

        private Point DocumentPoint(Point at) => origin + (at - frame.Position) / scale;

        internal void Zoom(double factor, Point? at = null)
        {
            if (scale <= 0) return;
            var point = at ?? frame.Center;
            var before = DocumentPoint(point);
            var next = Math.Clamp(zoom * factor, 1, Math.Max(1, zoom * 16 / scale));
            if (next == zoom) return;
            zoom = next;
            LayoutFrame();
            origin += before - DocumentPoint(point);
            Refresh();
        }

        internal void Sample(Point at)
        {
            if (!current() || preview == null || !frame.Contains(at)) return;
            var p = DocumentPoint(at);
            int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
            if (target.Document.Bounds.Contains(x, y)) choose(target.SampleColor(x, y));
        }

        private void LayoutFrame()
        {
            var doc = target.Document;
            scale = zoom * Math.Min(Bounds.Width / doc.Width, Bounds.Height / doc.Height);
            var width = Math.Min(Bounds.Width, doc.Width * scale);
            var height = Math.Min(Bounds.Height, doc.Height * scale);
            frame = new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
        }

        private void Refresh()
        {
            if (!current() || Bounds.Width <= 0 || Bounds.Height <= 0) return;
            LayoutFrame();
            var doc = target.Document;
            origin = new Point(Math.Clamp(origin.X, 0, Math.Max(0, doc.Width - frame.Width / scale)),
                Math.Clamp(origin.Y, 0, Math.Max(0, doc.Height - frame.Height / scale)));
            var density = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            var w = Math.Max(1, (int)Math.Ceiling(frame.Width * density));
            var h = Math.Max(1, (int)Math.Ceiling(frame.Height * density));
            using var pixels = Pixels.NewWorkingColor(w, h, ColorDepth.Eight, display);
            target.RenderView(pixels, pixels.Info.Rect,
                new RenderView((float)(scale * density), new SKPoint((float)origin.X, (float)origin.Y)));
            preview?.Dispose();
            preview = Ui.ToAvaloniaBitmap(pixels, Math.Max(w, h), display);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Palette.Field, new Rect(Bounds.Size));
            if (preview != null) context.DrawImage(preview, frame);
        }
    }
}
