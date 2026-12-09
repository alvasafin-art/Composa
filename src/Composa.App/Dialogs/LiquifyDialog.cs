using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>Original-source Liquify with immutable local field history and serialized cancellable renders.</summary>
internal sealed class LiquifyDialog : DialogWindow, IAsyncDisposable
{
    private readonly SKBitmap source;
    private readonly SKBitmap? selection;
    private readonly RgbProfile displayProfile;
    private readonly LiquifyHistory history;
    private LiquifyField current;
    private LiquifyField? renderedField;
    private SKBitmap? draftPixels;
    private readonly MaskRefineView view;
    private readonly TextBlock status = new() { Name = "LiquifyStatus", Text = Locale.T("Preparing preview…"),
        Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(45) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim renderGate = new(1);
    private readonly HashSet<Task> tasks = [];
    private CancellationTokenSource? previewCancellation;
    private bool renderingNative;
    private readonly Control body;
    private readonly StackPanel controls;
    private readonly ScrollViewer sidebar;
    private readonly CheckBox fullResolution;
    private readonly Button undo, redo, reset;
    private LiquifyTool tool;
    private double strength = .5, hardness = .5;
    private bool showFreeze = true, showOriginal, fullPreview, closed, finalizing;
    private int generation;
    private bool previewPending;
    private bool dockPainting;
    private Action<SKBitmap>? publishCanvas;
    private Action? dockFit, dockActual;
    public SKBitmap? Result { get; private set; }
    internal MaskRefineView View => view;
    internal LiquifyField Field => current;
    internal Control HeaderActions { get; }
    internal bool IsRendering => tasks.Count > 0 || timer.IsEnabled;

    // Both inputs are borrowed immutable planes. The caller retains them until DisposeAsync has joined all work.
    public LiquifyDialog(SKBitmap source, SKBitmap? selection, RgbProfile displayProfile) : base("Liquify", new Border())
    {
        this.source = source; this.selection = selection; this.displayProfile = displayProfile;
        current = new(source.Width, source.Height); history = new(current);
        view = new(source.Width, source.Height) { Name = "LiquifyPreview", Focusable = true, MinHeight = 250, BrushSize = 150,
            ShowStrokeOverlay = false, Cursor = new Cursor(StandardCursorType.Cross) };
        Button ActionButton(Icons.Icon icon, string label, string name, Action action)
        {
            var button = Ui.IconButton(icon, label, action, 16);
            button.Name = name;
            button.Width = button.Height = PanelParameter.ControlHeight;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            return button;
        }
        undo = ActionButton(Icons.Undo, "Undo stroke", "LiquifyUndo", () => { if (BusyStroke) return; history.Undo(); current = history.Current; Changed(); });
        redo = ActionButton(Icons.Redo, "Redo stroke", "LiquifyRedo", () => { if (BusyStroke) return; history.Redo(); current = history.Current; Changed(); });
        reset = ActionButton(Icons.Packed("rotate-left"), "Restore all distortions", "LiquifyReset", () => Change(current.RestoreAll()));
        var original = new ToggleButton
        {
            Name = "LiquifyOriginal", Classes = { "layout-toggle" }, Content = Icons.Create(Icons.Eye, 16),
            Width = PanelParameter.ControlHeight, Height = PanelParameter.ControlHeight, MinWidth = 0, MinHeight = 0, Padding = default,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(original, Locale.T("Show original"));
        Locale.Tip(original, "Show original");
        original.IsCheckedChanged += (_, _) => { showOriginal = original.IsChecked == true; RequestPreview(); };
        HeaderActions = Ui.Row(3, undo, redo, reset, original);
        var toolMenu = Ui.Combo(Enum.GetValues<LiquifyTool>(), tool, t => t == LiquifyTool.Push ? "Forward Warp" : t.ToString(), t => tool = t, double.NaN); toolMenu.Name = "LiquifyTool";
        fullResolution = Ui.Switch("Full-resolution preview", false, v => { fullPreview = v; RequestPreview(); });
        var brush = Ui.Column(8, PanelParameter.Labeled("Tool", toolMenu),
            PanelParameter.Create("Size", 150, 1, 2000, v => { view.BrushSize = v; view.InvalidateVisual(); }, width: double.NaN, unit: " px", reset: 150),
            PanelParameter.Create("Strength", 50, 1, 100, v => strength = v / 100, width: double.NaN, unit: "%", reset: 50),
            PanelParameter.Create("Hardness", 50, 0, 100, v => hardness = v / 100, width: double.NaN, unit: "%", reset: 50));
        var note = Ui.Label(Locale.T(selection == null ? "Freeze protects the current shape." : "The selection protects unselected pixels."), Palette.Secondary);
        note.TextWrapping = TextWrapping.Wrap;
        var previewControls = Ui.Column(8,
            Ui.Switch("Show frozen areas", true, v => { showFreeze = v; RequestPreview(); }),
            Ui.TextButton("Thaw all marks", () => Change(current.ThawAll())),
            Ui.Row(8, Ui.TextButton("Fit", () => (dockFit ?? view.Fit)()), Ui.TextButton("100%", () => { (dockActual ?? view.ActualSize)(); fullResolution.IsChecked = true; })),
            fullResolution, note);
        controls = Ui.Column(12, HeaderActions, brush, Ui.Separator(false), previewControls);
        var grid = new Grid { ColumnDefinitions = new("*,18,250"), RowDefinitions = new("Auto,*,Auto") };
        var help = Ui.Label(Locale.T("Wheel: zoom · Middle drag: pan · Alt: reconstruct / thaw · Ctrl+Z: undo stroke"), Palette.Secondary);
        Grid.SetColumnSpan(help, 3); grid.Children.Add(help); Grid.SetRow(view, 1); grid.Children.Add(view);
        sidebar = new ScrollViewer { Content = controls, Margin = new Thickness(0, 12, 0, 0), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetColumn(sidebar, 2); Grid.SetRow(sidebar, 1); grid.Children.Add(sidebar); Grid.SetRow(status, 2); Grid.SetColumnSpan(status, 3); grid.Children.Add(status); body = grid;
        var old = (StackPanel)Content!; old.Children.Clear(); var layout = new Grid { RowDefinitions = new("*,Auto"), Margin = new Thickness(20) };
        layout.Children.Add(body); Grid.SetRow(Buttons, 1); layout.Children.Add(Buttons); Content = layout;
        CanResize = true; SizeToContent = SizeToContent.Manual; Width = 1150; Height = 800; MinWidth = 850; MinHeight = 560;
        view.StrokeStarted += () =>
        {
            undo.IsEnabled = redo.IsEnabled = reset.IsEnabled = false;
            if (!fullPreview) return;
            if (renderingNative) previewCancellation?.Cancel();
            RequestPreview();
        };
        view.Stroke += Paint;
        view.StrokeEnded += () =>
        {
            if (closed || finalizing) return;
            history.Push(current);
            RefreshHistoryButtons();
            // The final segment already requested this field. Only a change back to native quality needs another render.
            if (fullPreview) RequestPreview();
        };
        timer.Tick += (_, _) => { timer.Stop(); Track(Preview()); };
        Opened += (_, _) => Changed();
        Closed += (_, _) => { closed = true; timer.Stop(); lifetime.Cancel(); previewCancellation?.Cancel(); };
    }
    private bool BusyStroke => closed || finalizing || view.IsPainting || dockPainting;
    private void Change(LiquifyField value) { if (BusyStroke || !history.Push(value)) return; current = value; Changed(); }
    private void RefreshHistoryButtons()
    {
        undo.IsEnabled = !BusyStroke && history.CanUndo;
        redo.IsEnabled = !BusyStroke && history.CanRedo;
        reset.IsEnabled = !BusyStroke && current.HasDeformation;
    }
    private void Changed() { RefreshHistoryButtons(); RequestPreview(); }
    private void Paint(SKPoint from, SKPoint to, bool alt)
    {
        if (closed || finalizing || showOriginal) return;
        var mode = alt ? tool is LiquifyTool.Freeze or LiquifyTool.Thaw ? LiquifyTool.Thaw : LiquifyTool.Reconstruct : tool;
        try { current = current.Stroke(from, to, mode, view.BrushSize, strength, hardness, selection); RequestPreview(); }
        catch (Exception error) { status.Text = Locale.Message(error.Message); }
    }

    internal async Task<bool> ShowOnCanvas(CanvasView canvas, SKMatrix mapping, Func<Control, Task<bool>> show,
        Action<SKBitmap> showPixels)
    {
        if (!mapping.TryInvert(out var inverse)) return false;
        controls.Children.Remove(HeaderActions);
        var grid = (Grid)body;
        grid.Children.Remove(sidebar);
        grid.Children.Remove(status);
        Grid.SetColumn(sidebar, 0);
        Grid.SetRow(sidebar, 0);
        Grid.SetColumnSpan(status, 1);
        Grid.SetRow(status, 1);
        var dock = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12, 0),
            Children = { sidebar, status } };
        publishCanvas = showPixels;
        fullResolution.IsVisible = false;
        dockFit = canvas.Fit;
        dockActual = () => canvas.ZoomTo(1);
        SKPoint last = default;
        canvas.StartFilterPointer = p =>
        {
            if (showOriginal) return false;
            last = inverse.MapPoint(p);
            if (last.X < 0 || last.Y < 0 || last.X >= source.Width || last.Y >= source.Height) return false;
            dockPainting = true;
            RefreshHistoryButtons();
            Paint(last, last, canvas.FilterPointerAlt);
            return true;
        };
        canvas.MoveFilterPointer = p =>
        {
            var next = inverse.MapPoint(p);
            if (last == next) return;
            Paint(last, next, canvas.FilterPointerAlt);
            last = next;
        };
        canvas.EndFilterPointer = keep =>
        {
            dockPainting = false;
            if (keep) history.Push(current);
            else current = history.Current;
            Changed();
        };
        canvas.DrawFilterHandles = context =>
        {
            if (showOriginal || canvas.FilterPointerPosition is not { } at) return;
            var local = inverse.MapPoint(at);
            double r = view.BrushSize / 2;
            var center = canvas.ToScreen(at);
            var edgeX = canvas.ToScreen(mapping.MapPoint(local.X + (float)r, local.Y));
            var edgeY = canvas.ToScreen(mapping.MapPoint(local.X, local.Y + (float)r));
            context.DrawEllipse(null, new Pen(Brushes.White, 1), center,
                double.Hypot(edgeX.X - center.X, edgeX.Y - center.Y), double.Hypot(edgeY.X - center.X, edgeY.Y - center.Y));
        };
        try
        {
            Changed();
            return await show(dock);
        }
        finally
        {
            canvas.StartFilterPointer = null;
            canvas.MoveFilterPointer = null;
            canvas.EndFilterPointer = null;
            canvas.DrawFilterHandles = null;
            canvas.InvalidateVisual();
            timer.Stop();
            previewCancellation?.Cancel();
            publishCanvas = null;
        }
    }

    internal async Task<SKBitmap?> RenderDockedResult()
    {
        if (!current.HasDeformation) return null;
        finalizing = true;
        await renderGate.WaitAsync(lifetime.Token);
        try { return await Task.Run(RenderFinal, lifetime.Token); }
        finally { renderGate.Release(); }
    }
    private void RequestPreview()
    {
        if (closed || finalizing) return;
        generation++;
        previewPending = true;
        if (previewCancellation == null && !timer.IsEnabled) timer.Start();
    }
    private void Track(Task task) { tasks.Add(task); _ = Forget(task); }
    private async Task Forget(Task task) { try { await task; } finally { tasks.Remove(task); } }
    private async Task Preview()
    {
        if (closed || finalizing) return;
        previewPending = false;
        var field = current; var marks = showFreeze; var original = showOriginal; var native = fullPreview && !view.IsPainting; var version = generation;
        renderingNative = native;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); previewCancellation = cancellation;
        try
        {
            await renderGate.WaitAsync(cancellation.Token);
            if (publishCanvas is { } publish)
            {
                SKBitmap pixels;
                try
                {
                    pixels = await Task.Run(() =>
                    {
                        var image = original ? Pixels.Clone(source) : field.Render(source, token: cancellation.Token);
                        if (!marks || original || !field.HasFrozenAreas && selection == null) return image;
                        using var freeze = field.FreezePreview(image.Width, image.Height, selection);
                        using var canvas = new SKCanvas(image);
                        using var tint = new SKPaint { Color = new SKColor(235, 35, 70, 115) };
                        canvas.DrawBitmap(freeze, 0, 0, tint);
                        Pixels.Invalidate(image);
                        return image;
                    }, cancellation.Token);
                }
                finally { renderGate.Release(); }
                using (pixels)
                {
                    if (publishCanvas == publish && !cancellation.IsCancellationRequested &&
                        (version == generation || dockPainting && original == showOriginal && marks == showFreeze))
                        publish(pixels);
                }
                status.Text = $"{source.Width}×{source.Height} · {Locale.T("Full-resolution preview")}";
                return;
            }
            Avalonia.Media.Imaging.Bitmap preview;
            try { preview = await Task.Run(() =>
            {
                using var rendered = DrawPreview(original ? new(source.Width, source.Height) : field, field, marks, native ? 0 : 1100, cancellation.Token);
                return Ui.ToAvaloniaBitmap(rendered, Math.Max(rendered.Width, rendered.Height), displayProfile);
            }, cancellation.Token); }
            finally { renderGate.Release(); }
            // A continuously moving pointer must still get frames while a newer one is pending.
            if (!closed && !finalizing && (version == generation
                || view.IsPainting && original == showOriginal && marks == showFreeze && !native && !cancellation.IsCancellationRequested))
            { view.SetBitmap(preview); status.Text = Locale.Message($"{preview.PixelSize.Width}×{preview.PixelSize.Height} · {field.AllocatedBytes / (1024.0 * 1024):0.0} MB deformation · {(native ? "Full-resolution preview" : "Draft preview")}"); }
            else preview.Dispose();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!closed) status.Text = Locale.Message("Preview failed: " + error.Message); }
        finally
        {
            previewCancellation = null;
            renderingNative = false;
            if (!closed && !finalizing && previewPending) timer.Start();
        }
    }
    private SKBitmap DrawPreview(LiquifyField appearance, LiquifyField field, bool marks, int maxSide, CancellationToken token)
    {
        using var native = maxSide == 0 ? appearance.Render(source, token: token) : null;
        if (native == null)
        {
            try
            {
                var dirty = draftPixels != null && renderedField != null
                    ? appearance.ChangedPreviewBounds(renderedField, draftPixels.Width, draftPixels.Height) : (SKRectI?)null;
                draftPixels = appearance.Render(source, maxSide, token, draftPixels, dirty);
                renderedField = appearance;
            }
            catch { renderedField = null; throw; }
        }
        var rendered = native ?? draftPixels!;
        var result = Pixels.NewWorkingColor(rendered.Width, rendered.Height, Model.ColorDepth.Eight, Pixels.ProfileOf(source));
        try
        {
            using var canvas = new SKCanvas(result); canvas.Clear(new SKColor(65, 65, 65)); canvas.DrawBitmap(rendered, 0, 0);
            if (marks && (selection != null || field.HasFrozenAreas))
            {
                using var freeze = field.FreezePreview(result.Width, result.Height, selection);
                using var tint = new SKPaint { Color = new SKColor(235, 35, 70, 115) }; canvas.DrawBitmap(freeze, 0, 0, tint);
            }
            token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled) HandleStrokeHistory(e);
        base.OnKeyDown(e);
    }

    internal bool HandleStrokeHistory(KeyEventArgs e)
    {
        if (e.Key != Key.Z || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || BusyStroke) return false;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) history.Redo();
        else history.Undo();
        current = history.Current;
        Changed();
        e.Handled = true;
        return true;
    }
    protected override void Accept()
    {
        if (BusyStroke) return;
        if (!current.HasDeformation) { Close(true); return; }
#if CANVAS_PERFORMANCE
        var setup = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        finalizing = true; CanAccept = false; body.IsEnabled = false; timer.Stop(); previewCancellation?.Cancel();
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Liquify Apply setup", setup);
#endif
        Track(FinalizeResult());
    }
    private async Task FinalizeResult()
    {
        status.Text = Locale.Message("Rendering full resolution…");
        try
        {
#if CANVAS_PERFORMANCE
            var gate = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            await renderGate.WaitAsync(lifetime.Token);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("Liquify Apply wait for preview", gate);
            var worker = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            SKBitmap result;
            try { result = await Task.Run(RenderFinal, lifetime.Token); }
            finally { renderGate.Release(); }
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("Liquify Apply dispatch and render", worker);
#endif
            if (closed) result.Dispose();
            else
            {
#if CANVAS_PERFORMANCE
                var close = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                Result = result;
                Close(true);
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.StageCompleted("Liquify Apply Close", close);
#endif
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!closed) { status.Text = Locale.Message("Liquify failed: " + error.Message); finalizing = false; CanAccept = true; body.IsEnabled = true; } }
    }
    private SKBitmap RenderFinal()
    {
#if CANVAS_PERFORMANCE
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return current.Render(source, token: lifetime.Token); }
        finally { CanvasPerformanceTrace.StageCompleted("Liquify Apply exact pixels", start); }
#else
        return current.Render(source, token: lifetime.Token);
#endif
    }
    public void AdoptResult() => Result = null;
    public async ValueTask DisposeAsync()
    {
        closed = true; timer.Stop(); lifetime.Cancel(); previewCancellation?.Cancel();
        while (tasks.Count > 0) await Task.WhenAll(tasks.ToArray());
        draftPixels?.Dispose();
        view.ReleaseBitmap(); Result?.Dispose(); Result = null; renderGate.Dispose(); lifetime.Dispose();
    }
}
