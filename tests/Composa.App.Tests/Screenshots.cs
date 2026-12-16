using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.Diagnostics;
using Avalonia.VisualTree;
using Composa.App.Controls;

namespace Composa.App.Tests;

/// <summary>
/// Screenshots are how a UI change is checked without a display. They land in artifacts/screenshots, which CI keeps
/// when a run fails.
/// </summary>
internal static class Screenshots
{
    internal static void WaitForCanvas(TopLevel window)
    {
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var canvases = window.GetVisualDescendants().OfType<CanvasView>().Where(c => c.IsEffectivelyVisible).ToArray();
            foreach (var canvas in canvases) if (canvas.FrameError is { } error) throw new InvalidOperationException("Canvas preparation failed", error);
            if (canvases.All(c => !c.FramePending && !c.FrameWorkPending) &&
                window.GetVisualDescendants().OfType<LayersPanel>().All(p => !p.WarpThumbnailsPending)) return;
            if (timeout.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Canvas did not present current pixels: " +
                string.Join("; ", canvases.Select(c => $"requested={c.RequestedFrameVersion}, published={c.PublishedFrameVersion}, drawn={c.DisplayedFrameVersion}, pending={c.FramePending}, work={c.FrameWorkPending}, buffers={c.FrameBufferCount}/{c.FrameBufferBytes}")));
            Thread.Sleep(1); // Test-only pump: the normal asynchronous worker and publication remain enabled.
        }
    }
    // --artifacts-path changes the number of parent directories above the test host.
    private static string Repository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Composa.slnx"))) return dir.FullName;
        return Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
    }

    internal static readonly string Root = Repository();
    public static readonly string Folder = Path.Combine(Root, "artifacts", "screenshots");

    /// <summary>Renders what is pending for a window and saves its frame as name.png. Returns false when there is no frame.</summary>
    public static bool Save(TopLevel window, string name, bool recording = false)
    {
        if (!recording) WaitForCanvas(window);
        Dispatcher.UIThread.RunJobs();
        if (!recording) AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        // Avalonia encodes through an image that only points at the frame's pixels, and nothing else holds the frame
        // once that image exists. A garbage collection during the encode then frees the pixels under the encoder and
        // the test process dies with a segmentation fault. The using keeps the frame alive until the file is written.
        using var frame = window.CaptureRenderedFrame();
        if (frame == null) return false;
        Directory.CreateDirectory(Folder);
        var options = recording ? new PngBitmapEncoderOptions { CompressionLevel = System.IO.Compression.CompressionLevel.Fastest }
            : PngBitmapEncoderOptions.Default;
        frame.Save(Path.Combine(Folder, name + ".png"), options);
        return true;
    }

    public static double RenderAndReadback(TopLevel window)
    {
        var started = Stopwatch.GetTimestamp();
        using var frame = window.CaptureRenderedFrame();
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
}
