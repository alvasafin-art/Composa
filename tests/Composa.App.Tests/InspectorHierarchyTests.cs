using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.IO;
using static Composa.App.Tests.StudioAcceptanceMatrixTests;

namespace Composa.App.Tests;

public class InspectorHierarchyTests
{
    [Fact]
    public void Similar_brightness_paints_get_a_visible_boundary()
    {
        Assert.True(ColorSwatch.NeedsEdge(Colors.Black, Color.Parse("#242527")));
        Assert.True(ColorSwatch.NeedsEdge(Color.Parse("#172B36"), Color.Parse("#242527")));
        Assert.True(ColorSwatch.NeedsEdge(Color.Parse("#FEFCF9"), Color.Parse("#F5F5F5")));
        Assert.False(ColorSwatch.NeedsEdge(Color.Parse("#FB4D21"), Color.Parse("#242527")));
        Assert.True(ColorSwatch.NeedsEdge(Color.Parse("#00FF0000"), Color.Parse("#242527")));
    }

    [AvaloniaFact]
    public void Inspector_search_focus_and_edits_target_the_requested_property_and_instance()
    {
        var window = new MainWindow { Width = 1280, Height = 880 };
        var (document, title, shape) = MakePoster();
        try
        {
            window.Show();
            document.SelectLayer(title.Id);
            window.AddSession(document);
            window.SelectTool(Tool.Move);
            Pump(window);
            T Find<T>(string name) where T : Control =>
                window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name && c.IsEffectivelyVisible);
            var catalog = typeof(MainWindow).GetMethod("InspectorCommands",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var commands = (IEnumerable<Dialogs.Shortcut>)catalog.Invoke(window, null)!;
            var tracking = commands.Single(c => c.Id == "property:InspectorTracking");
            Assert.True(tracking.Enabled!());
            tracking.Run();
            Pump(window);
            var field = Find<NumericUpDown>("InspectorTracking");
            Assert.True(field.IsKeyboardFocusWithin);
            field.Value = 3;
            Pump(window);
            Assert.Equal(3, title.Text!.Tracking);
            Assert.True(document.AddEffect(title, LayerEffectKind.DropShadow));
            Assert.True(document.AddEffect(title, LayerEffectKind.DropShadow));
            document.ClearLayerDetail();
            Pump(window);
            var effects = title.Effects!;
            var second = Find<Button>("InspectEffect1");
            second.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump(window);
            var distance = Find<Control>("LayerEffectProperties").GetVisualDescendants()
                .OfType<SliderField>().Single(slider => slider.Label == "Distance");
            distance.Nudge(5);
            Pump(window);
            Assert.Equal(effects.Entries[0].Shadow, title.Effects!.Entries[0].Shadow);
            Assert.NotEqual(effects.Entries[1].Shadow!.Distance, title.Effects.Entries[1].Shadow!.Distance);
            Find<Button>("BackToLayer").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            document.SelectLayer(shape.Id);
            Pump(window);
            var hex = Find<PaintValueField>("StrokeHex");
            hex.Focus();
            hex.Text = "#765432";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Pump(window);
            Assert.Equal(0xFF765432u, shape.Shape!.Stroke);
            Assert.Equal(0xFF247471u, shape.Shape.Fill);
            document.Undo();
            Pump(window);
            Assert.Null(document.ActiveLayer!.Shape!.Stroke);
        }
        finally { Close(window); }
    }

    [AvaloniaFact]
    public void Text_fill_strength_and_document_colors_preserve_typography_and_switch_cards_with_one_click()
    {
        var window = new MainWindow { Width = 1440, Height = 900 };
        var (editor, title, shape) = MakePoster();
        try
        {
            window.Show();
            editor.SelectLayer(title.Id);
            window.AddSession(editor);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            Pump(window);
            T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name && c.IsEffectivelyVisible);
            void Click(Button button)
            {
                button.BringIntoView();
                Pump(window);
                var p = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(p, MouseButton.Left);
                window.MouseUp(p, MouseButton.Left);
                Pump(window);
            }
            var opacity = Find<PaintValueField>("TextFillOpacity");
            opacity.Text = "43";
            opacity.CommitValue();
            Pump(window);
            Assert.Equal(.43, title.FillOpacity, 4);
            var before = title.Text!;
            Click(Find<Button>("DocumentColorPicker"));
            Find<TextBox>("ColorSearch").Text = $"{shape.Shape!.Fill & 0xffffff:X6}";
            Pump(window);
            Click(Find<Button>("ApplyDocumentColor"));
            Assert.Equal(shape.Shape.Fill, title.Text!.Color);
            Assert.Equal(before.Size, title.Text.Size);
            Assert.Equal(.43, title.FillOpacity, 4);
            Assert.True(editor.AddEffect(title, LayerEffectKind.DropShadow));
            Pump(window);
            Assert.True(Find<Control>("LayerEffectProperties").IsVisible);
            Click(Find<Button>("TextSettings"));
            Assert.True(Find<Control>("TextAdvancedGroup").IsVisible);
            Assert.Null(editor.SelectedEffect);
            Click(Find<Button>("SharedTextStylePicker"));
            var search = Find<TextBox>("StyleSearch");
            search.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(window);
            Assert.True(search.IsKeyboardFocusWithin);
        }
        finally { Close(window); }
    }

    [AvaloniaFact]
    public void Mixed_coordinates_edit_each_selected_layer_as_one_history_step()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        var (editor, title, shape) = MakePoster();
        try
        {
            window.Show();
            window.AddSession(editor);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            editor.SelectLayer(title.Id);
            editor.SelectLayer(shape.Id, extend: true);
            Pump(window);
            var x = window.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "TransformX");
            Assert.Null(x.Value);
            var before = (title.ControlTransform.X, shape.ControlTransform.X);
            x.Value = 112;
            Pump(window);
            Assert.Equal(112, title.ControlTransform.X, 2);
            Assert.Equal(112, shape.ControlTransform.X, 2);
            editor.Undo();
            Pump(window);
            Assert.Equal(before, (editor.Document.Find(title.Id)!.ControlTransform.X, editor.Document.Find(shape.Id)!.ControlTransform.X));
        }
        finally { Close(window); }
    }

    public static bool LocalDocuments => Enabled && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COMPOSA_INSPECTOR_DOCUMENTS"));

    [AvaloniaFact(SkipUnless = nameof(LocalDocuments), Skip = "Set COMPOSA_INSPECTOR_DOCUMENTS to a path-separated list of local inputs.")]
    public async Task Inspector_edits_roundtrip_on_local_documents_without_overwriting_inputs()
    {
        VerifyProfile();
        var inputs = Environment.GetEnvironmentVariable("COMPOSA_INSPECTOR_DOCUMENTS")!.Split(Path.PathSeparator);
        var folder = Folder("real-documents");
        var priorLanguage = Locale.Language;
        Locale.Language = "ru";
        try
        {
            for (int i = 0; i < inputs.Length; ++i)
            {
                var source = inputs[i];
                var snapshot = Path.Combine(folder, $"check-{i}.cmps");
                Assert.DoesNotContain(snapshot, inputs, StringComparer.OrdinalIgnoreCase);
                Assert.False(File.Exists(snapshot));
                var window = new MainWindow { Width = 1440, Height = 900 };
                try
                {
                    window.Show();
                    window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
                    var opening = window.OpenPath(source);
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                    wait.CancelAfter(TimeSpan.FromMinutes(2));
                    while (!opening.IsCompleted)
                    {
                        await Task.Delay(30, wait.Token);
                        if (window.OwnedWindows.SingleOrDefault() is { } dialog)
                        {
                            Assert.Contains(Path.GetFileName(source), dialog.Title);
                            // Confirm PSD conversions with the layered import option.
                            dialog.Close(true);
                        }
                    }
                    var editor = await opening;
                    Assert.NotNull(editor);
                    window.SelectTool(Tool.Move);
                    Pump(window);
                    window.Canvas.Fit();
                    var layers = editor.Document.AllLayers().ToArray();
                    var layer = layers.First(l => l.Pixels != null && !l.IsAdjustment && l.PlacedGradient == null && !editor.PixelsLocked(l));
                    editor.SelectLayer(layer.Id);
                    Pump(window);
                    Capture(window, folder, $"document-{i}");
                    var original = layer.ControlTransform.X;
                    var id = layer.Id;
                    var x = window.GetVisualDescendants().OfType<NumericUpDown>().Single(c => c.Name == "TransformX" && c.IsEffectivelyVisible);
                    x.Value = (decimal)original + 6;
                    Pump(window);
                    Assert.Equal(original + 6, editor.Document.Find(id)!.ControlTransform.X, 2);
                    editor.Undo();
                    Pump(window);
                    Assert.Equal(original, editor.Document.Find(id)!.ControlTransform.X, 2);
                    editor.Redo();
                    Pump(window);
                    ProjectFile.Save(editor.CaptureProject(), snapshot);
                    var reopened = ProjectFile.Load(snapshot);
                    Assert.Equal(layers.Length, reopened.AllLayers().Count());
                    Assert.Equal(original + 6, reopened.Find(id)!.ControlTransform.X, 2);
                    Assert.Equal(layers.Sum(l => l.SmartFilters.Length), reopened.AllLayers().Sum(l => l.SmartFilters.Length));
                    File.AppendAllText(Path.Combine(folder, "results.txt"),
                        $"{i} {Path.GetExtension(source)} {reopened.Width}x{reopened.Height} layers={layers.Length} smartFilters={layers.Sum(l => l.SmartFilters.Length)} edit/undo/redo/save/load OK" + Environment.NewLine);
                }
                finally
                {
                    Close(window);
                    File.Delete(snapshot);
                }
            }
        }
        finally { Locale.Language = priorLanguage; }
    }

    public static bool CaptureEnabled => Enabled;

    [AvaloniaTheory(SkipUnless = nameof(CaptureEnabled), Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.")]
    [InlineData("ru", EditorTheme.DarkNeutral, 100)]
    [InlineData("ru", EditorTheme.Classic, 125)]
    [InlineData("en", EditorTheme.LightNeutral, 150)]
    public void Full_column_handles_two_shadows_expansion_and_retargeting(string language, EditorTheme theme, int dpi)
    {
        VerifyProfile();
        var app = Assert.IsType<App>(Application.Current);
        var old = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var window = new MainWindow();
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            window.SetRenderScaling(dpi / 100.0);
            window.Width = 1280;
            window.Height = 880;
            var (document, title, shape) = MakePoster();
            document.SelectLayer(title.Id);
            Assert.True(document.AddEffect(title, LayerEffectKind.DropShadow));
            Assert.True(document.AddEffect(title, LayerEffectKind.DropShadow));
            document.ClearLayerDetail();
            window.AddSession(document);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            Pump(window);
            window.Canvas.Fit();
            var folder = Folder("inspector", $"{language}-{theme}-{dpi}");
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var group = (DockGroup)dock.Section("Properties").Frame!;
            var column = group.FindAncestorOfType<DockColumn>()!;
            var layout = dock.CaptureLayout();
            Assert.True(dock.Section("Layers").State.Left);
            Pump(window);
            var history = document.History.CurrentId;
            var canvas = window.Canvas.Bounds;
            T Find<T>(string name) where T : Control =>
                window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name && c.IsEffectivelyVisible);
            Rect Bounds(Control control) => new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
            void Click(Button button)
            {
                button.BringIntoView();
                Pump(window);
                var center = Bounds(button).Center;
                window.MouseMove(center);
                window.MouseDown(center, MouseButton.Left);
                window.MouseUp(center, MouseButton.Left);
                Pump(window);
            }
            Capture(window, folder, "01-text-effects");
            var controls = new Control[]
            {
                Find<Control>("TextTypefaceGroup"), Find<Control>("TextSpacingGroup"),
                Find<Control>("TextFormattingGroup"), Find<Button>("InspectEffect0"), Find<Button>("InspectEffect1")
            };
            var rects = controls.Select(Bounds).ToArray();
            for (int i = 1; i < rects.Length; ++i)
                Assert.True(rects[i].Top >= rects[i-1].Bottom - .01, $"{controls[i-1].Name} overlaps {controls[i].Name}");
            Assert.True(rects[1].Top - rects[0].Bottom >= 10);
            Assert.True(rects[^1].Bottom <= window.ClientSize.Height);
            var pin = Bounds(Find<NumericUpDown>("TransformW"));
            Click(Find<Button>("InspectEffect1"));
            Assert.True(Find<Control>("LayerEffectProperties").IsVisible);
            Capture(window, folder, "02-second-shadow");
            Click(Find<Button>("BackToLayer"));
            Click(Find<Button>("TextSettings"));
            Assert.True(Find<Control>("TextAdvancedGroup").IsVisible);
            Capture(window, folder, "03-type");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(window);
            Click(Find<Button>("DocumentColorPicker"));
            Capture(window, folder, "03-colors");
            Click(Find<Button>("SharedTextStylePicker"));
            Capture(window, folder, "03-styles");
            document.SelectLayer(shape.Id);
            Pump(window);
            Assert.Equal(pin, Bounds(Find<NumericUpDown>("TransformW")));
            Assert.True(Find<Button>("SharedAppearanceStylePicker").Bounds.Width >= 24);
            Capture(window, folder, "04-figure");
            var link = Find<Avalonia.Controls.Primitives.ToggleButton>("LinkRectangleCorners");
            if (link.IsChecked == true) Click(link);
            Capture(window, folder, "05-figure");
            if (document.History.CurrentId != history) document.Undo();
            Pump(window);
            Assert.True(Find<Control>("RectangleCornerRadii").IsVisible);
            Assert.Equal(history, document.History.CurrentId);
            Assert.Equal(canvas, window.Canvas.Bounds);
            Assert.Equal(layout, dock.CaptureLayout());
        }
        finally
        {
            Close(window);
            Locale.Language = old.Language;
            app.ApplyTheme(old.CurrentTheme);
        }
    }
}
