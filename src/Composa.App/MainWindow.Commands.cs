using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.IO.Psd;
using Composa.Model;
using Composa.Rendering;
using Composa.AI;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly List<Shortcut> commands = [];
    private Shortcut[] layerCommands = [];
    /// <summary>Keys that pick tools or act on the canvas without a menu entry; letters also work with Shift held.</summary>
    private readonly List<Shortcut> toolKeys = [];
    private readonly List<(MenuItem Item, Shortcut Command)> menuItems = [];
    private MenuItem? aiObjectSelectionEntry, aiRelightEntry;
    private MenuItem? undoItem, redoItem, mergeItem, clipItem, clearItem;
    private readonly List<(MenuItem Item, Func<ViewOptions, bool> Checked)> viewToggles = [];
    /// <summary>The Window menu's checkboxes, by the title of the dock section each shows or hides.</summary>
    private readonly List<(MenuItem Item, string Section)> panelToggles = [];
    private int jpegQuality = 90;
    private MenuItem? recentMenu, tabbedPanelItem;
    private string[] availableRecentPaths = [];
    private bool checkingRecentPaths;
    private event Action? RecentPathsChanged;
    private const string FindCommandId = "Find Command";
    private MenuItem? canvasOnlyItem;

    private bool HasDocument => session != null;

    private Menu BuildMenu()
    {
        var menu = new Menu
        {
            Background = Palette.Window,
            Height = double.NaN, MinHeight = 30,
            ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center })
        };
        const KeyModifiers ctrl = KeyModifiers.Control, shift = KeyModifiers.Shift, alt = KeyModifiers.Alt;

        MenuItem Top(string header, params object[] items)
        {
            var top = new MenuItem
            {
                Header = Locale.T(header), Classes = { "command-heading" },
                Padding = new Avalonia.Thickness(7, 0), Height = 26, MinHeight = 0
            };
            foreach (var item in items) top.Items.Add(item);
            top.SubmenuOpened += (_, e) =>
            {
                if (e.Source is MenuItem opened) RefreshMenuState(opened);
            };
            menu.Items.Add(top);
            return top;
        }
        MenuItem Item(string name, Action run, Key key = Key.None, KeyModifiers modifiers = KeyModifiers.None, Func<bool>? enabled = null, bool needsDocument = true, string? id = null, bool viewOnly = false, string? unavailableReason = null, string searchTerms = "")
        {
            var gesture = key == Key.None ? null : new KeyGesture(key, modifiers);
            var guard = needsDocument ? () => HasDocument && (enabled?.Invoke() ?? true) : enabled;
            var command = new Shortcut(id ?? name.TrimEnd('…'), name.TrimEnd('…'), "Menus", gesture, run, guard, viewOnly: viewOnly)
                { UnavailableReason = unavailableReason, SearchTerms = searchTerms };
            commands.Add(command);
            var item = new MenuItem { Header = Locale.T(name), InputGesture = gesture };
            item.Click += (_, _) => Execute(command);
            command.Item = item;
            menuItems.Add((item, command));
            return item;
        }
        MenuItem Sub(string header, params object[] items)
        {
            var sub = new MenuItem { Header = Locale.T(header) };
            foreach (var item in items) sub.Items.Add(item);
            return sub;
        }
        Separator Line() => new();

        var files = Top("_File",
            Item("New Canvas…", () => _ = NewCanvas(), Key.N, ctrl, needsDocument: false),
            Item("Open…", () => _ = Open(), Key.O, ctrl, needsDocument: false),
            recentMenu = Sub("Open Recent"),
            Item("Place Images as Layers…", () => _ = PlaceImages()),
            Item("Place 3D Model…", () => _ = PickSceneModel(), enabled: () => CanPlaceSceneModel, viewOnly: true),
            Item("Place Linked Smart Object…", () => _ = ChooseSmartObjectFile(true)),
            Item("Place Embedded Smart Object…", () => _ = ChooseSmartObjectFile(false)),
            Line(),
            Item("Save", () => _ = Save(session!, false, resumeTyping: true), Key.S, ctrl),
            Item("Save As…", () => _ = Save(session!, true), Key.S, ctrl | shift),
            Item("Save as PSD…", () => _ = Save(session!, true, photoshop: true), enabled: () => session?.ActiveArtboard == null),
            Line(),
            Item("Export Artboards…", () => _ = ExportArtboards(), enabled: () => session?.Artboards.Count > 0),
            Item("Export PNG…", () => _ = ExportImage(true, PickExportPath), Key.E, ctrl | shift, enabled: () => session != null && session.ActiveArtboard?.IsPasteboard != true),
            Item("Export…", () => _ = ExportImage(false, PickExportPath), Key.W, ctrl | shift | alt, enabled: () => session != null && session.ActiveArtboard?.IsPasteboard != true,
                searchTerms: "PNG JPEG JPG WebP TIFF TIF"),
            Line(),
            Item("Close Project", () => _ = CloseSession(session!), Key.W, ctrl),
            Item("Quit", Close, Key.Q, ctrl, needsDocument: false));
        files.SubmenuOpened += (_, e) =>
        {
            if (ReferenceEquals(e.Source, files)) _ = RefreshRecentPaths();
        };
        recentMenu.IsEnabled = false;
        RecentPathsChanged += () =>
        {
            recentMenu.Items.Clear();
            foreach (var path in availableRecentPaths)
            {
                var item = new MenuItem { Header = path.Replace("_", "__") };
                item.Click += (_, _) => _ = OpenPaths([path]);
                recentMenu.Items.Add(item);
            }
            recentMenu.IsEnabled = recentMenu.Items.Count > 0;
        };

        undoItem = Item("Undo", () => session!.Undo(), Key.Z, ctrl, () => CanNavigateHistory(false));
        redoItem = Item("Redo", () => session!.Redo(), Key.Z, ctrl | shift, () => CanNavigateHistory(true));
        commands.Add(new Shortcut("Redo (Ctrl+Y)", "Redo", "Menus", new KeyGesture(Key.Y, ctrl), () => session!.Redo(), () => HasDocument && CanNavigateHistory(true), hidden: true));
        Top("_Edit", undoItem, redoItem, Line(),
            Item("Cut", () => _ = Cut(), Key.X, ctrl, () => session!.CanCopy, unavailableReason: "Select a layer or channel to copy."),
            Item("Copy", () => _ = Copy(merged: false), Key.C, ctrl, () => session!.CanCopy, unavailableReason: "Select a layer or channel to copy."),
            Item("Copy Merged", () => _ = Copy(merged: true), Key.C, ctrl | shift),
            Item("Paste", () => _ = Paste(), Key.V, ctrl),
            Sub("Paste Special",
                Item("Paste in Place", () => _ = Paste(PasteKind.InPlace), Key.V, ctrl | shift),
                Item("Paste Into", () => _ = Paste(PasteKind.Into), Key.V, ctrl | alt | shift, () => session!.Selection != null, unavailableReason: "Make a selection first.")),
            Line(),
            Item("Fill with Foreground Color", () => session!.Fill(session.Foreground, "Fill"), Key.Back, alt, () => session!.CanFill, unavailableReason: "Select an editable layer or mask to fill."),
            Item("Fill with Background Color", () => session!.Fill(session.Background, "Fill"), Key.Back, ctrl, () => session!.CanFill, unavailableReason: "Select an editable layer or mask to fill."),
            clearItem = Item("Clear", DeletePressed, Key.Delete, enabled: () => DeleteCaption() != null),
            Item("Content-Aware Fill", () => _ = RunContentAwareFill(interactive: false), Key.F5, shift, () => session!.Selection != null && session.CanEditPixels && !session.IsEditingMask),
            Item("Content-Aware Fill Workspace…", () => _ = ContentAwareFillWorkspace(), Key.Back, shift, enabled: () => session!.Selection != null && session.CanEditPixels && !session.IsEditingMask),
            Line(),
            Item("Preferences…", () => _ = ShowAiSettings(3), needsDocument: false, viewOnly: true),
            Item("Keyboard Shortcuts…", () => _ = ShowShortcuts(), needsDocument: false, id: "Keyboard Shortcuts (Edit menu)"));

        Top("_Select",
            Item("All", () => session!.SelectAll(), Key.A, ctrl),
            Item("Deselect", () => session!.Deselect(), Key.D, ctrl, () => session!.Selection != null, unavailableReason: "Make a selection first."),
            Item("Inverse", () => session!.InvertSelection(), Key.I, ctrl | shift),
            Line(),
            Item("Layer's Pixels", () => session!.SelectLayerPixels(session.ActiveLayer!), enabled: () => session!.ActiveLayer?.Pixels != null),
            Item("Layer's Mask", () => session!.SelectLayerMask(session.ActiveLayer!), enabled: () => session!.ActiveLayer?.Mask != null),
            Item("Subject", SelectSubject, Key.A, ctrl | alt),
            Item("Color Range…", ShowColorRange, enabled: () => session!.CanSelectColorRange),
            Item("Save Selection…", () => _ = SaveSelectionChannel(), enabled: () => session!.Selection != null, unavailableReason: "Make a selection first."),
            Item("Load Selection…", () => _ = LoadSelectionChannel(), enabled: () => session!.Document.AlphaChannels.Count > 0),
            Item("Select and Mask…", () => _ = RefineSelection(), enabled: () => session!.Selection != null, unavailableReason: "Make a selection first."),
            Line(),
            Item("Expand…", () => _ = ModifySelection("Expand Selection", "Expand by", () => session!.SelectionExpandAmount, 500, v => { session!.SelectionExpandAmount = v; session.ExpandSelection(v); }), enabled: () => session!.Selection != null, unavailableReason: "Make a selection first."),
            Item("Contract…", () => _ = ModifySelection("Contract Selection", "Contract by", () => session!.SelectionContractAmount, 500, v => { session!.SelectionContractAmount = v; session.ContractSelection(v); }), enabled: () => session!.Selection != null, unavailableReason: "Make a selection first."),
            Item("Feather…", () => _ = ModifySelection("Feather Selection", "Feather radius", () => session!.SelectionFeatherAmount, 250, v => { session!.SelectionFeatherAmount = v; session.FeatherSelection(v); }), Key.F6, shift, () => session!.Selection != null, unavailableReason: "Make a selection first."));

        Top("_Image",
            Item("Curves…", () => _ = Adjust(AdjustmentKind.Curves), Key.M, ctrl, () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Levels…", () => _ = Adjust(AdjustmentKind.Levels), Key.L, ctrl, () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Hue/Saturation…", () => _ = Adjust(AdjustmentKind.HueSaturation), Key.U, ctrl, () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Brightness/Contrast…", () => _ = Adjust(AdjustmentKind.BrightnessContrast), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Exposure…", () => _ = Adjust(AdjustmentKind.Exposure), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Black & White…", () => _ = Adjust(AdjustmentKind.BlackAndWhite), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Color Balance…", () => _ = Adjust(AdjustmentKind.ColorBalance), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Channel Mixer…", () => _ = Adjust(AdjustmentKind.ChannelMixer), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Color Lookup…", () => _ = Adjust(AdjustmentKind.ColorLookup), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Gradient Map…", () => _ = Adjust(AdjustmentKind.GradientMap), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Grain…", () => _ = Adjust(AdjustmentKind.Grain), enabled: () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Invert", () => session!.Adjust(new InvertAdjustment()), Key.I, ctrl, () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Item("Auto Levels", AutoLevels, Key.L, ctrl | shift, () => session!.CanEditPixels, unavailableReason: "Select an unlocked pixel layer or mask."),
            Line(),
            Sub("Artboards",
                Item("Convert to Artboard", () => session!.ConvertToArtboards(session.Title[..Math.Min(session.Title.Length, 200)]),
                    enabled: () => session != null && session.ActiveArtboard == null && !embeddedTabs.ContainsKey(session)),
                Item("Create Artboard from Selection", MakeArtboardFromSelection,
                    enabled: () => session?.CanMakeArtboardFromSelection == true && !embeddedTabs.ContainsKey(session)),
                Item("Draw Artboard", () => { SelectTool(Tool.Artboard); canvas.ArmArtboardDrawing(); ShowNote("Drag on the canvas to create an artboard."); },
                    enabled: () => session != null && !embeddedTabs.ContainsKey(session)),
                Item("Artboard Properties…", EditArtboard, enabled: () => session?.ActiveArtboard is { IsPasteboard: false }),
                Item("Duplicate Artboard", DuplicateArtboard, enabled: () => session?.ActiveArtboard is { IsPasteboard: false }),
                Item("Delete Artboard…", () => _ = DeleteArtboard(), enabled: () => session?.ActiveArtboard is { IsPasteboard: false } && session.Artboards.Count > 1),
                Item("Move Layers to Artboard…", () => _ = MoveLayersToArtboard(), enabled: () =>
                    session?.ActiveLayer != null && session.Artboards.Any(board => board.Id != session.ActiveArtboard?.Id))),
            Item("Canvas Size…", () => _ = CanvasSize(), Key.C, ctrl | alt),
            Item("Upscale image…", () => _ = UpscaleLocal(null)),
            Item("Image Size…", () => _ = ImageSize(), Key.I, ctrl | alt),
            Sub("RGB Precision",
                Item("8 Bits/Channel", () => session!.ChangeColorDepth(ColorDepth.Eight)),
                Item("16 Bits/Channel", () => session!.ChangeColorDepth(ColorDepth.Sixteen))),
            Item("Assign Color Profile…", () => _ = EditColorProfile(assign: true)),
            Item("Convert Color Profile…", () => _ = EditColorProfile(assign: false)),
            Item("Trim…", () => _ = Trim()),
            Item("Reveal All", () => { if (session!.RevealAll()) canvas.Fit(); }, enabled: () => session!.CanRevealAll, unavailableReason: "There are no pixels outside the canvas."),
            Item("Duplicate", () => AddSession(session!.Duplicate())),
            Line(),
            Item("Rotate Canvas 90° Clockwise", () => { session!.RotateCanvas(true); canvas.Fit(); }),
            Item("Rotate Canvas 90° Counterclockwise", () => { session!.RotateCanvas(false); canvas.Fit(); }),
            Item("Flip Canvas Horizontal", () => session!.FlipCanvas(true)),
            Item("Flip Canvas Vertical", () => session!.FlipCanvas(false)));

        // Match Compositor's order for shared filters, with Composa's commands after them.
        FilterKind[] layeredFilters = [FilterKind.GaussianBlur, FilterKind.MotionBlur, FilterKind.Sharpen,
            FilterKind.AddNoise, FilterKind.Vignette, FilterKind.BloomGlow, FilterKind.TonalContrast];
        FilterKind[] otherSharedFilters = [FilterKind.LensCorrection, FilterKind.CameraRaw, FilterKind.RemoveBackground];
        var composaFilters = Enum.GetValues<FilterKind>().Except(layeredFilters).Except(otherSharedFilters);
        object[] FilterItems()
        {
            object Entry(FilterKind kind)
            {
                if (kind == FilterKind.RemoveBackground)
                    return Item("Remove Background", () => _ = RunRemoveBackground(), enabled: CanRemoveBackground,
                        id: "Remove Background…", unavailableReason: "Select an unlocked pixel layer.");
                var label = FilterSettings.DisplayName(kind) + "…";
                // Keep existing shortcut IDs, including custom bindings from older workspaces.
                commands.Add(new Shortcut("Smart Filter: " + kind, "Smart Filter: " + FilterSettings.DisplayName(kind),
                    "Menus", null, () => _ = StartFilter(kind, forceSmart: true), () => session?.CanSmartFilter == true));
                return Item(label, () => _ = StartFilter(kind), enabled: CanStartFilter,
                    unavailableReason: "Select an unlocked pixel layer or mask.");
            }

            return [.. layeredFilters.Select(Entry), Line(), .. otherSharedFilters.Select(Entry),
                Line(), .. composaFilters.Select(Entry)];
        }

        Top("F_ilter",
            [Item("Last Filter", () => _ = RepeatFilter(),
                Key.F, ctrl, () => lastFilter != null && (lastFilter.Kind == FilterKind.RemoveBackground && !lastFilterSmart
                    ? CanRemoveBackground() : lastFilterSmart ? session!.CanSmartFilter : session!.CanEditPixels)), Line(), .. FilterItems(),
                Item("Focus Blur by Depth…", () => StartSceneDepth(SceneDepthKind.FocusBlur), enabled: () => CanStartDepth(SceneDepthKind.FocusBlur), viewOnly: true),
                Item("Distance Fog…", () => StartSceneDepth(SceneDepthKind.Fog), enabled: () => CanStartDepth(SceneDepthKind.Fog), viewOnly: true),
                Item("Add Scene Light…", () => StartSceneDepth(SceneDepthKind.SceneLight, newLight: true), enabled: () => CanStartDepth(SceneDepthKind.SceneLight), viewOnly: true),
                Item("Liquify…", () => _ = Liquify(), enabled: () => session!.CanLiquify)]);

        var assistantItem = Item("Assistant…", ShowAssistant, enabled: () => false, needsDocument: false);
        assistantItem.IsEnabled = false;
        aiObjectSelectionEntry = Item("Object Selection", () => ChooseAiOperation(AiTaskKind.ObjectSelection), enabled: () => CanRunAi(AiTaskKind.ObjectSelection));
        aiRelightEntry = Item("Relight…", () => ChooseAiOperation(AiTaskKind.Relight), enabled: () => CanRunAi(AiTaskKind.Relight));
        MenuItem Parameters(AiTaskKind task) =>
            Item(task.DisplayName(), () => OpenToolbarPrompt(task, false), id: "AiOptions." + task,
                enabled: () => ToolbarAiMode, viewOnly: true);
        Top("_AI",
            Item("Generate Image…", () => ChooseAiOperation(AiTaskKind.GenerateImage), enabled: () => CanRunAi(AiTaskKind.GenerateImage), needsDocument: false),
            Item("Generative Fill…", () => ChooseAiOperation(AiTaskKind.GenerativeFill), enabled: () => CanRunAi(AiTaskKind.GenerativeFill)),
            Item("Image Edit…", () => ChooseAiOperation(AiTaskKind.ImageEdit), enabled: () => CanRunAi(AiTaskKind.ImageEdit)),
            Item("Remove Object", () => ChooseAiOperation(AiTaskKind.RemoveObject), enabled: () => CanRunAi(AiTaskKind.RemoveObject)),
            Item("Generative Expand", () => ChooseAiOperation(AiTaskKind.GenerativeExpand), enabled: () => CanRunAi(AiTaskKind.GenerativeExpand)),
            Item("Change Background…", () => ChooseAiOperation(AiTaskKind.ChangeBackground), enabled: () => CanRunAi(AiTaskKind.ChangeBackground), viewOnly: true),
            Item("Harmonize…", () => ChooseAiOperation(AiTaskKind.Harmonize), enabled: () => CanRunAi(AiTaskKind.Harmonize), viewOnly: true),
            aiRelightEntry,
            Item("Upscale…", () => ChooseAiOperation(AiTaskKind.Upscale), enabled: () => CanRunAi(AiTaskKind.Upscale)),
            aiObjectSelectionEntry,
            Line(),
            Sub("Operation settings", Parameters(AiTaskKind.Harmonize), Parameters(AiTaskKind.RemoveObject),
                Parameters(AiTaskKind.GenerativeExpand), Parameters(AiTaskKind.DecomposeImage)),
            new MenuItem { Header = Locale.T("Presets"), IsEnabled = false },
            Item("ComfyUI Settings…", () => _ = ShowAiSettings(), needsDocument: false),
            assistantItem);

        var layerCommandStart = commands.Count;
        mergeItem = Item("Merge Down", () => session!.MergeLayers(), Key.E, ctrl, () => session!.CanMerge);
        clipItem = Item("Create Clipping Mask", () => session!.ToggleClippingMask(session.ActiveLayer!), Key.G, ctrl | alt, () => session!.ActiveLayer is { } l && session.CanClip(l));
        Top("_Layer",
            Item("New Layer", () => session!.AddBlankLayer(), Key.N, ctrl | shift),
            Sub("New Adjustment Layer", Enum.GetValues<AdjustmentKind>().Select(kind => (object)Item(Adjustment.Create(kind).DisplayName + "…", () => _ = NewAdjustmentLayer(kind), id: "New " + Adjustment.Create(kind).DisplayName + " Layer")).ToArray()),
            Item("Edit Adjustment…", () => _ = EditAdjustmentLayer(session!.ActiveLayer!, false), enabled: () => session!.ActiveLayer?.IsAdjustment == true),
            Line(),
            Item("Upscale layer…", () => _ = UpscaleLocal(session!.ActiveLayer), enabled: () => session?.ActiveLayer is { } layer && session.CanUpscaleLayer(layer)),
            Item("Transform Layer", () => { canvas.ShowTransformControls = true; SelectTool(Tool.Move); canvas.TargetTransformSelection(); }, Key.T, ctrl),
            Item("Warp…", StartWarp, enabled: () => session!.CanWarp),
            Item("Edit 3D Model…", () => EditSceneModel(), enabled: () => CanOpenModel && session?.ActiveLayer?.SceneModel != null, viewOnly: true),
            Item("Change Viewpoint…", () => StartSceneCamera(), enabled: () => CanStartCamera, viewOnly: true),
            Item("Smart Mockup…", () => StartSmartMockup(), enabled: () => CanStartSmartMockup, viewOnly: true),
            Item("Smart Mockup from Photo…", () => StartSmartMockup(fromPhoto: true), enabled: () => CanStartSmartMockup, viewOnly: true),
            Item("Duplicate Layer / Layer via Copy", () => session!.LayerViaCopy(), Key.J, ctrl, () => session!.ActiveLayer != null),
            Item("Rename Layer…", layers.BeginRename, Key.F2, enabled: () => session!.ActiveLayer != null),
            Item("Delete Layer", layers.DeleteLayerOrMask, enabled: () => session!.ActiveLayer != null),
            Line(),
            Sub("Masks",
                Item("Depth Range Mask…", () => StartSceneDepth(SceneDepthKind.RangeMask), enabled: () => CanStartDepth(SceneDepthKind.RangeMask), viewOnly: true),
                Item("Copy Depth Range Mask", CopyDepthMask, enabled: () => session!.ActiveLayer?.SceneDepth?.Kind == SceneDepthKind.RangeMask),
                Item("Paste Depth Range Mask", PasteDepthMask, enabled: () => CanPasteDepth(session!.ActiveLayer))),
            Item("Add Layer Mask", () => session!.AddMask(session.ActiveLayer!), enabled: () => session!.ActiveLayer is { } target && session.CanAddMask(target)),
            Item("Link Layer Mask", () => session!.SetMaskLinked(session.ActiveLayer!, true), enabled: () => session!.ActiveLayer is { Mask: not null, MaskLinked: false }),
            Item("Unlink Layer Mask", () => session!.SetMaskLinked(session.ActiveLayer!, false), enabled: () => session!.ActiveLayer is { Mask: not null, MaskLinked: true }),
            Item("Invert Layer Mask", () => { session!.EditingMask = true; session.Adjust(new InvertAdjustment()); }, enabled: () => session!.ActiveLayer?.Mask != null),
            Item("Apply Layer Mask", () => session!.ApplyMask(session.ActiveLayer!), enabled: () => session!.ActiveLayer is { Mask: not null, Pixels: not null }),
            clipItem,
            Line(),
            Item("Group Selected Layers", () => session!.GroupSelectedLayers(), Key.G, ctrl),
            Item("Ungroup", () => session!.Ungroup(session.ActiveLayer!), Key.G, ctrl | shift, () => session!.ActiveLayer?.IsGroup == true),
            Item("Move Layer Up", () => session!.MoveActiveLayer(1), Key.OemCloseBrackets, ctrl),
            Item("Move Layer Down", () => session!.MoveActiveLayer(-1), Key.OemOpenBrackets, ctrl),
            mergeItem,
            Item("Merge Visible", () => session!.MergeVisible(), enabled: () => session!.CanMergeVisible),
            Item("Stamp Visible", () => session!.StampVisible(), Key.E, ctrl | alt | shift),
            Item("Flatten Image", () => session!.FlattenImage()),
            Line(),
            Sub("Layer Effects", Enum.GetValues<LayerEffectKind>().Select(kind => (object)Item(LayerEffects.DisplayName(kind) + "…", () => _ = NewEffect(kind), enabled: () => session!.CanAddEffect, id: "Add " + LayerEffects.DisplayName(kind)))
                .Append(Line()).Append(Item("Delete Effect", () => session!.RemoveSelectedEffect(), enabled: () => session!.SelectedEffect != null)).ToArray()),
            Item("Edit Text…", () => BeginTextEdit(session!.ActiveLayer!), enabled: () => session!.ActiveLayer?.Text != null),
            Item("Rasterize Layer", () => session!.RasterizeShape(session.ActiveLayer!), enabled: () => session!.ActiveLayer?.IsLive == true),
            Sub("Smart Objects", Item("Convert to Smart Object", () => session!.ConvertToSmartObject(), enabled: () => session!.SelectedRoots().Count > 0),
            Item("Edit Smart Object Contents…", () => OpenSmartObject(session!.ActiveLayer!), enabled: () => session!.ActiveLayer?.IsSmartObject == true),
            Item("Save Original SVG…", () => _ = SaveOriginalSvg(session!.ActiveLayer!), enabled: () => session?.ActiveLayer?.SmartObject is { OriginalSvg.IsEmpty: false }),
            Item("New Smart Object via Copy", () => session!.DuplicateSmartObjectIndependent(session.ActiveLayer!), enabled: () => session!.ActiveLayer?.IsSmartObject == true),
            Item("Replace Smart Object Contents…", () => _ = ChooseSmartObjectFile(false, session!.ActiveLayer!), enabled: () => session!.ActiveLayer?.IsSmartObject == true),
            Item("Relink Smart Object…", () => _ = ChooseSmartObjectFile(true, session!.ActiveLayer!, relink: true), enabled: () => session!.ActiveLayer?.IsSmartObject == true),
            Item("Update Linked Smart Object", () => _ = UpdateLinkedFromUi(session!.ActiveLayer!), enabled: () => session!.ActiveLayer?.SmartObject?.Link != null),
            Item("Embed Linked Smart Object", () => session!.SetSmartObjectLink(session.ActiveLayer!.SmartObject!, null), enabled: () => session!.ActiveLayer?.SmartObject?.Link != null),
            Item("Linked Source Info…", () => _ = LinkedSourceInfo(session!.ActiveLayer!), enabled: () => session!.ActiveLayer?.SmartObject?.Link != null)),
            Item("Rotate Layer 90° Clockwise", () => session!.RotateLayers(90)),
            Item("Rotate Layer 90° Counterclockwise", () => session!.RotateLayers(-90)),
            Item("Rotate Layer 180°", () => session!.RotateLayers(180)),
            Item("Flip Layer Horizontal", () => session!.FlipLayers(true)),
            Item("Flip Layer Vertical", () => session!.FlipLayers(false)));
        layerCommands = commands.Skip(layerCommandStart).ToArray();

        var grid = new MenuItem { Header = Locale.T("Pixel Grid (800% and above)"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = canvas.ShowPixelGrid };
        grid.Click += (_, _) => { canvas.ShowPixelGrid = !canvas.ShowPixelGrid; grid.IsChecked = canvas.ShowPixelGrid; canvas.InvalidateCanvas(); RememberToolSettings(); };
        // View options are flags on the session, so a checkmark follows the current tab.
        MenuItem ViewToggle(string name, Func<ViewOptions, bool> get, Func<ViewOptions, ViewOptions> flip, Key key = Key.None, KeyModifiers modifiers = KeyModifiers.None, string? id = null)
        {
            var item = Item(name, () =>
            {
                var rulersShown = session!.View.ShowRulers;
                session.View = flip(session.View);
                canvas.ViewOptionsChanged(rulersShown);
                RefreshCanvasLayoutView();
                RememberToolSettings();
            }, key, modifiers, id: id, viewOnly: true);
            item.ToggleType = MenuItemToggleType.CheckBox;
            viewToggles.Add((item, get));
            return item;
        }
        canvasOnlyItem = Item("Canvas Only", () => SetCanvasOnly(!settings.CanvasOnly), Key.F6, needsDocument: false,
            enabled: () => !editingFilterProperties, viewOnly: true);
        canvasOnlyItem.ToggleType = MenuItemToggleType.CheckBox; canvasOnlyItem.IsChecked = settings.CanvasOnly;
        Top("_View",
            Item("Find Command…", () => _ = FindCommand(), Key.P, ctrl | shift, needsDocument: false, viewOnly: true),
            canvasOnlyItem,
            Line(),
            Item("Fit Canvas", canvas.Fit, Key.D0, ctrl, viewOnly: true),
            Item("Fit Active Artboard", canvas.Fit, enabled: () => session?.ActiveArtboard is { IsPasteboard: false }, viewOnly: true),
            Item("Fit All Artboards", canvas.FitAllArtboards, enabled: () => session?.Artboards.Count > 0, viewOnly: true),
            Item("Actual Pixels", () => canvas.ZoomTo(1), Key.D1, ctrl, viewOnly: true),
            Item("Zoom In", canvas.ZoomIn, Key.OemPlus, ctrl, viewOnly: true),
            Item("Zoom Out", canvas.ZoomOut, Key.OemMinus, ctrl, viewOnly: true),
            Line(), grid,
            Item("Show Transform Controls", () => { canvas.ShowTransformControls = !canvas.ShowTransformControls; canvas.InvalidateCanvas(); RebuildOptions(); RememberToolSettings(); }, Key.H, ctrl, viewOnly: true),
            Line(),
            ViewToggle("Rulers", v => v.ShowRulers, v => v with { ShowRulers = !v.ShowRulers }, Key.R, ctrl),
            Sub("Show",
                ViewToggle("Grid", v => v.ShowGrid, v => v with { ShowGrid = !v.ShowGrid }, Key.OemQuotes, ctrl, "Show Grid"),
                ViewToggle("Show Layout Grid", v => v.ShowCanvasLayout, v => v with { ShowCanvasLayout = !v.ShowCanvasLayout }),
                ViewToggle("Guides", v => v.ShowGuides, v => v with { ShowGuides = !v.ShowGuides }, Key.OemSemicolon, ctrl, "Show Guides")),
            Item("Grid Settings…", () => _ = ShowGridSettings()),
            Item("Display Color…", () => _ = EditDisplayColor(), needsDocument: false, viewOnly: true),
            Line(),
            ViewToggle("Snap", v => v.Snap, v => v with { Snap = !v.Snap }, Key.OemSemicolon, ctrl | shift),
            Sub("Snap To",
                ViewToggle("Guides", v => v.SnapToGuides, v => v with { SnapToGuides = !v.SnapToGuides }, id: "Snap To Guides"),
                ViewToggle("Grid", v => v.SnapToGrid, v => v with { SnapToGrid = !v.SnapToGrid }, id: "Snap To Grid"),
                ViewToggle("Snap to Layout Grid", v => v.SnapToCanvasLayout, v => v with { SnapToCanvasLayout = !v.SnapToCanvasLayout }),
                ViewToggle("Layers", v => v.SnapToLayers, v => v with { SnapToLayers = !v.SnapToLayers }, id: "Snap To Layers"),
                ViewToggle("Document Bounds", v => v.SnapToDocumentBounds, v => v with { SnapToDocumentBounds = !v.SnapToDocumentBounds }, id: "Snap To Document Bounds")),
            Line(),
            ViewToggle("Lock Guides", v => v.LockGuides, v => v with { LockGuides = !v.LockGuides }, Key.OemSemicolon, ctrl | alt),
            Item("Clear Guides", () => session!.ClearGuides(), enabled: () => session!.CanClearGuides, unavailableReason: "This document has no guides to clear."));
        // '+' is Shift and '=' on most keyboards, so Zoom In answers with Shift held too.
        commands.Add(new Shortcut("Zoom In (with Shift)", "Zoom In", "Menus", new KeyGesture(Key.OemPlus, ctrl | shift), canvas.ZoomIn, () => HasDocument, hidden: true, viewOnly: true));
        commands.Add(new Shortcut("Zoom In (keypad)", "Zoom In", "Menus", new KeyGesture(Key.Add, ctrl), canvas.ZoomIn, () => HasDocument, hidden: true, viewOnly: true));
        commands.Add(new Shortcut("Zoom Out (keypad)", "Zoom Out", "Menus", new KeyGesture(Key.Subtract, ctrl), canvas.ZoomOut, () => HasDocument, hidden: true, viewOnly: true));

        // A package manager owns updates for a .deb or .rpm, so there is nothing to switch on there.
        var autoUpdates = new MenuItem
        {
            Header = Locale.T("Check for Updates Automatically"),
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = settings.CheckForUpdates,
            IsEnabled = UpdateCheck.Channel == UpdateChannel.GitHub
        };
        autoUpdates.Click += (_, _) =>
        {
            settings.CheckForUpdates = !settings.CheckForUpdates;
            autoUpdates.IsChecked = settings.CheckForUpdates;
            settings.Save();
        };

        // The MCP server, through which an AI agent drives the editor. Off until switched on, and remembered.
        var aiControl = new MenuItem { Header = Locale.T("Allow AI Control"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = settings.AllowAiControl };
        aiControl.Click += async (_, _) => { await SetAiControl(!AiControl); aiControl.IsChecked = settings.AllowAiControl; };

        MenuItem PanelToggle(string title)
        {
            var item = Item(title, () => { dock.SetVisible(dock.Section(title), !dock.Section(title).State.Visible); if (title == "Properties") RebuildOptions(); },
                needsDocument: false, enabled: () => !editingFilterProperties, viewOnly: true);
            item.ToggleType = MenuItemToggleType.CheckBox;
            panelToggles.Add((item, title));
            return item;
        }
        scriptsMenu = Top("_Scripts"); pluginsMenu = Top("_Plugins");
        if (Settings.Persist) PopulateAutomationMenus(); else ReloadAutomation();
        tabbedPanelItem = Item("Group panels in tabs", () =>
        {
            dock.SetTabbed(!dock.Tabbed);
            settings.TabbedPanels = dock.Tabbed; settings.Save();
        }, needsDocument: false, enabled: () => !editingFilterProperties, viewOnly: true);
        tabbedPanelItem.ToggleType = MenuItemToggleType.CheckBox;
        Top("_Window", PanelToggle("Layers"), PanelToggle("Document Info"), PanelToggle("Resources"), PanelToggle("Properties"), PanelToggle("Navigator"), PanelToggle("Channels"), PanelToggle("History"), Line(), tabbedPanelItem,
            Sub("Workspace layout", Enum.GetValues<EditorLayoutPreset>().Select(layout =>
                (object)Item(EditorSetup.LayoutLabel(layout), () => ApplyEditorArrangement(layout, ReadEditorSetup().AiPanel, firstArrangement: true),
                    needsDocument: false, enabled: () => !editingFilterProperties, viewOnly: true)).ToArray()),
            Item("Workspaces…", () => _ = new WorkspacesWindow(settings, CaptureWorkspace, ApplyWorkspace).ShowDialog(this), needsDocument: false, viewOnly: true));

        Top("_Help", Item("Keyboard Shortcuts…", () => _ = ShowShortcuts(), Key.F1, needsDocument: false),
            Item("Check for Updates…", () => _ = CheckForUpdatesNow(), needsDocument: false),
            autoUpdates,
            Line(),
            aiControl,
            Line(),
            Item("About Composa", () => _ = Prompts.Alert(this, "About Composa",
            $"Composa {AppInfo.Version}\n\nA layer-based image editor for compositing and retouching, built with .NET, Avalonia and Skia. " +
            "It is a from-scratch implementation of the open-source macOS app Compositor by Robbie Tilton (MIT license)."), needsDocument: false));
        BuildToolKeys();
        ApplyShortcutOverrides();
        return menu;
    }

    // The keys of tools that come in groups, named once for the table and for the groups the tool rail opens. Each is also the
    // id a rebound key is saved under, so the spelling must not change.
    private const string MarqueeKey = "Marquee tool (again switches Rectangle and Ellipse)", LassoKey = "Lasso tool (again switches Freehand and Polygonal)",
        MagicKey = "Magic tool", BrushKey = "Brush tool", EraserKey = "Eraser", SmearKey = "Smear tool (again switches its mode)", ShapeKey = "Shape tool (again switches the shape)";

    /// <summary>The keys that pick tools and act on the canvas, kept as a table so the shortcuts window can rebind them.</summary>
    private void BuildToolKeys()
    {
        void Key(string title, Avalonia.Input.Key key, Action run, KeyModifiers modifiers = KeyModifiers.None, bool hidden = false, string? label = null) =>
            toolKeys.Add(new Shortcut(title, label ?? title, "Tools and Canvas", new KeyGesture(key, modifiers), run, hidden: hidden));
        Key("Move tool", Avalonia.Input.Key.V, () => SelectTool(Tool.Move));
        Key("Pen tool", Avalonia.Input.Key.P, () => SelectTool(Tool.Pen));
        Key(MarqueeKey, Avalonia.Input.Key.M, () => SelectTool(Tool.Marquee), label: "Marquee tool");
        Key(LassoKey, Avalonia.Input.Key.L, () => SelectTool(Tool.Lasso), label: "Lasso group");
        Key(MagicKey, Avalonia.Input.Key.W, () => SelectTool(selectionTool ?? Tool.Wand));
        Key("Selection Brush", Avalonia.Input.Key.Q, () => SelectTool(Tool.SelectionBrush));
        Key("Crop tool", Avalonia.Input.Key.C, () => SelectTool(Tool.Crop));
        Key(BrushKey, Avalonia.Input.Key.B, () => SelectTool(Tool.Brush));
        Key(EraserKey, Avalonia.Input.Key.E, () => SelectTool(Tool.Eraser));
        Key("Spot Healing Brush", Avalonia.Input.Key.J, () => SelectTool(Tool.SpotHealing));
        Key("Clone Stamp", Avalonia.Input.Key.S, () => SelectTool(stampGroupTool == Tool.CloneStamp ? StampPaintingTool : stampGroupTool));
        Key(SmearKey, Avalonia.Input.Key.R, () => SelectTool(Tool.Smear), label: "Smear tool");
        Key("Gradient tool", Avalonia.Input.Key.G, () => SelectTool(gradientShowsBucket ? Tool.Bucket : Tool.Gradient));
        Key(ShapeKey, Avalonia.Input.Key.U, () => SelectTool(Tool.Shape), label: "Shape tool");
        Key("Next shape", Avalonia.Input.Key.U, () => { session!.CycleShape(); SelectTool(Tool.Shape); }, KeyModifiers.Shift);
        Key("Type tool", Avalonia.Input.Key.T, () => SelectTool(Tool.Text));
        Key("Eyedropper tool", Avalonia.Input.Key.I, () => SelectTool(Tool.Eyedropper));
        Key("Hand tool", Avalonia.Input.Key.H, () => SelectTool(Tool.Hand));
        Key("Zoom tool", Avalonia.Input.Key.Z, () => SelectTool(Tool.Zoom));
        Key("Cycle tool mode", Avalonia.Input.Key.Tab, () => { session!.CycleToolMode(); SelectTool(session.Tool); });
        Key("Swap foreground and background", Avalonia.Input.Key.X, () => { session!.SwapColors(); UpdateColors(); });
        Key("Reset colors to black and white", Avalonia.Input.Key.D, () => { session!.ResetColors(); UpdateColors(); });
        Key("Delete selection, layer or effect", Avalonia.Input.Key.Back, DeletePressed);
        Key("Toggle painting on the mask", Avalonia.Input.Key.OemBackslash, ToggleMaskEditing);
        Key("Toggle painting on the mask (pipe)", Avalonia.Input.Key.OemPipe, ToggleMaskEditing, hidden: true);
    }

    private void ToggleMaskEditing()
    {
        if (session?.ActiveLayer?.Mask == null) return;
        session.EditingMask = !session.EditingMask;
        session.NotifyLayersChanged();
    }

    /// <summary>Every shortcut the window lists, menus first.</summary>
    private IReadOnlyList<Shortcut> AllShortcuts => commands.Concat(toolKeys).ToList();

    /// <summary>Puts the keys saved in the settings on their commands.</summary>
    private void ApplyShortcutOverrides()
    {
        // The configurable export dialog still opens on JPEG. Keep its user-defined shortcut.
        if (settings.Shortcuts.Remove("Export JPEG", out var previous)) settings.Shortcuts.TryAdd("Export", previous);
        var all = AllShortcuts;
        var alternates = all.Where(s => s.Hidden && s.Gesture != null).Select(s => s.Gesture!).ToHashSet();
        foreach (var shortcut in all)
        {
            if (shortcut.Hidden || !settings.Shortcuts.TryGetValue(shortcut.Id, out var stored)) continue;
            KeyGesture? gesture = null;
            if (!string.IsNullOrEmpty(stored))
            {
                try { gesture = KeyGesture.Parse(stored); }
                catch (Exception) { continue; } // A damaged entry keeps the default.
                // Old profiles could bind a hidden alternate. Never display a key that
                // will invoke a different action, or steal a deliberately remapped default.
                if (alternates.Contains(gesture) || ShortcutsDialog.IsReserved(gesture))
                    gesture = shortcut.Default is { } fallback && !settings.Shortcuts.Values.Contains(fallback.ToString())
                        ? fallback : null;
            }
            shortcut.Gesture = gesture;
            if (shortcut.Item != null) shortcut.Item.InputGesture = gesture;
        }
        RefreshToolTips();
    }

    private Shortcut? RailShortcut(Tool tool)
    {
        var id = tool switch
        {
            Tool.Move => "Move tool", Tool.Crop => "Crop tool", Tool.Brush => BrushKey,
            Tool.Eraser => EraserKey, Tool.Eyedropper => "Eyedropper tool", Tool.Pen => "Pen tool",
            Tool.Hand => "Hand tool", Tool.Zoom => "Zoom tool", _ => null
        };
        return toolKeys.FirstOrDefault(k => k.Id == id);
    }

    private void RefreshToolTips()
    {
        foreach (var (tool, _, tip) in ToolList)
        {
            if (!toolButtons.TryGetValue(tool, out var button)) continue;
            if (button.HasGroup) { button.Refresh(); continue; }
            var caption = Locale.T(tip);
            if (RailShortcut(tool) is { } shortcut)
            {
                var key = shortcut.Gesture == null ? "" : $" ({Shortcut.Label(shortcut.Gesture)})";
                caption = caption.Replace($" ({Shortcut.Label(shortcut.Default)})", key, StringComparison.Ordinal);
            }
            Controls.ToolButton.SetPassiveTip(button, caption);
        }
    }

    private async Task ShowShortcuts()
    {
        if (await ShortcutsDialog.Edit(this, AllShortcuts) is not { } chosen) return;
        var inactive = settings.Shortcuts.Where(pair => !AllShortcuts.Any(shortcut => shortcut.Id == pair.Key)).ToArray();
        settings.Shortcuts.Clear();
        foreach (var (id, gesture) in inactive) settings.Shortcuts[id] = gesture;
        foreach (var shortcut in AllShortcuts)
        {
            if (!chosen.TryGetValue(shortcut.Id, out var gesture)) continue;
            shortcut.Gesture = gesture;
            if (shortcut.Item != null) shortcut.Item.InputGesture = gesture;
            if (!Equals(gesture, shortcut.Default)) settings.Shortcuts[shortcut.Id] = gesture?.ToString() ?? "";
        }
        RefreshToolTips();
        settings.Save();
    }

    private async Task RefreshRecentPaths()
    {
        if (checkingRecentPaths) return;
        checkingRecentPaths = true;
        try
        {
            while (true)
            {
                var requested = settings.RecentFiles.ToArray();
                // A recent project can be on a disconnected network share. Keep filesystem waits off the UI thread.
                var available = await Task.Run(() => requested.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray());
                if (!settings.RecentFiles.SequenceEqual(requested)) continue;
                if (!availableRecentPaths.SequenceEqual(available))
                {
                    availableRecentPaths = available;
                    RecentPathsChanged?.Invoke();
                }
                return;
            }
        }
        finally { checkingRecentPaths = false; }
    }

    private bool CanNavigateHistory(bool redo)
    {
        if (VisibleMockup is { } mock) return redo ? mock.Draft.CanRedo : mock.Draft.CanUndo;
        if (session?.WarpEdit != null) return canvas.CanUndoWarp(redo);
        return redo ? session?.CanRedo == true : session?.CanUndo == true;
    }

    private string? DeleteCaption()
    {
        if (session == null) return null;
        if (session.SelectedEffect != null) return "Delete Effect";
        if (session.Selection != null && session.CanEditPixels) return "Clear Selection";
        if (session.IsEditingAlphaChannel || session.IsEditingComponent) return "Clear Channel";
        if (session.Selection != null || session.ActiveLayer == null) return null;
        if (session.IsEditingMask || session.IsEditingSmartFilterMask) return "Delete Mask";
        return session.Document.SelectedLayerIds.Count > 1 ? "Delete Selected Layers" : "Delete Layer";
    }

    private void RefreshMenuState(MenuItem? opened = null)
    {
        bool Includes(MenuItem? item) => item != null && (opened == null || opened.Items.Contains(item));
        if (aiObjectSelectionEntry != null) aiObjectSelectionEntry.IsVisible = !ToolbarAiMode;
        if (aiRelightEntry != null) aiRelightEntry.IsVisible = !ToolbarAiMode;
        foreach (var (item, command) in menuItems)
            if (Includes(item)) item.IsEnabled = command.Enabled?.Invoke() ?? true;
        foreach (var (item, isChecked) in viewToggles)
            if (Includes(item)) item.IsChecked = session != null && isChecked(session.View);
        if (Includes(tabbedPanelItem)) tabbedPanelItem!.IsChecked = dock.Tabbed;
        foreach (var (item, section) in panelToggles)
            if (Includes(item)) item.IsChecked = dock.Section(section).State.Visible;
        if (Includes(canvasOnlyItem)) canvasOnlyItem!.IsChecked = settings.CanvasOnly;
        if (session == null) return;
        if (Includes(undoItem)) undoItem!.Header = session.History.CanUndo ? Locale.T("Undo") + " " + Locale.T(session.History.UndoName ?? "") : Locale.T("Undo");
        if (Includes(redoItem)) redoItem!.Header = session.History.CanRedo ? Locale.T("Redo") + " " + Locale.T(session.History.RedoName ?? "") : Locale.T("Redo");
        if (session.WarpEdit != null)
        {
            if (Includes(undoItem)) undoItem!.Header = Locale.T("Undo Warp Change");
            if (Includes(redoItem)) redoItem!.Header = Locale.T("Redo Warp Change");
        }
        if (Includes(clearItem)) clearItem!.Header = Locale.T(DeleteCaption() ?? "Clear");
        if (Includes(mergeItem)) mergeItem!.Header = Locale.T(session.MergeTitle);
        if (Includes(clipItem)) clipItem!.Header = session.ActiveLayer?.Clipped == true ? Locale.T("Release Clipping Mask") : Locale.T("Create Clipping Mask");
    }

    private void Execute(Shortcut command)
    {
        if (Content is Control { IsEnabled: false }) return;
        if (IsDragging) return;
        if (command.Enabled?.Invoke() == false)
        {
            if (command.UnavailableReason != null) ShowNote(command.UnavailableReason);
            return;
        }
        if (finishFilterWorkspace != null && !command.ViewOnly) return;
        if (session?.WarpEdit != null && command.Title is "Undo" or "Redo")
        {
            canvas.UndoWarpPoint(command.Title == "Redo");
            return;
        }
        if (VisibleSceneModel != null && !command.ViewOnly && command.Title != "Close Project")
        {
            ShowNote("Apply or cancel the 3D model draft first.");
            return;
        }
        if (VisibleHarmonize != null && !command.ViewOnly && command.Title != "Close Project")
        {
            ShowNote("Apply or cancel the shadow draft first.");
            return;
        }
        if (VisibleCamera != null && !command.ViewOnly && command.Title != "Close Project")
        {
            ShowNote("Apply or cancel the camera edit to edit the document.");
            return;
        }
        if (VisibleDepthEdit != null && !command.ViewOnly && command.Title != "Close Project")
        {
            ShowNote("Apply or cancel the scene depth edit to edit the document.");
            return;
        }
        if (VisibleMockup is { } draft && !command.ViewOnly)
        {
            if (command.Title is "Undo" or "Redo")
            {
                draft.Draft.Undo(command.Title == "Redo");
                SmartMockupChanged(null, false);
            }
            else ShowNote("Apply or cancel the Smart Mockup draft to edit the document.");
            return;
        }
        problem = note = null;
        try { if (!command.ViewOnly) { session?.CommitChannelControlEdit(); if (session != null && !CommitWarp(session)) return; } command.Run(); }
        catch (Exception error) { _ = Prompts.Alert(this, command.Title, error.Message); }
        UpdateStatus();
    }

    /// <summary>Runs a slow edit with the wait cursor showing.</summary>
    private void Busy(Action action)
    {
        var previous = Cursor;
        Cursor = new Cursor(StandardCursorType.Wait);
        try { action(); }
        finally { Cursor = previous; }
    }

    private async Task<T> Busy<T>(Func<Task<T>> action)
    {
        var previous = Cursor;
        Cursor = new Cursor(StandardCursorType.Wait);
        try { return await action(); }
        finally { Cursor = previous; }
    }

    private void OnSessionLayersChanged()
    {
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var part = started;
        void Stage(string name)
        {
            Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Main window layer update " + name, part);
            part = System.Diagnostics.Stopwatch.GetTimestamp();
        }
#endif
        var change = session?.LayerChange ?? LayerChangeKind.General;
        var contentOnly = change is LayerChangeKind.Stroke or LayerChangeKind.Opacity;
        if (!contentOnly) RefreshLibraryActions();
        if (change == LayerChangeKind.General) RefreshCanvasLayoutView();
#if CANVAS_PERFORMANCE
        Stage("library and layout");
#endif
        if (!contentOnly || change == LayerChangeKind.Stroke &&
            (editorInToolbar || DockEditorVisible || ShowSelectionPanel || session?.AiVariantGroup != null)) RefreshAiUi();
#if CANVAS_PERFORMANCE
        Stage("AI state");
#endif
        if (!contentOnly) UpdateColors();
#if CANVAS_PERFORMANCE
        Stage("color swatches");
#endif
#if CANVAS_PERFORMANCE
        var optionsStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        // The rows and inspector both update during this notification. Avalonia can
        // arrange their final state in one pass before drawing the next frame.
        var refreshToolbar = change != LayerChangeKind.Stroke || session?.Tool is not (Tool.Brush or Tool.Eraser);
        var rebuilt = UpdateLayerOptions(refreshToolbar);
#if CANVAS_PERFORMANCE
        Composa.Rendering.CanvasPerformanceTrace.StageCompleted(rebuilt ? "Options rebuild" : "Options refresh", optionsStarted);
        Stage("options");
        Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Main window layer update", started);
#endif
    }

    // ---- Keyboard -----------------------------------------------------------------------------------------------

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // Popup keys belong to the menu or its controls, including Escape while typing on the canvas.
        if (editorContextFlyout?.IsOpen == true || layers.IsRowContextOpen) return;
        if (Content is Control { IsEnabled: false })
        { if (e.Key == Key.Escape) automationCancellation?.Cancel(); e.Handled = true; return; }
        if (e.Key == Key.Escape && cancelDockDrag is { } cancel)
        { cancel(); e.Handled = true; return; }
        var focused = FocusManager?.GetFocusedElement();
        if (expandedOptions != null && finishColor == null && e.Key == Key.Escape &&
            focused is not TextBox and not ComboBox { IsDropDownOpen: true })
        { CloseExtraOptions(); canvas.Focus(); e.Handled = true; return; }
        if (finishFilterWorkspace != null)
        {
            if (focused is TextBox or ComboBox) return;
            if (ActiveLiquify?.HandleStrokeHistory(e) == true) return;
            if (commands.FirstOrDefault(c => c.ViewOnly && c.Title is "Fit Canvas" or "Actual Pixels" or "Zoom In" or "Zoom Out" &&
                    c.Matches(e)) is { } zoom)
            {
                Execute(zoom);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && focused is Controls.HueBandEditor band && band.CancelDrag())
            { e.Handled = true; return; }
            var finish = finishPropertiesSubEditor ?? finishFilterWorkspace;
            if (e.Key == Key.Escape) { finish(false); e.Handled = true; return; }
            if (focused == canvas && e.Key == Key.Enter) { finish(true); e.Handled = true; return; }
            if (focused == canvas && e.Key == Key.Space) canvas.HandleKeyDown(e);
            return;
        }
        if (OpenEditorContextFromKeyboard(e, focused)) { e.Handled = true; return; }
        if (focused is Button { Tag: Controls.DockSection } && e.KeyModifiers == KeyModifiers.None
            && e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Enter or Key.Space)
            return;
        if (libraryPanel.HandleLibraryKey(focused, e)) return;
        if (libraryPanel.HasResourceInput(focused) && layerCommands.Any(command => command.Matches(e)))
        { e.Handled = true; return; }
        if (openFontPicker?.IsDropDownOpen == true) return;
        if (SwallowAlt(e)) return;
        if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control && AiEditorOwnsPaste(focused))
        {
            e.Handled = true;
            _ = PasteAiReferenceOrText(focused as TextBox);
            return;
        }
        if (focused is AiPromptField prompt && prompt.HandleSuggestionKey(e)) { e.Handled = true; return; }
        if (focused is TextBox)
        {
            // Text fields keep their own editing keys; Enter or Escape hands the keyboard back to the canvas.
            if (e.Key is Key.Enter or Key.Escape && session != null) Avalonia.Threading.Dispatcher.UIThread.Post(() => canvas.Focus());
            return;
        }
        if (e.Key == Key.Escape && focused == canvas && !canvas.IsDragging && optionsPresentation.DetailLayer != null && session is { IsInteracting: false } owner)
        {
            ReturnToLayer(owner);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && layoutProposal != null)
        {
            FinishLayoutProposal(false);
            e.Handled = true;
            return;
        }
        if (focused is Control control && control.FindAncestorOfType<MenuItem>() != null) return;
        // A focused slider keeps the keys that step or jump its value; letters still reach the tool shortcuts.
        if (focused is Controls.SliderField or Slider or ComboBox or Controls.LightDirectionPad &&
            e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End) return;
        if (focused is Button && e.Key == Key.Space) return;
        if (focused != null && focused != canvas && e.Key == Key.Tab) return;
        if (navigator.OwnsPanKeys(focused) && e.Key is Key.Up or Key.Down or Key.Left or Key.Right) return;

        // Searching does not finish a canvas text edit or a retained transform.
        var viewCommand = commands.FirstOrDefault(c => c.ViewOnly && c.Matches(e));
        if (viewCommand != null) { Execute(viewCommand); e.Handled = true; return; }

        // Canvas text owns printable keys, including letters bound to tools. Only the
        // registered save gesture may pass through its Ctrl/Alt shortcut guard.
        if (session?.IsEditingText == true && e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            commands.FirstOrDefault(c => c.Id == "Save" && c.Matches(e)) is { } save)
        {
            Execute(save);
            e.Handled = true;
            return;
        }

        if (canvas.HandleKeyDown(e)) { e.Handled = true; return; }
        // While text is being typed, letters are text, not tool keys or shortcuts; the key stays unhandled so the
        // platform still delivers the character.
        if (session?.IsEditingText == true) return;
        if (canvas.IsDragging) { e.Handled = true; return; }

        var gesture = commands.FirstOrDefault(c => c.Matches(e));
        if (gesture != null) { Execute(gesture); e.Handled = true; return; }

        if (session == null) return;
        // Tool letters also work with Shift held (Shift+U has its own meaning, so an exact match wins).
        var tool = toolKeys.FirstOrDefault(c => c.Matches(e))
            ?? (e.KeyModifiers == KeyModifiers.Shift && e.Key is >= Key.A and <= Key.Z
                ? toolKeys.FirstOrDefault(c => c.Run != DeletePressed && c.Gesture is { KeyModifiers: KeyModifiers.None } g && g.Key == e.Key) : null);
        if (tool == null) return;
        e.Handled = true;
        if (VisibleMockup != null || VisibleDepthEdit != null || VisibleCamera != null ||
            VisibleHarmonize != null || VisibleSceneModel != null)
        {
            Execute(tool); // Show the same draft-specific notice as the menu.
            return;
        }
        problem = note = null;
        tool.Run();
        UpdateStatus();
    }

    /// <summary>
    /// Alt is a tool modifier here (subtract from selection, clone source, pick color). Left alone, a bare Alt press
    /// would hand keyboard focus to the menu bar and tool shortcuts would stop working after every Alt-click.
    /// </summary>
    private bool SwallowAlt(KeyEventArgs e)
    {
        if (session == null || e.Key is not (Key.LeftAlt or Key.RightAlt)) return false;
        e.Handled = true;
        if (e.RoutedEvent == KeyDownEvent && session.Tool == Tool.Pen && FocusManager?.GetFocusedElement() is not TextBox) canvas.HandleKeyDown(e);
        canvas.InvalidateCanvas();
        return true;
    }

    private void DeletePressed()
    {
        if (session == null) return;
        if (session.SelectedEffect != null) { session.RemoveSelectedEffect(); return; }
        if (session.Selection != null && session.CanEditPixels) session.ClearSelection();
        else if (session.IsEditingAlphaChannel || session.IsEditingComponent) session.Fill(SKColors.Black, "Clear Channel");
        else if (session.Selection == null) layers.DeleteLayerOrMask();
    }

    // ---- Files --------------------------------------------------------------------------------------------------

    private static readonly FilePickerFileType ProjectType = new("Composa project") { Patterns = ["*" + ProjectFile.Extension] };
    private static readonly FilePickerFileType PhotoshopType = new("Photoshop document") { Patterns = ["*.psd"] };
    private static readonly string[] ImageExtensions = [.. ImageFiles.ImportExtensions, .. RawImporter.Extensions, ".pdf"];
    private static readonly FilePickerFileType ImageType = new("Images") { Patterns = ImageExtensions.Select(e => "*" + e).ToArray() };
    private static readonly FilePickerFileType RawType = new("Camera RAW") { Patterns = RawImporter.Extensions.Select(e => "*" + e).ToArray() };
    private static readonly FilePickerFileType AnyOpenable = new("Projects and images") { Patterns = ImageExtensions.Select(e => "*" + e).Append("*" + ProjectFile.Extension).ToArray() };

    private async Task NewCanvas()
    {
        var result = await CanvasDialogs.NewCanvas(this, session?.Background ?? SKColors.White, await ClipboardImageSize(), settings);
        if (result == null) return;
        AddSession(result.CreateSession());
    }

    private async Task Open()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Locale.T("Open"), AllowMultiple = true, FileTypeFilter = [AnyOpenable, ProjectType, ImageType, RawType] });
        await OpenPaths(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    /// <summary>Opens projects in tabs and images as new documents.</summary>
    public async Task OpenPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                if (IsSceneModelPath(path)) await PlaceSceneModelPath(path);
                else await OpenPath(path);
            }
            catch (Exception error) { _ = Prompts.Alert(this, "Couldn't open " + Path.GetFileName(path), error.Message); }
        }
    }

    /// <summary>
    /// Opens one file: a project in a tab, an image as a new document, or the tab it is already open in. Null means the
    /// person declined a dialog on the way; anything wrong with the file is thrown, so the caller decides who hears it.
    /// </summary>
    private static readonly StringComparer FileNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, Task<EditorSession?>> opening = new(FileNames);
    private readonly HashSet<string> fileOperations = new(FileNames);
    private readonly CancellationTokenSource projectOpeningCancellation = new();
    private EditorSession? DocumentAt(string path) => sessions.FirstOrDefault(s => s.FilePath != null && FileNames.Equals(Path.GetFullPath(s.FilePath), path));

    private readonly SemaphoreSlim photoshopTransfers = new(1);

    internal async Task OpenPhotoshopTransfer(string path)
    {
        await photoshopTransfers.WaitAsync();
        try
        {
            if (!PsdImport.IsPsd(path)) throw new InvalidDataException("The Photoshop exchange copy must be a PSD or PSB.");
            await OpenPath(path, photoshopTransfer: true);
        }
        catch (Exception error) { await Prompts.Alert(this, "Couldn't open " + Path.GetFileName(path), error.Message); }
        finally { photoshopTransfers.Release(); }
    }

    public Task<EditorSession?> OpenPath(string path) => OpenPath(path, photoshopTransfer: false);

    private async Task<EditorSession?> OpenPath(string path, bool photoshopTransfer)
    {
        if (projectOpeningCancellation.IsCancellationRequested) return null;
        path = Path.GetFullPath(path);
        if (DocumentAt(path) is { } open) { SetSession(open); return open; }
        if (opening.TryGetValue(path, out var pending)) return await pending;
        if (!fileOperations.Add(path))
        {
            ShowProblem("This file is being written. Open it after the write finishes.");
            return null;
        }
        try
        {
            ShowNote("Opening " + Path.GetFileName(path) + "…");
            var load = LoadDocument(path, photoshopTransfer);
            opening[path] = load;
            var result = await load;
            if (result != null && !projectOpeningCancellation.IsCancellationRequested) ShowNote("Opened " + Path.GetFileName(path));
            return result;
        }
        finally
        {
            opening.Remove(path);
            fileOperations.Remove(path);
            if (!projectOpeningCancellation.IsCancellationRequested && opening.Count == 0 && note == "Opening " + Path.GetFileName(path) + "…") { note = null; UpdateStatus(); }
        }
    }

    private async Task<EditorSession?> LoadDocument(string path, bool photoshopTransfer)
    {
        EditorSession opened;
        if (PdfImporter.IsPdf(path)) return await OpenPdf(path);

        if (PsdImport.IsPsd(path))
        {
            var nativePsd = !photoshopTransfer && Path.GetExtension(path).Equals(PsdExport.Extension, StringComparison.OrdinalIgnoreCase);
            using var stable = nativePsd ? File.OpenRead(path) : null;
            var originalHash = stable == null ? null : await Task.Run(() => HashFile(stable));
            // Photoshop files with conversions open as unsaved documents after conversion review.
            if (await ImportPhotoshop(path, DocumentLimits.DocumentPixelBudget) is not { } import) return null;
            if (projectOpeningCancellation.IsCancellationRequested) { import.Discard(); return null; }
            opened = EditorSession.OpenPhotoshop(import, Path.GetFileNameWithoutExtension(path));
            if (import.Conversions.Count == 0 && originalHash != null &&
                originalHash == await Task.Run(() => ReadFileHash(path)))
            {
                opened.MarkSaved(path);
                fileVersions[opened] = (path, originalHash);
            }
            AddSession(opened);
            // The exchange copy is temporary. Save the resulting document to a user-chosen location.
            if (photoshopTransfer) return opened;
        }
        else if (Path.GetExtension(path).Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase))
        {
            if (await LoadPreparedProject(path) is not { } prepared) return null;
            opened = new EditorSession(prepared.Document);
            fileVersions[opened] = (path, prepared.Hash);
#if CANVAS_PERFORMANCE
            var publicationStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            opened.MarkSaved(path);
            AddSession(opened);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("CMPS UI publication", publicationStarted);
#endif
        }
        else if (SvgImporter.IsSvg(path))
        {
            var (contents, fallback) = await Busy(() => Task.Run(() => ReadSvgObject(path, DocumentLimits.DocumentPixelBudget)));
            var name = Path.GetFileNameWithoutExtension(path);
            var document = new Document(contents.Width, contents.Height);
            try
            {
                var source = SmartObjectSource.Create(contents);
                var layer = Layer.Raster(name, source.Preview);
                layer.SmartObject = source;
                document.Layers.Add(layer);
                document.SetActive(layer.Id);
            }
            catch { DiscardPdfPage(contents); throw; }
            AddSession(opened = new EditorSession(document) { SuggestedName = name });
            if (fallback) await Prompts.Alert(this, "Import SVG", "This SVG uses features that cannot be converted into editable shapes. Its appearance was placed as a smart object.");
        }
        else
        {
            var pixels = RawImporter.IsRaw(path) ? await DevelopRaw(path)
                : await Task.Run(() => ImageFiles.Load(path, preserveProfile: true));
            if (pixels == null) return null;
            var resolution = await Task.Run(() => ImageResolution.Read(path));
            var document = new Document(pixels.Width, pixels.Height) { Resolution = resolution, Depth = Pixels.DepthOf(pixels), Profile = Pixels.ProfileOf(pixels) };
            var layer = Layer.Raster(Path.GetFileNameWithoutExtension(path), pixels);
            document.Layers.Add(layer);
            document.SetActive(layer.Id);
            AddSession(opened = new EditorSession(document) { SuggestedName = Path.GetFileNameWithoutExtension(path) });
        }
        if (Settings.Persist) _ = RecentPreviews.Remember(path, opened.Document.Clone());

        settings.AddRecent(Path.GetFullPath(path));
        _ = RefreshRecentPaths();
        return opened;
    }

    private async Task<(Document Document, string Hash)?> LoadPreparedProject(string path)
    {
        var cancellation = projectOpeningCancellation.Token;
        (Document Document, string Hash)? loaded = null;
        try
        {
            loaded = await Task.Run(async () =>
            {
                using var stream = File.OpenRead(path);
                // Positional reads share the original file handle without moving the
                // ZIP reader's cursor or resolving the path again during a replacement.
                var handle = stream.SafeFileHandle;
                // Only overlap reads when FileShare.Read excludes in-place writes.
                var revision = OperatingSystem.IsWindows() && stream.Length >= 1024 * 1024
                    ? Task.Run(() => HashAtOffsets(handle, cancellation), cancellation)
                    : Task.FromResult(HashFile(stream));
                stream.Position = 0;
                Document document;
                try { document = ProjectFile.Read(stream); }
                catch { await revision; throw; }
                try
                {
                    var hash = await revision;
#if CANVAS_PERFORMANCE
                    var preparationStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    LayerEffectsRenderer.PrepareForOpen(document, cancellation);
#if CANVAS_PERFORMANCE
                    CanvasPerformanceTrace.StageCompleted("CMPS effect preparation", preparationStarted);
#endif
                    return (document, hash);
                }
                catch { new EditorSession(document).ReleaseClosedResources([]); throw; }
            }, cancellation);
            // The window may have closed after preparation finished but before this continuation.
            cancellation.ThrowIfCancellationRequested();
            return loaded;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (loaded is { } cancelled) new EditorSession(cancelled.Document).ReleaseClosedResources([]);
            return null;
        }
    }

    private void CancelProjectOpening()
    {
        if (projectOpeningCancellation.IsCancellationRequested) return;
        projectOpeningCancellation.Cancel();
        _ = DisposeAfterOpening(opening.Values.ToArray());

        async Task DisposeAfterOpening(Task<EditorSession?>[] pending)
        {
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch { /* Opening callers retain their normal error handling. */ }
            finally { projectOpeningCancellation.Dispose(); }
        }
    }

    private static (Document Contents, bool Fallback) ReadSvgObject(string path, long budget)
    {
        var document = SvgImporter.LoadSmartObject(path, out var fallback, budget);
        return (document, fallback);
    }

    private async Task PlaceImages()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Locale.T("Place Images as Layers"), AllowMultiple = true, FileTypeFilter = [ImageType] });
        await PlacePaths(files.Select(f => f.TryGetLocalPath()).OfType<string>(), null);
    }

    /// <summary>Adds images and Photoshop files as layers, then opens GLB files in the model placement workspace.</summary>
    public async Task PlacePaths(IEnumerable<string> paths, SKPoint? at)
    {
        if (session is not { } target) return;
        var placedRaster = false;
        foreach (var path in paths.OrderBy(IsSceneModelPath))
        {
            if (session != target) return;
            try
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (IsSceneModelPath(path))
                {
                    await PlaceSceneModelPath(path);
                    continue;
                }
                if (PdfImporter.IsPdf(path))
                {
                    if (!await PlacePdf(path, target, at)) continue;
                }
                else if (PsdImport.IsPsd(path))
                {
                    // Into an existing document, a Photoshop file's layers arrive inside a folder named after it.
                    // The file's layers join what the document already holds, so they get what is left of its budget.
                    if (await ImportPhotoshop(path, DocumentLimits.DocumentPixelBudget - session.Document.RasterPixels()) is not { } import) continue;
                    if (target != session) { import.Discard(); continue; }
                    session.PlacePhotoshop(import, name, at);
                }
                else if (RawImporter.IsRaw(path))
                {
                    if (await DevelopRaw(path) is not { } developed) continue;
                    if (target != session) { developed.Dispose(); continue; }
                    session.AddImageLayer(name, developed, at);
                }
                else if (SvgImporter.IsSvg(path))
                {
                    var budget = DocumentLimits.DocumentPixelBudget - target.Document.RasterPixels();
                    var revision = target.Revision;
                    var (contents, fallback) = await Busy(() => Task.Run(() => ReadSvgObject(path, budget)));
                    if (target != session || target.Revision != revision) { DiscardPdfPage(contents); continue; }
                    try { target.PlaceSmartObject(contents, name, center: at, enlargeToFit: !fallback); }
                    catch { DiscardPdfPage(contents); throw; }
                    if (fallback) await Prompts.Alert(this, "Import SVG", "This SVG uses features that cannot be converted into editable shapes. Its appearance was placed as a smart object.");
                }
                else
                {
                    var pixels = await Task.Run(() => ImageFiles.Load(path, preserveProfile: true));
                    if (session != target) { pixels.Dispose(); return; }
                    target.AddImageLayer(name, pixels, at);
                }
                placedRaster = true;
            }
            catch (Exception error) { _ = Prompts.Alert(this, "Import couldn't finish", error.Message); }
        }
        if (placedRaster && session == target && VisibleSceneModel == null) SelectTool(Tool.Move);
    }

    /// <summary>
    /// Decodes a camera RAW file off the UI thread, puts the develop sheet up and develops the full frame with what was
    /// chosen. Null means the import was cancelled.
    /// </summary>
    private async Task<SKBitmap?> DevelopRaw(string path)
    {
        var raw = await Busy(() => Task.Run(() => RawImporter.Decode(path)));
        if (await RawDevelopDialog.Show(this, Path.GetFileName(path), raw) is not { } settings) return null;
        return await Busy(() => Task.Run(() => raw.Develop(settings, depth: settings.OutputDepth)));
    }

    /// <summary>Reads a Photoshop file and, when anything has to be converted, asks before going on. Null means the user declined.</summary>
    private async Task<PsdImport?> ImportPhotoshop(string path, long pixelBudget)
    {
        var import = await Task.Run(() => PsdImport.Load(path, pixelBudget, preserveProfile: true));
        if (import.Conversions.Count == 0) return import;
        var merged = false;
        if (await PsdConversionDialog.Confirm(this, Path.GetFileName(path), import.Conversions, chooseMerged: value => merged = value))
        {
            if (!merged) return import;
            import.Discard();
            return await Task.Run(() => PsdImport.LoadAppearance(path, pixelBudget, preserveProfile: true));
        }
        import.Discard();
        return null;
    }

    private static List<string> DroppedPaths(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles()?.Any(file => file.TryGetLocalPath() != null) != true) return;
        e.DragEffects &= DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnTabDrop(object? sender, DragEventArgs e)
    {
        var paths = DroppedPaths(e);
        if (paths.Count == 0) return;
        e.DragEffects &= DragDropEffects.Copy;
        e.Handled = true;
        DropOnTabBar(e, paths);
    }

    private void DropOnTabBar(DragEventArgs e, List<string> paths)
    {
        // ScrollViewer may be the routed drop target even when a document tab
        // is under the cursor. Test the visible viewport and the tab rectangles.
        var viewport = new Avalonia.Rect(documentTabScroll.Bounds.Size);
        var tab = !paths.Any(IsProjectPath) && viewport.Contains(e.GetPosition(documentTabScroll))
            ? tabs.Children.OfType<Border>().FirstOrDefault(item =>
                new Avalonia.Rect(item.Bounds.Size).Contains(e.GetPosition(item))) : null;
        if (tab?.Tag is not EditorSession target) { _ = OpenPaths(paths); return; }
        if (!ReferenceEquals(session, target)) SetSession(target);
        if (ReferenceEquals(session, target)) _ = PlacePaths(paths, null);
    }

    private static bool IsProjectPath(string path) =>
        Path.GetExtension(path).Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase);

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled) return;
        var paths = DroppedPaths(e);
        if (paths.Count == 0) return;
        e.DragEffects &= DragDropEffects.Copy;
        e.Handled = true;
        if (documentTabBar.IsEffectivelyVisible && new Avalonia.Rect(documentTabBar.Bounds.Size)
                .Inflate(documentTabBar.Margin).Contains(e.GetPosition(documentTabBar)))
        {
            DropOnTabBar(e, paths);
            return;
        }
        var position = e.GetPosition(canvas);
        var inside = new Avalonia.Rect(canvas.Bounds.Size).Contains(position);
        if (session == null || paths.Any(IsProjectPath))
            _ = OpenPaths(paths);
        else
            _ = PlacePaths(paths, inside ? canvas.ToDocument(position) : null);
    }

    private async Task<bool> Save(EditorSession target, bool saveAs, bool photoshop = false, bool resumeTyping = false)
    {
        if (IsDragging) return false;
        target.CommitChannelControlEdit();
        if (!CommitWarp(target)) return false;
        if (!saveAs && embeddedTabs.ContainsKey(target))
        {
            try { return await SaveSmartObjectContents(target); }
            catch (Exception updateError) { await Prompts.Alert(this, "Couldn't update smart object", updateError.Message); return false; }
        }
        var path = target.FilePath;
        if (target.ActiveArtboard != null && path?.EndsWith(PsdExport.Extension, StringComparison.OrdinalIgnoreCase) == true)
            saveAs = true;

        if (saveAs || path == null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = photoshop ? Locale.T("Save as PSD") : Locale.T("Save Document"), SuggestedFileName = target.Title + (photoshop ? PsdExport.Extension : ProjectFile.Extension),
                DefaultExtension = (photoshop ? PsdExport.Extension : ProjectFile.Extension).TrimStart('.'),
                FileTypeChoices = target.ActiveArtboard != null ? [ProjectType] : photoshop ? [PhotoshopType] : [ProjectType, PhotoshopType]
            });
            path = file?.TryGetLocalPath();
            if (path == null) return false;
            if (!path.EndsWith(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase) && !path.EndsWith(PsdExport.Extension, StringComparison.OrdinalIgnoreCase))
                path += photoshop ? PsdExport.Extension : ProjectFile.Extension;
        }
        var copy = false;
        if (Path.GetExtension(path).Equals(PsdExport.Extension, StringComparison.OrdinalIgnoreCase))
        {
            var conversions = PsdExport.Conversions(target.Document);
            if (conversions.Count > 0 && !await PsdConversionDialog.Confirm(this, Path.GetFileName(path), conversions, exporting: true, saveCopy: () => copy = true)) return false;
        }
        if (await SaveTo(target, path, copy, resumeTyping) is not { } error) return true;
        if (!saveAs && error is ExternalFileChange)
        {
            if (!await Prompts.Confirm(this, "File changed on disk", "Save your edits under a different name to keep both versions.", "Save a copy…")) return false;
            return await Save(target, saveAs: true, photoshop, resumeTyping);
        }
        await Prompts.Alert(this, "Couldn't save", error.Message);
        return false;
    }

    private sealed class ExternalFileChange() : IOException("The file on disk changed. Use Save As and choose a different filename.");
    private readonly Dictionary<EditorSession, (string Path, string Hash)> fileVersions = [];

    private static string HashFile(Stream stream) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));

    private static string HashAtOffsets(Microsoft.Win32.SafeHandles.SafeFileHandle file, CancellationToken cancellation)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long offset = 0;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var count = RandomAccess.Read(file, buffer, offset);
                if (count == 0) return Convert.ToHexString(hash.GetHashAndReset());
                hash.AppendData(buffer, 0, count);
                offset += count;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static string? ReadFileHash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return HashFile(stream);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private bool IsPathBusy(string path, EditorSession? owner = null) =>
        fileOperations.Contains(path) || (DocumentAt(path) is { } open && open != owner);

    private static bool UsesLinkedSource(Document project, string path) =>
        SmartObjectSource.HasLinkedSource(project, source => FileNames.Equals(Path.GetFullPath(source), path));

    private async Task WaitForSave(EditorSession target)
    {
        while (saving.TryGetValue(target, out var entry))
        {
            await entry.Task;
            if (saving.TryGetValue(target, out var current) && current.Task == entry.Task) saving.Remove(target);
        }
    }

    /// <summary>Saves the current state after any preceding save and returns an error if writing fails.</summary>
    public async Task<Exception?> SaveTo(EditorSession target, string path)
    {
        var error = await SaveTo(target, path, copy: false);
        return error is ExternalFileChange ? new IOException(error.Message, error) : error;
    }
    private async Task<Exception?> SaveTo(EditorSession target, string path, bool copy, bool resumeTyping = false)
    {
        path = Path.GetFullPath(path);
        await WaitForSave(target);
        if (IsPathBusy(path, target))
            return new IOException("This file is open in another tab or in use. Choose a different filename.");

        if (copy && target.FilePath != null && FileNames.Equals(Path.GetFullPath(target.FilePath), path))
            return new IOException("Choose a different filename for the PSD copy.");
        fileOperations.Add(path);
        try { return await TrackSave(target, path, () => Write(target, path, copy, resumeTyping)); }
        finally { fileOperations.Remove(path); }
    }

    private async Task<Exception?> TrackSave(EditorSession target, string path, Func<Task<Exception?>> write)
    {
        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        saving[target] = (path, completion.Task);
        UpdateStatus();
        Exception? error;
        try { error = await write(); }
        catch (Exception failure) { error = failure; }
        if (saving.TryGetValue(target, out var current) && current.Task == completion.Task) saving.Remove(target);
        completion.SetResult(error);
        UpdateStatus();
        return error;
    }

    /// <summary>The saves still writing, by document. Close and quit wait for them, and the status bar names them.</summary>
    private readonly Dictionary<EditorSession, (string Path, Task<Exception?> Task)> saving = [];

    /// <summary>True while a save of the document is still being written.</summary>
    public bool IsSaving(EditorSession target) => saving.ContainsKey(target);

    /// <summary>
    /// Writes the document as it is now, off the UI thread, so the tools stay usable while a large project encodes.
    /// Committed bitmaps are immutable, so the snapshot can be read while editing goes on; only that snapshot counts as
    /// saved, and an edit made meanwhile leaves the document modified. The task never faults: close and quit await it.
    /// </summary>
    private async Task<Exception?> Write(EditorSession target, string path, bool copy, bool resumeTyping)
    {
        var extension = Path.GetExtension(path);
        if (!extension.Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase) && !extension.Equals(PsdExport.Extension, StringComparison.OrdinalIgnoreCase))
            return new IOException("Save a .cmps project or a .psd Photoshop document.");
        if (IsDragging) return new IOException("Finish dragging the canvas or controls before saving.");
        canvas.CommitGradientForSave(target);
        target.CommitChannelControlEdit();
        if (!CommitWarp(target)) return new InvalidOperationException("Couldn't apply Warp before saving.");
        var typing = resumeTyping && target == session ? target.TextEdit : null;
        var textId = target.TextEditLayer?.Id;
        target.FinishText();
        var photoshop = extension.Equals(PsdExport.Extension, StringComparison.OrdinalIgnoreCase);
        if (photoshop && target.ActiveArtboard != null)
            return new IOException("Export artboards to images or save the project as .cmps.");
        var snapshot = target.CaptureProject();
        var state = target.History.CurrentId;
        // Resume only the same live text. Escape now restores the saved checkpoint.
        if (typing != null && target.ActiveLayer is { Text: not null } text && text.Id == textId &&
            target.EditText(text) is { } resumed)
        {
            resumed.MoveTo(typing.Anchor, select: false);
            resumed.MoveTo(typing.Caret, select: true);
            canvas.Focus();
        }
        // Also protect Save As targets that another program changes during the encode.
        var known = fileVersions.TryGetValue(target, out var previous) && FileNames.Equals(previous.Path, path) ? previous.Hash : null;
        var trackRevision = !copy && !embeddedTabs.ContainsKey(target);
        string? written = null;
        try { await Task.Run(() =>
        {
            if (UsesLinkedSource(snapshot, path)) throw new IOException("This file is a linked source in the project. Choose a different filename.");
            var expected = known ?? ReadFileHash(path);
            void CheckDestination()
            {
                if (expected == ReadFileHash(path)) return;
                if (known != null) throw new ExternalFileChange();
                throw new IOException("The destination changed during the save. Choose a different filename.");
            }
            Action<Stream>? capture = trackRevision ? stream => written = HashFile(stream) : null;
            if (photoshop) PsdExport.Save(snapshot, path, CheckDestination, capture);
            else ProjectFile.Save(snapshot, path, CheckDestination, capture);
        }); }
        catch (Exception error) { return error; }
        if (trackRevision)
        {
            target.MarkSaved(path, state);
            fileVersions[target] = (path, written!);
        }
        if (Settings.Persist) _ = RecentPreviews.Remember(path,
            snapshot.Artboards.FirstOrDefault(board => board.Id == snapshot.ActiveArtboardId)?.Contents ??
            snapshot.Artboards.FirstOrDefault()?.Contents ?? snapshot);
        if (!target.IsModified) recovery?.Forget(target);
        settings.AddRecent(Path.GetFullPath(path));
        _ = RefreshRecentPaths();
        return null;
    }

    private async Task<string?> PickExportPath(FilePickerSaveOptions picker) =>
        (await StorageProvider.SaveFilePickerAsync(picker))?.TryGetLocalPath();

    internal async Task ExportImage(bool quickPng, Func<FilePickerSaveOptions, Task<string?>> choosePath)
    {
        if (session is not { } target || IsDragging) return;
        if (target.ActiveArtboard?.IsPasteboard == true)
        {
            ShowProblem(Locale.T("Select an artboard to export."));
            return;
        }
        // A pending text or gradient edit can replace and dispose its last bitmap. In that
        // case keep the editor occupied during encoding, without committing the edit.
        bool background = quickPng && !target.IsInteracting;
        var snapshot = target.Document.Clone();
        var name = target.Title;
        SKBitmap? flattened = null;
        try
        {
            RasterExportOptions options;
            if (quickPng)
                options = new(ExportFormat.Png, snapshot.Width, snapshot.Height, jpegQuality,
                    ExportBackground.Transparent, snapshot.ColorMode != CanvasColorMode.CMYK, KeepMetadata: false);
            else
            {
                if (!await ExportStep("Rendering export preview…", _ => { flattened = DocumentRenderer.Flatten(snapshot); })) return;
                if (await RasterExportDialog.Show(this, flattened!, snapshot, name, ExportFormat.Jpeg, jpegQuality) is not { } chosen) return;
                options = chosen;
            }
            var extension = options.Extension;
            var destination = await choosePath(new FilePickerSaveOptions
            {
                Title = Locale.T("Export Image"),
                SuggestedFileName = name + "." + extension,
                DefaultExtension = extension,
                FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant() + " image")
                    { Patterns = options.Format switch { ExportFormat.Jpeg => ["*.jpg", "*.jpeg"], ExportFormat.Tiff => ["*.tif", "*.tiff"], _ => ["*." + extension] } }]
            });
            if (destination == null) return;
            var path = Path.GetFullPath(destination);
            ValidateRasterExportPath(path, options.Format, extension);
            if (IsPathBusy(path)) throw new IOException("The export destination is open or in use. Choose a different filename.");
            if (UsesLinkedSource(target.CaptureProject(), path))
                throw new IOException("The export destination is a linked source in this project. Choose a different filename.");
            fileOperations.Add(path);
            try
            {
                if (options.Format is ExportFormat.Jpeg or ExportFormat.Webp) jpegQuality = options.Quality;
                void WriteImage(CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    flattened ??= DocumentRenderer.Flatten(snapshot);
                    token.ThrowIfCancellationRequested();
                    using var prepared = options.Prepare(flattened);
                    ImageFiles.Save(prepared ?? flattened, path, options.Format, options.Quality,
                        options.KeepMetadata ? snapshot.Resolution : null, token, options.OutputMode(snapshot.ColorMode));
                }
                var done = background
                    ? await WriteQuickPng(target, path, WriteImage)
                    : await ExportStep($"Exporting {Path.GetFileName(path)}…", WriteImage);
                if (done) ShowNote($"Exported {Path.GetFileName(path)}");
            }
            finally { fileOperations.Remove(path); }
        }
        catch (Exception error) { await Prompts.Alert(this, "Couldn't export", error.Message); }
        finally { flattened?.Dispose(); }
    }

    // Reuse the save queue for close/quit safety. Exporting a copy never marks the project saved.
    private async Task<bool> WriteQuickPng(EditorSession target, string path, Action<CancellationToken> write)
    {
        await WaitForSave(target);
        using var stop = new CancellationTokenSource();
        var cancel = Ui.TextButton("Cancel", stop.Cancel);
        Locale.Tip(cancel, Path.GetFileName(path));
        var pending = TrackSave(target, path, async () =>
        {
            await Task.Run(() => write(stop.Token), stop.Token);
            return null;
        });
        try
        {
            if (await Task.WhenAny(pending, Task.Delay(350)) != pending)
            {
                exportActions.Children.Add(cancel);
                commandNotice.IsHitTestVisible = true;
            }
            var error = await pending;
            if (error is OperationCanceledException && stop.IsCancellationRequested) return false;
            if (error != null) throw error;
            return true;
        }
        finally
        {
            exportActions.Children.Remove(cancel);
            commandNotice.IsHitTestVisible = exportActions.Children.Count > 0;
        }
    }

    internal static void ValidateRasterExportPath(string path, ExportFormat format, string extension)
    {
        var actual = Path.GetExtension(path).ToLowerInvariant();
        if (actual != "." + extension &&
            !(format == ExportFormat.Jpeg && actual is ".jpg" or ".jpeg") &&
            !(format == ExportFormat.Tiff && actual is ".tif" or ".tiff"))
            throw new IOException($"Choose a filename with the .{extension} extension for this export.");
    }

    private async Task<bool> ExportStep(string message, Action<CancellationToken> work)
    {
        using var cancellation = new CancellationTokenSource();
        var dialog = new DialogWindow("Export", Ui.Label(message), "Cancel", cancellable: false);
        dialog.Closed += (_, _) => cancellation.Cancel();
        var shown = dialog.Ask(this);
        try
        {
            await Task.Run(() => work(cancellation.Token), cancellation.Token);
            return !cancellation.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
        finally
        {
            if (dialog.IsVisible) dialog.Close(false);
            await shown;
        }
    }

    // ---- Clipboard ----------------------------------------------------------------------------------------------

    private static readonly DataFormat<string> CopyTokenFormat = DataFormat.CreateStringApplicationFormat("composa-copy-token");
    private static string? copyToken;
    private static Task clipboardPublication = Task.CompletedTask;

    private async Task Copy(bool merged)
    {
        if (session == null || !(merged ? session.CopyMerged() : session.Copy())) { ShowProblem("There is nothing to copy here."); return; }
        ShowCopied();
        await PublishClipboard();
    }

    private async Task Cut()
    {
        if (session == null) return;
        session.Cut();
        ShowCopied();
        await PublishClipboard();
    }

    /// <summary>Copies a document's whole flattened picture, whatever is selected in it: the tab menu's Copy Image.</summary>
    private async Task CopyImage(EditorSession item)
    {
        problem = note = null;
        item.CopyMerged(whole: true);
        ShowCopied();
        await PublishClipboard();
    }

    /// <summary>Says what went to the clipboard, because a copy is otherwise silent and the first thing anyone doubts.</summary>
    private void ShowCopied()
    {
        if (EditorSession.CopiedLayers is { Layers.Count: var count }) ShowNote(count == 1 ? "Copied 1 layer" : $"Copied {count} layers");
        else if (EditorSession.Clipboard is { } image) ShowNote($"Copied {image.Pixels.Width} × {image.Pixels.Height} px");
    }

    /// <summary>Shares the pixel preview and marks it as belonging to the current in-app copy.</summary>
    private Task PublishClipboard()
    {
        copyToken = Guid.NewGuid().ToString("N");
        return clipboardPublication = PublishAfter(clipboardPublication, copyToken, EditorSession.Clipboard, EditorSession.CopiedLayers);

        async Task PublishAfter(Task previous, string token, ClipboardImage? image, ClipboardLayers? layers)
        {
            await previous;
            if (Clipboard is not { } clipboard) return;
            try
            {
                var item = DataTransferItem.Create(CopyTokenFormat, token);
                if (image != null)
                {
                    using var bgra = new SKBitmap(new SKImageInfo(image.Pixels.Width, image.Pixels.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
                    image.Pixels.CopyTo(bgra, SKColorType.Bgra8888);
                    item.SetBitmap(new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, bgra.GetPixels(),
                        new Avalonia.PixelSize(bgra.Width, bgra.Height), new Avalonia.Vector(96, 96), bgra.RowBytes));
                }
                AddArtworkFormats(item, image, layers);
                var data = new DataTransfer();
                data.Add(item);
                await clipboard.SetDataAsync(data);
            }
            catch { /* The in-app clipboard still works when the desktop clipboard is unavailable. */ }
        }
    }

    private enum PasteKind { Normal, InPlace, Into }

    private async Task Paste(PasteKind kind = PasteKind.Normal)
    {
        if (session is not { } target) return;
        var token = copyToken;
        var revision = target.Revision;
        if (kind == PasteKind.Normal && !target.IsEditingAlphaChannel && !target.IsEditingComponent && !target.IsEditingMask)
        {
            var budget = DocumentLimits.DocumentPixelBudget - target.Document.RasterPixels();
            if (await ExternalClipboardArtwork(budget) is { } artwork)
            {
                if (session != target || target.Revision != revision || token != copyToken || canvas.IsDragging || target.IsInteracting)
                {
                    DiscardPdfPage(artwork);
                    return;
                }
                try { target.PlaceSmartObject(artwork, "Pasted Artwork", fit: false); }
                catch (Exception error) { DiscardPdfPage(artwork); ShowProblem(error.Message); return; }
                SelectTool(Tool.Move);
                return;
            }
        }
        ClipboardImage? external = null;
        try
        {
            if (await ExternalClipboardBitmap() is { } bitmap)
            {
                using (bitmap)
                {
                    using var stream = new MemoryStream();
                    bitmap.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    stream.Position = 0;
                    external = new ClipboardImage(ImageFiles.Load(stream, "clipboard", preserveProfile: true), new SKPointI(int.MinValue / 2, int.MinValue / 2));
                }
            }
        }
        catch { /* Fall back to the in-app clipboard. */ }
        using var externalPixels = external?.Pixels;
        if (session != target || token != copyToken || canvas.IsDragging || target.IsInteracting) return;
        var pasted = kind switch
        {
            PasteKind.InPlace => target.PasteInPlace(external),
            PasteKind.Into => target.PasteInto(external),
            _ => target.Paste(external)
        };
        if (pasted == null) ShowProblem("The clipboard has no image.");
        else if (!target.IsEditingAlphaChannel && !target.IsEditingComponent) SelectTool(Tool.Move);
    }

    /// <summary>
    /// The image another app put on the clipboard, or null when the clipboard holds what was copied here, or no image.
    /// Pixels copied in this app keep their position; anything newer from another app wins. Paste and New Canvas both
    /// decide through this, so the size New Canvas offers is the size a paste brings.
    /// </summary>
    private async Task<Bitmap?> ExternalClipboardBitmap()
    {
        if (Clipboard is not { } clipboard) return null;
        try
        {
            await clipboardPublication;
            using var data = await clipboard.TryGetDataAsync();
            if (data == null) return null;
            // Some backends expose our copy through the system formats but cannot identify its in-process owner.
            if (copyToken is { } token && await data.TryGetValueAsync(CopyTokenFormat) == token) return null;
            if (OperatingSystem.IsWindows() && await data.TryGetValueAsync(PngClipboardFormat) is
                { Length: > 0 and <= MaxClipboardArtworkBytes } bytes)
            {
                try { using var png = new MemoryStream(bytes, writable: false); return new Bitmap(png); }
                catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException) { }
            }
            return await data.TryGetValueAsync(DataFormat.Bitmap);
        }
        catch { return null; } // The in-app clipboard still works when the desktop's does not.
    }

    /// <summary>How long New Canvas waits for another app's clipboard before opening without its size.</summary>
    private static readonly TimeSpan ClipboardPatience = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The size of the image Paste would paste, for New Canvas to offer. A desktop clipboard that has not answered in
    /// time offers nothing rather than the in-app clipboard, which may be older than what it holds.
    /// </summary>
    private async Task<(int W, int H)?> ClipboardImageSize()
    {
        var external = ExternalClipboardBitmap();
        if (await Task.WhenAny(external, Task.Delay(ClipboardPatience)) != external)
        {
            _ = external.ContinueWith(late => late.Result?.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
            return null;
        }
        if (await external is { } bitmap)
            using (bitmap) return (bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        return EditorSession.Clipboard is { } image ? (image.Pixels.Width, image.Pixels.Height) : null;
    }

    // ---- Dialog-driven edits ------------------------------------------------------------------------------------

    private async Task ModifySelection(string title, string label, Func<int> initial, int max, Action<int> apply)
    {
        if (await Prompts.Number(this, title, label, initial(), 1, max) is { } value) apply((int)Math.Round(value));
        refreshOptions?.Invoke();
    }

    /// <summary>Select > Subject: what the picture shows in front of its plain backdrop.</summary>
    /// <summary>Select > Color Range: the panel is not modal, so the colors are clicked on the canvas while it is open.</summary>
    private void ShowColorRange()
    {
        if (session == null || !session.BeginColorRange()) return;
        ColorRangeWindow.Open(this, session);
    }

    private void SelectSubject()
    {
        var area = session?.Selection is { } selection ? Composa.Selections.SelectionMask.Bounds(selection) : (SkiaSharp.SKRectI?)null;
        _ = RunObjectSelection(area, Composa.Selections.SelectionMode.Replace);
    }

    private Histogram? HistogramOfActive()
    {
        if (session?.ActiveLayer is not { } layer) return null;
        if (session.EditingMaskBitmap is { } mask) return Histogram.Of(mask);
        if (layer.Pixels != null) return Histogram.Of(layer.RenderFilterPixels()!);
        return Histogram.Of(session.Composite());
    }

    private void AutoLevels()
    {
        if ((session?.EditingMaskBitmap ?? session?.ActiveLayer?.RenderFilterPixels()) is { } pixels) session!.Adjust(LevelsAdjustment.Auto(Histogram.Of(pixels)));
    }

    private async Task Adjust(AdjustmentKind kind)
    {
        if (session == null) return;
        var target = session;
        var histogram = HistogramOfActive();
        if (!target.BeginPreview(Adjustment.Create(kind).DisplayName)) { ShowProblem("Select a pixel layer or a mask first."); return; }
        var adjustment = Adjustment.Create(kind);
        var mapping = target.ActiveLayer is { } layer ? target.TargetMatrix(layer) : SKMatrix.Identity;
        var result = await EditAdjustmentSettings(target, adjustment, target.PreviewAdjustment, histogram, target.PreviewOriginal, mapping);
        if (result == null || result.IsIdentity) target.CancelPreview();
        else { target.PreviewAdjustment(result); target.CommitPreview(); }
    }

    /// <summary>The last Camera Raw grade, so the panel opens where it was left; a hidden group is absent from it.</summary>
    private CameraRawSettings lastCameraRaw = new();
    private FilterSettings? lastFilter;

    private Task Filter(FilterKind kind) => RunFilter(kind);

    private async Task RunFilter(FilterKind kind, FilterSettings? repeat = null)
    {
        if (session == null) return;
        var target = session;
        if (!target.BeginFilter(kind)) { ShowProblem("Select a pixel layer or a mask first."); return; }
        bool Current() => IsVisible && ReferenceEquals(session, target) && target.IsPreviewing;
        await using var draft = new FilterApplication(canvas, target, Current,
            error => { if (Current()) ShowProblem(error.Message); });
        activeFilter = draft;
        try
        {
            FilterSettings? result;
            var seed = (uint)Random.Shared.Next();
            if (repeat != null)
            {
                result = repeat;
            }
            else if (kind == FilterKind.ProgressiveBlur)
            {
                result = await ProgressiveBlur(target, FilterSettings.Defaults(kind, seed), value => draft.Render(value), draft.Invalidate, draft.PrepareAsync);
            }
            else if (kind == FilterKind.RgbSplit)
            {
                result = await RgbSplit(target, FilterSettings.Defaults(kind, seed), value => draft.Render(value), draft.Invalidate, draft.PrepareAsync);
            }
            else if (kind == FilterKind.CameraRaw)
            {
                FilterSettings Grade(CameraRawSettings value) => new() { Kind = kind, CameraRaw = value, Seed = seed };
                var grade = await CameraRawDialog.Show(this, lastCameraRaw, target.PreviewOriginal!,
                    (value, view) => draft.Render(Grade(value), view),
                    draft.Invalidate, value => target.FilterForPreview(Grade(value)),
                    (body, compare, scopes, prepare) => ShowFilterEditor(target, target.ActiveLayer, "Camera Raw", body, prepare, compare, scopes), canvas,
                    target.ActiveLayer is { } layer ? target.TargetMatrix(layer) : SKMatrix.Identity,
                    value => value.IsIdentity ? Task.FromResult(true) : draft.PrepareAsync(Grade(value)), target.PreviewSelectionInPixels);
                result = grade == null || grade.IsIdentity ? null : Grade(grade);
            }
            else
            {
                var initial = FilterSettings.Defaults(kind, seed);
                result = await AdjustmentDialogs.EditFilter(this, initial, value => { _ = draft.Render(value); },
                    changing: draft.Invalidate, showProperties: (title, body, prepare) => ShowFilterEditor(target, target.ActiveLayer, title, body, prepare),
                    prepare: value => value.IsIdentity ? Task.FromResult(true) : draft.PrepareAsync(value));
            }
            if (result == null || result.IsIdentity || !Current()) { draft.CancelIfCurrent(); return; }
            var temporarilyDisable = IsEnabled && !draft.HasPrepared(result);
            if (temporarilyDisable) IsEnabled = false;
            try
            {
                if (await draft.ApplyAsync(result))
                {
                    target.CommitPreview(draft.Smart);
                    lastFilter = result;
                    lastFilterSmart = draft.Smart;
                    if (result.Kind == FilterKind.CameraRaw) lastCameraRaw = result.CameraRaw;
                }
                else draft.CancelIfCurrent();
            }
            finally { if (temporarilyDisable) IsEnabled = true; }
        }
        catch (Exception error) { draft.CancelIfCurrent(); ShowProblem(error.Message); }
        finally { if (activeFilter == draft) activeFilter = null; }
    }

    private async Task NewAdjustmentLayer(AdjustmentKind kind)
    {
        if (session == null) return;
        var adjustment = Adjustment.Create(kind);
        if (adjustment is InvertAdjustment) { session.AddAdjustmentLayer(adjustment); return; }
        // The layer and its settings are one undo step, and cancelling the dialog leaves no trace of either.
        var target = session;
        var layer = target.AddAdjustmentLayer(adjustment, commit: false);
        var result = await EditLayerAdjustmentSettings(target, layer, adjustment);
        if (result == null) target.Cancel();
        else
        {
            target.SetAdjustment(layer, result);
            target.Commit();
            target.NotifyLayersChanged();
        }
    }

    private async Task EditAdjustmentLayer(Layer layer, bool isNew)
    {
        if (session == null || layer.Adjustment == null) return;
        var target = session;
        var original = layer.Adjustment;
        if (original is InvertAdjustment) return;
        target.BeginCanvasPropertyEdit("Edit Adjustment");
        var result = await EditLayerAdjustmentSettings(target, layer, original);
        if (result != null && !result.ContentEquals(original))
        {
            target.SetAdjustment(layer, result);
            target.Commit();
        }
        else target.Cancel();
    }

    private async Task<Adjustment?> EditLayerAdjustmentSettings(EditorSession target, Layer layer, Adjustment adjustment)
    {
        void Apply(Adjustment value) => target.SetAdjustment(layer, value);
        if (adjustment.Kind is not (AdjustmentKind.Levels or AdjustmentKind.HueSaturation))
            return await EditAdjustmentSettings(target, adjustment, Apply, Histogram.Of(target.Composite()), null, SKMatrix.Identity);

        var before = target.Document.Clone();
        if (before.Find(layer.Id) is { } adjustmentLayer) adjustmentLayer.Visible = false;
        using var source = Composa.Rendering.DocumentRenderer.Flatten(before);
        return await EditAdjustmentSettings(target, adjustment, Apply,
            adjustment.Kind == AdjustmentKind.Levels ? Histogram.Of(source) : null, source, SKMatrix.Identity);
    }

    private Task<Adjustment?> EditAdjustmentSettings(EditorSession target, Adjustment adjustment, Action<Adjustment> changed,
        Histogram? histogram, SKBitmap? source, SKMatrix toDocument)
    {
        AdjustmentDialogs.AdjustmentSample? sample = null;
        if (adjustment.Kind is AdjustmentKind.Levels or AdjustmentKind.HueSaturation && source != null && toDocument.TryInvert(out var toPixel))
        {
            sample = new(canvas, point =>
            {
                if (session != target || !target.Document.Bounds.Contains((int)Math.Floor(point.X), (int)Math.Floor(point.Y))) return null;
                var pixel = toPixel.MapPoint(point);
                return CameraRawPixels.StraightColor(source, (int)Math.Floor(pixel.X), (int)Math.Floor(pixel.Y));
            });
        }
        return AdjustmentDialogs.Edit(this, adjustment, changed, histogram, target.Foreground, target.Background,
            (title, body, compare) => ShowPropertiesEditor(title, body, compare,
                fullWorkspace: true, keepLayerList: adjustment.Kind is not (AdjustmentKind.Levels or AdjustmentKind.Curves)), sample);
    }

    private async Task CanvasSize()
    {
        if (session == null) return;
        if (await CanvasDialogs.CanvasSize(this, session.Document.Width, session.Document.Height) is not { } result) return;
        session.ResizeCanvas(result.Width, result.Height, result.Anchor);
        canvas.Fit();
    }

    private TrimOptions trimOptions = new();

    /// <summary>Image &gt; Trim: the dialog remembers its last choices for the session.</summary>
    private async Task Trim()
    {
        if (session == null) return;
        var target = session;
        if (await TrimDialog.Show(this, trimOptions) is not { } options) return;
        trimOptions = options;
        if (!target.Trim(options)) { ShowProblem("Nothing to trim: no edge is empty in that sense."); return; }
        canvas.Fit();
    }

    private async Task ImageSize()
    {
        if (session == null) return;
        if (await CanvasDialogs.ImageSize(this, session.Document.Width, session.Document.Height, session.Document.Resolution) is not { } result) return;
        Busy(() => session.ResizeImage(result.Width, result.Height, result.Resolution));
        canvas.Fit();
    }

    /// <summary>
    /// View > Grid Settings: the grid shows while the dialog is open, changing as it is edited, and goes back to how it
    /// was on Cancel. The settings are the person's, like the other view options: nothing is saved with the project or undone.
    /// </summary>
    private async Task ShowGridSettings()
    {
        if (session == null) return;
        var target = session;
        var original = target.View;
        void Preview(LayoutGrid grid, GridAppearance appearance)
        {
            target.View = target.View with { ShowGrid = true, Grid = grid, GridAppearance = appearance };
            canvas.InvalidateCanvas();
        }
        Preview(original.Grid, original.GridAppearance);
        var result = await GridSettingsDialog.Show(this, original.Grid, original.GridAppearance, Preview);
        target.View = original with { Grid = result?.Grid ?? original.Grid, GridAppearance = result?.Appearance ?? original.GridAppearance };
        canvas.InvalidateCanvas();
        RememberToolSettings();
    }
}
