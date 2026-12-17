using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.Controls;

namespace Composa.App.AI;

internal static class AiGenerationControls
{
    internal static IEnumerable<AiTaskKind> VisibleOperations =>
        DirectImageGenerator.Operations.Where(task => task != AiTaskKind.MatchToScene);

    internal static bool IsOperationEnabled(AiTaskKind task) =>
        task is not (AiTaskKind.MatchToScene or AiTaskKind.Relight);

    internal static void ShowBusy(Button button, bool busy) => button.Classes.Set("ai-busy", busy);

    internal const int EditorSpacing = 8;
    internal const int ModelPickerWidth = 166;
    internal const double ToolbarLabelSize = 12;

    internal static AiPromptField PromptField(string placeholder, bool inlinePanel = false)
    {
        var field = new AiPromptField
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinLines = inlinePanel ? 3 : 2,
            MinHeight = inlinePanel ? 64 : 50, MaxHeight = 104,
            Padding = inlinePanel ? new Thickness(11, 7) : new Thickness(9, 5),
            CornerRadius = new CornerRadius(inlinePanel ? 10 : 4), PlaceholderText = placeholder
        };
        return field;
    }

    internal static Border DragHandle()
    {
        var marks = Ui.Column(2);
        for (var i = 0; i < 5; i++)
            marks.Children.Add(new Border { Width = 5, Height = 2, Background = Palette.Secondary, CornerRadius = new CornerRadius(1) });
        marks.VerticalAlignment = VerticalAlignment.Center;
        var grip = new Border { Name = "AiDragHandle", Width = 13, Height = 28, Background = Brushes.Transparent,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeAll), Child = marks };
        Locale.Tip(grip, "Drag to move");
        return grip;
    }

    internal static Button IconAction(Icons.Icon icon, string name, string label, Action click)
    {
        var button = Ui.IconButton(icon, label, click, 18);
        button.Name = name; button.Width = 30; button.Height = 28; button.Padding = new Thickness(4);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal static bool SupportsAlignment(AiTaskKind task) =>
        task is AiTaskKind.ImageEdit or AiTaskKind.GenerativeFill;

    internal static ToggleButton AlignmentToggle(bool enabled, Action<bool> changed)
    {
        var toggle = new ToggleButton { Name = "AiPixelAlignment", Classes = { "tool" },
            Width = 30, Height = 28, Padding = new Thickness(4), IsChecked = enabled,
            Content = Icons.Create(Icons.PixelAlignment, 18) };
        AutomationProperties.SetName(toggle, Locale.T("Pixel Perfect"));
        ToolTip.SetTip(toggle, new TextBlock
        {
            Text = Locale.T("Preserves the original pixels outside the edited area without distortion or loss of quality. It may sometimes work incorrectly when removing or moving objects or when working with semi-transparent inserts."),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 360
        });
        toggle.Click += (_, _) => changed(toggle.IsChecked == true);
        return toggle;
    }

    internal static bool SupportsVariants(AiTaskKind task) =>
        task is not (AiTaskKind.Upscale or AiTaskKind.SelectSubject or AiTaskKind.ObjectSelection
            or AiTaskKind.DecomposeImage or AiTaskKind.GenerateSvg);

    internal static ComboBoxItem ModelGroupHeader(string group) => new()
    {
        IsEnabled = false, IsHitTestVisible = false, Focusable = false,
        Content = new TextBlock { Text = group, FontWeight = FontWeight.SemiBold, Foreground = Palette.Secondary, FontSize = 11 }
    };

    internal static void PresentImageModels(ComboBox picker, ImageModelChoice[] models, bool compactSelection = false)
    {
        // Items carry the route and server identifier even when two files share a display name.
        Control Row(ImageModelChoice? model, bool details)
        {
            if (model == null) return new TextBlock();
            var description = details || compactSelection ? Locale.T(model.Name) : $"{Locale.T(model.Name)} · {Locale.T(model.ConnectionLabel)}";
            if (!model.Available) description += " · " + Locale.T("Unavailable");
            var name = Ui.Label(description, details ? Palette.Foreground : Palette.Secondary, size: details ? null : ToolbarLabelSize);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var descriptionTip = $"{Locale.T(model.ConnectionLabel)}\n{Locale.T(model.Name)}\n{model.Identifier}";
            Locale.Tip(name, descriptionTip);
            if (details) return name;
            name.VerticalAlignment = VerticalAlignment.Center;
            var icon = Icons.Create(Icons.AiMark, 15, Palette.Secondary);
            icon.VerticalAlignment = VerticalAlignment.Center;
            return PaintLayout.Columns("Auto,*", 6, icon, name);
        }
        var items = new List<object>();
        foreach (var group in models.GroupBy(model => model.ConnectionLabel))
        {
            items.Add(ModelGroupHeader(Locale.T(group.Key)));
            items.AddRange(group);
        }
        picker.ItemsSource = items;
        picker.ItemTemplate = new FuncDataTemplate<ImageModelChoice>((item, _) => Row(item, true));
        picker.SelectionBoxItemTemplate = new FuncDataTemplate<ImageModelChoice>((item, _) => Row(item, false));
        StyleModelField(picker, "Image model");
        if (compactSelection)
        {
            picker.Height = 28;
            picker.MinWidth = 0;
            picker.VerticalAlignment = VerticalAlignment.Center;
        }
        picker.Classes.Add("ai-model-inline");
        picker.Padding = Palette.CompactCapsulePadding;
        picker.Background = Brushes.Transparent;
        picker.BorderThickness = default;
        foreach (var state in new[] { "", "Unfocused", "PointerOver", "Pressed", "Disabled" })
            picker.Resources["ComboBoxBackground" + state] = Brushes.Transparent;
    }

    internal static void StyleModelPicker(ComboBox picker, IReadOnlyList<EngineProfile> packs, Func<EngineProfile, string> modelName)
    {
        Control Row(string? name, bool detail)
        {
            var pack = packs.FirstOrDefault(p => p.DisplayName == name);
            var title = Ui.Label(pack == null ? name ?? "" : modelName(pack));
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            if (pack == null) return title;
            Control text = detail ? Ui.Column(2, title, Ui.Label(pack.PaidApi ? Locale.T("Comfy credits") : Locale.T("ComfyUI server"), Palette.Secondary)) : title;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("18,8,*"), Margin = new Thickness(0, detail ? 3 : 0) };
            row.Children.Add(Icons.Create(Icons.Layers, 16, pack.PaidApi ? Palette.Accent : Palette.Secondary));
            Grid.SetColumn(text, 2); row.Children.Add(text);
            return row;
        }
        picker.ItemTemplate = new FuncDataTemplate<string>((name, _) => Row(name, true));
        picker.SelectionBoxItemTemplate = new FuncDataTemplate<string>((name, _) => Row(name, false));
        StyleModelField(picker, "Image model");
    }

    internal static void StyleModelField(ComboBox picker, string label)
    {
        picker.Classes.Add("model-field");
        picker.Height = 30; picker.MinHeight = 0; picker.CornerRadius = Palette.FieldRadius;
        picker.Padding = Palette.CapsuleTextPadding;
        picker.VerticalContentAlignment = VerticalAlignment.Center;
        picker.Background = Palette.Field;
        AutomationProperties.SetName(picker, label);
    }
}

/// <summary>Align the action group to the right, moving it below the tools when the canvas is narrow.</summary>
internal sealed class AiPromptToolbar : Panel
{
    private readonly Control tools;
    private readonly Control actions;
    private const double Gap = 5;

    public AiPromptToolbar(Control tools, Control actions)
    {
        this.tools = tools;
        this.actions = actions;
        Children.Add(tools);
        Children.Add(actions);
    }

    protected override Size MeasureOverride(Size available)
    {
        tools.Measure(available);
        actions.Measure(available);
        var width = tools.DesiredSize.Width + Gap + actions.DesiredSize.Width;
        var height = width > available.Width ? tools.DesiredSize.Height + Gap + actions.DesiredSize.Height
            : Math.Max(tools.DesiredSize.Height, actions.DesiredSize.Height);
        return new Size(Math.Min(width, available.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var left = tools.DesiredSize;
        var right = actions.DesiredSize;
        var wrap = left.Width + Gap + right.Width > size.Width;
        var rowHeight = Math.Max(left.Height, right.Height);
        tools.Arrange(new Rect(0, wrap ? 0 : (rowHeight - left.Height) / 2, Math.Min(left.Width, size.Width), left.Height));
        actions.Arrange(new Rect(Math.Max(0, size.Width - right.Width), wrap ? left.Height + Gap : (rowHeight - right.Height) / 2,
            Math.Min(right.Width, size.Width), right.Height));
        return size;
    }
}
