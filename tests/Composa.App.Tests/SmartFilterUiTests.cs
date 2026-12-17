using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class SmartFilterUiTests
{
    [AvaloniaFact]
    public void Compact_filter_actions_target_the_right_instance_and_share_one_stack_mask()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(220, 140, SKColors.Teal);
        try
        {
            window.AddSession(session);
            var layer = session.ActiveLayer!;
            session.AddSmartFilter(layer, new() { Kind = FilterKind.GaussianBlur, Radius = 1 });
            session.AddSmartFilter(layer, new() { Kind = FilterKind.GaussianBlur, Radius = 2 });
            var (bottom, top) = (layer.SmartFilters[0].Id, layer.SmartFilters[1].Id);
            void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
            Pump();
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            Border Row(Guid id) => panel.GetVisualDescendants().OfType<Border>().Single(row =>
                row.Name == "SmartFilterRow" && row.Tag is ValueTuple<Layer, SmartFilter> pair && pair.Item2.Id == id);
            void Press(Guid id, string name)
            {
                Row(id).GetVisualDescendants().OfType<Button>().Single(button => button.Name == name)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
            }
            void Command(Guid id, string name)
            {
                var menu = Assert.IsType<MenuFlyout>(Row(id).ContextFlyout);
                var item = menu.Items.OfType<MenuItem>().Single(option => Equals(option.Header, Locale.T(name)));
                Assert.True(item.IsEnabled);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Pump();
            }
            Assert.Single(panel.GetVisualDescendants().OfType<Button>(), button => button.Name == "AddSmartFilterMask");
            Assert.Equal(Palette.FieldRadius, Row(top).CornerRadius);
            Assert.InRange(Row(top).Bounds.Height, 26, 32);
            Press(bottom, "SmartFilterVisibility");
            Assert.False(layer.SmartFilters[0].Enabled);
            Assert.True(layer.SmartFilters[1].Enabled);
            Press(top, "AddSmartFilterMask");
            Assert.NotNull(layer.SmartFilterMask);
            Assert.Single(panel.GetVisualDescendants().OfType<Border>(), row => row.Name == "SmartFilterMaskThumbnail");
            Command(bottom, "Disable Filter Mask");
            Assert.False(layer.SmartFilterMaskEnabled);
            Command(top, "Enable Filter Mask");
            Assert.True(layer.SmartFilterMaskEnabled);
            Command(top, "Move Filter Down");
            Assert.Equal(bottom, layer.SmartFilters[^1].Id);
            Command(top, "Delete Filter Mask");
            Assert.Null(layer.SmartFilterMask);
            Command(bottom, "Delete smart filter");
            Assert.Equal(top, Assert.Single(layer.SmartFilters).Id);
            session.Undo();
            Assert.Equal(bottom, session.ActiveLayer!.SmartFilters[^1].Id);
        }
        finally { session.MarkSaved("stack-test.cmps"); window.Close(); }
    }

    [AvaloniaFact]
    public void Stack_mask_button_and_brush_hide_filtering_without_hiding_or_repainting_the_object()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        try
        {
            var color = new SKColor(130, 100, 190); var session = EditorSession.NewCanvas(240, 160, color); window.AddSession(session); var layer = session.ActiveLayer!;
            session.AddSmartFilter(layer, new() { Kind = FilterKind.AddNoise, Amount = 50, Seed = 12 }); var filtered = layer.Pixels!; var filteredBytes = filtered.Bytes;
            Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddSmartFilterMask").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs(); Assert.True(session.IsEditingSmartFilterMask); Assert.Null(layer.Mask);
            window.SelectTool(Tool.Brush); session.Brush = session.Brush with { Size = 28, Hardness = 1 }; session.Foreground = SKColors.Black;
            Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, y)), window)!.Value;
            window.MouseDown(At(80, 60), MouseButton.Left); window.MouseMove(At(140, 60), RawInputModifiers.LeftMouseButton); window.MouseUp(At(140, 60), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(color, layer.RenderFilterPixels()!.GetPixel(100, 60)); Assert.Equal(255, layer.RenderFilterPixels()!.GetPixel(100, 60).Alpha);
            Assert.Same(filtered, layer.Pixels); Assert.Equal(filteredBytes, filtered.Bytes); Assert.Equal(0, layer.SmartFilterMask!.GetPixel(100, 60).Alpha);
            Assert.True(Screenshots.Save(window, "smart-filter-mask-painted"));
            session.Undo(); layer = session.ActiveLayer!; Assert.Equal(255, layer.SmartFilterMask!.GetPixel(100, 60).Alpha);
            Assert.Equal(filteredBytes, layer.RenderFilterPixels()!.Bytes);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Direct_blending_changes_and_filter_reordering_are_undoable()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        try
        {
            var session = EditorSession.NewCanvas(240, 160, new SKColor(130, 100, 190)); window.AddSession(session); var layer = session.ActiveLayer!;
            session.AddSmartFilter(layer, new() { Kind = FilterKind.AddNoise, Amount = 30, Seed = 1 });
            var noise = layer.SmartFilters.Single(); session.AddSmartFilter(layer, new() { Kind = FilterKind.GaussianBlur, Radius = 2, ClampEdges = true });
            Dispatcher.UIThread.RunJobs();
            Button BlendingButton() => window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "SmartFilterBlending");
            StackPanel Open()
            {
                BlendingButton().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Null(PropertiesTest.Find(window));
                Assert.False(session.HasPendingEdit);
                return window.GetVisualDescendants().OfType<StackPanel>().Single(grid => grid.Name == "SmartFilterBlendingProperties");
            }
            var panel = Open(); var combo = panel.GetVisualDescendants().OfType<ComboBox>().Single();
            combo.SelectedIndex = BlendModeExtensions.Groups.SelectMany(g => g).Where(b => b != BlendMode.PassThrough).ToList().IndexOf(BlendMode.Luminosity);
            Dispatcher.UIThread.RunJobs(); Assert.Equal(BlendMode.Luminosity, layer.SmartFilters[^1].Blend);
            session.Undo(); layer = session.ActiveLayer!; Assert.Equal(BlendMode.Normal, layer.SmartFilters[^1].Blend);
            panel = Open(); var field = panel.GetVisualDescendants().OfType<SliderField>().Single();
            field.BeginEdit();
            Dispatcher.UIThread.RunJobs();
            field.GetVisualDescendants().OfType<TextBox>().Single().Text = "35";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs(); Assert.Equal(.35, layer.SmartFilters[^1].Opacity);
            Assert.True(Screenshots.Save(window, "smart-filter-blending"));
            Assert.False(session.HasPendingEdit); Assert.Equal("Smart Filter Blending", session.History.UndoName);
            var row = BlendingButton().GetVisualAncestors().OfType<Border>().First(b => b.ContextFlyout is MenuFlyout);
            var menu = Assert.IsType<MenuFlyout>(row.ContextFlyout);
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Locale.T("Move Filter Down")))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs(); Assert.Equal(noise.Id, layer.SmartFilters[^1].Id);
            Assert.True(Screenshots.Save(window, "smart-filter-order"));
            session.Undo(); layer = session.ActiveLayer!; Assert.Equal(noise.Id, layer.SmartFilters[0].Id); Assert.Equal(.35, layer.SmartFilters[^1].Opacity);
            session.Undo(); Assert.Equal(1, session.ActiveLayer!.SmartFilters[^1].Opacity);
        }
        finally { window.Close(); }
    }
}
