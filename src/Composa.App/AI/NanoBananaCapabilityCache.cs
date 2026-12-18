using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Composa.AI;

namespace Composa.App.AI;

internal sealed record NanoBananaCapabilities(DateTimeOffset CheckedAt, bool Available, ComfyServerCapabilities? Comfy = null)
{
    internal static readonly AiTaskKind[] Operations = [AiTaskKind.GenerateSvg, AiTaskKind.DecomposeImage, AiTaskKind.Upscale];
    internal static readonly HashSet<string> ComfyNodes = Operations.SelectMany(RequiredNodes).ToHashSet(StringComparer.Ordinal);

    public Dictionary<AiTaskKind, DateTimeOffset> Rejected { get; init; } = [];

    internal bool Supports(AiTaskKind task) =>
        !Rejected.ContainsKey(task) && (Comfy == null ? Available : RequiredNodes(task).All(Comfy.NodeTypes.Contains));

    private static string[] RequiredNodes(AiTaskKind task) => task switch
    {
        AiTaskKind.GenerateSvg => [PartnerNodes.NanoBananaSvg, "SaveSVGNode", "SaveImage"],
        AiTaskKind.DecomposeImage => [NanoBanana.Node3, "LoadImage", "SaveImage"],
        AiTaskKind.Upscale => [PartnerNodes.NanoBananaUpscale, "LoadImage", "SaveImage"],
        _ => throw new ArgumentOutOfRangeException(nameof(task))
    };
}

internal sealed class NanoBananaCapabilityCache(string? directory = null, TimeProvider? clock = null)
{
    private static readonly NanoBananaCapabilityCache Persistent = new(Path.Combine(AppPaths.Cache, "nb3-capabilities-v1"));
    private static readonly TimeSpan UnavailableLifetime = TimeSpan.FromMinutes(10);
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    private sealed class Entry
    {
        internal NanoBananaCapabilities? Snapshot;
        internal Task<NanoBananaCapabilities>? Probe;
        internal bool Loaded;
    }

    internal static NanoBananaCapabilityCache ForApp() => Settings.Persist ? Persistent : new();

    // Scope account-dependent results to the actual credential without storing it.
    internal static string Key(string route, string endpoint, string model, string? credential) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Concat(route, "\n", endpoint, "\n", model, "\n", credential))));

    internal Task<NanoBananaCapabilities> GetAsync(string key, Func<CancellationToken, Task<NanoBananaCapabilities>> probe,
        CancellationToken token = default, AiTaskKind? task = null)
    {
        lock (gate)
        {
            var entry = EntryFor(key);
            if (entry.Snapshot is { } cached && IsUsable(cached, task)) return Task.FromResult(cached);
            return (entry.Probe ?? Start(key, entry, probe, task)).WaitAsync(token);
        }
    }

    internal Task<NanoBananaCapabilities> RefreshAfterRejectionAsync(string key, AiTaskKind task,
        Func<CancellationToken, Task<NanoBananaCapabilities>> probe)
    {
        lock (gate)
        {
            var entry = EntryFor(key);
            var snapshot = entry.Snapshot ?? Load(key) ?? new(default, false);
            entry.Loaded = true;
            entry.Snapshot = snapshot with { Rejected = new(snapshot.Rejected) { [task] = time.GetUtcNow() } };
            Persist(key, entry.Snapshot);
            return entry.Probe ?? Start(key, entry, probe, task);
        }
    }

    internal void Remember(string key, NanoBananaCapabilities result)
    {
        lock (gate)
        {
            var entry = EntryFor(key);
            if (entry.Probe != null) return;
            entry.Snapshot = Update(result, entry.Snapshot ?? Load(key));
            entry.Loaded = true;
            if (directory != null)
            {
                var snapshot = entry.Snapshot;
                _ = Task.Run(() =>
                {
                    lock (gate)
                        if (ReferenceEquals(entry.Snapshot, snapshot)) Persist(key, snapshot);
                });
            }
        }
    }

    private Entry EntryFor(string key) =>
        entries.TryGetValue(key, out var entry) ? entry : entries[key] = new();

    private Task<NanoBananaCapabilities> Start(string key, Entry entry,
        Func<CancellationToken, Task<NanoBananaCapabilities>> probe, AiTaskKind? task)
    {
        var readDisk = !entry.Loaded;
        entry.Probe = Task.Run(async () =>
        {
            try
            {
                if (readDisk)
                {
                    var saved = Load(key);
                    lock (gate)
                    {
                        // A rejection arriving during disk I/O takes precedence over the saved data.
                        if (!entry.Loaded) entry.Snapshot = saved;
                        entry.Loaded = true;
                        if (entry.Snapshot is { } cached && IsUsable(cached, task)) return cached;
                    }
                }
                // Cancelling a caller's wait leaves the shared probe running.
                var result = await probe(CancellationToken.None).ConfigureAwait(false);
                lock (gate)
                {
                    entry.Snapshot = Update(result, entry.Snapshot);
                    Persist(key, entry.Snapshot);
                    return entry.Snapshot;
                }
            }
            finally
            {
                lock (gate) entry.Probe = null;
            }
        });
        return entry.Probe;
    }

    private NanoBananaCapabilities Update(NanoBananaCapabilities result, NanoBananaCapabilities? previous) =>
        result with
        {
            CheckedAt = time.GetUtcNow(),
            Rejected = previous?.Rejected.Where(pair => IsRecent(pair.Value)).ToDictionary() ?? []
        };

    private bool IsUsable(NanoBananaCapabilities snapshot, AiTaskKind? task) =>
        task is { } operation ? IsUsableFor(snapshot, operation) :
            NanoBananaCapabilities.Operations.All(operation => IsUsableFor(snapshot, operation));

    private bool IsUsableFor(NanoBananaCapabilities snapshot, AiTaskKind operation) =>
        snapshot.Supports(operation) || IsRecent(snapshot.Rejected.GetValueOrDefault(operation, snapshot.CheckedAt));

    private bool IsRecent(DateTimeOffset checkedAt)
    {
        var age = time.GetUtcNow() - checkedAt;
        return age >= TimeSpan.Zero && age < UnavailableLifetime;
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

    // The gate serializes writes so a background result cannot overwrite a newer rejection.
    private void Persist(string key, NanoBananaCapabilities snapshot)
    {
        if (directory == null) return;
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot));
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
