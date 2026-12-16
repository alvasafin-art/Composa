using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using static Composa.App.Tests.StudioAcceptanceMatrixTests;

namespace Composa.App.Tests;

public class StudioAcceptanceWorkflowTests
{
    public static bool RunStudio => Enabled && Environment.GetEnvironmentVariable("COMPOSA_STUDIO_BASELINE") != "1";

    [AvaloniaFact(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(RunStudio))]
    public void Each_tool_keeps_the_same_viewport_across_all_presets()
    {
        VerifyProfile();
        var window = new MainWindow { Width = 1280, Height = 720 };
        var editor = EditorSession.NewCanvas(653, 441, SKColors.Coral);
        var rows = new List<string> { "preset,tool,x,y,width,height,zoom" };
        try
        {
            window.Show();
            window.AddSession(editor);
            var state = editor.History.CurrentId;
            foreach (var preset in Enum.GetValues<EditorLayoutPreset>())
            {
                window.SelectTool(Tool.Move);
                window.ApplyEditorArrangement(preset, AiPanelPlacement.Sidebar, firstArrangement: true);
                Pump(window);
                window.Canvas.Fit();
                Pump(window);
                var canvas = window.Canvas;
                var origin = canvas.TranslatePoint(default, window)!.Value;
                var size = canvas.Bounds.Size;
                var zoom = canvas.Zoom;
                var pageOrigin = canvas.ToScreen(SKPoint.Empty);
                foreach (var tool in Enum.GetValues<Tool>())
                {
                    window.SelectTool(tool);
                    Pump(window);
                    var actual = canvas.TranslatePoint(default, window)!.Value;
                    rows.Add(FormattableString.Invariant($"{preset},{tool},{actual.X},{actual.Y},{canvas.Bounds.Width},{canvas.Bounds.Height},{canvas.Zoom}"));
                    // Legacy object selection is the Object variant of the wand.
                    if (tool == Tool.ObjectSelectionAi)
                    {
                        Assert.Equal(Tool.Wand, editor.Tool);
                        Assert.Equal(WandMode.Object, editor.WandMode);
                    }
                    else Assert.Equal(tool, editor.Tool);
                    Assert.Equal(origin, actual);
                    Assert.Equal(size, canvas.Bounds.Size);
                    Assert.Equal(zoom, canvas.Zoom);
                    Assert.Equal(pageOrigin, canvas.ToScreen(SKPoint.Empty));
                    Assert.Equal(state, editor.History.CurrentId);
                }
            }
        }
        finally
        {
            File.WriteAllLines(Path.Combine(Folder("metrics"), "tool-viewports.csv"), rows);
            Close(window);
        }
    }

    [AvaloniaFact(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(RunStudio))]
    public async Task Demonstrations_roundtrip_history_export_and_tabs()
    {
        VerifyProfile();
        var window = new MainWindow { Width = 1440, Height = 900 };
        var (poster, title, geometry) = MakePoster();
        var photographs = MakeRasterComposition();
        var layers = MakeLayerStack();
        var scenes = Folder("workflows");
        var docs = Folder("documents");
        var files = new[] { Path.Combine(docs, "01-forma.cmps"), Path.Combine(docs, "02-estuary.cmps"), Path.Combine(docs, "03-repetitions.cmps") };
        try
        {
            window.Show();
            window.AddSession(poster);
            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            Pump(window);
            window.Canvas.Fit();
            CaptureToolDetails(window, poster, geometry, scenes);
            window.SelectTool(Tool.Text);
            window.Canvas.EditText(title);
            Pump(window);
            Assert.True(poster.IsEditingText);
            window.KeyTextInput("!");
            Capture(window, scenes, "01-live-text");
            var swatch = window.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "ToolTextColorSwatch");
            var swatchCenter = swatch.TranslatePoint(new Point(swatch.Bounds.Width / 2, swatch.Bounds.Height / 2), window)!.Value;
            window.MouseDown(swatchCenter, MouseButton.Left);
            window.MouseUp(swatchCenter, MouseButton.Left);
            Pump(window);
            Assert.NotNull(PropertiesTest.FindColor(window));
            Capture(window, scenes, "01b-local-palette");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(window);
            Assert.Null(PropertiesTest.FindColor(window));
            Assert.True(poster.IsEditingText);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
            Pump(window);
            Assert.False(poster.IsEditingText);
            Assert.Equal("FORMA!", poster.ActiveLayer!.Text!.Text);
            var editedText = poster.ActiveLayer.Text.Text;
            var edited = poster.History.CurrentId;
            Assert.True(poster.AddEffect(poster.ActiveLayer, LayerEffectKind.DropShadow));
            var shaded = poster.History.CurrentId;
            Assert.NotEqual(edited, shaded);
            poster.Undo();
            Assert.Equal(edited, poster.History.CurrentId);
            Assert.Null(poster.ActiveLayer!.Effects?.Shadow);
            poster.Redo();
            Assert.Equal(shaded, poster.History.CurrentId);
            Assert.Equal(editedText, poster.ActiveLayer!.Text!.Text);
            Assert.NotNull(poster.ActiveLayer.Effects?.Shadow);
            window.SelectTool(Tool.Move);
            Capture(window, scenes, "02-poster-effect");
            var shadowLayer = poster.ActiveLayer;
            var shadowBefore = shadowLayer.Effects!.Shadow;
            poster.SelectedEffect = (shadowLayer.Id, LayerEffectKind.DropShadow);
            Pump(window);
            var handle = window.Canvas.TranslatePoint(Assert.IsType<Point>(window.Canvas.ShadowGrip), window)!.Value;
            var destination = handle + new Vector(35, 14);
            window.MouseDown(handle, MouseButton.Left);
            window.MouseMove(destination, RawInputModifiers.LeftMouseButton);
            window.MouseUp(destination, MouseButton.Left);
            Pump(window);
            Assert.NotEqual(shaded, poster.History.CurrentId);
            Assert.NotEqual(shadowBefore, poster.ActiveLayer!.Effects!.Shadow);
            Capture(window, scenes, "02b-on-canvas-shadow");
            poster.Undo();
            Assert.Equal(shaded, poster.History.CurrentId);
            Assert.Equal(shadowBefore, poster.ActiveLayer!.Effects!.Shadow);
            Assert.True(poster.AddEffect(poster.ActiveLayer, LayerEffectKind.DropShadow));
            Assert.Equal(2, poster.ActiveLayer.Effects!.Entries.Count(effect => effect.Shadow != null));
            Capture(window, scenes, "02c-multiple-shadows");

            SaveVerified(poster, files[0]);
            Assert.Equal(2, ProjectFile.Load(files[0]).Find(title.Id)!.Effects!.Entries.Count(effect => effect.Shadow != null));
            SaveVerified(photographs, files[1]);
            SaveVerified(layers, files[2]);
            var before = poster.History.CurrentId;
            foreach (var file in files.Skip(1))
                Assert.NotNull(await window.OpenPath(file).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Pump(window);
            Assert.Equal(3, window.Sessions.Count);
            Assert.Equal(before, poster.History.CurrentId);
            Assert.All(window.Sessions, session => Assert.False(session.IsModified));
            Assert.Contains(window.Sessions.Single(session => session.FilePath == files[1]).Document.AllLayers(),
                layer => layer.SmartFilters.Length == 2 && layer.SmartObject != null);
            Assert.True(window.Sessions.Single(session => session.FilePath == files[2]).Document.AllLayers().Count() > 40);
            Capture(window, scenes, "03-multiple-documents");

            var selected = window.Session!;
            var export = Path.Combine(scenes, "quick-export.png");
            var selectedState = selected.History.CurrentId;
            await window.ExportImage(true, _ => Task.FromResult<string?>(export))
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            using var image = ImageFiles.Load(export);
            Assert.Equal((selected.Document.Width, selected.Document.Height), (image.Width, image.Height));
            Assert.Equal(selectedState, selected.History.CurrentId);

            if (Environment.GetEnvironmentVariable("COMPOSA_UX_LEGACY") is { Length: > 0 } legacyProject)
            {
                var previous = await window.OpenPath(legacyProject)
                    .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                Assert.NotNull(previous);
                Assert.NotEmpty(previous.Document.AllLayers());
                Assert.False(previous.IsModified);
                Capture(window, scenes, "07-previous-project");
                File.WriteAllLines(Path.Combine(scenes, "07-previous-project-source.txt"),
                    [legacyProject, $"layers={previous.Document.AllLayers().Count()}", $"size={previous.Document.Width}x{previous.Document.Height}"]);
            }
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaFact(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(RunStudio))]
    public async Task Local_editors_search_and_workspace_preserve_context()
    {
        VerifyProfile();
        var window = new MainWindow { Width = 1280, Height = 720 };
        var session = MakeRasterComposition();
        var scenes = Folder("workflows");
        try
        {
            window.Show();
            window.AddSession(session);
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var state = session.History.CurrentId;
            foreach (var preset in Enum.GetValues<EditorLayoutPreset>())
            {
                window.ApplyEditorArrangement(preset, AiPanelPlacement.Sidebar, firstArrangement: true);
                Assert.Equal(preset, window.ReadEditorSetup().Layout);
                Pump(window);
                window.Canvas.Fit();
                Capture(window, scenes, $"layout-{preset}");
                Assert.Equal(state, session.History.CurrentId);
            }

            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            var initial = window.CaptureWorkspace();
            var ai = dock.Section("AI Generation");
            Assert.True(ai.State.IconOnly);
            var aiIcon = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Name == "DockPanelIcon" && ReferenceEquals(button.Tag, ai));
            aiIcon.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dock.IsFlyout(ai));
            Capture(window, scenes, "layout-ai-open");
            var pin = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PinDockPanel");
            pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(ai.State.IconOnly);
            Assert.True(dock.Presents(ai));
            Capture(window, scenes, "layout-ai-pinned");
            var aiBottom = ai.Content.TranslatePoint(new Point(0, ai.Content.Bounds.Height), window);
            Assert.NotNull(aiBottom);
            Assert.InRange(aiBottom.Value.Y, 1, window.Bounds.Height + 1);
            window.ApplyWorkspace(initial);
            var changes = new Dictionary<string, DockPanelState>(initial.Panels);
            changes["Layers"] = changes["Layers"] with { Left = true, Height = 350, Standalone = true };
            changes["Properties"] = changes["Properties"] with { Height = 210, Standalone = true };
            changes["History"] = changes["History"] with { Visible = true, Height = 160, Column = 1, ColumnWeight = .75 };
            window.ApplyWorkspace(initial with { Panels = changes });
            Assert.True(dock.Section("Layers").State.Left);
            Assert.Equal(210, dock.Section("Properties").State.Height);
            Capture(window, scenes, "layout-custom-preserved-zoom");
            window.Canvas.Fit();
            Capture(window, scenes, "layout-custom");
            dock.SetCollapsed(dock.Section("History"), true);
            Assert.DoesNotContain(dock.Section("History"), dock.FocusedPanels);
            dock.Activate(dock.Section("History"));
            Assert.True(dock.Presents(dock.Section("History")));
            window.ApplyWorkspace(initial);
            Assert.Equal(initial.Panels["Layers"], dock.Section("Layers").State);

            session.SelectLayer(session.Document.Layers[1].Id);
            window.SelectTool(Tool.Move);
            Pump(window);
            var camera = Call(window, "Filter", FilterKind.CameraRaw);
            var editor = PropertiesTest.Open(window);
            var histogram = editor.GetVisualDescendants().OfType<HistogramView>().Single();
            var timeout = Stopwatch.StartNew();
            while (histogram.Histogram == null && timeout.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                Pump(window);
            }
            Assert.NotNull(histogram.Histogram);
            Capture(window, scenes, "04-camera-raw");
            window.Height = 460;
            Capture(window, scenes, "05-camera-raw-short");
            var footer = PropertiesTest.Actions(editor);
            Assert.True(footer.IsEffectivelyVisible);
            var corner = footer.TranslatePoint(new Point(footer.Bounds.Width, footer.Bounds.Height), window);
            Assert.NotNull(corner);
            Assert.InRange(corner.Value.Y, 0, window.Bounds.Height + 1);
            Assert.InRange(corner.Value.X, 0, window.Bounds.Width + 1);
            PropertiesTest.Press(editor, "Cancel");
            await camera.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(session.IsPreviewing);
            Assert.Equal(state, session.History.CurrentId);

            window.Height = 720;
            window.Canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            Pump(window);
            var search = window.OwnedWindows.OfType<CommandSearchWindow>().Single();
            search.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "CommandQuery").Text = "invert";
            Capture(search, scenes, "06-find-command");
            search.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(window);
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(state, session.History.CurrentId);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<CommandSearchWindow>().ToArray())
                dialog.Close(null);
            if (PropertiesTest.Find(window) is { } remaining)
                PropertiesTest.Press(remaining, "Cancel");
            Close(window);
        }
    }

    [AvaloniaFact(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(RunStudio))]
    public async Task Settings_footer_matches_button_heights_at_minimum_window()
    {
        VerifyProfile();
        var previousLanguage = Locale.Language;
        var owner = new MainWindow { Width = 1280, Height = 720 };
        try
        {
            Locale.Language = "ru";
            owner.Show();
            var pending = AiDialogs.SettingsDialog(owner, owner.Settings, owner.AiTasks, page: 3);
            Pump(owner);
            var dialog = owner.OwnedWindows.OfType<StudioSettingsWindow>().Single();
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            var folder = Folder("workflows");
            Capture(dialog, folder, "08-settings-minimum");
            var buttons = dialog.FooterButtons.Children.OfType<Button>().ToArray();
            Assert.Equal(2, buttons.Length);
            var metrics = buttons.Select(button =>
            {
                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                    .Single(control => control.Name == "PART_ContentPresenter");
                var label = presenter.GetVisualDescendants().OfType<TextBlock>().Single();
                var start = presenter.TranslatePoint(default, dialog)!.Value;
                var end = presenter.TranslatePoint(new Point(presenter.Bounds.Width, presenter.Bounds.Height), dialog)!.Value;
                var labelCenter = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), presenter)!.Value;
                return (Label: button.Content, Start: start, End: end, Hit: button.Bounds.Size, Paint: presenter.Bounds.Size, Center: labelCenter);
            }).ToArray();
            File.WriteAllLines(Path.Combine(folder, "08-settings-button-metrics.txt"), metrics.Select(value =>
                FormattableString.Invariant($"{value.Label}: origin={value.Start} hit={value.Hit} painted={value.Paint} labelCenter={value.Center}")));
            foreach (var value in metrics)
            {
                Assert.InRange(value.Hit.Height, 32, double.PositiveInfinity);
                Assert.InRange(value.Paint.Height, 32, double.PositiveInfinity);
                Assert.InRange(value.End.X, 0, dialog.Bounds.Width + 1);
                Assert.InRange(value.End.Y, 0, dialog.Bounds.Height + 1);
                Assert.InRange(value.Center.X, value.Paint.Width / 2 - 1, value.Paint.Width / 2 + 1);
                Assert.InRange(value.Center.Y, value.Paint.Height / 2 - 1, value.Paint.Height / 2 + 1);
            }
            Assert.Equal(buttons[0].Bounds.Height, buttons[1].Bounds.Height, 1);
            dialog.Close(false);
            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
        }
        finally
        {
            foreach (var dialog in owner.OwnedWindows.OfType<StudioSettingsWindow>().ToArray()) dialog.Close(false);
            Close(owner);
            Locale.Language = previousLanguage;
        }
    }

    [AvaloniaFact(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(RunStudio))]
    public void Heavy_document_records_tool_transitions_and_frame_memory()
    {
        VerifyProfile();
        var window = new MainWindow { Width = 1920, Height = 1080 };
        var scene = MakeLayerStack(width: 4096, height: 3072, layerCount: 60);
        var folder = Folder("metrics");
        var metrics = new List<string> { "iteration,tool,ready_ms,private_bytes,managed_bytes,frame_buffer_bytes" };
        using var process = Process.GetCurrentProcess();
        try
        {
            window.Show();
            window.AddSession(scene);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            Pump(window);
            window.Canvas.Fit();
            Screenshots.WaitForCanvas(window);
            var state = scene.History.CurrentId;
            var tools = new[] { Tool.Move, Tool.Brush, Tool.Shape, Tool.Text };
            var cycles = int.TryParse(Environment.GetEnvironmentVariable("COMPOSA_STUDIO_SOAK_CYCLES"), out var count)
                ? Math.Clamp(count, 5, 1000) : 12;
            for (var i = 0; i < cycles * tools.Length; i++)
            {
                var tool = tools[i % tools.Length];
                var start = Stopwatch.GetTimestamp();
                window.SelectTool(tool);
                Pump(window);
                Screenshots.WaitForCanvas(window);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                process.Refresh();
                metrics.Add(FormattableString.Invariant($"{i + 1},{tool},{elapsed:F2},{process.PrivateMemorySize64},{GC.GetTotalMemory(false)},{window.Canvas.FrameBufferBytes}"));
                Assert.Equal(tool, scene.Tool);
                Assert.Equal(state, scene.History.CurrentId);
            }
            Capture(window, folder, "heavy-document");
        }
        finally
        {
            File.WriteAllLines(Path.Combine(folder, "heavy-document.csv"), metrics);
            Close(window);
        }
    }

    [AvaloniaFact(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(RunStudio))]
    public async Task Heavy_export_preserves_the_stack_history_and_saved_state()
    {
        VerifyProfile();
        var window = new MainWindow { Width = 1920, Height = 1080 };
        var scene = MakeLayerStack(4096, 3072, 60);
        var folder = Folder("metrics");
        var rows = new List<string> { "effects,composite_ms,export_ms,bytes" };
        try
        {
            window.Show();
            window.AddSession(scene);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            var layer = scene.ActiveLayer!;
            var path = Path.Combine(folder, "poster-4096.png");
            foreach (var count in new[] { 0, 2, 8 })
            {
                for (var i = layer.Effects?.Count ?? 0; i < count; i++)
                    Assert.True(scene.AddEffect(layer, i < 2 ? LayerEffectKind.Stroke : LayerEffectKind.DropShadow));
                Pump(window);
                Screenshots.WaitForCanvas(window);
                var state = scene.History.CurrentId;
                var dirty = scene.IsModified;
                var start = Stopwatch.GetTimestamp();
                var composite = scene.Composite();
                var composited = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var sample = composite.GetPixel(1650, 2920);
                start = Stopwatch.GetTimestamp();
                await window.ExportImage(true, _ => Task.FromResult<string?>(path))
                    .WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
                var exported = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                using var image = ImageFiles.Load(path);
                Assert.Equal((4096, 3072), (image.Width, image.Height));
                Assert.Equal(sample, image.GetPixel(1650, 2920));
                Assert.Equal(dirty, scene.IsModified);
                Assert.Equal(state, scene.History.CurrentId);
                Assert.Equal(count, layer.Effects?.Count ?? 0);
                rows.Add(FormattableString.Invariant($"{count},{composited:F2},{exported:F2},{new FileInfo(path).Length}"));
            }
        }
        finally
        {
            File.WriteAllLines(Path.Combine(folder, "large-export.csv"), rows);
            Close(window);
        }
    }

    private static Task Call(MainWindow window, string method, params object[] args) =>
        (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;

    private static void CaptureToolDetails(MainWindow window, EditorSession poster, Layer shape, string output)
    {
        var properties = window.GetVisualDescendants().OfType<SideDock>().Single().Section("Properties").Content;
        poster.SelectLayer(shape.Id);
        window.SelectTool(Tool.Move);
        Pump(window);
        var size = properties.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Size");
        size.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Capture(window, output, "tool-geometry");
        window.SelectTool(Tool.Shape);
        Pump(window);
        var radii = properties.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "RectangleCornerRadii");
        radii.BringIntoView();
        Capture(window, output, "tool-corner-radii");
        poster.SelectLayer(poster.Document.Layers[0].Id);
        window.SelectTool(Tool.Brush);
        Capture(window, output, "tool-brush");
    }

    private static void SaveVerified(EditorSession session, string path)
    {
        ProjectFile.Save(session.CaptureProject(), path);
        session.MarkSaved(path, session.History.CurrentId);
        var reopened = ProjectFile.Load(path);
        Assert.Equal((session.Document.Width, session.Document.Height), (reopened.Width, reopened.Height));
        Assert.Equal(session.Document.AllLayers().Select(layer => layer.Id), reopened.AllLayers().Select(layer => layer.Id));
    }

    private static EditorSession MakeRasterComposition()
    {
        var session = EditorSession.NewCanvas(1000, 620, new SKColor(35, 57, 71));
        for (var i = 0; i < 2; i++)
        {
            var image = Pixels.NewColor(466, 450, ColorDepth.Eight);
            using (var canvas = new SKCanvas(image))
            using (var paint = new SKPaint { IsAntialias = true })
            {
                SKColor[] colors = i == 0 ? [new(235, 164, 99), new(65, 45, 62)] : [new(157, 220, 216), new(18, 69, 83)];
                using var gradient = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(466, 450),
                    colors, SKShaderTileMode.Clamp);
                paint.Shader = gradient;
                canvas.DrawPaint(paint);
                paint.Shader = null;
                paint.Color = new SKColor(250, 243, 224, 180);
                canvas.DrawCircle(345, 120, 55, paint);
                paint.Color = new SKColor(14, 42, 62, 140);
                canvas.DrawOval(new SKRect(-190, 245, 710, 640), paint);
            }
            session.AddImageLayer(i == 0 ? "Dusk • original" : "Tide • original", image, new SKPoint(254 + i * 492, 292));
        }
        var smart = session.ConvertToSmartObject();
        session.AddSmartFilter(smart, new() { Kind = FilterKind.GaussianBlur, Radius = 2, ClampEdges = true });
        session.AddSmartFilter(smart, new() { Kind = FilterKind.GaussianBlur, Radius = 5, ClampEdges = true });
        session.AddMask(smart);
        session.AddText(new SKPoint(46, 534), new TextStyle
        {
            Text = "ESTUARY   /   FIELD NOTES",
            FontFamily = "Arial",
            Bold = true,
            Size = 35,
            Color = 0xFFEFE5C8
        });
        return session;
    }

    private static EditorSession MakeLayerStack(int width = 1200, int height = 780, int layerCount = 48)
    {
        var session = EditorSession.NewCanvas(width, height, new SKColor(22, 32, 44));
        var colors = new uint[] { 0xFFE9AA70, 0xFFC2685A, 0xFF72AAA1, 0xFFE4D8AB, 0xFF4D727F, 0xFFB08079 };
        var unit = Math.Min(width / 10f, height / 8f);
        for (var i = 0; i < layerCount; i++)
        {
            var x = (i % 8 + 1) * unit;
            var y = (i / 8 + .5f) * unit;
            var shape = new ShapeStyle(i % 2 == 0 ? ShapeKind.Ellipse : ShapeKind.RoundedRectangle, colors[i % colors.Length], unit / 4);
            var layer = session.AddShape(shape, SKRect.Create(x, y, unit * .88f, unit * .85f))!;
            session.Rename(layer, $"Contour {i + 1:D2} / Контур");
            if (i % 7 == 0)
            {
                session.GroupSelectedLayers();
                session.Rename(session.ActiveLayer!, $"Series {i / 7 + 1:D2}");
                if (i % 14 == 0) session.GroupSelectedLayers();
            }
            if (i + 1 < layerCount) session.ClearLayerSelection();
        }
        return session;
    }
}
