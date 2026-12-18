using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Grid BuildCommandBar()
    {
        var menu = BuildMenu();
        var command = commands.First(c => c.Id == FindCommandId);
        var search = Ui.IconButton(Icons.Zoom, "Find Command", () => Execute(command), 15);
        search.Name = "FindCommandButton";
        search.Width = 32;
        search.Height = 30;
        search.Padding = default;
        search.Margin = new Thickness(0, 0, 6, 0);
        search.VerticalAlignment = VerticalAlignment.Top;
        search.PointerEntered += (_, _) => ToolTip.SetTip(search, Locale.T("Find Command") +
            (command.Gesture is { } key ? "  " + Shortcut.Label(key) : ""));
        AutomationProperties.SetName(search, Locale.T("Find Command"));
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Palette.Window };
        bar.Children.Add(menu);
        AddAt(bar, search, 1);
        return bar;
    }

    // Use the same choices as the rail. A shared gesture selects the current group member,
    // so don't advertise it as a direct shortcut to each of the other members.
    private IEnumerable<Shortcut> CatalogTools()
    {
        foreach (var (tool, icon, _) in ToolList)
        {
            if (!CanShowTool(tool)) continue;
            string category = tool switch
            {
                Tool.Move or Tool.Hand or Tool.Zoom => "View and navigation",
                Tool.Marquee or Tool.Lasso or Tool.Wand or Tool.Crop or Tool.Artboard or Tool.PromptRegion => "Selection and crop",
                Tool.Text or Tool.Shape or Tool.Pen => "Shapes and type",
                _ => "Paint and retouch"
            };
            var group = ToolGroup(tool);
            if (group.Count > 0)
            {
                if (tool == Tool.CloneStamp)
                    yield return new Shortcut("catalog:Patch", "Patch", category, null, () => SelectTool(Tool.Patch),
                        () => HasDocument) { SearchIcon = Icons.Patch };

                foreach (var choice in group)
                {
                    var member = new Shortcut("catalog:" + tool + ":" + choice.Name, choice.Name, category,
                        choice.IsCurrent() ? choice.Key() : null, choice.Name == "Clone Stamp" ? () => SelectTool(Tool.CloneStamp) : choice.Choose,
                        () => HasDocument && choice.Enabled?.Invoke() != false)
                    {
                        SearchIcon = choice.Icon,
                        SearchTerms = choice.Name switch
                        {
                            "Text on Path" => "текст по кругу надпись по окружности дуге кривой text along curve circle",
                            "Paint Bucket" => "заливка ведро залить цветом flood fill",
                            "Object Selection" => "выделить объект предмет select subject",
                            "Ellipse" => "круг овал circle oval",
                            "Healing Brush" => "ретушь исправить восстановить retouch",
                            _ => ""
                        }
                    };
                    yield return member;
                }
                continue;
            }
            string name = tool switch { Tool.PromptRegion => "AI region", Tool.RemoveObject => "Remove Object", _ => tool.ToString() };
            var key = tool switch
            {
                Tool.Brush => BrushKey, Tool.Eraser => EraserKey, Tool.Artboard => "Crop tool",
                Tool.PromptRegion or Tool.RemoveObject => "", _ => name + " tool"
            };
            yield return new Shortcut("catalog:" + tool, name, category, toolKeys.FirstOrDefault(c => c.Id == key)?.Gesture,
                () => SelectTool(tool), () => HasDocument) { SearchIcon = icon };
        }
    }

    private IEnumerable<Shortcut> InspectorCommands()
    {
        bool Available() => HasStandardOptions && session is { IsEditingChannel: false, IsEditingMask: false, ActiveLayer: { } layer } s &&
            s.Document.SelectedLayerIds.Count == 1 && !s.PixelsLocked(layer) && !editingFilterProperties &&
            optionsPresentation.DetailLayer == null && s.WarpEdit == null && layoutProposal == null;
        Shortcut Property(string label, string field, Func<bool> enabled, string requirement, string terms) =>
            new("property:" + field, label, "Properties", null, () => FocusProperty(field), enabled, viewOnly: true)
            { UnavailableReason = requirement, SearchTerms = terms };
        foreach (var (name, suffix, terms) in new[]
        {
            ("Width", "W", "ширина размер width"), ("Height", "H", "высота размер height"),
            ("Rotation (degrees)", "Rotation", "угол поворот повернуть rotation")
        })
            yield return Property(name, (session?.Tool == Tool.Move ? "" : "Object") + "Transform" + suffix,
                () => Available() && session is { IsEditingText: false, ActiveLayer: { Pixels: not null, PlacedGradient: null, IsAdjustment: false } },
                "Select a layer first.", terms);
        yield return Property("Corner radius", "CommonCornerRadius", () => Available() && session!.ActiveLayer!.Shape?.IsRectangle() == true,
            "Select a rectangle first.", "углы скруглить закруглить скругление углов радиус round corners rounding");
        yield return Property("Letter spacing", "InspectorTracking", () => Available() && session!.ActiveLayer!.Text != null,
            "Select a text layer first.", "межбуквенный интервал расстояние между буквами tracking character spacing");
        yield return Property("Font size", "TextSize", () => Available() && session!.ActiveLayer!.Text != null,
            "Select a text layer first.", "кегль размер текста шрифта type size");
        if (session?.ActiveLayer is { } selected && session.CanCreateTextOnPath(selected) && Available())
            yield return new Shortcut("property:PathType", "Text on Path", "Properties", null,
                () => { if (session?.ActiveLayer is { } path && session.BeginTextOnPath(path) is { } text) BeginTextEdit(text); },
                () => Available() && session!.CanCreateTextOnPath(session.ActiveLayer!))
            { SearchTerms = "надпись по кругу текст по окружности дуге кривой text along curve circle" };
        yield return new Shortcut("property:MaskDensity", "Layer mask", "Properties", null,
            () => { if (session?.ActiveLayer is { } layer) { EditMaskProperties(layer); FocusProperty("MaskDensity", reveal: false); } },
            () => session is { ActiveLayer.Mask: not null, IsEditingChannel: false, IsEditingText: false } && !editingFilterProperties)
        { UnavailableReason = "Select a layer with a mask first.", SearchTerms = "плотность растушевка растушёвка маски mask density feather" };
    }

    private void FocusProperty(string field, bool reveal = true)
    {
        if (reveal) RevealPropertyPane();
        var target = propertiesView.Content;
        Dispatcher.UIThread.Post(() =>
        {
            if (target != propertiesView.Content || target is not Control root) return;
            var control = inspectorHost.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == field);
            if (control == null || !control.IsVisible) return;
            foreach (var ancestor in control.GetVisualAncestors().OfType<StackPanel>())
                if (!ancestor.IsVisible && ancestor.Tag is Action expand) expand();
            control.BringIntoView();
            control.Classes.Add("property-result");
            DispatcherTimer.RunOnce(() => control.Classes.Remove("property-result"), TimeSpan.FromSeconds(1.2));
            if (control is NumericUpDown number && number.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } input)
            {
                input.Focus(NavigationMethod.Tab);
                input.SelectAll();
            }
            else control.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }
}
