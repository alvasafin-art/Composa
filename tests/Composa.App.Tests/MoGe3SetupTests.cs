using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class MoGe3SetupTests
{
    [Fact]
    public void Desktop_discovery_prefers_an_installation_with_MoGe_support_and_finds_its_python()
    {
        var temporary = Directory.CreateTempSubdirectory("composa-depth-setup-");
        try
        {
            var older = CreateInstall("old", false);
            var current = CreateInstall("new", true);
            var registry = Path.Combine(temporary.FullName, "installations.json");
            File.WriteAllText(registry, JsonSerializer.Serialize(new[]
            {
                new { installPath = older },
                new { installPath = current }
            }));
            var runtime = Assert.IsType<PanoramaRuntime>(PanoramaSetup.DetectDesktop(registry));
            Assert.True(runtime.SupportsMoGe3);
            Assert.Equal(Path.Combine(current, "ComfyUI"), runtime.ComfyRoot);
            Assert.Contains(Path.Combine(current, "models", "geometry_estimation"), runtime.GeometryModelDirectories());

            string CreateInstall(string name, bool withMoGe)
            {
                var parent = Path.Combine(temporary.FullName, name);
                var root = Path.Combine(parent, "ComfyUI");
                Make(Path.Combine(root, "main.py"));
                Make(Path.Combine(root, "comfy_api", "latest", "__init__.py"));
                Make(Path.Combine(parent, ".venv", OperatingSystem.IsWindows() ? "Scripts" : "bin",
                    OperatingSystem.IsWindows() ? "python.exe" : "python"));
                if (withMoGe)
                {
                    Make(Path.Combine(root, "comfy", "ldm", "moge", "model.py"));
                    Make(Path.Combine(root, "comfy_extras", "nodes_moge.py"));
                }
                return parent;
            }
        }
        finally { temporary.Delete(recursive: true); }

        static void Make(string file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
        }
    }

    [Fact]
    public void Legacy_profiles_default_to_cpu_without_an_installed_native_runtime()
    {
        var settings = Settings.FromJson("""{"UseSelectionGpu":true}""");
        var choices = new[] { GeometryBackend.Cpu, GeometryBackend.Xpu };
        Assert.Null(settings.MoGe3Backend);
        Assert.Null(settings.MarigoldBackend);
        Assert.Equal(GeometryBackend.Cpu, PanoramaSetup.ChooseTorchBackend(settings.MoGe3Backend, choices, true,
            backend => backend == GeometryBackend.Cpu));
        Assert.Equal(GeometryBackend.Xpu, PanoramaSetup.ChooseTorchBackend(settings.MoGe3Backend, choices, true,
            backend => backend == GeometryBackend.Xpu));
    }

    [Fact]
    public void Explicit_choices_survive_reload_and_never_select_an_incompatible_engine()
    {
        var settings = new Settings { MoGe3Backend = GeometryBackend.Cpu, MarigoldBackend = GeometryBackend.Xpu }.CopyPreferences();
        GeometryBackend[] choices = [GeometryBackend.Cpu, GeometryBackend.Xpu];
        Assert.Equal(GeometryBackend.Cpu, PanoramaSetup.ChooseTorchBackend(settings.MoGe3Backend, choices, true, _ => true));
        Assert.Equal(GeometryBackend.Xpu, PanoramaSetup.ChooseTorchBackend(settings.MarigoldBackend, choices, true, _ => false));
        Assert.Equal(GeometryBackend.Xpu, PanoramaSetup.ChooseTorchBackend(GeometryBackend.Vulkan, choices, true, _ => true));
    }

    [Fact]
    public void Turning_off_local_model_acceleration_uses_cpu_with_saved_gpu_engines()
    {
        var settings = new Settings
        {
            UseSelectionGpu = false,
            OnnxGeometryBackend = GeometryBackend.OnnxDirectMl,
            MoGe3Backend = GeometryBackend.Xpu,
            MarigoldBackend = GeometryBackend.Xpu
        }.CopyPreferences();
        GeometryBackend[] choices = [GeometryBackend.Cpu, GeometryBackend.Xpu];
        Assert.Equal(GeometryBackend.Cpu, PanoramaSetup.OnnxBackend(settings));
        Assert.False(PanoramaSetup.UseOnnxGpu(settings));
        Assert.Equal(GeometryBackend.Cpu, PanoramaSetup.ChooseTorchBackend(
            settings.MoGe3Backend, choices, settings.UseSelectionGpu, _ => true));
        Assert.Equal(GeometryBackend.Cpu, PanoramaSetup.ChooseTorchBackend(
            settings.MarigoldBackend, choices, settings.UseSelectionGpu, _ => true));
        Assert.Equal(GeometryBackend.Xpu, settings.MoGe3Backend);
        Assert.Equal(GeometryBackend.Xpu, settings.MarigoldBackend);
    }

    [AvaloniaFact]
    public async Task Installed_MoGe3_works_in_the_editor_without_experiment_paths()
    {
        var photos = Environment.GetEnvironmentVariable("COMPOSA_MOGE3_DEVICE_FIXTURES");
        var output = Environment.GetEnvironmentVariable("COMPOSA_MOGE3_DEVICE_OUTPUT");
        if (photos == null || output == null) return;
        Assert.Null(Environment.GetEnvironmentVariable("COMPOSA_MOGE3_WEIGHTS"));
        Assert.Null(Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_PYTHON"));
        var device = Environment.GetEnvironmentVariable("COMPOSA_MOGE3_TEST_DEVICE");
        var backend = device switch
        {
            "cpu" => GeometryBackend.Cpu,
            "cuda" => GeometryBackend.Cuda,
            "xpu" => GeometryBackend.Xpu,
            "rocm" => GeometryBackend.Rocm,
            _ => (GeometryBackend?)null
        };
        if (backend is { } selection)
            await LocalGeometryRuntime.InstallAsync(AppPaths.Cache, selection, TestContext.Current.CancellationToken);
        var models = OnnxModels.UserDirectory;
        OnnxModels.UserDirectory = Path.Combine(AppPaths.Cache, "models");
        var window = new MainWindow { Width = 1400, Height = 900 };
        try
        {
            var wide = Environment.GetEnvironmentVariable("COMPOSA_MOGE3_TEST_WIDE") == "1";
            window.Settings.DepthModel = wide ? MoGeVersion.MoGe3Int8Wide : MoGeVersion.MoGe3;
            if (wide && Environment.GetEnvironmentVariable("COMPOSA_MOGE3_TEST_DOWNLOAD_WIDE") == "1")
                await LocalModelStore.DownloadAsync(MoGeDepth.MoGe3WideLocalModel, null, TestContext.Current.CancellationToken);
            if (backend is { } selected)
            {
                window.Settings.MoGe3Backend = selected;
                var runtime = PanoramaSetup.Runtime(window.Settings);
                Assert.True(runtime.IsStandalone);
                Assert.Equal(device, runtime.ComputeDevice);
                Assert.Null(runtime.ComfyRoot);
            }
            Assert.Equal(MoGeAvailability.Ready, window.MockupDepthAnalyzer.Availability);
            window.Show();
            var owner = Assert.IsType<Composa.Editing.EditorSession>(await window.OpenPath(Path.Combine(photos, "tanker.png")));
            foreach (var kind in new[] { SceneDepthKind.Fog, SceneDepthKind.FocusBlur, SceneDepthKind.SceneLight })
            {
                var draft = Assert.IsType<Composa.Editing.SceneDepthDraft>(window.StartSceneDepth(kind, analyze: false));
                Assert.True(await window.AnalyzeVisibleSceneDepth(), kind.ToString());
                Assert.True(window.MockupDepthAnalyzer.UsesSelectedModel(draft.Effect!.Map));
                using var preview = DocumentRenderer.Flatten(draft.Preview(false));
                Assert.Equal((owner.Document.Width, owner.Document.Height), (preview.Width, preview.Height));
                Write(kind.ToString(), preview);
                Press("DepthCancel");
            }

            var mockup = Assert.IsType<Composa.Editing.SmartMockupDraft>(window.StartSmartMockup(fromPhoto: true));
            Assert.True(await window.ReplaceMockupFromPath(Path.Combine(photos, "logo.png"), mockup, review: false));
            Assert.True(await window.FitSmartMockupSurface(new SKPoint(owner.Document.Width * .29f, owner.Document.Height * .713f)));
            Assert.True(window.MockupDepthAnalyzer.UsesSelectedModel(mockup.Current.Geometry!));
            Assert.NotNull(mockup.Current.Shape?.Photo);
            using (var preview = DocumentRenderer.Flatten(mockup.Preview(false))) Write("Smart-Mockup", preview);
            Press("MockupCancel");

            var camera = Assert.IsType<Composa.Editing.SceneCameraDraft>(window.StartSceneCamera(analyze: false));
            Assert.True(await window.AnalyzeSceneCamera());
            Assert.True(window.MockupDepthAnalyzer.UsesSelectedModel(camera.Effect.Map));
            var pose = new SceneCameraPose { Yaw = 4, Anchor = new SKPoint(.29f, .713f) };
            camera.SetPose(SceneCameraTarget.Scene, pose);
            using var original = DocumentRenderer.Flatten(camera.Source);
            using var shot = await Task.Run(() => PanoramaExperiment.Shoot(original, camera.Effect.Map, camera.Settings,
                TestContext.Current.CancellationToken, PanoramaSetup.Runtime(window.Settings)));
            Assert.Equal(0, shot.Width % 32);
            Assert.Equal(0, shot.Height % 32);
            Write("Panorama", shot);
            Press("CameraCancel");
            owner.MarkSaved("moge3-test.cmps", owner.History.CurrentId);
        }
        finally
        {
            window.Close();
            OnnxModels.UserDirectory = models;
        }

        void Press(string name)
        {
            var button = window.GetVisualDescendants().OfType<Button>().Single(control => control.Name == name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        void Write(string name, SKBitmap bitmap)
        {
            Directory.CreateDirectory(output);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(output, name + ".png"));
            data.SaveTo(stream);
        }
    }
}
