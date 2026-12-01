using Avalonia;
using Avalonia.Controls;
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
    private sealed class DepthWorkspace(SceneDepthDraft draft)
    {
        public SceneDepthDraft Draft { get; } = draft;
        public CancellationTokenSource? Analysis { get; set; }
        public SceneDepthPointer Pointer { get; set; }
        public SKPoint? Pin { get; set; }
        public bool Before { get; set; }
        public float Radius { get; set; } = 20;
        public string? Status { get; set; }
        public SceneDepthEffect? Initial { get; } = draft.Effect;
        public EditorSession? Linked;
        public bool ShowLightMask;
        public (Document Frame, Composa.ColorManagement.RgbProfile? Display, CanvasView.CameraGesturePaint Paint, TaskCompletionSource<bool> Ready)? PendingLight;
        public Task<bool>? LightFrame;
        public long LightOrder;
        public bool RunningLight;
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

    internal SceneDepthDraft? StartSceneDepth(SceneDepthKind kind, Layer? original = null, bool analyze = true)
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
        original ??= kind == SceneDepthKind.RangeMask || active.ActiveLayer?.SceneDepth?.Kind == kind ? active.ActiveLayer : null;
        if (original != null && active.PixelsLocked(original)) return null;
        var workspace = new DepthWorkspace(new SceneDepthDraft(active, kind, original));
        depthWorkspaces.Add(active, workspace);
        ShowSceneDepthProperties();
        RefreshDepthPresentation();
        if (analyze)
        {
            if (workspace.Draft.Effect == null) _ = AnalyzeSceneDepth(workspace);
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
            if (workspace.Draft.MatchesSource && workspace.Draft.Effect is { Coverage: null, Kind: SceneDepthKind.Fog or SceneDepthKind.RangeMask })
            {
                await AnalyzeSceneDepth(workspace);
                return;
            }
            workspace.Status = workspace.Draft.MatchesSource
                ? workspace.Draft.Effect?.Coverage is { IsCurrent: false }
                    ? "Refresh depth coverage to update the saved edges." : "Depth ready. Pick a point on the canvas."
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
        try
        {
            var input = workspace.Draft.CaptureInput();
            var document = workspace.Draft.Parent.Document;
            var candidates = document.AllLayers().Select(layer => layer.SceneDepth).Prepend(workspace.Draft.Effect)
                .OfType<SceneDepthEffect>().Where(effect => effect.Registration.SourceLayer == input.Source)
                .Select(effect => effect.Map).ToList();
            if (input.Source == null)
            {
                if (document.SceneCamera is { } camera) candidates.Add(camera.Map);
                candidates.AddRange(document.AllLayers().Select(layer => layer.SceneModel?.Map).OfType<MoGeMap>());
            }
            MoGeMap? analysis = null;
            if (candidates.Count > 0)
            {
                var current = await input.Fingerprint(cancellation.Token);
                analysis = candidates.FirstOrDefault(current.Matches);
            }
            if (analysis == null)
            {
                if (!MoGeDepth.Available)
                {
                    workspace.Status = "MoGe-2 is unavailable. Existing project maps remain editable.";
                    return false;
                }
                analysis = await input.Analyze(MockupDepthAnalyzer, cancellation.Token);
            }
            SceneDepthCoverage? coverage = null;
            if (workspace.Draft.Kind is SceneDepthKind.Fog or SceneDepthKind.RangeMask)
            {
                if (!input.UsesExperimentalCoverage) coverage = document.AllLayers().Select(layer => layer.SceneDepth).Prepend(workspace.Draft.Effect)
                    .FirstOrDefault(effect => effect?.Coverage is { IsCurrent: true } && effect.Registration.SourceLayer == input.Source &&
                        ReferenceEquals(effect.Map, analysis) && effect.Registration.SourceWidth == input.SourceWidth &&
                        effect.Registration.SourceHeight == input.SourceHeight)?.Coverage;
                coverage ??= await input.Refine(analysis, cancellation.Token);
            }
            if (workspace.Analysis != cancellation || VisibleDepthEdit != workspace ||
                !workspace.Draft.Adopt(input, analysis, coverage)) return false;
            workspace.Status = workspace.Draft.Kind == SceneDepthKind.SceneLight
                ? "Drag the light or beam handle." : "Depth ready. Pick a point on the canvas.";
            RepaintDepth(workspace);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception problem)
        {
            if (workspace.Analysis == cancellation)
            {
                workspace.Status = "Could not analyze the current depth source.";
                System.Diagnostics.Trace.TraceWarning("Scene depth failed: {0}", problem);
            }
            return false;
        }
        finally
        {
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
            workspace?.Pin, workspace?.Radius ?? 20, workspace?.Before ?? false, workspace?.ShowLightMask ?? false);
        if (workspace == null) return;
        layers.IsEnabled = false;
        history.IsEnabled = false;
        FitDepthDock();
        RepaintDepth(workspace);
    }

    private void FitDepthDock()
    {
        if (VisibleMockup != null) return;
        var compact = VisibleDepthEdit != null && Bounds.Height < 760;
        dock.SetTemporaryCollapse(dock.Section("Layers"), compact);
        dock.SetTemporaryCollapse(dock.Section("History"), compact);
    }

    private void RepaintDepth(DepthWorkspace workspace, SKRect? changed = null, bool interactiveLight = false)
    {
        if (session == null || VisibleDepthEdit != workspace) return;
        var kind = workspace.Draft.Kind;
        var gesture = !workspace.Before && (interactiveLight || canvas.IsDragging);
        if (kind == SceneDepthKind.SceneLight ||
            (kind is SceneDepthKind.Fog or SceneDepthKind.RangeMask && (gesture || workspace.RunningLight || canvas.HasDepthGesture)))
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
        }
    }

    internal Task<bool> WaitSceneLight() => VisibleDepthEdit?.LightFrame ?? Task.FromResult(false);

    private void ChangeLightPoint(SKPoint point, bool aim)
    {
        if (VisibleDepthEdit is not { } state || state.Draft.Controls.Light is not { } lamp) return;
        var document = state.Draft.Parent.Document;
        var position = new SKPoint(point.X / document.Width, point.Y / document.Height);
        state.Draft.SetControls(state.Draft.Controls with { Light = aim ? lamp with { Aim = position } : lamp with { Position = position } });
        state.Status = null;
        RepaintDepth(state);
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
            SceneDepthKind.FocusBlur => controls with { Focus = sampled },
            _ => controls with { FogStart = sampled },
        };
        workspace.Draft.SetControls(next);
        workspace.Pin = point;
        workspace.Status = "Depth point sampled.";
        RefreshDepthPresentation();
    }

    private bool FinishSceneDepth(DepthWorkspace workspace, bool apply)
    {
        if (canvas.IsDragging) return false;
        if (apply)
        {
            if (!workspace.Draft.CanApply)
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
            var button = Ui.TextButton(title, action);
            button.Name = id;
            button.MinWidth = 0;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Content = new TextBlock { Text = Locale.T(title), TextWrapping = TextWrapping.Wrap, TextAlignment = Avalonia.Media.TextAlignment.Center };
            Avalonia.Automation.AutomationProperties.SetName(button, Locale.T(title));
            return button;
        }
        Control Pair(Control a, Control b)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 5 };
            grid.Children.Add(a); Grid.SetColumn(b, 1); grid.Children.Add(b); return grid;
        }
        void Tool(SceneDepthPointer mode)
        {
            workspace.Pointer = mode;
            workspace.Before = false;
            workspace.Status = mode switch
            {
                SceneDepthPointer.Pick => "Pick a depth point on the canvas.",
                SceneDepthPointer.PlaceLight => "Place the light on the canvas.",
                SceneDepthPointer.AimLight => "Set the beam direction on the canvas.",
                _ => null
            };
            RefreshDepthPresentation();
        }
        var sources = new[] { new DepthSource(null, Locale.T("Merged scene")) }.Concat(draft.Parent.Document.AllLayers()
            .Where(SceneDepthDraft.IsPhoto).Select(layer => new DepthSource(layer.Id, layer.Name))).ToArray();
        var syncing = false;
        var source = Ui.Combo(sources, sources.FirstOrDefault(option => option.Id == draft.Source) ?? sources[0],
            option => option.Label, option =>
            {
                if (syncing || option == null) return;
                CancelDepthAnalysis(workspace);
                draft.SetSource(option.Id, draft.BackgroundOnly);
                workspace.Pin = null;
                workspace.Before = false;
                RepaintDepth(workspace);
                _ = AnalyzeSceneDepth(workspace);
            }, double.NaN);
        source.Name = "DepthSource";
        source.HorizontalAlignment = HorizontalAlignment.Stretch;
        var status = Ui.Label("", Palette.Secondary, 11);
        status.Name = "DepthAnalysisStatus";
        status.TextWrapping = TextWrapping.Wrap;
        var scale = Ui.Label("", Palette.Secondary, 11);
        var analysis = ActionButton("Analyze again", "DepthAnalyze", () =>
        {
            if (workspace.Analysis == null) _ = AnalyzeSceneDepth(workspace);
            else
            {
                CancelDepthAnalysis(workspace);
                workspace.Status = "Depth analysis canceled.";
                syncDepthProperties?.Invoke();
            }
        });
        var pick = ActionButton(kind switch
        {
            SceneDepthKind.RangeMask => "Depth eyedropper",
            SceneDepthKind.FocusBlur => "Pick focus point",
            SceneDepthKind.SceneLight => "Place light",
            _ => "Pick fog start"
        }, "DepthPick", () => Tool(kind == SceneDepthKind.SceneLight ? SceneDepthPointer.PlaceLight : SceneDepthPointer.Pick));
        body.Children.AddRange([Ui.Label(Locale.T(DepthName(kind)), weight: FontWeight.SemiBold), Ui.Label(Locale.T("Depth source")),
            source, Pair(analysis, pick), status, scale]);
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
            if (kind is SceneDepthKind.SceneLight or SceneDepthKind.Fog or SceneDepthKind.RangeMask)
                field.ScrubStateChanged += down => { scrubbing = down; if (!down) RepaintDepth(workspace); };
            field.Name = id; field.Width = double.NaN; field.HorizontalAlignment = HorizontalAlignment.Stretch;
            body.Children.Add(field);
            controls.Add((field, read));
        }
        body.Children.Add(Ui.Separator(vertical: false));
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
        }
        else if (kind == SceneDepthKind.Fog)
        {
            Slider("Fog starts at", "DepthFogStart", 100, s => s.FogStart * 100, (s, value) => s with { FogStart = value / 100 });
            Slider("Fog density", "DepthDensity", 5, s => s.Density, (s, value) => s with { Density = value }, .05, "0.00");
            body.Children.Add(ActionButton("Fog color…", "DepthFogColor", async () =>
            {
                var color = await Prompts.Color(this, "Fog color…", new SKColor(draft.Controls.FogColor), profile: Composa.ColorManagement.RgbProfile.Srgb);
                if (color is { } chosen && VisibleDepthEdit == workspace)
                {
                    draft.SetControls(draft.Controls with { FogColor = (uint)chosen });
                    RepaintDepth(workspace);
                }
            }));
        }
        if (kind is SceneDepthKind.RangeMask or SceneDepthKind.Fog)
            Slider("Depth edge smoothing", "DepthEdgeSmoothing", 100, s => s.EdgeSmoothing * 100, (s, value) => s with { EdgeSmoothing = value / 100 });
        Button? aim = null;
        if (kind == SceneDepthKind.SceneLight)
        {
            void LightSlider(string name, string id, double max, Func<SceneLightControls, double> read,
                Func<SceneLightControls, float, SceneLightControls> write) =>
                Slider(name, id, max, s => read(s.Light!), (s, n) => s with { Light = write(s.Light!, (float)n) });
            LightSlider("Light intensity", "SceneLightIntensity", 400, l => l.Intensity * 100, (l, n) => l with { Intensity = n / 100 });
            LightSlider("Light depth", "SceneLightDepth", 125, l => (l.Depth + .25) * 100, (l, n) => l with { Depth = n / 100 - .25f });
            LightSlider("Light softness", "SceneLightSoftness", 100, l => l.Softness * 100, (l, n) => l with { Softness = n / 100 });
            LightSlider("Light area", "SceneLightArea", 150, l => l.Area * 100, (l, n) => l with { Area = n / 100 });
            body.Children.Add(ActionButton("Light color…", "SceneLightColor", async () =>
            {
                var light = draft.Controls.Light!;
                var color = await Prompts.Color(this, "Light color…", new SKColor(light.Color), profile: Composa.ColorManagement.RgbProfile.Srgb);
                if (color is { } chosen && VisibleDepthEdit == workspace)
                {
                    draft.SetControls(draft.Controls with { Light = light with { Color = (uint)chosen } });
                    RepaintDepth(workspace);
                }
            }));
            body.Children.Add(Ui.Label(Locale.T("Light rays"), weight: FontWeight.SemiBold));
            LightSlider("Ray strength", "SceneLightRays", 100, l => l.Rays * 100, (l, n) => l with { Rays = n / 100 });
            aim = ActionButton("Aim rays", "SceneLightAim", () => Tool(SceneDepthPointer.AimLight));
            body.Children.Add(aim);
        }
        CheckBox? background = null;
        if (kind == SceneDepthKind.FocusBlur)
        {
            background = Ui.Check("Blur only this background layer", draft.BackgroundOnly, value =>
            {
                if (syncing) return;
                draft.SetSource(draft.Source, value);
                RepaintDepth(workspace);
            });
            background.Name = "DepthBackgroundOnly";
            body.Children.Add(background);
        }
        Button? add = null, subtract = null, reset = null;
        if (kind != SceneDepthKind.Fog)
        {
            body.Children.Add(Ui.Label(Locale.T(kind == SceneDepthKind.SceneLight ? "Ray obstacles" : "Manual refinement"), weight: FontWeight.SemiBold));
            add = ActionButton(kind switch { SceneDepthKind.FocusBlur => "Blur with brush", SceneDepthKind.SceneLight => "Paint obstacle", _ => "Add with brush" },
                "DepthPaintAdd", () => Tool(SceneDepthPointer.Add));
            subtract = ActionButton(kind switch { SceneDepthKind.FocusBlur => "Keep sharp with brush", SceneDepthKind.SceneLight => "Erase obstacle", _ => "Subtract with brush" },
                "DepthPaintSubtract", () => Tool(SceneDepthPointer.Subtract));
            var size = Ui.SliderField("Brush size", workspace.Radius * 2, 2, 300, value =>
            {
                workspace.Radius = (float)value / 2;
                canvas.ShowDepthEdit(draft, workspace.Pointer, workspace.Pin, workspace.Radius, workspace.Before, workspace.ShowLightMask);
            }, width: 130);
            reset = ActionButton("Clear brush corrections", "DepthClearBrush", () => { draft.ClearBrush(); RepaintDepth(workspace); });
            body.Children.AddRange([Pair(add, subtract), size, reset]);
            if (kind == SceneDepthKind.SceneLight)
                body.Children.Add(Ui.Check("Show obstacles on canvas", workspace.ShowLightMask, show =>
                {
                    workspace.ShowLightMask = show;
                    canvas.ShowDepthEdit(draft, workspace.Pointer, workspace.Pin, workspace.Radius, workspace.Before, show);
                }));
        }
        var before = ActionButton("Before", "DepthBefore", () => { workspace.Before = true; RefreshDepthPresentation(); });
        var after = ActionButton("After", "DepthAfter", () => { workspace.Before = false; RefreshDepthPresentation(); });
        body.Children.Add(Pair(before, after));
        syncDepthProperties = () =>
        {
            syncing = true;
            source.SelectedIndex = Array.FindIndex(sources, candidate => candidate.Id == draft.Source);
            if (background != null) { background.IsEnabled = draft.Source.HasValue; background.IsChecked = draft.BackgroundOnly; }
            foreach (var (field, read) in controls) field.Value = read(draft.Controls);
            syncing = false;
            var ready = draft.CanApply;
            pick.IsEnabled = ready;
            if (add != null && subtract != null && reset != null)
            {
                add.IsEnabled = subtract.IsEnabled = ready;
                reset.IsEnabled = draft.Effect?.Brush != null;
                add.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.Add);
                subtract.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.Subtract);
            }
            pick.Classes.Set("accent", workspace.Pointer is SceneDepthPointer.Pick or SceneDepthPointer.PlaceLight);
            if (aim != null)
            {
                aim.IsEnabled = ready;
                aim.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.AimLight);
            }
            analysis.Content = Locale.T(workspace.Analysis != null ? "Cancel analysis"
                : workspace.Draft.Effect?.Coverage is { IsCurrent: false } ? "Refresh depth coverage" : "Analyze again");
            before.IsEnabled = !workspace.Before;
            after.IsEnabled = workspace.Before;
            status.Text = Locale.T(!draft.IsCurrent ? "The document changed. Reopen the depth edit."
                : workspace.Status ?? (ready ? (kind == SceneDepthKind.SceneLight ? "Drag the light or beam handle." : "Depth ready. Pick a point on the canvas.")
                    : "Analyze the current depth source before applying."));
            scale.Text = draft.Effect is { } effect ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                Locale.T("Relative depth · estimated {0:0.00}–{1:0.00} m"),
                effect.Registration.NearMetres, effect.Registration.FarMetres) : "";
        };
        syncDepthProperties();
    }
}
