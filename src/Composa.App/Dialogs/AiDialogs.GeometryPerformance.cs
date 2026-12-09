using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private static Control GeometryPerformance(Window owner, Settings settings, CheckBox selectionGpu, CancellationToken lifetime,
        out Action refresh, out Action apply)
    {
        var draft = new Settings
        {
            OnnxGeometryBackend = settings.OnnxGeometryBackend,
            MoGe3Backend = settings.MoGe3Backend,
            MarigoldBackend = settings.MarigoldBackend,
            MoGe3VulkanRunner = settings.MoGe3VulkanRunner
        };
        apply = () =>
        {
            settings.OnnxGeometryBackend = draft.OnnxGeometryBackend;
            settings.MoGe3Backend = draft.MoGe3Backend;
            settings.MarigoldBackend = draft.MarigoldBackend;
            settings.MoGe3VulkanRunner = draft.MoGe3VulkanRunner;
        };
        var status = Caption("");
        status.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var busy = false;
        Action update = () => { };
        MoGeVersion DisplayedDepthModel() => MoGeDepth.RequiresGeometryRuntime(settings.DepthModel)
            ? settings.DepthModel : MoGeVersion.MoGe3;

        var onnx = Row("ONNX models", "OnnxGeometryBackend", PanoramaSetup.OnnxBackends,
            () => PanoramaSetup.OnnxBackend(draft), backend => draft.OnnxGeometryBackend = backend,
            installed: _ => true);
        var depth = Row("MoGe 3", "MoGe3Backend", () => PanoramaSetup.DepthBackends(draft, DisplayedDepthModel()),
            () => PanoramaSetup.DepthBackend(draft, DisplayedDepthModel()), backend => draft.MoGe3Backend = backend,
            backend => LocalGeometryRuntime.FindInstalled(AppPaths.Cache, PackageFor(backend)) != null);
        var light = Row("Marigold", "MarigoldBackend", PanoramaSetup.TorchBackends,
            () => PanoramaSetup.LightBackend(draft), backend => draft.MarigoldBackend = backend,
            backend => MarigoldNormals.IsInstalled(AppPaths.Cache, false, backend),
            (backend, cancel) => MarigoldNormals.InstallAsync(AppPaths.Cache, false, cancel, backend));

        var vulkan = Ui.TextButton("Use Vulkan runner…", () => { });
        vulkan.Name = "ChooseMoGeVulkanRunner";
        vulkan.IsVisible = OperatingSystem.IsWindows() && LocalGeometryRuntime.IsSupported;
        vulkan.Click += async (_, _) =>
        {
            try
            {
                var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Locale.T("Use Vulkan runner…"),
                    FileTypeFilter = [new FilePickerFileType("Windows executable") { Patterns = ["*.exe"] }]
                });
                if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path || lifetime.IsCancellationRequested) return;
                await VulkanGeometry.ValidateRunner(path, lifetime);
                draft.MoGe3VulkanRunner = path;
                status.Text = "";
                update();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                status.Text = Locale.T("Could not use the Vulkan runner.") + " " + error.Message;
            }
        };

        var runner = Caption("");
        runner.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        void Refresh()
        {
            draft.UseSelectionGpu = selectionGpu.IsChecked == true;
            onnx.Update();
            depth.Update();
            light.Update();
            runner.IsVisible = PanoramaSetup.HasVulkan(draft);
            runner.Text = runner.IsVisible ? draft.MoGe3VulkanRunner : "";
            vulkan.IsEnabled = !busy && draft.UseSelectionGpu;
        }
        refresh = update = Refresh;
        selectionGpu.IsCheckedChanged += (_, _) => update();
        update();
        return Card(Ui.Column(10, Heading("Local model engines", 14), onnx.Control, depth.Control, light.Control,
            Ui.Column(5, vulkan, runner), status), 16);

        static GeometryBackend PackageFor(GeometryBackend backend) =>
            backend == GeometryBackend.Vulkan ? GeometryBackend.Cpu : backend;

        (Control Control, Action Update) Row(string title, string name, Func<GeometryBackend[]> choices,
            Func<GeometryBackend> selected, Action<GeometryBackend> save, Func<GeometryBackend, bool> installed,
            Func<GeometryBackend, CancellationToken, Task>? installPackage = null)
        {
            var options = Array.Empty<GeometryBackend>();
            var refreshing = false;
            var combo = new ComboBox { Name = name, MinWidth = 155 };
            Avalonia.Automation.AutomationProperties.SetName(combo, Locale.T(title));
            var install = Ui.TextButton("Install runtime", () => { });
            install.Name = "Install" + name;
            combo.SelectionChanged += (_, _) =>
            {
                if (refreshing || combo.SelectedIndex < 0 || combo.SelectedIndex >= options.Length) return;
                save(options[combo.SelectedIndex]);
                status.Text = "";
                update();
            };
            install.Click += async (_, _) =>
            {
                if (busy) return;
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                var backend = selected();
                busy = true;
                update();
                status.Text = Locale.T("Installing local geometry runtime…");
                try
                {
                    if (installPackage != null) await installPackage(backend, cancel.Token);
                    else await LocalGeometryRuntime.InstallAsync(AppPaths.Cache, PackageFor(backend), cancel.Token);
                    status.Text = "";
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or
                    InvalidDataException or System.ComponentModel.Win32Exception)
                {
                    status.Text = Locale.T("Could not install the local model.") + " " + error.Message;
                }
                finally
                {
                    busy = false;
                    update();
                }
            };
            return (Columns("*,Auto,Auto", Caption(title), combo, install), () =>
            {
                refreshing = true;
                var available = choices();
                if (!options.SequenceEqual(available))
                {
                    options = available;
                    combo.ItemsSource = options.Select(value => Locale.T(LocalGeometryRuntime.BackendName(value))).ToArray();
                }
                var backend = selected();
                combo.SelectedIndex = Array.IndexOf(options, backend);
                combo.IsEnabled = !busy && draft.UseSelectionGpu;
                install.IsVisible = !installed(backend) && LocalGeometryRuntime.SupportsBackend(PackageFor(backend));
                install.IsEnabled = !busy;
                refreshing = false;
            });
        }
    }
}
