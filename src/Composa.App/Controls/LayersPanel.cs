using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.ColorManagement;
using SkiaSharp;
using BlendMode = Composa.Model.BlendMode;
using TextAlignment = Avalonia.Media.TextAlignment;

namespace Composa.App.Controls;

/// <summary>The layer stack: visibility, thumbnails, masks, folders, blend mode and opacity, drag-to-reorder.</summary>
public sealed partial class LayersPanel : UserControl
{
    private EditorSession? session;
    private readonly ItemsControl rows = new();
    private const double HeaderFieldHeight = LayerOpacityField.FieldHeight;
    private const double VisibilityButtonSize = 28;
    private readonly ComboBox blend;
    private readonly LayerOpacityField opacity = new("LayerOpacity");

    private readonly Border dropLine = new() { Height = 2, Background = Palette.Accent, IsVisible = false, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top };
    private readonly Dictionary<Guid, Border> rowFor = [];
    private bool updating;
    private readonly Button addMask, effectsButton;
    private (Layer[] Layers, double[] Values)? opacityStart;
    private long? eyeSwipeStep;
    private Guid? renaming;
    private Action<bool>? finishRename;
    private static readonly ConditionalWeakTable<SKBitmap, Dictionary<RgbProfile, Bitmap>> Thumbnails = new();
    private RgbProfile displayProfile = RgbProfile.Srgb;
    public RgbProfile DisplayProfile
    {
        get => displayProfile;
        set { if (displayProfile.Equals(value)) return; displayProfile = value; Rebuild(); }
    }

    // Drag state.
    private Layer? pressed;
    private Point pressPoint;
    private PointerPressedEventArgs? dragPress;
    private (EditorSession Session, Guid Layer)? externalReferenceDrag;
    internal Func<Layer, bool>? CanDragReference { get; set; }
    internal static readonly DataFormat<string> ReferenceDragFormat = DataFormat.CreateStringApplicationFormat("composa-layer-reference");
    internal static readonly DataFormat<string> LibrarySelectionDragFormat = DataFormat.CreateStringApplicationFormat("composa-library-selection");
    internal Func<bool>? CanDragLibrarySelection { get; set; }
    private bool dragging;
    private (Layer Target, LayerDrop Drop)? dropTarget;
    private bool? eyeSwipe;
    private bool? thumbnailTarget;
    private bool rebuilding, rebuildAgain, rowsDirty;
    private Guid? observedActiveLayer;
    private long? rowsRevision;
    private Document? rowsDocument;
    private bool revealQueued;

    internal Layer? GetDraggedReference(string id, EditorSession? current) =>
        externalReferenceDrag is { } drag && ReferenceEquals(drag.Session, current) &&
        Guid.TryParseExact(id, "N", out var layerId) && layerId == drag.Layer
            ? drag.Session.Document.Find(layerId) : null;

    internal bool IsLibrarySelectionDrag(IDataTransfer data, EditorSession? current) =>
        data.TryGetValue(LibrarySelectionDragFormat) is { } id && GetDraggedReference(id, current) != null &&
        CanDragLibrarySelection?.Invoke() == true;

    public event Action<Layer>? EditAdjustmentRequested;
    public event Action<Layer, SceneDepthKind>? SceneDepthRequested;
    public event Action<Layer>? EditTextRequested;
    public event Action<Layer>? EditShapeRequested;
    public event Action<Layer>? EditSmartObjectRequested;
    public event Action<Layer>? UpscaleRequested;
    public event Action<Layer, bool>? SmartMockupRequested;
    public event Action<Layer>? SceneModelRequested;
    public event Action<Layer, bool>? ReplaceSmartObjectRequested;
    public event Action? AutoLayoutRequested;
    internal event Action? SaveLibraryElementRequested;
    public event Action<Layer>? UpdateLinkedSmartObjectRequested;
    public event Action<Layer>? LinkedSourceInfoRequested;
    public Func<Layer, Composa.IO.LinkedSourceStatus?>? LinkedSourceStatus { get; set; }
    public void RefreshSourceStatus() => Rebuild();
    public event Action<Layer, SmartFilter>? EditSmartFilterRequested;
    public event Action<Layer, SmartFilter>? EditSmartFilterBlendingRequested;
    public event Action<AdjustmentKind>? NewAdjustmentRequested;
    /// <summary>Click on an effect row: open its settings.</summary>
    public event Action<Layer, LayerEffectKind, int>? EditEffectRequested;
    /// <summary>The footer's effects menu: add an effect to the active layer.</summary>
    public event Action<LayerEffectKind>? NewEffectRequested;
    public event Action<Layer>? EditTagsRequested;
    public event Action<Layer>? EditBlendingRequested;
    public event Action<Layer>? EditMaskPropertiesRequested;
    internal event Action? TransformRequested;
    internal Func<string, KeyGesture?>? ContextGesture { get; set; }
    internal Func<bool>? CanOpenLayerContext { get; set; }
    internal Func<Layer, bool, bool>? CanMockupLayer { get; set; }

    /// <summary>The blend mode at each index of the blend menu; null for the lines between groups.</summary>
    private readonly List<BlendMode?> blendAt = [];

    // An effect row being Alt-dragged onto another layer.
    private (Layer Layer, LayerEffectKind Kind, int Index)? effectDrag;
    private Point effectDragStart;
    private Border? effectDropRow;

    static LayersPanel() => Composa.Rendering.Pixels.Invalidated += bitmap => Thumbnails.Remove(bitmap);

    public LayersPanel()
    {
        // Grouped as Photoshop groups them (darkening, lightening, contrast, comparative, component) with a line between,
        // so the long list stays readable. The lines are disabled items, which the keyboard and the pointer skip.
        var items = new List<object>();
        for (var group = 0; group < BlendModeExtensions.Groups.Length; group++)
        {
            if (group > 0) { items.Add(new ComboBoxItem { Content = Ui.Separator(false), IsEnabled = false, Padding = new Thickness(0, 4), MinHeight = 0 }); blendAt.Add(null); }
            foreach (var mode in BlendModeExtensions.Groups[group]) { items.Add(new ComboBoxItem { Content = Locale.T(mode.DisplayName()) }); blendAt.Add(mode); }
        }
        blend = new ComboBox { ItemsSource = items, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            MinWidth = 0, Height = HeaderFieldHeight, Padding = new Thickness(7, 0, 0, 0), FontSize = 13,
            FontWeight = FontWeight.Normal,
            SelectionBoxItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((caption, _) =>
                new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }) };
        blend.SelectionChanged += (_, _) =>
        {
            if (updating || session?.ActiveLayer == null || blend.SelectedIndex < 0 || blendAt[blend.SelectedIndex] is not { } mode) return;
            session.SetSelectedBlend(mode);
        };
        opacity.Changed += value =>
        {
            if (updating || session?.ActiveLayer == null) return;
            if (!opacity.IsPointerEditing) { session.ChangeSelectedOpacity(value / 100); return; }
            if (opacityStart == null)
            {
                var targets = session.SelectedRoots();
                if (targets.Any(session.IsLocked) || targets.All(l => l.Opacity == value / 100)) return;
                opacityStart = (targets.ToArray(), targets.Select(l => l.Opacity).ToArray());
                session.BeginCanvasPropertyEdit("Opacity");
            }
            session.SetOpacity(opacityStart.Value.Layers, value / 100);
        };
        opacity.EditEnded += EndOpacityDrag;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("1.15*,*"), ColumnSpacing = 6,
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"), Margin = new Thickness(14, 3, 10, 8) };
        Grid.SetRow(blend, 1);
        header.Children.Add(blend);

        Grid.SetColumn(opacity, 1); Grid.SetRow(opacity, 1); header.Children.Add(opacity);
        AddSearchHeader(header);

        var adjustmentMenu = new ContextMenu();
        foreach (var kind in Enum.GetValues<AdjustmentKind>())
        {
            var item = new MenuItem { Header = Locale.T(Adjustment.Create(kind).DisplayName + "…") };
            item.Click += (_, _) => NewAdjustmentRequested?.Invoke(kind);
            adjustmentMenu.Items.Add(item);
        }
        var adjustButton = Ui.IconButton(Icons.Adjust, "New adjustment layer", () => { });
        adjustButton.Click += (_, _) => adjustmentMenu.Open(adjustButton);
        var effectsMenu = new ContextMenu();
        Guid? effectTarget = null;
        foreach (var kind in Enum.GetValues<LayerEffectKind>())
        {
            var item = new MenuItem { Header = Locale.T(LayerEffects.DisplayName(kind) + "…") };
            item.Click += (_, _) =>
            {
                if (session?.CanAddEffect == true && session.ActiveLayer?.Id == effectTarget)
                    NewEffectRequested?.Invoke(kind);
            };
            effectsMenu.Items.Add(item);
        }
        effectsButton = Ui.IconButton(Icons.Effects, "Layer effects: stroke, drop shadow, color overlay, inner shadow, outer glow, inner glow", () => { });
        effectsButton.Click += (_, _) =>
        {
            if (session?.CanAddEffect != true) return;
            effectTarget = session.ActiveLayer!.Id;
            effectsMenu.Open(effectsButton);
        };

        bool blackMask = false;
        addMask = Ui.IconButton(Icons.Mask, "Add layer mask (Alt: hide all)", () =>
        {
            if (session?.ActiveLayer is { } layer) session.AddMask(layer, hideAll: blackMask);
            blackMask = false;
        });
        addMask.AddHandler(PointerPressedEvent, (_, e) => blackMask = e.KeyModifiers.HasFlag(KeyModifiers.Alt),
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        addMask.KeyDown += (_, _) => blackMask = false;

        var footer = Ui.Row(1,
            Ui.IconButton(Icons.Plus, "New layer (Ctrl+Shift+N)", () => session?.AddBlankLayer()),
            Ui.IconButton(Icons.Folder, "Group selected layers (Ctrl+G)", () => session?.GroupSelectedLayers()),
            addMask,
            effectsButton,
            adjustButton,
            Ui.IconButton(Icons.Trash, "Delete layer, mask or effect", () => DeleteLayerOrMask()));
        footer.Name = "LayerPanelActions";
        foreach (var action in footer.Children.OfType<Button>())
        {
            action.Width = 31;
            action.Height = 30;
            action.Padding = default;
            DockRow.SupportingAction(action);
        }
        footer.HorizontalAlignment = HorizontalAlignment.Center;
        footer.Margin = new Thickness(0, 6);

        InitializeRows();
        var list = new Panel();
        rows.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (eyeSwipe is not { } show || session == null) return;
            if (!e.GetCurrentPoint(rows).Properties.IsLeftButtonPressed) { eyeSwipe = null; return; }
            var position = e.GetPosition(rows);
            if (position.X < rows.Bounds.Width - 46 || position.X > rows.Bounds.Width) return;
            var row = LayerRowAt(position.Y);
            if (row?.Tag is Layer under && under.Visible != show) eyeSwipeStep = session.SwipeVisibility(under, show, eyeSwipeStep);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        rows.PointerMoved += (_, e) => { if (effectDrag != null) EffectDragMoved(e); };
        rows.PointerReleased += (_, e) => { if (effectDrag != null) EffectDragReleased(e); };
        rows.PointerCaptureLost += (_, e) =>
        {
            if (e.Source != rows) return;
            effectDrag = null;
            ClearEffectDrop();
        };
        rows.AddHandler(PointerReleasedEvent, (_, _) => eyeSwipe = null, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        list.Children.Add(rows);
        list.Children.Add(dropLine);
        var scroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        scroll.PointerPressed += (_, e) => { if (e.Source == scroll || e.Source == list) Focus(); };

        var layerBody = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Background = Palette.Panel, Children = { header } };
        Grid.SetRow(scroll, 1); layerBody.Children.Add(scroll);
        layerBody.Children.Add(resetEmptyFilter);
        Grid.SetRow(footer, 2); layerBody.Children.Add(footer);
        panelHeader = header;
        panelFooter = footer;
        compactFilter = Ui.IconButton(Icons.Zoom, "Edit active layer filter", () =>
        {
            RequestFullList?.Invoke();
            expanded = true;
            fitSearch?.Invoke();
            search.Focus();
        });
        compactFilter.Name = "EditCompactLayerFilter";
        compactFilter.IsVisible = false;
        compactFilter.HorizontalAlignment = HorizontalAlignment.Center;
        layerBody.Children.Add(compactFilter);
        Content = layerBody;
    }

    public EditorSession? Session
    {
        get => session;
        set
        {
            if (ReferenceEquals(session, value)) return;
            EndOpacityDrag();
            SaveFilter();
            openRowContext?.Hide();
            if (session != null)
            {
                session.LayersChanged -= ModelChanged;
                session.ArtboardsChanged -= ArtboardTargetChanged;
            }
            ClearDropHighlight();
            ClearEffectDrop();
            pressed = null; dragPress = null; dragging = false; effectDrag = null; dropTarget = null; eyeSwipe = null;
            dropLine.IsVisible = false;
            finishRename?.Invoke(true);
            renaming = null;
            ForgetRecentRows();
            warpThumbnailRequests.Clear(); warpThumbnails.Clear();
            session = value;
            RestoreFilter();
            observedActiveLayer = session?.Document.ActiveLayerId;
            if (session != null)
            {
                session.LayersChanged += ModelChanged;
                session.ArtboardsChanged += ArtboardTargetChanged;
            }
            Rebuild();
            RevealActiveLayer();
        }
    }

    /// <summary>The trash button and Delete: a highlighted effect goes first, then the targeted mask, then the layers.</summary>
    public void DeleteLayerOrMask()
    {
        if (session?.EditingAlphaChannel is { } alpha) { session.DeleteSelectionChannel(alpha); return; }
        if (session == null) return;
        if (session.SelectedEffect != null) { session.RemoveSelectedEffect(); return; }
        if (session.ActiveLayer is not { } layer) return;
        if (session.IsEditingSmartFilterMask) session.DeleteSmartFilterMask(layer);
        else if (session.IsEditingMask) session.DeleteMask(layer); else session.DeleteSelectedLayers();
    }

    public void BeginRename()
    {
        if (compactList) RequestFullList?.Invoke();
        renaming = session?.ActiveLayer?.Id;
        if (renaming is {} id && entriesById.TryGetValue((session?.ActiveArtboard?.Id, id), out var entry)) rows.ScrollIntoView(entry);
        Rebuild();
    }

    private void EndOpacityDrag()
    {
        if (opacityStart is not { } before || session == null) return;
        opacityStart = null;
        if (before.Layers.Select(layer => layer.Opacity).SequenceEqual(before.Values)) session.Cancel();
        else session.CommitOpacityDrag();
    }

    private void ModelChanged()
    {
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var active = session?.Document.ActiveLayerId;
        var reveal = active != observedActiveLayer || session?.UpdatingLayerSelection == true;
        if (active != observedActiveLayer) openRowContext?.Hide();
        observedActiveLayer = active;
        if (!reveal && RefreshContentChange())
        {
#if CANVAS_PERFORMANCE
            Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Layers panel content change", started);
#endif
            return;
        }
        var selectionOnly = session is { IsLayerSelectionOnly: true } current &&
            ReferenceEquals(current.Document, rowsDocument) && current.Revision == rowsRevision;
        for (var node = selectionOnly ? null : recentOrder.First; node != null;)
        {
            var next = node.Next;
            var layer = node.Value.Layer;
            if (session?.Document.Find(layer.Id) != layer || layer.IsLive || layer.Mask != null ||
                layer.Effects != null || layer.Kind != LayerKind.Raster)
            {
                recentRows.Remove(layer);
                recentOrder.Remove(node);
            }
            node = next;
        }
        Rebuild(selectionOnly);
        if (reveal) RevealActiveLayer();
#if CANVAS_PERFORMANCE
        Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Layers panel model change", started);
#endif
    }

    private bool RefreshContentChange()
    {
        // Incremental updates can only be applied to the document and list we've seen.
        // Restore/undo and missed generic notifications take the full reconciliation path.
        if (rebuilding || session is not { } current || !ReferenceEquals(current.Document, rowsDocument) ||
            rowsRevision is not { } revision || current.Revision < revision || current.Revision > revision + 1) return false;
        switch (current.LayerChange)
        {
            case LayerChangeKind.Stroke when current.FinishedStrokeLayer is { } layer:
                entriesById.TryGetValue((current.ActiveArtboard?.Id, layer.Id), out var entry);
                if (entry != null && !ReferenceEquals(entry.Layer, layer)) return false;
                rowsRevision = current.Revision;
                if (entry?.Host is { } host) RefreshHost(entry, host);
                return true;
            case LayerChangeKind.Opacity:
                rowsRevision = current.Revision;
                RefreshOpacity(HeaderLayers());
                return true;
            default:
                return false;
        }
    }

    private void RevealActiveLayer()
    {
        if (revealQueued || session == null) return;
        revealQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            revealQueued = false;
            var board = session?.ActiveArtboard;
            if (session?.Document.ActiveLayerId is { } id && entriesById.TryGetValue((board?.Id, id), out var entry))
            {
                if (entry.Host is not { } host || host.FindAncestorOfType<ScrollViewer>() is not { } scroll ||
                    host.TranslatePoint(default, scroll) is not { } top || top.Y < 0 || top.Y + host.Bounds.Height > scroll.Viewport.Height)
                    rows.ScrollIntoView(entry);
            }
            else if (board != null && artboardEntries.TryGetValue(board.Id, out var header))
                rows.ScrollIntoView(header);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void Rebuild(bool selectionOnly = false)
    {
        // A model update can detach the rename editor and commit its draft from LostFocus.
        // A full refresh also covers any selection updates received during that refresh.
        rowsDirty |= !selectionOnly;
        if (rebuilding) { rebuildAgain = true; return; }
        rebuilding = true;
        try
        {
            do
            {
                rebuildAgain = false;
                var rebuildRows = rowsDirty;
                rowsDirty = false;
                RefreshHeader();
                if (rebuildRows)
                {
                    rowsRevision = session?.Revision;
                    rowsDocument = session?.Document;
                    RefreshRows();
                }
                else RefreshRowSelection();
            } while (rebuildAgain);
        }
        finally { rebuilding = false; }
    }

    private void RefreshHeader()
    {
        updating = true;
        var active = session?.ActiveLayer;
        var targets = HeaderLayers();
        var first = targets.FirstOrDefault();
        blend.IsEnabled = opacity.IsEnabled = first != null && !targets.Any(session!.IsLocked);
        effectsButton.IsEnabled = session?.CanAddEffect == true;
        addMask.IsEnabled = active != null && session!.CanAddMask(active);
        Locale.Tip(addMask, active != null && session!.PixelsLocked(active)
            ? "Unlock pixels to add a mask." : "Add layer mask (Alt: hide all)");
        blend.PlaceholderText = Locale.T("Mixed");
        blend.SelectedIndex = targets.Any(t => t.Blend != first!.Blend) ? -1 : blendAt.IndexOf(first?.Blend ?? BlendMode.Normal);
        ToolTip.SetTip(blend, blend.SelectedItem is ComboBoxItem item ? item.Content : blend.PlaceholderText);
        if (blend.Items[blendAt.IndexOf(BlendMode.PassThrough)] is ComboBoxItem passThrough)
            passThrough.IsEnabled = targets.All(t => t.IsGroup);
        RefreshOpacity(targets);
        RefreshSolo();
        updating = false;
    }

    private List<Layer> HeaderLayers() => session?.ActiveLayer is not { } active ? [] :
        session.Document.SelectedLayerIds.Count == 1 ? [active] : session.SelectedRoots();

    private void RefreshOpacity(List<Layer> targets)
    {
        if (opacityStart != null) return;
        var value = targets.FirstOrDefault()?.Opacity ?? 1;
        opacity.ShowValue(value * 100, targets.Any(layer => layer.Opacity != value));
    }

    private static Control EyeIcon(bool visible) =>
        Icons.Create(visible ? Icons.Eye : Icons.EyeOff, 15, visible ? Palette.Secondary : Palette.Weak);

    private static Button VisibilityButton(bool visible) => new()
    {
        Classes = { "flat" }, Width = VisibilityButtonSize, Height = VisibilityButtonSize,
        MinWidth = 0, MinHeight = 0, Padding = default, Content = EyeIcon(visible), CornerRadius = Palette.FieldRadius,
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
    };

    private Border BuildRow(Entry entry, Appearance state, RowHost host)
    {
        var current = session!;
        var layer = entry.Layer;
        var selected = state.Selected;
        var dim = !layer.Visible || !entry.ParentVisible;

        if (!state.ActiveBoard) return BuildInactiveArtboardLayer(entry, state, host);
        var eye = VisibilityButton(!dim);
        host.Eye = eye;
        Locale.Tip(eye, "Show or hide (drag down the column to swipe, Alt-click to show only this layer)");
        eye.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(eye).Properties.IsLeftButtonPressed) return;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                current.SoloLayerId = current.SoloLayerId == entry.Layer.Id ? null : entry.Layer.Id;
                current.InvalidateAll();
                RefreshSolo();
                e.Handled = true;
                return;
            }
            // Swiping down the eye column shows or hides every layer passed over. Release the
            // pointer from the eye so the list can follow the drag across rows.
            eyeSwipe = !entry.Layer.Visible;
            e.Pointer.Capture(null);
            eyeSwipeStep = current.SwipeVisibility(entry.Layer, eyeSwipe.Value, null);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(LayerIndent(entry.Depth), 0, 0, 0), Opacity = dim ? 0.45 : 1 };
        host.Contents = content;
        if (layer.Clipped) content.Children.Add(Icons.Create(Icons.ClipArrow, 13, Palette.Secondary));
        if (layer.IsGroup)
        {
            var chevron = new Button { Classes = { "flat" }, Width = 24, Height = 28, MinWidth = 0, MinHeight = 0,
                Padding = default, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = !IsFiltering, Content = Icons.Create(layer.Collapsed && !IsFiltering ? Icons.ChevronRight : Icons.ChevronDown, 13, Palette.Secondary) };
            Locale.Tip(chevron, layer.Collapsed ? "Expand group" : "Collapse group");
            chevron.Click += (_, _) => { entry.Layer.Collapsed = !entry.Layer.Collapsed; Rebuild(); };
            content.Children.Add(chevron);
            content.Children.Add(Icons.Create(Icons.Folder, 18, Palette.IconForeground));
        }
        else if (layer.IsAdjustment)
        {
            host.PixelThumb = Thumb(Icons.Create(Icons.Adjust, 18), state.ActivePixels);
            content.Children.Add(host.PixelThumb);
        }
        else if (layer.Pixels != null)
        {
            var pixelThumb = Thumb(new Image { Source = state.Pixels, Stretch = Stretch.Uniform }, state.ActivePixels);
            host.PixelThumb = pixelThumb;
            // The row's own press handler (which bubbles next) selects the layer and then applies this target.
            pixelThumb.PointerPressed += (_, e) =>
            { if (e.GetCurrentPoint(pixelThumb).Properties.IsLeftButtonPressed) thumbnailTarget = false; };
            pixelThumb.AddHandler(PointerPressedEvent, (_, e) =>
            {
                if (!e.GetCurrentPoint(pixelThumb).Properties.IsLeftButtonPressed || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
                current.SelectLayerPixels(entry.Layer);
                e.Handled = true;
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            var pixelTip = Locale.T("Ctrl-click to load layer pixels as a selection");
            ToolTip.SetTip(pixelThumb, pixelTip);
            content.Children.Add(WithLayerType(pixelThumb, state));
            if (layer.PlacedGradient != null)
            {
                var badge = new Border
                {
                    Name = "EditableGradientBadge", Height = 18, Width = 18, Background = Brushes.Transparent,
                    VerticalAlignment = VerticalAlignment.Center, Child = Icons.Create(Icons.Gradient, 14, Palette.Accent)
                };
                Avalonia.Automation.AutomationProperties.SetName(badge, Locale.T("Editable gradient"));
                Locale.Tip(badge, "Editable gradient · double-click the thumbnail to edit");
                content.Children.Add(badge);
            }
            else if (layer.IsSmartObject)
            {
                var status = state.LinkStatus;
                var objectTip = layer.SmartObject!.Link is { } link ? $"Linked smart object · {link.Path}" + (link.HasLocalEdits ? " · local cached edits" : "")
                    + (status?.Detail is { } detail ? "\n" + detail : status is { State: not Composa.IO.LinkedSourceState.Current } ? "\n" + status.State : "") : "Smart object · double-click the thumbnail to edit contents";
                ToolTip.SetTip(pixelThumb, Locale.Message(objectTip) + "\n" + pixelTip);
                if (status is { State: not Composa.IO.LinkedSourceState.Current })
                    content.Children.Add(Ui.Label("!", Palette.ActiveIndicator, 13, FontWeight.SemiBold));
            }
        }
        if (layer.Mask != null)
        {
            var link = new Button { Classes = { "flat" }, Width = 24, Height = 28, Padding = default, Margin = new Thickness(-3, 0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Content = Icons.Create(layer.MaskLinked ? Icons.Link : Icons.Unlink, 15, Palette.Secondary) };
            Locale.Tip(link, layer.MaskLinked ? "Unlink mask: move and transform it independently" : "Link mask: move it together with the layer");
            link.Click += (_, _) => current.SetMaskLinked(entry.Layer, !entry.Layer.MaskLinked);
            content.Children.Add(link);
            var maskThumb = Thumb(new Image { Source = state.Mask, Stretch = Stretch.Uniform, Opacity = layer.MaskEnabled ? 1 : 0.35 },
                state.ActiveMask, mask: true);
            host.MaskThumb = maskThumb;
            maskThumb.PointerPressed += (_, e) =>
            { if (e.GetCurrentPoint(maskThumb).Properties.IsLeftButtonPressed) thumbnailTarget = true; };
            Locale.Tip(maskThumb, "Layer mask: click to paint on it, Shift-click to disable, Ctrl-click to load as selection");
            maskThumb.AddHandler(PointerPressedEvent, (_, e) =>
            {
                if (!e.GetCurrentPoint(maskThumb).Properties.IsLeftButtonPressed) return;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { current.SetMaskEnabled(entry.Layer, !entry.Layer.MaskEnabled); e.Handled = true; }
                else if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) { current.SelectLayerMask(entry.Layer); e.Handled = true; }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            SetRowContext(maskThumb, entry, maskOnly: true);
            content.Children.Add(maskThumb);
        }

        Control caption;
        if (renaming == layer.Id)
        {
            var box = new TextBox { Name = "RenameLayer", Text = layer.Name, MinWidth = 0, Height = 28,
                MinHeight = 0, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center };
            var done = false;
            void Finish(bool keep)
            {
                if (done) return;
                done = true;
                if (finishRename == Finish) { finishRename = null; renaming = null; }
                if (keep && box.Text is { } text && ReferenceEquals(current.Document.Find(layer.Id), layer))
                    current.Rename(layer, text);
                Rebuild();
            }
            finishRename = Finish;
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Finish(true); e.Handled = true; } else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; } };
            box.LostFocus += (_, _) => Finish(true);
            box.AttachedToVisualTree += (_, _) => { box.Focus(); box.SelectAll(); };
            caption = box;
        }
        else
        {
            var name = Ui.Label(layer.Name, size: 13);
            name.Name = "LayerName";
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.VerticalAlignment = VerticalAlignment.Center;
            StyleCaption(name, state);
            var layerTip = state.Tags == null ? layer.Name : layer.Name + "\n" + Locale.T("Tags") + ": " + state.Tags;
            if (layer.Locks != LayerLocks.None)
            {
                var locks = string.Join(", ", layer.Locks.ToString().Split(", ").Select(Locale.T));
                layerTip += "\n" + string.Format(Locale.T("Locked: {0}"), locks);
            }
            ToolTip.SetTip(name, layerTip);
            host.LayerCaption = name;
            caption = name;
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(entry.BoardId != null ? "14,Auto,*,Auto,Auto" : "0,Auto,*,Auto,Auto") };
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        AddGroupGuide(grid, entry.Depth);
        Grid.SetColumn(caption, 2);
        caption.Margin = new Thickness(9, 0, 0, 0);
        grid.Children.Add(caption);
        AddLayerStatus(grid, state);
        AddActiveMarker(grid, state, host, compact: false);
        if (state.ColorLabel != LayerColorLabel.None) grid.Children.Add(LayerColorMarker(state.ColorLabel, entry.BoardId == null ? 0 : 14));
        if (entry.BoardId != null) AddArtboardIndent(grid);
        var row = new Border
        {
            Child = grid, Background = selected ? Palette.Selected : Brushes.Transparent, Padding = new Thickness(8, 4, 10, 4), MinHeight = 36,
            Margin = new Thickness(6, 0), Tag = layer, Focusable = true
        };
        AddLayerActions(row, grid, entry, state, eye);
        DockRow.EnableHover(row);
        row.PointerPressed += (_, e) => RowPressed(entry.Layer, row, e);
        row.PointerMoved += (_, e) => RowMoved(e);
        row.PointerReleased += (_, e) => RowReleased(e);
        row.PointerCaptureLost += (_, _) => { if (dragging) EndRowDrag(); };
        SetRowContext(row, entry, maskOnly: false);
        return row;
    }

    // Indent the highlight along with the content. Parent and child may both be selected.
    private static Thickness DetailMargin(int depth) => new(Math.Min(104, depth * 14 + 50), 1, 4, 1);

    /// <summary>An effect belongs visually to its layer but has its own selection and visibility control.</summary>
    private Control BuildEffectRow(Layer layer, LayerEffectKind kind, int index, int depth, bool parentVisible)
    {
        var current = session!;
        var effects = layer.Effects!;
        var enabled = effects.Instance(kind, index)!.IsEnabled(kind);
        var selected = current.SelectedEffect is { } s && s.LayerId == layer.Id && s.Kind == kind && index == effects.IndexOf(kind, current.SelectedEffectIndex);
        var eye = VisibilityButton(enabled);
        var effectName = Locale.T(LayerEffects.DisplayName(kind)) + effects.NumberSuffix(kind, index);
        Locale.Tip(eye, string.Format(Locale.T(enabled ? "Hide {0}" : "Show {0}"), effectName));
        eye.Click += (_, _) => current.ToggleEffect(layer, kind, index);
        var name = Ui.Label(effectName, selected ? Palette.Foreground : enabled ? Palette.Secondary : Palette.Weak, 12);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.Tag = enabled;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var content = PaintLayout.Columns("Auto,*", 6, eye, name);
        content.Opacity = parentVisible ? 1 : 0.45;
        var row = new Border
        {
            Child = content, Background = selected ? Palette.Selected : Brushes.Transparent, Padding = Palette.CompactCapsulePadding, MinHeight = VisibilityButtonSize,
            Margin = DetailMargin(depth), Tag = (layer, kind), DataContext = index
        };
        DockRow.EnableHover(row);
        Locale.Tip(row, "Click to select, double-click to edit, Alt-drag to copy the effect to another layer");
        row.PointerPressed += (_, e) =>
        {
            if (e.Source == eye || (e.Source as Control)?.FindAncestorOfType<Button>() == eye) return;
            var properties = e.GetCurrentPoint(row).Properties;
            if (!properties.IsLeftButtonPressed && !properties.IsRightButtonPressed) return;
            if (current.Document.Find(layer.Id) != layer) return;
            if (properties.IsLeftButtonPressed && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) && EditEffectRequested != null)
            {
                EditEffectRequested(layer, kind, index);
                e.Handled = true;
                return;
            }
            if (current.Document.ActiveLayerId != layer.Id) current.SelectLayer(layer.Id);
            current.ClearLayerDetail();
            current.SelectEffect(layer, kind, index);
            if (properties.IsRightButtonPressed) current.NotifyLayersChanged();
            else Rebuild();
            if (properties.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                effectDrag = (layer, kind, index);
                effectDragStart = e.GetPosition(rows);
                e.Pointer.Capture(rows);
            }
            e.Handled = true;
        };
        var menu = RowMenu();
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = Locale.Message(header) };
            item.Click += (_, _) => { if (layer.Effects == effects && current.Document.Find(layer.Id) == layer) action(); };
            menu.Items.Add(item);
        }
        Add(string.Format(Locale.T("Edit: {0}…"), effectName), () => EditEffectRequested?.Invoke(layer, kind, index));
        if (effects.Count < LayerEffects.MaxInstances) Add("Duplicate", () => current.DuplicateEffect(layer, kind, index));
        if (index > 0) Add("Move Up", () => current.MoveEffect(layer, kind, index, -1));
        if (index + 1 < effects.Count) Add("Move Down", () => current.MoveEffect(layer, kind, index, 1));
        Add(enabled ? "Hide" : "Show", () => current.ToggleEffect(layer, kind, index));
        Add("Delete", () => current.RemoveEffect(layer, kind, index));
        row.ContextFlyout = menu;
        return row;
    }

    private Control BuildSmartFilterRow(Layer layer, int index, Entry entry, RowHost host)
    {
        var current = session!;
        var filter = layer.SmartFilters[index];
        var id = filter.Id;
        var title = Locale.T(FilterSettings.DisplayName(filter.Settings.Kind));
        bool Current() => current == session && current.Document.Find(layer.Id) == layer &&
            layer.SmartFilters.Any(f => f.Id == id);
        void Edit()
        {
            if (Current()) EditSmartFilterRequested?.Invoke(layer, layer.SmartFilters.First(f => f.Id == id));
        }
        void Blending()
        {
            if (Current()) EditSmartFilterBlendingRequested?.Invoke(layer, layer.SmartFilters.First(f => f.Id == id));
        }
        void AddMask(bool hide = false)
        {
            if (!Current()) return;
            current.SelectLayer(layer.Id);
            current.AddSmartFilterMask(layer, hide);
        }
        static Button ActionIcon(string name, Icons.Icon icon, string tip, Action run)
        {
            var button = Ui.IconButton(icon, tip, run, 15);
            button.Name = name;
            button.Width = button.Height = VisibilityButtonSize;
            button.MinWidth = button.MinHeight = 0;
            button.CornerRadius = Palette.FieldRadius;
            button.Padding = default;
            DockRow.SupportingAction(button, Palette.Weak);
            return button;
        }
        var editable = !current.PixelsLocked(layer);
        var eye = VisibilityButton(filter.Enabled);
        eye.Name = "SmartFilterVisibility";
        eye.IsEnabled = editable;
        Locale.Tip(eye, string.Format(Locale.T(filter.Enabled ? "Hide {0}" : "Show {0}"), title));
        eye.Click += (_, _) => { if (Current()) current.ChangeSmartFilter(layer, id, enabled: !filter.Enabled); };
        var blendTip = string.Format(Locale.T("Smart filter blending: {0}, {1}"), Locale.T(filter.Blend.DisplayName()), $"{filter.Opacity * 100:0}%");
        var blending = ActionIcon("SmartFilterBlending", Icons.Sliders, blendTip, Blending);
        blending.IsEnabled = editable;
        var selected = current.SelectedFilterBlending == (layer.Id, id);
        var caption = Ui.Label(title, selected ? Palette.Foreground : filter.Enabled ? Palette.Secondary : Palette.Weak, 12);
        caption.Tag = filter.Enabled;
        caption.Name = "SmartFilterName";
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.VerticalAlignment = VerticalAlignment.Center;
        var percent = Ui.Label($"{filter.Opacity * 100:0}%", Palette.Secondary, 11.5);
        percent.IsVisible = filter.Opacity < 1;
        percent.Margin = new Thickness(3, 0);
        var actions = Ui.Row(2);
        // A single stack mask applies to every filter. Keep it on the first visible row,
        // and expose its commands in every filter's context menu.
        bool first = index == layer.SmartFilters.Length - 1;
        if (first && layer.SmartFilterMask is { } mask)
        {
            var thumbnail = Thumb(new Image { Source = Thumbnail(mask), Stretch = Stretch.Uniform, Opacity = layer.SmartFilterMaskEnabled ? 1 : .35 },
                current.ActiveLayer?.Id == layer.Id && current.IsEditingSmartFilterMask, mask: true);
            thumbnail.Name = "SmartFilterMaskThumbnail";
            thumbnail.Width = thumbnail.Height = 26;
            host.FilterMaskThumb = thumbnail;
            Locale.Tip(thumbnail, "Smart filter mask: paint black to hide filtering, white to reveal it; Shift-click to disable");
            thumbnail.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(thumbnail).Properties.IsLeftButtonPressed || !Current()) return;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) current.SetSmartFilterMaskEnabled(layer, !layer.SmartFilterMaskEnabled);
                else { current.SelectLayer(layer.Id); current.EditingSmartFilterMask = true; current.NotifyLayersChanged(); }
                e.Handled = true;
            };
            actions.Children.Add(thumbnail);
        }
        else if (first)
        {
            var add = ActionIcon("AddSmartFilterMask", Icons.Mask, "Mask the smart filter stack without hiding the object", () => AddMask());
            add.IsEnabled = editable;
            actions.Children.Add(add);
        }
        var content = PaintLayout.Columns("Auto,*,Auto,Auto,Auto", 2, eye, caption, percent, actions, blending);
        content.Opacity = entry.ParentVisible && layer.Visible ? 1 : .45;
        var row = new Border
        {
            Name = "SmartFilterRow", Tag = (layer, filter), Focusable = true,
            Margin = DetailMargin(entry.Depth), Padding = Palette.CompactCapsulePadding, MinHeight = VisibilityButtonSize,
            Child = content, Background = selected ? Palette.Selected : Brushes.Transparent
        };
        DockRow.EnableHover(row);
        Avalonia.Automation.AutomationProperties.SetName(row, title);
        Locale.Tip(caption, title + " · " + Locale.T("Double-click to edit the filter"));
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed || !Current() ||
                (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) != null) return;
            if (e.ClickCount == 2) Edit();
            else
            {
                current.SelectLayer(layer.Id);
                row.Focus();
            }
            e.Handled = true;
        };
        row.KeyDown += (_, e) =>
        {
            if (e.Source != row || e.Key != Key.Enter || !Current()) return;
            Edit();
            e.Handled = true;
        };
        var menu = RowMenu();
        void Add(string name, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = Locale.T(name), IsEnabled = enabled && editable };
            item.Click += (_, _) => { if (Current()) action(); };
            menu.Items.Add(item);
        }
        Add(string.Format(Locale.T("Edit: {0}…"), title), Edit);
        Add("Blending Options…", Blending);
        Add("Move Filter Up", () => current.MoveSmartFilter(layer, id, 1), !first);
        Add("Move Filter Down", () => current.MoveSmartFilter(layer, id, -1), index > 0);
        menu.Items.Add(new Separator());
        if (layer.SmartFilterMask == null)
        {
            Add("Add filter mask", () => AddMask());
            Add("Hide All Filters", () => AddMask(true));
        }
        else
        {
            Add(layer.SmartFilterMaskEnabled ? "Disable Filter Mask" : "Enable Filter Mask", () => current.SetSmartFilterMaskEnabled(layer, !layer.SmartFilterMaskEnabled));
            Add("Delete Filter Mask", () => current.DeleteSmartFilterMask(layer));
        }
        menu.Items.Add(new Separator());
        Add("Delete smart filter", () => current.ChangeSmartFilter(layer, id, remove: true));
        row.ContextFlyout = menu;
        return row;
    }

    private void EffectDragMoved(PointerEventArgs e)
    {
        if (effectDrag == null || session == null) return;
        if (!e.GetCurrentPoint(rows).Properties.IsLeftButtonPressed) { effectDrag = null; ClearEffectDrop(); return; }
        var position = e.GetPosition(rows);
        if (Math.Abs(position.Y - effectDragStart.Y) < 6 && effectDropRow == null) return;
        ClearEffectDrop();
        var target = LayerRowAt(position.Y);
        if (target?.Tag is Layer layer && session.CanCopyEffect(effectDrag.Value.Kind, effectDrag.Value.Layer, layer))
        {
            effectDropRow = target;
            target.BoxShadow = DropOutline();
        }
    }

    private void EffectDragReleased(PointerReleasedEventArgs e)
    {
        var drag = effectDrag;
        var drop = effectDropRow;
        effectDrag = null;
        ClearEffectDrop();
        e.Pointer.Capture(null);
        if (drag == null || session == null || drop?.Tag is not Layer target) return;
        session.CopyEffect(drag.Value.Kind, drag.Value.Layer, target, drag.Value.Index);
    }

    private void ClearEffectDrop()
    {
        if (effectDropRow == null) return;
        effectDropRow.BoxShadow = default;
        effectDropRow = null;
    }

    private static readonly IBrush ThumbnailBackground = new SolidColorBrush(Color.Parse("#4A4A4A"));
    private static readonly IBrush ThumbnailBorder = new SolidColorBrush(Color.Parse("#44000000"));

    private static Border Thumb(Control child, bool highlighted, bool mask = false)
    {
        var border = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(3), ClipToBounds = true, Background = ThumbnailBackground,
            Child = mask ? new Border { Child = child, BorderBrush = Brushes.White, ClipToBounds = true } : child
        };
        SetThumbnailHighlight(border, highlighted, mask);
        return border;
    }

    private static void SetThumbnailHighlight(Border border, bool highlighted, bool mask = false)
    {
        border.BorderBrush = mask ? (highlighted ? Palette.ActiveIndicator : ThumbnailBorder) : Brushes.Transparent;
        border.BorderThickness = new Thickness(highlighted && mask ? 2 : 1);
        if (mask && border.Child is Border inner)
        {
            Avalonia.Automation.AutomationProperties.SetAutomationId(border, highlighted ? "ActiveMaskThumbnail" : "");
            border.CornerRadius = new CornerRadius(highlighted ? 7 : 0);
            inner.CornerRadius = new CornerRadius(highlighted ? 5 : 0);
            inner.BorderThickness = new Thickness(highlighted ? 1 : 0);
        }
    }

    private readonly HashSet<(Dictionary<RgbProfile, Bitmap>, RgbProfile)> thumbnailJobs = [];

    private bool thumbnailRefreshPending;

    private async Task RefreshAfterEdit()
    {
        if (thumbnailRefreshPending) return;
        thumbnailRefreshPending = true;
        try
        {
            while (session?.IsInteracting == true && TopLevel.GetTopLevel(this) != null)
                await Task.Delay(100);
        }
        finally { thumbnailRefreshPending = false; }
        if (TopLevel.GetTopLevel(this) != null) RefreshRows();
    }

    private Bitmap? Thumbnail(SKBitmap source)
    {
        var profiles = Thumbnails.GetValue(source, _ => new());
        if (profiles.TryGetValue(displayProfile, out var cached)) return cached;
        var profile = displayProfile;
        if ((long)source.Width * source.Height > 512 * 512)
        {
            if (session?.IsInteracting == true)
            {
                _ = RefreshAfterEdit();
                return null;
            }
            if (thumbnailJobs.Add((profiles, profile))) _ = BuildAsync();
            return null;
        }
        var bitmap = BuildThumbnail(source, profile);
        Store(bitmap);
        return bitmap;

        void Store(Bitmap image)
        {
            profiles[profile] = image;
            while (profiles.Count > 4) profiles.Remove(profiles.Keys.First(p => !p.Equals(profile)));
        }

        async Task BuildAsync()
        {
            try
            {
                using var retained = new SKBitmap();
                if (!source.ExtractSubset(retained, source.Info.Rect)) return;
                var image = await Task.Run(() => BuildThumbnail(retained, profile));
                if (Thumbnails.TryGetValue(source, out var current) && ReferenceEquals(current, profiles))
                {
                    Store(image);
                    if (displayProfile.Equals(profile))
                        foreach (var item in realized)
                            if (item is Entry { Host: { } host } entry && (entry.Layer.Pixels == source || entry.Layer.Mask == source ||
                                entry.Layer.SmartFilterMask == source || entry.Layer.HasWarp)) RefreshHost(entry, host);
                }
                else image.Dispose();
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
            finally { thumbnailJobs.Remove((profiles, profile)); }
        }
    }

    private static unsafe Bitmap BuildThumbnail(SKBitmap source, RgbProfile displayProfile)
    {
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        const int side = 68;
        var scale = Math.Min((double)side / source.Width, (double)side / source.Height);
        int w = Math.Max(1, (int)Math.Round(source.Width * scale)), h = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var small = new SKBitmap(Composa.Rendering.Pixels.WorkingInfo(w, h, ColorDepth.Eight, displayProfile).WithColorType(SKColorType.Bgra8888));
        using (var canvas = new SKCanvas(small))
        {
            if (source.ColorType == SKColorType.Alpha8)
            {
                // Masks show as grayscale: white where they reveal.
                canvas.Clear(SKColors.Black);
                using var paint = new SKPaint { ColorFilter = SKColorFilter.CreateBlendMode(SKColors.White, SKBlendMode.SrcIn) };
                canvas.DrawBitmap(source, new SKRect(0, 0, w, h), paint);
            }
            else
            {
                // Sample a reduced copy first: far cheaper than filtering tens of megapixels for a 68 px thumbnail.
                using var image = SKImage.FromPixels(source.PeekPixels());
                canvas.DrawImage(image, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }
        }
        var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, small.GetPixels(), new PixelSize(w, h), new Vector(96, 96), small.RowBytes);
#if CANVAS_PERFORMANCE
        Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Layers panel thumbnail", started);
#endif
        return bitmap;
    }

    private MenuFlyout? openRowContext;
    internal bool IsRowContextOpen => openRowContext != null;

    private static MenuFlyout RowMenu()
    {
        var menu = new MenuFlyout { OverlayDismissEventPassThrough = false };
        menu.FlyoutPresenterClasses.Add("editor-context");
        return menu;
    }

    private static void ConfigureLayerSubmenu(MenuItem item, bool openLeft)
    {
        item.PointerEntered += (_, _) => item.IsSubMenuOpen = true;
        if (!openLeft) return;
        item.TemplateApplied += (_, e) =>
        {
            // Match the available space while keeping the menu template's chevron.
            if (e.NameScope.Find("PART_Popup") is Popup popup)
                popup.Placement = PlacementMode.LeftEdgeAlignedTop;
        };
    }

    private void SetRowContext(Control host, Entry entry, bool maskOnly)
    {
        var menu = RowMenu();
        IInputElement? previous = null;
        void Prepare()
        {
            if (menu.Items.Count > 0) return;
            previous = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (maskOnly) PopulateMaskMenu(menu, entry.Layer);
            else PopulateMenu(menu, entry.Layer, DockIsOnRight());
        }
        host.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            if (session is not { } current || dragging || eyeSwipe != null || renaming != null ||
                CanOpenLayerContext?.Invoke() == false) return;
            var atPointer = e.TryGetPosition(host, out Point _);
            Control anchor = host;
            if (!IsActiveBoard(entry.BoardId) || !current.Document.SelectedLayerIds.Contains(entry.Layer.Id))
            {
                // Switching artboards can replace this presenter.
                if (ActivateLayer(entry) == null) return;
                if (rowFor.TryGetValue(entry.Layer.Id, out var row))
                    anchor = maskOnly
                        ? row.GetVisualDescendants().OfType<Border>().FirstOrDefault(item => item.ContextFlyout is MenuFlyout) ?? row
                        : row;
            }
            Prepare();
            var openLeft = !maskOnly && DockIsOnRight();
            menu.Placement = openLeft ? PlacementMode.LeftEdgeAlignedTop : PlacementMode.Bottom;
            if (menu.Items.Count > 0) menu.ShowAt(anchor, !openLeft && atPointer);
        };
        menu.Opening += (_, _) => Prepare();
        menu.Opened += (_, _) => openRowContext = menu;
        menu.Closed += (_, _) =>
        {
            if (openRowContext == menu) openRowContext = null;
            menu.Items.Clear();
            var focus = previous;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (IsRowContextOpen || TopLevel.GetTopLevel(this)?.FocusManager is not { } manager ||
                    manager.GetFocusedElement() is Visual current && current.IsAttachedToVisualTree()) return;
                if (focus is Visual visual && visual.IsAttachedToVisualTree()) focus.Focus();
                else if (session?.ActiveLayer is { } layer && rowFor.TryGetValue(layer.Id, out var row)) row.Focus();
            });
        };
        host.ContextFlyout = menu;
    }

    private void PopulateMaskMenu(MenuFlyout menu, Layer layer)
    {
        if (session is not { } current || layer.Mask == null) return;
        var editable = !current.PixelsLocked(layer);
        void Add(string caption, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = Locale.T(caption), IsEnabled = enabled };
            item.Click += (_, _) =>
            {
                if (session != current || CanOpenLayerContext?.Invoke() == false ||
                    !ReferenceEquals(current.Document.Find(layer.Id), layer) || layer.Mask == null) return;
                action();
            };
            menu.Items.Add(item);
        }
        Add("Mask Properties…", () => EditMaskPropertiesRequested?.Invoke(layer));
        Add("Invert Layer Mask", () =>
        {
            current.SelectLayer(layer.Id);
            current.EditingMask = true;
            current.Adjust(new InvertAdjustment());
        }, editable);
        Add(layer.MaskEnabled ? "Disable Mask" : "Enable Mask", () => current.SetMaskEnabled(layer, !layer.MaskEnabled), !current.IsLocked(layer));
        Add(layer.MaskLinked ? "Unlink Mask" : "Link Mask", () => current.SetMaskLinked(layer, !layer.MaskLinked), !current.IsLocked(layer));
        Add("Select Mask", () => current.SelectLayerMask(layer));
        menu.Items.Add(new Separator());
        Add("Apply Mask", () => current.ApplyMask(layer), editable && layer.Pixels != null && !layer.IsSmartObject &&
            !layer.IsLive && layer.FilterSource == null && !current.EffectiveLocks(layer).HasFlag(LayerLocks.Transparency));
        Add("Delete Mask", () => current.DeleteMask(layer), editable);
    }

    private void PopulateMenu(MenuFlyout menu, Layer layer, bool openSubmenusLeft)
    {
        var current = session!;
        var more = new MenuItem { Header = Locale.T("Other Actions") };
        var destination = menu.Items;
        var locks = new MenuItem { Header = Locale.T("Lock") };
        ConfigureLayerSubmenu(locks, openSubmenusLeft);
        var fullyLocked = layer.Locks == LayerLocks.All;
        Add(fullyLocked ? "Unlock All" : "Lock All",
            () => current.SetLayerLocks(layer, fullyLocked ? LayerLocks.None : LayerLocks.All), parent: locks);
        locks.Items.Add(new Separator());
        foreach (var (flag, title) in new[] { (LayerLocks.Pixels, "Pixels"), (LayerLocks.Position, "Position"), (LayerLocks.Transparency, "Transparency") })
        {
            var item = new MenuItem { Header = Locale.T(title), ToggleType = MenuItemToggleType.CheckBox, IsChecked = layer.Locks.HasFlag(flag) };
            item.Click += (_, _) =>
            {
                if (Current()) current.SetLayerLocks(layer, layer.Locks ^ flag);
            };
            locks.Items.Add(item);
        }
        bool Current() => session == current && CanOpenLayerContext?.Invoke() != false && ReferenceEquals(current.Document.Find(layer.Id), layer);
        MenuItem Add(string header, Action action, bool enabled = true, MenuItem? parent = null, string? gesture = null)
        {
            var item = new MenuItem { Header = Locale.T(header), IsEnabled = enabled,
                InputGesture = gesture != null ? ContextGesture?.Invoke(gesture) : null };
            item.Click += (_, _) =>
            {
                if (!Current()) return;
                if (!current.Document.SelectedLayerIds.Contains(layer.Id)) current.SelectLayer(layer.Id);
                action();
            };
            (parent?.Items ?? destination).Add(item);
            return item;
        }
        var several = current.Document.SelectedLayerIds.Count > 1 && current.Document.SelectedLayerIds.Contains(layer.Id);
        var targetsMask = current.IsEditingMask && layer.Id == current.ActiveLayer?.Id && layer.Mask != null;
        var editable = !current.PixelsLocked(layer);
        bool CanConvert()
        {
            var roots = several ? current.SelectedRoots() : [layer];
            var parent = current.Document.ParentOf(roots[0].Id);
            return roots.All(root => current.Document.ParentOf(root.Id) == parent &&
                !Document.Flatten([root]).Any(current.PixelsLocked));
        }

        Add("Transform Layer", () => TransformRequested?.Invoke(),
            several ? current.TransformTargets().Count > 0 : layer.Pixels != null && !current.PositionLocked(layer),
            gesture: "Transform Layer");
        Add(several ? "Duplicate Layers" : "Duplicate Layer", () => current.DuplicateSelectedLayers(),
            gesture: current.Selection == null ? "Duplicate Layer / Layer via Copy" : null);
        if (!several)
        {
            Add("Rename Layer…", () =>
            {
                if (compactList) RequestFullList?.Invoke();
                renaming = layer.Id;
                Rebuild();
            }, gesture: "Rename Layer");
            menu.Items.Add(new Separator());
            if (layer.Mask == null) Add("Add Layer Mask", () => current.AddMask(layer), current.CanAddMask(layer));
            else Add("Mask Properties…", () => EditMaskPropertiesRequested?.Invoke(layer));
            Add(layer.Clipped ? "Release Clipping Mask" : "Create Clipping Mask", () => current.ToggleClippingMask(layer),
                !current.IsLocked(layer) && current.CanClip(layer), gesture: "Create Clipping Mask");
            Add("Blending Options…", () => EditBlendingRequested?.Invoke(layer));
        }
        else
        {
            menu.Items.Add(new Separator());
            Add("Group Selected Layers", current.GroupSelectedLayers, gesture: "Group Selected Layers");
            Add(current.MergeTitle, current.MergeLayers, current.CanMerge, gesture: "Merge Down");
        }
        menu.Items.Add(new Separator());
        if (several || !layer.IsSmartObject) Add("Convert to Smart Object", () => current.ConvertToSmartObject(), CanConvert());
        else Add("Edit Smart Object Contents…", () => EditSmartObjectRequested?.Invoke(layer));
        if (!several && layer.Text != null) Add("Edit Text…", () => EditTextRequested?.Invoke(layer), editable);
        if (!several && layer.Shape != null)
            Add(layer.PlacedGradient != null ? "Edit Gradient…" : "Shape Properties…", () => EditShapeRequested?.Invoke(layer));
        if (!several && current.CanCreateTextOnPath(layer)) Add("Text on Path…", () =>
        {
            if (current.BeginTextOnPath(layer) is { } created) EditTextRequested?.Invoke(created);
        });
        if (!several && layer.IsLive) Add("Rasterize Layer", () => current.RasterizeShape(layer), editable);
        menu.Items.Add(new Separator());
        Add("Smart Mockup…", () => SmartMockupRequested?.Invoke(layer, false),
            !several && (CanMockupLayer?.Invoke(layer, false) ?? (layer.SmartMockup != null || SmartMockupDraft.CanUseArtwork(layer))));
        if (!several && SmartMockupDraft.CanReceive(layer))
            Add("Smart Mockup from Photo…", () => SmartMockupRequested?.Invoke(layer, true),
                CanMockupLayer?.Invoke(layer, true) ?? true);
        menu.Items.Add(new Separator());
        menu.Items.Add(locks);
        menu.Items.Add(LayerColorMenu(current, layer, openSubmenusLeft, Current));
        menu.Items.Add(new Separator());
        menu.Items.Add(more);
        Add(targetsMask ? "Delete Mask" : several ? "Delete Selected Layers" : "Delete Layer",
            () => { if (targetsMask) current.DeleteMask(layer); else current.DeleteSelectedLayers(); },
            targetsMask ? editable : several ? current.SelectedRoots().Any(item => !current.IsLocked(item)) : !current.IsLocked(layer));

        destination = more.Items;
        Add("Upscale layer…", () => UpscaleRequested?.Invoke(layer), !several && !targetsMask && current.CanUpscaleLayer(layer));
        Add("Tags…", () => EditTagsRequested?.Invoke(layer), !several);
        destination.Add(new Separator());
        if (layer.Adjustment != null) Add("Edit Adjustment…", () => EditAdjustmentRequested?.Invoke(layer));
        if (layer.IsAdjustment)
        {
            var effect = layer.SceneDepth?.Kind;
            if (effect != null || layer.Adjustment != null)
                Add(effect switch { SceneDepthKind.FocusBlur => "Focus Blur by Depth…", SceneDepthKind.Fog => "Distance Fog…", SceneDepthKind.SceneLight => "Add Scene Light…", _ => "Depth Range Mask…" },
                    () => SceneDepthRequested?.Invoke(layer, effect ?? SceneDepthKind.RangeMask), !several);
            if (effect == SceneDepthKind.RangeMask)
                Add("Remove Depth Range Mask", () => current.RemoveSceneDepthMask(layer), !several);
        }
        if (layer.SceneModel != null)
            Add("Edit 3D Model…", () => SceneModelRequested?.Invoke(layer), !several);
        if (EditorSession.HasClosedOutline(layer))
        {
            var targets = new MenuItem { Header = Locale.T("Use path as vector mask") };
            foreach (var target in current.Document.AllLayers().Where(l => l.Id != layer.Id && l.Pixels != null))
                Add(target.Name, () => current.ApplyPathAsVectorMask(layer, target), !current.PixelsLocked(target), targets);
            destination.Add(targets);
        }
        if (layer.VectorMask != null)
        {
            Add("Vector mask to selection", () => current.PathToSelection(layer));
            Add("Delete vector mask", () => current.RemoveVectorMask(layer));
        }
        if (!several && layer.IsSmartObject)
        {
            Add("New Smart Object via Copy", () => current.DuplicateSmartObjectIndependent(layer));
            Add("Replace Contents…", () => ReplaceSmartObjectRequested?.Invoke(layer, false));
            Add("Relink to File…", () => ReplaceSmartObjectRequested?.Invoke(layer, true));
            if (layer.SmartObject!.Link != null)
            {
                Add("Update from File", () => UpdateLinkedSmartObjectRequested?.Invoke(layer));
                Add("Embed Linked Object", () => current.SetSmartObjectLink(layer.SmartObject!, null));
                Add("Linked Source Info…", () => LinkedSourceInfoRequested?.Invoke(layer));
            }
        }
        if (!several) Add("Group Selected Layers", current.GroupSelectedLayers, gesture: "Group Selected Layers");
        if (current.CanOfferAutoLayout)
            Add("Auto Layout", () => AutoLayoutRequested?.Invoke());
        if (layer.AutoLayout != null)
            Add("Disable Auto Layout", () => current.DisableAutoLayout(layer), current.CanEditAutoLayout(layer));
        if (layer.IsGroup) Add("Ungroup", () => current.Ungroup(layer));
        if (SaveLibraryElementRequested != null)
            Add("Save to Library…", () => SaveLibraryElementRequested?.Invoke(), current.CanSaveLibraryElement);
        Add("Move Out of Folder", () => current.MoveOutOfFolder(layer), current.Document.ParentOf(layer.Id) != null);
        if (!several) Add(layer.IsGroup ? "Merge Group" : "Merge Down", current.MergeLayers, current.CanMergeLayer(layer), gesture: "Merge Down");
        destination.Add(new Separator());
        if (layer.Mask == null)
        {
            var canMask = current.CanAddMask(layer);
            if (several) Add("Add Layer Mask", () => current.AddMask(layer), canMask);
            Add("Add Black Mask", () => current.AddMask(layer, hideAll: true), current.CanAddMask(layer, hideAll: true));
        }
        else if (!several && layer.Mask != null)
        {
            Add(layer.MaskEnabled ? "Disable Mask" : "Enable Mask", () => current.SetMaskEnabled(layer, !layer.MaskEnabled), !current.IsLocked(layer));
            Add(layer.MaskLinked ? "Unlink Mask" : "Link Mask", () => current.SetMaskLinked(layer, !layer.MaskLinked), !current.IsLocked(layer));
            if (!targetsMask) Add("Delete Mask", () => current.DeleteMask(layer), editable);
            Add("Apply Mask", () => current.ApplyMask(layer), editable && layer.Pixels != null && !layer.IsLive &&
                !layer.IsSmartObject && layer.FilterSource == null && !current.EffectiveLocks(layer).HasFlag(LayerLocks.Transparency));
            Add("Select Mask", () => current.SelectLayerMask(layer));
        }
        if (!several && layer.Pixels != null) Add("Layer's Pixels", () => current.SelectLayerPixels(layer));
        destination.Add(new Separator());
        Add(layer.Visible ? "Hide Layer" : "Show Layer", () => current.SetVisible(layer, !layer.Visible));
    }

    // ---- Selection and drag-reorder -----------------------------------------------------------------------------

    private void RowPressed(Layer layer, Border row, PointerPressedEventArgs e)
    {
        if (session == null || e.Source is TextBox || (e.Source as Control)?.FindAncestorOfType<TextBox>() != null) return;
        // Selection can now leave the preceding row attached. Commit the draft explicitly
        // before changing the active layer instead of relying on its editor being detached.
        var properties = e.GetCurrentPoint(row).Properties;
        if (!properties.IsLeftButtonPressed || properties.IsRightButtonPressed) return;
        if (renaming != layer.Id) finishRename?.Invoke(true);
        if (e.ClickCount == 2)
        {
            if (layer.SceneDepth is { } depth) SceneDepthRequested?.Invoke(layer, depth.Kind);
            else if (layer.Adjustment != null) EditAdjustmentRequested?.Invoke(layer);
            else if (layer.IsSmartObject && e.Source is Image) EditSmartObjectRequested?.Invoke(layer);
            else if (layer.PlacedGradient != null && (e.Source is Image || e.Source is Control { Name: "EditableGradientBadge" }))
                EditShapeRequested?.Invoke(layer);
            else if (layer.Text != null && e.Source is Image) EditTextRequested?.Invoke(layer); // Double-click the thumbnail to edit, the name to rename.
            else { renaming = layer.Id; Rebuild(); }
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && session.CanClip(layer)) { session.ToggleClippingMask(layer); return; }
        var extend = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var range = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        pressed = layer;
        pressPoint = e.GetPosition(rows);
        dragPress = e;
        dragging = false;
        if (session.SelectedEffect != null || session.SelectedFilterBlending != null) { session.ClearLayerDetail(); session.NotifyLayersChanged(); }
        var target = thumbnailTarget;
        thumbnailTarget = null;
        if (extend || range || !session.Document.SelectedLayerIds.Contains(layer.Id)) session.SelectLayer(layer.Id, extend, range,
            IsFiltering ? entries.OfType<Entry>().Where(entry => IsActiveBoard(entry.BoardId)).Select(entry => entry.Layer.Id).ToArray() : null);
        if (target is { } mask && !extend && !range)
        {
            // Clicking a thumbnail chooses what painting affects: the layer's pixels or its mask.
            if (session.Document.ActiveLayerId != layer.Id) session.SelectLayer(layer.Id);
            session.EditingMask = mask && layer.Mask != null;
            session.NotifyLayersChanged();
        }
        if (rowFor.TryGetValue(layer.Id, out var rebuilt)) e.Pointer.Capture(rebuilt);
    }

    private async void RowMoved(PointerEventArgs e)
    {
        if (pressed is not { } layer || session == null) return;
        if (!e.GetCurrentPoint(rows).Properties.IsLeftButtonPressed) { EndRowDrag(); return; }
        var position = e.GetPosition(rows);
        if (dragPress is { } start && !new Rect(Bounds.Size).Contains(e.GetPosition(this)) &&
            Math.Abs(position.X - pressPoint.X) + Math.Abs(position.Y - pressPoint.Y) >= 7)
        {
            bool reference = CanDragReference?.Invoke(layer) == true;
            bool library = CanDragLibrarySelection?.Invoke() == true;
            if (!reference && !library) return;
            EndRowDrag();
            e.Pointer.Capture(null);
            var data = new DataTransfer();
            if (reference) data.Add(DataTransferItem.Create(ReferenceDragFormat, layer.Id.ToString("N")));
            if (library) data.Add(DataTransferItem.Create(LibrarySelectionDragFormat, layer.Id.ToString("N")));
            externalReferenceDrag = (session, layer.Id);
            try { await DragDrop.DoDragDropAsync(start, data, DragDropEffects.Copy); }
            finally { externalReferenceDrag = null; }
            return;
        }
        if (IsFiltering) return;
        if (!dragging && Math.Abs(position.Y - pressPoint.Y) < 6) return;
        dragging = true;
        dropTarget = null;
        dropLine.IsVisible = false;
        ClearDropHighlight();
        var row = LayerRowAt(position.Y);
        if (row?.Tag is not Layer target) return;
        var top = row.TranslatePoint(default, rows)!.Value.Y;
        var fraction = (position.Y - top) / Math.Max(1, row.Bounds.Height);
        var drop = target.IsGroup && fraction is > 0.3 and < 0.7 ? LayerDrop.Into : fraction < 0.5 ? LayerDrop.Above : LayerDrop.Below;
        if (drop == LayerDrop.Below && target.IsGroup && !target.Collapsed && target.Children.Count > 0) drop = LayerDrop.Into;
        dropTarget = (target, drop);
        dropLine.IsVisible = drop != LayerDrop.Into;
        dropLine.Margin = new Thickness(0, (drop == LayerDrop.Above ? top : top + row.Bounds.Height) - 1, 0, 0);
        if (drop == LayerDrop.Into)
        {
            dropHighlight = row;
            row.BoxShadow = DropOutline();
        }
    }

    // An inset outline doesn't move thumbnails or change drop coordinates while dragging.
    private static BoxShadows DropOutline() => new(new BoxShadow { IsInset = true, Spread = 1, Color = Palette.ActiveIndicator.Color });

    private Border? dropHighlight;
    private void ClearDropHighlight()
    {
        if (dropHighlight == null) return;
        dropHighlight.BoxShadow = default;
        dropHighlight = null;
    }

    private void EndRowDrag()
    {
        ClearDropHighlight();
        dragPress = null;
        pressed = null;
        dragging = false;
        dropTarget = null;
        dropLine.IsVisible = false;
    }

    internal event Action<Guid>? LayerPicked;

    private void RowReleased(PointerReleasedEventArgs e)
    {
        // Taken before the capture is released: releasing it raises capture-lost, which ends an abandoned drag.
        ClearDropHighlight();
        var layer = pressed;
        dragPress = null;
        pressed = null;
        var wasDragging = dragging;
        dragging = false;
        e.Pointer.Capture(null);
        dragging = wasDragging;
        dropLine.IsVisible = false;
        if (session == null || layer == null) return;
        if (!dragging)
        {
            // A plain click on one of several selected layers narrows the selection to it.
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                if (session.Document.SelectedLayerIds.Count > 1) session.SelectLayer(layer.Id);
                LayerPicked?.Invoke(layer.Id);
            }
            return;
        }
        dragging = false;
        if (dropTarget is { } drop)
        {
            var moving = session.SelectedRoots();
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) { session.DuplicateSelectedLayers(); moving = session.SelectedRoots(); }
            session.MoveLayers(moving, drop.Target, drop.Drop);
        }
        dropTarget = null;
    }
}
