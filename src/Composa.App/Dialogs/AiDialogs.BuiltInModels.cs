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
        var import = Ui.TextButton("Use installed models…", () => { });
        import.Name = "ImportBuiltInModels";

        var depthStatus = Caption("");
        depthStatus.Name = "DepthModelAvailability";
        depthStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var analyzer = new MoGeDepth(Path.Combine(AppPaths.Cache, "scene-depth"), () => settings.DepthModel, () => PanoramaSetup.Runtime(settings));
        var versions = Enum.GetValues<MoGeVersion>();
        var modelChoice = Ui.Combo(versions, settings.DepthModel,
            version => version == MoGeVersion.MoGe3 ? "MoGe-3 ViT-L FP16" : "MoGe-2 ViT-S", _ => { }, width: 180);
        modelChoice.Name = "SceneDepthModel";
        modelChoice.SelectionChanged += (_, _) =>
        {
            if (modelChoice.SelectedIndex < 0) return;
            settings.DepthModel = versions[modelChoice.SelectedIndex];
            settings.Save();
            Sync();
        };

        static MoGeVersion? DepthVersion(BuiltInModels.Group group) =>
            group.Files[0] == MoGeDepth.MoGe3LocalModel ? MoGeVersion.MoGe3 :
                group.Files[0] == MoGeDepth.LocalModel ? MoGeVersion.MoGe2 : null;

        void Sync()
        {
            foreach (var (group, state, action) in controls)
            {
                var missing = group.MissingFiles(installed).Sum(file => file.Bytes);
                var version = DepthVersion(group);
                var selected = version == settings.DepthModel;
                state.Text = checking ? Locale.T("Checking installed models…") :
                    missing == 0 ? Locale.T(selected ? "Selected · Installed" : "Installed") :
                    $"{missing / 1_000_000d:F0} MB";
                action.IsVisible = checking || missing > 0 || action == active || version.HasValue && !selected;
                action.IsEnabled = !checking && (current == null || action == active);
                action.Content = Locale.T(action == active ? "Cancel" :
                    !version.HasValue ? "Download" : missing == 0 ? "Use model" : "Download and use");
            }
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
            progress.IsIndeterminate = button == null;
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
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException)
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
                if (files.Length > 0 && !await Work(button, async cancel =>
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

        var detected = PanoramaSetup.Runtime(settings);
        var python = new TextBox { Text = settings.PanoramaPythonPath, Watermark = detected.Python, Name = "PanoramaPythonPath" };
        var comfy = new TextBox { Text = settings.PanoramaComfyRoot, Watermark = detected.ComfyRoot, Name = "PanoramaComfyRoot" };
        var saveRuntime = Ui.TextButton("Apply", () => { });
        saveRuntime.Click += async (_, _) =>
        {
            settings.PanoramaPythonPath = string.IsNullOrWhiteSpace(python.Text) ? null : python.Text.Trim();
            settings.PanoramaComfyRoot = string.IsNullOrWhiteSpace(comfy.Text) ? null : comfy.Text.Trim();
            settings.Save();
            try { await Scan(); }
            catch (OperationCanceledException) { return; }
            var runtime = PanoramaSetup.Runtime(settings);
            status.Text = Locale.T(runtime.SupportsMoGe3 ? "ComfyUI runtime found."
                : runtime.IsAvailable ? "This ComfyUI installation cannot load MoGe-3. Update ComfyUI or select a newer installation."
                : "Choose the local ComfyUI folder and its Python executable.");
            Sync();
        };
        var runtimeDetails = Ui.Column(6, Caption("Used by MoGe-3 and the Panorama Stickers camera."),
            Field("ComfyUI folder", comfy), Field("ComfyUI Python executable", python), saveRuntime);
        var panel = Ui.Column(9, Field("Scene depth model", modelChoice), depthStatus,
            Disclosure("ComfyUI runtime", runtimeDetails, out _), details, rows, import, progress, status);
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
