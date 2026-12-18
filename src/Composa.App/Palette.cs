using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Composa.App;

public static class Palette
{
    internal static readonly BoxShadows PopupShadow = BoxShadows.Parse("0 4 14 0 #40000000");
    internal static readonly CornerRadius FieldRadius = new(6);
    internal static readonly CornerRadius Capsule = new(100);
    internal static readonly Thickness CapsuleTextPadding = new(12, 0);
    internal static readonly Thickness CompactCapsulePadding = new(8, 0);
    internal static readonly CornerRadius SettingsCardRadius = new(14);
    internal const double ProgressHeight = 4;
    internal static readonly AttachedProperty<bool> UpdatedControlsProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, bool>("UpdatedControls", typeof(Palette), defaultValue: true, inherits: true);
    internal static readonly Geometry Chevron = Geometry.Parse("M0 1.3 Q0 .5 .9 .5 L5.5 4.9 L10.1 .5 Q11 .5 11 1.3 Q11 1.7 10.7 2 L6.2 6.5 Q5.5 7.2 4.8 6.5 L.3 2 Q0 1.7 0 1.3 Z");

    // Controls, icons and custom drawing pens keep these brushes for their lifetime.
    // Updating their colors also updates open dialogs and already-created panel content.
    private static readonly List<(SolidColorBrush Brush, Color Classic, Color Dark, Color Light)> colors = new();
    private static SolidColorBrush Brush(string classic, string light, string? dark = null)
    {
        var original = Color.Parse(classic);
        var brush = new SolidColorBrush(original);
        colors.Add((brush, original, dark == null ? original : Color.Parse(dark), Color.Parse(light)));
        return brush;
    }

    public static readonly SolidColorBrush Window = Brush("#202122", "#E7E8E9", "#202123");
    internal static readonly SolidColorBrush SettingsSidebar = Brush("#202122", "#F0F1F2", "#191A1C");
    internal static readonly SolidColorBrush SettingsLine = Brush("#3B3D3F", "#CDD0D2", "#36383A");
    internal static readonly SolidColorBrush SettingsFieldLine = Brush("#424548", "#C9CCCE", "#404246");
    internal static readonly SolidColorBrush SettingsConnectionError = Brush("#E87575", "#AE3535");
    internal static readonly SolidColorBrush SettingsLink = Brush("#E0E2E3", "#36393D", "#D2D5D7");
    internal static readonly SolidColorBrush SettingsSelection = Brush("#414345", "#D9DBDE", "#393B3F");
    internal static readonly SolidColorBrush SettingsWarning = Brush("#452C38", "#FCE4EB");
    internal static readonly SolidColorBrush SettingsWarningText = Brush("#FFAAB8", "#A01839");
    internal static readonly SolidColorBrush SettingsSuccess = Brush("#263B32", "#D6EDE0");
    internal static readonly SolidColorBrush SettingsSuccessText = Brush("#83CFA2", "#346C48");
    public static readonly SolidColorBrush Panel = Brush("#262728", "#F5F5F5", "#242527");
    public static readonly SolidColorBrush PanelRaised = Brush("#303133", "#FAFAFA", "#2E3032");
    public static readonly SolidColorBrush Divider = Brush("#18191A", "#CDCECF", "#121315");
    public static readonly SolidColorBrush Foreground = Brush("#EDEDEE", "#242424", "#E8E9EA");
    public static readonly SolidColorBrush Secondary = Brush("#B4B6BA", "#55585B", "#B3B5B9");
    internal static readonly SolidColorBrush Subheading = Brush("#D3D5D8", "#414347", "#CFD1D3");
    internal static readonly SolidColorBrush SampleEdge = Brush("#50FFFFFF", "#55000000");
    internal static readonly SolidColorBrush IconForeground = Brush("#D0D1D3", "#404346", "#C9CBCD");
    internal static readonly SolidColorBrush Weak = Brush("#9FA3A8", "#606367", "#A0A4A9");
    internal static readonly SolidColorBrush ActiveIndicator = Brush("#E0E2E3", "#383A3D", "#D1D4D6");
    internal static readonly SolidColorBrush Rule = Brush("#3B3D3F", "#D7D9DB", "#3A3C3F");
    internal static readonly SolidColorBrush SegmentTrack = Brush("#212223", "#DFE1E3", "#1F2022");
    internal static readonly SolidColorBrush OnPrimary = Brush("#212224", "#FFFFFF", "#202123");
    public static readonly SolidColorBrush Accent = Brush("#E0E2E3", "#46484A", "#C3C5C8");
    public static readonly SolidColorBrush Selected = Brush("#414345", "#D5D7DA", "#3B3D41");
    internal static readonly SolidColorBrush RaisedIconWell = Brush("#36383A", "#E3E5E7", "#2D2F31");
    public static readonly SolidColorBrush Hover = Brush("#393B3D", "#E0E2E4", "#393B3E");
    public static readonly SolidColorBrush Field = Brush("#323436", "#E9EAEB", "#303235");
    internal static readonly SolidColorBrush ArtboardHeader = Brush("#191A1C", "#DFE1E3", "#1A1B1D");
    internal static readonly SolidColorBrush PaintInput = Brush("#222426", "#E5E6E8", "#202224");
    internal static readonly SolidColorBrush FieldEditing = Brush("#18191A", "#FFFFFF", "#141516");
    public static readonly SolidColorBrush Edge = Brush("#595C60", "#A5A8AC", "#53565B");
    internal static readonly SolidColorBrush Active = Brush("#D0D2D4", "#505357", "#111214");
    internal static readonly SolidColorBrush ActiveHover = Brush("#E0E2E3", "#444649", "#17181A");
    internal static readonly SolidColorBrush ActivePressed = Brush("#BDBFC1", "#303234", "#0B0C0D");
    internal static readonly SolidColorBrush SwitchOn = Brush("#D0D2D4", "#444649", "#D0D2D4");
    internal static readonly SolidColorBrush SwitchThumb = Brush("#212224", "#FFFFFF", "#212224");
    internal static readonly SolidColorBrush OnActive = Brush("#212224", "#FFFFFF", "#F0F1F2");
    internal static readonly SolidColorBrush ActionText = Brush("#222326", "#FFFFFF", "#F1F1F1");
    internal static readonly SolidColorBrush SegmentSelected = Brush("#535559", "#FFFFFF", "#515357");
    internal static readonly SolidColorBrush SegmentHover = Brush("#393B3D", "#C5C9CE", "#36383A");
    internal static readonly SolidColorBrush SegmentText = Brush("#F6F7F7", "#1F2021", "#F2F3F4");
    private static readonly SolidColorBrush Primary = Brush("#E0E2E3", "#393B3D", "#DBDEE0");
    private static readonly SolidColorBrush PrimaryHover = Brush("#F6F7F7", "#26282A", "#EFF1F2");
    private static readonly SolidColorBrush PrimaryPressed = Brush("#C4C7C9", "#1C1E20", "#BBBEC1");
    internal static readonly SolidColorBrush DropFill = Brush("#34D8DADD", "#34555555", "#34B8B8B8");
    internal static readonly SolidColorBrush SliderFill = Brush("#515457", "#C7C9CC", "#4B4D50");
    internal static readonly SolidColorBrush Pasteboard = Brush("#1E1E1E", "#D3D3D3");
    internal static readonly SolidColorBrush SwatchOutline = Brush("#FFFFFF", "#777777");
    internal static readonly SolidColorBrush DialFace = Brush("#1F1F1F", "#E5E5E5");
    internal static readonly SolidColorBrush DialRim = Brush("#454545", "#AAAAAA");
    internal static readonly SolidColorBrush DialTick = Brush("#3A3A3A", "#BCBCBC");
    internal static readonly SolidColorBrush ActiveTab = Brush("#36383B", "#D7D9DB", "#37393B");
    internal static readonly SolidColorBrush StopSelection = Brush("#414345", "#CECECE", "#393B3D");
    private static readonly SolidColorBrush Action = Brush("#D0D2D4", "#505357", "#121315");
    internal static readonly SolidColorBrush ActionHover = Brush("#EBEDEF", "#414345", "#1C1D1F");

    internal static readonly SolidColorBrush[] AiImageColors =
    [
        Brush("#7AB8FF", "#175694"), Brush("#F1B369", "#874300"), Brush("#7CD9AD", "#006044"),
        Brush("#D2A7FF", "#6A3C9E"), Brush("#F594AB", "#98244D"), Brush("#70DCEB", "#00636D"),
        Brush("#E1D879", "#6B5900")
    ];

    internal static void StyleHorizontalSlider(Slider slider, double thumbSize)
    {
        slider.Resources["SliderPreContentMargin"] = GridLength.Star;
        slider.Resources["SliderPostContentMargin"] = GridLength.Star;
        slider.Resources["SliderHorizontalHeight"] = slider.Height;
        slider.Resources["SliderHorizontalThumbHeight"] = slider.Resources["SliderHorizontalThumbWidth"] = thumbSize;
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            slider.Resources["SliderTrackFill" + state] = SliderFill;
            slider.Resources["SliderTrackValueFill" + state] = ActiveIndicator;
            slider.Resources["SliderThumbBackground" + state] = state switch
            {
                "Pressed" => Weak,
                "PointerOver" => Foreground,
                _ => IconForeground
            };
        }
    }

    internal static Color AccentColor(EditorTheme theme, string accent)
    {
        var light = theme == EditorTheme.LightNeutral;
        return Color.Parse(accent switch
        {
            "blue" => light ? "#225FC2" : "#96C1FF",
            "mint" => light ? "#086B58" : "#7ADDC1",
            "terracotta" => light ? "#A44830" : "#F2A78F",
            "lilac" => light ? "#7150B3" : "#C9AFFF",
            _ => light ? "#46484A" : "#E0E2E3"
        });
    }

    internal static void ApplyAccent(EditorTheme theme, string accent)
    {
        if (accent is not ("blue" or "mint" or "lilac" or "terracotta")) return;
        var color = AccentColor(theme, accent);
        Primary.Color = Accent.Color = ActiveIndicator.Color = Active.Color = Action.Color = color;
        var dark = theme != EditorTheme.LightNeutral;
        Color Shade(double amount)
        {
            byte Blend(byte channel) => (byte)(channel + ((amount > 0 ? 255 : 0) - channel) * Math.Abs(amount));
            return Color.FromRgb(Blend(color.R), Blend(color.G), Blend(color.B));
        }
        PrimaryHover.Color = ActionHover.Color = ActiveHover.Color = Shade(dark ? .16 : -.12);
        PrimaryPressed.Color = ActivePressed.Color = Shade(dark ? -.12 : -.24);
        OnActive.Color = ActionText.Color = OnPrimary.Color = dark ? Color.Parse("#17191D") : Colors.White;
    }

    internal static void Use(EditorTheme theme)
    {
        foreach (var color in colors)
            color.Brush.Color = theme switch { EditorTheme.DarkNeutral => color.Dark, EditorTheme.LightNeutral => color.Light, _ => color.Classic };
    }

    // Use the Fluent controls' own state resources so validation, keyboard navigation
    // and disabled states still run through the standard templates.
    private static void SetControlSurfaces(IResourceDictionary resources)
    {
        void Set(object value, params string[] keys)
        {
            foreach (var key in keys) resources[key] = value;
        }

        Set(FieldRadius, "ControlCornerRadius");
        Set(UiTypography.Family, "ContentControlThemeFontFamily");
        Set(Weak, "ComboBoxDropDownGlyphForeground");
        Set(Foreground, "ComboBoxDropDownGlyphForegroundPointerOver");
        Set(ActiveIndicator, "TextControlBorderBrushFocused", "SystemControlHighlightAccentBrush");
        Set(Selected, "MenuFlyoutItemBackgroundSelected", "ComboBoxItemBackgroundSelected");
        Set(Hover, "MenuFlyoutItemBackgroundPointerOver");
        Set(Field, "TextControlBackground", "ComboBoxBackground", "ComboBoxBackgroundUnfocused", "ButtonBackground", "ToggleButtonBackground");
        Set(Hover, "TextControlBackgroundPointerOver", "ComboBoxBackgroundPointerOver", "ButtonBackgroundPointerOver",
            "ToggleButtonBackgroundPointerOver", "ComboBoxItemBackgroundPointerOver", "MenuFlyoutItemBackgroundPointerOver");
        Set(FieldEditing, "TextControlBackgroundFocused");
        Set(PanelRaised, "ExpanderHeaderBackgroundPointerOver", "ExpanderHeaderBackgroundPressed");
        Set(Brushes.Transparent, "ButtonBackgroundDisabled", "ToggleButtonBackgroundDisabled", "AccentButtonBackgroundDisabled",
            "ButtonBorderBrushDisabled", "ToggleButtonBorderBrushDisabled", "AccentButtonBorderBrushDisabled",
            "ComboBoxBackgroundDisabled", "ComboBoxBorderBrushDisabled", "TextControlBackgroundDisabled", "TextControlBorderBrushDisabled");
        Set(Secondary, "ButtonForegroundDisabled", "ToggleButtonForegroundDisabled", "AccentButtonForegroundDisabled",
            "ComboBoxForegroundDisabled", "ComboBoxDropDownGlyphForegroundDisabled", "TextControlForegroundDisabled", "MenuItemForegroundDisabled");
        Set(Brushes.Transparent, "TextControlBorderBrush", "ButtonBorderBrush", "ComboBoxBorderBrush", "ComboBoxBackgroundBorderBrushUnfocused",
            "ToggleButtonBorderBrush", "ExpanderHeaderBorderBrush", "ExpanderContentBorderBrush");
        Set(Edge, "ComboBoxBorderBrushPointerOver", "ButtonBorderBrushPointerOver",
            "FlyoutBorderThemeBrush", "ComboBoxDropDownBorderBrush", "MenuFlyoutPresenterBorderBrush");
        Set(Action, "AccentButtonBackground");
        Set(ActionHover, "AccentButtonBackgroundPointerOver");
        Set(Accent, "ComboBoxBackgroundBorderBrushFocused");
        Set(Brushes.Transparent, "TextControlBorderBrushPointerOver");
        Set(new Thickness(0), "TextControlBorderThemeThickness", "TextControlBorderThemeThicknessFocused");
        Set(Secondary, "TextControlPlaceholderForeground", "ComboBoxPlaceHolderForeground");
        Set(Panel, "ComboBoxDropDownBackground", "MenuFlyoutPresenterBackground", "FlyoutPresenterBackground");
        Set(Selected, "ComboBoxItemBackgroundSelected", "ComboBoxItemBackgroundSelectedPointerOver");
        Set(Panel, "ExpanderHeaderBackground", "ExpanderContentBackground");
        Set(new Thickness(0), "ExpanderHeaderBorderThickness", "ExpanderContentDownBorderThickness", "ExpanderContentUpBorderThickness",
            "ExpanderContentLeftBorderThickness", "ExpanderContentRightBorderThickness");
        Set(new Thickness(10, 5), "ExpanderHeaderPadding");
        Set(34d, "ExpanderMinHeight");
    }

    internal static readonly CornerRadius MenuRadius = new(12);
    internal static readonly Thickness MenuInset = new(6);
    internal const double MenuRowHeight = 32;

    private static void AddMenuStyles(Styles styles)
    {
        // Fluent uses a different popup root for each host. Keep its focus, scrolling,
        // submenu placement and keyboard handling, and only style the visible surface.
        void Surface(Style style, bool commands = true, Thickness? margin = null)
        {
            style.Setters.Add(new Setter(Border.BackgroundProperty, Panel));
            style.Setters.Add(new Setter(Border.BorderThicknessProperty, default(Thickness)));
            style.Setters.Add(new Setter(Border.CornerRadiusProperty, MenuRadius));
            style.Setters.Add(new Setter(Border.BoxShadowProperty, PopupShadow));
            if (margin.HasValue) style.Setters.Add(new Setter(Layoutable.MarginProperty, margin.Value));
            if (commands) style.Setters.Add(new Setter(Decorator.PaddingProperty, MenuInset));
            styles.Add(style);
        }
        Surface(new Style(x => x.OfType<MenuFlyoutPresenter>().PropertyEquals(UpdatedControlsProperty, true).Template().OfType<Border>().Name("LayoutRoot")));
        Surface(new Style(x => x.OfType<ContextMenu>().PropertyEquals(UpdatedControlsProperty, true).Template().OfType<Border>()));
        // Reserve the same gap on either side when a submenu flips near a screen edge.
        Surface(new Style(x => x.OfType<MenuItem>().Not(s => s.Class("command-heading"))
            .Template().OfType<Popup>().Child().OfType<Border>()), margin: new Thickness(13, 4, 13, 8));
        Surface(new Style(x => x.OfType<MenuItem>().Class("command-heading")
            .Template().OfType<Popup>().Child().OfType<Border>()), margin: new Thickness(4, 4, 4, 8));
        Surface(new Style(x => x.OfType<ComboBox>().PropertyEquals(UpdatedControlsProperty, true).Template().OfType<Border>().Name("PopupBorder")), margin: new Thickness(0, 4));
        Surface(new Style(x => x.OfType<FlyoutPresenter>().PropertyEquals(UpdatedControlsProperty, true).Template().OfType<Border>().Name("LayoutRoot")), commands: false);
        styles.Add(new Style(x => x.OfType<FlyoutPresenter>())
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, new Thickness(12)) }
        });
        styles.Add(new Style(x => x.OfType<MenuFlyoutPresenter>().Class("ai-commands"))
        {
            Setters = { new Setter(Layoutable.MinWidthProperty, 240d) }
        });

        void Row(Style row)
        {
            row.Setters.Add(new Setter(TemplatedControl.FontSizeProperty, 12.5d));
            row.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius));
            row.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 0)));
            row.Setters.Add(new Setter(Layoutable.MinHeightProperty, MenuRowHeight));
            styles.Add(row);
        }
        Row(new Style(x => x.OfType<MenuItem>()));
        Row(new Style(x => x.OfType<ComboBoxItem>()));
        styles.Add(new Style(x => x.OfType<ComboBoxItem>().PropertyEquals(UpdatedControlsProperty, true).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.CornerRadiusProperty, FieldRadius) }
        });

        void RuleStyle(Style rule)
        {
            rule.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Rule));
            rule.Setters.Add(new Setter(Layoutable.HeightProperty, 1d));
            rule.Setters.Add(new Setter(Layoutable.MarginProperty, new Thickness(4)));
            styles.Add(rule);
        }
        RuleStyle(new Style(x => x.OfType<MenuItem>().Child().OfType<Separator>()));
        RuleStyle(new Style(x => x.OfType<ContextMenu>().Child().OfType<Separator>()));
        RuleStyle(new Style(x => x.OfType<MenuFlyoutPresenter>().Child().OfType<Separator>()));
    }

    public static Styles Styles()
    {
        var styles = new Styles();
        SetControlSurfaces(styles.Resources);
        styles.Resources["ComposaForeground"] = Foreground;
        styles.Add(new Style(x => x.OfType<ProgressBar>())
        {
            Setters = { new Setter(Layoutable.HeightProperty, ProgressHeight), new Setter(Layoutable.MinHeightProperty, 0d) }
        });
        styles.Add(new Style(x => x.Is<Window>())
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Window),
                new Setter(TemplatedControl.ForegroundProperty, Foreground),
                new Setter(TemplatedControl.FontFamilyProperty, UiTypography.Family),
                new Setter(TemplatedControl.FontFeaturesProperty, FontFeatureCollection.Parse("tnum")),
                new Setter(TemplatedControl.FontSizeProperty, UiTypography.Body)
            }
        });
        styles.Add(new Style(x => x.OfType<TextBlock>()) { Setters = { new Setter(Layoutable.VerticalAlignmentProperty, VerticalAlignment.Center) } });
        AddMenuStyles(styles);
        // In-window tooltips let pointer events reach the control underneath.
        styles.Add(new Style(x => x.Is<Control>()) { Setters = { new Setter(ToolTip.ShouldUseOverlayLayerProperty, true) } });
        ToolTip.ToolTipOpeningEvent.AddClassHandler<Control>((anchor, args) =>
        {
            if (TopLevel.GetTopLevel(anchor) == null || !anchor.IsEffectivelyVisible)
                args.Cancel = true;
            else
                anchor.SetCurrentValue(ToolTip.ShouldUseOverlayLayerProperty, OverlayLayer.GetOverlayLayer(anchor) != null);
        });
        // Animate the existing content so the action remains recognizable throughout the request.
        var busy = new Style(x => x.OfType<Button>().Class("ai-busy").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>());
        var pulse = new Avalonia.Animation.Animation { Duration = TimeSpan.FromMilliseconds(900),
            IterationCount = Avalonia.Animation.IterationCount.Infinite, PlaybackDirection = Avalonia.Animation.PlaybackDirection.Alternate };
        pulse.Children.Add(new Avalonia.Animation.KeyFrame { Cue = new Avalonia.Animation.Cue(0), Setters = { new Setter(Visual.OpacityProperty, 1d) } });
        pulse.Children.Add(new Avalonia.Animation.KeyFrame { Cue = new Avalonia.Animation.Cue(1), Setters = { new Setter(Visual.OpacityProperty, .42d) } });
        busy.Animations.Add(pulse);
        styles.Add(busy);
        styles.Add(new Style(x => x.OfType<ComboBox>().PropertyEquals(UpdatedControlsProperty, true)
            .Template().OfType<PathIcon>().Name("DropDownGlyph"))
        {
            Setters =
            {
                new Setter(Layoutable.WidthProperty, 11d), new Setter(Layoutable.HeightProperty, 7d),
                new Setter(PathIcon.DataProperty, Chevron)
            }
        });
        styles.Add(new Style(x => x.OfType<ComboBox>().PropertyEquals(UpdatedControlsProperty, true))
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius), new Setter(TemplatedControl.PaddingProperty, CompactCapsulePadding)
            }
        });
        styles.Add(new Style(x => x.OfType<ComboBox>().Class("ai-model-inline")
            .Template().OfType<PathIcon>().Name("DropDownGlyph"))
        {
            Setters = { new Setter(PathIcon.ForegroundProperty, Secondary) }
        });
        styles.Add(new Style(x => x.Is<TextBox>())
        {
            Setters = { new Setter(TextBox.SelectionBrushProperty, Accent), new Setter(TextBox.SelectionForegroundBrushProperty, OnPrimary) }
        });
        styles.Add(new Style(x => x.Is<TextBox>().PropertyEquals(TextBox.AcceptsReturnProperty, false))
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius),
                new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center)
            }
        });
        styles.Add(new Style(x => x.Is<NumericUpDown>())
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius),
                new Setter(NumericUpDown.VerticalContentAlignmentProperty, VerticalAlignment.Center)
            }
        });
        foreach (var (state, brush) in new[] { (":pointerover", Hover), (":focus-within", FieldEditing) })
            styles.Add(new Style(x => x.Is<NumericUpDown>().Class(state))
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, brush) }
            });
        styles.Add(new Style(x => x.Is<TemplatedControl>().Class("property-result"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Selected) }
        });
        // The numeric control owns the surface, including any spinner or unit in its template.
        foreach (var state in new[] { ":pointerover", ":focus" })
            styles.Add(new Style(x => x.Is<NumericUpDown>().Template().Is<TextBox>().Name("PART_TextBox").Class(state)
                .Template().OfType<Border>().Name("PART_BorderElement"))
            {
                Setters = { new Setter(Border.BackgroundProperty, Brushes.Transparent) }
            });
        styles.Add(new Style(x => x.OfType<Button>().Class("dialog-secondary").PropertyEquals(UpdatedControlsProperty, true)
            .Not(s => s.Class(":pointerover")).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Field) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("accent").PropertyEquals(UpdatedControlsProperty, true)
            .Not(s => s.Class(":disabled")).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Primary), new Setter(TemplatedControl.ForegroundProperty, OnPrimary) }
        });
        foreach (var (state, brush) in new[] { (":pointerover", PrimaryHover), (":pressed", PrimaryPressed) })
        {
            styles.Add(new Style(x => x.OfType<Button>().Class("accent").PropertyEquals(UpdatedControlsProperty, true)
                .Class(state).Not(s => s.Class(":disabled")).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, brush), new Setter(TemplatedControl.ForegroundProperty, OnPrimary) }
            });
        }
        styles.Add(new Style(x => x.OfType<Expander>().PropertyEquals(UpdatedControlsProperty, true)
            .Template().OfType<ToggleButton>().Name("ExpanderHeader").Template().OfType<Border>().Name("ExpandCollapseChevronBorder"))
        {
            Setters = { new Setter(Border.BackgroundProperty, Brushes.Transparent), new Setter(Border.BorderThicknessProperty, new Thickness(0)) }
        });
        styles.Add(new Style(x => x.OfType<Expander>().PropertyEquals(UpdatedControlsProperty, true)
            .Template().OfType<ToggleButton>().Name("ExpanderHeader").Template()
            .OfType<Avalonia.Controls.Shapes.Path>().Name("ExpandCollapseChevron"))
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Shapes.Path.DataProperty, Chevron),
                new Setter(Layoutable.WidthProperty, 11d), new Setter(Layoutable.HeightProperty, 7d),
                new Setter(Avalonia.Controls.Shapes.Shape.StretchProperty, Stretch.Uniform),
                new Setter(Avalonia.Controls.Shapes.Shape.FillProperty, Foreground)
            }
        });
        // The options bar under the tabs: every control takes the slider fields' height, so combos, number boxes, buttons and fields
        // share one centre line instead of each keeping the height its theme gives it.
        var optionsHeight = Controls.SliderField.DefaultHeight;
        foreach (var type in new[] { typeof(ComboBox), typeof(NumericUpDown), typeof(TextBox), typeof(Button) })
            styles.Add(new Style(x => x.OfType<StackPanel>().Class("options").Descendant().Is(type))
            {
                Setters = { new Setter(Layoutable.HeightProperty, optionsHeight), new Setter(Layoutable.MinHeightProperty, 0.0) }
            });
        styles.Add(new Style(x => x.OfType<StackPanel>().Class("options").Descendant().OfType<NumericUpDown>())
        {
            Setters = { new Setter(NumericUpDown.VerticalContentAlignmentProperty, VerticalAlignment.Center) }
        });
        styles.Add(new Style(x => x.OfType<StackPanel>().Class("options").Descendant().OfType<TextBox>())
        {
            Setters =
            {
                new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(TemplatedControl.PaddingProperty, new Thickness(6, 0)),
                new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center)
            }
        });
        styles.Add(new Style(x => x.OfType<StackPanel>().Class("options").Descendant().OfType<Button>())
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, CapsuleTextPadding), new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("flat"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(TemplatedControl.ForegroundProperty, IconForeground),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(6)), new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius)
            }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("text-action").Not(s => s.Class("flat")))
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, CapsuleTextPadding) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("tool-command"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Field),
                new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("dialog-secondary"))
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, CapsuleTextPadding) }
        });
        styles.Add(new Style(x => x.Is<Button>().Class(":disabled").Descendant().OfType<Viewbox>())
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.48) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("header-action"))
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 4)),
                new Setter(Layoutable.MinHeightProperty, 30d),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0))
            }
        });
        styles.Add(new Style(x => x.Is<Button>().Not(s => s.Is<CheckBox>()).Not(s => s.Is<RadioButton>())
            .PropertyEquals(UpdatedControlsProperty, true))
        {
            Setters = { new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("text-action").Not(s => s.Class("flat"))
            .Not(s => s.Class("segment")).PropertyEquals(UpdatedControlsProperty, true))
        {
            Setters = { new Setter(TemplatedControl.CornerRadiusProperty, Capsule) }
        });
        styles.Add(new Style(x => x.Is<Button>().Class("segment"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, SegmentTrack), new Setter(TemplatedControl.ForegroundProperty, IconForeground) }
        });
        styles.Add(new Style(x => x.Is<Button>().Class("segment").Class(":pointerover")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, SegmentHover),
                new Setter(Layoutable.MarginProperty, new Thickness(1)), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(5)) }
        });
        foreach (var selectedClass in new[] { "segment-selected", ":checked" })
        {
            styles.Add(new Style(x => x.Is<Button>().Class("segment").Class(selectedClass)
                .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, SegmentSelected), new Setter(TemplatedControl.ForegroundProperty, SegmentText),
                    new Setter(Layoutable.MarginProperty, new Thickness(1)), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(5)) }
            });
        }
        styles.Add(new Style(x => x.OfType<Button>().Class("dock-tab").Class(":pointerover")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Hover) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("dock-selected")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, ActiveTab) }
        });
        styles.Add(new Style(x => x.OfType<Button>().Class("alignment").Class(":disabled").Descendant().OfType<TextBlock>())
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.48) }
        });
        styles.Add(new Style(x => x.Is<Button>().Class("ai-panel-control").Class(":disabled")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderThicknessProperty, new Thickness(0)),
                new Setter(Visual.OpacityProperty, 0.48)
            }
        });
        // The operation name also describes the dock when switching is unavailable.
        styles.Add(new Style(x => x.OfType<Button>().Class("operation-heading").Class(":disabled")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.77) }
        });
        styles.Add(new Style(x => x.OfType<ComboBox>().Class("ai-panel-control").Class(":disabled"))
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.58) }
        });
        styles.Add(new Style(x => x.OfType<ComboBoxItem>().Class("font-preview").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Selected) }
        });
        styles.Add(new Style(x => x.OfType<ToggleButton>().Class("layout-toggle").Class(":checked").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Selected),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderThicknessProperty, new Thickness(0))
            }
        });
        styles.Add(new Style(x => x.OfType<ToggleButton>().Class("tool"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(Layoutable.WidthProperty, 36.0), new Setter(Layoutable.HeightProperty, 33.0), new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(TemplatedControl.CornerRadiusProperty, FieldRadius),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Center), new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center)
            }
        });
        styles.Add(new Style(x => x.Is<Button>().Not(s => s.Is<CheckBox>()).Class(":disabled")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderBrushProperty, Brushes.Transparent),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, Secondary)
            }
        });
        styles.Add(new Style(x => x.OfType<ToggleButton>().Class("tool"))
        {
            Setters = { new Setter(TemplatedControl.ForegroundProperty, IconForeground) }
        });
        styles.Add(new Style(x => x.OfType<ToggleButton>().Class("tool").Class(":checked")
            .Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, SegmentSelected),
                new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, SegmentText)
            }
        });
        return styles;
    }
}
