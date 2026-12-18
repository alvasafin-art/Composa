using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Composa.App.AI;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private sealed class LocalComfyFields
    {
        private readonly TextBox installation = new() { Name = "LocalComfyInstallation" };
        private readonly TextBox library = new() { Name = "LocalComfyModels" };
        private readonly Dictionary<string, string> installations;
        private readonly Dictionary<string, string> libraries;
        private string? address;
        internal Control View { get; }
        internal bool StartWithComposa { get; set; }
        internal bool UsesManaged => address == ManagedComfy.Endpoint &&
            string.Equals(installation.Text?.Trim().Trim('"'), ManagedComfy.Folder, StringComparison.OrdinalIgnoreCase);
        internal event Action? Changed;

        internal LocalComfyFields(Window owner, Settings settings)
        {
            StartWithComposa = settings.StartManagedComfy;
            installations = new(settings.ComfyLocalInstallations);
            libraries = new(settings.ComfyLocalLibraries);
            installation.TextChanged += (_, _) => Changed?.Invoke();
            library.TextChanged += (_, _) => Changed?.Invoke();
            var locate = Ui.TextButton("Use detected ComfyUI Desktop", () =>
            {
                if (PanoramaSetup.DetectedDesktop?.ComfyRoot is { } root) installation.Text = root;
            });
            locate.IsVisible = PanoramaSetup.DetectedDesktop?.ComfyRoot != null;
            View = Ui.Column(8,
                SetupField("Local ComfyUI installation", SetupInput(installation), BrowseFolder(owner, installation)),
                locate, SetupField("ComfyUI model folder override", SetupInput(library), BrowseFolder(owner, library)));
        }

        internal void UseManaged()
        {
            installation.Text = ManagedComfy.Folder;
            library.Text = "";
        }

        internal void SelectEndpoint(string value)
        {
            if (address != null) Store(address);
            try { address = ComfyServerAddress.Parse(value).ToString(); }
            catch (FormatException) { address = null; }
            var path = address == null ? "" : installations.GetValueOrDefault(address);
            installation.Text = path == "." ? ManagedComfy.Folder : path;
            library.Text = address == null ? "" : libraries.GetValueOrDefault(address);
        }

        internal LocalComfyInstallation? Resolve(string endpoint)
        {
            var path = endpoint == address ? installation.Text : installations.GetValueOrDefault(endpoint);
            var folder = endpoint == address ? library.Text : libraries.GetValueOrDefault(endpoint);
            if (string.IsNullOrWhiteSpace(path)) return null;
            return LocalComfyInstallation.Resolve(path.Trim().Trim('"'), folder?.Trim().Trim('"')) ??
                throw new IOException("Choose a valid local ComfyUI installation and model folder.");
        }

        internal bool IsLocal(string endpoint) => !string.IsNullOrWhiteSpace(
            endpoint == address ? installation.Text : installations.GetValueOrDefault(endpoint));

        internal void Save(Settings settings)
        {
            if (address != null) Store(address);
            settings.StartManagedComfy = StartWithComposa;
            settings.ComfyLocalInstallations = installations;
            settings.ComfyLocalLibraries = libraries;
        }

        private void Store(string endpoint)
        {
            SaveField(installations, installation);
            SaveField(libraries, library);
            void SaveField(Dictionary<string, string> values, TextBox field)
            {
                var value = field.Text?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(value)) values.Remove(endpoint);
                else values[endpoint] = ReferenceEquals(field, installation) && Path.IsPathFullyQualified(value) &&
                    AiStorage.Same(value, ManagedComfy.Folder) ? "." : value;
            }
        }
    }

    private static Control ManagedComfyControls(TextBox url, LocalComfyFields fields, CancellationToken lifetime, IReleaseSource releases)
    {
        var packages = ManagedComfy.Packages;
        if (packages.Length == 0) return new Border { IsVisible = false };
        var selected = ManagedComfy.CpuOnly ? 3 : AiSetupWizard.RecommendedDevice;
        var logos = new Dictionary<string, Avalonia.Media.Imaging.Bitmap>();
        lifetime.Register(() => { foreach (var icon in logos.Values) icon.Dispose(); });
        var variant = AiSetupWizard.DevicePicker(selected, value => selected = value, false, vendor => AiSetupWizard.VendorLogo(vendor, logos));
        variant.MaxWidth = 440;
        variant.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        var install = Ui.TextButton("Install ComfyUI Portable", () => { });
        var run = Ui.TextButton("Start", () => { });
        var update = Ui.TextButton("Update", () => { });
        update.Name = "UpdateManagedComfy";
        var check = Ui.TextButton("Check for updates", () => { });
        check.Name = "CheckManagedComfy";
        var startup = Ui.Switch("Start with Composa", fields.StartWithComposa, value => fields.StartWithComposa = value);
        startup.Name = "StartManagedComfy";
        var status = Caption("");
        var hint = Caption("");
        var packageField = SetupField("ComfyUI Portable package", variant, install);
        var actions = Ui.Row(8, run, update, check);
        var heading = Heading("ComfyUI Portable", 17);
        heading.Name = "ManagedComfyVersion";
        var versionStatus = Caption("");
        versionStatus.Name = "ManagedComfyUpdateStatus";
        ReleaseVersion? current = null, latest = null;
        bool viewed = false, attempted = false, checking = false;
        bool HasUpdate() => latest is { } available && current is { } local && available.CompareTo(local) > 0;
        var cpu = Ui.Switch("Start on CPU", ManagedComfy.CpuOnly, _ => { });
        var title = Ui.Column(6, heading, versionStatus, hint);
        var header = Columns("*,Auto", title, actions);
        header.ColumnSpacing = 18;
        var controls = SettingsGroup(Ui.Column(20, header, startup, Disclosure("Advanced settings", cpu, out _)));
        async Task CheckVersion()
        {
            if (checking || lifetime.IsCancellationRequested || ManagedComfy.Installation is not { } installation) return;
            attempted = checking = true;
            current = ManagedComfy.InstalledVersion(installation.Root);
            latest = null;
            Refresh();
            latest = await ManagedComfy.LatestStableAsync(releases, lifetime);
            checking = false;
            if (!lifetime.IsCancellationRequested) Refresh();
        }
        controls.EffectiveViewportChanged += async (_, e) =>
        {
            if (viewed || !controls.IsEffectivelyVisible || !e.EffectiveViewport.Intersects(new Avalonia.Rect(controls.Bounds.Size))) return;
            viewed = true;
            if (UpdateCheck.DisabledByEnvironment && releases is GitHubReleaseSource)
            {
                if (ManagedComfy.Installation is { } installation) current = ManagedComfy.InstalledVersion(installation.Root);
                Refresh();
                return;
            }
            await CheckVersion();
        };
        check.Click += async (_, _) => await CheckVersion();
        void Refresh()
        {
            var installed = ManagedComfy.Installation != null;
            packageField.IsVisible = !installed;
            install.IsEnabled = !SettingsTransfer.IsBusy;
            controls.IsVisible = installed;
            var running = ManagedComfy.IsRunning;
            run.IsEnabled = installed && !SettingsTransfer.IsBusy;
            run.Content = Locale.T(running ? "Stop" : "Start");
            cpu.IsEnabled = !running;
            var available = HasUpdate();
            heading.Text = current == null ? "ComfyUI Portable" : $"ComfyUI Portable {current}";
            versionStatus.Text = checking ? Locale.T("Checking for updates…") :
                !attempted ? "" :
                latest == null ? Locale.T("Could not check for updates.") :
                current == null ? string.Format(Locale.T("Installed version unknown. Latest stable version: {0}."), latest) :
                available ? string.Format(Locale.T("Version {0} is available"), latest) :
                Locale.T("No updates available");
            versionStatus.IsVisible = attempted;
            versionStatus.Foreground = available ? Palette.SettingsSuccessText : Palette.Secondary;
            update.IsVisible = available;
            update.IsEnabled = installed && available && !running && !SettingsTransfer.IsBusy;
            check.IsVisible = !available;
            check.IsEnabled = !checking && !SettingsTransfer.IsBusy;
            startup.IsEnabled = fields.UsesManaged;
            hint.Text = running && available ? Locale.T("Stop local ComfyUI before updating.") :
                !fields.UsesManaged ? Locale.T("Select this installation to enable automatic startup.") : "";
            hint.IsVisible = hint.Text.Length > 0;
            status.IsVisible = !string.IsNullOrWhiteSpace(status.Text);
        }
        fields.Changed += Refresh;
        SettingsTransfer.Changed += Refresh;
        lifetime.Register(() => SettingsTransfer.Changed -= Refresh);
        update.Click += async (_, _) =>
        {
            if (!HasUpdate() || ManagedComfy.IsRunning || SettingsTransfer.IsBusy) return;
            status.Text = "";
            if (await SettingsTransfer.Run("Updating ComfyUI Portable…", (_, token) => ManagedComfy.UpdateAsync(token)))
                await CheckVersion();
        };
        void SelectManaged()
        {
            url.Text = ManagedComfy.Endpoint;
            fields.SelectEndpoint(ManagedComfy.Endpoint);
            fields.UseManaged();
        }
        install.Click += async (_, _) =>
        {
            if (AiSetupWizard.Package(selected) is not { } package) return;
            if (await SettingsTransfer.Run("Installing ComfyUI Portable…", (progress, token) => Task.Run(() =>
                ManagedComfy.InstallAsync(package, progress, token), token)) && !lifetime.IsCancellationRequested)
                { cpu.IsChecked = selected == 3; ManagedComfy.SetProcessor(selected == 3); SelectManaged(); }
            Refresh();
        };
        run.Click += async (_, _) =>
        {
            try
            {
                if (ManagedComfy.IsRunning) { ManagedComfy.Stop(); status.Text = ""; return; }
                if (SettingsTransfer.IsBusy) return;
                run.IsEnabled = false;
                using var client = new ComfyClient(ManagedComfy.Endpoint) { ConnectionTimeout = TimeSpan.FromSeconds(1) };
                try
                {
                    await client.MemoryInfoAsync(lifetime);
                    status.Text = Locale.T("A ComfyUI server already uses the local port.");
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !lifetime.IsCancellationRequested) { }
                if (lifetime.IsCancellationRequested || SettingsTransfer.IsBusy) return;
                ManagedComfy.Start(cpu.IsChecked == true);
                SelectManaged();
                status.Text = Locale.T("ComfyUI is starting. Test the connection when it is ready.");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
            { status.Text = Locale.Message(error.Message); }
            finally { Refresh(); }
        };
        Refresh();
        return Ui.Column(8, packageField, controls, status, SettingsTransfer.View(lifetime));
    }

    private static Button BrowseFolder(Window owner, TextBox field)
    {
        var button = Ui.TextButton("Browse…", () => { });
        button.Click += async (_, _) =>
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = Locale.T("Choose a folder") });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) field.Text = path;
        };
        return button;
    }

    private static Control AiStorageSettings(Window owner, Settings settings, Func<LocalComfyInstallation?> comfy,
        CancellationToken lifetime, out Action save)
    {
        var root = new TextBox { Text = AiStorage.Default, Name = "AiStorageDestination" };
        var python = new TextBox { Text = settings.PanoramaPythonPath, Name = "PreferredAiPython" };
        var status = Caption("");
        status.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        if (!AiStorage.Same(AiStorage.Root, AiStorage.Legacy)) root.Text = AiStorage.Root;
        var copy = Ui.TextButton(AiStorage.HasFiles(AiStorage.Root) ? "Copy AI files to this folder" : "Use this AI folder", () => { });
        copy.Name = "MoveAiFolder";
        var cleanup = Ui.TextButton("Remove verified old copies", () => { });
        cleanup.Name = "RemoveOldAiCopies";
        cleanup.IsVisible = !AiStorage.Same(AiStorage.Root, AiStorage.Legacy) && AiStorage.HasFiles(AiStorage.Legacy);
        var test = Ui.TextButton("Check Python", () => { });
        var choice = settings.AiStorageDirectory;
        copy.Click += async (_, _) =>
        {
            var destination = root.Text?.Trim().Trim('"');
            if (destination == null || !Path.IsPathFullyQualified(destination))
            {
                status.Text = Locale.T("Choose an absolute path for the AI folder.");
                return;
            }
            if (ManagedComfy.IsRunning)
            {
                status.Text = Locale.T("Stop the local ComfyUI before copying its library.");
                return;
            }
            await BuiltInModels.Migration;
            if (await SettingsTransfer.Run("Preparing AI storage…", (progress, cancel) => Task.Run(() =>
                AiStorage.CopyAsync(AiStorage.Root, destination, progress, cancel), cancel)) && !lifetime.IsCancellationRequested)
            {
                choice = AiStorage.Preference(destination);
                status.Text = Locale.T("Save settings and restart Composa to use this folder.");
            }
        };
        cleanup.Click += async (_, _) =>
        {
            if (!await Prompts.Confirm(owner, "Remove old AI copies?",
                "Composa will remove files from the old folder after verifying their copies in the active AI folder.",
                "Remove verified copies") || lifetime.IsCancellationRequested) return;
            if (await SettingsTransfer.Run("Checking the old AI files…", (progress, cancel) => Task.Run(() =>
                AiStorage.RemoveVerifiedCopiesAsync(AiStorage.Legacy, AiStorage.Root, progress, cancel), cancel)) && !lifetime.IsCancellationRequested)
                status.Text = Locale.T("Verified duplicates were removed from the old folder.");
        };
        test.Click += async (_, _) =>
        {
            try
            {
                var path = python.Text?.Trim().Trim('"');
                if (string.IsNullOrEmpty(path)) path = comfy()?.Python;
                if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
                {
                    status.Text = Locale.T("Choose the Python executable to check.");
                    return;
                }
                test.IsEnabled = false;
                var backend = PanoramaSetup.DepthBackend(settings, MoGeVersion.MoGe3);
                if (backend == GeometryBackend.Vulkan) backend = GeometryBackend.Cpu;
                status.Text = Locale.T(await LocalPython.Check(path, backend, lifetime, repeat: true)
                    ? "Python passed the local inference check." : "Python could not run local inference on the selected device.");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or FormatException) { status.Text = Locale.Message(error.Message); }
            finally { test.IsEnabled = true; }
        };
        save = () =>
        {
            settings.AiStorageDirectory = choice;
            settings.PanoramaPythonPath = python.Text?.Trim().Trim('"');
        };
        return Card(Ui.Column(8, Heading("Local AI storage", 14),
            SetupField("Current AI folder", new TextBox { Text = AiStorage.Root, IsReadOnly = true }),
            SetupField("AI folder", SetupInput(root), BrowseFolder(owner, root)),
            Ui.Row(8, copy, cleanup), SetupField("Python executable", SetupInput(python), test),
            status, SettingsTransfer.View(lifetime)));
    }
}
