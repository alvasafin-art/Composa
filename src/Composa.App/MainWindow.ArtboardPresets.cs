using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly record struct ArtboardSize(string Name, int Width, int Height);

    // UI and device layouts use logical pixels. Print presets match New Canvas.
    private static readonly (string Label, ArtboardSize[] Sizes)[] ArtboardGroups =
    [
        ("Phone", [
            new("iPhone 16 Pro", 402, 874), new("iPhone 16 Pro Max", 440, 956),
            new("iPhone 16", 393, 852), new("iPhone SE", 375, 667),
            new("Android", 360, 800), new("Android · Large", 412, 915)]),
        ("Tablet", [
            new("iPad mini", 744, 1133), new("iPad Air", 820, 1180),
            new("iPad Pro 12.9″", 1024, 1366), new("Android", 800, 1280)]),
        ("Computers", [
            new("Laptop", 1366, 768), new("Desktop monitor", 1440, 1024),
            new("MacBook Air", 1280, 832), new("Full HD", 1920, 1080),
            new("QHD", 2560, 1440), new("4K", 3840, 2160)]),
        ("Presentation", [
            new("16:9 · Full HD", 1920, 1080), new("16:9 · HD", 1280, 720),
            new("16:10", 1920, 1200), new("4:3", 1600, 1200)]),
        ("Watch", [
            new("40 mm", 162, 197), new("44 mm", 184, 224), new("45 mm", 198, 242), new("49 mm", 205, 251)]),
        ("Paper", [
            new("A3", 3508, 4961), new("A4", 2480, 3508), new("A5", 1748, 2480),
            new("US Letter", 2550, 3300), new("Photo 4 × 6 in", 1200, 1800)]),
        ("Social media", [
            new("Square post", 1080, 1080), new("Portrait card", 1080, 1350),
            new("Story / Reel", 1080, 1920), new("Ad landscape", 1200, 628),
            new("Web banner", 1920, 640), new("YouTube channel banner", 2560, 1440)])
    ];

    private readonly HashSet<string> expandedArtboardGroups = ["Phone"];

    private void MakeArtboardFromSelection()
    {
        if (session is not { CanMakeArtboardFromSelection: true } target || embeddedTabs.ContainsKey(target) || IsDragging) return;
        try
        {
            target.MakeArtboardFromSelection(CanvasView.NextArtboardName(target));
            canvas.Focus();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { ShowProblem(Locale.Message(error.Message)); }
    }

    private void ConvertCanvasToArtboard()
    {
        if (session is not { ActiveArtboard: null, IsInteracting: false } target || IsDragging ||
            canvas.CanCreateArtboard?.Invoke() == false) return;
        target.ConvertToArtboards(CanvasView.OriginalArtboardName(target));
        if (target.ActiveArtboard is { } active) target.FocusArtboard(active.Id);
    }

    private void BeginDrawingArtboard()
    {
        if (session is not { IsInteracting: false } || IsDragging || canvas.CanCreateArtboard?.Invoke() == false) return;
        SelectTool(WorkspaceTool);
        canvas.ArmArtboardDrawing();
        ShowNote("Drag on the canvas to create an artboard.");
    }

    private void AddArtboardOptions(StackPanel row, EditorSession target)
    {
        var convert = Flat("Convert to Artboard", ConvertCanvasToArtboard);
        convert.Name = "ConvertCanvasToArtboard";
        var fromSelection = Flat("Create Artboard from Selection", MakeArtboardFromSelection);
        fromSelection.Name = "ArtboardFromSelection";
        var draw = Flat("Draw Artboard", BeginDrawingArtboard);
        draw.Name = "DrawArtboard";
        var fit = Flat("Fit All Artboards", canvas.FitAllArtboards);
        void Refresh()
        {
            var allowed = canvas.CanCreateArtboard?.Invoke() != false;
            convert.IsVisible = target.ActiveArtboard == null;
            fit.IsVisible = !convert.IsVisible;
            convert.IsEnabled = draw.IsEnabled = allowed;
            fromSelection.IsEnabled = allowed && target.CanMakeArtboardFromSelection;
        }
        Refresh();
        refreshOptions += Refresh;
        row.Children.AddRange([convert, fromSelection, draw, fit]);
    }

    private void BuildArtboardPresets(StackPanel body, EditorSession target, bool alongsideBoard)
    {
        if (embeddedTabs.ContainsKey(target))
        {
            var message = Ui.Label(Locale.T("Create artboards in the parent document."), Palette.Secondary);
            message.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(message);
            return;
        }
        var binding = optionsTarget;
        void Create(int width, int height, string? name = null)
        {
            if (session is not { } editor || binding != optionsTarget || editor.Tool != Tool.Artboard ||
                editor.IsInteracting || IsDragging || embeddedTabs.ContainsKey(editor)) return;
            var bounds = editor.Artboards.Count == 0 ? editor.Document.Bounds :
                editor.Artboards.Aggregate(SKRectI.Empty, (all, board) => Composa.Model.Geometry.Union(all, board.Bounds));
            int x = bounds.Right + 64;
            if (x > Artboard.MaxPosition) x = bounds.Left - width - 64;
            try
            {
                editor.AddArtboard(name ?? CanvasView.NextArtboardName(editor), SKRectI.Create(x, bounds.Top, width, height));
                canvas.FitAllArtboards();
                canvas.Focus();
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { ShowProblem(Locale.Message(error.Message)); }
        }

        if (alongsideBoard) body.Children.Add(InspectorRule());
        body.Children.Add(InspectorHeading(alongsideBoard ? "New Artboard" : "Custom size"));
        NumericUpDown Dimension(string key, int initial)
        {
            var number = Ui.Number(initial, 1, DocumentLimits.MaxSide, _ => { });
            number.Name = "NewArtboard" + key;
            return number;
        }
        var width = Dimension("Width", target.Document.Width);
        var height = Dimension("Height", target.Document.Height);
        var add = Ui.IconButton(Icons.Plus, "Create Artboard", () => Create((int)(width.Value ?? 1), (int)(height.Value ?? 1)));
        add.Name = "CreateCustomArtboard";
        body.Children.Add(InspectorRail(PropertyPair(GeometryCell(Ui.Label("W"), width), GeometryCell(Ui.Label("H"), height), 175), add));
        AutomationProperties.SetName(width, Locale.T("Width"));
        AutomationProperties.SetName(height, Locale.T("Height"));
        body.Children.Add(InspectorRule());
        var groups = Ui.Column(2);
        groups.Name = "ArtboardPresets";
        body.Children.Add(groups);
        foreach (var (group, sizes) in ArtboardGroups)
        {
            var section = Ui.Column(1);
            var toggle = new Button
            {
                Name = "ArtboardGroup" + group.Replace(" ", ""), Classes = { "flat" },
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = 32, Padding = new Thickness(4, 0, 6, 0), CornerRadius = Palette.FieldRadius
            };
            var title = Locale.T(group);
            AutomationProperties.SetName(toggle, title);
            void Expand(bool open)
            {
                section.IsVisible = open;
                var arrow = Icons.Create(open ? Icons.ChevronDown : Icons.ChevronRight, 14, Palette.Secondary);
                var heading = Ui.Label(title, Palette.Foreground, 13, FontWeight.SemiBold);
                heading.VerticalAlignment = VerticalAlignment.Center;
                toggle.Content = PaintLayout.Columns("16,*", 6, arrow, heading);
                if (!open || section.Children.Count > 0) return;
                foreach (var size in sizes)
                {
                    var caption = Locale.T(size.Name);
                    var dimensions = $"{size.Width} × {size.Height}";
                    var name = Ui.Label(caption);
                    name.TextTrimming = TextTrimming.CharacterEllipsis;
                    name.VerticalAlignment = VerticalAlignment.Center;
                    var item = new Button
                    {
                        Name = "ArtboardSize" + size.Width + "x" + size.Height, Tag = size,
                        Classes = { "flat" }, Height = 30, CornerRadius = Palette.FieldRadius,
                        Padding = new Thickness(26, 0, 8, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = PaintLayout.Columns("*,Auto", 5, name, PaintLayout.Caption(dimensions))
                    };
                    AutomationProperties.SetName(item, $"{caption} · {dimensions}");
                    ToolTip.SetTip(item, $"{caption} · {dimensions}");
                    item.Click += (_, _) => Create(size.Width, size.Height, caption);
                    section.Children.Add(item);
                }
            }
            Expand(expandedArtboardGroups.Contains(group));
            toggle.Click += (_, _) =>
            {
                if (!expandedArtboardGroups.Add(group)) expandedArtboardGroups.Remove(group);
                Expand(expandedArtboardGroups.Contains(group));
            };
            groups.Children.Add(toggle);
            groups.Children.Add(section);
        }
    }
}
