using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>
/// The Camera Raw inspector. Scopes use a reduced sample while the editor previews the grade on the canvas.
/// </summary>
internal static class CameraRawDialog
{
    /// <param name="original">The layer's pixels before the filter, for the eyedropper and Auto.</param>
    internal static async Task<CameraRawSettings?> Show(Window owner, CameraRawSettings initial, SKBitmap original,
        Func<CameraRawSettings, CameraRawPreview, Task<bool>> render, Action resetPreview, Func<CameraRawSettings, FilterSettings> draftSettings,
        Func<Control, Control, Control, Func<Task<bool>>, Task<bool>> show, Controls.CanvasView canvas, SKMatrix sourceToDocument,
        Func<CameraRawSettings, Task<bool>> prepare, SKBitmap? selection = null)
    {
        var current = initial;
        var hidden = new HashSet<CameraRawGroup>();
        CameraRawSettings Rendered() => hidden.Aggregate(current, (settings, group) => settings.Without(group));
        var histogram = new HistogramView { Height = 104, OverlayChannels = true };
        var vectorscope = new VectorscopeView { Height = 104, IsVisible = false, Name = "CameraRawVectorscope" };
        var scopeGraph = new Grid { Name = "CameraRawScope", ClipToBounds = true };
        scopeGraph.Children.AddRange([histogram, vectorscope]);
        var histogramTab = new RadioButton { Content = Locale.T("Histogram"), GroupName = "CameraRawScopeTabs", IsChecked = true };
        var vectorscopeTab = new RadioButton { Content = Locale.T("Vectorscope"), GroupName = histogramTab.GroupName };
        var scopeTabs = PanelParameter.Segments(histogramTab, vectorscopeTab);
        var scopeItems = new[] { "Histogram", "Vectorscope" }.Select(value => new MenuItem
        {
            Header = Locale.T(value), ToggleType = MenuItemToggleType.Radio, GroupName = "CameraRawScope", IsChecked = value == "Histogram"
        }).ToArray();
        void SelectScope(bool vectors)
        {
            vectorscope.IsVisible = vectors;
            histogram.IsVisible = !vectors;
            scopeItems[0].IsChecked = !vectors;
            scopeItems[1].IsChecked = vectors;
        }
        histogramTab.IsCheckedChanged += (_, _) => { if (histogramTab.IsChecked == true) SelectScope(false); };
        vectorscopeTab.IsCheckedChanged += (_, _) => { if (vectorscopeTab.IsChecked == true) SelectScope(true); };
        for (var i = 0; i < scopeItems.Length; i++)
        {
            var tab = i == 0 ? histogramTab : vectorscopeTab;
            scopeItems[i].Click += (_, _) => tab.IsChecked = true;
        }
        scopeGraph.ContextMenu = new ContextMenu { ItemsSource = scopeItems };
        Locale.Tip(scopeGraph, "Right-click the scope to switch between Histogram and Vectorscope.");
        long scopeRevision = 0;
        bool closed = false;
        var compare = PanelParameter.OriginalComparison("CameraRawBefore");
        bool ShowingOriginal() => compare.IsChecked == true;
        CameraRawSettings PreviewGrade() => ShowingOriginal() ? new() : Rendered();
        bool shadowClipping = false, highlightClipping = false;
        bool showPointRange = false;
        bool pointPageActive = false;
        int selectedPoint = -1;
        ToggleButton? picker = null, pointPicker = null, defringePicker = null, guideMode = null;
        bool pickingWhite = false, drawingGuide = false, pickingPoint = false, pickingDefringe = false;
        void SyncPickCursor() => canvas.SetFilterPicker(!ShowingOriginal() && (pickingWhite || pickingPoint || pickingDefringe));
        void DeselectOtherPickers(ToggleButton? active)
        {
            foreach (var control in new[] { picker, pointPicker, defringePicker, guideMode })
                if (control != null && control != active) control.IsChecked = false;
        }
        CameraRawPreviewMode altPreview = default;
        CameraRawPreview preview = default;
        CameraRawPreview PreviewMode()
        {
            if (ShowingOriginal()) return default;
            if (altPreview != CameraRawPreviewMode.Grade && (altPreview != CameraRawPreviewMode.SharpenMask || !hidden.Contains(CameraRawGroup.Detail)))
                return new(altPreview);
            if (pointPageActive && showPointRange && (uint)selectedPoint < (uint)current.Mixer.Points.Length && !hidden.Contains(CameraRawGroup.Mixer))
                return new(CameraRawPreviewMode.PointRange, selectedPoint);
            return new(CameraRawPreviewMode.Grade, ShadowWarning: shadowClipping, HighlightWarning: highlightClipping);
        }
        void SetAltPreview(CameraRawPreviewMode mode)
        {
            if (altPreview == mode) return;
            altPreview = mode;
            Refresh();
        }
        void AltDown(object? sender, KeyEventArgs e)
        {
            if (e.Key is Key.LeftAlt or Key.RightAlt) e.Handled = true;
        }
        void AltUp(object? sender, KeyEventArgs e)
        {
            if (e.Key is Key.LeftAlt or Key.RightAlt) SetAltPreview(default);
        }
        void WindowDeactivated(object? sender, EventArgs e) => SetAltPreview(default);
        ToggleButton ClippingButton(bool shadow)
        {
            var tip = shadow ? "Show clipped shadows in blue on the preview." : "Show clipped highlights in red on the preview.";
            var triangle = new Icons.Icon(null, "M12 2L24 22H0Z");
            var button = new ToggleButton
            {
                Name = shadow ? "CameraRawShadowClipping" : "CameraRawHighlightClipping", Classes = { "flat" }, Padding = new Thickness(4),
                Width = 24, Height = 24, MinHeight = 0, MinWidth = 0, Margin = new Thickness(2),
                HorizontalAlignment = shadow ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top, Content = Icons.Create(triangle, 10, Palette.Secondary)
            };
            Locale.Tip(button, tip);
            Avalonia.Automation.AutomationProperties.SetName(button, Locale.T(tip));
            button.IsCheckedChanged += (_, _) =>
            {
                bool enabled = button.IsChecked == true;
                if (shadow) shadowClipping = enabled; else highlightClipping = enabled;
                button.Content = Icons.Create(triangle, 10, enabled ? shadow ? Brushes.DodgerBlue : Brushes.Tomato : Palette.Secondary);
                Refresh();
            };
            return button;
        }
        await using var draft = new FilterDraftPreview(original, 420, Ui.DisplayProfile(owner), histogram: true, publish: null,
            selection, vectorscope.SetBins, bins =>
        {
            histogram.Histogram = bins; histogram.InvalidateVisual();
        }, delayMs: 100);
        scopeGraph.Children.Add(ClippingButton(true));
        scopeGraph.Children.Add(ClippingButton(false));
        compare.IsCheckedChanged += (_, _) =>
        {
            resetPreview();
            SyncPickCursor();
            canvas.InvalidateVisual();
            Refresh();
        };
        void Refresh()
        {
            var mode = PreviewMode();
            if (mode != preview)
            {
                preview = mode;
                resetPreview();
            }
            draft.Invalidate();
            _ = RenderThenUpdateScopes(PreviewGrade(), mode, ++scopeRevision);
        }

        async Task RenderThenUpdateScopes(CameraRawSettings grade, CameraRawPreview mode, long revision)
        {
            await render(grade, mode);
            if (!closed && revision == scopeRevision) draft.Request(draftSettings(grade));
        }
        var eyes = new Dictionary<CameraRawGroup, Button>();
        var resets = new Dictionary<CameraRawGroup, Button>();
        Button? clearGuides = null;
        ComboBox? balance = null;
        var syncingBalance = false;
        void Update(CameraRawSettings value)
        {
            current = value;
            if (balance != null && value.WhiteBalance == CameraRawWhiteBalance.Custom && balance.SelectedIndex != 0)
            {
                syncingBalance = true;
                balance.SelectedIndex = 0;
                syncingBalance = false;
            }
            foreach (var (group, eye) in eyes) eye.IsVisible = current.Adjusts(group);
            foreach (var (group, reset) in resets) reset.IsVisible = current.Adjusts(group);
            if (clearGuides != null) clearGuides.IsEnabled = current.Geometry.Guides.Length > 0;
            Refresh();
        }

        // Clicking a neutral pixel on the canvas updates Temperature and Tint.
        var readout = Ui.Label("R —   G —   B —", Palette.Weak, 12);
        readout.FontSize = 12;
        Action<double>? setTemperature = null, setTint = null;
        void SetWhiteBalance(SKPoint pixel)
        {
            if (CameraRawPixels.WhiteBalanceAt(original, (int)pixel.X, (int)pixel.Y) is not { } solved) return;
            Update(current with { Temperature = Math.Clamp(solved.Temperature, -100, 100), Tint = Math.Clamp(solved.Tint, -100, 100), WhiteBalance = CameraRawWhiteBalance.Custom });
            setTemperature?.Invoke(current.Temperature);
            setTint?.Invoke(current.Tint);
        }
        readout.Margin = new Thickness(2, 0, 0, 0);

        Action<CameraRawOptics>? syncDefringe = null;
        Action? rebuildPointControls = null;
        CameraRawGuide? guideDraft = null;
        bool canSample = sourceToDocument.TryInvert(out var documentToSource);
        if (canSample)
        {
            canvas.HoverFilterPointer = point =>
            {
                var pixel = point is { } at ? documentToSource.MapPoint(at) : new SKPoint(-1, -1);
                var color = CameraRawPixels.StraightColor(original, (int)Math.Floor(pixel.X), (int)Math.Floor(pixel.Y));
                readout.Text = color is { } c ? $"R {Math.Round(c.Red * 255)}   G {Math.Round(c.Green * 255)}   B {Math.Round(c.Blue * 255)}" : "R —   G —   B —";
            };
            SKPoint Normalize(SKPoint p)
            {
                p = documentToSource.MapPoint(p);
                return new(Math.Clamp(p.X / original.Width, 0, 1), 1 - Math.Clamp(p.Y / original.Height, 0, 1));
            }
            Point Screen(double x, double y) => canvas.ToScreen(sourceToDocument.MapPoint((float)(x * original.Width), (float)((1 - y) * original.Height)));
            canvas.StartFilterPointer = p =>
            {
                if (ShowingOriginal()) return false;
                if (pickingPoint)
                {
                    var pixel = documentToSource.MapPoint(p);
                    if (CameraRawPixels.ColorPointAt(original, (int)Math.Floor(pixel.X), (int)Math.Floor(pixel.Y)) is { } point)
                    {
                        var points = current.Mixer.Points;
                        if (points.Length < 8)
                        {
                            selectedPoint = points.Length;
                            points = [..points, point];
                        }
                        else
                        {
                            selectedPoint = Math.Clamp(selectedPoint, 0, points.Length - 1);
                            points = (CameraRawPointColor[])points.Clone();
                            points[selectedPoint] = point;
                        }
                        Update(current with { Mixer = current.Mixer with { Points = points } });
                        rebuildPointControls?.Invoke();
                    }
                    return false;
                }
                if (pickingWhite) { SetWhiteBalance(documentToSource.MapPoint(p)); return false; }
                if (pickingDefringe)
                {
                    var pixel = documentToSource.MapPoint(p);
                    if (CameraRawPixels.DefringeAt(original, (int)Math.Floor(pixel.X), (int)Math.Floor(pixel.Y), current.Optics) is { } optics)
                    {
                        Update(current with { Optics = optics });
                        syncDefringe?.Invoke(optics);
                    }
                    return false;
                }
                if (!drawingGuide) return false;
                var at = Normalize(p);
                guideDraft = new(at.X, at.Y, at.X, at.Y);
                return true;
            };
            canvas.MoveFilterPointer = p =>
            {
                if (guideDraft is not { } guide) return;
                var at = Normalize(p);
                guideDraft = guide with { EndX = at.X, EndY = at.Y };
                canvas.InvalidateVisual();
            };
            canvas.EndFilterPointer = accept =>
            {
                if (accept && guideDraft is { IsValid: true } guide)
                    Update(current with { Geometry = current.Geometry with { Guided = true, Guides = [..current.Geometry.Guides.TakeLast(15), guide] } });
                guideDraft = null;
                canvas.InvalidateVisual();
            };
            canvas.DrawFilterHandles = context =>
            {
                if (ShowingOriginal() || preview.Mode != CameraRawPreviewMode.Grade || !current.Geometry.Guided ||
                    hidden.Contains(CameraRawGroup.Geometry)) return;
                var pen = new Pen(Palette.Accent, 2);
                foreach (var guide in current.Geometry.Guides)
                    context.DrawLine(pen, Screen(guide.StartX, guide.StartY), Screen(guide.EndX, guide.EndY));
                if (guideDraft is { } draftGuide)
                    context.DrawLine(pen, Screen(draftGuide.StartX, draftGuide.StartY), Screen(draftGuide.EndX, draftGuide.EndY));
            };
        }
        var groups = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 10, 0) };
        void BuildGroups()
        {
            var openGroups = groups.Children.OfType<Expander>().Where(section => section.IsExpanded).Select(section => section.Tag).ToHashSet();
            var firstBuild = groups.Children.Count == 0;
            groups.Children.Clear();
            eyes.Clear();
            resets.Clear();
            initial = current;
            Expander Group(CameraRawGroup group, string title, Control body, bool open = false)
            {
                var eye = Ui.IconButton(hidden.Contains(group) ? Icons.EyeOff : Icons.Eye,
                    "Switch this group off or on without clearing its sliders", () => { }, 14);
                eye.Name = "CameraRawGroupVisibility";
                eye.Click += (_, _) =>
                {
                    if (!hidden.Remove(group)) hidden.Add(group);
                    eye.Content = Icons.Create(hidden.Contains(group) ? Icons.EyeOff : Icons.Eye, 14, Palette.Secondary);
                    Refresh();
                };
                eyes[group] = eye;
                var reset = Ui.IconButton(Icons.Undo, "Reset", () =>
                {
                    hidden.Remove(group);
                    Update(current.Without(group));
                    BuildGroups();
                }, 14);
                reset.Name = "CameraRawResetGroup";
                Locale.Tip(reset, "Reset " + title);
                resets[group] = reset;
                eye.IsVisible = reset.IsVisible = initial.Adjusts(group);
                body.Margin = new Thickness(0, 4, 0, 10);
                var expander = new Expander
                {
                    Header = Locale.T(title), Content = body, Tag = group,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    IsExpanded = firstBuild ? open : openGroups.Contains(group)
                };
                expander.Template = new FuncControlTemplate<Expander>((section, _) =>
                {
                    var name = Ui.Label((string)section.Header!, size: 13);
                    name.VerticalAlignment = VerticalAlignment.Center;
                    Button toggle = new()
                    {
                        Classes = { "flat" }, Height = 28, MinHeight = 0, MinWidth = 0,
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(2, 0), Content = name
                    };
                    void Toggle() => section.IsExpanded = !section.IsExpanded;
                    toggle.Click += (_, _) => Toggle();
                    var arrow = Ui.IconButton(Icons.ChevronDown, title, Toggle, 16);
                    arrow.Focusable = false;
                    foreach (var button in new[] { eye, reset, arrow })
                    {
                        button.Width = button.Height = PanelParameter.ControlHeight;
                        button.MinHeight = button.MinWidth = 0; button.Padding = default;
                    }
                    var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
                        Children = { toggle, eye, reset, arrow } };
                    Grid.SetColumn(eye, 1); Grid.SetColumn(reset, 2); Grid.SetColumn(arrow, 3);
                    var content = new ContentPresenter { Content = body };
                    void Sync()
                    {
                        content.IsVisible = section.IsExpanded;
                        name.FontWeight = section.IsExpanded ? FontWeight.SemiBold : FontWeight.Normal;
                        name.Foreground = section.IsExpanded ? Palette.Foreground : Palette.Subheading;
                        arrow.Content = Icons.Create(section.IsExpanded ? Icons.ChevronUp : Icons.ChevronDown, 15, Palette.Weak);
                        AutomationProperties.SetName(toggle, Locale.T(section.IsExpanded ? "Collapse" : "Expand") + " " + name.Text);
                    }
                    section.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) Sync(); };
                    Sync();
                    return Ui.Column(0, header, content);
                });
                groups.Children.Add(expander);
                return expander;
            }
            var defaults = new CameraRawSettings();
            Controls.SliderField Slider(string label, Func<CameraRawSettings, double> get, double min, double max,
                Func<CameraRawSettings, double, CameraRawSettings> set, double step = 1, string format = "0", string? tip = null,
                IReadOnlyList<Color>? track = null, CameraRawPreviewMode altMode = default)
            {
                var field = PanelParameter.Create(label, get(current), min, max, v => Update(set(current, v)),
                    step: step, format: format, track: track, reset: get(defaults), unit: label == "Rotate" ? "°" : "");
                field.Height = PanelParameter.ControlHeight;
                field.PanelValueWidth = 45;
                if (tip != null) Locale.Tip(field, tip);
                if (altMode != CameraRawPreviewMode.Grade)
                {
                    field.ScrubModifiersChanged += modifiers =>
                        SetAltPreview(modifiers.HasFlag(KeyModifiers.Alt) ? altMode : default);
                    var hint = Locale.T("Hold Alt while dragging for the diagnostic preview.");
                    Locale.Tip(field, tip == null ? hint : Locale.T(tip) + "\n" + hint);
                }
                return field;
            }
            // Light.
            Group(CameraRawGroup.Light, "Light", Groups(
                Rows(
                    Slider("Exposure", s => s.Exposure, -5, 5, (s, v) => s with { Exposure = v }, 0.05, "0.00", "Brightens or darkens the whole picture, in stops of light",
                        altMode: CameraRawPreviewMode.HighlightClipping),
                    Slider("Contrast", s => s.Contrast, -100, 100, (s, v) => s with { Contrast = v }, tip: "Makes light and dark tones more or less different, mostly around the middle")),
                Rows(
                    Slider("Highlights", s => s.Highlights, -100, 100, (s, v) => s with { Highlights = v }, altMode: CameraRawPreviewMode.HighlightClipping),
                    Slider("Shadows", s => s.Shadows, -100, 100, (s, v) => s with { Shadows = v }, altMode: CameraRawPreviewMode.ShadowClipping),
                    Slider("Whites", s => s.Whites, -100, 100, (s, v) => s with { Whites = v }, tip: "Sets the brightest point", altMode: CameraRawPreviewMode.HighlightClipping),
                    Slider("Blacks", s => s.Blacks, -100, 100, (s, v) => s with { Blacks = v }, tip: "Sets the darkest point", altMode: CameraRawPreviewMode.ShadowClipping))), open: true);

            // Color, with Auto white balance from the layer's average.
            var temperature = Slider("Temperature", s => s.Temperature, -100, 100, (s, v) => s with { Temperature = v, WhiteBalance = CameraRawWhiteBalance.Custom }, tip: "Shifts the picture from blue to yellow", track: Controls.SliderTracks.Temperature);
            var tint = Slider("Tint", s => s.Tint, -100, 100, (s, v) => s with { Tint = v, WhiteBalance = CameraRawWhiteBalance.Custom }, tip: "Shifts the picture from green to magenta", track: Controls.SliderTracks.Tint);
            setTemperature = v => temperature.Value = v;
            setTint = v => tint.Value = v;
            string BalanceCaption(string mode) => mode switch
            {
                "Custom" when Locale.Language == "ru" => Locale.T("Manual"),
                "Custom" => mode,
                _ => Locale.T(mode)
            };
            balance = Ui.Combo(new[] { "Custom", "Auto" }, initial.WhiteBalance == CameraRawWhiteBalance.Auto ? "Auto" : "Custom",
                BalanceCaption, choice =>
            {
                if (syncingBalance) return;
                if (choice != "Auto") { Update(current with { WhiteBalance = CameraRawWhiteBalance.Custom }); return; }
                // Auto balances the average color of the original layer; the sliders show what it chose.
                var solved = CameraRawPixels.AutoBalance(original);
                Update(current with { WhiteBalance = CameraRawWhiteBalance.Auto, Temperature = Math.Clamp(solved?.Temperature ?? 0, -100, 100), Tint = Math.Clamp(solved?.Tint ?? 0, -100, 100) });
                temperature.Value = current.Temperature;
                tint.Value = current.Tint;
            }, 120);
            Locale.Tip(balance, "Auto balances the average color; Custom follows Temperature and Tint.");
            picker = new ToggleButton { Classes = { "flat", "layout-toggle" }, Name = "CameraRawWhiteBalancePicker",
                Width = 28, Height = 28, MinWidth = 0, MinHeight = 0, Padding = default,
                Content = Icons.Create(Icons.Eyedropper, 15), IsChecked = pickingWhite, IsEnabled = canSample };
            AutomationProperties.SetName(picker, Locale.T("White Balance Eyedropper"));
            Locale.Tip(picker, "White Balance Eyedropper");
            picker.IsCheckedChanged += (_, _) =>
            {
                pickingWhite = picker.IsChecked == true;
                if (pickingWhite) DeselectOtherPickers(picker);
                SyncPickCursor();
            };
            var balanceRow = FieldWithAction("White Balance", balance, picker);
            Group(CameraRawGroup.Color, "Color", Groups(
                Rows(balanceRow, temperature, tint),
                Rows(
                    Slider("Vibrance", s => s.Vibrance, -100, 100, (s, v) => s with { Vibrance = v }, tip: "Strengthens quiet colors more than strong ones, and protects skin tones", track: Controls.SliderTracks.Chroma),
                    Slider("Saturation", s => s.Saturation, -100, 100, (s, v) => s with { Saturation = v }, track: Controls.SliderTracks.Chroma))), open: true);

            var wheels = new CameraRawGradeControls(current.Grading, (index, wheel) =>
                Update(current with { Grading = current.Grading.WithWheel(index, wheel) }));
            Group(CameraRawGroup.Grading, "Color Grading", Groups(wheels, Rows(
                Slider("Blending", s => s.Grading.Blending, 0, 100, (s, v) => s with { Grading = s.Grading with { Blending = v } }, tip: "How much the three tonal wheels overlap"),
                Slider("Balance", s => s.Grading.Balance, -100, 100, (s, v) => s with { Grading = s.Grading with { Balance = v } }, tip: "Negative favors the shadows, positive the highlights"))), open: true);

            // Effects.
            var glowStyles = Enum.GetValues<CameraRawGlowStyle>();
            var vignetteStyles = Enum.GetValues<CameraRawVignetteStyle>();
            static string StyleName(Enum style) => style switch
            {
                CameraRawVignetteStyle.HighlightPriority => "Highlight Priority", CameraRawVignetteStyle.ColorPriority => "Color Priority",
                CameraRawVignetteStyle.PaintOverlay => "Paint Overlay", _ => style.ToString()
            };
            Control StyleRow(string label, Control combo) => PanelParameter.Labeled(label, combo);
            Group(CameraRawGroup.Effects, "Effects", Groups(
                Rows(
                    Slider("Texture", s => s.Texture, -100, 100, (s, v) => s with { Texture = v }, tip: "Adds or softens small detail"),
                    Slider("Clarity", s => s.Clarity, -100, 100, (s, v) => s with { Clarity = v }, tip: "Adds or softens contrast along broader shapes"),
                    Slider("Dehaze", s => s.Dehaze, -100, 100, (s, v) => s with { Dehaze = v }, tip: "Clears haze when raised, adds it when lowered")),
                Section("Glow",
                    Slider("Glow", s => s.Glow, 0, 100, (s, v) => s with { Glow = v }, tip: "Spreads a glow from the bright areas"),
                    StyleRow("Style", Ui.Combo(glowStyles, initial.GlowStyle, v => StyleName(v), v => Update(current with { GlowStyle = v }), 140)),
                    Slider("Range", s => s.GlowRange, -100, 100, (s, v) => s with { GlowRange = v }, tip: "How bright an area must be to glow; idle until Glow is raised"),
                    Slider("Spread", s => s.GlowSpread, -100, 100, (s, v) => s with { GlowSpread = v }, tip: "How far the glow reaches; idle until Glow is raised"),
                    Slider("Warmth", s => s.GlowWarmth, -100, 100, (s, v) => s with { GlowWarmth = v }, tip: "Cool to warm; Halation stays red", track: Controls.SliderTracks.Temperature)),
                Section("Vignette",
                    Slider("Amount", s => s.VignetteAmount, -100, 100, (s, v) => s with { VignetteAmount = v }, tip: "Darkens or lightens the edges; the center does not change"),
                    StyleRow("Style", Ui.Combo(vignetteStyles, initial.VignetteStyle, v => StyleName(v), v => Update(current with { VignetteStyle = v }), 140)),
                    Slider("Midpoint", s => s.VignetteMidpoint, 0, 100, (s, v) => s with { VignetteMidpoint = v }),
                    Slider("Roundness", s => s.VignetteRoundness, -100, 100, (s, v) => s with { VignetteRoundness = v }),
                    Slider("Feather", s => s.VignetteFeather, 0, 100, (s, v) => s with { VignetteFeather = v }),
                    Slider("Highlights", s => s.VignetteHighlights, 0, 100, (s, v) => s with { VignetteHighlights = v }, tip: "Protects bright edges while the vignette darkens (Highlight Priority)")),
                Section("Grain",
                    Slider("Amount", s => s.GrainAmount, 0, 100, (s, v) => s with { GrainAmount = v }),
                    Slider("Size", s => s.GrainSize, 0, 100, (s, v) => s with { GrainSize = v }),
                    Slider("Roughness", s => s.GrainRoughness, 0, 100, (s, v) => s with { GrainRoughness = v }))));

            // Curve: the parametric sliders and a point curve per channel.
            var curveEditor = new CurveEditor { Height = 200, Margin = new Thickness(0, 5, 0, 0) };
            var channels = new[] { "RGB", "Red", "Green", "Blue" };
            CurvesAdjustment ToEditor(CameraRawCurve c)
            {
                var curves = new CurvesAdjustment();
                CurvePoint[][] points = [c.Rgb, c.Red, c.Green, c.Blue];
                for (var i = 0; i < 4; i++) curves = curves.WithChannel(i, points[i].Select(p => new CurvePoint(p.X * 255, p.Y * 255)));
                return curves;
            }
            curveEditor.Curves = ToEditor(initial.Curve);
            curveEditor.Changed += curves =>
            {
                CurvePoint[] Points(int channel) => curves.Channels[channel].Select(p => new CurvePoint(p.X / 255, p.Y / 255)).ToArray();
                Update(current with { Curve = current.Curve with { Rgb = Points(0), Red = Points(1), Green = Points(2), Blue = Points(3) } });
            };
            var channelPicker = Ui.Combo(channels, "RGB", Locale.T, c => curveEditor.Channel = Array.IndexOf(channels, c), 100);
            Group(CameraRawGroup.Curve, "Curve", Groups(
                Section("Parametric",
                    Slider("Highlights", s => s.Curve.Highlights, -100, 100, (s, v) => s with { Curve = s.Curve with { Highlights = v } }),
                    Slider("Lights", s => s.Curve.Lights, -100, 100, (s, v) => s with { Curve = s.Curve with { Lights = v } }),
                    Slider("Darks", s => s.Curve.Darks, -100, 100, (s, v) => s with { Curve = s.Curve with { Darks = v } }),
                    Slider("Shadows", s => s.Curve.Shadows, -100, 100, (s, v) => s with { Curve = s.Curve with { Shadows = v } }),
                    Slider("Refine Saturation", s => s.Curve.RefineSaturation, -100, 100, (s, v) => s with { Curve = s.Curve with { RefineSaturation = v } }, tip: "How much the curve also changes saturation")),
                Section("Point Curve",
                    PanelParameter.Labeled("Channel", channelPicker),
                    curveEditor)));

            // Color Mixer: one tab of eight families at a time.
            var mixerTabs = new[] { "Hue", "Saturation", "Luminance" };
            var mixerTab = 0;
            var mixerRows = Rows();
            void BuildMixer()
            {
                mixerRows.Children.Clear();
                for (var family = 0; family < 8; family++)
                {
                    var (t, f) = (mixerTab, family);
                    // The track shows the family's neighbours, its gray to color, or its dark to light, whichever the tab adjusts.
                    var centre = CameraRawMixer.Centers[family];
                    var track = t switch { 0 => Controls.SliderTracks.Hue(centre), 1 => Controls.SliderTracks.Saturation(centre), _ => Controls.SliderTracks.Luminance(centre) };
                    mixerRows.Children.Add(Slider(CameraRawMixer.Names[family], s => s.Mixer.Get(t, f), -100, 100, (s, v) => s with { Mixer = s.Mixer.With(t, f, v) }, track: track));
                }
            }
            BuildMixer();
            var families = Ui.Column(8, StyleRow("Adjust",
                Ui.Combo(mixerTabs, "Hue", Locale.T, t => { mixerTab = Array.IndexOf(mixerTabs, t); BuildMixer(); }, 130)), mixerRows);
            var pointRows = Groups();
            pointPicker = Ui.Switch("Sample Point Color", pickingPoint, on =>
            {
                pickingPoint = on;
                if (on) DeselectOtherPickers(pointPicker);
                SyncPickCursor();
            });
            pointPicker.IsEnabled = canSample;
            var pointPage = Ui.Column(8, pointPicker, pointRows);
            void BuildPoints()
            {
                pointRows.Children.Clear();
                if (current.Mixer.Points.Length == 0) return;
                selectedPoint = Math.Clamp(selectedPoint, 0, current.Mixer.Points.Length - 1);
                var points = Enumerable.Range(0, current.Mixer.Points.Length).ToArray();
                var point = Ui.Combo(points, selectedPoint, index => $"{Locale.T("Point")} {index + 1}",
                    index => { selectedPoint = index; BuildPoints(); Refresh(); }, double.NaN);
                point.Height = PanelParameter.ControlHeight;
                var remove = TrashButton("Remove Color Point", "CameraRawRemoveColorPoint", () =>
                {
                    Update(current with { Mixer = current.Mixer with
                    {
                        Points = current.Mixer.Points.Where((_, index) => index != selectedPoint).ToArray()
                    } });
                    if (current.Mixer.Points.Length == 0) showPointRange = false;
                    BuildPoints();
                    Refresh();
                });
                var showRange = Ui.Switch("Visualize Range", showPointRange, on => { showPointRange = on; Refresh(); });
                showRange.Name = "CameraRawVisualizeRange";
                pointRows.Children.Add(Rows(WithTrailingAction(point, remove), showRange));
                var baseline = new CameraRawPointColor(0, 0, 0);
                Control PointSlider(string label, string name, Func<CameraRawPointColor, double> read, double min, double max,
                    Func<CameraRawPointColor, double, CameraRawPointColor> change, double step = 1)
                {
                    var field = PanelParameter.Create(label, read(current.Mixer.Points[selectedPoint]), min, max, value =>
                    {
                        var copy = (CameraRawPointColor[])current.Mixer.Points.Clone();
                        copy[selectedPoint] = change(copy[selectedPoint], value);
                        Update(current with { Mixer = current.Mixer with { Points = copy } });
                    }, step: step, format: step < 1 ? "0.00" : "0", reset: read(baseline));
                    field.PanelValueWidth = 45;
                    AutomationProperties.SetName(field, Locale.T(name));
                    return field;
                }
                pointRows.Children.Add(Section("Shift",
                    PointSlider("Hue", "Hue Shift", p => p.HueShift, -100, 100, (p, v) => p with { HueShift = v }),
                    PointSlider("Saturation", "Saturation Shift", p => p.SaturationShift, -100, 100, (p, v) => p with { SaturationShift = v }),
                    PointSlider("Luminance", "Luminance Shift", p => p.LuminanceShift, -100, 100, (p, v) => p with { LuminanceShift = v })));
                pointRows.Children.Add(Section("Range",
                    PointSlider("Hue", "Hue Range", p => p.HueRange, 5, 180, (p, v) => p with { HueRange = v }),
                    PointSlider("Saturation", "Saturation Range", p => p.SaturationRange, .05, 1, (p, v) => p with { SaturationRange = v }, .01),
                    PointSlider("Luminance", "Luminance Range", p => p.LuminanceRange, .05, 1, (p, v) => p with { LuminanceRange = v }, .01)));
            }
            rebuildPointControls = BuildPoints;
            BuildPoints();
            pointPage.IsVisible = pointPageActive;
            families.IsVisible = !pointPageActive;
            var mixerMode = Guid.NewGuid().ToString();
            var hsl = new RadioButton { Content = Locale.T("HSL"), GroupName = mixerMode, IsChecked = !pointPageActive };
            var pointColor = new RadioButton { Content = Locale.T("Point Color"), GroupName = mixerMode, IsChecked = pointPageActive };
            hsl.IsCheckedChanged += (_, _) =>
            {
                if (hsl.IsChecked != true) return;
                pointPageActive = false;
                pointPage.IsVisible = false;
                families.IsVisible = true;
                pointPicker.IsChecked = false;
                Refresh();
            };
            pointColor.IsCheckedChanged += (_, _) =>
            {
                if (pointColor.IsChecked != true) return;
                pointPageActive = true;
                pointPage.IsVisible = true;
                families.IsVisible = false;
                Refresh();
            };
            Group(CameraRawGroup.Mixer, "Color Mixer", Groups(
                PanelParameter.Segments(hsl, pointColor), families, pointPage));

            // Detail.
            Group(CameraRawGroup.Detail, "Detail", Groups(
                Section("Sharpening",
                    Slider("Amount", s => s.Detail.SharpenAmount, 0, 150, (s, v) => s with { Detail = s.Detail with { SharpenAmount = v } }),
                    Slider("Radius", s => s.Detail.SharpenRadius, 0, 100, (s, v) => s with { Detail = s.Detail with { SharpenRadius = v } }),
                    Slider("Detail", s => s.Detail.SharpenDetail, 0, 100, (s, v) => s with { Detail = s.Detail with { SharpenDetail = v } }),
                    Slider("Masking", s => s.Detail.SharpenMasking, 0, 100, (s, v) => s with { Detail = s.Detail with { SharpenMasking = v } },
                        tip: "Keeps sharpening to the edges", altMode: CameraRawPreviewMode.SharpenMask)),
                Section("Noise Reduction",
                    Ui.Column(9,
                        Section("Luminance Noise", 11,
                            Slider("Luminance", s => s.Detail.NoiseLuminance, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseLuminance = v } }),
                            Slider("Detail", s => s.Detail.NoiseLuminanceDetail, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseLuminanceDetail = v } }),
                            Slider("Contrast", s => s.Detail.NoiseLuminanceContrast, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseLuminanceContrast = v } })),
                        Section("Color Noise", 11,
                            Slider("Color", s => s.Detail.NoiseColor, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseColor = v } }),
                            Slider("Detail", s => s.Detail.NoiseColorDetail, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseColorDetail = v } }),
                            Slider("Smoothness", s => s.Detail.NoiseColorSmoothness, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseColorSmoothness = v } }))))));

            // Optics.
            var o = initial.Optics;
            const string defringeTip = "Click a purple or green fringe to set its hue range.";
            var fringeButton = new ToggleButton
            {
                Classes = { "flat", "layout-toggle" }, Name = "CameraRawDefringePicker",
                Width = 28, Height = 28, MinWidth = 0, MinHeight = 0, Padding = default,
                Content = Icons.Create(Icons.Eyedropper, 15), IsChecked = pickingDefringe, IsEnabled = canSample
            };
            defringePicker = fringeButton;
            AutomationProperties.SetName(fringeButton, Locale.T("Defringe Eyedropper"));
            Locale.Tip(fringeButton, defringeTip);
            var fringeHint = Ui.Label(Locale.T(defringeTip), Palette.Secondary, 12);
            fringeHint.TextWrapping = TextWrapping.Wrap;
            fringeHint.Margin = new Thickness(2, 0, 0, 2);
            fringeHint.IsVisible = pickingDefringe;
            fringeButton.IsCheckedChanged += (_, _) =>
            {
                pickingDefringe = fringeButton.IsChecked == true;
                if (pickingDefringe) DeselectOtherPickers(fringeButton);
                fringeHint.IsVisible = pickingDefringe;
                SyncPickCursor();
            };
            var purpleAmount = Slider("Purple Amount", s => s.Optics.PurpleAmount, 0, 100, (s, v) => s with { Optics = s.Optics with { PurpleAmount = v } });
            var purpleLow = Slider("Purple Hue Low", s => s.Optics.PurpleHueLow, 0, 360, (s, v) => s with { Optics = s.Optics with { PurpleHueLow = v } });
            var purpleHigh = Slider("Purple Hue High", s => s.Optics.PurpleHueHigh, 0, 360, (s, v) => s with { Optics = s.Optics with { PurpleHueHigh = v } });
            var greenAmount = Slider("Green Amount", s => s.Optics.GreenAmount, 0, 100, (s, v) => s with { Optics = s.Optics with { GreenAmount = v } });
            var greenLow = Slider("Green Hue Low", s => s.Optics.GreenHueLow, 0, 360, (s, v) => s with { Optics = s.Optics with { GreenHueLow = v } });
            var greenHigh = Slider("Green Hue High", s => s.Optics.GreenHueHigh, 0, 360, (s, v) => s with { Optics = s.Optics with { GreenHueHigh = v } });
            syncDefringe = optics =>
            {
                purpleAmount.Value = optics.PurpleAmount;
                purpleLow.Value = optics.PurpleHueLow;
                purpleHigh.Value = optics.PurpleHueHigh;
                greenAmount.Value = optics.GreenAmount;
                greenLow.Value = optics.GreenHueLow;
                greenHigh.Value = optics.GreenHueHigh;
            };
            Group(CameraRawGroup.Optics, "Optics", Groups(
                Ui.Column(9,
                    Rows(
                        Ui.Switch("Remove Chromatic Aberration", o.RemoveChromaticAberration, v => Update(current with { Optics = current.Optics with { RemoveChromaticAberration = v } })),
                        Ui.Switch("Enable Lens Profile Corrections", o.EnableLensProfile, v => Update(current with { Optics = current.Optics with { EnableLensProfile = v } }))),
                    Rows(
                        Slider("Distortion", s => s.Optics.ProfileDistortion, 0, 100, (s, v) => s with { Optics = s.Optics with { ProfileDistortion = v } }, tip: "Profile strength; a rendered layer carries no lens data, so this scales a generic correction"),
                        Slider("Vignetting", s => s.Optics.ProfileVignetting, 0, 100, (s, v) => s with { Optics = s.Optics with { ProfileVignetting = v } }))),
                Section("Manual",
                    Slider("Distortion", s => s.Optics.Distortion, -100, 100, (s, v) => s with { Optics = s.Optics with { Distortion = v } }, tip: "Negative straightens lines that bow outward (barrel); positive, lines that bow inward (pincushion).")),
                Rows(WithTrailingAction(SectionHeading("Defringe", 12), fringeButton), fringeHint,
                    purpleAmount, purpleLow, purpleHigh, greenAmount, greenLow, greenHigh),
                Section("Vignette",
                    Slider("Amount", s => s.Optics.VignetteAmount, -100, 100, (s, v) => s with { Optics = s.Optics with { VignetteAmount = v } }, tip: "Brightens the corners to counter lens falloff"),
                    Slider("Midpoint", s => s.Optics.VignetteMidpoint, 0, 100, (s, v) => s with { Optics = s.Optics with { VignetteMidpoint = v } }))));

            // Geometry uses the canvas for guide placement.
            {
                void SetGeometry(Func<CameraRawGeometry, CameraRawGeometry> change)
                {
                    Update(current with { Geometry = change(current.Geometry) });
                    canvas.InvalidateVisual();
                }
                var geometry = current.Geometry;
                ComboBox? upright = null;
                guideMode = Ui.Switch("Draw Guides", drawingGuide, on =>
                {
                    drawingGuide = on;
                    if (!on) return;
                    DeselectOtherPickers(guideMode);
                    if (upright != null) upright.SelectedIndex = 1;
                    SetGeometry(g => g with { Guided = true });
                });
                upright = Ui.Combo(new[] { "Off", "Guides" }, geometry.Guided ? "Guides" : "Off", Locale.T, mode =>
                {
                    if (mode == "Off") guideMode.IsChecked = false;
                    SetGeometry(g => g with { Guided = mode == "Guides" });
                }, 125);
                guideMode.IsEnabled = canSample;
                clearGuides = TrashButton("Clear Guides", "CameraRawClearGuides", () => SetGeometry(g => g with { Guides = [] }));
                clearGuides.IsEnabled = geometry.Guides.Length > 0;
                guideMode.VerticalAlignment = VerticalAlignment.Center;
                Group(CameraRawGroup.Geometry, "Geometry", Groups(
                    Rows(StyleRow("Upright", upright), WithTrailingAction(guideMode, clearGuides)),
                    Rows(
                        StyleRow("Projection", Ui.Combo(new[] { "Perspective", "Rectilinear" }, geometry.Rectilinear ? "Rectilinear" : "Perspective",
                            Locale.T, mode => SetGeometry(g => g with { Rectilinear = mode == "Rectilinear" }), 145)),
                        Slider("Vertical", s => s.Geometry.Vertical, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Vertical = v } }),
                        Slider("Horizontal", s => s.Geometry.Horizontal, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Horizontal = v } }),
                        Slider("Rotate", s => s.Geometry.Rotate, -45, 45, (s, v) => s with { Geometry = s.Geometry with { Rotate = v } }, .1, "0.0"),
                        Slider("Aspect", s => s.Geometry.Aspect, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Aspect = v } }),
                        Slider("Scale", s => s.Geometry.Scale, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Scale = v } }),
                        Slider("Offset X", s => s.Geometry.OffsetX, -100, 100, (s, v) => s with { Geometry = s.Geometry with { OffsetX = v } }),
                        Slider("Offset Y", s => s.Geometry.OffsetY, -100, 100, (s, v) => s with { Geometry = s.Geometry with { OffsetY = v } })),
                    Ui.Switch("Constrain Crop", geometry.ConstrainCrop, on => SetGeometry(g => g with { ConstrainCrop = on }))));
            }

            // Calibration.
            var c = initial.Calibration;
            var processes = Enumerable.Range(1, 6).ToArray();
            static string ProcessSummary(int process) => Locale.T(CameraRawCalibration.ProcessSummary(process));
            var processSummary = Ui.Label(ProcessSummary(c.Process), Palette.Secondary, 12);
            processSummary.TextWrapping = TextWrapping.Wrap;
            processSummary.Margin = new Thickness(2, 0, 6, 0);
            var process = Ui.Combo(processes, c.Process, p => string.Format(Locale.T("Version {0}"), p), p =>
            {
                Update(current with { Calibration = current.Calibration with { Process = p } });
                processSummary.Text = ProcessSummary(p);
            });
            Group(CameraRawGroup.Calibration, "Calibration", Groups(
                Ui.Column(8, StyleRow("Process", process), processSummary),
                Slider("Shadow Tint", s => s.Calibration.ShadowTint, -100, 100, (s, v) => s with { Calibration = s.Calibration with { ShadowTint = v } }, track: Controls.SliderTracks.Tint, tip: "Green to magenta in the shadows"),
                Section("Red Primary",
                    Slider("Hue", s => s.Calibration.RedHue, -100, 100, (s, v) => s with { Calibration = s.Calibration with { RedHue = v } }, track: Controls.SliderTracks.Hue(0)),
                    Slider("Saturation", s => s.Calibration.RedSaturation, -100, 100, (s, v) => s with { Calibration = s.Calibration with { RedSaturation = v } }, track: Controls.SliderTracks.Saturation(0))),
                Section("Green Primary",
                    Slider("Hue", s => s.Calibration.GreenHue, -100, 100, (s, v) => s with { Calibration = s.Calibration with { GreenHue = v } }, track: Controls.SliderTracks.Hue(120)),
                    Slider("Saturation", s => s.Calibration.GreenSaturation, -100, 100, (s, v) => s with { Calibration = s.Calibration with { GreenSaturation = v } }, track: Controls.SliderTracks.Saturation(120))),
                Section("Blue Primary",
                    Slider("Hue", s => s.Calibration.BlueHue, -100, 100, (s, v) => s with { Calibration = s.Calibration with { BlueHue = v } }, track: Controls.SliderTracks.Hue(240)),
                    Slider("Saturation", s => s.Calibration.BlueSaturation, -100, 100, (s, v) => s with { Calibration = s.Calibration with { BlueSaturation = v } }, track: Controls.SliderTracks.Saturation(240)))));

        }
        var scopes = Ui.Column(6, scopeTabs, new Border { Child = scopeGraph, CornerRadius = new CornerRadius(8), ClipToBounds = true }, readout);
        try
        {
            BuildGroups();
            owner.AddHandler(InputElement.KeyDownEvent, AltDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            owner.AddHandler(InputElement.KeyUpEvent, AltUp, RoutingStrategies.Tunnel, handledEventsToo: true);
            owner.Deactivated += WindowDeactivated;
            Refresh();
            CameraRawSettings? confirmed = null;
            var resetAll = PanelParameter.ResetButton("CameraRawReset", "Reset", () =>
            {
                hidden.Clear();
                compare.IsChecked = false;
                Update(new CameraRawSettings());
                BuildGroups();
            });
            compare.Width = double.NaN;
            compare.Padding = new Thickness(9, 0);
            void CompareLabel() => compare.Content = Ui.Row(6, Icons.Create(Icons.LayoutColumns, 16),
                Ui.Label(Locale.T(ShowingOriginal() ? "Show result" : "Show original")));
            CompareLabel();
            compare.IsCheckedChanged += (_, _) => CompareLabel();
            return await show(groups, Ui.Row(6, compare, resetAll), scopes, () =>
            {
                draft.Invalidate();
                scopeRevision++;
                confirmed = Rendered();
                return prepare(confirmed);
            }) ? confirmed : null;
        }
        finally
        {
            closed = true;
            resetPreview();
            owner.RemoveHandler(InputElement.KeyDownEvent, AltDown);
            owner.RemoveHandler(InputElement.KeyUpEvent, AltUp);
            owner.Deactivated -= WindowDeactivated;
            canvas.SetFilterPicker(false);
            canvas.StartFilterPointer = null;
            canvas.HoverFilterPointer = null;
            canvas.MoveFilterPointer = null;
            canvas.EndFilterPointer = null;
            canvas.DrawFilterHandles = null;
            canvas.InvalidateVisual();
        }
    }

    private static StackPanel Rows(params Control[] controls) => Ui.Column(2, controls);

    private static StackPanel Groups(params Control[] controls) => Ui.Column(11, controls);

    private static StackPanel Section(string title, params Control[] controls) => Section(title, 12, controls);

    private static StackPanel Section(string title, double headingSize, params Control[] controls)
    {
        var section = Rows(controls);
        section.Children.Insert(0, SectionHeading(title, headingSize));
        return section;
    }

    private static TextBlock SectionHeading(string title, double headingSize)
    {
        var heading = Ui.Label(Locale.T(title), Palette.Subheading, headingSize, FontWeight.SemiBold);
        heading.Margin = new Thickness(2, 0, 0, 2);
        heading.VerticalAlignment = VerticalAlignment.Center;
        return heading;
    }

    private static Button TrashButton(string label, string name, Action remove)
    {
        var button = Ui.IconButton(Icons.Trash, label, remove, 15);
        button.Name = name;
        button.Width = button.Height = PanelParameter.ControlHeight;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = default;
        button.VerticalAlignment = VerticalAlignment.Center;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        return button;
    }

    private static Grid WithTrailingAction(Control content, Button action)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8,
            Children = { content, action } };
        Grid.SetColumn(action, 1);
        return row;
    }

    private static Grid FieldWithAction(string label, Control field, Control action)
    {
        var row = PanelParameter.Labeled(label, field);
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(action, 2);
        action.Height = PanelParameter.ControlHeight;
        row.Children.Add(action);
        return row;
    }
}
