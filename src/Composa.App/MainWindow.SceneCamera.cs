using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Composa.App.Controls;
using Composa.App.Dialogs;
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
    private sealed class CameraWorkspace(SceneCameraDraft draft)
    {
        public SceneCameraDraft Draft { get; } = draft;
        public CameraCanvasTool Tool { get; set; }
        public SKPoint? LineStart { get; set; }
        public bool Before { get; set; }
        public bool ShowMissing { get; set; } = true;
        public string? Status { get; set; }
        public CancellationTokenSource? Analysis { get; set; }
        public CancellationTokenSource? Render { get; set; }
        public readonly SemaphoreSlim RenderGate = new(1);
        public Task<bool>? LatestFrame { get; set; }
        public Task<bool>? LatestAnalysis { get; set; }
        public SceneCameraPlan? Plan { get; set; }
        public SceneCameraEffect? PlanBasis { get; set; }
        public SceneCameraFrame? Frame { get; set; }
    }

    private readonly Dictionary<EditorSession, CameraWorkspace> cameraWorkspaces = [];
    private bool reviewingCameraClose;
    private Action? syncCameraProperties;
    private Action? syncCameraToolbar;
    private CameraWorkspace? CameraFor(EditorSession? owner) =>
        owner != null && cameraWorkspaces.TryGetValue(owner, out var camera) ? camera : null;
    private CameraWorkspace? VisibleCamera => CameraFor(session);
    private bool CanStartCamera => session is { IsEditingChannel: false } && VisibleMockup == null && VisibleDepthEdit == null;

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
        var workspace = new CameraWorkspace(new SceneCameraDraft(owner));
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
        var compact = VisibleCamera != null && Bounds.Height < 760;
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

    private void UpdateCameraOverlay(CameraWorkspace camera)
    {
        if (VisibleCamera != camera) return;
        var draft = camera.Draft;
        var pose = draft.Settings.For(draft.Settings.Target);
        var anchor = new SKPoint(pose.Anchor.X * draft.Source.Width, pose.Anchor.Y * draft.Source.Height);
        if (!camera.Before && draft.Map is { } map)
        {
            var basis = draft.Settings.Target == SceneCameraTarget.Background ? draft.BackgroundMap ?? map : map;
            var projection = new SceneCameraProjection(basis, draft.Source.Width, draft.Source.Height, pose);
            anchor = projection.Project(anchor, projection.AnchorDepth) ?? anchor;
        }
        canvas.ShowCameraEdit(pose, camera.Tool, anchor, camera.LineStart,
            !camera.Before && camera.ShowMissing ? camera.Frame?.Missing : null, draft.Source.Width, draft.Source.Height);
        SyncCamera();
    }

    private void QueueCameraFrame(CameraWorkspace camera)
    {
        camera.Render?.Cancel();
        if (!camera.Draft.Ready || camera.Before)
        {
            camera.Draft.Parent.ShowMockupViewport(camera.Draft.Source);
            camera.LatestFrame = null;
            UpdateCameraOverlay(camera);
            return;
        }
        var cancellation = new CancellationTokenSource();
        camera.Render = cancellation;
        camera.LatestFrame = GenerateCameraFrame(camera, camera.Draft.Effect, cancellation);
    }

    private async Task<bool> GenerateCameraFrame(CameraWorkspace camera, SceneCameraEffect effect, CancellationTokenSource cancellation)
    {
        SceneCameraFrame? frame = null;
        try
        {
            var result = await Task.Run(async () =>
            {
                await camera.RenderGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
                try
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var basis = camera.PlanBasis;
                    if (basis == null || !ReferenceEquals(basis.Map, effect.Map) ||
                        !ReferenceEquals(basis.BackgroundMap, effect.BackgroundMap) ||
                        basis.Settings.SubjectLayer != effect.Settings.SubjectLayer ||
                        basis.Settings.SelectedPixels != effect.Settings.SelectedPixels ||
                        !ReferenceEquals(basis.SubjectSelection, effect.SubjectSelection))
                    {
                        var next = SceneCameraRenderer.Prepare(camera.Draft.Source, effect, interactive: true, cancellation.Token);
                        camera.Plan?.Dispose();
                        camera.Plan = next;
                        camera.PlanBasis = effect;
                    }
                    var image = camera.Plan!.Render(effect.Settings, effect.Fill, includeMissing: true, cancellation.Token);
                    return (image, camera.Plan.Presentation(image));
                }
                finally { camera.RenderGate.Release(); }
            });
            frame = result.image;
            if (VisibleCamera != camera || camera.Render != cancellation || camera.Before || !camera.Draft.IsCurrent)
                return false;
            camera.Draft.Parent.ShowMockupViewport(result.Item2);
            // A captured Skia overlay may still reference the previous mask. Let its native owners retire with it.
            camera.Frame = frame;
            frame = null;
            UpdateCameraOverlay(camera);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error)
        {
            if (camera.Render == cancellation)
            {
                camera.Status = "Could not render this camera position.";
                SyncCamera();
            }
            System.Diagnostics.Trace.TraceWarning("Camera preview failed: {0}", error);
            return false;
        }
        finally
        {
            if (camera.Render == cancellation) camera.Render = null;
            cancellation.Dispose();
            frame?.Dispose();
        }
    }

    internal Task<bool> WaitForSceneCameraPreview() => VisibleCamera?.LatestFrame ?? Task.FromResult(false);
    internal Task<bool> AnalyzeSceneCamera() => VisibleCamera is { } camera ? QueueCameraAnalysis(camera) : Task.FromResult(false);
    internal Task<bool> WaitForSceneCameraAnalysis() => VisibleCamera?.LatestAnalysis ?? Task.FromResult(false);
    private Task<bool> QueueCameraAnalysis(CameraWorkspace camera) => camera.LatestAnalysis = AnalyzeCamera(camera);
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
        camera.Analysis?.Cancel();
        camera.Analysis = null;
        camera.Render?.Cancel();
        camera.Render = null;
        camera.Draft.Parent.ShowMockupViewport(null);
        if (session == camera.Draft.Parent) canvas.ShowCameraEdit(null);
        camera.Frame = null;
    }

    private async Task DisposeCameraPlan(CameraWorkspace camera)
    {
        await camera.RenderGate.WaitAsync().ConfigureAwait(false);
        try { camera.Plan?.Dispose(); camera.Plan = null; camera.PlanBasis = null; }
        finally { camera.RenderGate.Release(); }
    }

    private static bool CanApplyCamera(CameraWorkspace camera) => camera.Draft.Ready && camera.Analysis == null &&
        (camera.Draft.Settings.Target != SceneCameraTarget.Subject || camera.Draft.HasObject);

    private bool FinishSceneCamera(CameraWorkspace camera, bool apply)
    {
        if (canvas.IsDragging) return false;
        try { if (apply && (!CanApplyCamera(camera) || !camera.Draft.Commit())) return false; }
        catch (Exception error) { ShowProblem(error.Message); return false; }
        cameraWorkspaces.Remove(camera.Draft.Parent);
        StopCameraWork(camera);
        _ = DisposeCameraPlan(camera);
        RefreshSmartMockupPresentation();
        RefreshDepthPresentation();
        UpdateCameraDock();
        RebuildOptions();
        return true;
    }

    private async Task<bool> ReviewCameraClose(CameraWorkspace camera)
    {
        if (!camera.Draft.IsChanged || !camera.Draft.Ready) return FinishSceneCamera(camera, false);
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

    private void ChangeCameraPose(SceneCameraPose pose)
    {
        if (VisibleCamera is not { } camera) return;
        camera.Draft.SetPose(camera.Draft.Settings.Target, pose);
        UpdateCameraOverlay(camera);
        QueueCameraFrame(camera);
    }

    private void ChooseCameraTool(CameraWorkspace camera, CameraCanvasTool tool)
    {
        camera.Tool = tool;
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
        var before = Flat("Before", () => { camera.Before = !camera.Before; QueueCameraFrame(camera); });
        before.Name = "CameraToolbarBefore";
        var apply = Ui.TextButton("Apply", () => FinishSceneCamera(camera, true), accent: true);
        apply.Name = "CameraApply";
        var cancel = Flat("Cancel", () => FinishSceneCamera(camera, false));
        cancel.Name = "CameraCancel";
        row.Children.AddRange([Ui.Label(Locale.T("Change Viewpoint"), weight: FontWeight.SemiBold), target, before,
            Flat("Properties", ShowSceneCameraProperties), cancel, apply]);
        syncCameraToolbar = () =>
        {
            syncing = true;
            target.SelectedIndex = (int)camera.Draft.Settings.Target;
            before.Content = Locale.T(camera.Before ? "After" : "Before");
            apply.IsEnabled = CanApplyCamera(camera);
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
        Button Button(string title, string id, Action action)
        {
            var control = Ui.TextButton(title, action);
            control.Name = id;
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            return control;
        }
        Control Pair(Control first, Control second)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 5 };
            grid.Children.Add(first);
            Grid.SetColumn(second, 1);
            grid.Children.Add(second);
            return grid;
        }
        void AddSlider(Panel panel, string name, string id, double min, double max, Func<SceneCameraPose, float> read,
            Func<SceneCameraPose, float, SceneCameraPose> update, double step = 1, string format = "0")
        {
            var field = Ui.SliderField(name, read(Pose()), min, max, n =>
            {
                if (!syncing) ChangeCameraPose(update(Pose(), (float)n));
            }, step, format, width: 240);
            field.Name = id;
            field.Width = double.NaN;
            field.HorizontalAlignment = HorizontalAlignment.Stretch;
            panel.Children.Add(field);
            fields.Add((field, read));
        }
        Expander Group(string caption, bool opened, params Control[] items)
        {
            var panel = new StackPanel { Spacing = 5 };
            panel.Children.AddRange(items);
            var expander = new Expander { Header = Locale.T(caption), IsExpanded = opened, Content = panel,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            body.Children.Add(expander);
            return expander;
        }

        var targets = Enum.GetValues<SceneCameraTarget>();
        var scope = Ui.Combo(targets, draft.Settings.Target, CameraTargetName, value =>
        { if (!syncing) ChangeCameraTarget(camera, value); }, double.NaN);
        scope.Name = "CameraTarget";
        scope.HorizontalAlignment = HorizontalAlignment.Stretch;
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
        var planet = Button("Set anchor", "CameraAnchor", () => ChooseCameraTool(camera, CameraCanvasTool.Anchor));
        var move = Button("Drag camera", "CameraMoveMode", () => ChooseCameraTool(camera, CameraCanvasTool.Move));
        var rotate = Button("Orbit anchor", "CameraOrbitMode", () => ChooseCameraTool(camera, CameraCanvasTool.Orbit));
        var analysis = Button("Analyze again", "CameraAnalyze", () =>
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
        body.Children.AddRange([Ui.Label(Locale.T("Change Viewpoint"), weight: FontWeight.SemiBold),
            Ui.Label(Locale.T("Camera target")), scope, Ui.Label(Locale.T("Object source")), source,
            Pair(analysis, planet), status, estimate, Pair(move, rotate)]);

        var translations = (StackPanel)Group("Camera movement", true).Content!;
        AddSlider(translations, "Left / right · % depth", "CameraX", -45, 45, p => p.X * 100, (p, n) => p with { X = n / 100 });
        AddSlider(translations, "Up / down · % depth", "CameraY", -45, 45, p => p.Y * 100, (p, n) => p with { Y = n / 100 });
        AddSlider(translations, "Back / forward · % depth", "CameraZ", -45, 45, p => p.Z * 100, (p, n) => p with { Z = n / 100 });
        var keep = Ui.Check("Keep size in frame (dolly zoom)", Pose().KeepSize, value =>
        { if (!syncing) ChangeCameraPose(Pose() with { KeepSize = value }); });
        keep.Name = "CameraKeepSize";
        translations.Children.Add(keep);
        var rotation = (StackPanel)Group("Rotation around anchor", false).Content!;
        AddSlider(rotation, "Yaw · °", "CameraYaw", -35, 35, p => p.Yaw, (p, n) => p with { Yaw = n }, .2, "0.0");
        AddSlider(rotation, "Pitch · °", "CameraPitch", -35, 35, p => p.Pitch, (p, n) => p with { Pitch = n }, .2, "0.0");
        AddSlider(rotation, "Roll · °", "CameraRoll", -35, 35, p => p.Roll, (p, n) => p with { Roll = n }, .2, "0.0");
        var lens = (StackPanel)Group("Camera lens", true).Content!;
        AddSlider(lens, "Horizontal view · °", "CameraLens", 6, 170, _ => Projection()?.Angle ?? 60, (p, n) =>
        {
            var cameraProjection = Projection();
            if (cameraProjection == null) return p;
            var desiredFocal = draft.Source.Width / (2 * MathF.Tan(n * MathF.PI / 360));
            return p with { Lens = p.Lens * desiredFocal / cameraProjection.DestinationFocal };
        }, .5, "0.0");
        var calibration = (StackPanel)Group("Refine the source camera", false).Content!;
        var hint = Ui.Label(Locale.T("Mark two endpoints on the original image for each guide."), Palette.Secondary, 11);
        hint.TextWrapping = TextWrapping.Wrap;
        calibration.Children.Add(hint);
        calibration.Children.Add(Button("Mark horizon", "CameraHorizon", () => ChooseCameraTool(camera, CameraCanvasTool.Horizon)));
        calibration.Children.Add(Pair(
            Button("Direction 1 · line A", "CameraFirstA", () => ChooseCameraTool(camera, CameraCanvasTool.VanishFirstA)),
            Button("Direction 1 · line B", "CameraFirstB", () => ChooseCameraTool(camera, CameraCanvasTool.VanishFirstB))));
        calibration.Children.Add(Pair(
            Button("Direction 2 · line A", "CameraSecondA", () => ChooseCameraTool(camera, CameraCanvasTool.VanishSecondA)),
            Button("Direction 2 · line B", "CameraSecondB", () => ChooseCameraTool(camera, CameraCanvasTool.VanishSecondB))));
        calibration.Children.Add(Button("Mark known segment", "CameraMeasure", () => ChooseCameraTool(camera, CameraCanvasTool.Measure)));
        AddSlider(calibration, "Known length · m", "CameraKnownMetres", .01, 100, p => p.Calibration.KnownMetres,
            (p, n) => p with { Calibration = p.Calibration with { KnownMetres = n } }, .01, "0.00");
        calibration.Children.Add(Button("Clear calibration", "CameraClearCalibration", () => ChangeCameraPose(Pose() with { Calibration = new() })));

        var gaps = (StackPanel)Group("Missing image areas", true).Content!;
        var count = Ui.Label("", Palette.Secondary, 11);
        count.TextWrapping = TextWrapping.Wrap;
        var show = Ui.Check("Show missing areas on canvas", camera.ShowMissing, value =>
        { camera.ShowMissing = value; UpdateCameraOverlay(camera); });
        show.Name = "CameraShowMissing";
        var reduce = Button("Reduce movement", "CameraReduce", () => ChangeCameraPose(Pose().Reduced()));
        var reset = Button("Reset this camera", "CameraReset", () => ChangeCameraPose(Pose().ResetPose()));
        var saveMask = Button("Export missing areas mask", "CameraExportMask", () => _ = ExportCameraMask(camera));
        gaps.Children.AddRange([show, count, Pair(reduce, reset), Button("Fill from another photo", "CameraFill", () => _ = PickCameraFill(camera)), saveMask]);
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

        syncCameraProperties = () =>
        {
            syncing = true;
            var pose = Pose();
            var target = draft.Settings.Target;
            scope.SelectedIndex = (int)target;
            source.SelectedIndex = sources.FindIndex(item => item.Id == draft.Settings.SubjectLayer && item.Selection == draft.Settings.SelectedPixels);
            foreach (var (field, read) in fields) field.Value = read(pose);
            keep.IsChecked = pose.KeepSize;
            analysis.Content = Locale.T(camera.Analysis == null ? "Analyze again" : "Cancel analysis");
            syncing = false;
            planet.IsEnabled = saveMask.IsEnabled = draft.Ready;
            planet.Classes.Set("accent", camera.Tool == CameraCanvasTool.Anchor);
            move.Classes.Set("accent", camera.Tool == CameraCanvasTool.Move);
            rotate.Classes.Set("accent", camera.Tool == CameraCanvasTool.Orbit);
            status.Text = Locale.T(!draft.IsCurrent ? "The document changed. Reopen the camera edit."
                : target == SceneCameraTarget.Subject && !draft.HasObject ? "Choose an object layer or select its pixels."
                : camera.Status ?? "Analyze depth to preview the camera.");
            var projection = Projection();
            estimate.Text = projection == null ? "" : string.Format(Locale.T(projection.UsedLinesForFocal
                ? "Source · {0:0.0}° from guides" : "Estimated source · {0:0.0}° horizontal"), projection.SourceAngle);
            if (projection?.MetresPerDepth is { } units)
                estimate.Text += "\n" + string.Format(Locale.T("Anchor depth from known size · {0:0.00} m"), units * projection.AnchorDepth);
            count.Text = camera.Frame == null ? Locale.T("Missing coverage appears after rendering.")
                : string.Format(Locale.T("Missing coverage · {0:P1} of the frame"), camera.Frame.MissingFraction);
        };
        syncCameraProperties();
    }
}
