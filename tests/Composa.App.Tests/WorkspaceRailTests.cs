using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class WorkspaceRailTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void WithEditor(Action<MainWindow, EditorSession, SideDock> test)
    {
        var window = new MainWindow { Width = 1366, Height = 768 };
        var session = EditorSession.NewCanvas(450, 300, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(session);
            Pump();
            test(window, session, window.GetVisualDescendants().OfType<SideDock>().Single());
        }
        finally { session.MarkSaved("rail-test.cmps"); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.Classic, 1.25)]
    [InlineData("ru", EditorTheme.DarkNeutral, 1.0)]
    [InlineData("en", EditorTheme.LightNeutral, 1.5)]
    public void Bottom_tools_overflow_without_scrolling_or_losing_the_active_variant(string language, EditorTheme theme, double scale)
    {
        var app = Assert.IsType<App>(Application.Current);
        var old = (Locale.Language, app.CurrentTheme);
        try
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
            WithEditor((window, session, _) =>
            {
                window.SetRenderScaling(scale);
                window.ApplyWorkspace(MainWindow.BuiltinLayout(EditorLayoutPreset.Modern));
                window.SelectTool(Tool.Move);
                Pump();
                var scroll = window.RailButton(Tool.Move).FindAncestorOfType<ScrollViewer>()!;
                var rail = Assert.IsType<StackPanel>(scroll.Content);
                var colors = Assert.IsType<StackPanel>(rail.Children[^1]);
                var more = rail.Children.OfType<Button>().Single(b => b.Name == "MoreTools");
                var tools = rail.Children.OfType<ToolButton>().Where(b => b != window.RailButton(Tool.RemoveObject)
                    && b != window.RailButton(Tool.PromptRegion) && b != window.RailButton(Tool.Artboard)).ToArray();
                void Fit(int width)
                {
                    window.Width = width;
                    Pump();
                    Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
                    Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
                    Assert.Equal(0, scroll.Offset.X);
                    Assert.True(colors.IsEffectivelyVisible);
                    Assert.True(colors.TranslatePoint(new Point(colors.Bounds.Width, 0), scroll)!.Value.X <= scroll.Bounds.Width + 1);
                    Assert.True(window.RailButton(session.Tool).IsEffectivelyVisible);
                    Assert.Equal(tools.Any(t => !t.IsVisible), more.IsVisible);
                }
                void Press(Control target)
                {
                    var popup = TopLevel.GetTopLevel(target)!;
                    var point = target.TranslatePoint(new Rect(target.Bounds.Size).Center, popup)!.Value;
                    popup.MouseMove(point);
                    popup.MouseDown(point, MouseButton.Left);
                    popup.MouseUp(point, MouseButton.Left);
                    Pump();
                }
                MenuItem Hidden(Tool tool) => window.ToolOverflow.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, tool));

                Fit(1280);
                Assert.True(Screenshots.Save(window, $"bottom-tools-{language}-{theme}"));
                Fit(980);
                Assert.True(more.IsVisible);
                Press(more);
                Assert.True(window.ToolOverflow.IsOpen);
                Assert.Equal(tools.Count(b => !b.IsVisible), window.ToolOverflow.Items.Count);
                Assert.DoesNotContain(window.ToolOverflow.Items.OfType<MenuItem>(), item => item.Tag is Tool.RemoveObject or Tool.PromptRegion);
                var zoom = Hidden(Tool.Zoom);
                Assert.Equal(new KeyGesture(Key.Z), zoom.InputGesture);
                Press(zoom);
                Assert.Equal(Tool.Zoom, session.Tool);
                Assert.True(window.RailButton(Tool.Zoom).IsEffectivelyVisible);
                Assert.False(window.ToolOverflow.IsOpen);

                Press(more);
                var type = Hidden(Tool.Text);
                type.IsSubMenuOpen = true;
                Pump();
                var vertical = type.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Locale.T("Vertical Type")));
                Press(vertical);
                Assert.Equal(Tool.VerticalText, session.Tool);
                Assert.True(window.RailButton(Tool.Text).IsChecked);
                Assert.False(window.ToolOverflow.IsOpen);
                Fit(560);
                Assert.True(more.IsVisible);
                if (!colors.Children[0].IsVisible)
                {
                    Press(more);
                    Assert.Contains(window.ToolOverflow.Items.OfType<MenuItem>(), i => Equals(i.Header, Locale.T("Foreground color")));
                    window.ToolOverflow.Hide();
                }
                Fit(1680);
                Assert.False(more.IsVisible);
                Assert.All(tools, b => Assert.True(b.IsEffectivelyVisible));
                Fit(980);
                window.ApplyWorkspace(MainWindow.BuiltinLayout(EditorLayoutPreset.Classic));
                Pump();
                Assert.False(more.IsVisible);
                Assert.All(tools, b => Assert.True(b.IsVisible));
                Assert.Equal(Tool.VerticalText, session.Tool);
            });
        }
        finally
        {
            Locale.Language = old.Language;
            app.ApplyTheme(old.CurrentTheme);
        }
    }

    [AvaloniaFact]
    public async Task Skipping_first_setup_uses_the_default_preset_and_never_resets_a_saved_workspace()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        try
        {
            async Task Skip()
            {
                var pending = window.ShowEditorWelcome();
                Pump();
                Assert.Single(window.OwnedWindows.OfType<EditorWelcomeWindow>()).Close(null);
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Pump();
            }
            await Skip();
            Assert.Equal("Bottom", window.Settings.ToolsPosition);
            Assert.True(window.Settings.Dock["Layers"].Left);
            Assert.False(window.Settings.Dock["Properties"].Left);
            Assert.False(window.Settings.Dock["History"].Visible);
            Assert.False(window.Settings.Dock["AI Generation"].Visible);
            Assert.Equal(AiPanelPlacement.Toolbar, window.ReadEditorSetup().AiPanel);
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            dock.SetVisible(dock.Section("History"), true);
            dock.Move("History", true, null);
            var before = window.CaptureWorkspace();
            window.Settings.EditorWelcomeSeen = false;
            await Skip();
            foreach (var (key, state) in before.Panels) Assert.Equal(state, dock.Section(key).State);
            var presets = window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>()
                .SelectMany(menu => menu.Items.OfType<MenuItem>()).Single(item => Equals(item.Header, Locale.T("Workspace layout")));
            foreach (var layout in Enum.GetValues<EditorLayoutPreset>())
            {
                var option = presets.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Locale.T(EditorSetup.LayoutLabel(layout))));
                option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Pump();
                Assert.Equal(layout, window.ReadEditorSetup().Layout);
                Assert.False(dock.Section("History").State.Visible);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void All_presets_round_trip_and_the_icon_uses_the_original_editor_without_moving_the_canvas() =>
        WithEditor((window, session, dock) =>
        {
            var ai = dock.Section("AI Generation");
            window.Width = 1280;
            window.Height = 720;
            foreach (var preset in Enum.GetValues<EditorLayoutPreset>())
            {
                window.ApplyEditorArrangement(preset, AiPanelPlacement.Sidebar, firstArrangement: true);
                Pump();
                var saved = Settings.FromJson(JsonSerializer.Serialize(window.Settings));
                Assert.Equal(preset, window.ReadEditorSetup().Layout);
                Assert.False(dock.Section("History").State.Visible);
                Assert.True(dock.Presents(dock.Section("Properties")));
                Assert.True(dock.Presents(dock.Section("Layers")));
                Assert.False(dock.Presents(ai));
                if (preset != EditorLayoutPreset.Classic)
                {
                    var tools = window.RailButton(Tool.Move).FindAncestorOfType<ScrollViewer>()!;
                    Assert.True(tools.Extent.Width <= tools.Viewport.Width + 1, $"Tools {tools.Extent.Width}, space {tools.Viewport.Width}");
                    Assert.InRange(window.RailButton(Tool.Move).Bounds.Width, 28, 36);
                }
                Assert.Equal(preset == EditorLayoutPreset.Compact, saved.Dock["Layers"].Compact);
                Assert.True(saved.Dock["AI Generation"].IconOnly);
                var snapshot = window.CaptureWorkspace();
                var bounds = window.Canvas.Bounds;
                Button Icon() => window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DockPanelIcon" && b.Tag == ai);
                Click(Icon());
                Assert.True(dock.Presents(ai));
                var editor = ai.Content.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn);
                editor.Text = "Draft text";
                Assert.Equal(bounds, window.Canvas.Bounds);
                var card = Assert.Single(dock.Overlay.Children);
                Assert.InRange(card.Bounds.Right, 300, dock.Overlay.Bounds.Width);
                var point = window.Canvas.TranslatePoint(new Point(35, 40), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Pump();
                Assert.True(dock.Presents(ai));
                Click(Icon());
                Assert.False(dock.Presents(ai));
                Assert.Empty(dock.Overlay.Children);
                Click(Icon());
                Assert.Same(editor, ai.Content.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn));
                Assert.Equal("Draft text", editor.Text);
                Click(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PinDockPanel"));
                Assert.True(dock.Presents(ai));
                Assert.False(ai.State.IconOnly);
                var pinned = ai.Content.TranslatePoint(new Point(0, ai.Content.Bounds.Height), window)!.Value;
                Assert.InRange(pinned.Y, 198, window.ClientSize.Height);
                window.ApplyWorkspace(snapshot);
                Pump();
                Assert.True(ai.State.IconOnly);
                Assert.Equal(bounds, window.Canvas.Bounds);
            }
        });

    [AvaloniaFact]
    public void Switching_presets_keeps_the_fitted_page_above_tools_and_respects_a_manual_zoom()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        var session = EditorSession.NewCanvas(1200, 800, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(session);
            var canvas = window.Canvas;
            void Switch(EditorLayoutPreset preset)
            {
                window.ApplyWorkspace(MainWindow.BuiltinLayout(preset));
                Pump();
            }
            Switch(EditorLayoutPreset.Classic);
            canvas.Fit();
            var original = canvas.Zoom;
            Switch(EditorLayoutPreset.Modern);
            Assert.True(canvas.Zoom < original);
            Assert.InRange(canvas.ToScreen(new(1200, 800)).X, 300, canvas.Bounds.Width);
            Switch(EditorLayoutPreset.Compact);
            var tool = window.RailButton(Tool.Move);
            Assert.True(canvas.ToScreen(new(1200, 800)).Y < tool.TranslatePoint(default, canvas)!.Value.Y);
            canvas.ZoomTo(1.5);
            var centre = canvas.ViewportCenter;
            Switch(EditorLayoutPreset.Classic);
            Assert.Equal(1.5, canvas.Zoom);
            Assert.InRange(Math.Abs(canvas.ViewportCenter.X - centre.X), 0, 1);
            Assert.InRange(Math.Abs(canvas.ViewportCenter.Y - centre.Y), 0, 1);
        }
        finally { session.MarkSaved("fit-rail-test.cmps"); window.Close(); }
    }

    [AvaloniaFact]
    public void Classic_budgets_more_space_for_properties_in_tall_windows_without_touching_user_sizes()
    {
        WithEditor((window, session, dock) =>
        {
            window.Height = 1080;
            var classic = MainWindow.BuiltinLayout(EditorLayoutPreset.Classic);
            window.ApplyWorkspace(classic);
            Pump();
            double Height() => Assert.IsType<DockGroup>(dock.Section("Properties").Frame).Bounds.Height;
            var height = Height();
            Assert.InRange(height, 420, 600);
            session.AddBlankLayer();
            session.AddText(new(15, 15), new() { Text = "Extra fields" });
            Pump();
            Assert.Equal(height, Height());
            var custom = window.CaptureWorkspace();
            custom.Panels["Properties"] = custom.Panels["Properties"] with { AutoHeight = false };
            window.ApplyWorkspace(custom);
            Pump();
            Assert.Equal(320, Height());
            window.Height = 930;
            Pump();
            Assert.Equal(320, Height());
            Assert.False(dock.Section("Properties").State.AutoHeight);
        });
    }

    [AvaloniaFact]
    public void Minimizing_a_column_preserves_groups_heights_and_focus_across_reopening() =>
        WithEditor((window, session, dock) =>
        {
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            var layers = dock.Section("Layers");
            var resources = dock.Section("Resources");
            var properties = dock.Section("Properties");
            var original = dock.CaptureLayout();
            dock.SetIconOnly(layers, true, wholeColumn: true);
            Pump();
            Assert.True(resources.State.IconOnly);
            Assert.False(properties.State.IconOnly);
            dock.Activate(resources);
            Pump();
            Assert.True(dock.Presents(resources));
            dock.Activate(layers);
            Pump();
            Assert.False(dock.Presents(resources));
            Assert.True(dock.Presents(layers));
            dock.SetIconOnly(layers, false, wholeColumn: true);
            Pump();
            Assert.Empty(dock.Overlay.Children);
            Assert.Equal(original["Layers"], layers.State);
            Assert.Equal(original["Resources"], resources.State);
            dock.SetCompactLayers(true);
            Pump();
            Assert.InRange(dock.LeftHost.Bounds.Width, 66, 120);
            dock.Activate(resources);
            Pump();
            Assert.True(dock.IsFlyout(resources));
            dock.SetCompactLayers(false);
            Pump();
            Assert.True(dock.Presents(layers));
            Assert.Equal(original["Resources"], resources.State);
            var group = Assert.IsType<DockGroup>(properties.Frame);
            var height = group.Bounds.Height;
            session.AddText(new(10, 15), new() { Text = "Change selection", Size = 24 });
            Pump();
            Assert.Equal(height, group.Bounds.Height);
            dock.SetCollapsed(properties, true);
            Assert.False(dock.Presents(properties));
            dock.Activate(properties);
            Assert.True(dock.Presents(properties));
        });

    [AvaloniaFact]
    public void Compact_rows_keep_selection_drag_reorder_group_expansion_and_full_list_switching() =>
        WithEditor((window, session, dock) =>
        {
            for (int i = 0; i < 3; i++) session.AddBlankLayer();
            window.ApplyEditorArrangement(EditorLayoutPreset.Compact, AiPanelPlacement.Sidebar, firstArrangement: true);
            Pump();
            var panel = Assert.IsType<LayersPanel>(dock.Section("Layers").Content);
            Border[] Rows() => panel.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "CompactLayerRow")
                .OrderBy(b => b.TranslatePoint(default, panel)!.Value.Y).ToArray();
            Point At(Border b, double? y = null) => b.TranslatePoint(new Point(b.Bounds.Width / 2, y ?? b.Bounds.Height / 2), window)!.Value;
            var rows = Rows();
            Assert.Equal(4, rows.Length);
            Assert.InRange(panel.Bounds.Width, 46, 80);
            var layer = Assert.IsType<Layer>(rows[0].Tag);
            var end = At(rows[2], rows[2].Bounds.Height - 4);
            window.MouseDown(At(rows[0]), MouseButton.Left);
            window.MouseMove(At(rows[1]), RawInputModifiers.LeftMouseButton);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Pump();
            Assert.Equal(1, session.Document.Layers.IndexOf(layer));
            var group = Layer.Group("Nested");
            group.Collapsed = true;
            group.Children.Add(Layer.Raster("Hidden example", Composa.Rendering.Pixels.NewColor(8, 8)));
            group.Children[0].Visible = false;
            session.Document.Layers.Add(group);
            session.NotifyLayersChanged();
            Pump();
            Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CompactGroupToggle"));
            var item = Assert.Single(Rows(), b => b.Tag == group.Children[0]);
            Assert.NotNull(ToolTip.GetTip(item));
            Assert.Contains(item.GetVisualDescendants().OfType<Border>(), b => b.Name == "CompactLayerBadge");
            var point = At(item);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Pump();
            Assert.Equal(group.Children[0].Id, session.Document.ActiveLayerId);
            Click(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ExpandLayers"));
            Assert.Empty(Rows());
            Assert.True(panel.Bounds.Width > 200);
            Assert.Equal(group.Children[0].Id, session.Document.ActiveLayerId);
        });
}
