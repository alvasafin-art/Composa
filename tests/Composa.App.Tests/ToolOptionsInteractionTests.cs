using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class ToolOptionsInteractionTests
{
    private static void Pump() => Dispatcher.UIThread.RunJobs();

    [AvaloniaTheory]
    [InlineData(LayerEffectKind.DropShadow)]
    [InlineData(LayerEffectKind.InnerShadow)]
    public void Shadow_drag_on_a_rotated_shape_tracks_the_pointer_and_undoes_as_one_step(LayerEffectKind kind)
    {
        WithEditor((w, s) =>
        {
            var shape = s.AddShape(new SKRect(55, 50, 215, 140))!;
            w.SelectTool(Tool.Move);
            s.SetControlTransform(shape, shape.ControlTransform with { Rotation = 28, Width = 180 });
            Assert.True(s.AddEffect(shape, kind));
            s.NotifyLayersChanged();
            Pump();
            var original = shape.Effects;
            var step = s.History.CurrentId;
            Point Grip() => w.Canvas.TranslatePoint(w.Canvas.ShadowGrip!.Value, w)!.Value;
            var start = Grip();
            var end = start + new Vector(26, 8);
            foreach (bool cancel in new[] { true, false })
            {
                w.MouseDown(start, MouseButton.Left);
                w.MouseMove(start + new Vector(9, 3), RawInputModifiers.LeftMouseButton);
                Assert.True(s.IsInteracting);
                if (cancel) w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                w.MouseUp(end, MouseButton.Left);
                Pump();
                Assert.False(s.IsInteracting);
                if (!cancel)
                {
                    Assert.InRange(((Vector)(Grip() - end)).Length, 0, 1);
                    Assert.NotEqual(step, s.History.CurrentId);
                    s.Undo();
                    Pump();
                }
                Assert.Equal(step, s.History.CurrentId);
                Assert.Equal(original, s.ActiveLayer!.Effects);
            }
        });
    }

    [AvaloniaFact]
    public void Focusing_the_layers_column_preserves_layout_and_clicking_properties_restores_it()
    {
        WithEditor((w, s) =>
        {
            var dock = Dock(w);
            var layers = (DockGroup)dock.Section("Layers").Frame!;
            var properties = (DockGroup)dock.Section("Properties").Frame!;
            var column = layers.FindAncestorOfType<DockColumn>()!;
            var layout = dock.CaptureLayout();
            var height = layers.Bounds.Height;
            column.FocusPanel(layers);
            Pump();
            Assert.True(layers.Bounds.Height > height);
            Assert.True(properties.Collapsed);
            Assert.Equal(layout, dock.CaptureLayout());
            Click(w, properties.Tabs.Single(t => t.Section.Title == "Properties").Tab);
            Assert.Null(column.FocusedGroup);
            Assert.False(properties.Collapsed);
            Assert.Equal(height, layers.Bounds.Height);
            Assert.Equal(layout, dock.CaptureLayout());
        }, 1280);
    }

    [AvaloniaFact]
    public void Crop_actions_and_overflow_stay_inside_the_smallest_window()
    {
        WithEditor((w, s) =>
        {
            w.SelectTool(Tool.Crop);
            Pump();
            var bar = w.GetVisualDescendants().OfType<ToolOptionsPanel>().Single();
            Assert.True(bar.More.IsEffectivelyVisible);
            Assert.InRange(bar.More.Bounds.Right, 1, bar.Bounds.Width + 1);
            Assert.True(Find<ComboBox>(w, "CropRatio").IsEffectivelyVisible);
            foreach (var label in new[] { "Apply", "Cancel" })
            {
                var button = w.GetVisualDescendants().OfType<Button>().Single(c => c.IsEffectivelyVisible && Equals(c.Content, Locale.T(label)));
                var left = button.TranslatePoint(default, w)!.Value.X;
                Assert.InRange(left, 0, w.ClientSize.Width - button.Bounds.Width);
            }
            Assert.True(Screenshots.Save(w, "crop-bar-ru-small"));
            Click(w, bar.More);
            Assert.Contains(w.GetVisualDescendants().OfType<Button>(), c =>
                c.Name == "AiExpandConfirm" && c.IsEffectivelyVisible && Equals(c.Content, Locale.T("AI expand")));
        }, 560, "ru");
    }
    private static T Find<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
    private static SideDock Dock(MainWindow w) => w.GetVisualDescendants().OfType<SideDock>().Single();
    private static Point At(MainWindow w, float x, float y) =>
        w.Canvas.TranslatePoint(w.Canvas.ToScreen(new SKPoint(x, y)), w)!.Value;
    private static void Click(MainWindow w, Point at)
    {
        w.MouseMove(at);
        w.MouseDown(at, MouseButton.Left);
        w.MouseUp(at, MouseButton.Left);
        Pump();
    }
    private static void Click(MainWindow w, Control control) =>
        Click(w, control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), w)!.Value);

    private static void WithEditor(Action<MainWindow, EditorSession> check, int width = 900, string language = "en",
        EditorTheme theme = EditorTheme.Classic)
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var w = new MainWindow { Width = width, Height = width > 900 ? 800 : 700 };
        var s = EditorSession.NewCanvas(340, 220, SKColors.White);
        try
        {
            app.ApplyTheme(theme);
            w.Show();
            w.AddSession(s);
            Pump();
            Assert.Equal(theme, app.CurrentTheme);
            check(w, s);
        }
        finally
        {
            s.FinishText();
            s.MarkSaved("options.cmps");
            w.Close();
            Locale.Language = original.Language;
            app.ApplyTheme(original.CurrentTheme);
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, "ru", EditorTheme.Classic)]
    [InlineData(560, "en", EditorTheme.LightNeutral)]
    [InlineData(900, "ru", EditorTheme.DarkNeutral)]
    public void Move_target_switches_between_nested_layers_and_groups(int width, string language, EditorTheme theme)
    {
        WithEditor((w, s) =>
        {
            if (width == 1280) w.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Toolbar);
            var child = Layer.Raster("Sunset", Composa.Rendering.Pixels.NewColor(152, 108), 94, 56);
            child.Pixels!.Erase(SKColors.Coral);
            var group = Layer.Group("Poster");
            var inside = Layer.Group("Art");
            group.Children.Add(inside);
            inside.Children.Add(child);
            s.Document.Layers.Add(group);
            s.SelectLayer(group.Id);
            w.SelectTool(Tool.Move);
            w.Canvas.Fit();
            Pump();
            ComboBox Target() => Find<ComboBox>(w, "MoveSelectionTarget");
            Assert.Equal(Locale.T("Group"), Target().SelectedItem);
            Target().SelectedIndex = 1;
            Pump();
            Assert.True(w.Settings.PickIndividualLayers);
            Click(w, At(w, 148, 108));
            Assert.Equal(child.Id, s.Document.ActiveLayerId);
            Assert.Equal(Locale.T("Layer"), Target().SelectedItem);
            if (width == 1280)
            {
                var app = (App)Application.Current!;
                try
                {
                    foreach (var style in new[] { IconStyle.Outline, IconStyle.Filled })
                    {
                        app.ApplyIconStyle(style);
                        Pump();
                        Assert.True(Screenshots.Save(w, $"move-rail-{style}"));
                        var rail = Find<Control>(w, "ToolGroupBridge").FindAncestorOfType<ScrollViewer>()!.FindAncestorOfType<Border>()!;
                        var preview = new Window
                        {
                            Width = 552, Height = rail.Bounds.Height * 2 + 32, Background = Palette.Window,
                            Content = new Border
                            {
                                Width = rail.Bounds.Width * 2, Height = rail.Bounds.Height * 2,
                                Margin = new Thickness(16, 0, 0, 0), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                                Background = new Avalonia.Media.VisualBrush(rail) { Stretch = Avalonia.Media.Stretch.Fill }
                            }
                        };
                        preview.Show();
                        try { Assert.True(Screenshots.Save(preview, $"move-detail-{style}")); }
                        finally { preview.Close(); }
                    }
                }
                finally { app.ApplyIconStyle(w.Settings.IconStyle); }
                Target().IsDropDownOpen = true;
                Pump();
            }
            Assert.True(Screenshots.Save(w, $"move-target-{language}-{width}"));
            Target().IsDropDownOpen = false;
            Target().SelectedIndex = 0;
            Pump();
            Click(w, At(w, 192, 123));
            Assert.Equal(group.Id, s.Document.ActiveLayerId);
            Assert.False(w.Settings.PickIndividualLayers);
        }, width, language, theme);
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Selection_alignment_uses_objects_or_canvas_even_with_pixel_selection(int count)
    {
        WithEditor((w, s) =>
        {
            var shapes = Enumerable.Range(0, count)
                .Select(i => s.AddShape(new SKRect(40 + i * 60, 60, 70 + i * 60, 105))!).ToArray();
            s.SelectLayer(shapes[0].Id);
            foreach (var shape in shapes.Skip(1)) s.SelectLayer(shape.Id, extend: true);
            s.SelectRect(new SKRect(260, 135, 300, 162));
            w.SelectTool(Tool.Move);
            Pump();
            var selection = s.Selection;
            Assert.NotNull(selection);
            Assert.Equal("Выделение", Find<ComboBox>(w, "AlignmentReference").SelectedItem);
            Assert.Equal(count >= 3, Find<Button>(w, "DistributeHorizontal").IsEnabled);
            var left = count == 1 ? 0 : EditorSession.AlignmentBounds(shapes[0]).Left;
            var history = s.History.CurrentId;
            Click(w, Find<Button>(w, "AlignLeft"));
            Assert.All(shapes, shape => Assert.Equal(left, EditorSession.AlignmentBounds(shape).Left));
            Assert.Same(selection, s.Selection);
            Assert.NotEqual(history, s.History.CurrentId);
            s.Undo();
            Assert.Equal(history, s.History.CurrentId);
        }, 1280, "ru");
    }

    [AvaloniaTheory]
    [InlineData(560, "ru", EditorTheme.LightNeutral)]
    [InlineData(900, "ru", EditorTheme.DarkNeutral)]
    [InlineData(1280, "en", EditorTheme.Classic)]
    public void Tool_changes_keep_the_canvas_in_place_and_text_actions_outside_overflow(int width, string language, EditorTheme theme)
    {
        WithEditor((w, s) =>
        {
            var layer = s.AddShape(new SKRect(90, 80, 220, 170))!;
            Pump();
            var bounds = w.Canvas.Bounds;
            var origin = w.Canvas.TranslatePoint(default, w);
            var step = s.History.CurrentId;
            foreach (var tool in new[] { Tool.Move, Tool.Brush, Tool.Shape, Tool.Text })
            {
                w.SelectTool(tool);
                Pump();
                Assert.Equal(origin, w.Canvas.TranslatePoint(default, w));
                Assert.Equal(bounds, w.Canvas.Bounds);
                Assert.Equal(Locale.T("Shape"), Dock(w).Section("Properties").ContextTitle);
                Assert.False(Find<Button>(w, "ShowObjectProperties").IsVisible);
                Assert.Same(layer, s.ActiveLayer);
                Assert.Equal(step, s.History.CurrentId);
                if (width == 900 && tool is Tool.Move or Tool.Shape)
                    Assert.True(Screenshots.Save(w, $"options-{tool}-ru-{width}"));
                var panel = w.GetVisualDescendants().OfType<ToolOptionsPanel>().Single();
                Assert.Null(panel.FindAncestorOfType<ScrollViewer>());
                Assert.InRange(panel.Bounds.Height, 1, 44);
                foreach (var child in panel.Children.Where(c => c.IsVisible))
                    Assert.True(child.Bounds.Bottom <= panel.Bounds.Height + .1 && child.Bounds.Right <= panel.Bounds.Width + .1);
                var hidden = panel.Children.Where(c => c != panel.More && !c.IsVisible).ToArray();
                Assert.Equal(hidden.Length > 0, panel.More.IsEffectivelyVisible);
                if (hidden.Length > 0)
                {
                    Click(w, panel.More);
                    var sheet = Find<Border>(w, "ExtraToolOptions");
                    Assert.True(sheet.IsEffectivelyVisible);
                    Assert.All(hidden, c => Assert.True(c.IsEffectivelyVisible && sheet.IsVisualAncestorOf(c)));
                    Assert.Equal(origin, w.Canvas.TranslatePoint(default, w));
                    Assert.True(Screenshots.Save(w, $"overflow-{tool}-{width}"));
                    w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                    Pump();
                    Assert.False(sheet.IsAttachedToVisualTree());
                    Assert.All(hidden, c => Assert.Contains(c, panel.Children));
                    Assert.Equal(step, s.History.CurrentId);
                }
            }
            Click(w, At(w, 20, 40));
            w.KeyTextInput("Текст");
            Pump();
            Assert.True(s.IsEditingText);
            Assert.Equal(Locale.T("Text"), Dock(w).Section("Properties").ContextTitle);
            var top = Find<NumericUpDown>(w, "ToolTextSize");
            top.Value = 32;
            Assert.Equal(32m, Find<NumericUpDown>(w, "TextSize").Value);
            Find<NumericUpDown>(w, "TextSize").Value = 28;
            Assert.Equal(28m, top.Value);
            Assert.Equal(origin, w.Canvas.TranslatePoint(default, w));
            foreach (var name in new[] { "FinishText", "CancelText" })
            {
                var action = Find<Button>(w, name);
                Assert.True(action.IsEffectivelyVisible);
                Assert.InRange(action.Bounds.Height, 26, 30);
                var p = action.TranslatePoint(default, w)!.Value;
                Assert.InRange(p.X, 0, w.ClientSize.Width - action.Bounds.Width);
                Assert.True(p.Y + action.Bounds.Height <= origin!.Value.Y);
                Assert.Null(action.FindAncestorOfType<ScrollViewer>());
            }
            Assert.True(Screenshots.Save(w, $"options-type-{language}-{width}"));
            Click(w, Find<Button>(w, "FinishText"));
            Assert.False(s.IsEditingText);
            Assert.Equal("Текст", s.ActiveLayer!.Text!.Text);
        }, width, language, theme);
    }

    [AvaloniaFact]
    public void Properties_follow_targets_and_respect_hidden_collapsed_and_inactive_dock()
    {
        WithEditor((w, s) =>
        {
            var dock = Dock(w);
            var properties = dock.Section("Properties");
            var layers = dock.Section("Layers");
            void Reveal()
            {
                Pump();
                var show = Find<Button>(w, "ShowObjectProperties");
                Assert.True(show.IsEffectivelyVisible);
                Click(w, show);
                Assert.True(dock.Presents(properties));
                Assert.False(show.IsVisible);
            }
            dock.SetVisible(properties, false);
            w.SelectTool(Tool.Brush);
            Assert.False(properties.State.Visible);
            Reveal();
            Assert.Equal("Raster layer", properties.ContextTitle);
            dock.SetCollapsed(properties, true);
            w.SelectTool(Tool.Gradient);
            Assert.True(properties.State.Collapsed);
            Reveal();
            dock.JoinTabs("Properties", Assert.IsType<DockGroup>(layers.Frame), null);
            dock.Activate(layers);
            w.SelectTool(Tool.Brush);
            Assert.True(dock.Presents(layers));
            Reveal();
            var raster = s.ActiveLayer!;
            s.AddMask(raster);
            w.SelectTool(Tool.Gradient);
            Assert.Equal("Layer mask", properties.ContextTitle);
            var opacity = Find<NumericUpDown>(w, "GradientOpacity");
            Assert.True(opacity.IsEffectivelyEnabled);
            opacity.Value = 37;
            Assert.Equal(.37, s.GradientOpacity, 3);
            s.EditRgbChannels(RgbChannels.Red);
            Pump();
            Assert.Equal("Channel", properties.ContextTitle);
            Assert.True(Find<NumericUpDown>(w, "GradientOpacity").IsEffectivelyEnabled);
            Assert.Equal(37m, Find<NumericUpDown>(w, "GradientOpacity").Value);
            s.AddAlphaChannel("Depth");
            Pump();
            Assert.Equal("Alpha channel", properties.ContextTitle);
            Assert.True(Find<NumericUpDown>(w, "GradientOpacity").IsEffectivelyEnabled);
            s.EditRgbChannels();
            w.SelectTool(Tool.Move);
            s.AddShape(new SKRect(40, 40, 190, 180));
            s.SelectLayer(raster.Id, extend: true);
            Assert.Equal("Selected layers · 2", properties.ContextTitle);
            s.GroupSelectedLayers();
            Assert.Equal("Group", properties.ContextTitle);
            s.ClearLayerSelection();
            Assert.Equal("Canvas", properties.ContextTitle);
        });
    }

    [AvaloniaFact]
    public void Text_field_keeps_its_keys_and_switching_targets_finishes_only_the_current_text()
    {
        WithEditor((w, s) =>
        {
            var raster = s.ActiveLayer!;
            w.SelectTool(Tool.Text);
            var edit = s.BeginText(new SKPoint(30, 80));
            w.Canvas.Focus();
            w.KeyTextInput("Draft");
            Pump();
            var input = Find<NumericUpDown>(w, "ToolTextSize").GetVisualDescendants().OfType<TextBox>().Single();
            Assert.True(input.Focus());
            w.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            Assert.Same(edit, s.TextEdit);
            Assert.Empty(w.OwnedWindows);
            w.Canvas.Focus();
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Single(s.Document.Layers);

            s.BeginText(new SKPoint(30, 80));
            w.Canvas.Focus();
            w.KeyTextInput("First");
            var first = s.ActiveLayer!.Id;
            s.SelectLayer(raster.Id);
            Assert.False(s.IsEditingText);
            Assert.Equal("First", s.Document.Find(first)!.Text!.Text);
            s.BeginText(new SKPoint(60, 160));
            w.Canvas.Focus();
            w.KeyTextInput("Second");
            w.SelectTool(Tool.Brush);
            Assert.False(s.IsEditingText);
            Assert.Equal("Second", s.ActiveLayer!.Text!.Text);
            Assert.Equal("Text", Dock(w).Section("Properties").ContextTitle);
            w.SelectTool(Tool.Text);
            s.SetLayerLocks(s.ActiveLayer, LayerLocks.Pixels);
            Assert.False(Find<NumericUpDown>(w, "ToolTextSize").IsEffectivelyEnabled);
            Assert.False(Find<NumericUpDown>(w, "TextSize").IsEffectivelyEnabled);
        });
    }

    [AvaloniaFact]
    public void Shape_fields_sync_with_the_inspector_undo_locks_and_tool_defaults()
    {
        WithEditor((w, s) =>
        {
            var raster = s.ActiveLayer!;
            var before = s.History.CurrentId;
            SliderField Field(string label) => Find<Border>(w, "ToolOptions").GetVisualDescendants()
                .OfType<SliderField>().Single(f => f.Label == label);
            foreach (var kind in new[] { ShapeKind.Star, ShapeKind.Polygon, ShapeKind.Rectangle })
            {
                s.ShapeKind = kind;
                w.SelectTool(Tool.Shape);
                Field("Corner radius").Nudge(3);
                Assert.Equal(s.ShapeCornerRadius, Field("Corner radius").Value);
            }
            Assert.Equal(before, s.History.CurrentId);
            Assert.False(Field("Stroke width").IsEffectivelyEnabled);
            Click(w, Find<Button>(w, "ToolStrokeVisibility"));
            Field("Stroke width").Nudge(2);
            Assert.Equal(before, s.History.CurrentId);
            var shape = s.AddShape(new SKRect(50, 30, 240, 140))!;
            Pump();
            Assert.Equal(9, shape.Shape!.RadiusAt(0));
            Assert.Equal(4, shape.Shape.StrokeWidth);
            Field("Corner radius").Nudge(1);
            Assert.Equal(10m, Find<NumericUpDown>(w, "CommonCornerRadius").Value);
            Find<NumericUpDown>(w, "CommonCornerRadius").Value = 17m;
            Assert.Equal(17, Field("Corner radius").Value);
            s.Undo();
            Assert.Equal(9, Field("Corner radius").Value);
            s.Redo();
            Assert.Equal(17, Field("Corner radius").Value);
            s.SetLayerLocks(s.ActiveLayer!, LayerLocks.Pixels);
            Assert.False(Field("Corner radius").IsEffectivelyEnabled);
            Assert.False(Find<NumericUpDown>(w, "CommonCornerRadius").IsEffectivelyEnabled);
            s.SelectLayer(raster.Id);
            w.Canvas.Focus();
            w.KeyPressQwerty(PhysicalKey.X, RawInputModifiers.None);
            Assert.Equal($"{(uint)s.Foreground & 0xffffff:X6}", Find<TextBox>(w, "ToolFillHex").Text);
            var other = EditorSession.NewCanvas(120, 80);
            w.AddSession(other);
            Assert.Equal(s.CurrentShapeStyle, other.CurrentShapeStyle);
            w.AddSession(s);
            Assert.Equal(9, Field("Corner radius").Value);
        });
    }

    [AvaloniaFact]
    public void Brush_requires_explicit_choice_and_never_paints_the_triggering_click()
    {
        WithEditor((w, s) =>
        {
            var shape = s.AddShape(new SKRect(30, 30, 250, 170))!;
            var original = shape.Pixels;
            var step = s.History.CurrentId;
            w.SelectTool(Tool.Brush);
            var point = At(w, 120, 90);
            MenuFlyoutPresenter Open()
            {
                Click(w, point);
                Assert.Empty(w.OwnedWindows);
                Assert.Equal(step, s.History.CurrentId);
                Assert.Same(original, s.ActiveLayer!.Pixels);
                return Assert.Single(w.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            }
            var menu = Open();
            Assert.True(Screenshots.Save(w, "options-shape-brush-ru"));
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
            Assert.False(menu.IsAttachedToVisualTree());
            Open();
            Click(w, At(w, 25, 10));
            Assert.Empty(w.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            menu = Open();
            Click(w, menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Создать слой сверху")));
            Assert.Equal(3, s.Document.Layers.Count);
            Assert.NotNull(shape.Shape);
            Assert.True(Composa.Rendering.Pixels.ContentBounds(s.ActiveLayer!.Pixels!).IsEmpty);
            s.Undo();
            menu = Open();
            Click(w, menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Растрировать слой")));
            Assert.Null(s.ActiveLayer!.Shape);
            s.Undo();
            Assert.NotNull(s.ActiveLayer!.Shape);
            s.SetLayerLocks(s.ActiveLayer, LayerLocks.Pixels);
            var locked = s.History.CurrentId;
            Click(w, point);
            Assert.Empty(w.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            Assert.Equal(locked, s.History.CurrentId);
            s.SetLayerLocks(s.ActiveLayer, LayerLocks.None);
            s.AddMask(s.ActiveLayer);
            var mask = s.ActiveLayer.Mask;
            Click(w, point);
            Assert.Empty(w.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            Assert.NotSame(mask, s.ActiveLayer.Mask);
            Assert.Same(original, s.ActiveLayer.Pixels);
        }, language: "ru");
    }
}
