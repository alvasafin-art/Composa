#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class CanvasLocalityPerformance
{
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static bool Pending(CanvasView c) => typeof(CanvasView).GetProperty("FramePending", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(c) is true;
    private static object? Metric(CanvasView c, string name) => typeof(CanvasView).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(c);
    private sealed class WorkCounter : IDisposable
    {
        private readonly CanvasView canvas;
        private readonly PropertyInfo? hook = typeof(CanvasView).GetProperty("BeforeFrameRender", BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly long copiedAt, renderedAt;
        private long legacyCopied, legacyRendered;
        private int jobs;
        internal WorkCounter(CanvasView canvas)
        {
            this.canvas = canvas;
            copiedAt = (long?)Metric(canvas, "FrameCopiedPixels") ?? 0; renderedAt = (long?)Metric(canvas, "FrameRenderedPixels") ?? 0;
            hook?.SetValue(canvas, (Action)(() =>
            {
                Interlocked.Increment(ref jobs);
                var work = typeof(CanvasView).GetField("frameWork", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(canvas);
                if (work == null || Metric(canvas, "FrameCopiedPixels") != null) return;
                var baseline = work.GetType().GetField("Baseline", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(work);
                if (baseline?.GetType().GetProperty("Pixels")?.GetValue(baseline) is SKBitmap pixels)
                    Interlocked.Add(ref legacyCopied, (long)pixels.Width * pixels.Height);
                var plan = work.GetType().GetField("Plan", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(work);
                if (plan?.GetType().GetProperty("Damage")?.GetValue(plan) is SKRectI r) Interlocked.Add(ref legacyRendered, (long)r.Width * r.Height);
            }));
        }
        internal object Read() => new { jobs, copiedPixels = Metric(canvas, "FrameCopiedPixels") is long copied ? copied - copiedAt : legacyCopied,
            renderedPixels = Metric(canvas, "FrameRenderedPixels") is long rendered ? rendered - renderedAt : legacyRendered,
            buffers = Metric(canvas, "FrameBufferCount"), bufferBytes = Metric(canvas, "FrameBufferBytes"), cachedLocalFrames = Metric(canvas, "CachedLocalFrames") };
        public void Dispose() => hook?.SetValue(canvas, null);
    }
    private static async Task<double> Settle(CanvasView c, long at)
    {
        do { Pump(); if (!Pending(c)) break; await Task.Delay(1); if (Stopwatch.GetElapsedTime(at).TotalSeconds > 90) throw new TimeoutException(); } while(true);
        return Stopwatch.GetElapsedTime(at).TotalMilliseconds;
    }
    private static string Hash(CanvasView c)
    {
        var b = (SKBitmap)typeof(CanvasView).GetField("viewCache", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(c)!;
        var k = ((float, SKPoint, int, int))typeof(CanvasView).GetField("viewKey", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(c)!;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for(var y=0;y<k.Item4;y++) hash.AppendData(b.GetPixelSpan().Slice(y*b.RowBytes,k.Item3*4));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    [AvaloniaFact]
    public async Task Replay()
    {
        if(Environment.GetEnvironmentVariable("COMPOSA_LOCALITY_PERF") is not {} output) return;
        using var clock = new CanvasPerformanceClock();
        Settings.Persist=false; Locale.Language="en"; GpuAcceleration.Configure(filters:false,editor:false);
        var rows=new List<object>(); var fixtures=Environment.GetEnvironmentVariable("COMPOSA_SCHEDULER_FIXTURES")!;
        if(Environment.GetEnvironmentVariable("COMPOSA_LOCALITY_PROFILE")=="1")
        {
            var doc=ProjectFile.Load(Path.Combine(fixtures,"photo.cmps"));
            foreach(var layer in doc.AllLayers().Where(l=>l.Pixels!=null))
            { var at=Stopwatch.GetTimestamp(); var bounds=Pixels.ContentBounds(layer.Pixels!); rows.Add(new {mode="bounds",layer.Name,layer.Pixels!.Width,layer.Pixels.Height,type=layer.Pixels.ColorType.ToString(),ms=Stopwatch.GetElapsedTime(at).TotalMilliseconds,bounds=new[]{bounds.Left,bounds.Top,bounds.Right,bounds.Bottom}}); }
            File.WriteAllText(output,JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true})); return;
        }
        var window=new MainWindow{Width=1440,Height=900};window.Show();Pump();
        try
        {
            foreach(var name in new[]{"card","banner","photo"})
            {
                var s=new EditorSession(ProjectFile.Load(Path.Combine(fixtures,name+".cmps")));window.AddSession(s);await Settle(window.Canvas,Stopwatch.GetTimestamp());window.Canvas.ZoomTo(1);await Settle(window.Canvas,Stopwatch.GetTimestamp());
                var patch=Layer.Raster("Local probe",Pixels.NewWorkingColor(32,32,s.Document.Depth,s.Document.Profile),s.Document.Width/2-16,s.Document.Height/2-16); s.Document.Layers.Add(patch);s.SelectLayer(patch.Id);s.InvalidateAll();await Settle(window.Canvas,Stopwatch.GetTimestamp());
                foreach(var spread in new[]{false,true})
                {
                    using var counter = new WorkCounter(window.Canvas);
                    CanvasPerformanceTrace.Reset();var pulseGaps=new List<double>();var previous=Stopwatch.GetTimestamp();
                    var pulse=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(4)};pulse.Tick+=(_,_)=>{var now=Stopwatch.GetTimestamp();pulseGaps.Add(Stopwatch.GetElapsedTime(previous,now).TotalMilliseconds);previous=now;};pulse.Start();
                    var start=Stopwatch.GetTimestamp();var inputs=new List<double>();var ages=new List<double>();var pumps=new List<double>();
                    for(var i=0;i<48;i++)
                    {
                        var pixels=Pixels.NewWorkingColor(32,32,s.Document.Depth,s.Document.Profile);pixels.Erase(new SKColor((byte)(50+i*3),100,180,190));
                        var at=Stopwatch.GetTimestamp();var before=s.AffectedArea(patch);s.Apply("Local change",()=>{patch.Pixels=pixels;if(spread) patch.Transform=patch.Transform with{X=s.Document.Width/2-140+(i%4)*80,Y=s.Document.Height/2-80+(i%3)*60};});s.Invalidate(Composa.Model.Geometry.Union(before,s.AffectedArea(patch)));inputs.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                        var pumpAt=Stopwatch.GetTimestamp();Pump();pumps.Add(Stopwatch.GetElapsedTime(pumpAt).TotalMilliseconds);ages.Add((double?)Metric(window.Canvas,"DisplayedFrameAgeMs")??Stopwatch.GetElapsedTime(at).TotalMilliseconds);await Task.Delay(3);
                    }
                    var tail=Stopwatch.GetTimestamp();var tailMs=await Settle(window.Canvas,tail);pulse.Stop();
                    rows.Add(new{name,mode=spread?"scattered":"local",durationMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds,tailMs,inputs,pumps,ages,pulseGaps,work=counter.Read(),hash=Hash(window.Canvas),trace=CanvasPerformanceTrace.Snapshot()});
                }
                var original=patch.Transform;
                using var moveCounter = new WorkCounter(window.Canvas);
                var moving=s.BeginTransform("Move probe");Assert.NotNull(moving);
                var moveAt=Stopwatch.GetTimestamp();var pauses=new List<double>();
                for(var i=0;i<32;i++){var at=Stopwatch.GetTimestamp();moving!.MoveBy(i%8*3,i%5*2);Pump();pauses.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);await Task.Delay(3);}
                s.CommitTransform();await Settle(window.Canvas,Stopwatch.GetTimestamp());rows.Add(new{name,mode="active",ms=Stopwatch.GetElapsedTime(moveAt).TotalMilliseconds,pauses,work=moveCounter.Read(),hash=Hash(window.Canvas)});
                moveCounter.Dispose();
                foreach(var x in new[]{.47,.53,.58,.62}){using var panCounter=new WorkCounter(window.Canvas);var at=Stopwatch.GetTimestamp();window.Canvas.CenterOn(new SKPoint((float)(s.Document.Width*x),(float)(s.Document.Height*.5)));var current=await Settle(window.Canvas,at);rows.Add(new{name,mode="pan",x,current,work=panCounter.Read(),hash=Hash(window.Canvas)});}
                s.Undo();await Settle(window.Canvas,Stopwatch.GetTimestamp());rows.Add(new{name,mode="undo",hash=Hash(window.Canvas)});s.Redo();await Settle(window.Canvas,Stopwatch.GetTimestamp());rows.Add(new{name,mode="redo",hash=Hash(window.Canvas)});
                using var process = Process.GetCurrentProcess();
                rows.Add(new{name,mode="memory",workingSet=process.WorkingSet64,privateBytes=process.PrivateMemorySize64,peakWorkingSet=process.PeakWorkingSet64,
                    buffers=Metric(window.Canvas,"FrameBufferCount"),bufferBytes=Metric(window.Canvas,"FrameBufferBytes")});
            }
            File.WriteAllText(output,JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true}));
        }
        finally{window.Close();Pump();}
    }
}
#endif
