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

        void Sync()
        {
            foreach (var (group, state, action) in controls)
            {
                var missing = group.MissingFiles(installed).Sum(file => file.Bytes);
                state.Text = checking ? Locale.T("Checking installed models…") :
                    missing == 0 ? Locale.T("Installed") : $"{missing / 1_000_000d:F0} MB";
                action.IsVisible = checking || missing > 0 || action == active;
                action.IsEnabled = !checking && (current == null || action == active);
                action.Content = Locale.T(action == active ? "Cancel" : "Download");
            }
            import.IsEnabled = !checking && current == null;
        }

        async Task Scan()
        {
            var files = await Task.Run(() => BuiltInModels.Files.Where(file => file.Verify()).ToArray(), token);
            installed.Clear();
            installed.UnionWith(files);
        }

        async Task Work(Button? button, Func<CancellationToken, Task> run)
        {
            if (current != null) { if (button == active) current.Cancel(); return; }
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
            }
            catch (OperationCanceledException)
            {
                if (!token.IsCancellationRequested)
                {
                    await Scan();
                    status.Text = Locale.T(cancel.IsCancellationRequested ? "Model operation canceled." : "Model download timed out.");
                }
            }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException)
            {
                if (!token.IsCancellationRequested)
                {
                    await Scan();
                    status.Text = Locale.T("Could not install the local model.") + " " + error.Message;
                }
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
            button.Click += async (_, _) => await Work(button, async cancel =>
            {
                var files = group.MissingFiles(installed).ToArray();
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
            });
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
                [path, Path.Combine(path, "models"), Path.Combine(path, "current", "models")], [], cancel), cancel));
        };

        static string ModelName(MoGeVersion version) => version == MoGeVersion.MoGe3 ? "MoGe-3 ViT-L FP16" : "MoGe-2 ViT-S";
        var modelChoice = Ui.Combo(Enum.GetValues<MoGeVersion>(), settings.DepthModel, ModelName, selected =>
        {
            settings.DepthModel = selected;
            settings.Save();
        });
        modelChoice.Name = "SceneDepthModel";
        var detected = PanoramaSetup.Runtime(settings);
        var python = new TextBox { Text = settings.PanoramaPythonPath, Watermark = detected.Python, Name = "PanoramaPythonPath" };
        var comfy = new TextBox { Text = settings.PanoramaComfyRoot, Watermark = detected.ComfyRoot, Name = "PanoramaComfyRoot" };
        var saveRuntime = Ui.TextButton("Apply", () =>
        {
            settings.PanoramaPythonPath = string.IsNullOrWhiteSpace(python.Text) ? null : python.Text.Trim();
            settings.PanoramaComfyRoot = string.IsNullOrWhiteSpace(comfy.Text) ? null : comfy.Text.Trim();
            settings.Save();
            status.Text = Locale.T(PanoramaSetup.Runtime(settings).IsAvailable
                ? "ComfyUI runtime found." : "Choose the local ComfyUI folder and its Python executable.");
        });
        var runtimeDetails = Ui.Column(6, Caption("Used by MoGe-3 and the Panorama Stickers camera."),
            Field("ComfyUI folder", comfy), Field("ComfyUI Python executable", python), saveRuntime);
        var panel = Ui.Column(9, Field("Scene depth model", modelChoice),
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
