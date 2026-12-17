using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using Composa.Text;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private static readonly (StyleFields Field, string Caption)[] RevertibleStyleFields =
    [
        (StyleFields.Typeface, "Typeface"), (StyleFields.Size, "Font size"), (StyleFields.Color, "Text Color"),
        (StyleFields.Tracking, "Letter spacing"), (StyleFields.Leading, "Line height"), (StyleFields.ParagraphSpacing, "Paragraph spacing"),
        (StyleFields.Opacity, "Opacity"), (StyleFields.Fill, "Fill"), (StyleFields.FillVisible, "Show fill"),
        (StyleFields.Stroke, "Stroke"), (StyleFields.StrokeVisible, "Show stroke"), (StyleFields.StrokeWidth, "Stroke width"),
        .. Enum.GetValues<LayerEffectKind>().Select(kind => (AppearanceStyleDefinition.EffectField(kind), LayerEffects.DisplayName(kind)))
    ];

    private static readonly Icons.Icon StyleSwatches = new(
        "M5 3H8Q10 3 10 5V8Q10 10 8 10H5Q3 10 3 8V5Q3 3 5 3Z " +
        "M16 3H19Q21 3 21 5V8Q21 10 19 10H16Q14 10 14 8V5Q14 3 16 3Z " +
        "M5 14H8Q10 14 10 16V19Q10 21 8 21H5Q3 21 3 19V16Q3 14 5 14Z " +
        "M16 14H19Q21 14 21 16V19Q21 21 19 21H16Q14 21 14 19V16Q14 14 16 14Z");

    private static Button StyleLibraryButton(string title) =>
        StyleIcon(StyleSwatches, title, () => { });

    private static readonly Icons.Icon EditStyleIcon = new("M4 16L16 4Q17 3 18 4L20 6Q21 7 20 8L8 20L3 21ZM14 6L18 10");

    private static Button StyleIcon(Icons.Icon icon, string title, Action click, double size = 16)
    {
        var button = Ui.IconButton(icon, title, click, size);
        button.Width = button.Height = 28;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = default;
        button.CornerRadius = Palette.FieldRadius;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        return button;
    }

    private Control StylePicker(EditorSession source, Func<Layer?> current, LayerStyleKind kind)
    {
        var owner = new WeakReference<EditorSession>(source);
        bool text = kind == LayerStyleKind.Text;
        var title = text ? "Text styles" : "Appearance styles";
        var picker = StyleLibraryButton(title);
        picker.Name = text ? "SharedTextStylePicker" : "SharedAppearanceStylePicker";
        picker.Click += (_, _) =>
        {
            if (owner.TryGetTarget(out var target) && session == target && current() is { } layer)
                ShowStyleLibrary(picker, target, current, layer, kind, title);
        };
        var label = PaintLayout.Caption("");
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.MaxLines = 1;
        var status = PaintLayout.Caption("•");
        status.Name = text ? "TextStyleOverrides" : "AppearanceStyleOverrides";
        var linked = new Button
        {
            Classes = { "flat" }, Padding = new Thickness(4, 0), Height = 28, MinHeight = 0, MinWidth = 0,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = PaintLayout.Columns("*,Auto", 3, label, status)
        };
        linked.Click += (_, _) =>
        {
            if (owner.TryGetTarget(out var target) && current() is { } layer && target.LinkedStyle(layer, kind) is { } style)
                _ = EditSharedStyle(picker, target, layer, style);
        };
        void Refresh()
        {
            if (!owner.TryGetTarget(out var target) || current() is not { } layer) return;
            var style = target.LinkedStyle(layer, kind);
            label.Text = style?.Name;
            linked.IsVisible = style != null;
            AutomationProperties.SetName(linked, Locale.T("Edit Style…") + " " + style?.Name);
            var overrides = target.StyleOverrides(layer, kind);
            status.IsVisible = overrides != 0;
            ToolTip.SetTip(linked, overrides == 0 ? style?.Name : Locale.T("Local Style Overrides") + "\n" +
                string.Join(", ", RevertibleStyleFields.Where(entry => overrides.HasFlag(entry.Field)).Select(entry => Locale.T(entry.Caption))));
            picker.IsEnabled = target.CanEditLayerStyle(layer, kind) || target.Document.Styles.Values.Any(item => item.Kind == kind);
        }
        refreshOptions += Refresh;
        Refresh();
        var group = PaintLayout.Columns("*,Auto", 0, linked, picker);
        group.MaxWidth = 136;
        group.HorizontalAlignment = HorizontalAlignment.Right;
        return group;
    }

    private void ShowStyleLibrary(Button anchor, EditorSession target, Func<Layer?> current, Layer layer, LayerStyleKind kind, string title)
    {
        var owner = new WeakReference<EditorSession>(target);
        var active = target.LinkedStyle(layer, kind);
        var applicable = kind == LayerStyleKind.Text ? StyleFields.Text : AppearanceStyleDefinition.From(layer).Fields;
        var available = target.Document.Styles.Values
            .Where(style => style.Kind == kind && ((style.Fields & ~applicable) == 0 || style.Id == active?.Id))
            .OrderBy(style => style.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var more = StyleActions(anchor, owner, current, kind);
        var add = StyleIcon(Icons.Plus, "Save as Style…", () =>
        {
            CloseInspectorPopup();
            if (owner.TryGetTarget(out var editor) && current() is { } live) _ = SaveStyle(editor, live, kind);
        });
        add.IsEnabled = target.CanEditLayerStyle(layer, kind);
        var head = PaintLayout.Columns("*,Auto,Auto,Auto", 2, Ui.Label(Locale.T(title), weight: FontWeight.SemiBold),
            more, add, StyleIcon(Icons.Close, "Close", CloseInspectorPopup));
        var search = new TextBox
        {
            Name = "StyleSearch", PlaceholderText = Locale.T("Search styles"), MaxLength = LayerStyleDefinition.MaxNameLength,
            Height = 30, MinHeight = 0, Padding = new Thickness(8, 0), VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = Palette.FieldRadius
        };
        AutomationProperties.SetName(search, Locale.T("Search styles"));
        var list = new ListBox
        {
            Name = "DocumentStyles", MaxHeight = 320, Background = Brushes.Transparent, BorderThickness = default,
            ItemTemplate = StyleTemplate(owner, new WeakReference<Button>(anchor), current, active?.Id)
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var caption = PaintLayout.Caption(Locale.T("In this document"));
        void Filter()
        {
            var query = search.Text?.Trim() ?? "";
            var matches = available.Where(s => s.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.ItemsSource = matches;
            list.IsVisible = matches.Length > 0;
            caption.Text = Locale.T(matches.Length > 0 ? "In this document" : "No styles found");
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        var body = Ui.Column(10, head, search, caption, list);
        if (active != null && target.CanEditLayerStyle(layer, kind))
            body.Children.Add(Ui.TextButton("Unlink Style", () =>
            {
                CloseInspectorPopup();
                if (owner.TryGetTarget(out var editor) && session == editor && current() is { } live && editor.LinkedStyle(live, kind) == active)
                    editor.UnlinkLayerStyle(live, kind);
            }));
        ShowInspectorPopup(anchor, body, 304, () => { if (more.ContextMenu?.IsOpen == true) more.ContextMenu.Close(); });
        Dispatcher.UIThread.Post(() => { if (InspectorPopupContent == body) search.Focus(); }, DispatcherPriority.Loaded);
    }

    // A detached item template can survive after its tab has been closed. Resolve the
    // session and layer lazily instead of keeping a document alive through the template.
    private FuncDataTemplate<LayerStyleDefinition> StyleTemplate(WeakReference<EditorSession> owner,
        WeakReference<Button> origin, Func<Layer?> current, Guid? active) => new((style, scope) =>
    {
        if (style == null || !owner.TryGetTarget(out var target) || current() is not { } layer) return new TextBlock();
        var content = BuildStyleChoice(target, style);
        var apply = new Button
        {
            Classes = { "flat" }, Name = "ApplyDocumentStyle", Tag = style.Id,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0, MinHeight = 0, Height = 32, Padding = new Thickness(4, 0), CornerRadius = Palette.FieldRadius,
            Content = style.Text is { } text ? PaintLayout.Columns("*,Auto", 6, content, PaintLayout.Caption($"{text.Size:0.##} " + Locale.T("px"))) : content,
            IsEnabled = target.CanEditLayerStyle(layer, style.Kind)
        };
        AutomationProperties.SetName(apply, style.Name);
        if (active == style.Id) apply.Background = Palette.Selected;
        apply.Click += (_, _) =>
        {
            CloseInspectorPopup();
            if (owner.TryGetTarget(out var live) && session == live && current() is { } selected &&
                live.Document.Styles.GetValueOrDefault(style.Id) == style)
            {
                if (style.Paint is { Stroke: false } paint && live.IsEditingText)
                    live.SetTextPaint(paint.Color, paint.Gradient);
                else live.ApplyLayerStyle(selected, style.Id, selectedPaint: true);
            }
        };
        var edit = StyleIcon(EditStyleIcon, "Edit Style…", () =>
        {
            if (owner.TryGetTarget(out var live) && current() is { } selected && origin.TryGetTarget(out var anchor))
                _ = EditSharedStyle(anchor, live, selected, style);
        });
        edit.Name = "EditDocumentStyle";
        AutomationProperties.SetName(edit, Locale.T("Edit Style…") + " " + style.Name);
        return PaintLayout.Columns("*,Auto", 3, apply, edit);
    }, supportsRecycling: false);

    private Button StyleActions(Button anchor, WeakReference<EditorSession> owner, Func<Layer?> current, LayerStyleKind kind)
    {
        var caption = kind switch
        {
            LayerStyleKind.Text => "Text style", LayerStyleKind.Fill => "Fill styles",
            LayerStyleKind.Stroke => "Stroke styles", _ => "Appearance style"
        };
        var menu = new ContextMenu();
        var more = Ui.IconButton(Icons.MoreActions, caption, () => { });
        more.Name = $"Shared{kind}StyleActions";
        more.ContextMenu = menu;
        more.Width = more.Height = 30;
        more.MinWidth = more.MinHeight = 0;
        more.CornerRadius = Palette.FieldRadius;
        more.VerticalAlignment = VerticalAlignment.Bottom;
        more.Click += (_, _) =>
        {
            if (!owner.TryGetTarget(out var target) || current() is not { } layer) return;
            menu.Items.Clear();
            var style = target.LinkedStyle(layer, kind);
            var canEdit = target.CanEditLayerStyle(layer, kind);
            if (style != null && canEdit)
            {
                Add("Edit Only This Object", () => Dispatcher.UIThread.Post(() =>
                {
                    if (kind == LayerStyleKind.Text)
                        this.GetVisualDescendants().OfType<NumericUpDown>().FirstOrDefault(number => number.Name == "TextSize")?.Focus();
                    else if (kind is LayerStyleKind.Fill or LayerStyleKind.Stroke)
                        this.GetVisualDescendants().OfType<PaintValueField>().FirstOrDefault(field => field.Name == kind + "Hex")?.Focus();
                    else
                        layers.GetVisualDescendants().OfType<NumericUpDown>().FirstOrDefault(number => number.Name == "LayerOpacity")?.Focus();
                }));
                Add("Edit Style…", () => _ = EditSharedStyle(anchor, target, layer, style));
                var overrides = target.StyleOverrides(layer, kind);
                if (overrides != 0)
                {
                    var restore = Add("Revert to Style Value", null);
                    foreach (var (field, label) in RevertibleStyleFields)
                        if (overrides.HasFlag(field))
                        {
                            var item = new MenuItem { Header = Locale.T(label) };
                            item.Click += (_, _) => { CloseInspectorPopup(); if (current() is { } live) target.ResetStyleFields(live, kind, field); };
                            restore.Items.Add(item);
                        }
                    restore.Items.Add(new Separator());
                    var all = new MenuItem { Header = Locale.T("Revert All Overrides") };
                    all.Click += (_, _) => { CloseInspectorPopup(); if (current() is { } live) target.ResetStyleFields(live, kind, overrides); };
                    restore.Items.Add(all);
                }
                Add("Unlink Style", () => { if (current() is { } live) target.UnlinkLayerStyle(live, kind); });
            }
            if (canEdit) Add("Save as Style…", () => _ = SaveStyle(target, layer, kind));
            if (style != null) Add("Delete Style…", () => _ = DeleteSharedStyle(target, style));
            var others = target.Document.Styles.Values.Where(value => value.Kind == kind && value.Id != style?.Id)
                .OrderBy(value => value.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (others.Length > 0)
            {
                var saved = Add("Delete Saved Style", null);
                foreach (var definition in others)
                {
                    var item = new MenuItem { Header = definition.Name };
                    item.Click += (_, _) => { CloseInspectorPopup(); _ = DeleteSharedStyle(target, definition); };
                    saved.Items.Add(item);
                }
            }
            menu.Open(more);
            MenuItem Add(string label, Action? action)
            {
                var item = new MenuItem { Header = Locale.T(label) };
                if (action != null) item.Click += (_, _) => { CloseInspectorPopup(); action(); };
                menu.Items.Add(item);
                return item;
            }
        };
        return more;
    }

    private Control BuildStyleChoice(EditorSession target, LayerStyleDefinition item)
    {
        var label = Ui.Label(item.Name);
        label.MaxLines = 1;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(label, item.Name);
        var sample = new Border
        {
            Width = 30, Height = 18, CornerRadius = new CornerRadius(3), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
        };
        if (item.Text is { } text)
        {
            var weight = text.Face.FontStyle?.Weight ?? (text.Face.Bold ? 700 : 400);
            var ink = StyleBrush(target, text.Color);
            sample.Background = SampleBackground(ink.Color);
            sample.Child = new TextBlock
            {
                Text = Locale.T("Aa"), FontFamily = new FontFamily(text.Face.FontFamily), FontSize = 14,
                FontWeight = (FontWeight)weight, FontStyle = text.Face.Italic || text.Face.FontStyle?.Slant is SKFontStyleSlant.Italic or SKFontStyleSlant.Oblique ? FontStyle.Italic : FontStyle.Normal,
                Foreground = PaintSwatchBrush(target, text.Color, text.FillGradient), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else if (item.Paint is { } channel)
        {
            sample.Background = StyleBrush(target, channel.Color);
            if (channel.Gradient is { } gradient)
            {
                var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0,.5,RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1,.5,RelativeUnit.Relative), Opacity = (channel.Color >> 24) / 255d };
                foreach (var stop in gradient.Ramp.Colors)
                    brush.GradientStops.Add(new GradientStop(gradient.Ramp.Sample(stop.Position).ToDisplay(target.Document.Profile, DisplayProfile), stop.Position));
                sample.Background = brush;
            }
        }
        else if (item.Appearance is { } appearance)
        {
            var paint = appearance.Paint;
            var swatch = paint?.FillGradient?.Ramp.Sample(.5) is { } sampleColor ? (uint)sampleColor
                : paint?.Fill ?? appearance.Effects?.ColorOverlay?.Color ?? 0xff80858c;
            sample.Background = paint?.FillEnabled == false ? Brushes.Transparent : StyleBrush(target, swatch);
            sample.BorderBrush = paint is { StrokeEnabled: true, Stroke: { } stroke } ? StyleBrush(target, stroke) : Palette.SwatchOutline;
            sample.BorderThickness = new Thickness(paint is { StrokeEnabled: true, Stroke: not null } ? Math.Clamp(paint.StrokeWidth, 1, 3) : 1);
            sample.Opacity = appearance.Opacity;
        }
        var row = CanvasLayoutEditor.Row("30,*", 7);
        CanvasLayoutEditor.Put(row, sample, 0);
        CanvasLayoutEditor.Put(row, label, 1);
        return row;
    }

    private SolidColorBrush StyleBrush(EditorSession target, uint color) =>
        new(new SKColor(color).ToDisplay(target.Document.Profile, Ui.DisplayProfile(this)));

    private static SolidColorBrush SampleBackground(Color ink) =>
        new((ink.R * 299 + ink.G * 587 + ink.B * 114) < 144000 ? Color.FromRgb(245, 244, 240) : Color.FromRgb(37, 39, 43));

    private async Task DeleteSharedStyle(EditorSession target, LayerStyleDefinition style)
    {
        if (session != target || IsDragging || target.Document.Styles.GetValueOrDefault(style.Id) != style) return;
        var message = $"Delete “{style.Name}” from this project?";
        if (target.StyleLinkCount(style) > 0) message += "\nLinked objects will keep their current appearance.";
        if (await Prompts.Confirm(this, "Delete Style", message, "Delete") && session == target && !IsDragging
            && target.Document.Styles.GetValueOrDefault(style.Id) == style)
            target.DeleteLayerStyle(style.Id);
    }

    private async Task SaveStyle(EditorSession target, Layer layer, LayerStyleKind kind)
    {
        if (session != target || IsDragging) return;
        target.FinishText();
        if (target.ActiveLayer is not { } live || live.Id != layer.Id || !target.CanEditLayerStyle(live, kind)) return;
        layer = live;
        if (target.Document.Styles.Count >= DocumentLimits.MaxLayerStyles)
        {
            ShowProblem("This document has reached its layer style limit.");
            return;
        }
        var name = new TextBox { Name = "NewLayerStyleName", MaxLength = LayerStyleDefinition.MaxNameLength };
        var body = Ui.Column(8, CanvasLayoutEditor.Field("Style Name", name));
        body.Width = 340;
        var dialog = new DialogWindow("Save as Style…", body, "Save") { CanAccept = false };
        name.TextChanged += (_, _) => dialog.CanAccept = target.IsStyleNameAvailable(kind, name.Text);
        dialog.Opened += (_, _) => name.Focus();
        if (await dialog.Ask(this) && session == target && target.ActiveLayer == layer && name.Text is { } value)
            target.CreateLayerStyle(layer, kind, value);
    }

    private async Task EditSharedStyle(Button anchor, EditorSession target, Layer layer, LayerStyleDefinition style)
    {
        if (session != target || IsDragging) return;
        target.FinishText();
        if (target.ActiveLayer is not { } live || live.Id != layer.Id || target.Document.Styles.GetValueOrDefault(style.Id) != style) return;
        if (!target.CanUpdateLayerStyle(style))
        {
            ShowProblem("Unlock the linked layers before editing their style.");
            return;
        }
        if (style.Paint is { } channel)
        {
            EditPaintStyle(anchor, target, live, style, channel);
            return;
        }
        if (style.Appearance is { } appearance)
        {
            CloseInspectorPopup();
            await EditSharedAppearanceStyle(target, style, appearance);
            return;
        }
        if (style.Text is not { } draft || live.Text is not { } selected) return;
        var revision = target.Revision;
        var name = new TextBox
        {
            Text = style.Name, Name = "SharedStyleName", MaxLength = LayerStyleDefinition.MaxNameLength,
            CornerRadius = Palette.FieldRadius, Height = 30, MinHeight = 0, VerticalContentAlignment = VerticalAlignment.Center
        };
        var count = Ui.Label(Locale.T("Linked Objects") + " · " + target.StyleLinkCount(style), Palette.Secondary, 12);
        count.Name = "SharedStyleLinkedCount";
        var fields = Ui.Column(8);
        void Populate()
        {
            fields.Children.Clear();
            BuildTextStyleEditor(fields, target, draft, next => draft = next);
        }
        Populate();
        Guid? promotedFrom = null;
        var copy = Ui.TextButton("Update from selection", () =>
        {
            promotedFrom = live.Id;
            draft = TextStyleDefinition.From(selected);
            Populate();
        });
        copy.Name = "UpdateStyleFromSelection";
        var save = Ui.TextButton("Save", () =>
        {
            if (session == target && target.Revision == revision && target.ActiveLayer == live &&
                target.Document.Styles.GetValueOrDefault(style.Id) == style && target.IsStyleNameAvailable(style.Kind, name.Text, style.Id))
            {
                var next = style with { Name = name.Text!.Trim(), Text = draft };
                if (next != style && !target.UpdateLayerStyle(next, promotedFrom)) return;
            }
            CloseInspectorPopup();
        }, accent: true);
        save.Name = "SaveStyleChanges";
        name.TextChanged += (_, _) => save.IsEnabled = target.IsStyleNameAvailable(style.Kind, name.Text, style.Id);
        var title = PaintLayout.Columns("*,Auto", 6, Ui.Label(Locale.T("Edit Style…"), weight: FontWeight.SemiBold),
            StyleIcon(Icons.Close, "Close", CloseInspectorPopup));
        var buttons = Ui.Row(8, Ui.TextButton("Cancel", CloseInspectorPopup), save);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var body = Ui.Column(10, title, CanvasLayoutEditor.Field("Style Name", name), fields, copy, count, buttons);
        body.Name = "SharedTextStyleEditor";
        ShowInspectorPopup(anchor, body, 346);
    }

    private void EditPaintStyle(Button anchor, EditorSession target, Layer layer, LayerStyleDefinition style, PaintStyleDefinition original)
    {
        var draft = original;
        var name = new TextBox { Name = "SharedStyleName", Text = style.Name, MaxLength = LayerStyleDefinition.MaxNameLength, Height = 30 };
        var host = new Border();
        Guid? promoted = null;
        void Populate()
        {
            host.Child = VectorPaintDialog.Build(this, original.Stroke ? "Stroke" : "Fill", draft.Color, draft.Gradient,
                (color, gradient) => draft = draft with { Color = color, Gradient = gradient }, false, out _);
        }
        Populate();
        var copy = Ui.TextButton("Update from selection", () =>
        {
            draft = PaintStyleDefinition.From(layer, original.Stroke);
            promoted = layer.Id;
            Populate();
        });
        void Save()
        {
            if (session != target || target.ActiveLayer?.Id != layer.Id || target.Document.Styles.GetValueOrDefault(style.Id) != style
                || !target.IsStyleNameAvailable(style.Kind, name.Text, style.Id)) return;
            var next = style with { Name = name.Text!.Trim(), Paint = draft };
            if (next == style || target.UpdateLayerStyle(next, promoted)) CloseInspectorPopup();
        }
        var save = Ui.TextButton("Save", Save, accent: true);
        save.Name = "SaveStyleChanges";
        name.TextChanged += (_, _) => save.IsEnabled = target.IsStyleNameAvailable(style.Kind, name.Text, style.Id);
        var footer = Ui.Row(6, Ui.TextButton("Cancel", CloseInspectorPopup), save);
        footer.HorizontalAlignment = HorizontalAlignment.Right;
        var body = Ui.Column(10, InspectorHeading("Edit Style…", StyleIcon(Icons.Close, "Close", CloseInspectorPopup)),
            CanvasLayoutEditor.Field("Style Name", name), host, copy,
            PaintLayout.Caption(Locale.T("Linked Objects") + " · " + target.StyleLinkCount(style)), footer);
        body.Name = "PaintStyleEditor";
        body.Focusable = true;
        body.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.Source is Button ||
                body.GetVisualDescendants().OfType<ComboBox>().Any(c => c.IsDropDownOpen)) return;
            e.Handled = true;
            if (e.Source is TextBox) body.Focus();
            else if (save.IsEnabled) Save();
        }, RoutingStrategies.Tunnel);
        ShowInspectorPopup(anchor, body, PaintLayout.Width + 26);
    }

    private async Task EditSharedAppearanceStyle(EditorSession target, LayerStyleDefinition style, AppearanceStyleDefinition original)
    {
        var draft = original;
        var revision = target.Revision;
        bool previewing = false, dismissed = false;
        Guid? promotedFrom = null;

        bool CanContinue() => !dismissed && session == target && target.Revision == revision;
        void Rollback()
        {
            if (previewing && target.Revision == revision) target.Cancel();
            previewing = false;
        }
        void Change(AppearanceStyleDefinition value)
        {
            if (!CanContinue() || value == draft) return;
            if (!previewing)
            {
                target.Begin("Edit Shared Style");
                revision = target.Revision;
                previewing = true;
            }
            if (target.PreviewLayerStyle(style with { Appearance = value }, promotedFrom)) draft = value;
        }

        var name = new TextBox
        {
            Text = style.Name, Name = "SharedStyleName", MaxLength = LayerStyleDefinition.MaxNameLength,
            CornerRadius = Palette.FieldRadius, MinHeight = 0, Height = PanelParameter.ControlHeight,
            Padding = Palette.CompactCapsulePadding, VerticalContentAlignment = VerticalAlignment.Center
        };
        var count = Ui.Label(Locale.T("Linked Objects") + " · " + target.StyleLinkCount(style), Palette.Secondary, 11);
        count.Name = "SharedStyleLinkedCount";
        var rows = Ui.Column(10);
        rows.Margin = new Thickness(0, 0, 5, 0);
        var source = target.ActiveLayer!;
        var selected = AppearanceStyleDefinition.From(source);
        var header = CanvasLayoutEditor.Field("Style Name", name);
        var refresh = Ui.TextButton("Update from selection", () => { });
        refresh.Click += (_, _) =>
        {
            promotedFrom = source.Id;
            Change(selected with
            {
                Paint = original.Paint == null ? null : selected.Paint,
                Effects = original.Effects == null ? null : selected.Effects
            });
            Populate();
        };
        refresh.Name = "UpdateStyleFromSelection";
        refresh.IsEnabled = (original.Fields & ~selected.Fields) == 0;
        void Populate()
        {
            rows.Children.Clear();
            rows.Children.AddRange([count, header, refresh]);
            rows.Children.Add(
                PanelParameter.Create("Opacity", draft.Opacity * 100, 0, 100, value => Change(draft with { Opacity = value / 100 }), unit: "%"));
            if (draft.Paint is { } paint)
            {
                var paints = Ui.Column(6);
                var shape = new ShapeStyle(ShapeKind.Rectangle, paint.Fill, 0)
                {
                    FillGradient = paint.FillGradient, FillEnabled = paint.FillEnabled, Stroke = paint.Stroke,
                    StrokeGradient = paint.StrokeGradient, StrokeEnabled = paint.StrokeEnabled, StrokeWidth = paint.StrokeWidth
                };
                BuildShapeFields(paints, initial: shape, draftChanged: current => Change(draft with { Paint = ShapePaintDefinition.From(current) }),
                    paintOnly: true);
                rows.Children.Add(paints);
            }
            if (draft.Effects != null)
                rows.Children.Add(BuildSharedStyleEffects(target, () => draft.Effects!, effects => Change(draft with { Effects = effects })));
        }
        Populate();

        var validation = new Binding(nameof(TextBox.Text))
        {
            Source = name,
            Converter = new FuncValueConverter<string, bool>(value => target.IsStyleNameAvailable(style.Kind, value, style.Id))
        };
        try
        {
            var accepted = await ShowPropertiesEditor("Appearance style", rows, canApply: validation,
                dismiss: () => { dismissed = true; Rollback(); });
            if (!accepted || !CanContinue() || LayerStyleDefinition.NormalizeName(name.Text) is not { } normalized) return;
            var result = style with { Name = normalized, Appearance = draft };
            if (result == style) return;
            if (previewing)
            {
                target.PreviewLayerStyle(result, promotedFrom);
                target.Commit();
                previewing = false;
            }
            else target.UpdateLayerStyle(result, promotedFrom);
        }
        finally { Rollback(); }
    }

    private void BuildTextStyleEditor(StackPanel body, EditorSession target,
        TextStyleDefinition draft, Action<TextStyleDefinition> changed)
    {
        var familyNames = EditorSession.FontFamilies.Append(draft.Face.FontFamily).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var faceMenu = new ComboBox { Name = "SharedStyleTypeface", Width = double.NaN };
        var faceChoices = FontCatalog.ForFamily(draft.Face.FontFamily);
        var sample = Ui.Label(Locale.T("Aa") + " 690 ₽");
        sample.TextTrimming = TextTrimming.CharacterEllipsis;
        var sampleFrame = new Border { Background = Palette.Field, Padding = new Thickness(10, 5), Height = 64, CornerRadius = new CornerRadius(5), Child = sample };
        var swatch = LayoutButton("Text Color", () => { });
        var colorSample = new Controls.ColorSwatch { Width = 17, Height = 17, CornerRadius = new CornerRadius(3) };
        swatch.Content = Ui.Row(6, colorSample, Ui.Label(Locale.T("Text Color")));
        swatch.Click += (_, _) =>
        {
            if (!CanPickColor || session != target) return;
            var original = draft;
            void Preview(uint color, VectorGradient? gradient)
            {
                var next = draft with { Color = gradient == null ? color | 0xff000000 : color, FillGradient = gradient };
                if (draft != next) Change(next);
            }
            var edit = new ColorEdit(this, target, null);
            var content = VectorPaintDialog.Build(this, "Text", original.Color, original.FillGradient,
                (color, gradient) => edit.Preview(() => Preview(color, gradient)), true, out var sampleColor);
            _ = ShowLocalColor(swatch, "Text Color", content, sampleColor, edit, accepted =>
            {
                if (!accepted && draft != original) Change(original);
            }, PaintLayout.Width);
        };
        void UpdateSample()
        {
            sample.FontFamily = new FontFamily(draft.Face.FontFamily);
            sample.FontWeight = (FontWeight)(draft.Face.FontStyle?.Weight ?? (draft.Face.Bold ? 700 : 400));
            sample.FontStyle = draft.Face.Italic || draft.Face.FontStyle?.Slant is SKFontStyleSlant.Italic or SKFontStyleSlant.Oblique ? FontStyle.Italic : FontStyle.Normal;
            sample.FontSize = Math.Clamp(draft.Size, 12, 43);
            var ink = StyleBrush(target, draft.Color);
            sample.Foreground = colorSample.Background = PaintSwatchBrush(target, draft.Color, draft.FillGradient);
            sampleFrame.Background = SampleBackground(ink.Color);
        }
        void Change(TextStyleDefinition value) { draft = value; changed(value); UpdateSample(); }
        void PopulateFaces()
        {
            faceChoices = FontCatalog.ForFamily(draft.Face.FontFamily);
            faceMenu.ItemsSource = faceChoices.Select(face => face.Name).ToArray();
            faceMenu.SelectedIndex = faceChoices.ToList().FindIndex(choice => choice.Face == FontCatalog.Closest(draft.Face.FontFamily, draft.Face).Face);
        }
        bool syncing = false;
        PopulateFaces();
        faceMenu.SelectionChanged += (_, _) =>
        {
            if (!syncing && faceMenu.SelectedIndex >= 0 && faceMenu.SelectedIndex < faceChoices.Count)
                Change(draft with { Face = faceChoices[faceMenu.SelectedIndex].Face });
        };
        var family = Ui.Combo(familyNames, draft.Face.FontFamily, label => label, value =>
        {
            Change(draft with { Face = FontCatalog.Closest(value, draft.Face).Face });
            syncing = true;
            PopulateFaces();
            syncing = false;
        }, double.NaN);
        var size = CanvasLayoutEditor.Number("Font size", draft.Size, 1, 2000, value => Change(draft with { Size = value }), format: "0.##");
        size.Name = "SharedStyleFontSize";
        var tracking = CanvasLayoutEditor.Number("Letter spacing", draft.Tracking, -100, 1000, value => Change(draft with { Tracking = value }), format: "0.##");
        var leading = CanvasLayoutEditor.Number("Line height", draft.Leading, 0, 5000, value => Change(draft with { Leading = value }), format: "0.##");
        var paragraph = CanvasLayoutEditor.Number("Paragraph spacing", draft.ParagraphSpacing, 0, 5000, value => Change(draft with { ParagraphSpacing = value }), format: "0.##");
        body.Children.AddRange([
            sampleFrame, CanvasLayoutEditor.Field("Font Family", family),
            CanvasLayoutEditor.Pair(CanvasLayoutEditor.Field("Font style", faceMenu), CanvasLayoutEditor.Field("Font size", size, "px")),
            CanvasLayoutEditor.Pair(CanvasLayoutEditor.Field("Letter spacing", tracking, draft.PercentTracking ? "%" : "px"),
                CanvasLayoutEditor.Field("Line height", leading, draft.PercentLeading ? "%" : "px")),
            CanvasLayoutEditor.Pair(CanvasLayoutEditor.Field("Paragraph spacing", paragraph, "px"),
                new Border { Child = swatch, VerticalAlignment = VerticalAlignment.Bottom })
        ]);
        UpdateSample();
    }

    private Control BuildSharedStyleEffects(EditorSession target, Func<LayerEffects> read, Action<LayerEffects> change)
    {
        var list = Ui.Column(4);
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
        var add = ActionButton(Icons.Plus, "Add Effect…", () => { });
        add.Name = "SharedStyleAddEffect";
        add.ContextMenu = menu;
        add.Click += (_, _) => menu.Open(add);
        var title = Ui.Label(Locale.T("Effects"), weight: FontWeight.SemiBold);
        var section = Ui.Column(5, PaintLayout.Columns("*,Auto", 6, title, add), list);
        section.Margin = new Thickness(0, 5, 0, 0);
        foreach (var item in read().Entries) Append(item.Kinds.Single());
        RefreshMenu();
        return section;

        void RefreshMenu()
        {
            var current = read();
            menu.Items.Clear();
            foreach (var kind in Enum.GetValues<LayerEffectKind>())
            {
                var item = new MenuItem { Header = Locale.T(LayerEffects.DisplayName(kind)) };
                item.Click += (_, _) =>
                {
                    menu.Close();
                    var initial = EditorSession.AddDefaultStyleEffect(LayerEffects.Empty, kind, (uint)target.Foreground, (uint)target.Background | 0xff000000);
                    var before = read();
                    if (before.Count >= LayerEffects.MaxInstances) return;
                    change(LayerEffects.FromEntries(before.Entries.Add(initial)));
                    if (read().Count == before.Count) return;
                    var added = Append(kind);
                    RefreshMenu();
                    Dispatcher.UIThread.Post(() => added.BringIntoView(), DispatcherPriority.Loaded);
                };
                menu.Items.Add(item);
            }
            add.IsEnabled = current.Count < LayerEffects.MaxInstances;
            foreach (var entry in list.Children.OfType<StackPanel>())
                if (entry.DataContext is Action rename) rename();
        }

        Control Append(LayerEffectKind kind)
        {
            var caption = Locale.T(LayerEffects.DisplayName(kind));
            var label = Ui.Label(caption);
            var entry = Ui.Column(3);
            entry.Tag = kind;
            int Index()
            {
                var ordinal = list.Children.TakeWhile(row => row != entry).Count(row => Equals(row.Tag, kind));
                return read().Entries.Select((value, index) => (value, index))
                    .Where(pair => pair.value.Contains(kind)).Skip(ordinal).Select(pair => pair.index).FirstOrDefault(-1);
            }
            entry.DataContext = (Action)(() => label.Text = caption + read().NumberSuffix(kind, Index()));
            LayerEffects ReadInstance() => read().Instance(kind, Index()) ?? LayerEffects.Empty;
            void UpdateInstance(LayerEffects next)
            {
                if (entry.Parent == list && Index() is >= 0 and var index) change(read().ReplaceInstance(kind, index, next));
            }
            var settings = new Border { IsVisible = false, Padding = new Thickness(0, 2, 0, 7) };
            var toggle = ActionButton(Icons.ChevronDown, "Expand effect settings", () => { });
            toggle.Name = "SharedStyleExpand" + kind;
            toggle.Content = Icons.Create(Icons.ChevronDown, 16, Palette.Secondary);
            toggle.Click += (_, _) =>
            {
                settings.Child ??= EffectsDialog.BuildSettings(this, target.Document.Profile, kind, ReadInstance, UpdateInstance);
                settings.IsVisible = !settings.IsVisible;
                toggle.Content = Icons.Create(settings.IsVisible ? Icons.ChevronUp : Icons.ChevronDown, 16, Palette.Secondary);
                var hint = Locale.T(settings.IsVisible ? "Collapse effect settings" : "Expand effect settings");
                AutomationProperties.SetName(toggle, caption + " · " + hint);
                Locale.Tip(toggle, hint);
            };
            AutomationProperties.SetName(toggle, caption + " · " + Locale.T("Expand effect settings"));
            var visibility = ActionButton(Icons.Eye, "Show or Hide", () => UpdateInstance(ReadInstance().WithEnabled(kind, !ReadInstance().IsEnabled(kind))));
            visibility.Name = "SharedStyleVisibility" + kind;
            void SyncVisibility()
            {
                var visible = ReadInstance().IsEnabled(kind);
                visibility.Content = Icons.Create(visible ? Icons.Eye : Icons.EyeOff, 14, Palette.Secondary);
                label.Foreground = visible ? Palette.Foreground : Palette.Secondary;
            }
            visibility.Click += (_, _) => SyncVisibility();
            var remove = ActionButton(Icons.Trash, "Remove", () =>
            {
                change(read().RemoveInstance(kind, Index()));
                list.Children.Remove(entry);
                RefreshMenu();
            });
            remove.Name = "SharedStyleRemove" + kind;
            entry.Children.Add(PaintLayout.Columns("*,Auto,Auto,Auto", 3, label, visibility, remove, toggle));
            entry.Children.Add(settings);
            list.Children.Add(entry);
            SyncVisibility();
            return entry;
        }

        static Button ActionButton(Icons.Icon icon, string label, Action action)
        {
            var button = Ui.IconButton(icon, label, action, 14);
            button.Width = button.Height = PanelParameter.ControlHeight;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            return button;
        }
    }
}
