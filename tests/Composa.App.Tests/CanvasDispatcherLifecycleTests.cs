using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class CanvasFrameSchedulerTests
{
    [AvaloniaFact]
    public async Task Closed_worker_completion_does_not_initialize_a_new_global_dispatcher()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        var dispatcher = window.Dispatcher;
        using var gate = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Headless PerTest resets this global between application lifetimes.
        var global = typeof(Dispatcher).GetField("s_uiThread", BindingFlags.Static | BindingFlags.NonPublic)!;
        var work = typeof(Composa.App.Controls.CanvasView).GetField("frameWork", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var reset = false;
        try
        {
            await Ready(window.Canvas);
            window.Canvas.BeforeFrameRender = () => { started.SetResult(); gate.Wait(); };
            s.InvalidateAll(); Pump(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Close(); Pump();
            Assert.Same(dispatcher, global.GetValue(null));
            global.SetValue(null, null); reset = true;
            gate.Set();
            var timeout = Stopwatch.StartNew();
            // Keep using the original dispatcher, without calling UIThread ourselves.
            while (work.GetValue(window.Canvas) != null && global.GetValue(null) == null && timeout.Elapsed.TotalSeconds < 5)
            { dispatcher.RunJobs(); await Task.Delay(1); }
            Assert.Null(global.GetValue(null));
            Assert.Null(work.GetValue(window.Canvas));
        }
        finally
        {
            if (reset) global.SetValue(null, dispatcher);
            gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); dispatcher.RunJobs();
        }
    }
}
