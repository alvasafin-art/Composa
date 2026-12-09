using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>
/// The Camera Raw Filter's panel: a histogram of the graded layer, a thumbnail that doubles as the white-balance
/// eyedropper, then the groups Light, Color, Color Grading, Effects, Curve, Color Mixer, Detail, Optics and
/// Calibration, each collapsible and switchable off without clearing its sliders. The bounded layer preview
/// follows the controls while the canvas can update at rest. OK returns the latest enabled grade.
/// </summary>
public static class CameraRawDialog
{
    private const double LabelWidth = 96, FieldWidth = 300;

    /// <param name="original">The layer's pixels before the filter, for the eyedropper and Auto.</param>
    public static async Task<CameraRawSettings?> Show(Window owner, CameraRawSettings initial, SKBitmap original,
        Action<CameraRawSettings> changed, Func<CameraRawSettings, Task<bool>>? render = null, Action? changing = null,
        Func<CameraRawSettings, FilterSettings>? draftSettings = null, SKBitmap? selection = null,
        Func<Control, Task<bool>>? showDocked = null, Controls.CanvasView? canvas = null, SKMatrix? sourceToDocument = null,
        Action<bool, bool>? setClipping = null)
    {
        var current = initial;
        var docked = showDocked != null;
        var hidden = new HashSet<CameraRawGroup>();
        CameraRawSettings Rendered() => hidden.Aggregate(current, (settings, group) => settings.Without(group));
        var histogram = new HistogramView { Height = docked ? 110 : 90, Histogram = Histogram.Of(original), OverlayChannels = docked };
        var vectorscope = new VectorscopeView { Height = docked ? 110 : 138, IsVisible = false, Name = "CameraRawVectorscope" };
        void SelectScope(string value)
        {
            vectorscope.IsVisible = value == "Vectorscope";
            histogram.IsVisible = !vectorscope.IsVisible;
        }
        var scope = Ui.Combo(new[] { "Histogram", "Vectorscope" }, "Histogram", Locale.T, SelectScope, 145);
        var scopeGraph = new Grid { Name = "CameraRawScope", Background = Palette.Field, ClipToBounds = true };
        scopeGraph.Children.AddRange([histogram, vectorscope]);
        var scopeItems = new[] { "Histogram", "Vectorscope" }.Select(value => new MenuItem
        {
            Header = Locale.T(value), ToggleType = MenuItemToggleType.Radio, GroupName = "CameraRawScope", IsChecked = value == "Histogram"
        }).ToArray();
        for (var i = 0; i < scopeItems.Length; i++)
        {
            var value = i == 0 ? "Histogram" : "Vectorscope";
            scopeItems[i].Click += (_, _) =>
            {
                foreach (var item in scopeItems) item.IsChecked = Equals(item.Header, Locale.T(value));
                SelectScope(value);
            };
        }
        scopeGraph.ContextMenu = new ContextMenu { ItemsSource = scopeItems };
        Locale.Tip(scopeGraph, "Right-click the scope to switch between Histogram and Vectorscope.");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(showDocked != null ? 75 : 180) };
        var wide = owner.Bounds.Width >= 820;
        var previewSide = wide ? (int)Math.Clamp(owner.Bounds.Width - 440, 280, 570) : 240;
        var display = Ui.DisplayProfile(owner);
        using var thumb = Ui.ToAvaloniaBitmap(original, previewSide, display);
        Avalonia.Media.Imaging.Bitmap? renderedThumb = null;
        ToggleButton compare = docked
            ? new CheckBox { Name = "CameraRawPreviewToggle", Content = Locale.T("Preview"), IsChecked = true }
            : new ToggleButton { Name = "CameraRawBefore", Content = Locale.T("Before"), MinWidth = 70 };
        bool ShowingOriginal() => docked ? compare.IsChecked != true : compare.IsChecked == true;
        bool shadowClipping = false, highlightClipping = false;
        void SyncClipping() => setClipping?.Invoke(!ShowingOriginal() && shadowClipping, !ShowingOriginal() && highlightClipping);
        ToggleButton ClippingButton(bool shadow)
        {
            var tip = shadow ? "Show clipped shadows in blue on the preview." : "Show clipped highlights in red on the preview.";
            var triangle = new Icons.Icon(null, "M12 2L24 22H0Z");
            var button = new ToggleButton
            {
                Name = shadow ? "CameraRawShadowClipping" : "CameraRawHighlightClipping", Classes = { "flat" }, Padding = new Thickness(4),
                Width = 22, Height = 20, MinHeight = 0, MinWidth = 0, Margin = new Thickness(2),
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
                SyncClipping();
                Refresh();
            };
            return button;
        }
        var scale = Math.Min(previewSide / (double)original.Width, (wide ? Math.Clamp(owner.Bounds.Height - 220, 240, 540) : 145) / (double)original.Height);
        var preview = new Image { Name = "CameraRawPreview", Source = thumb, Width = original.Width * scale, Height = original.Height * scale,
            Stretch = Stretch.Uniform, Cursor = new Cursor(StandardCursorType.Cross) };
        var draft = new FilterDraftPreview(original, previewSide, display, histogram: true, (bitmap, bins) =>
        {
            histogram.Histogram = bins; histogram.InvalidateVisual();
            var previous = renderedThumb;
            renderedThumb = bitmap;
            preview.Source = ShowingOriginal() ? thumb : bitmap;
            previous?.Dispose();
        }, selection, vectorscope.SetBins);
        if (setClipping != null)
        {
            scopeGraph.Children.Add(ClippingButton(true));
            scopeGraph.Children.Add(ClippingButton(false));
        }
        compare.IsCheckedChanged += (_, _) =>
        {
            preview.Source = ShowingOriginal() ? thumb : renderedThumb ?? thumb;
            if (docked)
            {
                SyncClipping();
                Refresh();
            }
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (render != null) _ = render(docked && ShowingOriginal() ? new() : Rendered());
            else changed(Rendered());
        };
        void Refresh()
        {
            if (showDocked == null) changing?.Invoke();
            var value = docked && ShowingOriginal() ? new() : Rendered();
            draft.Request(draftSettings?.Invoke(value) ?? new() { Kind = FilterKind.CameraRaw, CameraRaw = value });
            if (showDocked == null) timer.Stop();
            if (!timer.IsEnabled) timer.Start();
        }
        var eyes = new Dictionary<CameraRawGroup, Button>();
        var resets = new Dictionary<CameraRawGroup, Button>();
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
            foreach (var (group, reset) in resets) reset.IsVisible = !docked || current.Adjusts(group);
            Refresh();
        }

        // The thumbnail: click a pixel that should be neutral and Temperature and Tint follow.
        Locale.Tip(preview, "Click a pixel that should be neutral to set the white balance from it");
        var readout = Ui.Label("R —   G —   B —", Palette.Secondary);
        readout.FontSize = 11;
        Action<double>? setTemperature = null, setTint = null;
        void SetWhiteBalance(SKPoint pixel)
        {
            if (CameraRawPixels.WhiteBalanceAt(original, (int)pixel.X, (int)pixel.Y) is not { } solved) return;
            Update(current with { Temperature = Math.Clamp(solved.Temperature, -100, 100), Tint = Math.Clamp(solved.Tint, -100, 100), WhiteBalance = CameraRawWhiteBalance.Custom });
            setTemperature?.Invoke(current.Temperature);
            setTint?.Invoke(current.Tint);
        }
        preview.PointerMoved += (_, e) =>
        {
            var p = e.GetPosition(preview);
            var color = CameraRawPixels.StraightColor(original, (int)(p.X / preview.Width * original.Width), (int)(p.Y / preview.Height * original.Height));
            readout.Text = color is { } c ? $"R {Math.Round(c.Red * 255)}   G {Math.Round(c.Green * 255)}   B {Math.Round(c.Blue * 255)}" : "R —   G —   B —";
        };
        preview.PointerPressed += (_, e) =>
        {
            var p = e.GetPosition(preview);
            SetWhiteBalance(new((float)(p.X / preview.Width * original.Width), (float)(p.Y / preview.Height * original.Height)));
        };

        bool pickingWhite = false, drawingGuide = false, pickingPoint = false;
        int selectedPoint = -1;
        Action? rebuildPointControls = null;
        CameraRawGuide? guideDraft = null;
        if (canvas != null && sourceToDocument is { } mapping && mapping.TryInvert(out var documentToSource))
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
            Point Screen(double x, double y) => canvas.ToScreen(mapping.MapPoint((float)(x * original.Width), (float)((1 - y) * original.Height)));
            canvas.StartFilterPointer = p =>
            {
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
                if (!current.Geometry.Guided || hidden.Contains(CameraRawGroup.Geometry)) return;
                var pen = new Pen(Palette.Accent, 2);
                foreach (var guide in current.Geometry.Guides)
                    context.DrawLine(pen, Screen(guide.StartX, guide.StartY), Screen(guide.EndX, guide.EndY));
                if (guideDraft is { } draftGuide)
                    context.DrawLine(pen, Screen(draftGuide.StartX, draftGuide.StartY), Screen(draftGuide.EndX, draftGuide.EndY));
            };
        }
        var groups = new StackPanel { Spacing = 4 };
        var fieldWidth = docked ? Math.Max(165, Math.Min(440, owner.Bounds.Width * 0.65) - 78) : FieldWidth;
        void BuildGroups()
        {
            var openGroups = groups.Children.OfType<Expander>().Where(e => e.IsExpanded).Select(e => e.Tag).ToHashSet();
            var firstBuild = groups.Children.Count == 0;
            groups.Children.Clear();
            eyes.Clear();
            resets.Clear();
            initial = current;
            Expander Group(CameraRawGroup group, string title, Control body, bool open = false)
            {
                var eye = new Button { Classes = { "flat" }, Padding = new Thickness(4), Content = Icons.Create(hidden.Contains(group) ? Icons.EyeOff : Icons.Eye, 13, Palette.Secondary), IsVisible = initial.Adjusts(group) };
                Locale.Tip(eye, "Switch this group off or on without clearing its sliders");
                eye.Click += (_, _) =>
                {
                    if (!hidden.Remove(group)) hidden.Add(group);
                    eye.Content = Icons.Create(hidden.Contains(group) ? Icons.EyeOff : Icons.Eye, 13, Palette.Secondary);
                    Refresh();
                };
                eyes[group] = eye;
                void Reset()
                {
                    hidden.Remove(group);
                    Update(current.Without(group));
                    BuildGroups();
                }
                var reset = docked ? Ui.IconButton(new Icons.Icon("M3 11a9 9 0 1 1 2 7M3 5v6h6"), "Reset", Reset, 13)
                    : Ui.TextButton("Reset", Reset);
                if (docked) reset.Padding = new Thickness(4);
                reset.Classes.Add("flat");
                resets[group] = reset;
                reset.IsVisible = !docked || initial.Adjusts(group);
                Locale.Tip(reset, "Reset " + title);
                var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Width = 272 };
                Grid.SetColumn(reset, 1); header.Children.Add(reset);
                header.Children.Add(Ui.Label(Locale.T(title), weight: FontWeight.SemiBold));
                Grid.SetColumn(eye, 2);
                header.Children.Add(eye);
                body.Margin = docked ? new Thickness(18, 0, 0, 6) : new Thickness(8, 6, 0, 4);
                var expander = new Expander { Header = header, Content = body, Tag = group, IsExpanded = firstBuild ? open : openGroups.Contains(group), HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0) };
                if (docked)
                {
                    header.Children.Clear();
                    expander.Header = Locale.T(title);
                    expander.Template = new FuncControlTemplate<Expander>((section, _) =>
                    {
                        var arrow = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
                        var label = Ui.Label(Locale.T(title), size: 13, weight: FontWeight.SemiBold);
                        label.VerticalAlignment = VerticalAlignment.Center;
                        var toggle = new Button
                        {
                            Classes = { "flat" }, Height = 25, MinHeight = 0, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
                            HorizontalContentAlignment = HorizontalAlignment.Left, Content = Ui.Row(6, arrow, label)
                        };
                        toggle.Click += (_, _) => section.IsExpanded = !section.IsExpanded;
                        var caption = new DockPanel { LastChildFill = true };
                        DockPanel.SetDock(reset, Dock.Right);
                        DockPanel.SetDock(eye, Dock.Right);
                        caption.Children.AddRange([reset, eye, toggle]);
                        var content = new ContentPresenter { Content = body };
                        void Sync()
                        {
                            content.IsVisible = section.IsExpanded;
                            arrow.Content = Icons.Create(section.IsExpanded ? Icons.ChevronDown : Icons.ChevronRight, 12, Palette.Secondary);
                        }
                        section.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) Sync(); };
                        Sync();
                        return Ui.Column(0, caption, content);
                    });
                }
                groups.Children.Add(expander);
                return expander;
            }
            // Reset puts a slider back to what a fresh grade has, read from the defaults with the same getter that reads the value.
            var defaults = new CameraRawSettings();
            Controls.SliderField Slider(string label, Func<CameraRawSettings, double> get, double min, double max, Func<CameraRawSettings, double, CameraRawSettings> set, double step = 1, string format = "0", string? tip = null, IReadOnlyList<Color>? track = null)
            {
                var field = docked
                    ? PanelParameter.Create(label, get(current), min, max, v => Update(set(current, v)), fieldWidth,
                        labelWidth: LabelWidth, step: step, format: format, track: track, reset: get(defaults), legacy: true)
                    : Ui.SliderField(label, get(current), min, max, v => Update(set(current, v)), step, format, FieldWidth, track, get(defaults));
                // The field's own tip explains its gestures; what the slider adjusts goes above that.
                if (tip != null) Locale.Tip(field, tip);
                return field;
            }
            Control Column(params Control[] rows) => Ui.Column(docked ? 1 : 6, rows);
            Control Heading(string text) { var label = Ui.Label(Locale.T(text), Palette.Secondary); label.Margin = new Thickness(0, 4, 0, 0); return label; }

            // Light.
            Group(CameraRawGroup.Light, "Light", Column(
                Slider("Exposure", s => s.Exposure, -5, 5, (s, v) => s with { Exposure = v }, 0.05, "0.00", "Brightens or darkens the whole picture, in stops of light"),
                Slider("Contrast", s => s.Contrast, -100, 100, (s, v) => s with { Contrast = v }, tip: "Makes light and dark tones more or less different, mostly around the middle"),
                Slider("Highlights", s => s.Highlights, -100, 100, (s, v) => s with { Highlights = v }),
                Slider("Shadows", s => s.Shadows, -100, 100, (s, v) => s with { Shadows = v }),
                Slider("Whites", s => s.Whites, -100, 100, (s, v) => s with { Whites = v }, tip: "Sets the brightest point"),
                Slider("Blacks", s => s.Blacks, -100, 100, (s, v) => s with { Blacks = v }, tip: "Sets the darkest point")), open: true);

            // Color, with Auto white balance from the layer's average.
            var temperature = Slider("Temperature", s => s.Temperature, -100, 100, (s, v) => s with { Temperature = v, WhiteBalance = CameraRawWhiteBalance.Custom }, tip: "Shifts the picture from blue to yellow", track: Controls.SliderTracks.Temperature);
            var tint = Slider("Tint", s => s.Tint, -100, 100, (s, v) => s with { Tint = v, WhiteBalance = CameraRawWhiteBalance.Custom }, tip: "Shifts the picture from green to magenta", track: Controls.SliderTracks.Tint);
            setTemperature = v => temperature.Value = v;
            setTint = v => tint.Value = v;
            var balanceLabel = Ui.Label(Locale.T("White Balance"));
            balanceLabel.Width = LabelWidth;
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
            Locale.Tip(balance, docked ? "Auto balances the average color; Custom follows Temperature and Tint." :
                "Auto balances the average color; Custom follows Temperature and Tint. Click the thumbnail to set them from one pixel.");
            var picker = new ToggleButton { Classes = { "flat" }, Content = Icons.Create(Icons.Eyedropper, 15), IsChecked = pickingWhite, IsVisible = docked };
            Avalonia.Automation.AutomationProperties.SetName(picker, Locale.T("White Balance Eyedropper"));
            Locale.Tip(picker, "White Balance Eyedropper");
            picker.IsCheckedChanged += (_, _) => { pickingWhite = picker.IsChecked == true; if (pickingWhite) drawingGuide = pickingPoint = false; };
            Group(CameraRawGroup.Color, "Color", Column(
                Ui.Row(8, balanceLabel, balance, picker),
                temperature, tint,
                Slider("Vibrance", s => s.Vibrance, -100, 100, (s, v) => s with { Vibrance = v }, tip: "Strengthens quiet colors more than strong ones, and protects skin tones", track: Controls.SliderTracks.Chroma),
                Slider("Saturation", s => s.Saturation, -100, 100, (s, v) => s with { Saturation = v }, track: Controls.SliderTracks.Chroma)), open: true);

            var wheels = new CameraRawGradeControls(current.Grading, (index, wheel) =>
                Update(current with { Grading = current.Grading.WithWheel(index, wheel) }), Math.Clamp((fieldWidth - 18) / 3, 62, 110));
            Group(CameraRawGroup.Grading, "Color Grading", Column(wheels,
                Slider("Blending", s => s.Grading.Blending, 0, 100, (s, v) => s with { Grading = s.Grading with { Blending = v } }, tip: "How much the three tonal wheels overlap"),
                Slider("Balance", s => s.Grading.Balance, -100, 100, (s, v) => s with { Grading = s.Grading with { Balance = v } }, tip: "Negative favors the shadows, positive the highlights")), open: true);

            // Effects.
            var glowStyles = Enum.GetValues<CameraRawGlowStyle>();
            var vignetteStyles = Enum.GetValues<CameraRawVignetteStyle>();
            static string StyleName(Enum style) => style switch
            {
                CameraRawVignetteStyle.HighlightPriority => "Highlight Priority", CameraRawVignetteStyle.ColorPriority => "Color Priority",
                CameraRawVignetteStyle.PaintOverlay => "Paint Overlay", _ => style.ToString()
            };
            Control StyleRow(string label, Control combo) { var text = Ui.Label(Locale.T(label)); text.Width = LabelWidth; return Ui.Row(8, text, combo); }
            Group(CameraRawGroup.Effects, "Effects", Column(
                Slider("Texture", s => s.Texture, -100, 100, (s, v) => s with { Texture = v }, tip: "Adds or softens small detail"),
                Slider("Clarity", s => s.Clarity, -100, 100, (s, v) => s with { Clarity = v }, tip: "Adds or softens contrast along broader shapes"),
                Slider("Dehaze", s => s.Dehaze, -100, 100, (s, v) => s with { Dehaze = v }, tip: "Clears haze when raised, adds it when lowered"),
                Heading("Glow"),
                Slider("Glow", s => s.Glow, 0, 100, (s, v) => s with { Glow = v }, tip: "Spreads a glow from the bright areas"),
                StyleRow("Style", Ui.Combo(glowStyles, initial.GlowStyle, v => StyleName(v), v => Update(current with { GlowStyle = v }), 140)),
                Slider("Range", s => s.GlowRange, -100, 100, (s, v) => s with { GlowRange = v }, tip: "How bright an area must be to glow; idle until Glow is raised"),
                Slider("Spread", s => s.GlowSpread, -100, 100, (s, v) => s with { GlowSpread = v }, tip: "How far the glow reaches; idle until Glow is raised"),
                Slider("Warmth", s => s.GlowWarmth, -100, 100, (s, v) => s with { GlowWarmth = v }, tip: "Cool to warm; Halation stays red", track: Controls.SliderTracks.Temperature),
                Heading("Vignette"),
                Slider("Amount", s => s.VignetteAmount, -100, 100, (s, v) => s with { VignetteAmount = v }, tip: "Darkens or lightens the edges; the center does not change"),
                StyleRow("Style", Ui.Combo(vignetteStyles, initial.VignetteStyle, v => StyleName(v), v => Update(current with { VignetteStyle = v }), 140)),
                Slider("Midpoint", s => s.VignetteMidpoint, 0, 100, (s, v) => s with { VignetteMidpoint = v }),
                Slider("Roundness", s => s.VignetteRoundness, -100, 100, (s, v) => s with { VignetteRoundness = v }),
                Slider("Feather", s => s.VignetteFeather, 0, 100, (s, v) => s with { VignetteFeather = v }),
                Slider("Highlights", s => s.VignetteHighlights, 0, 100, (s, v) => s with { VignetteHighlights = v }, tip: "Protects bright edges while the vignette darkens (Highlight Priority)"),
                Heading("Grain"),
                Slider("Amount", s => s.GrainAmount, 0, 100, (s, v) => s with { GrainAmount = v }),
                Slider("Size", s => s.GrainSize, 0, 100, (s, v) => s with { GrainSize = v }),
                Slider("Roughness", s => s.GrainRoughness, 0, 100, (s, v) => s with { GrainRoughness = v })));

            // Curve: the parametric sliders and a point curve per channel.
            var curveEditor = new CurveEditor { Width = 240, Height = 240 };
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
            var channelPicker = Ui.Combo(channels, "RGB", c => c, c => curveEditor.Channel = Array.IndexOf(channels, c), 100);
            var resetCurve = Ui.TextButton("Reset", () => { Update(current with { Curve = new CameraRawCurve() }); curveEditor.Curves = ToEditor(current.Curve); });
            resetCurve.MinWidth = 0;
            Group(CameraRawGroup.Curve, "Curve", Column(
                Heading("Parametric"),
                Slider("Highlights", s => s.Curve.Highlights, -100, 100, (s, v) => s with { Curve = s.Curve with { Highlights = v } }),
                Slider("Lights", s => s.Curve.Lights, -100, 100, (s, v) => s with { Curve = s.Curve with { Lights = v } }),
                Slider("Darks", s => s.Curve.Darks, -100, 100, (s, v) => s with { Curve = s.Curve with { Darks = v } }),
                Slider("Shadows", s => s.Curve.Shadows, -100, 100, (s, v) => s with { Curve = s.Curve with { Shadows = v } }),
                Slider("Refine Saturation", s => s.Curve.RefineSaturation, -100, 100, (s, v) => s with { Curve = s.Curve with { RefineSaturation = v } }, tip: "How much the curve also changes saturation"),
                Heading("Point"),
                Ui.Row(8, Ui.Label(Locale.T("Channel"), Palette.Secondary), channelPicker, resetCurve),
                curveEditor));

            // Color Mixer: one tab of eight families at a time.
            var mixerTabs = new[] { "Hue", "Saturation", "Luminance" };
            var mixerTab = 0;
            var mixerRows = new StackPanel { Spacing = 6 };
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
            var families = Column(Ui.Row(8, Ui.Label(Locale.T("Adjust"), Palette.Secondary),
                Ui.Combo(mixerTabs, "Hue", Locale.T, t => { mixerTab = Array.IndexOf(mixerTabs, t); BuildMixer(); }, 130)), mixerRows);
            var pointRows = new StackPanel { Spacing = 6 };
            var pointPage = Ui.Column(6, pointRows);
            if (canvas != null)
                pointPage.Children.Insert(0, Ui.Check("Sample Point Color", pickingPoint, on =>
                {
                    pickingPoint = on;
                    if (on) pickingWhite = drawingGuide = false;
                }));
            void BuildPoints()
            {
                pointRows.Children.Clear();
                if (current.Mixer.Points.Length == 0) return;
                selectedPoint = Math.Clamp(selectedPoint, 0, current.Mixer.Points.Length - 1);
                var points = Enumerable.Range(0, current.Mixer.Points.Length).ToArray();
                pointRows.Children.Add(Ui.Row(8, Ui.Combo(points, selectedPoint, index => $"{Locale.T("Point")} {index + 1}",
                    index => { selectedPoint = index; BuildPoints(); }, 132),
                    Ui.TextButton("Remove", () =>
                    {
                        Update(current with { Mixer = current.Mixer with
                        {
                            Points = current.Mixer.Points.Where((_, index) => index != selectedPoint).ToArray()
                        } });
                        BuildPoints();
                    })));
                var baseline = new CameraRawPointColor(0, 0, 0);
                void Add(string label, Func<CameraRawPointColor, double> read, double min, double max,
                    Func<CameraRawPointColor, double, CameraRawPointColor> change, double step = 1) =>
                    pointRows.Children.Add(Ui.SliderField(label, read(current.Mixer.Points[selectedPoint]), min, max, value =>
                    {
                        var copy = (CameraRawPointColor[])current.Mixer.Points.Clone();
                        copy[selectedPoint] = change(copy[selectedPoint], value);
                        Update(current with { Mixer = current.Mixer with { Points = copy } });
                    }, step, step < 1 ? "0.00" : "0", FieldWidth, reset: read(baseline)));
                Add("Hue Shift", p => p.HueShift, -100, 100, (p, v) => p with { HueShift = v });
                Add("Saturation Shift", p => p.SaturationShift, -100, 100, (p, v) => p with { SaturationShift = v });
                Add("Luminance Shift", p => p.LuminanceShift, -100, 100, (p, v) => p with { LuminanceShift = v });
                Add("Hue Range", p => p.HueRange, 5, 180, (p, v) => p with { HueRange = v });
                Add("Saturation Range", p => p.SaturationRange, .05, 1, (p, v) => p with { SaturationRange = v }, .01);
                Add("Luminance Range", p => p.LuminanceRange, .05, 1, (p, v) => p with { LuminanceRange = v }, .01);
            }
            rebuildPointControls = BuildPoints;
            BuildPoints();
            pointPage.IsVisible = false;
            Group(CameraRawGroup.Mixer, "Color Mixer", Column(
                Ui.Combo(new[] { "HSL", "Point Color" }, "HSL", Locale.T, name =>
                {
                    pointPage.IsVisible = name == "Point Color";
                    families.IsVisible = !pointPage.IsVisible;
                    if (!pointPage.IsVisible) pickingPoint = false;
                }, 140), families, pointPage));


            // Detail.
            Group(CameraRawGroup.Detail, "Detail", Column(
                Heading("Sharpening"),
                Slider("Amount", s => s.Detail.SharpenAmount, 0, 150, (s, v) => s with { Detail = s.Detail with { SharpenAmount = v } }),
                Slider("Radius", s => s.Detail.SharpenRadius, 0, 100, (s, v) => s with { Detail = s.Detail with { SharpenRadius = v } }),
                Slider("Detail", s => s.Detail.SharpenDetail, 0, 100, (s, v) => s with { Detail = s.Detail with { SharpenDetail = v } }),
                Slider("Masking", s => s.Detail.SharpenMasking, 0, 100, (s, v) => s with { Detail = s.Detail with { SharpenMasking = v } }, tip: "Keeps sharpening to the edges"),
                Heading("Noise Reduction"),
                Slider("Luminance", s => s.Detail.NoiseLuminance, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseLuminance = v } }),
                Slider("Detail", s => s.Detail.NoiseLuminanceDetail, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseLuminanceDetail = v } }),
                Slider("Contrast", s => s.Detail.NoiseLuminanceContrast, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseLuminanceContrast = v } }),
                Slider("Color", s => s.Detail.NoiseColor, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseColor = v } }),
                Slider("Detail", s => s.Detail.NoiseColorDetail, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseColorDetail = v } }),
                Slider("Smoothness", s => s.Detail.NoiseColorSmoothness, 0, 100, (s, v) => s with { Detail = s.Detail with { NoiseColorSmoothness = v } })));

            // Optics.
            var o = initial.Optics;
            Group(CameraRawGroup.Optics, "Optics", Column(
                Ui.Check("Remove Chromatic Aberration", o.RemoveChromaticAberration, v => Update(current with { Optics = current.Optics with { RemoveChromaticAberration = v } })),
                Ui.Check("Enable Lens Profile Corrections", o.EnableLensProfile, v => Update(current with { Optics = current.Optics with { EnableLensProfile = v } })),
                Slider("Distortion", s => s.Optics.ProfileDistortion, 0, 100, (s, v) => s with { Optics = s.Optics with { ProfileDistortion = v } }, tip: "Profile strength; a rendered layer carries no lens data, so this scales a generic correction"),
                Slider("Vignetting", s => s.Optics.ProfileVignetting, 0, 100, (s, v) => s with { Optics = s.Optics with { ProfileVignetting = v } }),
                Heading("Manual"),
                Slider("Distortion", s => s.Optics.Distortion, -100, 100, (s, v) => s with { Optics = s.Optics with { Distortion = v } }, tip: "Negative straightens lines that bow outward (barrel); positive, lines that bow inward (pincushion)."),
                Heading("Defringe"),
                Slider("Purple Amount", s => s.Optics.PurpleAmount, 0, 100, (s, v) => s with { Optics = s.Optics with { PurpleAmount = v } }),
                Slider("Purple Hue Low", s => s.Optics.PurpleHueLow, 0, 360, (s, v) => s with { Optics = s.Optics with { PurpleHueLow = v } }),
                Slider("Purple Hue High", s => s.Optics.PurpleHueHigh, 0, 360, (s, v) => s with { Optics = s.Optics with { PurpleHueHigh = v } }),
                Slider("Green Amount", s => s.Optics.GreenAmount, 0, 100, (s, v) => s with { Optics = s.Optics with { GreenAmount = v } }),
                Slider("Green Hue Low", s => s.Optics.GreenHueLow, 0, 360, (s, v) => s with { Optics = s.Optics with { GreenHueLow = v } }),
                Slider("Green Hue High", s => s.Optics.GreenHueHigh, 0, 360, (s, v) => s with { Optics = s.Optics with { GreenHueHigh = v } }),
                Heading("Vignette"),
                Slider("Amount", s => s.Optics.VignetteAmount, -100, 100, (s, v) => s with { Optics = s.Optics with { VignetteAmount = v } }, tip: "Brightens the corners to counter lens falloff"),
                Slider("Midpoint", s => s.Optics.VignetteMidpoint, 0, 100, (s, v) => s with { Optics = s.Optics with { VignetteMidpoint = v } })));

            if (showDocked != null || initial.Geometry.Adjusts)
            {
                void SetGeometry(Func<CameraRawGeometry, CameraRawGeometry> change)
                {
                    Update(current with { Geometry = change(current.Geometry) });
                    canvas?.InvalidateVisual();
                }
                var geometry = current.Geometry;
                ComboBox? upright = null;
                var guideMode = Ui.Check("Draw Guides", drawingGuide, on =>
                {
                    drawingGuide = on;
                    if (!on) return;
                    pickingWhite = pickingPoint = false;
                    if (upright != null) upright.SelectedIndex = 1;
                    SetGeometry(g => g with { Guided = true });
                });
                upright = Ui.Combo(new[] { "Off", "Guided" }, geometry.Guided ? "Guided" : "Off", Locale.T, mode =>
                {
                    if (mode == "Off") guideMode.IsChecked = false;
                    SetGeometry(g => g with { Guided = mode == "Guided" });
                }, 125);
                guideMode.IsVisible = canvas != null;
                Group(CameraRawGroup.Geometry, "Geometry", Column(
                    Ui.Row(8, Ui.Label(Locale.T("Upright")), upright),
                    guideMode,
                    Ui.TextButton("Clear Guides", () => SetGeometry(g => g with { Guides = [] })),
                    Ui.Row(8, Ui.Label(Locale.T("Projection")), Ui.Combo(new[] { "Perspective", "Rectilinear" }, geometry.Rectilinear ? "Rectilinear" : "Perspective",
                        Locale.T, mode => SetGeometry(g => g with { Rectilinear = mode == "Rectilinear" }), 145)),
                    Slider("Vertical", s => s.Geometry.Vertical, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Vertical = v } }),
                    Slider("Horizontal", s => s.Geometry.Horizontal, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Horizontal = v } }),
                    Slider("Rotate", s => s.Geometry.Rotate, -45, 45, (s, v) => s with { Geometry = s.Geometry with { Rotate = v } }, .1, "0.0"),
                    Slider("Aspect", s => s.Geometry.Aspect, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Aspect = v } }),
                    Slider("Scale", s => s.Geometry.Scale, -100, 100, (s, v) => s with { Geometry = s.Geometry with { Scale = v } }),
                    Slider("Offset X", s => s.Geometry.OffsetX, -100, 100, (s, v) => s with { Geometry = s.Geometry with { OffsetX = v } }),
                    Slider("Offset Y", s => s.Geometry.OffsetY, -100, 100, (s, v) => s with { Geometry = s.Geometry with { OffsetY = v } }),
                    Ui.Check("Constrain Crop", geometry.ConstrainCrop, on => SetGeometry(g => g with { ConstrainCrop = on }))));
            }

            // Calibration.
            var c = initial.Calibration;
            var processes = Enumerable.Range(1, 6).ToArray();
            var processSummary = new TextBlock { Text = CameraRawCalibration.ProcessSummary(c.Process), Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap, MaxWidth = 310, FontSize = 11 };
            Group(CameraRawGroup.Calibration, "Calibration", Column(
                StyleRow("Process", Ui.Combo(processes, c.Process, p => $"Version {p}", p => { Update(current with { Calibration = current.Calibration with { Process = p } }); processSummary.Text = CameraRawCalibration.ProcessSummary(p); }, 130)),
                processSummary,
                Slider("Shadow Tint", s => s.Calibration.ShadowTint, -100, 100, (s, v) => s with { Calibration = s.Calibration with { ShadowTint = v } }, track: Controls.SliderTracks.Tint, tip: "Green to magenta in the shadows"),
                Heading("Red Primary"),
                Slider("Hue", s => s.Calibration.RedHue, -100, 100, (s, v) => s with { Calibration = s.Calibration with { RedHue = v } }, track: Controls.SliderTracks.Hue(0)),
                Slider("Saturation", s => s.Calibration.RedSaturation, -100, 100, (s, v) => s with { Calibration = s.Calibration with { RedSaturation = v } }, track: Controls.SliderTracks.Saturation(0)),
                Heading("Green Primary"),
                Slider("Hue", s => s.Calibration.GreenHue, -100, 100, (s, v) => s with { Calibration = s.Calibration with { GreenHue = v } }, track: Controls.SliderTracks.Hue(120)),
                Slider("Saturation", s => s.Calibration.GreenSaturation, -100, 100, (s, v) => s with { Calibration = s.Calibration with { GreenSaturation = v } }, track: Controls.SliderTracks.Saturation(120)),
                Heading("Blue Primary"),
                Slider("Hue", s => s.Calibration.BlueHue, -100, 100, (s, v) => s with { Calibration = s.Calibration with { BlueHue = v } }, track: Controls.SliderTracks.Hue(240)),
                Slider("Saturation", s => s.Calibration.BlueSaturation, -100, 100, (s, v) => s with { Calibration = s.Calibration with { BlueSaturation = v } }, track: Controls.SliderTracks.Saturation(240))));

        }
        BuildGroups();
        var controls = new ScrollViewer { Content = docked ? groups : Ui.Column(8, scope, scopeGraph, groups),
            Height = docked ? double.NaN : Math.Clamp(owner.Bounds.Height - (wide ? 170 : 365), 160, 560), Width = docked ? double.NaN : 340,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        bool accepted;
        if (showDocked != null)
        {
            Refresh();
            var dock = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(24, 8, 24, 4) };
            dock.SetValue(Palette.UpdatedControlsProperty, false);
            var scopes = Ui.Column(4, scopeGraph, readout);
            scopes.Margin = new Thickness(0, 0, 0, 4);
            dock.Children.Add(scopes);
            Grid.SetRow(controls, 1);
            dock.Children.Add(controls);
            Grid.SetRow(compare, 2);
            dock.Children.Add(compare);
            accepted = await showDocked(dock);
            if (canvas != null)
            {
                canvas.StartFilterPointer = null;
                canvas.MoveFilterPointer = null;
                canvas.HoverFilterPointer = null;
                canvas.EndFilterPointer = null;
                canvas.DrawFilterHandles = null;
                canvas.InvalidateVisual();
            }
        }
        else
        {
            var photo = new Border { Background = Palette.Divider, Child = preview, Padding = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            var viewer = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
            var footer = Ui.Row(12, compare, readout, Ui.Label(Locale.T("Layer preview"), Palette.Secondary));
            footer.Margin = new Thickness(0, 8, 0, 0);
            viewer.Children.Add(photo);
            Grid.SetRow(footer, 1);
            viewer.Children.Add(footer);
            var body = new Grid { ColumnDefinitions = new ColumnDefinitions(wide ? "*,16,Auto" : "*"),
                RowDefinitions = new RowDefinitions(wide ? "*" : "Auto,8,*"), Width = wide ? previewSide + 374 : 348 };
            body.Children.Add(viewer);
            if (wide) Grid.SetColumn(controls, 2); else Grid.SetRow(controls, 2);
            body.Children.Add(controls);
            var dialog = new DialogWindow("Camera Raw Filter", body);
            dialog.SetValue(Palette.UpdatedControlsProperty, false);
            dialog.Opened += (_, _) => Refresh();
            accepted = await dialog.Ask(owner);
        }
        timer.Stop();
        changing?.Invoke();
        await draft.DisposeAsync();
        preview.Source = null;
        renderedThumb?.Dispose();
        return accepted ? Rendered() : null;
    }
}
