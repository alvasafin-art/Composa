using System.Runtime.InteropServices;
using Composa.Editing;
using Composa.Vision;

namespace Composa.App;

internal static class BuiltInModels
{
    internal sealed record Group(string Name, string Usage, IReadOnlyList<OnnxModel> Files, OnnxModel? Compatible = null)
    {
        internal IEnumerable<OnnxModel> MissingFiles(IReadOnlySet<OnnxModel> installed) =>
            Compatible != null && installed.Contains(Compatible) ? [] : Files.Where(file => !installed.Contains(file));
    }

    internal static readonly Group[] Groups =
    [
        new("MoGe-2 ViT-S", "Depth range masks, scene light, Smart Mockup and Viewpoint", [MoGeDepth.LocalModel], MoGeDepth.LegacyLocalModel),
        new("MoGe-3 ViT-L FP16", "Depth range masks, scene light, Smart Mockup and Viewpoint", [MoGeDepth.MoGe3LocalModel]),
        new(MoGeDepth.MoGe3WideLocalModel.Name, "Depth range masks, Smart Mockup and Viewpoint", [MoGeDepth.MoGe3WideLocalModel]),
        new("Depth Anything V2 Small", "Distance Fog and Focus Blur by Depth", [RelativeSceneDepth.Model]),
        new("Metric3Dv2 ViT-Small", "Scene Light · compact ONNX normals", SceneLightModels.Files(SceneLightNormalModel.Metric3D)),
        new("Marigold v1.1 W4A16", "Scene Light · 4-bit UNet and FP16 VAE", SceneLightModels.Files(SceneLightNormalModel.MarigoldW4A16)),
        new("Marigold v1.1 INT8", "Scene Light · 8-bit UNet and FP16 VAE", SceneLightModels.Files(SceneLightNormalModel.MarigoldInt8)),
        new("EfficientSAM S", "Object selection", [PromptModels.EfficientSamS.Encoder, PromptModels.EfficientSamS.Decoder]),
        new("ViTMatte", "Refine selection and remove backgrounds", [RefinementModels.VitMatte]),
        new("EfficientSAM Ti", "Object selection and depth edges", [PromptModels.EfficientSamTi.Encoder, PromptModels.EfficientSamTi.Decoder]),
        new("U²-Net lite", "Subject selection and depth edges", [SubjectModels.U2NetP]),
        new("4x NMKD Siax 200k", "Upscale", [SiaxUpscaler.Model]),
        new("MODNet", "Person selection", [SubjectModels.ModNet])
    ];

    internal static IEnumerable<OnnxModel> Files => Groups.SelectMany(group => group.Files).Distinct()
        .Append(MoGeDepth.LegacyLocalModel).Append(MockupPreparation.IntrinsicsModel);
    internal static string RemovalMarker(OnnxModel model) => Path.Combine(OnnxModels.Directory, model.Sha256 + ".removed");
    private static IEnumerable<OnnxModel> Migratable => Files.Where(file => !File.Exists(RemovalMarker(file)));
    internal static Task Migration { get; private set; } = Task.CompletedTask;

    internal static void Initialize()
    {
        OnnxModels.UserDirectory = Path.Combine(AiStorage.Root, "models");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPOSA_MODELS_DIR"))) return;
        var current = AppContext.BaseDirectory;
        // Open cached baselines before the updater clears older packages at launch.
        var baselines = OpenPackages(Directory.GetParent(Path.TrimEndingDirectorySeparator(current))?.FullName);
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ComposaStudio", "current", "models");
        Migration = Task.Run(async () =>
        {
            try
            {
                await LocalModelStore.ImportAsync(Migratable, [Path.Combine(current, "models"), installed], baselines, CancellationToken.None);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Local model migration: {0}", error.Message);
            }
            finally
            {
                foreach (var archive in baselines) archive.Dispose();
            }
        });
    }

    internal static void PreserveUpgradeBackup()
    {
        if (!OperatingSystem.IsWindows() || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPOSA_MODELS_DIR"))) return;
        OnnxModels.UserDirectory = Path.Combine(AiStorage.Root, "models");
        var current = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var root = Directory.GetParent(current)?.FullName;
        if (root == null) return;
        var temp = Path.Combine(root, "packages", "VelopackTemp");
        if (!Directory.Exists(temp)) return;

        // Velopack removes the old current directory right after the updated hook returns.
        // On the same volume a hard link retains each weight without copying hundreds of MB.
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(11));
        try
        {
            foreach (var backup in Directory.EnumerateDirectories(temp, "tmp_*"))
            {
                if (!File.Exists(Path.Combine(backup, "sq.version"))) continue;
                var models = Path.Combine(backup, "models");
                foreach (var model in Migratable)
                {
                    time.Token.ThrowIfCancellationRequested();
                    var source = Path.Combine(models, model.File);
                    var destination = Path.Combine(OnnxModels.Directory, model.File);
                    if (File.Exists(destination) || new FileInfo(source) is not { Exists: true } info || info.Length != model.Bytes)
                        continue;
                    Directory.CreateDirectory(OnnxModels.Directory);
                    if (!CreateHardLink(destination, source, IntPtr.Zero))
                        LocalModelStore.ImportAsync([model], [models], [], time.Token).GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("Local model backup: {0}", error.Message);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string target, string source, IntPtr attributes);

    private static List<Stream> OpenPackages(string? root)
    {
        var streams = new List<Stream>();
        if (!OperatingSystem.IsWindows() || root == null) return streams;
        var packages = Path.Combine(root, "packages");
        if (!Directory.Exists(packages)) return streams;
        try
        {
            foreach (var file in Directory.EnumerateFiles(packages, "ComposaStudio-*-full.nupkg"))
            {
                try { streams.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return streams;
    }
}
