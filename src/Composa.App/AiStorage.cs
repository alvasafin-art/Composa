using System.Security.Cryptography;
using Composa.IO;
using Composa.Vision;

namespace Composa.App;

/// <summary>Persistent assets owned by this installation. The root stays fixed while jobs are running.</summary>
internal static class AiStorage
{
    private static readonly string[] ManagedDirectories = ["models", "geometry-runtime", "ComfyUI"];
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Legacy => AppPaths.Cache;
    internal static string Default
    {
        get
        {
            if (!OperatingSystem.IsWindows() || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPOSA_PROFILE_DIR")))
                return Legacy;
            return InstallationFolder(AppContext.BaseDirectory);
        }
    }

    internal static string InstallationFolder(string executableDirectory)
    {
        var application = Normalize(executableDirectory);
        // Velopack replaces current/ wholesale on update.
        if (Path.GetFileName(application).Equals("current", PathComparison) &&
            File.Exists(Path.Combine(application, "sq.version")))
            application = Path.GetDirectoryName(application)!;
        return Path.Combine(application, "AI");
    }

    internal static string Root { get; private set; } = Legacy;

    internal static void Initialize(Settings settings)
    {
        Root = Resolve(settings);
        OnnxModels.UserDirectory = Path.Combine(Root, "models");
    }

    internal static string Resolve(Settings settings) => Resolve(settings, Default);

    internal static string Resolve(Settings settings, string defaultFolder) =>
        settings.AiStorageDirectory is { } path && Path.IsPathFullyQualified(path) ? Normalize(path) : defaultFolder;

    // 17.41 also persisted an automatically selected AppData path. Ask before
    // changing it, since it cannot be distinguished from a user's choice.
    internal static bool ShouldOfferMigration(Settings settings, string legacy, string destination)
    {
        if (Same(legacy, destination) || settings.AiStorageDirectory == ".") return false;
        if (settings.AiStorageDirectory is { } path && Path.IsPathFullyQualified(path))
            return Same(path, legacy) && !settings.KeepLegacyAiStorage;
        return HasFiles(legacy);
    }

    internal static string Preference(string path) => Same(path, Default) ? "." : Normalize(path);

    internal static bool Same(string left, string right) => Normalize(left).Equals(Normalize(right), PathComparison);

    internal static bool HasFiles(string root) => ManagedDirectories.Any(name => IsManaged(root, name) &&
        Directory.Exists(Path.Combine(root, name)) && Directory.EnumerateFileSystemEntries(Path.Combine(root, name)).Any());

    private static bool IsManaged(string root, string name) => name switch
    {
        "ComfyUI" => File.Exists(Path.Combine(root, name, AI.ManagedComfy.OwnerMarker)),
        "models" => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPOSA_MODELS_DIR")) ||
            (!Same(root, Root) && !Same(root, Legacy)),
        _ => true
    };

    internal static async Task CopyAsync(string source, string destination, IProgress<TransferProgress>? progress,
        CancellationToken cancellation)
    {
        source = Normalize(source);
        destination = Normalize(destination);
        if (Same(source, destination)) return;
        if (Path.GetRelativePath(source, destination) is var relative && !Path.IsPathRooted(relative) &&
            relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison))
            throw new IOException("Choose an AI folder outside the original folder.");
        EnsureRegularPath(destination);
        if (IsManaged(source, "ComfyUI") && Directory.Exists(Path.Combine(destination, "ComfyUI")) &&
            !IsManaged(destination, "ComfyUI") && Directory.EnumerateFileSystemEntries(Path.Combine(destination, "ComfyUI")).Any())
            throw new IOException("The ComfyUI folder already exists. Connect it as an existing installation.");
        var files = Files(source).ToArray();
        var required = files.Where(file => !File.Exists(Target(file))).Sum(file => file.Length);
        if (new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace < required)
            throw new IOException("There is not enough free space for the AI files in the selected folder.");
        Directory.CreateDirectory(destination);
        long copied = 0;
        foreach (var file in files)
        {
            cancellation.ThrowIfCancellationRequested();
            var path = Target(file);
            EnsureRegularPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                if (!await EqualAsync(file, path, cancellation).ConfigureAwait(false))
                    throw new IOException($"The destination already contains different data at {path}.");
                continue;
            }

            var stage = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await using (var input = file.OpenRead())
                await using (var output = File.Create(stage))
                    await TransferProgress.CopyAsync(input, output, "Copying AI files…", file.Length, null, cancellation)
                        .ConfigureAwait(false);
                if (!await EqualAsync(file, stage, cancellation).ConfigureAwait(false))
                    throw new IOException($"The copied file could not be verified: {file.Name}");
                cancellation.ThrowIfCancellationRequested();
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stage, File.GetUnixFileMode(file.FullName));
                File.Move(stage, path);
            }
            finally { File.Delete(stage); }
            copied += file.Length;
            progress?.Report(new("Copying AI files…", copied, required, Measuring: true));
        }

        foreach (var backend in LocalGeometryRuntime.NativeBackends.Prepend(GeometryBackend.Cpu))
        {
            if (LocalGeometryRuntime.FindInstalled(source, backend) == null) continue;
            var python = LocalGeometryRuntime.FindInstalled(destination, backend) ??
                throw new IOException("The copied local AI runtime is incomplete.");
            await LocalGeometryRuntime.ProbePythonAsync(python, backend, cancellation).ConfigureAwait(false);
        }

        string Target(FileInfo file) => Path.Combine(destination, Path.GetRelativePath(source, file.FullName));
    }

    internal static async Task RemoveVerifiedCopiesAsync(string source, string destination,
        IProgress<TransferProgress>? progress, CancellationToken cancellation)
    {
        if (Same(source, destination)) throw new IOException("The old AI folder is still active.");
        EnsureRegularPath(destination);
        var files = Files(source).ToArray();
        var removable = new List<FileInfo>();
        foreach (var file in files)
        {
            cancellation.ThrowIfCancellationRequested();
            var path = Path.Combine(destination, Path.GetRelativePath(source, file.FullName));
            EnsureRegularPath(path);
            if (await EqualAsync(file, path, cancellation).ConfigureAwait(false))
                removable.Add(file);
        }
        long total = removable.Sum(file => file.Length), removed = 0;
        foreach (var file in removable.OrderBy(file => file.Name == AI.ManagedComfy.OwnerMarker))
        {
            cancellation.ThrowIfCancellationRequested();
            EnsureRegularPath(file.FullName);
            var path = Path.Combine(destination, Path.GetRelativePath(source, file.FullName));
            EnsureRegularPath(path);
            if (!await EqualAsync(file, path, cancellation).ConfigureAwait(false)) continue;
            var length = file.Length;
            file.Delete();
            removed += length;
            progress?.Report(new("Removing verified old copies…", removed, total));
        }
    }

    private static IEnumerable<FileInfo> Files(string root)
    {
        EnsureRegularPath(root);
        foreach (var name in ManagedDirectories)
        {
            if (!IsManaged(root, name)) continue;
            var path = Path.Combine(root, name);
            EnsureRegularPath(path);
            if (!Directory.Exists(path)) continue;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
                if (!file.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                    !file.Name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    yield return file;
        }
    }

    private static async Task<bool> EqualAsync(FileInfo source, string destination, CancellationToken cancellation)
    {
        source.Refresh();
        if (!source.Exists || new FileInfo(destination) is not { Exists: true } target || target.Length != source.Length) return false;
        await using var left = source.OpenRead();
        await using var right = target.OpenRead();
        var expected = await SHA256.HashDataAsync(left, cancellation).ConfigureAwait(false);
        var actual = await SHA256.HashDataAsync(right, cancellation).ConfigureAwait(false);
        return expected.SequenceEqual(actual);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static void EnsureRegularPath(string path)
    {
        for (string? entry = Path.GetFullPath(path); entry != null; entry = Path.GetDirectoryName(entry))
        {
            try
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Choose an AI folder without symbolic links or junctions: {entry}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
