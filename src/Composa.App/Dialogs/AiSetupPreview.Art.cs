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
        var size = mode == "logo" ? 23 : square ? 110 : 180;
        return new Border
        {
            ClipToBounds = true, CornerRadius = new CornerRadius(mode == "logo" ? 5 : square ? 20 : 9),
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
            api ? [SKColor.Parse("#54CAFF"), SKColor.Parse("#2156DE")] : [SKColor.Parse("#415370"), SKColor.Parse("#111626")],
            new float[] { 0, 1 }, SKShaderTileMode.Clamp);
        using var p = new SKPaint { IsAntialias = true, Shader = background, StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round, StrokeWidth = 3.5f };
        c.DrawRect(0, 0, 110, 110, p);
        p.Shader = null;
        p.Color = SKColors.White;
        void Draw(string data)
        {
            using var path = SKPath.ParseSvgPathData(data);
            c.DrawPath(path, p);
        }
        if (api)
        {
            Draw("M34 79 C14 79 11 51 30 46 C33 19 72 17 78 46 C99 48 98 79 77 79Z");
            p.Style = SKPaintStyle.Stroke;
            p.Color = SKColor.Parse("#316DE7");
            Draw("M45 51 L37 58 L45 65 M65 51 L73 58 L65 65 M58 47 L52 69");
        }
        else
        {
            p.Color = SKColor.Parse("#111927");
            c.DrawRoundRect(new SKRect(17,24,93,86),10,10,p);
            p.Style = SKPaintStyle.Stroke;
            p.Color = SKColor.Parse("#93AFCF");
            p.StrokeWidth = 2.2f;
            c.DrawRoundRect(new SKRect(17,24,93,86),10,10,p);
            p.StrokeWidth = 4.5f;
            p.Color = SKColor.Parse("#80F3D6");
            Draw("M34 45 L47 56 L34 67");
            p.Color = SKColors.White;
            Draw("M56 67 H73");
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
        const int size = 244;
        using var sticker = cat.Resize(new SKImageInfo(size, size),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        var ink = sticker.Pixels;
        var fabric = layer.Pixels;
        for (var y = 50; y < 320; y++)
        for (var x = 80; x < 332; x++)
        {
            var dx = x - layer.Width / 2;
            var u = (int)Math.Round(206 * Math.Asin(dx / 206d)) + size / 2;
            var v = y - 72 + (int)Math.Round(dx * dx / 920d);
            if (u < 0 || u >= size || v < 0 || v >= size) continue;
            var color = ink[v * size + u];
            if (color.Alpha == 0) continue;
            var index = y * layer.Width + x;
            var pixel = fabric[index];
            var light = .82 + .19 * pixel.Red / 255 - .085 * dx / 122;
            var opacity = .96 * color.Alpha / 255;
            byte Tint(byte source, byte paint) => Channel(source * (1 - opacity) + paint * light * opacity);
            fabric[index] = new SKColor(Tint(pixel.Red, color.Red), Tint(pixel.Green, color.Green),
                Tint(pixel.Blue, color.Blue), pixel.Alpha);
        }
        layer.Pixels = fabric;
    }
}
#endif
