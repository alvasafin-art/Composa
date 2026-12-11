using Avalonia.Controls;
using Composa.IO;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private static Control GeometryPerformance(Settings settings, CheckBox selectionGpu, CancellationToken lifetime,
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
            (backend, progress, cancel) => MarigoldNormals.InstallAsync(AppPaths.Cache, false, cancel, backend, progress));

        var vulkan = Ui.TextButton("Install Vulkan", () => { });
        vulkan.Name = "InstallMoGeVulkan";
        vulkan.IsVisible = MoGeVulkanInstallation.IsSupported;
        vulkan.Click += async (_, _) =>
        {
            string? executable = null;
            var installed = await SettingsTransfer.Run("Installing MoGe 3 Vulkan…", (progress, cancel) => Task.Run(async () =>
            {
                executable = await MoGeVulkanInstallation.Install(AppPaths.Cache, cancel, progress);
                if (LocalGeometryRuntime.FindInstalled(AppPaths.Cache, GeometryBackend.Cpu) == null)
                    await LocalGeometryRuntime.InstallAsync(AppPaths.Cache, GeometryBackend.Cpu, cancel, progress);
            }, cancel));
            if (!installed || lifetime.IsCancellationRequested) return;
            draft.MoGe3VulkanRunner = executable;
            draft.MoGe3Backend = GeometryBackend.Vulkan;
            update();
        };

        var runner = Caption("");
        runner.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        void Refresh()
        {
            draft.UseSelectionGpu = selectionGpu.IsChecked == true;
            if (!PanoramaSetup.HasVulkan(draft) && MoGeVulkanInstallation.FindInstalled(AppPaths.Cache) is { } installed &&
                LocalGeometryRuntime.FindInstalled(AppPaths.Cache, GeometryBackend.Cpu) != null)
                draft.MoGe3VulkanRunner = installed;
            onnx.Update();
            depth.Update();
            light.Update();
            runner.IsVisible = PanoramaSetup.HasVulkan(draft);
            runner.Text = runner.IsVisible ? Locale.T("MoGe 3 Vulkan installed") : "";
            ToolTip.SetTip(runner, draft.MoGe3VulkanRunner);
            vulkan.Content = Locale.T(runner.IsVisible ? "Reinstall Vulkan" : "Install Vulkan");
            vulkan.IsEnabled = !SettingsTransfer.IsBusy && draft.UseSelectionGpu;
        }
        refresh = update = Refresh;
        selectionGpu.IsCheckedChanged += (_, _) => update();
        var transferBusy = SettingsTransfer.IsBusy;
        void TransferChanged()
        {
            if (transferBusy == SettingsTransfer.IsBusy) return;
            transferBusy = SettingsTransfer.IsBusy;
            update();
        }
        SettingsTransfer.Changed += TransferChanged;
        lifetime.Register(() => SettingsTransfer.Changed -= TransferChanged);
        update();
        return Card(Ui.Column(10, Heading("Local model engines", 14), onnx.Control, depth.Control, light.Control,
            Ui.Column(5, vulkan, runner), SettingsTransfer.View(lifetime)), 16);

        static GeometryBackend PackageFor(GeometryBackend backend) =>
            backend == GeometryBackend.Vulkan ? GeometryBackend.Cpu : backend;

        (Control Control, Action Update) Row(string title, string name, Func<GeometryBackend[]> choices,
            Func<GeometryBackend> selected, Action<GeometryBackend> save, Func<GeometryBackend, bool> installed,
            Func<GeometryBackend, IProgress<TransferProgress>, CancellationToken, Task>? installPackage = null)
        {
            var options = Array.Empty<GeometryBackend>();
            var refreshing = false;
            var combo = new ComboBox { Name = name, MinWidth = 155, Padding = Palette.CapsuleTextPadding };
            Avalonia.Automation.AutomationProperties.SetName(combo, Locale.T(title));
            var install = Ui.TextButton("Install runtime", () => { });
            install.Name = "Install" + name;
            combo.SelectionChanged += (_, _) =>
            {
                if (refreshing || combo.SelectedIndex < 0 || combo.SelectedIndex >= options.Length) return;
                save(options[combo.SelectedIndex]);
                update();
            };
            install.Click += async (_, _) =>
            {
                var backend = selected();
                await SettingsTransfer.Run("Installing local geometry runtime…", (progress, cancel) => Task.Run(() =>
                    installPackage != null ? installPackage(backend, progress, cancel)
                        : LocalGeometryRuntime.InstallAsync(AppPaths.Cache, PackageFor(backend), cancel, progress), cancel));
            };
            return (Columns("126,Auto,Auto", Caption(title), combo, install), () =>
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
                combo.IsEnabled = !SettingsTransfer.IsBusy && draft.UseSelectionGpu;
                install.IsVisible = !installed(backend) && LocalGeometryRuntime.SupportsBackend(PackageFor(backend));
                install.IsEnabled = !SettingsTransfer.IsBusy;
                refreshing = false;
            });
        }
    }
}
