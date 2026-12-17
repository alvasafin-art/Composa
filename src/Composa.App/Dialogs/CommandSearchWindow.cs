using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Styling;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Composa.App.Dialogs;

/// <summary>Searches the actual command registry, including scripts and rebound shortcuts. Commands are
/// returned to the window for its normal guard/execute path; looking for one is never an edit.</summary>
public sealed class CommandSearchWindow : StudioWindow
{
    private readonly TextBox query = new() { Name = "CommandQuery", PlaceholderText = Locale.T("Type a command, tool or menu name…"), MaxLength = 256 };
    private readonly ListBox results = new() { Name = "CommandResults", Height = 350, Background = Brushes.Transparent };
    private readonly TextBlock status = Ui.Label("", Palette.Secondary);
    private readonly IReadOnlyList<Shortcut> commands;
    private readonly Func<Shortcut, bool> canRun;
    private readonly Func<Shortcut, string> reason;

    private readonly StackPanel filters = Ui.Row(4);
    private string scope = "All";

    public CommandSearchWindow(IReadOnlyList<Shortcut> commands, Func<Shortcut, bool> canRun, Func<Shortcut, string> reason, bool toolsOnly = false)
    {
        this.commands = commands.Where(c => !c.Hidden).ToArray(); this.canRun = canRun; this.reason = reason;
        results.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.CornerRadiusProperty, Palette.FieldRadius) }
        });
        // The default selection blends the accent into the surface, washing out
        // the independently coloured command path and keyboard shortcut.
        results.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Palette.Hover) }
        });
        results.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Palette.Selected) }
        });
        query.Height = 34;
        query.CornerRadius = Palette.FieldRadius;
        query.Padding = new Thickness(10, 5);
        status.TextWrapping = TextWrapping.Wrap;
        scope = toolsOnly ? "Tools" : "All";
        foreach (var kind in new[] { "All", "Tools", "Commands", "Properties" })
        {
            var button = Ui.TextButton(kind, () =>
            {
                scope = kind;
                Rebuild();
                query.Focus();
            });
            button.Tag = kind;
            button.MinWidth = 0;
            button.Height = 28;
            button.CornerRadius = Palette.FieldRadius;
            button.Padding = Palette.CompactCapsulePadding;
            filters.Children.Add(button);
        }
        Title = Locale.T(toolsOnly ? "All tools" : "Find Command"); Width = 560; SizeToContent = SizeToContent.Height; CanResize = false; ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 10, Children = { query, filters, results, status, Ui.Label(Locale.T("↑ ↓ to choose · Enter to run · Esc to close"), Palette.Secondary) } };
        query.TextChanged += (_, _) => Rebuild();
        results.SelectionChanged += (_, _) => RefreshStatus();
        results.Tapped += (_, e) =>
        {
            if (e.Source is not Control source) return;
            var row = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
            if (row?.Tag is not Shortcut) return;
            results.SelectedItem = row;
            RunSelected();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(null); e.Handled = true; }
            else if (e.Key == Key.Enter) { RunSelected(); e.Handled = true; }
            else if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown)
            {
                var move = e.Key switch { Key.Up => -1, Key.Down => 1, Key.PageUp => -8, _ => 8 };
                if (results.ItemCount > 0) { results.SelectedIndex = Math.Clamp(results.SelectedIndex + move, 0, results.ItemCount - 1); results.ScrollIntoView(results.SelectedItem!); }
                e.Handled = true;
            }
            // Printable keys remain unhandled for X11 text input.
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            if (Owner is Window owner)
            {
                Width = Math.Clamp(owner.ClientSize.Width - 36, 320, 560);
                results.MaxHeight = Math.Clamp(owner.ClientSize.Height - 200, 90, 350);
                var origin = owner.PointToScreen(new Point((owner.ClientSize.Width - Width) / 2, Math.Clamp(owner.ClientSize.Height / 6, 12, 100)));
                Position = origin;
            }
            query.Focus();
        }; Rebuild();
    }

    private static string DisplayTitle(Shortcut c) => c.SearchIcon != null || c.Group == "Properties" || c.Id.StartsWith("Smart Filter: ", StringComparison.Ordinal) ? Locale.T(c.Title)
        : c.Id.StartsWith("automation:", StringComparison.Ordinal) ? c.Title
        : (Locale.Language == "ru" || c.Id is "Undo" or "Redo" or "Clear") ? (c.Item?.Header as string ?? Locale.T(c.Title)).TrimEnd('…') : c.Id;
    private static string PathFor(Shortcut c)
    {
        if (c.SearchIcon != null) return Locale.T("Tools") + " › " + Locale.T(c.Group);
        if (c.Item == null) return Locale.T(c.Group);
        var path = c.Item.GetLogicalAncestors().OfType<MenuItem>().Reverse().Select(m => (m.Header as string ?? "").Replace("_", "")).Where(s => s.Length > 0).ToArray();
        return path.Length == 0 ? c.Group : string.Join(" › ", path);
    }
    private static string Aliases(Shortcut c) => c.Title switch
    {
        "Remove Background" => "убрать фон вырезать фон удалить фон обтравка transparent background",
        "Replace Background" or "Change Background" => "поменять заменить фон замена фона",
        "Content-Aware Fill" => "убрать зерно удалить лишнее восстановить заполнить с учетом содержимого",
        "Generative Fill" => "заменить по описанию дорисовать генеративная заливка",
        "Gaussian Blur" => "размыть размытие по гауссу",
        "Add Layer Mask" => "создать маску из выделения добавить маску",
        _ => ""
    };

    private bool InScope(Shortcut c) => scope switch
    {
        "Tools" => c.SearchIcon != null,
        "Properties" => c.Group == "Properties",
        "Commands" => c.SearchIcon == null && c.Group != "Properties",
        _ => true
    };

    private void Rebuild()
    {
        var words = (query.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries); var text = query.Text?.Trim() ?? "";
        foreach (var button in filters.Children.OfType<Button>())
        {
            bool selected = Equals(button.Tag, scope);
            button.Background = selected ? Palette.Selected : Brushes.Transparent;
            button.Foreground = selected ? Palette.Foreground : Palette.Secondary;
        }
        query.PlaceholderText = Locale.T(scope == "Tools" ? "Find a tool…" : "Type a command, tool or menu name…");
        var matching = commands.Where(InScope).Select(c => new { Command = c, Title = DisplayTitle(c), Path = PathFor(c) })
            .Where(c => words.All(word => (c.Title + " " + c.Command.Title + " " + c.Path + " " + c.Command.SearchTerms + " " + Aliases(c.Command)).Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.Title.Equals(text, StringComparison.OrdinalIgnoreCase) ? 0 : c.Title.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(c => text.Length > 0 && c.Command.Group == "Properties" && canRun(c.Command) ? 0 : 1)
            .ThenBy(c => scope == "Tools" && text.Length == 0 ? c.Path : "")
            .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        results.Items.Clear();
        foreach (var row in matching)
        {
            var enabled = canRun(row.Command); var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 1), Opacity = enabled ? 1 : .58 };
            var title = Ui.Label((row.Command.Item?.IsChecked == true ? "✓  " : "") + row.Title); title.TextTrimming = TextTrimming.CharacterEllipsis;
            var path = Ui.Label(row.Path, Palette.Secondary); path.FontSize = UiTypography.Caption; path.TextTrimming = TextTrimming.CharacterEllipsis;
            var details = new StackPanel { Spacing = 2, Children = { title, path } };
            if (row.Command.SearchIcon is { } icon)
            {
                var tool = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*") };
                var glyph = Icons.Create(icon, 18, Palette.IconForeground);
                glyph.HorizontalAlignment = HorizontalAlignment.Left;
                tool.Children.Add(glyph);
                Grid.SetColumn(details, 1);
                tool.Children.Add(details);
                body.Children.Add(tool);
            }
            else body.Children.Add(details);
            if (row.Command.Gesture != null) { var key = Ui.Label(Shortcut.Label(row.Command.Gesture), Palette.Secondary, 12); key.Margin = new Thickness(12, 0, 0, 0); key.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(key, 1); body.Children.Add(key); }
            results.Items.Add(new ListBoxItem
            {
                Content = body, Tag = row.Command, CornerRadius = Palette.FieldRadius, ClipToBounds = true,
                Padding = new Thickness(5, 1), Height = 41, MinHeight = 0, Margin = new Thickness(0, 1)
            });
        }
        results.SelectedIndex = matching.Length > 0 ? 0 : -1;
        results.Height = Math.Clamp(matching.Length * 43 + 4, 90, 350);
        if (matching.Length > 0) results.ScrollIntoView(0);
        RefreshStatus();
    }
    private void RefreshStatus()
    { status.Text = Locale.Message(results.SelectedItem is ListBoxItem { Tag: Shortcut c } && !canRun(c) ? reason(c) : results.ItemCount == 0 ? "No matching commands" : $"{results.ItemCount} commands"); }
    private void RunSelected()
    { if (results.SelectedItem is not ListBoxItem { Tag: Shortcut command }) return; if (!canRun(command)) { RefreshStatus(); return; } Close(command); }
}
