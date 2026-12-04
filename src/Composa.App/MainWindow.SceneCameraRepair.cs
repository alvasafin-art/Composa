using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private ImageModelChoice? CameraRepairModel(CameraWorkspace camera, IReadOnlyList<ImageModelChoice> choices)
    {
        var key = camera.RepairModelKey ?? settings.SceneCameraRepairModelKey ?? PanelChoice(AiTaskKind.ImageEdit)?.SelectionKey;
        return key == null ? choices.FirstOrDefault() : choices.FirstOrDefault(choice => choice.SelectionKey == key);
    }

    private (Control Control, Action Sync) BuildCameraRepair(CameraWorkspace camera)
    {
        const string label = "Restore with AI";
        var run = SceneButton(label, () => _ = RestoreCameraFrame(camera), "CameraRestoreAi", accent: true);
        run.CornerRadius = new CornerRadius(SceneButtonRadius, 0, 0, SceneButtonRadius);
        var arrow = SceneIcon(Icons.ChevronDown, "Choose restoration model", "CameraRestoreModel", () => { });
        arrow.Classes.Add("accent");
        arrow.Width = 35;
        arrow.Height = run.Height;
        arrow.CornerRadius = new CornerRadius(0, SceneButtonRadius, SceneButtonRadius, 0);
        arrow.HorizontalContentAlignment = HorizontalAlignment.Center;
        arrow.VerticalContentAlignment = VerticalAlignment.Center;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        arrow.Click += (_, _) =>
        {
            if (menu.IsOpen) { menu.Hide(); return; }
            menu.Items.Clear();
            var choices = PanelModels(AiTaskKind.ImageEdit);
            var defaultModel = CameraRepairModel(camera, choices);
            var useDefault = new MenuItem { Header = Locale.T("Use default restoration model"), IsEnabled = camera.RepairModelKey != null };
            useDefault.Click += (_, _) => { camera.RepairModelKey = null; SyncCamera(); };
            menu.Items.Add(useDefault);
            foreach (var choice in choices)
            {
                var item = new MenuItem
                {
                    Header = $"{Locale.T(choice.Name)} · {Locale.T(choice.ConnectionLabel)}",
                    ToggleType = MenuItemToggleType.Radio, IsChecked = choice.SelectionKey == defaultModel?.SelectionKey
                };
                item.Click += (_, _) => { camera.RepairModelKey = choice.SelectionKey; SyncCamera(); };
                menu.Items.Add(item);
            }
            if (choices.Length == 0)
                menu.Items.Add(new MenuItem { Header = Locale.T("No compatible model is available on the configured connections."), IsEnabled = false });
            menu.ShowAt(arrow);
        };
        menu.Opened += (_, _) => arrow.Content = Icons.Create(Icons.ChevronUp, 13);
        menu.Closed += (_, _) => arrow.Content = Icons.Create(Icons.ChevronDown, 13);
        var row = (Grid)ScenePair(run, arrow, "*,35");
        row.ColumnSpacing = 1;
        row.Margin = new Thickness(0, 8, 0, 5);
        void Sync()
        {
            var choice = CameraRepairModel(camera, PanelModels(AiTaskKind.ImageEdit));
            run.Content = Locale.T(camera.Repair == null ? label : "Restoring viewpoint…");
            run.IsEnabled = CanApplyCamera(camera) && camera.Repair == null &&
                aiTasks.Operation?.Status is not (AiOperationStatus.Queued or AiOperationStatus.Running);
            arrow.IsEnabled = camera.Repair == null;
            Locale.Tip(run, choice?.Name ?? "Choose a model");
        }
        return (row, Sync);
    }

    private async Task RestoreCameraFrame(CameraWorkspace camera)
    {
        if (camera.Repair != null || !CanApplyCamera(camera) || canvas.IsDragging ||
            aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running) return;
        var choice = CameraRepairModel(camera, PanelModels(AiTaskKind.ImageEdit));
        if (choice == null)
        {
            AiFailed(Locale.T("Choose a compatible restoration model in AI settings."));
            return;
        }

        var effect = camera.Draft.Effect;
        var previous = camera.RestoredEffect == effect ? camera.RestoredFrame : null;
        using var repair = new CancellationTokenSource();
        camera.Repair = repair;
        camera.RepairStatus = null;
        SyncCamera();
        bool Current() => !repair.IsCancellationRequested && !camera.Closed && camera.Draft.Ready && camera.Draft.Effect == effect;
        try
        {
            var source = camera.Draft.Source.Clone();
            source.SceneCamera = effect;
            using var input = await Task.Run(() => previous == null ? DocumentRenderer.Flatten(source) : Pixels.Clone(previous), repair.Token);
            if (!Current()) return;
            var working = new Document(source.Width, source.Height) { Depth = source.WorkingDepth, Profile = source.Profile, Resolution = source.Resolution };
            var layer = Layer.Raster("Transformed frame", input);
            working.Layers.Add(layer);
            working.ActiveLayerId = layer.Id;
            var editor = new EditorCommandService(new EditorSession(working));
            var profile = AiOptions(AiTaskKind.ImageEdit, choice.Engine);
            var (width, height) = AiDimensions.OriginalGenerationSize(source.Width, source.Height);
            var values = new Dictionary<string, object?>
            {
                ["imageOriginalSize"] = true, ["apiSize"] = "Custom",
                ["apiQuality"] = profile.ApiQuality, ["fluxMemory"] = profile.FluxMemory
            };
            if (profile.WorkflowSteps is { } steps) values["steps"] = steps;
            if (profile.WorkflowSampler is { } sampler) values["sampler"] = sampler;
            var request = new AiTaskRequest
            {
                Task = AiTaskKind.ImageEdit,
                EngineId = choice.Engine.Id,
                UseAssignedWorkflow = choice.AssignedWorkflow,
                ModelFileOverrides = choice.FileSlot is { } slot ? new Dictionary<string, string> { [slot.Key] = choice.Identifier } : null,
                Prompt = "Restore this entire photograph after a depth-based camera move. Reconstruct missing image regions, fill transparent gaps and disocclusions, and remove projection seams, stretched details and doubled edges wherever they appear. Preserve the new viewpoint, framing, aspect ratio, object positions, text, lighting and colors. Match the surrounding texture and perspective.",
                Settings = new AiGenerationSettings
                {
                    Width = width, Height = height, Seed = Random.Shared.Next(), Variants = 1,
                    VariantMode = AiVariantMode.List, Values = values, Loras = profile.ActiveLoras(choice.Engine)
                }
            };
            if (choice.Direct is { } direct)
                await aiTasks.RunDirectImageAsync(editor, direct, request, Current, repair.Token);
            else
                await aiTasks.RunAsync(editor, request, Current, repair.Token);
            if (!Current() || !editor.Session.Document.Layers.Any(result => result.Id != layer.Id)) return;
            camera.RestoredFrame = editor.Session.Flatten();
            camera.RestoredEffect = effect;
            camera.RepairStatus = "Restoration ready.";
            camera.Before = false;
            QueueCameraFrame(camera);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (Current()) AiFailed(error.Message); }
        finally
        {
            camera.Repair = null;
            if (!camera.Closed && VisibleCamera == camera) SyncCamera();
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
