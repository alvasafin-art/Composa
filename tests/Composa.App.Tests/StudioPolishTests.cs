using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;
using static Composa.App.Tests.StudioAcceptanceMatrixTests;

namespace Composa.App.Tests;

public class StudioPolishTests
{
    private const string OptIn = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.";
    public static bool RunStudio => StudioAcceptanceWorkflowTests.RunStudio;

    [AvaloniaTheory(Skip = OptIn, SkipUnless = nameof(RunStudio))]
    [InlineData("ru", 560, EditorTheme.LightNeutral)]
    [InlineData("en", 1280, EditorTheme.Classic)]
    public async Task Move_geometry_and_existing_tools_are_accessible(string language, int width, EditorTheme theme)
    {
        var (poster, _, shape) = MakePoster();
        await InEditor(poster, language, width, width == 560 ? 460 : 800, theme, (window, output) =>
        {
            poster.SelectLayer(shape.Id);
            window.SelectTool(Tool.Move);
            var canvas = BoundsIn(window.Canvas, window);
            var history = poster.History.CurrentId;
            var toolbar = window.GetVisualDescendants().OfType<ToolOptionsPanel>().Single();
            Assert.InRange(toolbar.Bounds.Height, 1, 44);
            Capture(window, output, "i04-move-toolbar");
            if (toolbar.More.IsEffectivelyVisible)
            {
                Click(window, toolbar.More);
                var overflow = Visible<Border>(window, "ExtraToolOptions");
                Assert.InRange(BoundsIn(overflow, window).Right, 1, window.ClientSize.Width + 1);
                Assert.InRange(BoundsIn(overflow, window).Bottom, 1, window.ClientSize.Height + 1);
                var first = overflow.GetVisualDescendants().OfType<ToolOptionsPanel.Field>().First();
                Assert.False(first.Divider?.IsVisible == true);
                Capture(window, output, "i04-move-overflow");
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Pump(window);
                Assert.False(overflow.IsAttachedToVisualTree());
                Assert.True(first.Divider?.IsVisible ?? true);
            }
            Assert.Equal(canvas, BoundsIn(window.Canvas, window));
            Assert.Equal(history, poster.History.CurrentId);

            var geometry = Visible<StackPanel>(window, "InspectorGeometry");
            var x = Visible<NumericUpDown>(geometry, "TransformX");
            var y = Visible<NumericUpDown>(geometry, "TransformY");
            var w = Visible<NumericUpDown>(geometry, "TransformW");
            var h = Visible<NumericUpDown>(geometry, "TransformH");
            var link = Visible<ToggleButton>(geometry, "LinkObjectSize");
            h.BringIntoView();
            Capture(window, output, "i03-open-geometry");
            Assert.InRange(Math.Abs(BoundsIn(x, window).Left - BoundsIn(w, window).Left), 0, 1);
            Assert.InRange(Math.Abs(BoundsIn(y, window).Left - BoundsIn(h, window).Left), 0, 1);
            Assert.InRange(Math.Abs(BoundsIn(w, window).Center.Y - BoundsIn(h, window).Center.Y), 0, 1);
            Assert.InRange(Math.Abs(BoundsIn(w, window).Center.Y - BoundsIn(link, window).Center.Y), 0, 1);
            Assert.True(BoundsIn(link, window).Left >= BoundsIn(h, window).Right);
            Assert.True(BoundsIn(link, window).Right <= BoundsIn(geometry, window).Right + 1);
            Assert.Equal(canvas, BoundsIn(window.Canvas, window));
            Assert.Equal(history, poster.History.CurrentId);
            if (width >= 1280)
            {
                var rotateLeft = Visible<Button>(toolbar, "RotateLeft");
                var rotateRight = Visible<Button>(toolbar, "RotateRight");
                Assert.NotEqual(ToolTip.GetTip(rotateLeft), ToolTip.GetTip(rotateRight));
                Click(window, rotateRight);
                Assert.Equal(90, poster.ActiveLayer!.Transform.Rotation);
                window.Canvas.Focus();
                window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
                Pump(window);
                Assert.Equal(history, poster.History.CurrentId);
                Assert.Equal(0, poster.ActiveLayer!.Transform.Rotation);
            }
            return Task.CompletedTask;
        });
    }

    [AvaloniaTheory(Skip = OptIn, SkipUnless = nameof(RunStudio))]
    [InlineData("ru", EditorTheme.DarkNeutral)]
    [InlineData("en", EditorTheme.LightNeutral)]
    public async Task Layer_opacity_text_controls_and_legacy_context_actions(string language, EditorTheme theme)
    {
        var (poster, title, _) = MakePoster();
        await InEditor(poster, language, 1280, 800, theme, (window, output) =>
        {
            poster.SelectLayer(title.Id);
            window.SelectTool(Tool.Text);
            Pump(window);
            var properties = Dock(window).Section("Properties").Content;
            var center = Assert.Single(properties.GetVisualDescendants().OfType<ToggleButton>(),
                button => button.IsEffectivelyVisible && button.Classes.Contains("segment") &&
                    Avalonia.Automation.AutomationProperties.GetName(button) != "Center vertically" &&
                    Equals(ToolTip.GetTip(button), Locale.T("Align center")));
            center.BringIntoView();
            Pump(window);
            Move(window, center);
            Capture(window, output, "i02-text-alignment-hover");
            Click(window, center);
            Capture(window, output, "i02-text-alignment-selected");
            Assert.Equal(Composa.Model.TextAlignment.Center, poster.ActiveLayer!.Text!.Alignment);
            Assert.All(new[] { center.CornerRadius.TopLeft, center.CornerRadius.TopRight,
                center.CornerRadius.BottomLeft, center.CornerRadius.BottomRight }, radius => Assert.True(radius > 0));
            poster.Undo();

            var panel = Dock(window).Section("Layers").Content;
            var opacity = Visible<NumericUpDown>(panel, "LayerOpacity");
            var percent = Visible<TextBlock>(panel, "LayerOpacityPercent");
            var text = opacity.GetVisualDescendants().OfType<TextBox>().Single();
            Capture(window, output, "i11-layer-opacity");
            Assert.Equal(100m, opacity.Value);
            Assert.Equal("%", percent.Text);
            Assert.Equal(Avalonia.Media.TextAlignment.Right, text.TextAlignment);
            var fieldBounds = BoundsIn(opacity, window);
            var suffixBounds = BoundsIn(percent, window);
            Assert.InRange(suffixBounds.Left - fieldBounds.Right, -1, 5);
            Assert.InRange(Math.Abs(suffixBounds.Center.Y - fieldBounds.Center.Y), 0, 1);

            var row = panel.GetVisualDescendants().OfType<Border>().Single(border =>
                border.Tag is Layer layer && layer.Id == title.Id && border.ContextFlyout is MenuFlyout);
            var at = BoundsIn(row, window).Center;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Pump(window);
            var menu = window.GetVisualDescendants().OfType<MenuFlyoutPresenter>().Single();
            var commands = menu.Items.OfType<MenuItem>().ToList();
            MenuItem Command(string label) => commands.Single(item =>
                (item.Header as string)?.TrimEnd('…', '.') == Locale.T(label).TrimEnd('…', '.'));
            var editText = Command("Edit Text…");
            var mockup = Command("Smart Mockup…");
            var rasterize = Command("Rasterize Layer");
            Capture(window, output, "i12-layer-menu");
            Assert.True(commands.IndexOf(mockup) > commands.IndexOf(rasterize));
            Assert.True(editText.IsEnabled);
            editText.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(window);
            Assert.True(poster.IsEditingText);
            Assert.Equal(title.Id, poster.TextEditLayer?.Id);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(window);
            Assert.False(poster.IsEditingText);
            return Task.CompletedTask;
        });
    }

    [AvaloniaFact(Skip = OptIn, SkipUnless = nameof(RunStudio))]
    public async Task Compact_command_search_preserves_keyboard_navigation_and_executes_a_registered_action()
    {
        var session = EditorSession.NewCanvas(480, 320, SKColors.CornflowerBlue);
        await InEditor(session, "en", 560, 460, EditorTheme.Classic, (window, output) =>
        {
            var original = session.ActiveLayer!.Pixels!.GetPixel(10, 10);
            var history = session.History.CurrentId;
            window.Canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            Pump(window);
            var search = window.OwnedWindows.OfType<CommandSearchWindow>().Single();
            var query = Visible<TextBox>(search, "CommandQuery");
            search.KeyTextInput("invert");
            Pump(search);
            Assert.Equal("invert", query.Text);
            var list = Visible<ListBox>(search, "CommandResults");
            var selected = Assert.IsType<ListBoxItem>(list.SelectedItem);
            var filter = search.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Tag, "All"));
            Capture(search, output, "i05-command-search");
            Assert.InRange(query.CornerRadius.TopLeft, 5, 7);
            Assert.InRange(filter.CornerRadius.TopLeft, 5, 7);
            Assert.InRange(selected.CornerRadius.TopLeft, 5, 7);
            Assert.Contains(selected.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>(),
                presenter => ReferenceEquals(presenter.Background, Palette.Selected));
            Assert.Equal("Invert", Assert.IsType<Shortcut>(selected.Tag).Id);
            search.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Assert.NotSame(selected, list.SelectedItem);
            search.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            Assert.Same(selected, list.SelectedItem);
            search.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(window);
            Assert.Empty(window.OwnedWindows);
            Assert.NotEqual(original, session.ActiveLayer!.Pixels!.GetPixel(10, 10));
            session.Undo();
            Assert.Equal(history, session.History.CurrentId);
            return Task.CompletedTask;
        });
    }

    [AvaloniaTheory(Skip = OptIn, SkipUnless = nameof(RunStudio))]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Smart_filter_rows_show_names_and_route_single_and_double_clicks(string language)
    {
        var session = EditorSession.NewCanvas(640, 400, SKColors.CornflowerBlue);
        var pixels = EditorSession.NewCanvas(330, 190, SKColors.Coral).ActiveLayer!.Pixels!;
        var filtered = session.AddImageLayer("Tide", pixels, fit: false);
        session.AddSmartFilter(filtered, new() { Kind = FilterKind.GaussianBlur, Radius = 8, ClampEdges = true });
        session.AddSmartFilter(filtered, new() { Kind = FilterKind.MotionBlur, Radius = 14 });
        await InEditor(session, language, 1280, 800, EditorTheme.Classic, async (window, output) =>
        {
            var history = session.History.CurrentId;
            session.SelectLayer(session.Document.Layers[0].Id);
            Pump(window);
            var panel = Dock(window).Section("Layers").Content;
            Border Row(FilterKind kind) => panel.GetVisualDescendants().OfType<Border>().Single(row =>
                row.Name == "SmartFilterRow" && row.Tag is ValueTuple<Layer, SmartFilter> target &&
                target.Item1.Id == filtered.Id && target.Item2.Settings.Kind == kind);
            TextBlock Name(FilterKind kind) => Visible<TextBlock>(Row(kind), "SmartFilterName");
            foreach (var kind in new[] { FilterKind.MotionBlur, FilterKind.GaussianBlur })
            {
                var label = Name(kind);
                Assert.NotEmpty(label.Text!);
                Assert.False(label.Text!.Contains('…'));
                Assert.True(label.DesiredSize.Width <= label.Bounds.Width + 1);
                Assert.True(Visible<Button>(Row(kind), "SmartFilterVisibility").IsEffectivelyEnabled);
                Assert.True(Visible<Button>(Row(kind), "SmartFilterBlending").IsEffectivelyEnabled);
            }
            Assert.NotEqual(Name(FilterKind.MotionBlur).Text, Name(FilterKind.GaussianBlur).Text);
            Click(window, Name(FilterKind.MotionBlur));
            Assert.Equal(filtered.Id, session.ActiveLayer?.Id);
            Assert.Null(PropertiesTest.Find(window));
            Assert.Equal(history, session.History.CurrentId);
            Capture(window, output, "i09-smart-filter-list");

            var motion = filtered.SmartFilters.Single(filter => filter.Settings.Kind == FilterKind.MotionBlur);
            Click(window, Visible<Button>(Row(FilterKind.MotionBlur), "SmartFilterBlending"));
            Assert.Equal((filtered.Id, motion.Id), session.SelectedFilterBlending);
            Assert.Null(PropertiesTest.Find(window));
            Capture(window, output, "i09-smart-filter-blending");
            var labelCenter = BoundsIn(Name(FilterKind.GaussianBlur), window).Center;
            Click(window, labelCenter);
            Click(window, labelCenter);
            var editor = PropertiesTest.Open(window);
            Assert.True(session.HasPendingEdit);
            Capture(window, output, "i09-smart-filter-double-click");
            PropertiesTest.Press(editor, "Cancel");
            await Until(window, () => PropertiesTest.Find(window) == null && !session.HasPendingEdit, "Smart filter editor did not close.");
            Assert.Equal(history, session.History.CurrentId);
            Assert.Equal(2, session.ActiveLayer!.SmartFilters.Length);
            var row = Row(FilterKind.MotionBlur);
            row.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(window);
            var keyboardEditor = PropertiesTest.Open(window);
            Capture(window, output, "i09-smart-filter-enter");
            PropertiesTest.Press(keyboardEditor, "Cancel");
            await Until(window, () => !session.HasPendingEdit, "Keyboard filter editor did not close.");
            Assert.Equal(history, session.History.CurrentId);
        });
    }

    [AvaloniaFact(Skip = OptIn, SkipUnless = nameof(RunStudio))]
    public async Task Camera_tools_and_ai_rail_preserve_user_layout_and_draft()
    {
        var session = EditorSession.NewCanvas(640, 400, SKColors.CornflowerBlue);
        await InEditor(session, "ru", 1280, 720, EditorTheme.Classic, async (window, output) =>
        {
            var dock = Dock(window);
            var ai = dock.Section("AI Generation");
            var layout = window.CaptureWorkspace();
            var custom = new Dictionary<string, DockPanelState>(layout.Panels);
            custom["Layers"] = custom["Layers"] with { Height = 341 };
            custom["Properties"] = custom["Properties"] with { Height = 273 };
            window.ApplyWorkspace(layout with { Panels = custom });
            Pump(window);
            var original = window.CaptureWorkspace().Panels;
            var viewport = BoundsIn(window.Canvas, window);
            var history = session.History.CurrentId;
            Button AiIcon() => window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "DockPanelIcon" && ReferenceEquals(button.Tag, ai));
            Assert.IsNotType<TextBlock>(AiIcon().Content);
            var iconStrip = Visible<Border>(window, "DockIconStripFrame");
            Capture(window, output, "i01-i10-ai-rail");
            Assert.Equal(Palette.Panel, iconStrip.Background);
            Assert.Equal(Palette.Divider, iconStrip.BorderBrush);
            Assert.Equal(new Thickness(0, 0, 1, 0), iconStrip.BorderThickness);
            Click(window, AiIcon());
            var flyout = Visible<Border>(window, "DockFlyout");
            var prompt = flyout.GetVisualDescendants().OfType<TextBox>().Single(box => box.AcceptsReturn);
            var connect = flyout.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Locale.T("Connect models")));
            prompt.Text = "Проверка черновика";
            Capture(window, output, "i08-ai-flyout");
            Assert.InRange(BoundsIn(flyout, window).Bottom - BoundsIn(connect, window).Bottom, 0, 28);
            Assert.Equal(viewport, BoundsIn(window.Canvas, window));
            Click(window, AiIcon());
            Assert.False(dock.IsFlyout(ai));
            Click(window, AiIcon());
            Assert.Equal("Проверка черновика", prompt.Text);
            Click(window, AiIcon());

            var filter = (Task)typeof(MainWindow).GetMethod("Filter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [FilterKind.CameraRaw])!;
            var editor = PropertiesTest.Open(window);
            await Until(window, () => editor.GetVisualDescendants().OfType<HistogramView>().Single().Histogram != null,
                "Camera Raw did not draw the histogram.");
            window.Height = 460;
            Capture(window, output, "i06-camera-raw-short");
            var hand = Visible<ToggleButton>(window, "PreviewHand");
            var previewButtons = Assert.IsType<StackPanel>(hand.Parent).Children.OfType<Button>().ToArray();
            Assert.Equal(3, previewButtons.Length);
            Assert.All(previewButtons, button =>
                Assert.InRange(Math.Abs(BoundsIn(button, window).Center.X - BoundsIn(hand, window).Center.X), 0, 1));
            var actions = BoundsIn(PropertiesTest.Actions(editor), window);
            Assert.InRange(actions.Bottom, 1, window.ClientSize.Height + 1);
            Assert.InRange(actions.Right, 1, window.ClientSize.Width + 1);
            window.Canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await filter.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.False(session.IsPreviewing);
            Assert.Equal(history, session.History.CurrentId);
            Assert.Equal(original, window.CaptureWorkspace().Panels);
        });
    }

    private static async Task InEditor(EditorSession session, string language, int width, int height, EditorTheme theme,
        Func<MainWindow, string, Task> check)
    {
        VerifyProfile();
        var previousLanguage = Locale.Language;
        var app = (App)Application.Current!;
        var previousTheme = app.CurrentTheme;
        Locale.Language = language;
        var window = new MainWindow { Width = width, Height = height };
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            Pump(window);
            window.Canvas.Fit();
            await check(window, Folder("polish", $"{width}x{height}-{language}-{theme}"));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<CommandSearchWindow>().ToArray()) dialog.Close(null);
            if (PropertiesTest.Find(window) is { } editor) PropertiesTest.Press(editor, "Cancel");
            Close(window);
            Locale.Language = previousLanguage;
            app.ApplyTheme(previousTheme);
        }
    }

    private static SideDock Dock(MainWindow window) => window.GetVisualDescendants().OfType<SideDock>().Single();
    private static T Visible<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name && control.IsEffectivelyVisible);
    private static Rect BoundsIn(Control control, Window window) =>
        new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
    private static void Move(Window window, Control control)
    {
        window.MouseMove(BoundsIn(control, window).Center);
        Pump(window);
    }
    private static void Click(Window window, Control control) => Click(window, BoundsIn(control, window).Center);
    private static void Click(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump(window);
    }
    private static async Task Until(Window window, Func<bool> ready, string error)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!ready() && stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            Pump(window);
        }
        Assert.True(ready(), error);
    }
}
