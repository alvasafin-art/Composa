using System.Security.Cryptography;

namespace Composa.Vision;

/// <summary>
/// One on-device model file: where it is, what it must hash to, and whose it is. The subject and upscale catalogs
/// derive their records from it, so the same rules hold for every model: a permissive licence, a pinned hash
/// checked before the first load, and an optional download at the user's request.
/// </summary>
public abstract record OnnxModel(
    string Id,
    string Name,
    string File,
    string Sha256,
    long Bytes,
    string Licence,
    string Attribution,
    string Source,
    string Url)
{
    /// <summary>The file's full path in the models folder, whether or not it is there.</summary>
    public string Path => OnnxModels.Resolve(this);

    /// <summary>Whether a file of the expected size is on this machine. Inference verifies its hash before loading.</summary>
    public bool IsInstalled => HasExpectedSize(Path);

    internal bool HasExpectedSize(string path)
    {
        try { return new FileInfo(path) is { Exists: true } info && info.Length == Bytes; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether the file on disk is the one this record names. A damaged or swapped file is unavailable, not a crash.</summary>
    public bool Verify() => Verify(Path);

    internal bool Verify(string path)
    {
        if (!HasExpectedSize(path)) return false;
        try
        {
            using var stream = System.IO.File.OpenRead(path);
            if (stream.Length != Bytes) return false;
            return Convert.ToHexStringLower(SHA256.HashData(stream)) == Sha256;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

public static class OnnxModels
{
    private static string BundledDirectory => System.IO.Path.Combine(AppContext.BaseDirectory, "models");
    private static string? Override => Environment.GetEnvironmentVariable("COMPOSA_MODELS_DIR");

    public static string? UserDirectory { get; set; }
    public static string Directory => Override is { Length: > 0 } path ? path : UserDirectory ?? BundledDirectory;

    internal static string Resolve(OnnxModel model)
    {
        var installed = System.IO.Path.Combine(Directory, model.File);
        if (Override is { Length: > 0 } || model.HasExpectedSize(installed)) return installed;
        var existing = System.IO.Path.Combine(BundledDirectory, model.File);
        return model.HasExpectedSize(existing) ? existing : installed;
    }
}
