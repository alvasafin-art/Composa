using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Composa.App.Dialogs;

internal static class StudioSettingsLayout
{
    internal static SettingsStatus Status(string text, bool ready = false, bool warning = false) => new(text, ready, warning);

    internal static Border Card(Control content, double padding = 14) => new()
    {
        Background = Palette.Panel, BorderBrush = Palette.SettingsLine, BorderThickness = new Thickness(1),
        CornerRadius = Palette.SettingsCardRadius, ClipToBounds = true, Padding = new Thickness(padding), Child = content
    };

    // One surface per group. Headings and descriptions stay together when the window narrows.
    internal static Border SettingsGroup(Control content, double padding = 20) => new()
    {
        Background = Palette.Panel, CornerRadius = Palette.SettingsCardRadius,
        Padding = new Thickness(padding), Child = content
    };

    internal static StackPanel SettingsTitle(string title, string? description = null)
    {
        var text = Ui.Column(6, Heading(title, 17));
        if (description != null) text.Children.Add(Caption(description));
        text.VerticalAlignment = VerticalAlignment.Center;
        return text;
    }

    internal static Control ServiceIcon(string mode, double size = 48)
    {
        var symbol = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        symbol.Resources[Icons.StyleResource] = IconStyle.Filled;
        symbol.Children.Add(mode switch
        {
            "comfy" or "cloud" => AiSetupWizard.ComfyLogo(size * .46),
            "api" => Icons.Create(Icons.CloudService, size * .54, Palette.IconForeground),
            "cli" => Icons.Create(Icons.Terminal, size * .54, Palette.IconForeground),
            "none" => Icons.Create(Icons.Layers, size * .54, Palette.IconForeground),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        });
        if (mode == "cloud")
        {
            var badge = Icons.Create(Icons.CloudService, size * .28, Palette.IconForeground);
            badge.HorizontalAlignment = HorizontalAlignment.Right;
            badge.VerticalAlignment = VerticalAlignment.Top;
            symbol.Children.Add(badge);
        }
        return symbol;
    }

    internal static Button SettingsAction(string text, Action click)
    {
        var button = Ui.TextButton(text, click);
        button.MinHeight = 34;
        button.Padding = new Thickness(16, 6);
        button.FontWeight = FontWeight.SemiBold;
        button.Background = Palette.SettingsSelection;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        return button;
    }

    internal static Grid SettingsPair(Control a, Control b, double minimum = 610)
    {
        var pair = Columns("*,*", a, b);
        pair.ColumnSpacing = 24;
        pair.RowDefinitions = new RowDefinitions("Auto,Auto");
        pair.SizeChanged += (_, args) =>
        {
            var stack = args.NewSize.Width < minimum;
            if (stack == (Grid.GetRow(b) == 1)) return;
            Grid.SetColumnSpan(a, stack ? 2 : 1);
            Grid.SetColumnSpan(b, stack ? 2 : 1);
            Grid.SetColumn(b, stack ? 0 : 1);
            Grid.SetRow(b, stack ? 1 : 0);
            pair.RowSpacing = stack ? 16 : 0;
        };
        return pair;
    }

    internal static TextBlock Caption(string text) => new()
    {
        Text = Locale.T(text), FontSize = 12, Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap
    };

    internal static TextBlock Heading(string text, double size = 14) => new()
    {
        Text = Locale.T(text), FontSize = size, Foreground = size < 14 ? Palette.Subheading : Palette.Foreground, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
    };

    internal static Control Field(string label, Control field)
    {
        Avalonia.Automation.AutomationProperties.SetName(field, Locale.T(label));
        if (field is ComboBox combo && double.IsNaN(combo.Width)) combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Ui.Column(4, Caption(label), field);
    }

    internal static TextBlock SetupLabel(string text, bool translate = true) => new()
    {
        Text = translate ? Locale.T(text) : text, FontSize = 12, Foreground = Palette.Secondary,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    internal static T SetupInput<T>(T input) where T : TemplatedControl
    {
        input.Width = double.NaN;
        input.Height = 34;
        input.MinHeight = 34;
        input.HorizontalAlignment = HorizontalAlignment.Stretch;
        input.Background = Palette.Field;
        input.BorderBrush = Brushes.Transparent;
        input.PropertyChanged += (_, change) =>
        {
            if (change.Property == Avalonia.Input.InputElement.IsKeyboardFocusWithinProperty)
                input.BorderBrush = input.IsKeyboardFocusWithin ? Palette.ActiveIndicator : Brushes.Transparent;
        };
        input.BorderThickness = new Thickness(1);
        input.CornerRadius = Palette.FieldRadius;
        input.FontSize = 12;
        input.Padding = Palette.CapsuleTextPadding;
        if (input is TextBox text) text.VerticalContentAlignment = VerticalAlignment.Center;
        if (input is ComboBox combo)
        {
            combo.Classes.Add("model-field");
            combo.VerticalContentAlignment = VerticalAlignment.Center;
        }
        if (input is NumericUpDown number) number.VerticalContentAlignment = VerticalAlignment.Center;
        return input;
    }

    internal static Button AddModelById(Action action)
    {
        var button = SettingsAction(Locale.Language == "ru" ? "+ Добавить модель по ID" : "+ Add model by ID", action);
        // Keep the action discoverable while the connection has no valid base URL.
        button.Styles.Add(new Style(s => s.OfType<Button>().Class(":disabled")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Palette.Field) }
        });
        return button;
    }

    internal static Button SetupLink(string text, Action action, double fontSize = 12)
    {
        var link = Ui.TextButton(text, action);
        link.Classes.Add("flat");
        link.FontSize = fontSize;
        link.MinWidth = 0;
        link.MinHeight = 28;
        link.Padding = new Thickness(0);
        link.Foreground = Palette.SettingsLink;
        link.VerticalAlignment = VerticalAlignment.Center;
        return link;
    }

    internal static StackPanel SetupField(string label, Control field, Control? action = null, TextBlock? caption = null)
    {
        caption ??= SetupLabel(label);
        Avalonia.Automation.AutomationProperties.SetName(field, caption.Text);
        Control heading = action == null ? caption : Columns("*,Auto", caption, action);
        heading.MinHeight = 15;
        return Ui.Column(4, heading, field);
    }

    internal static Grid SetupColumns(params Control[] children)
    {
        var grid = Columns("*,*", children);
        grid.ColumnSpacing = 14;
        return grid;
    }

    internal static Control ApiConnectionForm(TextBox name, TextBox protocol, TextBox address, TextBox key, Button forget, Control catalog) =>
        Ui.Column(14, SetupColumns(SetupField("Display name", SetupInput(name)), SetupField(Locale.Language == "ru" ? "Формат API для текста" : "Text API format", SetupInput(protocol))),
            SetupColumns(SetupField("API base URL", SetupInput(address)), SetupField("API key", SetupInput(key))), forget, catalog);

    internal static Control SetupSection(string name, Control content, Border indicator)
    {
        var card = Card(content);
        card.Padding = new Thickness(16, 11);
        return Ui.Column(9, Columns("*,19", Heading(name, 14), indicator), card);
    }

    internal static Control Disclosure(string label, Control details, out ToggleButton toggle)
    {
        var arrow = new ContentControl { Content = Chevron(Icons.ChevronDown), VerticalAlignment = VerticalAlignment.Center };
        toggle = new ToggleButton
        {
            Content = Ui.Row(6, Caption(label), arrow),
            HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0, 4),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0)
        };
        // Keep the disclosure label legible when the platform theme checks the toggle.
        toggle.Styles.Add(new Style(s => s.OfType<ToggleButton>().Class(":checked")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brushes.Transparent) }
        });
        var header = toggle;
        Avalonia.Automation.AutomationProperties.SetName(header, Locale.T(label));
        details.IsVisible = false;
        header.IsCheckedChanged += (_, _) =>
        {
            details.IsVisible = header.IsChecked == true;
            arrow.Content = Chevron(details.IsVisible ? Icons.ChevronUp : Icons.ChevronDown);
        };
        return Ui.Column(10, header, details);
    }

    internal static Control Chevron(Icons.Icon icon)
    {
        var control = icon == Icons.ChevronUp || icon == Icons.ChevronDown
            ? Ui.DropArrow(Palette.Secondary) : Icons.Create(icon, 13, Palette.Secondary);
        if (icon == Icons.ChevronUp) control.RenderTransform = new RotateTransform(180);
        control.HorizontalAlignment = HorizontalAlignment.Center;
        control.VerticalAlignment = VerticalAlignment.Center;
        return control;
    }

    internal static Border ConnectionLight(string message, bool? connected)
    {
        var light = new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = connected switch
            {
                true => Palette.SettingsSuccessText,
                false => Palette.SettingsConnectionError,
                _ => Palette.Secondary
            }
        };
        Locale.Tip(light, message);
        Avalonia.Automation.AutomationProperties.SetName(light, Locale.T(message));
        return light;
    }

    internal static Grid Columns(string widths, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), ColumnSpacing = 10 };
        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    internal static Grid EditorFields(params Control[] fields)
    {
        var grid = Columns("*,*,*", fields);
        grid.RowDefinitions = new RowDefinitions(fields.Length == 2 ? "Auto,Auto" : "Auto,Auto,Auto");
        grid.SizeChanged += (_, args) =>
        {
            bool stack = args.NewSize.Width < 3 * 190 + 2 * grid.ColumnSpacing;
            if (stack == (Grid.GetColumnSpan(fields[0]) == 3)) return;
            grid.RowSpacing = stack ? 10 : 0;
            for (var i = 0; i < fields.Length; i++)
            {
                Grid.SetRow(fields[i], stack ? i : 0);
                Grid.SetColumn(fields[i], stack ? 0 : i);
                Grid.SetColumnSpan(fields[i], stack ? 3 : 1);
            }
        };
        return grid;
    }

    internal static Grid MasterDetail(Control master, Control detail, double wideWidth)
    {
        var grid = Columns("215,*", master, detail);
        grid.ColumnSpacing = 18;
        grid.SizeChanged += (_, args) =>
        {
            var width = args.NewSize.Width >= 825 ? wideWidth : 215;
            if (grid.ColumnDefinitions[0].Width.Value != width)
                grid.ColumnDefinitions[0].Width = new GridLength(width);
        };
        return grid;
    }

    internal static Border InsetRow(Control row, IBrush? background = null, double vertical = 7) => new()
    {
        Background = background, Padding = new Thickness(Palette.CapsuleTextPadding.Left, vertical),
        BorderBrush = Palette.SettingsLine, BorderThickness = new Thickness(0, 1, 0, 0), Child = row
    };

    internal static ScrollViewer Scroll(Control control) => new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = control
    };

    internal static Border OperationRow(Control content, Action open, bool expanded = false, bool enabled = true, string? name = null)
    {
        var row = RowButton(content, open);
        row.Name = name;
        row.IsEnabled = enabled;
        if (!enabled) row.Resources["ButtonBackgroundDisabled"] = Avalonia.Media.Brushes.Transparent;
        row.CornerRadius = Palette.FieldRadius;
        return new Border { Child = row, Background = expanded ? Palette.PanelRaised : null,
            BorderBrush = Palette.SettingsLine, BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    internal static Button NavigationButton(string title, Icons.Icon icon, Action open, IBrush? brush = null) =>
        RowButton(Columns("18,*", Icons.Create(icon, 16, brush), Caption(title)), open);

    internal static Button RowButton(Control content, Action open)
    {
        var button = new Button
        {
            Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent,
            Padding = new Thickness(Palette.CapsuleTextPadding.Left, 8), MinHeight = 38
        };
        button.Classes.Add("flat");
        button.Click += (_, _) => open();
        return button;
    }
}

internal sealed class SettingsStatus : Border
{
    internal SettingsStatus(string text, bool ready, bool warning)
    {
        Width = Height = 19;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Center;
        CornerRadius = new CornerRadius(10);
        Background = ready ? Palette.SettingsSuccess : warning ? Palette.SettingsWarning : Palette.Field;
        Child = new TextBlock
        {
            Text = ready ? "✓" : warning ? "!" : "·", FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = ready ? Palette.SettingsSuccessText : warning ? Palette.SettingsWarningText : Palette.Secondary,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        Locale.Tip(this, text);
        Avalonia.Automation.AutomationProperties.SetName(this, Locale.T(text));
    }
}

internal sealed class StudioSettingsPages : ContentControl
{
    private readonly IReadOnlyList<Control> pages;
    private int selected;

    internal StudioSettingsPages(IReadOnlyList<Control> pages, int initial)
    {
        this.pages = pages;
        Name = "StudioSettingsPages";
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        selected = initial;
        Content = pages[initial];
    }

    internal event Action? PageChanged;
    internal int SelectedIndex
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            Content = pages[value];
            PageChanged?.Invoke();
        }
    }
}

internal sealed class StudioSettingsWindow : DialogWindow
{
    internal StudioSettingsWindow(Window? owner, Control workspace, TextBlock message, TextBlock scope, bool firstRun)
        : base(firstRun ? "Initial setup" : "Settings", workspace, firstRun ? "Check and continue" : "Save settings")
    {
        ((Panel)Content!).Children.Clear();
        SizeToContent = SizeToContent.Manual;
        CanResize = true;
        Icon = owner?.Icon;
        Title = Locale.T(AppInfo.Name + (firstRun ? " — Initial setup" : " — Settings"));
        FrameBackground = Palette.Window;
        Styles.Add(new Style(selector => selector.OfType<TextBox>().Not(s => s.PropertyEquals(TextBox.AcceptsReturnProperty, true)))
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, Palette.FieldRadius),
                new Setter(TemplatedControl.PaddingProperty, Palette.CapsuleTextPadding)
            }
        });
        Styles.Add(new Style(selector => selector.OfType<TextBox>().PropertyEquals(TextBox.AcceptsReturnProperty, true))
        {
            Setters = { new Setter(TemplatedControl.CornerRadiusProperty, Palette.SettingsCardRadius) }
        });
        Buttons.Margin = new Thickness(0);
        Buttons.VerticalAlignment = VerticalAlignment.Center;
        Buttons.Children.OfType<Button>().Last().IsDefault = false;
        Buttons.Styles.Add(new Style(selector => selector.OfType<Button>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, Palette.CapsuleTextPadding),
                new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
                new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Center)
            }
        });
        if (firstRun) SetCancelLabel(Locale.T("Skip setup"));
        else foreach (var button in Buttons.Children.OfType<Button>())
        {
            button.MinHeight = 36;
            button.Padding = new Thickness(19, 6);
            button.FontSize = 13;
        }
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        var footerText = Ui.Column(3, message, scope);
        footerText.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(footerText);
        Grid.SetColumn(Buttons, 1);
        footer.Children.Add(Buttons);
        var footerFrame = new Border
        {
            Background = Palette.SettingsSidebar, BorderBrush = Palette.SettingsLine,
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(34, 11), MinHeight = 62, Child = footer
        };
        var layout = new DockPanel();
        DockPanel.SetDock(footerFrame, Dock.Bottom);
        layout.Children.Add(footerFrame);
        layout.Children.Add(workspace);
        Content = layout;
        var screen = owner == null ? Screens.Primary : owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        var scale = screen?.Scaling ?? 1;
        Width = Math.Min(firstRun ? 1158 : 1250, (screen?.WorkingArea.Width ?? 1280) / scale - 18);
        Height = Math.Min(firstRun ? 780 : 1000, (screen?.WorkingArea.Height ?? 960) / scale - 54);
        MinWidth = Math.Min(820, Width);
        MinHeight = Math.Min(460, Height);
    }
}
