using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

// A lease belongs to either a worker or a published image. An image returns it
// only after its UI and compositor readers have both released their references.
internal sealed class CanvasFrameBuffers(Action available) : IDisposable
{
    internal sealed class Buffer(CanvasFrameBuffers owner, SKImageInfo info, Composa.ColorManagement.RgbProfile profile)
    {
        internal readonly SKImageInfo Info = info;
        private SKBitmap? pixels;
        internal SKBitmap Pixels => pixels ??= Composa.Rendering.Pixels.NewWorkingColor(info.Width, info.Height, ColorDepth.Eight, profile);
        internal void Dispose() => pixels?.Dispose();
        internal bool Busy = true;
        internal long Version = -1, Epoch = -1;
        internal object? Grid;
        internal void Release() => owner.Return(this);
    }

    private readonly object sync = new();
    private readonly List<Buffer> buffers = [];
    private bool disposed;
    internal int Count { get { lock (sync) return buffers.Count; } }
    internal long Bytes { get { lock (sync) return buffers.Sum(b => (long)b.Info.Width * b.Info.Height * b.Info.BytesPerPixel); } }

    internal Buffer? Rent(SKImageInfo info, Composa.ColorManagement.RgbProfile profile)
    {
        lock (sync)
        {
            if (disposed) return null;
            // Keep at most three viewport surfaces, including all outstanding readers.
            // A resize evicts free old sizes; occupied ones retire when they return.
            foreach (var old in buffers.Where(b => !b.Busy && b.Info != info).ToArray())
            { buffers.Remove(old); old.Dispose(); }
            var result = buffers.Where(b => !b.Busy).MaxBy(b => b.Version);
            if (result != null) { result.Busy = true; return result; }
            if (buffers.Count >= 3) return null;
            result = new(this, info, profile);
            buffers.Add(result);
            return result;
        }
    }

    private void Return(Buffer buffer)
    {
        lock (sync)
        {
            if (disposed) { buffers.Remove(buffer); buffer.Dispose(); return; }
            buffer.Busy = false;
        }
        available();
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            foreach (var buffer in buffers.Where(b => !b.Busy).ToArray())
            { buffers.Remove(buffer); buffer.Dispose(); }
        }
    }
}
