using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Composa.Rendering;

internal readonly record struct GpuCompositeLayer(SKBitmap? Pixels, SKRectI Sample, SKPointI Destination,
    byte Opacity = 255, SKBitmap? Mask = null, byte[]? ColorTable = null, GpuCompositeBlend Blend = GpuCompositeBlend.Normal);

internal enum GpuCompositeBlend { Normal, Screen, Multiply }

internal sealed unsafe partial class OpenClDevice
{
    internal const int MaxCompositeBytes = 64 * 1024 * 1024;
    private const ulong MaxCompositeInputBytes = 96 * 1024 * 1024;
    private const int MaxCompositeInputs = 128;
    private const ulong LocalUploadBytes = 8 * 1024 * 1024;
    private const int UploadGrid = 128;

    private sealed record Plane(SKBitmap Pixels, SKImage? Generation, SKRectI Sample)
    {
        public ulong Bytes(SKRectI rect) => (ulong)rect.Width * (ulong)rect.Height * (ulong)Pixels.BytesPerPixel;

        public bool IsCurrent => !Rendering.Pixels.IsLive(Pixels) && ReferenceEquals(Generation, Rendering.Pixels.ImageOf(Pixels));
    }

    private sealed record Upload(WeakReference<SKImage> Generation, SKRectI Rect, nint Buffer, ulong Bytes);
    private readonly List<Upload> compositeInputs = [];
    private ulong compositeInputBytes;
    private int uploadGeneration;
    private bool warmingComposite;
    private DeviceBuffer compositeResult, compositeBackdrop, compositeInput, compositeMask, compositeTable;
    private void* compositeReadback;
    private nuint compositeReadbackBytes;

    private readonly record struct CompositeStep(GpuCompositeLayer Layer, Plane? Color, Plane? Mask)
    {
        public static CompositeStep Prepare(GpuCompositeLayer layer) => new(layer, Capture(layer.Pixels, layer.Sample), Capture(layer.Mask, layer.Sample));

        private static Plane? Capture(SKBitmap? pixels, SKRectI sample) => pixels == null ? null : new(pixels, Pixels.IsLive(pixels) ? null : Pixels.ImageOf(pixels), sample);
    }

    // Geometry is relative to the result buffer. Different output regions may share a result if
    // their complete list of sampled input regions and relative destinations is identical.
    private sealed record CompositeKey(WeakReference<SKImage>? Color, WeakReference<SKImage>? Mask,
        SKRectI Source, SKPointI Destination, byte Opacity, byte[]? ColorTable, GpuCompositeBlend Blend)
    {
        public CompositeKey(CompositeStep step) : this(Weak(step.Color), Weak(step.Mask), step.Layer.Sample,
            step.Layer.Destination, step.Layer.Opacity, step.Layer.ColorTable, step.Layer.Blend) { }

        public bool Matches(CompositeStep step) => Matches(step, Source, Destination);

        public bool Matches(CompositeStep step, SKRectI source, SKPointI destination) => Same(Color, step.Color) && Same(Mask, step.Mask)
            && source == step.Layer.Sample && destination == step.Layer.Destination && Opacity == step.Layer.Opacity
            && ReferenceEquals(ColorTable, step.Layer.ColorTable) && Blend == step.Layer.Blend;

        private static WeakReference<SKImage>? Weak(Plane? plane) => plane?.Generation is { } image ? new(image) : null;
        private static bool Same(WeakReference<SKImage>? key, Plane? plane) => plane == null
            ? key == null : key != null && key.TryGetTarget(out var image) && ReferenceEquals(image, plane.Generation);
    }

    private readonly record struct CompositeGrid(SKSizeI Size, SKColorType ColorType);
    private CompositeGrid lastGrid, backdropGrid;
    private SKRectI? backdropRegion;
    private CompositeKey[] lastFrame = [], lastBackdrop = [];
    private long uploadedBytes, readbackBytes, compositeDispatches, backdropHits, frameHits;

    internal (ulong RetainedInputBytes, ulong InputLimit, ulong DeviceBytes, ulong DeviceLimit, long UploadedBytes, long ReadbackBytes,
        long Dispatches, long BackdropHits, long FrameHits) CompositeCacheState()
    {
        lock (gate)
            return (compositeInputBytes, CompositeInputLimit, compositeInputBytes + (ulong)compositeResult.Capacity
                + (ulong)compositeBackdrop.Capacity + (ulong)compositeInput.Capacity + (ulong)compositeMask.Capacity
                + (ulong)compositeTable.Capacity, workingBytes, uploadedBytes, readbackBytes, compositeDispatches, backdropHits, frameHits);
    }

    internal bool TryComposite(SKBitmap destination, SKRectI area, IReadOnlyList<GpuCompositeLayer> layers, bool retainInputs, SKRectI? region = null, bool preferCpuWhenCold = false)
    {
        var bytes = (ulong)area.Width * (ulong)area.Height * (ulong)destination.BytesPerPixel;
        if (bytes == 0 || bytes > MaxCompositeBytes || bytes > maxAllocation || bytes * 2 > workingBytes
            || layers.Count == 0 || !Monitor.TryEnter(gate)) return false;
        try
        {
            if (disposed) return false;
            var grid = new CompositeGrid(new(area.Width, area.Height), destination.ColorType);
            var steps = new CompositeStep[layers.Count];
            var immutablePrefix = steps.Length;
            for (var i = 0; i < steps.Length; i++)
            {
                var step = CompositeStep.Prepare(layers[i]);
                if (step.Color is { Generation: null } || step.Mask is { Generation: null })
                    immutablePrefix = Math.Min(immutablePrefix, i);
                steps[i] = step;
            }
            var matching = retainInputs && grid == lastGrid ? PrefixLength(lastFrame, steps) : 0;
            if (matching == steps.Length && matching == lastFrame.Length)
            {
                ReadComposite(compositeResult.Handle, destination, area, (nuint)bytes);
                frameHits++;
                return true;
            }

            var keepBackdrop = retainInputs && bytes * 2 + 2 * 65536 <= workingBytes / 4;
            SKRectI? crop = null;
            var start = 0;
            if (keepBackdrop && backdropGrid.ColorType == grid.ColorType)
            {
                if (backdropRegion is { } previous && region is { } current && previous.Contains(current))
                {
                    var clip = new SKRectI(current.Left - previous.Left, current.Top - previous.Top,
                        current.Right - previous.Left, current.Bottom - previous.Top);
                    start = CroppedPrefixLength(lastBackdrop, steps, clip);
                    if (start > 0 && previous != current) crop = clip;
                }
                else if (region == null && backdropRegion == null && backdropGrid == grid &&
                    PrefixLength(lastBackdrop, steps) == lastBackdrop.Length) start = lastBackdrop.Length;
            }
            var checkpoint = keepBackdrop && crop == null ? Math.Min(layers.Count - 1, Math.Max(start, matching)) : 0;
            if (start == 0 && checkpoint == 0 && keepBackdrop) checkpoint = layers.Count - 1;
            checkpoint = Math.Min(checkpoint, immutablePrefix);

            // A changed top layer or a small local render can stream the missing regions.
            // Larger cold input sets are warmed in the background while the CPU draws this frame.
            var colors = new Upload?[steps.Length];
            var masks = new Upload?[steps.Length];
            ulong missingBytes = 0;
            ulong largestColor = 0, largestMask = 0, largestTable = 0;
            for (var i = start; i < steps.Length; i++)
            {
                Locate(steps[i].Color, colors, i, ref largestColor);
                Locate(steps[i].Mask, masks, i, ref largestMask);
                largestTable = Math.Max(largestTable, (ulong)(steps[i].Layer.ColorTable?.Length ?? 0));
            }
            if (retainInputs && missingBytes > (preferCpuWhenCold ? 0 : LocalUploadBytes))
            {
                WarmCompositeInputs(steps, start);
                return false;
            }

            ulong retainedCapacity = Capacity(bytes, compositeResult) + (keepBackdrop ? Capacity(bytes, compositeBackdrop) : 0)
                + Capacity(largestColor, compositeInput) + Capacity(largestMask, compositeMask) + Capacity(largestTable, compositeTable);
            if (retainedCapacity + compositeInputBytes > workingBytes || Math.Max(largestColor, largestMask) > maxAllocation) return false;

            var inputLimit = Math.Min(workingBytes - retainedCapacity, CompositeInputLimit);
            lastFrame = [];
            if (start == 0) lastBackdrop = [];
            if (!keepBackdrop) Clear(ref compositeBackdrop);
            var result = Reserve(ref compositeResult, (nuint)bytes);
            if (start > 0)
            {
                if (crop is { } clipped)
                    CopyCompositeRegion(compositeBackdrop.Handle, result, backdropGrid.Size.Width, clipped, destination.BytesPerPixel);
                else
                    CopyCompositeBuffer(compositeBackdrop.Handle, result, (nuint)bytes);
                backdropHits++;
            }
            else Zero(result, (nuint)bytes);

            Arg(composite, 1, result);
            Arg(composite, 3, area.Width);
            Arg(composite, 6, destination.ColorType == SKColorType.RgbaF32 ? 1 : 0);
            for (var i = start; i < steps.Length; i++)
            {
                var step = steps[i];
                var layer = step.Layer;
                if (step.Color != null)
                {
                    var color = Input(step.Color, colors[i], ref compositeInput, retainInputs ? inputLimit : 0);
                    var mask = step.Mask == null ? default : Input(step.Mask, masks[i], ref compositeMask, retainInputs ? inputLimit : 0);
                    Arg(composite, 0, color.Buffer);
                    Arg(composite, 2, layer.Sample.Width);
                    Arg(composite, 4, layer.Destination.X); Arg(composite, 5, layer.Destination.Y);
                    Arg(composite, 7, color.Stride); Arg(composite, 8, color.Offset);
                    Arg(composite, 9, mask.Buffer); Arg(composite, 10, mask.Stride); Arg(composite, 11, mask.Offset);
                    Arg(composite, 12, (int)layer.Opacity); Arg(composite, 13, (int)layer.Blend);
                    Dispatch(composite, (nuint)layer.Sample.Width * (nuint)layer.Sample.Height);
                }
                else
                {
                    var table = layer.ColorTable!;
                    var buffer = Reserve(ref compositeTable, (nuint)table.Length);
                    fixed (byte* pointer = table) WriteBuffer(buffer, (nuint)table.Length, (nint)pointer);
                    Arg(compositeAdjust, 0, result); Arg(compositeAdjust, 1, buffer);
                    Dispatch(compositeAdjust, (nuint)area.Width * (nuint)area.Height);
                }
                compositeDispatches++;
                if (i + 1 == checkpoint)
                {
                    CopyCompositeBuffer(result, Reserve(ref compositeBackdrop, (nuint)bytes), (nuint)bytes);
                    lastBackdrop = Keys(steps.AsSpan(0, checkpoint));
                    backdropRegion = region;
                    backdropGrid = grid;
                }
            }
            ReadComposite(result, destination, area, (nuint)bytes);
            lastGrid = grid;
            // Mutable preview planes are transferred synchronously while their caller owns them.
            // Neither a buffer nor a complete frame containing live pixels is reused.
            if (retainInputs && immutablePrefix == steps.Length) lastFrame = Keys(steps);
            return true;

            void Locate(Plane? plane, Upload?[] destination, int index, ref ulong largest)
            {
                if (plane == null) return;
                if (retainInputs && FindUpload(plane) is { } upload)
                {
                    destination[index] = upload;
                    return;
                }
                var size = plane.Bytes(plane.Sample);
                largest = Math.Max(largest, size);
                missingBytes += size;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OutOfMemoryException)
        {
            Trace.WriteLine($"OpenCL compositor fell back to CPU: {error.Message}");
            ClearCompositeInputs();
            if (error is ClFailure { Fatal: true }) Dispose();
            return false;
        }
        finally { Monitor.Exit(gate); }
    }

    private ulong Capacity(ulong bytes, DeviceBuffer buffer)
    {
        if (bytes <= buffer.Capacity) return (ulong)buffer.Capacity;
        var aligned = (bytes + 65535) & ~65535UL;
        return aligned <= maxAllocation ? aligned : bytes;
    }

    private static int PrefixLength(CompositeKey[] keys, CompositeStep[] steps)
    {
        var index = 0;
        while (index < keys.Length && index < steps.Length && keys[index].Matches(steps[index])) index++;
        return index;
    }

    private static int CroppedPrefixLength(CompositeKey[] keys, CompositeStep[] steps, SKRectI clip)
    {
        var index = 0;
        foreach (var key in keys)
        {
            var source = key.Source;
            var target = key.Destination;
            if (key.ColorTable == null)
            {
                var old = new SKRectI(target.X, target.Y, target.X + source.Width, target.Y + source.Height);
                var visible = SKRectI.Intersect(old, clip);
                if (visible.IsEmpty) continue;
                source = new(source.Left + visible.Left - old.Left, source.Top + visible.Top - old.Top,
                    source.Right + visible.Right - old.Right, source.Bottom + visible.Bottom - old.Bottom);
                target = new(visible.Left - clip.Left, visible.Top - clip.Top);
            }
            if (index >= steps.Length || !key.Matches(steps[index], source, target)) return 0;
            index++;
        }
        return index;
    }

    private static CompositeKey[] Keys(ReadOnlySpan<CompositeStep> steps)
    {
        var keys = new CompositeKey[steps.Length];
        for (var i = 0; i < keys.Length; i++) keys[i] = new(steps[i]);
        return keys;
    }

    private (nint Buffer, int Stride, int Offset) Input(Plane plane, Upload? upload, ref DeviceBuffer staging, ulong retainLimit)
    {
        if (upload == null && retainLimit > 0 && plane.Generation != null)
        {
            upload = FindUpload(plane);
            if (upload == null)
            {
                var aligned = UploadRect(plane);
                var bytes = plane.Bytes(aligned);
                // Already selected inputs must stay pinned until the dispatches are queued.
                if (compositeInputs.Count < MaxCompositeInputs && compositeInputBytes + bytes <= retainLimit && bytes <= maxAllocation)
                    upload = UploadInput(plane, aligned);
            }
        }
        if (upload == null)
        {
            var bytes = plane.Bytes(plane.Sample);
            var buffer = Reserve(ref staging, (nuint)bytes);
            WriteRows(buffer, plane.Pixels, plane.Sample);
            uploadedBytes += (long)bytes;
            return (buffer, plane.Sample.Width, 0);
        }
        var rect = upload.Rect;
        return (upload.Buffer, rect.Width, (plane.Sample.Top - rect.Top) * rect.Width + plane.Sample.Left - rect.Left);
    }

    private Upload? FindUpload(Plane plane)
    {
        if (plane.Generation == null) return null;
        for (var i = compositeInputs.Count - 1; i >= 0; i--)
        {
            var entry = compositeInputs[i];
            if (!entry.Generation.TryGetTarget(out var source)) { RemoveUpload(i); continue; }
            if (!ReferenceEquals(plane.Generation, source) || !entry.Rect.Contains(plane.Sample)) continue;
            compositeInputs.RemoveAt(i);
            compositeInputs.Add(entry);
            return entry;
        }
        return null;
    }

    private ulong CompositeInputLimit => Math.Min(MaxCompositeInputBytes, workingBytes / 4);

    internal void PrepareCompositeInputs(GpuCompositeLayer[] layers)
    {
        if (!Monitor.TryEnter(gate)) return;
        try
        {
            if (!disposed) WarmCompositeInputs(Array.ConvertAll(layers, CompositeStep.Prepare), 0);
        }
        finally { Monitor.Exit(gate); }
    }

    private void WarmCompositeInputs(CompositeStep[] steps, int start)
    {
        if (warmingComposite) return;
        var pending = new List<(Plane Plane, SKRectI Rect)>();
        ulong bytes = 0;
        foreach (var step in steps.AsSpan(start))
        {
            if (!Add(step.Color) || !Add(step.Mask)) return;
        }
        if (pending.Count == 0) return;
        warmingComposite = true;
        var generation = uploadGeneration;
        _ = Task.Run(() =>
        {
            lock (gate)
            {
                try
                {
                    if (disposed || uploadGeneration != generation) return;
                    foreach (var (plane, rect) in pending)
                        if (plane.IsCurrent && FindUpload(plane) == null) UploadInput(plane, rect);
                }
                catch (Exception error) when (error is InvalidOperationException or OutOfMemoryException)
                {
                    Trace.WriteLine($"OpenCL compositor cache unavailable: {error.Message}");
                    ClearCompositeInputs();
                    if (error is ClFailure { Fatal: true }) Dispose();
                }
                finally { warmingComposite = false; }
            }
        });

        bool Add(Plane? plane)
        {
            if (plane?.Generation == null || pending.Any(entry => ReferenceEquals(entry.Plane.Generation, plane.Generation) &&
                entry.Rect.Contains(plane.Sample))) return true;
            var rect = UploadRect(plane);
            bytes += plane.Bytes(rect);
            if (bytes > CompositeInputLimit || pending.Count == MaxCompositeInputs || plane.Bytes(rect) > maxAllocation) return false;
            pending.Add((plane, rect));
            return true;
        }
    }

    private static SKRectI UploadRect(Plane plane)
    {
        var sample = plane.Sample;
        return new(sample.Left / UploadGrid * UploadGrid, sample.Top / UploadGrid * UploadGrid,
            Math.Min(plane.Pixels.Width, (sample.Right + UploadGrid - 1) / UploadGrid * UploadGrid),
            Math.Min(plane.Pixels.Height, (sample.Bottom + UploadGrid - 1) / UploadGrid * UploadGrid));
    }

    private Upload? UploadInput(Plane plane, SKRectI rect)
    {
        var bytes = plane.Bytes(rect);
        var reserved = (ulong)compositeResult.Capacity + (ulong)compositeBackdrop.Capacity
            + (ulong)compositeInput.Capacity + (ulong)compositeMask.Capacity + (ulong)compositeTable.Capacity;
        var limit = Math.Min(CompositeInputLimit, workingBytes - reserved);
        if (bytes > limit) return null;
        while (compositeInputs.Count >= MaxCompositeInputs || compositeInputBytes + bytes > limit) RemoveUpload(0);
        var buffer = Buffer((nuint)bytes, 0);
#if CANVAS_PERFORMANCE
        var uploading = Stopwatch.GetTimestamp();
#endif
        try { WriteRows(buffer, plane.Pixels, rect); }
        catch { Release("clReleaseMemObject", buffer); throw; }
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("OpenCL input upload", uploading);
#endif
        var entry = new Upload(new(plane.Generation!), rect, buffer, bytes);
        compositeInputs.Add(entry);
        compositeInputBytes += bytes;
        uploadedBytes += (long)bytes;
        return entry;
    }

    private void RemoveUpload(int index)
    {
        var entry = compositeInputs[index];
        compositeInputs.RemoveAt(index);
        compositeInputBytes -= entry.Bytes;
        Release("clReleaseMemObject", entry.Buffer);
    }

    internal void ClearCompositeInputs()
    {
        lock (gate)
        {
            Clear(ref compositeResult);
            Clear(ref compositeBackdrop);
            Clear(ref compositeInput);
            Clear(ref compositeMask);
            Clear(ref compositeTable);
            lastFrame = []; lastBackdrop = [];
            lastGrid = backdropGrid = default;
            backdropRegion = null;
            uploadGeneration++;
            for (var i = compositeInputs.Count - 1; i >= 0; i--) RemoveUpload(i);
            NativeMemory.Free(compositeReadback);
            compositeReadback = null;
            compositeReadbackBytes = 0;
        }
    }

    private void CopyCompositeBuffer(nint source, nint destination, nuint bytes) =>
        Check(((delegate* unmanaged<nint, nint, nint, nuint, nuint, nuint, uint, nint*, nint*, int>)
            Api("clEnqueueCopyBuffer"))(queue, source, destination, 0, 0, bytes, 0, null, null));

    private void CopyCompositeRegion(nint source, nint destination, int sourceWidth, SKRectI area, int pixelBytes)
    {
        var rowBytes = (nuint)(area.Width * pixelBytes);
        nuint* sourceOrigin = stackalloc nuint[] { (nuint)(area.Left * pixelBytes), (nuint)area.Top, 0 };
        nuint* targetOrigin = stackalloc nuint[] { 0, 0, 0 };
        nuint* region = stackalloc nuint[] { rowBytes, (nuint)area.Height, 1 };
        Check(((delegate* unmanaged<nint, nint, nint, nuint*, nuint*, nuint*, nuint, nuint, nuint, nuint, uint, nint*, nint*, int>)
            Api("clEnqueueCopyBufferRect"))(queue, source, destination, sourceOrigin, targetOrigin, region,
                (nuint)(sourceWidth * pixelBytes), 0, rowBytes, 0, 0, null, null));
    }

    private void ReadComposite(nint buffer, SKBitmap destination, SKRectI area, nuint bytes)
    {
#if CANVAS_PERFORMANCE
        var reading = Stopwatch.GetTimestamp();
#endif
        var pixelBytes = destination.BytesPerPixel;
        var rowBytes = (nuint)(area.Width * pixelBytes);
        if (rowBytes == (nuint)destination.RowBytes)
            ReadBuffer(buffer, bytes, destination.GetPixels() + (nint)((long)area.Top * destination.RowBytes));
        else
        {
            if (bytes > compositeReadbackBytes)
            {
                compositeReadback = NativeMemory.Realloc(compositeReadback, bytes);
                compositeReadbackBytes = bytes;
            }
            ReadBuffer(buffer, bytes, (nint)compositeReadback);
            var output = (byte*)destination.GetPixels() + (long)area.Top * destination.RowBytes + area.Left * pixelBytes;
            for (var y = 0; y < area.Height; y++)
                System.Buffer.MemoryCopy((byte*)compositeReadback + (long)y * (long)rowBytes,
                    output + (long)y * destination.RowBytes, (long)rowBytes, (long)rowBytes);
        }
        readbackBytes += (long)bytes;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("OpenCL blocking readback and copy", reading);
#endif
        GC.KeepAlive(destination);
    }

    private void Zero(nint buffer, nuint bytes)
    {
        uint zero = 0;
        Check(((delegate* unmanaged<nint, nint, void*, nuint, nuint, nuint, uint, nint*, nint*, int>)Api("clEnqueueFillBuffer"))
            (queue, buffer, &zero, sizeof(uint), 0, bytes, 0, null, null));
    }
}
