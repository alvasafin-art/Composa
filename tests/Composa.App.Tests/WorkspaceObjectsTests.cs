using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class ArtboardsUiTests
{
    [AvaloniaFact]
    public async Task Outside_shape_is_visible_and_can_be_dragged_from_workspace_to_page()
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1440, Height = 875 };
        var s = EditorSession.NewCanvas(240, 210, SKColors.White);
        s.ConvertToArtboards("Афиша");
        var first = s.ActiveArtboard!.Id;
        s.AddArtboard("Обложка", SKRectI.Create(430, 0, 220, 210));
        var second = s.ActiveArtboard!.Id;
        s.SelectArtboard(first);
        try
        {
            window.Show();
            window.AddSession(s);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            await Settle(window.Canvas);
            window.Canvas.ZoomTo(1);
            window.Canvas.CenterOn(new SKPoint(325, 105));
            await Settle(window.Canvas);
            Point World(int x, int y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(
                new SKPoint(x - s.ActiveArtboard!.X, y - s.ActiveArtboard.Y)), window)!.Value;
            var at = World(320, 90);
            var item = s.AddShape(new ShapeStyle(ShapeKind.Rectangle, 0xffe05d37, 0), new SKRect(270, 60, 370, 125))!;
            Assert.True(s.ActiveArtboard!.IsPasteboard);
            await Settle(window.Canvas);
            Assert.Equal(at, World(320, 90));
            s.FocusArtboard(first);
            await Settle(window.Canvas);
            Assert.True(Screenshots.Save(window, "outside-layers-ru"));
            using var frame = SKBitmap.Decode(Path.Combine(Screenshots.Folder, "outside-layers-ru.png"));
            var sample = frame.GetPixel((int)at.X, (int)at.Y);
            Assert.True(sample.Red > 185 && sample.Green < 130, sample.ToString());
            var end = World(520, 88);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            Pump();
            Assert.Equal(item.Id, s.ActiveLayer?.Id);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            await Settle(window.Canvas);
            Assert.True(Screenshots.Save(window, "outside-drag-ru"));
            using var drag = SKBitmap.Decode(Path.Combine(Screenshots.Folder, "outside-drag-ru.png"));
            var moving = drag.GetPixel((int)end.X + 12, (int)end.Y + 6);
            Assert.True(moving.Red > 185 && moving.Green < 130, moving.ToString());
            window.MouseUp(end, MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(second, s.ActiveArtboard!.Id);
            Assert.Equal(item.Id, s.ActiveLayer?.Id);
            Assert.Empty(s.Pasteboards);
            s.Undo();
            Assert.True(s.ActiveArtboard!.IsPasteboard);
        }
        finally { s.MarkEmbeddedSaved(); window.Close(); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public async Task Groups_and_artboards_keep_a_clear_hierarchy_at_125_percent()
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1344, Height = 840 };
        var s = EditorSession.NewCanvas(360, 470, new SKColor(0xfff6f1de));
        s.ConvertToArtboards("01 · Афиша");
        s.ActiveLayer!.Name = "Бумага";
        var circle = s.AddShape(new ShapeStyle(ShapeKind.Ellipse, 0xff176f72, 0), new SKRect(28, 118, 332, 422))!;
        circle.Name = "Круг";
        var block = s.AddShape(new ShapeStyle(ShapeKind.Rectangle, 0xffe95634, 0), new SKRect(28, 270, 180, 422))!;
        block.Name = "Квадрат";
        s.SelectLayer(circle.Id, extend: true);
        s.GroupSelectedLayers();
        s.ActiveLayer!.Name = "Композиция";
        s.FocusArtboard(s.ActiveArtboard!.Id);
        var title = s.AddText(new SKPoint(23, 12), new TextStyle
        {
            Text = "FORMA", Size = 76, Color = 0xff182f36, CompactFrame = true
        });
        s.AddText(new SKPoint(28, 88), new TextStyle
        {
            Text = "16 — 18 МАЯ", Size = 15, Color = 0xff182f36, CompactFrame = true
        });
        s.SelectLayer(title.Id, extend: true);
        s.GroupSelectedLayers();
        s.ActiveLayer!.Name = "Типографика";
        var first = s.ActiveArtboard!.Id;
        s.DuplicateArtboard("02 · Вариант", 405, 0);
        s.SelectArtboard(first);
        s.SelectLayer(block.Id);
        try
        {
            window.Show();
            window.SetRenderScaling(1.25);
            window.AddSession(s);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            await Settle(window.Canvas);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            var groups = window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Name == "GroupExpansion" && b.IsEffectivelyVisible).ToArray();
            Assert.True(groups.Length >= 2);
            Assert.Equal(groups[0].TranslatePoint(default, window)!.Value.X, groups[1].TranslatePoint(default, window)!.Value.X);
            Assert.True(Screenshots.Save(window, "artboard-groups-ru"));
        }
        finally { s.MarkEmbeddedSaved(); window.Close(); Locale.Language = previous; }
    }
}
