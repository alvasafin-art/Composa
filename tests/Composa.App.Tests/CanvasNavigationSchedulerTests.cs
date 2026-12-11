using System.Reflection;
using Avalonia.Headless.XUnit;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class CanvasFrameSchedulerTests
{
    [AvaloniaFact]
    public async Task Reduced_raster_coverage_keeps_canonical_samples_through_zoom_diagonal_pan_stroke_and_undo_in_both_depths()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var w = new MainWindow { Width = 900, Height = 700 }; w.Show();
        try
        {
            foreach (var depth in new[] { Composa.Model.ColorDepth.Eight, Composa.Model.ColorDepth.Sixteen })
            {
                var s = EditorSession.NewCanvas(2400, 1800, SKColors.Coral); s.ChangeColorDepth(depth); w.AddSession(s);
                foreach (var zoom in new[] { .43, .61, .79 })
                {
                    w.Canvas.ZoomTo(zoom); await Ready(w.Canvas); Matches(w.Canvas, s);
                    for (var i = 0; i < 5; i++) { w.Canvas.CenterOn(new(1100 + i * 29, 800 + i * 17)); await Ready(w.Canvas); Matches(w.Canvas, s); }
                    var at = w.Canvas.ViewportCenter; s.Brush = new() { Size = 31, Opacity = .37 };
                    Assert.True(s.BeginStroke(at, out _));
                    for (var i = 1; i <= 8; i++) { s.ContinueStroke(at + new SKPoint(i * 5, i * 3)); await Ready(w.Canvas); }
                    s.EndStroke(); await Ready(w.Canvas);
                    try { Matches(w.Canvas, s); }
                    catch (Exception first)
                    {
                        s.InvalidateAll(); await Ready(w.Canvas);
                        try { Matches(w.Canvas, s); }
                        catch (Exception second) { throw new InvalidOperationException($"{depth}/{zoom}: mismatch persists after full invalidation", new AggregateException(first, second)); }
                        throw new InvalidOperationException($"{depth}/{zoom}: stale end frame corrected by full invalidation", first);
                    }
                    s.Undo(); await Ready(w.Canvas); Matches(w.Canvas, s); s.Redo(); await Ready(w.Canvas); Matches(w.Canvas, s);
                }
                s.MarkSaved("coverage-test.cmps", s.History.CurrentId);
            }
        }
        finally { foreach (var s in w.Sessions) { s.EndStroke(); s.MarkSaved("coverage-test.cmps", s.History.CurrentId); } w.Close(); Pump(); }
    }
}
