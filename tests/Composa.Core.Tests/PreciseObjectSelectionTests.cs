using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using Composa.Selections;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PreciseObjectSelectionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Bright_fine_gaps_must_connect_to_the_exterior(bool open)
    {
        using var image = Pixels.NewColor(160, 110);
        using var matte = SelectionMask.FromRect(160, 110, new(24, 30, 110, 83));
        var pixels = new PixelBuffer(image);
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var background = new PixelValue(.91f + .05f * x / image.Width, .74f, .54f, 1);
                bool inMatte = x is >= 24 and < 110 && y is >= 30 and < 83;
                bool stripe = x < 31 || y is < 34 or >= 78 || (y - 34) % 6 < 2 || !open && x >= 104;
                pixels.Write(x, y, inMatte && stripe ? new(.24f, .29f, .14f, 1) : background);
            }

        FineStrandGaps.Refine(image, matte, default);

        Assert.Equal(open ? 0 : 255, matte.GetPixel(97, 50).Alpha);
        Assert.Equal(255, matte.GetPixel(97, 47).Alpha);
        Assert.Equal(255, matte.GetPixel(28, 50).Alpha);
    }

    [Fact]
    public void Opaque_gaps_between_strands_can_use_local_backdrop_samples_on_a_mixed_background()
    {
        using var image = Pixels.NewColor(200, 200);
        using var mask = Pixels.NewMask(200, 200);
        image.Erase(SKColors.LightSkyBlue);
        using var surface = new SKCanvas(image);
        using var selection = new SKCanvas(mask);
        using var paint = new SKPaint { Color = SKColors.DarkOliveGreen };
        surface.DrawRect(110, 100, 90, 100, paint);
        paint.Color = SKColors.SlateGray;
        surface.DrawRect(0, 90, 110, 110, paint);
        for (int x = 8; x < 95; x += 8) surface.DrawRect(x, 45, 2, 50, paint);
        paint.Color = SKColors.White;
        selection.DrawRect(0, 60, 100, 40, paint);
        selection.DrawRect(0, 90, 110, 110, paint);
        StrandMatting.Refine(image, mask, 24, default);
        Assert.True(mask.GetPixel(44, 74).Alpha < 32);
        Assert.Equal(255, mask.GetPixel(40, 74).Alpha);
        Assert.Equal(255, mask.GetPixel(60, 150).Alpha);
    }

    [Fact]
    public void A_box_inside_a_small_coloured_photo_limits_matting_to_the_panel()
    {
        using var photo = Pixels.NewColor(640, 360);
        photo.Erase(SKColors.DimGray);
        var panel = new SKRectI(110, 85, 310, 245);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint { Color = SKColors.ForestGreen })
        {
            canvas.DrawRect(panel, paint);
            paint.Color = SKColors.Wheat;
            canvas.DrawCircle(210, 165, 40, paint);
        }
        using var panelMask = SelectionMask.FromRect(640, 360, panel);
        var found = PromptSegmentation.PromptedPanel(photo, panelMask, new(147, 109, 279, 221));
        Assert.Equal(new SKRectI(111, 86, 309, 244), found);
        Assert.Null(PromptSegmentation.PromptedPanel(photo, panelMask, panel));
    }

    [Fact]
    public async Task Small_box_on_large_canvas_selects_only_the_prompted_object_at_its_document_position()
    {
        var session = EditorSession.NewCanvas(1600, 420);
        var image = Pixels.NewColor(1600, 420);
        image.Erase(SKColors.White);
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint { Color = SKColors.DarkRed, IsAntialias = true })
        {
            canvas.DrawCircle(1190, 275, 42, paint);
            canvas.DrawCircle(1290, 275, 42, paint);
        }
        session.AddImageLayer("Two objects", image, new(800, 210), fit: false);
        var box = new SKRectI(1145, 228, 1236, 322);
        var crop = PromptSegmentation.SearchArea(session.Document.Bounds, box);
        Assert.NotEqual(session.Document.Bounds, crop);
        Assert.True(crop.Left < box.Left && crop.Right > box.Right);
        await session.SelectLocalObjectAsync(null, box, ObjectSelectionProfile.Normal, SelectionMode.Replace);
        var selection = Assert.IsType<SKBitmap>(session.Selection);
        Assert.Equal(255, selection.GetPixel(1190, 275).Alpha);
        Assert.Equal(0, selection.GetPixel(1290, 275).Alpha);
        var bounds = SelectionMask.Bounds(selection, 128);
        Assert.InRange(bounds.Width, 80, 87);
        Assert.InRange(bounds.Height, 80, 87);
        Assert.True(PromptSegmentation.TouchesCrop(new(0, 30, 80, 55), crop, session.Document.Bounds));
        Assert.False(PromptSegmentation.TouchesCrop(new(10, 30, 80, 55), crop, session.Document.Bounds));
    }

    private static EditorSession Scene()
    {
        var document=new Document(160,120) {Depth=ColorDepth.Sixteen,Profile=RgbProfile.DisplayP3};
        var session=new EditorSession(document);
        using var image=Pixels.NewColor(160,120);image.Erase(SKColors.White);
        using(var draw=new SKCanvas(image))using(var paint=new SKPaint {Color=SKColors.DarkRed,IsAntialias=true})
            draw.DrawOval(new(39.5f,19.5f,120.5f,100.5f),paint);
        session.AddImageLayer("Original",Pixels.ConvertWorking(image,ColorDepth.Sixteen,RgbProfile.DisplayP3),new(80,60),fit:false);
        return session;
    }

    [Theory]
    [InlineData(SelectionMode.Replace)]
    [InlineData(SelectionMode.Add)]
    [InlineData(SelectionMode.Subtract)]
    [InlineData(SelectionMode.Intersect)]
    public async Task Precise_selection_preserves_RGB16_original_masks_modes_and_one_undo_step(SelectionMode mode)
    {
        var session=Scene();var layer=session.ActiveLayer!;
        session.AddMask(layer,hideAll:true);var oldMask=layer.Mask!;var maskBytes=oldMask.Bytes;
        var pixels=layer.Pixels!;var bytes=pixels.Bytes;
        session.SelectRect(new(0,0,85,120));var initial=session.Selection!;var state=session.History.CurrentId;var steps=session.History.Count;
        await session.SelectLocalObjectAsync(null, new(30, 10, 130, 110), ObjectSelectionProfile.Normal, mode);
        var selection=Assert.IsType<SKBitmap>(session.Selection);
        Assert.Equal(SKColorType.Alpha8,selection.ColorType);Assert.Equal(steps+1,session.History.Count);
        Assert.Equal(mode is SelectionMode.Add or SelectionMode.Subtract?255:0,selection.GetPixel(5,5).Alpha);
        Assert.Equal(mode==SelectionMode.Subtract?0:255,selection.GetPixel(65,60).Alpha);
        Assert.Equal(mode is SelectionMode.Replace or SelectionMode.Add?255:0,selection.GetPixel(105,60).Alpha);
        if(mode!=SelectionMode.Subtract)Assert.Contains(selection.Bytes,value=>value is >0 and <255);
        Assert.Same(pixels,layer.Pixels);Assert.Equal(bytes,pixels.Bytes);Assert.Equal(SKColorType.RgbaF32,pixels.ColorType);
        Assert.Equal(RgbProfile.DisplayP3,Pixels.ProfileOf(pixels));Assert.Same(oldMask,layer.Mask);Assert.Equal(maskBytes,oldMask.Bytes);
        session.Undo();Assert.Equal(state,session.History.CurrentId);Assert.Same(initial,session.Selection);
        session.Redo();Assert.Equal(selection.Bytes,session.Selection!.Bytes);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("edit")]
    [InlineData("layer")]
    [InlineData("tab")]
    public async Task Cancelling_or_changing_the_source_between_selection_and_matting_does_not_apply_a_partial_selection(string change)
    {
        var session=Scene();session.AddBlankLayer();var other=session.ActiveLayer!;session.SelectLayer(session.Document.Layers[0].Id);
        session.SelectRect(new(0,0,15,15));var original=session.Selection!;
        using var cancellation = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(90);
        var apply=true;
        var progress=new DirectProgress(message=>
        {
            if(message!="Refining object edges…")return;
            ready.TrySetResult();
            if (!resume.Wait(timeout)) throw new TimeoutException("The test did not resume matting.");
        });
        var pending = session.SelectLocalObjectAsync(null, new(30, 10, 130, 110), ObjectSelectionProfile.Normal,
            SelectionMode.Replace, cancellation.Token, progress: progress, canApply: () => apply);
        try
        {
            var first = await Task.WhenAny(ready.Task, pending).WaitAsync(timeout);
            if (first == pending)
            {
                await pending;
                Assert.Fail("Object selection ended before edge refinement started.");
            }
            if(change=="cancel")cancellation.Cancel();
            else if(change=="edit")session.Fill(SKColors.Blue);
            else if(change=="layer")session.SelectLayer(other.Id);
            else apply=false;
            var state=session.History.CurrentId;resume.Set();
            if(change=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>pending);
            else await pending;
            Assert.Equal(state,session.History.CurrentId);Assert.Same(original,session.Selection);
        }
        finally {resume.Set();}
    }

    private sealed class DirectProgress(Action<string> report):IProgress<string>
    {public void Report(string value)=>report(value);}
}
