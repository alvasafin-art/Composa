using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class IncrementalPanelUpdateTests
{
    [AvaloniaFact]
    public void Reopening_a_session_activates_its_existing_tab_exactly_once()
    {
        var window = new MainWindow();
        var first = EditorSession.NewCanvas(96, 72, SKColors.White);
        var second = EditorSession.NewCanvas(96, 72, SKColors.Teal);
        window.Show();
        try
        {
            window.AddSession(first);
            window.AddSession(second);
            for (var i = 0; i < 4; i++)
            {
                var selected = i % 2 == 0 ? first : second;
                window.AddSession(selected);
                window.AddSession(selected);
                Pump(window);
                Assert.Same(selected, window.Canvas.Session);
                Assert.Collection(window.Sessions, tab => Assert.Same(first, tab), tab => Assert.Same(second, tab));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Zoom_readout_updates_without_moving_the_tab_bar_controls()
    {
        var window = new MainWindow { Width = 622, Height = 306 };
        var session = EditorSession.NewCanvas(220, 160, SKColors.White);
        window.Show();
        try
        {
            window.AddSession(session);
            window.Canvas.ZoomTo(1);
            Pump(window);
            var label = window.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Name == "DocumentZoom");
            var bounds = label.Bounds;
            Assert.Equal("100%", label.Text);
            foreach (var (zoom, caption) in new[] { (.01, "1%"), (64d, "6400%"), (.52, "52%") })
            {
                window.Canvas.ZoomTo(zoom);
                Pump(window);
                Assert.Equal(caption, label.Text);
                Assert.Equal(bounds, label.Bounds);
                Assert.True(window.Canvas.Bounds.Width > 0);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Painting_on_pixels_and_masks_preserves_rows_and_updates_the_right_thumbnail_in_each_theme()
    {
        var app = (App)Application.Current!;
        var theme = app.CurrentTheme;
        var language = Locale.Language;
        var window = new MainWindow { Width = 1280, Height = 900 };
        var session = EditorSession.NewCanvas(220, 160, SKColors.White);
        var raster = session.ActiveLayer!;
        var text = session.AddText(new SKPoint(20, 60), new TextStyle { Text = "Layer", Size = 20 });
        var shape = session.AddShape(new ShapeStyle(ShapeKind.Rectangle, (uint)SKColors.Red, 0), new SKRect(20, 100, 80, 140))!;
        session.SelectLayer(raster.Id);
        session.AddMask(raster);
        window.Show();
        try
        {
            window.AddSession(session);
            window.SelectTool(Tool.Brush);
            foreach (var candidate in Enum.GetValues<EditorTheme>())
            foreach (var locale in new[] { "en", "ru" })
            {
                app.ApplyTheme(candidate);
                Locale.Apply(locale, window, null);
                window.RefreshLanguage();
                session.EditingMask = false;
                session.NotifyLayersChanged();
                Pump(window);
                var row = Row(raster);
                var textRow = Row(text);
                var shapeRow = Row(shape);
                var thumbnails = row.GetVisualDescendants().OfType<Image>().ToArray();
                Assert.Equal(2, thumbnails.Length);
                var pixels = thumbnails[0].Source;
                var mask = thumbnails[1].Source;
                session.Foreground = SKColors.DarkBlue;
                Assert.True(session.BeginStroke(new SKPoint(100, 80), out var problem), problem);
                session.ContinueStroke(new SKPoint(140, 80));
                session.EndStroke();
                Pump(window);
                Assert.Same(row, Row(raster));
                Assert.Same(textRow, Row(text));
                Assert.Same(shapeRow, Row(shape));
                Assert.NotSame(pixels, thumbnails[0].Source);
                Assert.Same(mask, thumbnails[1].Source);

                session.EditingMask = true;
                session.NotifyLayersChanged();
                session.Foreground = SKColors.Black;
                Assert.True(session.BeginStroke(new SKPoint(105, 75), out problem), problem);
                session.EndStroke();
                Pump(window);
                Assert.Same(row, Row(raster));
                Assert.NotSame(mask, thumbnails[1].Source);
            }
        }
        finally
        {
            Locale.Apply(language, window, null);
            app.ApplyTheme(theme);
            session.MarkSaved("panel-updates.cmps");
            window.Close();
        }

        Border Row(Layer layer) => window.GetVisualDescendants().OfType<LayersPanel>().Single().GetVisualDescendants()
            .OfType<Border>().Single(row => ReferenceEquals(row.Tag, layer));
    }

    [AvaloniaFact]
    public void Mixed_layer_opacity_updates_the_header_and_undoes_one_edit_with_one_canvas_notification()
    {
        var session = EditorSession.NewCanvas(200, 160, SKColors.Blue);
        var first = session.ActiveLayer!;
        var second = session.AddShape(new ShapeStyle(ShapeKind.Rectangle, (uint)SKColors.Orange, 0), new SKRect(30, 20, 110, 90))!;
        session.SetOpacity(first, .75);
        session.SelectLayer(first.Id, extend: true);
        var window = new MainWindow { Width = 1280, Height = 900 };
        window.Show();
        try
        {
            window.AddSession(session);
            Pump(window);
            var input = window.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "LayerOpacity");
            Assert.Null(input.Value);
            var invalidations = 0;
            session.CanvasChanged += _ => invalidations++;
            var count = session.History.Count;
            session.ChangeSelectedOpacity(.42);
            Assert.Equal(1, invalidations);
            Assert.Equal(count + 1, session.History.Count);
            Assert.Equal(42m, input.Value);
            Assert.Equal(.42, first.Opacity);
            Assert.Equal(.42, second.Opacity);
            session.Undo();
            Pump(window);
            Assert.Null(input.Value);
            Assert.Equal(.75, session.Document.Find(first.Id)!.Opacity);
            Assert.Equal(1, session.Document.Find(second.Id)!.Opacity);
        }
        finally { session.MarkSaved("panel-updates.cmps"); window.Close(); }
    }

    private static void Pump(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
