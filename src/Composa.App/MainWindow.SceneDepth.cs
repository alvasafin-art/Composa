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
    }

    private sealed record DepthSource(Guid? Id, string Label);
    private readonly Dictionary<EditorSession, DepthWorkspace> depthWorkspaces = [];
    private (EditorSession Owner, SceneDepthEffect Mask)? depthMaskClipboard;
    private Action? syncDepthProperties;
    private bool reviewingDepthClose;

    private DepthWorkspace? DepthFor(EditorSession? target) =>
        target != null && depthWorkspaces.TryGetValue(target, out var workspace) ? workspace : null;
    private DepthWorkspace? VisibleDepthEdit => DepthFor(session);

    private static string DepthName(SceneDepthKind kind) => kind switch
    {
        SceneDepthKind.RangeMask => "Depth Range Mask",
        SceneDepthKind.FocusBlur => "Focus Blur by Depth",
        _ => "Distance Fog"
    };

    private bool CanStartDepth(SceneDepthKind kind, Layer? layer = null) => session is { IsEditingChannel: false } active && VisibleMockup == null &&
        VisibleCamera == null && VisibleHarmonize == null && (kind != SceneDepthKind.RangeMask || (layer ?? active.ActiveLayer) is { Adjustment: not null } target && !active.PixelsLocked(target));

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
            workspace.Status = workspace.Draft.MatchesSource ? "Depth ready. Pick a point on the canvas."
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
            var candidates = workspace.Draft.Parent.Document.AllLayers()
                .Select(layer => layer.SceneDepth).Prepend(workspace.Draft.Effect)
                .OfType<SceneDepthEffect>().Where(effect => effect.Registration.SourceLayer == input.Source)
                .Select(effect => effect.Map).Distinct().ToArray();
            MoGeMap? analysis = null;
            if (candidates.Length > 0)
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
            if (workspace.Analysis != cancellation || VisibleDepthEdit != workspace ||
                !workspace.Draft.Adopt(input, analysis)) return false;
            workspace.Status = "Depth ready. Pick a point on the canvas.";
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
            workspace?.Pin, workspace?.Radius ?? 20, workspace?.Before ?? false);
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

    private void RepaintDepth(DepthWorkspace workspace, SKRect? changed = null)
    {
        if (session == null || VisibleDepthEdit != workspace) return;
        session.ShowMockupViewport(workspace.Draft.Preview(workspace.Before), changed);
        syncDepthProperties?.Invoke();
        canvas.InvalidateCanvas();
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
        workspace.Draft.Parent.ShowMockupViewport(null);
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
            workspace.Status = mode == SceneDepthPointer.Pick ? "Pick a depth point on the canvas." : null;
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
            _ => "Pick fog start"
        }, "DepthPick", () => Tool(SceneDepthPointer.Pick));
        body.Children.AddRange([Ui.Label(Locale.T(DepthName(kind)), weight: FontWeight.SemiBold), Ui.Label(Locale.T("Depth source")),
            source, Pair(analysis, pick), status, scale]);
        var controls = new List<(SliderField Field, Func<SceneDepthControls, double> Read)>();
        void Slider(string name, string id, double max, Func<SceneDepthControls, double> read, Func<SceneDepthControls, double, SceneDepthControls> write,
            double step = 1, string format = "0")
        {
            var field = Ui.SliderField(name, read(draft.Controls), 0, max, value =>
            {
                if (syncing) return;
                draft.SetControls(write(draft.Controls, value));
                RepaintDepth(workspace);
            }, step, format, width: 240);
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
        else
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
            body.Children.Add(Ui.Label(Locale.T("Manual refinement"), weight: FontWeight.SemiBold));
            add = ActionButton(kind == SceneDepthKind.FocusBlur ? "Blur with brush" : "Add with brush", "DepthPaintAdd", () => Tool(SceneDepthPointer.Add));
            subtract = ActionButton(kind == SceneDepthKind.FocusBlur ? "Keep sharp with brush" : "Subtract with brush", "DepthPaintSubtract", () => Tool(SceneDepthPointer.Subtract));
            var size = Ui.SliderField("Brush size", workspace.Radius * 2, 2, 300, value =>
            {
                workspace.Radius = (float)value / 2;
                canvas.ShowDepthEdit(draft, workspace.Pointer, workspace.Pin, workspace.Radius, workspace.Before);
            }, width: 130);
            reset = ActionButton("Clear brush corrections", "DepthClearBrush", () => { draft.ClearBrush(); RepaintDepth(workspace); });
            body.Children.AddRange([Pair(add, subtract), size, reset]);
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
            pick.Classes.Set("accent", workspace.Pointer == SceneDepthPointer.Pick);
            analysis.Content = Locale.T(workspace.Analysis == null ? "Analyze again" : "Cancel analysis");
            before.IsEnabled = !workspace.Before;
            after.IsEnabled = workspace.Before;
            status.Text = Locale.T(!draft.IsCurrent ? "The document changed. Reopen the depth edit."
                : workspace.Status ?? (ready ? "Depth ready. Pick a point on the canvas." : "Analyze the current depth source before applying."));
            scale.Text = draft.Effect is { } effect ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                Locale.T("Relative depth · estimated {0:0.00}–{1:0.00} m"),
                effect.Registration.NearMetres, effect.Registration.FarMetres) : "";
        };
        syncDepthProperties();
    }
}
