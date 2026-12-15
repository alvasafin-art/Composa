using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Xunit;

namespace Composa.Core.Tests;

public class ArtboardTests
{
    [Fact]
    public void Focusing_an_artboard_header_publishes_the_final_selection_once()
    {
        var editor = EditorSession.NewCanvas(80, 48, SKColors.Coral);
        editor.ConvertToArtboards("First");
        var first = editor.ActiveArtboard!.Id;
        editor.DuplicateArtboard("Second", 110, 0);
        int layersChanged = 0;
        editor.LayersChanged += () =>
        {
            layersChanged++;
            Assert.Equal(first, editor.ActiveArtboard!.Id);
            Assert.Null(editor.ActiveLayer);
            Assert.True(editor.IsChangingArtboardFocus);
        };
        var history = editor.History.CurrentId;

        editor.FocusArtboard(first);

        Assert.Equal(1, layersChanged);
        Assert.Equal(history, editor.History.CurrentId);
        Assert.False(editor.IsChangingArtboardFocus);
    }

    [Fact]
    public void Artboard_content_versions_survive_navigation_position_changes_and_history()
    {
        var session = EditorSession.NewCanvas(80, 48, SKColors.Coral);
        session.ConvertToArtboards("First");
        var first = session.ActiveArtboard!.Id;
        session.AddArtboard("Second", SKRectI.Create(-500, -300, 40, 40));
        var second = session.ActiveArtboard!.Id;
        long Version(Guid id) => session.ArtboardContentVersion(session.Artboards.Single(board => board.Id == id));
        var firstVersion = Version(first);
        var secondVersion = Version(second);
        var layout = session.ArtboardLayoutRevision;
        var history = session.History.CurrentId;

        Assert.Equal(first, Assert.Single(session.ArtboardsIn(new(-100, -100, 100, 100))).Id);
        Assert.True(session.SelectArtboard(first));
        Assert.Equal(layout, session.ArtboardLayoutRevision);
        Assert.Equal(history, session.History.CurrentId);
        Assert.Equal(firstVersion, Version(first));
        Assert.Equal(secondVersion, Version(second));

        var moved = SKRectI.Create(-700, -300, 80, 48);
        session.SetArtboard("Relocated", moved);
        Assert.Equal(firstVersion, Version(first));
        Assert.Empty(session.ArtboardsIn(new(-100, -100, 100, 100)));
        Assert.Equal(first, Assert.Single(session.ArtboardsIn(moved)).Id);
        session.SetArtboard("Relocated", moved, SKColors.Gold);
        var recolored = Version(first);
        Assert.NotEqual(firstVersion, recolored);
        session.Undo();
        Assert.Equal(firstVersion, Version(first));
        session.Redo();
        Assert.Equal(recolored, Version(first));
        session.Crop(SKRectI.Create(110, 48));
        Assert.Equal(first, Assert.Single(session.ArtboardsIn(new(-613, -300, -603, -260))).Id);
        Assert.NotEqual(recolored, Version(first));

        Assert.True(session.SelectArtboard(second));
        Assert.Equal(secondVersion, Version(second));
        session.ReleaseClosedResources([]);
        Assert.Empty(session.ArtboardsIn(moved));
    }

    [Fact]
    public void Native_project_round_trip_preserves_artboards_and_their_artwork()
    {
        var session = EditorSession.NewCanvas(80, 48, SKColors.Coral);
        session.ConvertToArtboards("Card");
        var card = session.ActiveArtboard!.Id;
        session.AddArtboard("Poster", SKRectI.Create(-4000, 9000, 64, 96));
        session.SetArtboard("Poster", SKRectI.Create(-4000, 9000, 64, 96), SKColors.DarkBlue);
        var poster = session.ActiveArtboard!.Id;
        using var buffer = new MemoryStream();
        ProjectFile.Write(session.CaptureProject(), buffer);
        buffer.Position = 0;
        var reopened = new EditorSession(ProjectFile.Read(buffer));
        Assert.Equal(poster, reopened.ActiveArtboard!.Id);
        Assert.Equal(SKRectI.Create(-4000, 9000, 64, 96), reopened.ActiveArtboard.Bounds);
        Assert.Equal(SKColors.DarkBlue, reopened.Composite().GetPixel(63, 95));
        Assert.True(reopened.SelectArtboard(card));
        Assert.Equal(SKColors.Coral, reopened.Composite().GetPixel(79, 47));
    }

    [Fact]
    public void Layer_color_is_undoable_metadata_and_survives_reopening_a_project()
    {
        var session = EditorSession.NewCanvas(80, 48, SKColors.Coral);
        var layerId = session.ActiveLayer!.Id;
        var second = session.AddBlankLayer();
        session.SelectLayer(layerId, extend: true);
        var count = session.History.Count;
        session.SetSelectedLayerColor(LayerColorLabel.Purple);
        Assert.Equal(count + 1, session.History.Count);
        Assert.All(session.Document.Layers, layer => Assert.Equal(LayerColorLabel.Purple, layer.ColorLabel));
        Assert.Equal(SKColors.Coral, session.Composite().GetPixel(10, 10));
        session.SetSelectedLayerColor(LayerColorLabel.Purple);
        Assert.Equal(count + 1, session.History.Count);
        session.Undo();
        Assert.All(session.Document.Layers, layer => Assert.Equal(LayerColorLabel.None, layer.ColorLabel));
        session.Redo();
        session.SelectLayer(second.Id);
        session.SetSelectedLayerColor(LayerColorLabel.None);
        using var buffer = new MemoryStream();
        ProjectFile.Write(session.CaptureProject(), buffer);
        buffer.Position = 0;
        var reopened = new EditorSession(ProjectFile.Read(buffer));
        Assert.Equal(LayerColorLabel.Purple, reopened.Document.Find(layerId)!.ColorLabel);
        Assert.Equal(LayerColorLabel.None, reopened.Document.Find(second.Id)!.ColorLabel);
        Assert.Equal(SKColors.Coral, reopened.Composite().GetPixel(10, 10));
    }

    [Fact]
    public void Moving_a_layer_between_artboards_is_one_undoable_edit()
    {
        var session = EditorSession.NewCanvas(80, 48, SKColors.Coral);
        var artwork = session.ActiveLayer!.Id;
        session.ConvertToArtboards("First");
        var first = session.ActiveArtboard!.Id;
        session.AddArtboard("Second", SKRectI.Create(2400, -800, 40, 40));
        var second = session.ActiveArtboard!.Id;
        session.SelectArtboard(first);
        var captured = session.CaptureProject();
        session.MoveSelectedLayersToArtboard(second);
        Assert.Equal(second, session.ActiveArtboard!.Id);
        Assert.Equal(artwork, session.ActiveLayer!.Id);
        Assert.Empty(session.Artboards.Single(board => board.Id == first).Contents.Layers);
        Assert.Single(captured.Artboards.Single(board => board.Id == first).Contents.Layers);
        session.Undo();
        Assert.Equal(first, session.ActiveArtboard!.Id);
        Assert.Equal(artwork, session.ActiveLayer!.Id);
        Assert.Empty(session.Artboards.Single(board => board.Id == second).Contents.Layers);
        session.Redo();
        Assert.Equal(second, session.ActiveArtboard!.Id);
        Assert.Equal(artwork, session.ActiveLayer!.Id);
    }

    [Fact]
    public void An_outside_stroke_can_enter_its_artboard_without_painting_hidden_pixels()
    {
        var session = EditorSession.NewCanvas(128, 80);
        var neighbor = session.ActiveLayer!.Pixels;
        var image = Pixels.NewColor(192, 80);
        image.Erase(SKColors.White);
        var overflow = Layer.Raster("Overflow", image, -32, 0);
        session.Document.Layers.Add(overflow);
        session.SelectLayer(overflow.Id);
        session.ConvertToArtboards("Paint");
        var first = session.ActiveArtboard!.Id;
        session.AddArtboard("Neighbor", SKRectI.Create(128, 0, 64, 80));
        var other = session.ActiveArtboard!.Id;
        session.SelectArtboard(first);
        session.Tool = Tool.Brush;
        session.Foreground = SKColors.Blue;
        session.Brush = session.Brush with { Size = 18, Hardness = 1 };
        var history = session.History.Count;

        Assert.True(session.BeginStroke(new(-20, 40), out _));
        session.ContinueStroke(new(-18, 40));
        session.EndStroke();
        Assert.Equal(history, session.History.Count);

        Assert.True(session.BeginStroke(new(-20, 40), out _));
        session.ContinueStroke(new(10, 40));
        session.ContinueStroke(new(148, 40));
        session.ContinueStroke(new(110, 42));
        session.EndStroke();
        Assert.Equal(history + 1, session.History.Count);
        Assert.Equal(SKColors.Blue, session.Composite().GetPixel(3, 40));
        var layer = session.Document.Find(overflow.Id)!;
        Assert.Equal(SKColors.White, layer.Pixels!.GetPixel(21, 40));
        Assert.Equal(SKColors.White, layer.Pixels.GetPixel(167, 40));
        Assert.Equal(neighbor, session.Document.Layers[0].Pixels);
        Assert.Empty(session.Artboards.Single(board => board.Id == other).Contents.Layers);
    }
}
