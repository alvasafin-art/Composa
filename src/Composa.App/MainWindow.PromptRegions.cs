using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly StackPanel promptRegionList = new() { Spacing = 3, IsVisible = false };
    private EditorSession? regionOwner;
    private PromptRegion[] listedRegions = [];
    private readonly Dictionary<int, TextBlock> regionPromptLabels = [];
    private RegionEditor? dockRegionEditor, canvasRegionEditor;
    private Action<bool>? finishDockRegionEdit;
    private Button? allRegionsVisibility;
    private readonly Canvas regionCardLayer = new() { ClipToBounds = true };
    private Action<bool>? finishRegionCard;

    private static Border RegionNumber(PromptRegion region)
    {
        var c = region.Ink.Color;
        var text = Ui.Label(region.Number.ToString(), c.Red + c.Green > 320 ? Brushes.Black : Brushes.White, 11, FontWeight.SemiBold);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        return new Border { Child = text, MinWidth = 18, Height = 18, CornerRadius = new(3),
            VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromRgb(c.Red,c.Green,c.Blue)) };
    }

    private void RefreshPromptRegions()
    {
        var regions = session?.Document.PromptRegions;
        if (ReferenceEquals(session,regionOwner) && (regions == null || listedRegions.SequenceEqual(regions))) return;
        if (ReferenceEquals(session, regionOwner) && regions != null && listedRegions.Length == regions.Count &&
            listedRegions.Zip(regions).All(pair => pair.First.Number == pair.Second.Number && pair.First.Enabled == pair.Second.Enabled))
        {
            // Keep other controls under the pointer in place while finishing an inline text edit.
            foreach (var region in regions) regionPromptLabels[region.Number].Text = RegionPromptLabel(region);
            listedRegions = regions.ToArray();
            return;
        }
        finishDockRegionEdit?.Invoke(ReferenceEquals(session, regionOwner));
        if (!ReferenceEquals(session, regionOwner)) finishRegionCard?.Invoke(false);
        regionOwner = session;
        listedRegions = regions?.ToArray() ?? [];
        promptRegionList.Children.Clear();
        regionPromptLabels.Clear();
        allRegionsVisibility = null;
        promptRegionList.IsVisible = listedRegions.Length > 0;
        if (session is not { } owner || !promptRegionList.IsVisible) return;
        allRegionsVisibility = RegionAction(Icons.Eye, "Hide all regions", TogglePromptRegions);
        allRegionsVisibility.Name = "ToggleAllPromptRegions";
        UpdatePromptRegionVisibility();
        var deleteAll = RegionAction(Icons.Trash, "Delete all regions", owner.DeleteAllPromptRegions);
        deleteAll.Name = "DeleteAllPromptRegions";
        var header = new Grid { ColumnDefinitions = new("*,Auto") };
        var title = Ui.Label(Locale.T("Regions"), weight: FontWeight.SemiBold);
        title.Margin = new Thickness(5, 0, 0, 0);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        AddAt(header, Ui.Row(2, allRegionsVisibility, deleteAll), 1);
        promptRegionList.Children.Add(header);
        foreach (var region in listedRegions)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto") };
            var group = Ui.Column(5, row);
            var card = new Border { Child = group, CornerRadius = new(8), Padding = new Thickness(5, 3, 0, 3) };
            PromptRegion? Current() => owner.Document.PromptRegions.Find(r => r.Number == region.Number);
            var eye = RegionAction(region.Enabled ? Icons.Eye : Icons.EyeOff, region.Enabled ? "Disable region" : "Enable region",
                () => { if (Current() is { } current) owner.ChangePromptRegion(current with { Enabled = !current.Enabled }); });
            eye.Name = "RegionEye" + region.Number;
            var badge = RegionNumber(region);
            var label = Ui.Label(RegionPromptLabel(region), size: 12);
            regionPromptLabels.Add(region.Number, label);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.LineHeight = 18;
            var line = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 7 };
            line.Children.Add(badge);
            AddAt(line, label, 1);
            var cell = new Button
            {
                Name = "RegionPrompt" + region.Number, Content = line, Classes = { "flat" }, Padding = new Thickness(0, 0, 4, 0),
                MinHeight = 22, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(cell, Locale.T("Edit AI region") + " " + region.Number);
            cell.Click += (_, _) =>
            {
                if (group.Children.Count > 1 || Current() is not { } current) return;
                finishDockRegionEdit?.Invoke(true);
                var editor = new RegionEditor(this, current, floating: false);
                dockRegionEditor = editor;
                UpdateRegionListHeight();
                var input = editor.Input;
                input.MinHeight = 48;
                input.MaxHeight = 88;
                input.Background = Palette.FieldEditing;
                editor.Body.Margin = new Thickness(0, 0, 5, 3);
                card.Background = Palette.Field;
                group.Children.Add(editor.Body);
                bool settled = false;
                void Finish(bool save)
                {
                    if (settled) return;
                    settled = true;
                    dockRegionEditor = null;
                    UpdateRegionListHeight();
                    finishDockRegionEdit = null;
                    group.Children.Remove(editor.Body);
                    card.Background = Brushes.Transparent;
                    if (save) SaveRegionPrompt(owner, editor.Value);
                }
                finishDockRegionEdit = Finish;
                editor.Watch(Finish);
                input.Focus();
                input.SelectAll();
                editor.Body.BringIntoView();
            };
            row.Children.Add(cell);
            AddAt(row, Ui.Row(2, eye, RegionAction(Icons.Trash, "Delete region", () => owner.DeletePromptRegion(region.Number))), 1);
            promptRegionList.Children.Add(card);
        }
    }

    private static string RegionPromptLabel(PromptRegion region) =>
        region.Prompt.Length > 0 ? region.Prompt : Locale.T("Region prompt");

    private void CommitRegionPromptOutside(Visual? source)
    {
        if (dockRegionEditor is { } dockEditor && !dockEditor.Contains(source)) finishDockRegionEdit?.Invoke(true);
        if (canvasRegionEditor is { } cardEditor && !cardEditor.Contains(source)) finishRegionCard?.Invoke(true);
    }

    private static TextBox RegionTextBox(PromptRegion r) => new()
    {
        Name = "RegionPromptInput", Text = r.Prompt, PlaceholderText = Locale.T("Region prompt"),
        MaxLength = 8192, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6, 3)
    };

    private void TogglePromptRegions()
    {
        canvas.ShowPromptRegions = !canvas.ShowPromptRegions;
        UpdatePromptRegionVisibility();
        if (session?.Tool == Tool.PromptRegion) RebuildOptions();
    }

    private static Button RegionAction(Icons.Icon icon, string tip, Action click)
    {
        var button = Ui.IconButton(icon, tip, click, 14);
        button.Classes.Add("ai-panel-control");
        button.Width = 24;
        button.Height = 22;
        button.MinHeight = 0;
        button.VerticalAlignment = VerticalAlignment.Top;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Padding = new Thickness(4, 0);
        return button;
    }

    private void UpdatePromptRegionVisibility()
    {
        if (allRegionsVisibility is not { } button) return;
        button.Content = Icons.Create(canvas.ShowPromptRegions ? Icons.Eye : Icons.EyeOff, 14);
        var label = Locale.T(canvas.ShowPromptRegions ? "Hide all regions" : "Show all regions");
        Locale.Tip(button, label);
        AutomationProperties.SetName(button, label);
    }

    private void SaveRegionPrompt(EditorSession owner, PromptRegion original)
    {
        if (ReferenceEquals(owner, session) && owner.Document.PromptRegions.FirstOrDefault(r => r.Number == original.Number) is { } current)
            owner.ChangePromptRegion(current with { Prompt = original.Prompt, IsText = original.IsText, Flux = original.Flux });
    }

    private void OpenRegionPrompt(PromptRegion region, Point point)
    {
        if (session is not { } owner) return;
        finishRegionCard?.Invoke(true);
        var editor = new RegionEditor(this, region, floating: true);
        canvasRegionEditor = editor;
        var input = editor.Input;
        var body = Ui.Column(7, Ui.Row(7, RegionNumber(region), Ui.Label(Locale.T("Region prompt"), weight: FontWeight.SemiBold)), editor.Body);
        var card = new Border { Background = Palette.Panel, BorderBrush = Palette.Edge, BorderThickness = new(1),
            CornerRadius = new(8), Width = Math.Min(344, canvas.Bounds.Width), Padding = new(12, 10, 12, 8), Child = body };
        void Position()
        {
            card.Measure(new Size(card.Width, double.PositiveInfinity));
            var size = card.DesiredSize;
            Avalonia.Controls.Canvas.SetLeft(card, Math.Clamp(point.X, 0, Math.Max(0, canvas.Bounds.Width - size.Width)));
            var top = point.Y + size.Height + 5 <= canvas.Bounds.Height ? point.Y + 5 : point.Y - size.Height - 5;
            Avalonia.Controls.Canvas.SetTop(card, Math.Clamp(top, 0, Math.Max(0, canvas.Bounds.Height - size.Height)));
        }
        Position();
        card.SizeChanged += (_, _) => Position();
        regionCardLayer.Children.Add(card);

        bool closed = false;
        void Finish(bool save)
        {
            if (closed) return;
            closed = true;
            finishRegionCard = null;
            canvasRegionEditor = null;
            regionCardLayer.Children.Remove(card);
            if (save) SaveRegionPrompt(owner, editor.Value);
        }
        finishRegionCard = Finish;
        editor.Watch(Finish);
        Dispatcher.UIThread.Post(() => { if (!closed) { input.Focus(); input.SelectAll(); } });
    }
}
