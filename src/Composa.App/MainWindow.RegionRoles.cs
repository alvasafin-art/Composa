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
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private void UpdateRegionListHeight() =>
        aiPropertyRegions.MaxHeight = dockRegionEditor?.ShowsReference == true
            ? Math.Clamp(inspectorHost.Bounds.Height * .8, 150, 350)
            : Math.Clamp(inspectorHost.Bounds.Height * .45, 90, 240);

    private string? RegionRoleEngine()
    {
        var task = EditorTask;
        if (!RegionPrompt.Supports(task) || PanelEngine(task) is not { } engine ||
            settings.RegionMode(engine.Id) != RegionDelivery.Coordinates ||
            aiTasks.ActiveWorkflow(task, engine, PanelUsesAssignedWorkflow(task)) != null) return null;
        return engine.Id switch
        {
            IdeogramWorkflow.EngineId => engine.Id,
            Flux3Workflow.EngineId when task != AiTaskKind.GenerateImage => engine.Id,
            _ => null
        };
    }

    // Text, role and source crop are a single draft until Enter or an outside click.
    private sealed class RegionEditor
    {
        private readonly MainWindow window;
        private readonly MenuFlyout menu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
        private readonly Button role = new()
        {
            Name = "RegionRole", Classes = { "flat" }, Padding = Palette.CompactCapsulePadding,
            Height = 26, MinHeight = 0, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        private readonly TextBlock caption = Ui.Label("", size: 12);
        private readonly StackPanel extra = new() { Spacing = 5, IsVisible = false };
        private PromptRegion draft;
        internal bool ShowsReference => extra.IsVisible;
        internal TextBox Input { get; }
        internal StackPanel Body { get; }
        internal PromptRegion Value => draft with { Prompt = Input.Text?.Trim() ?? "" };

        internal RegionEditor(MainWindow window, PromptRegion region, bool floating)
        {
            this.window = window;
            draft = region;
            Input = RegionTextBox(region);
            Body = Ui.Column(floating ? 7 : 5, Input);
            var hint = Ui.Label(Locale.T("Enter to save · Esc to cancel"), Palette.Secondary, 11);
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.HorizontalAlignment = HorizontalAlignment.Right;
            hint.TextTrimming = TextTrimming.CharacterEllipsis;
            if (window.RegionRoleEngine() is not { } engine)
            {
                if (floating) Body.Children.Add(hint);
                return;
            }
            var arrow = Ui.DropArrow(Palette.Secondary);
            arrow.Width = 9;
            arrow.Height = 6;
            arrow.Margin = new Thickness(0, 2, 0, 0);
            caption.VerticalAlignment = VerticalAlignment.Center;
            role.Content = Ui.Row(8, caption, arrow);
            role.Flyout = menu;
            menu.Closed += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (Body.IsAttachedToVisualTree()) Input.Focus();
            });
            var footer = new Grid { ColumnDefinitions = new(floating ? "Auto,*" : "*,Auto"), ColumnSpacing = 10 };
            if (floating)
            {
                role.Margin = new Thickness(-2, 0, 0, 0);
                footer.Children.Add(role);
                AddAt(footer, hint, 1);
            }
            else
            {
                var title = Ui.Label(Locale.T("Role"), Palette.Secondary, 12);
                title.VerticalAlignment = VerticalAlignment.Center;
                title.Margin = new Thickness(5, 0, 0, 0);
                footer.Children.Add(title);
                AddAt(footer, role, 1);
            }
            Body.Children.AddRange([footer, extra]);
            void Choice(string name, string label, PromptRegion next, bool selected, string placeholder = "Region prompt")
            {
                var item = new MenuItem { Name = "RegionRole" + name, Header = label, ToggleType = MenuItemToggleType.Radio, IsChecked = selected };
                if (engine == Flux3Workflow.EngineId && next.Flux?.Role == FluxRegionRole.Source)
                    Locale.Tip(item, "Draw a destination box and select this region there.");
                void Select()
                {
                    if (engine != Flux3Workflow.EngineId || next.Flux?.Role != FluxRegionRole.Reference ||
                        draft.Flux?.ReferenceKey != next.Flux.ReferenceKey)
                        draft = next;
                    foreach (var entry in menu.Items.OfType<MenuItem>()) entry.IsChecked = entry == item;
                    caption.Text = label;
                    AutomationProperties.SetName(role, Locale.T("Role") + " · " + label);
                    Input.PlaceholderText = Locale.T(placeholder);
                    extra.Children.Clear();
                    extra.IsVisible = false;
                    if (engine == Flux3Workflow.EngineId && draft.Flux is { Role: FluxRegionRole.Reference } source &&
                        window.aiReferences.FirstOrDefault(r => r.Key == source.ReferenceKey) is { } reference)
                    {
                        var preview = new ReferenceRegionPreview(reference.Preview, source.Crop, crop =>
                            draft = draft with { Flux = source with { Crop = crop } }) { Name = "RegionReferencePreview", Focusable = true, Cursor = new Cursor(StandardCursorType.Cross) };
                        extra.Children.Add(preview);
                        var help = Ui.Label(Locale.T("Drag to select · Click to reset"), Palette.Secondary, 11);
                        help.HorizontalAlignment = HorizontalAlignment.Center;
                        extra.Children.Add(help);
                        extra.IsVisible = true;
                    }
                    if (!floating)
                    {
                        window.UpdateRegionListHeight();
                        if (extra.IsVisible) Dispatcher.UIThread.Post(() => extra.BringIntoView());
                    }
                    Locale.Tip(role, engine == Flux3Workflow.EngineId && draft.Flux?.Role == FluxRegionRole.Source
                        ? "Draw a destination box and select this region there." : null);
                }
                menu.Items.Add(item);
                if (selected) Select();
                item.Click += (_, _) => Select();
            }
            if (engine == IdeogramWorkflow.EngineId)
            {
                Choice("Object", Locale.T("Object"), region with { IsText = false }, !region.IsText);
                Choice("Text", Locale.T("Text"), region with { IsText = true }, region.IsText, "Exact text to display");
                return;
            }

            void FluxChoice(string name, string label, FluxRegion? flux, string placeholder = "Region prompt")
            {
                var active = region.Flux;
                bool selected = flux == null ? active == null || active.Role == FluxRegionRole.InPlace :
                    active != null && active.Role == flux.Role && active.SourceNumber == flux.SourceNumber &&
                    active.ReferenceKey == flux.ReferenceKey;
                Choice(name, label, region with { Flux = selected ? active : flux }, selected, placeholder);
            }
            FluxChoice("InPlace", Locale.T("Edit in place"), null);
            FluxChoice("Add", Locale.T("New object"), new(FluxRegionRole.Add));
            FluxChoice("Remove", Locale.T("Remove"), new(FluxRegionRole.Remove));
            menu.Items.Add(new Separator());
            FluxChoice("Source", Locale.T("Source"), new(FluxRegionRole.Source), "Object to move (optional)");
            foreach (var other in window.session!.Document.PromptRegions)
                if (other.Number != region.Number && other.Enabled && other.Flux?.Role == FluxRegionRole.Source)
                    FluxChoice("Move" + other.Number, string.Format(Locale.T("From region {0}"), other.Number),
                        new(FluxRegionRole.Move, other.Number), "Describe the result");
            for (var i = 0; i < window.aiReferences.Count; i++)
                FluxChoice("Reference" + (i + 1), string.Format(Locale.T("From image {0}"), AiImageMention.FirstReference(window.EditorTask) + i),
                    new(FluxRegionRole.Reference, ReferenceKey: window.aiReferences[i].Key), "Describe the result");
            if (string.IsNullOrEmpty(caption.Text)) caption.Text = Locale.T("Select source");
        }

        internal bool Contains(Visual? source) => menu.IsOpen || source?.GetSelfAndVisualAncestors().Contains(Body) == true;

        internal void Watch(Action<bool> finish)
        {
            Body.KeyDown += (_, key) =>
            {
                if (menu.IsOpen || key.Key is not (Key.Enter or Key.Escape)) return;
                key.Handled = true;
                finish(key.Key == Key.Enter);
                window.canvas.Focus();
            };
            Body.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!menu.IsOpen && !Body.IsKeyboardFocusWithin) finish(true);
            });
        }
    }

    private sealed class ReferenceRegionPreview(Avalonia.Media.Imaging.Bitmap image, ReferenceCrop? initial,
        Action<ReferenceCrop?> changed) : Control
    {
        private Point? start;
        private ReferenceCrop? crop = initial;
        protected override Size MeasureOverride(Size availableSize) => new(0, 115);

        private Rect Frame
        {
            get
            {
                var size = image.Size;
                var scale = Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height);
                return new Rect(Bounds.Size).CenterRect(new Rect(0, 0, size.Width * scale, size.Height * scale));
            }
        }

        public override void Render(DrawingContext context)
        {
            var frame = Frame;
            context.DrawImage(image, frame);
            if (crop is not { } box) return;
            var selection = new Rect(frame.X + frame.Width * box.Left / 1000, frame.Y + frame.Height * box.Top / 1000,
                frame.Width * (box.Right - box.Left) / 1000, frame.Height * (box.Bottom - box.Top) / 1000);
            context.DrawRectangle(null, new Pen(Brushes.Black, 3), selection);
            context.DrawRectangle(null, new Pen(Brushes.White, 1.5), selection);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            var p = e.GetPosition(this);
            if (!Frame.Contains(p) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            Focus();
            start = p;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        private void Select(Point end)
        {
            if (start is not { } p) return;
            var frame = Frame;
            int X(double x) => Math.Clamp((int)Math.Round((x - frame.Left) * 1000 / frame.Width), 0, 1000);
            int Y(double y) => Math.Clamp((int)Math.Round((y - frame.Top) * 1000 / frame.Height), 0, 1000);
            var box = new ReferenceCrop(X(Math.Min(p.X, end.X)), Y(Math.Min(p.Y, end.Y)), X(Math.Max(p.X, end.X)), Y(Math.Max(p.Y, end.Y)));
            crop = box.Valid ? box : null;
            changed(crop);
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e) => Select(e.GetPosition(this));
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            if (start == null) return;
            Select(e.GetPosition(this));
            start = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => start = null;
    }
}
