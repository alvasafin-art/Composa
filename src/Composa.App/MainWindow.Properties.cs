using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.Text;

namespace Composa.App;

public sealed partial class MainWindow
{
    // A local function inside BuildObjectProperties shares its compiler-generated closure
    // with callbacks that capture Layer. Detached Avalonia controls can retain that closure.
    // Give the resolver its own scope and borrow the session while its tab is live.
    private Func<Layer?> InspectorLayerTarget(EditorSession target, Guid layerId, OptionsTarget? binding = null)
    {
        var owner = new WeakReference<EditorSession>(target);
        return () => owner.TryGetTarget(out var liveSession) && session == liveSession &&
            (binding == null || binding == optionsTarget) && liveSession.ActiveLayer is { } live &&
            live.Id == (binding?.LayerId ?? layerId) ? live : null;
    }

    private void SetPropertiesHeading(string title, Control? actions = null)
    {
        var section = dock.Section("Properties");
        section.ContextTitle = Locale.T(title);
        section.ContextActions = actions;
        if (section.Frame is DockGroup group && group.Active == section) group.UpdateHeading();
    }

    private static Grid PropertyPair(Control first, Control second, double minPairedWidth = 215)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        row.RowDefinitions = new RowDefinitions("Auto,Auto");
        row.Children.Add(first); AddAt(row, second, 1);
        row.SizeChanged += (_, e) =>
        {
            bool stack = e.NewSize.Width < minPairedWidth;
            if (stack == (Grid.GetRow(second) == 1)) return;
            row.RowSpacing = stack ? 8 : 0;
            Grid.SetColumnSpan(first, stack ? 2 : 1);
            Grid.SetColumn(second, stack ? 0 : 1);
            Grid.SetColumnSpan(second, stack ? 2 : 1);
            Grid.SetRow(second, stack ? 1 : 0);
        };
        return row;
    }

    private static Panel PropertyUnit(string name, out TextBlock label, Action? switchUnit = null)
    {
        var unit = new Panel();
        if (switchUnit != null)
        {
            var button = new Button
            {
                Classes = { "flat" }, Padding = default, MinWidth = 0, MinHeight = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
            };
            var tip = name + " units · switch between pixels and percent of font size";
            AutomationProperties.SetName(button, tip);
            Locale.Tip(button, tip);
            button.Click += (_, _) => switchUnit();
            unit.Children.Add(button);
        }
        label = Ui.Label(Locale.T("px"), Palette.Secondary, 12);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.IsHitTestVisible = false;
        unit.Children.Add(label);
        return unit;
    }

    private static Border PropertyNumber(NumericUpDown number, Icons.Icon icon, string name, Control unit)
    {
        var field = new Grid { ColumnDefinitions = new ColumnDefinitions("16,*,Auto"), ColumnSpacing = 4 };
        unit.MinWidth = 22;
        var symbol = new Border { Background = Avalonia.Media.Brushes.Transparent, Child = Icons.Create(icon, 16, Palette.Weak) };
        field.Children.Add(symbol);
        number.Width = double.NaN;
        number.MinWidth = 0;
        number.FontSize = 13;
        number.FontWeight = Avalonia.Media.FontWeight.Normal;
        number.Padding = default;
        number.Background = Avalonia.Media.Brushes.Transparent;
        number.BorderThickness = default;
        number.HorizontalAlignment = HorizontalAlignment.Stretch;
        number.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(number, name);
        AddAt(field, number, 1);
        AddAt(field, unit, 2);
        return Ui.EditableSurface(new Border
        {
            Height = 30, Padding = Palette.CompactCapsulePadding, CornerRadius = Palette.FieldRadius,
            Child = field, ClipToBounds = true
        }, number);
    }

    private Action? syncBrushColor;
    private Action? syncGradientColors;

    // A rule belongs between independent property families. The surrounding
    // StackPanel supplies the spacing, including when rows are disclosed.
    private static Border InspectorRule() => new()
    {
        Height = 1, Background = Palette.Rule, IsHitTestVisible = false
    };

    private void BuildObjectProperties()
    {
        if (editingFilterProperties) return;
        geometryHost.Child = null;
        syncBrushColor = syncGradientColors = null;
        if (session is not { } s) { SetPropertiesHeading("Canvas"); return; }
        if (!dock.Section("Properties").State.Visible) return;
        var body = new StackPanel { Name = "ObjectProperties", Margin = new Thickness(14, 5, 14, 14), Spacing = 8 };
        PopulateObjectProperties(body, s);
        if (s.Tool != Tool.Artboard && s.ActiveLayer is { Pixels: not null } active && !s.IsEditingText && !s.IsEditingMask &&
            !s.IsEditingChannel && s.Document.SelectedLayerIds.Count == 1 && s.WarpEdit == null &&
            s.SelectedFilterBlending == null && HasStandardOptions && upscaleChoice == null &&
            optionsLayoutInspector != LayoutInspector.Preview)
            AddEffectList(body, InspectorLayerTarget(s, active.Id, optionsTarget));
        propertiesView.Content = body;
        ArrangeInspectorGeometry();
        SyncEffectPopup(s, body);
    }

    private void PopulateObjectProperties(StackPanel body, EditorSession s)
    {
        if (upscaleChoice is { } choice) { SetPropertiesHeading("Upscale"); BuildUpscaleProperties(body, choice); return; }
        if (VisibleSceneModel is { } model) { SetPropertiesHeading("3D Model"); ModelProperties(body, model); return; }
        if (VisibleHarmonize is { } shadow) { SetPropertiesHeading("Geometric Harmonize"); BuildHarmonizeProperties(body, shadow); return; }
        if (VisibleCamera is { } camera) { body.Spacing = 3; BuildCameraProperties(body, camera); return; }
        if (VisibleDepthEdit is { } depth) { body.Spacing = 3; BuildDepthProperties(body, depth); return; }
        if (VisibleMockup is { } mockup) { body.Spacing = 3; BuildSmartMockupProperties(body, mockup); return; }
        var layer = s.ActiveLayer;
        if (s.Tool == Tool.Artboard)
        {
            var selectedArtboard = layer == null && s.ActiveArtboard is { IsPasteboard: false } ? s.ActiveArtboard : null;
            SetPropertiesHeading(selectedArtboard == null ? "New Artboard" : "Artboard");
            if (selectedArtboard != null) BuildArtboardProperties(body, selectedArtboard.Id);
            BuildArtboardPresets(body, s, selectedArtboard != null);
            return;
        }
        if (s.SelectedFilterBlending != null && optionsPresentation.DetailLayer is { } detail && layer == detail)
        {
            BuildLayerDetail(body, s, detail);
            return;
        }
        if (s.Tool == Tool.Gradient && (s.IsEditingChannel || s.IsEditingMask || layer?.PlacedGradient == null || optionsPresentation.SelectionCount > 1))
        {
            var defaults = Ui.Column(6, Ui.Label(Locale.T("New gradient"), Palette.Secondary));
            BuildGradientProperties(defaults, s, null);
            body.Children.Add(defaults);
        }

        if (s.IsEditingChannel)
        {
            var channels = s.EditingRgbChannels;
            var components = (channels.HasFlag(RgbChannels.Red) ? "R" : "") +
                (channels.HasFlag(RgbChannels.Green) ? "G" : "") + (channels.HasFlag(RgbChannels.Blue) ? "B" : "");
            SetPropertiesHeading(s.IsEditingAlphaChannel ? "Alpha channel" : "Channel");
            body.Children.Add(Ui.Label(s.EditingAlphaChannel ?? components));
            return;
        }
        if (s.IsEditingMask && layer != null)
        {
            SetPropertiesHeading(s.IsEditingSmartFilterMask ? "Smart filter mask" : "Layer mask", ObjectActions());
            if (s.IsEditingSmartFilterMask) body.Children.Add(Ui.Label(layer.Name, Palette.Subheading));
            else BuildMaskProperties(body, s, layer);
            return;
        }
        if (layer == null && s.ActiveArtboard is { IsPasteboard: false } board)
        {
            SetPropertiesHeading("Artboard");
            BuildArtboardProperties(body, board.Id);
            return;
        }
        if (optionsLayoutInspector != LayoutInspector.Preview && SupportsMixedGeometry(s))
        {
            var coordinates = moveCoordinates;
            if (coordinates == null)
            {
                var fields = new StackPanel();
                BuildTransformFields(fields, properties: true);
                coordinates = CoordinateGrid(fields);
            }
            if (coordinates.Body.Parent is Panel previous) previous.Children.Remove(coordinates.Body);
            coordinates.Scale.Text = "—";
            var mixed = Ui.Column(8, InspectorHeading("Position and size", PathOperationsButton(s)), coordinates.Body, InspectorRule());
            mixed.Name = "InspectorGeometry";
            mixed.IsEnabled = !s.SelectedRoots().Any(s.PositionLocked);
            body.Children.Add(mixed);
            refreshOptions?.Invoke();
        }
        if (optionsLayoutInspector != LayoutInspector.Preview && !s.IsEditingMask && !s.IsEditingComponent &&
            s.TextEdit == null && s.Document.SelectedLayerIds.Count > 1 && s.SelectedRoots() is { Count: > 1 } selected &&
            (layer?.Shape != null && selected.All(l => l.Shape != null) || layer?.Text != null && selected.All(l => l.Text != null)))
        {
            SetPropertiesHeading($"{Locale.T(layer.Shape != null ? "Shape" : "Text")} · {selected.Count}", ObjectActions());
            var fields = Ui.Column(8);
            fields.Name = "SharedLayerProperties";
            fields.IsEnabled = !selected.Any(s.PixelsLocked);
            body.Children.Add(fields);
            if (layer.Shape != null)
            {
                var same = selected.All(l => l.Shape!.Kind == layer.Shape.Kind);
                BuildShapeFields(fields, includeStrokeControls: same, paintOnly: !same);
            }
            else
            {
                BuildTextFields(fields, properties: true);

            }
            if (optionsLayoutInspector == LayoutInspector.Offer) AddLayoutOffer(body, s);
            return;
        }
        if (optionsLayoutInspector != LayoutInspector.Preview && !s.IsEditingText &&
            optionsPresentation.SelectionCount > 1 && s.SelectedRoots() is { Count: > 1 } objects)
        {
            SetPropertiesHeading($"{Locale.T("Selected layers")} · {objects.Count}", ObjectActions());
            if (!SupportsMixedGeometry(s)) body.Children.Add(Ui.Label(Locale.T("Mixed"), Palette.Secondary));
            body.Children.Add(InspectorHeading("Appearance", SupportsMixedGeometry(s) ? null : PathOperationsButton(s)));
            body.Children.Add(InspectorRail(OpacityField(s)));
            if (optionsLayoutInspector == LayoutInspector.Offer) AddLayoutOffer(body, s);
            return;
        }
        if (optionsLayoutInspector == LayoutInspector.Preview)
        {
            SetPropertiesHeading("Auto Layout Preview");
            AddLayoutOffer(body, s);
            return;
        }
        if (layer == null)
        {
            SetPropertiesHeading("Canvas");
            body.Margin = new Thickness(15, 10, Ui.OverlayScrollBarGutter, 14);
            body.Spacing = 13;
            NumericUpDown Dimension(string name, double value, double max)
            {
                var field = Ui.Number(value, 1, max, _ => { }, format: "0.##");
                field.Width = double.NaN; field.Height = 30; field.HorizontalAlignment = HorizontalAlignment.Stretch;
                field.VerticalContentAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(field, name);
                field.Name = "CanvasProperty" + name;
                return field;
            }
            var width = Dimension("Width", s.Document.Width, DocumentLimits.MaxSide);
            var height = Dimension("Height", s.Document.Height, DocumentLimits.MaxSide);
            var density = Dimension("Resolution", s.Document.Resolution, 9600);
            var swap = Ui.IconButton(Icons.Swap, "Swap width and height", () => Resize(s.Document.Height, s.Document.Width));
            swap.Name = "SwapCanvasPropertiesDimensions";
            body.Children.Add(CanvasLayoutEditor.Dimensions(width, height, swap));
            var syncingMode = false;
            var mode = Ui.Combo(Enum.GetValues<CanvasColorMode>(), s.Document.ColorMode, mode => mode.ToString(),
                value => { if (!syncingMode) s.SetCanvasColorMode(value); }, double.NaN);
            Locale.Tip(mode, "CMYK TIFF output · RGB editing preview · no print ICC profile");
            body.Children.Add(CanvasLayoutEditor.Pair(CanvasLayoutEditor.Field("Resolution", density, "ppi"), CanvasLayoutEditor.Field("Color mode", mode)));
            body.Children.Add(Ui.Separator(vertical: false));
            var grid = new CanvasLayoutEditor(s.SetCanvasLayout);
            body.Children.Add(grid);
            var syncingDimensions = false;
            var last = (s.Document.Width, s.Document.Height, s.Document.Resolution);
            grid.Show(s.Document.Layout, last.Width, last.Height);
            width.ValueChanged += (_, e) =>
            {
                if (!syncingDimensions && e.NewValue is { } w) Resize((int)Math.Round(w), s.Document.Height);
            };
            height.ValueChanged += (_, e) =>
            {
                if (!syncingDimensions && e.NewValue is { } h) Resize(s.Document.Width, (int)Math.Round(h));
            };
            density.ValueChanged += (_, e) =>
            {
                if (!syncingDimensions && e.NewValue is { } dpi) s.SetCanvasResolution((double)dpi);
            };
            void Resize(int w, int h)
            {
                if (session != s || s.ActiveLayer != null) return;
                try { Busy(() => s.ResizeCanvas(w, h, Anchor.TopLeft)); }
                catch (Exception error)
                {
                    SyncDimensions();
                    ShowProblem(error.Message);
                }
            }
            void SyncDimensions()
            {
                syncingDimensions = true;
                width.Value = s.Document.Width;
                height.Value = s.Document.Height;
                density.Value = (decimal)s.Document.Resolution;
                syncingDimensions = false;
            }
            refreshOptions += () =>
            {
                var current = (s.Document.Width, s.Document.Height, s.Document.Resolution);
                syncingMode = true;
                mode.SelectedIndex = (int)s.Document.ColorMode;
                syncingMode = false;
                grid.Show(s.Document.Layout, current.Width, current.Height);
                if (current == last) return;
                last = current;
                SyncDimensions();
            };
            return;
        }
        if (layer.PlacedGradient != null && s.WarpEdit == null)
        {
            BuildGradientProperties(body, s, layer);
            if (CanShowMoveDimensions(s)) AddMoveDimensions(body, InspectorLayerTarget(s, layer.Id));
            return;
        }
        SetPropertiesHeading(s.WarpEdit != null ? "Warp" : layer.IsGroup ? "Group" :
            layer.IsAdjustment ? "Adjustment layer" : layer.Text != null ? "Text" :
            layer.Shape != null ? "Shape" : layer.IsSmartObject ? "Smart object" : "Raster layer", s.WarpEdit != null || s.IsEditingText ? null : ObjectActions());

        if (layer.IsAdjustment)
        {
            if (layer.SceneDepth is { } effect)
            {
                body.Children.Add(Flat(DepthName(effect.Kind) + "…", () => StartSceneDepth(effect.Kind, layer)));
                if (effect.Kind == SceneDepthKind.RangeMask) body.Children.Add(Flat("Remove Depth Range Mask", () => s.RemoveSceneDepthMask(layer)));
            }
            else if (layer.Adjustment != null)
                body.Children.Add(Flat("Depth Range Mask…", () => StartSceneDepth(SceneDepthKind.RangeMask, layer)));
        }
        var layerId = layer.Id;
        // Avalonia can retain detached controls. Resolve their target on demand so an
        // old inspector cannot keep a closed layer's bitmap alive.
        var CurrentLayer = InspectorLayerTarget(s, layerId, optionsTarget);
        if (s.Tool == Tool.Brush && layer is { IsLive: false, Pixels: not null })
        {
            BuildBrushColorProperties(body, s, CurrentLayer);
        }
        void Dimensions()
        {
            if (!CanShowMoveDimensions(s)) return;
            if (layer.Pixels == null || layer.IsAdjustment || layer.PlacedGradient != null || s.IsEditingText || s.WarpEdit != null)
            {
                AddMoveDimensions(body, CurrentLayer);
                return;
            }
            var coordinates = moveCoordinates;
            if (coordinates == null)
            {
                var fields = new StackPanel();
                BuildTransformFields(fields, properties: true);
                if (fields.Children.Count != 5) { AddMoveDimensions(body, CurrentLayer); return; }
                coordinates = CoordinateGrid(fields);
            }
            else if (coordinates.Body.Parent is Panel previous) previous.Children.Remove(coordinates.Body);
            AddGeometry(body, coordinates, CurrentLayer);
        }
        Dimensions();
        AddVectorMaskActions(body, CurrentLayer);
        if (optionsLayoutInspector == LayoutInspector.Group)
            AddGroupLayoutProperties(body, s, CurrentLayer);

        if (s.PixelsLocked(layer) && (layer.Shape != null || layer.Text != null)) body.IsEnabled = false;
        if (layer.Text != null)
        {
            BuildTextFields(body, properties: true);
            if (optionsLayoutInspector == LayoutInspector.Child) AddChildLayoutProperties(body, s, CurrentLayer);

            return;
        }
        if (EditorSession.SupportsStyle(layer, LayerStyleKind.Appearance))
        {
            body.Children.Add(InspectorHeading("Appearance", StylePicker(s, CurrentLayer, LayerStyleKind.Appearance)));
            if (layer.Shape?.IsRectangle() != true) body.Children.Add(InspectorRail(OpacityField(s)));
        }
        if (layer.Shape != null) BuildShapeFields(body, includeStrokeControls: true);
        if (optionsLayoutInspector == LayoutInspector.Child) AddChildLayoutProperties(body, s, CurrentLayer);
        refreshOptions?.Invoke();
    }

    private sealed record ObjectGeometry(StackPanel Body, TextBlock Scale);

    private void AddGeometry(StackPanel body, ObjectGeometry coordinates, Func<Layer?> currentLayer)
    {
        var heading = InspectorHeading("Position and size");
        var scale = coordinates.Scale;
        void UpdateSummary()
        {
            if (currentLayer() is not { Pixels: { } pixels } item) return;
            var x = $"{100 * item.Transform.Width / pixels.Width:0.##}%";
            var y = $"{100 * item.Transform.Height / pixels.Height:0.##}%";
            scale.Text = x == y ? x : $"{x} × {y}";
        }
        refreshOptions += UpdateSummary;
        UpdateSummary();
        var geometry = Ui.Column(8, heading, coordinates.Body, InspectorRule());
        geometry.Name = "InspectorGeometry";
        body.Children.Insert(0, geometry);
    }

    private static Grid InspectorHeading(string key, Control? action = null)
    {
        var label = Ui.Label(Locale.T(key), weight: Avalonia.Media.FontWeight.SemiBold);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        var heading = PaintLayout.Columns("*,Auto", 4, label, action ?? new Border());
        heading.MinHeight = 24;
        return heading;
    }

    private static Grid InspectorRail(Control fields, Control? action = null) =>
        PaintLayout.Columns("*,28", 8, fields, action ?? new Border());

    private Control InspectorOpacitySlider(EditorSession editor)
    {
        var field = new LayerOpacityField("InspectorLayerOpacity", precise: true);
        var owner = new WeakReference<EditorSession>(editor);
        (Layer[] Layers, double[] Values)? drag = null;
        field.Changed += n =>
        {
            if (!owner.TryGetTarget(out var live) || live != session) return;
            if (drag == null)
            {
                if (live.IsInteracting) return;
                if (!field.IsPointerEditing) { live.ChangeSelectedOpacity(n / 100); return; }
                var layers = live.SelectedRoots().ToArray();
                if (layers.Any(live.IsLocked) || layers.All(l => l.Opacity == n / 100)) return;
                drag = (layers, layers.Select(l => l.Opacity).ToArray());
                live.BeginCanvasPropertyEdit("Opacity");
            }
            live.SetOpacity(drag.Value.Layers, n / 100);
        };
        field.EditEnded += () =>
        {
            var before = drag;
            drag = null;
            if (before is not { } start || !owner.TryGetTarget(out var live) || !live.IsInteracting) return;
            if (start.Layers.Select(l => l.Opacity).SequenceEqual(start.Values)) live.Cancel();
            else live.CommitOpacityDrag();
        };
        void Sync()
        {
            if (!owner.TryGetTarget(out var live) || field.IsPointerEditing) return;
            var opacity = live.ActiveLayer?.Opacity ?? 1;
            var layers = live.SelectedRoots();
            field.IsEnabled = !layers.Any(live.IsLocked);
            field.ShowValue(opacity * 100, layers.Any(l => l.Opacity != opacity));
        }
        refreshOptions += Sync;
        Sync();
        return Ui.Column(4, PaintLayout.Caption(Locale.T("Opacity")), field);
    }

    private Control OpacityField(EditorSession editor, bool compact = false)
    {
        if (!compact) return InspectorOpacitySlider(editor);
        var updating = false;
        var owner = new WeakReference<EditorSession>(editor);
        var value = Ui.Number(100, 0, 100, n =>
        {
            if (!updating && owner.TryGetTarget(out var live) && live == session && !live.IsInteracting) live.ChangeSelectedOpacity(n / 100);
        }, format: "0.##");
        value.Name = "InspectorLayerOpacity";
        void Sync()
        {
            updating = true;
            if (owner.TryGetTarget(out var live))
            {
                var opacity = live.ActiveLayer?.Opacity ?? 1;
                value.PlaceholderText = Locale.T("Mixed");
                value.Value = live.Document.SelectedLayerIds.Count > 1 && live.SelectedRoots().Any(l => l.Opacity != opacity)
                    ? null : (decimal)(opacity * 100);
            }
            updating = false;
        }
        refreshOptions += Sync;
        Sync();
        var percent = Ui.Label("%", Palette.Secondary, 12);
        percent.VerticalAlignment = VerticalAlignment.Center;
        var input = PropertyNumber(value, new Icons.Icon("M12 3a9 9 0 1 0 0 18a9 9 0 1 0 0-18 M12 3v18 M16 5v14"), "Opacity", percent);
        percent.MinWidth = 0;
        value.TextAlignment = Avalonia.Media.TextAlignment.Right;
        if (input.Child is Grid row) row.ColumnSpacing = 2;
        return Ui.Column(4, PaintLayout.Caption(Locale.T("Opacity")), input);
    }

    private static Border GeometryCell(Control caption, NumericUpDown value)
    {
        caption.Width = 18;
        caption.VerticalAlignment = VerticalAlignment.Center;
        if (caption is TextBlock label)
        {
            label.TextAlignment = Avalonia.Media.TextAlignment.Center;
            label.FontSize = 12;
            label.Foreground = Palette.Weak;
        }
        value.FontWeight = Avalonia.Media.FontWeight.Normal;
        value.FontSize = 13;
        value.MinWidth = 0;
        value.Width = double.NaN;
        value.HorizontalAlignment = HorizontalAlignment.Stretch;
        value.Padding = default;
        value.Background = Avalonia.Media.Brushes.Transparent;
        value.BorderThickness = default;
        var rotation = value.Name?.EndsWith("Rotation", StringComparison.Ordinal) == true;
        if (!rotation) AutomationProperties.SetName(value, ((TextBlock)caption).Text);
        var unit = Ui.Label(rotation ? "°" : "", Palette.Secondary, 12);
        unit.VerticalAlignment = VerticalAlignment.Center;
        unit.IsVisible = rotation;
        return Ui.EditableSurface(new Border
        {
            Height = 30, CornerRadius = Palette.FieldRadius, ClipToBounds = true,
            Padding = new Thickness(5, 0, 7, 0),
            Child = PaintLayout.Columns("Auto,*,Auto", 4, caption, value, unit)
        }, value);
    }

    private ObjectGeometry CoordinateGrid(StackPanel fields)
    {
        // The toolbar also uses the original transform controls for channel edits.
        // Only the object inspector needs inset labels and a shared centre column.
        var cells = new List<Border>();
        foreach (var row in fields.Children.Cast<StackPanel>())
        {
            var caption = row.Children[0];
            var value = (NumericUpDown)row.Children[1];
            row.Children.Clear();
            cells.Add(GeometryCell(caption, value));
        }
        fields.Children.Clear();
        var link = Ui.ProportionsLink("LinkObjectSize", constrainObjectSize);
        link.Width = 28;
        link.VerticalAlignment = VerticalAlignment.Center;
        link.Margin = default;
        link.Click += (_, _) => constrainObjectSize = link.IsChecked == true;
        var scale = Ui.Label("", Palette.Secondary, 12);
        scale.Name = "MoveLayerScale";
        scale.VerticalAlignment = VerticalAlignment.Center;
        var title = Ui.Label(Locale.T("Scale"), Palette.Secondary, 12);
        title.VerticalAlignment = VerticalAlignment.Center;
        var readout = PaintLayout.Columns("*,Auto", 4, title, scale);
        readout.ClipToBounds = true;
        readout.Margin = new Thickness(5, 0, 3, 0);
        Locale.Tip(readout, "Scale");
        void FitScaleLabel() => title.IsVisible = readout.Bounds.Width >= scale.DesiredSize.Width + 62;
        readout.SizeChanged += (_, _) => FitScaleLabel();
        scale.SizeChanged += (_, _) => FitScaleLabel();
        static Grid Pair(Control first, Control second, Control? middle = null) =>
            InspectorRail(PaintLayout.Columns("*,*", 8, first, second), middle);
        return new(Ui.Column(8, Pair(cells[0], cells[1]), Pair(cells[2], cells[3], link), Pair(cells[4], readout)), scale);
    }

    private static bool SupportsMixedGeometry(EditorSession editor) =>
        editor.Document.SelectedLayerIds.Count > 1 && !editor.IsEditingText && !editor.IsEditingChannel && !editor.IsEditingMask &&
        editor.WarpEdit == null && editor.SelectedRoots() is { Count: > 1 } selection &&
        selection.All(l => l.Pixels != null && !l.IsGroup && !l.IsAdjustment && l.PlacedGradient == null);

    private static bool CanShowMoveDimensions(EditorSession editor) =>
        editor is { IsEditingMask: false, IsEditingComponent: false } &&
        editor.Document.SelectedLayerIds.Count == 1 && editor.ActiveLayer is { HasPixels: true } or { IsGroup: true };

    private void AddMoveDimensions(StackPanel body, Func<Layer?> current)
    {
        var size = Ui.Label("");
        size.Name = "MoveLayerSize";
        var scale = Ui.Label("");
        scale.Name = "MoveLayerScale";
        var sizeField = CanvasLayoutEditor.Field("Layer size", size);
        var scaleField = CanvasLayoutEditor.Field("Scale", scale);
        var rows = PropertyPair(sizeField, scaleField);
        body.Children.Add(rows);

        void Update()
        {
            if (current() is not { } layer) return;
            var frame = layer.ControlTransform;
            var bounds = layer.IsGroup ? EditorSession.LayoutBounds(layer) : default;
            rows.IsVisible = layer.Pixels != null || !bounds.IsEmpty;
            size.Text = layer.IsGroup
                ? $"{bounds.Width:0.##} × {bounds.Height:0.##}{Locale.Unit(" px")}"
                : $"{frame.Width:0.##} × {frame.Height:0.##}{Locale.Unit(" px")}";
            scaleField.IsVisible = layer.Pixels != null;
            if (layer.Pixels is not { } pixels) return;
            var x = layer.Transform.Width / pixels.Width;
            var y = layer.Transform.Height / pixels.Height;
            var width = $"{x * 100:0.##}%";
            var height = $"{y * 100:0.##}%";
            scale.Text = width == height ? width : $"{width} × {height}";
        }

        refreshOptions += Update;
        Update();
    }

    private void BuildBrushColorProperties(StackPanel body, EditorSession source, Func<Layer?> CurrentLayer)
    {
        var owner = new WeakReference<EditorSession>(source);
        var color = new WorkingColorPicker(source.Foreground, source.Document.Profile, DisplayProfile, compact: true,
            colorMode: source.Document.ColorMode, showSampleHint: false, showOriginal: false);
        var foreground = Ui.Column(8, Ui.Label(Locale.T("Foreground Color"), Palette.Subheading, 13, Avalonia.Media.FontWeight.SemiBold), color);
        void Sync()
        {
            if (!owner.TryGetTarget(out var s)) return;
            foreground.IsVisible = CurrentLayer() != null && s.CanEditPixels && !s.IsEditingMask && !s.IsEditingComponent;
            if (foreground.IsVisible) color.ShowColor(s.Foreground);
        }
        color.Changed += value =>
        {
            if (!owner.TryGetTarget(out var s) || CurrentLayer() == null || !foreground.IsVisible) return;
            s.Foreground = value;
            UpdateColors();
        };
        body.Children.Add(foreground);
        syncBrushColor = Sync;
        refreshOptions += Sync;
        Sync();
    }

    private static CheckBox PropertySwitch(string label, bool showState = false) =>
        new EditorSwitch(showState) { Content = Locale.T(label), MinHeight = 28, HorizontalAlignment = HorizontalAlignment.Stretch };

    private string? TextFrameWarning()
    {
        if (session is not { IsEditingMask: false, IsEditingChannel: false } current ||
            (!current.IsEditingText && current.ActiveLayer?.Text == null)) return null;
        var style = current.CurrentTextStyle;
        return style.UsesCompactFrame && style.IsBox && TextLayout.OverflowsFrame(style) ? "Text exceeds the frame" : null;
    }

    private void BuildTypography(StackPanel body, EditorSession s, Control alignment, Control decoration)
    {
        var refresh = new List<Action<Typography>>();
        var optional = new List<(Control Control, string Tag)>();
        void RegisterFeature(Control control, string tip)
        {
            var tag = tip switch
            {
                "Small capitals" => "smcp",
                "Case-sensitive forms" => "case",
                "Capital spacing" => "cpsp",
                "Lining figures" => "lnum",
                "Old-style figures" => "onum",
                "Tabular figures" => "tnum",
                "Proportional figures" => "pnum",
                "Subscript" => "subs",
                "Superscript" => "sups",
                _ => null
            };
            if (tag != null) optional.Add((control, tag));
        }
        bool updating = false;
        void Change(Func<Typography, Typography> edit, bool paragraph = false, bool block = false)
        {
            if (!updating) s.FormatText(st => st with { Type = edit(st.Type) }, paragraph, block);
        }
        Control Choices<T>(string name, Func<Typography, T> get, Func<Typography, T, Typography> set,
            params (T Value, string Icon, string Tip)[] entries)
        {
            var buttons = new List<ToggleButton>(entries.Length);
            foreach (var (value, icon, tip) in entries)
            {
                var b = new ToggleButton
                {
                    Content = value is TextVertical align
                        ? Icons.Create(align switch { TextVertical.Top => Icons.TextTop, TextVertical.Bottom => Icons.TextBottom, _ => Icons.TextMiddle }, 18)
                        : Locale.T(icon)
                };
                Locale.Tip(b, Locale.T(tip)); AutomationProperties.SetName(b, tip); RegisterFeature(b, tip);
                b.Click += (_, _) => { Change(t => set(t, value), name is "Wrap" or "List", value is TextVertical); refreshOptions?.Invoke(); };
                refresh.Add(t =>
                {
                    b.IsChecked = EqualityComparer<T>.Default.Equals(get(t), value);
                    if (value is TextVertical) b.Resources["ComposaForeground"] = b.IsChecked == true ? Palette.SegmentText : Palette.Foreground;
                });
                buttons.Add(b);
            }
            var row = Ui.Segments(buttons.ToArray());
            if (name == "Wrap")
            {
                var radii = buttons.Select(button => button.CornerRadius).ToArray();
                row.SizeChanged += (_, e) =>
                {
                    bool compact = e.NewSize.Width < 210;
                    if (compact == (row.RowDefinitions.Count != 0)) return;
                    row.RowDefinitions.Clear();
                    row.RowSpacing = compact ? 2 : 0;
                    for (int i = 0; i < row.Children.Count; i++)
                    {
                        if (compact) row.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                        buttons[i].CornerRadius = compact ? Palette.FieldRadius : radii[i];
                        Grid.SetRow(row.Children[i], compact ? i : 0);
                        Grid.SetColumn(row.Children[i], compact ? 0 : i);
                        Grid.SetColumnSpan(row.Children[i], compact ? row.Children.Count : 1);
                    }
                };
            }
            if (name == "Vertical alignment")
            {
                foreach (var button in buttons) button.CornerRadius = Palette.FieldRadius;
                return row;
            }
            return Ui.Column(5, Ui.Label(Locale.T(name), Palette.Secondary, 12), row);
        }

        Control Flag(string label, string tip, Func<Typography, bool> get, Func<Typography, bool, Typography> set)
        {
            var box = PropertySwitch(label);
            Locale.Tip(box, Locale.T(tip)); AutomationProperties.SetName(box, tip); RegisterFeature(box, tip);
            box.IsCheckedChanged += (_, _) => Change(t => set(t, box.IsChecked == true), tip is "Hanging punctuation" or "Hanging list indent" or "Trim vertical font metrics", tip == "Truncate with ellipsis");
            refresh.Add(t => box.IsChecked = get(t));
            return box;
        }

        Control Number(string label, Func<Typography, double> get, Func<Typography, double, Typography> set)
        {
            var field = Ui.Number(get(s.InspectedTextStyle.Type), 0, 5000, v => Change(t => set(t, v), paragraph: true), format: "0.##");
            field.Width = double.NaN; field.Height = 30;
            field.Padding = Palette.CompactCapsulePadding;
            field.VerticalContentAlignment = VerticalAlignment.Center;
            field.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(field, label);
            refresh.Add(t => field.Value = (decimal)get(t));
            return Ui.Column(4, Ui.Label(Locale.T(label), Palette.Secondary, 12), field);
        }
        var vertical = Choices("Vertical alignment", t => t.Vertical, (t, v) => t with { Vertical = v },
            (TextVertical.Top, "↥", "Top"), (TextVertical.Center, "↕", "Center vertically"), (TextVertical.Bottom, "↧", "Bottom"));
        var list = Choices("List", t => t.List, (t, v) => t with { List = v },
            (TextList.None, "—", "No list"), (TextList.Bullets, "• ≡", "Bulleted list"), (TextList.Numbers, "1 ≡", "Numbered list"));
        var wrap = Choices("Wrap", t => t.Wrap, (t, v) => t with { Wrap = v },
            (TextWrap.Word, "Words", "Word wrap"), (TextWrap.Character, "Characters", "Wrap characters"), (TextWrap.None, "Off", "No wrap"));
        var flowFlags = PropertyPair(Flag("Ellipsis", "Truncate with ellipsis", t => t.Ellipsis, (t, v) => t with { Ellipsis = v }),
            Flag("Trim height", "Trim vertical font metrics", t => t.Trim, (t, v) => t with { Trim = v }));
        var indentFlags = PropertyPair(Flag("Punctuation", "Hanging punctuation", t => t.HangingPunctuation, (t, v) => t with { HangingPunctuation = v }),
            Flag("List markers", "Hanging list indent", t => t.HangingList, (t, v) => t with { HangingList = v }));
        var compactFrame = PropertySwitch("Compact text frame");
        compactFrame.Name = "CompactTextFrame";
        compactFrame.IsCheckedChanged += (_, _) =>
        {
            if (!updating) s.ChangeTextStyle(style => style with { CompactFrame = compactFrame.IsChecked == true });
        };
        var paragraph = Ui.Column(12, compactFrame, list, Ui.Column(4, wrap, flowFlags),
            PropertyPair(Number("Paragraph gap", t => t.ParagraphSpacing, (t, v) => t with { ParagraphSpacing = v }),
                Number("First-line indent", t => t.Indent, (t, v) => t with { Indent = v })),
            Ui.Column(3, Ui.Label(Locale.T("Hanging indent"), Palette.Secondary, 12), indentFlags));
        var casing = Choices("Letter case", t => t.Case, (t, v) => t with { Case = v },
            (TextLetterCase.Original, "—", "Original case"), (TextLetterCase.Upper, "AG", "Uppercase"), (TextLetterCase.Lower, "ag", "Lowercase"),
            (TextLetterCase.Title, "Ag", "Title case"), (TextLetterCase.SmallCaps, "Aɢ", "Small capitals"));
        var figures = Choices("Numerals", t => t.Figures, (t, v) => t with { Figures = v }, (FigureStyle.Default, "—", "Font default"),
            (FigureStyle.Lining, "17", "Lining figures"), (FigureStyle.OldStyle, "₁7", "Old-style figures"),
            (FigureStyle.Tabular, "|1|", "Tabular figures"), (FigureStyle.Proportional, "1↔", "Proportional figures"));
        var position = Choices("Number position", t => t.FigurePosition, (t, v) => t with { FigurePosition = v },
            (FigurePosition.Baseline, "A2", "Baseline"), (FigurePosition.Subscript, "A₂", "Subscript"), (FigurePosition.Superscript, "A²", "Superscript"));
        var numeralRow = PropertyPair(figures, position);
        numeralRow.ColumnDefinitions = new ColumnDefinitions("5*,3*");
        var caseRow = PaintLayout.Columns("5*,3*", 10, casing, Ui.Column(5, PaintLayout.Caption(Locale.T("Decoration")), decoration));
        var detail = Ui.Column(12, caseRow,
            Flag("Case forms", "Case-sensitive forms", t => t.CaseForms, (t, v) => t with { CaseForms = v }),
            Flag("Capital spacing", "Capital spacing", t => t.CapitalSpacing, (t, v) => t with { CapitalSpacing = v }), numeralRow);
        var axes = Ui.Column(6);
        var axesGroup = Ui.Column(6, PaintLayout.Caption(Locale.T("Variable font")), axes);
        detail.Children.Add(axesGroup);
        var advanced = Ui.Column(14);
        advanced.Name = "TextAdvancedGroup";
        var pages = new[] { detail, paragraph };
        var buttons = new List<RadioButton>();
        void SelectPage(int page)
        {
            for (int i = 0; i < pages.Length; ++i)
            {
                pages[i].IsVisible = i == page;
                buttons[i].IsChecked = i == page;
                Ui.SelectSegment(buttons[i], i == page);
            }
        }
        foreach (var key in new[] { "Type details", "Paragraph" })
        {
            int index = buttons.Count;
            var button = new RadioButton { Content = Locale.T(key), GroupName = "TextSettingsTabs" };
            button.IsCheckedChanged += (_, _) => { if (button.IsChecked == true) SelectPage(index); };
            AutomationProperties.SetName(button, key);
            buttons.Add(button);
        }
        var tabs = Ui.Segments(buttons.ToArray());
        tabs.ColumnDefinitions = new ColumnDefinitions("1.6*,*");
        advanced.Children.AddRange([PaintLayout.Columns("*,Auto", 6, tabs, Ui.IconButton(Icons.Close, "Close", CloseInspectorPopup)), detail, paragraph]);
        SelectPage(0);
        var more = Ui.IconButton(Icons.Sliders, "Text settings", () => { });
        more.Width = more.Height = 28;
        more.Padding = default;
        more.Name = "TextSettings";
        more.Click += (_, _) => ShowInspectorPopup(more, advanced, 358);
        var formatting = Ui.Column(5, PaintLayout.Caption(Locale.T("Alignment")),
            InspectorRail(PropertyPair(alignment, vertical, 189), more));
        formatting.Name = "TextFormattingGroup";
        body.Children.Add(formatting);
        TextFace? displayed = null;
        refreshOptions += () =>
        {
            updating = true;
            try
            {
                var style = s.CurrentTextStyle;
                compactFrame.IsVisible = !style.IsVertical && style.Path == null;
                compactFrame.IsChecked = style.CompactFrame;
                var type = s.InspectedTextStyle.Type;
                foreach (var update in refresh) update(type);
                var face = s.CurrentTextFace;
                if (face != displayed)
                {
                    displayed = face; axes.Children.Clear();
                    foreach (var entry in optional) entry.Control.IsEnabled = FontCatalog.Supports(face, entry.Tag);
                    foreach (var axis in FontVariations.Axes(TextLayout.TypefaceFor(face)))
                    {
                        var field = Ui.Number(FontVariations.Value(type.Axes, axis), axis.Min, axis.Max,
                            v => Change(t => t with { Axes = FontVariations.WithValue(t.Axes, axis, v) }), .1, "0.##", 90);
                        field.VerticalContentAlignment = VerticalAlignment.Center;
                        field.Padding = Palette.CompactCapsulePadding;
                        field.Tag = axis;
                        axes.Children.Add(Ui.Row(6, Ui.Label(axis.Tag), field));
                    }
                    axesGroup.IsVisible = axes.Children.Count > 0;
                }
                foreach (var row in axes.Children.OfType<StackPanel>())
                    if (row.Children.OfType<NumericUpDown>().FirstOrDefault() is { Tag: FontVariations.Axis axis } field)
                        field.Value = (decimal)FontVariations.Value(type.Axes, axis);
            }
            finally { updating = false; }
        };
        refreshOptions?.Invoke();
    }
}
