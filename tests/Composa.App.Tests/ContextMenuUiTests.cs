using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class ContextMenuUiTests
{
    [AvaloniaFact]
    public void Canvas_targets_the_clicked_object_only_when_the_command_runs_and_undo_restores_the_mask()
    {
        WithEditor("en", (window, session, photo, caption) =>
        {
            session.SelectLayer(caption.Id);
            session.MarkSaved("menu.cmps");
            var before = session.History.CurrentId;
            var point = At(window, photo.ControlBounds.MidX, photo.ControlBounds.MidY);
            RightClick(window, point);
            var menu = Presenter(window);
            Assert.Contains(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Smart Mockup…") && item.IsEnabled);
            Assert.False(Command(menu, "Merge Down").IsEnabled);
            Assert.Equal(caption.Id, session.ActiveLayer!.Id);
            Assert.Equal(before, session.History.CurrentId);
            Assert.True(Screenshots.Save(window, "context-canvas-en"));

            Key(window, PhysicalKey.Escape);
            Assert.Empty(window.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            Assert.Equal(caption.Id, session.ActiveLayer!.Id);
            Assert.False(session.IsModified);
            RightClick(window, point);
            Click(window, Center(window, Command(Presenter(window), "Add Layer Mask")));
            Assert.Equal(photo.Id, session.ActiveLayer!.Id);
            Assert.NotNull(session.ActiveLayer.Mask);
            Assert.Equal("Add Layer Mask", session.History.UndoName);
            session.Undo();
            Assert.Null(session.Document.Find(photo.Id)!.Mask);
            Assert.False(session.IsModified);
            session.Redo();
            Assert.NotNull(session.Document.Find(photo.Id)!.Mask);
        });
    }

    [AvaloniaFact]
    public void Transform_and_selection_menus_route_keyboard_input_without_settling_edits()
    {
        WithEditor("ru", (window, session, photo, _) =>
        {
            window.Canvas.Focus();
            Key(window, PhysicalKey.T, RawInputModifiers.Control);
            var point = At(window, photo.ControlBounds.MidX, photo.ControlBounds.MidY);
            RightClick(window, point);
            var transform = Presenter(window);
            Assert.NotNull(Command(transform, "Повернуть слой на 90° по часовой"));
            Assert.True(Screenshots.Save(window, "context-transform-ru"));
            Command(transform, "Повернуть слой на 90° по часовой").Focus();
            Key(window, PhysicalKey.Enter);
            Assert.Equal(90, session.ActiveLayer!.Transform.Rotation);
            session.Undo();
            Pump();
            Assert.Equal(0, session.ActiveLayer!.Transform.Rotation);

            window.SelectTool(Tool.Lasso);
            session.SelectAll();
            var selection = session.Selection;
            var state = session.History.CurrentId;
            RightClick(window, point);
            Assert.NotNull(Command(Presenter(window), "Настроить заливку с учётом содержимого…"));
            Assert.True(Screenshots.Save(window, "context-selection-ru"));
            Key(window, PhysicalKey.Escape);
            Assert.Same(selection, session.Selection);
            Assert.Equal(state, session.History.CurrentId);
            window.Canvas.Focus();
            Key(window, PhysicalKey.F10, RawInputModifiers.Shift);
            Assert.NotNull(Command(Presenter(window), "Снять выделение"));
            Key(window, PhysicalKey.Escape);
            Assert.Same(window.Canvas, window.FocusManager!.GetFocusedElement());
        });
    }

    [AvaloniaFact]
    public void Brush_and_retouch_popups_change_tool_settings_without_painting_or_dismissing_into_the_canvas()
    {
        WithEditor("ru", (window, session, photo, _) =>
        {
            session.PaintBrush = session.PaintBrush with { Size = 96, Hardness = .35, Opacity = .8, Flow = .65 };
            window.SelectTool(Tool.Brush);
            session.MarkSaved("menu.cmps");
            var point = At(window, photo.ControlBounds.MidX, photo.ControlBounds.MidY);
            RightClick(window, point);
            var flyout = Assert.Single(window.GetVisualDescendants().OfType<FlyoutPresenter>());
            var toolbar = Assert.Single(window.GetVisualDescendants().OfType<ToolOptionsPanel>());
            Assert.Equal(new[] { "Size", "Hardness", "Flow", "Opacity" },
                toolbar.GetVisualDescendants().OfType<SliderField>().Select(f => f.Label));
            Assert.Equal(new[] { "Size", "Hardness", "Opacity", "Flow" },
                flyout.GetVisualDescendants().OfType<SliderField>().Select(f => f.Label));
            var soft = flyout.GetVisualDescendants().OfType<Button>().Single(button =>
                button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Мягкая"));
            Assert.True(Screenshots.Save(window, "context-brush-ru"));
            Click(window, Center(window, soft));
            Assert.Equal(0, session.Brush.Hardness);
            Click(window, point - new Vector(35, 15));
            Assert.Empty(window.GetVisualDescendants().OfType<FlyoutPresenter>());
            Assert.False(session.IsModified);
            Assert.Same(photo.Pixels, session.ActiveLayer!.Pixels);

            window.SelectTool(Tool.SpotHealing);
            RightClick(window, point);
            var sample = Assert.Single(window.GetVisualDescendants().OfType<ToggleSwitch>(), item => item.Name == "ContextSampleAllLayers");
            var was = session.RetouchSampleAllLayers;
            Click(window, Center(window, sample));
            Assert.NotEqual(was, session.RetouchSampleAllLayers);
            Assert.True(Screenshots.Save(window, "context-healing-ru"));
            Key(window, PhysicalKey.Escape);
            Assert.False(session.IsModified);

            window.SelectTool(Tool.Patch);
            session.SelectAll();
            var patchSelection = session.Selection;
            session.MarkSaved("menu.cmps");
            RightClick(window, point);
            var patch = Assert.Single(window.GetVisualDescendants().OfType<FlyoutPresenter>());
            var stamp = Assert.Single(patch.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Штамп"));
            Assert.Contains(patch.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Заплатка") && button.Classes.Contains("context-mode-selected"));
            Assert.True(Screenshots.Save(window, "context-patch-ru"));
            Click(window, Center(window, stamp));
            Assert.Equal(Tool.CloneStamp, session.Tool);
            Assert.Same(patchSelection, session.Selection);
            Assert.False(session.IsModified);

            session.Deselect();
            session.MarkSaved("menu.cmps");
            window.SelectTool(Tool.Brush);
            window.MouseDown(point, MouseButton.Left);
            window.MouseDown(point, MouseButton.Right, RawInputModifiers.LeftMouseButton);
            window.MouseUp(point, MouseButton.Right, RawInputModifiers.LeftMouseButton);
            Pump();
            Assert.Empty(window.GetVisualDescendants().OfType<FlyoutPresenter>());
            window.MouseUp(point, MouseButton.Left);
            Pump();
            Assert.True(session.IsModified);
            Assert.False(session.IsInteracting);
        });
    }

    [AvaloniaFact]
    public void Layers_preserve_multiple_selection_and_the_mask_thumbnail_addresses_the_mask()
    {
        WithEditor("ru", (window, session, photo, caption) =>
        {
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            Border Row(Layer layer) => panel.GetVisualDescendants().OfType<Border>().Single(row => row.Tag == layer);
            session.SelectLayer(caption.Id, extend: true);
            Pump();
            RightClick(window, Center(window, Row(photo)));
            Assert.Equal(2, session.Document.SelectedLayerIds.Count);
            Assert.NotNull(Command(Presenter(window), "Удалить выделенные слои"));
            Key(window, PhysicalKey.Escape);
            RightClick(window, Center(window, Row(session.Document.Layers[0])));
            Assert.Single(session.Document.SelectedLayerIds);
            Assert.False(Command(Presenter(window), "Удалить слой").IsEnabled);
            Key(window, PhysicalKey.Escape);

            RightClick(window, Center(window, Row(photo)));
            var other = Command(Presenter(window), "Другие действия");
            other.IsSubMenuOpen = true;
            Pump();
            Assert.True(Screenshots.Save(window, "context-layer-more-ru"));
            Key(window, PhysicalKey.Escape);
            if (window.GetVisualDescendants().OfType<MenuFlyoutPresenter>().Any()) Key(window, PhysicalKey.Escape);
            Assert.Empty(window.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            session.AddMask(photo);
            // Adding a mask replaces the row. Let the new thumbnail and the popup overlay
            // finish layout before sending the right-button gesture to the window.
            Screenshots.WaitForCanvas(window);
            Border Mask() => Row(photo).GetVisualDescendants().OfType<Border>().Single(b => b.ContextFlyout is MenuFlyout);
            Mask().BringIntoView();
            Pump();
            window.MouseMove(Center(window, Mask()));
            Pump();
            var mask = Mask();
            var point = Center(window, mask);
            var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point));
            Assert.True(hit == mask || mask.IsVisualAncestorOf(hit), $"Expected the mask at {point}, hit {hit}.");
            RightClick(window, point);
            Assert.NotNull(Command(Presenter(window), "Удалить маску"));
            Assert.DoesNotContain(Presenter(window).Items.OfType<MenuItem>(), item => Equals(item.Header, "Удалить слой"));
            Assert.True(Screenshots.Save(window, "context-mask-ru"));
        });
    }

    [AvaloniaFact]
    public void Layer_lock_submenu_is_in_the_main_menu_and_sets_all_flags_in_one_edit()
    {
        WithEditor("ru", (window, session, photo, _) =>
        {
            session.SetLayerLocks(photo, LayerLocks.Pixels);
            var baseline = session.History.CurrentId;

            MenuItem OpenLocks()
            {
                Screenshots.WaitForCanvas(window);
                var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
                var row = panel.GetVisualDescendants().OfType<Border>()
                    .Single(item => item.Tag is Layer layer && layer.Id == photo.Id);
                RightClick(window, Center(window, row));
                var root = Presenter(window);
                var locks = Command(root, "Блокировка");
                Assert.DoesNotContain(Command(root, "Другие действия").Items.OfType<MenuItem>(),
                    item => Equals(item.Header, "Блокировка"));
                window.MouseMove(Center(window, locks));
                Assert.True(SpinWait.SpinUntil(() => { Pump(); return locks.IsSubMenuOpen; }, 2000));
                Pump();
                return locks;
            }

            var locks = OpenLocks();
            MenuItem CommandIn(MenuItem menu, string caption) =>
                Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, caption));
            Assert.True(CommandIn(locks, "Пиксели").IsChecked);
            Assert.False(CommandIn(locks, "Положение").IsChecked);
            Assert.False(CommandIn(locks, "Прозрачность").IsChecked);
            Assert.True(Screenshots.Save(window, "pr92-layer-locks-ru"));
            Click(window, Center(window, CommandIn(locks, "Заблокировать всё")));
            Assert.Equal(LayerLocks.All, session.ActiveLayer!.Locks);
            session.Undo();
            Assert.Equal(baseline, session.History.CurrentId);
            Assert.Equal(LayerLocks.Pixels, session.ActiveLayer!.Locks);
            session.Redo();

            locks = OpenLocks();
            Assert.True(CommandIn(locks, "Пиксели").IsChecked);
            Assert.True(CommandIn(locks, "Положение").IsChecked);
            Assert.True(CommandIn(locks, "Прозрачность").IsChecked);
            Click(window, Center(window, CommandIn(locks, "Снять все блокировки")));
            Assert.Equal(LayerLocks.None, session.ActiveLayer!.Locks);
            locks = OpenLocks();
            Click(window, Center(window, CommandIn(locks, "Прозрачность")));
            Assert.Equal(LayerLocks.Transparency, session.ActiveLayer!.Locks);
        });
    }

    [AvaloniaFact]
    public void Layer_color_submenu_opens_left_and_can_assign_change_and_clear_a_label()
    {
        WithEditor("ru", (window, session, photo, _) =>
        {
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            Border Row() => panel.GetVisualDescendants().OfType<Border>().Single(row => row.Tag is Layer layer && layer.Id == photo.Id);
            bool IsMarked() => Row().GetVisualDescendants().OfType<Border>().Any(item => item.Name == "LayerColorMarker");
            MenuItem Open()
            {
                RightClick(window, Center(window, Row()));
                var submenu = Command(Presenter(window), "Цвет слоя");
                var point = Center(window, submenu);
                window.MouseMove(point);
                Assert.True(SpinWait.SpinUntil(() => { Pump(); return submenu.IsSubMenuOpen; }, 2000),
                    $"Expected the submenu at {point}. Hit {window.InputHitTest(point)?.GetType().Name}; pointer over {submenu.IsPointerOver}.");
                Pump();
                return submenu;
            }

            Assert.False(IsMarked());
            var menu = Open();
            var options = menu.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(11, options.Length);
            Assert.Equal("LayerColorNone", options[0].Name);
            var turquoise = Assert.Single(options, item => item.Name == "LayerColorTurquoise");
            Assert.True(Center(window, turquoise).X < Center(window, menu).X);
            Click(window, Center(window, turquoise));
            Assert.Equal(LayerColorLabel.Turquoise, session.ActiveLayer!.ColorLabel);
            Assert.True(IsMarked());

            menu = Open();
            Assert.True(Screenshots.Save(window, "pr92-layer-colors-ru"));
            Click(window, Center(window, menu.Items.OfType<MenuItem>().Single(item => item.Name == "LayerColorBlue")));
            Assert.Equal(LayerColorLabel.Blue, session.ActiveLayer!.ColorLabel);
            menu = Open();
            Click(window, Center(window, menu.Items.OfType<MenuItem>().Single(item => item.Name == "LayerColorNone")));
            Assert.Equal(LayerColorLabel.None, session.ActiveLayer!.ColorLabel);
            Assert.False(IsMarked());
            session.Undo();
            Pump();
            Assert.Equal(LayerColorLabel.Blue, session.ActiveLayer!.ColorLabel);
            Assert.True(IsMarked());
        });
    }

    [AvaloniaFact]
    public void Text_menu_pastes_composa_formatting_and_escape_dismisses_without_ending_the_edit()
    {
        WithEditor("en", (window, session, photo, caption) =>
        {
            var point = At(window, caption.Bounds.MidX, caption.Bounds.MidY);
            RightClick(window, point);
            Click(window, Center(window, Command(Presenter(window), "Edit Text…")));
            var editor = session.TextEdit!;
            editor.SelectAll();
            RightClick(window, point);
            Assert.NotNull(Command(Presenter(window), "Paste without Formatting"));
            Key(window, PhysicalKey.Escape);
            Assert.Same(editor, session.TextEdit);
            Assert.True(editor.HasSelection);
            Key(window, PhysicalKey.C, RawInputModifiers.Control);
            RightClick(window, At(window, caption.Bounds.Right + 10, caption.Bounds.MidY + 15));
            Assert.True(Screenshots.Save(window, "context-text-en"));
            Key(window, PhysicalKey.Escape);
            editor.MoveToDocumentEdge(true, false);
            RightClick(window, point);
            var paste = Command(Presenter(window), "Paste with Formatting");
            Assert.True(paste.IsEnabled);
            Click(window, Center(window, paste));
            Assert.Equal("Drip coffeeDrip coffee", editor.Text);
            Assert.Equal(36, editor.Style.SizeAt(editor.Text.Length - 1));
            editor.Undo();
            Assert.Equal("Drip coffee", editor.Text);
            session.CancelText();
        });
    }

    [AvaloniaFact]
    public void Edge_menu_fits_and_camera_raw_preview_retains_the_canvas_gesture()
    {
        WithEditor("en", (window, session, photo, _) =>
        {
            var point = At(window, photo.ControlBounds.MidX, photo.ControlBounds.MidY);
            var saved = session.History.CurrentId;
            Assert.True(session.BeginFilter(FilterKind.CameraRaw));
            RightClick(window, point);
            Assert.True(session.IsPreviewing);
            Assert.Empty(window.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            session.CancelPreview();
            Assert.Equal(saved, session.History.CurrentId);

            var corner = new Point(window.Canvas.Bounds.Width - 3, window.Canvas.Bounds.Height - 3);
            RightClick(window, window.Canvas.TranslatePoint(corner, window)!.Value);
            var menu = Presenter(window);
            Assert.NotNull(Command(menu, "Fit Canvas"));
            var lowerRight = menu.TranslatePoint(new Point(menu.Bounds.Width, menu.Bounds.Height), window)!.Value;
            Assert.InRange(lowerRight.X, 0, window.Bounds.Width);
            Assert.InRange(lowerRight.Y, 0, window.Bounds.Height);
            Key(window, PhysicalKey.Escape);

            var shape = session.AddShape(new SKRect(70, 150, 248, 248));
            window.SelectTool(Tool.Shape);
            RightClick(window, At(window, shape.Bounds.MidX, shape.Bounds.MidY));
            Assert.NotNull(Command(Presenter(window), "Shape Properties…"));
            Assert.NotNull(Command(Presenter(window), "Path to selection"));
            Assert.True(Screenshots.Save(window, "context-vector-en"));
        });
    }

    private static void WithEditor(string language, Action<MainWindow, EditorSession, Layer, Layer> check)
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        var previous = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var theme = app.CurrentTheme;
        var session = EditorSession.NewCanvas(620, 410, new SKColor(231, 219, 199));
        try
        {
            app.ApplyTheme(EditorTheme.DarkNeutral);
            Locale.Apply(language, window, null);
            window.Show();
            window.AddSession(session);
            session.SetLayerLocks(session.ActiveLayer!, LayerLocks.All);
            var path = Path.Combine(Screenshots.Root, "docs/design/auto-layout-library/assets/coffee.jpg");
            using var source = SKBitmap.Decode(path);
            var photo = session.AddImageLayer(language == "ru" ? "Фотография" : "Photo", source, new SKPoint(310, 160), scale: .7);
            var caption = session.AddText(new SKPoint(125, 334), new TextStyle { Text = "Drip coffee", Size = 36, Color = 0xff302218 });
            session.SelectLayer(photo.Id);
            window.Canvas.Focus();
            Pump();
            check(window, session, photo, caption);
        }
        finally
        {
            session.MarkSaved("menu.cmps");
            window.Close();
            Pump();
            Locale.Apply(previous, window, null);
            app.ApplyTheme(theme);
        }
    }

    private static Point At(MainWindow window, float x, float y) =>
        window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, y)), window)!.Value;

    private static Point Center(MainWindow window, Control control) =>
        control.TranslatePoint(control.Bounds.Center - control.Bounds.Position, window)!.Value;

    private static MenuFlyoutPresenter Presenter(MainWindow window) =>
        Assert.Single(window.GetVisualDescendants().OfType<MenuFlyoutPresenter>());

    private static MenuItem Command(MenuFlyoutPresenter menu, string caption) =>
        Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, caption));

    private static void RightClick(MainWindow window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        Pump();
    }

    private static void Click(MainWindow window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump();
    }

    private static void Key(MainWindow window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        Pump();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
