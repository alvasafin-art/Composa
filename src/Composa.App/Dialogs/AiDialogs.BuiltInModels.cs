using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private static Control BuiltInModelDownloads(Window owner, Settings settings, CancellationToken token)
    {
        var rows = Ui.Column(8);
        var details = Caption("Download local models when you need them. Composa can reuse weights from older builds.");
        details.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var status = Caption("");
        status.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var progress = new ProgressBar { Height = 4, IsVisible = false, Maximum = 100 };
        var controls = new List<(BuiltInModels.Group Group, TextBlock State, Button Action)>();
        var installed = new HashSet<OnnxModel>();
        CancellationTokenSource? current = null;
        Button? active = null;
        var checking = true;
        var cpuRuntime = Ui.TextButton("Install CPU runtime", () => { });
        cpuRuntime.Name = "InstallGeometryCpu";
        var gpuRuntime = Ui.TextButton("Install GPU runtime", () => { });
        gpuRuntime.Name = "InstallGeometryNvidia";
        var runtimeState = Caption("");
        runtimeState.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        bool PreferGpu() => settings.UseSelectionGpu && LocalGeometryRuntime.SupportsGpu;
        var import = Ui.TextButton("Use installed models…", () => { });
        import.Name = "ImportBuiltInModels";

        var depthStatus = Caption("");
        depthStatus.Name = "DepthModelAvailability";
        depthStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var analyzer = new MoGeDepth(Path.Combine(AppPaths.Cache, "scene-depth"), () => settings.DepthModel, () => PanoramaSetup.Runtime(settings));
        MoGeVersion[] versions = [MoGeVersion.MoGe3Int8Wide, MoGeVersion.MoGe3, MoGeVersion.MoGe2];
        var modelChoice = Ui.Combo(versions, settings.DepthModel,
            version => version switch
            {
                MoGeVersion.MoGe3Int8Wide => MoGeDepth.MoGe3WideLocalModel.Name,
                MoGeVersion.MoGe3 => MoGeDepth.MoGe3LocalModel.Name,
                _ => "MoGe-2 ViT-S"
            }, _ => { }, width: 180);
        modelChoice.Name = "SceneDepthModel";
        modelChoice.SelectionChanged += (_, _) =>
        {
            if (modelChoice.SelectedIndex < 0) return;
            settings.DepthModel = versions[modelChoice.SelectedIndex];
            settings.Save();
            Sync();
        };

        static MoGeVersion? DepthVersion(BuiltInModels.Group group) =>
            group.Files[0] == MoGeDepth.MoGe3WideLocalModel ? MoGeVersion.MoGe3Int8Wide :
                group.Files[0] == MoGeDepth.MoGe3LocalModel ? MoGeVersion.MoGe3 :
                group.Files[0] == MoGeDepth.LocalModel ? MoGeVersion.MoGe2 : null;

        static bool NeedsRuntime(MoGeVersion? version) =>
            version is { } choice && MoGeDepth.RequiresGeometryRuntime(choice);

        void Sync()
        {
            var local = LocalGeometryRuntime.Find(AppPaths.Cache, PreferGpu());
            foreach (var (group, state, action) in controls)
            {
                var missing = group.MissingFiles(installed).Sum(file => file.Bytes);
                var version = DepthVersion(group);
                var selected = version == settings.DepthModel;
                var runtimeMissing = NeedsRuntime(version) && local.Python == null;
                state.Text = checking ? Locale.T("Checking installed models…") :
                    missing == 0 ? Locale.T(runtimeMissing ? "Model downloaded" : selected ? "Selected · Installed" : "Installed") :
                    $"{missing / 1_000_000d:F0} MB";
                action.IsVisible = checking || missing > 0 || runtimeMissing || action == active || version.HasValue && !selected;
                action.IsEnabled = !checking && (current == null || action == active) && (!NeedsRuntime(version) || LocalGeometryRuntime.IsSupported);
                action.Content = Locale.T(action == active ? "Cancel" :
                    !version.HasValue ? "Download" : missing == 0 && !runtimeMissing ? "Use model" : "Download and use");
            }
            runtimeState.Text = local.Gpu
                ? string.Format(Locale.T("Local inference uses {0}."), LocalGeometryRuntime.DeviceName(local.Device))
                : Locale.T(local.Python != null
                    ? PreferGpu() ? "Local geometry uses CPU until GPU components are installed." : "Local geometry uses CPU."
                    : "Install once to use MoGe-3 and the Panorama camera locally.");
            cpuRuntime.IsVisible = LocalGeometryRuntime.IsSupported && local.Python == null || active == cpuRuntime;
            gpuRuntime.IsVisible = LocalGeometryRuntime.SupportsGpu && !LocalGeometryRuntime.IsInstalled(AppPaths.Cache, true) || active == gpuRuntime;
            cpuRuntime.IsEnabled = current == null || active == cpuRuntime;
            gpuRuntime.IsEnabled = current == null || active == gpuRuntime;
            cpuRuntime.Content = Locale.T(active == cpuRuntime ? "Cancel" : "Install CPU runtime");
            gpuRuntime.Content = Locale.T(active == gpuRuntime ? "Cancel" : "Install GPU runtime");
            import.IsEnabled = !checking && current == null;
            modelChoice.IsEnabled = current == null;
            depthStatus.Text = Locale.T(PanoramaSetup.DepthProblem(settings.DepthModel, analyzer.Availability) ?? "");
            depthStatus.IsVisible = depthStatus.Text.Length > 0;
        }

        async Task Scan()
        {
            var runtime = PanoramaSetup.Runtime(settings);
            var files = await Task.Run(() =>
            {
                var verified = BuiltInModels.Files.Where(file => file.Verify()).ToHashSet();
                if (!verified.Contains(MoGeDepth.MoGe3LocalModel) && PanoramaExperiment.HasVerifiedWeights(runtime))
                    verified.Add(MoGeDepth.MoGe3LocalModel);
                return verified;
            }, token);
            installed.Clear();
            installed.UnionWith(files);
        }

        async Task<bool> Work(Button? button, Func<CancellationToken, Task> run)
        {
            if (current != null) { if (button == active) current.Cancel(); return false; }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            current = cancel;
            active = button;
            status.Text = Locale.T(button == null ? "Importing installed models…" : "Downloading model…");
            progress.Value = 0;
            progress.IsIndeterminate = button == null || button == cpuRuntime || button == gpuRuntime;
            progress.IsVisible = true;
            Sync();
            try
            {
                await run(cancel.Token);
                await Scan();
                status.Text = "";
                return true;
            }
            catch (OperationCanceledException)
            {
                if (!token.IsCancellationRequested)
                {
                    await Scan();
                    status.Text = Locale.T(cancel.IsCancellationRequested ? "Model operation canceled." : "Model download timed out.");
                }
                return false;
            }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                if (!token.IsCancellationRequested)
                {
                    await Scan();
                    status.Text = Locale.T("Could not install the local model.") + " " + error.Message;
                }
                return false;
            }
            finally
            {
                current = null;
                active = null;
                progress.IsVisible = false;
                Sync();
            }
        }

        foreach (var group in BuiltInModels.Groups)
        {
            var state = Caption("");
            var button = Ui.TextButton("Download", () => { });
            button.Name = "DownloadModel-" + group.Files[0].Id;
            Avalonia.Automation.AutomationProperties.SetName(button, $"{Locale.T("Download")} {group.Name}");
            button.Click += async (_, _) =>
            {
                var version = DepthVersion(group);
                var files = group.MissingFiles(installed).ToArray();
                var installRuntime = NeedsRuntime(version) &&
                    LocalGeometryRuntime.Find(AppPaths.Cache, PreferGpu()).Python == null;
                if ((files.Length > 0 || installRuntime) && !await Work(button, async cancel =>
                {
                    var sum = files.Sum(file => file.Bytes);
                    long completed = 0;
                    foreach (var model in files)
                    {
                        var previous = completed;
                        var observer = new Progress<long>(bytes =>
                        {
                            if (!cancel.IsCancellationRequested && active == button)
                                progress.Value = 100d * (previous + bytes) / sum;
                        });
                        await Task.Run(() => LocalModelStore.DownloadAsync(model, observer, cancel), cancel);
                        completed += model.Bytes;
                    }
                    if (installRuntime)
                    {
                        if (!cancel.IsCancellationRequested && active == button)
                        {
                            status.Text = Locale.T("Installing local geometry runtime…");
                            progress.IsIndeterminate = true;
                        }
                        await Task.Run(() => LocalGeometryRuntime.InstallAsync(AppPaths.Cache, PreferGpu(), cancel), cancel);
                    }
                })) return;
                if (version is { } selected && !token.IsCancellationRequested)
                    modelChoice.SelectedIndex = Array.IndexOf(versions, selected);
            };
            controls.Add((group, state, button));
            var usage = Caption(group.Usage);
            usage.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
            rows.Children.Add(Columns("*,Auto", Ui.Column(3, Heading(group.Name, 12), usage, state), button));
        }

        import.Click += async (_, _) =>
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Locale.T("Choose a folder with models") });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path || token.IsCancellationRequested) return;
            await Work(null, cancel => Task.Run(() => LocalModelStore.ImportAsync(BuiltInModels.Files,
                [path, Path.Combine(path, "models"), Path.Combine(path, "current", "models"),
                    Path.Combine(path, "geometry_estimation"), Path.Combine(path, "models", "geometry_estimation")], [], cancel), cancel));
        };

        cpuRuntime.Click += async (_, _) => await Work(cpuRuntime, cancel =>
            Task.Run(() => LocalGeometryRuntime.InstallAsync(AppPaths.Cache, false, cancel), cancel));
        gpuRuntime.Click += async (_, _) => await Work(gpuRuntime, cancel =>
            Task.Run(() => LocalGeometryRuntime.InstallAsync(AppPaths.Cache, true, cancel), cancel));
        var panel = Ui.Column(9, Field("Scene depth model", modelChoice), depthStatus, details, rows, import,
            runtimeState, Columns("Auto,Auto", cpuRuntime, gpuRuntime), progress, status);
        var started = false;
        panel.AttachedToVisualTree += async (_, _) =>
        {
            if (started) return;
            started = true;
            try { await BuiltInModels.Migration.WaitAsync(token); await Scan(); }
            catch (OperationCanceledException) { }
            finally { checking = false; Sync(); }
        };
        Sync();
        return panel;
    }
}
