#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;
public class MovePressPerformance
{
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static SKBitmap Frame(MainWindow w) => (SKBitmap)typeof(CanvasView).GetField("viewCache", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w.Canvas)!;
    [AvaloniaFact]
    public async Task Replay()
    {
        if(Environment.GetEnvironmentVariable("COMPOSA_MOVE_PERF") is not { } output) return;
        Settings.Persist=false;Locale.Language="en";GpuAcceleration.Configure(filters:false,editor:false);
        var folder=Environment.GetEnvironmentVariable("COMPOSA_MOVE_FIXTURES")!;
        var window=new MainWindow{Width=1440,Height=900};window.Show();Pump();
        var rows=new List<object>();
        try
        {
            foreach(var name in new[]{"card","banner"})
            {
                var session=Assert.IsType<EditorSession>(await window.OpenPath(Path.Combine(folder,name+".cmps")));
                window.SelectTool(Tool.Move);window.Canvas.Fit();window.Canvas.AutoSelect=true;
                session.View=session.View with {Snap=false};Pump();
                var target=session.Document.AllLayers().Single(l=>l.Name==(name=="card"?"Headline":"Feature"));
                var targetId=target.Id;
                var platform=window.PlatformImpl!;
                var headless=platform.GetType().GetInterface("Avalonia.Headless.IHeadlessWindow")!;
                var move=headless.GetMethod("MouseMove")!.CreateDelegate<Action<Point,RawInputModifiers>>(platform);
                var down=headless.GetMethod("MouseDown")!.CreateDelegate<Action<Point,MouseButton,RawInputModifiers>>(platform);
                var up=headless.GetMethod("MouseUp")!.CreateDelegate<Action<Point,MouseButton,RawInputModifiers>>(platform);
                for(var i=0;i<20;i++)
                {
                    session.SelectLayer(targetId);Pump();
                    var layer=session.Document.Find(targetId)!;
                    var bounds=layer.ControlBounds;
                                        SKPoint point;
                    if(name=="card")
                    {
                        var pixels=layer.Pixels!; var found=false; point=default;
                        for(var y=pixels.Height/4;y<pixels.Height && !found;y++)
                        for(var x=(i%2==0?pixels.Width/8:pixels.Width/2);x<pixels.Width && !found;x++)
                            if(pixels.GetPixel(x,y).Alpha>192){point=layer.Matrix.MapPoint(x,y);found=true;}
                        Assert.True(found);
                    }
                    else point=i%2==0?new SKPoint(1920,1080):new SKPoint(1920,980);
                    var at=window.Canvas.TranslatePoint(window.Canvas.ToScreen(point),window)!.Value;
                    move(at,RawInputModifiers.None);Pump();
                    var events=0;void Changed()=>events++;
                    session.LayersChanged+=Changed;
                    var draw=new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Drawn(long tick)=>draw.TrySetResult(tick);
                    CanvasPerformanceTrace.CanvasDrawCompleted+=Drawn;
                    CanvasPerformanceTrace.Reset();
                    var start=Stopwatch.GetTimestamp();double input;
                    try
                    {
                        down(at,MouseButton.Left,RawInputModifiers.None);
                        input=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        Assert.True(session.Transform!=null, $"{name} {i}: active={session.ActiveLayer?.Name}, text={session.IsEditingText}");
                        Pump();
                        Assert.True(draw.Task.IsCompleted);
                    }
                    finally{session.LayersChanged-=Changed;CanvasPerformanceTrace.CanvasDrawCompleted-=Drawn;}
                    var trace=CanvasPerformanceTrace.Snapshot();
                    var hash=Convert.ToHexString(SHA256.HashData(Frame(window).GetPixelSpan()));
                    if(i>=5)rows.Add(new{name,iteration=i-5,inputMs=input,frameMs=Stopwatch.GetElapsedTime(start,await draw.Task).TotalMilliseconds,
                        events,active=session.ActiveLayer!.Name,focus=ReferenceEquals(window.FocusManager?.GetFocusedElement(),window.Canvas)?"Canvas":"Other",hash,trace});
                    up(at,MouseButton.Left,RawInputModifiers.None);Pump();
                    Assert.Null(session.Transform);
                }
            }
            File.WriteAllText(output,JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true}));
        }
        finally{window.Close();Pump();}
    }
}
#endif
