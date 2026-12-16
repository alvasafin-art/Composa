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
    private sealed class HarmonizeWorkspace(GeometryHarmonizeDraft draft)
    {
        public GeometryHarmonizeDraft Draft { get; } = draft;
        public EditorSession? Linked;
        public bool Before;
        public bool Finishing;
        public HarmonizeHandle Tool;
        public readonly List<SKPoint> Corners = [];
        public CancellationTokenSource? Analysis;
        public Task<bool>? LastFrame;
        public bool Running;
        public int RenderEdge;
        public long WorkId;
        public long Queued;
        public TaskCompletionSource<bool>? Pending;
        public string? Status;
    }

    private readonly Dictionary<EditorSession, HarmonizeWorkspace> geometricHarmonize = [];
    private Action? syncHarmonize;
    private bool reviewingHarmonize;
    private HarmonizeWorkspace? HarmonizeFor(EditorSession? target) => target == null ? null
        : geometricHarmonize.GetValueOrDefault(target) ?? geometricHarmonize.Values.FirstOrDefault(state => state.Linked == target);
    private HarmonizeWorkspace? VisibleHarmonize => HarmonizeFor(session);
    private bool CanStartHarmonize => VisibleSceneModel == null && VisibleCamera == null && VisibleDepthEdit == null && VisibleMockup == null &&
        (VisibleHarmonize != null || GeometryHarmonizeDraft.CanStart(session));

    internal GeometryHarmonizeDraft? StartGeometricHarmonize()
    {
        if (!CanStartHarmonize || session is not { } owner) return null;
        if (VisibleHarmonize is { } existing) { ShowHarmonizeProperties(); return existing.Draft; }
        if (!CommitWarp(owner)) return null;
        owner.FinishText();
        owner.CommitChannelControlEdit();
        canvas.CancelInteraction();
        var caster = owner.ActiveLayer!;
        var receiver = GeometryHarmonizeDraft.Receiver(owner.Document, caster)!;
        var state = new HarmonizeWorkspace(new GeometryHarmonizeDraft(owner, caster, receiver));
        geometricHarmonize.Add(owner, state);
        ShowHarmonizeProperties();
        RefreshHarmonize();
        return state.Draft;
    }

    private void ShowHarmonizeProperties()
    {
        if (settings.CanvasOnly) SetCanvasOnly(false);
        var section = dock.Section("Properties");
        dock.SetVisible(section, true);
        dock.Activate(section);
        RebuildOptions();
        propertiesView.Offset = default;
    }

    private void RefreshHarmonize()
    {
        if (VisibleHarmonize is not { } state)
        {
            canvas.ShowGeometryHarmonize(null, HarmonizeHandle.None);
            return;
        }
        layers.IsEnabled = history.IsEnabled = false;
        dock.SetTemporaryCollapse(dock.Section("Layers"), Bounds.Height < 760);
        dock.SetTemporaryCollapse(dock.Section("History"), Bounds.Height < 760);
        canvas.ShowGeometryHarmonize(state.Before ? null : state.Draft.Settings, state.Tool);
        QueueHarmonize(state, fine: true);
    }

    private void QueueHarmonize(HarmonizeWorkspace state, bool fine)
    {
        if (VisibleHarmonize != state) return;
        state.Pending?.TrySetResult(false);
        state.RenderEdge = fine ? 800 : 410;
        state.WorkId++;
        state.Queued = System.Diagnostics.Stopwatch.GetTimestamp();
        state.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        state.LastFrame = state.Pending.Task;
        if (state.Running) return;
        state.Running = true;
        _ = DrainHarmonize(state);
    }

    private async Task DrainHarmonize(HarmonizeWorkspace state)
    {
        try
        {
            while (state.Pending is { } request)
            {
                state.Pending = null;
                var recipe = state.Draft.Settings;
                var before = state.Before;
                var edge = state.RenderEdge;
                var paint = new CanvasView.CameraGesturePaint(state.WorkId, state.Queued);
                try
                {
                    var frame = await Task.Run(() => before ? state.Draft.Before() : state.Draft.Preview(recipe, edge));
                    var active = VisibleHarmonize == state && state.Draft.Current && state.Pending == null && !state.Finishing;
                    if (active)
                    {
                        session!.ShowMockupViewport(frame);
                        canvas.ShowGeometryHarmonize(state.Before ? null : recipe, state.Tool);
                        canvas.LatestHarmonizePaint = paint;
                        syncHarmonize?.Invoke();
                    }
                    if (!active && !before)
                    {
                        foreach (var shadow in frame.SiblingsOf(state.Draft.Subject)!.Where(layer => layer.ShadowOwner == state.Draft.Subject))
                            shadow.Pixels?.Dispose();
                    }
                    request.TrySetResult(active);
                }
                catch (Exception error)
                {
                    if (VisibleHarmonize == state) { state.Status = error.Message; syncHarmonize?.Invoke(); }
                    request.TrySetResult(false);
                }
            }
        }
        finally { state.Running = false; }
    }

    internal Task<bool> WaitGeometricHarmonize() => VisibleHarmonize?.LastFrame ?? Task.FromResult(false);

    private void ChangeHarmonize(GeometryHarmonizeSettings value, bool fine = true)
    {
        if (VisibleHarmonize is not { } state) return;
        state.Draft.Set(value);
        state.Before = false;
        canvas.ShowGeometryHarmonize(state.Draft.Settings, state.Tool);
        QueueHarmonize(state, fine);
    }

    private void HarmonizeClicked(HarmonizeHandle tool, SKPoint point)
    {
        if (VisibleHarmonize is not { } state) return;
        var value = state.Draft.Settings;
        if (tool == HarmonizeHandle.AutoPlane) { _ = EstimateHarmonizePlane(state, point); return; }
        if (tool == HarmonizeHandle.Plane)
        {
            state.Corners.Add(point);
            if (state.Corners.Count == 4)
            {
                var quad = MockupQuad.FromCorners(state.Corners);
                state.Corners.Clear();
                state.Tool = HarmonizeHandle.None;
                state.Status = quad.IsValid ? "Receiver plane set." : "The four corners must form a convex plane.";
                if (quad.IsValid) ChangeHarmonize(value with { Plane = quad });
            }
            else state.Status = string.Format(Locale.T("Receiver corners · {0}/4"), state.Corners.Count);
            syncHarmonize?.Invoke();
            return;
        }
        ChangeHarmonize(tool switch
        {
            HarmonizeHandle.First => value with { First = point },
            HarmonizeHandle.Second => value with { Second = point },
            HarmonizeHandle.Light => value with { Light = point },
            HarmonizeHandle.End => value.WithEnd(point),
            _ => value
        }, fine: !canvas.IsDragging);
    }

    private async Task EstimateHarmonizePlane(HarmonizeWorkspace state, SKPoint point)
    {
        state.Analysis?.Cancel();
        using var cts = new CancellationTokenSource();
        state.Analysis = cts;
        state.Status = "Analyzing the photo on this device…";
        syncHarmonize?.Invoke();
        try
        {
            var input = state.Draft.CaptureReceiver();
            var map = await input.Analyze(MockupDepthAnalyzer, cts.Token);
            if (VisibleHarmonize != state || state.Analysis != cts || !state.Draft.Current) return;
            state.Status = state.Draft.SuggestSurface(input, map, point) ? "Receiver plane set."
                : "No stable plane here. Mark the four corners.";
            state.Tool = HarmonizeHandle.None;
            RefreshHarmonize();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (state.Analysis == cts)
            {
                state.Status = "No stable plane here. Mark the four corners.";
                System.Diagnostics.Trace.TraceWarning("Harmonize plane: {0}", error);
            }
        }
        finally
        {
            if (state.Analysis == cts) state.Analysis = null;
            if (VisibleHarmonize == state) syncHarmonize?.Invoke();
        }
    }

    private void LinkHarmonize(HarmonizeWorkspace state)
    {
        if (state.Linked == session) { SetSession(state.Draft.Parent); return; }
        if (state.Linked == null)
        {
            state.Linked = new EditorSession(state.Draft.Source.Clone())
            {
                SuggestedName = state.Draft.Parent.Title + " · " + Locale.T("Geometric Harmonize")
            };
            AddSession(state.Linked);
        }
        else SetSession(state.Linked);
    }

    private async Task<bool> FinishHarmonize(HarmonizeWorkspace state, bool apply)
    {
        if (state.Finishing || canvas.IsDragging) return false;
        state.Finishing = true;
        syncHarmonize?.Invoke();
        try
        {
            if (apply)
            {
                var recipe = state.Draft.Settings;
                state.Status = "Rendering the shadows…";
                syncHarmonize?.Invoke();
                var shadows = await Task.Run(() => state.Draft.RenderFinal(recipe));
                if (!state.Draft.Apply(recipe, shadows)) return false;
            }
            state.Analysis?.Cancel();
            geometricHarmonize.Remove(state.Draft.Parent);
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
            FitDepthDock();
            RebuildOptions();
            return true;
        }
        catch (Exception error) { ShowProblem(error.Message); return false; }
        finally { state.Finishing = false; if (VisibleHarmonize == state) syncHarmonize?.Invoke(); }
    }

    private async Task<bool> CloseHarmonize(HarmonizeWorkspace state)
    {
        if (!state.Draft.Changed) return await FinishHarmonize(state, false);
        if (VisibleHarmonize != state) SetSession(state.Draft.Parent);
        var label = Ui.Label(Locale.T("Apply the shadow draft before closing?"));
        var dialog = new DialogWindow("Geometric Harmonize", label, "Apply");
        bool? apply = null;
        var cancel = Ui.TextButton("Discard Draft", () => { apply = false; dialog.Close(false); });
        ((StackPanel)((StackPanel)dialog.Content!).Children[1]).Children.Insert(0, cancel);
        if (await dialog.Ask(this)) apply = true;
        return apply is { } keep && await FinishHarmonize(state, keep);
    }

    private void BuildHarmonizeToolbar(StackPanel row, HarmonizeWorkspace state)
    {
        var compare = Flat("Before", () => { state.Before = !state.Before; RefreshHarmonize(); RebuildOptions(); });
        compare.Content = Locale.T(state.Before ? "After" : "Before");
        compare.Name = "HarmonizeBefore";
        var apply = Ui.TextButton("Apply", () => _ = FinishHarmonize(state, true), accent: true);
        apply.Name = "HarmonizeApply";
        var cancel = Flat("Cancel", () => _ = FinishHarmonize(state, false));
        cancel.Name = "HarmonizeCancel";
        row.Children.AddRange([Ui.Label(Locale.T("Geometric Harmonize"), weight: FontWeight.SemiBold),
            Flat("Properties", ShowHarmonizeProperties), compare, Flat("Linked Draft", () => LinkHarmonize(state)), cancel, apply]);
    }

    private void BuildHarmonizeProperties(StackPanel body, HarmonizeWorkspace state)
    {
        var fields = new List<(SliderField, Func<GeometryHarmonizeSettings, double>)>();
        var syncing = false;
        void Section(string title) => body.Children.Add(Ui.Label(Locale.T(title), weight: FontWeight.SemiBold));
        Button Tool(string label, string id, HarmonizeHandle tool)
        {
            var button = Ui.TextButton(label, () =>
            {
                state.Tool = tool;
                state.Before = false;
                state.Corners.Clear();
                state.Status = tool == HarmonizeHandle.Plane ? "Mark the four corners in order, from the upper left." : null;
                RefreshHarmonize();
            });
            button.Name = id;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            return button;
        }
        void Field(string name, string id, double min, double max, Func<GeometryHarmonizeSettings, double> get,
            Func<GeometryHarmonizeSettings, float, GeometryHarmonizeSettings> set)
        {
            var slider = Ui.SliderField(name, get(state.Draft.Settings), min, max, value =>
            {
                if (!syncing && !state.Finishing) ChangeHarmonize(set(state.Draft.Settings, (float)value), false);
            }, width: 240);
            slider.Name = id;
            slider.Width = double.NaN;
            slider.HorizontalAlignment = HorizontalAlignment.Stretch;
            slider.ScrubStateChanged += down => { if (!down) QueueHarmonize(state, true); };
            fields.Add((slider, get));
            body.Children.Add(slider);
        }
        void Shadow(string title, string id, bool contact)
        {
            Section(title);
            ShadowControls Read(GeometryHarmonizeSettings value) => contact ? value.Contact : value.Cast;
            GeometryHarmonizeSettings Set(GeometryHarmonizeSettings value, ShadowControls look) =>
                contact ? value with { Contact = look } : value with { Cast = look };
            Field("Strength · %", id + "Strength", 0, 100, v => Read(v).Strength * 100, (v, n) => Set(v, Read(v) with { Strength = n / 100 }));
            Field("Softness · px", id + "Softness", 1, 120, v => Read(v).Softness, (v, n) => Set(v, Read(v) with { Softness = n }));
            Button? color = null;
            color = Ui.TextButton("Shadow color…", async () =>
            {
                var value = state.Draft.Settings;
                var original = new SKColor(Read(value).Color);
                void Preview(SKColor color)
                {
                    var current = state.Draft.Settings;
                    var look = Read(current);
                    if (VisibleHarmonize == state && look.Color != (uint)color)
                        ChangeHarmonize(Set(current, look with { Color = (uint)color }));
                }
                Preview(await Prompts.Color(this, "Shadow color…", original, Preview, anchor: color) ?? original);
            });
            color.HorizontalAlignment = HorizontalAlignment.Stretch;
            body.Children.Add(color);
        }

        Section("Receiving surface");
        var coverage = Ui.Combo(Enum.GetValues<ShadowReceiver>(), state.Draft.Settings.Coverage,
            mode => mode == ShadowReceiver.Face ? "Within face and layer mask" : "Continuous plane",
            mode => { if (!syncing) ChangeHarmonize(state.Draft.Settings with { Coverage = mode }); });
        coverage.Name = "HarmonizeCoverage";
        coverage.Width = double.NaN;
        coverage.HorizontalAlignment = HorizontalAlignment.Stretch;
        body.Children.Add(coverage);
        body.Children.Add(Tool("Suggest a plane", "HarmonizeSuggest", HarmonizeHandle.AutoPlane));
        body.Children.Add(Tool("Mark four corners", "HarmonizePlane", HarmonizeHandle.Plane));
        var status = Ui.Label("", Palette.Secondary, 11);
        status.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(status);
        Section("Contact points and source");
        body.Children.Add(Tool("First contact", "HarmonizeFirst", HarmonizeHandle.First));
        body.Children.Add(Tool("Second contact", "HarmonizeSecond", HarmonizeHandle.Second));
        body.Children.Add(Tool("Light position", "HarmonizeLight", HarmonizeHandle.Light));
        body.Children.Add(Tool("Shadow end", "HarmonizeEnd", HarmonizeHandle.End));
        Field("Cast length · %", "HarmonizeLength", 2, 180, v => v.Length * 100, (v, n) => v with { Length = n / 100 });
        Shadow("Contact shadow", "HarmonizeContact", true);
        Shadow("Cast shadow", "HarmonizeCast", false);
        syncHarmonize = () =>
        {
            syncing = true;
            foreach (var (slider, get) in fields) slider.Value = get(state.Draft.Settings);
            coverage.SelectedIndex = (int)state.Draft.Settings.Coverage;
            status.Text = Locale.T(state.Status ?? "Drag the marks on the canvas.");
            syncing = false;
        };
        syncHarmonize();
    }
}
