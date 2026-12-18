using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Composa.AI;

namespace Composa.App.AI;

internal sealed record NanoBananaCapabilities(DateTimeOffset CheckedAt, bool Available, ComfyServerCapabilities? Comfy = null);

internal sealed class NanoBananaCapabilityCache(string? directory = null, TimeProvider? clock = null)
{
    private static readonly NanoBananaCapabilityCache Persistent = new(Path.Combine(AppPaths.Cache, "nb3-capabilities-v1"));
    private readonly object gate = new();
    private readonly Dictionary<string, Pending> entries = new(StringComparer.Ordinal);
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    private sealed class Pending
    {
        internal Task<NanoBananaCapabilities> Task { get; set; } = null!;
    }

    internal static NanoBananaCapabilityCache ForApp() => Settings.Persist ? Persistent : new();

    // Scope account-dependent results to the actual credential without storing it.
    internal static string Key(string route, string endpoint, string model, string? credential) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Concat(route, "\n", endpoint, "\n", model, "\n", credential))));

    internal Task<NanoBananaCapabilities> GetAsync(string key, Func<CancellationToken, Task<NanoBananaCapabilities>> probe,
        CancellationToken token = default)
    {
        lock (gate)
        {
            if (entries.TryGetValue(key, out var current) &&
                (!current.Task.IsCompleted || current.Task.IsCompletedSuccessfully && IsFresh(current.Task.Result)))
                return current.Task.WaitAsync(token);
            return Start(key, probe, readDisk: current == null).WaitAsync(token);
        }
    }

    internal Task<NanoBananaCapabilities> RefreshAsync(string key, Func<CancellationToken, Task<NanoBananaCapabilities>> probe)
    {
        lock (gate)
        {
            if (directory != null)
            {
                try { File.Delete(FileFor(key)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return Start(key, probe, readDisk: false);
        }
    }

    internal void Remember(string key, NanoBananaCapabilities result)
    {
        var fresh = result with { CheckedAt = time.GetUtcNow() };
        var entry = new Pending { Task = Task.FromResult(fresh) };
        lock (gate)
        {
            if (entries.TryGetValue(key, out var current) && !current.Task.IsCompleted) return;
            entries[key] = entry;
        }
        if (directory != null) _ = Task.Run(() => Persist(key, entry, fresh));
    }

    private Task<NanoBananaCapabilities> Start(string key, Func<CancellationToken, Task<NanoBananaCapabilities>> probe, bool readDisk)
    {
        var entry = new Pending();
        entries[key] = entry;
        entry.Task = Task.Run(async () =>
        {
            if (readDisk && Load(key) is { } saved && IsFresh(saved)) return saved;
            // A cancelled launch stops waiting without cancelling another launch's probe.
            var result = (await probe(CancellationToken.None)) with { CheckedAt = time.GetUtcNow() };
            Persist(key, entry, result);
            return result;
        });
        return entry.Task;
    }

    private bool IsFresh(NanoBananaCapabilities result)
    {
        var age = time.GetUtcNow() - result.CheckedAt;
        return age >= TimeSpan.Zero && age < (result.Available ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(10));
    }

    private string FileFor(string key) => Path.Combine(directory!, key + ".json");

    private NanoBananaCapabilities? Load(string key)
    {
        if (directory == null) return null;
        try
        {
            using var stream = File.OpenRead(FileFor(key));
            return stream.Length <= 1024 * 1024 ? JsonSerializer.Deserialize<NanoBananaCapabilities>(stream) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Persist(string key, Pending entry, NanoBananaCapabilities result)
    {
        if (directory == null) return;
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var current) || current != entry) return;
            var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(temp, JsonSerializer.Serialize(result));
                File.Move(temp, FileFor(key), overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
