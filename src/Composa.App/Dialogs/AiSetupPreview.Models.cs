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

internal sealed partial class AiSetupPreview
{
    private sealed record Description(string Summary, string License, string Size, bool Restricted = true);
    private static Description Describe(string id) => id switch
    {
        "flux3-image-klein" => new(T("Можно менять эскиз по частям, например заменить только фон. Если нужны лишь наброски по тексту, хватит более простой модели.",
            "Start with a sketch and change individual parts. A simpler model is enough for text-only sketches."),
            T("Коммерческое использование с ограничениями", "Commercial use subject to conditions"), "13.42 GB"),
        "qwen-image-2.1-turbo" => new(T("Подходит для сложных правок по описанию. Для работы с крупными сценами потребуется больше памяти.",
            "Useful for detailed edits from written instructions. Large scenes require more memory."),
            T("Только для исследований и оценки", "Research and evaluation only"), "29.35 GB"),
        "ideogram-4.6-dev" => new(T("Удобно делать плакаты и править надписи. Расширить кадр этим способом в Composa пока нельзя.",
            "Useful for posters and lettering. Composa cannot extend the canvas with this model yet."),
            T("Только для некоммерческого использования", "Non-commercial use only"), "19.4 GB"),
        "flux2-klein-intel-xpu" => new(T("Можно заменить предмет или фон, сохранив остальную сцену. Для мелких надписей может понадобиться несколько попыток.",
            "Replace an item or background while keeping the scene. Small lettering may take a few tries."),
            T("Только для некоммерческого использования", "Non-commercial use only"), "17.8 GB"),
        "krea-2-turbo" => new(T("Подходит для поиска стиля и композиции. Изменить готовое изображение в Composa этой моделью нельзя.",
            "Explore styles and compositions. It cannot edit an existing picture in Composa."),
            T("Коммерческое использование с ограничениями", "Commercial use subject to conditions"), "14.53 GB"),
        "z-image" or "z-image-turbo" => new(id == "z-image-turbo"
            ? T("Быстро набрасывает варианты по описанию. Для точечных правок понадобится другая модель.",
                "Quickly sketch ideas from a description. Local edits require another model.")
            : T("Подходит для детальных сцен с нуля. Работает дольше Turbo и не правит готовые изображения.",
                "Build detailed scenes from scratch. Slower than Turbo and cannot edit existing images."),
            T("Разрешено коммерческое использование · Apache 2.0", "Commercial use allowed · Apache 2.0"), id == "z-image" ? "" : "20.33 GB", false),
        _ => new(T("Работает через аккаунт Comfy без загрузки весов. Для каждого запуска нужны интернет и кредиты.",
            "Uses your Comfy account without downloading weights. Each run requires internet and credits."),
            T("Действуют условия сервиса", "Service terms apply"), "", false)
    };
    private static readonly string[] Order = ["flux3-image-klein", "ideogram-4.6-dev", "qwen-image-2.1-turbo", "z-image-turbo", "flux2-klein-intel-xpu", "krea-2-turbo", "z-image"];
    private IEnumerable<EngineProfile> Generators => service.Engines.Profiles.Where(p => p.ModelName != null &&
        p.Binding(AiTaskKind.GenerateImage) != null).OrderBy(p => p.PaidApi ? 100 : Array.IndexOf(Order, p.Id));
    private static IEnumerable<AiTaskKind> Tasks(EngineProfile p) => p.Tasks.Select(b => b.Task).Where(t =>
        AiGenerationControls.IsOperationEnabled(t) && t is not (AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject or AiTaskKind.Upscale));
    private static string Size(long bytes) => bytes >= 1000000000 ? $"{bytes / 1e9:0.##} " + T("ГБ", "GB") : $"{Math.Ceiling(bytes / 1e6)} " + T("МБ", "MB");
    private static string Units(string size) => Locale.Language == "ru" ? size.Replace(".", ",").Replace("GB", "ГБ").Replace("MB", "МБ") : size;
    private static void Set(HashSet<string> set, string key, bool enabled)
    {
        if (enabled) set.Add(key); else set.Remove(key);
    }

    private Control Models()
    {
        var rows = Ui.Column(10);
        void Populate()
        {
            rows.Children.Clear();
            if (comfy != "cloud")
            {
                var tabs = Tabs(paid ? "paid" : "local", id => { paid = id == "paid"; Populate(); },
                    ("local", T("На устройстве", "On device"), true), ("paid", T("За кредиты Comfy", "Comfy credits"), true));
                tabs.MaxWidth = 385;
                tabs.HorizontalAlignment = HorizontalAlignment.Left;
                rows.Children.Add(tabs);
            }
            rows.Children.Add(Note(paid ? T("Запросы расходуют кредиты Comfy. Оплата зависит от модели.", "Each run uses Comfy credits. Rates vary by model.")
                : T("Выберите одну или несколько моделей. Условия лицензий относятся к запуску модели.", "Select one or more models. Licences apply to running the model.")));
            foreach (var p in Generators.Where(p => p.PaidApi == paid)) rows.Children.Add(ModelCard(p));
        }
        Populate();
        return rows;
    }

    private Control ModelCard(EngineProfile p, bool compact = false, Action? changed = null)
    {
        var info = Describe(p.Id);
        var badges = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
        if (Tasks(p).Contains(AiTaskKind.GenerateImage)) badges.Children.Add(Tag(T("Создание изображений", "Image generation")));
        if (Tasks(p).Contains(AiTaskKind.ImageEdit)) badges.Children.Add(Tag(T("Редактирование изображений", "Image editing")));
        var operations = Tasks(p).Select(t => t == AiTaskKind.GenerativeFill ? T("Правка по маске", "Masked editing") : Locale.T(t.DisplayName())).ToList();
        if (p.Id is "qwen-image-2.1-turbo" or "flux3-image-klein" or "ideogram-4.6-dev")
            operations.Add(T("Области по координатам (BBoxes)", "Coordinate regions (BBoxes)"));
        var details = new WrapPanel { ItemSpacing = 6, LineSpacing = 7, Margin = new Thickness(0, 3, 0, 3) };
        foreach (var operation in operations) details.Children.Add(Tag(operation));
        details.IsVisible = false;
        var more = Ui.Column(8, Note(info.Summary, Palette.Foreground),
            Note(info.License, info.Restricted ? Palette.SettingsWarningText : Palette.Secondary, 12), details);
        more.IsVisible = !compact;
        details.IsVisible = compact;
        var help = ActionButton((compact ? "Details_" : "Help_") + p.Id, "?", () =>
        {
            if (compact) more.IsVisible = !more.IsVisible;
            else details.IsVisible = !details.IsVisible;
        });
        help.MinWidth = help.Width = help.MinHeight = help.Height = 23;
        help.Padding = new Thickness(0);
        help.Foreground = Palette.SettingsLink;
        help.CornerRadius = Palette.Capsule;
        string tip = T("Показать операции", "Show operations");
        ToolTip.SetTip(help, tip);
        AutomationProperties.SetName(help, tip + " · " + p.ModelName);
        var already = comfy == "address" && p.Id == "flux3-image-klein";
        var name = Ui.Row(8, Heading(p.ModelName!, compact ? 14 : 16), help);
        var size = Note(already ? T("Уже есть", "Installed") : p.PaidApi ? T("Кредиты Comfy", "Comfy credits") : info.Size.Length == 0 ? T("Уточняется", "Pending") : Units(info.Size), already ? Palette.SettingsSuccessText : Palette.Secondary, 12);
        var toggle = Toggle("Select_" + p.Id, p.ModelName!, chosen.Contains(p.Id), v => { Set(chosen, p.Id, v); changed?.Invoke(); });
        if (compact)
        {
            var role = Tasks(p).Contains(AiTaskKind.ImageEdit) ? T("Создание и правка", "Generate and edit") : T("Создание", "Generation");
            var title = Ui.Column(2, name, Note(role, size: 12));
            var files = SetupLink(p.PaidApi ? T("Области", "Regions") : T("Файлы и области", "Files and regions"),
                () => openFiles(p.Id, null), 12);
            files.Name = "Files_" + p.Id;
            var header = Columns("*,Auto,Auto,Auto", title, files, size, toggle);
            header.ColumnSpacing = 15;
            return InsetRow(Ui.Column(10, header, more), vertical: 12);
        }
        var row = Card(Ui.Column(7, Columns("*,Auto,Auto", name, size, toggle), badges, more), 14);
        MarkSelection(row, (Avalonia.Controls.Primitives.ToggleButton)toggle);
        return row;
    }

    private void MarkSelection(Border row, Avalonia.Controls.Primitives.ToggleButton toggle)
    {
        void Update()
        {
            var active = toggle.IsEnabled && toggle.IsChecked == true;
            row.Background = active ? Palette.Selected : Palette.Panel;
            row.BorderBrush = active ? Palette.Accent : Palette.SettingsFieldLine;
            if (step == "models" && !inSettings)
                status.Text = T($"Выбрано моделей · {SelectedProfiles.Count()}", $"Selected models · {SelectedProfiles.Count()}") + "     " + DownloadLabel();
        }
        Update();
        toggle.IsCheckedChanged += (_, _) => Update();
    }
    private Control ToolRow(string id, string title, string description, string size, bool selected, Action<bool> change,
        bool locked = false, Control? picker = null)
    {
        var toggle = Toggle(id, title, selected, change, locked);
        var copy = Ui.Column(6, Heading(title, 15), Note(description));
        var visual = Art(id == "BiRefNet" ? "cut" : id);
        var data = Ui.Column(8, copy);
        if (picker != null) data.Children.Add(picker);
        var amount = Note(size, locked ? Palette.Secondary : Palette.Foreground, 12);
        var grid = inSettings ? Columns("*,Auto,Auto", data, amount, toggle)
            : Columns("Auto,*,Auto,Auto", visual, data, amount, toggle);
        grid.ColumnSpacing = 14;
        var card = Card(grid, 13);
        if (!inSettings) MarkSelection(card, (Avalonia.Controls.Primitives.ToggleButton)toggle);
        return card;
    }
    private Control Utilities()
    {
        var column = Ui.Column(10);
        void Add(string key, string title, string copy, string size) => column.Children.Add(
            ToolRow(key, title, copy, Units(size), extra.Contains(key), v => Set(extra, key, v), picker: inSettings ?
                SetupLink(T("Файлы модели", "Model files"), () => openFiles(key == "SeedVR2" ? "seedvr2-native" : "flux2-klein-intel-xpu",
                    key == "BiRefNet" ? AiTaskKind.ObjectSelection : AiTaskKind.Upscale), 12) : null));
        column.Children.Add(Heading(T("Работа с фоном", "Background"), 16));
        Add("BiRefNet", "BiRefNet", T("Выделяет главный объект. Используйте выделение для правок или удалите фон и сохраните прозрачность.",
            "Select the main subject for editing or remove the background and keep transparency."), "446 MB");
        column.Children.Add(Heading(T("Апскейл", "Upscale"), 16));
        Add("NMKD", "NMKD Siax · ×4", T("Самый компактный из трёх. Подходит для чётких фотографий и JPEG с небольшими следами сжатия.",
            "Smallest of the three. Best for clear photos and lightly compressed JPEGs."), "67 MB");
        Add("UltraSharp", "UltraSharp V2 · ×4", T("Подчёркивает контуры и мелкие детали. На портретах резкость может оказаться чрезмерной.",
            "Sharpens edges and fine details. May look too sharp on portraits."), "133 MB");
        Add("SeedVR2", "SeedVR2 · 7B", T("Для сложных случаев, когда детали размыты или потеряны. Может дорисовать их иначе. Рекомендуем от 16 ГБ видеопамяти.",
            "For badly blurred or missing detail. It may invent details. We suggest 16 GB of VRAM or more."), T("Зависит от сборки", "Varies by build"));
        return column;
    }
    private static readonly string[] Selection = ["EfficientSAM S", "ViTMatte", "U²-Net lite", "MODNet"];
    private static long Bytes(IEnumerable<string> names) => BuiltInModels.Groups.Where(g => names.Contains(g.Name))
        .SelectMany(g => g.Files).DistinctBy(f => f.Sha256).Sum(f => f.Bytes);
    private static readonly string[] LightModels = ["Metric3Dv2 ViT-Small", "Marigold v1.1 W4A16", "Marigold v1.1 INT8"];
    private static readonly string[] GeometryModels = BuiltInModels.Groups.Where(g => g.Name.StartsWith("MoGe")).Select(g => g.Name).ToArray();
    private int lightChoice, geometryChoice;
    private string Light => LightModels[lightChoice];
    private string Geometry => GeometryModels[geometryChoice];
    private Control LocalTools()
    {
        var rows = Ui.Column(12);
        var total = Note("", size: 12);
        void Total()
        {
            total.Text = T("Размер файлов моделей", "Model files") + "  ·  " + Size(Bytes(Selection.Concat(tools)));
            if (!inSettings) status.Text = total.Text;
        }
        void Add(string id, string name, string label, string description)
        {
            var locked = id == "Fog" && tools.Contains(Light);
            var options = id == "Light" ? LightModels : id == "Geometry" ? GeometryModels : null;
            Control? choice = null;
            if (options != null)
            {
                var box = Pick(options, Array.IndexOf(options, name), i =>
                {
                    if (id == "Light") lightChoice = i; else geometryChoice = i;
                    tools.Remove(name);
                    tools.Add(options[i]);
                    Populate();
                });
                box.Name = "BuiltIn_" + id;
                box.MaxWidth = 258;
                box.HorizontalAlignment = HorizontalAlignment.Left;
                choice = box;
            }
            var size = locked ? T("В составе освещения", "Included with lighting") : Size(Bytes([name]));
            rows.Children.Add(ToolRow(id, label, description, size, locked || tools.Contains(name), v =>
            {
                Set(tools, name, v);
                if (options != null) Populate();
                Total();
            }, locked, choice));
        }
        void Populate()
        {
            rows.Children.Clear();
            rows.Children.Add(Note(T("Выделение объектов уже входит в редактор. Остальные инструменты можно добавить сейчас или позже.",
                "Object selection is included. You can add the other tools now or later.")));
            Add("Siax", "4x NMKD Siax 200k", T("Апскейл", "Upscale"), T("Подготовьте небольшой снимок к печати или увеличьте детализацию фрагмента без подключения к серверу.",
                "Prepare a small photo for print or enhance a crop without a server."));
            Add("Fog", "Depth Anything V2 Small", T("Туман и размытие", "Fog and depth blur"),
                T("Размойте дальний план или добавьте туман, который становится гуще по мере удаления от камеры.",
                    "Blur the background or add fog that thickens with distance from the camera."));
            Add("Light", Light, T("Изменение освещения", "Change lighting"),
                T("Добавьте источники света, задайте их цвет и направление. В набор входят туман и размытие по глубине.",
                    "Add light sources and set their colour and direction. Includes fog and depth blur."));
            Add("Geometry", Geometry, T("Смарт-мокап и изменение ракурса сцены", "Smart Mockup and Viewpoint"),
                T("Нанесите логотип или принт на предмет. Изображение повторит рельеф и ракурс поверхности. Можно также изменить ракурс всей сцены. Чтобы дорисовать скрытые части, нужна генеративная модель.",
                    "Place a logo or print on an object. It follows the surface and perspective. You can also change the camera angle. Filling newly visible areas requires a generative model."));
            Total();
            if (tools.Contains(Geometry) && geometryChoice != 0 || tools.Contains(Light) && lightChoice != 0)
                rows.Children.Add(Note(T("Для выбранной модели может потребоваться дополнительный движок. Выбор движка доступен в «Производительности».",
                    "You may need an additional runtime. Choose the runtime in Performance."), size: 12));
            if (inSettings) rows.Children.Add(total);
            rows.Children.Add(Disclosure(T("Состав загрузки", "Download details"), Ui.Column(5, Selection.Concat(tools.Where(n => n != "Depth Anything V2 Small" || !tools.Contains(Light))).Select(name =>
                Columns("*,Auto", Note(name, size: 12), Note(Size(Bytes([name])), size: 12))).ToArray()), out _));
        }
        Populate();
        return rows;
    }
}
#endif
