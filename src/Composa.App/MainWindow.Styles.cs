using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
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
    private sealed record StyleChoice(Guid? Id, string Name, LayerStyleDefinition? Definition);
    private static readonly (StyleFields Field, string Caption)[] RevertibleStyleFields =
    [
        (StyleFields.Typeface, "Typeface"), (StyleFields.Size, "Font size"), (StyleFields.Color, "Text Color"),
        (StyleFields.Tracking, "Letter spacing"), (StyleFields.Leading, "Line height"), (StyleFields.ParagraphSpacing, "Paragraph spacing"),
        (StyleFields.Opacity, "Opacity"), (StyleFields.Fill, "Fill"), (StyleFields.FillVisible, "Show fill"),
        (StyleFields.Stroke, "Stroke"), (StyleFields.StrokeVisible, "Show stroke"), (StyleFields.StrokeWidth, "Stroke width"),
        .. Enum.GetValues<LayerEffectKind>().Select(kind => (AppearanceStyleDefinition.EffectField(kind), LayerEffects.DisplayName(kind)))
    ];

    // The compositor can keep a detached template after closing its document.
    // Isolate it from the editor callbacks and their visual tree.
    private FuncDataTemplate<StyleChoice> StyleTemplate(WeakReference<EditorSession> owner) =>
        new((item, _) => owner.TryGetTarget(out var target) ? BuildStyleChoice(target, item) : new TextBlock(),
            supportsRecycling: false);

    private void AddStylePicker(StackPanel body, EditorSession source, Func<Layer?> current, LayerStyleKind kind)
    {
        if (current() is not { } original || !EditorSession.SupportsStyle(original, kind)) return;
        var owner = new WeakReference<EditorSession>(source);
        var caption = kind == LayerStyleKind.Text ? "Text style" : "Appearance style";
        var picker = new ComboBox
        {
            Name = kind == LayerStyleKind.Text ? "SharedTextStylePicker" : "SharedAppearanceStylePicker",
            ItemTemplate = StyleTemplate(owner),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0, Height = 30, CornerRadius = Palette.FieldRadius, Padding = new Thickness(8, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(picker, Locale.T(caption));
        var menu = new ContextMenu();
        var more = Ui.IconButton(Icons.MoreActions, caption, () => { });
        more.Name = kind == LayerStyleKind.Text ? "SharedTextStyleActions" : "SharedAppearanceStyleActions";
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
                        body.GetVisualDescendants().OfType<NumericUpDown>().FirstOrDefault(number => number.Name == "TextSize")?.Focus();
                    else
                        layers.GetVisualDescendants().OfType<NumericUpDown>().FirstOrDefault(number => number.Name == "LayerOpacity")?.Focus();
                }));
                Add("Edit Style…", () => _ = EditSharedStyle(target, layer, style));
                var overrides = target.StyleOverrides(layer, kind);
                if (overrides != 0)
                {
                    var restore = Add("Revert to Style Value", null);
                    foreach (var (field, label) in RevertibleStyleFields)
                        if (overrides.HasFlag(field))
                        {
                            var item = new MenuItem { Header = Locale.T(label) };
                            item.Click += (_, _) => { if (current() is { } live) target.ResetStyleFields(live, kind, field); };
                            restore.Items.Add(item);
                        }
                    restore.Items.Add(new Separator());
                    var all = new MenuItem { Header = Locale.T("Revert All Overrides") };
                    all.Click += (_, _) => { if (current() is { } live) target.ResetStyleFields(live, kind, overrides); };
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
                    item.Click += (_, _) => _ = DeleteSharedStyle(target, definition);
                    saved.Items.Add(item);
                }
            }
            menu.Open(more);
            MenuItem Add(string label, Action? action)
            {
                var item = new MenuItem { Header = Locale.T(label) };
                if (action != null) item.Click += (_, _) => action();
                menu.Items.Add(item);
                return item;
            }
        };
        var status = Ui.Label(Locale.T("Local Style Overrides"), Palette.Secondary, 12);
        status.Name = kind == LayerStyleKind.Text ? "TextStyleOverrides" : "AppearanceStyleOverrides";
        var textStyle = kind == LayerStyleKind.Text;
        var row = CanvasLayoutEditor.Row("Auto,*,Auto");
        var label = PaintLayout.Caption(Locale.T(textStyle ? caption : "Style"));
        if (!textStyle) Locale.Tip(label, caption);
        CanvasLayoutEditor.Put(row, label, 0);
        CanvasLayoutEditor.Put(row, picker, 1);
        CanvasLayoutEditor.Put(row, more, 2);
        row.RowDefinitions = new RowDefinitions("Auto,Auto");
        row.ColumnSpacing = 6;
        row.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < label.DesiredSize.Width + 150;
            Grid.SetRow(picker, narrow ? 1 : 0);
            Grid.SetRow(more, narrow ? 1 : 0);
            Grid.SetColumn(picker, narrow ? 0 : 1);
            Grid.SetColumnSpan(picker, narrow ? 2 : 1);
            row.RowSpacing = narrow ? 4 : 0;
        };
        var pickerBlock = Ui.Column(6, row, status);
        pickerBlock.Name = textStyle ? "TextStyleGroup" : "AppearanceStyleGroup";
        if (textStyle)
        {
            pickerBlock.Margin = new Thickness(0, 4, 0, 0);
            pickerBlock.Children.Insert(0, new Border
            {
                Height = 1, Background = Palette.Edge, Opacity = .5, Margin = new Thickness(0, 0, 0, 4),
                IsHitTestVisible = false
            });
        }
        body.Children.Add(pickerBlock);

        var syncing = false;
        var shownLayer = original.Id;
        StyleChoice[] choices = [];
        picker.SelectionChanged += (_, _) =>
        {
            if (syncing || !owner.TryGetTarget(out var target) || current() is not { } layer || picker.SelectedItem is not StyleChoice choice) return;
            if (choice.Id is { } id) target.ApplyLayerStyle(layer, id);
            else target.UnlinkLayerStyle(layer, kind);
        };
        void Refresh()
        {
            if (!owner.TryGetTarget(out var target) || current() is not { } layer) return;
            var active = target.LinkedStyle(layer, kind);
            var applicable = kind == LayerStyleKind.Text ? StyleFields.Text : AppearanceStyleDefinition.From(layer).Fields;
            var available = target.Document.Styles.Values.Where(style => style.Kind == kind && ((style.Fields & ~applicable) == 0 || style.Id == active?.Id))
                .OrderBy(style => style.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(style => new StyleChoice(style.Id, style.Name, style)).Prepend(new(null, Locale.T("No Style"), null)).ToArray();
            syncing = true;
            try
            {
                if (shownLayer != layer.Id)
                {
                    shownLayer = layer.Id;
                    picker.IsDropDownOpen = false;
                    if (menu.IsOpen) menu.Close();
                }
                if (!choices.SequenceEqual(available))
                {
                    choices = available;
                    picker.ItemsSource = choices;
                }
                picker.SelectedIndex = Array.FindIndex(choices, choice => choice.Id == active?.Id);
                picker.IsEnabled = target.CanEditLayerStyle(layer, kind);
                more.IsEnabled = picker.IsEnabled || target.Document.Styles.Values.Any(style => style.Kind == kind);
                var overrides = target.StyleOverrides(layer, kind);
                status.IsVisible = overrides != 0;
                ToolTip.SetTip(status, overrides == 0 ? null : string.Join(", ", RevertibleStyleFields
                    .Where(entry => overrides.HasFlag(entry.Field)).Select(entry => Locale.T(entry.Caption))));
            }
            finally { syncing = false; }
        }
        refreshOptions += Refresh;
        Refresh();
    }

    private Control BuildStyleChoice(EditorSession target, StyleChoice? item)
    {
        item ??= new(null, Locale.T("No Style"), null);
        var label = Ui.Label(item.Name);
        label.MaxLines = 1;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        if (item.Definition == null)
        {
            label.Foreground = Palette.Secondary;
            return label;
        }
        ToolTip.SetTip(label, item.Name);
        var sample = new Border
        {
            Width = 30, Height = 18, CornerRadius = new CornerRadius(3), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
        };
        if (item.Definition?.Text is { } text)
        {
            var weight = text.Face.FontStyle?.Weight ?? (text.Face.Bold ? 700 : 400);
            var ink = StyleBrush(target, text.Color);
            sample.Background = SampleBackground(ink.Color);
            sample.Child = new TextBlock
            {
                Text = Locale.T("Aa"), FontFamily = new FontFamily(text.Face.FontFamily), FontSize = 14,
                FontWeight = (FontWeight)weight, FontStyle = text.Face.Italic || text.Face.FontStyle?.Slant is SKFontStyleSlant.Italic or SKFontStyleSlant.Oblique ? FontStyle.Italic : FontStyle.Normal,
                Foreground = ink, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else if (item.Definition?.Appearance is { } appearance)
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

    private async Task EditSharedStyle(EditorSession target, Layer layer, LayerStyleDefinition style)
    {
        if (session != target || IsDragging) return;
        target.FinishText();
        if (target.ActiveLayer is not { } live || live.Id != layer.Id || target.LinkedStyle(live, style.Kind) != style) return;
        if (!target.CanUpdateLayerStyle(style))
        {
            ShowProblem("Unlock the linked layers before editing their style.");
            return;
        }
        if (style.Appearance is { } appearance)
        {
            await EditSharedAppearanceStyle(target, style, appearance);
            return;
        }
        var revision = target.Revision;
        var draft = style;
        var name = new TextBox { Text = style.Name, Name = "SharedStyleName", MaxLength = LayerStyleDefinition.MaxNameLength };
        var count = Ui.Label(Locale.T("Linked Objects") + " · " + target.StyleLinkCount(style), Palette.Secondary);
        count.Name = "SharedStyleLinkedCount";
        var body = Ui.Column(10, count, CanvasLayoutEditor.Field("Style Name", name));
        body.Width = 368;
        var dialog = new DialogWindow("Edit Style…", body, "Apply");
        if (style.Text is { } text)
            BuildTextStyleEditor(body, dialog, target, text, value => draft = draft with { Text = value });
        name.TextChanged += (_, _) => dialog.CanAccept = target.IsStyleNameAvailable(style.Kind, name.Text, style.Id);
        if (await dialog.Ask(this) && session == target && target.Revision == revision && name.Text is { } value)
            target.UpdateLayerStyle(draft with { Name = value });
    }

    private async Task EditSharedAppearanceStyle(EditorSession target, LayerStyleDefinition style, AppearanceStyleDefinition original)
    {
        var draft = original;
        var revision = target.Revision;
        bool previewing = false, dismissed = false;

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
            if (target.PreviewLayerStyle(style with { Appearance = value })) draft = value;
        }

        var name = new TextBox
        {
            Text = style.Name, Name = "SharedStyleName", MaxLength = LayerStyleDefinition.MaxNameLength,
            CornerRadius = Palette.FieldRadius, MinHeight = 0, Height = PanelParameter.ControlHeight,
            Padding = Palette.CompactCapsulePadding, VerticalContentAlignment = VerticalAlignment.Center
        };
        var count = Ui.Label(Locale.T("Linked Objects") + " · " + target.StyleLinkCount(style), Palette.Secondary, 11);
        count.Name = "SharedStyleLinkedCount";
        var rows = Ui.Column(10, count, CanvasLayoutEditor.Field("Style Name", name),
            PanelParameter.Create("Opacity", draft.Opacity * 100, 0, 100, value => Change(draft with { Opacity = value / 100 }), unit: "%"));
        rows.Margin = new Thickness(0, 0, 5, 0);
        if (original.Paint is { } paint)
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
        if (original.Effects != null)
            rows.Children.Add(BuildSharedStyleEffects(target, () => draft.Effects!, effects => Change(draft with { Effects = effects })));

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
                target.PreviewLayerStyle(result);
                target.Commit();
                previewing = false;
            }
            else target.UpdateLayerStyle(result);
        }
        finally { Rollback(); }
    }

    private void BuildTextStyleEditor(StackPanel body, Window dialog, EditorSession target,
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
        swatch.Click += (_, _) => _ = PickColor();
        async Task PickColor()
        {
            var original = new SKColor(draft.Color);
            void Preview(SKColor color)
            {
                if (draft.Color != (uint)color) Change(draft with { Color = (uint)color });
            }
            Preview(await Prompts.Color(dialog, "Text Color", original, Preview, target.Document.Profile, swatch) ?? original);
        }
        void UpdateSample()
        {
            sample.FontFamily = new FontFamily(draft.Face.FontFamily);
            sample.FontWeight = (FontWeight)(draft.Face.FontStyle?.Weight ?? (draft.Face.Bold ? 700 : 400));
            sample.FontStyle = draft.Face.Italic || draft.Face.FontStyle?.Slant is SKFontStyleSlant.Italic or SKFontStyleSlant.Oblique ? FontStyle.Italic : FontStyle.Normal;
            sample.FontSize = Math.Clamp(draft.Size, 12, 43);
            var ink = StyleBrush(target, draft.Color);
            sample.Foreground = ink;
            sampleFrame.Background = SampleBackground(ink.Color);
            colorSample.Background = ink;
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
