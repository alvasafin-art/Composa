using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private static Control BuiltInModelDownloads(Window owner, Settings settings, CancellationToken token, ContentControl objectRoute)
    {
        var rows = Ui.Column(1);
        var refreshRows = new List<Action>();
        var actions = new Dictionary<BuiltInModels.Group, Control>();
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
        var lightStatus = Caption("");
        lightStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var marigoldLicence = Ui.TextButton("Marigold model license…", () =>
        {
            try
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    SceneLightModels.Release) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                status.Text = SceneLightModels.Release;
            }
        });

        static MoGeVersion? DepthVersion(BuiltInModels.Group group) =>
            group.Files[0] == MoGeDepth.MoGe3WideLocalModel ? MoGeVersion.MoGe3Int8Wide :
                group.Files[0] == MoGeDepth.MoGe3LocalModel ? MoGeVersion.MoGe3 :
                group.Files[0] == MoGeDepth.LocalModel ? MoGeVersion.MoGe2 : null;

        static SceneLightNormalModel? LightVersion(BuiltInModels.Group group) =>
            group.Files[0] == SceneLightModels.Metric ? SceneLightNormalModel.Metric3D :
            group.Files[0] == SceneLightModels.W4A16 ? SceneLightNormalModel.MarigoldW4A16 :
            group.Files[0] == SceneLightModels.Int8 ? SceneLightNormalModel.MarigoldInt8 : null;

        static bool NeedsRuntime(MoGeVersion? version) =>
            version is { } choice && MoGeDepth.RequiresGeometryRuntime(choice);

        void Sync()
        {
            var local = LocalGeometryRuntime.Find(AppPaths.Cache, PreferGpu());
            foreach (var (group, state, action) in controls)
            {
                var missing = group.MissingFiles(installed).Sum(file => file.Bytes);
                var version = DepthVersion(group);
                var light = LightVersion(group);
                var marigold = light is SceneLightNormalModel.MarigoldInt8 or SceneLightNormalModel.MarigoldW4A16;
                var selected = version == settings.DepthModel || light == settings.SceneLightModel;
                var runtimeMissing = (NeedsRuntime(version) && LocalGeometryRuntime.Find(AppPaths.Cache, PreferGpu()).Python == null)
                    || (marigold && !MarigoldNormals.IsInstalled(AppPaths.Cache, PreferGpu()));
                state.Text = checking ? Locale.T("Checking installed models…") :
                    missing == 0 ? Locale.T(runtimeMissing ? "Model downloaded" : "Installed") :
                    $"{missing / 1_000_000d:F0} MB";
                action.IsVisible = checking || missing > 0 || runtimeMissing || action == active ||
                    (version.HasValue || light.HasValue) && (!selected || marigold && !settings.AcceptedMarigoldTerms);
                action.IsEnabled = !checking && (current == null || action == active) &&
                    (!NeedsRuntime(version) && !marigold || LocalGeometryRuntime.IsSupported);
                action.Content = Locale.T(action == active ? "Cancel" :
                    missing == 0 && !runtimeMissing ? "Use model" : "Install");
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
            foreach (var refresh in refreshRows) refresh();
            depthStatus.Text = Locale.T(PanoramaSetup.DepthProblem(settings.DepthModel, analyzer.Availability) ?? "");
            depthStatus.IsVisible = depthStatus.Text.Length > 0 && analyzer.Availability != MoGeAvailability.WeightsMissing;
            lightStatus.Text = Locale.T(settings.SceneLightModel != SceneLightNormalModel.Metric3D && !settings.AcceptedMarigoldTerms
                ? "Review the Marigold license and choose Download and use."
                : SceneLightAnalysis.Problem(settings.SceneLightModel, AppPaths.Cache, PreferGpu()) ?? "");
            lightStatus.IsVisible = lightStatus.Text.Length > 0 && SceneLightModels.Files(settings.SceneLightModel).All(installed.Contains);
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
                var light = LightVersion(group);
                var marigold = light is SceneLightNormalModel.MarigoldInt8 or SceneLightNormalModel.MarigoldW4A16;
                if (marigold && current == null && !settings.AcceptedMarigoldTerms)
                {
                    if (!await Prompts.Confirm(owner, "Marigold model license",
                        "Marigold weights are subject to the CreativeML Open RAIL++-M License. By continuing, you agree to its terms and use restrictions (Section 5 and Attachment A). The complete license is linked beside the model selector.",
                        "Agree and continue") || token.IsCancellationRequested) return;
                    settings.AcceptedMarigoldTerms = true;
                    settings.Save();
                }
                var files = group.MissingFiles(installed).ToArray();
                var installRuntime = NeedsRuntime(version) &&
                    LocalGeometryRuntime.Find(AppPaths.Cache, PreferGpu()).Python == null;
                var installMarigold = marigold && !MarigoldNormals.IsInstalled(AppPaths.Cache, PreferGpu());
                if ((files.Length > 0 || installRuntime || installMarigold) && !await Work(button, async cancel =>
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
                        File.Delete(BuiltInModels.RemovalMarker(model));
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
                    if (installMarigold)
                    {
                        status.Text = Locale.T("Installing the Marigold runtime…");
                        progress.IsIndeterminate = true;
                        await Task.Run(() => MarigoldNormals.InstallAsync(AppPaths.Cache, PreferGpu(), cancel), cancel);
                    }
                })) return;
                if (version is { } selected && !token.IsCancellationRequested)
                    settings.DepthModel = selected;
                if (light is { } selectedLight && !token.IsCancellationRequested)
                    settings.SceneLightModel = selectedLight;
                if (version.HasValue || light.HasValue) settings.Save();
                Sync();
            };
            controls.Add((group, state, button));
            var remove = Ui.IconButton(Icons.Trash, "Delete model", () => { });
            OnnxModel[] Removable()
            {
                if (OnnxModels.UserDirectory == null || OnnxModels.Directory != OnnxModels.UserDirectory) return [];
                var retained = BuiltInModels.Groups.Where(other => other != group && !other.MissingFiles(installed).Any())
                    .SelectMany(other => other.Files).Select(file => file.File).ToHashSet();
                var files = group.Compatible is { } legacy ? group.Files.Append(legacy) : group.Files;
                return files.Where(file => installed.Contains(file) && !retained.Contains(file.File) &&
                    string.Equals(file.Path, Path.Combine(OnnxModels.Directory, file.File), StringComparison.Ordinal) && File.Exists(file.Path)).ToArray();
            }
            remove.Click += async (_, _) =>
            {
                var files = Removable();
                if (files.Length == 0 || current != null) return;
                var message = string.Format(Locale.T("{0} occupies {1:N0} MB on disk."), group.Name, files.Sum(file => file.Bytes) / 1e6);
                if (!await Prompts.Confirm(TopLevel.GetTopLevel(remove) as Window ?? owner, "Delete model?", message, "Delete") || token.IsCancellationRequested) return;
                await Work(remove, cancel => Task.Run(() =>
                {
                    foreach (var file in files.Intersect(Removable()))
                    {
                        cancel.ThrowIfCancellationRequested();
                        File.WriteAllText(BuiltInModels.RemovalMarker(file), "");
                        File.Delete(file.Path);
                    }
                }, cancel));
            };
            refreshRows.Add(() =>
            {
                remove.IsVisible = !checking && Removable().Length > 0;
                remove.IsEnabled = current == null;
                state.IsVisible = checking || !group.MissingFiles(installed).Any();
            });
            actions.Add(group, Ui.Row(8, state, button, remove));
        }

        string Operation(BuiltInModels.Group group) => group.Name switch
        {
            _ when DepthVersion(group).HasValue => "Scene geometry",
            _ when LightVersion(group).HasValue => "Scene lighting",
            "Depth Anything V2 Small" => "Fog and depth blur",
            "EfficientSAM Ti" => "Depth mask edges",
            "EfficientSAM S" => "Object selection",
            "ViTMatte" => "Refine edges",
            "MODNet" => "Person selection",
            "U²-Net lite" => "Subject selection",
            _ => "Upscale"
        };
        string Label(BuiltInModels.Group group)
        {
            var profile = DepthVersion(group) switch
            {
                MoGeVersion.MoGe2 => "Compact model", MoGeVersion.MoGe3Int8Wide => "Smaller download",
                MoGeVersion.MoGe3 => "High precision", _ when LightVersion(group) == SceneLightNormalModel.MarigoldW4A16 => "Smaller download", _ => ""
            };
            return group.Name + (profile.Length == 0 ? "" : " · " + Locale.T(profile))
                + " · " + string.Format(Locale.T("{0:N0} MB"), group.Files.Sum(file => file.Bytes) / 1e6);
        }
        rows.Children.Add(InsetRow(Columns("1.15*,1.7*,19,13", Caption("Operation"), Caption("Model")), Palette.SettingsSidebar));
        foreach (var section in BuiltInModels.Groups.GroupBy(Operation))
        {
            var variants = section.ToArray();
            BuiltInModels.Group Selected() => variants.FirstOrDefault(group => DepthVersion(group) == settings.DepthModel ||
                LightVersion(group) == settings.SceneLightModel) ?? variants[0];
            var chosen = Selected();
            var picker = new ComboBox { ItemsSource = variants.Select(Label).ToArray(), SelectedIndex = Array.IndexOf(variants, chosen),
                HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = variants.Length > 1 };
            var actionHost = new ContentControl { Content = actions[chosen] };
            var fields = Ui.Column(8, Columns("*,Auto", picker, actionHost));
            if (section.Key == "Object selection") fields.Children.Add(objectRoute);
            if (section.Key == "Scene lighting") fields.Children.AddRange([lightStatus, marigoldLicence]);
            if (section.Key == "Scene geometry") fields.Children.Add(depthStatus);
            var detail = InsetRow(fields, Palette.PanelRaised);
            detail.IsVisible = false;
            Border? header = null;
            void RefreshRow()
            {
                var selected = Selected();
                var complete = !selected.MissingFiles(installed).Any();
                picker.IsEnabled = variants.Length > 1 && current == null && !checking;
                ((Button)header!.Child!).Content = Columns("1.15*,1.7*,19,13", Heading(section.Key, 12), Caption(selected.Name),
                    ConnectionLight(complete ? "Installed" : "Not installed", checking ? null : complete),
                    Chevron(detail.IsVisible ? Icons.ChevronDown : Icons.ChevronRight));
            }
            header = OperationRow(new Border(), () =>
            {
                detail.IsVisible = !detail.IsVisible;
                header!.Background = detail.IsVisible ? Palette.PanelRaised : null;
                RefreshRow();
            }, name: section.Key == "Object selection" ? "LocalObjectSelection" : "LocalModel-" + variants[0].Files[0].Id);
            rows.Children.Add(header);
            rows.Children.Add(detail);
            refreshRows.Add(RefreshRow);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex < 0) return;
                chosen = variants[picker.SelectedIndex];
                actionHost.Content = actions[chosen];
                if (!chosen.MissingFiles(installed).Any() && controls.First(entry => entry.Group == chosen).Action is { } use &&
                    Equals(use.Content, Locale.T("Use model")))
                    use.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            };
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
        var panel = Ui.Column(9, Card(rows, 0), import,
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
