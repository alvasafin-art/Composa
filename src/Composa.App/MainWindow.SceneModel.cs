using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private const int ModelGestureEdge = 384;

    private sealed class ModelWorkspace(SceneModelDraft draft)
    {
        public SceneModelDraft Draft { get; } = draft;
        public SceneModelDraft.GestureComposite Gesture { get; } = new(draft, ModelGestureEdge);
        public bool Closed;
        public EditorSession? Linked;
        public CancellationTokenSource? Analysis;
        public (SceneModelControls Recipe, bool Before, bool Gesture, RgbProfile Display,
            CanvasView.CameraGesturePaint Paint, TaskCompletionSource<bool> Ready)? Pending;
        public Task<bool>? Latest;
        public bool Running, Finishing, Before, Placing = true;
        public long Order;
        public string? Status;
    }

    private readonly Dictionary<EditorSession, ModelWorkspace> modelWorkspaces = [];
    private Action? syncModel;
    private bool reviewingModel;
    private ModelWorkspace? ModelFor(EditorSession? context) => context == null ? null
        : modelWorkspaces.GetValueOrDefault(context) ?? modelWorkspaces.Values.FirstOrDefault(w => w.Linked == context);
    private ModelWorkspace? VisibleSceneModel => ModelFor(session);
    private bool CanOpenModel => session is { IsEditingChannel: false } && VisibleHarmonize == null &&
        VisibleCamera == null && VisibleDepthEdit == null && VisibleMockup == null;
    private bool CanPlaceSceneModel => CanOpenModel && VisibleSceneModel == null && !IsDragging;
    private static bool IsSceneModelPath(string path) => Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase);

    private async Task PickSceneModel()
    {
        if (!CanPlaceSceneModel || session is not { } owner) return;
        try
        {
            var picker = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Locale.T("Place 3D Model…"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Binary glTF") { Patterns = ["*.glb"] }]
            });
            if (session == owner && picker.FirstOrDefault()?.TryGetLocalPath() is { } path) await PlaceSceneModelPath(path);
        }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    private async Task PlaceSceneModelPath(string path)
    {
        if (session == null) throw new InvalidOperationException(Locale.T("Open a document before placing a 3D model."));
        if (!CanPlaceSceneModel) throw new InvalidOperationException(Locale.T("Finish the current edit before placing a 3D model."));
        await ImportSceneModelFromPath(path);
    }

    internal async Task<SceneModelDraft?> ImportSceneModelFromPath(string path, bool analyze = true)
    {
        if (!CanPlaceSceneModel || session is not { } owner) return null;
        var revision = owner.Revision;
        var asset = await Task.Run(() => SceneModelAsset.OpenAsync(path));
        if (session != owner || revision != owner.Revision || !CanPlaceSceneModel) return null;
        return OpenSceneModel(owner, asset, Path.GetFileNameWithoutExtension(path), null, analyze);
    }

    internal SceneModelDraft? EditSceneModel(Layer? selected = null)
    {
        if (!CanOpenModel || session is not { } owner) return null;
        if (VisibleSceneModel is { } opened) { ShowSceneModelProperties(); return opened.Draft; }
        selected ??= owner.ActiveLayer;
        if (selected?.SceneModel is not { } model || owner.PixelsLocked(selected) || owner.PositionLocked(selected)) return null;
        return OpenSceneModel(owner, model.Asset, selected.Name, selected, analyze: true);
    }

    private SceneModelDraft? OpenSceneModel(EditorSession owner, SceneModelAsset asset, string name, Layer? layer, bool analyze)
    {
        if (!CommitWarp(owner)) return null;
        owner.FinishText();
        owner.CommitChannelControlEdit();
        canvas.CancelInteraction();
        var state = new ModelWorkspace(new SceneModelDraft(owner, asset, name, layer)) { Placing = layer == null };
        modelWorkspaces.Add(owner, state);
        ShowSceneModelProperties();
        RefreshSceneModel();
        if (analyze && !state.Draft.Ready) _ = AnalyzeSceneModel();
        return state.Draft;
    }

    internal async Task<bool> AnalyzeSceneModel()
    {
        if (VisibleSceneModel is not { } workspace) return false;
        workspace.Analysis?.Cancel();
        using var job = new CancellationTokenSource();
        workspace.Analysis = job;
        workspace.Status = "Analyzing the photo on this device…";
        syncModel?.Invoke();
        try
        {
            var input = workspace.Draft.Capture();
            var document = workspace.Draft.Parent.Document;
            var old = document.AllLayers().Select(layer => layer.SceneDepth?.Registration.SourceLayer == null ? layer.SceneDepth?.Map : null)
                .Concat(document.AllLayers().Select(layer => layer.SceneModel?.Map)).Append(document.SceneCamera?.Map).OfType<MoGeMap>().Distinct().ToArray();
            var stamp = old.Length == 0 ? null : await input.Fingerprint(job.Token);
            var map = old.FirstOrDefault(item => MockupDepthAnalyzer.UsesSelectedModel(item) && stamp?.Matches(item) == true);
            if (map == null)
            {
                if (DepthModelProblem is { } problem) { workspace.Status = problem; return false; }
                map = await input.Analyze(MockupDepthAnalyzer, job.Token);
            }
            if (workspace.Analysis != job || VisibleSceneModel != workspace || !workspace.Draft.Adopt(input, map)) return false;
            workspace.Status = null;
            RefreshSceneModel();
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error)
        {
            if (workspace.Analysis == job) workspace.Status = error.Message;
            return false;
        }
        finally
        {
            if (workspace.Analysis == job) workspace.Analysis = null;
            if (VisibleSceneModel == workspace) syncModel?.Invoke();
        }
    }

    private void ShowSceneModelProperties()
    {
        if (settings.CanvasOnly) SetCanvasOnly(false);
        var section = dock.Section("Properties");
        dock.SetVisible(section, true);
        dock.Activate(section);
        RebuildOptions();
        propertiesView.Offset = default;
    }

    private void RefreshSceneModel()
    {
        if (VisibleSceneModel is not { } state)
        {
            canvas.ShowSceneModel(null, false, false);
            return;
        }
        layers.IsEnabled = history.IsEnabled = false;
        dock.SetTemporaryCollapse(dock.Section("Layers"), Bounds.Height < 760);
        dock.SetTemporaryCollapse(dock.Section("History"), Bounds.Height < 760);
        canvas.ShowSceneModel(state.Draft, state.Placing, state.Before);
        QueueSceneModel(state, false);
    }

    private void QueueSceneModel(ModelWorkspace state, bool gesture)
    {
        if (state != VisibleSceneModel || session == null || !state.Draft.Ready)
        {
            syncModel?.Invoke();
            return;
        }
        state.Pending?.Ready.TrySetResult(false);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var paint = new CanvasView.CameraGesturePaint(++state.Order, System.Diagnostics.Stopwatch.GetTimestamp());
        state.Pending = (state.Draft.Controls, state.Before, gesture, canvas.DisplayProfile, paint, ready);
        state.Latest = ready.Task;
        if (state.Running) return;
        state.Running = true;
        _ = DrainSceneModel(state);
    }

    private async Task DrainSceneModel(ModelWorkspace state)
    {
        try
        {
            while (state.Pending is { } item)
            {
                state.Pending = null;
                Layer? layer = null;
                SKBitmap? display = null;
                try
                {
                    if (!item.Before)
                    {
                        await Task.Run(() =>
                        {
                            item.Paint.BeginRender();
                            var edge = item.Gesture ? ModelGestureEdge : 1120;
                            layer = state.Draft.Bake(item.Recipe, edge, item.Gesture);
                            item.Paint.ModelBaked();
                            if (item.Gesture) display = state.Gesture.Render(layer, item.Display);
                            else state.Gesture.Warm(layer, item.Display);
                            item.Paint.EndRender();
                        });
                    }
                    var publish = VisibleSceneModel == state && session != null && state.Draft.IsCurrent &&
                        state.Order == item.Paint.Order && !state.Finishing;
                    if (publish && display != null && !item.Display.Equals(canvas.DisplayProfile))
                    {
                        QueueSceneModel(state, item.Gesture);
                        publish = false;
                    }
                    if (publish)
                    {
                        item.Paint.Adopt();
                        canvas.LatestSceneModelPaint = item.Paint;
                        if (display != null)
                        {
                            canvas.ShowSceneModelGesture(display);
                            display = null;
                        }
                        else
                        {
                            canvas.ShowSceneModelGesture(null, invalidate: false);
                            session!.ShowMockupViewport(state.Draft.Preview(layer));
                            layer = null;
                            syncModel?.Invoke();
                        }
                    }
                    item.Ready.TrySetResult(publish);
                }
                catch (Exception error)
                {
                    if (VisibleSceneModel == state) { state.Status = error.Message; syncModel?.Invoke(); }
                    item.Ready.TrySetResult(false);
                }
                finally
                {
                    display?.Dispose();
                    layer?.Pixels?.Dispose();
                }
            }
        }
        finally
        {
            state.Running = false;
            if (state.Closed) state.Gesture.Dispose();
        }
    }

    internal Task<bool> WaitSceneModel() => VisibleSceneModel?.Latest ?? Task.FromResult(false);

    private void SceneModelPlace(SKPoint point)
    {
        if (VisibleSceneModel is not { } state || !state.Draft.Ready) return;
        var doc = state.Draft.Reference;
        state.Draft.MarkFloor(new(point.X / doc.Width, point.Y / doc.Height));
        state.Placing = false;
        state.Before = false;
        RefreshSceneModel();
    }

    private void SceneModelChange(SceneModelControls controls, bool gesture)
    {
        if (VisibleSceneModel is not { } state || !state.Draft.Ready) return;
        state.Draft.Set(controls);
        QueueSceneModel(state, gesture);
    }

    private void LinkSceneModel(ModelWorkspace state)
    {
        if (state.Linked == session) { SetSession(state.Draft.Parent); return; }
        if (state.Linked != null) { SetSession(state.Linked); return; }
        state.Linked = new EditorSession(state.Draft.Reference.Clone()) { SuggestedName = state.Draft.Parent.Title + " · " + Locale.T("3D Model") };
        AddSession(state.Linked);
    }

    private async Task<bool> FinishSceneModel(ModelWorkspace state, bool apply)
    {
        if (state.Finishing || canvas.IsDragging || apply && !state.Draft.Ready) return false;
        state.Finishing = true;
        try
        {
            if (apply)
            {
                var stateAtApply = state.Draft.Controls;
                var layer = await Task.Run(() => state.Draft.Bake(stateAtApply, DocumentLimits.MaxSide, false));
                if (!state.Draft.Apply(layer)) { layer.Pixels?.Dispose(); return false; }
            }
            state.Analysis?.Cancel();
            state.Pending?.Ready.TrySetResult(false);
            state.Pending = null;
            modelWorkspaces.Remove(state.Draft.Parent);
            state.Closed = true;
            if (!state.Running) state.Gesture.Dispose();
            state.Draft.Parent.ShowMockupViewport(null);
            if (state.Linked is { } linked)
            {
                state.Linked = null;
                linked.ShowMockupViewport(null);
                if (session == linked) SetSession(state.Draft.Parent);
                _ = CloseSession(linked);
            }
            RefreshSmartMockupPresentation();
            RefreshDepthPresentation();
            RefreshCameraPresentation();
            RefreshHarmonize();
            RefreshSceneModel();
            RebuildOptions();
            return true;
        }
        catch (Exception error) { ShowProblem(error.Message); return false; }
        finally { state.Finishing = false; }
    }

    private async Task<bool> ReviewSceneModelClose(ModelWorkspace state)
    {
        if (!state.Draft.HasChanges) return await FinishSceneModel(state, false);
        if (session != state.Draft.Parent) SetSession(state.Draft.Parent);
        var dialog = new DialogWindow("3D Model", Ui.Label(Locale.T("Apply the 3D model before closing?")), "Apply");
        bool? action = null;
        var discard = Ui.TextButton("Discard Draft", () => { action = false; dialog.Close(false); });
        ((StackPanel)((StackPanel)dialog.Content!).Children[1]).Children.Insert(0, discard);
        if (await dialog.Ask(this)) action = true;
        return action is { } apply && await FinishSceneModel(state, apply);
    }

    private void ModelToolbar(StackPanel row, ModelWorkspace state)
    {
        var mode = Flat(state.Before ? "After" : "Before", () => { state.Before = !state.Before; RefreshSceneModel(); RebuildOptions(); });
        mode.Name = "SceneModelBefore";
        var cancel = Flat("Cancel", () => _ = FinishSceneModel(state, false));
        cancel.Name = "SceneModelCancel";
        var apply = Ui.TextButton("Apply", () => _ = FinishSceneModel(state, true), accent: true);
        apply.Name = "SceneModelApply";
        apply.IsEnabled = state.Draft.Ready;
        row.Children.AddRange([Ui.Label(Locale.T("3D Model"), weight: FontWeight.SemiBold),
            Flat("Properties", ShowSceneModelProperties), mode, Flat("Linked Draft", () => LinkSceneModel(state)), cancel, apply]);
    }

    private void ModelProperties(StackPanel body, ModelWorkspace state)
    {
        var sync = false;
        var controls = new List<(SliderField Field, Func<SceneModelControls, double> Value)>();
        Button Button(string text, string name, Action run)
        {
            var button = Ui.TextButton(text, run);
            button.Name = name;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            return button;
        }
        void Slider(string label, string id, double min, double max, Func<SceneModelControls, double> read,
            Func<SceneModelControls, float, SceneModelControls> write)
        {
            var down = false;
            var field = Ui.SliderField(label, read(state.Draft.Controls), min, max, value =>
            {
                if (!sync) SceneModelChange(write(state.Draft.Controls, (float)value), down);
            }, width: 230);
            field.Name = id;
            field.Width = double.NaN;
            field.HorizontalAlignment = HorizontalAlignment.Stretch;
            field.ScrubStateChanged += pressed => { down = pressed; if (!down) QueueSceneModel(state, false); };
            controls.Add((field, read));
            body.Children.Add(field);
        }
        body.Children.Add(Ui.Label(Locale.T("3D Model"), weight: FontWeight.SemiBold));
        var asset = state.Draft.Asset;
        body.Children.Add(Ui.Label(string.Format(Locale.T("{0:N0} triangles · {1} materials · {2} textures"),
            asset.Triangles, asset.Materials, asset.Textures), Palette.Secondary, 11));
        var status = Ui.Label("", Palette.Secondary, 11);
        status.TextWrapping = TextWrapping.Wrap;
        var place = Button("Place base on canvas", "SceneModelPlace", () => { state.Placing = true; state.Before = false; RefreshSceneModel(); });
        body.Children.AddRange([Button("Analyze again", "SceneModelAnalyze", () => _ = AnalyzeSceneModel()), place, status]);
        body.Children.Add(Ui.Label(Locale.T("Model position"), weight: FontWeight.SemiBold));
        Slider("Scale · %", "SceneModelScale", 2, 160, v => v.Size * 100, (v, n) => v with { Size = n / 100 });
        Slider("Yaw · °", "SceneModelYaw", -180, 180, v => v.Yaw, (v, n) => v with { Yaw = n });
        Slider("Pitch · °", "SceneModelPitch", -90, 90, v => v.Pitch, (v, n) => v with { Pitch = n });
        Slider("Roll · °", "SceneModelRoll", -180, 180, v => v.Roll, (v, n) => v with { Roll = n });
        body.Children.Add(Ui.Label(Locale.T("Photo occlusion and shadow"), weight: FontWeight.SemiBold));
        var occlusion = Ui.Switch("Occlude using photo depth", state.Draft.Controls.Occlude, value =>
        {
            if (!sync) SceneModelChange(state.Draft.Controls with { Occlude = value }, false);
        });
        occlusion.Name = "SceneModelOcclude";
        body.Children.Add(occlusion);
        Slider("Occlusion tolerance · %", "SceneModelTolerance", 0, 30, v => v.OcclusionBias * 100, (v, n) => v with { OcclusionBias = n / 100 });
        Slider("Shadow strength · %", "SceneModelShadow", 0, 100, v => v.Shadow * 100, (v, n) => v with { Shadow = n / 100 });
        Slider("Softness · px", "SceneModelSoftness", 0, 80, v => v.Softness, (v, n) => v with { Softness = n });
        syncModel = () =>
        {
            sync = true;
            var recipe = state.Draft.Controls;
            foreach (var (field, read) in controls) { field.IsEnabled = state.Draft.Ready; field.Value = read(recipe); }
            occlusion.IsChecked = recipe.Occlude;
            place.IsEnabled = state.Draft.Ready;
            place.Classes.Set("accent", state.Placing);
            if (state.Draft.Ready && toolOptionsHost.Child is StackPanel options)
                if (options.Children.OfType<Button>().FirstOrDefault(button => button.Name == "SceneModelApply") is { } button) button.IsEnabled = true;
            status.Text = Locale.T(state.Status ?? (state.Placing ? "Click the floor or tabletop under the model." : "Drag the base, rotation ring or scale square."));
            sync = false;
        };
        syncModel();
    }
}
