using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Composa.App.Controls;
using Composa.Model;
using Composa.Filters;
using Composa.Editing;

namespace Composa.App;

public sealed partial class MainWindow
{
    // The inspector can be retargeted without replacing its controls. Resolve the active
    // entity on every invocation, and expire flyout actions when the selection changes.
    private Control? ObjectActions()
    {
        if (session is not { ActiveLayer: { } layer } s || !HasStandardOptions || s.IsEditingChannel) return null;
        var multiple = s.Document.SelectedLayerIds.Count > 1;
        string? primary = s.IsEditingSmartFilterMask ? "Back to layer" :
            s.IsEditingMask ? "Invert Layer Mask" : multiple ? "Group Selected Layers" :
            layer.Locks.HasFlag(LayerLocks.Pixels) ? "Unlock" : s.PixelsLocked(layer) ? null :
            layer.IsSmartObject ? "Edit Smart Object Contents" :
            layer.Text != null ? (s.Tool is Tool.Text or Tool.VerticalText or Tool.TextOnPath ? null : "Edit Text") :
            layer.Shape != null ? (s.Tool is Tool.Move or Tool.Pen or Tool.Shape ? null : "Edit points") :
            layer.IsGroup ? "Ungroup" : layer.SmartFilters.Length > 0 ? "Smart Filters" :
            s.CanReplacePhoto(layer) ? "Replace Image…" : null;
        var buttons = Ui.Row(2);
        var binding = optionsTarget;
        bool Ready() => session != null && binding == optionsTarget && !IsDragging && !editingFilterProperties &&
            finishColor == null && session.ActiveLayer != null && !session.IsInteracting;
        if (primary != null)
        {
            var label = primary switch
            {
                "Group Selected Layers" => "Group layers", "Edit Smart Object Contents" => "Contents…",
                "Invert Layer Mask" => "Invert", "Replace Image…" => "Replace…", "Edit Text" => "Edit",
                "Smart Filters" => "Filters", "Unlock" => "Unlock pixels", _ => primary
            };
            var action = Ui.TextButton(label, () =>
            {
                if (!Ready() || session is not { ActiveLayer: { } item } current) return;
                switch (primary)
                {
                    case "Back to layer": current.EditRgbChannels(changeView: false); current.NotifyLayersChanged(); break;
                    case "Unlock": current.SetLayerLocks(item, item.Locks & ~LayerLocks.Pixels); break;
                    case "Replace Image…": _ = ReplaceLayoutImage(current, item); break;
                    case "Edit points": canvas.EditVectorMask = false; SelectTool(Tool.Pen); break;
                    case "Smart Filters":
                        var filters = new List<object>();
                        foreach (var filter in item.SmartFilters)
                        {
                            var entry = new MenuItem { Header = $"{filters.Count + 1}. {Locale.T(FilterSettings.DisplayName(filter.Settings.Kind))}…" };
                            entry.Click += (_, _) =>
                            {
                                if (Ready() && session == current && current.ActiveLayer == item && item.SmartFilters.Contains(filter))
                                    _ = SmartFilter(filter.Settings.Kind, item, filter);
                            };
                            filters.Add(entry);
                        }
                        CanvasCommandFlyout(filters)?.ShowAt(buttons);
                        break;
                    default: Execute(commands.First(c => c.Id == primary)); break;
                }
            });
            action.Name = "PrimaryObjectAction";
            action.Classes.Add("flat");
            action.MinWidth = 0;
            action.MinHeight = 28;
            action.FontSize = 12;
            action.Padding = new Thickness(5, 0);
            DockRow.SupportingAction(action);
            Locale.Tip(action, primary);
            buttons.Children.Add(action);
        }
        var more = Ui.IconButton(Icons.ChevronDown, "Layer actions", () => { }, 14);
        more.Name = "LayerActions";
        more.Padding = default;
        more.Width = more.Height = 28;
        DockRow.SupportingAction(more, Palette.Weak);
        more.Click += (_, _) =>
        {
            if (!Ready() || session is not { ActiveLayer: { } item } current) return;
            var entries = new List<object>();
            var revision = current.Revision;
            void AddCommand(string id)
            {
                var cmd = commands.First(c => c.Id == id);
                if (cmd.Enabled?.Invoke() == false) return;
                var option = new MenuItem { Header = cmd.Item?.Header ?? Locale.T(cmd.Title), InputGesture = cmd.Gesture };
                option.Click += (_, _) =>
                {
                    if (Ready() && current == session && current.Revision == revision && current.ActiveLayer == item &&
                        cmd.Enabled?.Invoke() != false) Execute(cmd);
                };
                entries.Add(option);
            }
            if (current.IsEditingMask)
            {
                if (!current.IsEditingSmartFilterMask)
                {
                    AddCommand("Apply Layer Mask");
                    AddCommand(item.MaskLinked ? "Unlink Layer Mask" : "Link Layer Mask");
                    var back = new MenuItem { Header = Locale.T("Back to layer") };
                    back.Click += (_, _) =>
                    {
                        if (!Ready() || session != current || current.ActiveLayer != item) return;
                        current.EditRgbChannels(changeView: false);
                        current.NotifyLayersChanged();
                    };
                    entries.Add(back);
                }
            }
            else
            {
                if (current.Document.SelectedLayerIds.Count == 1 && !current.PixelsLocked(item))
                {
                    if (item.IsSmartObject) AddCommand("Replace Smart Object Contents");
                    else AddCommand("Convert to Smart Object");
                    if (current.Selection == null && (item.Shape != null || item.Text != null)) AddCommand("Add Layer Mask");
                    if (!item.IsLive && current.CanEditPixels) AddCommand("Camera Raw Filter");
                }
                if (entries.Count > 0) entries.Add(new Separator());
                foreach (var entry in CanvasCommands(current, item, transform: false, onCanvas: true))
                {
                    if (entry is MenuItem menuItem && primary is "Edit Text" or "Group Selected Layers" &&
                        Equals(menuItem.Header, commands.First(c => c.Id == primary).Item?.Header)) continue;
                    if (entry is Separator && (entries.Count == 0 || entries[^1] is Separator)) continue;
                    entries.Add(entry);
                }
            }
            CanvasCommandFlyout(entries)?.ShowAt(more);
        };
        if (!s.IsEditingSmartFilterMask) buttons.Children.Add(more);
        return buttons;
    }
}
