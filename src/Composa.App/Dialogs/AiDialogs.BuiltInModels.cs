using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Composa.IO;
using Composa.App.AI;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    internal static Control MoGeWeightTerms(Window owner, MoGeVersion version)
    {
        var modelCard = version == MoGeVersion.MoGe2 ? "moge-2-vits-normal" : "moge-3-vitl";
        var microsoft = new Uri($"https://huggingface.co/microsoft/{modelCard}#license-and-usage");
        var waymo = new Uri("https://waymo.com/open/terms/#license-agreement");
        var details = SetupLink("MoGe weight license", async () => await owner.Launcher.LaunchUriAsync(microsoft));
        var dataset = SetupLink("Waymo terms", async () => await owner.Launcher.LaunchUriAsync(waymo));
        ToolTip.SetTip(details, microsoft.AbsoluteUri);
        ToolTip.SetTip(dataset, waymo.AbsoluteUri);
        var terms = Ui.Column(4, Caption("MoGe weights are for non-commercial use. CC BY-NC-SA 4.0 and Waymo terms apply."),
            Ui.Row(12, details, dataset));
        terms.Name = "MoGeWeightTerms";
        return terms;
    }

    private static Control BuiltInModelDownloads(Window owner, Settings settings, CancellationToken token)
    {
        var rows = Ui.Column(12);
        var inventory = Ui.Column(0);
        var selection = Ui.Column(14, Heading(Locale.T("Selection and background removal"), 15));
        string L(string ru, string en) => Locale.Language == "ru" ? ru : en;
        var refreshRows = new List<Action>();
        var actions = new Dictionary<BuiltInModels.Group, Control>();
        var status = Caption("");
        status.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var controls = new List<(BuiltInModels.Group Group, TextBlock State, Button Action)>();
        var installed = new HashSet<OnnxModel>();
        var checking = true;
        var cpuRuntime = Ui.TextButton("Install CPU runtime", () => { });
        cpuRuntime.Name = "InstallGeometryCpu";
        var gpuRuntime = Ui.TextButton("Install GPU runtime", () => { });
        gpuRuntime.Name = "InstallGeometryNvidia";
        var runtimeState = Caption("");
        runtimeState.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        GeometryBackend RuntimeBackend(MoGeVersion version)
        {
            var backend = PanoramaSetup.DepthBackend(settings, version);
            return backend == GeometryBackend.Vulkan ? GeometryBackend.Cpu : backend;
        }
        GeometryBackend UninstalledGpu() => LocalGeometryRuntime.NativeBackends.FirstOrDefault(backend =>
            LocalGeometryRuntime.SupportsBackend(backend) && LocalGeometryRuntime.FindInstalled(AiStorage.Root, backend) == null);
        GeometryBackend MarigoldBackend() => PanoramaSetup.LightBackend(settings);
        var import = Ui.TextButton("Use installed models…", () => { });
        import.Name = "ImportBuiltInModels";

        static MoGeVersion? DepthVersion(BuiltInModels.Group group) =>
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
            var local = PanoramaSetup.Runtime(settings);
            var optional = UninstalledGpu();
            foreach (var (group, state, action) in controls)
            {
                var missing = group.MissingFiles(installed).Sum(file => file.Bytes);
                var version = DepthVersion(group);
                var light = LightVersion(group);
                var marigold = light is SceneLightNormalModel.MarigoldInt8 or SceneLightNormalModel.MarigoldW4A16;
                var selected = version == settings.DepthModel || light == settings.SceneLightModel;
                var runtimeMissing = (NeedsRuntime(version) && !PanoramaSetup.Runtime(settings, version).IsAvailable)
                    || (marigold && !MarigoldNormals.IsInstalled(AiStorage.Root, settings.UseSelectionGpu, MarigoldBackend(), PanoramaSetup.LightPython(settings)));
                state.Text = checking ? Locale.T("Checking installed models…") :
                    missing == 0 ? Locale.T(runtimeMissing ? "Model downloaded" : "Installed") :
                    Locale.Message($"{missing / 1_000_000d:F0} MB");
                action.IsVisible = !checking && (missing > 0 || runtimeMissing ||
                    (version.HasValue || light.HasValue) && (!selected || marigold && !settings.AcceptedMarigoldTerms));
                action.IsEnabled = !checking && !SettingsTransfer.IsBusy &&
                    (!NeedsRuntime(version) && !marigold || LocalGeometryRuntime.IsSupported);
                action.Content = Locale.T(missing == 0 && !runtimeMissing ? "Use model" : "Install");
            }
            runtimeState.Text = local.IsAvailable
                ? string.Format(Locale.T("Local inference uses {0}."), LocalGeometryRuntime.DeviceName(local.ComputeDevice))
                : Locale.T("Install once to use MoGe-3 and the Panorama camera locally.");
            cpuRuntime.IsVisible = LocalGeometryRuntime.IsSupported &&
                LocalGeometryRuntime.FindInstalled(AiStorage.Root, GeometryBackend.Cpu) == null;
            gpuRuntime.IsVisible = optional != GeometryBackend.Cpu;
            cpuRuntime.IsEnabled = gpuRuntime.IsEnabled = !SettingsTransfer.IsBusy;
            import.IsEnabled = !checking && !SettingsTransfer.IsBusy;
            foreach (var refresh in refreshRows) refresh();

        }

        Task<HashSet<OnnxModel>> Scan()
        {
            var runtime = PanoramaSetup.Runtime(settings);
            return Task.Run(() =>
            {
                var verified = BuiltInModels.Files.Where(file => file.Verify()).ToHashSet();
                if (!verified.Contains(MoGeDepth.MoGe3LocalModel) && PanoramaExperiment.HasVerifiedWeights(runtime))
                    verified.Add(MoGeDepth.MoGe3LocalModel);
                return verified;
            }, token);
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
                if (marigold && !SettingsTransfer.IsBusy && !settings.AcceptedMarigoldTerms)
                {
                    if (!await Prompts.Confirm(owner, "Marigold model license",
                        "Marigold weights are subject to the CreativeML Open RAIL++-M License. By continuing, you agree to its terms and use restrictions (Section 5 and Attachment A). The complete license is linked beside the model selector.",
                        "Agree and continue") || token.IsCancellationRequested) return;
                    settings.AcceptedMarigoldTerms = true;
                    settings.Save();
                }
                var files = group.MissingFiles(installed).ToArray();
                var installRuntime = NeedsRuntime(version) && !PanoramaSetup.Runtime(settings, version).IsAvailable;
                var runtimeBackend = version is { } depthVersion ? RuntimeBackend(depthVersion) : GeometryBackend.Cpu;
                var lightBackend = MarigoldBackend();
                var preferGpu = settings.UseSelectionGpu;
                var installMarigold = marigold && !MarigoldNormals.IsInstalled(AiStorage.Root, preferGpu, lightBackend, PanoramaSetup.LightPython(settings));
                if ((files.Length > 0 || installRuntime || installMarigold) && !await SettingsTransfer.Run("Downloading model…", (observer, cancel) =>
                    Task.Run(async () =>
                    {
                        var sum = files.Sum(file => file.Bytes);
                        long completed = 0;
                        foreach (var model in files)
                        {
                            var stage = "Downloading model… · " + model.Name;
                            observer.Report(new(stage, completed, sum));
                            await LocalModelStore.DownloadAsync(model, TransferProgress.CountBytes(observer, stage, sum, completed), cancel);
                            File.Delete(BuiltInModels.RemovalMarker(model));
                            completed += model.Bytes;
                        }
                        if (installRuntime && await LocalPython.ResolveAsync(settings, runtimeBackend, cancel) == null)
                            await LocalGeometryRuntime.InstallAsync(AiStorage.Root, runtimeBackend, cancel, observer);
                        if (installMarigold && await LocalPython.ResolveAsync(settings, lightBackend, cancel, marigold: true) == null)
                            await MarigoldNormals.InstallAsync(AiStorage.Root, preferGpu, cancel, lightBackend, observer);
                    }, cancel))) return;
                if (version is { } selected && !token.IsCancellationRequested)
                    settings.DepthModel = selected;
                if (light is { } selectedLight && !token.IsCancellationRequested)
                    settings.SceneLightModel = selectedLight;
                if (!token.IsCancellationRequested && (version.HasValue || light.HasValue)) settings.Save();
                Sync();
            };
            controls.Add((group, state, button));
            var remove = Ui.IconButton(Icons.Trash, "Delete model", () => { });
            OnnxModel[] Removable()
            {
                if (AiSetupWizard.IsBaseSelection(group.Name)) return [];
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
                if (files.Length == 0 || SettingsTransfer.IsBusy) return;
                var message = string.Format(Locale.T("{0} occupies {1:N0} MB on disk."), group.Name, files.Sum(file => file.Bytes) / 1e6);
                if (!await Prompts.Confirm(TopLevel.GetTopLevel(remove) as Window ?? owner, "Delete model?", message, "Delete") || token.IsCancellationRequested) return;
                await SettingsTransfer.Run("Deleting model…", (_, cancel) => Task.Run(() =>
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
                remove.IsEnabled = !SettingsTransfer.IsBusy;
                state.IsVisible = checking ? !AiSetupWizard.IsBaseSelection(group.Name) : !group.MissingFiles(installed).Any();
            });
            actions.Add(group, Ui.Row(8, state, button));
            var locked = AiSetupWizard.IsBaseSelection(group.Name);
            var modelName = Caption(group.Name);
            Control label = locked ? Ui.Column(4, modelName, LocalWeightTerms(group)) : modelName;
            var entry = InsetRow(Columns("*,Auto,Auto", label,
                Caption(string.Format(Locale.T("{0:N0} MB"), group.Files.Sum(f => f.Bytes) / 1e6)),
                locked ? new Border() : remove), vertical: 10);
            inventory.Children.Add(entry);
            refreshRows.Add(() => entry.IsVisible = !checking && !group.MissingFiles(installed).Any());
        }

        Control LocalWeightTerms(BuiltInModels.Group group)
        {
            var file = group.Files[0];
            if (DepthVersion(group) is { } depth) return MoGeWeightTerms(owner, depth);
            if (file == LocalSelectionModels.Openings)
                return AiSetupWizard.LicenseLink(Locale.T("MIT + DINOv3 · conditions apply"), file.Source + "#license", owner, status);
            var text = file.Licence switch
            {
                "CreativeML Open RAIL++-M" => Locale.T("Commercial use subject to conditions"),
                "Apache-2.0" or "BSD-2-Clause" or "MIT" or "WTFPL" => Locale.T("Commercial use allowed"),
                _ => Locale.T("Commercial use depends on the model terms")
            };
            return AiSetupWizard.LicenseLink(text + " · " + file.Licence, file.Source, owner, status);
        }

        string Operation(BuiltInModels.Group group) => group.Name switch
        {
            _ when DepthVersion(group).HasValue => "Scene geometry",
            _ when LightVersion(group).HasValue => "Scene lighting",
            "Depth Anything V2 Small" => "Fog and depth blur",
            _ when AiSetupWizard.IsBaseSelection(group.Name) => group.Usage,
            "MODNet" => "Person selection",
            "U²-Net lite" => "Subject selection",
            _ => "Upscale"
        };
        string Label(BuiltInModels.Group group)
        {
            var profile = DepthVersion(group) switch
            {
                MoGeVersion.MoGe2 => "Compact model",
                MoGeVersion.MoGe3 => "High precision", _ when LightVersion(group) == SceneLightNormalModel.MarigoldW4A16 => "Smaller download", _ => ""
            };
            return group.Name + (profile.Length == 0 ? "" : " · " + Locale.T(profile))
                + " · " + string.Format(Locale.T("{0:N0} MB"), group.Files.Sum(file => file.Bytes) / 1e6);
        }
        var selectionScan = Caption("Checking installed models…");
        selection.Children.Add(selectionScan);
        refreshRows.Add(() => selectionScan.IsVisible = checking);
        foreach (var group in BuiltInModels.Groups.Where(g => AiSetupWizard.IsBaseSelection(g.Name)))
        {
            var label = Ui.Column(3, Caption(Label(group)), Caption(Locale.T(group.Usage)), LocalWeightTerms(group));
            selection.Children.Add(Columns("*,Auto", label, actions[group]));
        }

        foreach (var section in BuiltInModels.Groups.Where(g => !AiSetupWizard.IsBaseSelection(g.Name))
            .GroupBy(Operation).OrderBy(g => g.Key switch { "Upscale" => 0, "Fog and depth blur" => 1, "Scene lighting" => 2, _ => 3 }))
        {
            var variants = section.ToArray();
            BuiltInModels.Group Selected() => variants.FirstOrDefault(group => DepthVersion(group) == settings.DepthModel ||
                LightVersion(group) == settings.SceneLightModel) ?? variants[0];
            var chosen = Selected();
            var picker = new ComboBox { ItemsSource = variants.Select(Label).ToArray(), SelectedIndex = Array.IndexOf(variants, chosen),
                HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = variants.Length > 1 };
            var actionHost = new ContentControl { Content = actions[chosen] };
            var title = section.Key switch
            {
                "Scene geometry" => L("Смарт-мокап и изменение ракурса", "Smart Mockup and viewpoint"),
                "Scene lighting" => L("Изменение освещения", "Change lighting"),
                "Fog and depth blur" => L("Туман и размытие", "Fog and depth blur"),
                _ => Locale.T(section.Key)
            };
            picker.Name = "LocalModel-" + variants[0].Files[0].Id;
            var terms = new ContentControl { Content = LocalWeightTerms(chosen) };
            var content = Ui.Column(8, Heading(title, 15));
            if (variants.Length > 1)
            {
                SetupInput(picker);
                picker.MaxWidth = 490;
                picker.HorizontalAlignment = HorizontalAlignment.Left;
                content.Children.Add(picker);
            }
            else content.Children.Add(Caption(Label(chosen)));
            content.Children.Add(terms);
            actionHost.VerticalAlignment = VerticalAlignment.Center;
            rows.Children.Add(SettingsGroup(Columns("*,Auto", content, actionHost), 18));
            refreshRows.Add(() => picker.IsEnabled = variants.Length > 1 && !SettingsTransfer.IsBusy && !checking);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex < 0) return;
                chosen = variants[picker.SelectedIndex];
                actionHost.Content = actions[chosen];
                terms.Content = LocalWeightTerms(chosen);
                if (!chosen.MissingFiles(installed).Any() && controls.First(entry => entry.Group == chosen).Action is { } use &&
                    Equals(use.Content, Locale.T("Use model")))
                    use.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            };
        }

        import.Click += async (_, _) =>
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Locale.T("Choose a folder with models") });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path || token.IsCancellationRequested) return;
            await SettingsTransfer.Run("Importing installed models…", (observer, cancel) => Task.Run(() => LocalModelStore.ImportAsync(BuiltInModels.Files,
                [path, Path.Combine(path, "models"), Path.Combine(path, "current", "models"),
                    Path.Combine(path, "geometry_estimation"), Path.Combine(path, "models", "geometry_estimation")], [], cancel, observer), cancel));
        };

        cpuRuntime.Click += async (_, _) => await SettingsTransfer.Run("Installing local geometry runtime…", (observer, cancel) =>
            Task.Run(() => LocalGeometryRuntime.InstallAsync(AiStorage.Root, false, cancel, observer), cancel));
        gpuRuntime.Click += async (_, _) => await SettingsTransfer.Run("Installing local geometry runtime…", (observer, cancel) =>
            Task.Run(() => LocalGeometryRuntime.InstallAsync(AiStorage.Root, UninstalledGpu(), cancel, observer), cancel));
        var inventoryCard = Card(inventory, 0);
        var installedTitle = Heading(L("Установленные модели", "Installed models"), 16);
        refreshRows.Add(() => inventoryCard.IsVisible = installedTitle.IsVisible = inventory.Children.Any(item => item.IsVisible));
        var runtimeButton = Ui.TextButton("Install local selection runtime…", () => { });
        runtimeButton.Name = "InstallSelectionRuntime";
        runtimeButton.Click += async (_, _) =>
        {
            await SettingsTransfer.Run("Installing local selection runtime…", (_, cancel) => LocalSelectionRuntime.InstallAsync(cancel));
            Sync();
        };
        selection.Children.Add(Ui.Column(6, Caption("MagicTouch and BiRefNet V1 require Python 3.12."),
            runtimeButton));
        var selectionCard = SettingsGroup(selection, 18);
        selectionCard.Name = "LocalSelectionModels";
        rows.Children.Insert(0, selectionCard);
        refreshRows.Add(() => runtimeButton.IsEnabled = !SettingsTransfer.IsBusy);
        var panel = Ui.Column(14, rows, SettingsTransfer.View(token), status, installedTitle, inventoryCard,
            Disclosure(L("Импорт и движки моделей", "Import and model runtimes"),
                Ui.Column(10, import, runtimeState, Columns("Auto,Auto", cpuRuntime, gpuRuntime)), out _));
        var scanRevision = 0;
        async Task RefreshInstalled()
        {
            var revision = ++scanRevision;
            checking = true;
            Sync();
            try
            {
                await BuiltInModels.Migration.WaitAsync(token);
                var files = await Scan();
                if (revision != scanRevision || token.IsCancellationRequested) return;
                installed.Clear();
                installed.UnionWith(files);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (revision == scanRevision && !token.IsCancellationRequested)
                {
                    checking = false;
                    Sync();
                }
            }
        }
        var started = false;
        panel.AttachedToVisualTree += async (_, _) =>
        {
            if (started) return;
            started = true;
            await RefreshInstalled();
        };
        var wasBusy = SettingsTransfer.IsBusy;
        async void UpdateTransfer()
        {
            var finished = wasBusy && !SettingsTransfer.IsBusy;
            var changed = wasBusy != SettingsTransfer.IsBusy;
            wasBusy = SettingsTransfer.IsBusy;
            if (finished && started) await RefreshInstalled();
            else if (changed) Sync();
        }
        SettingsTransfer.Changed += UpdateTransfer;
        token.Register(() => SettingsTransfer.Changed -= UpdateTransfer);
        Sync();
        return panel;
    }
}
