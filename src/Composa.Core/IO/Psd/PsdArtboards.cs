using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.IO.Psd;

internal sealed record PsdArtboard(SKRectI Bounds, SKColor? Background)
{
    public static PsdArtboard? Read(byte[] data, int depth)
    {
        var descriptor = PsdDescriptor.ReadVersioned(data);
        var rect = PsdDescriptor.Child(descriptor, "artboardRect");
        if (Coordinate(rect, "Left") is not { } left || Coordinate(rect, "Top ") is not { } top ||
            Coordinate(rect, "Rght") is not { } right || Coordinate(rect, "Btom") is not { } bottom ||
            !DocumentLimits.FitsSurface((long)right - left, (long)bottom - top, depth == 16 ? 16 : 4))
            return null;
        var color = PsdDescriptor.Color(PsdDescriptor.Child(descriptor, "Clr "));
        SKColor? background = PsdDescriptor.Number(descriptor, "artboardBackgroundType") switch
        {
            1 => SKColors.White,
            2 => SKColors.Black,
            3 => null,
            _ => color is { } argb ? new SKColor(argb) : null
        };
        return new(new(left, top, right, bottom), background);
    }

    public static int? Coordinate(Dictionary<string, object?>? descriptor, string key) =>
        PsdDescriptor.Number(descriptor, key) is { } value && Math.Abs(value) <= 2 * Artboard.MaxPosition
            ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : null;
}

public sealed partial class PsdImport
{
    private Document? artboardProject;

    private void BuildArtboards(PsdFile file, Dictionary<Layer, PsdArtboard> artboards, List<PsdConversion> conversions)
    {
        if (artboards.Count == 0) return;
        var data = file.Extra.GetValueOrDefault("artd") ?? file.Extra.GetValueOrDefault("abdd");
        var descriptor = data == null ? null : PsdDescriptor.ReadVersioned(data);
        var origin = PsdDescriptor.Child(descriptor, "origin");
        int offsetX = PsdArtboard.Coordinate(origin, "Hrzn") ?? 0;
        int offsetY = PsdArtboard.Coordinate(origin, "Vrtc") ?? 0;
        var boards = Layers.Where(artboards.ContainsKey).ToArray();
        foreach (var nested in artboards.Keys.Except(boards))
            conversions.Add(new(nested.Name, "Nested Photoshop artboards are imported as layer groups."));
        if (boards.Length == 0) return;
        if (file.Guides.Count != 0)
            conversions.Add(new("Document", "Photoshop artboard guides are skipped."));
        if (boards.Length > Artboard.MaxCount || boards.Any(layer =>
                Math.Abs(artboards[layer].Bounds.Left - offsetX) > Artboard.MaxPosition ||
                Math.Abs(artboards[layer].Bounds.Top - offsetY) > Artboard.MaxPosition))
            throw new PsdException("The Photoshop artboards exceed the supported count or workspace coordinates.");

        var sourceProfile = PsdColor.ReadProfile(file.ColorProfile);
        var project = new Document(1, 1);
        var outside = new List<Layer>();
        void AddOutside()
        {
            if (outside.Count == 0) return;
            if (Math.Abs(offsetX) > Artboard.MaxPosition || Math.Abs(offsetY) > Artboard.MaxPosition ||
                project.Surfaces.Count(surface => surface.IsPasteboard) >= Artboard.MaxCount)
                throw new PsdException("The unframed Photoshop layers exceed the supported workspace limits.");
            var contents = NewSurface(Width, Height);
            contents.Layers.AddRange(outside.Select(layer => layer.Clone()));
            contents.SetActive(contents.Layers[^1].Id);
            project.ArtboardItems.Add(new Artboard(Guid.NewGuid(), "Outside artboards", -offsetX, -offsetY, contents) { IsPasteboard = true });
            outside.Clear();
        }

        foreach (var layer in Layers)
        {
            if (!artboards.TryGetValue(layer, out var artboard)) { outside.Add(layer); continue; }
            AddOutside();
            var rect = artboard.Bounds;
            var contents = NewSurface(rect.Width, rect.Height);
            Guid? backgroundId = null;
            if (artboard.Background is { } color)
            {
                var pixel = Pixels.NewLayerColor(1, 1, contents.Depth, contents.Profile);
                Pixels.FillWorking(pixel, sourceProfile.ConvertColor(color, Profile));
                var background = Layer.Raster("Background", pixel);
                background.Locks = LayerLocks.All;
                background.Transform = LayerTransform.Identity(1, 1) with { Width = rect.Width, Height = rect.Height };
                backgroundId = background.Id;
                contents.Layers.Add(background);
            }

            if (!layer.Visible || layer.Mask != null || layer.Opacity != 1 || layer.Clipped || !layer.BlendIf.IsIdentity ||
                layer.Blend is not (BlendMode.Normal or BlendMode.PassThrough))
                contents.Layers.Add(layer.Clone());
            else
                contents.Layers.AddRange(layer.Children.Select(child => child.Clone()));
            foreach (var child in contents.AllLayers().Where(child => child.Id != backgroundId))
                child.TranslateContent(-rect.Left, -rect.Top);
            contents.SetActive(contents.Layers.LastOrDefault()?.Id);
            var name = string.IsNullOrWhiteSpace(layer.Name) ? "Artboard" : layer.Name;
            project.ArtboardItems.Add(new(Guid.NewGuid(), name[..Math.Min(name.Length, Artboard.MaxNameLength)],
                rect.Left - offsetX, rect.Top - offsetY, contents, backgroundId));
        }
        AddOutside();
        project.ActiveArtboardId = project.Artboards[^1].Id;
        artboardProject = project;
    }

    private Document NewSurface(int width, int height) => new(width, height)
        { Depth = Depth, Profile = Profile, Resolution = Resolution };
}
