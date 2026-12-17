using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class LocalColorTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static T Find<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Click(MainWindow window, Control control, Point? position = null)
    {
        var at = control.TranslatePoint(position ?? new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Pump();
    }

    [AvaloniaTheory]
    [InlineData("en", 950)]
    [InlineData("ru", 600)]
    public void Clicking_each_paint_mode_in_the_popup_previews_and_commits_the_gradient(string language, int height)
    {
        var previous = Locale.Language;
        Locale.Language = language;
        var window = new MainWindow { Width = 1440, Height = height };
        var s = EditorSession.NewCanvas(460, 260, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(s);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            var imported = language == "ru" ? new VectorGradient(GradientRamp.Between(0xff116688, 0xffe5c457))
                { Endpoints = new(0, 0, 1, 1) { IsShapePaint = true } } : null;
            var shape = s.AddShape(new ShapeStyle(ShapeKind.Rectangle, 0xff23547a, 0)
                { FillGradient = imported }, new SKRect(20, 30, 240, 160))!;
            window.SelectTool(Tool.Move);
            Pump();
            var field = Find<PaintValueField>(window, "FillHex");
            var swatch = field.GetVisualParent()!.GetVisualDescendants().OfType<ColorSwatch>().Single();
            swatch.BringIntoView();
            Pump();
            Open(window, swatch);
            var panel = PropertiesTest.Color(window);
            var combo = panel.GetVisualDescendants().OfType<ComboBox>().Single(c => c.ItemCount == 4);
            foreach (var mode in imported == null ? new[] { 1, 2, 3 } : new[] { 2, 1, 3 })
            {
                Click(window, combo);
                Assert.True(combo.IsDropDownOpen);
                var item = Assert.IsType<ComboBoxItem>(combo.ContainerFromIndex(mode));
                var popup = TopLevel.GetTopLevel(item)!;
                var point = item.TranslatePoint(new Rect(item.Bounds.Size).Center, popup)!.Value;
                popup.MouseMove(point);
                popup.MouseDown(point, MouseButton.Left);
                popup.MouseUp(point, MouseButton.Left);
                Pump();
                Assert.Same(panel, PropertiesTest.Color(window));
                Assert.Equal(mode, combo.SelectedIndex);
                Assert.True(panel.GetVisualDescendants().OfType<VectorStopsEditor>().Single().IsEffectivelyVisible);
                var gradient = Assert.IsType<VectorGradient>(shape.Shape!.FillGradient);
                Assert.Equal(mode == 2, gradient.Radial);
                Assert.Equal(mode == 3, gradient.Angular);
            }
            Assert.Null(shape.Shape!.FillGradient!.Endpoints);
            Assert.NotEqual(Palette.PanelRaised.Color, Palette.PaintInput.Color);
            foreach (var name in new[] { "PaintType", "PaintChannels", "PaintOpacityField", "StopPositionField", "StopOpacityField" })
            {
                var fieldControl = Find<Control>(panel, name);
                Assert.Equal(PaintLayout.InputHeight, fieldControl.Bounds.Height);
            }
            Assert.True(Screenshots.Save(window, imported == null ? "inspector-gradient-actual-popup" : "inspector-gradient-ru-compact"));
            PropertiesTest.Press(panel, "Apply");
            Assert.True(shape.Shape!.FillGradient!.Angular);
            s.Undo();
            Assert.Equal(imported, s.ActiveLayer!.Shape!.FillGradient);
        }
        finally { s.MarkSaved("gradient.cmps"); window.Close(); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public void Empty_panel_surface_commits_and_releases_the_active_input()
    {
        var window = new MainWindow { Width = 1440, Height = 950 };
        var s = EditorSession.NewCanvas(460, 260, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(s);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            var shape = s.AddShape(new SKRect(20, 30, 240, 160))!;
            window.SelectTool(Tool.Move);
            Pump();
            var field = Find<PaintValueField>(window, "FillHex");
            field.Focus();
            field.Text = "123456";
            Pump();
            Click(window, window, new Point(window.Width - 42, window.Height - 58));
            Assert.False(field.IsKeyboardFocusWithin);
            Assert.Equal(0x123456u, shape.Shape!.Fill & 0xffffff);
        }
        finally { s.MarkSaved("focus.cmps"); window.Close(); }
    }

    private static WorkingColorPicker Open(MainWindow w, Control source, string? shot = null, Point? at = null)
    {
        var dock = w.GetVisualDescendants().OfType<SideDock>().Single();
        var properties = dock.Section("Properties");
        var frame = properties.Frame;
        var content = Assert.IsType<Grid>(properties.Content).Children.OfType<ScrollViewer>().Single().Content;
        var origin = w.Canvas.TranslatePoint(default, w);
        Click(w, source, at);
        var editor = PropertiesTest.Color(w);
        Assert.Same(frame, properties.Frame);
        Assert.Same(content, Assert.IsType<Grid>(properties.Content).Children.OfType<ScrollViewer>().Single().Content);
        Assert.Equal(origin, w.Canvas.TranslatePoint(default, w));
        var card = Find<Border>(w, "ColorPickerCard");
        var point = card.TranslatePoint(default, w)!.Value;
        Assert.InRange(point.X, 0, w.ClientSize.Width - card.Bounds.Width);
        Assert.InRange(point.Y, 0, w.ClientSize.Height - card.Bounds.Height);
        if (shot != null) Assert.True(Screenshots.Save(w, shot));
        return editor.GetVisualDescendants().OfType<WorkingColorPicker>().Single();
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.LightNeutral)]
    [InlineData("en", EditorTheme.DarkNeutral)]
    public void Text_range_undo_keyboard_background_and_outside_accept(string language, EditorTheme theme)
    {
        var app = Assert.IsType<App>(Application.Current);
        var old = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var window = new MainWindow { Width = 1220, Height = 900 };
        var session = EditorSession.NewCanvas(420, 280, SKColors.Coral);
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            window.AddSession(session);
            window.SelectTool(Tool.Text);
            session.AssignColorProfile(RgbProfile.Rgb1998);
            var edit = session.BeginText(new SKPoint(20, 80));
            window.Canvas.Focus();
            window.KeyTextInput("Studio");
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
            Pump();
            var original = edit.Style;
            void CheckTextVisible()
            {
                var bounds = session.TextEditLayer!.Bounds;
                Point OnScreen(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
                var text = new Rect(OnScreen(bounds.Left, bounds.Top), OnScreen(bounds.Right, bounds.Bottom));
                var card = Find<Border>(window, "ColorPickerCard");
                var popup = new Rect(card.TranslatePoint(default, window)!.Value, card.Bounds.Size);
                Assert.False(popup.Intersects(text), $"The palette {popup} obscures the edited text {text}.");
            }
            var top = Find<ColorSwatch>(window, "ToolTextColorSwatch");
            var picker = Open(window, top, $"local-text-top-{language}");
            CheckTextVisible();
            picker.Set(SKColors.Blue);
            picker.Set(SKColors.Red);
            Assert.Equal("io", edit.SelectedText);
            Assert.Equal((uint)SKColors.Red, edit.ColorAtCaret);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
            Assert.Equal(original, edit.Style);
            Assert.Same(edit, session.TextEdit);
            Assert.True(window.Canvas.IsFocused);
            var side = Find<ColorSwatch>(window, "TextColorSwatch");
            side.BringIntoView();
            Pump();
            picker = Open(window, side, $"local-text-side-{language}");
            CheckTextVisible();
            picker.Set(SKColors.Blue);
            picker.Set(SKColors.Lime);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.Equal(SKColors.Lime, session.Foreground);
            Assert.Equal("io", edit.SelectedText);
            Assert.Equal((uint)SKColors.Lime, edit.ColorAtCaret);
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(original, edit.Style);
            Assert.Equal("io", edit.SelectedText);
            var background = window.GetVisualDescendants().OfType<ColorSwatch>()
                .Single(c => Equals(ToolTip.GetTip(c), Locale.T("Background color")));
            picker = Open(window, background, $"local-background-{language}", new Point(22, 22));
            picker.Set(SKColors.Gold);
            Assert.Equal(original, edit.Style);
            Click(window, background, new Point(22, 22));
            Assert.Null(PropertiesTest.FindColor(window));
            Assert.Equal(SKColors.Gold, session.Background);
            Assert.Equal(SKColors.Lime, session.Foreground);
            Assert.Equal(original, edit.Style);
            Assert.Equal("io", edit.SelectedText);
        }
        finally
        {
            session.FinishText();
            session.MarkSaved("local-color.cmps");
            window.Close();
            Locale.Language = old.Language;
            app.ApplyTheme(old.CurrentTheme);
        }
    }

    [AvaloniaFact]
    public void Enter_commits_text_color_then_a_canvas_click_edits_the_other_text_without_sampling()
    {
        var window = new MainWindow { Width = 1440, Height = 970 };
        var session = EditorSession.NewCanvas(620, 430, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Text);
            var other = session.AddText(new SKPoint(35, 300), session.TextDefaults with
                { Text = "Second", Size = 26, Color = (uint)SKColors.Black });
            var first = session.AddText(new SKPoint(325, 50), session.TextDefaults with
                { Text = "First", Size = 28, Color = (uint)SKColors.Black });
            session.EditText(first)!.SelectAll();
            window.Canvas.Focus();
            Pump();
            var swatch = Find<ColorSwatch>(window, "TextColorSwatch");
            swatch.BringIntoView();
            Pump();
            var picker = Open(window, swatch);
            var field = Find<PaintValueField>(picker, "ColorHex");
            Assert.True(field.Focus());
            field.Text = "29C";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.NotNull(PropertiesTest.FindColor(window));
            Assert.Equal(0xFF2299CCu, session.TextEdit!.ColorAtCaret);
            var pt = window.Canvas.ToScreen(other.Transform.Center);
            Click(window, window.Canvas, pt);
            Assert.Null(PropertiesTest.FindColor(window));
            Assert.Equal(other.Id, session.TextEditLayer?.Id);
            Assert.Equal(0xFF2299CCu, session.Document.Find(first.Id)!.Text!.Color);
            Assert.Equal((uint)SKColors.Black, session.TextEdit!.ColorAtCaret);
            session.FinishText();
            session.Undo();
            Assert.Equal((uint)SKColors.Black, session.Document.Find(first.Id)!.Text!.Color);
        }
        finally { session.FinishText(); session.MarkSaved("text-palette.cmps"); window.Close(); }
    }

    [AvaloniaFact]
    public void Shape_color_eyedropper_is_one_shot_and_Enter_accepts_only_after_the_active_entry()
    {
        var window = new MainWindow { Width = 1440, Height = 950 };
        var session = EditorSession.NewCanvas(500, 400, SKColors.Coral);
        try
        {
            window.Show();
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            var layer = session.AddShape(new ShapeStyle(ShapeKind.Ellipse, 0xFF123456, 0), new SKRect(80, 50, 190, 160))!;
            window.SelectTool(Tool.Move);
            Pump();
            var swatch = Find<PaintValueField>(window, "FillHex").GetVisualParent()!
                .GetVisualDescendants().OfType<ColorSwatch>().Single();
            swatch.BringIntoView();
            Pump();
            var picker = Open(window, swatch);
            var pipette = Find<Button>(window, "LocalColorEyedropper");
            Click(window, pipette);
            Assert.False(picker.IsEffectivelyVisible);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
            Assert.True(picker.IsEffectivelyVisible);
            Assert.Equal(0xFF123456u, layer.Shape!.Fill);
            Click(window, pipette);
            Click(window, window.Canvas, window.Canvas.ToScreen(new SKPoint(40, 15)));
            Assert.Equal(SKColors.Coral, picker.Color);
            Assert.True(picker.IsEffectivelyVisible);
            var red = Find<PaintValueField>(picker, "ColorR");
            Assert.True(red.Focus());
            red.Text = "25";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.NotNull(PropertiesTest.FindColor(window));
            Assert.Equal(25, new SKColor(layer.Shape!.Fill).Red);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.Null(PropertiesTest.FindColor(window));
            Assert.Equal(25, new SKColor(layer.Shape!.Fill).Red);
            session.Undo();
            Assert.Equal(0xFF123456u, session.ActiveLayer!.Shape!.Fill);
        }
        finally { session.MarkSaved("shape-palette.cmps"); window.Close(); }
    }

    [AvaloniaFact]
    public void Small_window_palette_scroll_layer_switch_and_stale_previews()
    {
        var old = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 560, Height = 280 };
        var s = EditorSession.NewCanvas(200, 160, SKColors.Red);
        var other = EditorSession.NewCanvas(200, 160, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(s);
            var raster = s.ActiveLayer!;
            var shape = s.AddShape(new SKRect(20, 30, 120, 140))!;
            window.SelectTool(Tool.Shape);
            Pump();
            var bar = window.GetVisualDescendants().OfType<ToolOptionsPanel>().Single();
            var swatch = bar.GetVisualDescendants().OfType<ColorSwatch>().First();
            swatch.BringIntoView();
            Pump();
            var picker = Open(window, swatch, "local-shape-ru-560");
            Click(window, Find<Button>(window, "LocalColorEyedropper"));
            Click(window, window.Canvas, window.Canvas.ToScreen(new SKPoint(12, 20)));
            Assert.Equal(SKColors.Red, picker.Color);
            Assert.True(picker.IsEffectivelyVisible);
            picker.Set(SKColors.Blue);
            var scroll = Find<ScrollViewer>(window, "ColorPickerScroll");
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
            scroll.ScrollToEnd();
            Pump();
            Assert.True(Screenshots.Save(window, "local-shape-ru-560-scrolled"));
            Assert.Equal((uint)SKColors.Blue, shape.Shape!.Fill);
            s.SelectLayer(raster.Id);
            Pump();
            Assert.Null(PropertiesTest.FindColor(window));
            picker.Set(SKColors.Orange);
            Assert.Equal((uint)SKColors.Blue, shape.Shape!.Fill);
            Assert.Same(raster, s.ActiveLayer);
            Assert.False(s.IsInteracting);
            window.Height = 820;
            Pump();
            var foreground = window.GetVisualDescendants().OfType<ColorSwatch>()
                .Single(c => Equals(ToolTip.GetTip(c), Locale.T("Foreground color")));
            picker = Open(window, foreground, "local-foreground-ru-560");
            picker.Set(SKColors.Gold);
            window.AddSession(other);
            var expected = other.Foreground;
            picker.Set(SKColors.Blue);
            Assert.Equal(expected, other.Foreground);
            Assert.Null(PropertiesTest.FindColor(window));
        }
        finally
        {
            s.MarkSaved("source.cmps");
            other.MarkSaved("other.cmps");
            window.Close();
            Locale.Language = old;
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gradient_stop_preview_cancel_save_and_undo(bool overlay)
    {
        var window = new MainWindow { Width = 1240, Height = 930 };
        var s = EditorSession.NewCanvas(200, 160, SKColors.Red);
        try
        {
            window.Show();
            window.AddSession(s);
            if (overlay) s.AddEffect(s.ActiveLayer!, LayerEffectKind.GradientOverlay);
            else
            {
                s.BeginGradientLayer(new SKPoint(5, 5), new SKPoint(180, 5));
                s.Commit();
                s.NotifyLayersChanged();
            }
            Pump();
            uint Stop(Layer layer) => overlay
                ? layer.Effects!.GradientOverlay!.Ramp?.Colors[0].Color ?? layer.Effects.GradientOverlay.StartColor
                : layer.PlacedGradient!.Ramp.Colors[0].Color;
            WorkingColorPicker Pick()
            {
                if (overlay)
                {
                    s.SelectEffect(s.ActiveLayer!, LayerEffectKind.GradientOverlay);
                    s.NotifyLayersChanged();
                    Pump();
                }
                var ramp = window.GetVisualDescendants().OfType<GradientEditor>().Single(c => c.IsEffectivelyVisible);
                var hex = ramp.GetVisualDescendants().OfType<PaintValueField>().First(c => c.Name == "GradientStopHex");
                var swatch = Assert.IsType<StackPanel>(hex.Parent).Children.OfType<ColorSwatch>().Single();
                swatch.BringIntoView();
                Pump();
                return Open(window, swatch, overlay ? "local-gradient-overlay" : "local-gradient-layer");
            }
            var before = Stop(s.ActiveLayer!);
            var steps = s.History.Count;
            var picker = Pick();
            picker.Set(SKColors.Blue);
            Assert.Equal((uint)SKColors.Blue, Stop(s.ActiveLayer!));
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
            Assert.Equal(before, Stop(s.ActiveLayer!));
            Assert.Equal(steps, s.History.Count);
            picker = Pick();
            picker.Set(SKColors.Blue);
            picker.Set(SKColors.Lime);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.Equal((uint)SKColors.Lime, Stop(s.ActiveLayer!));
            Assert.Equal(steps + 1, s.History.Count);
            using var bytes = new MemoryStream();
            Composa.IO.ProjectFile.Write(s.Document, bytes);
            bytes.Position = 0;
            Assert.Equal((uint)SKColors.Lime, Stop(Composa.IO.ProjectFile.Read(bytes).ActiveLayer!));
            s.Undo();
            Assert.Equal(before, Stop(s.ActiveLayer!));
        }
        finally { s.MarkSaved("gradient-colors.cmps"); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(Key.Escape)]
    [InlineData(Key.Enter)]
    public async Task Dialog_swatch_opens_one_local_picker_and_releases_anchor(Key key)
    {
        var anchor = new Button { Content = "Color" };
        var owner = new Window { Width = 310, Height = 250, Content = anchor };
        try
        {
            owner.Show();
            Pump();
            var pending = Dialogs.Prompts.Color(owner, "Color", SKColors.Red, anchor: anchor);
            Pump();
            Assert.Empty(owner.OwnedWindows);
            var flyout = Assert.IsType<Flyout>(FlyoutBase.GetAttachedFlyout(anchor));
            var body = Assert.IsType<StackPanel>(flyout.Content);
            Assert.DoesNotContain(body.GetVisualDescendants(), child => child is Button { Name: "DialogColorEyedropper" });
            var hex = Find<PaintValueField>(body, "ColorHex");
            Assert.True(hex.Focus());
            hex.Text = "0F0";
            hex.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();
            Assert.True(flyout.IsOpen);
            Assert.Equal(SKColors.Lime, body.GetVisualDescendants().OfType<WorkingColorPicker>().Single().Color);
            body.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            Pump();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(4));
            if (key == Key.Enter) Assert.Equal(SKColors.Lime, result);
            else Assert.Null(result);
            Assert.Null(FlyoutBase.GetAttachedFlyout(anchor));
            Assert.True(owner.IsVisible);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public void Mask_sliders_follow_undo_locks_and_channel_targets()
    {
        var old = Locale.Language;
        Locale.Language = "ru";
        var w = new MainWindow { Width = 940, Height = 810 };
        var s = EditorSession.NewCanvas(200, 160, SKColors.Red);
        try
        {
            w.Show();
            w.AddSession(s);
            s.AddSmartFilter(s.ActiveLayer!, new() { Kind = FilterKind.AddNoise, Amount = 20 });
            s.AddMask(s.ActiveLayer!);
            w.SelectTool(Tool.Brush);
            Pump();
            var mask = s.ActiveLayer!.Mask;
            var field = Find<SliderField>(w, "MaskDensity");
            var step = s.History.Count;
            Point OnTrack(double x) => field.TranslatePoint(new Point(field.TrackBounds.Left + field.TrackBounds.Width * x,
                field.TrackBounds.Center.Y), w)!.Value;
            w.MouseDown(OnTrack(.8), MouseButton.Left);
            w.MouseMove(OnTrack(.4), RawInputModifiers.LeftMouseButton);
            w.MouseUp(OnTrack(.6), MouseButton.Left);
            Pump();
            Assert.Equal(step + 1, s.History.Count);
            var density = s.ActiveLayer.MaskDensity;
            Assert.InRange(density, .57, .63);
            Assert.True(Screenshots.Save(w, "mask-direct-ru"));
            s.Undo();
            Pump();
            Assert.Equal(100, Find<SliderField>(w, "MaskDensity").Value);
            s.Redo();
            Pump();
            Assert.Equal(density * 100, Find<SliderField>(w, "MaskDensity").Value, 4);
            s.SetLayerLocks(s.ActiveLayer!, LayerLocks.Pixels);
            Assert.False(Find<SliderField>(w, "MaskFeather").IsEffectivelyEnabled);
            s.SetLayerLocks(s.ActiveLayer!, LayerLocks.None);
            s.EditRgbChannels(RgbChannels.Red);
            Pump();
            Assert.DoesNotContain(w.GetVisualDescendants(), c => c is SliderField { Name: "MaskDensity" });
            s.EditRgbChannels();
            s.AddSmartFilterMask(s.ActiveLayer!);
            Pump();
            Assert.True(s.IsEditingSmartFilterMask);
            Assert.DoesNotContain(w.GetVisualDescendants(), c => c is SliderField { Name: "MaskFeather" });
            field.Nudge(1);
            Assert.Equal(density, s.ActiveLayer!.MaskDensity);
            Assert.Same(mask, s.ActiveLayer.Mask);
        }
        finally { s.MarkSaved("mask.cmps"); w.Close(); Locale.Language = old; }
    }
}
