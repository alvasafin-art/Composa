using Composa.Editing;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public class Setup41Tests
{
    private static AiSetupWizard Wizard(Settings settings) =>
        new(settings, new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines")), null);

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == id);

    private static void Press(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    [AvaloniaTheory]
    [InlineData(ShapeKind.Rectangle)]
    [InlineData(ShapeKind.Star)]
    public void Shared_shapes_preserve_geometry_and_undo_once(ShapeKind kind)
    {
        var window = new MainWindow { Width = 1280, Height = 820 };
        var s = EditorSession.NewCanvas(500, 300, SKColors.White);
        window.Show();
        window.AddSession(s);
        try
        {
            var one = s.AddShape(new ShapeStyle(ShapeKind.Rectangle, (uint)SKColors.Red, 4), SKRect.Create(10, 10, 60, 80))!;
            var two = s.AddShape(new ShapeStyle(kind, (uint)SKColors.Blue, 0), SKRect.Create(90, 10, 100, 100))!;
            window.SelectTool(Tool.Move);
            s.SelectLayer(one.Id);
            s.SelectLayer(two.Id, extend: true);
            Dispatcher.UIThread.RunJobs();
            var shared = Find<StackPanel>(window, "SharedLayerProperties");
            Assert.Equal(kind == ShapeKind.Rectangle, shared.GetVisualDescendants().Any(c => c.Name == "RectangleCornerRadii"));
            Press(window, "FillVisibility");
            Assert.All(s.SelectedRoots(), l => Assert.False(l.Shape!.FillEnabled));
            Press(window, "FillVisibility");
            Assert.All(s.SelectedRoots(), l => Assert.True(l.Shape!.FillEnabled));
            s.ChangeSelectedShapes(st => st with { StrokeWidth = 7, Fill = (uint)SKColors.Green });
            Assert.All(s.SelectedRoots(), l => Assert.Equal(7, l.Shape!.StrokeWidth));
            Assert.Equal(kind, two.Shape!.Kind);
            Assert.Equal(4, one.Shape!.CornerRadius);
            s.Undo();
            Assert.Equal((uint)SKColors.Red, s.Document.Find(one.Id)!.Shape!.Fill);
            Assert.Equal((uint)SKColors.Blue, s.Document.Find(two.Id)!.Shape!.Fill);
        }
        finally { s.MarkSaved("test.cmps", s.History.CurrentId); window.Close(); }
    }

    [AvaloniaFact]
    public void Text_selection_keeps_each_string_and_one_undo_step()
    {
        var window = new MainWindow { Width = 1280, Height = 820 };
        var s = EditorSession.NewCanvas(500, 300, SKColors.White);
        window.Show();
        window.AddSession(s);
        try
        {
            var first = s.AddText(new SKPoint(10, 10), new TextStyle { Text = "First", Size = 20 });
            var second = s.AddText(new SKPoint(100, 80), new TextStyle { Text = "Second", Size = 24 });
            window.SelectTool(Tool.Move);
            s.SelectLayer(first.Id);
            s.SelectLayer(second.Id, extend: true);
            Dispatcher.UIThread.RunJobs();
            Find<StackPanel>(window, "SharedLayerProperties");
            s.SetTextSize(36);
            Assert.All(s.SelectedRoots(), l => Assert.Equal(36, l.Text!.Size));
            Assert.Equal("First", first.Text!.Text);
            Assert.Equal("Second", second.Text!.Text);
            s.Undo();
            Assert.Equal(20, s.Document.Find(first.Id)!.Text!.Size);
            Assert.Equal(24, s.Document.Find(second.Id)!.Text!.Size);
        }
        finally { s.MarkSaved("test.cmps", s.History.CurrentId); window.Close(); }
    }

    [AvaloniaFact]
    public void Reopening_uses_inventory_and_protects_shared_files()
    {
        var wizard = Wizard(new Settings());
        wizard.LoadInventory(BuiltInModels.Files.ToHashSet());
        var dialog = wizard.CreateWindow();
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Start_none");
            Assert.Contains(wizard.SelectedGroups, g => g.Name == "4x NMKD Siax 200k");
            Press(dialog, "LocalDetail");
            Assert.Empty(wizard.RemovalPlan());
            Press(dialog, "LocalFast");
            Assert.Contains(wizard.SelectedGroups, g => g.Files.Contains(RelativeSceneDepth.Model));
            Assert.Empty(wizard.RemovalPlan());
        }
        finally { dialog.Close(); }
    }

    private sealed class PortableReleases : IReleaseSource
    {
        internal string? Tag = "v0.49.0";
        public Task<ReleaseInfo?> Latest(CancellationToken cancel) => Task.FromResult(Tag == null ? null :
            new ReleaseInfo(Tag, "https://example.com", false));
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.Classic, 1220, true)]
    [InlineData("en", EditorTheme.LightNeutral, 920, false)]
    [InlineData("ru", EditorTheme.DarkNeutral, 920, false)]
    public async Task Portable_startup_changes_only_on_save(string language, EditorTheme theme, int width, bool save)
    {
        if (ManagedComfy.Packages.Length == 0) return;
        var app = (App)Application.Current!;
        var previous = (Locale.Language, app.CurrentTheme, AiStorage.Root, OnnxModels.UserDirectory);
        var temp = Directory.CreateTempSubdirectory("composa-portable-test-");
        var owner = new Window();
        try
        {
            var settings = new Settings { AiStorageDirectory = temp.FullName, Theme = theme };
            settings.ComfyLocalInstallations[ManagedComfy.Endpoint] = ".";
            AiStorage.Initialize(settings);
            var root = Directory.CreateDirectory(Path.Combine(ManagedComfy.Folder, "ComfyUI")).FullName;
            File.WriteAllText(Path.Combine(ManagedComfy.Folder, ManagedComfy.OwnerMarker), "test");
            File.WriteAllText(Path.Combine(root, "main.py"), "");
            File.WriteAllText(Path.Combine(root, "folder_paths.py"), "");
            var versionFile = Path.Combine(root, "comfyui_version.py");
            File.WriteAllText(versionFile, "__version__ = \"0.48.0\"");
            var releases = new PortableReleases { Tag = save ? null : "v0.49.0" };
            Assert.NotNull(ManagedComfy.Installation);
            Locale.Language = language;
            app.ApplyTheme(theme);
            owner.Show();
            var service = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 0, comfyReleases: releases);
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.Width = width;
            dialog.Height = 840;
            Dispatcher.UIThread.RunJobs();
            var startup = Find<CheckBox>(dialog, "StartManagedComfy");
            Assert.True(startup.IsChecked);
            Assert.True(startup.IsEffectivelyVisible && startup.IsEnabled);
            var update = Find<Button>(dialog, "UpdateManagedComfy");
            var label = Find<TextBlock>(dialog, "ManagedComfyVersion");
            var status = Find<TextBlock>(dialog, "ManagedComfyUpdateStatus");
            if (save)
            {
                Screenshots.WaitForCanvas(dialog);
                Assert.Contains("0.48.0", label.Text);
                Assert.False(update.IsVisible);
                Assert.Equal(Locale.T("Could not check for updates."), status.Text);
                Assert.True(Screenshots.Save(dialog, "comfy-check-offline"));
                releases.Tag = "v0.48.0";
                Press(dialog, "CheckManagedComfy");
                Assert.Equal(Locale.T("No updates available"), status.Text);
                Assert.False(update.IsVisible);
                Assert.True(Screenshots.Save(dialog, "comfy-up-to-date"));
                releases.Tag = "v0.49.0";
                Press(dialog, "CheckManagedComfy");
            }
            Assert.True(Screenshots.Save(dialog, $"comfy-portable-{language}-{width}"));
            Assert.Contains("0.48.0", label.Text);
            Assert.Contains("0.49.0", status.Text);
            Assert.True(update.IsEffectivelyVisible && update.IsEnabled);
            startup.IsChecked = false;
            Assert.True(settings.StartManagedComfy);
            if (save)
                dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Locale.T("Save settings")))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else dialog.Close();
            Assert.Equal(save, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(!save, settings.StartManagedComfy);
            Assert.True(ManagedComfy.OwnsEndpoint(settings));
        }
        finally
        {
            owner.Close();
            app.ApplyTheme(previous.CurrentTheme);
            Locale.Language = previous.Language;
            AiStorage.Initialize(new Settings { AiStorageDirectory = previous.Root });
            OnnxModels.UserDirectory = previous.UserDirectory;
            temp.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task Cloud_does_not_offer_portable_and_offline_cloud_has_no_models()
    {
        var owner = new Window();
        owner.Show();
        var settings = new Settings { ComfyServerUrl = ComfyServerAddress.Cloud };
        var service = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        try
        {
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 0);
            var dialog = Assert.Single(owner.OwnedWindows);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Find<StackPanel>(dialog, "LocalComfyOptions").IsVisible);
            var tabs = Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>());
            tabs.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Name == "Files_ideogram-4.6-dev");
            tabs.SelectedIndex = 6;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(Find<ComboBox>(dialog, "DefaultModelCameraRestore").Items.Cast<string>(), name => name.Contains("AnyAngle"));
            dialog.Close();
            Assert.False(await pending);
        }
        finally { owner.Close(); }
    }

    [Theory]
    [InlineData("bria-selection", AiTaskKind.ObjectSelection)]
    [InlineData("topaz-wonder-4", AiTaskKind.Upscale)]
    [InlineData("topaz-reimagine", AiTaskKind.Upscale)]
    [InlineData("recraft-selection", AiTaskKind.ObjectSelection)]
    [InlineData("recraft-upscale", AiTaskKind.Upscale)]
    public void Partner_tools_are_only_offered_with_credit_access_and_nodes(string id, AiTaskKind task)
    {
        var settings = new Settings();
        var service = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var engine = service.Engines.Find(id)!;
        Assert.Equal(id, engine.Id);
        var graph = service.Engines.ReadWorkflow(engine, EngineCatalog.WorkflowFor(engine, task));
        Assert.True(ComfyClient.UsesApiCredits(graph));
        if (engine.ApiModel == PartnerNodes.Topaz)
        {
            WorkflowExecution.Upscale(graph, 2, 300, 400);
            var inputs = graph["upscale"]!["inputs"]!;
            Assert.Equal(600, inputs["output_width"]!.GetValue<int>());
            Assert.Equal(800, inputs["output_height"]!.GetValue<int>());
            Assert.Equal(engine.ModelName, "Topaz " + inputs["model"]!.GetValue<string>());
        }
        var catalog = new ComfyServerCapabilities { NodeTypes = engine.RequiredNodeTypes.ToHashSet() };
        service.SetConnectedForTests(catalog);
        bool Offered(bool credits) => ImageOperationModels.Choices(service, task, null, new Dictionary<string, string>(),
            settings.Workflows, settings, true, credits, [], null).Any(c => c.Engine.Id == id);
        Assert.False(Offered(false));
        Assert.True(Offered(true));
        catalog.NodeTypes.Remove(engine.ApiModel!);
        Assert.False(Offered(true));
    }

    [Fact]
    public void Upgrade_keeps_backends_and_storage()
    {
        var dir = Directory.CreateTempSubdirectory("composa-upgrade-");
        try
        {
            var file = Path.Combine(dir.FullName, "settings.json");
            var runtime = Directory.CreateDirectory(Path.Combine(dir.FullName, "AI", "geometry-runtime"));
            var marker = Path.Combine(runtime.FullName, "installed");
            File.WriteAllText(marker, "old runtime");
            var settings = Settings.LoadFrom(file);
            settings.MoGe3Backend = GeometryBackend.Vulkan;
            settings.MarigoldBackend = GeometryBackend.Cuda;
            settings.OnnxGeometryBackend = GeometryBackend.OnnxDirectMl;
            settings.AiStorageDirectory = runtime.Parent!.FullName;
            Assert.True(settings.SaveTo(file));
            var restored = Settings.LoadFrom(file);
            Assert.Equal(settings.MoGe3Backend, restored.MoGe3Backend);
            Assert.Equal(settings.MarigoldBackend, restored.MarigoldBackend);
            Assert.Equal(settings.OnnxGeometryBackend, restored.OnnxGeometryBackend);
            Assert.Equal("old runtime", File.ReadAllText(Path.Combine(AiStorage.Resolve(restored), "geometry-runtime", "installed")));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void All_portable_weights_are_pinned()
    {
        var engines = new EngineCatalog(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        foreach (var engine in engines.Profiles.Where(p => !p.PaidApi))
            foreach (var slot in engines.ModelSlots(engine))
            {
                var file = ComfyModelInstallation.PortableFile(slot.Default);
                var download = ComfyModelInstallation.KnownDownload(slot, file);
                Assert.NotNull(download);
                Assert.Equal(64, download.Sha256!.Length);
                Assert.True(ComfyModelInstallation.Weights[file].Bytes > 0);
            }
        Assert.Equal(4, ComfyModelInstallation.Weights.Keys.Count(f => f.StartsWith("birefnet_v2_")));
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64)
            Assert.Equal("nvidia", AiSetupWizard.Package(3)?.File);
    }

    [Fact]
    public void Background_model_is_not_a_generator_and_dark_pixels_keep_opacity()
    {
        var api = new DirectImageGenerator(ImageGenerationRoute.DirectApi, "", "https://example.org/v1", "");
        var roles = new HashSet<string> { "mask" };
        ImageModelChoice[] Choices(AiTaskKind task) => ImageOperationModels.DirectChoices(api with { Task = task },
            [("mask", "Cutout")], "Example", true, cutouts: roles).ToArray();
        Assert.DoesNotContain(Choices(AiTaskKind.GenerateImage), c => c.Identifier == "mask");
        Assert.Contains(Choices(AiTaskKind.ObjectSelection), c => c.Identifier == "mask");
        using var image = new SKBitmap(2, 1);
        image.SetPixel(0, 0, SKColors.Black);
        image.SetPixel(1, 0, SKColors.Transparent);
        using var mask = DirectImageUtilities.CutoutMask(image, CancellationToken.None);
        Assert.Equal(255, mask.GetPixelSpan()[0]);
        Assert.Equal(0, mask.GetPixelSpan()[1]);
    }
}
