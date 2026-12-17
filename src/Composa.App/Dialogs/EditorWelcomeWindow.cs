using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed class EditorWelcomeWindow : Window
{
    internal enum ToolPlacement { Bottom, Side }
    internal sealed record Choice(EditorTheme Theme, string Language, ToolPlacement Tools);

    private readonly Image preview = new() { Stretch = Stretch.Uniform, Name = "WelcomePreview", Width = 174, Height = 118 };
    private readonly Viewbox workspacePreview = new() { Stretch = Stretch.Uniform, MaxHeight = 270 };
    private Choice selection;

    internal EditorWelcomeWindow(Window owner, Choice initial)
    {
        selection = initial;
        Title = Locale.T("Initial setup");
        Icon = owner.Icon;
        Background = Palette.Window;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        var scale = screen?.Scaling ?? 1;
        Width = Math.Min(920, (screen?.WorkingArea.Width ?? 1280) / scale - 24);
        Height = Math.Min(417, (screen?.WorkingArea.Height ?? 800) / scale - 54);
        MinWidth = Math.Min(780, Width);
        MinHeight = Math.Min(390, Height);

        var languages = Ui.Combo(new[] { "en", "ru" }, selection.Language, code => code == "ru" ? "Русский" : "English", code =>
        {
            selection = selection with { Language = code };
            Locale.Apply(code, owner, this);
            RefreshPreview();
        }, double.NaN);
        var themes = Ui.Combo(Enum.GetValues<EditorTheme>(), selection.Theme, theme => Locale.T(EditorSetup.ThemeLabel(theme)), theme =>
        {
            selection = selection with { Theme = theme };
            (Application.Current as App)?.ApplyTheme(theme);
            RefreshPreview();
        }, double.NaN);
        languages.Name = "WelcomeLanguage";
        themes.Name = "WelcomeTheme";
        var languageAndTheme = Columns("*,*", Field("Language", languages), Field("Interface theme", themes));
        languageAndTheme.ColumnSpacing = 12;
        var choices = Ui.Column(15, languageAndTheme,
            ToolOptions());
        choices.MaxWidth = 520;
        choices.HorizontalAlignment = HorizontalAlignment.Left;
        var previewCard = Card(workspacePreview, 7);
        previewCard.MaxWidth = 456;
        previewCard.HorizontalAlignment = HorizontalAlignment.Left;
        previewCard.VerticalAlignment = VerticalAlignment.Top;
        var setup = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("0.94*,1.06*"),
            ColumnSpacing = 24, Children = { choices, previewCard }
        };
        Grid.SetColumn(previewCard, 1);
        var content = Ui.Column(18, Heading("Set up your interface", 25), setup);
        content.Margin = new Thickness(34, 25, 34, 20);
        var skip = Ui.TextButton("Skip setup", () => Close(null));
        skip.Name = "WelcomeSkip";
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

    private Control ToolOptions()
    {
        var choices = new List<RadioButton>();
        var descriptions = new List<Control>();
        foreach (var value in Enum.GetValues<ToolPlacement>())
        {
            bool bottom = value == ToolPlacement.Bottom;
            var item = new RadioButton
            {
                Content = Locale.T(bottom ? "Bottom edge" : "Side"), Tag = value,
                GroupName = "Tool placement", IsChecked = value == selection.Tools
            };
            var caption = Caption(bottom ? "Below the canvas" : "At the left edge");
            caption.TextWrapping = TextWrapping.Wrap;
            caption.TextAlignment = TextAlignment.Center;
            caption.VerticalAlignment = VerticalAlignment.Top;
            caption.Foreground = Palette.Secondary;
            caption.Margin = new Thickness(8, 2);
            caption.PointerPressed += (_, args) =>
            {
                if (args.GetCurrentPoint(caption).Properties.IsLeftButtonPressed) item.IsChecked = true;
            };
            item.IsCheckedChanged += (_, _) =>
            {
                if (item.IsChecked != true) return;
                selection = selection with { Tools = value };
                RefreshPreview();
            };
            choices.Add(item);
            descriptions.Add(caption);
        }
        return Ui.Column(7, Heading("Tool placement", 14), Ui.Segments(choices.ToArray()),
            Columns("*,*", descriptions.ToArray()));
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
            Spacing = 12, Orientation = side ? Orientation.Vertical : Orientation.Horizontal,
            Children =
            {
                Icons.Create(Icons.Move, 16, Palette.Accent), Icons.Create(Icons.Brush, 16),
                Icons.Create(Icons.Pen, 16), Icons.Create(Icons.Text, 16), Icons.Create(Icons.Zoom, 16)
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
        var rail = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.Divider, BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(6, 10), Child = Ui.Column(0, Icons.Create(Icons.AiMark, 16))
        };
        var sample = side
            ? Columns("34,100,*,28,100", strip, layers, canvas, rail, fields)
            : Columns("106,*,28,106", layers, canvas, rail, fields);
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
