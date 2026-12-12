using System.Net;
using System.Text.Json.Nodes;
using Composa.App.AI;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class CloudTransportTests
{
    [Fact]
    public async Task Cloud_scopes_credentials_to_the_service_and_reads_the_returned_upload_name()
    {
        var token = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new CloudServer());
        using var client = new ComfyClient(ComfyServerAddress.Cloud, http, () => "fixture");
        var (info, _) = await client.TestConnectionAsync(token);
        Assert.Null(info.Version);
        Assert.Equal("in/actual.png", await client.UploadPngAsync("input", new byte[] { 1 }, token));
        Assert.Equal("job", await client.SubmitAsync(new JsonObject(), Guid.NewGuid(), token));
        using var result = await client.DownloadAsync(new("out.png", "", "output"), token);
        Assert.Equal(3, result.Width);
    }

    [Theory]
    [InlineData("https://cloud.comfy.org.example.com")]
    [InlineData("http://cloud.comfy.org")]
    [InlineData("https://cloud.comfy.org:9999")]
    public void Other_hosts_are_not_cloud(string url) => Assert.False(ComfyServerAddress.Parse(url).IsCloud);

    private sealed class CloudServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "storage.example.com")
            {
                Assert.False(request.Headers.Contains("X-API-Key"));
                using var bitmap = new SKBitmap(3, 3);
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png.ToArray()) });
            }
            Assert.Equal("cloud.comfy.org", uri.Host);
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("X-API-Key")));
            if (uri.AbsolutePath == "/api/view")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://storage.example.com/result");
                return Task.FromResult(redirect);
            }
            var body = uri.AbsolutePath switch
            {
                "/api/user" or "/api/object_info" => "{}",
                "/api/upload/image" => """{"name":"actual.png","subfolder":"in"}""",
                "/api/prompt" => """{"prompt_id":"job"}""",
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
