using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class MockupSurfaceTests
{
    [Fact]
    public void Linked_faces_share_an_unbroken_edge_and_preserve_texture_alpha()
    {
        var boundary = new MockupQuad(new(10, 35), new(204, 10), new(225, 151), new(1, 144));
        var shape = new MockupSurfaceDetails(MockupSurfaceKind.LinkedPlanes, new(80, 53), new(77, 158), .35f);
        Assert.True(MockupSurfaceMapping.Accepts(boundary, shape));
        var joined = new MockupSurfaceMapping(boundary, shape);
        var expect = shape.First + new SKPoint((shape.Second.X - shape.First.X) * .7f, (shape.Second.Y - shape.First.Y) * .7f);
        Assert.InRange(SKPoint.Distance(expect, joined.Point(.35f, .7f)), 0, .004);
        Assert.InRange(SKPoint.Distance(joined.Point(.34999f, .7f), joined.Point(.35001f, .7f)), 0, .025);
        using var art = Pixels.NewWorkingColor(82, 71, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        art.Erase(new SKColor(129, 41, 225, 157));
        using var result = joined.Render(art, SKRectI.Create(230, 164), interactive: false);
        foreach (var u in new[] { .20f, .34f, .35f, .36f, .79f })
        {
            var p = joined.Point(u,.58f);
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
        var edge = SKPoint.Distance(mapping.Point(.00f,.5f), mapping.Point(.08f,.5f));
        var middle = SKPoint.Distance(mapping.Point(.46f,.5f), mapping.Point(.54f,.5f));
        Assert.InRange(edge / middle, .10, .32);
        Assert.InRange(SKPoint.Distance(cylinder.First, mapping.Point(.5f, 0)), 0, .0005);
        Assert.InRange(SKPoint.Distance(cylinder.Second, mapping.Point(.5f, 1)), 0, .0005);
        var fabric = MockupSurfaceDetails.Create(MockupSurfaceKind.Fabric, quad)!;
        var center = new SKPoint(179, 106);
        fabric = fabric with { Fabric = fabric.Fabric! with { Center = center } };
        var cloth = new MockupSurfaceMapping(quad, fabric);
        Assert.True(cloth.Valid);
        Assert.InRange(SKPoint.Distance(center, cloth.Point(.5f,.5f)), 0, .0005);
        Assert.False(MockupSurfaceMapping.Accepts(quad, fabric with { Fabric = fabric.Fabric! with { Center = new(303, 18) } }));
    }
}
