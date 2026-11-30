using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private sealed class MockupWorkspace(SmartMockupDraft draft)
    {
        public SmartMockupDraft Draft { get; } = draft;
        public EditorSession? Linked { get; set; }
        public CancellationTokenSource? Analysis { get; set; }
        public string? Status { get; set; }
        public MockupTool Tool { get; set; }
        public bool Before { get; set; }
        public float Radius { get; set; } = 22;
        public long RenderOrder;
        public bool Running;
        public Task<bool>? GestureFrame;
        public (SmartMockupDraft.State State, Composa.ColorManagement.RgbProfile Profile,
            CanvasView.CameraGesturePaint Paint, TaskCompletionSource<bool> Ready)? Pending;
    }

    private readonly Dictionary<EditorSession, MockupWorkspace> mockups = [];
    private MoGeDepth? depthModel;
    internal MainWindow(MoGeDepth analyzer) : this() => depthModel = analyzer;
    internal MoGeDepth MockupDepthAnalyzer => depthModel ??= new MoGeDepth(Path.Combine(AppPaths.Cache, "scene-depth"));
    private bool reviewingMockupClose;
    private Action? syncMockupProperties;

    private MockupWorkspace? MockupFor(EditorSession? target) => target == null ? null
        : mockups.TryGetValue(target, out var owned) ? owned : mockups.Values.FirstOrDefault(item => item.Linked == target);

    private MockupWorkspace? VisibleMockup => MockupFor(session);

    private static IEnumerable<Layer> MockupReceivers(EditorSession target) =>
        target.Document.AllLayers().Where(layer => SmartMockupDraft.CanReceive(layer) && target.Document.IsEffectivelyVisible(layer));

    private bool CanStartSmartMockup => VisibleSceneModel == null && VisibleHarmonize == null && VisibleCamera == null && VisibleDepthEdit == null && session is { IsEditingChannel: false } s
        && (VisibleMockup != null || MockupReceivers(s).Any());

    internal SmartMockupDraft? StartSmartMockup(Layer? layer = null, bool fromPhoto = false)
    {
        if (!CanStartSmartMockup || session is not { } active) return null;
        if (VisibleMockup is { } opened)
        {
            ShowSmartMockupProperties();
            return opened.Draft;
        }
        if (!CommitWarp(active)) return null;
        canvas.CancelInteraction();
        active.CommitChannelControlEdit();
        active.FinishText();
        var selected = layer ?? active.ActiveLayer;
        var available = MockupReceivers(active).ToArray();
        var original = selected?.SmartMockup == null ? null : selected;
        Layer? receivingBelow = null;
        if (!fromPhoto && original == null && selected != null && SmartMockupDraft.CanUseArtwork(selected) &&
            active.Document.IsEffectivelyVisible(selected) && active.Document.SiblingsOf(selected.Id) is { } siblings)
        {
            var index = siblings.IndexOf(selected);
            receivingBelow = siblings.Take(index).LastOrDefault(available.Contains);
            if (receivingBelow != null) original = selected;
        }
        if (original != null && (active.PixelsLocked(original) || active.PositionLocked(original)))
        {
            ShowNote("Unlock the mockup layer to edit it.");
            return null;
        }
        var receiver = receivingBelow ?? available.FirstOrDefault(item => item.Id == original?.SmartMockup?.Receiver)
            ?? available.FirstOrDefault(item => item == selected) ?? available.First();
        var state = new MockupWorkspace(new SmartMockupDraft(active, receiver, original));
        if (original?.SmartMockup == null && state.Draft.Current.Content != null && MoGeDepth.Available)
        {
            state.Tool = MockupTool.PhotoSurface;
            state.Status = "Click where the artwork center should sit.";
        }
        mockups.Add(active, state);
        RefreshSmartMockupPresentation();
        ShowSmartMockupProperties();
        return state.Draft;
    }

    private void ShowSmartMockupProperties()
    {
        if (settings.CanvasOnly) SetCanvasOnly(false);
        var section = dock.Section("Properties");
        dock.SetVisible(section, true);
        dock.Activate(section);
        RebuildOptions();
        propertiesView.Offset = default;
    }

    private void RefreshSmartMockupPresentation()
    {
        var state = VisibleMockup;
        canvas.ShowSmartMockup(state?.Draft, state?.Tool ?? MockupTool.Corners, state?.Before ?? false, state?.Radius ?? 22);
        layers.IsEnabled = state == null;
        history.IsEnabled = state == null;
        FitSmartMockupDock();
        if (state == null) session?.ShowMockupViewport(null);
        else RepaintSmartMockup(state);
    }

    private void FitSmartMockupDock()
    {
        var compact = VisibleMockup != null && Bounds.Height < 760;
        dock.SetTemporaryCollapse(dock.Section("Layers"), compact);
        dock.SetTemporaryCollapse(dock.Section("History"), compact);
    }

    private void RepaintSmartMockup(MockupWorkspace state, SKRect? area = null, bool dragging = false)
    {
        if (session is not { } shown || VisibleMockup != state) return;
        var paint = new CanvasView.CameraGesturePaint(++state.RenderOrder, System.Diagnostics.Stopwatch.GetTimestamp());
        state.Pending?.Ready.TrySetResult(false);
        state.Pending = null;
        if (dragging && !state.Before && state.Draft.Current is { Shape: not null, Content: not null } current)
        {
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.Pending = (current, canvas.DisplayProfile, paint, ready);
            state.GestureFrame = ready.Task;
            if (!state.Running)
            {
                state.Running = true;
                _ = DrainMockupGesture(state);
            }
            return;
        }
        else
        {
            paint.BeginRender();
            var frame = state.Draft.Preview(state.Before || state.Tool == MockupTool.PhotoSurface &&
                state.Draft.SurfaceKind != MockupSurfaceKind.PhotoSurface, dragging);
            paint.EndRender();
            paint.Adopt();
            shown.ShowMockupViewport(frame, area);
            canvas.ShowMockupGesture(null);
            canvas.LatestMockupPaint = paint;
            state.GestureFrame = Task.FromResult(true);
            if (!dragging) syncMockupProperties?.Invoke();
        }
        canvas.InvalidateCanvas();
    }

    private async Task DrainMockupGesture(MockupWorkspace state)
    {
        try
        {
            while (state.Pending is { } current)
            {
                state.Pending = null;
                try
                {
                    var image = await Task.Run(() =>
                    {
                        current.Paint.BeginRender();
                        var result = state.Draft.RenderGesture(current.State, current.Profile);
                        current.Paint.EndRender();
                        return result;
                    });
                    var publish = VisibleMockup == state && state.Draft.IsCurrent && state.RenderOrder == current.Paint.Order;
                    if (publish)
                    {
                        current.Paint.Adopt();
                        canvas.LatestMockupPaint = current.Paint;
                        canvas.ShowMockupGesture(image);
                    }
                    else image.Dispose();
                    current.Ready.TrySetResult(publish);
                }
                catch (Exception error)
                {
                    state.Status = error.Message;
                    syncMockupProperties?.Invoke();
                    current.Ready.TrySetResult(false);
                }
            }
        }
        finally
        {
            state.Running = false;
            if (!mockups.ContainsKey(state.Draft.Parent)) state.Draft.ReleaseGesture();
        }
    }

    internal Task<bool> WaitMockupGesture() => VisibleMockup?.GestureFrame ?? Task.FromResult(false);

    private void SmartMockupChanged(SKRect? area, bool dragging)
    {
        if (VisibleMockup is not { } state) return;
        if (state.Analysis != null)
        {
            CancelSmartMockupAnalysis(state);
            state.Status = "Analysis canceled. Manual corners are available.";
            syncMockupProperties?.Invoke();
        }
        RepaintSmartMockup(state, area, dragging);
    }

    private void SetMockupTool(MockupWorkspace state, MockupTool tool)
    {
        if (state.Analysis != null) CancelSmartMockupAnalysis(state);
        state.Tool = tool;
        state.Before = false;
        state.Status = tool switch
        {
            MockupTool.Plane => "Click a point inside the flat face.",
            MockupTool.PhotoSurface => "Click where the artwork center should sit.",
            _ => null
        };
        RefreshSmartMockupPresentation();
    }

    internal async Task<bool> ReplaceMockupFromPath(string path, SmartMockupDraft draft, bool review = true)
    {
        if (!mockups.TryGetValue(draft.Parent, out var state) || state.Draft != draft) return false;
        using var input = await ReadSmartObjectFile(path, review);
        if (input == null || !mockups.TryGetValue(draft.Parent, out var current) || current != state || !draft.IsCurrent) return false;
        var first = draft.Current.Content == null;
        draft.ReplaceContent(input.Document);
        input.Adopt();
        if (first && draft.SurfaceKind == MockupSurfaceKind.Flat && MoGeDepth.Available)
            SetMockupTool(state, MockupTool.PhotoSurface);
        else RepaintSmartMockup(state);
        return true;
    }

    private async Task PickMockupContent(MockupWorkspace state)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Locale.T("Replace artwork"), AllowMultiple = false, FileTypeFilter = [AnyOpenable, ProjectType, ImageType]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
                await ReplaceMockupFromPath(path, state.Draft);
        }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    private static void CancelSmartMockupAnalysis(MockupWorkspace state)
    {
        state.Analysis?.Cancel();
        state.Analysis = null;
    }

    internal Task<bool> SuggestSmartMockup(SKPoint point) => AnalyzeMockupPlacement(point, fitSurface: false);

    internal Task<bool> FitSmartMockupSurface(SKPoint point) => AnalyzeMockupPlacement(point, fitSurface: true);

    internal Task<bool> RefreshSmartMockupCoverage() => VisibleMockup?.Draft.Current.Shape?.Photo is { } saved
        ? AnalyzeMockupPlacement(saved.Anchor, fitSurface: true, refreshCoverage: true) : Task.FromResult(false);

    private async Task<bool> AnalyzeMockupPlacement(SKPoint point, bool fitSurface, bool refreshCoverage = false)
    {
        if (VisibleMockup is not { } state || !state.Draft.IsCurrent ||
            state.Draft.Parent.Document.Find(state.Draft.Current.Receiver) is not { Pixels: { } photo } receiver ||
            !receiver.Matrix.TryInvert(out var inverse)) return false;
        if (!MoGeDepth.Available && !(refreshCoverage && state.Draft.Current.Geometry != null))
        {
            state.Status = "MoGe-2 is unavailable. Adjust the four corners by hand.";
            syncMockupProperties?.Invoke();
            return false;
        }
        var local = inverse.MapPoint(point);
        if (local.X < 0 || local.Y < 0 || local.X >= photo.Width || local.Y >= photo.Height)
        {
            state.Status = "Click a point on the receiving photo.";
            syncMockupProperties?.Invoke();
            return false;
        }

        var normalized = new SKPoint(local.X / photo.Width, local.Y / photo.Height);
        var start = state.Draft.Current;
        var photoToDocument = receiver.Matrix;
        CancelSmartMockupAnalysis(state);
        using var cancellation = new CancellationTokenSource();
        state.Analysis = cancellation;
        if (!refreshCoverage) state.Tool = fitSurface ? MockupTool.PhotoSurface : MockupTool.Corners;
        state.Status = "Analyzing the photo on this device…";
        RefreshSmartMockupPresentation();
        try
        {
            await Task.Yield();
            cancellation.Token.ThrowIfCancellationRequested();
            var savedMap = refreshCoverage && start.Geometry is { SourceSha256.Length: 64 } candidate &&
                await Task.Run(() => SmartMockupDraft.PhotoMapMatches(photo, candidate), cancellation.Token) ? candidate : null;
            var maps = savedMap ?? await MockupDepthAnalyzer.Analyze(photo, cancellation.Token);
            if (state.Analysis != cancellation || VisibleMockup != state || !state.Draft.IsCurrent ||
                state.Draft.Current.Receiver != receiver.Id) return false;
            if (fitSurface)
            {
                var fitted = await Task.Run(() => refreshCoverage
                    ? state.Draft.ProposePhotoCoverage(start, maps, photo, photoToDocument)
                    : state.Draft.ProposePhotoSurface(start, maps, photo, photoToDocument, point), cancellation.Token);
                if (state.Analysis != cancellation || VisibleMockup != state || !state.Draft.IsCurrent) return false;
                if (fitted == null || !state.Draft.ApplyPhotoSurface(start, fitted))
                {
                    state.Status = refreshCoverage ? "The saved surface could not be refreshed. The draft is unchanged."
                        : "No continuous surface at that point. Try another point or edit the corners.";
                    return false;
                }
                state.Status = refreshCoverage ? "Surface coverage refreshed. The artwork keeps its placement."
                    : "Surface fitted. Drag the round handle to follow the photo.";
                state.Tool = MockupTool.Corners;
                RefreshSmartMockupPresentation();
                return true;
            }
            var suggested = await Task.Run(() => maps.Suggest(normalized), cancellation.Token);
            if (state.Analysis != cancellation || VisibleMockup != state || !state.Draft.IsCurrent ||
                state.Draft.Current.Receiver != receiver.Id) return false;
            var hint = suggested == null ? default : MockupQuad.FromCorners(suggested.Select(p => receiver.Matrix.MapPoint(p.X * photo.Width, p.Y * photo.Height)).ToArray());
            if (suggested == null || !hint.IsValid)
            {
                state.Status = "No reliable flat face was found. Adjust the corners or try another point.";
                return false;
            }
            state.Draft.SetSurface(hint);
            state.Status = "Plane suggested. Check the four corners.";
            RepaintSmartMockup(state);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error)
        {
            if (state.Analysis == cancellation)
            {
                state.Status = "Could not analyze the photo. Adjust the four corners by hand.";
                System.Diagnostics.Trace.TraceWarning("Smart Mockup depth analysis failed: {0}", error);
            }
            return false;
        }
        finally
        {
            if (state.Analysis == cancellation) state.Analysis = null;
            if (VisibleMockup == state) syncMockupProperties?.Invoke();
        }
    }

    private void ActivateLinkedMockup(MockupWorkspace state)
    {
        if (state.Linked == session) { SetSession(state.Draft.Parent); return; }
        if (state.Linked == null)
        {
            var linked = new EditorSession(state.Draft.Parent.Document.Clone())
            {
                SuggestedName = state.Draft.Parent.Title + " · " + Locale.T("Smart Mockup Draft")
            };
            linked.History.BaseName = "Smart Mockup Draft";
            state.Linked = linked;
            AddSession(linked);
        }
        else SetSession(state.Linked);
    }

    private bool FinishSmartMockup(MockupWorkspace state, bool apply)
    {
        if (canvas.IsDragging) return false;
        if (apply)
        {
            if (state.Tool == MockupTool.PhotoSurface && state.Draft.SurfaceKind != MockupSurfaceKind.PhotoSurface)
            {
                state.Status = "Click where the artwork center should sit.";
                syncMockupProperties?.Invoke();
                return false;
            }
            if (!state.Draft.CanApply)
            {
                state.Status = state.Draft.IsCurrent ? "Choose artwork before applying." : "The document changed. Close this draft and start again.";
                syncMockupProperties?.Invoke();
                return false;
            }
            try { state.Draft.Parent.ApplySmartMockup(state.Draft); }
            catch (Exception error) { ShowProblem(error.Message); return false; }
        }
        CancelSmartMockupAnalysis(state);
        mockups.Remove(state.Draft.Parent);
        state.Pending?.Ready.TrySetResult(false);
        state.Pending = null;
        if (!state.Running) state.Draft.ReleaseGesture();
        state.Draft.Parent.ShowMockupViewport(null);
        if (state.Linked is { } linked)
        {
            state.Linked = null;
            linked.ShowMockupViewport(null);
            if (session == linked) SetSession(state.Draft.Parent);
            _ = CloseSession(linked);
        }
        RefreshSmartMockupPresentation();
        RebuildOptions();
        return true;
    }

    private async Task<bool> ReviewSmartMockupClose(MockupWorkspace state)
    {
        if (!state.Draft.IsEdited) return FinishSmartMockup(state, false);
        if (session != state.Draft.Parent && session != state.Linked) SetSession(state.Draft.Parent);
        var note = Ui.Label(Locale.T("Apply the Smart Mockup draft before closing?"));
        note.MaxWidth = 410;
        note.TextWrapping = TextWrapping.Wrap;
        var dialog = new DialogWindow("Smart Mockup Draft", note, "Apply");
        bool? save = null;
        var discard = Ui.TextButton("Discard Draft", () => { save = false; dialog.Close(false); });
        ((StackPanel)((StackPanel)dialog.Content!).Children[1]).Children.Insert(0, discard);
        if (await dialog.Ask(this)) save = true;
        return save is { } apply && FinishSmartMockup(state, apply);
    }

    private void BuildSmartMockupProperties(StackPanel body, MockupWorkspace state)
    {
        const string name = "Smart Mockup";
        Button ActionButton(string title, string id, Action action, bool accent = false)
        {
            var button = Ui.TextButton(title, action, accent);
            button.Name = id;
            button.MinWidth = 0;
            button.Content = new TextBlock { Text = Locale.T(title), TextWrapping = TextWrapping.Wrap, TextAlignment = Avalonia.Media.TextAlignment.Center };
            Avalonia.Automation.AutomationProperties.SetName(button, Locale.T(title));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            return button;
        }
        Control Pair(Control first, Control second)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 5 };
            row.Children.Add(first);
            Grid.SetColumn(second, 1);
            row.Children.Add(second);
            return row;
        }
        void Title(string text) => body.Children.Add(Ui.Label(Locale.T(text), weight: FontWeight.SemiBold));
        void Rule() => body.Children.Add(Ui.Separator(vertical: false));
        var draft = state.Draft;
        Title(name);
        Title("Receiving photo");
        var receivers = MockupReceivers(draft.Parent).ToArray();
        var syncing = false;
        var photos = Ui.Combo(receivers, receivers.First(layer => layer.Id == draft.Current.Receiver), layer => layer.Name, layer =>
        {
            if (syncing || layer == null) return;
            CancelSmartMockupAnalysis(state);
            draft.ChooseReceiver(layer.Id);
            state.Status = null;
            SetMockupTool(state, draft.Current.Content != null && MoGeDepth.Available ? MockupTool.PhotoSurface : MockupTool.Corners);
        }, double.NaN);
        photos.Name = "MockupReceivingPhoto";
        photos.HorizontalAlignment = HorizontalAlignment.Stretch;
        var fit = ActionButton("Place on photo", "MockupFitPhotoSurface", () => SetMockupTool(state, MockupTool.PhotoSurface));
        var refreshCoverage = ActionButton("Refresh surface coverage", "MockupRefreshCoverage", () => _ = RefreshSmartMockupCoverage());
        var plane = ActionButton("Suggest plane", "MockupSuggestPlane", () => SetMockupTool(state, MockupTool.Plane));
        var corners = ActionButton("Edit four corners", "MockupEditCorners", () => SetMockupTool(state, MockupTool.Corners));
        var categories = Enum.GetValues<MockupSurfaceKind>().Where(kind => kind != MockupSurfaceKind.PhotoSurface).ToArray();
        var surface = Ui.Combo(categories, draft.SurfaceKind, value => value switch
        {
            MockupSurfaceKind.LinkedPlanes => "Linked faces",
            MockupSurfaceKind.Cylinder => "Cylinder",
            MockupSurfaceKind.Fabric => "Fabric surface",
            _ => "One plane"
        }, value =>
        {
            if (syncing) return;
            draft.ChooseSurface(value);
            SetMockupTool(state, MockupTool.Corners);
        }, double.NaN);
        surface.Name = "MockupSurfaceKind";
        surface.HorizontalAlignment = HorizontalAlignment.Stretch;

        SliderField Parameter(string label, string id, double value, double min, double max,
            Func<MockupSurfaceDetails, float, MockupSurfaceDetails> change)
        {
            var slider = Ui.SliderField(label, value, min, max, input =>
            {
                if (!syncing && draft.Current.Shape is { } shape &&
                    draft.SetSurfaceGeometry(draft.Current.Artwork, change(shape, (float)input)))
                    RepaintSmartMockup(state);
            }, width: 230);
            slider.Name = id;
            slider.Width = double.NaN;
            slider.HorizontalAlignment = HorizontalAlignment.Stretch;
            return slider;
        }

        var join = Parameter("Artwork at edge · %", "MockupSurfaceJoin", 50, 10, 90, (s, n) => s with { Join = n / 100 });
        var arc = Parameter("Visible arc · °", "MockupCylinderArc", 145, 25, 178, (s, n) => s with { Arc = n });
        var rim = Parameter("Rim curve · %", "MockupCylinderRim", 7, 0, 24, (s, n) => s.WithRim(draft.Current.Artwork, n / 100));
        SliderField PhotoPlacementField(string label, string id, double initial, double min, double max, bool size)
        {
            SmartMockupDraft.State? start = null;
            var field = Ui.SliderField(label, initial, min, max, value =>
            {
                if (syncing || draft.Current.Shape?.Photo is not { } recipe) return;
                if (draft.SetPhotoSizeAndAngle(size ? (float)value / 100 : recipe.ManualScale,
                        size ? recipe.ManualAngle : (float)value, remember: start == null))
                    RepaintSmartMockup(state, dragging: start != null);
            }, width: 230);
            field.Name = id;
            field.Width = double.NaN;
            field.ScrubStateChanged += down =>
            {
                if (down) start = draft.Current;
                else if (start is { } original)
                {
                    start = null;
                    draft.Remember(original);
                    RepaintSmartMockup(state);
                }
            };
            return field;
        }

        var photoSize = PhotoPlacementField("Artwork size · %", "MockupPhotoSize", 100, 25, 300, size: true);
        var photoAngle = PhotoPlacementField("Artwork rotation · °", "MockupPhotoAngle", 0, -180, 180, size: false);
        var message = Ui.Label("", Palette.Secondary, 11);
        message.Name = "MockupAnalysisStatus";
        message.TextWrapping = TextWrapping.Wrap;
        var replace = ActionButton("Choose artwork…", "MockupReplaceArtwork", () => _ = PickMockupContent(state));
        var manualControls = new StackPanel { Spacing = 6 };
        manualControls.Children.AddRange([corners, surface, plane, join, arc, rim]);
        var manual = new Expander
        {
            Name = "MockupManualControls",
            Header = Locale.T("Manual corrections"),
            Content = manualControls,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsExpanded = draft.Current.Shape is { Kind: not MockupSurfaceKind.PhotoSurface }
        };
        body.Children.AddRange([photos, replace, fit, refreshCoverage, photoSize, photoAngle, message, manual]);
        Rule();
        Title("Occlusion");
        var hide = ActionButton("Hide with brush", "MockupHide", () => SetMockupTool(state, MockupTool.Hide));
        var reveal = ActionButton("Restore with brush", "MockupReveal", () => SetMockupTool(state, MockupTool.Reveal));
        var clear = ActionButton("Clear mask", "MockupClearMask", () => { draft.ClearOcclusion(); RepaintSmartMockup(state); });
        var radius = Ui.SliderField("Brush size", state.Radius * 2, 2, 400, value =>
        {
            state.Radius = (float)value / 2;
            canvas.ShowSmartMockup(draft, state.Tool, state.Before, state.Radius);
        }, width: 135);
        radius.Name = "MockupBrushSize";
        body.Children.AddRange([Pair(hide, reveal), Ui.Row(5, radius, clear)]);
        Rule();
        var light = Ui.SliderField("Lighting", draft.Current.Light * 100, 0, 100, value =>
        {
            if (syncing) return;
            draft.SetLighting(value / 100);
            RepaintSmartMockup(state);
        }, width: 185);
        light.Name = "MockupLighting";
        body.Children.Add(light);
        var before = ActionButton("Before", "MockupBefore", () => { state.Before = true; RefreshSmartMockupPresentation(); });
        var after = ActionButton("After", "MockupAfter", () => { state.Before = false; RefreshSmartMockupPresentation(); });
        var undo = ActionButton("Undo", "MockupUndo", () => { draft.Undo(false); SmartMockupChanged(null, false); });
        var redo = ActionButton("Redo", "MockupRedo", () => { draft.Undo(true); SmartMockupChanged(null, false); });
        body.Children.AddRange([Pair(before, after), Pair(undo, redo)]);
        Rule();
        var linked = ActionButton(state.Linked == session ? "Return to document" : "Open linked draft", "MockupLinkedDraft", () => ActivateLinkedMockup(state));
        var cancel = ActionButton("Cancel", "MockupCancel", () => FinishSmartMockup(state, false));
        var apply = ActionButton("Apply", "MockupApply", () => FinishSmartMockup(state, true), accent: true);
        body.Children.AddRange([linked, Pair(cancel, apply)]);

        syncMockupProperties = () =>
        {
            syncing = true;
            photos.SelectedIndex = Array.FindIndex(receivers, layer => layer.Id == draft.Current.Receiver);
            light.Value = draft.Current.Light * 100;
            surface.SelectedIndex = Array.IndexOf(categories, draft.SurfaceKind);
            photoSize.IsVisible = photoAngle.IsVisible = draft.Current.Shape?.Photo != null;
            refreshCoverage.IsVisible = draft.Current.Shape?.Photo is { VisibilityVersion: 0 };
            refreshCoverage.IsEnabled = state.Analysis == null && (draft.Current.Geometry != null || MoGeDepth.Available);
            if (draft.Current.Shape?.Photo is { } placement)
            {
                photoSize.Value = placement.ManualScale * 100;
                photoAngle.Value = placement.ManualAngle;
            }
            join.IsVisible = draft.SurfaceKind == MockupSurfaceKind.LinkedPlanes;
            arc.IsVisible = rim.IsVisible = draft.SurfaceKind == MockupSurfaceKind.Cylinder;
            if (draft.Current.Shape is { } shape)
            {
                join.Value = shape.Join * 100;
                arc.Value = shape.Arc;
                rim.Value = shape.Rim * 100;
            }
            corners.Content = new TextBlock { Text = Locale.T(draft.SurfaceKind == MockupSurfaceKind.Flat ? "Edit four corners" : "Edit surface handles"),
                TextWrapping = TextWrapping.Wrap, TextAlignment = Avalonia.Media.TextAlignment.Center };
            syncing = false;
            apply.IsEnabled = draft.CanApply && (state.Tool != MockupTool.PhotoSurface ||
                draft.SurfaceKind == MockupSurfaceKind.PhotoSurface);
            fit.IsEnabled = draft.Current.Content != null && MoGeDepth.Available;
            replace.Content = new TextBlock { Text = Locale.T(draft.Current.Content == null ? "Choose artwork…" : "Replace artwork"),
                TextWrapping = TextWrapping.Wrap, TextAlignment = Avalonia.Media.TextAlignment.Center };
            plane.IsEnabled = draft.SurfaceKind == MockupSurfaceKind.Flat && MoGeDepth.Available;
            hide.IsEnabled = reveal.IsEnabled = draft.Current.Content != null;
            clear.IsEnabled = draft.Current.Cover != null;
            undo.IsEnabled = draft.CanUndo;
            redo.IsEnabled = draft.CanRedo;
            before.IsEnabled = !state.Before;
            after.IsEnabled = state.Before;
            message.Text = Locale.T(state.Status ?? (state.Tool == MockupTool.Hide ? "Paint over what should overlap the artwork."
                : state.Tool == MockupTool.Reveal ? "Paint to show the artwork again."
                : draft.SurfaceKind switch
                {
                    MockupSurfaceKind.LinkedPlanes => "Drag the diamonds onto the shared edge.",
                    MockupSurfaceKind.Cylinder => "Align the round supports with the top and bottom of the cylinder axis.",
                    MockupSurfaceKind.Fabric => "Align the round supports with the folds while keeping the mesh open.",
                    MockupSurfaceKind.PhotoSurface => "Drag the round handle to follow the photo. The corners stay editable.",
                    _ when !MoGeDepth.Available => "MoGe-2 is unavailable. Adjust the four corners by hand.",
                    _ when draft.Current.Content == null => "Choose the artwork to place on the photo.",
                    _ => "Click where the artwork center should sit."
                }));
        };
        syncMockupProperties();
    }
}
