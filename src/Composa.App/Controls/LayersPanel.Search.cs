using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Composa.Model;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    private readonly TextBox search = new() { PlaceholderText = Locale.T("Find layers / #tag"), MaxLength = 256, MinWidth = 0 };
    private readonly ComboBox searchKind = new() { ItemsSource = new[] { "All kinds", "Pixels", "Text", "Shapes", "Adjustments", "Smart Objects", "Groups" }.Select(Locale.T).ToArray(), SelectedIndex = 0, MinWidth = 0, Height = HeaderFieldHeight, FontSize = 12, Padding = new Thickness(8, 0), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock searchStatus = new() { Foreground = Palette.Secondary, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private Button resetEmptyFilter = null!;
    private HashSet<(Guid? Board, Guid Layer)>? filterRows;
    private int filterMatchCount;
    private bool restoringFilter;
    private sealed record Filter(string? Query, int Kind);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Composa.Editing.EditorSession, Filter> filters = new();
    private readonly Grid soloRow = new() { ColumnDefinitions = new("*,Auto"), IsVisible = false, Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBlock soloLabel = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
    private Action? fitSearch;
    private bool expanded;

    private void SaveFilter()
    {
        if (session == null) return;
        filters.Remove(session);
        if (IsFiltering) filters.Add(session, new(search.Text, searchKind.SelectedIndex));
    }

    private void RestoreFilter()
    {
        Filter? filter = null;
        if (session != null) filters.TryGetValue(session, out filter);
        expanded = false;
        restoringFilter = true;
        try
        {
            search.Text = filter?.Query ?? "";
            searchKind.SelectedIndex = filter?.Kind ?? 0;
        }
        finally { restoringFilter = false; }
        fitSearch?.Invoke();
    }

    private void RefreshSolo()
    {
        var isolated = session?.SoloLayerId is { } id ? session.Document.Find(id) : null;
        soloRow.IsVisible = isolated != null;
        if (isolated == null) return;
        soloLabel.Text = Locale.T("Solo preview") + " · " + isolated.Name;
        ToolTip.SetTip(soloLabel, soloLabel.Text);
    }
    private bool IsFiltering => !string.IsNullOrWhiteSpace(search.Text) || searchKind.SelectedIndex > 0;

    private void AddSearchHeader(Grid header)
    {
        var queryRow = new Grid { Margin = new Thickness(0, 6, 0, 0), Height = HeaderFieldHeight };
        search.MinHeight = search.Height = HeaderFieldHeight;
        search.FontSize = 12;
        search.VerticalContentAlignment = VerticalAlignment.Center;
        search.Padding = new Thickness(8, 0, 25, 0);
        var clear = Ui.IconButton(Icons.Close, "Clear layer filters", () => { search.Text = ""; searchKind.SelectedIndex = 0; }, 11);
        clear.Name = "ClearLayerFilter";
        clear.Width = 24; clear.MinWidth = 0; clear.Height = HeaderFieldHeight;
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.VerticalContentAlignment = VerticalAlignment.Center;
        clear.HorizontalContentAlignment = HorizontalAlignment.Center;
        clear.Padding = new Thickness(0);
        DockRow.SupportingAction(clear, Palette.Weak);
        Locale.Tip(clear, "Clear layer filters (Escape)");
        queryRow.Children.Add(search); queryRow.Children.Add(clear);
        Locale.Tip(search, "Words match layer names and tags. #tag matches an exact tag. All words must match. Escape clears. Reordering is available after clearing the filter.");
        Grid.SetRow(queryRow, 2); header.Children.Add(queryRow);
        Grid.SetRow(searchKind, 2); Grid.SetColumn(searchKind, 1);
        searchKind.Margin = new Thickness(0, 6, 0, 0); header.Children.Add(searchKind);
        Grid.SetRow(searchStatus, 3); Grid.SetColumnSpan(searchStatus, 2); searchStatus.Margin = new Thickness(0, 4, 0, 0); header.Children.Add(searchStatus);
        var openSearch = Ui.IconButton(Icons.Zoom, "Find and filter layers", () => { });
        openSearch.HorizontalAlignment = HorizontalAlignment.Right;
        openSearch.Height = openSearch.Width = HeaderFieldHeight;
        openSearch.MinHeight = openSearch.MinWidth = 0;
        openSearch.Padding = default;
        DockRow.SupportingAction(openSearch, Palette.Secondary);
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(openSearch, 2);
        Grid.SetRow(openSearch, 1);
        header.Children.Add(openSearch);
        var exitSolo = Ui.TextButton("Exit solo", () =>
        {
            if (session == null) return;
            session.SoloLayerId = null;
            session.InvalidateAll();
            RefreshSolo();
        });
        exitSolo.Name = "ExitSolo";
        Grid.SetColumn(exitSolo, 1);
        soloRow.Children.Add(soloLabel);
        soloRow.Children.Add(exitSolo);
        Grid.SetColumnSpan(soloRow, 2);
        header.Children.Add(soloRow);
        void FitSearch()
        {
            queryRow.IsVisible = expanded || IsFiltering;
            searchKind.IsVisible = queryRow.IsVisible;
            openSearch.IsVisible = !queryRow.IsVisible;
            header.ColumnDefinitions[2].Width = openSearch.IsVisible ? GridLength.Auto : new GridLength(0);
            clear.IsVisible = queryRow.IsVisible;
            search.Padding = new Thickness(8, 0, clear.IsVisible ? 25 : 8, 0);
        }
        resetEmptyFilter = Ui.TextButton("Clear layer filters", () =>
        {
            expanded = false;
            search.Text = "";
            searchKind.SelectedIndex = 0;
            FitSearch();
        });
        resetEmptyFilter.Name = "ResetEmptyLayerFilter";
        resetEmptyFilter.IsVisible = false;
        resetEmptyFilter.VerticalAlignment = VerticalAlignment.Top;
        resetEmptyFilter.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetRow(resetEmptyFilter, 1);
        fitSearch = FitSearch;
        openSearch.Click += (_, _) => { expanded = true; FitSearch(); search.Focus(); };
        clear.Click += (_, _) => { expanded = false; FitSearch(); };
        FitSearch();
        void QueryChanged()
        {
            if (restoringFilter) return;
            FitSearch();
            Rebuild();
        }
        search.TextChanged += (_, _) => QueryChanged();
        searchKind.SelectionChanged += (_, _) => QueryChanged();
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            search.Text = ""; searchKind.SelectedIndex = 0; expanded = false; FitSearch(); e.Handled = true;
        };
    }

    private void PrepareFilter()
    {
        filterRows = null; searchStatus.IsVisible = IsFiltering;
        resetEmptyFilter.IsVisible = false;
        if (!IsFiltering || session == null) { searchStatus.Text = ""; return; }
        var words = (search.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool Match(Layer layer) => KindMatches(layer) && words.All(word => word.StartsWith('#')
            ? word.Length > 1 && layer.Tags.Contains(word[1..], StringComparer.OrdinalIgnoreCase)
            : layer.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || layer.Tags.Any(tag => tag.Contains(word, StringComparison.OrdinalIgnoreCase)));
        filterRows = [];
        filterMatchCount = 0;
        bool IncludeMatches(Layer layer, Guid? board)
        {
            var included = Match(layer);
            if (included) filterMatchCount++;
            foreach (var child in layer.Children) included |= IncludeMatches(child, board);
            if (included) filterRows.Add((board, layer.Id));
            return included;
        }
        if (session.ActiveArtboard == null)
            foreach (var root in session.Document.Layers) IncludeMatches(root, null);
        else
            foreach (var board in session.Artboards.Concat(session.Pasteboards))
                foreach (var root in board.Contents.Layers) IncludeMatches(root, board.Id);
        resetEmptyFilter.IsVisible = filterMatchCount == 0;
        RefreshFilterStatus();
        EndRowDrag();
    }

    private void RefreshFilterStatus()
    {
        if (filterRows == null || session == null) return;
        var board = session.ActiveArtboard?.Id;
        var outside = session.Document.SelectedLayerIds.Count(id => !filterRows.Contains((board, id)));
        searchStatus.Text = Locale.Message($"{filterMatchCount} match{(filterMatchCount == 1 ? "" : "es")}" +
            (outside > 0 ? $" · {outside} selected outside filter" : "") + " · Clear to reorder");
    }

    private bool KindMatches(Layer layer) => searchKind.SelectedIndex switch
    {
        1 => !layer.IsGroup && !layer.IsAdjustment && layer.Text == null && layer.Shape == null && !layer.IsSmartObject,
        2 => layer.Text != null,
        3 => layer.Shape != null,
        4 => layer.IsAdjustment,
        5 => layer.IsSmartObject,
        6 => layer.IsGroup,
        _ => true
    };
}
