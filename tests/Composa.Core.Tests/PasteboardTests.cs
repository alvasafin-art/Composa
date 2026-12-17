using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PasteboardTests
{
    private static EditorSession Pages()
    {
        var s = EditorSession.NewCanvas(200, 180, SKColors.White);
        s.ConvertToArtboards("One", -100, 20);
        s.AddArtboard("Two", SKRectI.Create(240, 20, 200, 180));
        s.SelectArtboard(s.Artboards[0].Id);
        return s;
    }

    [Fact]
    public void Moving_off_a_page_keeps_world_coordinates_and_returns_to_another_board_in_one_undo()
    {
        var s = Pages();
        var first = s.Artboards[0].Id;
        var second = s.Artboards[1].Id;
        var item = s.AddShape(new SKRect(155, 25, 215, 105))!;
        Assert.Equal(first, s.ActiveArtboard!.Id);
        var steps = s.History.Count;
        s.Nudge(100, 0);
        Assert.True(s.ActiveArtboard!.IsPasteboard);
        Assert.Equal(steps + 1, s.History.Count);
        Assert.Equal(155, s.ActiveArtboard.X + s.ActiveLayer!.Bounds.Left);
        Assert.Equal(45, s.ActiveArtboard.Y + s.ActiveLayer.Bounds.Top);
        Assert.Equal(2, s.Artboards.Count);
        Assert.All(s.Artboards, b => Assert.Null(b.Contents.Find(item.Id)));
        s.Nudge(105, 15);
        Assert.Equal(second, s.ActiveArtboard!.Id);
        Assert.Equal(item.Id, s.ActiveLayer!.Id);
        Assert.Equal(20, s.ActiveLayer.Bounds.Left);
        Assert.Equal(40, s.ActiveLayer.Bounds.Top);
        Assert.Empty(s.Pasteboards);
        s.Undo();
        Assert.True(s.ActiveArtboard!.IsPasteboard);
        Assert.Equal(155, s.ActiveArtboard.X + s.ActiveLayer!.Bounds.Left);
        s.Undo();
        Assert.Equal(first, s.ActiveArtboard!.Id);
        Assert.Equal(155, s.ActiveLayer!.Bounds.Left);
        s.Redo();
        s.Redo();
        Assert.Equal(second, s.ActiveArtboard!.Id);
        Assert.Equal(20, s.ActiveLayer!.Bounds.Left);
    }

    [Fact]
    public void Creating_outside_saves_unframed_layers_but_never_exports_a_hidden_page()
    {
        var s = Pages();
        var shape = s.AddShape(new SKRect(-74, -15, -42, 30))!;
        var text = s.AddText(new SKPoint(-90, 50), new TextStyle { Text = "ABC", Size = 18 });
        Assert.Single(s.Pasteboards);
        Assert.Equal(-174, s.ActiveArtboard!.X + shape.Bounds.Left);
        var state = s.CaptureProject();
        Assert.Equal(2, state.Artboards.Count);
        using var stream = new MemoryStream();
        ProjectFile.Write(state, stream);
        stream.Position = 0;
        var reopened = new EditorSession(ProjectFile.Read(stream));
        Assert.Equal(2, reopened.Artboards.Count);
        var outside = Assert.Single(reopened.Pasteboards);
        Assert.Equal(outside.Id, reopened.ActiveArtboard!.Id);
        Assert.Equal("ABC", outside.Contents.Find(text.Id)!.Text!.Text);
        Assert.Equal(-174, outside.X + outside.Contents.Find(shape.Id)!.Bounds.Left);
        Assert.All(reopened.Artboards, b => Assert.Null(b.Contents.Find(shape.Id)));
        reopened.SelectLayer(shape.Id);
        reopened.MakeArtboardFromSelection("Third");
        Assert.Equal(3, reopened.Artboards.Count);
        Assert.Equal(SKRectI.Create(-174, 5, 32, 45), reopened.ActiveArtboard!.Bounds);
        Assert.Equal(0, reopened.Document.Find(shape.Id)!.Bounds.Left);
        Assert.NotNull(Assert.Single(reopened.Pasteboards).Contents.Find(text.Id));
        reopened.Undo();
        Assert.Equal(2, reopened.Artboards.Count);
        Assert.Equal(2, reopened.Document.Layers.Count);
    }

    [Fact]
    public void Selection_becomes_a_page_at_its_existing_position_from_a_regular_canvas()
    {
        var s = EditorSession.NewCanvas(400, 300, SKColors.White);
        var shape = s.AddShape(new SKRect(50, 70, 100, 140))!;
        s.AddShape(new SKRect(200, 60, 260, 130));
        s.SelectLayer(shape.Id, extend: true);
        Assert.True(s.CanMakeArtboardFromSelection);
        s.MakeArtboardFromSelection("Group");
        Assert.Equal(SKRectI.Create(50, 60, 210, 80), s.ActiveArtboard!.Bounds);
        Assert.Equal(2, s.Document.Layers.Count);
        Assert.Equal(10, s.Document.Find(shape.Id)!.Bounds.Top);
        s.Undo();
        Assert.Empty(s.Artboards);
        Assert.Equal(3, s.Document.Layers.Count);
    }

    [Fact]
    public void Moving_two_objects_retains_the_one_crossing_the_edge_and_releases_the_other()
    {
        var s = Pages();
        var first = s.ActiveArtboard!.Id;
        var left = s.AddShape(new SKRect(30, 20, 90, 90))!;
        var right = s.AddShape(new SKRect(120, 20, 155, 90))!;
        s.SelectLayer(left.Id, extend: true);
        s.Nudge(130, 0);
        Assert.NotNull(s.Artboards.Single(b => b.Id == first).Contents.Find(left.Id));
        Assert.NotNull(Assert.Single(s.Pasteboards).Contents.Find(right.Id));
        s.Undo();
        Assert.Empty(s.Pasteboards);
        Assert.NotNull(s.Document.Find(right.Id));
    }

    [Fact]
    public void Shrinking_a_page_releases_displaced_objects_without_stealing_focus()
    {
        var s = Pages();
        var first = s.ActiveArtboard!.Id;
        var right = s.AddShape(new SKRect(120, 20, 155, 90))!;
        s.FocusArtboard(first);
        s.SetArtboard("One", SKRectI.Create(-100, 20, 100, 180));
        Assert.Equal(first, s.ActiveArtboard!.Id);
        Assert.NotNull(Assert.Single(s.Pasteboards).Contents.Find(right.Id));
        s.Undo();
        Assert.Empty(s.Pasteboards);
        Assert.NotNull(s.Document.Find(right.Id));
    }

    [Fact]
    public void Manual_transfer_centers_outlying_content_and_keeps_saved_channels_in_workspace()
    {
        var s = Pages();
        var page = s.ActiveArtboard!.Id;
        var a = s.AddShape(new SKRect(230, 10, 250, 30))!;
        var b = s.AddShape(new SKRect(560, 10, 580, 30))!;
        var outside = Assert.Single(s.Pasteboards).Id;
        s.Document.AlphaChannels.Add("Saved", Pixels.NewMask(s.Document.Width, s.Document.Height, 128));
        s.MoveSelectedLayersToArtboard(page);
        Assert.True(s.Document.Find(b.Id)!.Bounds.IntersectsWith(s.Document.Bounds));
        s.SelectArtboard(outside);
        s.SelectLayer(a.Id);
        s.MoveSelectedLayersToArtboard(page);
        Assert.True(Assert.Single(s.Pasteboards).Contents.AlphaChannels.ContainsKey("Saved"));
    }

    [Fact]
    public void Wide_manual_transfer_keeps_both_roots_visible_without_rescaling()
    {
        var s = Pages();
        var page = s.ActiveArtboard!.Id;
        var a = s.AddShape(new SKRect(230, 10, 250, 30))!;
        var b = s.AddShape(new SKRect(560, 10, 580, 30))!;
        s.SelectLayer(a.Id, extend: true);
        s.MoveSelectedLayersToArtboard(page);
        foreach (var id in new[] { a.Id, b.Id })
        {
            var bounds = s.Document.Find(id)!.Bounds;
            Assert.True(bounds.IntersectsWith(s.Document.Bounds));
            Assert.Equal(20, bounds.Width);
        }
        s.Undo();
        Assert.Equal(2, Assert.Single(s.Pasteboards).Contents.Layers.Count);
    }

    [Fact]
    public void Legacy_outside_layer_can_be_found_without_migrating_the_document()
    {
        var s = Pages();
        var shape = s.AddShape(new SKRect(160, 10, 210, 30))!;
        s.BeginTransform()!.MoveBy(10, 0);
        Assert.Null(s.DetachedPreview(out _));
        s.CancelTransform();
        var project = s.CaptureProject();
        var existing = project.Artboards[0].Contents.Find(shape.Id)!;
        existing.Transform = existing.Transform.Translated(60, 0);
        var opened = new EditorSession(project);
        Assert.NotNull(opened.DetachedPreview(out var frame));
        Assert.Equal(220, frame.Left);
        Assert.False(opened.IsModified);
        Assert.Empty(opened.Pasteboards);
    }
}
