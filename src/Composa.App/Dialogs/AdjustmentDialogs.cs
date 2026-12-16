using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>Editors for every adjustment and filter. Each reports changes live so the canvas can preview them.</summary>
public static partial class AdjustmentDialogs
{
    private static readonly string[] Channels = ["RGB", "Red", "Green", "Blue"];

    /// <summary>Shows the editor for an adjustment and coalesces live updates at a fixed cadence.</summary>
    internal sealed record AdjustmentSample(CanvasView Canvas, Func<SKPoint, (double Red, double Green, double Blue)?> Read);

    internal static async Task<Adjustment?> Edit(Window owner, Adjustment initial, Action<Adjustment> changed, Histogram? histogram,
        SKColor foreground, SKColor background, Func<string, Control, Control, Task<bool>>? showProperties = null, AdjustmentSample? sample = null)
    {
        var current = initial;
        var preview = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) => { timer.Stop(); changed(preview ? current : Identity(initial)); };
        void Update(Adjustment value) { current = value; if (!timer.IsEnabled) timer.Start(); }

        Action? reset = null;
        var body = initial switch
        {
            LevelsAdjustment levels => LevelsEditor(levels, histogram, Update, sample, out reset),
            CurvesAdjustment curves => CurvesEditor(curves, histogram, Update, out reset),
            HueSaturationAdjustment hue => HueEditor(owner, hue, Update, sample),
            // Reset puts a slider back to the value a new adjustment starts with, not to what the dialog opened with.
            ExposureAdjustment exposure => Sliders(
                ("Exposure", exposure.Exposure, -5, 5, 0.01, "0.00", v => Update(exposure = exposure with { Exposure = v }), new ExposureAdjustment().Exposure),
                ("Offset", exposure.Offset, -0.5, 0.5, 0.001, "0.000", v => Update(exposure = exposure with { Offset = v }), new ExposureAdjustment().Offset),
                ("Gamma", exposure.Gamma, 0.1, 5, 0.01, "0.00", v => Update(exposure = exposure with { Gamma = v }), new ExposureAdjustment().Gamma)),
            BrightnessContrastAdjustment bc => Sliders(
                ("Brightness", bc.Brightness, -100, 100, 1, "0", v => Update(bc = bc with { Brightness = v }), new BrightnessContrastAdjustment().Brightness),
                ("Contrast", bc.Contrast, -100, 100, 1, "0", v => Update(bc = bc with { Contrast = v }), new BrightnessContrastAdjustment().Contrast)),
            GrainAdjustment grain => Sliders(
                ("Amount", grain.Amount, 0, 100, 1, "0", v => Update(grain = grain with { Amount = v }), new GrainAdjustment().Amount),
                ("Size", grain.Size, 0.5, 20, 0.1, "0.0", v => Update(grain = grain with { Size = v }), new GrainAdjustment().Size),
                ("Roughness", grain.Roughness, 0, 100, 1, "0", v => Update(grain = grain with { Roughness = v }), new GrainAdjustment().Roughness)),
            GaussianBlurAdjustment blur => Sliders(
                ("Radius", blur.Radius, GaussianBlurAdjustment.MinRadius, GaussianBlurAdjustment.MaxRadius, 0.1, "0.0", v => Update(blur = blur with { Radius = v }), new GaussianBlurAdjustment().Radius)),
            MotionBlurAdjustment motion => Ui.Column(8,
                Ui.AngleField("Angle", motion.Angle, -180, 180, v => Update(motion = motion with { Angle = v }), double.NaN, Controls.AngleDialStyle.Line, new MotionBlurAdjustment().Angle),
                AdjustmentSlider("Distance", motion.Distance, MotionBlurAdjustment.MinDistance, 500, v => Update(motion = motion with { Distance = v }), reset: new MotionBlurAdjustment().Distance)),
            AddNoiseAdjustment noise => NoiseEditor(noise, Update),
            GradientMapAdjustment map => GradientMapEditor(owner, map, foreground, background, Update),
            BlackAndWhiteAdjustment bw => BlackAndWhiteEditor(bw, Update, out reset),
            ColorBalanceAdjustment balance => ColorBalanceEditor(balance, Update),
            ChannelMixerAdjustment mixer => ChannelMixerEditor(mixer, Update, out reset),
            ColorLookupAdjustment lookup => ColorLookupEditor(owner, lookup, Update),
            _ => Ui.Label(Locale.T("This adjustment has no settings."), Palette.Secondary)
        };
        try
        {
            var resetTip = initial.Kind == AdjustmentKind.ChannelMixer ? "Reset output" : "Reset";
            var resetIcon = reset == null ? null : PanelParameter.ResetButton("AdjustmentReset", resetTip, reset);
            if (showProperties != null)
            {
                var original = PanelParameter.OriginalComparison("AdjustmentOriginal");
                original.IsCheckedChanged += (_, _) =>
                {
                    preview = original.IsChecked != true;
                    timer.Stop();
                    timer.Start();
                };
                changed(current);
                return await showProperties(initial.DisplayName, body, resetIcon == null ? original : Ui.Row(3, resetIcon, original))
                    ? current : null;
            }
            var previewBox = Ui.Switch("Preview", true, v => { preview = v; timer.Stop(); timer.Start(); });
            body.MinWidth = FieldWidth;
            var content = Ui.Column(12, body, previewBox);
            if (resetIcon != null)
            {
                resetIcon.HorizontalAlignment = HorizontalAlignment.Right;
                content.Children.Insert(0, resetIcon);
            }
            var dialog = new DialogWindow(initial.DisplayName, content);
            dialog.Opened += (_, _) => changed(current);
            return await dialog.Ask(owner) ? current : null;
        }
        finally
        {
            timer.Stop();
            if (sample != null)
            {
                sample.Canvas.StartFilterPointer = null;
                sample.Canvas.MoveFilterPointer = null;
                sample.Canvas.EndFilterPointer = null;
                sample.Canvas.SetFilterPicker(false);
            }
        }
    }

    private static Adjustment Identity(Adjustment like) => Adjustment.Create(like.Kind) switch
    {
        GrainAdjustment grain => grain with { Amount = 0 },
        GaussianBlurAdjustment blur => blur with { Radius = 0 },
        MotionBlurAdjustment motion => motion with { Distance = 0 },
        AddNoiseAdjustment noise => noise with { Amount = 0 },
        GradientMapAdjustment => new BrightnessContrastAdjustment(),
        InvertAdjustment => new BrightnessContrastAdjustment(),
        BlackAndWhiteAdjustment => new BrightnessContrastAdjustment(),
        var other => other
    };

    private const double FieldWidth = 330;

    private static SliderField AdjustmentSlider(string label, double value, double min, double max, Action<double> changed,
        double step = 1, string format = "0", IReadOnlyList<Color>? track = null, double? reset = null)
    {
        return PanelParameter.Create(label, value, min, max, changed, step: step, format: format, track: track, reset: reset);
    }

    private static Control Sliders(params (string Label, double Value, double Min, double Max, double Step, string Format, Action<double> Changed, double Reset)[] rows)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var r in rows) panel.Children.Add(AdjustmentSlider(r.Label, r.Value, r.Min, r.Max, r.Changed, r.Step, r.Format, reset: r.Reset));
        return panel;
    }

    private static readonly string[] NoiseDistributions = ["Uniform", "Gaussian"];

    private static Control NoiseEditor(AddNoiseAdjustment noise, Action<Adjustment> update)
    {
        var amount = AdjustmentSlider("Amount", noise.Amount, AddNoiseAdjustment.MinAmount, 100, v => update(noise = noise with { Amount = v }), 0.1, "0.0", reset: new AddNoiseAdjustment().Amount);
        var distribution = Ui.Combo(NoiseDistributions, noise.Gaussian ? "Gaussian" : "Uniform", d => d, d => update(noise = noise with { Gaussian = d == "Gaussian" }), 120);
        var mono = Ui.Switch("Monochromatic", noise.Monochromatic, v => update(noise = noise with { Monochromatic = v }));
        return Ui.Column(10, amount, Ui.Row(10, Ui.Label(Locale.T("Distribution"), Palette.Secondary), distribution), mono);
    }

    private static Control CurvesEditor(CurvesAdjustment curves, Histogram? histogram, Action<Adjustment> update, out Action reset)
    {
        var editor = new CurveEditor { Height = 232, Curves = curves, Histogram = histogram };
        editor.Changed += value => update(curves = value);
        var picker = Ui.Combo(Channels, "RGB", Locale.T, c => editor.Channel = Array.IndexOf(Channels, c), double.NaN);
        reset = () => { editor.Curves = curves = new CurvesAdjustment(); update(curves); };
        var input = AdjustmentSlider("Input", 0, 0, 255, v => editor.MoveSelected(v, null));
        var output = AdjustmentSlider("Output", 0, 0, 255, v => editor.MoveSelected(null, v));
        void RefreshPoint()
        {
            input.IsEnabled = output.IsEnabled = editor.SelectedPoint != null;
            if (editor.SelectedPoint is { } point) { input.Value = point.X; output.Value = point.Y; }
        }
        editor.SelectionChanged += RefreshPoint; editor.Changed += _ => RefreshPoint(); RefreshPoint();
        return Ui.Column(8, PanelParameter.Labeled("Channel", picker), editor, input, output);
    }

    private static readonly string[] ColorFamilies = ["Reds", "Yellows", "Greens", "Cyans", "Blues", "Magentas"];

    /// <summary>Each slider says how bright that family of colors becomes, as Photoshop's do; the tint colors the gray.</summary>
    private static Control BlackAndWhiteEditor(BlackAndWhiteAdjustment bw, Action<Adjustment> update, out Action reset)
    {
        var defaults = new BlackAndWhiteAdjustment();
        var weights = new StackPanel { Spacing = 8 };
        for (var i = 0; i < ColorFamilies.Length; i++)
        {
            var index = i;
            // Each track runs dark to light in the family's own hue, 60 degrees apart from red round to magenta.
            weights.Children.Add(AdjustmentSlider(ColorFamilies[i], bw.Weights[i], BlackAndWhiteAdjustment.MinWeight, BlackAndWhiteAdjustment.MaxWeight,
                v => update(bw = bw.WithWeight(index, v)), 1, "0", Controls.SliderTracks.Luminance(i * 60), reset: defaults.Weights[i]));
        }
        var tintRows = new StackPanel { Spacing = 8, IsVisible = bw.Tint, Margin = new Thickness(0, 4, 0, 0) };
        Controls.SliderField tintSaturation = null!;
        tintRows.Children.Add(AdjustmentSlider("Hue", bw.TintHue, 0, 360, v =>
        {
            update(bw = bw with { TintHue = v });
            tintSaturation.Track = Controls.SliderTracks.Saturation(v);
        }, 1, "0", Controls.SliderTracks.Spectrum(180), reset: defaults.TintHue));
        tintSaturation = AdjustmentSlider("Saturation", bw.TintSaturation, 0, 100, v => update(bw = bw with { TintSaturation = v }), 1, "0",
            Controls.SliderTracks.Saturation(bw.TintHue), reset: defaults.TintSaturation);
        tintRows.Children.Add(tintSaturation);
        var tint = Ui.Switch("Tint", bw.Tint, v => { tintRows.IsVisible = v; update(bw = bw with { Tint = v }); });
        Locale.Tip(tint, "Color the result while keeping its tones, for a sepia or a cyanotype");
        reset = () =>
        {
            update(bw = new BlackAndWhiteAdjustment { Tint = bw.Tint, TintHue = bw.TintHue, TintSaturation = bw.TintSaturation });
            for (var i = 0; i < ColorFamilies.Length; i++) ((Controls.SliderField)weights.Children[i]).Value = bw.Weights[i];
        };
        return Ui.Column(10, weights, tint, tintRows);
    }

    private static readonly string[] BalanceRanges = ["Shadows", "Midtones", "Highlights"];
    private static readonly string[] BalancePairs = ["Cyan / Red", "Magenta / Green", "Yellow / Blue"];
    private static readonly IReadOnlyList<Color>[] BalanceTracks = [Controls.SliderTracks.CyanRed, Controls.SliderTracks.MagentaGreen, Controls.SliderTracks.YellowBlue];

    /// <summary>Three shifts each for the shadows, midtones and highlights, with Preserve Luminosity.</summary>
    private static Control ColorBalanceEditor(ColorBalanceAdjustment balance, Action<Adjustment> update)
    {
        var panel = new StackPanel { Spacing = 6 };
        for (var range = 0; range < 3; range++)
        {
            panel.Children.Add(Ui.Label(BalanceRanges[range], Palette.Secondary, weight: FontWeight.SemiBold));
            for (var channel = 0; channel < 3; channel++)
            {
                var (r, c) = (range, channel);
                panel.Children.Add(AdjustmentSlider(BalancePairs[channel], balance.Shift(range, channel), ColorBalanceAdjustment.MinShift, ColorBalanceAdjustment.MaxShift,
                    v => update(balance = balance.WithShift(r, c, v)), 1, "0", BalanceTracks[channel], reset: 0));
            }
        }
        var preserve = Ui.Switch("Preserve Luminosity", balance.PreserveLuminosity, v => update(balance = balance with { PreserveLuminosity = v }));
        Locale.Tip(preserve, "Put each pixel's brightness back afterwards, so only the color moves");
        preserve.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(preserve);
        return panel;
    }

    private static Control GradientMapEditor(Window owner, GradientMapAdjustment map, SKColor foreground, SKColor background, Action<Adjustment> update)
    {
        var bar = new Border { Height = 28, CornerRadius = new CornerRadius(4) };
        void Paint()
        {
            var dark = new SKColor(map.Reversed ? map.Highlights : map.Shadows).ToDisplay(Ui.WorkingProfile(owner), Ui.DisplayProfile(owner));
            var light = new SKColor(map.Reversed ? map.Shadows : map.Highlights).ToDisplay(Ui.WorkingProfile(owner), Ui.DisplayProfile(owner));
            bar.Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(dark, 0), new GradientStop(light, 1) }
            };
        }
        Button Swatch(string label, Func<uint> get, Action<uint> set)
        {
            var button = new Button { Content = label };
            button.Click += async (_, _) =>
            {
                var original = new SKColor(get());
                void Preview(SKColor color)
                {
                    if ((uint)color == get()) return;
                    set((uint)color);
                    Paint();
                    update(map);
                }
                Preview(await Prompts.Color((Window)TopLevel.GetTopLevel(button)!, label, original, Preview, anchor: button) ?? original);
            };
            return button;
        }
        var shadows = Swatch("Shadows…", () => map.Shadows, v => map = map with { Shadows = v });
        var highlights = Swatch("Highlights…", () => map.Highlights, v => map = map with { Highlights = v });
        var useColors = Ui.TextButton("Use Foreground/Background", () =>
        {
            map = map with { Shadows = (uint)foreground, Highlights = (uint)background };
            Paint();
            update(map);
        });
        var reversed = Ui.Switch("Reverse", map.Reversed, v => { map = map with { Reversed = v }; Paint(); update(map); });
        Paint();
        return Ui.Column(10, bar, Ui.Row(8, shadows, highlights), useColors, reversed);
    }

    /// <summary>The editor for a Filter menu command.</summary>
    public static async Task<FilterSettings?> EditFilter(Window owner, FilterSettings initial, Action<FilterSettings> changed,
        SKBitmap? original = null, Action? changing = null, Func<FilterSettings, FilterSettings>? draftSettings = null,
        bool allowNeutralNoise = false, Func<string, Control, Func<Task<bool>>, Task<bool>>? showProperties = null,
        Func<FilterSettings, Task<bool>>? prepare = null)
    {
        var current = initial;
        var useDraft = showProperties == null && original != null && initial.Kind is FilterKind.GaussianBlur or FilterKind.MotionBlur;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        timer.Tick += (_, _) => { timer.Stop(); changed(current); };
        var panel = new StackPanel { Spacing = 8, Width = showProperties == null ? PanelParameter.Width : double.NaN };
        FilterDraftPreview? draft = null;
        Avalonia.Media.Imaging.Bitmap? thumbnail = null;
        Image? sample = null;
        if (useDraft)
        {
            sample = new Image { Name = "FilterLayerPreview", Width = 300, Height = 185, Stretch = Stretch.Uniform };
            draft = new(original!, 340, Ui.DisplayProfile(owner), histogram: false, (bitmap, _) =>
            {
                sample.Source = bitmap;
                thumbnail?.Dispose();
                thumbnail = bitmap;
            });
            panel.Children.Add(Ui.Label(Locale.T("Layer preview"), Palette.Secondary));
            panel.Children.Add(sample);
        }
        void Update(FilterSettings value)
        {
            current = value;
            if (!useDraft) { changed(value); return; }
            changing?.Invoke();
            draft?.Request(draftSettings?.Invoke(value) ?? value);
            timer.Stop();
            timer.Start();
        }
        // A filter opens with its defaults, so Reset puts a slider back to the value it opened with.
        void Slider(string label, double value, double min, double max, Func<double, FilterSettings> apply, double step = 1,
            string format = "0", double? reset = null, string unit = "", bool logarithmic = false) =>
            panel.Children.Add(PanelParameter.Create(label, value, min, max, v => Update(apply(v)), step: step,
                format: format, unit: unit, reset: reset ?? value, logarithmic: logarithmic));
        switch (initial.Kind)
        {
            case FilterKind.GaussianBlur:
                Slider("Radius", initial.Radius, 0.1, 250, v => current with { Radius = v }, 0.1, "0.#", unit: " px", logarithmic: true);
                panel.Children.Add(Ui.Switch("Preserve Transparency", initial.PreserveTransparency, v => Update(current with { PreserveTransparency = v })));
                break;
            case FilterKind.MotionBlur:
                var angle = Math.IEEERemainder(initial.Angle, 180);
                if (showProperties != null) Slider("Angle", angle, -90, 90, v => current with { Angle = v }, unit: "°");
                else panel.Children.Add(Ui.AngleField("Angle", angle, -90, 90, v => Update(current with { Angle = v }), FieldWidth,
                    Controls.AngleDialStyle.Line, angle));
                Slider("Distance", initial.Radius, 1, 2000, v => current with { Radius = v }, unit: " px", logarithmic: true);
                break;
            case FilterKind.Sharpen:
                Slider("Amount", initial.Amount, 0, 300, v => current with { Amount = v }, unit: "%");
                Slider("Radius", initial.Radius, 0.1, 20, v => current with { Radius = v }, 0.1, "0.#", unit: " px", logarithmic: true);
                break;
            case FilterKind.HighPass:
                Slider("Radius", initial.Radius, .1, 250, v => current with { Radius = v }, .1, "0.0", reset: 2, unit: " px");
                var highPassHint = Ui.Label(Locale.T("Neutral gray carries no detail. Use Overlay or Soft Light for sharpening."), Palette.Secondary); highPassHint.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(highPassHint);
                break;
            case FilterKind.AddNoise:
                Slider("Amount", initial.Amount, allowNeutralNoise ? 0 : AddNoiseAdjustment.MinAmount, AddNoiseAdjustment.MaxAmount,
                    v => current with { Amount = v }, 0.1, "0.#", unit: "%", logarithmic: true);
                panel.Children.Add(PanelParameter.Choice("Distribution", "Uniform", "Gaussian", initial.Gaussian, gaussian => Update(current with { Gaussian = gaussian })));
                panel.Children.Add(Ui.Switch("Monochromatic", initial.Monochrome, v => Update(current with { Monochrome = v })));
                break;
            case FilterKind.ReduceNoise:
                Slider("Strength", initial.ReduceNoise.NoiseLuminance, 0, 100,
                    v => current with { ReduceNoise = current.ReduceNoise with { NoiseLuminance = v } }, unit: "%");
                Slider("Preserve Details", initial.ReduceNoise.NoiseLuminanceDetail, 0, 100,
                    v => current with { ReduceNoise = current.ReduceNoise with { NoiseLuminanceDetail = v } }, unit: "%");
                Slider("Color Noise", initial.ReduceNoise.NoiseColor, 0, 100,
                    v => current with { ReduceNoise = current.ReduceNoise with { NoiseColor = v } }, unit: "%");
                break;
            case FilterKind.ProgressiveBlur:
                Slider("From", initial.ProgressiveBlur.From, 0, 250, v => current with { ProgressiveBlur = current.ProgressiveBlur with { From = v } }, .1, "0.0", unit: " px");
                Slider("To", initial.ProgressiveBlur.To, 0, 250, v => current with { ProgressiveBlur = current.ProgressiveBlur with { To = v } }, .1, "0.0", unit: " px");
                panel.Children.Add(PanelParameter.Choice("Shape", "Linear", "Radial", initial.ProgressiveBlur.Radial,
                    v => Update(current with { ProgressiveBlur = current.ProgressiveBlur with { Radial = v } })));
                panel.Children.Add(Ui.Switch("Invert", initial.ProgressiveBlur.Invert, v => Update(current with { ProgressiveBlur = current.ProgressiveBlur with { Invert = v } })));
                break;
            case FilterKind.Dither:
            case FilterKind.Scanlines:
                AddScreenControls(owner, panel, initial, () => current, Update);
                break;
            case FilterKind.RgbSplit:
                AddRgbSplitControls(panel, initial.RgbSplit, () => current.RgbSplit, value => Update(current with { RgbSplit = value }));
                break;
            case FilterKind.LensEffects:
                AddLensControls(panel, () => current.Lens, value => Update(current with { Lens = value }));
                break;
            case FilterKind.Vignette:
                panel.Children.Add(PanelParameter.Labeled("Color", Controls.PaintLayout.InlineColor(owner, Ui.WorkingProfile(owner),
                    "VignetteColorHex", "Vignette Color", current.VignetteColor, v => Update(current with { VignetteColor = v }))));
                Slider("Amount", initial.VignetteAmount, 0, 100, v => current with { VignetteAmount = v }, unit: "%");
                Slider("Midpoint", initial.VignetteMidpoint, 0, 100, v => current with { VignetteMidpoint = v }, unit: "%");
                Slider("Roundness", initial.VignetteRoundness, -100, 100, v => current with { VignetteRoundness = v }, unit: "%");
                Slider("Feather", initial.VignetteFeather, 0, 100, v => current with { VignetteFeather = v }, unit: "%");
                Slider("Highlights", initial.VignetteHighlights, 0, 100, v => current with { VignetteHighlights = v }, unit: "%");
                panel.Children.Add(new TextBlock
                {
                    Text = Locale.T("Blends the color into the edges while keeping the center. On an empty layer it paints across the whole canvas."),
                    Foreground = Palette.Secondary, MaxWidth = 380, TextWrapping = TextWrapping.Wrap
                });
                break;
            case FilterKind.BloomGlow:
                Slider("Amount", initial.BloomAmount, 0, 100, v => current with { BloomAmount = v }, unit: "%");
                Slider("Radius", initial.BloomRadius, 1, 150, v => current with { BloomRadius = v }, unit: " px");
                break;
            case FilterKind.TonalContrast:
                Slider("Amount", initial.TonalAmount, 0, 100, v => current with { TonalAmount = v });
                Slider("Shadows", initial.TonalShadows, -100, 100, v => current with { TonalShadows = v });
                Slider("Midtones", initial.TonalMidtones, -100, 100, v => current with { TonalMidtones = v });
                Slider("Highlights", initial.TonalHighlights, -100, 100, v => current with { TonalHighlights = v });
                Slider("Radius", initial.TonalRadius, 1, 100, v => current with { TonalRadius = v }, unit: " px");
                break;
            case FilterKind.LensCorrection:
                Slider("Remove Distortion", initial.Distortion, -100, 100, v => current with { Distortion = v });
                panel.Children.Add(new TextBlock
                {
                    Text = Locale.T(initial.LegacyKernel == true
                        ? "Negative values correct barrel distortion. Positive values correct pincushion distortion."
                        : "Positive values correct barrel distortion. Negative values correct pincushion distortion."),
                    Foreground = Palette.Secondary, MaxWidth = 380, TextWrapping = TextWrapping.Wrap
                });
                break;
            case FilterKind.Painterly:
                panel.Children.Add(PanelParameter.Labeled("Style",
                    Ui.Combo(Enum.GetValues<PainterlyStyle>(), initial.Painterly.Style, PainterlySettings.DisplayName, v => Update(current with { Painterly = current.Painterly with { Style = v } }), double.NaN)));
                Slider("Brush Size", initial.Painterly.BrushSize, 0, 200, v => current with { Painterly = current.Painterly with { BrushSize = v } });
                Slider("Passes", initial.Painterly.Passes, 1, 4, v => current with { Painterly = current.Painterly with { Passes = (int)Math.Round(v) } });
                Slider("Detail", initial.Painterly.Detail, 0, 100, v => current with { Painterly = current.Painterly with { Detail = v } });
                panel.Children.Add(new TextBlock
                {
                    Text = Locale.T("Repaints the layer in brush strokes that follow the picture's edges, the largest brush first and each smaller one only where the picture still differs. A brush size of 0 fits the brush to the picture. Gaps between strokes stay transparent."),
                    Foreground = Palette.Secondary, MaxWidth = 380, TextWrapping = TextWrapping.Wrap
                });
                break;
            case FilterKind.RemoveBackground:
                Slider("Tolerance", initial.Amount, 1, 100, v => current with { Amount = v });
                panel.Children.Add(new TextBlock
                {
                    Text = Locale.T("Removes the plain backdrop connected to the image's edges. Raise the tolerance to take more."),
                    Foreground = Palette.Secondary, MaxWidth = 380, TextWrapping = TextWrapping.Wrap
                });
                break;
        }
        var title = FilterSettings.DisplayName(initial.Kind);
        FilterSettings? confirmed = null;
        bool accepted;
        if (showProperties != null)
        {
            changed(current);
            accepted = await showProperties(title, panel, () =>
            {
                confirmed = current;
                return prepare?.Invoke(confirmed) ?? Task.FromResult(true);
            });
        }
        else
        {
            var dialog = new DialogWindow(title, new ScrollViewer
            {
                Content = panel, MaxHeight = Math.Max(180, owner.Bounds.Height - 140),
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            });
            dialog.Opened += (_, _) => { if (useDraft) Update(current); else changed(current); };
            accepted = await dialog.Ask(owner);
        }
        timer.Stop();
        changing?.Invoke();
        if (draft != null) await draft.DisposeAsync();
        if (sample != null) sample.Source = null;
        thumbnail?.Dispose();
        return accepted ? confirmed ?? current : null;
    }
}

/// <summary>A filled histogram for one channel (0–2 RGB, 3 luminance).</summary>
public sealed class HistogramView : Control
{
    private int channel = 3;
    public Histogram? Histogram { get; set; }
    public bool OverlayChannels { get; init; }
    public int Channel { get => channel; set { channel = value; InvalidateVisual(); } }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(new SolidColorBrush(Color.Parse("#1C1C1C")), bounds);
        if (Histogram == null) return;
        Color ChannelColor(int index) => index switch { 0 => Color.Parse("#E05555"), 1 => Color.Parse("#55C26A"), 2 => Color.Parse("#5590E0"), _ => Color.Parse("#B8B8B8") };
        if (OverlayChannels)
        {
            int[][] channels = [Histogram.Channel(0), Histogram.Channel(1), Histogram.Channel(2)];
            double peak = Math.Max(1, channels.SelectMany(bins => bins).OrderDescending().ElementAt(3) * 1.1);
            for (var i = 0; i < channels.Length; i++)
                Draw(context, channels[i], bounds, ChannelColor(i), peak, 0.55);
        }
        else Draw(context, Histogram.Channel(channel), bounds, ChannelColor(channel));
    }

    internal static void Draw(DrawingContext context, int[] bins, Rect bounds, Color color, double? scale = null, double opacity = 0.75)
    {
        // The tallest few bins are clipped so one spike (a flat background) doesn't flatten everything else.
        double peak = scale ?? Math.Max(1, bins.OrderDescending().ElementAt(3) * 1.1);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(bounds.Left, bounds.Bottom), true);
            for (var i = 0; i < 256; i++)
                g.LineTo(new Point(bounds.Left + i / 255.0 * bounds.Width, bounds.Bottom - Math.Min(1, bins[i] / peak) * bounds.Height));
            g.LineTo(new Point(bounds.Right, bounds.Bottom));
            g.EndFigure(true);
        }
        context.DrawGeometry(new SolidColorBrush(color, opacity), null, geometry);
    }
}

/// <summary>An editable tone curve.</summary>
public sealed class CurveEditor : Control
{
    private CurvesAdjustment curves = new();
    private int channel;
    private int dragging = -1;
    private int selected = -1;
    private Point grabOffset;

    public event Action<CurvesAdjustment>? Changed;
    public event Action? SelectionChanged;
    public CurvePoint? SelectedPoint => selected >= 0 && selected < curves.Channels[channel].Length ? curves.Channels[channel][selected] : null;
    public Histogram? Histogram { get; set; }
    public CurvesAdjustment Curves { get => curves; set { curves = value; selected = dragging = -1; SelectionChanged?.Invoke(); InvalidateVisual(); } }
    public int Channel { get => channel; set { channel = value; selected = dragging = -1; SelectionChanged?.Invoke(); InvalidateVisual(); } }

    public CurveEditor() { ClipToBounds = true; Focusable = true; }

    private Rect Graph => new Rect(Bounds.Size).Deflate(8);
    private Point ToScreen(CurvePoint p) => new(Graph.Left + p.X / 255 * Graph.Width, Graph.Top + (1 - p.Y / 255) * Graph.Height);
    private CurvePoint ToCurve(Point p) => new(Math.Round(Math.Clamp((p.X - Graph.Left) / Graph.Width * 255, 0, 255)), Math.Round(Math.Clamp((1 - (p.Y - Graph.Top) / Graph.Height) * 255, 0, 255)));

    public override void Render(DrawingContext context)
    {
        var bounds = Graph;
        context.FillRectangle(new SolidColorBrush(Color.Parse("#1C1C1C")), new Rect(Bounds.Size));
        if (Histogram != null) HistogramView.Draw(context, Histogram.Channel(channel == 0 ? 3 : channel - 1), bounds, Color.Parse("#555555"));
        var grid = new Pen(new SolidColorBrush(Color.Parse("#3A3A3A")));
        for (var i = 1; i < 4; i++)
        {
            context.DrawLine(grid, new Point(bounds.Left + bounds.Width * i / 4, bounds.Top), new Point(bounds.Left + bounds.Width * i / 4, bounds.Bottom));
            context.DrawLine(grid, new Point(bounds.Left, bounds.Top + bounds.Height * i / 4), new Point(bounds.Right, bounds.Top + bounds.Height * i / 4));
        }
        context.DrawLine(grid, bounds.BottomLeft, bounds.TopRight);
        if (SelectedPoint is { } point)
        {
            var p = ToScreen(point); context.DrawLine(grid, new(bounds.Left, p.Y), new(bounds.Right, p.Y));
            context.DrawLine(grid, new(p.X, bounds.Top), new(p.X, bounds.Bottom));
        }
        var color = channel switch { 1 => Color.Parse("#FF6B6B"), 2 => Color.Parse("#6BDB7F"), 3 => Color.Parse("#6BA5FF"), _ => Colors.White };
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(ToScreen(new CurvePoint(0, curves.Value(0, channel))), false);
            for (var x = 1; x <= 255; x++) g.LineTo(ToScreen(new CurvePoint(x, curves.Value(x, channel))));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(new SolidColorBrush(color), 1.5), geometry);
        var points = curves.Channels[channel];
        for (var i = 0; i < points.Length; i++)
        {
            var p = ToScreen(points[i]);
            context.DrawEllipse(i == selected ? new SolidColorBrush(color) : Brushes.Black, new Pen(new SolidColorBrush(color), 1.5), p, 4, 4);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var position = e.GetPosition(this);
        var points = curves.Channels[channel].ToList();
        dragging = points.FindIndex(p => Math.Abs(ToScreen(p).X - position.X) < 9 && Math.Abs(ToScreen(p).Y - position.Y) < 9);
        grabOffset = dragging >= 0 ? position - ToScreen(points[dragging]) : default;
        selected = dragging;
        if (dragging > 0 && dragging < points.Count - 1 && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        { RemoveSelected(); dragging = -1; e.Handled = true; return; }
        if (dragging < 0 && points.Count < 16)
        {
            var added = ToCurve(position);
            // No room for another point between neighbours this close together.
            if (points.Any(p => Math.Abs(p.X - added.X) < 4)) { e.Pointer.Capture(this); return; }
            points.Add(added);
            points.Sort((a, b) => a.X.CompareTo(b.X));
            dragging = points.IndexOf(added);
            selected = dragging;
            Set(points);
        }
        e.Pointer.Capture(this);
        SelectionChanged?.Invoke(); e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (dragging < 0) return;
        var position = e.GetPosition(this);
        var points = curves.Channels[channel].ToList();
        if (dragging >= points.Count) { dragging = -1; return; }
        var interior = dragging > 0 && dragging < points.Count - 1;
        if (interior && (position.Y < -30 || position.Y > Bounds.Height + 30 || position.X < -30 || position.X > Bounds.Width + 30))
        {
            points.RemoveAt(dragging);
            dragging = -1;
            selected = -1; SelectionChanged?.Invoke();
            Set(points);
            return;
        }
        var moved = ToCurve(position - grabOffset);
        // Photoshop's black/white points move in both axes too. Keep neighbours ordered.
        double low = dragging == 0 ? 0 : points[dragging - 1].X + 1;
        double high = dragging == points.Count - 1 ? 255 : points[dragging + 1].X - 1;
        var x = low <= high ? Math.Clamp(moved.X, low, high) : points[dragging].X;
        points[dragging] = new CurvePoint(x, moved.Y);
        Set(points);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        dragging = -1;
        e.Pointer.Capture(null);
        InvalidateVisual();
    }

    private void Set(List<CurvePoint> points)
    {
        curves = curves.WithChannel(channel, points);
        InvalidateVisual();
        Changed?.Invoke(curves);
    }
    public void MoveSelected(double? input, double? output)
    {
        if (SelectedPoint is not { } point) return;
        var points = curves.Channels[channel].ToList();
        var low = selected == 0 ? 0 : points[selected - 1].X + 1;
        var high = selected == points.Count - 1 ? 255 : points[selected + 1].X - 1;
        points[selected] = new CurvePoint(Math.Clamp(Math.Round(input ?? point.X), low, high), Math.Clamp(Math.Round(output ?? point.Y), 0, 255));
        Set(points);
    }
    private void RemoveSelected()
    {
        if (selected <= 0 || selected >= curves.Channels[channel].Length - 1) return;
        var points = curves.Channels[channel].ToList(); points.RemoveAt(selected); selected = -1;
        Set(points); SelectionChanged?.Invoke();
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (SelectedPoint is not { } point) return;
        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
        switch (e.Key)
        {
            case Key.Left: MoveSelected(point.X - step, null); break;
            case Key.Right: MoveSelected(point.X + step, null); break;
            case Key.Up: MoveSelected(null, point.Y + step); break;
            case Key.Down: MoveSelected(null, point.Y - step); break;
            case Key.Delete or Key.Back: RemoveSelected(); break;
            default: return;
        }
        e.Handled = true;
    }
}
