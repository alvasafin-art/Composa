using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class MockupSurfaceTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Artwork_padding_and_masks_do_not_change_placement_or_fill_a_hole(bool smartObject, bool useMask)
    {
        const int side = 384;
        var depth = Enumerable.Repeat(1f, side * side).ToArray();
        var map = new MoGeMap(side, side, side, depth, new float[depth.Length * 3]);
        using var photo = Pixels.NewColor(side, side);
        photo.Erase(SKColors.White);
        using var artwork = Pixels.NewColor(100, 80);
        artwork.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(artwork))
        using (var clear = new SKPaint { BlendMode = SKBlendMode.Clear })
            canvas.DrawRect(30, 20, 40, 40, clear);

        using var padded = Pixels.NewColor(300, 140);
        using var mask = Pixels.NewMask(300, 140);
        if (useMask) padded.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(useMask ? mask : padded))
            canvas.DrawBitmap(artwork, 35, 21);

        var document = new Document(side, side);
        var receiver = Layer.Raster("Photo", photo);
        document.InsertAboveActive(receiver);
        var reference = Layer.Raster("Trimmed artwork", artwork);
        document.InsertAboveActive(reference);
        var print = Layer.Raster("Padded artwork", padded, 24, 12);
        if (useMask)
        {
            print.Mask = mask;
            print.MaskLinked = false;
            print.PlaceMask(print.Matrix);
        }
        document.InsertAboveActive(print);
        var session = new EditorSession(document);
        if (smartObject) print = session.ConvertToSmartObject();

        var expected = new SmartMockupDraft(session, receiver, reference);
        var draft = new SmartMockupDraft(session, receiver, print);
        Assert.Equal(expected.Current.Artwork, draft.Current.Artwork);
        var flat = draft.Preview(false).ActiveLayer!.Pixels!;
        Assert.Equal(artwork.Pixels, flat.Pixels);
        Assert.Equal(300, draft.Current.Content!.Width);
        Assert.Equal(140, draft.Current.Content.Height);

        var anchor = new SKPoint(190, 190);
        var expectedFit = Assert.IsType<SmartMockupDraft.State>(expected.ProposeSurfaceStamp(expected.Current, map, photo, SKMatrix.Identity, anchor));
        var fit = Assert.IsType<SmartMockupDraft.State>(draft.ProposeSurfaceStamp(draft.Current, map, photo, SKMatrix.Identity, anchor));
        Assert.Equal(expectedFit.Artwork, fit.Artwork);
        var projected = draft.Preview(fit, false).ActiveLayer!;
        Assert.Equal(expected.Preview(expectedFit, false).ActiveLayer!.Pixels!.Pixels, projected.Pixels!.Pixels);
        Assert.Equal(0, projected.Pixels.GetPixel((int)(anchor.X - projected.Transform.X), (int)(anchor.Y - projected.Transform.Y)).Alpha);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Artwork_mapping_survives_save_reopen_and_editing_the_source(bool useVisibleArtwork)
    {
        var session = EditorSession.NewCanvas(384, 384, SKColors.White);
        var receiver = session.ActiveLayer!;
        using var padded = Pixels.NewColor(160, 120);
        using (var canvas = new SKCanvas(padded))
        using (var ink = new SKPaint { Color = SKColors.Red })
            canvas.DrawRect(15, 25, 60, 40, ink);
        var artwork = session.AddImageLayer("Artwork", padded, fit: false);
        var draft = new SmartMockupDraft(session, receiver, artwork);
        draft.Restore(draft.Current with { UseVisibleArtwork = useVisibleArtwork });
        session.ApplySmartMockup(draft);

        using var file = new MemoryStream();
        ProjectFile.Write(session.Document, file);
        file.Position = 0;
        var loaded = new EditorSession(ProjectFile.Read(file));
        var mockup = loaded.Document.Find(artwork.Id)!;
        var reopened = new SmartMockupDraft(loaded, loaded.Document.Find(receiver.Id)!, mockup);
        Assert.Equal(useVisibleArtwork, reopened.Current.UseVisibleArtwork);
        foreach (var (expected, actual) in draft.Current.Artwork.Corners.Zip(reopened.Current.Artwork.Corners))
            Assert.InRange(SKPoint.Distance(expected, actual), 0, .001f);
        Assert.Equal(useVisibleArtwork ? 60 : 160, reopened.Preview(false).ActiveLayer!.Pixels!.Width);

        using var replacement = Pixels.NewColor(210, 200);
        using (var canvas = new SKCanvas(replacement))
        using (var ink = new SKPaint { Color = SKColors.Red })
            canvas.DrawRect(115, 125, 60, 40, ink);
        var contents = new Document(210, 200);
        contents.InsertAboveActive(Layer.Raster("Edited artwork", replacement));
        var bounds = mockup.Bounds;
        loaded.UpdateSmartObject(mockup.SmartObject!, contents);
        Assert.Equal(useVisibleArtwork ? 60 : 210, mockup.Pixels!.Width);
        Assert.Equal(useVisibleArtwork ? 40 : 200, mockup.Pixels.Height);
        Assert.Equal(bounds, mockup.Bounds);
        Assert.Equal(210, mockup.SmartObject!.Width);
    }

    [Fact]
    public void Initial_position_uses_masked_photo_bounds()
    {
        using var photo = Pixels.NewColor(300, 200);
        photo.Erase(SKColors.White);
        using var mask = Pixels.NewMask(300, 200);
        using (var canvas = new SKCanvas(mask))
        using (var paint = new SKPaint { Color = SKColors.White })
            canvas.DrawRect(15, 30, 110, 80, paint);
        var document = new Document(384, 384);
        var receiver = Layer.Raster("Photo", photo, 12, 9);
        receiver.Mask = mask;
        document.InsertAboveActive(receiver);
        var draft = new SmartMockupDraft(new EditorSession(document), receiver);
        Assert.Equal(82, draft.Current.Artwork.Bounds.MidX, 3);
        Assert.Equal(79, draft.Current.Artwork.Bounds.MidY, 3);
    }

    [Fact]
    public void Drag_uses_a_smaller_stamp_raster_and_keeps_the_original_photo()
    {
        const int side = 384;
        var depth = Enumerable.Repeat(1f, side*side).ToArray();
        var map = new MoGeMap(side, side, side, depth, new float[depth.Length*3]);
        using var photo = Pixels.NewColor(side, side);
        using var ink = Pixels.NewColor(100, 100);
        ink.Erase(SKColors.Red);
        var document = new Document(side, side);
        var receiver = Layer.Raster("Background", photo);
        document.InsertAboveActive(receiver);
        var artwork = new Document(100,100);
        artwork.InsertAboveActive(Layer.Raster("Print", ink));
        var session = new EditorSession(document);
        var draft = new SmartMockupDraft(session,receiver);
        draft.ReplaceContent(artwork);
        var start = draft.Current;
        Assert.True(draft.ApplyPhotoSurface(start, SmartMockupDraft.FitStamp(start,map,photo,SKMatrix.Identity,new(190,190))!));
        Assert.True(draft.SetPhotoSizeAndAngle(4,0,true));
        start = draft.Current;
        draft.Slide(start, new(190,190), new(197,192), interactive:true);
        var provisional = draft.Current;
        var quick = draft.Preview(provisional,false,true);
        var exact = draft.RefinePlacement(provisional);
        var final = draft.Preview(exact,false);
        Assert.True(provisional.Shape!.Photo!.Stamp!.IsPreview);
        Assert.False(exact.Shape!.Photo!.Stamp!.IsPreview);
        Assert.Equal(provisional.Shape.Photo.Anchor, exact.Shape.Photo.Anchor);
        Assert.Same(photo,quick.Find(receiver.Id)!.Pixels);
        Assert.Same(photo,final.Find(receiver.Id)!.Pixels);
        Assert.True(quick.ActiveLayer!.Pixels!.Width < final.ActiveLayer!.Pixels!.Width);
        Assert.Equal(provisional.Shape.Photo.Stamp.Frame,exact.Shape.Photo.Stamp.Frame);
        session.ApplySmartMockup(draft);
        Assert.False(document.ActiveLayer!.SmartMockup!.Shape!.Photo!.Stamp!.IsPreview);
        Assert.Equal(final.ActiveLayer.Pixels.Width,document.ActiveLayer.Pixels!.Width);
    }

    [Fact]
    public void Matte_print_keeps_black_ink_and_limits_diffuse_white_under_strong_light()
    {
        using var photo = Pixels.NewColor(128,64);
        photo.Erase(SKColors.White);
        using var ink = Pixels.NewColor(128,64);
        ink.Erase(new SKColor(160,110,75,200));
        using (var canvas = new SKCanvas(ink))
        using (var black = new SKPaint { Color = SKColors.Black })
            canvas.DrawRect(SKRect.Create(0,0,128,16),black);
        var lightMap = MockupLightMap.Create(4,1,[.1f,.3f,1f,3f]);
        var light = new MockupIllumination(photo,lightMap);
        using var result = light.Apply(ink,SKMatrix.CreateScale(128,64),SKMatrix.Identity,1,1);
        Assert.Equal(SKColors.Black,result.GetPixel(125,8));
        var shade = result.GetPixel(2,40);
        var bright = result.GetPixel(125,40);
        Assert.Equal(ink.GetPixel(125,40),bright);
        Assert.True(shade.Red < bright.Red && shade.Green < bright.Green && shade.Blue < bright.Blue);
        Assert.Equal(bright.Alpha,shade.Alpha);
    }

    [Fact]
    public void Surface_stamp_rotates_on_the_photo_and_stops_at_a_gap_in_its_depth()
    {
        const int size = 128;
        var depth = Enumerable.Repeat(1f, size * size).ToArray();
        var normals = new float[3 * depth.Length];
        for (var i = 0; i < depth.Length; i++)
        {
            normals[3 * i + 2] = -1;
            if (i % size is >= 72 and <= 76) depth[i] = 0;
        }
        var map = new MoGeMap(size, size, 150, depth, normals);
        var stamp = new SurfaceStamp(new(.5f, .5f), .5f, 2, MockupQuad.FromRect(new(32, 48, 96, 80)));
        var projection = StampProjection.Fit(StampGeometry.For(map), stamp, 90)!;
        var uv = projection.UV(new(.5f, .625f), out var coverage);
        Assert.InRange(uv.X, .748f, .752f);
        Assert.InRange(uv.Y, .498f, .502f);
        Assert.Equal(1f, coverage);
        projection.UV(new(.45f, .5f), out coverage);
        Assert.Equal(1f, coverage);
        projection.UV(new(.7f, .5f), out coverage);
        Assert.Equal(0f, coverage);
    }

    [Theory]
    [InlineData(0, 1.9f)]
    [InlineData(.63f, 1.4f)]
    [InlineData(1.4f, -.9f)]
    public void Folded_sheet_preserves_material_lengths_across_the_hinge(float orientation, float slope)
    {
        const int side = 161;
        const float focal = 1.25f, span = .72f;
        var across = new System.Numerics.Vector2(MathF.Cos(orientation), MathF.Sin(orientation));
        var along = new System.Numerics.Vector2(-across.Y, across.X);
        var depth = new float[side * side];
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                var ray = new System.Numerics.Vector2(x - side / 2, y - side / 2) / (focal * side);
                float t = System.Numerics.Vector2.Dot(ray, across);
                depth[y * side + x] = 1 / (1 - slope * Math.Max(0, t));
            }
        var map = new MoGeMap(side, side, focal * side, depth, new float[depth.Length * 3]);
        var stamp = new SurfaceStamp(new(.5f, .5f), span, 1, MockupQuad.FromRect(new(20, 20, 140, 140)));
        var projection = StampProjection.Fit(StampGeometry.For(map), stamp, 0)!;
        System.Numerics.Vector2 Material(float s, float t)
        {
            float transverse = t > 0 ? t / MathF.Sqrt(1 + slope * slope) : t;
            float z = 1 + slope * Math.Max(0, transverse);
            var screen = new System.Numerics.Vector2(.5f) + (s * along + transverse * across) * (focal / z);
            var uv = projection.UV(screen, out float alpha);
            Assert.InRange(alpha, .999f, 1f);
            return uv * (span / focal);
        }
        for (int row = -4; row <= 4; row++)
            for (int col = -4; col <= 4; col++)
            {
                float x = col * .045f, y = row * .045f;
                var p = Material(x, y);
                var u = Material(x + .045f, y) - p;
                var v = Material(x, y + .045f) - p;
                Assert.InRange(u.Length(), .043f, .047f);
                Assert.InRange(v.Length(), .043f, .047f);
                Assert.InRange(Math.Abs(System.Numerics.Vector2.Dot(u, v)), 0, .0001f);
            }
    }

    [Fact]
    public void Cylinder_foreshortens_equal_material_steps_and_keeps_the_opaque_interior_filled()
    {
        const int side = 257;
        const float focal = 1.3f, radius = .38f, axisDepth = 1.38f, span = .74f;
        var depth = new float[side * side];
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                float ray = (x - side / 2) / (focal * side);
                float discriminant = radius * radius - ray * ray * (axisDepth * axisDepth - radius * radius);
                if (discriminant > 0) depth[y * side + x] = (axisDepth - MathF.Sqrt(discriminant)) / (1 + ray * ray);
            }
        // A narrow diagonal dropout on an otherwise unbroken sheet.
        for (int k = -8; k <= 8; k++)
            depth[(side / 2 + k) * side + side / 2 + 12 + k] = 0;
        var map = new MoGeMap(side, side, focal * side, depth, new float[3 * depth.Length]);
        var rect = SKRect.Create((1 - span) * side / 2, (1 - span) * side / 2, span * side, span * side);
        var stamp = new SurfaceStamp(new(.5f, .5f), span, 1, MockupQuad.FromRect(rect));
        var projection = StampProjection.Fit(StampGeometry.For(map), stamp, 0)!;
        float Screen(float angle) => .5f + focal * radius * MathF.Sin(angle) / (axisDepth - radius * MathF.Cos(angle));
        // Project equal arcs into camera pixels and read the material coordinates back.
        Assert.True(Screen(.55f) - Screen(.45f) < Screen(.1f) - Screen(0));
        for (int i = -6; i <= 6; i++)
        {
            float angle = i * .1f;
            var uv = projection.UV(new(Screen(angle), .5f), out float alpha);
            Assert.InRange(Math.Abs(uv.X - (.5f + radius * angle * focal / span)), 0, .004f);
            Assert.InRange(alpha, .999f, 1);
        }
        using var ink = Pixels.NewColor(64, 64);
        ink.Erase(SKColors.White);
        using var render = SurfaceStampRenderer.Render(ink, SKRectI.Create(side, side), false, stamp, 0, map);
        for (int y = side / 2 - 26; y <= side / 2 + 26; y++)
            for (int x = (int)Math.Ceiling(Screen(-.5f) * side); x < Screen(.5f) * side; x++)
                Assert.Equal(255, render.Bitmap.GetPixel(x - render.Bounds.Left, y - render.Bounds.Top).Alpha);
    }

    [Fact]
    public void Smooth_doubly_curved_patch_has_no_kink_at_the_anchor_axes()
    {
        const int side = 129;
        const float focal = 1.2f;
        var depth = new float[side * side];
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                float u = (x - side / 2) / (side * focal), v = (y - side / 2) / (side * focal);
                depth[y * side + x] = 1 + .09f * MathF.Sin(8 * u + 5 * v) * MathF.Cos(5 * u - 7 * v);
            }
        var stamp = new SurfaceStamp(new(.5f, .5f), .67f, 1, MockupQuad.FromRect(new(18, 18, 111, 111)));
        var map = new MoGeMap(side, side, focal * side, depth, new float[3 * depth.Length]);
        var projected = StampProjection.Fit(StampGeometry.For(map), stamp, 0)!;
        foreach (float offset in new[] { -.18f, -.09f, .09f, .18f })
            foreach (bool vertical in new[] { true, false })
            {
                System.Numerics.Vector2 Read(int step)
                {
                    float pos = .5f + step / (float)side;
                    var p = vertical ? new System.Numerics.Vector2(.5f + offset, pos) : new(pos, .5f + offset);
                    var uv = projected.UV(p, out float alpha);
                    Assert.InRange(alpha, .999f, 1);
                    return uv;
                }
                var before = Read(0) - Read(-1);
                var after = Read(1) - Read(0);
                Assert.InRange((after - before).Length() / before.Length(), 0, .07f);
            }
    }

    [Theory]
    [InlineData(MockupSurfaceKind.Fabric)]
    [InlineData(MockupSurfaceKind.Cylinder)]
    [InlineData(MockupSurfaceKind.LinkedPlanes)]
    public void Oblique_silhouette_has_subpixel_coverage_without_interior_cracks(MockupSurfaceKind kind)
    {
        var quad = new MockupQuad(new(8.2f, 18.3f), new(613.2f, 56.4f),
            new(605.2f, 233.1f), new(3.3f, 207.6f));
        var shape = MockupSurfaceDetails.Create(kind, quad)!;
        if (shape.Fabric is { } cloth)
            shape = shape with { Fabric = cloth with { Center = cloth.Center + new SKPoint(9, -28) } };
        using var art = Pixels.NewColor(50, 40);
        art.Erase(SKColors.White);
        var surface = new MockupSurfaceMapping(quad, shape);
        using var drawn = surface.Render(art, SKRectI.Create(630, 250), false);
        int fractional = 0;
        for (var x = 15; x < 600; x++)
        {
            var localX = x - drawn.Bounds.Left;
            Assert.Equal(255, drawn.Bitmap.GetPixel(localX, 125 - drawn.Bounds.Top).Alpha);
            for (var y = 0; y < 110 - drawn.Bounds.Top; y++)
                if (drawn.Bitmap.GetPixel(localX, y).Alpha is > 0 and < 255) fractional++;
        }
        output.WriteLine($"{kind}: {fractional} partially covered pixels along the upper edge.");
        Assert.True(fractional > 350, $"Only {fractional} partially covered pixels along the upper edge.");
    }

    [Fact]
    public void Narrow_print_lines_preserve_average_linear_intensity_when_reduced()
    {
        var quad = new MockupQuad(new(4, 4), new(20, 4), new(20, 12), new(4, 12));
        var flat = new MockupSurfaceDetails(MockupSurfaceKind.LinkedPlanes, new(12, 4), new(12, 12));
        using var art = Pixels.NewColor(128, 64);
        art.Erase(SKColors.Black);
        using (var canvas = new SKCanvas(art))
        using (var white = new SKPaint { Color = SKColors.White })
            for (var x = 0; x < art.Width; x += 8) canvas.DrawRect(x, 0, 4, art.Height, white);
        using var result = new MockupSurfaceMapping(quad, flat).Render(art, SKRectI.Create(24, 16), false);
        // Equal areas of opaque black and white encode to approximately 188 sRGB.
        var pixel = result.Bitmap.GetPixel(10 - result.Bounds.Left, 8 - result.Bounds.Top);
        Assert.InRange((int)pixel.Red, 183, 191);
        Assert.Equal(255, pixel.Alpha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cylinder_follows_a_perspective_camera_through_both_rim_controls(bool vertical)
    {
        const float halfArc = 72 * MathF.PI / 180;
        SKPoint Project(float u, float v)
        {
            var (across, along) = vertical ? (v, u) : (u, v);
            var theta = (2 * across - 1) * halfArc;
            var depth = 1 - .0526f * MathF.Cos(theta);
            var x = 204 + 144 * MathF.Sin(theta) / depth;
            var y = -180 + (342 + 228 * along) / depth;
            return vertical ? new(y, x) : new(x, y);
        }
        var quad = new MockupQuad(Project(0, 0), Project(1, 0), Project(1, 1), Project(0, 1));
        var shape = new MockupSurfaceDetails(MockupSurfaceKind.Cylinder,
            vertical ? Project(0, .5f) : Project(.5f, 0),
            vertical ? Project(1, .5f) : Project(.5f, 1), Arc: 144)
        {
            CylinderBendsVertically = vertical
        };
        var mapping = new MockupSurfaceMapping(quad, shape);
        Assert.True(mapping.Valid);
        for (var row = 0; row <= 4; row++)
            for (var col = 0; col <= 20; col++)
            {
                var u = col / 20f;
                var v = row / 4f;
                Assert.InRange(SKPoint.Distance(mapping.Point(u, v), Project(u, v)), 0, .004f);
            }
    }

    [Fact]
    public void Folded_planes_preserve_the_projective_spacing_of_printed_rows()
    {
        SKPoint Project(float u, float v)
        {
            var depth = 2.4f + MathF.Abs(u - .5f) * .7f + .42f * v;
            return new(200 + (u - .5f) * 400 / depth, 90 + (v - .5f) * 320 / depth);
        }
        var quad = new MockupQuad(Project(0, 0), Project(1, 0), Project(1, 1), Project(0, 1));
        var shape = new MockupSurfaceDetails(MockupSurfaceKind.LinkedPlanes, Project(.5f, 0), Project(.5f, 1));
        var mapping = new MockupSurfaceMapping(quad, shape);
        Assert.True(mapping.Valid);
        foreach (var u in new[] { .15f, .499f, .5f, .501f, .82f })
            foreach (var v in new[] { .25f, .5f, .75f })
                Assert.InRange(SKPoint.Distance(mapping.Point(u, v), Project(u, v)), 0, .004f);
    }

    [Fact]
    public void Surface_texture_adds_narrow_detail_independently_of_shading_and_preserves_alpha()
    {
        using var photo = Pixels.NewColor(768, 48);
        photo.Erase(new SKColor(185, 185, 185));
        using (var canvas = new SKCanvas(photo))
        using (var pen = new SKPaint { Color = new SKColor(65, 65, 65) })
            canvas.DrawRect(SKRect.Create(350, 0, 7, 48), pen);
        using var ink = Pixels.NewColor(photo.Width, photo.Height);
        ink.Erase(new SKColor(130, 100, 80, 180));
        var placement = SKMatrix.CreateScale(photo.Width, photo.Height);
        var transfer = new MockupIllumination(photo);
        using var broad = transfer.Apply(ink, placement, SKMatrix.Identity, 1);
        using var cloth = transfer.Apply(ink, placement, SKMatrix.Identity, 0, 1);
        var fold = cloth.GetPixel(353, 20);
        Assert.Equal(180, fold.Alpha);
        Assert.True(fold.Red + 12 < broad.GetPixel(353, 20).Red);
        Assert.InRange(Math.Abs(cloth.GetPixel(310, 20).Red - broad.GetPixel(310, 20).Red), 0, 2);
        using var combined = transfer.Apply(ink, placement, SKMatrix.Identity, 1, 1);
        Assert.Equal(180, combined.GetPixel(353, 20).Alpha);
        Assert.InRange(combined.GetPixel(353, 20).Red, 0, fold.Red);
    }

    [Fact]
    public void Smart_mockup_project_retains_light_map_and_independent_masking_controls()
    {
        var session = EditorSession.NewCanvas(96, 72, SKColors.SlateGray);
        var receiver = session.ActiveLayer!;
        var draft = new SmartMockupDraft(session, receiver);
        draft.ReplaceContent(EditorSession.NewCanvas(12, 8, SKColors.Gold).Document);
        draft.SetLighting(.4);
        draft.SetSurfaceTexture(.7);
        draft.SetMasking(new(true, .6f, .3f, .5f));
        session.ApplySmartMockup(draft);
        var layer = session.ActiveLayer!;
        var map = MockupLightMap.Create(2, 2, [.2f, .8f, .5f, .1f]);
        layer.SmartMockup = layer.SmartMockup! with { LightMap = map };
        using var file = new MemoryStream();
        ProjectFile.Write(session.Document, file);
        file.Position = 0;
        var opened = new EditorSession(ProjectFile.Read(file));
        var restored = opened.ActiveLayer!.SmartMockup!;
        Assert.Equal(.4, restored.Lighting);
        Assert.Equal(.7, restored.SurfaceTexture);
        Assert.Equal(new MockupMasking(true, .6f, .3f, .5f), restored.Masking);
        Assert.Equal(map.Samples, restored.LightMap?.Samples);
        var reopenedDraft = new SmartMockupDraft(opened, opened.Document.Find(receiver.Id)!, opened.ActiveLayer);
        Assert.Equal(restored.LightMap, reopenedDraft.Current.LightMap);
    }

    [Fact]
    public void Linked_faces_share_an_unbroken_edge_and_preserve_texture_alpha()
    {
        var boundary = new MockupQuad(new(10, 35), new(204, 10), new(225, 151), new(1, 144));
        var shape = new MockupSurfaceDetails(MockupSurfaceKind.LinkedPlanes, new(80, 53), new(77, 158), .35f);
        Assert.True(MockupSurfaceMapping.Accepts(boundary, shape));
        var joined = new MockupSurfaceMapping(boundary, shape);
        var seam = joined.Point(.35f, .7f);
        var axis = shape.Second - shape.First;
        Assert.InRange(Math.Abs((seam.X - shape.First.X) * axis.Y - (seam.Y - shape.First.Y) * axis.X) / axis.Length, 0, .004);
        Assert.InRange(SKPoint.Distance(joined.Point(.34999f, .7f), joined.Point(.35001f, .7f)), 0, .025);
        using var art = Pixels.NewWorkingColor(82, 71, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        art.Erase(new SKColor(129, 41, 225, 157));
        using var result = joined.Render(art, SKRectI.Create(230, 164), interactive: false);
        foreach (var u in new[] { .20f, .34f, .35f, .36f, .79f })
        {
            var p = joined.Point(u, .58f);
            Assert.Equal(157, result.Bitmap.GetPixel((int)p.X - result.Bounds.Left, (int)p.Y - result.Bounds.Top).Alpha);
        }
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(result.Bitmap));
        Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(result.Bitmap));
    }

    [Fact]
    public void Cylinder_foreshortens_the_edges_and_fabric_hits_its_support_without_a_foldover()
    {
        var quad = MockupQuad.FromRect(new SKRect(30, 40, 290, 235));
        var cylinder = MockupSurfaceDetails.Create(MockupSurfaceKind.Cylinder, quad)! with { Arc = 165 };
        Assert.True(MockupSurfaceMapping.Accepts(quad, cylinder));
        var mapping = new MockupSurfaceMapping(quad, cylinder);
        var edge = SKPoint.Distance(mapping.Point(.00f, .5f), mapping.Point(.08f, .5f));
        var middle = SKPoint.Distance(mapping.Point(.46f, .5f), mapping.Point(.54f, .5f));
        Assert.InRange(edge / middle, .10, .32);
        Assert.InRange(SKPoint.Distance(cylinder.First, mapping.Point(.5f, 0)), 0, .0005);
        Assert.InRange(SKPoint.Distance(cylinder.Second, mapping.Point(.5f, 1)), 0, .0005);
        var fabric = MockupSurfaceDetails.Create(MockupSurfaceKind.Fabric, quad)!;
        var center = new SKPoint(179, 106);
        fabric = fabric with { Fabric = fabric.Fabric! with { Center = center } };
        var cloth = new MockupSurfaceMapping(quad, fabric);
        Assert.True(cloth.Valid);
        Assert.InRange(SKPoint.Distance(center, cloth.Point(.5f, .5f)), 0, .0005);
        Assert.False(MockupSurfaceMapping.Accepts(quad, fabric with { Fabric = fabric.Fabric! with { Center = new(303, 18) } }));
    }
}
