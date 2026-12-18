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
using Composa.Rendering;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly StackPanel promptRegionList = new() { Spacing = 3, IsVisible = false };
    private EditorSession? regionOwner;
    private PromptRegion[] listedRegions = [];
    private readonly Dictionary<int, TextBlock> regionPromptLabels = [];
    private TextBox? dockRegionInput;
    private Border? editingRegionCard;
    private Action<bool>? finishDockRegionEdit;
    private Button? allRegionsVisibility;
    private readonly Canvas regionCardLayer = new() { ClipToBounds = true };
    private Action<bool>? finishRegionCard;
    private Border? openRegionCard;
    private RegionRoles listedRoles;
    private Guid[] listedRegionReferences = [];

    private enum RegionRoles { None, Ideogram, Flux }

    private RegionRoles ActiveRegionRoles()
    {
        var task = EditorTask;
        if (DirectImageFor(task) != null || PanelEngine(task) is not { } engine ||
            settings.RegionMode(engine.Id) != RegionDelivery.Coordinates ||
            aiTasks.ActiveWorkflow(task, engine, PanelUsesAssignedWorkflow(task)) != null) return RegionRoles.None;
        if (engine.Id == IdeogramWorkflow.EngineId && RegionPrompt.Supports(task)) return RegionRoles.Ideogram;
        if (engine.Id == Flux3Workflow.EngineId && task is AiTaskKind.ImageEdit or AiTaskKind.GenerativeFill) return RegionRoles.Flux;
        return RegionRoles.None;
    }

    private bool RegionReady(PromptRegion region) => listedRoles switch
    {
        RegionRoles.Ideogram when region.IsText => !string.IsNullOrWhiteSpace(region.Lettering),
        RegionRoles.Flux when region.Transfer => !string.IsNullOrWhiteSpace(region.Prompt) &&
            region.Source is { Valid: true } source && (source.Reference == null || listedRegionReferences.Contains(source.Reference.Value)),
        _ => !string.IsNullOrWhiteSpace(region.Prompt)
    };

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
        var roles = regions is { Count: > 0 } ? ActiveRegionRoles() : RegionRoles.None;
        var references = roles == RegionRoles.Flux ? aiReferences.Take(6).Select(item => item.Key).ToArray() : [];
        var sameControls = roles == listedRoles && listedRegionReferences.SequenceEqual(references);
        if (ReferenceEquals(session,regionOwner) && sameControls && (regions == null || listedRegions.SequenceEqual(regions))) return;
        if (ReferenceEquals(session, regionOwner) && sameControls && regions != null && listedRegions.Length == regions.Count &&
            listedRegions.Zip(regions).All(pair => (pair.First with { Prompt = pair.Second.Prompt, Left = pair.Second.Left, Top = pair.Second.Top,
                Right = pair.Second.Right, Bottom = pair.Second.Bottom }) == pair.Second))
        {
            // Keep other controls under the pointer in place while finishing an inline text edit.
            foreach (var region in regions) regionPromptLabels[region.Number].Text = RegionPromptLabel(region);
            listedRegions = regions.ToArray();
            return;
        }
        finishDockRegionEdit?.Invoke(ReferenceEquals(session, regionOwner));
        if (!ReferenceEquals(session, regionOwner) || !sameControls) finishRegionCard?.Invoke(false);
        listedRoles = roles;
        listedRegionReferences = references;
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
                var input = RegionTextBox(current);
                input.Margin = new Thickness(0, 0, 5, 3);
                input.MinHeight = 48;
                input.MaxHeight = 88;
                input.Background = Palette.FieldEditing;
                card.Background = Palette.Field;
                group.Children.Add(input);
                dockRegionInput = input;
                editingRegionCard = card;
                var draft = current;
                var roleHost = new ContentControl { Margin = new Thickness(0, 0, 5, 3) };
                void ShowRole() => roleHost.Content = RegionRoleControls(draft, roles, owner, change =>
                {
                    var updated = change(draft);
                    var redraw = RoleChanged(draft, updated);
                    draft = updated;
                    if (redraw)
                    {
                        ShowRole();
                        Dispatcher.UIThread.Post(() => { if (editingRegionCard == card) card.BringIntoView(); }, DispatcherPriority.Loaded);
                    }
                });
                if (roles != RegionRoles.None)
                {
                    ShowRole();
                    group.Children.Add(roleHost);
                }
                bool settled = false;
                void Finish(bool save)
                {
                    if (settled) return;
                    settled = true;
                    dockRegionInput = null;
                    editingRegionCard = null;
                    finishDockRegionEdit = null;
                    card.KeyDown -= FinishOnKey;
                    group.Children.Remove(input);
                    group.Children.Remove(roleHost);
                    card.Background = Brushes.Transparent;
                    if (save) SaveRegionPrompt(owner, draft, input.Text);
                }
                finishDockRegionEdit = Finish;
                if (roles == RegionRoles.None)
                {
                    input.KeyDown += FinishOnKey;
                    input.LostFocus += (_, _) => Finish(true);
                }
                else card.KeyDown += FinishOnKey;
                void FinishOnKey(object? sender, KeyEventArgs key)
                {
                    if (settled || key.Key is not (Key.Enter or Key.Escape)) return;
                    key.Handled = true;
                    Finish(key.Key == Key.Enter);
                    canvas.Focus();
                }
                input.Focus();
                input.SelectAll();
                if (roles == RegionRoles.None) input.BringIntoView();
                else card.BringIntoView();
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
        var dockEditor = listedRoles == RegionRoles.None ? (Visual?)dockRegionInput : editingRegionCard;
        if (dockEditor != null && source?.GetSelfAndVisualAncestors().Contains(dockEditor) != true)
            finishDockRegionEdit?.Invoke(true);
        if (openRegionCard is { } card && source?.GetSelfAndVisualAncestors().Contains(card) != true)
            finishRegionCard?.Invoke(true);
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

    private static bool RoleChanged(PromptRegion before, PromptRegion after) =>
        before.IsText != after.IsText || before.Transfer != after.Transfer || before.Source != after.Source;

    private void SaveRegionPrompt(EditorSession owner, PromptRegion draft, string? value)
    {
        if (ReferenceEquals(owner, session) && owner.Document.PromptRegions.Find(r => r.Number == draft.Number) is { } current)
            owner.ChangePromptRegion(current with { Prompt = value?.Trim() ?? "", IsText = draft.IsText,
                Lettering = draft.Lettering, Transfer = draft.Transfer, Source = draft.Source });
    }

    private void OpenRegionPrompt(PromptRegion region, Point point)
    {
        if (session is not { } owner) return;
        finishRegionCard?.Invoke(true);
        var input = RegionTextBox(region);
        var roles = ActiveRegionRoles();
        var draft = region;
        var footer = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 5 };
        var roleHost = new ContentControl();
        footer.Children.Add(roleHost);
        var keys = Ui.Label(Locale.T("Enter to save · Esc to cancel"), Palette.Secondary, 11);
        keys.VerticalAlignment = VerticalAlignment.Center;
        if (roles != RegionRoles.None) AddAt(footer, keys, 1);
        var extras = new ContentControl();
        void ShowRole()
        {
            if (roles == RegionRoles.None) return;
            var fields = RegionRoleControls(draft, roles, owner, change =>
            {
                var updated = change(draft);
                bool roleChanged = RoleChanged(draft, updated);
                draft = updated;
                if (roleChanged) ShowRole();
            }, compact: true);
            var roleRow = fields.Children[0];
            fields.Children.RemoveAt(0);
            roleHost.Content = roleRow;
            extras.Content = fields;
            extras.IsVisible = fields.Children.Count > 0;
        }
        ShowRole();
        var body = Ui.Column(6, Ui.Row(7, RegionNumber(region), Ui.Label(Locale.T("Region prompt"), weight: FontWeight.SemiBold)), input);
        if (roles == RegionRoles.None) body.Children.Add(keys);
        else
        {
            body.Children.Add(extras);
            body.Children.Add(footer);
        }
        var card = new Border { Background = Palette.Panel, BorderBrush = Palette.Edge, BorderThickness = new(1),
            CornerRadius = new(5), Width = Math.Min(310, canvas.Bounds.Width), Padding = new(10), Child = body };
        card.Measure(new Size(card.Width, double.PositiveInfinity));
        var size = card.DesiredSize;
        Avalonia.Controls.Canvas.SetLeft(card, Math.Clamp(point.X, 0, Math.Max(0, canvas.Bounds.Width - size.Width)));
        var top = point.Y + size.Height + 5 <= canvas.Bounds.Height ? point.Y + 5 : point.Y - size.Height - 5;
        Avalonia.Controls.Canvas.SetTop(card, Math.Clamp(top, 0, Math.Max(0, canvas.Bounds.Height - size.Height)));
        regionCardLayer.Children.Add(card);
        openRegionCard = card;

        bool closed = false;
        void Finish(bool save)
        {
            if (closed) return;
            closed = true;
            finishRegionCard = null;
            openRegionCard = null;
            regionCardLayer.Children.Remove(card);
            if (save) SaveRegionPrompt(owner, draft, input.Text);
        }
        finishRegionCard = Finish;
        if (roles == RegionRoles.None) input.LostFocus += (_, _) => Finish(true);
        card.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            Finish(e.Key == Key.Enter);
            canvas.Focus();
        };
        Dispatcher.UIThread.Post(() => { if (!closed) { input.Focus(); input.SelectAll(); } });
    }
}
