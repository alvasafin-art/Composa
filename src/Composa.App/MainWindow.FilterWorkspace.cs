using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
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
    private Action<bool>? chooseFilterWorkspace;
    private bool editingFilterProperties;

    private delegate Task<bool> ShowPropertiesPage(string title, Control content, Control? actions = null,
        bool scrollContent = true, BindingBase? canApply = null);

    private Task<bool> ShowPropertiesEditor(string title, Control content, Control? actions = null, bool scrollContent = true,
        bool keepLayerList = true) =>
        UsePropertiesEditor(show => show(title, content, actions, scrollContent), keepLayerList);

    private async Task<bool> UsePropertiesEditor(Func<ShowPropertiesPage, Task<bool>> edit, bool keepLayerList = true,
        Action? dismiss = null)
    {
        if (finishFilterWorkspace != null) return false;
        var wasCanvasOnly = settings.CanvasOnly;
        if (wasCanvasOnly) SetCanvasOnly(false, persist: false);
        bool dismissed = false;
        void FinishWorkspace(bool accept)
        {
            if (!accept && !dismissed)
            {
                dismissed = true;
                dismiss?.Invoke();
            }
            chooseFilterWorkspace?.Invoke(accept);
        }
        finishFilterWorkspace = FinishWorkspace;
        editingFilterProperties = true;
        var layout = dock.CaptureLayout();
        var section = dock.Section("Properties");
        var temporary = new Dictionary<string, DockPanelState>(layout);
        var layersPanel = dock.Section("Layers");
        var areaHeight = workspaceGrid.Bounds.Height;
        if (areaHeight <= 0) areaHeight = ClientSize.Height - 150;
        bool sharesColumnWithLayers = layersPanel.State.Left == section.State.Left &&
            layersPanel.State.Column == section.State.Column && layersPanel.State.Visible && !dock.ShareTabs(layersPanel, section);
        bool keepLayers = keepLayerList && sharesColumnWithLayers && areaHeight >= 540;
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
        dock.RestoreLayout(temporary, persist: false);
        var disabled = new[] { toolChrome, optionsHost }
            .Concat(dock.GetVisualDescendants().Concat(dock.LeftHost.GetVisualDescendants()).OfType<DockGroup>()
                .Where(group => group.Active != section))
            .Where(control => control.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        propertiesView.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        canvas.FilterWorkspaceActive = true;
        try { return await edit(ShowPage) && !dismissed; }
        finally
        {
            if (!dismissed) dismiss?.Invoke();
            finishFilterWorkspace = null;
            chooseFilterWorkspace = null;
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

        async Task<bool> ShowPage(string title, Control content, Control? actions, bool scrollContent, BindingBase? canApply)
        {
            if (dismissed) return false;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Button? apply = null;
            var cancel = Ui.TextButton("Cancel", () => Choose(false));
            cancel.Classes.Add("dialog-secondary");
            apply = Ui.TextButton("Apply", () => Choose(true), accent: true);
            if (canApply != null) apply.Bind(IsEnabledProperty, canApply);
            cancel.Height = apply.Height = PanelParameter.ControlHeight;
            var buttons = Ui.Row(8, cancel, apply);
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Margin = new Thickness(12, 10, 12, 12);
            var scroll = scrollContent ? new ScrollViewer
            {
                Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(12, 4, 12, 0)
            } : null;
            var inspector = new Grid { Name = "FilterWorkspace", RowDefinitions = new RowDefinitions("*,Auto"), Children = { scroll ?? content } };
            Grid.SetRow(buttons, 1);
            inspector.Children.Add(buttons);
            void Choose(bool accept)
            {
                if (accept && (apply?.IsEnabled != true || canvas.IsDragging)) return;
                if (canvas.IsDragging) canvas.CancelInteraction();
                completion.TrySetResult(accept);
            }
            chooseFilterWorkspace = Choose;
            SetPropertiesHeading(title, actions);
            propertiesView.Content = inspector;
            propertiesView.Offset = default;
            canvas.InvalidateVisual();
            canvas.Focus();
            try { return await completion.Task && !dismissed; }
            finally
            {
                chooseFilterWorkspace = null;
                propertiesView.Content = null;
                if (scroll != null) scroll.Content = null;
                else inspector.Children.Remove(content);
            }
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

    private Task<bool> ShowCameraRawProperties(Control content, Control compare) =>
        ShowPropertiesEditor("Camera Raw", content, compare, scrollContent: false, keepLayerList: false);
}
