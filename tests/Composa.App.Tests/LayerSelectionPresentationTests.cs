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
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class LayerSelectionPresentationTests
{
    [AvaloniaTheory]
    [InlineData(12)]
    [InlineData(128)]
    [InlineData(800)]
    public void Selecting_a_raster_reuses_the_rows_and_retargets_the_geometry_and_properties(int count)
    {
        var doc = new Document(512, 512);
        for (var i = 0; i < count; i++) doc.Layers.Add(Layer.Raster($"Layer {i}", Pixels.NewColor(48, 48)));
        var first = doc.Layers[^1];
        var second = doc.Layers[^2];
        first.Transform = first.Transform with { Rotation = 10 };
        second.Transform = second.Transform with { Rotation = 20, Width = 96, Height = 72 };
        doc.SetActive(first.Id);
        var session = new EditorSession(doc);
        var window = new MainWindow { Width = 1440, Height = 960 };
        window.Show();
        try
        {
            window.AddSession(session);
            Pump(window);
            var firstRow = Row(window, first);
            var secondRow = Row(window, second);
            var rotation = Field(window, "TransformRotation");
            var alignment = Control<ComboBox>(window, "AlignmentReference");
            var geometry = Control<StackPanel>(window, "InspectorGeometry");
            var width = Field(window, "TransformW");
            var height = Field(window, "TransformH");
            Assert.True(width.IsEffectivelyVisible && height.IsEffectivelyVisible);
            Assert.Equal(48m, width.Value);
            Assert.Equal(48m, height.Value);
            var selected = firstRow.Background;
            var unselected = secondRow.Background;
            Assert.NotSame(selected, unselected);
            Assert.Equal(10m, rotation.Value);

            secondRow.Focus();
            session.SelectLayer(second.Id);
            Pump(window);
            Assert.Same(secondRow, window.FocusManager!.GetFocusedElement());
            Assert.Same(firstRow, Row(window, first));
            Assert.Same(secondRow, Row(window, second));
            Assert.Same(unselected, firstRow.Background);
            Assert.Same(selected, secondRow.Background);
            Assert.Same(rotation, Field(window, "TransformRotation"));
            Assert.Same(alignment, Control<ComboBox>(window, "AlignmentReference"));
            Assert.Same(geometry, Control<StackPanel>(window, "InspectorGeometry"));
            Assert.Same(width, Field(window, "TransformW"));
            Assert.Same(height, Field(window, "TransformH"));
            Assert.Equal(96m, width.Value);
            Assert.Equal(72m, height.Value);
            Assert.Equal(20m, rotation.Value);

            rotation.Value = 32;
            Pump(window);
            Assert.Equal(32, second.Transform.Rotation, 3);
            Assert.Equal(10, first.Transform.Rotation, 3);
            session.Undo();
            Pump(window);
            Assert.Same(rotation, Field(window, "TransformRotation"));
            Assert.Equal(20m, rotation.Value);
            rotation.Value = 28;
            Assert.Equal(28, session.ActiveLayer!.Transform.Rotation, 3);
            Assert.Equal(32, second.Transform.Rotation, 3);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public void A_layers_type_and_mask_target_update_the_properties_and_keep_unrelated_controls()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        var session = EditorSession.NewCanvas(300, 200, SKColors.White);
        window.Show();
        try
        {
            window.AddSession(session);
            var raster = session.ActiveLayer!;
            var shape = session.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, (uint)SKColors.Red, 12), new SKRect(20, 30, 140, 130))!;
            var text = session.AddText(new SKPoint(20, 50), new TextStyle { Text = "Composa", Size = 24 });
            Pump(window);
            Assert.Equal(24m, Field(window, "TextSize").Value);
            Field(window, "TextSize").Value = 30;
            Assert.Equal(30, text.Text!.Size);

            session.SelectLayer(shape.Id);
            Pump(window);
            Field(window, "CommonCornerRadius").Value = 18;
            Assert.Equal(18, shape.Shape!.CornerRadius);
            session.RasterizeShape(shape);
            Pump(window);
            Assert.Equal(shape.Id, session.Document.ActiveLayerId);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<NumericUpDown>(), control => control.Name is "CornerTopLeft" or "CommonCornerRadius");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<NumericUpDown>(), control => control.Name == "TextSize");

            session.SelectLayer(raster.Id);
            Pump(window);
            var rotation = Field(window, "TransformRotation");
            var row = Row(window, raster);
            session.AddMask(raster);
            Pump(window);
            var maskedRow = Row(window, raster);
            Assert.NotSame(row, maskedRow);
            session.EditingMask = false;
            session.NotifyLayersChanged();
            Pump(window);
            Assert.Same(maskedRow, Row(window, raster));
            Assert.Same(rotation, Field(window, "TransformRotation"));
            session.Undo();
            Pump(window);
            Assert.Null(session.ActiveLayer!.Mask);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public void Retargeting_the_move_bar_works_at_minimum_size_in_both_languages_and_all_themes()
    {
        var app = (App)Application.Current!;
        var language = Locale.Language;
        var theme = app.CurrentTheme;
        var window = new MainWindow { Width = 622, Height = 306 };
        var session = EditorSession.NewCanvas(300, 200, SKColors.White);
        window.Show();
        try
        {
            window.AddSession(session);
            var first = session.ActiveLayer!;
            var second = session.AddBlankLayer();
            foreach (var candidate in Enum.GetValues<EditorTheme>())
            foreach (var locale in new[] { "en", "ru" })
            {
                Locale.Apply(locale, window, null);
                app.ApplyTheme(candidate);
                window.RefreshLanguage();
                session.SelectLayer(first.Id);
                Pump(window);
                var rotation = Field(window, "TransformRotation");
                Assert.True(rotation.IsEffectivelyVisible);
                session.SelectLayer(second.Id);
                Pump(window);
                Assert.Same(rotation, Field(window, "TransformRotation"));
                Assert.True(rotation.Bounds.Width > 0 && window.Canvas.Bounds.Height > 0);
                Assert.True(window.IsMeasureValid && window.IsArrangeValid);
            }
        }
        finally
        {
            Locale.Apply(language, window, null);
            app.ApplyTheme(theme);
            Close(window, session);
        }
    }

    private static Border Row(MainWindow window, Layer layer) =>
        window.GetVisualDescendants().OfType<LayersPanel>().Single().GetVisualDescendants().OfType<Border>()
            .Single(row => ReferenceEquals(row.Tag, layer));

    private static T Control<T>(MainWindow window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static NumericUpDown Field(MainWindow window, string name) => Control<NumericUpDown>(window, name);

    private static void Pump(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Close(MainWindow window, EditorSession session)
    {
        session.MarkSaved("Layer selection.cmps", session.History.CurrentId);
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }
}
