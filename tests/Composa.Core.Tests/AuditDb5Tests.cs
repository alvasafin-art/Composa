using Composa.Editing;
using Composa.IO;
using Composa.Model;
using SkiaSharp;
using Xunit;

namespace Composa.Core.Tests;

public class AuditDb5Tests
{
    static EditorSession TwoBoards()
    {
        var s = EditorSession.NewCanvas(16, 12, SKColors.Coral);
        s.ConvertToArtboards("A");
        s.AddArtboard("B", SKRectI.Create(40,0,20,10));
        s.SetArtboard("B", s.Document.Bounds, SKColors.Blue);
        return s;
    }

    static EditorSession Reload(EditorSession s)
    {
        using var stream = new MemoryStream();
        ProjectFile.Write(s.CaptureProject(), stream);
        stream.Position = 0;
        return new EditorSession(ProjectFile.Read(stream));
    }

    [Fact] public void SavedManifestCanBeRead()
    {
        var s = EditorSession.NewCanvas(4,4);
        for(int i=1;i<55;i++) s.AddBlankLayer();
        s.ConvertToArtboards("A");
        for(int i=1;i<180;i++) s.DuplicateArtboard("Copy "+i,10*i,0);
        Assert.Equal(180, Reload(s).Artboards.Count);
    }

    [Fact]
    public void OversizeManifestKeepsPreviouslySavedFile()
    {
        var session = EditorSession.NewCanvas(4, 4);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        try
        {
            ProjectFile.Save(session.CaptureProject(), path);
            var original = File.ReadAllBytes(path);
            session.ActiveLayer!.Name = new string('x', 16 * 1024 * 1024);
            var error = Assert.Throws<InvalidDataException>(() => ProjectFile.Save(session.CaptureProject(), path));
            Assert.Contains("manifest is too large", error.Message);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { TempFiles.Delete(path); }
    }

    [Fact] public void EmbeddedProjectSurvivesRoundTrip()
    {
        var parent = EditorSession.NewCanvas(60,60);
        parent.PlaceSmartObject(TwoBoards().CaptureProject(), "test");
        Assert.Equal(2, parent.ActiveLayer!.SmartObject!.OpenDocument().Artboards.Count);
        Assert.Equal(2, Reload(parent).ActiveLayer!.SmartObject!.OpenDocument().Artboards.Count);
    }

    [Fact] public void LinkedProjectPreviewShowsActiveBoard()
    {
        var source = SmartObjectSource.Create(TwoBoards().CaptureProject());
        Assert.Equal(20, source.Preview.Width);
        Assert.Equal(SKColors.Blue, source.Preview.GetPixel(0,0));
    }

    [Fact] public void SaveLinkedContentsPreservesBothBoards()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".cmps");
        try {
            ProjectFile.Save(TwoBoards().CaptureProject(), path);
            using var loaded = LinkedSmartObjectFile.Load(path);
            var parent = EditorSession.NewCanvas(60,60);
            var layer = parent.PlaceSmartObject(loaded.Document,"test",loaded.Link);
            loaded.Adopt();
            var contents = new EditorSession(layer.SmartObject!.OpenDocument());
            contents.AddBlankLayer();
            LinkedSmartObjectFile.Save(contents.CaptureProject(), path, loaded.Link, allowConversion:true);
            Assert.Equal(2, ProjectFile.Load(path).Artboards.Count);
        } finally { TempFiles.Delete(path); }
    }

    [Fact]
    public void LinkedSaveCanRejectAStaleParentBeforeTheRename()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        try
        {
            var editor = EditorSession.NewCanvas(8, 8);
            ProjectFile.Save(editor.Document, path);
            var before = File.ReadAllBytes(path);
            using var original = LinkedSmartObjectFile.Load(path);
            editor.AddBlankLayer();
            var error = Assert.Throws<InvalidOperationException>(() =>
                LinkedSmartObjectFile.Save(editor.Document, path, original.Link,
                    commit: _ => throw new InvalidOperationException("Board deleted")));
            Assert.Equal("Board deleted", error.Message);
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SavingOnlyTheActiveCanvasCannotReplaceALinkedArtboardProject()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        try
        {
            ProjectFile.Save(TwoBoards().CaptureProject(), path);
            var original = File.ReadAllBytes(path);
            using var loaded = LinkedSmartObjectFile.Load(path);
            var parent = EditorSession.NewCanvas(60, 60);
            var layer = parent.PlaceSmartObject(loaded.Document, "Linked", loaded.Link);
            loaded.Adopt();
            var contents = new EditorSession(layer.SmartObject!.OpenDocument());
            contents.AddBlankLayer();
            var state = contents.History.CurrentId;

            var error = Assert.Throws<InvalidOperationException>(() =>
                LinkedSmartObjectFile.Save(contents.Document.Clone(), path, loaded.Link, allowConversion: true));
            Assert.Contains("linked source contains artboards", error.Message);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(2, ProjectFile.Load(path).Artboards.Count);
            Assert.Equal(state, contents.History.CurrentId);
            Assert.True(contents.IsModified);
        }
        finally { TempFiles.Delete(path); }
    }

    [Fact] public void MovePreservesSameNamedStyle()
    {
        var s = TwoBoards();
        s.AddBlankLayer();
        s.CreateLayerStyle(s.ActiveLayer!,LayerStyleKind.Appearance,"Card");
        var destination = s.ActiveArtboard!.Id;
        s.SelectArtboard(s.Artboards[0].Id);
        var style = s.CreateLayerStyle(s.ActiveLayer!,LayerStyleKind.Appearance,"Card");
        Assert.NotNull(style);
        s.MoveSelectedLayersToArtboard(destination);
        Assert.Equal(style.Id,s.LinkedStyle(s.ActiveLayer!,LayerStyleKind.Appearance)?.Id);
        var restored = Reload(s);
        Assert.Equal(style.Id,restored.LinkedStyle(restored.ActiveLayer!,LayerStyleKind.Appearance)?.Id);
    }

    [Fact] public void ResizeCanvasKeepsArtboardBackground()
    {
        var s = TwoBoards();
        s.Crop(SKRectI.Create(25,15));
        Assert.Equal(SKColors.Blue,s.ActiveArtboard!.Background);
        Assert.Equal(SKColors.Blue,s.Composite().GetPixel(23,13));
    }

    [Fact] public void MoveBaseDoesNotReclipToUnrelatedLayer()
    {
        var s = TwoBoards();
        var destination = s.ActiveArtboard!.Id;
        s.SelectArtboard(s.Artboards[0].Id);
        var bottom = s.AddBlankLayer();
        var top = s.AddBlankLayer();
        s.ToggleClippingMask(top);
        Assert.True(top.Clipped);
        s.SelectLayer(bottom.Id);
        s.MoveSelectedLayersToArtboard(destination);
        Assert.False(s.Artboards[0].Contents.Find(top.Id)!.Clipped);
    }

    [Fact] public void NestedGroupsCanBeSaved()
    {
        var s = EditorSession.NewCanvas(3,3);
        for(int i=0;i<33;i++) s.GroupSelectedLayers();
        Assert.Equal(34,Reload(s).Document.AllLayers().Count());
    }

    [Fact] public void ResizingRotatedLayerDoesNotBakeEditableOverlay()
    {
        var s = EditorSession.NewCanvas(40,40,SKColors.Blue);
        var layer = s.ActiveLayer!;
        s.RotateLayers(30);
        s.SetEffects(layer,new LayerEffects { ColorOverlay = new ColorOverlayEffect { Color=(uint)SKColors.Red } });
        Assert.Equal(SKColors.Red,s.Composite().GetPixel(20,20));
        s.ResizeImage(80,40);
        s.SetEffects(layer,null);
        Assert.Equal(SKColors.Blue,s.Composite().GetPixel(40,20));
    }

    [Fact] public void ResizingShapeScalesOutline()
    {
        var s = EditorSession.NewCanvas(100,100);
        var shape = s.AddShape(new ShapeStyle(ShapeKind.Rectangle,(uint)SKColors.Blue,0)
          {Stroke=(uint)SKColors.Red,StrokeWidth=6}, SKRect.Create(10,10,60,60))!;
        s.ResizeImage(200,200);
        Assert.Equal(12,shape.Shape!.StrokeWidth);
    }

    [Fact] public void DisabledStrokeHasNoEffectOnFill()
    {
        var s = EditorSession.NewCanvas(100,100);
        var shape = s.AddShape(new ShapeStyle(ShapeKind.Rectangle,(uint)SKColors.Blue,0)
          {Stroke=(uint)SKColors.Red,StrokeWidth=20,StrokeEnabled=false}, SKRect.Create(10,10,60,60))!;
        Assert.Equal(SKColors.Blue,shape.Pixels!.GetPixel(2,30));
    }

    [Fact] public void GroupLineWidthChangeIsAtomic()
    {
        var s = EditorSession.NewCanvas(30000,16);
        var small = s.AddLine(new(4,4),new(20,4),SKColors.Red,2)!;
        var large = s.AddLine(new(1,8),new(29999,8),SKColors.Red,2)!;
        s.SelectLayer(small.Id,extend:true);
        Assert.Equal(2,s.SelectedRoots().Count);
        var state = s.History.CurrentId;
        string? problem = null;
        s.Problem += message => problem = message;
        s.ChangeSelectedShapes(st => st with { LineWidth = 8 });
        Assert.Contains("too large", problem);
        Assert.Equal(state, s.History.CurrentId);
        Assert.Equal(2, large.Shape!.LineWidth);
        Assert.Equal(2, small.Shape!.LineWidth);
    }

    [Fact]
    public void GroupingPastTheSerializableDepthKeepsTheExistingTree()
    {
        var session = EditorSession.NewCanvas(3, 3);
        for (var i = 0; i < 64; i++) session.GroupSelectedLayers();
        var state = session.History.CurrentId;
        string? problem = null;
        session.Problem += message => problem = message;
        session.GroupSelectedLayers();
        Assert.Contains("64", problem);
        Assert.Equal(state, session.History.CurrentId);
        Assert.Equal(65, Reload(session).Document.AllLayers().Count());
    }

    [Fact]
    public void SplittingChannelsAtTheDepthLimitKeepsTheOriginalLayer()
    {
        var session = EditorSession.NewCanvas(3, 3);
        var layer = session.ActiveLayer!;
        for (var i = 0; i < 64; i++) session.GroupSelectedLayers();
        session.SelectLayer(layer.Id);
        Assert.True(session.CanSplitChannels);
        var state = session.History.CurrentId;
        string? problem = null;
        session.Problem += message => problem = message;
        Assert.False(session.SplitChannels());
        Assert.Contains("64", problem);
        Assert.Equal(state, session.History.CurrentId);
        Assert.NotNull(Reload(session).Document.Find(layer.Id));
    }

    [Fact]
    public void DraggingASubtreeCannotExceedTheSerializableDepth()
    {
        var session = EditorSession.NewCanvas(3, 3);
        for (int i = 0; i < 64; i++) session.GroupSelectedLayers();
        var last = session.Document.AllLayers().Single(l => l.IsGroup && !l.Children[0].IsGroup);
        var source = Layer.Group("Separate group");
        var extra = Layer.Group("Leaf");
        source.Children.Add(extra);
        session.Document.Layers.Add(source);
        var state = session.History.CurrentId;
        string? problem = null;
        session.Problem += message => problem = message;
        session.MoveLayers([source], last, LayerDrop.Into);
        Assert.Contains("64", problem);
        Assert.Equal(state, session.History.CurrentId);
        Assert.Contains(source, session.Document.Layers);
        session.MoveLayers([extra], last, LayerDrop.Into);
        Assert.Contains(extra, last.Children);
        session.SelectLayer(extra.Id);
        var added = session.AddBlankLayer();
        Assert.Contains(added, last.Children);
        Assert.Empty(extra.Children);
        Assert.NotNull(Reload(session).Document.Find(extra.Id));
    }

    [Fact]
    public void ProjectLayerLimitRefusesReplacementAcrossArtboards()
    {
        var session = TwoBoards();
        var document = session.CaptureProject();
        foreach (var board in document.Artboards)
            for (var i = 0; i < 5000; i++) board.Contents.Layers.Add(Layer.Group("Group"));

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        try
        {
            ProjectFile.Save(session.CaptureProject(), path);
            var original = File.ReadAllBytes(path);
            var error = Assert.Throws<InvalidDataException>(() => ProjectFile.Save(document, path));
            Assert.Contains("too many layers", error.Message);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { TempFiles.Delete(path); }
    }

    [Fact]
    public void AddingBlankLayerCountsRastersOnTheOtherArtboard()
    {
        var session = TwoSmallBoards();
        var state = session.History.CurrentId;
        var previousLayer = session.ActiveLayer;
        var error = Assert.Throws<InvalidOperationException>(() => session.AddBlankLayer(rasterBudget: 40));
        Assert.Contains("raster memory budget", error.Message);
        Assert.Equal(state, session.History.CurrentId);
        Assert.Same(previousLayer, session.ActiveLayer);
        Assert.All(session.Artboards, board => Assert.Single(board.Contents.Layers));

        session.AddBlankLayer(rasterBudget: 48);
        Assert.Equal(48, session.CaptureProject().RasterPixels());
    }

    [Fact]
    public void RasterBudgetTracksBoardChangesAndSharedPixels()
    {
        var session = TwoSmallBoards();
        var first = session.Artboards[0].Id;
        Assert.Equal(32, session.ChannelRasterUnits("Saved", 0));
        session.AddBlankLayer(rasterBudget: 48);
        session.SelectArtboard(first);
        Assert.Throws<InvalidOperationException>(() => session.AddBlankLayer(rasterBudget: 63));
        session.DuplicateArtboard("Copy", 20, 0);
        Assert.Equal(48, session.ChannelRasterUnits("Saved", 0));
        session.SelectArtboard(session.Artboards.Single(b => b.Name == "B").Id);
        session.DeleteArtboard();
        Assert.Equal(16, session.ChannelRasterUnits("Saved", 0));
        session.Undo();
        Assert.Equal(48, session.ChannelRasterUnits("Saved", 0));
        session.Redo();
        Assert.Equal(16, session.ChannelRasterUnits("Saved", 0));
    }

    [Fact]
    public void LayerAndChannelBudgetsIncludeRetainedSvgOnTheOtherArtboard()
    {
        var session = TwoSmallBoards();
        var destination = session.ActiveArtboard!.Id;
        session.SelectArtboard(session.Artboards[0].Id);
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray();
        session.PlaceSmartObject(new Document(1, 1), "SVG", originalSvg: svg);
        session.SelectArtboard(destination);
        var bitmapUnits = session.CaptureProject().RasterPixels();
        var svgUnits = (svg.Length + 3L) / 4;
        Assert.Equal(bitmapUnits + svgUnits, session.ChannelRasterUnits("Saved", bytes: 0));
        Assert.Throws<InvalidOperationException>(() => session.AddBlankLayer(rasterBudget: bitmapUnits + 16));
        session.AddBlankLayer(rasterBudget: bitmapUnits + svgUnits + 16);
    }

    [Fact]
    public void ProjectRasterBudgetIncludesSharedGlbTexturesInReadAndWrite()
    {
        var session = TwoSmallBoards();
        var asset = TexturedTriangle();
        var map = new Composa.Vision.MoGeMap(4, 4, 1, Enumerable.Repeat(1f, 16).ToArray(), new float[48]);
        var effect = new SceneModelEffect(asset, new SceneModelControls(), map, 4, 4);
        foreach (var board in session.Artboards) board.Contents.Layers[0].SceneModel = effect;
        var project = session.CaptureProject();
        Assert.Single(asset.Bitmaps);
        Assert.Equal(41, project.RasterPixels());

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        try
        {
            ProjectFile.Save(project, path, rasterBudget: 41);
            var original = File.ReadAllBytes(path);
            using var input = new MemoryStream(original);
            var error = Assert.Throws<InvalidDataException>(() => ProjectFile.Read(input, rasterBudget: 40));
            Assert.Contains("raster budget", error.Message);
            input.Position = 0;
            var restored = ProjectFile.Read(input, rasterBudget: 41);
            Assert.Equal(41, restored.RasterPixels());
            Assert.Same(restored.Artboards[0].Contents.Layers[0].SceneModel!.Asset,
                restored.Artboards[1].Contents.Layers[0].SceneModel!.Asset);

            error = Assert.Throws<InvalidDataException>(() => ProjectFile.Save(project, path, rasterBudget: 40));
            Assert.Contains("raster budget", error.Message);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { TempFiles.Delete(path); }
    }

    private static EditorSession TwoSmallBoards()
    {
        var session = EditorSession.NewCanvas(4, 4);
        session.ConvertToArtboards("A");
        session.AddArtboard("B", SKRectI.Create(8, 0, 4, 4));
        session.AddBlankLayer();
        return session;
    }

    private static SceneModelAsset TexturedTriangle()
    {
        using var texture = new SKBitmap(3, 3);
        texture.Erase(SKColors.Purple);
        using var png = texture.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        const int vertices = 36;
        const int coordinates = 24;
        var textureOffset = vertices + coordinates;
        var bufferLength = (textureOffset + bytes.Length + 3) & ~3;
        var json = $$$$"""
            {"asset":{"version":"2.0"},"buffers":[{"byteLength":{{{{bufferLength}}}}}],
             "bufferViews":[{"buffer":0,"byteLength":{{{{vertices}}}}},
                            {"buffer":0,"byteOffset":{{{{vertices}}}},"byteLength":{{{{coordinates}}}}},
                            {"buffer":0,"byteOffset":{{{{textureOffset}}}},"byteLength":{{{{bytes.Length}}}}}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"},
                          {"bufferView":1,"componentType":5126,"count":3,"type":"VEC2"}],
             "images":[{"bufferView":2,"mimeType":"image/png"}],"textures":[{"source":0}],
             "materials":[{"pbrMetallicRoughness":{"baseColorTexture":{"index":0}}}],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0,"TEXCOORD_0":1},"material":0}]}],
             "nodes":[{"mesh":0}],"scenes":[{"nodes":[0]}]}
            """;
        var metadata = System.Text.Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) & ~3));
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x46546c67u); // glTF header
        writer.Write(2);
        writer.Write(28 + metadata.Length + bufferLength);
        writer.Write(metadata.Length);
        writer.Write(0x4e4f534au); // JSON chunk
        writer.Write(metadata);
        writer.Write(bufferLength);
        writer.Write(0x004e4942u); // BIN chunk
        foreach (var component in new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f }) writer.Write(component);
        foreach (var component in new[] { 0f, 0f, 1f, 0f, 0f, 1f }) writer.Write(component);
        writer.Write(bytes);
        writer.Write(new byte[bufferLength - textureOffset - bytes.Length]);
        writer.Flush();
        stream.Position = 0;
        return SceneModelAsset.Read(stream, stream.Length);
    }

    [Fact]
    public void PsdReportsConversionOfEmbeddedArtboardProjects()
    {
        var parent = EditorSession.NewCanvas(60, 60);
        var layer = parent.PlaceSmartObject(TwoBoards().CaptureProject(), "Boards");
        Assert.Contains(Composa.IO.Psd.PsdExport.Conversions(parent.Document),
            conversion => conversion.LayerName == layer.Name && conversion.Message.Contains("saved as pixels"));
    }

    [Fact]
    public void ChannelBudgetCountsAlpha8BytesAndSharedSelectionsOnce()
    {
        var session = EditorSession.NewCanvas(17, 9);
        var before = session.Document.RasterPixels();
        session.SelectRect(SKRectI.Create(17, 9));
        var plane = session.Selection!;
        var alphaUnits = (plane.ByteCount + 3L) / 4;
        Assert.Equal(before + alphaUnits, session.ChannelRasterUnits("Saved", plane.ByteCount, plane));
        session.SaveSelection("Saved");
        Assert.Equal(before + alphaUnits, session.Document.RasterPixels());
        Assert.Equal(before + alphaUnits, session.ChannelRasterUnits("Again", plane.ByteCount, plane));
        Assert.Equal(before + alphaUnits, session.ChannelRasterUnits("Saved", plane.ByteCount));
    }

    [Fact] public void ArtboardMoveDoesNotImportUnusedStyles()
    {
        var s = TwoBoards();
        var destination = s.ActiveArtboard!.Id;
        s.SelectArtboard(s.Artboards[0].Id);
        var style=s.CreateLayerStyle(s.ActiveLayer!,LayerStyleKind.Appearance,"Source only");
        Assert.NotNull(style);
        s.AddBlankLayer();
        s.MoveSelectedLayersToArtboard(destination);
        Assert.Empty(s.Document.Styles);
    }
}
