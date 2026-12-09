using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Action<bool>? finishFilterWorkspace;
    private bool editingFilterProperties;

    private async Task<bool> ShowPropertiesEditor(string title, Control content, Control? actions = null, bool scrollContent = true)
    {
        if (finishFilterWorkspace != null) return false;
        var wasCanvasOnly = settings.CanvasOnly;
        if (wasCanvasOnly) SetCanvasOnly(false, persist: false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finish(bool accept)
        {
            if (accept && canvas.IsDragging) return;
            if (canvas.IsDragging) canvas.CancelInteraction();
            completion.TrySetResult(accept);
        }
        finishFilterWorkspace = Finish;
        editingFilterProperties = true;
        var layout = dock.CaptureLayout();
        var section = dock.Section("Properties");
        var temporary = new Dictionary<string, DockPanelState>(layout);
        var layersPanel = dock.Section("Layers");
        var areaHeight = workspaceGrid.Bounds.Height;
        if (areaHeight <= 0) areaHeight = ClientSize.Height - 150;
        bool sharesColumnWithLayers = layersPanel.State.Left == section.State.Left &&
            layersPanel.State.Column == section.State.Column && layersPanel.State.Visible && !dock.ShareTabs(layersPanel, section);
        bool keepLayers = sharesColumnWithLayers && areaHeight >= 540;
        var info = dock.Section("Document Info");
        foreach (var sibling in dock.Ordered(section.State.Left).Where(item => item != section && item.State.Column == section.State.Column))
        {
            if (dock.ShareTabs(sibling, section)) temporary[sibling.Title] = sibling.State with { ActiveTab = false };
            else if (sibling != info && !(keepLayers && dock.ShareTabs(sibling, layersPanel)))
                temporary[sibling.Title] = sibling.State with { Visible = false };
        }
        temporary[section.Title] = section.State with
        {
            Visible = true, Collapsed = false, ActiveTab = true
        };
        var outerScroll = propertiesView.VerticalScrollBarVisibility;
        var oldOffset = propertiesView.Offset;
        var collapsed = section.TemporarilyCollapsed;
        section.TemporarilyCollapsed = false;
        section.ExtraHeight = 0;
        section.IsEditing = true;
        SetPropertiesHeading(title, actions);
        dock.RestoreLayout(temporary, persist: false);
        var disabled = new[] { toolChrome, optionsHost }
            .Concat(dock.GetVisualDescendants().Concat(dock.LeftHost.GetVisualDescendants()).OfType<DockGroup>()
                .Where(group => group.Active != section))
            .Where(control => control.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        var body = scrollContent ? new ScrollViewer
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(12, 4, 12, 0)
        } : content;
        var cancel = Ui.TextButton("Cancel", () => Finish(false));
        cancel.Classes.Add("dialog-secondary");
        var accept = Ui.TextButton("Apply", () => Finish(true), accent: true);
        cancel.Height = accept.Height = PanelParameter.ControlHeight;
        var buttons = Ui.Row(8, cancel, accept);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = Ui.Column(9, Ui.Separator(vertical: false), buttons);
        footer.Margin = new Thickness(12, 8, 12, 12);
        var inspector = new Grid { Name = "FilterWorkspace", RowDefinitions = new RowDefinitions("*,Auto"), Children = { body } };
        Grid.SetRow(footer, 1); inspector.Children.Add(footer);
        propertiesView.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        propertiesView.Content = inspector;
        propertiesView.Offset = default;
        canvas.FilterWorkspaceActive = true;
        canvas.InvalidateVisual();
        canvas.Focus();
        try { return await completion.Task; }
        finally
        {
            finishFilterWorkspace = null;
            canvas.FilterWorkspaceActive = false;
            propertiesView.Content = null;
            propertiesView.VerticalScrollBarVisibility = outerScroll;
            foreach (var control in disabled) control.IsEnabled = true;
            section.TemporarilyCollapsed = collapsed;
            section.IsEditing = false;
            SetPropertiesHeading("Canvas");
            dock.RestoreLayout(layout, persist: false);
            editingFilterProperties = false;
            RebuildOptions();
            propertiesView.Offset = oldOffset;
            if (wasCanvasOnly) SetCanvasOnly(true, persist: false);
            canvas.InvalidateVisual();
            canvas.Focus();
        }
    }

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
        var rows = Ui.Column(8,
            Ui.Label(Locale.T("Click and drag two points on canvas"), Palette.Secondary),
            PanelParameter.Choice("Shape", "Linear", "Radial", blur.Radial, v => Update(blur with { Radial = v })),
            PanelParameter.Create("From", blur.From, 0, 250, v => Update(blur with { From = v }), step: .1, format: "0.0", unit: " px", reset: 0),
            PanelParameter.Create("To", blur.To, 0, 250, v => Update(blur with { To = v }), step: .1, format: "0.0", unit: " px", reset: 20),
            Ui.Switch("Invert", blur.Invert, v => Update(blur with { Invert = v })));
        try
        {
            timer.Start();
            return await ShowPropertiesEditor("Progressive Blur", rows) ? settings with { ProgressiveBlur = blur } : null;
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
        var rows = Ui.Column(8);
        AdjustmentDialogs.AddRgbSplitControls(rows, split, () => split, Update, compact: true);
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
            accepted = await ShowPropertiesEditor("RGB Split", rows);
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
