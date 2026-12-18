using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private sealed record SceneLightChoice(string Label, SolidColorBrush Color)
    {
        public override string ToString() => Label;
    }

    private sealed class DepthWorkspace(SceneDepthDraft draft)
    {
        public SceneDepthDraft Draft { get; } = draft;
        public CancellationTokenSource? Analysis { get; set; }
        public SceneDepthPointer Pointer { get; set; }
        public SKPoint? Pin { get; set; }
        public bool Before { get; set; }
        public float Radius { get; set; } = 20;
        public float BrushHardness { get; set; } = 1;
        public string? Status { get; set; }
        public SceneDepthEffect? Initial { get; } = draft.Effect;
        public bool CanApply => Draft.CanApply && (!Draft.UsesRelativeDepth || RelativeSceneDepth.DetailOf(Draft.Effect?.Map) == Draft.Detail);
        public Button? ApplyButton;
        public bool ReadyToApply => CanApply && Analysis == null && !RunningLight;
        public EditorSession? Linked;
        public int LightIndex;
        public SceneLightControls ActiveLight => Draft.Controls.LightAt(LightIndex);
        public bool ShowLightMask;
        public bool ShowRayObstacles;
        public (Document Frame, Composa.ColorManagement.RgbProfile? Display, CanvasView.CameraGesturePaint Paint, TaskCompletionSource<bool> Ready)? PendingLight;
        public Task<bool>? LightFrame;
        public long LightOrder;
        public bool RunningLight;
        public readonly List<SceneDepthEffect> LightHistory = [];
        public int LightHistoryIndex = -1;

        public void RememberLight()
        {
            if (!Draft.DirectionalLight || Draft.Effect is not { } effect) return;
            if (LightHistoryIndex >= 0 && !ReferenceEquals(LightHistory[LightHistoryIndex].Map, effect.Map))
            {
                LightHistory.Clear();
                LightHistoryIndex = -1;
            }
            if (LightHistoryIndex >= 0 && LightHistory[LightHistoryIndex] == effect) return;
            LightHistory.RemoveRange(LightHistoryIndex + 1, LightHistory.Count - LightHistoryIndex - 1);
            LightHistory.Add(effect);
            if (LightHistory.Count > 6) LightHistory.RemoveAt(0);
            LightHistoryIndex = LightHistory.Count - 1;
        }
    }

    private sealed record DepthSource(Guid? Id, string Label);
    private readonly Dictionary<EditorSession, DepthWorkspace> depthWorkspaces = [];
    private (EditorSession Owner, SceneDepthEffect Mask)? depthMaskClipboard;
    private Action? syncDepthProperties;
    private bool reviewingDepthClose;

    private DepthWorkspace? DepthFor(EditorSession? target) => target == null ? null
        : depthWorkspaces.GetValueOrDefault(target) ?? depthWorkspaces.Values.FirstOrDefault(state => state.Linked == target);
    private DepthWorkspace? VisibleDepthEdit => DepthFor(session);

    private static string DepthName(SceneDepthKind kind) => kind switch
    {
        SceneDepthKind.RangeMask => "Depth Range Mask",
        SceneDepthKind.FocusBlur => "Focus Blur by Depth",
        SceneDepthKind.SceneLight => "Add Scene Light",
        _ => "Distance Fog"
    };

    private bool CanStartDepth(SceneDepthKind kind, Layer? layer = null) => session is { IsEditingChannel: false } active && VisibleMockup == null &&
        VisibleCamera == null && VisibleHarmonize == null && VisibleSceneModel == null && (kind != SceneDepthKind.RangeMask || (layer ?? active.ActiveLayer) is { Adjustment: not null } target && !active.PixelsLocked(target));

    internal SceneDepthDraft? StartSceneDepth(SceneDepthKind kind, Layer? original = null, bool analyze = true, bool newLight = false)
    {
        if (!CanStartDepth(kind, original) || session is not { } active) return null;
        if (VisibleDepthEdit is { } existing)
        {
            ShowSceneDepthProperties();
            return existing.Draft.Kind == kind ? existing.Draft : null;
        }
        if (!CommitWarp(active)) return null;
        active.CommitChannelControlEdit();
        canvas.CancelInteraction();
        active.FinishText();
        if (!newLight)
            original ??= kind == SceneDepthKind.RangeMask || active.ActiveLayer?.SceneDepth?.Kind == kind ? active.ActiveLayer : null;
        if (original != null && active.PixelsLocked(original)) return null;
        var workspace = new DepthWorkspace(new SceneDepthDraft(active, kind, original, directionalLight: newLight));
        depthWorkspaces.Add(active, workspace);
        ShowSceneDepthProperties();
        RefreshDepthPresentation();
        if (analyze)
        {
            if (workspace.Draft.Effect == null || (workspace.Draft.UsesRelativeDepth &&
                RelativeSceneDepth.DetailOf(workspace.Draft.Effect.Map) != workspace.Draft.Detail))
                _ = AnalyzeSceneDepth(workspace);
            else _ = VerifyDepthSource(workspace);
        }
        return workspace.Draft;
    }

    private void ShowSceneDepthProperties()
    {
        if (settings.CanvasOnly) SetCanvasOnly(false);
        var section = dock.Section("Properties");
        dock.SetVisible(section, true);
        dock.Activate(section);
        RebuildOptions();
        propertiesView.Offset = default;
    }

    internal Task<bool> AnalyzeVisibleSceneDepth() => VisibleDepthEdit is { } workspace ? AnalyzeSceneDepth(workspace) : Task.FromResult(false);

    private string? SceneLightProblem(SceneLightNormalModel model) =>
        model != SceneLightNormalModel.Metric3D && !settings.AcceptedMarigoldTerms
            ? "Review the Marigold license in Settings → Operations → Built-in Composa operations."
            : SceneLightAnalysis.Problem(model, AiStorage.Root, settings.UseSelectionGpu, PanoramaSetup.LightBackend(settings),
                PanoramaSetup.LightPython(settings));

    private async Task VerifyDepthSource(DepthWorkspace workspace)
    {
        if (workspace.Draft.Effect?.Map is not { SourceSha256.Length: 64 } saved) return;
        CancelDepthAnalysis(workspace);
        using var cancellation = new CancellationTokenSource();
        workspace.Analysis = cancellation;
        workspace.Draft.ConfirmSourceFingerprint(false);
        workspace.Status = "Verifying the source of the saved depth map…";
        syncDepthProperties?.Invoke();
        try
        {
            var input = workspace.Draft.CaptureInput();
            var current = await input.Fingerprint(cancellation.Token);
            if (workspace.Analysis != cancellation || VisibleDepthEdit != workspace || !workspace.Draft.IsCurrent) return;
            workspace.Draft.ConfirmSourceFingerprint(current.Matches(saved));
            if (workspace.Draft.MatchesSource && workspace.Draft.Effect is { Coverage: null, Kind: SceneDepthKind.RangeMask })
            {
                await AnalyzeSceneDepth(workspace);
                return;
            }
            workspace.Status = workspace.Draft.MatchesSource
                ? workspace.Draft.Effect?.Coverage is { IsCurrent: false }
                    ? "Refresh depth coverage to update the saved edges." : null
                : "The depth source changed. Analyze it again.";
            RepaintDepth(workspace);
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException)
        {
            if (workspace.Analysis == cancellation) workspace.Status = "The depth source changed. Analyze it again.";
        }
        finally
        {
            if (workspace.Analysis == cancellation) workspace.Analysis = null;
            if (VisibleDepthEdit == workspace) syncDepthProperties?.Invoke();
        }
    }

    private async Task<bool> AnalyzeSceneDepth(DepthWorkspace workspace)
    {
        CancelDepthAnalysis(workspace);

        using var cancellation = new CancellationTokenSource();
        workspace.Analysis = cancellation;
        workspace.Status = "Analyzing the photo on this device…";
        syncDepthProperties?.Invoke();
        var relative = workspace.Draft.UsesRelativeDepth;
        var detail = workspace.Draft.Detail;
        MockupPreparationWindow? preparation = null;
        try
        {
            var input = workspace.Draft.CaptureInput();
            var document = workspace.Draft.Parent.Document;
            var directional = workspace.Draft.DirectionalLight;
            var normalModel = settings.SceneLightModel;
            var candidates = document.AllLayers().Select(layer => layer.SceneDepth).Prepend(workspace.Draft.Effect)
                .OfType<SceneDepthEffect>().Where(effect => effect.Registration.SourceLayer == input.Source)
                .Select(effect => effect.Map).ToList();
            if (!relative && !directional && input.Source == null)
            {
                if (document.SceneCamera is { } camera) candidates.Add(camera.Map);
                candidates.AddRange(document.AllLayers().Select(layer => layer.SceneModel?.Map).OfType<MoGeMap>());
            }
            MoGeMap? analysis = null;
            if (candidates.Count > 0)
            {
                var current = await input.Fingerprint(cancellation.Token);
                analysis = candidates.FirstOrDefault(map => (relative ? RelativeSceneDepth.DetailOf(map) == detail :
                    directional ? SceneLightAnalysis.UsesModel(map, normalModel) : MockupDepthAnalyzer.UsesSelectedModel(map)) && current.Matches(map));
            }
            if (analysis == null)
            {
                var problem = relative ? !ModelRunner.CanRun(RelativeSceneDepth.Model)
                    ? "Install Depth Anything V2 Small in Settings → Operations → Built-in Composa operations." : null : directional ? SceneLightProblem(normalModel) : DepthModelProblem;
                if (problem != null)
                {
                    workspace.Status = problem;
                    return false;
                }
                if (IsVisible)
                {
                    preparation = new MockupPreparationWindow(cancellation.Cancel,
                        directional ? "Estimating depth and surface normals" : "Estimating depth",
                        workspace.Draft.Kind switch { SceneDepthKind.Fog => "Preparing fog preview",
                            SceneDepthKind.FocusBlur => "Preparing focus blur preview", SceneDepthKind.SceneLight => "Preparing light preview",
                            _ => "Preparing depth mask" });
                    _ = preparation.ShowDialog(this);
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => preparation.CompleteStage(1), Avalonia.Threading.DispatcherPriority.Background);
                }
                analysis = relative ? await input.AnalyzeRelative(detail, cancellation.Token, PanoramaSetup.UseOnnxGpu(settings)) :
                    directional ? await input.AnalyzeLight(normalModel, AiStorage.Root, settings.UseSelectionGpu, cancellation.Token,
                        PanoramaSetup.LightBackend(settings), normalModel == SceneLightNormalModel.Metric3D
                            ? PanoramaSetup.UseOnnxGpu(settings)
                            : PanoramaSetup.LightBackend(settings) != GeometryBackend.Cpu &&
                              PanoramaSetup.UseOnnxGpu(settings),
                        normalModel == SceneLightNormalModel.Metric3D ? null : PanoramaSetup.LightPython(settings)) :
                    await input.Analyze(MockupDepthAnalyzer, cancellation.Token);
            }
            preparation?.CompleteStage(2);
            SceneDepthCoverage? coverage = null;
            if (workspace.Draft.Kind == SceneDepthKind.RangeMask)
            {
                if (!input.UsesNeuralCoverage) coverage = document.AllLayers().Select(layer => layer.SceneDepth).Prepend(workspace.Draft.Effect)
                    .FirstOrDefault(effect => effect?.Coverage is { IsCurrent: true } && effect.Registration.SourceLayer == input.Source &&
                        ReferenceEquals(effect.Map, analysis) && effect.Registration.SourceWidth == input.SourceWidth &&
                        effect.Registration.SourceHeight == input.SourceHeight)?.Coverage;
                coverage ??= await input.Refine(analysis, cancellation.Token, neural: workspace.Draft.Kind != SceneDepthKind.FocusBlur);
            }
            if (workspace.Analysis != cancellation || VisibleDepthEdit != workspace ||
                !workspace.Draft.Adopt(input, analysis, coverage)) return false;
            workspace.Status = directional ? null : workspace.Draft.Kind == SceneDepthKind.SceneLight
                ? "Drag the light or beam handle." : null;
            RepaintDepth(workspace);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception problem)
        {
            if (workspace.Analysis == cancellation)
            {
                workspace.Status = problem is PanoramaRuntimeException or InvalidDataException ? problem.Message :
                    (workspace.Draft.DirectionalLight ? SceneLightProblem(settings.SceneLightModel) : relative ? null : DepthModelProblem) ?? "Could not analyze the current depth source.";
                System.Diagnostics.Trace.TraceWarning("Scene depth failed: {0}", problem);
            }
            return false;
        }
        finally
        {
            preparation?.Dismiss();
            if (workspace.Analysis == cancellation) workspace.Analysis = null;
            if (VisibleDepthEdit == workspace) syncDepthProperties?.Invoke();
        }
    }

    private static void CancelDepthAnalysis(DepthWorkspace workspace)
    {
        workspace.Analysis?.Cancel();
        workspace.Analysis = null;
    }

    private void RefreshDepthPresentation()
    {
        var workspace = VisibleDepthEdit;
        canvas.ShowDepthEdit(workspace?.Draft, workspace?.Pointer ?? SceneDepthPointer.None,
            workspace?.Pin, workspace?.Radius ?? 20, workspace?.Before ?? false, workspace?.ShowLightMask ?? false, workspace?.LightIndex ?? 0, workspace?.BrushHardness ?? 1);
        if (workspace == null) return;
        layers.IsEnabled = false;
        history.IsEnabled = false;
        FitDepthDock();
        RepaintDepth(workspace);
    }

    private void FitDepthDock()
    {
        if (VisibleMockup != null) return;
        var compact = VisibleDepthEdit != null;
        dock.SetTemporaryCollapse(dock.Section("Layers"), compact);
        dock.SetTemporaryCollapse(dock.Section("History"), compact);
    }

    private void RepaintDepth(DepthWorkspace workspace, SKRect? changed = null, bool interactiveLight = false)
    {
        if (session == null || VisibleDepthEdit != workspace) return;
        var kind = workspace.Draft.Kind;
        var gesture = !workspace.Before && (interactiveLight || canvas.IsDragging);
        if (!gesture) workspace.RememberLight();
        if (kind == SceneDepthKind.SceneLight ||
            (kind is SceneDepthKind.Fog or SceneDepthKind.FocusBlur or SceneDepthKind.RangeMask &&
                (gesture || workspace.RunningLight || canvas.HasDepthGesture)))
        {
            var preview = workspace.Draft.Preview(workspace.Before, gesture && kind == SceneDepthKind.SceneLight);
            workspace.PendingLight?.Ready.TrySetResult(false);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paint = new CanvasView.CameraGesturePaint(++workspace.LightOrder, System.Diagnostics.Stopwatch.GetTimestamp());
            workspace.PendingLight = (preview, gesture ? canvas.DisplayProfile : null, paint, ready);
            workspace.LightFrame = ready.Task;
            if (!workspace.RunningLight)
            {
                workspace.RunningLight = true;
                _ = DrainSceneLight(workspace);
            }
            if (gesture) return;
        }
        else session.ShowMockupViewport(workspace.Draft.Preview(workspace.Before), changed);
        syncDepthProperties?.Invoke();
        canvas.InvalidateCanvas();
    }

    private async Task DrainSceneLight(DepthWorkspace workspace)
    {
        try
        {
            while (workspace.PendingLight is { } item)
            {
                workspace.PendingLight = null;
                try
                {
                    var display = await Task.Run(() =>
                    {
                        item.Paint.BeginRender();
                        var result = item.Display == null ? null : workspace.Draft.RenderGesture(item.Frame, item.Display);
                        if (result == null) SceneDepthDraft.PreparePreview(item.Frame);
                        item.Paint.EndRender();
                        return result;
                    });
                    var publish = session != null && VisibleDepthEdit == workspace && workspace.PendingLight == null && workspace.Draft.IsCurrent;
                    if (publish)
                    {
                        item.Paint.Adopt();
                        canvas.LatestSceneLightPaint = item.Paint;
                        if (display == null) session!.ShowMockupViewport(item.Frame);
                        canvas.ShowSceneLightGesture(display);
                    }
                    else display?.Dispose();
                    item.Ready.TrySetResult(publish);
                }
                catch (Exception error)
                {
                    if (VisibleDepthEdit == workspace) { workspace.Status = error.Message; syncDepthProperties?.Invoke(); }
                    item.Ready.TrySetResult(false);
                }
            }
        }
        finally
        {
            workspace.RunningLight = false;
            if (!depthWorkspaces.ContainsKey(workspace.Draft.Parent)) workspace.Draft.ReleaseLightGesture();
            else if (VisibleDepthEdit == workspace) syncDepthProperties?.Invoke();
        }
    }

    internal Task<bool> WaitSceneLight() => VisibleDepthEdit?.LightFrame ?? Task.FromResult(false);

    private void ChangeLightPoint(SKPoint point, bool aim)
    {
        if (VisibleDepthEdit is not { } state || state.Draft.Controls.LightCount == 0) return;
        var lamp = state.ActiveLight;
        var document = state.Draft.Parent.Document;
        var position = new SKPoint(point.X / document.Width, point.Y / document.Height);
        state.Draft.SetControls(state.Draft.Controls.WithLight(state.LightIndex, aim ? lamp with { Aim = position } : lamp with { Position = position }));
        state.Status = null;
        RepaintDepth(state);
    }

    private void AddLightPoint(SKPoint point)
    {
        if (VisibleDepthEdit is not { } state || state.Draft.Controls.LightCount >= SceneDepthControls.MaxLights) return;
        var doc = state.Draft.Parent.Document;
        if (!new SKRect(0, 0, doc.Width, doc.Height).Contains(point)) return;
        var position = new SKPoint(point.X / doc.Width, point.Y / doc.Height);
        var controls = state.Draft.Controls;
        state.LightIndex = controls.LightCount;
        state.Draft.SetControls(controls with { AdditionalLights = [.. controls.AdditionalLights, new SceneLightControls { Position = position }] });
        state.Pointer = SceneDepthPointer.None;
        state.Status = null;
        RefreshDepthPresentation();
    }

    private void LinkDepth(DepthWorkspace state)
    {
        if (session == state.Linked) { SetSession(state.Draft.Parent); return; }
        if (state.Linked != null) { SetSession(state.Linked); return; }
        state.Linked = new EditorSession(state.Draft.Preview(true)) { SuggestedName = state.Draft.Parent.Title + " · " + Locale.T(DepthName(state.Draft.Kind)) };
        AddSession(state.Linked);
    }

    private void PickDepth(SKPoint point)
    {
        if (VisibleDepthEdit is not { } workspace || workspace.Draft.Effect is not { } effect) return;
        var sampled = effect.Sample(point);
        if (!float.IsFinite(sampled))
        {
            workspace.Status = "There is no valid depth at this point.";
            syncDepthProperties?.Invoke();
            return;
        }
        var controls = workspace.Draft.Controls;
        var width = Math.Max(.05, (controls.Far - controls.Near) * .5);
        var next = workspace.Draft.Kind switch
        {
            SceneDepthKind.RangeMask => controls with { Near = Math.Max(0, sampled - width), Far = Math.Min(1, sampled + width) },
            SceneDepthKind.FocusBlur => controls with { Focus = Math.Round(sampled * 100) / 100 },
            _ => controls with { FogStart = sampled },
        };
        workspace.Draft.SetControls(next);
        workspace.Pin = point;
        workspace.Status = "Depth point sampled.";
        RefreshDepthPresentation();
    }

    private bool FinishSceneDepth(DepthWorkspace workspace, bool apply)
    {
        if (canvas.IsDragging || apply && (workspace.Analysis != null || workspace.RunningLight)) return false;
        if (apply)
        {
            if (!workspace.CanApply)
            {
                ShowNote("Analyze the current depth source before applying.");
                return false;
            }
            try { workspace.Draft.Parent.ApplySceneDepth(workspace.Draft); }
            catch (Exception problem) { ShowProblem(problem.Message); return false; }
        }
        CancelDepthAnalysis(workspace);
        depthWorkspaces.Remove(workspace.Draft.Parent);
        workspace.PendingLight?.Ready.TrySetResult(false);
        workspace.PendingLight = null;
        if (!workspace.RunningLight) workspace.Draft.ReleaseLightGesture();
        workspace.Draft.Parent.ShowMockupViewport(null);
        if (workspace.Linked is { } linked)
        {
            workspace.Linked = null;
            linked.ShowMockupViewport(null);
            if (session == linked) SetSession(workspace.Draft.Parent);
            _ = CloseSession(linked);
        }
        RefreshSmartMockupPresentation();
        RefreshDepthPresentation();
        FitDepthDock();
        RebuildOptions();
        return true;
    }

    private async Task<bool> ReviewDepthClose(DepthWorkspace workspace)
    {
        if (workspace.Initial == workspace.Draft.Effect) return FinishSceneDepth(workspace, false);
        if (session != workspace.Draft.Parent) SetSession(workspace.Draft.Parent);
        var message = Ui.Label(Locale.T("Apply the scene depth edit before closing?"));
        message.MaxWidth = 410;
        message.TextWrapping = TextWrapping.Wrap;
        var dialog = new DialogWindow("Scene Depth", message, "Apply");
        bool? save = null;
        var discard = Ui.TextButton("Discard Draft", () => { save = false; dialog.Close(false); });
        ((StackPanel)((StackPanel)dialog.Content!).Children[1]).Children.Insert(0, discard);
        if (await dialog.Ask(this)) save = true;
        return save is { } apply && FinishSceneDepth(workspace, apply);
    }

    private bool CanPasteDepth(Layer? layer) => session != null && layer?.Adjustment != null && !session.PixelsLocked(layer) &&
        depthMaskClipboard is { } copied && copied.Owner == session &&
        copied.Mask.MatchesGeometry(session.Document);
    private void CopyDepthMask()
    {
        if (session?.ActiveLayer?.SceneDepth is { Kind: SceneDepthKind.RangeMask } mask) depthMaskClipboard = (session, mask);
    }
    private void PasteDepthMask()
    {
        if (session?.ActiveLayer is not { } layer || !CanPasteDepth(layer)) return;
        var effect = depthMaskClipboard!.Value.Mask;
        session.Apply("Paste Depth Range Mask", () => layer.SceneDepth = effect);
        session.InvalidateAll();
        session.NotifyLayersChanged();
    }

    private void BuildDepthProperties(StackPanel body, DepthWorkspace workspace)
    {
        var draft = workspace.Draft;
        var kind = draft.Kind;
        Button ActionButton(string title, string id, Action action)
        {
            return SceneButton(title, action, id);
        }
        void Tool(SceneDepthPointer mode)
        {
            workspace.Pointer = mode;
            workspace.Before = false;
            workspace.Status = mode switch
            {
                SceneDepthPointer.Pick => "Pick a depth point on the canvas.",
                SceneDepthPointer.PlaceLight => "Place the light on the canvas.",
                SceneDepthPointer.NewLight => "Click the canvas to add a light source.",
                SceneDepthPointer.AimLight => "Set the beam direction on the canvas.",
                _ => null
            };
            RefreshDepthPresentation();
        }
        var sources = new[] { new DepthSource(null, Locale.T("Merged scene")) }.Concat(draft.Parent.Document.AllLayers()
            .Where(SceneDepthDraft.IsPhoto).Select(layer => new DepthSource(layer.Id, layer.Name))).ToArray();
        var syncing = false;
        var sourceMenu = new MenuFlyout();
        var sourceChoices = sources.Select(option =>
        {
            var item = new MenuItem { Header = option.Label, ToggleType = MenuItemToggleType.Radio };
            item.Click += (_, _) =>
            {
                if (option.Id == draft.Source) return;
                CancelDepthAnalysis(workspace);
                draft.SetSource(option.Id, option.Id.HasValue && draft.BackgroundOnly);
                workspace.Pin = null;
                workspace.Before = false;
                RepaintDepth(workspace);
                _ = AnalyzeSceneDepth(workspace);
            };
            sourceMenu.Items.Add(item);
            return item;
        }).ToArray();
        var status = Ui.Label("", Palette.Secondary, 11);
        status.Name = "DepthAnalysisStatus";
        status.TextWrapping = TextWrapping.Wrap;
        var analysis = SceneIcon(new Icons.Icon("M20 7v5h-5 M20 12a8 8 0 1 0-2.3 5.7"), "Analyze again", "DepthAnalyze", () =>
        {
            if (workspace.Analysis == null) _ = AnalyzeSceneDepth(workspace);
            else
            {
                CancelDepthAnalysis(workspace);
                workspace.Status = "Depth analysis canceled.";
                syncDepthProperties?.Invoke();
            }
        });
        analysis.ContextFlyout = sourceMenu;
        var pick = ActionButton(kind switch
        {
            SceneDepthKind.RangeMask => "Depth eyedropper",
            SceneDepthKind.FocusBlur => "Pick focus point",
            SceneDepthKind.SceneLight => "Place light",
            _ => "Pick fog start"
        }, "DepthPick", () => Tool(kind == SceneDepthKind.SceneLight ? SceneDepthPointer.PlaceLight : SceneDepthPointer.Pick));
        var before = SceneComparison("DepthBefore", () => { workspace.Before = !workspace.Before; RefreshDepthPresentation(); });
        var progress = SceneProgress("DepthProgress");
        var resetEffect = SceneReset("DepthReset", () =>
        {
            if (canvas.IsDragging) return;
            CancelDepthAnalysis(workspace);
            draft.Reset();
            workspace.Pointer = SceneDepthPointer.None;
            workspace.Pin = null;
            workspace.LightIndex = 0;
            workspace.Before = false;
            workspace.Status = null;
            RefreshDepthPresentation();
            if (!workspace.CanApply) _ = AnalyzeSceneDepth(workspace);
        });
        var directional = draft.DirectionalLight;
        void MoveLightHistory(int step)
        {
            var index = workspace.LightHistoryIndex + step;
            if (index < 0 || index >= workspace.LightHistory.Count) return;
            workspace.LightHistoryIndex = index;
            draft.Restore(workspace.LightHistory[index]);
            workspace.LightIndex = Math.Clamp(workspace.LightIndex, 0, draft.Controls.LightCount - 1);
            workspace.Before = false;
            RepaintDepth(workspace);
        }
        var undoLight = SceneIcon(Icons.Undo, "Undo", "SceneLightUndo", () => MoveLightHistory(-1));
        var redoLight = SceneIcon(Icons.Redo, "Redo", "SceneLightRedo", () => MoveLightHistory(1));
        SetPropertiesHeading(DepthName(kind), directional ? Ui.Row(4, before, undoLight, redoLight, analysis)
            : Ui.Row(4, before, resetEffect, analysis));
        body.Children.AddRange([status, progress]);
        Button[] quality = [];
        Button? installDepth = null;
        if (draft.UsesRelativeDepth)
        {
            quality = Enum.GetValues<SceneDepthDetail>().Select(detail => SceneButton(detail.ToString(), () =>
            {
                if (detail == draft.Detail) return;
                draft.SetDetail(detail);
                _ = AnalyzeSceneDepth(workspace);
            }, "DepthQuality" + detail)).ToArray();
            body.Children.AddRange([SceneSection("Depth quality"), Ui.Segments(quality)]);
            installDepth = SceneButton("Open model settings", async () =>
            {
                await ShowAiSettings(6);
                if (VisibleDepthEdit == workspace && ModelRunner.CanRun(RelativeSceneDepth.Model)) await AnalyzeSceneDepth(workspace);
            }, "DepthModelSettings");
            body.Children.Add(installDepth);
        }
        var presets = kind switch
        {
            SceneDepthKind.Fog => new (string Title, Func<SceneDepthControls, SceneDepthControls> Update)[]
            {
                ("Haze", s => s with { FogStart = .35, Density = 1.75, EdgeSmoothing = .86 }),
                ("Soft", s => s with { FogStart = .50, Density = 1.10, EdgeSmoothing = .92 }),
                ("Dense", s => s with { FogStart = .18, Density = 2.50, EdgeSmoothing = .70 }),
                ("Far distance", s => s with { FogStart = .65, Density = 1.90, EdgeSmoothing = .80 })
            },
            SceneDepthKind.FocusBlur =>
            [
                ("f/1.4", s => s with { Focus = .22, FocusRange = .15, Radius = 32 }),
                ("f/2.0", s => s with { Focus = .18, FocusRange = .25, Radius = 24 }),
                ("f/2.8", s => s with { Focus = .45, FocusRange = .30, Radius = 18 }),
                ("f/8.0", s => s with { Focus = .50, FocusRange = .70, Radius = 8 })
            ],
            SceneDepthKind.SceneLight when !directional =>
            [
                ("Soft", s => LightPreset(s, 1.60f, .10f, .75f, .90f, 0)),
                ("Dramatic", s => LightPreset(s, 2.65f, -.20f, .27f, .84f, .75f)),
                ("Cinema", s => LightPreset(s, 2.30f, -.07f, .45f, .70f, .55f)),
                ("Neon", s => LightPreset(s, 2.90f, -.13f, .35f, .78f, .75f)),
                ("Daylight", s => LightPreset(s, 1.95f, .25f, .82f, .95f, 0))
            ],
            _ => []
        };
        SceneDepthControls LightPreset(SceneDepthControls settings, float strength, float depth, float softness, float area, float rays) =>
            settings.WithLight(workspace.LightIndex, settings.LightAt(workspace.LightIndex) with { Intensity = strength, Depth = depth, Softness = softness, Area = area, Rays = rays });
        var presetButtons = presets.Select(p => SceneButton(p.Title, () =>
        {
            draft.SetControls(p.Update(draft.Controls));
            RepaintDepth(workspace);
        })).ToArray();
        if (presetButtons.Length != 0)
            body.Children.AddRange([SceneSection(kind == SceneDepthKind.FocusBlur ? "Aperture" : "Preset"), SceneButtons(presetButtons)]);
        var controls = new List<(SliderField Field, Func<SceneDepthControls, double> Read)>();
        void Slider(string name, string id, double max, Func<SceneDepthControls, double> read, Func<SceneDepthControls, double, SceneDepthControls> write,
            double step = 1, string format = "0")
        {
            var scrubbing = false;
            var field = Ui.SliderField(name, read(draft.Controls), 0, max, value =>
            {
                if (syncing) return;
                draft.SetControls(write(draft.Controls, value));
                RepaintDepth(workspace, interactiveLight: scrubbing);
            }, step, format, width: 240);
            if (kind is SceneDepthKind.SceneLight or SceneDepthKind.Fog or SceneDepthKind.FocusBlur or SceneDepthKind.RangeMask)
                field.ScrubStateChanged += down => { scrubbing = down; if (!down) RepaintDepth(workspace); };
            field.Name = id;
            UseSceneSlider(field, id == "DepthRadius" ? " px" : kind == SceneDepthKind.SceneLight || id == "DepthFogFalloff" ? "" : "%");
            body.Children.Add(field);
            controls.Add((field, read));
        }
        Action? syncColor = null;
        Control ColorRow(string label, string id, Func<uint> current, Action<uint> write, Control? caption = null)
        {
            var chip = new Border { Width = 13, Height = 13, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
            var hex = Ui.Label("", size: 11);
            var button = SceneButton(label, async () =>
            {
                var original = new SKColor(current());
                void Preview(SKColor color)
                {
                    if (VisibleDepthEdit != workspace || current() == (uint)color) return;
                    write((uint)color);
                    RepaintDepth(workspace);
                }
                Preview(await Prompts.Color(this, label, original, Preview, Composa.ColorManagement.RgbProfile.Srgb, chip) ?? original);
            }, id);
            button.Content = Ui.Row(6, chip, hex);
            Locale.Tip(button, label);
            syncColor = () =>
            {
                var color = current();
                hex.Text = $"#{color & 0x00ffffff:X6}";
                var tint = Color.FromUInt32(color | 0xff000000);
                chip.Background = new SolidColorBrush(tint);
                var background = Palette.Panel.Color;
                var delta = Math.Pow(tint.R - background.R, 2) + Math.Pow(tint.G - background.G, 2) + Math.Pow(tint.B - background.B, 2);
                chip.BorderThickness = new Thickness(delta < 55 * 55 ? 1 : 0);
                chip.BorderBrush = Palette.Secondary;
            };
            return ScenePair(caption ?? Ui.Label(Locale.T(label), Palette.Secondary, 11), button, "*,Auto");
        }
        if (kind == SceneDepthKind.RangeMask)
        {
            Slider("Near depth", "DepthNear", 100, s => s.Near * 100, (s, value) => s with { Near = value / 100, Far = Math.Max(s.Far, value / 100) });
            Slider("Far depth", "DepthFar", 100, s => s.Far * 100, (s, value) => s with { Near = Math.Min(s.Near, value / 100), Far = value / 100 });
            Slider("Range softness", "DepthFeather", 50, s => s.Feather * 100, (s, value) => s with { Feather = value / 100 });
        }
        else if (kind == SceneDepthKind.FocusBlur)
        {
            Slider("Focus depth", "DepthFocus", 100, s => s.Focus * 100, (s, value) => s with { Focus = value / 100 });
            Slider("Sharp range", "DepthSharpRange", 80, s => s.FocusRange * 100, (s, value) => s with { FocusRange = value / 100 });
            Slider("Blur radius", "DepthRadius", 96, s => s.Radius, (s, value) => s with { Radius = value });
            Slider("Highlights", "DepthBlurHighlights", 100, s => s.BlurHighlights * 100, (s, value) => s with { BlurHighlights = value / 100 });
        }
        else if (kind == SceneDepthKind.Fog)
        {
            Slider("Fog start", "DepthFogStart", 100, s => s.FogStart * 100, (s, value) => s with { FogStart = value / 100 });
            Slider("Density", "DepthDensity", 100, s => s.Density * 25, (s, value) => s with { Density = value / 25 });
            Slider("Falloff", "DepthFogFalloff", 3, s => s.FogFalloff, (s, value) => s with { FogFalloff = value }, .05, "0.00");
            Slider("Fade colors", "DepthFogDesaturation", 100, s => s.FogDesaturation * 100, (s, value) => s with { FogDesaturation = value / 100 });
        }
        if (kind is SceneDepthKind.RangeMask or SceneDepthKind.Fog or SceneDepthKind.FocusBlur)
            Slider("Smoothing", "DepthEdgeSmoothing", 100, s => s.EdgeSmoothing * 100, (s, value) => s with { EdgeSmoothing = value / 100 });
        CheckBox? autoFog = null;
        Control? fogColor = null;
        if (kind == SceneDepthKind.Fog)
        {
            autoFog = PropertySwitch("Automatic fog color");
            autoFog.Name = "DepthFogColorAuto";
            autoFog.IsCheckedChanged += (_, _) =>
            {
                if (syncing) return;
                draft.SetControls(draft.Controls with { AutoFogColor = autoFog.IsChecked == true });
                RepaintDepth(workspace);
            };
            var row = ColorRow("Fog color", "DepthFogColor", () => draft.Controls.FogColor, color =>
                draft.SetControls(draft.Controls with { FogColor = color }), autoFog);
            fogColor = ((Panel)row).Children[1];
            body.Children.Add(row);
        }
        Button? aim = null, addLight = null, removeLight = null;
        ComboBox? lightChoices = null;
        SceneLightChoice[] lightSources = [];
        LightDirectionPad? directionPad = null;
        if (kind == SceneDepthKind.SceneLight)
        {
            var lightTemplate = new FuncDataTemplate<SceneLightChoice>((choice, _) =>
            {
                if (choice == null) return null;
                var dot = new ColorSwatch
                {
                    Name = "SceneLightSourceSwatch", Width = 10, Height = 10, CornerRadius = new CornerRadius(5),
                    Background = choice.Color, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
                };
                var label = Ui.Label(choice.Label);
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.VerticalAlignment = VerticalAlignment.Center;
                return PaintLayout.Columns("Auto,*", 6, dot, label);
            });
            lightChoices = new ComboBox
            {
                Name = "SceneLightSources", ItemTemplate = lightTemplate, SelectionBoxItemTemplate = lightTemplate,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center
            };
            lightChoices.SelectionChanged += (_, _) =>
            {
                if (syncing || lightChoices.SelectedIndex < 0) return;
                workspace.LightIndex = lightChoices.SelectedIndex;
                workspace.Pointer = SceneDepthPointer.None;
                RefreshDepthPresentation();
            };
            void AddLight()
            {
                if (!directional) { Tool(SceneDepthPointer.NewLight); return; }
                var current = draft.Controls;
                if (current.LightCount >= SceneDepthControls.MaxLights) return;
                workspace.LightIndex = current.LightCount;
                draft.SetControls(current with { AdditionalLights = [.. current.AdditionalLights,
                    new SceneLightControls { Directional = true, Intensity = 1.85f }] });
                RefreshDepthPresentation();
            }
            addLight = directional ? SceneIcon(Icons.Plus, "Add light", "SceneLightAdd", AddLight)
                : SceneButton("Add light", AddLight, "SceneLightAdd");
            lightChoices.Height = addLight.Height;
            lightChoices.MinHeight = addLight.MinHeight;
            lightChoices.MinWidth = addLight.MinWidth;
            lightChoices.Padding = Palette.CompactCapsulePadding;
            lightChoices.FontSize = 11.5;
            addLight.CornerRadius = Palette.Capsule;
            lightChoices.CornerRadius = addLight.CornerRadius;
            removeLight = SceneIcon(Icons.Trash, "Remove light", "SceneLightRemove", () =>
            {
                var lights = Enumerable.Range(0, draft.Controls.LightCount).Select(draft.Controls.LightAt).ToList();
                if (lights.Count <= 1) return;
                lights.RemoveAt(workspace.LightIndex);
                workspace.LightIndex = Math.Min(workspace.LightIndex, lights.Count - 1);
                draft.SetControls(draft.Controls with { Light = lights[0], AdditionalLights = lights.Skip(1).ToArray() });
                RefreshDepthPresentation();
            });
            body.Children.Add(SceneSection("Light sources"));
            body.Children.Add(ScenePair(lightChoices, directional ? addLight : removeLight, "*,Auto"));
            if (!directional) body.Children.Add(addLight);

        }
        if (directional)
        {
            directionPad = new LightDirectionPad { Name = "SceneLightDirection" };
            directionPad.Changed += (direction, dragging) =>
            {
                var light = workspace.ActiveLight with { Direction = new SKPoint((float)direction.X, (float)direction.Y) };
                draft.SetControls(draft.Controls.WithLight(workspace.LightIndex, light));
                RepaintDepth(workspace, interactiveLight: dragging);
            };
            body.Children.Add(ScenePair(directionPad, Ui.Column(7, SceneSection("Direction"),
                ColorRow("Light color", "SceneLightColor", () => workspace.ActiveLight.Color, color =>
                    draft.SetControls(draft.Controls.WithLight(workspace.LightIndex, workspace.ActiveLight with { Color = color })))), "Auto,*"));
            Slider("Light intensity", "SceneLightIntensity", 4, s => s.LightAt(workspace.LightIndex).Intensity,
                (s, v) => s.WithLight(workspace.LightIndex, s.LightAt(workspace.LightIndex) with { Intensity = (float)v }), .01, "0.00");
            Slider("Concentration", "SceneLightConcentration", 1, s => s.LightAt(workspace.LightIndex).Concentration,
                (s, v) => s.WithLight(workspace.LightIndex, s.LightAt(workspace.LightIndex) with { Concentration = (float)v }), .01, "0.00");
            Slider("Surface texture", "SceneLightTexture", 100, s => s.LightAt(workspace.LightIndex).SurfaceTexture * 100,
                (s, v) => s.WithLight(workspace.LightIndex, s.LightAt(workspace.LightIndex) with { SurfaceTexture = (float)v / 100 }));
        }
        else if (kind == SceneDepthKind.SceneLight)
        {
            void LightSlider(string name, string id, double max, Func<SceneLightControls, double> read,
                Func<SceneLightControls, float, SceneLightControls> write) =>
                Slider(name, id, max, s => read(s.LightAt(workspace.LightIndex)),
                    (s, n) => s.WithLight(workspace.LightIndex, write(s.LightAt(workspace.LightIndex), (float)n)));
            LightSlider("Light intensity", "SceneLightIntensity", 400, l => l.Intensity * 100, (l, n) => l with { Intensity = n / 100 });
            LightSlider("Area", "SceneLightArea", 150, l => l.Area * 100, (l, n) => l with { Area = n / 100 });
            LightSlider("Softness", "SceneLightSoftness", 100, l => l.Softness * 100, (l, n) => l with { Softness = n / 100 });
            LightSlider("Depth", "SceneLightDepth", 125, l => (l.Depth + .25) * 100, (l, n) => l with { Depth = n / 100 - .25f });
            LightSlider("Ray strength", "SceneLightRays", 100, l => l.Rays * 100, (l, n) => l with { Rays = n / 100 });
            body.Children.Add(ColorRow("Light color", "SceneLightColor", () => workspace.ActiveLight.Color, color =>
                draft.SetControls(draft.Controls.WithLight(workspace.LightIndex, workspace.ActiveLight with { Color = color }))));
            aim = ActionButton("Aim rays", "SceneLightAim", () => Tool(SceneDepthPointer.AimLight));
        }
        Button? background = null;
        if (kind == SceneDepthKind.FocusBlur)
        {
            background = SceneButton("Background only", () =>
            {
                var target = draft.Source ?? (draft.Parent.ActiveLayer is { } layer && SceneDepthDraft.IsPhoto(layer) ? layer.Id : null);
                if (target == null) { ShowNote("Choose a photographic layer as the depth source."); return; }
                var changedSource = target != draft.Source;
                draft.SetSource(target, !draft.BackgroundOnly);
                if (changedSource) _ = AnalyzeSceneDepth(workspace);
                else RepaintDepth(workspace);
            }, "DepthBackgroundOnly");
        }
        if (!directional)
        {
            if (kind != SceneDepthKind.Fog) body.Children.Add(SceneSection(kind == SceneDepthKind.FocusBlur ? "Focus mode" : "Canvas controls"));
            body.Children.Add(aim != null ? SceneButtons(pick, aim) : background != null ? SceneButtons(pick, background) : SceneButtons(pick));
        }
        Button? add = null, subtract = null, reset = null;
        Expander? obstacles = null;
        if (kind != SceneDepthKind.Fog)
        {
            add = ActionButton(directional ? "Paint light mask" : kind switch { SceneDepthKind.FocusBlur => "Blur with brush", SceneDepthKind.SceneLight => "Paint obstacle", _ => "Add with brush" },
                "DepthPaintAdd", () => Tool(SceneDepthPointer.Add));
            subtract = ActionButton(directional ? "Erase light mask" : kind switch { SceneDepthKind.FocusBlur => "Keep sharp with brush", SceneDepthKind.SceneLight => "Erase obstacle", _ => "Subtract with brush" },
                "DepthPaintSubtract", () => Tool(SceneDepthPointer.Subtract));
            var size = Ui.SliderField("Brush size", workspace.Radius * 2, 2, 300, value =>
            {
                workspace.Radius = (float)value / 2;
                canvas.ShowDepthEdit(draft, workspace.Pointer, workspace.Pin, workspace.Radius, workspace.Before, workspace.ShowLightMask, workspace.LightIndex, workspace.BrushHardness);
            }, width: 130);
            reset = ActionButton(directional ? "Remove light mask" : "Clear brush corrections", "DepthClearBrush", () => { draft.ClearBrush(workspace.LightIndex); RepaintDepth(workspace); });
            UseSceneSlider(size, " px");
            size.Name = "DepthBrushSize";
            var manual = Ui.Column(4, SceneButtons(add, subtract), size);
            if (directional)
            {
                void AddIcon(Button button, Icons.Icon icon)
                {
                    var label = new TextBlock { Text = (string)button.Content!, FontSize = button.FontSize };
                    var content = Ui.Row(4, Icons.Create(icon, 14), label);
                    label.PropertyChanged += (_, change) =>
                    {
                        if (change.Property == TextBlock.ForegroundProperty)
                            content.Resources["ComposaForeground"] = label.Foreground ?? Palette.Foreground;
                    };
                    Avalonia.Automation.AutomationProperties.SetName(button, label.Text);
                    button.Content = content;
                }
                AddIcon(add, Icons.Brush);
                AddIcon(subtract, Icons.Eraser);
                AddIcon(reset, Icons.Trash);
                reset.HorizontalAlignment = HorizontalAlignment.Left;
                reset.Padding = new Thickness(0, 0, Palette.CompactCapsulePadding.Right, 0);
                var hardness = Ui.SliderField("Brush hardness", workspace.BrushHardness * 100, 0, 100, value =>
                {
                    workspace.BrushHardness = (float)value / 100;
                    canvas.ShowDepthEdit(draft, workspace.Pointer, workspace.Pin, workspace.Radius, workspace.Before,
                        workspace.ShowLightMask, workspace.LightIndex, workspace.BrushHardness);
                }, width: 130);
                hardness.Name = "DepthBrushHardness";
                UseSceneSlider(hardness, "%");
                manual.Children.Add(hardness);
            }
            manual.Children.Add(reset);
            if (kind == SceneDepthKind.SceneLight)
            {
                var showMask = PropertySwitch(directional ? "Show mask" : "Show obstacles on canvas");
                showMask.IsChecked = workspace.ShowLightMask;
                manual.Children.Add(showMask);
                showMask.IsCheckedChanged += (_, _) =>
                {
                    var show = showMask.IsChecked == true;
                    workspace.ShowLightMask = show;
                    canvas.ShowDepthEdit(draft, workspace.Pointer, workspace.Pin, workspace.Radius, workspace.Before, show, workspace.LightIndex, workspace.BrushHardness);
                };
                obstacles = new Expander { Name = "DepthRayObstacles", Header = Locale.T(directional ? "Light mask" : "Obstacle mask"), Content = manual, IsExpanded = workspace.ShowRayObstacles,
                    Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
                if (directional) obstacles.Resources["ExpanderHeaderPadding"] = new Thickness(0, 5, 0, 5);
                obstacles.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Expander.IsExpandedProperty) workspace.ShowRayObstacles = obstacles.IsExpanded;
                };
                body.Children.Add(obstacles);
            }
            else body.Children.AddRange([SceneSection("Manual refinement"), manual]);
        }
        var apply = SceneButton("Apply", () => FinishSceneDepth(workspace, true), "DepthApplyProperties", accent: true);
        var cancel = SceneButton("Cancel", () => FinishSceneDepth(workspace, false), "DepthCancelProperties");
        var footer = ScenePair(cancel, apply, "2*,3*");
        footer.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(footer);
        syncDepthProperties = () =>
        {
            syncing = true;
            for (var index = 0; index < sources.Length; index++)
                sourceChoices[index].IsChecked = sources[index].Id == draft.Source;
            if (background != null) SelectSceneButton(background, draft.BackgroundOnly);
            if (lightChoices != null)
            {
                if (lightSources.Length != draft.Controls.LightCount)
                {
                    lightSources = Enumerable.Range(1, draft.Controls.LightCount)
                        .Select(i => new SceneLightChoice(string.Format(Locale.T("Light {0}"), i), new SolidColorBrush()))
                        .ToArray();
                    lightChoices.ItemsSource = lightSources;
                }
                for (int index = 0; index < lightSources.Length; index++)
                    lightSources[index].Color.Color = Color.FromUInt32(draft.Controls.LightAt(index).Color | 0xff000000);
                lightChoices.SelectedIndex = workspace.LightIndex;
                addLight!.IsEnabled = draft.CanApply && draft.Controls.LightCount < SceneDepthControls.MaxLights;
                SelectSceneButton(addLight, workspace.Pointer == SceneDepthPointer.NewLight);
                removeLight!.IsEnabled = draft.Controls.LightCount > 1;
            }
            foreach (var (field, read) in controls) field.Value = read(draft.Controls);
            for (int i = 0; i < quality.Length; i++) SelectSceneButton(quality[i], i == (int)draft.Detail);
            if (installDepth != null) installDepth.IsVisible = !RelativeSceneDepth.Model.IsInstalled;
            if (autoFog != null) { autoFog.IsChecked = draft.Controls.AutoFogColor; fogColor!.IsEnabled = !draft.Controls.AutoFogColor; }
            syncColor?.Invoke();
            if (directionPad != null)
            {
                var light = workspace.ActiveLight;
                directionPad.Sync(new Vector(light.Direction.X, light.Direction.Y), Color.FromUInt32(light.Color));
            }
            for (var index = 0; index < presets.Length; index++)
                SelectSceneButton(presetButtons[index], presets[index].Update(draft.Controls) == draft.Controls);
            syncing = false;
            var analyzing = workspace.Analysis != null;
            var rendering = workspace.RunningLight && !canvas.IsDragging;
            var ready = workspace.CanApply && !analyzing;
            canvas.DepthEditBusy = analyzing;
            apply.IsEnabled = workspace.ReadyToApply;
            if (workspace.ApplyButton != null) workspace.ApplyButton.IsEnabled = apply.IsEnabled;
            progress.IsVisible = analyzing || rendering;
            resetEffect.IsEnabled = draft.IsCurrent;
            if (obstacles != null) obstacles.IsVisible = directional || workspace.ActiveLight.Rays > 0;
            undoLight.IsEnabled = ready && workspace.LightHistoryIndex > 0;
            redoLight.IsEnabled = ready && workspace.LightHistoryIndex + 1 < workspace.LightHistory.Count;
            pick.IsEnabled = ready;
            if (add != null && subtract != null && reset != null)
            {
                add.IsEnabled = subtract.IsEnabled = ready;
                reset.IsEnabled = draft.Effect?.ForLight(directional ? workspace.LightIndex : 0).Brush != null;
                add.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.Add);
                subtract.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.Subtract);
            }
            pick.Classes.Set("accent", workspace.Pointer is SceneDepthPointer.Pick or SceneDepthPointer.PlaceLight);
            if (aim != null)
            {
                aim.IsEnabled = ready;
                aim.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.AimLight);
            }
            var analysisTitle = Locale.T(workspace.Analysis != null ? "Cancel analysis"
                : workspace.Draft.Effect?.Coverage is { IsCurrent: false } ? "Refresh depth coverage" : "Analyze again");
            Avalonia.Automation.AutomationProperties.SetName(analysis, analysisTitle);
            Locale.Tip(analysis, analysisTitle);
            before.IsChecked = workspace.Before;
            status.IsVisible = !ready || progress.IsVisible || workspace.Status != null;
            status.Text = Locale.T(!draft.IsCurrent ? "The document changed. Reopen the depth edit."
                : analyzing ? "Analyzing depth…"
                : rendering ? "Updating preview…"
                : workspace.Status ?? "Analyze the current depth source before applying.");
        };
        syncDepthProperties();
    }
}
