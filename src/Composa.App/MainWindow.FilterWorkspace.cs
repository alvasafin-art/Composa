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
    private Action<bool>? finishPropertiesSubEditor;
    private bool editingFilterProperties;

    internal async Task<SKColor?> PickPropertiesColor(string title, SKColor initial, Composa.ColorManagement.RgbProfile profile,
        Action<SKColor>? preview)
    {
        if (session is not { } target) return null;
        var picker = new WorkingColorPicker(initial, profile, DisplayProfile, compact: true, colorMode: target.Document.ColorMode,
            showSampleHint: false);
        if (preview != null) picker.Changed += preview;
        return await ShowPropertiesEditor(title, picker, keepLayerList: false, allowSubEditor: true) && session == target ? picker.Color : null;
    }

    private async Task<bool> ShowPropertiesEditor(string title, Control content, Control? actions = null,
        bool keepLayerList = true, BindingBase? canApply = null, Action? dismiss = null, Control? fixedHeader = null,
        bool cancelOnly = false, bool allowSubEditor = false, CancellationToken completionToken = default, Func<Task<bool>>? prepareAccept = null)
    {
        if (finishFilterWorkspace != null)
        {
            if (!allowSubEditor || finishPropertiesSubEditor != null) return false;
            var outer = finishFilterWorkspace;
            var previous = propertiesView.Content;
            var nestedSection = dock.Section("Properties");
            var previousTitle = nestedSection.ContextTitle;
            var previousActions = nestedSection.ContextActions;
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            finishPropertiesSubEditor = accept => result.TrySetResult(accept);
            propertiesView.Content = PropertiesEditorContent(content, finishPropertiesSubEditor, out _);
            SetPropertiesHeading(title);
            canvas.Focus();
            try { return await result.Task; }
            finally
            {
                finishPropertiesSubEditor = null;
                if (finishFilterWorkspace == outer)
                {
                    propertiesView.Content = previous;
                    SetPropertiesHeading(previousTitle ?? "Properties", previousActions);
                    canvas.Focus();
                }
            }
        }
        var wasCanvasOnly = settings.CanvasOnly;
        if (wasCanvasOnly) SetCanvasOnly(false, persist: false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Button? apply = null;
        bool preparing = false;
        void Finish(bool accept)
        {
            if (completion.Task.IsCompleted || accept && (preparing || canvas.IsDragging || cancelOnly || apply?.IsEnabled != true)) return;
            finishPropertiesSubEditor?.Invoke(false);
            if (canvas.IsDragging) canvas.CancelInteraction();
            if (accept && prepareAccept != null)
            {
                _ = PrepareAndFinish();
                return;
            }
            if (!accept) dismiss?.Invoke();
            completion.TrySetResult(accept);
        }

        async Task PrepareAndFinish()
        {
            preparing = true;
            var hitTest = content.IsHitTestVisible;
            content.IsHitTestVisible = false;
            canvas.Focus();
            try { completion.TrySetResult(await prepareAccept!()); }
            catch (Exception error) { completion.TrySetException(error); }
            finally
            {
                content.IsHitTestVisible = hitTest;
                preparing = false;
            }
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
        SetPropertiesHeading(title, actions);
        dock.RestoreLayout(temporary, persist: false);
        var disabled = new[] { toolChrome, optionsHost }
            .Concat(dock.GetVisualDescendants().Concat(dock.LeftHost.GetVisualDescendants()).OfType<DockGroup>()
                .Where(group => group.Active != section))
            .Where(control => control.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        var inspector = PropertiesEditorContent(content, Finish, out apply, canApply, fixedHeader, cancelOnly);
        propertiesView.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        propertiesView.Content = inspector;
        propertiesView.Offset = default;
        canvas.FilterWorkspaceActive = true;
        canvas.InvalidateVisual();
        canvas.Focus();
        using var completed = completionToken.Register(() => Dispatcher.UIThread.Post(() => completion.TrySetResult(false)));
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

    private static Grid PropertiesEditorContent(Control content, Action<bool> finish, out Button apply, BindingBase? canApply = null,
        Control? fixedHeader = null, bool cancelOnly = false)
    {
        var cancel = Ui.TextButton("Cancel", () => finish(false));
        cancel.Classes.Add("dialog-secondary");
        apply = Ui.TextButton("Apply", () => finish(true), accent: true);
        if (canApply != null) apply.Bind(IsEnabledProperty, canApply);
        foreach (var button in new[] { cancel, apply })
        {
            button.Height = PanelParameter.ControlHeight;
            button.MinHeight = 0;
            button.Padding = Palette.CapsuleTextPadding;
        }
        apply.IsVisible = !cancelOnly;
        var buttons = Ui.Row(8, cancel, apply);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Name = "PropertiesEditorActions";
        var rows = Ui.Column(10, content, buttons);
        rows.Margin = new Thickness(12, 4, 12, 12);
        var scroll = new ScrollViewer
        {
            Name = "PropertiesEditorScroll", Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var inspector = new Grid { Name = "FilterWorkspace", RowDefinitions = new RowDefinitions("Auto,*") };
        if (fixedHeader != null)
        {
            fixedHeader.Margin = new Thickness(12, 4, 12, 4);
            inspector.Children.Add(fixedHeader);
        }
        Grid.SetRow(scroll, 1);
        inspector.Children.Add(scroll);
        return inspector;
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
        void RenderPreview() => _ = preview(settings with { ProgressiveBlur = blur });
        void Update(ProgressiveBlurSettings value)
        {
            if (value == blur) return;
            blur = value;
            RenderPreview();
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
            RenderPreview();
            return await ShowPropertiesEditor("Progressive Blur", rows) ? settings with { ProgressiveBlur = blur } : null;
        }
        finally
        {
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
        void RenderPreview() => _ = preview(settings with { RgbSplit = split });
        void Update(RgbSplitSettings value)
        {
            if (split == value) return;
            split = value;
            RenderPreview();
            canvas.InvalidateVisual();
        }
        var rows = Ui.Column(8);
        AdjustmentDialogs.AddRgbSplitControls(rows, split, () => split, Update, compact: true);
        bool makeLayers = false;
        if (target.CanSplitChannels)
            rows.Children.Add(Ui.TextButton("Split to Layers", () => { makeLayers = true; finishFilterWorkspace?.Invoke(false); }));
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
            RenderPreview();
            accepted = await ShowPropertiesEditor("RGB Split", rows);
        }
        finally
        {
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

    private Task<bool> ShowCameraRawProperties(Control content, Control compare, Control scopes, Func<Task<bool>> prepare) =>
        ShowPropertiesEditor("Camera Raw", content, compare, keepLayerList: false, fixedHeader: scopes, prepareAccept: prepare);
}
