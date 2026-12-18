using System.Runtime.InteropServices;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>MediaPipe Tasks C ABI from the pinned 1.4.0 desktop builds.</summary>
internal sealed unsafe class MediaPipeSelection : IDisposable
{
    private const string Library = "libmediapipe";
    private const int Srgb = 1;
    private const int FloatMask = 9;
    private static readonly Lazy<bool> available = new(() =>
        NativeLibrary.TryLoad(Library, typeof(MediaPipeSelection).Assembly,
            DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.UseDllDirectoryForDependencies, out _));

    private nint segmenter;
    private nint activeImage;
    private byte[]? activeRgb;
    private int activeWidth;
    private int activeHeight;

    internal static bool IsAvailable => available.Value;

    internal MediaPipeSelection(string path)
    {
        // Open the file in .NET so Unicode paths work on Windows. MediaPipe copies the model buffer at creation.
        var model = File.ReadAllBytes(path);
        fixed (byte* data = model)
        {
            var options = new BaseOptions
            {
                ModelBuffer = (nint)data,
                ModelBufferCount = (uint)model.Length,
                Delegate = 1,
                HostSystem = OperatingSystem.IsWindows() ? 3 : 1
            };
            Check(MpInteractiveSegmenterCreate(in options, out segmenter, out var error), error);
        }
    }

    internal SKBitmap Segment(SKBitmap source, int promptWidth, int promptHeight, SKPointI? point, SKRectI? box, CancellationToken cancellation)
    {
        var rgb = new byte[checked(source.Width * source.Height * 3)];
        var pixels = new PixelBuffer(source);
        for (var y = 0; y < source.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < source.Width; x++)
            {
                var p = pixels.Read(x, y).Straight;
                var i = (y * source.Width + x) * 3;
                rgb[i] = ToByte(p.R);
                rgb[i + 1] = ToByte(p.G);
                rgb[i + 2] = ToByte(p.B);
            }
        }

        if (activeWidth != source.Width || activeHeight != source.Height || !rgb.AsSpan().SequenceEqual(activeRgb))
            SetImage(rgb, source.Width, source.Height);

        StrokePoint Normalize(int x, int y) => new((float)x / promptWidth, (float)y / promptHeight);
        Span<StrokePoint> points = point is { } pnt ? [Normalize(pnt.X, pnt.Y)]
            : box is { } rect ? [Normalize(rect.Left, rect.Top), Normalize(rect.Right, rect.Top),
                Normalize(rect.Right, rect.Bottom), Normalize(rect.Left, rect.Bottom), Normalize(rect.Left, rect.Top)]
            : [new(.5f, .5f)];
        cancellation.ThrowIfCancellationRequested();
        fixed (StrokePoint* data = points)
        {
            var stroke = new Stroke { Mode = points.Length == 1 ? 1 : 3, Points = data, Count = (uint)points.Length, Completed = 1 };
            var strokes = new Strokes { Data = &stroke, Count = 1 };
            Check(MpInteractiveSegmenterSegment(segmenter, in strokes, out var mask, out var error), error);
            try { return ReadMask(mask, source.Width, source.Height, cancellation); }
            finally { if (mask != 0) MpImageFree(mask); }
        }
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);

    private void SetImage(byte[] rgb, int width, int height)
    {
        fixed (byte* data = rgb)
        {
            Check(MpImageCreateFromUint8Data(Srgb, width, height, data, rgb.Length, out var image, out var error), error);
            try { Check(MpInteractiveSegmenterSetImage(segmenter, image, out error), error); }
            catch { MpImageFree(image); throw; }
            if (activeImage != 0) MpImageFree(activeImage);
            activeImage = image;
            activeRgb = rgb;
            activeWidth = width;
            activeHeight = height;
        }
    }

    private static SKBitmap ReadMask(nint mask, int width, int height, CancellationToken cancellation)
    {
        if (mask == 0 || MpImageGetWidth(mask) != width || MpImageGetHeight(mask) != height || MpImageGetFormat(mask) != FloatMask)
            throw new InvalidDataException("MediaPipe returned an unexpected alpha grid.");
        var stride = MpImageGetWidthStep(mask);
        Check(MpImageDataFloat32(mask, out var data, out var error), error);
        if (data == null || stride < checked(width * sizeof(float)))
            throw new InvalidDataException("MediaPipe returned an invalid alpha grid.");
        var result = Pixels.NewMask(width, height);
        try
        {
            var pixels = result.GetPixelSpan();
            for (var y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                var row = (float*)((byte*)data + y * stride);
                for (var x = 0; x < width; x++)
                    pixels[y * result.RowBytes + x] = row[x] > .5f ? (byte)255 : (byte)0;
            }
            Pixels.Invalidate(result);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static void Check(int status, nint error)
    {
        try
        {
            if (status != 0)
                throw new InvalidOperationException(Marshal.PtrToStringUTF8(error) ?? $"MediaPipe error {status}.");
        }
        finally { if (error != 0) MpErrorFree(error); }
    }

    public void Dispose()
    {
        if (segmenter != 0)
        {
            MpInteractiveSegmenterClose(segmenter, out var error);
            if (error != 0) MpErrorFree(error);
            segmenter = 0;
        }
        if (activeImage != 0)
        {
            MpImageFree(activeImage);
            activeImage = 0;
        }
        activeRgb = null;
    }

    // Field order and sizes follow MpBaseOptions in MediaPipe 1.4.0.
    [StructLayout(LayoutKind.Sequential)]
    private struct BaseOptions
    {
        public nint ModelBuffer;
        public uint ModelBufferCount;
        public nint ModelPath;
        public int FileDescriptor;
        public int Delegate;
        public int HostEnvironment;
        public int HostSystem;
        public nint HostVersion;
        public nint CaBundle;
        public nint AppId;
        public nint AppVersion;
        public nint NpuLibraryDirectory;
        public int CpuThreads;
        public byte CpuUseXnnpack;
        public nint GpuKernelCache;
        public nint GpuModelCache;
        public nint GpuModelToken;
        public int GpuBackend;
        public nuint LiteRtRuntime;
        public nuint LiteRtAccelerator;
        public nint LiteRtContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct StrokePoint(float X, float Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Stroke
    {
        public int Mode;
        public StrokePoint* Points;
        public uint Count;
        public byte Completed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Strokes
    {
        public Stroke* Data;
        public uint Count;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpInteractiveSegmenterCreate(in BaseOptions options, out nint segmenter, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpInteractiveSegmenterSetImage(nint segmenter, nint image, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpInteractiveSegmenterSegment(nint segmenter, in Strokes strokes, out nint mask, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpInteractiveSegmenterClose(nint segmenter, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpImageCreateFromUint8Data(int format, int width, int height, byte* data, int size, out nint image, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpImageDataFloat32(nint image, out float* data, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpImageGetWidth(nint image);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpImageGetHeight(nint image);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpImageGetFormat(nint image);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MpImageGetWidthStep(nint image);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MpImageFree(nint image);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MpErrorFree(nint error);
}