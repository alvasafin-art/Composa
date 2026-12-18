using System.Text.Json.Nodes;
using Composa.AI;
using SkiaSharp;

namespace Composa.App.AI;

internal interface IComfyConnection : IDisposable
{
    ComfyServerAddress Address { get; }
    TimeSpan ConnectionTimeout { get; set; }
    Task<(ComfyServerInfo Info, ComfyServerCapabilities Capabilities)> TestConnectionAsync(CancellationToken cancellationToken = default);
    async Task<ComfyServerCapabilities> ReadCapabilitiesAsync(CancellationToken token) =>
        (await TestConnectionAsync(token)).Capabilities;
    Task<string> UploadPngAsync(string semantic, SKBitmap image, CancellationToken cancellationToken = default);
    Task<ComfyExecutionResult> ExecuteAsync(JsonObject workflow, IProgress<AiOperationState>? progress = null, CancellationToken cancellationToken = default);
    Task<SKBitmap> DownloadAsync(ComfyImageReference image, CancellationToken cancellationToken = default);
    Task<byte[]> DownloadSvgAsync(ComfyImageReference image, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This connection does not download SVG results.");
    Task<ComfyServerInfo?> MemoryInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult<ComfyServerInfo?>(null);
}
