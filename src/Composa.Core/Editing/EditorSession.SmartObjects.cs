using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public Layer ConvertToSmartObject() => ConvertToSmartObjectCore(false);

    public Layer BeginFilteredSmartObject()
    {
        if (IsInteracting || document.SelectedLayerIds.Count != 1 || ActiveLayer is not { } layer ||
            (layer.Shape == null && layer.Text == null)) throw new InvalidOperationException("Select one text or shape layer.");
        return ConvertToSmartObjectCore(true);
    }

    private Layer ConvertToSmartObjectCore(bool preview)
    {
        FinishText();
        var roots = SelectedRoots();
        if (roots.Count == 0) throw new InvalidOperationException("Select layers to convert to a smart object.");
        if (roots.Any(root => Document.Flatten([root]).Any(PixelsLocked))) throw new InvalidOperationException("Unlock the selected layers before converting them to a smart object.");
        if (roots.Count == 1 && roots[0].IsSmartObject) return roots[0];
        var siblings = document.SiblingsOf(roots[0].Id)!;
        if (roots.Any(layer => document.SiblingsOf(layer.Id) != siblings))
            throw new InvalidOperationException("Group layers in the same folder before converting them to a smart object.");
        Document content;
        Layer instance;
        if (roots.Count == 1 && roots[0].Pixels is { } pixels)
        {
            var original = roots[0];
            content = new Document(pixels.Width, pixels.Height) { Resolution = document.Resolution, Depth = document.WorkingDepth, Profile = document.Profile };
            var inner = original.Clone(newIds: true);
            inner.Transform = LayerTransform.Identity(pixels.Width, pixels.Height);
            inner.Mask = null; inner.VectorMask = null; inner.Effects = null; inner.Visible = true; inner.Opacity = 1; inner.FillOpacity = 1; inner.Blend = BlendMode.Normal; inner.Clipped = false;
            inner.BlendIf = new();
            inner.SharedFillStyle = inner.SharedStrokeStyle = inner.SharedTextStyle = inner.SharedAppearanceStyle = null;
            content.Layers.Add(inner); content.SetActive(inner.Id);
            instance = original.Clone(); instance.Text = null; instance.Shape = null;
            instance.SharedTextStyle = null;
            instance.FilterSource = null; instance.SmartFilters = []; instance.FilterPaddingX = instance.FilterPaddingY = 0;
            instance.SmartFilterMask = null;
        }
        else
        {
            // Preserve document-space adjustment/group masks and the complete layer structure.
            content = new Document(document.Width, document.Height) { Resolution = document.Resolution, Depth = document.WorkingDepth, Profile = document.Profile };
            content.Layers.AddRange(roots.Select(layer => layer.Clone(newIds: true)));
            foreach (var layer in content.AllLayers())
                foreach (var binding in new[] { layer.SharedTextStyle, layer.SharedAppearanceStyle, layer.SharedFillStyle, layer.SharedStrokeStyle })
                    if (binding != null && document.Styles.TryGetValue(binding.Id, out var style))
                        content.Styles.TryAdd(binding.Id, style);
            content.SetActive(content.Layers[^1].Id);
            instance = new Layer { Kind = LayerKind.Raster, Name = roots.Count == 1 ? roots[0].Name : "Smart Object",
                Transform = LayerTransform.Identity(document.Width, document.Height) };
        }
        var source = SmartObjectSource.Create(content);
        instance.SmartObject = source; instance.Pixels = source.Preview;
        var candidate = document.Clone();
        var candidateSiblings = candidate.SiblingsOf(roots[0].Id)!;
        candidateSiblings.RemoveAll(layer => roots.Any(root => root.Id == layer.Id));
        candidateSiblings.Add(instance);
        try { EnsureSmartBudget(candidate); }
        catch { source.Preview.Dispose(); throw; }
        void Replace()
        {
            var index = siblings.IndexOf(roots[^1]);
            siblings.Insert(index + 1, instance);
            foreach (var root in roots) siblings.Remove(root);
            document.SetActive(instance.Id);
        }
        if (preview) { Begin("Add Smart Filter"); Replace(); }
        else Apply("Convert to Smart Object", Replace);
        EditingMask = false; InvalidateAll(); LayersChanged?.Invoke(); return instance;
    }

    public void UpdateSmartObject(SmartObjectSource expected, Document content)
        => ReplaceSmartObject(expected, content, expected.Link is { } link ? link with { HasLocalEdits = true } : null, "Update Smart Object");

    /// <summary>Commit a contents tab to the board it came from, even if another board is now active.</summary>
    public void ReplaceSmartObjectOnArtboard(Guid? boardId, SmartObjectSource expected, Document content, SmartObjectLink? link, string name)
    {
        if (IsInteracting && !IsEditingText || IsInTransaction)
            throw new InvalidOperationException("Finish the current edit before saving contents.");
        FinishText();
        if (boardId == ActiveArtboard?.Id)
        {
            ReplaceSmartObject(expected, content, link, name);
            return;
        }
        var index = project?.ArtboardItems.FindIndex(board => board.Id == boardId) ?? -1;
        if (index < 0) throw new InvalidOperationException("The original artboard is no longer available. Save these contents as a separate project.");
        // Inactive documents are shared with history. Edit a private copy with that board's
        // own profile, layer transforms and filters before committing it as a single change.
        var original = project!.ArtboardItems[index];
        var edit = new EditorSession(original.Contents.Clone());
        edit.ReplaceSmartObject(expected, content, link, name);
        Apply(name, () => project!.ArtboardItems[index] = original with { Contents = edit.Document });
        NotifyArtboardChange(ActiveArtboard);
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    public void ReplaceSmartObject(SmartObjectSource expected, Document content, SmartObjectLink? link = null, string name = "Replace Smart Object Contents")
    {
        FinishText();
        var instances = document.AllLayers().Where(layer => layer.SmartObject?.Id == expected.Id).ToList();
        if (instances.Count == 0) throw new InvalidOperationException("This smart object no longer exists in the parent document.");
        if (instances.Any(layer => !ReferenceEquals(layer.SmartObject, expected)))
            throw new InvalidOperationException("The parent smart object changed (for example through Undo). Reopen its contents before saving; your open contents remain available.");
        var replacement = SmartObjectSource.Create(content, expected.Id, link, expected.OriginalSvg);
        SKBitmap preview;
        try { preview = WorkingPreview(replacement.Preview); }
        catch { replacement.Preview.Dispose(); throw; }
        var candidate = document.Clone();
        SKBitmap? visibleSource = null;
        SKBitmap? visibleArtwork = null;
        try
        {
            foreach (var layer in instances)
            {
                var target = candidate.Find(layer.Id)!;
                var oldSource = layer.FilterSource ?? layer.Pixels!;
                var mappedSurface = target.SmartMockup?.Shape != null;
                if (layer.FilterSource != null)
                {
                    target.Transform = SmartFilterSourceTransform(layer);
                    if (layer.VectorMask is { } vector)
                        target.VectorMask = vector with { Nodes = vector.Nodes.Select(n => new BezierNode((n.X * layer.Pixels!.Width - layer.FilterPaddingX) / oldSource.Width, (n.Y * layer.Pixels.Height - layer.FilterPaddingY) / oldSource.Height,
                            (n.InX * layer.Pixels.Width - layer.FilterPaddingX) / oldSource.Width, (n.InY * layer.Pixels.Height - layer.FilterPaddingY) / oldSource.Height, (n.OutX * layer.Pixels.Width - layer.FilterPaddingX) / oldSource.Width, (n.OutY * layer.Pixels.Height - layer.FilterPaddingY) / oldSource.Height) { StartsContour = n.StartsContour, StartsUnion = n.StartsUnion }).ToArray() };
                }
                if (!mappedSurface && layer.MaskTransform == null && layer.Mask is { } mask)
                {
                    var resized = Pixels.NewMask(replacement.Width, replacement.Height);
                    using var canvas = new SKCanvas(resized);
                    var sx = (float)replacement.Width / oldSource.Width; var sy = (float)replacement.Height / oldSource.Height;
                    canvas.Scale(sx, sy); canvas.DrawBitmap(mask, -layer.FilterPaddingX, -layer.FilterPaddingY); target.Mask = resized;
                }
                if (!mappedSurface && layer.SmartFilterMask is { } filterMask && (oldSource.Width != replacement.Width || oldSource.Height != replacement.Height))
                {
                    var sx = (double)replacement.Width / oldSource.Width; var sy = (double)replacement.Height / oldSource.Height;
                    var width = Math.Max(1, (int)Math.Round(filterMask.Width * sx)); var height = Math.Max(1, (int)Math.Round(filterMask.Height * sy));
                    if (!DocumentLimits.FitsSurface(width, height)) throw new InvalidOperationException("The resized smart filter mask exceeds the surface limit.");
                    target.SmartFilterMask = Resample(filterMask, width, height);
                    target.SmartFilterMaskX *= sx; target.SmartFilterMaskY *= sy;
                }
                var view = preview;
                if (target.SmartMockup is { } mockup)
                {
                    if (mockup.UseVisibleArtwork && visibleArtwork == null)
                    {
                        visibleSource = SmartMockupDraft.ArtworkTexture(replacement.Preview);
                        visibleArtwork = ReferenceEquals(visibleSource, replacement.Preview) ? preview : WorkingPreview(visibleSource);
                    }
                    var texture = mockup.UseVisibleArtwork ? visibleArtwork! : preview;
                    var artwork = mockup.InkColor is { } ink ? SmartMockupDraft.TintArtwork(texture, ink) : texture;
                    view = artwork;
                    var receiver = document.Find(mockup.Receiver);
                    var lighting = (mockup.Lighting > 0 || mockup.SurfaceTexture > 0 || mockup.Masking?.Active == true) && receiver?.Pixels is { } photo
                        ? new MockupIllumination(photo, Composa.Vision.MockupIntrinsics.Cached(photo)?.Light ?? mockup.LightMap) : null;
                    if (mockup is { Shape: { } shape, Artwork: { } quad })
                    {
                        var baked = new MockupSurfaceMapping(quad, shape).RenderLit(artwork, document.Bounds, interactive: false,
                            lighting, receiver?.Matrix ?? SKMatrix.Identity, mockup.Lighting, mockup.SurfaceTexture, mockup.Masking, mockup.PhotoDepth);
                        view = baked.Bitmap;
                        var bounds = baked.Bounds;
                        target.Transform = new LayerTransform { X = bounds.Left, Y = bounds.Top, Width = bounds.Width, Height = bounds.Height };
                    }
                    else if (lighting != null)
                        view = lighting.Apply(artwork, target.Transform.Matrix(1, 1), receiver!.Matrix,
                            mockup.Lighting, mockup.SurfaceTexture, mockup.Masking, mockup.PhotoDepth);
                    if (artwork != view && artwork != texture) artwork.Dispose();
                }
                target.SmartObject = replacement; target.Pixels = view;
                if (layer.FilterSource != null) target.FilterSource = view;
                target.FilterPaddingX = target.FilterPaddingY = 0;
                if (layer.MaskLinked && layer.MaskTransform != null) target.PlaceMask(layer.MaskMatrix);
            }
            foreach (var layer in instances.Where(l => l.FilterSource != null)) RenderSmartFilters(candidate.Find(layer.Id)!, candidate);
            EnsureSmartBudget(candidate);
        }
        catch
        {
            replacement.Preview.Dispose();
            foreach (var layer in instances)
            {
                var target = candidate.Find(layer.Id)!;
                if (target.Mask != null && !ReferenceEquals(target.Mask, layer.Mask)) target.Mask.Dispose();
                if (target.SmartFilterMask != null && !ReferenceEquals(target.SmartFilterMask, layer.SmartFilterMask)) target.SmartFilterMask.Dispose();
                if (target.Pixels != null && !ReferenceEquals(target.Pixels, layer.Pixels) &&
                    !ReferenceEquals(target.Pixels, replacement.Preview) && !ReferenceEquals(target.Pixels, preview) &&
                    !ReferenceEquals(target.Pixels, visibleArtwork)) target.Pixels.Dispose();
            }
            if (visibleArtwork != null && visibleArtwork != visibleSource && visibleArtwork != preview) visibleArtwork.Dispose();
            if (!ReferenceEquals(preview, replacement.Preview)) preview.Dispose();
            throw;
        }
        Apply(name, () =>
        {
            foreach (var layer in instances)
            {
                var target = candidate.Find(layer.Id)!;
                layer.SmartObject = replacement; layer.Pixels = target.Pixels; layer.Mask = target.Mask; layer.VectorMask = target.VectorMask;
                layer.MaskTransform = target.MaskTransform;
                layer.SmartFilterMask = target.SmartFilterMask; layer.SmartFilterMaskX = target.SmartFilterMaskX; layer.SmartFilterMaskY = target.SmartFilterMaskY;
                layer.FilterSource = target.FilterSource; layer.FilterPaddingX = target.FilterPaddingX; layer.FilterPaddingY = target.FilterPaddingY; layer.Transform = target.Transform;
                if (AutoLayoutParent(layer) != null && layer.LayoutFrame == null && layer.SupportsLayoutImageFrame)
                    layer.Transform = layer.Transform with { Height = layer.Transform.Width / PhotoAspect(layer) };
            }
            foreach (var layer in instances) ReflowLayoutAncestors(layer);
        });
        InvalidateAll(); LayersChanged?.Invoke();
    }

    public Layer PlaceSmartObject(Document content, string name, SmartObjectLink? link = null, SKPoint? center = null,
        bool fit = true, bool enlargeToFit = false, ReadOnlyMemory<byte> originalSvg = default)
    {
        FinishText();
        var source = SmartObjectSource.Create(content, link: link, originalSvg: originalSvg); SKBitmap preview;
        try { preview = WorkingPreview(source.Preview); }
        catch { source.Preview.Dispose(); throw; }
        var scale = fit ? Math.Min((double)document.Width / source.Width, (double)document.Height / source.Height) : 1;
        if (!enlargeToFit) scale = Math.Min(1, scale);
        var point = center ?? new SKPoint(document.Width / 2f, document.Height / 2f);
        var width = source.Width * scale; var height = source.Height * scale;
        var layer = Layer.Raster(name, preview); layer.SmartObject = source;
        layer.Transform = new() { X = Math.Round(point.X - width / 2), Y = Math.Round(point.Y - height / 2), Width = width, Height = height };
        var candidate = document.Clone(); candidate.InsertAboveActive(layer);
        try { EnsureSmartBudget(candidate); }
        catch { if (!ReferenceEquals(preview, source.Preview)) preview.Dispose(); source.Preview.Dispose(); throw; }
        Apply(link == null ? "Place Embedded Smart Object" : "Place Linked Smart Object", () => document.InsertAboveActive(layer));
        EditingMask = false; InvalidateAll(); LayersChanged?.Invoke(); return layer;
    }

    /// <summary>Changes linkage without regenerating or modifying shared pixels.</summary>
    public void SetSmartObjectLink(SmartObjectSource expected, SmartObjectLink? link)
    {
        FinishText();
        var instances = document.AllLayers().Where(l => l.SmartObject?.Id == expected.Id).ToArray();
        if (instances.Length == 0 || instances.Any(l => !ReferenceEquals(l.SmartObject, expected)))
            throw new InvalidOperationException("The smart object changed; select its current revision.");
        if (instances.Any(PixelsLocked)) throw new InvalidOperationException("Unlock the smart object before changing its link.");
        var replacement = expected.WithLink(link); if (Equals(replacement.Link, expected.Link)) return;
        Apply(link == null ? "Embed Smart Object" : "Relink Smart Object", () => { foreach (var layer in instances) layer.SmartObject = replacement; });
        LayersChanged?.Invoke();
    }

    public Layer DuplicateSmartObjectIndependent(Layer layer)
    {
        if (document.Find(layer.Id) != layer || layer.SmartObject is not { } source) throw new ArgumentException("Select a smart object.");
        var independent = SmartObjectSource.Create(source.OpenDocument(), originalSvg: source.OriginalSvg);
        var copy = layer.Clone(newIds: true); copy.Name += " independent copy"; copy.SmartObject = independent;
        SKBitmap preview;
        try { preview = WorkingPreview(independent.Preview); }
        catch { independent.Preview.Dispose(); throw; }
        if (copy.FilterSource != null) copy.FilterSource = preview; else copy.Pixels = preview;
        var candidate = document.Clone(); candidate.InsertAboveActive(copy);
        try { EnsureSmartBudget(candidate); }
        catch { if (!ReferenceEquals(preview, independent.Preview)) preview.Dispose(); independent.Preview.Dispose(); throw; }
        Apply("New Smart Object via Copy", () =>
        {
            var siblings = document.SiblingsOf(layer.Id)!; siblings.Insert(siblings.IndexOf(layer) + 1, copy); document.SetActive(copy.Id);
        });
        InvalidateAll(); LayersChanged?.Invoke(); return copy;
    }

    private SKBitmap WorkingPreview(SKBitmap image) => Pixels.DepthOf(image) == document.WorkingDepth && Pixels.ProfileOf(image).Equals(document.Profile)
        ? image : Pixels.ConvertWorking(image, document.WorkingDepth, document.Profile);

    private static SKBitmap? ResizeSmartMask(SKBitmap? mask, SmartObjectSource before, SmartObjectSource after)
    {
        if (mask == null || before.Width == after.Width && before.Height == after.Height) return mask;
        // Masks are in the instance's source grid, while its placement stays unchanged.
        var resized = Pixels.NewMask(after.Width, after.Height);
        using var canvas = new SKCanvas(resized);
        canvas.DrawImage(Pixels.ImageOf(mask), new SKRect(0, 0, after.Width, after.Height), new SKSamplingOptions(SKFilterMode.Linear));
        return resized;
    }

    private static void EnsureSmartBudget(Document candidate)
    {
        if (candidate.RasterPixels() > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException($"The embedded content exceeds the document's {DocumentLimits.DocumentBudgetMegapixels} MP budget.");
    }

    public void ReloadEmbeddedContents(Document content)
    {
        FinishInteraction();
        if (IsModified) throw new InvalidOperationException("Save or discard these contents before reopening the parent version.");
        History.Clear(); History.BaseName = "Smart Object Contents";
        Restore(content.Clone()); Revision++; MarkEmbeddedSaved();
    }
}
