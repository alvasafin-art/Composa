using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using System.Reflection;
using System.Security.Cryptography;
using Composa.App.Controls;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class ProjectOpeningTests
{
    private static string Temp() => Path.Combine(Path.GetTempPath(), "composa-opening-" + Guid.NewGuid().ToString("N") + ".cmps");
    private static void Write(string path, int width = 2600, int height = 1700, SKColor? color = null)
    {
        var source = EditorSession.NewCanvas(width, height, color ?? SKColors.Coral);
        source.ActiveLayer!.Effects = new() { Shadow = new() { Blur = 32, Distance = 19 } };
        try { ProjectFile.Save(source.Document, path); }
        finally { source.ReleaseClosedResources([]); }
    }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }

    [AvaloniaFact]
    public async Task First_prepared_frame_matches_a_cold_redraw_and_never_reuses_another_tab()
    {
        Settings.Persist = false; Locale.Language = "en";
        GpuAcceleration.Configure(filters: false, editor: false);
        var first = Temp(); var second = Temp();
        Write(first, color: SKColors.Coral); Write(second, color: SKColors.SteelBlue);
        var window = new MainWindow { Width = 1280, Height = 840 }; window.Show();
        string HashFrame()
        {
            Screenshots.WaitForCanvas(window);
            var bitmap = (SKBitmap)typeof(CanvasView).GetField("viewCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window.Canvas)!;
            return Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));
        }
        try
        {
            string? previous = null;
            foreach (var path in new[] { first, second })
            {
                LayerEffectsRenderer.ClearCache();
                var opened = Assert.IsType<EditorSession>(await window.OpenPath(path));
                Pump(); var prepared = HashFrame();
                Assert.Same(opened, window.Canvas.Session); Assert.False(opened.IsModified);
                Assert.NotEqual(previous, prepared);
                LayerEffectsRenderer.ClearCache();
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.Reset();
#endif
                opened.InvalidateAll(); Pump();
                Assert.Equal(prepared, HashFrame());
#if CANVAS_PERFORMANCE
                Assert.True(CanvasPerformanceTrace.Snapshot().Calculations > 0);
#endif
                previous = prepared;
            }
        }
        finally { window.Close(); File.Delete(first); File.Delete(second); }
    }

    [AvaloniaFact]
    public async Task Concurrent_prepared_opens_share_a_tab_and_do_not_change_another_document()
    {
        var path = Temp(); Write(path, 600, 420);
        var window = new MainWindow(); window.Show();
        var other = EditorSession.NewCanvas(120, 90, SKColors.Blue); window.AddSession(other);
        try
        {
            var alias = Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path));
            var opened = await Task.WhenAll(window.OpenPath(path), window.OpenPath(alias));
            Assert.Same(opened[0], opened[1]); Assert.Equal(2, window.Sessions.Count);
            Assert.Same(opened[0], window.Canvas.Session); Assert.False(opened[0]!.IsModified);
            Assert.Equal(SKColors.Blue, other.ActiveLayer!.Pixels!.GetPixel(10, 10));
            Pump(); Assert.Empty(window.OwnedWindows);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Closing_while_a_project_loads_never_publishes_a_session_after_close()
    {
        var path = Temp(); Write(path);
        var window = new MainWindow(); window.Show();
        try
        {
            var pending = window.OpenPath(path);
            window.Close();
            Assert.False(window.IsVisible);
            Assert.Null(await pending);
            Pump(); Assert.Empty(window.Sessions); Assert.Null(window.Canvas.Session);
            Assert.Null(await window.OpenPath(path));
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Failed_open_can_retry_the_same_path_and_keeps_the_current_tab()
    {
        var path = Temp(); File.WriteAllText(path, "broken project");
        var window = new MainWindow(); window.Show();
        var other = EditorSession.NewCanvas(120, 90, SKColors.Blue); window.AddSession(other);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => window.OpenPath(path));
            Assert.Same(other, window.Canvas.Session); Assert.Single(window.Sessions);
            Write(path, 600, 420);
            var loaded = await window.OpenPath(path); Assert.NotNull(loaded);
            Assert.Same(loaded, window.Canvas.Session); Assert.Equal(2, window.Sessions.Count);
            Assert.Empty(window.OwnedWindows);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Cancelling_window_close_keeps_future_project_preparation_available()
    {
        var path = Temp(); Write(path, 600, 420);
        var window = new MainWindow(); window.Show();
        var modified = EditorSession.NewCanvas(120, 90, SKColors.Blue); modified.Fill(SKColors.Red); window.AddSession(modified);
        try
        {
            window.Close(); Pump();
            Assert.Single(window.OwnedWindows).Close(null); Pump();
            Assert.True(window.IsVisible);
            Assert.NotNull(await window.OpenPath(path));
            Assert.Equal(2, window.Sessions.Count);
        }
        finally { modified.MarkEmbeddedSaved(); window.Close(); File.Delete(path); }
    }
}
