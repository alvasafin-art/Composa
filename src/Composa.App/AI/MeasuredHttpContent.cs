using System.Diagnostics;
using System.Net;
using Composa.IO;

namespace Composa.App.AI;

internal sealed class MeasuredHttpContent : HttpContent
{
    private readonly HttpContent source;
    private readonly IProgress<TransferProgress> progress;
    private readonly string? whenSent;

    internal MeasuredHttpContent(HttpContent source, IProgress<TransferProgress> progress, string? whenSent = null)
    {
        this.source = source;
        this.progress = progress;
        this.whenSent = whenSent;
        foreach (var header in source.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = source.Headers.ContentLength ?? -1;
        return length >= 0;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var measured = new UploadStream(stream, progress, source.Headers.ContentLength);
        measured.Report();
        await source.CopyToAsync(measured, context, cancellationToken).ConfigureAwait(false);
        measured.Report();
        if (whenSent != null) progress.Report(new(whenSent));
    }

    internal static async Task<Stream> ReadResultAsync(HttpContent content, IProgress<TransferProgress>? progress,
        long maximum, CancellationToken token)
    {
        if (progress == null) return await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new MemoryStream();
        try
        {
            await TransferProgress.CopyAsync(input, buffer, "Downloading result…", content.Headers.ContentLength,
                progress, token, maximum).ConfigureAwait(false);
            buffer.Position = 0;
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }

    private sealed class UploadStream(Stream output, IProgress<TransferProgress> progress, long? total) : Stream
    {
        private long bytes;
        private long lastReport = Stopwatch.GetTimestamp();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            output.Write(buffer);
            Advance(buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await output.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Advance(buffer.Length);
        }

        internal void Report() => progress.Report(new("Uploading inputs", bytes, total, Measuring: true));

        private void Advance(int count)
        {
            bytes += count;
            if (Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds < 100) return;
            Report();
            lastReport = Stopwatch.GetTimestamp();
        }
    }
}
