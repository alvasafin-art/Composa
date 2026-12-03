using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Core.Tests;
using Composa.Editing;
using Composa.IO;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class FileDropTests
{
    [AvaloniaTheory]
    [InlineData("bar")]
    [InlineData("chrome")]
    [InlineData("window")]
    public async Task Dropping_on_empty_strip_or_other_tab_bar_chrome_opens_images_in_order(string route)
    {
        await WithImages(async (window, original, paths) =>
        {
            var bar = window.GetVisualDescendants().OfType<Grid>().Single(control => control.Name == "DocumentTabBar");
            var target = route switch { "chrome" => bar.Children.OfType<Button>().First(), "window" => (Control)window, _ => bar };
            using var data = Files(window, paths);
            var point = route == "window" ? bar.TranslatePoint(new Point(2, 2), window)!.Value : new Point(2, 2);
            AcceptsFiles(target, data, point);
            var drop = new DragEventArgs(DragDrop.DropEvent, data, target, point, KeyModifiers.None);
            target.RaiseEvent(drop); Dispatcher.UIThread.RunJobs();
            Assert.True(drop.Handled);
            await WaitFor(() => window.Sessions.Count == 3);
            Assert.Equal(3, window.Sessions.Count);
            Assert.Single(original.Document.Layers); Assert.False(original.IsModified);
            Assert.Equal(31, window.Sessions[1].Document.Width);
            Assert.Equal(47, window.Sessions[2].Document.Width);
            Assert.Equal(SKColors.Red, window.Sessions[1].ActiveLayer!.Pixels!.GetPixel(0, 0));
            Assert.Equal(SKColors.Blue, window.Sessions[2].ActiveLayer!.Pixels!.GetPixel(0, 0));
            Assert.Same(window.Sessions[2], window.Session);
        });
    }

    [AvaloniaFact]
    public async Task Dropping_on_a_specific_inactive_tab_places_the_image_only_in_that_document()
    {
        await WithImages(async (window, original, paths) =>
        {
            var active = EditorSession.NewCanvas(130, 110, SKColors.White);
            window.AddSession(active);
            Dispatcher.UIThread.RunJobs();
            var tab = window.GetVisualDescendants().OfType<Border>().Single(b => ReferenceEquals(b.Tag, original));
            using var data = Files(window, paths.Take(1));
            var drop = new DragEventArgs(DragDrop.DropEvent, data, tab, new Point(12, 8), KeyModifiers.None);
            tab.RaiseEvent(drop);
            Assert.True(drop.Handled);
            await WaitFor(() => original.Document.Layers.Count == 2);
            Assert.Equal(2, window.Sessions.Count);
            Assert.Single(active.Document.Layers);
            Assert.Same(original, window.Session);
            Assert.Equal(SKColors.Red, original.ActiveLayer!.Pixels!.GetPixel(0, 0));
        });
    }

    [AvaloniaFact]
    public async Task Dropping_on_canvas_still_places_layers_and_can_be_undone()
    {
        await WithImages(async (window, original, paths) =>
        {
            var canvas = window.GetVisualDescendants().OfType<CanvasView>().Single();
            using var data = Files(window, paths);
            var point = new Point(150, 150);
            AcceptsFiles(canvas, data, point);
            canvas.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, canvas, point, KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy });
            Dispatcher.UIThread.RunJobs();
            await WaitFor(() => original.Document.Layers.Count == 3);
            Assert.Single(window.Sessions); Assert.Same(original, window.Session);
            Assert.Equal(3, original.Document.Layers.Count);
            original.Undo(); original.Undo(); Assert.Single(original.Document.Layers); Assert.False(original.IsModified);
        });
    }

    [AvaloniaFact]
    public async Task Dropping_on_empty_window_opens_a_document()
    {
        await WithImages(async (window, original, paths) =>
        {
            // A separate empty window exercises the welcome screen without any active document.
            var empty = new MainWindow(); empty.Show();
            try
            {
                using var data = Files(empty, paths.Take(1));
                var point = new Point(200, 200);
                AcceptsFiles(empty, data, point);
                empty.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, empty, point, KeyModifiers.None)
                    { DragEffects = DragDropEffects.Copy });
                Dispatcher.UIThread.RunJobs();
                await WaitFor(() => empty.Sessions.Count == 1);
                Assert.Single(empty.Sessions); Assert.Equal(31, empty.Session!.Document.Width);
            }
            finally { foreach (var session in empty.Sessions) session.MarkEmbeddedSaved(); empty.Close(); }
        });
    }

    private static void AcceptsFiles(Control target, DataTransfer data, Point point)
    {
        foreach (var routedEvent in new[] { DragDrop.DragEnterEvent, DragDrop.DragOverEvent })
        {
            var drag = new DragEventArgs(routedEvent, data, target, point, KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            target.RaiseEvent(drag);
            Assert.True(drag.Handled);
            Assert.Equal(DragDropEffects.Copy, drag.DragEffects);
        }
    }

    private static async Task WaitFor(Func<bool> loaded)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!loaded()) await Task.Delay(5, timeout.Token);
    }

    private static DataTransfer Files(MainWindow window, IEnumerable<string> paths)
    {
        var data = new DataTransfer();
        foreach (var path in paths)
            data.Add(DataTransferItem.CreateFile(window.StorageProvider.TryGetFileFromPathAsync(path).GetAwaiter().GetResult()!));
        return data;
    }

    private static async Task WithImages(Func<MainWindow, EditorSession, string[], Task> test)
    {
        var paths = new[] { Path.Combine(Path.GetTempPath(), $"composa-drop-{Guid.NewGuid():N}.png"),
            Path.Combine(Path.GetTempPath(), $"composa-drop-{Guid.NewGuid():N}.png") };
        var window = new MainWindow { Width = 1000, Height = 700 }; window.Show();
        var original = EditorSession.NewCanvas(120, 100, SKColors.White); window.AddSession(original);
        Dispatcher.UIThread.RunJobs();
        try
        {
            using var first = Pixels.NewColor(31, 23); first.Erase(SKColors.Red); ImageFiles.Save(first, paths[0], ExportFormat.Png);
            using var second = Pixels.NewColor(47, 35); second.Erase(SKColors.Blue); ImageFiles.Save(second, paths[1], ExportFormat.Png);
            await test(window, original, paths);
        }
        finally
        {
            foreach (var session in window.Sessions) session.MarkEmbeddedSaved();
            window.Close(); foreach (var path in paths) TempFiles.Delete(path);
        }
    }
}
