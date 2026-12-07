using System.Buffers;
using System.Numerics;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Owned rendered image and the separate missing-coverage plane. Neither incorporates guides.</summary>
public sealed class SceneCameraFrame(SKBitmap image, SKBitmap? missing, long missingPixels, bool original = false) : IDisposable
{
    public SKBitmap Image { get; } = image;
    public SKBitmap? Missing { get; } = missing;
    public long MissingPixels { get; } = missingPixels;
    public bool Original { get; } = original;
    public double MissingFraction => MissingPixels / ((double)Image.Width * Image.Height);
    public void Dispose() { Image.Dispose(); Missing?.Dispose(); }
}

/// <summary>Immutable source pixels and scene topology shared by all frames of one camera gesture.</summary>
public sealed class SceneCameraPlan : IDisposable
{
    public const int PreviewEdge = 760;
    public const int GestureEdge = 288;
    private readonly SceneCameraEffect effect;
    private readonly SKBitmap backdrop;
    private readonly SKBitmap? subject;
    private readonly Mesh backgroundMesh;
    private readonly Mesh? subjectMesh;
    private readonly Layer[] pinned;
    private readonly Layer[] models;
    private readonly Document original;
    private readonly bool fullBackdrop;
    private readonly float backgroundDepthScale;
    public float BackgroundDepthScale => backgroundDepthScale;
    public bool CanDrawPinnedSeparately => pinned.All(layer => layer.Blend == BlendMode.Normal && layer.BlendIf.IsIdentity);
    public bool HasPinned => pinned.Length != 0;

    internal SceneCameraPlan(Document document, SceneCameraEffect effect, int maxEdge, RenderOptions? options, CancellationToken cancellation)
    {
        original = document;
        this.effect = effect;
        var scale = Math.Min(1f, maxEdge / (float)Math.Max(document.Width, document.Height));
        var width = Math.Max(1, (int)Math.Round(document.Width * scale));
        var height = Math.Max(1, (int)Math.Round(document.Height * scale));
        var world = World(document, options);
        pinned = OverlayLayers(world);
        var overlays = pinned.Select(layer => layer.Id).ToHashSet();
        world.Layers.RemoveAll(layer => overlays.Contains(layer.Id));
        models = world.Layers.Where(layer => layer.SceneModel is { } model && model.Fits(world) && layer.Visible &&
            layer.Opacity > 0 && layer.FillOpacity > 0 && !layer.Clipped && layer.Blend == BlendMode.Normal &&
            layer.BlendIf.IsIdentity && layer.RenderMask() == null && layer.FilterSource == null &&
            layer.Effects == null && !layer.HasWarp).ToArray();
        if (models.Length > 0) world.Layers.RemoveAll(models.Contains);
        var subjectId = effect.Settings.SubjectLayer;
        if (effect.Settings.SelectedPixels && effect.SubjectSelection != null)
        {
            backdrop = Rasterize(world, width, height, scale);
            fullBackdrop = IncludesOpaqueBackdrop(backdrop);
            subject = Pixels.NewLike(backdrop, width, height);
            Split(backdrop, subject, effect.SubjectSelection, scale, cancellation);
        }
        else if (subjectId.HasValue)
        {
            var back = world.Clone();
            var front = world.Clone();
            var group = SubjectLayers(world, subjectId.Value);
            back.Layers.RemoveAll(layer => group.Contains(layer.Id));
            front.Layers.RemoveAll(layer => !group.Contains(layer.Id));
            backdrop = Rasterize(back, width, height, scale);
            fullBackdrop = IncludesOpaqueBackdrop(backdrop);
            subject = Rasterize(front, width, height, scale);
        }
        else
        {
            backdrop = Rasterize(world, width, height, scale);
            fullBackdrop = IncludesOpaqueBackdrop(backdrop);
        }
        var map = effect.BackgroundMap ?? effect.Map;
        backgroundDepthScale = ReferenceEquals(map, effect.Map) ? 1 : ScaleDepth(map, effect.Map, subject);
        var grid = scale < 1 ? 150 : 360;
        backgroundMesh = new Mesh(backdrop, map, document.Width, document.Height, grid, backgroundDepthScale, cancellation);
        if (subject != null) subjectMesh = new Mesh(subject, effect.Map, document.Width, document.Height, grid, 1, cancellation);
    }

    private SceneCameraPlan(SceneCameraPlan settled, CancellationToken cancellation)
    {
        effect = settled.effect;
        original = settled.original;
        pinned = settled.pinned;
        models = settled.models;
        fullBackdrop = settled.fullBackdrop;
        backgroundDepthScale = settled.backgroundDepthScale;
        var independentlyComposited = effect.Settings.SubjectLayer != null;
        var edge = independentlyComposited ? 240 : GestureEdge;
        var ratio = Math.Min(1f, edge / (float)Math.Max(settled.backdrop.Width, settled.backdrop.Height));
        var w = Math.Max(1, (int)Math.Round(settled.backdrop.Width * ratio));
        var h = Math.Max(1, (int)Math.Round(settled.backdrop.Height * ratio));
        backdrop = Reduce(settled.backdrop, w, h);
        subject = settled.subject == null ? null : Reduce(settled.subject, w, h);
        var grid = independentlyComposited ? 50 : 58;
        backgroundMesh = new Mesh(backdrop, effect.BackgroundMap ?? effect.Map, original.Width, original.Height, grid, backgroundDepthScale, cancellation);
        if (subject != null) subjectMesh = new Mesh(subject, effect.Map, original.Width, original.Height, grid, 1, cancellation);
    }

    private static SKBitmap Reduce(SKBitmap original, int w, int h)
    {
        var small = Pixels.NewLike(original, w, h);
        using var canvas = new SKCanvas(small);
        canvas.DrawImage(Pixels.ImageOf(original), new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear));
        return small;
    }

    public SceneCameraPlan ForGesture(CancellationToken cancellation) => new(this, cancellation);

    /// <summary>Camera output is already projected. Independent text at the top of the stack is in screen space too.</summary>
    public static Layer[] OverlayLayers(Document document)
    {
        var visible = document.Layers.Where(layer => layer.Visible && layer.Opacity > 0).ToArray();
        var restored = Array.FindIndex(visible, layer => layer.IsCameraRestoration);
        if (restored >= 0) return visible[restored..];
        var text = visible.Reverse()
            .TakeWhile(layer => layer.Text != null && layer.SmartMockup == null && !layer.Clipped).ToHashSet();
        return visible.Where(text.Contains).ToArray();
    }

    public static HashSet<Guid> SubjectLayers(Document document, Guid id)
    {
        var subject = document.Find(id);
        if (subject == null) return [];
        var receivers = Document.Flatten(new[] { subject }).Select(layer => layer.Id).ToHashSet();
        var group = new HashSet<Guid>();
        var clippedBaseIsObject = false;
        foreach (var layer in document.Layers)
        {
            var attached = layer.SmartMockup is { } mockup && receivers.Contains(mockup.Receiver);
            var member = receivers.Contains(layer.Id) || attached || layer.Clipped && clippedBaseIsObject;
            if (member) group.Add(layer.Id);
            if (!layer.Clipped) clippedBaseIsObject = member;
        }
        return group;
    }

    internal static Document World(Document document, RenderOptions? options = null)
    {
        var copy = document.Clone();
        copy.SceneCamera = null;
        // The camera owns temporary pixel buffers. The GPU compositor may warm inputs asynchronously.
        copy.CameraCpuSurface = true;
        if (options?.Overrides is { } overrides)
            ReplaceOverrides(copy.Layers, overrides);
        return copy;

        static void ReplaceOverrides(List<Layer> layers, Dictionary<Guid, Layer> overrides)
        {
            for (var i = 0; i < layers.Count; i++)
            {
                if (overrides.TryGetValue(layers[i].Id, out var replace)) layers[i] = replace.Clone();
                ReplaceOverrides(layers[i].Children, overrides);
            }
        }
    }

    private static SKBitmap Rasterize(Document doc, int width, int height, float scale)
    {
        var colors = Pixels.NewWorkingColor(width, height, doc.WorkingDepth, doc.Profile);
        DocumentRenderer.Render(doc, colors, colors.Info.Rect, new RenderView(scale, SKPoint.Empty));
        return colors;
    }

    private static unsafe void Split(SKBitmap back, SKBitmap subject, SKBitmap selection, float scale, CancellationToken cancellation)
    {
        using var scaled = Pixels.NewMask(back.Width, back.Height);
        using (var canvas = new SKCanvas(scaled))
        {
            canvas.Scale(scale);
            canvas.DrawImage(Pixels.ImageOf(selection), 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        }
        var scene = new PixelBuffer(back);
        var front = new PixelBuffer(subject);
        var coverage = (byte*)scaled.GetPixels();
        for (var y = 0; y < back.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < back.Width; x++)
            {
                var a = coverage[(long)y * scaled.RowBytes + x] / 255f;
                if (a <= 0) continue;
                var p = scene.Read(x, y);
                front.Write(x, y, p * a);
                scene.Write(x, y, p * (1 - a));
            }
        }
    }

    private static bool IncludesOpaqueBackdrop(SKBitmap source)
    {
        var pixels = new PixelBuffer(source);
        var good = 0;
        for (var y = 0; y < 24; y++)
        for (var x = 0; x < 24; x++)
        {
            if (pixels.Read(Math.Min((2 * x + 1) * source.Width / 48, source.Width - 1),
                Math.Min((2 * y + 1) * source.Height / 48, source.Height - 1)).A >= .97f) good++;
        }
        return good >= 24 * 24 * .70;
    }

    private static float ScaleDepth(MoGeMap separate, MoGeMap common, SKBitmap? subject)
    {
        if (subject == null) return 1;
        var foreground = new PixelBuffer(subject);
        var samples = new List<float>();
        for (var y = 1; y < 32; y++)
        for (var x = 1; x < 32; x++)
        {
            var u = x / 32f;
            var v = y / 32f;
            if (foreground.Read((int)(u * subject.Width), (int)(v * subject.Height)).A > .05f) continue;
            var a = SceneCameraProjection.SampleDepth(separate, u, v);
            var b = SceneCameraProjection.SampleDepth(common, u, v);
            if (a > 0 && b > 0) samples.Add(b / a);
        }
        if (samples.Count < 16) return 1;
        samples.Sort();
        return Math.Clamp(samples[samples.Count / 2], .25f, 4);
    }

    /// <summary>Renders the camera geometry with the already prepared colors and mesh. UI overlays are separate.</summary>
    public SceneCameraFrame Render(SceneCameraSettings settings, SKBitmap? fill, bool includeMissing, CancellationToken cancellation) =>
        Render(settings, fill, includeMissing, repair: false, cancellation);

    /// <summary>Renders the source image for AI restoration and its geometry repair mask.</summary>
    public SceneCameraFrame RenderForRepair(SceneCameraSettings settings, SKBitmap? fill, CancellationToken cancellation) =>
        Render(settings, fill, includeMissing: true, repair: true, cancellation);

    private unsafe SceneCameraFrame Render(SceneCameraSettings settings, SKBitmap? fill, bool includeMissing, bool repair,
        CancellationToken cancellation)
    {
        var w = backdrop.Width;
        var h = backdrop.Height;
        var missing = includeMissing ? Pixels.NewMask(w, h) : null;
        if (settings.Background.IsIdentity && settings.Subject.IsIdentity && settings.Scene.IsIdentity)
            return new(Rasterize(World(original), w, h, Math.Min(w / (float)original.Width, h / (float)original.Height)), missing, 0, original: true);
        var output = Pixels.NewLike(backdrop, w, h);
        try
        {
            var common = new SceneCameraProjection(effect.Map, original.Width, original.Height, settings.Scene);
            var bg = new SceneCameraProjection(effect.BackgroundMap ?? effect.Map, original.Width, original.Height, settings.Background, backgroundDepthScale);
            var obj = new SceneCameraProjection(effect.Map, original.Width, original.Height, settings.Subject);
            var potential = !fullBackdrop && (includeMissing || fill != null);
            using var ground = backgroundMesh.Project(bg, common, potential, repair, cancellation);
            using var front = subjectMesh?.Project(obj, common, potential, repair, cancellation);
            var groundPixels = new PixelBuffer(ground.Colors);
            var frontPixels = front == null ? default : new PixelBuffer(front.Colors);
            using var modelFrames = new ProjectedModels();
            if (models.Length > 0)
            {
                foreach (var layer in models)
                {
                    var model = layer.SceneModel!;
                    var pose = settings.SubjectLayer == layer.Id ? obj
                        : new SceneCameraProjection(effect.Map, original.Width, original.Height, new SceneCameraPose { Calibration = settings.Scene.Calibration });
                    modelFrames.Add(SceneModelRenderer.Render(model, original, w, h, w < PreviewEdge,
                        common, pose, PhotographerDepth, cancellation), (float)(layer.Opacity * layer.FillOpacity));
                }
            }
            var target = new PixelBuffer(output);
            var holes = missing == null ? null : (byte*)missing.GetPixels();
            var stride = missing?.RowBytes ?? 0;
            using var plate = fill == null ? null : PrepareFill(fill, settings, w, h);
            var fallback = plate == null ? default : new PixelBuffer(plate);
            var rotatesOrMoves = !(bg.OpticalOnly && obj.OpticalOnly && common.OpticalOnly);
            var band = Math.Clamp((int)MathF.Round(Math.Max(w, h) * .012f), 6, 14);
            long count = 0;
            if ((long)w * h >= 160_000)
                Parallel.For(0, h, new ParallelOptions { CancellationToken = cancellation }, BlendRow);
            else
                for (var y = 0; y < h; y++) BlendRow(y);
            return new(output, missing, count);

            float PhotographerDepth(int x, int y)
            {
                var a = front != null && frontPixels.Read(x,y).A > .04f ? front.Z(x,y) : 0;
                var b = groundPixels.Read(x,y).A > .04f ? ground.Z(x,y) : 0;
                return a <= 0 ? b : b <= 0 ? a : Math.Min(a,b);
            }

            bool InsideDepthEdge(Surface surface, PixelBuffer pixels, int x, int y, bool isSubject)
            {
                var z = surface.Z(x, y);
                return z > 0 && (Towards(band, 0) || Towards(-band, 0) || Towards(0, band) || Towards(0, -band));

                bool Towards(int dx, int dy)
                {
                    var nx = x + dx;
                    var ny = y + dy;
                    if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) return false;
                    var next = surface.Z(nx, ny);
                    var gap = next <= 0 && (fullBackdrop || surface.MayBeMissing(nx, ny));
                    var silhouette = isSubject && pixels.Read(nx, ny).A < .15f;
                    if (!gap && !silhouette && next <= z * 1.075f) return false;
                    // Compare the slope on the interior side to distinguish a step from tilted geometry.
                    var ix = x - dx;
                    var iy = y - dy;
                    if ((uint)ix >= (uint)w || (uint)iy >= (uint)h) return true;
                    var inside = surface.Z(ix, iy);
                    return inside <= 0 || Math.Abs(inside - z) <= z * .027f;
                }
            }

            void BlendRow(int y)
            {
                cancellation.ThrowIfCancellationRequested();
                var missingCount = 0;
                for (var x = 0; x < w; x++)
                {
                    var b = groundPixels.Read(x, y);
                    var a = front == null ? default : frontPixels.Read(x, y);
                    var frontOnTop = front != null && a.A > .001f;
                    if (frontOnTop && b.A > .001f && (front!.Transformed || ground.Transformed))
                    {
                        var at = front.Z(x, y);
                        var behind = ground.Z(x, y);
                        if (behind > 0 && at > 0 && behind < at * .96f)
                        {
                            (a, b) = (b, a);
                            frontOnTop = false;
                        }
                    }
                    var color = a.A <= 0 ? b : b.A <= 0 || a.A >= 1 ? a : a + b * (1 - a.A);
                    var expectsCoverage = fullBackdrop || ground.MayBeMissing(x, y) || front?.MayBeMissing(x, y) == true;
                    var uncovered = repair && expectsCoverage && color.A < .965f;
                    if (plate != null && color.A < .995f && expectsCoverage)
                        color += fallback.Read(x, y) * (1 - color.A);
                    if (models.Length > 0) color = modelFrames.Composite(x,y,color);
                    target.Write(x, y, color);
                    var isMissing = expectsCoverage && color.A < .965f;
                    if (repair && rotatesOrMoves && !uncovered && !isMissing)
                    {
                        var visible = frontOnTop ? front! : ground;
                        var pixels = frontOnTop ? frontPixels : groundPixels;
                        uncovered = visible.NeedsRepair(x, y) ||
                            (pixels.Read(x, y).A > .5f && InsideDepthEdge(visible, pixels, x, y, frontOnTop));
                    }
                    if (isMissing || uncovered)
                    {
                        missingCount++;
                        if (holes != null) holes[(long)y * stride + x] = 255;
                    }
                }
                if (missingCount != 0) Interlocked.Add(ref count, missingCount);
            }
        }
        catch { output.Dispose(); missing?.Dispose(); throw; }
    }

    private sealed class ProjectedModels : IDisposable
    {
        private readonly List<(SceneModelRaster Surface, PixelBuffer Pixels, float Opacity)> layers = [];

        public void Add(SceneModelRaster image, float opacity) => layers.Add((image, new(image.Pixels), opacity));

        public PixelValue Composite(int x, int y, PixelValue backdrop)
        {
            foreach (var layer in layers)
            {
                var rect = layer.Surface.Bounds;
                if (x < rect.Left || x >= rect.Right || y < rect.Top || y >= rect.Bottom) continue;
                var p = layer.Pixels.Read(x - rect.Left, y - rect.Top) * layer.Opacity;
                if (p.A > 0) backdrop = p + backdrop * (1 - p.A);
            }
            return backdrop;
        }

        public void Dispose()
        {
            foreach (var layer in layers) layer.Surface.Dispose();
        }
    }

    private SKBitmap PrepareFill(SKBitmap image, SceneCameraSettings settings, int w, int h)
    {
        var plate = Pixels.NewLike(backdrop, w, h);
        var scale = Math.Max(w / (float)image.Width, h / (float)image.Height) * settings.FillScale;
        var size = new SKSize(scale * image.Width, scale * image.Height);
        var left = (w - size.Width) / 2 + settings.FillX * w;
        var top = (h - size.Height) / 2 + settings.FillY * h;
        using var canvas = new SKCanvas(plate);
        canvas.DrawImage(Pixels.ImageOf(image), new SKRect(left, top, left + size.Width, top + size.Height),
            new SKSamplingOptions(SKFilterMode.Linear));
        return plate;
    }

    public SKBitmap RenderPinnedDisplay(Composa.ColorManagement.RgbProfile display)
    {
        var world = World(original);
        world.Layers.Clear();
        world.Layers.AddRange(pinned);
        var overlay = Pixels.NewWorkingColor(backdrop.Width, backdrop.Height, ColorDepth.Eight, display);
        DocumentRenderer.Render(world, overlay, overlay.Info.Rect, new RenderView(backdrop.Width / (float)original.Width, SKPoint.Empty));
        return overlay;
    }

    public static SKBitmap DisplayGesture(SceneCameraFrame frame, Composa.ColorManagement.RgbProfile display, bool showMissing)
    {
        var output = Pixels.NewWorkingColor(frame.Image.Width, frame.Image.Height, ColorDepth.Eight, display);
        using (var canvas = new SKCanvas(output)) canvas.DrawImage(Pixels.ImageOf(frame.Image), 0, 0);
        if (showMissing) MarkGestureCoverage(output, frame);
        return output;
    }

    public static void MarkGestureCoverage(SKBitmap bitmap, SceneCameraFrame frame)
    {
        if (frame.Missing is not { } mask || frame.MissingPixels == 0) return;
        using var canvas = new SKCanvas(bitmap);
        using var tint = SKColorFilter.CreateBlendMode(new SKColor(230, 47, 161, 158), SKBlendMode.SrcIn);
        using var paint = new SKPaint { ColorFilter = tint };
        canvas.DrawImage(Pixels.ImageOf(mask), 0, 0, paint);
    }

    /// <summary>The camera image below the live canvas-anchored layers.</summary>
    public Document Presentation(SceneCameraFrame frame)
    {
        var proxy = World(original);
        if (frame.Original) return proxy;
        proxy.Selection = null;
        proxy.Layers.Clear();
        var camera = Layer.Raster("Camera projection", frame.Image);
        camera.Transform = LayerTransform.Identity(original.Width, original.Height);
        proxy.Layers.Add(camera);
        proxy.Layers.AddRange(pinned);
        return proxy;
    }

    public void Dispose()
    {
        backgroundMesh.Dispose();
        subjectMesh?.Dispose();
        backdrop.Dispose();
        subject?.Dispose();
    }

    private sealed class Surface(SKBitmap colors, float[]? depth, Mesh mesh, bool transformed = false, float lens = 1,
        byte[]? potential = null, byte[]? repair = null) : IDisposable
    {
        public SKBitmap Colors { get; } = colors;
        public bool Transformed { get; } = transformed;
        public bool MayBeMissing(int x, int y) => potential != null && potential[y * Colors.Width + x] != 0;
        public bool NeedsRepair(int x, int y) => repair != null && repair[y * Colors.Width + x] != 0;
        public float Z(int x, int y)
        {
            if (depth != null) return depth[y * Colors.Width + x];
            var sx = (x + .5f - Colors.Width * .5f) / lens + Colors.Width * .5f;
            var sy = (y + .5f - Colors.Height * .5f) / lens + Colors.Height * .5f;
            return mesh.SampleAtPixel(sx, sy);
        }
        public void Dispose()
        {
            if (depth != null) ArrayPool<float>.Shared.Return(depth);
            if (potential != null) ArrayPool<byte>.Shared.Return(potential);
            if (repair != null) ArrayPool<byte>.Shared.Return(repair);
            // Projected colors are scratch owned by the rendering plan.
        }
    }

    private sealed class Mesh : IDisposable
    {
        private readonly SKBitmap pixels;
        private readonly MoGeMap depth;
        private readonly RgbGuidedDepth? depthGuide;
        private readonly float scale;
        private readonly int width;
        private readonly int height;
        private readonly int nx;
        private readonly int ny;
        private readonly Sample[] coordinates;
        private readonly float depthScale;
        private SKBitmap? scratch;

        private readonly record struct Sample(float X, float Y, float Z);
        private readonly record struct Vertex(float X, float Y, float InvZ, float U, float V)
        {
            public bool Valid => InvZ > 0;
        }

        public Mesh(SKBitmap pixels, MoGeMap depth, int width, int height, int grid, float depthScale, CancellationToken cancellation)
        {
            this.pixels = pixels; this.depth = depth; this.depthScale = depthScale;
            this.width = width; this.height = height;
            if (depth.Width < pixels.Width || depth.Height < pixels.Height)
                depthGuide = new(pixels, depth, cancellation);
            scale = Math.Min(pixels.Width / (float)width, pixels.Height / (float)height);
            var coverage = Pixels.ContentBounds(pixels);
            var gridX = Math.Max(1, Math.Min(grid, Math.Min(depth.Width, pixels.Width)));
            var gridY = Math.Max(1, Math.Min(grid, Math.Min(depth.Height, pixels.Height)));
            var left = Math.Max(coverage.Left - 2, 0) * gridX / pixels.Width;
            var top = Math.Max(coverage.Top - 2, 0) * gridY / pixels.Height;
            var right = (int)MathF.Ceiling(Math.Min(coverage.Right + 2, pixels.Width) * gridX / (float)pixels.Width);
            var bottom = (int)MathF.Ceiling(Math.Min(coverage.Bottom + 2, pixels.Height) * gridY / (float)pixels.Height);
            nx = Math.Max(1, right - left);
            ny = Math.Max(1, bottom - top);
            coordinates = new Sample[(nx + 1) * (ny + 1)];
            for (var y = 0; y <= ny; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (var x = 0; x <= nx; x++)
                {
                    var u = (left + x) / (float)gridX;
                    var v = (top + y) / (float)gridY;
                    coordinates[y * (nx + 1) + x] = new(u * width, v * height,
                        DepthAt(u, v));
                }
            }
            DespeckleMeshCoordinates(cancellation);
        }

        private void DespeckleMeshCoordinates(CancellationToken cancellation)
        {
            if (nx < 2 || ny < 2) return;
            var stride = nx + 1;
            var previous = new float[coordinates.Length];
            for (var pass = 0; pass < 2; pass++)
            {
                for (var i = 0; i < coordinates.Length; i++) previous[i] = coordinates[i].Z;
                for (var y = 1; y < ny; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (var x = 1; x < nx; x++)
                    {
                        var i = y * stride + x;
                        var center = previous[i];
                        var up = previous[i - stride];
                        var down = previous[i + stride];
                        var left = previous[i - 1];
                        var right = previous[i + 1];
                        if (SameDepthLayer(up, down) && !SameDepthLayer(center, up) &&
                            (!SameDepthLayer(center, left) || !SameDepthLayer(center, right)))
                            coordinates[i] = coordinates[i] with { Z = MergeDepth(up, down) };
                        else if (SameDepthLayer(left, right) && !SameDepthLayer(center, left) &&
                            (!SameDepthLayer(center, up) || !SameDepthLayer(center, down)))
                            coordinates[i] = coordinates[i] with { Z = MergeDepth(left, right) };
                    }
                }
            }

            static bool SameDepthLayer(float a, float b)
            {
                if (!HasDepth(a) || !HasDepth(b)) return !HasDepth(a) && !HasDepth(b);
                return Math.Max(a, b) <= Math.Min(a, b) * 1.16f;
            }

            static bool HasDepth(float z) => z > 0 && float.IsFinite(z);
            static float MergeDepth(float a, float b) => HasDepth(a) && HasDepth(b) ? .5f * (a + b) : 0;
        }

        public float SampleAtPixel(float x, float y) =>
            DepthAt(x / pixels.Width, y / pixels.Height);

        private float DepthAt(float u, float v) =>
            (depthGuide?.At(depth, u, v) ?? SceneCameraProjection.SampleDepth(depth, u, v)) * depthScale;

        public void Dispose() => scratch?.Dispose();

        public Surface Project(SceneCameraProjection local, SceneCameraProjection world, bool trackDiscontinuities, bool trackRepair, CancellationToken cancellation)
        {
            if (local.Identity && world.Identity) return new(pixels, null, this);
            var output = scratch ??= Pixels.NewLike(pixels, pixels.Width, pixels.Height);
            output.Erase(SKColors.Transparent);
            var focalFactor = local.DestinationFocal / local.SourceFocal;
            if (local.OpticalOnly && world.OpticalOnly)
            {
                var ratio = focalFactor * world.DestinationFocal / world.SourceFocal;
                using var canvas = new SKCanvas(output);
                canvas.Scale(ratio, ratio, pixels.Width * .5f, pixels.Height * .5f);
                canvas.DrawImage(Pixels.ImageOf(pixels), 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
                return new(output, null, this, transformed: true, lens: ratio);
            }
            var length = checked(pixels.Width * pixels.Height);
            var buffer = ArrayPool<float>.Shared.Rent(length);
            Array.Clear(buffer, 0, length);
            var potential = trackDiscontinuities ? ArrayPool<byte>.Shared.Rent(length) : null;
            if (potential != null) Array.Clear(potential, 0, length);
            var repair = trackRepair ? ArrayPool<byte>.Shared.Rent(length) : null;
            if (repair != null) Array.Clear(repair, 0, length);
            var lensArea = focalFactor * world.DestinationFocal / world.SourceFocal;
            lensArea *= lensArea;
            var source = new PixelBuffer(pixels);
            var result = new PixelBuffer(output);
            var projected = ArrayPool<Vertex>.Shared.Rent(coordinates.Length);
            try
            {
                for (var i = 0; i < coordinates.Length; i++) projected[i] = Projection(coordinates[i]);
                for (var row = 0; row < ny; row++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (var col = 0; col < nx; col++)
                    {
                        var i = row * (nx + 1) + col;
                        var j = i + nx + 1;
                        Triangle(i, i + 1, j + 1);
                        Triangle(i, j + 1, j);
                    }
                }
                return new(output, buffer, this, transformed: true, potential: potential, repair: repair);
            }
            catch
            {
                ArrayPool<float>.Shared.Return(buffer);
                if (potential != null) ArrayPool<byte>.Shared.Return(potential);
                if (repair != null) ArrayPool<byte>.Shared.Return(repair);
                throw;
            }
            finally { ArrayPool<Vertex>.Shared.Return(projected); }

            Vertex Projection(Sample sample)
            {
                if (sample.Z <= 0) return default;
                var p = local.Transform(local.BackProject(sample.X, sample.Y, sample.Z));
                p = world.Transform(p);
                if (!(p.Z > .0001f)) return default;
                var image = local.ImageThrough(world, p);
                return new(image.X * scale, image.Y * scale, 1 / p.Z, sample.X * scale, sample.Y * scale);
            }

            void Triangle(int ia, int ib, int ic)
            {
                var a = coordinates[ia];
                var b = coordinates[ib];
                var c = coordinates[ic];
                var near = Math.Min(a.Z, Math.Min(b.Z, c.Z));
                var far = Math.Max(a.Z, Math.Max(b.Z, c.Z));
                if (near > 0 && far <= near * 1.16f)
                {
                    Draw(projected[ia], projected[ib], projected[ic]);
                    return;
                }
                // On a transparent source only claim a possible gap inside its observed alpha support.
                if (potential != null && near > 0) Draw(projected[ia], projected[ib], projected[ic], coverageOnly: true);
                // Partition an interrupted triangle in its SOURCE coordinates. Each fragment
                // projects with its own corner's depth, so opposite sides of a boundary never stretch across it.
                var x = (a.X + b.X + c.X) / 3;
                var y = (a.Y + b.Y + c.Y) / 3;
                Cut(a, b, c); Cut(b, c, a); Cut(c, a, b);
                void Cut(Sample p, Sample q, Sample r)
                {
                    if (p.Z <= 0) return;
                    var corner = Projection(p);
                    var m = Projection(new(x, y, p.Z));
                    var edge = near > 0 && p.Z <= near * 1.075f;
                    Draw(corner, Projection(new((p.X + q.X) / 2, (p.Y + q.Y) / 2, p.Z)), m, depthEdge: edge);
                    Draw(corner, m, Projection(new((p.X + r.X) / 2, (p.Y + r.Y) / 2, p.Z)), depthEdge: edge);
                }
            }

            void Draw(Vertex a, Vertex b, Vertex c, bool coverageOnly = false, bool depthEdge = false)
            {
                if (!a.Valid || !b.Valid || !c.Valid) return;
                var abx = b.X - a.X; var aby = b.Y - a.Y;
                var acx = c.X - a.X; var acy = c.Y - a.Y;
                var determinant = abx * acy - aby * acx;
                if (MathF.Abs(determinant) < 1e-6f) return;
                var distorted = repair != null && !coverageOnly && (depthEdge ||
                    SceneCameraProjection.ExcessiveStretch(b.U - a.U, b.V - a.V, c.U - a.U, c.V - a.V,
                        abx, aby, acx, acy, determinant, lensArea));
                var inv = 1 / determinant;
                var x0 = (int)Math.Clamp(MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X))), 0, result.Width);
                var y0 = (int)Math.Clamp(MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y))), 0, result.Height);
                var x1 = (int)Math.Clamp(MathF.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))), 0, result.Width);
                var y1 = (int)Math.Clamp(MathF.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))), 0, result.Height);
                for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                {
                    var px = x + .5f - a.X;
                    var py = y + .5f - a.Y;
                    var j = (px * acy - py * acx) * inv;
                    var k = (abx * py - aby * px) * inv;
                    var i = 1 - j - k;
                    if (i < -.00002f || j < -.00002f || k < -.00002f) continue;
                    i *= a.InvZ; j *= b.InvZ; k *= c.InvZ;
                    var inverseZ = i + j + k;
                    var z = 1 / inverseZ;
                    var offset = y * result.Width + x;
                    if (!coverageOnly && buffer[offset] > 0 && buffer[offset] <= z) continue;
                    var u = (i * a.U + j * b.U + k * c.U) * z;
                    var v = (i * a.V + j * b.V + k * c.V) * z;
                    var sample = Bilinear(source, u, v);
                    if (coverageOnly)
                    {
                        if (sample.A > .97f) potential![offset] = 255;
                        continue;
                    }
                    if (sample.A <= .001f) continue;
                    result.Write(x, y, sample);
                    buffer[offset] = z;
                    if (repair != null) repair[offset] = distorted ? (byte)255 : (byte)0;
                }
            }
        }

        private static PixelValue Bilinear(PixelBuffer source, float u, float v)
        {
            var x = Math.Clamp(u - .5f, 0, source.Width - 1);
            var y = Math.Clamp(v - .5f, 0, source.Height - 1);
            var ix = (int)x; var iy = (int)y;
            var jx = Math.Min(ix + 1, source.Width - 1);
            var jy = Math.Min(iy + 1, source.Height - 1);
            var t = x - ix; var s = y - iy;
            var a = source.Read(ix, iy); var b = source.Read(jx, iy);
            var c = source.Read(ix, jy); var d = source.Read(jx, jy);
            return (a + (b - a) * t) * (1 - s) + (c + (d - c) * t) * s;
        }
    }
}

public static class SceneCameraRenderer
{
    public static SceneCameraPlan Prepare(Document document, SceneCameraEffect effect, bool interactive,
        CancellationToken cancellation = default, RenderOptions? options = null) =>
        new(document, effect, interactive ? SceneCameraPlan.PreviewEdge : Math.Max(document.Width, document.Height), options, cancellation);

    public static SKPoint? ProjectAnchor(SceneCameraEffect effect, SceneCameraTarget target, float backgroundDepthScale = 1)
    {
        var pose = effect.Settings.For(target);
        var original = new SKPoint(pose.Anchor.X * effect.Width, pose.Anchor.Y * effect.Height);
        var common = new SceneCameraProjection(effect.Map, effect.Width, effect.Height, effect.Settings.Scene);
        if (target == SceneCameraTarget.Scene) return common.Project(original, common.AnchorDepth);
        var map = target == SceneCameraTarget.Background ? effect.BackgroundMap ?? effect.Map : effect.Map;
        var local = new SceneCameraProjection(map, effect.Width, effect.Height, pose,
            target == SceneCameraTarget.Background ? backgroundDepthScale : 1);
        return local.ProjectThrough(common, original, local.AnchorDepth);
    }

    public static SKBitmap ExportMissing(Document document, CancellationToken cancellation = default)
    {
        if (document.SceneCamera is not { HasMotion: true } effect || !effect.Fits(document))
            return Pixels.NewMask(document.Width, document.Height);
        using var plan = Prepare(document, effect, interactive: false, cancellation);
        using var frame = plan.Render(effect.Settings, effect.Fill, includeMissing: true, cancellation);
        return frame.Missing!.Copy();
    }
}
