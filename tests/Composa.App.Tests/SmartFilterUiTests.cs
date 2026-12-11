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
    public void Stack_mask_button_and_brush_hide_filtering_without_hiding_or_repainting_the_object()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        try
        {
            var color = new SKColor(130, 100, 190); var session = EditorSession.NewCanvas(240, 160, color); window.AddSession(session); var layer = session.ActiveLayer!;
            session.AddSmartFilter(layer, new() { Kind = FilterKind.AddNoise, Amount = 50, Seed = 12 }); var filtered = layer.Pixels!; var filteredBytes = filtered.Bytes;
            Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Add filter mask").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
    public async Task Blending_previews_cancel_accept_and_filter_reordering_are_undoable()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        try
        {
            var session = EditorSession.NewCanvas(240, 160, new SKColor(130, 100, 190)); window.AddSession(session); var layer = session.ActiveLayer!;
            session.AddSmartFilter(layer, new() { Kind = FilterKind.AddNoise, Amount = 30, Seed = 1 });
            var noise = layer.SmartFilters.Single(); session.AddSmartFilter(layer, new() { Kind = FilterKind.GaussianBlur, Radius = 2, ClampEdges = true });
            Dispatcher.UIThread.RunJobs();
            Button BlendingButton() => window.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b)?.ToString()?.StartsWith("Smart filter blending:") == true);
            Grid Open()
            {
                BlendingButton().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                return window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
            }
            async Task Finish(Grid panel, string action)
            {
                panel.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, action))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (var i = 0; i < 300 && session.HasPendingEdit; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                }
                Assert.False(session.HasPendingEdit);
            }
            var panel = Open(); var combo = panel.GetVisualDescendants().OfType<ComboBox>().Single();
            combo.SelectedIndex = BlendModeExtensions.Groups.SelectMany(g => g).Where(b => b != BlendMode.PassThrough).ToList().IndexOf(BlendMode.Luminosity);
            Dispatcher.UIThread.RunJobs(); Assert.Equal(BlendMode.Luminosity, layer.SmartFilters[^1].Blend);
            await Finish(panel, "Cancel"); layer = session.ActiveLayer!; Assert.Equal(BlendMode.Normal, layer.SmartFilters[^1].Blend);
            panel = Open(); var field = panel.GetVisualDescendants().OfType<SliderField>().Single();
            field.BeginEdit();
            Dispatcher.UIThread.RunJobs();
            field.GetVisualDescendants().OfType<TextBox>().Single().Text = "35";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs(); Assert.Equal(.35, layer.SmartFilters[^1].Opacity);
            Assert.True(Screenshots.Save(window, "smart-filter-blending")); await Finish(panel, "Apply");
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
