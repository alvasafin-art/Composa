using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.IO;

namespace Composa.App.Tests;

public class MeasuredTransferTests
{
    [Theory]
    [InlineData(40)]
    [InlineData(null)]
    public async Task Copy_reports_the_actual_byte_count(int? length)
    {
        var bytes = Enumerable.Range(0, 40).Select(value => (byte)value).ToArray();
        using var source = new MemoryStream(bytes);
        using var destination = new MemoryStream();
        var observed = new TransferLog();

        await TransferProgress.CopyAsync(source, destination, "Download", length, observed, TestContext.Current.CancellationToken);

        Assert.Equal(bytes, destination.ToArray());
        Assert.Equal(new("Download", 0, length, Measuring: true), observed.Items[0]);
        Assert.Equal(new("Download", bytes.Length, length, Measuring: true), observed.Items[^1]);
    }

    [Fact]
    public async Task Copy_rejects_a_stream_over_the_limit_even_without_a_content_length()
    {
        using var source = new MemoryStream(new byte[16]);
        using var destination = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => TransferProgress.CopyAsync(source, destination, "Download",
            null, new TransferLog(), TestContext.Current.CancellationToken, maximum: 15));
        Assert.Empty(destination.ToArray());
    }

    [Fact]
    public async Task Upload_keeps_payload_and_headers_and_reports_completed_writes()
    {
        byte[] bytes = [1, 2, 3];
        using var input = new ByteArrayContent(bytes);
        input.Headers.ContentType = new("image/png");
        var observed = new TransferLog();
        using var content = new MeasuredHttpContent(input, observed, "Waiting");

        Assert.Equal(bytes, await content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("image/png", content.Headers.ContentType?.MediaType);
        Assert.Equal(new("Uploading inputs", bytes.Length, bytes.Length, Measuring: true), observed.Items[^2]);
        Assert.Equal(new("Waiting"), observed.Items[^1]);
    }

    [Fact]
    public async Task Active_settings_transfer_blocks_duplicates_and_accepts_explicit_cancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = SettingsTransfer.Run("Download", async (_, cancel) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
        });
        try
        {
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(SettingsTransfer.IsBusy);
            Assert.False(task.IsCompleted);
            Assert.False(await SettingsTransfer.Run("Second download", (_, _) => throw new InvalidOperationException()));
        }
        finally { SettingsTransfer.Cancel(); }

        Assert.False(await task.WaitAsync(TestContext.Current.CancellationToken));
        Assert.False(SettingsTransfer.IsBusy);
    }

    private sealed class TransferLog : IProgress<TransferProgress>
    {
        internal List<TransferProgress> Items { get; } = [];
        public void Report(TransferProgress value) => Items.Add(value);
    }
}
