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
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Action<bool>? finishFilterWorkspace;
    private Action<bool>? finishPropertiesSubEditor;
    private bool editingFilterProperties;

    internal async Task<SKColor?> PickPropertiesColor(string title, SKColor initial, Composa.ColorManagement.RgbProfile profile,
        Action<SKColor>? preview, Control? anchor = null)
    {
        if (session is not { } target || finishColor != null || finishPropertiesSubEditor != null) return null;
        var picker = new WorkingColorPicker(initial, profile, DisplayProfile, compact: true, colorMode: target.Document.ColorMode,
            showSampleHint: anchor != null);
        if (anchor != null)
        {
            var edit = new ColorEdit(this, target, null);
            SKColor? result = null;
            picker.Changed += color => edit.Preview(() => preview?.Invoke(color));
            await ShowLocalColor(anchor, title, picker,
                color => picker.Set(target.Document.Profile.ConvertColor(color, profile)), edit, accept =>
                {
                    if (accept) result = picker.Color;
                    else if (picker.Color != initial) preview?.Invoke(initial);
                });
            return result;
        }
        if (preview != null) picker.Changed += preview;
        picker.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter || e.Source is not TextBox) return;
            e.Handled = true;
            canvas.Focus();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        return await ShowPropertiesEditor(title, picker, keepLayerList: false, allowSubEditor: true) && session == target ? picker.Color : null;
    }

    private async Task<bool> ShowPropertiesEditor(string title, Control content, Control? actions = null,
        bool keepLayerList = true, BindingBase? canApply = null, Action? dismiss = null, Control? fixedHeader = null,
        bool cancelOnly = false, bool allowSubEditor = false, bool fullWorkspace = false, CancellationToken completionToken = default, Func<Task<bool>>? prepareAccept = null)
    {
        if (finishFilterWorkspace != null)
        {
            if (!allowSubEditor || finishPropertiesSubEditor != null) return false;
            var outer = finishFilterWorkspace;
            var barEnabled = optionsHost.IsEnabled;
            var railEnabled = toolChrome.IsEnabled;
            optionsHost.IsEnabled = toolChrome.IsEnabled = false;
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
                optionsHost.IsEnabled = barEnabled;
                toolChrome.IsEnabled = railEnabled;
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
            if (fixedHeader != null) fixedHeader.IsEnabled = false;
            canvas.Focus();
            try { completion.TrySetResult(await prepareAccept!()); }
            catch (Exception error) { completion.TrySetException(error); }
            finally
            {
                if (fixedHeader != null) fixedHeader.IsEnabled = true;
                content.IsHitTestVisible = hitTest;
                preparing = false;
            }
        }
        finishFilterWorkspace = Finish;
        editingFilterProperties = true;
        CloseExtraOptions();
        var optionsVisible = optionsHost.IsVisible;
        var documentBarVisible = documentBar.IsVisible;
        var previousBar = optionsHost.Child;
        var rail = (ScrollViewer)toolSurface.Child!;
        var previousTools = (StackPanel)rail.Content!;
        var previousOffset = rail.Offset;
        var layout = dock.CaptureLayout();
        var focusedPanels = dock.FocusedPanels.ToArray();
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
            // Keep the minimized editor and its in-progress prompt in place. Rail controls
            // are disabled during preview, and removing them would also move the canvas.
            if (dock.IsMinimized(sibling) || sibling.State.Compact) continue;
            if (dock.ShareTabs(sibling, section)) temporary[sibling.Title] = sibling.State with { ActiveTab = false, Visible = false };
            else if (sibling != info && !(keepLayers && dock.ShareTabs(sibling, layersPanel)))
                temporary[sibling.Title] = sibling.State with { Visible = false };
        }
        temporary[section.Title] = section.State with
        {
            Visible = true, Collapsed = false, ActiveTab = true, IconOnly = false
        };
        var outerScroll = propertiesView.VerticalScrollBarVisibility;
        var oldOffset = propertiesView.Offset;
        var collapsed = section.TemporarilyCollapsed;
        section.TemporarilyCollapsed = false;
        section.ExtraHeight = 0;
        section.IsEditing = true;
        SetPropertiesHeading(title, fullWorkspace ? null : actions);
        dock.RestoreLayout(temporary, persist: false);
        var disabled = dock.GetVisualDescendants().Concat(dock.LeftHost.GetVisualDescendants()).OfType<DockGroup>()
            .Where(group => group.Active != section)
            .Where(control => control.IsEnabled).ToArray();
        foreach (var control in disabled) control.IsEnabled = false;
        var inspector = PropertiesEditorContent(content, Finish, out apply, canApply, fixedHeader, cancelOnly);
        propertiesView.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        propertiesView.Content = inspector;
        propertiesView.Offset = default;
        canvas.FilterWorkspaceActive = true;
        var hand = new ToggleButton
        {
            Name = "PreviewHand", Content = Icons.Create(Icons.Hand, 17), Classes = { "layout-toggle" },
            Width = 36, Height = 32, MinWidth = 0, MinHeight = 0, Padding = default,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        Locale.Tip(hand, "Hand");
        Avalonia.Automation.AutomationProperties.SetName(hand, Locale.T("Hand"));
        hand.IsCheckedChanged += (_, _) => { canvas.PreviewPan = hand.IsChecked == true; canvas.Focus(); };
        Button ZoomButton(Icons.Icon glyph, string tip, Action action)
        {
            var button = Ui.IconButton(glyph, tip, action, 17);
            button.Width = hand.Width;
            button.Height = hand.Height;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            return button;
        }
        rail.Content = new StackPanel
        {
            Orientation = previousTools.Orientation, Spacing = 2, Margin = previousTools.Margin,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { hand, ZoomButton(Icons.ZoomIn, "Zoom in (Ctrl++)", canvas.ZoomIn),
                ZoomButton(Icons.ZoomOut, "Zoom out (Ctrl+-)", canvas.ZoomOut) }
        };
        rail.Offset = default;
        var heading = Ui.Label(Locale.T(title), weight: FontWeight.SemiBold);
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        // Use the same command row at either height. Keeping a single instance preserves
        // validation, keyboard access and the exact same commit/cancel path.
        var commands = (StackPanel)apply.Parent!;
        var rows = (Grid)commands.Parent!;
        var footerMargin = commands.Margin;
        var destination = new Border();
        var tools = new Border { VerticalAlignment = VerticalAlignment.Center };
        var bar = PaintLayout.Columns("*,Auto", 10, heading, Ui.Row(14, tools, destination));
        bar.Name = "PreviewOptions";
        optionsHost.Child = bar;
        void FitPreview(object? sender, SizeChangedEventArgs? args)
        {
            // In a very short window leave room for fields and actions while switching documents is locked.
            documentBar.IsVisible = documentBarVisible && ClientSize.Height >= 340;
            optionsHost.IsVisible = optionsVisible && ClientSize.Height >= 380;
            if (!fullWorkspace) return;
            if (optionsHost.IsVisible && destination.Child == null)
            {
                SetPropertiesHeading(title);
                tools.Child = actions;
                rows.Children.Remove(commands);
                commands.Margin = default;
                destination.Child = commands;
            }
            else if (!optionsHost.IsVisible)
            {
                if (destination.Child != null)
                {
                    destination.Child = null;
                    commands.Margin = footerMargin;
                    rows.Children.Add(commands);
                }
                tools.Child = null;
                SetPropertiesHeading(title, actions);
            }
        }
        SizeChanged += FitPreview;
        FitPreview(null, null);
        canvas.InvalidateVisual();
        canvas.Focus();
        using var completed = completionToken.Register(() => Dispatcher.UIThread.Post(() => completion.TrySetResult(false)));
        try { return await completion.Task; }
        finally
        {
            SizeChanged -= FitPreview;
            optionsHost.IsVisible = optionsVisible;
            documentBar.IsVisible = documentBarVisible;
            finishFilterWorkspace = null;
            canvas.FilterWorkspaceActive = false;
            canvas.PreviewPan = false;
            tools.Child = null;
            optionsHost.Child = previousBar;
            rail.Content = previousTools;
            rail.Offset = previousOffset;
            propertiesView.Content = null;
            propertiesView.VerticalScrollBarVisibility = outerScroll;
            foreach (var control in disabled) control.IsEnabled = true;
            section.TemporarilyCollapsed = collapsed;
            section.IsEditing = false;
            SetPropertiesHeading("Canvas");
            dock.RestoreLayout(layout, persist: false);
            editingFilterProperties = false;
            RebuildOptions();
            dock.RestoreFocus(focusedPanels);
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
        buttons.Margin = new Thickness(14, 12, 14, 12);
        var settings = Ui.Column(8, content);
        settings.Margin = new Thickness(14, 4, 14, 0);
        var scroll = new ScrollViewer
        {
            Name = "PropertiesEditorScroll", Content = settings,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        // The outer grid measures the available space. The inner grid takes only the
        // height it needs, with the settings giving way to the footer on overflow.
        var inspector = new Grid { Name = "FilterWorkspace" };
        var rows = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), VerticalAlignment = VerticalAlignment.Top };
        inspector.Children.Add(rows);
        if (fixedHeader != null)
        {
            var header = new Border { Name = "PropertiesEditorHeader", Padding = new Thickness(14, 4), Child = fixedHeader };
            rows.Children.Add(header);
            // On very short windows scroll the scopes with the fields, leaving a usable
            // viewport even when the header alone is taller than the entire inspector.
            inspector.SizeChanged += (_, size) =>
            {
                var footerHeight = buttons.Parent == rows ? buttons.DesiredSize.Height : 0;
                var pin = size.NewSize.Height >= fixedHeader.DesiredSize.Height + header.Padding.Top +
                    header.Padding.Bottom + footerHeight + 64;
                if (pin == (header.Child != null)) return;
                if (pin)
                {
                    settings.Children.Remove(fixedHeader);
                    header.Child = fixedHeader;
                }
                else
                {
                    header.Child = null;
                    settings.Children.Insert(0, fixedHeader);
                }
                header.IsVisible = pin;
            };
        }
        Grid.SetRow(scroll, 1);
        Grid.SetRow(buttons, 2);
        rows.Children.Add(scroll);
        rows.Children.Add(buttons);
        return inspector;
    }

    private async Task<bool> ShowFilterEditor(EditorSession target, Layer? layer, string title, Control content,
        Func<Task<bool>>? prepare = null, Control? actions = null, Control? scopes = null, bool smart = false)
    {
        var name = layer?.Name;
        if (!smart)
        {
            if (target.IsEditingAlphaChannel) name = target.EditingAlphaChannel;
            else if (target.IsEditingMask) name += " · " + Locale.T(target.IsEditingSmartFilterMask ? "Smart filter mask" : "Layer mask");
            else if (target.IsEditingComponent) name += " · " + target.EditingRgbChannels;
        }
        var caption = Ui.Label(name ?? Locale.T("Canvas"), Palette.Secondary, 12);
        caption.Name = "FilterTarget";
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(caption, caption.Text);
        if (actions == null)
        {
            var compare = PanelParameter.OriginalComparison("FilterOriginal");
            compare.IsCheckedChanged += (_, _) =>
            {
                if (editingFilterProperties && session == target && target.IsInteracting && TopLevel.GetTopLevel(compare) == this)
                    target.ShowFilterOriginal(compare.IsChecked == true);
            };
            actions = compare;
        }
        var header = Ui.Column(6, caption);
        if (!smart && activeFilter is { CanSwitch: true } application && application.Owner == target && title != "Liquify")
        {
            var choose = Ui.Switch("Smart filter", false, application.Switch);
            choose.Name = "KeepFilterEditable";
            Locale.Tip(choose, "Keep settings editable. Painting on this layer will require rasterization.");
            header.Children.Add(choose);
        }
        else if (smart || target.Selection != null)
        {
            var mode = Ui.Label(Locale.T(smart ? "Smart filter · entire layer" : "Selected pixels"), Palette.Secondary, 12);
            mode.TextWrapping = TextWrapping.Wrap;
            header.Children.Add(mode);
        }
        if (scopes != null) header.Children.Add(scopes);
        try
        {
            return await ShowPropertiesEditor(title, content, actions, keepLayerList: scopes == null, fullWorkspace: true,
                fixedHeader: header, prepareAccept: prepare);
        }
        finally { target.ShowFilterOriginal(false); }
    }

    private async Task<FilterSettings?> ProgressiveBlur(EditorSession target, FilterSettings settings,
        Func<FilterSettings, Task<bool>> preview, Action invalidate, Func<FilterSettings, Task<bool>> prepare)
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
            return await ShowFilterEditor(target, target.ActiveLayer, "Progressive Blur", rows,
                () => prepare(settings with { ProgressiveBlur = blur })) ? settings with { ProgressiveBlur = blur } : null;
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
        Func<FilterSettings, Task<bool>> preview, Action invalidate, Func<FilterSettings, Task<bool>> prepare)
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
            accepted = await ShowFilterEditor(target, target.ActiveLayer, "RGB Split", rows,
                () => prepare(settings with { RgbSplit = split }));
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

}
