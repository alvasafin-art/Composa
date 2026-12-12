#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupPreview
{
    private const int SceneWidth = 900, SceneHeight = 600;
    private readonly Dictionary<string, Bitmap> illustrations = [];
    private static Stream Asset(string name) => AssetLoader.Open(new Uri("avares://composa/Assets/" + name));

    private Bitmap Illustration(string mode)
    {
        if (illustrations.TryGetValue(mode, out var cached)) return cached;
        if (mode is "logo" or "none")
        {
            using var stream = Asset("icon.png");
            return illustrations[mode] = new Bitmap(stream);
        }
        using var sample = mode is "api" or "cli" or "comfy" ? ConnectionIcon(mode) : Landscape(mode);
        return illustrations[mode] = Ui.ToAvaloniaBitmap(sample, SceneWidth);
    }

    private Control Art(string mode, bool square = false)
    {
        var size = mode == "logo" ? 23 : square ? 88 : 180;
        return new Border
        {
            ClipToBounds = true, CornerRadius = new CornerRadius(mode == "logo" ? 5 : square ? 16 : 9),
            Width = size, Height = square || mode == "logo" ? size : 120,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Image { Source = Illustration(mode), Stretch = Stretch.Uniform }
        };
    }

    // Both panes use a single camera and subject. The divider only crops the left pane.
    private Control Example(string mode, string title, int width)
    {
        var before = Illustration(mode == "Siax" ? "pixels" : "region");
        var after = Illustration(mode == "Siax" ? "region" : mode);
        Control Compare(int w, Slider? slider)
        {
            var h = w * 2 / 3;
            Image Photo(Bitmap bitmap)
            {
                var image = new Image { Source = bitmap, Width = w, Height = h, Stretch = Stretch.Fill };
                RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
                return image;
            }
            var mask = new RectangleGeometry();
            var original = Photo(before);
            original.Clip = mask;
            var line = new Border { Width = 1, Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left };
            var stack = new Grid { Width = w, Height = h, Children = { Photo(after), original, line } };
            void Position(double value)
            {
                var x = Math.Round(w * value / 100);
                mask.Rect = new Rect(0, 0, x, h);
                line.IsVisible = x > 0 && x < w;
                line.Margin = new Thickness(x, 0, 0, 0);
            }
            Position(slider?.Value ?? (mode is "Siax" or "cut" ? 50 : 0));
            if (slider != null) slider.ValueChanged += (_, _) => Position(slider.Value);
            return new Border { Child = stack, ClipToBounds = true, CornerRadius = new CornerRadius(9) };
        }

        var button = new Button { Name = "Example_" + mode, Content = Compare(width, null),
            Background = Brushes.Transparent, BorderThickness = default, Padding = default, CornerRadius = new CornerRadius(9),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var hint = T("Сравнить до и после", "Compare before and after");
        ToolTip.SetTip(button, hint);
        Avalonia.Automation.AutomationProperties.SetName(button, title + " · " + hint);
        var slider = new Slider { Name = "Divider_" + mode, Minimum = 0, Maximum = 100,
            Value = mode is "Siax" or "cut" ? 50 : 0 };
        Avalonia.Automation.AutomationProperties.SetName(slider, hint);
        // Keep the thumb directly below the comparison line.
        slider.Margin = new Thickness(-10, 0);
        ToolTip.SetTip(slider, hint);
        var frame = Ui.Column(10, StudioSettingsLayout.Heading(title, 16), Compare(396, slider), slider);
        frame.Margin = new Thickness(6);
        button.Flyout = new Flyout { Content = frame, Placement = Avalonia.Controls.PlacementMode.Right };
        return button;
    }

    // NVIDIA artwork from ComfyUI_frontend/public/assets/images/nvidia-logo.svg.
    // AMD and Intel marks from Simple Icons 13.21.0. Use the complete SVG viewBox
    // and parse the relative paths with Skia to preserve curves across subpaths.
    private Image VendorLogo(string vendor)
    {
        var key = "vendor-" + vendor;
        var width = vendor == "NVIDIA" ? 79 : 46;
        if (!illustrations.TryGetValue(key, out var bitmap))
        {
            using var stream = Asset("AiSetup/" + vendor.ToLowerInvariant() + ".svg");
            var root = System.Xml.Linq.XElement.Load(stream);
            var box = root.Attribute("viewBox")!.Value.Split(' ').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            using var logo = new SKBitmap(width * 4, 32 * 4);
            using var canvas = new SKCanvas(logo);
            canvas.Clear(SKColors.Transparent);
            var scale = (float)logo.Width / box[2];
            canvas.Translate(0, (logo.Height - box[3] * scale) / 2);
            canvas.Scale(scale);
            var fg = Palette.Foreground.Color;
            using var brush = new SKPaint { IsAntialias = true };
            foreach (var svg in root.Elements().Where(e => e.Name.LocalName == "path"))
            {
                using var path = SKPath.ParseSvgPathData(svg.Attribute("d")!.Value);
                brush.Color = svg.Attribute("fill")?.Value == "#76B900" ? SKColor.Parse("#76B900") : new SKColor(fg.R, fg.G, fg.B);
                canvas.DrawPath(path, brush);
            }
            illustrations[key] = bitmap = Ui.ToAvaloniaBitmap(logo, logo.Width);
        }
        var image = new Image { Source = bitmap, Width = width, Height = 32, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        return image;
    }

    private static SKBitmap ConnectionIcon(string mode)
    {
        var output = new SKBitmap(330, 330);
        using var c = new SKCanvas(output);
        c.Scale(3);
        if (mode == "comfy")
        {
            // Original Comfy logomark, kept at its native proportions and in its official colours.
            using var stream = Asset("AiSetup/comfy.svg");
            var path = System.Xml.Linq.XElement.Load(stream).Elements().Single();
            using var mark = SKPath.ParseSvgPathData(path.Attribute("d")!.Value);
            using var ink = new SKPaint { Color = SKColor.Parse(path.Attribute("fill")!.Value), IsAntialias = true };
            c.Clear(SKColor.Parse("#211927"));
            c.Translate(26.875f, 25);
            c.Scale(1.25f);
            c.DrawPath(mark, ink);
            return output;
        }
        bool api = mode == "api";
        using var background = SKShader.CreateLinearGradient(new(8,0), new(105,110),
            [SKColor.Parse("#292E39"), SKColor.Parse("#15171E")],
            new float[] { 0, 1 }, SKShaderTileMode.Clamp);
        using var p = new SKPaint { IsAntialias = true, Shader = background, StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round, StrokeWidth = 3.5f };
        c.DrawRect(0, 0, 110, 110, p);
        using var fill = SKShader.CreateLinearGradient(new(28,27), new(78,87),
            api ? [SKColor.Parse("#72E2FF"), SKColor.Parse("#4389FF")] : [SKColor.Parse("#A5FFDA"), SKColor.Parse("#40C9BB")],
            new float[] { 0, 1 }, SKShaderTileMode.Clamp);
        p.Shader = fill;
        void Draw(string data)
        {
            using var path = SKPath.ParseSvgPathData(data);
            c.DrawPath(path, p);
        }
        if (api)
        {
            Draw("M34 79 C14 79 11 51 30 46 C33 19 72 17 78 46 C99 48 98 79 77 79Z");
            p.Style = SKPaintStyle.Stroke;
            p.Shader = null;
            p.Color = SKColor.Parse("#192131");
            Draw("M45 51 L37 58 L45 65 M65 51 L73 58 L65 65 M58 47 L52 69");
        }
        else
        {
            c.DrawRoundRect(new SKRect(17,24,93,86),13,13,p);
            p.Shader = null;
            p.Style = SKPaintStyle.Stroke;
            p.Color = SKColor.Parse("#18202C");
            p.StrokeWidth = 5.5f;
            Draw("M34 43 L48 55 L34 67 M56 67 H75");
        }
        return output;
    }

    private static SKBitmap Landscape(string mode)
    {
        var bitmap = new SKBitmap(SceneWidth, SceneHeight);
        using var c = new SKCanvas(bitmap);
        var bounds = SKRect.Create(SceneWidth, SceneHeight);
        var sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);
        if (mode == "cut")
        {
            using var square = new SKPaint { Color = SKColor.Parse("#BCC2CA") };
            c.Clear(SKColor.Parse("#F0F2F4"));
            for (int y = 0; y < SceneHeight; y += 36)
                for (int x = y % 72 == 0 ? 0 : 36; x < SceneWidth; x += 72)
                    c.DrawRect(x, y, 36, 36, square);
        }
        else
        {
            using var valley = Asset("AiSetup/valley.webp");
            using var plate = SKImage.FromEncodedData(valley);
            if (mode == "Fog")
            {
                using var blur = SKImageFilter.CreateBlur(11, 11, SKShaderTileMode.Clamp);
                using var fog = new SKPaint { ImageFilter = blur };
                c.DrawImage(plate, bounds, sampling, fog);
                using var mist = SKShader.CreateLinearGradient(new(0, 40), new(0, 600),
                    [SKColor.Parse("#16EAF9FF"), SKColor.Parse("#DFE8F9FF"), SKColor.Parse("#57D0EBF3")],
                    [0f, .62f, 1f], SKShaderTileMode.Clamp);
                using var veil = new SKPaint { Shader = mist };
                c.DrawRect(bounds, veil);
            }
            else c.DrawImage(plate, bounds, sampling);
            if (mode == "Light") Dusk(bitmap);
        }
        using var balloon = Asset("AiSetup/balloon.webp");
        using var photo = SKImage.FromEncodedData(balloon);
        using var layer = new SKBitmap(412, 554);
        using (var subject = new SKCanvas(layer))
        {
            subject.Clear(SKColors.Transparent);
            subject.DrawImage(photo, SKRect.Create(layer.Width, layer.Height), sampling);
        }
        if (mode == "Geometry") PrintOnFabric(layer);
        if (mode == "Light") Illuminate(layer);
        c.DrawBitmap(layer, 244, 23);
        if (mode == "pixels")
        {
            using var small = bitmap.Resize(new SKImageInfo(30,20), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            using var blocks = SKImage.FromBitmap(small);
            c.DrawImage(blocks, bounds, new SKSamplingOptions(SKFilterMode.Nearest));
        }
        return bitmap;
    }

    private static byte Channel(double value) => (byte)Math.Clamp(value, 0, 255);
    private static void Dusk(SKBitmap scene)
    {
        var colors = scene.Pixels;
        for (var i = 0; i < colors.Length; i++)
        {
            var pixel = colors[i];
            var light = (.22 * pixel.Red + .7 * pixel.Green + .08 * pixel.Blue) / 255;
            var horizon = Math.Exp(-Math.Pow((i / scene.Width - 324) / 146d, 2));
            colors[i] = new SKColor(Channel(5 + light * (15 + 50 * horizon)),
                Channel(6 + light * (28 + 39 * horizon)), Channel(22 + light * (78 + 40 * horizon)));
        }
        scene.Pixels = colors;
    }

    private static void Illuminate(SKBitmap subject)
    {
        var pixels = subject.Pixels;
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            if (p.Alpha == 0) continue;
            var x = (i % subject.Width - 206) / 206d;
            var y = i / subject.Width;
            var fiber = (.62 * p.Red + .28 * p.Green + .1 * p.Blue) / 255;
            var cool = Math.Pow(Math.Clamp(.27 - x, 0, 1), 1.35) * fiber;
            var pink = Math.Pow(Math.Clamp(.30 + x, 0, 1), 1.25) * fiber;
            var flame = Math.Exp(-x * x * 9 - Math.Pow((y - 382) / 97d, 2)) * fiber;
            pixels[i] = new SKColor(Channel(p.Red * .29 + 320 * pink + 410 * flame),
                Channel(p.Green * .16 + 264 * cool + 52 * pink + 205 * flame),
                Channel(p.Blue * .25 + 362 * cool + 183 * pink + 51 * flame), p.Alpha);
        }
        subject.Pixels = pixels;
    }

    // Follow the envelope's curve and retain the fabric lighting under the print.
    private static void PrintOnFabric(SKBitmap layer)
    {
        using var stream = Asset("AiSetup/kitten.webp");
        using var cat = SKBitmap.Decode(stream);
        const int size = 270;
        using var sticker = cat.Resize(new SKImageInfo(size, size),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        var ink = sticker.Pixels;
        var fabric = layer.Pixels;
        // Map fabric longitude and latitude back into the flat artwork. The lower
        // panels taper more steeply towards the basket than the crown does.
        for (var y = 38; y < 352; y++)
        {
            var latitude = Math.Asin((y - 183) / 212d);
            var radius = 196 * Math.Cos(latitude * (y > 183 ? .92 : 1));
            for (var x = 26; x < 386; x++)
            {
                var dx = x - 206;
                if (Math.Abs(dx) >= radius) continue;
                var longitude = Math.Asin(dx / radius);
                var u = (int)Math.Round(196 * (longitude - .17)) + size / 2;
                var v = (int)Math.Round(210 * latitude - 14 + 40 * (1 - Math.Cos(longitude))) + size / 2;
                if (u < 0 || u >= size || v < 0 || v >= size) continue;
                var color = ink[v * size + u];
                if (color.Alpha == 0) continue;
                var index = y * layer.Width + x;
                var pixel = fabric[index];
                // Retain the warm backlight, alternating panels, stitching and shadow of the far edge.
                var luminance = (.65 * pixel.Red + .27 * pixel.Green + .08 * pixel.Blue) / 255;
                var light = (.56 + .55 * luminance) * (.70 + .40 * Math.Cos(longitude + .78) - .10 * latitude);
                var opacity = .91 * color.Alpha / 255;
                byte Tint(byte source, byte paint) => Channel(source * (1 - opacity) + paint * light * opacity);
                fabric[index] = new SKColor(Tint(pixel.Red, color.Red), Tint(pixel.Green, color.Green),
                    Tint(pixel.Blue, color.Blue), pixel.Alpha);
            }
        }
        layer.Pixels = fabric;
    }
}
#endif
