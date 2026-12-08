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

    private async Task<FilterSettings?> ProgressiveBlur(EditorSession target, FilterSettings settings,
        Func<FilterSettings, Task<bool>> preview, Action invalidate)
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
            if (!timer.IsEnabled) timer.Start();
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
        var rows = Ui.Column(10,
            Ui.SliderField("From", blur.From, 0, 250, v => Update(blur with { From = v }), .1, "0.0", 320, reset: 0),
            Ui.SliderField("To", blur.To, 0, 250, v => Update(blur with { To = v }), .1, "0.0", 320, reset: 20),
            Ui.Check("Radial", blur.Radial, v => Update(blur with { Radial = v })),
            Ui.Check("Invert", blur.Invert, v => Update(blur with { Invert = v })));
        rows.Margin = new Thickness(10);
        try
        {
            timer.Start();
            return await ShowFilterWorkspace("Progressive Blur", rows) ? settings with { ProgressiveBlur = blur } : null;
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
        Func<FilterSettings, Task<bool>> preview, Action invalidate)
    {
        var bounds = (SKRect)target.Document.Bounds;
        var shown = target.ActiveLayer?.Bounds ?? bounds;
        shown.Intersect(bounds);
        if (shown.IsEmpty) shown = bounds;
        var split = settings.RgbSplit with { Center = new SKPoint(shown.MidX, shown.MidY), Reach = double.Hypot(shown.Width, shown.Height) / 2 };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(85) };
        void Update(RgbSplitSettings value)
        {
            if (split == value) return;
            split = value;
            invalidate();
            if (!timer.IsEnabled) timer.Start();
            canvas.InvalidateVisual();
        }
        var rows = Ui.Column(10);
        rows.Margin = new Thickness(10);
        AdjustmentDialogs.AddRgbSplitControls(rows, split, () => split, Update);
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
        try
        {
            timer.Start();
            accepted = await ShowFilterWorkspace("RGB Split", rows);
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

    private async Task<bool> ShowFilterWorkspace(string title, Control content)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finish(bool accept)
        {
            if (accept && canvas.IsDragging) return;
            if (canvas.IsDragging) canvas.CancelInteraction();
            completion.TrySetResult(accept);
        }
        finishFilterWorkspace = Finish;
        var panel = new Grid
        {
            Name = "FilterWorkspace", Background = Palette.Panel, Width = 356,
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(4, 0, 0, 0)
        };
        var heading = Ui.Label(Locale.T(title), weight: FontWeight.SemiBold);
        heading.Margin = new Thickness(10);
        panel.Children.Add(heading);
        Grid.SetRow(content, 1);
        panel.Children.Add(content);
        var footer = Ui.Row(8, Ui.TextButton("Cancel", () => Finish(false)), Ui.TextButton("Apply", () => Finish(true)));
        footer.Margin = new Thickness(10);
        footer.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetRow(footer, 2);
        panel.Children.Add(footer);
        var disabled = new Control[] { toolChrome, dock.LeftHost, optionsHost, dock }.Where(c => c.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        var dockVisible = dock.IsVisible;
        dock.IsVisible = false;
        AddAt(workspaceGrid, panel, 5);
        canvas.FilterWorkspaceActive = true;
        canvas.Focus();
        try { return await completion.Task; }
        finally
        {
            finishFilterWorkspace = null;
            canvas.FilterWorkspaceActive = false;
            workspaceGrid.Children.Remove(panel);
            dock.IsVisible = dockVisible;
            foreach (var control in disabled) control.IsEnabled = true;
            canvas.Focus();
        }
    }
}
