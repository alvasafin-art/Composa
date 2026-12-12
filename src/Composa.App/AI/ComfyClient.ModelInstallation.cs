using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Composa.App.AI;

public sealed partial class ComfyClient
{
    internal async Task<bool> HasModelAsync(string category, string model, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ConnectionTimeout);
        using var list = await GetJson("models/" + Uri.EscapeDataString(category), deadline.Token).ConfigureAwait(false);
        return list.RootElement.ValueKind == JsonValueKind.Array && list.RootElement.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.String && item.GetString()?.Replace('\\', '/') == model);
    }

    internal async Task InstallModelAsync(ComfyModelDownload model, string category, CancellationToken token)
    {
        if (await HasModelAsync(category, model.Identifier, token).ConfigureAwait(false)) return;
        var clientId = Guid.NewGuid().ToString("N");
        var payload = new
        {
            name = model.Name, type = model.Type, @base = model.Base, save_path = model.SavePath,
            filename = model.Filename, url = model.Source.AbsoluteUri, ui_id = clientId, client_id = clientId
        };
        const string modern = "api/v2/manager/queue/";
        const string legacy = "manager/queue/";
        var routes = modern;
        using (var queued = await Post(modern + "install_model", payload, token).ConfigureAwait(false))
        {
            if (queued.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                routes = legacy;
                using var fallback = await Post(legacy + "install_model", payload, token).ConfigureAwait(false);
                if (fallback.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                    throw new IOException("This server does not expose ComfyUI Manager model installation.");
                await EnsureSuccess(fallback, token).ConfigureAwait(false);
            }
            else await EnsureSuccess(queued, token).ConfigureAwait(false);
        }
        using (var started = await Post(routes + "start", new { }, token).ConfigureAwait(false))
            await EnsureSuccess(started, token).ConfigureAwait(false);

        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(ConnectionTimeout);
            var query = routes == modern ? "?client_id=" + clientId : "";
            using var queue = await GetJson(routes + "status" + query, deadline.Token).ConfigureAwait(false);
            if (!queue.RootElement.TryGetProperty("is_processing", out var processing) ||
                processing.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new IOException("ComfyUI Manager did not report the installation queue status.");
            if (!processing.GetBoolean() && (!queue.RootElement.TryGetProperty("pending_count", out var pending) ||
                !pending.TryGetInt32(out var count) || count == 0)) break;
        }

        if (!await HasModelAsync(category, model.Identifier, token).ConfigureAwait(false))
            throw new IOException($"ComfyUI Manager finished but the server did not list {model.Identifier}.");
    }

    private async Task<HttpResponseMessage> Post(string path, object body, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ConnectionTimeout);
        return await http.PostAsJsonAsync(Address.Api(path), body, deadline.Token).ConfigureAwait(false);
    }
}
