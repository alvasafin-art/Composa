using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Selections;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private const string ExactAnyAngle = "panorama-anyangle-local";
    internal const string AnyAngleModelName = "Qwen 2.1 AnyAngle";
    internal Func<SKBitmap, MoGeMap, SceneCameraSettings, CancellationToken, SKBitmap>? PanoramaRenderer { get; set; }

    private static bool UsesPanorama(SceneCameraSettings camera) =>
        camera.Subject.IsIdentity && camera.Background.IsIdentity;

    private bool UseExactAnyAngle(CameraWorkspace camera) => UsesPanorama(camera.Draft.Settings) && settings.ExternalModelsEnabled && PanoramaAnyAngle.Available(aiTasks) &&
        (camera.RepairModelKey ?? settings.SceneCameraRepairModelKey) is null or ExactAnyAngle;

    internal static bool AcceptsCameraImagePair(AiTaskService service, ImageModelChoice choice)
    {
        if (choice.Direct is { } direct)
            return direct.Availability(AiTaskKind.ImageEdit, references: 1) == null;
        var workflow = service.ActiveWorkflow(AiTaskKind.ImageEdit, choice.Engine, choice.AssignedWorkflow);
        return workflow != null ? workflow.Bindings.ContainsKey("referenceImage1")
            : service.SupportsReferenceImages(AiTaskKind.ImageEdit, choice.Engine, choice.AssignedWorkflow);
    }

    private ImageModelChoice? CameraRepairModel(CameraWorkspace camera, IReadOnlyList<ImageModelChoice> choices)
    {
        if (UseExactAnyAngle(camera)) return null;
        var compatible = choices.Where(choice => AcceptsCameraImagePair(aiTasks, choice)).ToArray();
        var key = camera.RepairModelKey ?? settings.SceneCameraRepairModelKey;
        if (key != null && key != ExactAnyAngle) return compatible.FirstOrDefault(choice => choice.SelectionKey == key);
        var imageEditingDefault = PanelChoice(AiTaskKind.ImageEdit)?.SelectionKey;
        return compatible.FirstOrDefault(choice => choice.SelectionKey == imageEditingDefault) ?? compatible.FirstOrDefault();
    }

    private (Control Control, Action Sync) BuildCameraRepair(CameraWorkspace camera)
    {
        const string label = "Change viewpoint with AI";
        var run = SceneButton(label, () => _ = RestoreCameraFrame(camera), "CameraRestoreAi", accent: true);
        var radius = run.Height / 2;
        run.CornerRadius = new CornerRadius(radius, 0, 0, radius);
        var arrow = SceneIcon(Icons.ChevronDown, "Choose restoration model", "CameraRestoreModel", () => { });
        var glyph = Ui.DropArrow(Palette.OnPrimary);
        arrow.Content = glyph;
        arrow.Classes.Add("accent");
        arrow.Width = 35;
        arrow.Height = run.Height;
        run.BorderThickness = arrow.BorderThickness = new Thickness(0);
        run.VerticalAlignment = arrow.VerticalAlignment = VerticalAlignment.Center;
        arrow.CornerRadius = new CornerRadius(0, radius, radius, 0);
        arrow.HorizontalContentAlignment = HorizontalAlignment.Center;
        arrow.VerticalContentAlignment = VerticalAlignment.Center;
        void Choose(string? key)
        {
            if (camera.RepairModelKey == key) return;
            camera.RepairModelKey = key;
            camera.RestoredEffect = null;
            QueueCameraFrame(camera);
            SyncCamera();
        }

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        arrow.Click += (_, _) =>
        {
            if (menu.IsOpen) { menu.Hide(); return; }
            menu.Items.Clear();
            var choices = PanelModels(AiTaskKind.ImageEdit).Where(c => c.Available && AcceptsCameraImagePair(aiTasks, c)).ToArray();
            var defaultModel = CameraRepairModel(camera, choices);
            var useDefault = new MenuItem { Header = Locale.T("Use default restoration model"), IsEnabled = camera.RepairModelKey != null };
            useDefault.Click += (_, _) => Choose(null);
            menu.Items.Add(useDefault);
            if (UsesPanorama(camera.Draft.Settings) && settings.ExternalModelsEnabled && PanoramaAnyAngle.Available(aiTasks))
            {
                var anyAngle = new MenuItem
                {
                    Header = AnyAngleModelName,
                    ToggleType = MenuItemToggleType.Radio, IsChecked = UseExactAnyAngle(camera)
                };
                anyAngle.Click += (_, _) => Choose(ExactAnyAngle);
                menu.Items.Add(anyAngle);
            }
            foreach (var choice in choices)
            {
                var item = new MenuItem
                {
                    Header = $"{Locale.T(choice.Name)} · {Locale.T(choice.ConnectionLabel)}",
                    ToggleType = MenuItemToggleType.Radio, IsChecked = !UseExactAnyAngle(camera) && choice.SelectionKey == defaultModel?.SelectionKey
                };
                item.Click += (_, _) => Choose(choice.SelectionKey);
                menu.Items.Add(item);
            }
            if (choices.Length == 0 && !UseExactAnyAngle(camera))
                menu.Items.Add(new MenuItem { Header = Locale.T("No compatible model is available on the configured connections."), IsEnabled = false });
            menu.ShowAt(arrow);
        };
        menu.Opened += (_, _) => glyph.RenderTransform = new Avalonia.Media.RotateTransform(180);
        menu.Closed += (_, _) => glyph.RenderTransform = null;
        var row = (Grid)ScenePair(run, arrow, "*,35");
        row.ColumnSpacing = 1;
        row.Margin = new Thickness(0, 8, 0, 5);
        void Sync()
        {
            var choice = CameraRepairModel(camera, PanelModels(AiTaskKind.ImageEdit));
            run.Content = Locale.T(camera.Repair == null ? label : "Restoring viewpoint…");
            run.IsEnabled = (choice != null || UseExactAnyAngle(camera)) && CanApplyCamera(camera) && camera.Repair == null &&
                aiTasks.Operation?.Status is not (AiOperationStatus.Queued or AiOperationStatus.Running);
            arrow.IsEnabled = camera.Repair == null;
            Locale.Tip(run, UseExactAnyAngle(camera) ? AnyAngleModelName : choice?.Name ?? "Choose a model");
        }
        return (row, Sync);
    }

    private const string CameraRepairPrompt =
        "Reconstruct and redraw this depth-reprojected photograph so it looks natively captured from the new camera angle. " +
        "Actively fix and redraw any 3D projection artifacts on objects and surfaces: correct warped, stretched, squashed, or bent geometry, straighten wavy edges and structural lines, restore natural 3D proportions, symmetry, and volume, and cleanly rebuild newly exposed side faces and contours. " +
        "Remove smeared textures, depth-map stair-stepping, jagged silhouettes, projection seams, and doubled edges, and seamlessly inpaint uncovered or disoccluded background regions. " +
        "Keep the new camera perspective, overall scene composition, subject identity, readable text, lighting direction, and color palette consistent with the rest of the photo.";

    private const string PanoramaRepairPrompt =
        "Render the scene from the new camera viewpoint shown in the first image. " +
        "Use the second image, the original photograph, as a reference for subject identity, textures, lighting and details. " +
        "Reconstruct missing areas and correct distortions in the first image while preserving its camera perspective.";

    internal static string RepairPrompt(SceneCameraSettings settings, bool hasReference)
    {
        static float Turn(SceneCameraPose pose) => MathF.Sqrt(pose.Yaw * pose.Yaw + pose.Pitch * pose.Pitch);
        var angle = Turn(settings.Scene) + Math.Max(Turn(settings.Subject), Turn(settings.Background));
        var prompt = CameraRepairPrompt + (angle >= 15
            ? " This is a substantial viewpoint change. Reconstruct the visible side geometry and its junctions with the front faces."
            : " Use local geometric corrections for the moderate change in viewpoint.");
        if (hasReference)
            prompt += " Use the second image, the original photograph, as an identity and detail reference. Render the viewpoint shown in the first image.";
        return prompt;
    }

    internal static SKBitmap ApplyCameraRepair(SKBitmap input, SKBitmap generated, SKBitmap mask)
    {
        // Keep the binary core fully editable and feather only its outer transition.
        using var feather = SelectionMask.Feather(mask, 4);
        using (var canvas = new SKCanvas(feather))
            canvas.DrawImage(Pixels.ImageOf(mask), 0, 0);
        var output = Pixels.NewLike(input, input.Width, input.Height);
        using var before = Pixels.ImageOf(input).ToShader();
        using var after = Pixels.ImageOf(generated).ToShader();
        using var weight = Pixels.ImageOf(feather).ToShader();
        using var retained = SKShader.CreateBlend(SKBlendMode.DstOut, before, weight);
        using var replaced = SKShader.CreateBlend(SKBlendMode.DstIn, after, weight);
        using var combined = SKShader.CreateBlend(SKBlendMode.Plus, retained, replaced);
        using var paint = new SKPaint { Shader = combined, BlendMode = SKBlendMode.Src };
        using var destination = new SKCanvas(output);
        destination.DrawPaint(paint);
        return output;
    }

    private async Task RestoreCameraFrame(CameraWorkspace camera)
    {
        if (camera.Repair != null || !CanApplyCamera(camera) || canvas.IsDragging ||
            aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running) return;
        var choice = CameraRepairModel(camera, PanelModels(AiTaskKind.ImageEdit));
        var exact = UseExactAnyAngle(camera);
        if (choice == null && !exact)
        {
            AiFailed(Locale.T("Choose a compatible restoration model in AI settings."));
            return;
        }

        var effect = camera.Draft.Effect;
        var previous = camera.RestoredEffect == effect ? camera.RestoredFrame : null;
        using var repair = new CancellationTokenSource();
        camera.Repair = repair;
        camera.RepairTransfer = null;
        camera.RepairStatus = null;
        SyncCamera();
        bool Current() => !repair.IsCancellationRequested && !camera.Closed && camera.Draft.Ready && camera.Draft.Effect == effect;
        try
        {
            var source = camera.Draft.Source.Clone();
            var panorama = UsesPanorama(effect.Settings);
            if (exact)
            {
                using var original = await Task.Run(() => DocumentRenderer.Flatten(source), repair.Token);
                using var shot = await Task.Run(() => Shoot(original), repair.Token);
                if (!Current()) return;
                using var anyAngleConnection = aiTasks.OpenCameraConnection(PanoramaAnyAngle.Server);
                if (anyAngleConnection is ComfyClient transport)
                    transport.Transfer = new Progress<TransferProgress>(transfer =>
                    {
                        if (!Current() || !ReferenceEquals(camera.Repair, repair)) return;
                        camera.RepairTransfer = transfer;
                        SyncCamera();
                    });
                var result = await PanoramaAnyAngle.Generate(anyAngleConnection, original, shot, repair.Token);
                Present(result);
                return;
            }
            if (choice == null) return;
            var workflow = choice.Direct == null
                ? aiTasks.ActiveWorkflow(AiTaskKind.ImageEdit, choice.Engine, choice.AssignedWorkflow) : null;
            var qwenPanorama = panorama && workflow == null && choice.Direct == null && choice.Engine.Id == QwenImageWorkflow.EngineId;
            using var originalFrame = await Task.Run(() => DocumentRenderer.Flatten(source), repair.Token);
            if (!Current()) return;
            var (image, repairMask) = await Task.Run(() =>
            {
                if (panorama)
                    return (Shoot(originalFrame), (SKBitmap?)null);
                using var plan = SceneCameraRenderer.Prepare(source, effect, interactive: false, repair.Token);
                using var frame = plan.RenderForRepair(effect.Settings, effect.Fill, repair.Token);
                var image = previous == null ? DocumentRenderer.Flatten(plan.Presentation(frame)) : Pixels.Clone(previous);
                try
                {
                    return (image, frame.MissingPixels == 0 ? null : frame.Missing!.Copy());
                }
                catch { image.Dispose(); throw; }
            }, repair.Token);
            using var input = image;
            using var mask = repairMask;
            if (!Current()) return;
            var primary = qwenPanorama ? originalFrame : input;
            var working = new Document(primary.Width, primary.Height) { Depth = source.WorkingDepth, Profile = source.Profile, Resolution = source.Resolution };
            var layer = Layer.Raster("Transformed frame", primary);
            working.Layers.Add(layer);
            working.ActiveLayerId = layer.Id;
            var editor = new EditorCommandService(new EditorSession(working));
            var profile = AiOptions(AiTaskKind.ImageEdit, choice.Engine);
            var (width, height) = panorama
                ? (input.Width, input.Height)
                : AiDimensions.OriginalGenerationSize(source.Width, source.Height);
            var values = new Dictionary<string, object?>
            {
                ["imageOriginalSize"] = !panorama, ["apiSize"] = "Custom",
                ["apiQuality"] = profile.ApiQuality
            };
            if (profile.WorkflowSteps is { } steps) values["steps"] = steps;
            if (profile.WorkflowSampler is { } sampler) values["sampler"] = sampler;
            var request = new AiTaskRequest
            {
                Task = AiTaskKind.ImageEdit,
                EngineId = choice.Engine.Id,
                UseAssignedWorkflow = choice.AssignedWorkflow,
                ModelFileOverrides = choice.FileSlot is { } slot ? new Dictionary<string, string> { [slot.Key] = choice.Identifier } : null,
                Prompt = panorama ? (qwenPanorama ? PanoramaExperiment.Prompt : PanoramaRepairPrompt)
                    : RepairPrompt(effect.Settings, hasReference: true),
                UseDefaultAdditionalPrompt = !panorama,
                ReferenceMegapixels = panorama ? null : settings.AiReferenceMegapixels,
                ReferenceImages = [qwenPanorama ? input : originalFrame],
                Settings = new AiGenerationSettings
                {
                    Width = width, Height = height, Seed = panorama ? 1234 : Random.Shared.Next(), Variants = 1,
                    VariantMode = AiVariantMode.List, Values = values, Loras = panorama ? profile.ActiveLoras(choice.Engine).Where(lora =>
                        !Path.GetFileName(lora.Name).Equals(PanoramaAnyAngle.LoraFile, StringComparison.OrdinalIgnoreCase)).ToArray()
                        : profile.ActiveLoras(choice.Engine)
                }
            };
            if (choice.Direct is { } direct)
                await aiTasks.RunDirectImageAsync(editor, direct, request, Current, repair.Token);
            else
                await aiTasks.RunAsync(editor, request, Current, repair.Token);
            if (!Current() || !editor.Session.Document.Layers.Any(result => result.Id != layer.Id)) return;
            var restored = editor.Session.Flatten();
            if (mask != null)
            {
                using var generated = restored;
                restored = await Task.Run(() => ApplyCameraRepair(input, generated, mask), repair.Token);
            }
            Present(restored);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (Current()) AiFailed(Locale.T(error.Message)); }
        finally
        {
            camera.Repair = null;
            camera.RepairTransfer = null;
            if (!camera.Closed && VisibleCamera == camera) SyncCamera();
        }

        SKBitmap Shoot(SKBitmap original) => PanoramaRenderer != null
            ? PanoramaRenderer(original, effect.Map, effect.Settings, repair.Token)
            : PanoramaExperiment.Shoot(original, effect.Map, effect.Settings, repair.Token, PanoramaSetup.Runtime(settings));

        void Present(SKBitmap restored)
        {
            if (!Current()) { restored.Dispose(); return; }
            if (UsesPanorama(effect.Settings) && (restored.Width != effect.Width || restored.Height != effect.Height))
            {
                using var generated = restored;
                restored = EditorSession.Resample(generated, effect.Width, effect.Height);
            }
            camera.RestoredFrame = restored;
            camera.RestoredEffect = effect;
            camera.RepairStatus = "Restoration ready.";
            camera.Before = false;
            QueueCameraFrame(camera);
        }
    }

    private bool ShowRestoredCameraFrame(CameraWorkspace camera)
    {
        var draft = camera.Draft;
        if (camera.RestoredEffect != draft.Effect || camera.RestoredFrame is not { } frame) return false;
        DropCameraRequests(camera);
        var preview = new Document(draft.Source.Width, draft.Source.Height)
        {
            Depth = draft.Source.WorkingDepth, Profile = draft.Source.Profile
        };
        preview.Layers.Add(Layer.Raster("Restored Viewpoint", frame));
        if (VisibleCamera == camera) canvas.ShowCameraGestureImage(null);
        draft.Parent.ShowMockupViewport(preview);
        camera.Displayed = draft.Effect;
        camera.DisplayedGesture = false;
        camera.LatestFrame = null;
        UpdateCameraOverlay(camera);
        return true;
    }
}
