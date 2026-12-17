using Composa.Editing;
using Composa.IO;
using Composa.Model;
using SkiaSharp;
using Xunit;

namespace Composa.Core.Tests;

public class ShapeOperationTests
{
    private static readonly ShapeStyle Red = new(ShapeKind.Rectangle, (uint)SKColors.Red, 0);

    private static Document Reload(EditorSession session)
    {
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        return ProjectFile.Read(stream);
    }

    [Theory]
    [InlineData(ShapeOperation.Union, true, true, true)]
    [InlineData(ShapeOperation.Difference, true, false, false)]
    [InlineData(ShapeOperation.Intersect, false, true, false)]
    [InlineData(ShapeOperation.Exclude, true, false, true)]
    public void Editable_boolean_results_use_layer_order_and_one_history_step(
        ShapeOperation operation, bool left, bool middle, bool right)
    {
        var editor = EditorSession.NewCanvas(120, 80, SKColors.White);
        var lower = editor.AddShape(Red, new SKRect(10, 10, 70, 70))!;
        var cutter = editor.AddShape(Red with { Fill = (uint)SKColors.Blue }, new SKRect(40, 10, 100, 70))!;
        editor.SelectLayer(lower.Id, extend: true);
        var state = editor.History.CurrentId;
        Assert.True(editor.CombineShapes(operation));
        Assert.Equal(ShapeKind.Path, editor.ActiveLayer!.Shape!.Kind);
        Assert.Null(editor.Document.Find(cutter.Id));
        Assert.Equal(left, editor.SampleColor(25, 30) == SKColors.Red);
        Assert.Equal(middle, editor.SampleColor(55, 30) == SKColors.Red);
        Assert.Equal(right, editor.SampleColor(85, 30) == SKColors.Red);
        var path = editor.ActiveLayer.Shape.Path;
        Assert.True(path!.IsFullyClosed);
        if (operation == ShapeOperation.Intersect)
            Assert.NotEqual((path.Nodes[0].X, path.Nodes[0].Y), (path.Nodes[^1].X, path.Nodes[^1].Y));
        Assert.Equal(path, Reload(editor).Find(lower.Id)!.Shape!.Path);
        editor.Undo();
        Assert.Equal(state, editor.History.CurrentId);
        Assert.Equal(2, editor.SelectedRoots().Count);
        editor.Redo();
        Assert.Equal(path, editor.ActiveLayer!.Shape!.Path);
    }

    [Fact]
    public void Subtract_as_a_mask_preserves_both_sources_and_can_be_disabled_or_removed()
    {
        var editor = EditorSession.NewCanvas(120, 80, SKColors.White);
        var lower = editor.AddShape(Red, new SKRect(10, 10, 110, 70))!;
        var cutter = editor.AddShape(Red with { Kind = ShapeKind.Ellipse }, new SKRect(40, 20, 80, 60))!;
        var source = lower.Pixels;
        editor.SelectLayer(lower.Id, extend: true);
        var state = editor.History.CurrentId;
        Assert.True(editor.CombineShapes(ShapeOperation.Difference, asMask: true));
        Assert.False(cutter.Visible);
        Assert.Equal(ShapeKind.Rectangle, lower.Shape!.Kind);
        Assert.Same(source, lower.Pixels);
        Assert.Equal(SKColors.White, editor.SampleColor(60, 40));
        Assert.Equal(SKColors.Red, editor.SampleColor(30, 40));
        var loaded = Reload(editor);
        Assert.Equal(lower.VectorMask, loaded.Find(lower.Id)!.VectorMask);
        Assert.False(loaded.Find(cutter.Id)!.Visible);
        editor.Undo();
        Assert.Equal(state, editor.History.CurrentId);
        Assert.True(editor.Document.Find(cutter.Id)!.Visible);
        editor.Redo();
        lower = editor.ActiveLayer!;
        editor.SetVectorMaskEnabled(lower, false);
        Assert.Equal(SKColors.Red, editor.SampleColor(60, 40));
        editor.SetVectorMaskEnabled(lower, true);
        Assert.Equal(SKColors.White, editor.SampleColor(60, 40));
        editor.RemoveVectorMask(lower);
        Assert.Null(lower.VectorMask);
        Assert.Equal(SKColors.Red, editor.SampleColor(60, 40));
    }

    [Fact]
    public void Masking_a_raster_uses_the_upper_primitive_and_preserves_transformed_cubics()
    {
        var editor = EditorSession.NewCanvas(120, 80, SKColors.White);
        var original = editor.ActiveLayer!;
        var shape = editor.AddShape(Red with { Kind = ShapeKind.Ellipse }, new SKRect(30, 30, 90, 50))!;
        shape.Transform = shape.Transform with { Rotation = 90 };
        editor.SelectLayer(original.Id, extend: true);
        Assert.False(editor.CanCombineShapes(false));
        Assert.True(editor.CombineShapes(ShapeOperation.Intersect, asMask: true));
        Assert.Contains(original.VectorMask!.Nodes, n => n.InX != n.X || n.InY != n.Y);
        Assert.Equal(SKColors.White, editor.SampleColor(60, 20));
        // The eyedropper returns the foreground over transparent pixels. Inspect the actual alpha.
        Assert.Equal(0, editor.Composite().GetPixel(40, 40).Alpha);
    }

    [Fact]
    public void Further_operations_edit_the_existing_mask_without_baking_the_image()
    {
        var editor = EditorSession.NewCanvas(120, 80, SKColors.White);
        var original = editor.ActiveLayer!;
        var source = original.Pixels;
        editor.AddShape(Red, new SKRect(10, 10, 50, 60));
        editor.SelectLayer(original.Id, extend: true);
        Assert.True(editor.CombineShapes(ShapeOperation.Intersect, asMask: true));
        editor.AddShape(Red, new SKRect(40, 10, 100, 60));
        editor.SelectLayer(original.Id, extend: true);
        Assert.True(editor.CombineShapes(ShapeOperation.Union, asMask: true));
        Assert.Equal(255, editor.Composite().GetPixel(75, 25).Alpha);
        editor.AddShape(Red, new SKRect(30, 15, 80, 55));
        editor.SelectLayer(original.Id, extend: true);
        Assert.True(editor.CombineShapes(ShapeOperation.Exclude, asMask: true));
        Assert.Equal(0, editor.Composite().GetPixel(75, 25).Alpha);
        Assert.Equal(255, editor.Composite().GetPixel(25, 25).Alpha);
        Assert.Same(source, original.Pixels);
    }

    [Fact]
    public void Empty_intersections_and_locked_operands_leave_the_selection_unchanged()
    {
        var editor = EditorSession.NewCanvas(120, 80);
        var lower = editor.AddShape(Red, new SKRect(10, 10, 40, 60))!;
        var upper = editor.AddShape(Red, new SKRect(50, 10, 90, 50))!;
        editor.SelectLayer(lower.Id, extend: true);
        var state = editor.History.CurrentId;
        Assert.False(editor.CombineShapes(ShapeOperation.Intersect));
        Assert.Equal(state, editor.History.CurrentId);
        editor.SetLayerLocks(upper, LayerLocks.All);
        Assert.False(editor.CombineShapes(ShapeOperation.Union));
        Assert.False(editor.CombineShapes(ShapeOperation.Difference, asMask: true));
        Assert.Equal(2, editor.SelectedRoots().Count);
    }

    [Theory]
    [InlineData(StrokePosition.Inside, 23, 18)]
    [InlineData(StrokePosition.Center, 21, 16)]
    [InlineData(StrokePosition.Outside, 17, 14)]
    public void Stroke_position_preserves_the_outline_and_disabled_ink(StrokePosition position, int inkX, int outsideX)
    {
        var editor = EditorSession.NewCanvas(100, 100, SKColors.White);
        var layer = editor.AddShape(Red with { Kind = ShapeKind.RoundedRectangle, CornerRadius = 8 },
            new SKRect(20, 20, 80, 80))!;
        editor.ChangeShapeStyle(layer, layer.Shape! with
        {
            Stroke = (uint)SKColors.Blue, StrokeWidth = 5, StrokeOptions = new() { Position = position }
        });
        Assert.Equal(ShapeKind.RoundedRectangle, layer.Shape!.Kind);
        Assert.Equal(SKColors.Blue, editor.SampleColor(inkX, 50));
        Assert.Equal(SKColors.White, editor.SampleColor(outsideX, 50));
        Assert.Equal(SKColors.Red, editor.SampleColor(28, 50));
        Assert.Equal(position, Reload(editor).Find(layer.Id)!.Shape!.StrokeOptions!.Position);
        editor.ChangeShapeStyle(layer, layer.Shape with { StrokeEnabled = false });
        Assert.Equal(SKColors.White, editor.SampleColor(19, 50));
        Assert.Equal(SKColors.Red, editor.SampleColor(20, 50));
    }
}
