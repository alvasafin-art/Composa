using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class VisualLayerTests
{
    [AvaloniaFact]
    public void Active_marker_and_straight_names_follow_selection_in_full_and_compact_views()
    {
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = EditorSession.NewCanvas(640, 400, SKColors.White);
        window.Show();
        try
        {
            window.AddSession(session);
            window.ApplyWorkspace(MainWindow.BuiltinLayout(EditorLayoutPreset.Modern));
            var shape = session.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, (uint)SKColors.Red, 12),
                new SKRect(20, 30, 140, 130))!;
            var text = session.AddText(new SKPoint(20, 50), new TextStyle { Text = "Composa", Size = 24 });
            session.FinishText();
            session.Rename(text, "Заголовок афиши · длинное название слоя с текстом");
            Pump(window);
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            Border Row(Layer layer) => panel.GetVisualDescendants().OfType<Border>().Single(b => b.Tag == layer);
            TextBlock Label(Layer layer) => Row(layer).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "LayerName");
            void CheckMarker()
            {
                var marker = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ActiveLayerMarker" && b.IsVisible);
                Assert.Same(Palette.ActiveIndicator, marker.Background);
                Assert.Equal(3, marker.Bounds.Width);
                Assert.Equal(20, marker.Bounds.Height);
                Assert.False(marker.IsHitTestVisible);
                Assert.Contains(marker, Row(session.ActiveLayer!).GetVisualDescendants().OfType<Border>());
            }
            CheckMarker();
            Assert.Equal(FontWeight.Normal, Label(shape).FontWeight);
            Assert.Equal(FontStyle.Normal, Label(text).FontStyle);
            Assert.Equal(text.Name, Label(text).Text);
            Assert.Equal(13, Label(text).FontSize);
            Assert.Equal(TextTrimming.CharacterEllipsis, Label(text).TextTrimming);
            Assert.Contains(Row(text).GetVisualDescendants().OfType<Border>(), b => b.Name == "TextLayerBadge" && !b.IsHitTestVisible);
            Assert.Contains(Row(shape).GetVisualDescendants().OfType<Border>(), b => b.Name == "VectorLayerBadge");
            session.SelectLayer(shape.Id, extend: true);
            Pump(window);
            CheckMarker();
            foreach (var layer in new[] { shape, text })
            {
                Assert.Same(Palette.Selected, Row(layer).Background);
                Assert.Equal(FontWeight.SemiBold, Label(layer).FontWeight);
                Assert.Equal(FontStyle.Normal, Label(layer).FontStyle);
            }
            dock.SetCompactLayers(true);
            Pump(window);
            CheckMarker();
            Assert.Contains(Row(text).GetVisualDescendants().OfType<Border>(), b => b.Name == "CompactLayerBadge");
            dock.SetCompactLayers(false);
            session.SelectLayer(text.Id);
            Pump(window);
            CheckMarker();
            Assert.Equal(FontWeight.Normal, Label(shape).FontWeight);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public void Smart_type_and_lock_are_distinct_from_the_mask_and_layer_name()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        var session = EditorSession.NewCanvas(320, 240, SKColors.White);
        window.Show();
        try
        {
            window.AddSession(session);
            var layer = session.ConvertToSmartObject();
            session.AddMask(layer);
            session.SetLayerLocks(layer, LayerLocks.Position);
            Pump(window);
            var row = window.GetVisualDescendants().OfType<LayersPanel>().Single().GetVisualDescendants()
                .OfType<Border>().Single(b => b.Tag == layer);
            var badges = row.GetVisualDescendants().OfType<Border>().ToList();
            Assert.Contains(badges, b => b.Name == "SmartObjectBadge");
            Assert.Contains(badges, b => b.Name == "LayerLockBadge");
            Assert.Equal(layer.Name, row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "LayerName").Text);
            Assert.NotNull(layer.Mask);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public void Drag_into_a_group_and_rename_leave_rows_at_their_original_height()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        var session = EditorSession.NewCanvas(320, 240, SKColors.White);
        window.Show();
        try
        {
            window.AddSession(session);
            window.ApplyWorkspace(MainWindow.BuiltinLayout(EditorLayoutPreset.Modern));
            var group = Layer.Group("Group");
            session.Document.Layers.Add(group);
            session.NotifyLayersChanged();
            var item = session.AddBlankLayer();
            Pump(window);
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            Border Row(Layer layer) => panel.GetVisualDescendants().OfType<Border>().Single(b => b.Tag == layer);
            Point Center(Border row) => row.TranslatePoint(new Rect(row.Bounds.Size).Center, window)!.Value;
            var height = Row(item).Bounds.Height;
            var target = Row(group).Bounds;
            var destination = Center(Row(group));
            window.MouseDown(Center(Row(item)), MouseButton.Left);
            window.MouseMove(destination, RawInputModifiers.LeftMouseButton);
            Pump(window);
            Assert.Equal(target, Row(group).Bounds);
            window.MouseUp(destination, MouseButton.Left);
            Pump(window);
            Assert.Contains(item, group.Children);
            panel.BeginRename();
            Pump(window);
            var input = Row(item).GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "RenameLayer");
            Assert.Equal(height, Row(item).Bounds.Height);
            Assert.InRange(input.Bounds.Width, 80, Row(item).Bounds.Width);
            input.Text = "Переименованный слой";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(window);
            Assert.Equal("Переименованный слой", item.Name);
            Assert.Equal(height, Row(item).Bounds.Height);
        }
        finally { Close(window, session); }
    }

    private static void Pump(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Close(MainWindow window, EditorSession session)
    {
        session.MarkSaved("Visual layers.cmps", session.History.CurrentId);
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }
}
