using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Button AddEffectButton(Func<Layer?> resolve)
    {
        var add = Ui.IconButton(Icons.Plus, "Add Effect…", () => { });
        add.Name = "AddLayerEffect";
        var menu = new ContextMenu();
        Guid? openedFor = null;
        foreach (var kind in Enum.GetValues<LayerEffectKind>())
        {
            var item = new MenuItem { Header = Locale.T(LayerEffects.DisplayName(kind)) };
            item.Click += (_, _) =>
            {
                if (TopLevel.GetTopLevel(add) == this && openedFor != null && resolve()?.Id == openedFor)
                    _ = NewEffect(kind);
            };
            menu.Items.Add(item);
        }
        add.Click += (_, _) =>
        {
            openedFor = resolve()?.Id;
            if (openedFor != null) menu.Open(add);
        };

        add.IsEnabled = session?.CanAddEffect == true;
        return add;
    }

    private static readonly Icons.Icon ShadowSymbol = new("M5 4h11v11H5z M9 18v2h11V9h-2");
    private static readonly Icons.Icon InnerShadowSymbol = new("M4 4h16v16H4z M8 16V8h8");
    private static readonly Icons.Icon RemoveEffectSymbol = new("M5 12h14");
    private static Icons.Icon EffectSymbol(LayerEffectKind kind) => kind switch
    {
        LayerEffectKind.DropShadow => ShadowSymbol,
        LayerEffectKind.InnerShadow => InnerShadowSymbol,
        LayerEffectKind.Stroke => Icons.Rectangle,
        LayerEffectKind.GradientOverlay => Icons.Gradient,
        _ => Icons.Effects
    };

    private void AddEffectList(StackPanel body, Func<Layer?> resolve)
    {
        var list = Ui.Column(5);
        var add = AddEffectButton(resolve);
        var title = Ui.Label(Locale.T("Effects"), Palette.Subheading, 13, FontWeight.SemiBold);
        Control actions = resolve()?.Text != null && session is { } source
            ? Ui.Row(5, StylePicker(source, resolve, LayerStyleKind.Appearance), add) : add;
        var section = Ui.Column(6, PaintLayout.Columns("*,Auto", 8, title, actions), list);
        section.Name = "LayerEffectList";
        if (body.Children.Count > 0) body.Children.Add(InspectorRule());
        body.Children.Add(section);
        (LayerEffectKind Kind, bool Enabled)[]? shown = null;
        LayerEffects? displayed = null;
        int expanded = -1;
        void Refresh()
        {
            var current = resolve();
            section.IsVisible = current != null;
            if (current == null) return;
            var effects = current.Effects ?? LayerEffects.Empty;
            add.IsEnabled = session?.CanAddEffect == true;
            var entries = effects.Entries;
            var selected = session?.SelectedEffect is { } effect && effect.LayerId == current.Id
                ? effects.IndexOf(effect.Kind, session.SelectedEffectIndex) : -1;
            if (ReferenceEquals(displayed, effects) && expanded == selected) return;
            displayed = effects;
            // Do not detach a live popup's anchor while a slider updates the effect values.
            var rows = entries.Select(e =>
            {
                var kind = e.Kinds.Single();
                return (Kind: kind, Enabled: e.IsEnabled(kind));
            }).ToArray();
            if (expanded == selected && shown != null && shown.SequenceEqual(rows)) return;
            expanded = selected;
            shown = rows;
            list.Children.Clear();
            bool Current() => TopLevel.GetTopLevel(list) == this && shown == rows;
            for (int i = 0; i < entries.Length; i++)
            {
                int index = i;
                var (kind, enabled) = rows[i];
                var name = Locale.T(LayerEffects.DisplayName(kind)) + effects.NumberSuffix(kind, index);
                var visibility = Ui.IconButton(enabled ? Icons.Eye : Icons.EyeOff, "Show or Hide", () =>
                {
                    if (Current() && resolve() is { } layer && layer.Effects?.Instance(kind, index) != null)
                        session?.ToggleEffect(layer, kind, index);
                });
                var edit = Ui.TextButton(name, () =>
                {
                    if (!Current() || resolve() is not { } layer || layer.Effects?.Instance(kind, index) == null || session == null) return;
                    if (index == expanded) ReturnToLayer(session);
                    else _ = EditEffect(layer, kind, index);
                }, translate: false);
                edit.Name = "InspectEffect" + index;
                edit.HorizontalAlignment = HorizontalAlignment.Stretch;
                edit.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                edit.Classes.Add("flat");
                edit.CornerRadius = Palette.FieldRadius;
                edit.Padding = new Thickness(7, 0);
                edit.Height = 28;
                var caption = Ui.Label(name, enabled ? Palette.Subheading : Palette.Weak, 12.5);
                caption.FontWeight = index == expanded ? FontWeight.SemiBold : FontWeight.Normal;
                void RefreshCaption() => caption.Foreground = index == expanded || edit.IsPointerOver || edit.IsKeyboardFocusWithin
                    ? Palette.Foreground : enabled ? Palette.Subheading : Palette.Weak;
                edit.PropertyChanged += (_, args) =>
                {
                    if (args.Property == IsPointerOverProperty || args.Property == IsKeyboardFocusWithinProperty) RefreshCaption();
                };
                RefreshCaption();
                caption.TextTrimming = TextTrimming.CharacterEllipsis;
                edit.Content = PaintLayout.Columns("Auto,*,Auto", 6, Icons.Create(EffectSymbol(kind), 15, Palette.Subheading),
                    caption, Icons.Create(Icons.ChevronRight, 13, Palette.Weak));
                edit.Background = index == expanded ? Palette.Selected : Palette.Field;
                var remove = Ui.IconButton(RemoveEffectSymbol, "Delete Effect", () =>
                {
                    if (Current() && session is { CanEditEffects: true, IsInteracting: false } owner &&
                        resolve() is { } layer && layer.Effects?.Instance(kind, index) != null)
                        owner.RemoveEffect(layer, kind, index);
                });
                remove.Name = "RemoveLayerEffect" + index;
                remove.IsEnabled = visibility.IsEnabled = session?.CanEditEffects == true;
                remove.Width = visibility.Width = 28;
                list.Children.Add(PaintLayout.Columns("*,Auto,Auto", 8, edit, visibility, remove));
            }
        }
        Refresh();
        refreshOptions += Refresh;
    }
}
