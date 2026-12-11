using System.Diagnostics;

namespace Composa.IO;

/// <summary>Progress within the current phase or file. A missing total still permits a measured byte count.</summary>
public readonly record struct TransferProgress(string Stage, long Bytes = 0, long? Total = null, bool Measuring = false)
{
    public static IProgress<long>? CountBytes(IProgress<TransferProgress>? progress, string stage, long total, long offset = 0) =>
        progress == null ? null : new ByteCounter(progress, stage, total, offset);

    private sealed class ByteCounter(IProgress<TransferProgress> progress, string stage, long total, long offset) : IProgress<long>
    {
        public void Report(long bytes) => progress.Report(new(stage, offset + bytes, total, Measuring: true));
    }

    public static async Task CopyAsync(Stream source, Stream destination, string stage, long? length,
        IProgress<TransferProgress>? progress, CancellationToken cancellation, long maximum = long.MaxValue)
    {
        if (length > maximum) throw new InvalidDataException("The transfer exceeds its allowed size.");
        if (progress == null && maximum == long.MaxValue)
        {
            await source.CopyToAsync(destination, cancellation).ConfigureAwait(false);
            return;
        }
        var lastReport = Stopwatch.GetTimestamp();
        var buffer = new byte[128 * 1024];
        long bytes = 0;
        progress?.Report(new(stage, bytes, length, Measuring: true));
        int read;
        while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            bytes += read;
            if (bytes > maximum) throw new InvalidDataException("The transfer exceeds its allowed size.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            if (Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 100)
            {
                progress?.Report(new(stage, bytes, length, Measuring: true));
                lastReport = Stopwatch.GetTimestamp();
            }
        }
        progress?.Report(new(stage, bytes, length, Measuring: true));
    }
}
