using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
if(args.Length != 1) throw new ArgumentException("Pass output JSON outside git");
var rows=new List<object>();
string Hash(SKBitmap b)=>Convert.ToHexString(SHA256.HashData(b.GetPixelSpan()));
string ImageHash(SKImage image){using var b=new SKBitmap(image.Info);if(!image.ReadPixels(b.Info,b.GetPixels(),b.RowBytes,0,0))throw new Exception("Read failed");return Hash(b);}
foreach(var depth in new[]{ColorDepth.Eight,ColorDepth.Sixteen})
{
 var memoryStart=CanvasPerformanceTrace.Mapped;
 var source=Pixels.NewWorkingColor(6000,4000,depth,Composa.ColorManagement.RgbProfile.Srgb);
 source.Erase(new SKColor(119,83,170,183));
 var requested=3;Pixels.Level(source,ref requested);
 long peakMapped=0,peakPrivate=0,peakWorking=0;
 for(var i=0;i<36;i++)
 {
  var edited=LayerPixelStorage.CopyForStroke(source);
  var x=i%6==0?0:i%6==1?5999:900+i*13;
  var y=i%6==2?3999:800+i*7;
  var damage=SKRectI.Intersect(new(x-125,y-125,x+126,y+126),source.Info.Rect);
  using(var canvas=new SKCanvas(edited))
  using(var paint=new SKPaint{Color=new SKColor((byte)(80+i),51,111,151),IsAntialias=true})canvas.DrawCircle(x,y,125,paint);
  Pixels.Invalidate(edited,damage);
  Pixels.SeedStrokeLevels(source,edited,damage);
  var oldLevel=2;var oldImage=Pixels.Level(source,ref oldLevel);var oldHash=ImageHash(oldImage);
  CanvasPerformanceTrace.Reset();
  requested=3;var start=Stopwatch.GetTimestamp();Pixels.Level(edited,ref requested);var ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
  var stages=CanvasPerformanceTrace.Snapshot();
  var hashes=new List<string>();
  for(var l=1;l<=3;l++){var level=l;hashes.Add(ImageHash(Pixels.Level(edited,ref level)));}
  if(ImageHash(oldImage)!=oldHash)throw new Exception("Old level changed");
  if(i%9==0 || i==35)
  {
   var previous=edited;var own=false;
   try{for(var l=1;l<=3;l++){var half=Pixels.Halve(previous);if(own)previous.Dispose();previous=half;own=true;if(Hash(half)!=hashes[l-1])throw new Exception("Fresh rebuild differs");}}
   finally{if(own)previous.Dispose();}
  }
  using var target=Pixels.NewColor(900,600);
  var doc=new Document(6000,4000){Depth=depth};doc.Layers.Add(Layer.Raster("Source",edited));
  DocumentRenderer.Render(doc,target,target.Info.Rect,new RenderView(.25f,new(700,600)));
  using var process=Process.GetCurrentProcess();process.Refresh();
  peakMapped=Math.Max(peakMapped,CanvasPerformanceTrace.Mapped.Bytes);
  peakPrivate=Math.Max(peakPrivate,process.PrivateMemorySize64);peakWorking=Math.Max(peakWorking,process.WorkingSet64);
  if(i>=5)rows.Add(new{name=depth.ToString(),iteration=i-5,ms,hashes,oldHash,frame=Hash(target),mapped=CanvasPerformanceTrace.Mapped,privateBytes=process.PrivateMemorySize64,workingBytes=process.WorkingSet64,stages=stages.Stages,surfaces=stages.Surfaces});
  Pixels.InvalidateCaches(source);source.Dispose();source=edited;
 }
 Pixels.InvalidateCaches(source);source.Dispose();
 GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
 rows.Add(new{name="memory-"+depth,peakMapped,peakPrivate,peakWorking,start=memoryStart,end=CanvasPerformanceTrace.Mapped});
 Console.WriteLine($"{depth} complete, peak mapped {peakMapped}, end {CanvasPerformanceTrace.Mapped.Bytes}");
}
using(var prepared=Pixels.NewColor(1024,1024))
{
 var layers=Enumerable.Range(0,16).Select(i=>Layer.Raster("Ready",prepared,i*10,i*7)).ToArray();
 Pixels.PrepareLevels(layers,.25f);
 var checks=0;
 Func<Layer,bool> skip=layer=>{checks++;return !new SKRect(0,0,4000,4000).IntersectsWith(layer.VisibleBounds);};
 for(var i=0;i<36;i++){
  checks=0;var start=Stopwatch.GetTimestamp();
  for(var j=0;j<100;j++)Pixels.PrepareLevels(layers,.25f,skip);
  var ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
  if(i>=5)rows.Add(new{name="ready-preparation",iteration=i-5,ms,checks});
 }
 Pixels.InvalidateCaches(prepared);
}
File.WriteAllText(args[0],JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true,IncludeFields=true}));
