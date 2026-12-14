using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public bool CanSplitChannels => !IsEditingMask && !IsEditingComponent && document.SelectedLayerIds.Count <= 1
        && EditableLayer is { Pixels: not null, IsGroup: false, IsAdjustment: false };

    /// <summary>Replaces one pixel layer with an ordered group of opaque grayscale channel planes.</summary>
    public bool SplitChannels()
    {
        if (IsInteracting || !CanSplitChannels || ActiveLayer is not { Pixels: { } source } layer) return false;
        var parent = document.ParentOf(layer.Id);
        if (!FitsLayerDepth([layer], parent, extraGroups: 1)) return false;
        var group = Layer.Group(layer.Name);
        group.Visible = layer.Visible;
        var names = new[] { "Alpha", "Blue", "Green", "Red" };
        var siblings = parent?.Children ?? document.Layers;
        int index = siblings.IndexOf(layer);
        if (index < 0) return false;
        if (ProjectRasterUsage().Units + (long)source.ByteCount / 4 * names.Length > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The channel layers exceed the document raster memory budget.");
        try
        {
            var input = new PixelBuffer(source);
            for (int indexOfChannel = 0; indexOfChannel < names.Length; indexOfChannel++)
            {
                var channel = indexOfChannel;
                var pixels = Pixels.NewLike(source);
                var child = Layer.Raster(names[channel], pixels);
                child.Transform = layer.Transform;
                group.Children.Add(child);
                var output = new PixelBuffer(pixels);
                Parallel.For(0, source.Height, y =>
                {
                    for (int x = 0; x < source.Width; x++)
                    {
                        var p = input.Read(x, y);
                        var color = p.Straight;
                        var gray = channel switch { 0 => p.A, 1 => color.B, 2 => color.G, _ => color.R };
                        output.Write(x, y, new(gray, gray, gray, 1));
                    }
                });
            }
        }
        catch
        {
            foreach (var child in group.Children) child.Pixels?.Dispose();
            throw;
        }
        Apply("Split Channels", () =>
        {
            siblings[index] = group;
            document.SetActive(group.Children[^1].Id);
        });
        InvalidateAll();
        LayersChanged?.Invoke();
        return true;
    }
}
