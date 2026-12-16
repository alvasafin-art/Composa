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

    private void AddEffectList(StackPanel body, Func<Layer?> resolve, int expanded = -1)
    {
        var list = Ui.Column(0);
        var add = expanded < 0 ? AddEffectButton(resolve) : null;
        var title = Ui.Label(Locale.T("Effects"), Palette.Subheading, 13, FontWeight.SemiBold);
        var section = Ui.Column(2, add == null ? title : PaintLayout.Columns("*,Auto", 4, title, add), list);
        section.Name = "LayerEffectList";
        if (body.Children.Count > 0) body.Children.Add(InspectorRule());
        body.Children.Add(section);
        LayerEffects? shown = null;
        void Refresh()
        {
            var current = resolve();
            section.IsVisible = current != null;
            if (current == null) return;
            var effects = current.Effects ?? LayerEffects.Empty;
            if (add != null) add.IsEnabled = session?.CanAddEffect == true;
            if (shown == effects) return;
            shown = effects;
            list.Children.Clear();
            var entries = effects.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                int index = i;
                var item = entries[i];
                var kind = item.Kinds.Single();
                bool enabled = item.IsEnabled(kind);
                var name = Locale.T(LayerEffects.DisplayName(kind)) + effects.NumberSuffix(kind, index);
                var visibility = Ui.IconButton(enabled ? Icons.Eye : Icons.EyeOff, "Show or Hide", () =>
                {
                    if (TopLevel.GetTopLevel(list) == this && resolve() is { } layer && layer.Effects?.Instance(kind, index) != null)
                        session?.ToggleEffect(layer, kind, index);
                });
                var edit = Ui.TextButton(name, () =>
                {
                    if (TopLevel.GetTopLevel(list) != this || resolve() is not { } layer || layer.Effects?.Instance(kind, index) == null || session == null) return;
                    if (index == expanded) ReturnToLayer(session);
                    else _ = EditEffect(layer, kind, index);
                }, translate: false);
                edit.Name = "InspectEffect" + index;
                edit.HorizontalAlignment = HorizontalAlignment.Stretch;
                edit.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                edit.Classes.Add("flat");
                edit.Padding = new Thickness(4, 0, 7, 0);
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
                edit.Content = PaintLayout.Columns("*,Auto", 3, caption,
                    Icons.Create(index == expanded ? Icons.ChevronUp : Icons.ChevronRight, 13, Palette.Weak));
                edit.Background = index == expanded ? Palette.Selected : Brushes.Transparent;
                list.Children.Add(PaintLayout.Columns("Auto,*", 1, visibility, edit));
            }
        }
        Refresh();
        refreshOptions += Refresh;
    }
}
