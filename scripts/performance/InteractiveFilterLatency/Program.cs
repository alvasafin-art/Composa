using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

internal static class InteractiveFilterLatency
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 2) return 2;
        Settings.Persist = false;
        Composa.App.Program.BuildAvaloniaApp().SetupWithoutStarting();
        GpuAcceleration.Configure(false, false);
        using var done = new CancellationTokenSource();
        var window = new MainWindow { Width = 1260, Height = 800, Position = new PixelPoint(15, 15), Topmost = true };
        Exception? failure = null;
        window.Show();
        Dispatcher.UIThread.Post(async () =>
        {
            try { await Run(window, args[0], args[1]); }
            catch (Exception error) { failure = error; }
            finally
            {
                foreach (var session in window.Sessions) session.MarkSaved("native-filter-replay.cmps", session.History.CurrentId);
                window.Close(); done.Cancel();
            }
        });
        Dispatcher.UIThread.MainLoop(done.Token);
        if (failure == null) return 0;
        Console.Error.WriteLine(failure);
        return 1;
    }

    private static async Task Run(MainWindow window, string path, string output)
    {
        using var decoded = ImageFiles.Load(path);
        using var rgb = Pixels.NewColor(3840, 2160);
        using (var canvas = new SKCanvas(rgb)) canvas.DrawImage(Pixels.ImageOf(decoded), new SKRect(0, 0, rgb.Width, rgb.Height));
        using var photo = Pixels.ConvertWorking(rgb, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        var document = new Document(photo.Width, photo.Height) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        document.InsertAboveActive(Layer.Raster("Preview photo", photo));
        var session = new EditorSession(document);
        window.AddSession(session);
        await Task.Delay(500);
        var result = new List<object>();
        for (var repeat = 0; repeat < 3; repeat++)
        {
            typeof(MainWindow).GetField("lastCameraRaw", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, new CameraRawSettings());
            var operation = (Task)typeof(MainWindow).GetMethod("Filter", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(window, [FilterKind.CameraRaw])!;
            var dialog = window.OwnedWindows.OfType<DialogWindow>().Single();
            await Task.Delay(600);
            var slider = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Exposure");
            var image = dialog.GetVisualDescendants().OfType<Image>().First(i => i.Name == "CameraRawPreview" || i.Source is Bitmap);
            var position = slider.TranslatePoint(new Point(46, slider.Bounds.Height / 2), dialog)!.Value;
            var hwnd = dialog.TryGetPlatformHandle()!.Handle;
            var clientOrigin = dialog.PointToScreen(default);
            var onScreen = dialog.PointToScreen(position);
            var start = new PixelPoint(onScreen.X - clientOrigin.X, onScreen.Y - clientOrigin.Y);
            var pixel = image.PointToScreen(new Point(image.Bounds.Width * .40, image.Bounds.Height * .55));
            var lastBitmap = image.Source;
            var lastColor = DesktopPixel(pixel);
            var published = new List<double>();
            var desktop = new List<double>();
            var elapsed = Stopwatch.StartNew();
            Post(hwnd, 0x0201, 1, start);
            var target = start;
            for (var i = 0; i < 40; i++)
            {
                target = new(start.X + i * 3, start.Y);
                Post(hwnd, 0x0200, 1, target);
                await Task.Delay(12);
                if (!ReferenceEquals(lastBitmap, image.Source)) { lastBitmap = image.Source; published.Add(elapsed.Elapsed.TotalMilliseconds); }
                var color = DesktopPixel(pixel);
                if (color != lastColor && color != uint.MaxValue && lastColor != uint.MaxValue) desktop.Add(elapsed.Elapsed.TotalMilliseconds);
                lastColor = color;
            }
            Post(hwnd, 0x0202, 0, target);
            if (slider.Value <= 0) throw new InvalidOperationException("The native window did not receive the slider drag.");
            var dragMs = elapsed.Elapsed.TotalMilliseconds;
            var apply = Stopwatch.StartNew();
            dialog.SubmitGeneration();
            await operation.WaitAsync(TimeSpan.FromSeconds(15));
            result.Add(new { repeat, value = slider.Value, dragMs, published, desktop, applyMs = apply.Elapsed.TotalMilliseconds });
            session.Undo();
        }
        File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void Post(nint hwnd, uint message, nuint buttons, PixelPoint point)
    {
        if (!PostMessage(hwnd, message, buttons, (nint)(point.X & 0xffff | (point.Y & 0xffff) << 16)))
            throw new InvalidOperationException("Could not post input to the benchmark window.");
    }

    private static uint DesktopPixel(PixelPoint point)
    {
        var dc = GetDC(0);
        if (dc == 0) return uint.MaxValue;
        try { return GetPixel(dc, point.X, point.Y); }
        finally { _ = ReleaseDC(0, dc); }
    }

    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
}
