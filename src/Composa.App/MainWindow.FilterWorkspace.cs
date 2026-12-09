using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Action<bool>? finishFilterWorkspace;
    private Point? toolPanelOrigin;

    private async Task<bool> ShowFloatingFilter(DialogWindow dialog)
    {
        var disabled = new Control[] { toolChrome, dock.LeftHost, optionsHost, dock }.Where(c => c.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        finishFilterWorkspace = accept =>
        {
            if (!dialog.IsVisible || accept && canvas.IsDragging) return;
            if (canvas.IsDragging) canvas.CancelInteraction();
            if (accept) dialog.SubmitToolPanel();
            else dialog.Close(false);
        };
        canvas.FilterWorkspaceActive = true;
        canvas.InvalidateVisual();
        try { return await dialog.AskFloating(this, canvas, toolPanelOrigin, position => toolPanelOrigin = position); }
        finally
        {
            finishFilterWorkspace = null;
            canvas.FilterWorkspaceActive = false;
            foreach (var control in disabled) control.IsEnabled = true;
            canvas.InvalidateVisual();
            canvas.Focus();
        }
    }

    private async Task<FilterSettings?> ProgressiveBlur(EditorSession target, FilterSettings settings,
        Func<FilterSettings, Task<bool>> preview, Action invalidate, Action showOriginal)
    {
        var bounds = (SKRect)target.Document.Bounds;
        var shown = target.ActiveLayer?.Bounds ?? bounds;
        shown.Intersect(bounds);
        if (shown.IsEmpty) shown = bounds;
        var blur = settings.ProgressiveBlur with
        {
            Start = new SKPoint(shown.MidX, shown.Top + .35f * shown.Height),
            End = new SKPoint(shown.MidX, shown.Bottom)
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(85) };
        bool showPreview = true;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _ = preview(settings with { ProgressiveBlur = blur });
        };
        void Update(ProgressiveBlurSettings value)
        {
            if (value == blur && timer.IsEnabled) return;
            blur = value;
            invalidate();
            if (showPreview && !timer.IsEnabled) timer.Start();
            canvas.InvalidateVisual();
        }
        var initial = blur;
        int handle = -1;
        canvas.StartFilterPointer = point =>
        {
            var at = canvas.ToScreen(point);
            bool Near(SKPoint control) => DistanceBetween(canvas.ToScreen(control), at) <= 14;
            handle = Near(blur.Start!.Value) ? 0 : Near(blur.End!.Value) ? 1 : -1;
            initial = blur;
            return handle >= 0;
        };
        canvas.MoveFilterPointer = point => Update(handle == 0 ? blur with { Start = point } : blur with { End = point });
        canvas.EndFilterPointer = accept =>
        {
            if (!accept) Update(initial);
            handle = -1;
        };
        canvas.DrawFilterHandles = context =>
        {
            var start = canvas.ToScreen(blur.Start!.Value);
            var end = canvas.ToScreen(blur.End!.Value);
            var pen = new Pen(Palette.Accent, 2);
            if (blur.Radial)
            {
                var r = DistanceBetween(end, start);
                context.DrawEllipse(null, pen, start, r, r);
            }
            context.DrawLine(pen, start, end);
            context.DrawEllipse(Palette.Field, pen, start, 7, 7);
            context.DrawEllipse(Palette.Accent, pen, end, 7, 7);
        };
        var rows = Ui.Column(8,
            Ui.Label(Locale.T("Click and drag two points on canvas"), Palette.Secondary),
            PanelParameter.Choice("Shape", "Linear", "Radial", blur.Radial, v => Update(blur with { Radial = v })),
            PanelParameter.Create("From", blur.From, 0, 250, v => Update(blur with { From = v }), 332, step: .1, format: "0.0", unit: " px", reset: 0),
            PanelParameter.Create("To", blur.To, 0, 250, v => Update(blur with { To = v }), 332, step: .1, format: "0.0", unit: " px", reset: 20),
            Ui.Switch("Invert", blur.Invert, v => Update(blur with { Invert = v })),
            Ui.Switch("Preview", true, on =>
            {
                showPreview = on;
                timer.Stop();
                if (on) timer.Start(); else showOriginal();
            }));
        var panel = new DialogWindow("Progressive Blur", rows);
        panel.UseToolPanel(380, 24, modernControls: true);
        try
        {
            timer.Start();
            return await ShowFloatingFilter(panel) ? settings with { ProgressiveBlur = blur } : null;
        }
        finally
        {
            timer.Stop();
            invalidate();
            canvas.StartFilterPointer = null;
            canvas.MoveFilterPointer = null;
            canvas.EndFilterPointer = null;
            canvas.DrawFilterHandles = null;
            canvas.InvalidateVisual();
        }
    }

    private static double DistanceBetween(Point a, Point b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private async Task<FilterSettings?> RgbSplit(EditorSession target, FilterSettings settings,
        Func<FilterSettings, Task<bool>> preview, Action invalidate, Action showOriginal)
    {
        var bounds = (SKRect)target.Document.Bounds;
        var shown = target.ActiveLayer?.Bounds ?? bounds;
        shown.Intersect(bounds);
        if (shown.IsEmpty) shown = bounds;
        var split = settings.RgbSplit with { Center = new SKPoint(shown.MidX, shown.MidY), Reach = double.Hypot(shown.Width, shown.Height) / 2 };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(85) };
        bool showPreview = true;
        void Update(RgbSplitSettings value)
        {
            if (split == value) return;
            split = value;
            invalidate();
            if (showPreview && !timer.IsEnabled) timer.Start();
            canvas.InvalidateVisual();
        }
        var rows = Ui.Column(8);
        AdjustmentDialogs.AddRgbSplitControls(rows, split, () => split, Update, compact: true);
        rows.Children.Add(Ui.Switch("Preview", true, on =>
        {
            showPreview = on;
            timer.Stop();
            if (on) timer.Start(); else showOriginal();
        }));
        bool makeLayers = false;
        if (target.CanSplitChannels)
            rows.Children.Add(Ui.TextButton("Split to Layers", () => { makeLayers = true; finishFilterWorkspace?.Invoke(false); }));
        timer.Tick += (_, _) => { timer.Stop(); _ = preview(settings with { RgbSplit = split }); };
        var centerBeforeDrag = split.Center;
        canvas.StartFilterPointer = p =>
        {
            if (!split.Radial) return false;
            centerBeforeDrag = split.Center;
            Update(split with { Center = p });
            return true;
        };
        canvas.MoveFilterPointer = p => Update(split with { Center = p });
        canvas.EndFilterPointer = accept => { if (!accept) Update(split with { Center = centerBeforeDrag }); };
        canvas.DrawFilterHandles = context =>
        {
            if (split.Radial && split.Center is { } center)
                context.DrawEllipse(Palette.Field, new Pen(Palette.Accent, 2), canvas.ToScreen(center), 7, 7);
        };
        bool accepted;
        var panel = new DialogWindow("RGB Split", rows);
        panel.UseToolPanel(380, 24, modernControls: true);
        try
        {
            timer.Start();
            accepted = await ShowFloatingFilter(panel);
        }
        finally
        {
            timer.Stop();
            invalidate();
            canvas.StartFilterPointer = null;
            canvas.MoveFilterPointer = null;
            canvas.EndFilterPointer = null;
            canvas.DrawFilterHandles = null;
            canvas.InvalidateVisual();
        }
        if (makeLayers && ReferenceEquals(session, target))
        {
            target.CancelPreview();
            target.SplitChannels();
        }
        return accepted ? settings with { RgbSplit = split } : null;
    }

    private async Task<bool> ShowFilterWorkspace(string title, Control content, bool cameraRaw = false)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finish(bool accept)
        {
            if (accept && canvas.IsDragging) return;
            if (canvas.IsDragging) canvas.CancelInteraction();
            completion.TrySetResult(accept);
        }
        finishFilterWorkspace = Finish;
        var width = cameraRaw ? Math.Min(440, Bounds.Width * 0.65) : 356;
        var panel = new Grid
        {
            Name = "FilterWorkspace", Background = Palette.Panel, Width = width,
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = cameraRaw ? default : new Thickness(4, 0, 0, 0)
        };
        var heading = Ui.Label(Locale.T(title), weight: FontWeight.SemiBold);
        heading.Margin = new Thickness(10);
        if (cameraRaw)
        {
            heading.Foreground = Palette.Secondary;
            heading.HorizontalAlignment = HorizontalAlignment.Center;
            heading.Margin = new Thickness(0, 6);
        }
        panel.Children.Add(heading);
        Grid.SetRow(content, 1);
        panel.Children.Add(content);
        var cancel = Ui.TextButton("Cancel", () => Finish(false));
        var accept = Ui.TextButton(cameraRaw ? "OK" : "Apply", () => Finish(true), accent: true);
        Control footer;
        if (cameraRaw)
        {
            var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            buttons.Children.Add(cancel);
            AddAt(buttons, accept, 2);
            footer = Ui.Column(9, Ui.Separator(vertical: false), buttons);
            footer.Margin = new Thickness(24, 0, 24, 15);
        }
        else
        {
            cancel.Classes.Add("dialog-secondary");
            var buttons = Ui.Row(8, cancel, accept);
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            footer = Ui.Column(10, Ui.Separator(vertical: false), buttons);
            footer.Margin = new Thickness(16, 0, 16, 14);
        }
        Grid.SetRow(footer, 2);
        panel.Children.Add(footer);
        var disabled = new Control[] { toolChrome, dock.LeftHost, optionsHost, dock }.Where(c => c.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        var dockVisible = dock.IsVisible;
        dock.IsVisible = false;
        var host = workspaceGrid;
        Control? spacer = null;
        if (cameraRaw && Content is Grid root)
        {
            spacer = new Border { Width = width };
            AddAt(workspaceGrid, spacer, 5);
            host = root;
            Grid.SetRow(panel, 1);
            Grid.SetRowSpan(panel, 4);
            panel.HorizontalAlignment = HorizontalAlignment.Right;
            host.Children.Add(panel);
        }
        else AddAt(host, panel, 5);
        canvas.FilterWorkspaceActive = true;
        canvas.Focus();
        try { return await completion.Task; }
        finally
        {
            finishFilterWorkspace = null;
            canvas.FilterWorkspaceActive = false;
            host.Children.Remove(panel);
            if (spacer != null) workspaceGrid.Children.Remove(spacer);
            dock.IsVisible = dockVisible;
            foreach (var control in disabled) control.IsEnabled = true;
            canvas.Focus();
        }
    }
}
