using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    public async Task Dropping_on_the_gap_between_tabs_opens_a_separate_document()
    {
        await WithImages(async (window, original, paths) =>
        {
            var second = EditorSession.NewCanvas(130, 110, SKColors.White);
            window.AddSession(second);
            Dispatcher.UIThread.RunJobs();
            var bar = window.GetVisualDescendants().OfType<Grid>().Single(c => c.Name == "DocumentTabBar");
            var tabs = bar.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is EditorSession).ToArray();
            Assert.Equal(2, tabs.Length);
            var right = tabs[0].TranslatePoint(new Point(tabs[0].Bounds.Width, 8), bar)!.Value;
            var left = tabs[1].TranslatePoint(new Point(0, 8), bar)!.Value;
            Assert.True(right.X < left.X);
            var gap = new Point((right.X + left.X) / 2, right.Y);
            using var data = Files(window, paths.Take(1));
            var drop = new DragEventArgs(DragDrop.DropEvent, data, bar, gap, KeyModifiers.None);
            bar.RaiseEvent(drop);
            Assert.True(drop.Handled);
            await WaitFor(() => window.Sessions.Count == 3);
            Assert.Single(original.Document.Layers);
            Assert.Single(second.Document.Layers);
            Assert.Same(window.Sessions[2], window.Session);
            Assert.Equal(SKColors.Red, window.Session!.ActiveLayer!.Pixels!.GetPixel(0, 0));
        });
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dropping_on_a_specific_tab_places_the_image_only_in_that_document(bool inactive)
    {
        await WithImages(async (window, original, paths) =>
        {
            var active = EditorSession.NewCanvas(130, 110, SKColors.White);
            window.AddSession(active);
            var target = inactive ? original : active;
            var other = inactive ? active : original;
            Dispatcher.UIThread.RunJobs();
            var tab = window.GetVisualDescendants().OfType<Border>().Single(b => ReferenceEquals(b.Tag, target));
            using var data = Files(window, paths.Take(1));
            var drop = new DragEventArgs(DragDrop.DropEvent, data, tab, new Point(12, 8), KeyModifiers.None);
            tab.RaiseEvent(drop);
            Assert.True(drop.Handled);
            await WaitFor(() => target.Document.Layers.Count == 2);
            Assert.Equal(2, window.Sessions.Count);
            Assert.Single(other.Document.Layers);
            Assert.Same(target, window.Session);
            Assert.Equal(SKColors.Red, target.ActiveLayer!.Pixels!.GetPixel(0, 0));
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

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dropping_glb_on_canvas_or_tab_opens_model_placement(bool onTab)
    {
        await WithImages(async (window, original, _) =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"composa-drop-{Guid.NewGuid():N}.GLB");
            WriteTriangleGlb(path);
            try
            {
                Control target = onTab
                    ? window.GetVisualDescendants().OfType<Border>().Single(b => ReferenceEquals(b.Tag, original))
                    : window.Canvas;
                var point = onTab ? new Point(12, 8) : new Point(150, 150);
                using var data = Files(window, [path]);
                AcceptsFiles(target, data, point);
                target.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, target, point, KeyModifiers.None)
                    { DragEffects = DragDropEffects.Copy });
                Button? cancel = null;
                await WaitFor(() => (cancel = window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Name == "SceneModelCancel")) != null);
                cancel!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Same(original, window.Session);
                Assert.Single(original.Document.Layers);
                Assert.False(original.IsModified);
            }
            finally { TempFiles.Delete(path); }
        });
    }

    private static void WriteTriangleGlb(string path)
    {
        const string json = """
            {"asset":{"version":"2.0"},"buffers":[{"byteLength":36}],
             "bufferViews":[{"buffer":0,"byteLength":36}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"}],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0}}]}],
             "nodes":[{"mesh":0}],"scenes":[{"nodes":[0]}]}
            """;
        var padded = json.PadRight((json.Length + 3) & ~3);
        var metadata = System.Text.Encoding.UTF8.GetBytes(padded);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0x46546c67u); // glTF magic
        writer.Write(2);
        writer.Write(28 + metadata.Length + 36);
        writer.Write(metadata.Length);
        writer.Write(0x4e4f534au); // JSON chunk
        writer.Write(metadata);
        writer.Write(36);
        writer.Write(0x004e4942u); // BIN chunk
        foreach (var coordinate in new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f }) writer.Write(coordinate);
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
