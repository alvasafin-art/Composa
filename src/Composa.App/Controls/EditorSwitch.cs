using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;

namespace Composa.App.Controls;

// Keep CheckBox's checked state, labelled content, keyboard handling and automation contract.
internal sealed class EditorSwitch : CheckBox
{
    internal bool Inline { get; set; }
    private Border? track;
    private Border? thumb;
    private Grid? layout;
    private TextBlock? stateLabel;
    private static readonly FuncDataTemplate<string> SwitchCaption = new((label, _) =>
    {
        var caption = Ui.Label(label, Palette.Subheading);
        caption.TextWrapping = TextWrapping.Wrap;
        return caption;
    });

    protected override Type StyleKeyOverride => typeof(CheckBox);

    public EditorSwitch(bool showState = false)
    {
        MinHeight = 28;
        Padding = new Thickness(0, 3);
        if (!showState) VerticalAlignment = VerticalAlignment.Top;
        Template = new FuncControlTemplate<EditorSwitch>((owner, names) =>
        {
            var dot = new Border
            {
                Width = 11, Height = 11, CornerRadius = Palette.Capsule,
                Background = Palette.OnActive, VerticalAlignment = VerticalAlignment.Center
            };
            var rail = new Border
            {
                Width = 25, Height = 15, CornerRadius = Palette.Capsule,
                Padding = new Thickness(1, 0), BorderThickness = new Thickness(1),
                VerticalAlignment = showState || owner.Inline ? VerticalAlignment.Center : VerticalAlignment.Top,
                Margin = showState || owner.Inline ? default : new Thickness(0, 1, 0, 0), Child = dot
            };
            var content = new ContentPresenter
            {
                Name = "PART_ContentPresenter", RecognizesAccessKey = true,
                VerticalAlignment = owner.Inline ? VerticalAlignment.Center : VerticalAlignment.Top,
                [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentProperty),
                ContentTemplate = owner.ContentTemplate ?? SwitchCaption
            };
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(showState ? "Auto,Auto" : "Auto,*"),
                ColumnSpacing = owner.Inline ? 6 : showState || owner.Content is not (null or "") ? 8 : 0,
                Margin = owner.Padding, Background = Brushes.Transparent
            };
            owner.stateLabel = null;
            if (showState)
            {
                owner.stateLabel = Ui.Label("");
                Grid.SetColumn(rail, 1);
                row.Children.Add(owner.stateLabel);
            }
            else
            {
                names.Register(content.Name, content);
                Grid.SetColumn(content, 1);
                row.Children.Add(content);
            }
            row.Children.Add(rail);
            owner.layout = row;
            owner.track = rail;
            owner.thumb = dot;
            owner.UpdateAppearance();
            return row;
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCheckedProperty || change.Property == IsFocusedProperty || change.Property == IsEffectivelyEnabledProperty)
            UpdateAppearance();
    }

    private void UpdateAppearance()
    {
        if (track is not { } rail || thumb is not { } dot) return;
        var on = IsChecked == true;
        bool active = on && IsEffectivelyEnabled;
        rail.Background = active ? Palette.SwitchOn : Palette.Edge;
        rail.BorderBrush = IsFocused ? Palette.Foreground : Brushes.Transparent;
        if (layout != null) layout.Opacity = IsEffectivelyEnabled ? 1 : .48;
        dot.Background = active ? Palette.SwitchThumb : Palette.Foreground;
        dot.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (stateLabel != null) stateLabel.Text = Locale.T(on ? "On" : "Off");
    }
}
