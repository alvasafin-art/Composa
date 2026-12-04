using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private sealed record CameraSource(Guid? Id, bool Selection, string Label);
    internal readonly record struct CameraFrameProfile(double QueueMs, double PrepareMs, double RenderMs, double DisplayMs, double AdoptMs, int Width, bool Gesture);
    internal readonly record struct CameraQueueProfile(long Requested, long Published, int Replaced, int LiveFrames, int QualityFrames, int Pending);
    private sealed record CameraRenderRequest(SceneCameraEffect Effect, bool Gesture, int Generation, long Order, long Tick,
        RgbProfile DisplayProfile, bool ShowMissing, TaskCompletionSource<bool> Done);
    private sealed record CameraRendered(SceneCameraFrame Image, Document? Proxy, SKBitmap? GestureImage, SKBitmap? PinnedImage, float BackgroundDepthScale,
        double QueueMs, double PrepareMs, double RenderMs, double DisplayMs);
    private sealed class CameraWorkspace(SceneCameraDraft draft)
    {
        public SceneCameraDraft Draft { get; } = draft;
        public CameraCanvasTool Tool { get; set; }
        public bool OrbitMode { get; set; } = true;
        public SKPoint? LineStart { get; set; }
        public bool Before { get; set; }
        public bool GapsExpanded { get; set; }
        public bool CalibrationExpanded { get; set; }
        public bool ShowMissing { get; set; } = true;
        public string? Status { get; set; }
        public string? RepairModelKey { get; set; }
        public CancellationTokenSource? Repair { get; set; }
        public string? RepairStatus { get; set; }
        public SceneCameraEffect? RestoredEffect { get; set; }
        public SKBitmap? RestoredFrame { get; set; }
        public CancellationTokenSource? Analysis { get; set; }
        public CancellationTokenSource? Render { get; set; }
        public CameraRenderRequest? Pending { get; set; }
        public CameraRenderRequest? Active { get; set; }
        public bool Draining { get; set; }
        public bool Gesture { get; set; }
        public bool GestureChanged { get; set; }
        public bool Closed { get; set; }
        public int Generation { get; set; }
        public long Requested { get; set; }
        public long Published { get; set; }
        public int Replaced { get; set; }
        public int LiveFrames { get; set; }
        public int QualityFrames { get; set; }
        public Task<bool>? LatestFrame { get; set; }
        public Task<bool>? LatestAnalysis { get; set; }
        public SceneCameraPlan? Plan { get; set; }
        public SceneCameraPlan? GesturePlan { get; set; }
        public SceneCameraEffect? Displayed { get; set; }
        public bool DisplayedGesture { get; set; }
        public SKBitmap? PinnedDisplay { get; set; }
        public RgbProfile? PinnedProfile { get; set; }
        public float BackgroundDepthScale { get; set; } = 1;
        public SceneCameraEffect? PlanBasis { get; set; }
        public SceneCameraFrame? Frame { get; set; }
        public CameraFrameProfile Profile { get; set; }
    }

    private readonly Dictionary<EditorSession, CameraWorkspace> cameraWorkspaces = [];
    private bool reviewingCameraClose;
    private Action? syncCameraProperties;
    private Action? syncCameraToolbar;
    private CameraWorkspace? CameraFor(EditorSession? owner) =>
        owner != null && cameraWorkspaces.TryGetValue(owner, out var camera) ? camera : null;
    private CameraWorkspace? VisibleCamera => CameraFor(session);
    private bool CanStartCamera => session is { IsEditingChannel: false } && VisibleMockup == null && VisibleDepthEdit == null && VisibleHarmonize == null && VisibleSceneModel == null;

    private static string CameraTargetName(SceneCameraTarget target) => Locale.T(target switch
    {
        SceneCameraTarget.Background => "Background",
        SceneCameraTarget.Subject => "Object",
        _ => "Whole scene",
    });

    internal SceneCameraDraft? StartSceneCamera(bool analyze = true)
    {
        if (!CanStartCamera || session is not { } owner) return null;
        if (VisibleCamera is { } existing) { ShowSceneCameraProperties(); return existing.Draft; }
        if (!CommitWarp(owner)) return null;
        owner.CommitChannelControlEdit();
        canvas.CancelInteraction();
        owner.FinishText();
        var workspace = new CameraWorkspace(new SceneCameraDraft(owner)) { Tool = CameraCanvasTool.Orbit };
        cameraWorkspaces.Add(owner, workspace);
        ShowSceneCameraProperties();
        RefreshCameraPresentation();
        if (analyze) QueueCameraAnalysis(workspace);
        return workspace.Draft;
    }

    private void ShowSceneCameraProperties()
    {
        if (settings.CanvasOnly) SetCanvasOnly(false);
        var section = dock.Section("Properties");
        dock.SetVisible(section, true);
        dock.Activate(section);
        RebuildOptions();
        propertiesView.Offset = default;
    }

    private void UpdateCameraDock()
    {
        var compact = VisibleCamera != null;
        dock.SetTemporaryCollapse(dock.Section("Layers"), compact);
        dock.SetTemporaryCollapse(dock.Section("History"), compact);
    }

    private void SyncCamera()
    {
        syncCameraToolbar?.Invoke();
        syncCameraProperties?.Invoke();
    }

    private void RefreshCameraPresentation()
    {
        if (VisibleCamera is not { } workspace)
        {
            canvas.ShowCameraEdit(null);
            return;
        }
        layers.IsEnabled = false;
        history.IsEnabled = false;
        UpdateCameraDock();
        UpdateCameraOverlay(workspace);
        QueueCameraFrame(workspace);
    }

    private void UpdateCameraOverlay(CameraWorkspace camera, bool sync = true)
    {
        if (VisibleCamera != camera) return;
        var draft = camera.Draft;
        var pose = draft.Settings.For(draft.Settings.Target);
        var anchor = new SKPoint(pose.Anchor.X * draft.Source.Width, pose.Anchor.Y * draft.Source.Height);
        if (!camera.Before && draft.Ready)
            anchor = SceneCameraRenderer.ProjectAnchor(camera.Displayed ?? draft.Effect, draft.Settings.Target, camera.BackgroundDepthScale) ?? anchor;
        canvas.ShowCameraEdit(pose, camera.Tool, anchor, camera.LineStart,
            !camera.Before && camera.ShowMissing && !camera.DisplayedGesture && camera.RestoredEffect != (draft.Ready ? draft.Effect : null)
                ? camera.Frame?.Missing : null, draft.Source.Width, draft.Source.Height);
        if (sync) SyncCamera();
    }

    private void QueueCameraFrame(CameraWorkspace camera)
    {
        if (!camera.Draft.Ready || camera.Before)
        {
            DropCameraRequests(camera);
            camera.Displayed = null;
            canvas.ShowCameraGestureImage(null);
            camera.Draft.Parent.ShowMockupViewport(camera.Draft.Source);
            camera.LatestFrame = null;
            UpdateCameraOverlay(camera);
            return;
        }

        if (ShowRestoredCameraFrame(camera)) return;
        if (!camera.Draft.IsChanged && camera.Draft.Parent.Document.Layers.Any(layer => layer.Visible && layer.IsCameraRestoration))
        {
            DropCameraRequests(camera);
            if (VisibleCamera == camera) canvas.ShowCameraGestureImage(null);
            camera.Draft.Parent.ShowMockupViewport(camera.Draft.Parent.Document);
            camera.LatestFrame = null;
            UpdateCameraOverlay(camera);
            return;
        }
        if (camera.Pending is { } pending)
        {
            pending.Done.TrySetResult(false);
            camera.Replaced++;
        }
        var request = new CameraRenderRequest(camera.Draft.Effect, camera.Gesture, camera.Generation,
            ++camera.Requested, Stopwatch.GetTimestamp(), canvas.DisplayProfile, camera.ShowMissing,
            new(TaskCreationOptions.RunContinuationsAsynchronously));
        camera.Pending = request;
        camera.LatestFrame = request.Done.Task;
        if (camera.Active != null && (!request.Gesture || !camera.Active.Gesture))
            camera.Render?.Cancel();
        if (VisibleCamera == camera && !request.Gesture) SyncCamera();
        if (camera.Draining) return;
        camera.Draining = true;
        _ = DrainCameraFrames(camera);
    }

    private static void DropCameraRequests(CameraWorkspace camera)
    {
        camera.Generation++;
        camera.Render?.Cancel();
        if (camera.Pending is { } pending)
        {
            pending.Done.TrySetResult(false);
            camera.Replaced++;
        }
        camera.Pending = null;
    }

    private async Task DrainCameraFrames(CameraWorkspace camera)
    {
        try
        {
            while (camera.Pending is { } request)
            {
                camera.Pending = null;
                camera.Active = request;
                using var cancellation = new CancellationTokenSource();
                camera.Render = cancellation;
                SceneCameraFrame? frame = null;
                SKBitmap? display = null;
                var published = false;
                try
                {
                    var result = await Task.Run(() => RenderCameraFrame(camera, request, cancellation.Token));
                    frame = result.Image;
                    display = result.GestureImage;
                    // A drag can keep delivering input faster than it can paint. Present any
                    // completed frame from this live gesture in order. Once released, only
                    // the final quality request is eligible, even if a gesture frame finished.
                    if (VisibleCamera != camera || camera.Before || !camera.Draft.IsCurrent ||
                        camera.Generation != request.Generation ||
                        (request.Order != camera.Requested && !(request.Gesture && camera.Gesture)))
                        continue;
                    var adopt = Stopwatch.GetTimestamp();
                    if (request.Gesture)
                    {
                        canvas.ShowCameraGestureImage(display, result.PinnedImage, new CanvasView.CameraGesturePaint(request.Order, request.Tick));
                        display = null;
                        camera.LiveFrames++;
                    }
                    else
                    {
                        camera.Draft.Parent.ShowMockupViewport(result.Proxy);
                        canvas.ShowCameraGestureImage(null);
                        camera.QualityFrames++;
                    }
                    camera.Frame = frame;
                    camera.Displayed = request.Effect;
                    camera.DisplayedGesture = request.Gesture;
                    camera.BackgroundDepthScale = result.BackgroundDepthScale;
                    frame = null;
                    camera.Published = request.Order;
                    UpdateCameraOverlay(camera, sync: !request.Gesture);
                    camera.Profile = new(result.QueueMs, result.PrepareMs, result.RenderMs, result.DisplayMs,
                        Stopwatch.GetElapsedTime(adopt).TotalMilliseconds, result.Image.Image.Width, request.Gesture);
                    published = true;
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    if (VisibleCamera == camera && camera.Generation == request.Generation && request.Order == camera.Requested)
                    {
                        camera.Status = "Could not render this camera position.";
                        SyncCamera();
                    }
                    Trace.TraceWarning("Camera preview failed: {0}", error);
                }
                finally
                {
                    if (!published) camera.Replaced++;
                    camera.Render = null;
                    camera.Active = null;
                    frame?.Dispose();
                    display?.Dispose();
                    request.Done.TrySetResult(published);
                }
            }
        }
        finally
        {
            camera.Draining = false;
            if (camera.Closed) DisposeCameraPlans(camera);
            else if (VisibleCamera == camera) SyncCamera();
        }
    }

    private static CameraRendered RenderCameraFrame(CameraWorkspace camera, CameraRenderRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var prepare = Stopwatch.GetTimestamp();
        var basis = camera.PlanBasis;
        var effect = request.Effect;
        if (basis == null || !ReferenceEquals(basis.Map, effect.Map) ||
            !ReferenceEquals(basis.BackgroundMap, effect.BackgroundMap) ||
            basis.Settings.SubjectLayer != effect.Settings.SubjectLayer ||
            basis.Settings.SelectedPixels != effect.Settings.SelectedPixels ||
            !ReferenceEquals(basis.SubjectSelection, effect.SubjectSelection))
        {
            var next = SceneCameraRenderer.Prepare(camera.Draft.Source, effect, interactive: true, token);
            DisposeCameraPlans(camera);
            camera.Plan = next;
            camera.PlanBasis = effect;
        }
        var settled = camera.Plan!;
        // Warm the gesture source at analysis time, deriving it from the already
        // composited source rather than evaluating the layer tree a second time.
        camera.GesturePlan ??= settled.ForGesture(token);
        if (settled.HasPinned && settled.CanDrawPinnedSeparately &&
            (camera.PinnedDisplay == null || !request.DisplayProfile.Equals(camera.PinnedProfile)))
        {
            camera.PinnedDisplay = settled.RenderPinnedDisplay(request.DisplayProfile);
            camera.PinnedProfile = request.DisplayProfile;
        }
        var plan = request.Gesture ? camera.GesturePlan : settled;
        var draw = Stopwatch.GetTimestamp();
        var image = plan.Render(effect.Settings, effect.Fill, includeMissing: true, token);
        SKBitmap? display = null;
        try
        {
            Document? proxy = null;
            var composite = Stopwatch.GetTimestamp();
            SKBitmap? pinned = null;
            if (request.Gesture && (plan.CanDrawPinnedSeparately || image.Original))
            {
                display = SceneCameraPlan.DisplayGesture(image, request.DisplayProfile, request.ShowMissing);
                if (!image.Original) pinned = camera.PinnedDisplay;
            }
            else if (request.Gesture)
            {
                var width = image.Image.Width;
                display = Pixels.NewWorkingColor(width, image.Image.Height, ColorDepth.Eight, request.DisplayProfile);
                DocumentRenderer.Render(plan.Presentation(image), display, display.Info.Rect, new RenderView(width / (float)effect.Width, SKPoint.Empty));
                if (request.ShowMissing) SceneCameraPlan.MarkGestureCoverage(display, image);
            }
            else proxy = plan.Presentation(image);
            return new(image, proxy, display, pinned, settled.BackgroundDepthScale, Stopwatch.GetElapsedTime(request.Tick, prepare).TotalMilliseconds,
                Stopwatch.GetElapsedTime(prepare, draw).TotalMilliseconds, Stopwatch.GetElapsedTime(draw, composite).TotalMilliseconds,
                Stopwatch.GetElapsedTime(composite).TotalMilliseconds);
        }
        catch { image.Dispose(); display?.Dispose(); throw; }
    }

    private static void DisposeCameraPlans(CameraWorkspace camera)
    {
        camera.GesturePlan?.Dispose();
        camera.GesturePlan = null;
        camera.Plan?.Dispose();
        camera.Plan = null;
        camera.PlanBasis = null;
        // A published canvas operation can still own this immutable bitmap.
        camera.PinnedDisplay = null;
        camera.PinnedProfile = null;
    }


    internal Task<bool> WaitForSceneCameraPreview() => VisibleCamera?.LatestFrame ?? Task.FromResult(false);
    internal Task<bool> AnalyzeSceneCamera() => VisibleCamera is { } camera ? QueueCameraAnalysis(camera) : Task.FromResult(false);
    internal Task<bool> WaitForSceneCameraAnalysis() => VisibleCamera?.LatestAnalysis ?? Task.FromResult(false);
    private Task<bool> QueueCameraAnalysis(CameraWorkspace camera) => camera.LatestAnalysis = AnalyzeCamera(camera);
    internal CameraFrameProfile CameraProfile => VisibleCamera?.Profile ?? default;
    internal CameraQueueProfile CameraQueue => VisibleCamera is { } camera ? new(camera.Requested, camera.Published,
        camera.Replaced, camera.LiveFrames, camera.QualityFrames, camera.Pending != null ? 1 : 0) : default;
    internal SKBitmap? CopyCameraPreviewPixels() => VisibleCamera?.Frame?.Image.Copy();
    internal SceneCameraEffect? DisplayedSceneCamera => VisibleCamera?.Displayed;
    internal double CameraMissingFraction => VisibleCamera?.Frame?.MissingFraction ?? 0;

    private async Task<bool> AnalyzeCamera(CameraWorkspace camera)
    {
        camera.Analysis?.Cancel();
        using var cancellation = new CancellationTokenSource();
        camera.Analysis = cancellation;
        camera.Status = "Analyzing the photo on this device…";
        SyncCamera();
        var draft = camera.Draft;
        var subject = draft.Settings.SubjectLayer;
        try
        {
            var input = draft.Input(false);
            var eligible = draft.Source.AllLayers().Select(layer => layer.SceneDepth)
                .OfType<SceneDepthEffect>().Where(effect => effect.Registration.SourceLayer == null).Select(effect => effect.Map)
                .Prepend(draft.Map).OfType<MoGeMap>().Distinct().ToArray();
            var common = await CameraMap(input, eligible, cancellation.Token);
            MoGeMap? background = null;
            if (draft.HasSeparateBackdrop)
                background = await CameraMap(draft.Input(true), new[] { draft.BackgroundMap }.OfType<MoGeMap>().ToArray(), cancellation.Token);
            if (VisibleCamera != camera || camera.Analysis != cancellation || !draft.Adopt(common, background, subject)) return false;
            camera.Status = "Depth ready. Drag to change the shooting camera.";
            QueueCameraFrame(camera);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error)
        {
            if (camera.Analysis == cancellation)
                camera.Status = MoGeDepth.Available ? "Could not analyze the current depth source."
                    : "MoGe-2 is unavailable. Existing project maps remain editable.";
            System.Diagnostics.Trace.TraceWarning("Camera analysis failed: {0}", error);
            return false;
        }
        finally
        {
            if (camera.Analysis == cancellation) camera.Analysis = null;
            if (VisibleCamera == camera) SyncCamera();
        }
    }

    private async Task<MoGeMap> CameraMap(SceneDepthInput input, MoGeMap[] candidates, CancellationToken token)
    {
        if (candidates.Length != 0)
        {
            var stamp = await input.Fingerprint(token);
            if (candidates.FirstOrDefault(stamp.Matches) is { } map) return map;
        }
        return await input.Analyze(MockupDepthAnalyzer, token);
    }

    private void StopCameraWork(CameraWorkspace camera)
    {
        camera.Repair?.Cancel();
        camera.Analysis?.Cancel();
        camera.Analysis = null;
        camera.Gesture = false;
        DropCameraRequests(camera);
        camera.Draft.Parent.ShowMockupViewport(null);
        if (session == camera.Draft.Parent)
        {
            canvas.ShowCameraGestureImage(null);
            canvas.ShowCameraEdit(null);
        }
        camera.Frame = null;
        camera.Displayed = null;
    }

    private static bool CanApplyCamera(CameraWorkspace camera) => camera.Draft.Ready && camera.Analysis == null &&
        (camera.Draft.Settings.Target != SceneCameraTarget.Subject || camera.Draft.HasObject);

    private bool FinishSceneCamera(CameraWorkspace camera, bool apply)
    {
        if (canvas.IsDragging) return false;
        try
        {
            if (apply && (!CanApplyCamera(camera) || camera.Repair != null || !camera.Draft.Commit(
                camera.RestoredEffect == camera.Draft.Effect ? camera.RestoredFrame : null))) return false;
        }
        catch (Exception error) { ShowProblem(error.Message); return false; }
        cameraWorkspaces.Remove(camera.Draft.Parent);
        camera.Closed = true;
        StopCameraWork(camera);
        if (!camera.Draining) DisposeCameraPlans(camera);
        RefreshSmartMockupPresentation();
        RefreshDepthPresentation();
        UpdateCameraDock();
        RebuildOptions();
        return true;
    }

    private async Task<bool> ReviewCameraClose(CameraWorkspace camera)
    {
        if ((!camera.Draft.IsChanged && camera.RestoredFrame == null) || !camera.Draft.Ready) return FinishSceneCamera(camera, false);
        if (session != camera.Draft.Parent) SetSession(camera.Draft.Parent);
        var message = Ui.Label(Locale.T("Apply the camera changes before closing?"));
        message.MaxWidth = 410;
        message.TextWrapping = TextWrapping.Wrap;
        var dialog = new DialogWindow("Change Viewpoint", message, "Apply");
        bool? apply = null;
        var discard = Ui.TextButton("Discard Draft", () => { apply = false; dialog.Close(false); });
        ((StackPanel)((StackPanel)dialog.Content!).Children[1]).Children.Insert(0, discard);
        if (await dialog.Ask(this)) apply = true;
        return apply is { } keep && FinishSceneCamera(camera, keep);
    }

    private void ChangeCameraTarget(CameraWorkspace camera, SceneCameraTarget target)
    {
        camera.Draft.Target(target);
        camera.LineStart = null;
        UpdateCameraOverlay(camera);
    }

    private void ChangeCameraGesture(bool active)
    {
        if (VisibleCamera is not { } camera || camera.Gesture == active) return;
        camera.Gesture = active;
        if (active) camera.GestureChanged = false;
        else if (camera.GestureChanged)
        {
            DropCameraRequests(camera);
            QueueCameraFrame(camera);
        }
    }

    private void ChangeCameraPose(SceneCameraPose pose)
    {
        if (VisibleCamera is not { } camera) return;
        var target = camera.Draft.Settings.Target;
        var former = camera.Draft.Settings.For(target);
        camera.Draft.SetPose(target, pose);
        if (former == camera.Draft.Settings.For(target)) return;
        camera.Repair?.Cancel();
        camera.RepairStatus = null;
        if (camera.Gesture && !camera.GestureChanged)
        {
            camera.GestureChanged = true;
            DropCameraRequests(camera);
        }
        if (!camera.Gesture) UpdateCameraOverlay(camera);
        QueueCameraFrame(camera);
    }

    private void ChooseCameraTool(CameraWorkspace camera, CameraCanvasTool tool)
    {
        camera.Tool = tool;
        if (tool is CameraCanvasTool.Move or CameraCanvasTool.Orbit) camera.OrbitMode = tool == CameraCanvasTool.Orbit;
        camera.LineStart = null;
        camera.Before = tool is not (CameraCanvasTool.Move or CameraCanvasTool.Orbit);
        RefreshCameraPresentation();
    }

    private void SetCameraPoint(SKPoint normalized)
    {
        if (VisibleCamera is not { } camera) return;
        var target = camera.Draft.Settings.Target;
        var pose = camera.Draft.Settings.For(target);
        if (camera.Tool == CameraCanvasTool.Anchor)
        {
            camera.Draft.SetPose(target, pose with { Anchor = normalized });
            ChooseCameraTool(camera, CameraCanvasTool.Orbit);
            return;
        }
        if (camera.LineStart is not { } start)
        {
            camera.LineStart = normalized;
            UpdateCameraOverlay(camera);
            return;
        }

        var line = new SceneImageLine(start, normalized);
        var cal = pose.Calibration;
        cal = camera.Tool switch
        {
            CameraCanvasTool.Horizon => cal with { Horizon = line },
            CameraCanvasTool.VanishFirstA => cal with { FirstA = line },
            CameraCanvasTool.VanishFirstB => cal with { FirstB = line },
            CameraCanvasTool.VanishSecondA => cal with { SecondA = line },
            CameraCanvasTool.VanishSecondB => cal with { SecondB = line },
            CameraCanvasTool.Measure => cal with { KnownSegment = line },
            _ => cal,
        };
        camera.Draft.SetPose(target, pose with { Calibration = cal });
        camera.LineStart = null;
        UpdateCameraOverlay(camera);
    }

    private async Task PickCameraFill(CameraWorkspace camera)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Locale.T("Fill from another photo"), AllowMultiple = false, FileTypeFilter = [ImageType]
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path || VisibleCamera != camera) return;
        await ImportCameraFill(camera, path);
    }

    internal Task<bool> ImportSceneCameraFill(string path) =>
        VisibleCamera is { } camera ? ImportCameraFill(camera, path) : Task.FromResult(false);

    private async Task<bool> ImportCameraFill(CameraWorkspace camera, string path)
    {
        try
        {
            var bitmap = await Task.Run(() => ImageFiles.Load(path, preserveProfile: true));
            if (VisibleCamera != camera || !camera.Draft.IsCurrent) { bitmap.Dispose(); return false; }
            camera.Draft.SetFill(bitmap);
            camera.Before = false;
            RebuildOptions();
            QueueCameraFrame(camera);
            return true;
        }
        catch (Exception error) { ShowProblem(error.Message); return false; }
    }

    private async Task ExportCameraMask(CameraWorkspace camera)
    {
        if (!camera.Draft.Ready) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Locale.T("Export missing areas mask"), SuggestedFileName = "camera-missing-areas.png",
            DefaultExtension = "png", FileTypeChoices = [new("PNG image") { Patterns = ["*.png"] }],
        });
        if (file?.TryGetLocalPath() is not { } path || VisibleCamera != camera || !camera.Draft.Ready) return;
        var input = camera.Draft.Source.Clone();
        input.SceneCamera = camera.Draft.Effect;
        try
        {
            await Task.Run(() =>
            {
                using var mask = SceneCameraRenderer.ExportMissing(input);
                using var encoded = mask.Encode(SKEncodedImageFormat.Png, 100) ?? throw new IOException("Could not encode the mask.");
                using var output = File.Create(path);
                encoded.SaveTo(output);
            });
            ShowNote("Exported the missing areas mask.");
        }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    private void BuildCameraToolbar(StackPanel row, CameraWorkspace camera)
    {
        var syncing = false;
        var target = Ui.Combo(Enum.GetValues<SceneCameraTarget>(), camera.Draft.Settings.Target, CameraTargetName, value =>
        {
            if (!syncing) ChangeCameraTarget(camera, value);
        }, 130);
        target.Name = "CameraToolbarTarget";
        var apply = Ui.TextButton("Apply", () => FinishSceneCamera(camera, true), accent: true);
        apply.Name = "CameraApply";
        var cancel = Flat("Cancel", () => FinishSceneCamera(camera, false));
        cancel.Name = "CameraCancel";
        row.Children.AddRange([Ui.Label(Locale.T("Change Viewpoint"), weight: FontWeight.SemiBold), target,
            Flat("Properties", ShowSceneCameraProperties), cancel, apply]);
        syncCameraToolbar = () =>
        {
            syncing = true;
            target.SelectedIndex = (int)camera.Draft.Settings.Target;
            apply.IsEnabled = CanApplyCamera(camera) && camera.Repair == null;
            syncing = false;
        };
        syncCameraToolbar();
    }

    private void BuildCameraProperties(StackPanel body, CameraWorkspace camera)
    {
        var draft = camera.Draft;
        var syncing = false;
        var fields = new List<(SliderField Field, Func<SceneCameraPose, float> Read)>();
        SceneCameraPose Pose() => draft.Settings.For(draft.Settings.Target);
        SceneCameraProjection? Projection()
        {
            var map = draft.Settings.Target == SceneCameraTarget.Background ? draft.BackgroundMap ?? draft.Map : draft.Map;
            return map == null ? null : new SceneCameraProjection(map, draft.Source.Width, draft.Source.Height, Pose());
        }
        Button Button(string title, string id, Action action) => SceneButton(title, action, id);
        Control Pair(Control first, Control second) => ScenePair(first, second);
        void AddSlider(Panel panel, string name, string id, double min, double max, Func<SceneCameraPose, float> read,
            Func<SceneCameraPose, float, SceneCameraPose> update, double step = 1, string format = "0", string unit = "")
        {
            var field = Ui.SliderField(name, read(Pose()), min, max, n =>
            {
                if (!syncing) ChangeCameraPose(update(Pose(), (float)n));
            }, step, format, width: 240);
            field.Name = id;
            field.ScrubStateChanged += ChangeCameraGesture;
            UseSceneSlider(field, unit);
            panel.Children.Add(field);
            fields.Add((field, read));
        }
        (Button Header, TextBlock Title, StackPanel Body) Group(string key, string caption, bool opened, Action<bool> changed)
        {
            var panel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 5, 0, 0), IsVisible = opened };
            var title = SceneSection(caption);
            title.Margin = new Thickness(0);
            var glyph = Ui.Label(opened ? "−" : "+", Palette.Secondary, 14);
            glyph.HorizontalAlignment = HorizontalAlignment.Right;
            var header = new Button
            {
                Name = key, Padding = new Thickness(0), MinHeight = 23, MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = ScenePair(title, glyph, "*,Auto"), Background = Brushes.Transparent
            };
            header.Classes.Add("flat");
            header.Click += (_, _) =>
            {
                panel.IsVisible = !panel.IsVisible;
                glyph.Text = panel.IsVisible ? "−" : "+";
                changed(panel.IsVisible);
            };
            body.Children.Add(Ui.Column(0, header, panel));
            return (header, title, panel);
        }

        var sources = new List<CameraSource> { new(null, false, Locale.T("No separate object")) };
        if (draft.CanUseSelection) sources.Add(new(null, true, Locale.T("Selected pixels")));
        sources.AddRange(draft.CandidateLayers.Select(layer => new CameraSource(layer.Id, false, layer.Name)));
        var source = Ui.Combo(sources, sources.FirstOrDefault(item => item.Id == draft.Settings.SubjectLayer && item.Selection == draft.Settings.SelectedPixels) ?? sources[0],
            item => item.Label, item =>
            {
                if (syncing || item == null) return;
                draft.SetObject(item.Id, item.Selection);
                if (draft.HasObject) draft.Target(SceneCameraTarget.Subject);
                UpdateCameraOverlay(camera);
                QueueCameraFrame(camera);
                QueueCameraAnalysis(camera);
            }, double.NaN);
        source.Name = "CameraObjectSource";
        source.HorizontalAlignment = HorizontalAlignment.Stretch;
        var status = Ui.Label("", Palette.Secondary, 11);
        status.TextWrapping = TextWrapping.Wrap;
        var estimate = Ui.Label("", Palette.Secondary, 11);
        estimate.TextWrapping = TextWrapping.Wrap;
        var before = SceneComparison("CameraBefore", () => { camera.Before = !camera.Before; QueueCameraFrame(camera); });
        var planet = Button("Set anchor", "CameraAnchor", () => ChooseCameraTool(camera, CameraCanvasTool.Anchor));
        var move = Button("Shift camera", "CameraMoveMode", () => ChooseCameraTool(camera, CameraCanvasTool.Move));
        var rotate = Button("Around anchor", "CameraOrbitMode", () => ChooseCameraTool(camera, CameraCanvasTool.Orbit));
        var analysis = SceneIcon(new Icons.Icon("M20 7v5h-5 M20 12a8 8 0 1 0-2.3 5.7"), "Analyze again", "CameraAnalyze", () =>
        {
            if (camera.Analysis == null) QueueCameraAnalysis(camera);
            else
            {
                camera.Analysis.Cancel();
                camera.Analysis = null;
                camera.Status = "Depth analysis canceled.";
                SyncCamera();
            }
        });
        var progress = SceneProgress("CameraProgress");
        var reset = SceneReset("CameraReset", () =>
        {
            if (canvas.IsDragging) return;
            camera.Analysis?.Cancel();
            camera.Repair?.Cancel();
            camera.Analysis = null;
            camera.RestoredEffect = null;
            camera.RestoredFrame = null;
            camera.RepairStatus = null;
            camera.Status = null;
            camera.Tool = CameraCanvasTool.Orbit;
            camera.OrbitMode = true;
            camera.LineStart = null;
            camera.Before = false;
            draft.Reset();
            DropCameraRequests(camera);
            RebuildOptions();
            if (!draft.Ready || draft.HasSeparateBackdrop && draft.BackgroundMap == null) QueueCameraAnalysis(camera);
            else UpdateCameraOverlay(camera);
            QueueCameraFrame(camera);
        });
        body.Children.AddRange([SceneHeading("Viewpoint", before, reset, analysis), SceneSection("Camera mode"), Pair(rotate, move), status, progress]);

        var translations = new StackPanel { Spacing = 3, Margin = new Thickness(0, 6, 0, 0) };
        AddSlider(translations, "Left / right", "CameraX", -45, 45, p => p.X * 100, (p, n) => p with { X = n / 100 }, unit: "%");
        AddSlider(translations, "Up / down", "CameraY", -45, 45, p => p.Y * 100, (p, n) => p with { Y = n / 100 }, unit: "%");
        AddSlider(translations, "Back / forward", "CameraZ", -45, 45, p => p.Z * 100, (p, n) => p with { Z = n / 100 }, unit: "%");
        var keep = Button("Dolly Zoom", "CameraKeepSize", () =>
        { if (!syncing) ChangeCameraPose(Pose() with { KeepSize = !Pose().KeepSize }); });
        var rotation = new StackPanel { Spacing = 3, Margin = new Thickness(0, 6, 0, 0) };
        AddSlider(rotation, "Left / right", "CameraYaw", -35, 35, p => p.Yaw, (p, n) => p with { Yaw = n }, .2, "0.0", "°");
        AddSlider(rotation, "Up / down", "CameraPitch", -35, 35, p => p.Pitch, (p, n) => p with { Pitch = n }, .2, "0.0", "°");
        AddSlider(rotation, "Frame tilt", "CameraRoll", -35, 35, p => p.Roll, (p, n) => p with { Roll = n }, .2, "0.0", "°");
        var lens = new StackPanel { Spacing = 3 };
        body.Children.AddRange([translations, rotation, lens, SceneSection("Anchor and scale"), SceneButtons(planet, keep)]);
        AddSlider(lens, "Field of view", "CameraLens", 6, 170, _ => Projection()?.Angle ?? 60, (p, n) =>
        {
            var cameraProjection = Projection();
            if (cameraProjection == null) return p;
            var desiredFocal = draft.Source.Width / (2 * MathF.Tan(n * MathF.PI / 360));
            return p with { Lens = p.Lens * desiredFocal / cameraProjection.DestinationFocal };
        }, .5, "0.0", "°");
        var gapsGroup = Group("CameraGapsSection", "Edge gaps", camera.GapsExpanded, value => camera.GapsExpanded = value);
        var calibrationGroup = Group("CameraCalibrationSection", "Camera calibration", camera.CalibrationExpanded, value => camera.CalibrationExpanded = value);
        var calibration = calibrationGroup.Body;
        calibration.Children.AddRange([Ui.Label(Locale.T("Object source")), source, estimate]);
        var hint = Ui.Label(Locale.T("Mark two endpoints on the original image for each guide."), Palette.Secondary, 11);
        hint.TextWrapping = TextWrapping.Wrap;
        calibration.Children.Add(hint);
        calibration.Children.Add(Button("Mark horizon", "CameraHorizon", () => ChooseCameraTool(camera, CameraCanvasTool.Horizon)));
        calibration.Children.Add(Ui.Row(6, SceneSection("Direction 1"),
            Button("Line A", "CameraFirstA", () => ChooseCameraTool(camera, CameraCanvasTool.VanishFirstA)),
            Button("Line B", "CameraFirstB", () => ChooseCameraTool(camera, CameraCanvasTool.VanishFirstB))));
        calibration.Children.Add(Ui.Row(6, SceneSection("Direction 2"),
            Button("Line A", "CameraSecondA", () => ChooseCameraTool(camera, CameraCanvasTool.VanishSecondA)),
            Button("Line B", "CameraSecondB", () => ChooseCameraTool(camera, CameraCanvasTool.VanishSecondB))));
        calibration.Children.Add(Button("Mark known segment", "CameraMeasure", () => ChooseCameraTool(camera, CameraCanvasTool.Measure)));
        AddSlider(calibration, "Known length · m", "CameraKnownMetres", .01, 100, p => p.Calibration.KnownMetres,
            (p, n) => p with { Calibration = p.Calibration with { KnownMetres = n } }, .01, "0.00");
        calibration.Children.Add(Button("Clear calibration", "CameraClearCalibration", () => ChangeCameraPose(Pose() with { Calibration = new() })));

        var gaps = gapsGroup.Body;
        var show = Ui.Check("Show missing areas on canvas", camera.ShowMissing, value =>
        { camera.ShowMissing = value; UpdateCameraOverlay(camera); });
        show.Name = "CameraShowMissing";
        var reduce = Button("Reduce movement", "CameraReduce", () => ChangeCameraPose(Pose().Reduced()));
        var saveMask = Button("Export mask", "CameraExportMask", () => _ = ExportCameraMask(camera));
        gaps.Children.AddRange([SceneButtons(reduce, Button("Fill from photo", "CameraFill", () => _ = PickCameraFill(camera)), saveMask), show]);
        if (draft.Fill != null)
        {
            void FillSlider(string name, double min, double max, float current, Action<float> set)
            {
                var slider = Ui.SliderField(name, current, min, max, value => { set((float)value); QueueCameraFrame(camera); });
                slider.Width = double.NaN;
                slider.HorizontalAlignment = HorizontalAlignment.Stretch;
                gaps.Children.Add(slider);
            }
            FillSlider("Fill horizontal · %", -100, 100, draft.Settings.FillX * 100, n => draft.SetFillPlacement(n / 100, draft.Settings.FillY, draft.Settings.FillScale));
            FillSlider("Fill vertical · %", -100, 100, draft.Settings.FillY * 100, n => draft.SetFillPlacement(draft.Settings.FillX, n / 100, draft.Settings.FillScale));
            FillSlider("Fill scale · %", 30, 300, draft.Settings.FillScale * 100, n => draft.SetFillPlacement(draft.Settings.FillX, draft.Settings.FillY, n / 100));
            gaps.Children.Add(Button("Remove fill photo", "CameraRemoveFill", () => { draft.SetFill(null); RebuildOptions(); QueueCameraFrame(camera); }));
        }

        var (repair, syncRepair) = BuildCameraRepair(camera);
        var repairStatus = Ui.Label("", Palette.Secondary, 11);
        var apply = SceneButton("Apply", () => FinishSceneCamera(camera, true), "CameraApplyProperties", accent: true);
        body.Children.AddRange([repairStatus, repair, ScenePair(SceneButton("Cancel", () => FinishSceneCamera(camera, false), "CameraCancelProperties"), apply, "2*,3*")]);

        syncCameraProperties = () =>
        {
            syncing = true;
            var pose = Pose();
            var target = draft.Settings.Target;
            source.SelectedIndex = sources.FindIndex(item => item.Id == draft.Settings.SubjectLayer && item.Selection == draft.Settings.SelectedPixels);
            foreach (var (field, read) in fields) field.Value = read(pose);
            syncing = false;
            planet.IsEnabled = saveMask.IsEnabled = draft.Ready;
            planet.Classes.Set("accent", camera.Tool == CameraCanvasTool.Anchor);
            SelectSceneButton(keep, pose.KeepSize);
            SelectSceneButton(move, !camera.OrbitMode);
            SelectSceneButton(rotate, camera.OrbitMode);
            translations.IsVisible = !camera.OrbitMode;
            rotation.IsVisible = camera.OrbitMode;
            SceneComparisonState(before, camera.Before);
            Locale.Tip(analysis, camera.Analysis == null ? "Analyze again" : "Cancel analysis");
            var rendering = !camera.Gesture && camera.LatestFrame is { IsCompleted: false };
            progress.IsVisible = camera.Analysis != null || camera.Repair != null || rendering;
            canvas.CameraEditBusy = !draft.Ready || camera.Analysis != null || camera.Repair != null;
            reset.IsEnabled = draft.IsCurrent;
            status.Text = Locale.T(!draft.IsCurrent ? "The document changed. Reopen the camera edit."
                : target == SceneCameraTarget.Subject && !draft.HasObject ? "Choose an object layer or select its pixels."
                : camera.Analysis != null || !draft.Ready ? camera.Status ?? "Analyze depth to preview the camera."
                : camera.Repair != null ? "Restoring viewpoint…"
                : rendering ? "Updating preview…" : "");
            status.IsVisible = status.Text.Length > 0;
            var projection = Projection();
            gapsGroup.Title.Text = camera.Frame == null ? SceneLabel("Edge gaps") :
                $"{SceneLabel("Edge gaps")} ({camera.Frame.MissingFraction:P1})";
            calibrationGroup.Title.Text = projection == null ? SceneLabel("Camera calibration") :
                $"{SceneLabel("Camera calibration")} ({projection.SourceAngle:0.0}°)";
            Avalonia.Automation.AutomationProperties.SetName(gapsGroup.Header, gapsGroup.Title.Text);
            Avalonia.Automation.AutomationProperties.SetName(calibrationGroup.Header, calibrationGroup.Title.Text);
            repairStatus.Text = Locale.T(camera.RestoredEffect == (draft.Ready ? draft.Effect : null) ? camera.RepairStatus ?? "" : "");
            repairStatus.IsVisible = repairStatus.Text.Length > 0;
            apply.IsEnabled = CanApplyCamera(camera) && camera.Repair == null;
            syncRepair();
            estimate.Text = projection == null ? "" : string.Format(Locale.T(projection.UsedLinesForFocal
                ? "Source · {0:0.0}° from guides" : "Estimated source · {0:0.0}° horizontal"), projection.SourceAngle);
            if (projection?.MetresPerDepth is { } units)
                estimate.Text += "\n" + string.Format(Locale.T("Anchor depth from known size · {0:0.00} m"), units * projection.AnchorDepth);
        };
        syncCameraProperties();
    }
}
