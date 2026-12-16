using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class VisualParameterTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Clicking_the_thumb_preserves_a_typed_value_beyond_the_track()
    {
        var changes = new List<double>();
        var size = PanelParameter.Create("Size", 120, 0, 500, changes.Add, trackCeiling: 20);
        var window = new Window { Width = 300, Height = 80, Content = size };
        try
        {
            window.Show();
            Pump();
            var at = size.TranslatePoint(new Point(size.ThumbCenter, size.TrackBounds.Center.Y), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
            Assert.Equal(120, size.Value);
            Assert.Empty(changes);
            var before = at + new Vector(0, 5);
            var half = before - new Vector(size.TrackBounds.Width / 2, 0);
            window.MouseDown(before, MouseButton.Left);
            window.MouseMove(half, RawInputModifiers.LeftMouseButton);
            window.MouseUp(half, MouseButton.Left);
            Pump();
            Assert.Equal(10, size.Value);
            Assert.Equal(10, Assert.Single(changes));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.DarkNeutral)]
    [InlineData("en", EditorTheme.LightNeutral)]
    [InlineData("ru", EditorTheme.Classic)]
    public void Neutral_origin_signed_values_and_tracks_survive_reset_and_exact_input(string language, EditorTheme theme)
    {
        var app = Assert.IsType<App>(Application.Current);
        var old = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        app.ApplyTheme(theme);
        var changes = new List<double>();
        var exposure = PanelParameter.Create("Exposure", 1.25, -5, 5, changes.Add, step: .05, format: "0.00", reset: 0);
        var temperature = PanelParameter.Create("Temperature", -40, -100, 100, _ => { }, reset: 0, track: SliderTracks.Temperature);
        var angle = PanelParameter.Create("Angle", 45, -180, 180, _ => { }, reset: 90, unit: "°");
        var radius = PanelParameter.Create("Radius", 25, .1, 1000, _ => { }, step: .1, logarithmic: true, unit: " px");
        var opacity = PanelParameter.Create("Opacity", 67, 0, 100, _ => { }, unit: "%", reset: 100);
        var body = Ui.Column(2, exposure, temperature, angle, radius, opacity);
        body.Margin = new Thickness(12);
        var window = new Window { Width = 304, Height = 186, Background = Palette.Panel, Content = body };
        try
        {
            window.Show();
            Pump();
            var rail = exposure.TrackBounds;
            Assert.Equal(3, rail.Height);
            Assert.Equal(rail.Center.X, exposure.TrackOrigin, 4);
            Assert.Equal(rail.Left + .625 * rail.Width, exposure.ThumbCenter, 4);
            Assert.StartsWith("+", exposure.Readout);
            Assert.StartsWith("-", temperature.Readout);
            Assert.True(temperature.ThumbCenter < temperature.TrackOrigin);
            Assert.Equal(rail.Left + .75 * rail.Width, angle.TrackOrigin, 4);
            Assert.Equal(rail.Left, opacity.TrackOrigin, 4);
            Assert.Equal("67", opacity.Readout);
            Assert.Equal(rail.Left + Math.Log(250) / Math.Log(10000) * rail.Width, radius.ThumbCenter, 4);
            Assert.True(Screenshots.Save(window, $"visual-parameters-{language}-{theme}"));

            var at = exposure.TranslatePoint(new Point(14, exposure.Bounds.Height / 2), window)!.Value;
            for (var i = 0; i < 2; i++)
            {
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
            }
            Pump();
            Assert.Equal(0, Assert.Single(changes));
            Assert.Equal(exposure.TrackOrigin, exposure.ThumbCenter);
            Assert.False(exposure.IsEditing);
            var number = exposure.TranslatePoint(new Point(exposure.Bounds.Width - 12, 14), window)!.Value;
            window.MouseDown(number, MouseButton.Left);
            window.MouseUp(number, MouseButton.Left);
            Pump();
            Assert.True(exposure.IsEditing);
            var box = exposure.GetVisualDescendants().OfType<TextBox>().Single();
            box.Text = (-1.25).ToString(System.Globalization.CultureInfo.CurrentCulture);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.Equal(-1.25, exposure.Value);
            Assert.Equal(rail, exposure.TrackBounds);
            Assert.Equal(2, changes.Count);
        }
        finally
        {
            window.Close();
            Locale.Language = old.Language;
            app.ApplyTheme(old.CurrentTheme);
        }
    }

    [AvaloniaTheory]
    [InlineData("ru", 1280, EditorTheme.DarkNeutral)]
    [InlineData("en", 1024, EditorTheme.Classic)]
    [InlineData("ru", 560, EditorTheme.LightNeutral)]
    public void Text_inspector_keeps_typography_groups_aligned_with_details_beside_them(string language, int width, EditorTheme theme)
    {
        var app = Assert.IsType<App>(Application.Current);
        var old = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var window = new MainWindow { Width = width, Height = 820 };
        var session = EditorSession.NewCanvas(420, 240, new SKColor(244, 234, 221));
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            session.AddText(new SKPoint(64, 120), new TextStyle { Text = "Composa", Size = 46, Color = 0xFF2A4961 });
            window.SelectTool(Tool.Text);
            Pump();
            var names = new[] { "TextTypefaceGroup", "TextSpacingGroup", "TextFormattingGroup" };
            var groups = names.Select(name => window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name)).ToArray();
            for (var i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                Assert.True(group.IsEffectivelyVisible);
                Assert.True(group.Bounds.Width > 150);
                if (i > 0) Assert.True(group.TranslatePoint(default, window)!.Value.Y >= groups[i - 1].TranslatePoint(default, window)!.Value.Y + groups[i - 1].Bounds.Height);
            }
            var chooser = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == "SharedTextStylePicker");
            Assert.True(chooser.Bounds.Width >= 24);
            Assert.True(groups[1].TranslatePoint(default, window)!.Value.Y - groups[0].TranslatePoint(default, window)!.Value.Y - groups[0].Bounds.Height >= 12);
            var alignment = groups[2].GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().ToArray();
            Assert.True(alignment.Length >= 6);
            Assert.All(alignment, button => Assert.True(button.Bounds.Width >= 24 && button.Bounds.Height >= 24));
            var swatch = window.GetVisualDescendants().OfType<ColorSwatch>().Single(c => c.Name == "TextColorSwatch");
            Assert.True(swatch.Bounds.Width >= 24 && swatch.Bounds.Height >= 24);
            Assert.True(Screenshots.Save(window, $"visual-text-{language}-{width}-{theme}"));
            window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == "TextSettings")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump();
            foreach (var action in new[] { "Underline", "Strikethrough" })
            {
                var button = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                    .Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == action);
                Assert.IsType<Viewbox>(button.Content);
            }
            CheckBox Frame() => window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "CompactTextFrame");
            Assert.False(Frame().IsEffectivelyVisible);
            var paragraph = window.GetVisualDescendants().OfType<Button>().Single(button =>
                Avalonia.Automation.AutomationProperties.GetName(button) == "Paragraph");
            Assert.IsType<RadioButton>(paragraph).IsChecked = true;
            Pump();
            Assert.True(Frame().IsEffectivelyVisible);
            Frame().BringIntoView();
            Pump();
            Frame().IsChecked = true;
            Pump();
            Assert.True(session.ActiveLayer!.Text!.CompactFrame);
            Assert.True(Frame().IsEffectivelyVisible);
            Assert.True(Screenshots.Save(window, $"visual-paragraph-{language}-{width}-{theme}"));
        }
        finally
        {
            session.MarkSaved("visual-text.cmps");
            window.Close();
            Locale.Language = old.Language;
            app.ApplyTheme(old.CurrentTheme);
        }
    }
}
