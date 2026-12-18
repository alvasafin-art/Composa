using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed class EditorWelcomeWindow : StudioWindow
{
    internal enum ToolPlacement { Bottom, Side }
    internal sealed record Choice(EditorTheme Theme, string Language, ToolPlacement Tools, string Accent = "neutral");

    private readonly Image preview = new() { Stretch = Stretch.Uniform, Name = "WelcomePreview", Width = 174, Height = 118 };
    private readonly Viewbox workspacePreview = new() { Stretch = Stretch.Uniform, MaxHeight = 270 };
    private Choice selection;

    internal EditorWelcomeWindow(Window owner, Choice initial)
    {
        selection = initial;
        Title = Locale.T("Initial setup");
        Icon = owner.Icon;
        FrameBackground = Palette.Window;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        var scale = screen?.Scaling ?? 1;
        Width = Math.Min(920, (screen?.WorkingArea.Width ?? 1280) / scale - 24);
        Height = Math.Min(550, (screen?.WorkingArea.Height ?? 800) / scale - 54);
        MinWidth = Math.Min(780, Width);
        MinHeight = Math.Min(390, Height);

        var languages = Ui.Combo(new[] { "en", "ru" }, selection.Language, code => code == "ru" ? "Русский" : "English", code =>
        {
            selection = selection with { Language = code };
            Locale.Apply(code, owner, this);
            RefreshPreview();
        }, double.NaN);
        languages.Name = "WelcomeLanguage";
        languages.MinHeight = 32;
        languages.HorizontalAlignment = HorizontalAlignment.Stretch;
        var themes = Ui.Segments(EditorSetup.Themes.Select(theme =>
        {
            var label = EditorSetup.ThemeLabel(theme);
            var item = new RadioButton
            {
                Tag = theme, GroupName = "WelcomeTheme", IsChecked = theme == selection.Theme,
                Content = Ui.Row(8, new Border
                {
                    Width = 14, Height = 14, CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(1), BorderBrush = Palette.Secondary,
                    Background = new SolidColorBrush(Color.Parse(theme == EditorTheme.Classic ? "#202122" : "#E7E8E9"))
                }, Ui.Label(Locale.T(label)))
            };
            Avalonia.Automation.AutomationProperties.SetName(item, Locale.T(label));
            item.IsCheckedChanged += (_, _) =>
            {
                if (item.IsChecked != true) return;
                selection = selection with { Theme = theme };
                (Application.Current as App)?.ApplyTheme(theme);
                RefreshPreview();
            };
            return item;
        }).ToArray());
        var choices = Ui.Column(20, Ui.Column(7, Heading("Language", 14), languages),
            Ui.Column(7, Heading("Interface theme", 14), themes), AccentOptions(), ToolOptions());
        choices.MaxWidth = 520;
        choices.VerticalAlignment = VerticalAlignment.Center;
        var previewCard = new Border { Child = workspacePreview, ClipToBounds = true, CornerRadius = Palette.SettingsCardRadius };
        previewCard.MaxWidth = 456;
        previewCard.HorizontalAlignment = HorizontalAlignment.Left;
        previewCard.VerticalAlignment = VerticalAlignment.Center;
        var setup = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("0.94*,1.06*"),
            ColumnSpacing = 24, Children = { choices, previewCard }
        };
        Grid.SetColumn(previewCard, 1);
        var content = Ui.Column(25, Heading("Set up your interface", 25), setup);
        content.Margin = new Thickness(34, 25, 34, 20);
        var skip = Ui.TextButton("Skip setup", () => Close(null));
        skip.Name = "WelcomeSkip";
        skip.Classes.Add("flat");
        var next = Ui.TextButton("Continue", () => Close(selection), accent: true);
        next.Name = "WelcomeNext";
        next.IsDefault = true;
        skip.MinHeight = next.MinHeight = 32;
        var footer = new Border
        {
            Background = Palette.SettingsSidebar, BorderBrush = Palette.SettingsLine, BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(34, 11), MinHeight = 62,
            Child = Columns("*,Auto", Caption("You can finish setup later in Settings."), Ui.Row(8, skip, next))
        };
        var dock = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(Scroll(content));
        Content = dock;
        RefreshPreview();
    }

    private Control AccentOptions() => AccentOptions(selection.Accent, key =>
    {
        selection = selection with { Accent = key };
        (Application.Current as App)?.ApplyTheme(selection.Theme, key);
        RefreshPreview();
    });

    internal static Control AccentOptions(string accent, Action<string> select)
    {
        var swatches = Ui.Row(14);
        var buttons = new List<Button>();
        foreach (var key in new[] { "neutral", "blue", "mint", "lilac", "terracotta" })
        {
            var button = Ui.TextButton("", () =>
            {
                select(key);
                foreach (var item in buttons) item.BorderThickness = new Thickness(item.Tag as string == key ? 2 : 0);
            });
            button.Name = "Accent_" + key;
            button.Tag = key;
            button.Content = new Border { Background = new SolidColorBrush(Palette.AccentColor(EditorTheme.Classic, key)),
                Width = 21, Height = 21, CornerRadius = Palette.Capsule,
                BorderBrush = Palette.SampleEdge, BorderThickness = new Thickness(key == "neutral" ? 1 : 0) };
            button.Width = button.Height = 32;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            button.Background = Brushes.Transparent;
            button.BorderBrush = Palette.Foreground;
            button.BorderThickness = new Thickness(accent == key ? 2 : 0);
            var label = Locale.T(key switch { "blue" => "Blue", "mint" => "Mint", "lilac" => "Lilac", "terracotta" => "Terracotta", _ => "Neutral" });
            Avalonia.Automation.AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, label);
            buttons.Add(button);
            swatches.Children.Add(button);
        }
        return Ui.Column(7, Heading("Accent color", 14), swatches);
    }

    private Control ToolOptions()
    {
        var choices = new List<RadioButton>();
        foreach (var value in Enum.GetValues<ToolPlacement>())
        {
            bool bottom = value == ToolPlacement.Bottom;
            var item = new RadioButton
            {
                Content = Locale.T(bottom ? "Below the canvas" : "At the left edge"), Tag = value,
                GroupName = "Tool placement", IsChecked = value == selection.Tools
            };
            item.IsCheckedChanged += (_, _) =>
            {
                if (item.IsChecked != true) return;
                selection = selection with { Tools = value };
                RefreshPreview();
            };
            choices.Add(item);
        }
        return Ui.Column(7, Heading("Tool placement", 14), Ui.Segments(choices.ToArray()));
    }

    private void RefreshPreview()
    {
        var side = selection.Tools == ToolPlacement.Side;
        var art = new DrawingGroup();
        var paper = new SolidColorBrush(Color.Parse("#F4EBD7"));
        var rust = new SolidColorBrush(Color.Parse("#DC6335"));
        var blue = new SolidColorBrush(Color.Parse("#28696B"));
        art.Children.Add(new GeometryDrawing { Brush = paper, Geometry = new RectangleGeometry(new Rect(0, 0, 174, 118)) });
        art.Children.Add(new GeometryDrawing { Brush = rust, Geometry = new EllipseGeometry(new Rect(95, 18, 58, 58)) });
        art.Children.Add(new GeometryDrawing { Brush = blue, Geometry = Avalonia.Media.Geometry.Parse("M0 66 L49 36 L174 105 V118 H0 Z") });
        if (preview.Parent is Panel previous) previous.Children.Remove(preview);
        preview.Source = new DrawingImage { Drawing = art };
        preview.Margin = new Thickness(12, 8, 12, side ? 8 : 42);
        var canvas = new Grid { Background = Palette.Pasteboard, Children = { preview } };
        var tools = new StackPanel
        {
            Spacing = 7, Orientation = side ? Orientation.Vertical : Orientation.Horizontal,
            Children =
            {
                Icons.Create(Icons.Move, 16, Palette.Accent), Icons.Create(Icons.Brush, 16),
                Icons.Create(Icons.Pen, 16), Icons.Create(Icons.Text, 16), Icons.Create(Icons.Zoom, 16),
                new Border { Background = Palette.SettingsFieldLine, Width = side ? 16 : 1, Height = side ? 1 : 16 },
                Icons.Create(Icons.Image, 16), Icons.Create(Icons.AiEdit, 16), Icons.Create(Icons.ChevronRight, 14)
            }
        };
        var strip = new Border
        {
            Background = Palette.Panel, Child = tools, Padding = new Thickness(8), CornerRadius = new CornerRadius(9),
            VerticalAlignment = side ? VerticalAlignment.Top : VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8)
        };
        if (!side) canvas.Children.Add(strip);

        var layers = Ui.Column(8);
        layers.Margin = new Thickness(7);
        layers.Children.Add(Heading("Layers", 13));
        foreach (var (color, title) in new[] { (rust, "Shape"), (blue, "Shape"), (paper, "Background") })
        {
            var thumb = new Border { Width = 19, Height = 19, Background = color, CornerRadius = new CornerRadius(4) };
            layers.Children.Add(Ui.Row(6, Icons.Create(Icons.Eye, 13), thumb, Caption(title)));
        }
        var fields = Ui.Column(9, Heading("Properties", 13), Caption("Size"), Caption("Fill"), Caption("Stroke"));
        fields.Margin = new Thickness(7);
        var sample = side
            ? Columns("34,100,*,100", strip, layers, canvas, fields)
            : Columns("106,*,106", layers, canvas, fields);
        sample.Width = 480;
        sample.Height = 270;
        sample.ColumnSpacing = 0;
        sample.Background = Palette.Panel;
        workspacePreview.Child = sample;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) Close(null);
    }
}
