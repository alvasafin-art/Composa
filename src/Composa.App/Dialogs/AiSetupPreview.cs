#if DEBUG
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.AI;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

// Interactive design review. No credentials, writes, model downloads or server calls.
internal sealed partial class AiSetupPreview
{
    private readonly AiTaskService service = new(() => "", Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
    private readonly Border host = new();
    private readonly TextBlock status = Caption("");
    private readonly HashSet<string> chosen = ["flux3-image-klein"];
    private readonly HashSet<string> tools = [];
    private readonly HashSet<string> extra = [];
    private readonly List<string> steps = [];
    private StudioSettingsWindow wizard = null!;
    private string source = "", step = "start", comfy = "address", library = "ComfyUI";
    private string address = "http://127.0.0.1:8188", folder = @"D:\Composa\AI\ComfyUI";
    private int device;
    private readonly string[] devices = Devices();
    private static string[] Devices()
    {
        var name = Composa.Rendering.GpuAcceleration.OpenCl.Device;
        string[] options = ["NVIDIA", "AMD", "Intel", T("Процессор", "CPU")];
        return string.IsNullOrEmpty(name) ? options : [name, ..options];
    }
    private bool paid, reviewing, hasComfy, hasCloud, hasApi, hasCli;
    private static string T(string ru, string en) => Locale.Language == "ru" ? ru : en;
    private static TextBlock Note(string text, IBrush? brush = null, double size = 13) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = brush ?? Palette.Secondary,
        VerticalAlignment = VerticalAlignment.Center
    };
    private static Button ActionButton(string id, string text, Action click, bool primary = false)
    {
        var b = Ui.TextButton(text, click, primary, translate: false);
        b.Name = id;
        b.MinHeight = 32;
        b.Padding = new Thickness(16, 5);
        b.VerticalAlignment = VerticalAlignment.Center;
        return b;
    }
    private static Control Tabs(string current, Action<string> change, params (string id, string text, bool enabled)[] items)
    {
        return Ui.Segments(items.Select(item =>
        {
            var b = Ui.TextButton(item.text, () => change(item.id), translate: false);
            b.Name = "Tab_" + item.id;
            Ui.SelectSegment(b, current == item.id);
            b.IsEnabled = item.enabled;
            if (!b.IsEnabled) b.Opacity = .52;
            return b;
        }).ToArray());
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
    private static Control Toggle(string id, string label, bool value, Action<bool> set, bool locked = false)
    {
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
    internal StudioSettingsWindow CreateWindow()
    {
        wizard = new StudioSettingsWindow(null, host, new TextBlock { IsVisible = false }, status, true)
        {
            Title = "Composa · " + T("Предпросмотр настройки ИИ", "AI setup preview"),
            DataContext = this, Width = 994, Height = 800, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        Render();
        return wizard;
    }

    private void Start(string route)
    {
        if (source != route)
        {
            hasComfy = hasApi = hasCloud = hasCli = false;
            activeConnection = null;
            assignments.Clear();
        }
        source = route;
        reviewing = false;
        steps.Clear();
        steps.Add("start");
        if (route != "none") steps.Add(route);
        if (route == "comfy") steps.AddRange(["models", "tools"]);
        steps.AddRange(["local", "review"]);
        Go(steps[1]);
    }
    private void Go(string next)
    {
        if (source == "comfy")
        {
            steps.Remove("tools");
            if (comfy != "cloud") steps.Insert(steps.IndexOf("local"), "tools");
        }
        step = next;
        Render();
    }
    private void Render()
    {
        var footer = wizard.FooterButtons.Children;
        footer.Clear();
        var pos = steps.IndexOf(step);
        var content = Ui.Column(15);
        content.Margin = new Thickness(38, 28, 38, 24);
        content.MaxWidth = 970;
        host.Child = Scroll(content);
        var title = step switch
        {
            "comfy" => T("Подключение ComfyUI", "Connect ComfyUI"),
            "models" => T("Создание и редактирование", "Create and edit"),
            "tools" => T("Дополнительные инструменты", "Additional tools"),
            "api" => T("Подключение API", "Connect an API"),
            "cli" => T("Подключение Codex", "Connect Codex"),
            "local" => T("Инструменты на этом компьютере", "On-device tools"),
            "review" => T("Проверьте настройки", "Review settings"),
            _ => T("Как вы хотите работать с ИИ?", "How would you like to use AI?")
        };
        var info = step == "start" ? T("Первый запуск", "Initial setup") : T($"Шаг {pos + 1} из {steps.Count}", $"Step {pos + 1} of {steps.Count}");
        content.Children.Add(Columns("*,Auto", Heading(title, 25), Note(info, size: 12)));
        status.Text = T("Предпросмотр · без загрузки файлов и отправки данных", "Preview · no downloads or data sent");
        if (step == "start")
        {
            content.Children.Add(Note(T("Начните с одного способа. Остальные можно подключить позже в настройках.",
                "Start with one option. You can connect the others later in Settings.")));
            void Route(string id, string name, string about)
            {
                var b = ActionButton("Start_" + id, name, () => Start(id));
                b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                b.Padding = new Thickness(20, 18);
                b.CornerRadius = Palette.SettingsCardRadius;
                b.Content = Columns("*,Auto", Ui.Column(6, Heading(name, 16), Note(about)), Chevron(Icons.ChevronRight));
                content.Children.Add(b);
            }
            Route("comfy", "ComfyUI", T("Запускайте модели на компьютере, подключите сервер по адресу или используйте Comfy Cloud.",
                "Run models on this computer, connect to a server by URL or use Comfy Cloud."));
            Route("api", T("Сервис по API", "API service"), T("Подключите сервис своим ключом. Изображения отправляются провайдеру, оплата зависит от тарифа.",
                "Bring your own key. Images go to the provider and usage may incur charges."));
            Route("cli", "Codex CLI", T("Используйте подписку Codex для создания и правки изображений. Доступно меньше операций, обработка может занять больше времени.",
                "Use your Codex subscription to create and edit images. Fewer tools are available and results may take longer."));
            content.Children.Add(Note(T("Выделение объектов работает локально и входит в базовый набор редактора при любом выборе.",
                "Local object selection is included with the editor whichever option you choose.")));
            footer.Add(ActionButton("DirectSettings", T("Посмотреть настройки", "Preview settings"), () => { source = ""; OpenSettings(); }));
            footer.Add(ActionButton("Skip", T("Продолжить без ИИ", "Continue without AI"), () => Start("none"), true));
            return;
        }
        content.Children.Add(step switch
        {
            "comfy" => ComfyForm(Render), "api" => ApiForm(), "cli" => CliForm(),
            "models" => Models(), "tools" => Utilities(), "local" => LocalTools(), _ => Review()
        });
        footer.Add(ActionButton("Back", T("Назад", "Back"), () =>
        {
            var next = reviewing ? "review" : steps[pos - 1];
            reviewing = false;
            Go(next);
        }));
        if (step == "review")
        {
            footer.Add(ActionButton("Settings", T("Посмотреть настройки", "Preview settings"), OpenSettings, true));
            return;
        }
        footer.Add(ActionButton("Next", reviewing ? T("К сводке", "Review") : T("Продолжить", "Continue"), () =>
        {
            var next = reviewing ? "review" : step == "comfy" && comfy == "cloud" ? "models" : steps[pos + 1];
            reviewing = false;
            Go(next);
        }, true));
    }

    private Control ComfyForm(Action render, bool settings = false)
    {
        if (settings && comfy == "cloud") comfy = "address";
        var tabs = settings ? Tabs(comfy, id => { comfy = id; render(); },
            ("address", T("По адресу", "By URL"), true), ("install", T("Установить", "Install"), true))
            : Tabs(comfy, id => { comfy = id; paid = id == "cloud"; render(); },
            ("address", T("По адресу", "By URL"), true), ("install", T("Установить", "Install"), true), ("cloud", "Comfy Cloud", true));
        Control form = comfy switch
        {
            "install" => Ui.Column(14, Field(T("Папка установки", "Installation folder"), Input(folder, @"D:\Composa\AI\ComfyUI", v => folder = v)),
                Field(T("Устройство", "Device"), Pick(devices, device, v => device = v)),
                Note(T("Composa подберёт сборку для выбранного устройства и будет запускать ComfyUI вместе с редактором.",
                    "Composa will select a build for this device and start ComfyUI with the editor."))),
            "cloud" => Ui.Column(12, Field(T("Ключ Comfy Cloud", "Comfy Cloud key"), Input("preview-only", "comfy-…", _ => {}, true)),
                Note(T("Изображения отправляются в облако. Запуск расходует кредиты аккаунта Comfy.", "Images go to the cloud and runs use Comfy credits."))),
            _ => Ui.Column(12, Field(T("Адрес ComfyUI", "ComfyUI URL"), Input(address, "http://127.0.0.1:8188", v => address = v)),
                Note(T("Введите адрес, по которому открывается ComfyUI. Модели на сервере не нужно скачивать повторно.",
                    "Enter the URL you use to open ComfyUI. Existing models on the server do not need another download.")))
        };
        return Ui.Column(16, tabs, Card(form, 18));
    }

    private Control CliForm() => Card(Ui.Column(12, Heading("Codex CLI", 16),
        Field(T("Команда запуска", "Command"), Input("codex", "codex", _ => {})),
        Note(T("Для работы нужен вход в Codex на этом компьютере. Запросы используют лимиты вашей подписки.",
            "Sign in to Codex on this computer. Requests count against your subscription limits.")),
        Heading(T("Доступно через Codex", "Available with Codex")),
        Note(T("Создание по описанию и редактирование изображений. Для точного выделения используйте встроенные инструменты Composa.",
            "Generate from text and edit images. Use Composa’s built-in tools for precise selections."))), 18);
}
#endif
