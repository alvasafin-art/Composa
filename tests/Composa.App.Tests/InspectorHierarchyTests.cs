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
            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            Pump(window);
            window.Canvas.Fit();
            var folder = Folder("inspector", $"{language}-{theme}-{dpi}");
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var group = (DockGroup)dock.Section("Properties").Frame!;
            var column = group.FindAncestorOfType<DockColumn>()!;
            var layout = dock.CaptureLayout();
            column.FocusPanel(group);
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
                Find<Control>("TextFormattingGroup"), Find<Control>("TextStyleGroup"),
                Find<Control>("TextAdvancedGroup"), Find<Button>("ObjectSizeDisclosure"),
                Find<Button>("InspectEffect0"), Find<Button>("InspectEffect1")
            };
            var rects = controls.Select(Bounds).ToArray();
            for (int i = 1; i < rects.Length; ++i)
                Assert.True(rects[i].Top >= rects[i-1].Bottom - .01, $"{controls[i-1].Name} overlaps {controls[i].Name}");
            Assert.True(rects[1].Top - rects[0].Bottom >= 10);
            Assert.True(rects[^1].Bottom <= window.ClientSize.Height);
            var headers = controls[4].GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible).Select(Bounds).ToArray();
            Assert.True(headers.Length >= 2);
            Assert.True(headers[1].Top >= headers[0].Bottom);
            Click(Find<Button>("InspectEffect1"));
            Assert.True(Find<Control>("LayerEffectProperties").IsVisible);
            Capture(window, folder, "02-second-shadow");
            Click(Find<Button>("InspectEffect1"));
            Click(Find<Button>("ObjectSizeDisclosure"));
            Assert.True(Find<NumericUpDown>("TransformW").IsVisible);
            Capture(window, folder, "03-text-size");
            document.SelectLayer(shape.Id);
            Pump(window);
            Capture(window, folder, "04-figure-size");
            Assert.True(Find<ComboBox>("SharedAppearanceStylePicker").Bounds.Width >= 125);
            Click(Find<Button>("ObjectSizeDisclosure"));
            Capture(window, folder, "05-figure");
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
