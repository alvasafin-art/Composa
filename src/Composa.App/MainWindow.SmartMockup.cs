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
        public bool Outline { get; set; }
        public bool Before { get; set; }
        public float Radius { get; set; } = 22;
        public long RenderOrder;
        public bool Running;
        public long Gesture;
        public Task<bool>? GestureFrame;
        public (SmartMockupDraft.State State,
            CanvasView.CameraGesturePaint Paint, bool Dragging, long Gesture, TaskCompletionSource<bool> Ready)? Pending;
    }

    private readonly Dictionary<EditorSession, MockupWorkspace> mockups = [];
    private MoGeDepth? depthModel;
    private string? DepthModelProblem => PanoramaSetup.DepthProblem(MockupDepthAnalyzer.SelectedVersion, MockupDepthAnalyzer.Availability);
    internal MainWindow(MoGeDepth analyzer) : this() => depthModel = analyzer;
    internal MoGeDepth MockupDepthAnalyzer => depthModel ??= new MoGeDepth(Path.Combine(AiStorage.Root, "scene-depth"),
        () => settings.DepthModel, () => PanoramaSetup.Runtime(settings),
        () => PanoramaSetup.UseOnnxGpu(settings));
    private bool reviewingMockupClose;
    private Action? syncMockupProperties;

    private MockupWorkspace? MockupFor(EditorSession? target) => target == null ? null
        : mockups.TryGetValue(target, out var owned) ? owned : mockups.Values.FirstOrDefault(item => item.Linked == target);

    private MockupWorkspace? VisibleMockup => MockupFor(session);

    private static IEnumerable<Layer> MockupReceivers(EditorSession target) =>
        target.Document.AllLayers().Where(layer => SmartMockupDraft.CanReceive(layer) && target.Document.IsEffectivelyVisible(layer));

    private bool CanStartSmartMockup => VisibleSceneModel == null && VisibleHarmonize == null && VisibleCamera == null && VisibleDepthEdit == null && session is { IsEditingChannel: false } s
        && (VisibleMockup != null || MockupReceivers(s).Any());

    private bool CanStartSmartMockupFor(EditorSession target, Layer layer)
    {
        if (session != target || !CanStartSmartMockup || !target.Document.IsEffectivelyVisible(layer)) return false;
        var editable = !target.PixelsLocked(layer) && !target.PositionLocked(layer);
        if (layer.SmartMockup != null) return editable;
        var hasReceiver = SmartMockupDraft.CanUseArtwork(layer) && target.Document.SiblingsOf(layer.Id) is { } siblings &&
            siblings.Take(siblings.IndexOf(layer)).Any(item => SmartMockupDraft.CanReceive(item) && target.Document.IsEffectivelyVisible(item));
        return hasReceiver ? editable : SmartMockupDraft.CanReceive(layer);
    }

    internal SmartMockupDraft? StartSmartMockup(Layer? layer = null, bool fromPhoto = false, bool analyze = true)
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
        if (state.Draft.SurfaceKind == MockupSurfaceKind.PhotoSurface) state.Tool = MockupTool.PhotoSurface;
        mockups.Add(active, state);
        RefreshSmartMockupPresentation();
        ShowSmartMockupProperties();
        if (analyze && original?.SmartMockup == null && MockupDepthAnalyzer.IsAvailable)
            _ = FitAtCurrentPlacement(state);
        return state.Draft;
    }

    private Task<bool> FitAtCurrentPlacement(MockupWorkspace state)
    {
        var current = state.Draft.Current;
        if (state.Draft.Parent.Document.Find(current.Receiver) is not { Pixels: { } photo } receiver)
            return Task.FromResult(false);
        var point = current.Shape?.Photo?.Anchor ?? current.Artwork.Matrix.MapPoint(.5f, .5f);
        if (!receiver.Matrix.TryInvert(out var inverse) ||
            !SKRect.Create(photo.Width, photo.Height).Contains(inverse.MapPoint(point)))
            point = receiver.Matrix.MapPoint(photo.Width * .5f, photo.Height * .5f);
        return FitSmartMockupSurface(point);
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
        ShowSmartMockupCanvas(state);
        layers.IsEnabled = state == null;
        history.IsEnabled = state == null;
        FitSmartMockupDock();
        if (state == null) session?.ShowMockupViewport(null);
        else RepaintSmartMockup(state);
    }

    private void ShowSmartMockupCanvas(MockupWorkspace? state) =>
        canvas.ShowSmartMockup(state?.Draft, state?.Tool ?? MockupTool.Corners, state?.Before ?? false,
            state?.Radius ?? 22, state?.Analysis != null, state?.Outline ?? false);

    private void FitSmartMockupDock()
    {
        var compact = VisibleMockup != null;
        dock.SetTemporaryCollapse(dock.Section("Layers"), compact);
        dock.SetTemporaryCollapse(dock.Section("History"), compact);
    }

    private void RepaintSmartMockup(MockupWorkspace state, SKRect? area = null, bool dragging = false)
    {
        if (session is not { } shown || VisibleMockup != state) return;
        var paint = new CanvasView.CameraGesturePaint(++state.RenderOrder, System.Diagnostics.Stopwatch.GetTimestamp());
        if (!dragging) state.Gesture++;
        state.Pending?.Ready.TrySetResult(false);
        state.Pending = null;
        if (!state.Before && state.Draft.Current is { Shape: not null, Content: not null } current &&
            (dragging || current.Shape.Photo?.Stamp?.IsPreview == true))
        {
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.Pending = (current, paint, dragging, state.Gesture, ready);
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
                    var pose = current.State;
                    var frame = await Task.Run(() =>
                    {
                        current.Paint.BeginRender();
                        if (!current.Dragging) pose = state.Draft.RefinePlacement(pose);
                        var document = state.Draft.Preview(pose, false, current.Dragging);
                        current.Paint.EndRender();
                        return document;
                    });
                    var latest = state.Draft.Current == current.State && state.RenderOrder == current.Paint.Order;
                    var sameDrag = current.Dragging && state.Gesture == current.Gesture && state.Pending is { Dragging: true };
                    var publish = VisibleMockup == state && state.Draft.IsCurrent && (latest || sameDrag);
                    if (publish)
                    {
                        current.Paint.Adopt();
                        canvas.LatestMockupPaint = current.Paint;
                        if (!current.Dragging) state.Draft.Restore(pose);
                        session!.ShowMockupViewport(frame);
                        if (!current.Dragging) syncMockupProperties?.Invoke();
                        canvas.InvalidateCanvas();
                    }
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
        if (first && draft.SurfaceKind == MockupSurfaceKind.Flat && MockupDepthAnalyzer.IsAvailable)
            await FitAtCurrentPlacement(state);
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
        if (DepthModelProblem is { } problem && !(refreshCoverage && state.Draft.Current.Geometry != null))
        {
            state.Status = problem;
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
        MockupPreparationWindow? preparation = fitSurface && !refreshCoverage && IsVisible ? new(cancellation.Cancel) : null;
        if (preparation != null) _ = preparation.ShowDialog(this);
        try
        {
            await Task.Yield();
            cancellation.Token.ThrowIfCancellationRequested();
            preparation?.CompleteStage(1);
            var savedMap = refreshCoverage && start.Geometry is { SourceSha256.Length: 64 } candidate &&
                await Task.Run(() => SmartMockupDraft.PhotoMapMatches(photo, candidate), cancellation.Token) ? candidate : null;
            var maps = savedMap ?? await MockupDepthAnalyzer.Analyze(photo, cancellation.Token);
            if (state.Analysis != cancellation || VisibleMockup != state || !state.Draft.IsCurrent ||
                state.Draft.Current.Receiver != receiver.Id) return false;
            if (fitSurface)
            {
                if (!refreshCoverage)
                {
                    if (preparation != null)
                        preparation.ShowGeometry(await Task.Run(() => MockupPreparation.PrepareGeometry(maps), cancellation.Token));
                    preparation?.CompleteStage(2);
                    var material = await Task.Run(() => MockupPreparation.PrepareMaterial(photo, cancellation.Token), cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    preparation?.ShowMaterial(material);

                }
                var fitted = await Task.Run(() => refreshCoverage
                    ? state.Draft.ProposePhotoCoverage(start, maps, photo, photoToDocument)
                    : state.Draft.ProposeSurfaceStamp(start, maps, photo, photoToDocument, point), cancellation.Token);
                if (state.Analysis != cancellation || VisibleMockup != state || !state.Draft.IsCurrent) return false;
                if (fitted == null)
                {
                    state.Status = refreshCoverage ? "The saved surface could not be refreshed. The draft is unchanged."
                        : "No continuous surface at that point. Try another point or edit the corners.";
                    return false;
                }
                if (!state.Draft.ApplyPhotoSurface(start, fitted)) return false;
                state.Status = refreshCoverage ? "Surface coverage refreshed. The artwork keeps its placement."
                    : "Surface fitted.";
                state.Tool = MockupTool.Corners;
                RefreshSmartMockupPresentation();
                if (preparation?.IsVisible == true)
                {
                    preparation.SetReady();
                    await Task.Delay(650, cancellation.Token);
                }
                return true;
            }
            var suggested = await Task.Run(() => maps.Suggest(normalized, cancellation.Token), cancellation.Token);
            if (state.Analysis != cancellation || VisibleMockup != state || !state.Draft.IsCurrent ||
                state.Draft.Current.Receiver != receiver.Id) return false;
            var hint = suggested == null ? default : MockupQuad.FromCorners(suggested.Select(p => photoToDocument.MapPoint(p.X * photo.Width, p.Y * photo.Height)).ToArray());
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
                state.Status = error is PanoramaRuntimeException ? error.Message :
                    DepthModelProblem ?? "Could not analyze the photo. Adjust the four corners by hand.";
                System.Diagnostics.Trace.TraceWarning("Smart Mockup depth analysis failed: {0}", error);
            }
            return false;
        }
        finally
        {
            preparation?.Dismiss();
            if (state.Analysis == cancellation) state.Analysis = null;
            if (VisibleMockup == state)
            {
                canvas.MockupBusy = state.Analysis != null;
                syncMockupProperties?.Invoke();
                canvas.InvalidateCanvas();
            }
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
        if (canvas.IsDragging || apply && state.Analysis != null) return false;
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
        var draft = state.Draft;
        var syncing = false;
        var before = SceneComparison("MockupBefore", () => { state.Before = !state.Before; RefreshSmartMockupPresentation(); });
        var more = new MenuFlyout();
        var replace = new MenuItem { Header = Locale.T("Replace artwork") };
        replace.Click += (_, _) => _ = PickMockupContent(state);
        var linked = new MenuItem { Name = "MockupLinkedDraft", Header = Locale.T(state.Linked == session ? "Return to document" : "Open linked draft") };
        linked.Click += (_, _) => ActivateLinkedMockup(state);
        var coverage = new MenuItem { Header = Locale.T("Refresh surface coverage") };
        coverage.Click += (_, _) => _ = RefreshSmartMockupCoverage();
        more.Items.Add(replace);
        more.Items.Add(linked);
        more.Items.Add(coverage);
        var receivers = new MenuItem { Header = Locale.T("Receiving photo") };
        foreach (var layer in MockupReceivers(draft.Parent))
        {
            var item = new MenuItem { Header = layer.Name };
            item.Click += (_, _) =>
            {
                if (layer.Id == draft.Current.Receiver) return;
                draft.ChooseReceiver(layer.Id);
                if (MockupDepthAnalyzer.IsAvailable) _ = FitAtCurrentPlacement(state);
                else SetMockupTool(state, MockupTool.Corners);
            };
            receivers.Items.Add(item);
        }
        if (receivers.Items.Count > 1) more.Items.Add(receivers);
        before.ContextFlyout = more;

        var choices = new (MockupSurfaceKind Kind, string Title, string Name)[]
        {
            (MockupSurfaceKind.Flat, "Flat", "MockupPlane"),
            (MockupSurfaceKind.Flat, "Tilt", "MockupTilt"),
            (MockupSurfaceKind.PhotoSurface, "Relief", "MockupFitPhotoSurface"),
            (MockupSurfaceKind.LinkedPlanes, "Faces", "MockupFaces"),
            (MockupSurfaceKind.Cylinder, "Cylinder", "MockupCylinder"),
            (MockupSurfaceKind.Fabric, "Fabric", "MockupFabric")
        };
        void ChooseMode((MockupSurfaceKind Kind, string Title, string Name) choice)
        {
            if (choice.Name == "MockupTilt") { SetMockupTool(state, MockupTool.Plane); return; }
            if (choice.Kind == MockupSurfaceKind.PhotoSurface)
            {
                if (MockupDepthAnalyzer.IsAvailable || draft.Current.Shape?.Photo != null)
                    _ = FitAtCurrentPlacement(state);
                else
                {
                    draft.ChooseSurface(MockupSurfaceKind.Fabric);
                    SetMockupTool(state, MockupTool.Corners);
                }
                return;
            }
            draft.ChooseSurface(choice.Kind);
            SetMockupTool(state, MockupTool.Corners);
        }
        foreach (var choice in choices.Skip(3))
        {
            var item = new MenuItem { Header = Locale.T(choice.Title), Name = choice.Name };
            item.Click += (_, _) => ChooseMode(choice);
            more.Items.Add(item);
        }
        var buttons = choices.Take(3).Select(choice =>
        {
            var button = SceneButton(choice.Title, () => ChooseMode(choice), choice.Name);
            if (choice.Kind == MockupSurfaceKind.PhotoSurface) Locale.Tip(button, "Warp");
            return button;
        }).ToArray();
        var modes = Ui.Segments(buttons);
        Control ChoiceRow(string label, Control content)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("62,*"), ColumnSpacing = 8 };
            var caption = Ui.Label(Locale.T(label), Palette.Secondary, 12);
            caption.TextWrapping = TextWrapping.Wrap;
            AddAt(row, caption, 0);
            AddAt(row, content, 1);
            return row;
        }
        var originalColor = SceneButton("Original", () =>
        {
            if (draft.SetInkColor(null)) RepaintSmartMockup(state);
        }, "MockupOriginalColor");
        var foregroundColor = SceneButton("Main color", () =>
        {
            if (draft.SetInkColor((uint)draft.Parent.Foreground)) RepaintSmartMockup(state);
        }, "MockupForegroundColor");
        var fixedScreen = SceneButton("Fixed size", () =>
        {
            if (draft.SetFixedScreenSize(true)) RepaintSmartMockup(state);
        }, "MockupFixedSize");
        var distanceScaled = SceneButton("By depth", () =>
        {
            if (draft.SetFixedScreenSize(false)) RepaintSmartMockup(state);
        }, "MockupDistanceScaled");

        SliderField Parameter(string label, string id, double value, double min, double max, string unit, Func<float, bool, bool> change)
        {
            SmartMockupDraft.State? start = null;
            var field = Ui.SliderField(label, value, min, max, n =>
            {
                if (!syncing && change((float)n, start == null)) RepaintSmartMockup(state, dragging: start != null);
            });
            field.Name = id;
            UseSceneSlider(field, unit);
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

        bool Place(float value, bool size, bool remember)
        {
            var placement = draft.Current.Shape?.Photo;
            var scale = placement?.ManualScale ?? draft.Current.ManualScale;
            var angle = placement?.ManualAngle ?? draft.Current.ManualAngle;
            return draft.SetArtworkSizeAndAngle(size ? value / 100 : scale, size ? angle : value, remember, interactive: !remember);
        }
        bool Geometry(Func<MockupSurfaceDetails, MockupSurfaceDetails> change, bool remember) =>
            draft.Current.Shape is { } shape && draft.SetSurfaceGeometry(draft.Current.Artwork, change(shape), remember);
        var size = Parameter("Size", "MockupPhotoSize", 100, PhotoSurfaceMesh.MinScale * 100, PhotoSurfaceMesh.MaxScale * 100, "%", (n, keep) => Place(n, true, keep));
        var angle = Parameter("Rotation", "MockupPhotoAngle", 0, -180, 180, "°", (n, keep) => Place(n, false, keep));
        var join = Parameter("Artwork at edge", "MockupSurfaceJoin", 50, 10, 90, "%", (n, keep) => Geometry(s => s with { Join = n / 100 }, keep));
        void BendCylinder(bool vertical)
        {
            if (!canvas.IsDragging && Geometry(s => s.WithCylinderBend(draft.Current.Artwork, vertical), remember: true))
                RepaintSmartMockup(state);
        }
        var horizontalBend = SceneButton("Along X", () => BendCylinder(false), "MockupCylinderBendHorizontal");
        var verticalBend = SceneButton("Along Y", () => BendCylinder(true), "MockupCylinderBendVertical");
        Locale.Tip(horizontalBend, "Horizontal bend");
        Locale.Tip(verticalBend, "Vertical bend");
        var bend = ChoiceRow("Bend", Ui.Segments(horizontalBend, verticalBend));
        var arc = Parameter("Visible arc", "MockupCylinderArc", 145, 25, 178, "°", (n, keep) => Geometry(s => s with { Arc = n }, keep));
        var rimLimit = Math.Round(MockupSurfaceDetails.MaximumRim * 100);
        var rim = Parameter("Rim curve", "MockupCylinderRim", 0, -rimLimit, rimLimit, "%",
            (n, keep) => Geometry(s => s.WithRim(draft.Current.Artwork, n / 100), keep));
        var light = Parameter("Shading", "MockupLighting", 0, 0, 100, "%", (n, keep) => draft.SetLighting(n / 100, keep));
        var texture = Parameter("Surface texture", "MockupSurfaceTexture", 0, 0, 100, "%",
            (n, keep) => draft.SetSurfaceTexture(n / 100, keep));
        var opacity = Parameter("Opacity", "MockupOpacity", 100, 0, 100, "%", (n, keep) => draft.SetOpacity(n / 100, keep));
        var message = Ui.Label("", Palette.Secondary, 11);
        message.Name = "MockupAnalysisStatus";
        message.TextWrapping = TextWrapping.Wrap;
        var choose = SceneButton("Choose artwork…", () => _ = PickMockupContent(state), "MockupReplaceArtwork");
        // The persistent top bar owns the primary action. Keep the local shortcut quiet.
        var apply = SceneButton("Apply", () => FinishSmartMockup(state, true), "MockupApply");
        var footer = ScenePair(SceneButton("Cancel", () => FinishSmartMockup(state, false), "MockupCancel"), apply, "2*,3*");
        footer.Margin = new Thickness(0, 10, 0, 0);
        var progress = SceneProgress("MockupProgress");
        var reset = SceneReset("MockupReset", () =>
        {
            if (canvas.IsDragging) return;
            CancelSmartMockupAnalysis(state);
            draft.Reset();
            state.Tool = MockupTool.Corners;
            state.Before = false;
            state.Outline = false;
            state.Status = null;
            RefreshSmartMockupPresentation();
        });
        var outline = PropertySwitch("Outline");
        outline.Name = "MockupOutline";
        outline.IsCheckedChanged += (_, _) =>
        {
            if (syncing) return;
            state.Outline = outline.IsChecked == true;
            ShowSmartMockupCanvas(state);
        };
        MockupMasking Mask() => draft.Current.Masking ?? new(false);
        var masking = PropertySwitch("Masking", showState: true);
        masking.Name = "MockupMasking";
        masking.IsCheckedChanged += (_, _) =>
        {
            if (!syncing && draft.SetMasking(Mask() with { Enabled = masking.IsChecked == true }))
                RepaintSmartMockup(state);
        };
        var maskColor = Parameter("Color", "MockupMaskColor", 0, 0, 100, "", (n, keep) => draft.SetMasking(Mask() with { Color = n / 100 }, keep));
        var maskDistance = Parameter("Distance", "MockupMaskDistance", 0, 0, 100, "", (n, keep) => draft.SetMasking(Mask() with { Distance = n / 100 }, keep));
        var maskOrientation = Parameter("Orientation", "MockupMaskOrientation", 0, 0, 100, "", (n, keep) => draft.SetMasking(Mask() with { Orientation = n / 100 }, keep));
        var maskHeader = SceneHeading("Masking");
        texture.Margin = new Thickness(0, 0, 0, 7);
        var maskRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 9, 0, 0) };
        AddAt(maskRow, maskHeader, 0);
        AddAt(maskRow, masking, 1);
        foreach (var (label, tool) in new[] { ("Hide with brush", MockupTool.Hide), ("Restore with brush", MockupTool.Reveal) })
        {
            var item = new MenuItem { Header = Locale.T(label) };
            item.Click += (_, _) => SetMockupTool(state, tool);
            more.Items.Add(item);
        }
        var preview = new MockupArtworkPreview { Name = "MockupArtworkPreview" };
        SetPropertiesHeading("Smart Mockup", Ui.Row(4, before, reset));
        body.Children.AddRange([preview, outline, choose, message, progress,
            size, angle, opacity, light, texture,
            ChoiceRow("Color", Ui.Segments(originalColor, foregroundColor)), ChoiceRow("Shape", modes),
            ChoiceRow("Sizing", Ui.Segments(fixedScreen, distanceScaled)),
            join, bend, arc, rim, maskRow, maskColor, maskDistance, maskOrientation, footer]);

        syncMockupProperties = () =>
        {
            syncing = true;
            var shape = draft.Current.Shape;
            var manual = state.Tool != MockupTool.PhotoSurface && draft.SurfaceKind != MockupSurfaceKind.PhotoSurface;
            var surface = manual ? draft.SurfaceKind : MockupSurfaceKind.PhotoSurface;
            SelectSceneButton(buttons[0], surface == MockupSurfaceKind.Flat && state.Tool != MockupTool.Plane);
            SelectSceneButton(buttons[1], state.Tool == MockupTool.Plane);
            SelectSceneButton(buttons[2], surface is MockupSurfaceKind.PhotoSurface or MockupSurfaceKind.Fabric);
            SelectSceneButton(originalColor, draft.Current.InkColor == null);
            SelectSceneButton(foregroundColor, draft.Current.InkColor != null);
            SelectSceneButton(fixedScreen, draft.Current.FixedScreenSize);
            SelectSceneButton(distanceScaled, !draft.Current.FixedScreenSize);
            choose.IsVisible = draft.Current.Content == null;
            size.IsEnabled = angle.IsEnabled = !(!manual && shape?.Photo == null) && draft.Current.Content != null;
            size.Value = (shape?.Photo?.ManualScale ?? draft.Current.ManualScale) * 100;
            angle.Value = shape?.Photo?.ManualAngle ?? draft.Current.ManualAngle;
            join.IsVisible = surface == MockupSurfaceKind.LinkedPlanes;
            bend.IsVisible = arc.IsVisible = rim.IsVisible = surface == MockupSurfaceKind.Cylinder;
            if (bend.IsVisible)
            {
                SelectSceneButton(horizontalBend, shape?.CylinderBendsVertically != true);
                SelectSceneButton(verticalBend, shape?.CylinderBendsVertically == true);
            }
            if (shape != null)
            {
                join.Value = shape.Join * 100;
                arc.Value = shape.Arc;
                rim.Value = shape.Rim * 100;
            }
            light.Value = draft.Current.Light * 100;
            texture.Value = draft.Current.SurfaceTexture * 100;
            opacity.Value = draft.Current.Opacity * 100;
            outline.IsChecked = state.Outline;
            var mask = Mask();
            masking.IsChecked = mask.Enabled;
            maskColor.IsEnabled = mask.Enabled;
            maskDistance.IsEnabled = maskOrientation.IsEnabled = mask.Enabled && draft.Current.Geometry != null;
            maskColor.Value = mask.Color * 100;
            maskDistance.Value = mask.Distance * 100;
            maskOrientation.Value = mask.Orientation * 100;
            preview.Update(draft.Current.Content?.Preview, (float)angle.Value, (float)size.Value / 100);
            coverage.IsVisible = shape?.Photo is { VisibilityVersion: 0 };
            coverage.IsEnabled = state.Analysis == null && (draft.Current.Geometry != null || MockupDepthAnalyzer.IsAvailable);
            linked.IsEnabled = draft.Current.Content != null;
            reset.IsEnabled = draft.IsCurrent;
            progress.IsVisible = state.Analysis != null;
            apply.IsEnabled = !progress.IsVisible && draft.CanApply && (manual || shape?.Photo != null);
            message.Text = Locale.T(state.Status ?? "");
            message.IsVisible = message.Text.Length > 0;
            before.IsChecked = state.Before;
            syncing = false;
        };
        syncMockupProperties();
    }
}
