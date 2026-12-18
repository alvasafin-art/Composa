using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.AI;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupWizard
{
    private readonly AiTaskService service;
    private readonly Settings draft;
    private readonly bool demo;
#if DEBUG
    // Only the stand-alone design preview has sample credentials or simulated inventory.
    internal AiSetupWizard()
    {
        demo = true;
        service = new(() => "", Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        draft = new()
        {
            EnhancerCodexModel = "gpt-5.4", ImageCodexLanguageModel = "gpt-5.4", ImageCodexDisplayName = "GPT Image",
        };
        chosen.Add("ideogram-4.6-dev");
        apiName = Samples[0].Provider;
        endpoint = Samples[0].Url;
        entries.Add(Samples[0].Model);
        cloudKey = apiKey = "preview-only";
        textModel = TextSamples[0];
    }
#endif
    private readonly Border host = new();
    private readonly TextBlock status = Note("", size: 12);
    private readonly Border left = new();
    private readonly StackPanel actions = Ui.Row(8);
    private readonly HashSet<string> chosen = [];
    private readonly HashSet<string> tools = [];
    private readonly HashSet<string> extra = [];
    private readonly List<string> steps = [];
    private StudioSettingsWindow wizard = null!;
    private string source = "", step = "start", comfy = "address";
#if DEBUG
    private string library = "ComfyUI";
    private bool hasComfy, hasCloud, hasApi, hasCli;
    private string? activeConnection;
#endif
    private string address = "http://127.0.0.1:8188", folder = @"D:\Composa\AI\ComfyUI";
    private static readonly Composa.Vision.WindowsGpuAdapters.Adapter? adapter = Composa.Vision.WindowsGpuAdapters.Available
        .Where(gpu => VendorOf(gpu.Name) >= 0).OrderByDescending(gpu => gpu.DedicatedMemory).FirstOrDefault();
    private static string detectedGpu => adapter?.Name ?? Composa.Rendering.GpuAcceleration.OpenCl.Device ?? "";
    private static readonly string[] Vendors = ["NVIDIA", "AMD", "Intel", "CPU"];
    internal static int VendorOf(string name)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)) return 0;
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return 2;
        return -1;
    }
    private int? selectedDevice;
    private int Device => selectedDevice ?? (VendorOf(detectedGpu) is var index && index >= 0 && (demo || Package(index) != null) ? index : 3);
    internal static int RecommendedDevice => VendorOf(detectedGpu) is var vendor && vendor >= 0 && Package(vendor) != null ? vendor : 3;
    internal static ManagedComfy.Package? Package(int index) => ManagedComfy.Packages.FirstOrDefault(p => index switch
    {
        0 when System.Text.RegularExpressions.Regex.IsMatch(detectedGpu, @"(?i)GTX\s*(?:[789]\d{2}|10\d{2})\b") => p.File == "nvidia_cu126",
        0 or 3 => p.File is "nvidia" or "nvidia_arm64",
        1 => p.File == "amd",
        2 => p.File == "intel",
        _ => false
    });
    private string DeviceName => Device == VendorOf(detectedGpu) ? detectedGpu : Device == 3 ? T("Процессор", "CPU") : Vendors[Device];

    private Control DevicePicker() => DevicePicker(Device, i => selectedDevice = i, demo, VendorLogo);

    internal static Control DevicePicker(int initial, Action<int> changed, bool preview, Func<string, Image> logo)
    {
        string DeviceName(int i) => i == VendorOf(detectedGpu) ? detectedGpu : Vendors[i];
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("1.32*,*,*,.84*"), ColumnSpacing = 7 };
        var name = Note(DeviceName(initial), size: 12);
        void Select(int index)
        {
            changed(index);
            name.Text = !preview && Package(index) is { } build ? DeviceName(index) + " · " + Size(build.Size) : DeviceName(index);
            foreach (Button child in buttons.Children)
            {
                var on = Grid.GetColumn(child) == index;
                child.Background = on ? Palette.Selected : Palette.Field;
                child.BorderBrush = on ? Palette.Accent : Palette.SettingsFieldLine;
                child.BorderThickness = new Thickness(on ? 1.5 : 1);
                AutomationProperties.SetName(child, Vendors[Grid.GetColumn(child)] + (on ? T(", выбрано", ", selected") : ""));
            }
        }
        foreach (var vendor in Vendors)
        {
            var index = buttons.Children.Count;
            var button = ActionButton("Device_" + vendor, vendor, () => Select(index));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.Padding = new Thickness(5, 4);
            button.MinWidth = 0;
            button.CornerRadius = new CornerRadius(11);
            button.Height = 54;
            button.IsEnabled = preview || Package(index) != null;
            Grid.SetColumn(button, index);
            ToolTip.SetTip(button, vendor);
            if (vendor != "CPU") button.Content = logo(vendor);
            buttons.Children.Add(button);
        }
        Select(initial);
        return Ui.Column(7, buttons, name);
    }
    private bool paid, reviewing;
    private static string T(string ru, string en) => Locale.Language == "ru" ? ru : en;
    private static TextBlock Note(string text, IBrush? brush = null, double size = 13) => new()
    {
        Text = text, FontWeight = FontWeight.Normal, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = brush ?? Palette.Secondary,
        VerticalAlignment = VerticalAlignment.Center
    };
    private static Button ActionButton(string id, string text, Action click, bool primary = false)
    {
        var b = Ui.TextButton(text, click, primary, translate: false);
        b.Name = id;
        if (id is "Next" or "Finish" or "Settings") b.HorizontalAlignment = HorizontalAlignment.Right;
        b.MinHeight = primary ? 40 : 34;
        b.Padding = new Thickness(primary ? 24 : 16, 6);
        b.FontSize = 14;
        b.FontWeight = FontWeight.SemiBold;
        b.VerticalAlignment = VerticalAlignment.Center;
        return b;
    }
    internal static Control Tabs(string current, Action<string> change, params (string id, string text, bool enabled)[] items)
    {
        var row = Ui.Segments(items.Select(item =>
        {
            var b = Ui.TextButton(item.text, () => change(item.id), translate: false);
            b.Name = "Tab_" + item.id;
            Ui.SelectSegment(b, current == item.id);
            b.IsEnabled = item.enabled;
            if (!b.IsEnabled) b.Opacity = .52;
            return b;
        }).ToArray());
        row.ColumnSpacing = 6;
        foreach (var button in row.Children.OfType<Button>()) button.CornerRadius = Palette.Capsule;
        return row;
    }
    private static Control Tag(string text, bool highlight = false)
    {
        return new Border
        {
            Background = highlight ? Palette.SettingsSuccess : Palette.Field, CornerRadius = Palette.Capsule,
            Padding = new Thickness(10, 4), VerticalAlignment = VerticalAlignment.Center,
            Child = Note(text, highlight ? Palette.SettingsSuccessText : Palette.Foreground, 11)
        };
    }
    private Control Toggle(string id, string label, bool value, Action<bool> set, bool locked = false)
    {
        if (!inSettings)
        {
            var control = new ToggleSwitch { Name = id, IsEnabled = !locked, IsChecked = value, OnContent = "", OffContent = "",
                Width = 42, MinWidth = 42, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(control, label);
            control.IsCheckedChanged += (_, _) => set(control.IsChecked == true);
            return control;
        }
        var t = Ui.Switch("", value, set);
        t.Name = id;
        t.IsEnabled = !locked;
        t.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(t, label);
        return t;
    }
    private static TextBox Input(string value, string hint, Action<string> update, bool secret = false)
    {
        var text = SetupInput(new TextBox { Text = value, PlaceholderText = hint, PasswordChar = secret ? '●' : '\0' });
        text.FontSize = 13;
        text.TextChanged += (_, _) => update(text.Text ?? "");
        return text;
    }
    private static ComboBox Pick(string[] options, int selected, Action<int> update)
    {
        var box = SetupInput(new ComboBox { ItemsSource = options, SelectedIndex = selected });
        box.FontSize = 12;
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) update(box.SelectedIndex); };
        return box;
    }
    private bool inSettings { get; set; }
    private double lastHeight;
    internal StudioSettingsWindow CreateWindow(Window? owner = null)
    {
        wizard = new StudioSettingsWindow(owner, new Border(), new TextBlock(), new TextBlock(), true)
        {
            Title = "Composa · " + (demo ? T("Предпросмотр настройки ИИ", "AI setup preview") : T("Настройка ИИ", "AI setup")),
            CanAccept = false, DataContext = demo ? this : null,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        wizard.Width = Math.Min(900, wizard.Width);
        wizard.MinHeight = Math.Min(360, wizard.MinHeight);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        actions.Width = 248;
        actions.Orientation = Orientation.Vertical;
        DockPanel.SetDock(actions, Dock.Right);
        DockPanel.SetDock(left, Dock.Left);
        status.Margin = new Thickness(16, 0);
        var bottom = new DockPanel { Children = { actions, left, status } };
        var frame = new Border { BorderBrush = Palette.SettingsLine, BorderThickness = new Thickness(0, 1, 0, 0),
            Background = Palette.SettingsSidebar, Padding = new Thickness(28, 11), Child = bottom };
        DockPanel.SetDock(frame, Dock.Bottom);
        wizard.Content = new DockPanel { Children = { frame, host } };
        wizard.Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); foreach (var bitmap in illustrations.Values) bitmap.Dispose(); };
        Render();
        return wizard;
    }

    private void Start(string route)
    {
        if (source != route)
        {
#if DEBUG
            hasComfy = hasApi = hasCloud = hasCli = false;
            activeConnection = null;
#endif
            assignments.Clear();
        }
        if (demo && route == "comfy" && source != route && chosen.Count == 0) chosen.Add("ideogram-4.6-dev");
        source = route;
        reviewing = false;
        steps.Clear();
        steps.Add("start");
        if (route != "none") steps.Add(route);
        if (route == "comfy") steps.AddRange(["models", "tools"]);
        steps.Add("local");
        steps.Add("review");
        Go(steps[1]);
    }
    private void Go(string next)
    {
        if (source == "comfy")
        {
            steps.Remove("tools");
            if (demo ? comfy != "cloud" : HasTools) steps.Insert(steps.IndexOf("local"), "tools");
        }
        step = next;
        Render();
    }
    private void Render()
    {
        var footer = actions.Children;
        actions.IsEnabled = true;
        left.Child = null;
        var height = step switch
        {
            "start" => demo || live.ConnectionState == ComfyConnectionState.Connected ? 470 : 412,
            "comfy" => comfy == "install" ? 560 : 492,
            "models" => !manualModels && chosen.Count == 1 && !paid && comfy != "cloud" ? 552 : 788,
            "api" => !demo && entries.Count == 0 && !enhancePrompts ? 580 : 810,
            "local" => 566,
            "tools" => 522,
            "review" => source == "none" ? 420 : 630,
            "cli" => 472,
            _ => 400
        };
        if (lastHeight == 0 || Math.Abs(wizard.Height - lastHeight) < 2 && wizard.WindowState == WindowState.Normal)
        {
            var screen = wizard.Screens.Primary;
            var limit = (screen?.WorkingArea.Height ?? 950) / (screen?.Scaling ?? 1) - 55;
            lastHeight = wizard.Height = Math.Max(wizard.MinHeight, Math.Min(limit, height));
            if (wizard.IsVisible && screen != null)
                wizard.Position = new PixelPoint(wizard.Position.X, screen.WorkingArea.Y + Math.Max(0, (screen.WorkingArea.Height - (int)((lastHeight + 35) * screen.Scaling)) / 2));
        }
        footer.Clear();
        actions.Width = 248;
        actions.InvalidateMeasure();
        var pos = steps.IndexOf(step);
        var content = Ui.Column(12);
        content.Margin = new Thickness(38, 16, 38, 16);
        content.MaxWidth = 970;
        host.Child = Scroll(content);
        var title = step switch
        {
            "comfy" => T("Где запустить ComfyUI?", "Where should ComfyUI run?"),
            "models" => T("Создание и редактирование", "Create and edit"),
            "tools" => T("Дополнительные инструменты ComfyUI", "Additional ComfyUI tools"),
            "api" => T("Подключите сервис по API", "Connect an API service"),
            "cli" => T("Подключение Codex", "Connect Codex"),
            "local" => T("Инструменты на этом компьютере", "On-device tools"),
            "review" => T("Проверьте настройки", "Review settings"),
            _ => T("Как вы хотите работать с ИИ?", "How would you like to use AI?")
        };
        var progress = Ui.Row(7, Note(step == "start" ? T("Первый запуск", "First run") :
            T($"{pos + 1} из {steps.Count}", $"{pos + 1} of {steps.Count}"), size: 12));
        if (step != "start")
            for (int i = 0; i < steps.Count; i++)
                progress.Children.Add(new Border { Width = 24, Height = 4, CornerRadius = new CornerRadius(2),
                    Background = i <= pos ? Palette.Accent : Palette.SettingsLine });
        progress.VerticalAlignment = VerticalAlignment.Center;
        var bar = Columns("*,Auto", Heading(title, 24), progress);
        bar.Margin = new Thickness(0, 8, 0, 6);
        content.Children.Add(bar);
        status.Text = "";
        if (step == "start")
        {
            content.Children.Add(Note(T("Другие способы можно подключить позже в настройках.", "Connect other services later in Settings."), size: 14));
            Control Route(string id, string name, string about)
            {
                var b = ActionButton("Start_" + id, name, () => Start(id));
                b.HorizontalContentAlignment = b.HorizontalAlignment = HorizontalAlignment.Stretch;
                b.Padding = new Thickness(12, 12, 16, 12);
                b.CornerRadius = Palette.SettingsCardRadius;
                b.BorderThickness = new Thickness(0);
                b.BorderBrush = Palette.SettingsFieldLine;
                b.Background = Palette.Panel;
                var copy = Ui.Column(6, Heading(name, 16), Note(about));
                copy.VerticalAlignment = VerticalAlignment.Center;
                var row = Columns("Auto,*,Auto", ServiceIcon(id, 52), copy, Chevron(Icons.ChevronRight));
                row.ColumnSpacing = 14;
                b.Content = row;
                AutomationProperties.SetName(b, name);
                return b;
            }
            content.Children.Add(SetupColumns(
                Route("comfy", "ComfyUI", !demo ? T("Подключите сервер или установите ComfyUI на этот компьютер.", "Connect to ComfyUI by URL or install it locally on Windows.") : T("Генерация и обработка на своём ПК, сервере или в Comfy Cloud.", "Run models on your PC, a server or Comfy Cloud.")),
                Route("api", T("Через API", "API"), T("Подключите по ключу модели для работы с изображениями и улучшения промптов.", "Use an API key for image models and prompt enhancement."))));
            content.Children.Add(SetupColumns(
                Route("cli", T("Через Codex", "Codex"), T("По подписке с доступом к Codex. Меньше операций, возможны задержки.", "Use your Codex subscription. Fewer operations and longer waits.")),
                Route("none", T("Встроенные инструменты", "Built-in tools only"), T("Выделение, апскейл, свет и мокапы. Без генерации изображений.", "Selection, upscaling, lighting and mockups. No image generation."))));
            if (!demo && live.ConnectionState == ComfyConnectionState.Connected && live.ConnectedServerUrl == address && comfy != "cloud")
                content.Children.Add(Columns("*,Auto", Note(T("Найден ComfyUI · ", "ComfyUI found · ") + address, Palette.SettingsSuccessText),
                    ActionButton("Quick", T("Подключить ComfyUI", "Connect ComfyUI"), () =>
                    {
                        comfy = "address";
                        Start("comfy");
                        PendingStep = Advance();
                    }, true)));
            if (!demo)
            {
                var previous = ActionButton("Back", T("Назад", "Back"), () => { back?.Invoke(); wizard.Close(false); });
                previous.Classes.Add("flat");
                left.Child = previous;
            }
#if DEBUG
            if (demo)
            {
                var quick = ActionButton("Quick", T("Подключить ComfyUI", "Connect ComfyUI"), () =>
                {
                    comfy = "address";
                    paid = false;
                    chosen.Add("ideogram-4.6-dev");
                    extra.UnionWith(["BiRefNet", "NMKD"]);
                    Start("comfy");
                    Go("local");
                }, true);
                var found = Columns("Auto,*,Auto", Note("●", Palette.SettingsSuccessText, 12),
                    Ui.Column(4, Heading(T("Найден ComfyUI с Ideogram 4.6", "ComfyUI with Ideogram 4.6 found"), 14),
                    Note(T("Генерация, удаление фона и апскейл уже доступны.", "Generation, background removal and upscaling are available."), size: 12)), quick);
                found.Margin = new Thickness(4, 14, 0, 0);
                content.Children.Add(found);
            }
#endif
            return;
        }

        content.Children.Add(step switch
        {
            "comfy" => ComfyForm(Render), "api" => ApiForm(), "cli" => CliForm(),
            "models" => Models(), "tools" => Utilities(), "local" => LocalTools(), _ => Review()
        });
        left.Child = ActionButton("Back", T("Назад", "Back"), () =>
        {
            var next = reviewing ? "review" : steps[pos - 1];
            reviewing = false;
            Go(next);
        });
        ((Button)left.Child).Classes.Add("flat");
        if (step == "review")
        {
            if (!demo)
            {
                footer.Add(ActionButton("Finish", RequiredBytes == 0 && !MayNeedExtraRuntime ? T("Готово", "Done") : T("Установить и продолжить", "Install and continue"), Finish, true));
                return;
            }
#if DEBUG
            status.Text = T("Предпросмотр · без установки и списаний", "Preview · no downloads or charges");
            footer.Add(ActionButton("Settings", T("Установить и продолжить", "Install and continue"), BeginSetup, true));
#endif
            return;
        }
        var nextLabel = reviewing ? T("К сводке", "Review") : step == "comfy" ? T("Выбрать модели", "Choose models") : T("Продолжить", "Continue");
        if (step == "tools")
        {
            actions.Width = 340;
            var skip = ActionButton("SkipExtras", T("Пропустить", "Skip"), () =>
            {
                extra.Clear();
                selectedTools.Clear();
                var next = reviewing ? "review" : steps[pos + 1];
                reviewing = false;
                Go(next);
            });
            skip.Classes.Add("flat");
            footer.Add(Ui.Row(14, skip, ActionButton("Next", nextLabel, Continue, true)));
            ((Control)footer[0]).HorizontalAlignment = HorizontalAlignment.Right;
        }
        else
        {
            actions.Width = 248;
            footer.Add(ActionButton("Next", nextLabel, Continue, true));
        }
        void Continue()
        {
            if (!demo) { PendingStep = Advance(); return; }
            var next = reviewing ? "review" : steps[pos + 1];
            reviewing = false;
            Go(next);
        }
    }

    private string cloudKey = "";
    private Control ComfyForm(Action render, bool settings = false)
    {
        var choices = Ui.Column(10);
        void Option(string id, string title, string copy)
        {
            bool on = comfy == id;
            var b = ActionButton("Tab_" + id, title, () =>
            {
                if (!demo && id == "address" && previousAddress != null)
                {
                    address = previousAddress;
                    previousAddress = null;
                }
                if (id != comfy) manualModels = false;
                if (!demo && id != comfy) cloudKey = "";
                comfy = id;
                paid = id == "cloud";
                if (!settings) Go("comfy"); else render();
            });
            b.HorizontalContentAlignment = b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.Background = on ? Palette.Selected : Palette.Panel;
            b.BorderBrush = on ? Palette.Accent : Palette.SettingsFieldLine;
            b.BorderThickness = settings ? new Thickness(on ? 1.5 : 1) : default;
            b.CornerRadius = Palette.SettingsCardRadius;
            b.Padding = new Thickness(15,14);
            b.MinHeight = 77;
            var radio = new Border { Width = 18, Height = 18, CornerRadius = Palette.Capsule,
                BorderBrush = on ? Palette.Accent : Palette.Secondary, BorderThickness = new Thickness(on ? 5 : 1) };
            var copyBlock = Ui.Column(5, Heading(title, 15), Note(copy));
            b.Content = Columns("Auto,*", radio, copyBlock);
            AutomationProperties.SetName(b, title);
            choices.Children.Add(b);
        }
        Option("address", T("Использовать существующий", "Use existing installation"), T("На этом ПК или по адресу сервера.", "On this PC or at a server URL."));
        if (demo || CanInstall) Option("install", T("Установить ComfyUI", "Install ComfyUI"), T("В папку ИИ Composa. Существующие установки сохранятся.", "Use Composa’s AI folder and keep existing installations."));
        if (!settings) Option("cloud", "Comfy Cloud", T("Облачные вычисления за кредиты.", "Run in the cloud using credits."));
        var data = comfy switch
        {
            "install" => Ui.Column(12, Field(T("Устройство", "Device"), DevicePicker()),
                Field(T("Папка установки", "Installation folder"), !demo ? Note(ManagedComfy.Folder) : Input(folder, @"D:\Composa\AI\ComfyUI", v => folder = v)),
                Note(T("Подберём совместимую сборку. Существующие установки не изменятся.",
                    "Select a compatible build and keep existing installations."))),
            "cloud" => Ui.Column(12, Field(T("Ключ Comfy Cloud", "Comfy Cloud key"), Input(cloudKey, "comfy-…", v => cloudKey = v, true)),
                Note(T("Нужна платная подписка Comfy Cloud. Изображения отправляются в облако, запуск расходует кредиты.", "A paid Comfy Cloud subscription is required. Images go to the cloud and runs use credits."))),
            "address" when !demo => Ui.Column(12,
                Field(T("Адрес ComfyUI", "ComfyUI URL"), Input(address, "http://127.0.0.1:8188", v => address = v)),
                Note(T("Запустите сервер, чтобы проверить подключение и увидеть установленные модели.", "Start the server to check the connection and see installed models."))),
            _ => Ui.Column(11, Tag(T("Найден ComfyUI · пример подключения", "Found ComfyUI · sample connection"), true),
                Field(T("Адрес ComfyUI", "ComfyUI URL"), Input(address, "http://127.0.0.1:8188", v => address = v)),
                Note(T("Укажите адрес работающего ComfyUI. Модели останутся там, где запущен сервер.", "Use the running server URL. Models stay on the server.")),
                Disclosure(T("Указать папку установки", "Set installation folder"), Input(folder, @"D:\ComfyUI", v => folder = v), out _))
        };
        var card = settings ? Card(data, 15) : new Border { Child = data, Padding = new Thickness(0, 8) };
        card.VerticalAlignment = VerticalAlignment.Top;
        var row = Columns("11*,9*", choices, card);
        row.ColumnSpacing = 20;
        return row;
    }

    private Control CliForm() => Ui.Column(36,
        Note(T("Для создания и редактирования изображений войдите в Codex на этом компьютере.",
            "Sign in to Codex on this computer to create and edit images."), size: 14),
        AiDialogs.SetupExecutable(draft),
        Ui.Column(9, Heading(T("Лимиты и скорость", "Limits and speed"), 16),
        Note(T("Запросы расходуют лимиты ChatGPT. В Codex доступно меньше операций, а обработка может занять больше времени.",
            "Requests count toward your ChatGPT limits. Codex supports fewer operations and processing can take longer."))));
}
