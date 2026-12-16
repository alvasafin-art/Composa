using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

/// <summary>A reduced, color-managed document view. Panning redraws only the frame; pixel edits coalesce
/// thumbnail refreshes, and a hidden/collapsed panel does no rendering. No document bitmap is borrowed by its image.</summary>
public sealed class NavigatorPanel : UserControl
{
    private readonly CanvasView canvas;
    private readonly NavigatorPreview preview;
    private readonly SliderField zoom;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
    private EditorSession? session;
    private bool attached, dirty = true;
    private Task? refresh;
    private SKBitmap? sample;
    private RgbProfile displayProfile = RgbProfile.Srgb;
    private (Rect Image, Rect Frame)? shownView;
    private (RgbChannels Visible, string? Alpha, bool Overlay)? channelView;
    internal int ThumbnailBuilds { get; private set; }

    public NavigatorPanel(CanvasView canvas)
    {
        this.canvas = canvas; preview = new(this) { Name = "NavigatorPreview", MinHeight = 36, ClipToBounds = true };
        zoom = new SliderField("Zoom", 100, 1, 6400, .1, "0.0") { Name = "NavigatorZoom", Width = double.NaN, Logarithmic = true };
        zoom.Changed += value => { if (!canvas.IsDragging) canvas.ZoomTo(value / 100); };
        var fit = Ui.TextButton("Fit", () => { if (!canvas.IsDragging) canvas.Fit(); }); fit.Name = "NavigatorFit";
        var actual = Ui.TextButton("100%", () => { if (!canvas.IsDragging) canvas.ZoomTo(1); }); actual.Name = "NavigatorActual";
        foreach (var action in new[] { fit, actual })
        {
            action.Classes.Add("flat");
            action.MinWidth = 48;
            action.Padding = new Thickness(8, 0);
            DockRow.SupportingAction(action, Palette.Subheading);
        }
        var buttons = PaintLayout.Columns("*,Auto,Auto", 6, zoom, fit, actual);
        buttons.Margin = new Thickness(14, 6, 10, 6);
        var body = new DockPanel(); DockPanel.SetDock(buttons, Dock.Bottom); body.Children.Add(buttons); body.Children.Add(preview); Content = body;
        timer.Tick += (_, _) =>
        {
            // Keep the queued refresh until the gesture releases the canvas.
            if (IsEffectivelyVisible && (canvas.IsDragging || canvas.IsNavigating || session?.IsStroking == true || session?.Transform != null)) return;
            timer.Stop();
            _ = RefreshThumbnail();
        };
        AttachedToVisualTree += (_, _) => { attached = true; Subscribe(); canvas.ViewChanged += ViewChanged; ViewChanged(); QueueRefresh(); };
        DetachedFromVisualTree += (_, _) => { attached = false; Unsubscribe(); canvas.ViewChanged -= ViewChanged; timer.Stop(); preview.Clear(); dirty = true; if (refresh == null) ReleaseSample(); };
    }

    public EditorSession? Session
    {
        get => session;
        set
        {
            if (session == value) return;
            Unsubscribe(); session = value; if (attached) Subscribe();
            channelView = ChannelView(); shownView = null; preview.Clear(); dirty = true; ViewChanged(); QueueRefresh();
        }
    }
    public RgbProfile DisplayProfile { get => displayProfile; set { if (displayProfile.Equals(value)) return; displayProfile = value; dirty = true; QueueRefresh(); } }
    private void Subscribe()
    { if (session != null) { session.CanvasChanged += CanvasChanged; session.LayersChanged += LayersChanged; session.ChannelsChanged += ChannelsChanged; } }
    private void Unsubscribe()
    { if (session != null) { session.CanvasChanged -= CanvasChanged; session.LayersChanged -= LayersChanged; session.ChannelsChanged -= ChannelsChanged; } }
    private void CanvasChanged(SKRectI? area) { dirty = true; QueueRefresh(); }
    private (RgbChannels, string?, bool)? ChannelView() => session is { } current
        ? (current.VisibleRgbChannels, current.EditingAlphaChannel, current.AlphaChannelOverlay) : null;

    private void ChannelsChanged()
    {
        channelView = ChannelView();
        CanvasChanged(null);
    }

    private void LayersChanged()
    {
        // A view-only layer selection does not affect the image, unless it exits alpha inspection.
        // Contiguous pixel/opacity edits already notify through CanvasChanged.
        if (session?.LayerChange is LayerChangeKind.Stroke or LayerChangeKind.Opacity ||
            session?.LayerChange == LayerChangeKind.Selection && channelView == ChannelView()) return;
        ChannelsChanged();
    }
    private void QueueRefresh() { if (attached && IsEffectivelyVisible && dirty && !timer.IsEnabled) timer.Start(); }
    private void ViewChanged()
    {
        zoom.Value = canvas.Zoom * 100;
        zoom.IsEnabled = session != null;
        var view = (preview.ImageBounds, preview.ViewFrame);
        if (shownView == view) return;
        shownView = view;
        preview.InvalidateVisual();
    }

    internal async Task RefreshThumbnail()
    {
        if (refresh != null) await refresh;
        if (refresh != null || !attached || !IsEffectivelyVisible || !dirty) return;
        if (session == null) { preview.Clear(); dirty = false; return; }
        if (session.IsInteracting || session.IsStroking || canvas.IsDragging) { QueueRefresh(); return; }
        var owner = session;
        var snapshot = owner.CaptureNavigatorView();
        var profile = displayProfile;
        var scale = Math.Min(1, 384d / Math.Max(snapshot.Document.Width, snapshot.Document.Height));
        var width = Math.Max(1, (int)Math.Ceiling(snapshot.Document.Width * scale));
        var height = Math.Max(1, (int)Math.Ceiling(snapshot.Document.Height * scale));
        dirty = false;
        refresh = Build();
        try { await refresh; }
        finally { refresh = null; if (!attached) ReleaseSample(); QueueRefresh(); }

        async Task Build()
        {
            try
            {
                var image = await Task.Run(() =>
                {
                    if (sample == null || sample.Width != width || sample.Height != height || !Pixels.ProfileOf(sample).Equals(profile))
                    {
                        sample?.Dispose();
                        sample = Pixels.NewWorkingColor(width, height, ColorDepth.Eight, profile);
                    }
                    snapshot.RenderView(sample, sample.Info.Rect, new RenderView((float)scale, SKPoint.Empty));
                    Pixels.Invalidate(sample);
                    return Ui.ToAvaloniaBitmap(sample, 384, profile);
                });
                if (!dirty && attached && IsEffectivelyVisible && session == owner && displayProfile.Equals(profile))
                {
                    preview.SetImage(image, snapshot.Document.Width * scale / width, snapshot.Document.Height * scale / height);
                    ThumbnailBuilds++;
                }
                else image.Dispose();
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
        }
    }

    private void ReleaseSample()
    {
        sample?.Dispose();
        sample = null;
    }

    internal Rect ImageBounds => preview.ImageBounds;
    internal Rect ViewFrame => preview.ViewFrame;
    internal bool OwnsPanKeys(IInputElement? focused) => ReferenceEquals(focused, preview);

    private sealed class NavigatorPreview : Control
    {
        private readonly NavigatorPanel panel; private Bitmap? image; private IPointer? pointer; private SKPoint offset; private Size coverage = new(1, 1);
        private static readonly IPen frameOutline = new Pen(Palette.Panel, 3.5);
        private static readonly IPen framePen = new Pen(Palette.ActiveIndicator, 1.5);
        private static readonly IBrush checker = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            SourceRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            Drawing = new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing { Brush = Brushes.White, Geometry = new RectangleGeometry(new Rect(0, 0, 16, 16)) },
                    new GeometryDrawing { Brush = Brushes.LightGray, Geometry = new RectangleGeometry(new Rect(8, 0, 8, 8)) },
                    new GeometryDrawing { Brush = Brushes.LightGray, Geometry = new RectangleGeometry(new Rect(0, 8, 8, 8)) }
                }
            }
        };
        public NavigatorPreview(NavigatorPanel panel) { this.panel = panel; Focusable = true; Cursor = new Cursor(StandardCursorType.Hand); Locale.Tip(this, "Click or drag to pan · wheel to zoom · arrows to pan"); }
        public Rect ImageBounds
        {
            get
            {
                if (panel.session == null || Bounds.Width < 1 || Bounds.Height < 1) return default;
                var d = panel.session.Document; var scale = Math.Min(Math.Max(0, Bounds.Width - 12) / d.Width, Math.Max(0, Bounds.Height - 12) / d.Height);
                return new((Bounds.Width - d.Width * scale) / 2, (Bounds.Height - d.Height * scale) / 2, d.Width * scale, d.Height * scale);
            }
        }
        public Rect ViewFrame
        {
            get
            {
                var box = ImageBounds; if (panel.session is not { } current || box.Width <= 0 || box.Height <= 0) return default;
                var rect = panel.canvas.VisibleDocumentRect; var scale = box.Width / current.Document.Width;
                return new(box.Left + rect.Left * scale, box.Top + rect.Top * scale, rect.Width * scale, rect.Height * scale);
            }
        }
        public void SetImage(Bitmap next, double widthFraction, double heightFraction) { var old = image; image = next; coverage = new(widthFraction, heightFraction); old?.Dispose(); InvalidateVisual(); }
        public void Clear() { var old = image; image = null; old?.Dispose(); InvalidateVisual(); }
        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Palette.Window, new Rect(Bounds.Size)); var box = ImageBounds; if (box.Width <= 0 || box.Height <= 0) return;
            using (context.PushClip(box))
            {
                context.FillRectangle(checker, box);
                if (image != null) context.DrawImage(image, new Rect(0, 0, image.Size.Width * coverage.Width, image.Size.Height * coverage.Height), box);
                var frame = ViewFrame;
                if (frame.Width > 0 && frame.Height > 0)
                {
                    var visible = new Rect(frame.Center.X - Math.Max(2, frame.Width) / 2, frame.Center.Y - Math.Max(2, frame.Height) / 2, Math.Max(2, frame.Width), Math.Max(2, frame.Height));
                    context.DrawRectangle(null, frameOutline, visible);
                    context.DrawRectangle(null, framePen, visible);
                }
            }
        }
        private SKPoint DocumentPoint(Point point)
        { var box = ImageBounds; var scale = panel.session == null || box.Width <= 0 ? 1 : box.Width / panel.session.Document.Width; return new((float)((point.X - box.Left) / scale), (float)((point.Y - box.Top) / scale)); }
        private void Move(Point point)
        { var p = DocumentPoint(point); panel.canvas.CenterOn(new(p.X + offset.X, p.Y + offset.Y)); }
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e); var point = e.GetPosition(this);
            if (panel.session == null || panel.canvas.IsDragging || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !ImageBounds.Contains(point)) return;
            Focus(); var p = DocumentPoint(point); var center = panel.canvas.ViewportCenter;
            offset = ViewFrame.Contains(point) ? new(center.X - p.X, center.Y - p.Y) : SKPoint.Empty;
            pointer = e.Pointer; pointer.Capture(this); Move(point); e.Handled = true;
        }
        protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (pointer == e.Pointer) { Move(e.GetPosition(this)); e.Handled = true; } }
        protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); if (pointer == e.Pointer) { pointer = null; e.Pointer.Capture(null); e.Handled = true; } }
        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); pointer = null; }
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        { base.OnPointerWheelChanged(e); if (panel.session == null || panel.canvas.IsDragging) return; if (e.Delta.Y > 0) panel.canvas.ZoomIn(); else if (e.Delta.Y < 0) panel.canvas.ZoomOut(); e.Handled = true; }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e); if (panel.session == null || panel.canvas.IsDragging) return;
            var step = (float)((e.KeyModifiers & KeyModifiers.Shift) != 0 ? .5 : .1); var box = panel.canvas.VisibleDocumentRect; var center = panel.canvas.ViewportCenter;
            var next = e.Key switch { Key.Left => new SKPoint(center.X - box.Width * step, center.Y), Key.Right => new(center.X + box.Width * step, center.Y), Key.Up => new(center.X, center.Y - box.Height * step), Key.Down => new(center.X, center.Y + box.Height * step), _ => (SKPoint?)null };
            if (next is { } p) { panel.canvas.CenterOn(p); e.Handled = true; }
        }
    }
}
