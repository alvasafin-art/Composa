using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>A modal window with a body and OK/Cancel. Enter accepts, Escape cancels.</summary>
public class DialogWindow : StudioWindow
{
    private readonly Button ok;
    private AI.AiInlineRun? generationRun;
    private bool generationVariants;
    protected readonly StackPanel Buttons;
    internal StackPanel FooterButtons => Buttons;

    public DialogWindow(string title, Control body, string okText = "OK", bool cancellable = true)
    {
        Title = Locale.Message(title);
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ok = Ui.TextButton(okText, Accept, accent: true);
        ok.MinHeight = 32;
        ok.IsDefault = true;
        Buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        Buttons.Styles.Add(new Style(x => x.OfType<Button>())
        {
            Setters = { new Setter(MinHeightProperty, 32d), new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Center) }
        });
        if (cancellable)
        {
            var cancel = Ui.TextButton("Cancel", Reject);
            cancel.Classes.Add("flat");
            cancel.Classes.Add("dialog-secondary");
            cancel.CornerRadius = Palette.Capsule;
            cancel.MinHeight = 32;
            cancel.IsCancel = true;
            Buttons.Children.Add(cancel);
        }
        Buttons.Children.Add(ok);
        Content = new StackPanel { Margin = new Thickness(18, 8, 18, 18), Children = { body, Buttons } };
    }

    public void SetCancelLabel(string label) => Buttons.Children.OfType<Button>().Single(b => b.IsCancel).Content = label;
    public void AddSecondaryAction(string label, Action action)
    {
        var button = Ui.TextButton(label, action);
        button.MinHeight = 32;
        Buttons.Children.Insert(0, button);
    }
    public Func<bool>? ValidateAccept { get; set; }

    public bool CanAccept
    {
        set
        {
            if (generationRun == null) ok.IsEnabled = value;
            else generationRun.Configure(value, generationVariants);
        }
    }

    internal void PlaceGenerationActions(Panel host, bool supportsVariants, Action<int> submitVariants)
    {
        var cancel = Buttons.Children.OfType<Button>().Single(b => b.IsCancel);
        Buttons.Children.Clear();
        Buttons.IsVisible = false;
        cancel.MinWidth = 48;
        cancel.Height = 28;
        generationVariants = supportsVariants;
        var canAccept = ok.IsEnabled;
        generationRun = new AI.AiInlineRun(ok, submitVariants, Reject, () => { });
        generationRun.Configure(canAccept, generationVariants);
        host.Children.Add(cancel);
        host.Children.Add(generationRun.View);
        ((StackPanel)Content!).Margin = new Thickness(8);
    }

    internal void SubmitGeneration() { if (ok.IsEnabled) Accept(); }

    public async Task<bool> Ask(Window owner) => await ShowDialog<bool?>(owner) == true;

    /// <summary>OK and Enter. A panel shown without <see cref="Ask"/> overrides these to act instead of closing with a result.</summary>
    protected virtual void Accept()
    {
        if (ValidateAccept?.Invoke() == false) return;
        Close(true);
    }
    /// <summary>Cancel and Escape.</summary>
    protected virtual void Reject() => Close(false);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.Escape) { Reject(); e.Handled = true; }
    }
}

public static class Prompts
{
    public static Task<bool> Confirm(Window owner, string title, string message, string okText = "OK") =>
        new DialogWindow(title, new TextBlock { Text = Locale.Message(message), MaxWidth = 420, TextWrapping = TextWrapping.Wrap }, okText).Ask(owner);

    public static Task Alert(Window owner, string title, string message) =>
        new DialogWindow(title, new TextBlock { Text = Locale.Message(message), MaxWidth = 460, TextWrapping = TextWrapping.Wrap }, cancellable: false).Ask(owner);

    /// <summary>Save / Don't Save / Cancel. Returns null for cancel.</summary>
    public static async Task<bool?> SaveChanges(Window owner, string name)
    {
        var dialog = new DialogWindow("Unsaved Changes", new TextBlock { Text = Locale.Message($"Save changes to \"{name}\" before closing?"), MaxWidth = 420, TextWrapping = TextWrapping.Wrap }, "Save");
        bool? result = null;
        var discard = Ui.TextButton("Don't Save", () => { result = false; dialog.Close(false); });
        ((StackPanel)((StackPanel)dialog.Content!).Children[1]).Children.Insert(0, discard);
        if (await dialog.Ask(owner)) return true;
        return result;
    }

    public static async Task<double?> Number(Window owner, string title, string label, double value, double min, double max, string unit = "px")
    {
        var result = value;
        var box = Ui.Number(value, min, max, v => result = v, width: 120);
        var dialog = new DialogWindow(title, Ui.Row(10, Ui.Label(label), box, Ui.Label(unit, Palette.Secondary)));
        dialog.Opened += (_, _) => box.Focus();
        return await dialog.Ask(owner) ? result : null;
    }

    /// <param name="preview">Called with the working color as it changes while the dialog is open, so what it colors can follow along. The caller puts the original back on Cancel.</param>
    public static async Task<SKColor?> Color(Window owner, string title, SKColor initial, Action<SKColor>? preview = null, Composa.ColorManagement.RgbProfile? profile = null, Control? anchor = null)
    {
        profile ??= Ui.WorkingProfile(owner);
        if (owner is MainWindow { Session: not null } editor)
            return await editor.PickPropertiesColor(title, initial, profile, preview, anchor);
        var display = Ui.DisplayProfile(owner);
        var model = DialogCanvasSampler.Editor(owner)?.Session?.Document.ColorMode ?? CanvasColorMode.RGB;
        var picker = new Controls.WorkingColorPicker(initial, profile, display, compact: anchor != null, colorMode: model, showSampleHint: false);
        if (anchor != null)
        {
            var flyout = new Flyout { Placement = PlacementMode.RightEdgeAlignedTop };
            var completion = new TaskCompletionSource<SKColor?>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool accepted = false;
            void Close(bool apply)
            {
                if (apply && owner.FocusManager?.GetFocusedElement() is Controls.PaintValueField field) field.CommitValue();
                accepted = apply;
                flyout.Hide();
            }
            var footer = Ui.Row(8, Ui.TextButton("Cancel", () => Close(false)), Ui.TextButton("Apply", () => Close(true), accent: true));
            footer.HorizontalAlignment = HorizontalAlignment.Right;
            var scroll = new ScrollViewer
            {
                Content = picker, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Max(160, (owner.Screens.ScreenFromWindow(owner)?.WorkingArea.Height ?? 800) / owner.RenderScaling - 160)
            };
            var body = Ui.Column(8, scroll, footer);
            var stopSampling = DialogCanvasSampler.Attach(owner, body, title, profile, picker.Set);
            // The popup can handle Escape before forwarding the keystroke to its contents.
            // Dismiss only the current level so the picker retains the draft.
            flyout.Closing += (_, args) =>
            {
                if (owner.IsVisible && stopSampling()) args.Cancel = true;
            };
            body.Name = "DialogColorPicker";
            body.Width = 272;
            body.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Handled || e.Key is not (Key.Enter or Key.Escape)) return;
                // The sampler handles field confirmation separately from accepting the flyout.
                if (e.Key == Key.Enter && e.Source is TextBox) return;
                e.Handled = true;
                if (!stopSampling()) Close(e.Key == Key.Enter);
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            flyout.Content = body;
            if (preview != null) picker.Changed += preview;
            flyout.Opened += (_, _) => body.Focus();
            flyout.Closed += (_, _) => completion.TrySetResult(accepted ? picker.Color : null);
            void OwnerClosed(object? sender, EventArgs args) => completion.TrySetResult(null);
            owner.Closed += OwnerClosed;
            var prior = FlyoutBase.GetAttachedFlyout(anchor);
            FlyoutBase.SetAttachedFlyout(anchor, flyout);
            try
            {
                flyout.ShowAt(anchor);
                return await completion.Task;
            }
            finally
            {
                owner.Closed -= OwnerClosed;
                if (FlyoutBase.GetAttachedFlyout(anchor) == flyout) FlyoutBase.SetAttachedFlyout(anchor, prior);
            }
        }
        if (preview != null) picker.Changed += preview;
        var content = Ui.Column(8, picker);
        DialogCanvasSampler.Attach(owner, content, title, profile, picker.Set);
        return await new DialogWindow(title, content).Ask(owner) ? picker.Color : null;
    }

}

public static partial class CanvasDialogs
{
    public static async Task<(int Width, int Height, Anchor Anchor)?> CanvasSize(Window owner, int currentWidth, int currentHeight)
    {
        int width = currentWidth, height = currentHeight;
        var anchor = Anchor.Center;
        var relative = false;
        var dimensions = new SizeFields(currentWidth, currentHeight, "LinkCanvasDimensions", linked: false,
            (w, h) => { width = w; height = h; });
        var relativeBox = Ui.Switch("Relative", false, v =>
        {
            relative = v;
            dimensions.SetRelative(v);
        });
        var anchors = new UniformGridPanel(3);
        var buttons = new List<ToggleButton>();
        foreach (var value in Enum.GetValues<Anchor>())
        {
            var button = new ToggleButton { Width = 26, Height = 26, IsChecked = value == anchor, Margin = new Thickness(1) };
            button.Click += (_, _) =>
            {
                anchor = value;
                foreach (var other in buttons) other.IsChecked = other == button;
            };
            buttons.Add(button);
            anchors.Children.Add(button);
        }
        var body = Ui.Column(12,
            Ui.Label(Locale.Message($"Current size: {currentWidth} × {currentHeight} px"), Palette.Secondary),
            dimensions.Row, relativeBox, Form(("Anchor", anchors)));
        if (!await new DialogWindow("Canvas Size", body).Ask(owner)) return null;
        if (relative) { width += currentWidth; height += currentHeight; }
        return (Math.Clamp(width, 1, DocumentLimits.MaxSide), Math.Clamp(height, 1, DocumentLimits.MaxSide), anchor);
    }

    public static async Task<(int Width, int Height, double Resolution)?> ImageSize(Window owner, int currentWidth, int currentHeight, double resolution)
    {
        int width = currentWidth, height = currentHeight;
        string PrintSize(int w, int h, double dpi) => Locale.Message($"{w * 25.4 / dpi:0.#} × {h * 25.4 / dpi:0.#} mm");
        // Reserve the widest readout before ShowDialog measures the size-to-content window.
        var printSize = Ui.Label(PrintSize(DocumentLimits.MaxSide, DocumentLimits.MaxSide, 1), Palette.Secondary, 12.5);
        printSize.Name = "ImagePrintSize";
        printSize.LineHeight = 18;
        printSize.Measure(Size.Infinity);
        printSize.Width = printSize.DesiredSize.Width + 4;
        void RefreshSize() => printSize.Text = PrintSize(width, height, resolution);
        RefreshSize();
        var dimensions = new SizeFields(currentWidth, currentHeight, "LinkImageDimensions", linked: true,
            (w, h) => { width = w; height = h; RefreshSize(); });
        var resolutionBox = Ui.Number(resolution, 1, 9600, v => { resolution = v; RefreshSize(); }, width: 80);
        StyleSizeNumber(resolutionBox, "Resolution");
        var body = Ui.Column(12,
            Ui.Label(Locale.Message($"Current size: {currentWidth} × {currentHeight} px"), Palette.Secondary),
            dimensions.Row, Form(("Resolution", Ui.Row(8, resolutionBox, Ui.Label(Locale.T("ppi"), Palette.Secondary), printSize))));
        if (!await new DialogWindow("Image Size", body).Ask(owner)) return null;
        return (width, height, resolution);
    }

    private static void StyleSizeNumber(NumericUpDown field, string label)
    {
        field.Height = 30;
        field.Padding = new Thickness(12, 0);
        Avalonia.Automation.AutomationProperties.SetName(field, Locale.T(label));
    }

    private sealed class SizeFields
    {
        private readonly NumericUpDown width;
        private readonly NumericUpDown height;
        private readonly ToggleButton link;
        private readonly int originalWidth;
        private readonly int originalHeight;
        private readonly Action<int, int> changed;
        private bool relative;
        private bool syncing;

        internal Control Row { get; }

        internal SizeFields(int originalWidth, int originalHeight, string linkName, bool linked, Action<int, int> changed)
        {
            this.originalWidth = originalWidth;
            this.originalHeight = originalHeight;
            this.changed = changed;
            width = Ui.Number(originalWidth, 1, DocumentLimits.MaxSide, _ => OnChange(widthEdited: true), width: double.NaN);
            height = Ui.Number(originalHeight, 1, DocumentLimits.MaxSide, _ => OnChange(widthEdited: false), width: double.NaN);
            width.MinWidth = height.MinWidth = 120;
            link = Ui.ProportionsLink(linkName, linked);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), ColumnSpacing = 8 };
            var heightField = Field("Height, px", height);
            Grid.SetColumn(link, 1);
            Grid.SetColumn(heightField, 2);
            row.Children.Add(Field("Width, px", width));
            row.Children.Add(link);
            row.Children.Add(heightField);
            Row = row;
        }

        private static Control Field(string label, NumericUpDown field)
        {
            StyleSizeNumber(field, label);
            return Ui.Column(5, Ui.Label(Locale.T(label), Palette.Secondary), field);
        }

        internal void SetRelative(bool value)
        {
            syncing = true;
            relative = value;
            width.Minimum = relative ? 1 - originalWidth : 1;
            height.Minimum = relative ? 1 - originalHeight : 1;
            width.Maximum = relative ? DocumentLimits.MaxSide - originalWidth : DocumentLimits.MaxSide;
            height.Maximum = relative ? DocumentLimits.MaxSide - originalHeight : DocumentLimits.MaxSide;
            width.Value = relative ? 0 : originalWidth;
            height.Value = relative ? 0 : originalHeight;
            syncing = false;
            Report();
        }

        private void OnChange(bool widthEdited)
        {
            if (syncing) return;
            if (link.IsChecked == true)
            {
                syncing = true;
                if (widthEdited)
                    height.Value = Partner(width, originalWidth, originalHeight);
                else
                    width.Value = Partner(height, originalHeight, originalWidth);
                syncing = false;
            }
            Report();
        }

        private int Partner(NumericUpDown field, int from, int to)
        {
            var actual = (double)(field.Value ?? 0) + (relative ? from : 0);
            var next = Math.Clamp(Math.Round(actual * to / from), 1, DocumentLimits.MaxSide);
            return (int)next - (relative ? to : 0);
        }

        private void Report() => changed((int)(width.Value ?? 0), (int)(height.Value ?? 0));
    }

    /// <summary>Labelled rows for dialog controls.</summary>
    public static Grid Form(params (string Label, Control Field)[] rows)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,12,*") };
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = Ui.Label(Locale.T(rows[i].Label), Palette.Secondary);
            label.Margin = new Thickness(0, 4);
            label.VerticalAlignment = rows[i].Field is TextBox { AcceptsReturn: true } or ScrollViewer
                ? VerticalAlignment.Top : VerticalAlignment.Center;
            Grid.SetRow(label, i);
            grid.Children.Add(label);
            Grid.SetRow(rows[i].Field, i);
            Grid.SetColumn(rows[i].Field, 2);
            rows[i].Field.Margin = new Thickness(0, 4);
            grid.Children.Add(rows[i].Field);
        }
        return grid;
    }

    private sealed class UniformGridPanel : Avalonia.Controls.Primitives.UniformGrid
    {
        public UniformGridPanel(int columns)
        {
            Columns = columns;
            HorizontalAlignment = HorizontalAlignment.Left;
        }
    }
}
