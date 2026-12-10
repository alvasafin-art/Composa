using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
if(args.Length != 1) throw new ArgumentException("Pass output JSON path outside git");
var rows = new List<object>();
string Hash(SKBitmap b) => Convert.ToHexString(SHA256.HashData(b.GetPixelSpan()));
for (int pass = 0; pass < 36; pass++)
{
    var doc = new Document(8000,4000);
    using var fg = Pixels.NewColor(2400,1800); fg.Erase(SKColors.Beige);
    doc.Layers.Add(Layer.Raster("Foreground",fg));
    var off = Enumerable.Range(0,6).Select(i => Layer.Raster("Off",Pixels.NewColor(2400,1800),4800,600)).ToArray();
    foreach(var l in off) { l.Pixels!.Erase(SKColors.Blue); doc.Layers.Add(l); }
    using var dst = Pixels.NewColor(900,600);
    string? reference = null;
    foreach(var kind in new[]{"hidden","cold","warm"})
    {
        foreach(var l in off) l.Visible = kind != "hidden";
        CanvasPerformanceTrace.Reset();
        var start = Stopwatch.GetTimestamp();
        DocumentRenderer.Render(doc,dst,dst.Info.Rect,new RenderView(.25f,SKPoint.Empty));
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var stage = CanvasPerformanceTrace.Snapshot().Stages.FirstOrDefault(s => s.Name == "raster pyramid level");
        var hash = Hash(dst); reference ??= hash;
        if(hash != reference) throw new Exception("Offscreen layers changed frame");
        if(pass >= 5) rows.Add(new { name=kind, pass=pass-5, ms, calls=stage?.Calls??0, pyramidMs=stage?.Milliseconds??0, hash });
    }
    foreach(var l in doc.Layers) { Pixels.Invalidate(l.Pixels!); if(!ReferenceEquals(l.Pixels,fg)) l.Pixels!.Dispose(); }
}
// Pan into the formerly offscreen content; exercise visible masks, affine transforms,
// clipping followers and effect margins, fractional zoom and snapped output offsets.
foreach(var scale in new[]{.125f,.25f,.37f,.5f,1f})
foreach(var variant in new[]{"plain","mask","affine","effect","clipping","blur","offset"})
{
    var doc = new Document(5000,3000);
    using var pixels = Pixels.NewColor(701,503);
    using(var c=new SKCanvas(pixels))
    using(var p=new SKPaint{Color=new SKColor(130,65,180,201)}) { c.DrawRect(3,7,691,487,p); p.Color=SKColors.Gold; c.DrawCircle(0,0,173,p); }
    var layer = Layer.Raster("Visible",pixels,1910,1200); doc.Layers.Add(layer);
    using var mask = Pixels.NewMask(701,503,180);
    if(variant=="mask") layer.Mask=mask;
    if(variant=="affine") layer.Transform=layer.Transform with {Rotation=17,Width=810,Height=420};
    if(variant=="effect") layer.Effects=new LayerEffects{Shadow=new ShadowEffect{Distance=80,Blur=23},Stroke=new StrokeEffect{Size=13}};
    if(variant=="clipping") { var follower=Layer.Raster("Clip",pixels,1850,1160); follower.Clipped=true; follower.Blend=BlendMode.Multiply; doc.Layers.Add(follower); }
    if(variant=="blur") doc.Layers.Add(Layer.ForAdjustment(new Composa.Filters.GaussianBlurAdjustment{Radius=11}));
    foreach(var origin in new[]{new SKPoint(1850.3f,1180.7f),new SKPoint(2700,1180),SKPoint.Empty})
    {
        var view=new RenderView(scale,origin);
        if(variant=="offset") view=view with {OutputOffset=new SKPoint(-origin.X*scale,-origin.Y*scale)};
        using var dst=Pixels.NewColor(901,601);
        DocumentRenderer.Render(doc,dst,dst.Info.Rect,view);
        rows.Add(new{name=$"frame-{variant}-{scale}-{origin.X}-{origin.Y}",hash=Hash(dst)});
        // A full and a partial render must agree in the requested area, using separate cold source caches.
        Pixels.Invalidate(pixels); Pixels.Invalidate(mask);
        using var patch=Pixels.NewLike(dst);
        var area=new SKRectI(23,19,879,581);
        DocumentRenderer.Render(doc,patch,area,view);
        var mismatchedRows = 0;
        for(var y=area.Top;y<area.Bottom;y++)
            if(!dst.GetPixelSpan().Slice(y*dst.RowBytes+area.Left*4,area.Width*4).SequenceEqual(patch.GetPixelSpan().Slice(y*patch.RowBytes+area.Left*4,area.Width*4)))
                mismatchedRows++;
        rows.Add(new{name=$"patch-{variant}-{scale}-{origin.X}-{origin.Y}",hash=Hash(patch),mismatchedRows});
    }
    Pixels.Invalidate(pixels); Pixels.Invalidate(mask);
}
File.WriteAllText(args[0],JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true}));


