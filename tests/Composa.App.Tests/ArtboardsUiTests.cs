using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Xunit;

namespace Composa.App.Tests;

public partial class ArtboardsUiTests(ITestOutputHelper output)
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Settle(CanvasView canvas)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            Pump();
            if (!canvas.FramePending && !canvas.FrameWorkPending && canvas.ArtboardPreviewReady) break;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > 12) throw new TimeoutException("The artboard viewport did not settle.");
            await Task.Delay(1);
        } while (true);
        Pump();
        Assert.Null(canvas.FrameError);
    }

    private static EditorSession Setup(int neighbors, bool spread)
    {
        var session = EditorSession.NewCanvas(360, 260, SKColors.White);
        var paint = Layer.Raster("Painting", Pixels.NewColor(420, 310), -24, -12);
        session.Document.Layers.Add(paint);
        session.SelectLayer(paint.Id);
        if (neighbors < 0) return session;
        session.ConvertToArtboards("Card");
        var card = session.ActiveArtboard!.Id;
        for (var i = 0; i < neighbors; i++)
        {
            var x = spread ? 10_000 + i * 1000 : 390 * ((i + 1) % 4);
            var y = spread ? -12_000 : 290 * ((i + 1) / 4);
            session.AddArtboard($"Layout {i + 1}", SKRectI.Create(x, y, 360, 260));
            var picture = Pixels.NewColor(410, 280);
            picture.Erase(new SKColor(44, (byte)(80 + i), 138));
            var layer = Layer.Raster("Photo", picture, -18, -10);
            layer.Mask = Pixels.NewMask(410, 280);
            layer.Mask.Erase(SKColors.White);
            layer.Effects = new LayerEffects { Shadow = new ShadowEffect { Distance = 7, Blur = 4, Opacity = .5 } };
            session.Document.Layers.Add(layer);
            var outside = Pixels.NewColor(48, 48);
            outside.Erase(SKColors.Red);
            session.Document.Layers.Add(Layer.Raster("Outside", outside, 500, 0));
            session.SelectLayer(layer.Id);
        }
        if (session.ActiveArtboard!.Id != card) session.SelectArtboard(card);
        session.History.Clear();
        return session;
    }

    private static void ClickArtboardButton(MainWindow window, string name)
    {
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name && b.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled, name);
        var point = button.TranslatePoint(new(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Artboard_edges_resize_the_existing_board_and_keep_world_layer_positions(bool corner)
    {
        var session = Setup(0, false);
        var window = new MainWindow { Width = 1300, Height = 870 };
        window.Settings.CheckForUpdates = false;
        window.Show();
        try
        {
            window.AddSession(session);
            window.SelectTool(Tool.Artboard);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            var board = session.ActiveArtboard!;
            var layer = board.Contents.Layers.Single(layer => layer.Name == "Painting");
            var original = layer.Transform;
            var originalBounds = board.Bounds;
            var start = corner ? At(0, 0) : At(originalBounds.Width, 70);
            var end = corner ? At(-16, -22) : At(originalBounds.Width - 37, 70);
            var history = session.History.CurrentId;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Pump();
            Assert.Equal(originalBounds, session.ActiveArtboard!.Bounds);
            Assert.Equal(history, session.History.CurrentId);
            window.MouseUp(end, MouseButton.Left);
            Pump();
            var resized = session.ActiveArtboard!;
            var expected = corner ? new SKRectI(-16, -22, originalBounds.Right, originalBounds.Bottom)
                : new SKRectI(0, 0, originalBounds.Right - 37, originalBounds.Bottom);
            Assert.Equal(expected, resized.Bounds);
            Assert.Single(session.Artboards);
            Assert.Equal(board.Id, resized.Id);
            var transform = resized.Contents.Find(layer.Id)!.Transform;
            Assert.Equal(original.X, resized.X + transform.X);
            Assert.Equal(original.Y, resized.Y + transform.Y);
            session.Undo();
            Assert.Equal(originalBounds, session.ActiveArtboard!.Bounds);
            Assert.Equal(history, session.History.CurrentId);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }

        Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
    }

    [AvaloniaFact]
    public async Task Crop_and_artboard_share_the_tool_slot_across_conversion_undo_and_tabs()
    {
        var app = (App)Application.Current!;
        var previousTheme = app.CurrentTheme;
        var previousLanguage = Locale.Language;
        var previousPersist = Settings.Persist;
        Settings.Persist = false;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1536, Height = 920 };
        app.ApplyTheme(EditorTheme.Classic);
        var session = EditorSession.NewCanvas(760, 490, new SKColor(241, 234, 223));
        session.SuggestedName = "Обложка";
        var color = Pixels.NewColor(620, 350);
        color.Erase(new SKColor(60, 84, 136));
        var paint = Layer.Raster("Плашка", color, 70, 70);
        session.Document.Layers.Add(paint);
        session.SelectLayer(paint.Id);
        var plain = EditorSession.NewCanvas(300, 200);
        window.Show();
        try
        {
            window.AddSession(session);
            window.ApplyEditorArrangement(MainWindow.DefaultPreset, AiPanelPlacement.Toolbar, firstArrangement: true);
            Assert.Equal(AiPanelPlacement.Toolbar, window.ReadEditorSetup().AiPanel);
            ToolButton Button(string name) => window.GetVisualDescendants().OfType<ToolButton>()
                .Single(control => control.Name == name);
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.None);
            window.Canvas.Fit();
            await Settle(window.Canvas);
            Assert.Equal(Tool.Crop, session.Tool);
            Assert.True(Button("ToolCrop").IsEffectivelyVisible);
            Assert.False(Button("ToolArtboard").IsEffectivelyVisible);
            Assert.True(Screenshots.Save(window, "workspace-crop-ru"));
            ClickArtboardButton(window, "ConvertCanvasToArtboard");
            Assert.Equal(Tool.Artboard, session.Tool);
            Assert.Single(session.Artboards);
            Assert.False(Button("ToolCrop").IsEffectivelyVisible);
            Assert.True(Button("ToolArtboard").IsEffectivelyVisible);
            session.Undo();
            await Settle(window.Canvas);
            Assert.Null(session.ActiveArtboard);
            Assert.Equal(Tool.Crop, session.Tool);
            session.Redo();
            Assert.Equal(Tool.Artboard, session.Tool);
            window.SelectTool(Tool.Move);
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.None);
            Assert.Equal(Tool.Artboard, session.Tool);
            session.AddArtboard("Вариант", SKRectI.Create(820, 0, 490, 490));
            session.SetArtboard("Вариант", SKRectI.Create(820, 0, 490, 490), new SKColor(218, 224, 209));
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            Assert.True(Screenshots.Save(window, "workspace-artboards-ru"));
            window.AddSession(plain);
            await Settle(window.Canvas);
            Assert.Equal(Tool.Crop, plain.Tool);
            Assert.False(Button("ToolArtboard").IsEffectivelyVisible);
        }
        finally
        {
            session.MarkEmbeddedSaved();
            window.Close();
            app.ApplyTheme(previousTheme);
            Locale.Language = previousLanguage;
            Settings.Persist = previousPersist;
        }
    }

    [AvaloniaFact]
    public async Task Artboard_presets_and_custom_size_create_next_to_the_original_canvas_in_one_step()
    {
        Settings.Persist = false;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = Setup(-1, spread: false);
        var original = session.ActiveLayer!.Id;
        window.Show();
        try
        {
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Artboard);
            window.Canvas.Fit();
            await Settle(window.Canvas);
            Assert.Null(session.ActiveArtboard);
            ClickArtboardButton(window, "ArtboardGroupTablet");
            Assert.True(Screenshots.Save(window, "artboard-presets-ru"));
            ClickArtboardButton(window, "ArtboardSize744x1133");
            await Settle(window.Canvas);
            Assert.Equal(2, session.Artboards.Count);
            Assert.NotNull(session.Artboards[0].Contents.Find(original));
            Assert.Equal(SKRectI.Create(424, 0, 744, 1133), session.ActiveArtboard!.Bounds);
            Assert.Equal("iPad mini", session.ActiveArtboard.Name);
            session.Undo();
            await Settle(window.Canvas);
            Assert.Null(session.ActiveArtboard);
            Assert.NotNull(session.Document.Find(original));
            window.SelectTool(Tool.Artboard);
            NumericUpDown Field(string name) => window.GetVisualDescendants().OfType<NumericUpDown>()
                .Single(c => c.Name == "NewArtboard" + name && c.IsEffectivelyVisible);
            Field("Width").Value = 521;
            Field("Height").Value = 289;
            ClickArtboardButton(window, "CreateCustomArtboard");
            await Settle(window.Canvas);
            Assert.Equal(SKRectI.Create(424, 0, 521, 289), session.ActiveArtboard!.Bounds);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); Locale.Language = "en"; }
    }

    [AvaloniaFact]
    public async Task Dragging_the_ordinary_canvas_title_converts_only_on_release_and_undo_restores_the_canvas()
    {
        Settings.Persist = false;
        Locale.Language = "en";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = Setup(-1, spread: false);
        var original = session.ActiveLayer!.Id;
        window.Show();
        try
        {
            window.AddSession(session);
            window.SelectTool(Tool.Artboard);
            window.Canvas.Fit();
            await Settle(window.Canvas);
            Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
            var start = At(0, 0) + new Vector(8, -9);
            var end = At(32, 26) + new Vector(8, -9);
            var history = session.History.CurrentId;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Pump();
            Assert.Null(session.ActiveArtboard);
            Assert.NotEqual(default(Vector), window.Canvas.ArtboardPreviewOffset);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.MouseUp(end, MouseButton.Left);
            Pump();
            Assert.Equal(history, session.History.CurrentId);
            Assert.Null(session.ActiveArtboard);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(SKRectI.Create(32, 26, 360, 260), Assert.Single(session.Artboards).Bounds);
            Assert.NotNull(session.Document.Find(original));
            session.Undo();
            Assert.Null(session.ActiveArtboard);
            Assert.Equal(history, session.History.CurrentId);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Artboard_tool_keeps_the_layer_selection_for_creation_from_content(bool onPasteboard)
    {
        Settings.Persist = false;
        Locale.Language = "en";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = EditorSession.NewCanvas(360, 260, SKColors.White);
        var pixels = Pixels.NewColor(48, 32);
        pixels.Erase(SKColors.Red);
        var layer = Layer.Raster("Badge", pixels, 10, 20);
        session.Document.Layers.Add(layer);
        session.SelectLayer(layer.Id);
        if (onPasteboard)
        {
            session.ConvertToArtboards("Page");
            session.Nudge(400, 0);
            Assert.True(session.ActiveArtboard!.IsPasteboard);
        }
        var previous = session.ActiveArtboard?.Id;
        window.Show();
        try
        {
            window.AddSession(session);
            window.SelectTool(Tool.Artboard);
            await Settle(window.Canvas);
            Assert.Equal(layer.Id, session.ActiveLayer!.Id);
            ClickArtboardButton(window, "ArtboardFromSelection");
            await Settle(window.Canvas);
            Assert.Equal(SKRectI.Create(onPasteboard ? 410 : 10, 20, 48, 32), session.ActiveArtboard!.Bounds);
            Assert.NotNull(session.Document.Find(layer.Id));
            session.Undo();
            Assert.Equal(previous, session.ActiveArtboard?.Id);
            Assert.NotNull(session.Document.Find(layer.Id));
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Artboard_tool_draws_moves_previews_and_cancels_without_cropping_the_image()
    {
        Settings.Persist = false;
        Locale.Language = "en";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = Setup(-1, spread: false);
        window.Show();
        try
        {
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.Canvas.Fit();
            Pump();
            Assert.False(window.RailButton(Tool.Artboard).IsEffectivelyVisible);
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.None);
            Assert.Equal(Tool.Crop, session.Tool);
            ClickArtboardButton(window, "DrawArtboard");
            Assert.Null(window.Canvas.CropRect);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.NotNull(window.Canvas.CropRect);
            Assert.Empty(session.Artboards);
            ClickArtboardButton(window, "DrawArtboard");
            Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
            var start = At(388, 8);
            var end = At(488, 88);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(2, session.Artboards.Count);
            Assert.Equal(Tool.Artboard, session.Tool);
            Assert.True(window.RailButton(Tool.Artboard).IsEffectivelyVisible);
            Assert.Equal(SKRectI.Create(360, 260), session.Artboards[0].Bounds);
            var before = session.ActiveArtboard!.Bounds;
            Assert.Equal(SKRectI.Create(388, 8, 100, 80), before);
            var history = session.History.CurrentId;
            start = At(35, 30);
            end = At(51, 78);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Pump();
            Assert.True(window.Canvas.IsDragging);
            Assert.NotEqual(default(Vector), window.Canvas.ArtboardPreviewOffset);
            Assert.Equal(history, session.History.CurrentId);
            Assert.Equal(before, session.ActiveArtboard.Bounds);
            Assert.True(Screenshots.Save(window, "artboards-move-preview"));
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.MouseUp(end, MouseButton.Left);
            Pump();
            Assert.False(window.Canvas.IsDragging);
            Assert.Equal(history, session.History.CurrentId);
            Assert.Equal(before, session.ActiveArtboard.Bounds);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Settle(window.Canvas);
            var moved = SKRectI.Create(404, 56, 100, 80);
            Assert.Equal(moved, session.ActiveArtboard.Bounds);
            session.Undo();
            Assert.Equal(history, session.History.CurrentId);
            Assert.Equal(before, session.ActiveArtboard!.Bounds);
            session.Redo();
            await Settle(window.Canvas);
            Assert.Equal(moved, session.ActiveArtboard!.Bounds);
            window.SelectTool(Tool.Move);
            Pump();
            start = At(0, 0) + new Vector(8, -9);
            end = start + (At(8, 5) - At(0, 0));
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(SKRectI.Create(412, 61, 100, 80), session.ActiveArtboard.Bounds);
            Assert.Equal(2, session.Artboards.Count);
            window.SelectTool(Tool.Crop);
            Assert.NotNull(window.Canvas.CropRect);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(2.0)]
    [InlineData(0.5)]
    public async Task Moving_a_zoomed_artboard_renders_newly_exposed_pixels_before_release(double zoom)
    {
        Settings.Persist = false;
        var window = new MainWindow { Width = 1280, Height = 720 };
        var session = EditorSession.NewCanvas(3072, 512, SKColors.Red);
        session.ConvertToArtboards("Wide");
        window.Show();
        try
        {
            window.AddSession(session);
            window.SelectTool(Tool.Artboard);
            var canvas = window.Canvas;
            canvas.ZoomTo(zoom);
            canvas.CenterOn(new SKPoint(1536, 256));
            await Settle(canvas);
            var center = canvas.Bounds.Size.Width / 2;
            var y = canvas.Bounds.Height / 2;
            var start = canvas.TranslatePoint(new(center, y), window)!.Value;
            var end = start + new Vector(240, 0);
            var sample = canvas.TranslatePoint(new(40, y), window)!.Value;
            // Before the drag this part of the image lies 200 DIPs past the left
            // edge, outside even the padded backing frame.
            Assert.True(canvas.ToDocument(new(-200, y)).X > 0);
            var state = session.History.CurrentId;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            await Settle(canvas);
            Assert.True(canvas.IsDragging);
            Assert.Equal(state, session.History.CurrentId);
            Assert.Equal(0, session.ActiveArtboard!.X);
            var key = $"artboard-pan-preview-{(int)(zoom * 100)}";
            Assert.True(Screenshots.Save(window, key));
            using var image = SKBitmap.Decode(Path.Combine(Screenshots.Folder, key + ".png"));
            Assert.Equal(SKColors.Red, image.GetPixel((int)sample.X, (int)sample.Y));
            window.MouseUp(end, MouseButton.Left);
            Assert.Equal((int)(240 / zoom), session.ActiveArtboard.X);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Artboard_inspector_edits_presets_background_name_and_geometry_without_a_modal()
    {
        Settings.Persist = false;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = EditorSession.NewCanvas(360, 260, new SKColor(44, 80, 138));
        session.ConvertToArtboards("Layout 1");
        session.SetArtboard("Layout 1", SKRectI.Create(390, 0, 360, 260));
        session.AddArtboard("Blank", SKRectI.Create(0, 0, 360, 260));
        window.Show();
        try
        {
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Artboard);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            T Field<T>(string key) where T : Control =>
                window.GetVisualDescendants().OfType<T>().Single(c => c.Name == "Artboard" + key && c.IsEffectivelyVisible);
            var name = Field<PaintValueField>("Name");
            name.Text = "Афиша";
            name.CommitValue();
            Assert.Equal("Афиша", session.ActiveArtboard!.Name);
            Field<NumericUpDown>("X").Value = -40;
            Field<NumericUpDown>("Y").Value = 10;
            Field<NumericUpDown>("Width").Value = 390;
            Field<NumericUpDown>("Height").Value = 250;
            Assert.Equal(SKRectI.Create(-40, 10, 390, 250), session.ActiveArtboard.Bounds);
            var background = Field<PaintValueField>("Background");
            background.Text = "#CC3300";
            background.CommitValue();
            Assert.Equal(new SKColor(204, 51, 0), session.ActiveArtboard.Background);
            Assert.True(Screenshots.Save(window, "artboards-inspector"));
            var previous = session.History.CurrentId;
            Field<ComboBox>("Preset").SelectedIndex = 1;
            Assert.Equal(SKRectI.Create(-40, 10, 1080, 1080), session.ActiveArtboard.Bounds);
            session.Undo();
            await Settle(window.Canvas);
            Assert.Equal(previous, session.History.CurrentId);
            Assert.Equal(390m, Field<NumericUpDown>("Width").Value);
            Assert.Equal(250m, Field<NumericUpDown>("Height").Value);
            Assert.Equal(new SKColor(204, 51, 0), session.ActiveArtboard!.Background);
            Assert.Empty(window.OwnedWindows);
            session.FocusArtboard(session.Artboards[0].Id);
            Pump();
            Assert.Equal("Layout 1", Field<PaintValueField>("Name").Text);
            Assert.Equal("", Field<PaintValueField>("Background").Text);
            Assert.Equal(390m, Field<NumericUpDown>("X").Value);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); Locale.Language = "en"; }
    }

    [AvaloniaFact]
    public async Task Neighbor_artboards_stay_visible_during_a_stroke_and_title_switches_target()
    {
        Settings.Persist = false;
        Locale.Language = "en";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = Setup(3, spread: false);
        window.Show();
        try
        {
            window.AddSession(session);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            Assert.Equal(3, window.Canvas.VisibleNeighborArtboards);
            Assert.True(window.Canvas.ArtboardPreviewBytes > 0);
            var first = session.ActiveArtboard!.Id;
            var other = session.Artboards[1];
            window.SelectTool(Tool.Brush);
            session.Foreground = SKColors.Blue;
            await Settle(window.Canvas);
            var before = window.Canvas.ArtboardPreviewsRendered;
            Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
            window.MouseDown(At(350, 100), MouseButton.Left);
            window.MouseMove(At(420, 100), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(422, 100), MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(first, session.ActiveArtboard.Id);
            Assert.Equal(SKColors.Blue, session.Composite().GetPixel(350, 100));
            Assert.Equal(before, window.Canvas.ArtboardPreviewsRendered);
            Assert.Equal(new SKColor(44, 80, 138), other.Contents.Layers[0].Pixels!.GetPixel(50, 100));
            var label = At(other.X, other.Y) + new Vector(8, -9);
            window.MouseDown(label, MouseButton.Left);
            window.MouseUp(label, MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(other.Id, session.ActiveArtboard.Id);
            Assert.True(Screenshots.Save(window, "artboards-three-visible"));
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Layers_show_all_artboards_and_alt_drag_duplicates_an_inactive_artboard_once()
    {
        Settings.Persist = false;
        Locale.Language = "en";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = Setup(2, spread: false);
        var original = session.ActiveArtboard!;
        var source = session.Artboards[1];
        var photo = source.Contents.Layers[0];
        photo.ColorLabel = LayerColorLabel.Turquoise;
        var detail = source.Contents.Layers[1];
        detail.ShadowOwner = photo.Id;
        var folder = Layer.Group("Artwork");
        folder.Children.Add(photo);
        source.Contents.Layers[0] = folder;
        session.ClearLayerSelection();
        window.Show();
        try
        {
            window.AddSession(session);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var layout = dock.CaptureLayout();
            layout["Properties"] = layout["Properties"] with { Height = 180 };
            layout["History"] = layout["History"] with { Visible = false };
            dock.RestoreLayout(layout, persist: false);
            Pump();
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            Border Header(Guid id) => panel.GetVisualDescendants().OfType<Border>().Single(row =>
                row.Name == "ArtboardLayerRow" && row.Tag is Artboard board && board.Id == id);
            Border? LayerRow(Guid id) => panel.GetVisualDescendants().OfType<Border>()
                .SingleOrDefault(row => row.Tag is Layer layer && layer.Id == id);
            Point Center(Control control) => control.TranslatePoint(control.Bounds.Center - control.Bounds.Position, window)!.Value;
            void Click(Point where)
            {
                window.MouseMove(where);
                window.MouseDown(where, MouseButton.Left);
                window.MouseUp(where, MouseButton.Left);
                Pump();
            }

            Assert.All(session.Artboards, board => Assert.NotNull(Header(board.Id)));
            Assert.Null(LayerRow(photo.Id));
            Button Disclosure(Artboard board) => Header(board.Id).GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "ArtboardExpansion");
            Click(Center(Disclosure(original)));
            var disclosure = Disclosure(source);
            var disclosurePoint = Center(disclosure);
            var target = Assert.IsAssignableFrom<Visual>(window.InputHitTest(disclosurePoint));
            Assert.True(target == disclosure || disclosure.IsVisualAncestorOf(target), $"Expected artboard toggle at {disclosurePoint}, hit {target}.");
            Click(disclosurePoint);
            Assert.Equal(original.Id, session.ActiveArtboard!.Id);
            Assert.True(Screenshots.Save(window, "pr92-artboard-tree"));
            var photoRow = Assert.IsType<Border>(LayerRow(photo.Id));
            Assert.Contains(photoRow.GetVisualDescendants().OfType<Border>(), item => item.Name == "LayerColorMarker");
            window.MouseMove(Center(photoRow));
            Pump();
            var actions = photoRow.GetVisualDescendants().OfType<Button>().ToArray();
            var visibility = Assert.Single(actions, button => button.Name == "LayerVisibilityAction");
            var toggle = Assert.Single(actions, button => button.Name == "LayerLockAction");
            Assert.True(visibility.IsEffectivelyVisible && toggle.IsEffectivelyVisible);
            Assert.True(Center(visibility).X > Center(toggle).X);
            var eye = Assert.IsType<Viewbox>(visibility.Content);
            Assert.Equal(15, eye.Bounds.Width);
            Assert.Equal(eye.Bounds.Width, eye.Bounds.Height);
            Assert.Null(eye.RenderTransform);
            Click(Center(photoRow));
            Assert.Equal(source.Id, session.ActiveArtboard!.Id);
            Assert.Equal(photo.Id, session.ActiveLayer!.Id);
            Click(Center(Header(original.Id)));
            Assert.Equal(original.Id, session.ActiveArtboard!.Id);
            Assert.Null(session.ActiveLayer);

            Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
            var label = At(source.X, source.Y) + new Vector(8, -9);
            var end = label + (At(80, 300) - At(0, 0));
            var history = session.History.CurrentId;
            var count = session.Artboards.Count;
            window.MouseDown(label, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseUp(label, MouseButton.Left, RawInputModifiers.Alt);
            Assert.Equal(count, session.Artboards.Count);
            Assert.Equal(original.Id, session.ActiveArtboard!.Id);

            window.MouseDown(label, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseMove(end, RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
            Assert.True(window.Canvas.IsDragging);
            var outline = Assert.IsType<SKRect>(window.Canvas.ArtboardCopyPreviewBounds);
            Assert.Equal(SKRect.Create(source.X + 80, source.Y + 300, source.Contents.Width, source.Contents.Height), outline);
            var started = Stopwatch.GetTimestamp();
            while (!window.Canvas.ArtboardCopyPreviewReady && Stopwatch.GetElapsedTime(started).TotalSeconds < 10)
            {
                Pump();
                await Task.Delay(2);
            }
            Assert.True(window.Canvas.ArtboardCopyPreviewReady);
            Assert.Equal(history, session.History.CurrentId);
            Assert.True(Screenshots.Save(window, "pr92-alt-copy-preview"));
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.Alt);
            window.MouseUp(end, MouseButton.Left, RawInputModifiers.Alt);
            Pump();
            Assert.False(window.Canvas.IsDragging);
            Assert.Equal(count, session.Artboards.Count);
            Assert.Equal(history, session.History.CurrentId);

            window.MouseDown(label, MouseButton.Left, RawInputModifiers.Alt);
            window.MouseMove(end, RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Settle(window.Canvas);
            var copy = session.ActiveArtboard!;
            Assert.Equal("Layout 1 — copy", copy.Name);
            Assert.Equal(SKRectI.Create(source.X + 80, source.Y + 300, source.Contents.Width, source.Contents.Height), copy.Bounds);
            Assert.Equal(count + 1, session.Artboards.Count);
            Assert.Null(session.ActiveLayer);
            Assert.NotNull(Header(copy.Id));
            var cloned = copy.Contents.AllLayers().Single(layer => layer.Name == photo.Name);
            Assert.NotEqual(photo.Id, cloned.Id);
            Assert.NotEqual(folder.Id, copy.Contents.Layers[0].Id);
            Assert.Equal(photo.ColorLabel, cloned.ColorLabel);
            Assert.NotNull(cloned.Mask);
            Assert.NotNull(cloned.Effects!.Shadow);
            Assert.Equal(cloned.Id, copy.Contents.Layers[1].ShadowOwner);
            Assert.True(Screenshots.Save(window, "pr92-artboard-duplicated"));
            session.Undo();
            Assert.Equal(history, session.History.CurrentId);
            Assert.Equal(count, session.Artboards.Count);
            Assert.Equal(original.Id, session.ActiveArtboard!.Id);
            session.Redo();
            Assert.Equal(copy.Id, session.ActiveArtboard!.Id);
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic, "en")]
    [InlineData(EditorTheme.DarkNeutral, "ru")]
    [InlineData(EditorTheme.LightNeutral, "ru")]
    public async Task Artboard_names_and_properties_fit_the_smallest_window(EditorTheme theme, string language)
    {
        Settings.Persist = false;
        var app = Assert.IsType<App>(Application.Current);
        Locale.Language = language;
        var window = new MainWindow { Width = 800, Height = 520 };
        app.ApplyTheme(theme);
        var session = Setup(2, spread: false);
        session.SetArtboard(language == "ru" ? "Вертикальный макет" : "Vertical layout", session.ActiveArtboard!.Bounds);
        session.ClearLayerSelection();
        window.Show();
        try
        {
            Assert.Equal(theme == EditorTheme.LightNeutral ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
                window.ActualThemeVariant);
            window.AddSession(session);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            Assert.Equal(2, window.Canvas.VisibleNeighborArtboards);
            Assert.True(Screenshots.Save(window, $"artboards-narrow-{theme}-{language}"));
        }
        finally
        {
            session.MarkEmbeddedSaved();
            window.Close();
            Locale.Language = "en";
            app.ApplyTheme(EditorTheme.Classic);
        }
    }

    [AvaloniaFact]
    public async Task MeasureArtboardScenarios()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_ARTBOARD_PERF") is not { } output) return;
        Settings.Persist = false;
        Locale.Language = "en";
        var gpu = Environment.GetEnvironmentVariable("COMPOSA_ARTBOARD_GPU") == "1";
        GpuAcceleration.Configure(filters: false, editor: gpu);
        if (gpu)
        {
            GpuAcceleration.ProbeOpenCl();
            var probe = Stopwatch.GetTimestamp();
            while (!GpuAcceleration.OpenCl.Probed && Stopwatch.GetElapsedTime(probe).TotalSeconds < 10) await Task.Delay(20);
        }
        var reports = new List<object>();
        foreach (var (scenario, count, spread) in new[]
        {
            ("plain", -1, false), ("one", 0, false), ("eight-visible", 7, false),
            ("forty-offscreen-near", 39, false), ("forty-offscreen-far", 39, true)
        })
        {
            if (Environment.GetEnvironmentVariable("COMPOSA_ARTBOARD_SCENARIO") is { } only && scenario != only) continue;
            var editor = Setup(count, spread || count > 7);
            if (count > 7 && !spread)
                for (var i = 1; i < editor.Artboards.Count; i++)
                {
                    var board = editor.Artboards[i];
                    editor.SelectArtboard(board.Id);
                    editor.SetArtboard(board.Name, SKRectI.Create(1200 + i * 420, 0, 360, 260));
                }
            if (count > 7 && !spread)
            {
                editor.SelectArtboard(editor.Artboards[0].Id);
                editor.History.Clear();
            }
            var window = new MainWindow { Width = 1440, Height = 900 };
            window.Show();
            try
            {
                var start = Stopwatch.GetTimestamp();
                window.AddSession(editor);
                if (count == 7) window.Canvas.FitAllArtboards();
                await Settle(window.Canvas);
                var firstFrameMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                window.SelectTool(Tool.Brush);
                editor.Foreground = SKColors.Blue;
                editor.Brush = editor.Brush with { Size = 32, Hardness = .7 };
                await Settle(window.Canvas);
                var inputs = new List<double>();
                var frame = new List<double>();
                var pixels = window.Canvas.FrameRenderedPixels;
                var preview = window.Canvas.ArtboardPreviewsRendered;
                using var process = Process.GetCurrentProcess();
                long peakPrivateBytes = 0;
                for (var i = 0; i < 21; i++)
                {
                    Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
                    var down = At(22, 30 + i * 8);
                    var at = Stopwatch.GetTimestamp();
                    window.MouseDown(down, MouseButton.Left);
                    await Settle(window.Canvas);
                    if (i > 0) inputs.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                    var end = At(250, 42 + i * 8);
                    at = Stopwatch.GetTimestamp();
                    window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(end, MouseButton.Left);
                    await Settle(window.Canvas);
                    if (i > 0) frame.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                    process.Refresh();
                    peakPrivateBytes = Math.Max(peakPrivateBytes, process.PrivateMemorySize64);
                }
                Assert.Equal(preview, window.Canvas.ArtboardPreviewsRendered);
                Assert.Equal(count == 7 ? count : 0, window.Canvas.VisibleNeighborArtboards);
                var localRenderedPixels = window.Canvas.FrameRenderedPixels - pixels;
                var neighborPreviewBytes = window.Canvas.ArtboardPreviewBytes;
                start = Stopwatch.GetTimestamp();
                window.Canvas.ZoomTo(window.Canvas.Zoom * 1.15);
                await Settle(window.Canvas);
                var zoomMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var panStart = window.Canvas.TranslatePoint(new Point(window.Canvas.Bounds.Width / 2, window.Canvas.Bounds.Height / 2), window)!.Value;
                var panMs = new List<double>();
                for (var i = 0; i < 6; i++)
                {
                    var at = Stopwatch.GetTimestamp();
                    var end = panStart + new Vector(i % 2 == 0 ? -140 : 140, 0);
                    window.MouseDown(panStart, MouseButton.Middle);
                    window.MouseMove(end, RawInputModifiers.MiddleMouseButton);
                    window.MouseUp(end, MouseButton.Middle);
                    await Settle(window.Canvas);
                    panMs.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                }
                reports.Add(new { scenario, gpu, device = GpuAcceleration.EditorDevice, firstFrameMs, firstDabMs = inputs,
                    strokeToSettledMs = frame, zoomMs, panMs, peakPrivateBytes, localRenderedPixels, neighborPreviewBytes,
                    activeBufferBytes = window.Canvas.FrameBufferBytes, storedRasterBytes = editor.CaptureProject().RasterPixels() * 4 });
            }
            finally { editor.MarkEmbeddedSaved(); window.Close(); Pump(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
        GpuAcceleration.Configure(filters: false, editor: false);
    }
}
