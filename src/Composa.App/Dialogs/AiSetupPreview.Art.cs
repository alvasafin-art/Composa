#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupPreview
{
    private readonly Dictionary<string, Bitmap> illustrations = [];
    private Control Art(string mode, bool square = false)
    {
        if (!illustrations.TryGetValue(mode, out var source))
            illustrations[mode] = source = mode == "logo"
                ? new Bitmap(AssetLoader.Open(new Uri("avares://composa/Assets/icon.png")))
                : PaintLandscape(mode);
        var size = mode == "logo" ? 23 : square ? 110 : 78;
        return new Border
        {
            ClipToBounds = true, CornerRadius = new CornerRadius(mode == "logo" ? 5 : 9),
            Width = size, Height = square || mode == "logo" ? size : 51,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Child = new Image { Source = source, Stretch = Stretch.UniformToFill }
        };
    }

    // The first-run illustrations use the same vector paths as the reviewed design.
    private static Bitmap PaintLandscape(string mode)
    {
        using var bitmap = new SKBitmap(600, 360);
        using var canvas = new SKCanvas(bitmap);
        canvas.Scale(2);
        using var paint = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        void Color(string hex, float width = 0)
        {
            paint.Shader = null;
            paint.Color = SKColor.Parse(hex);
            paint.Style = width > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
            paint.StrokeWidth = width;
        }
        void Path(string data, string? hex = null, float width = 0)
        {
            if (hex != null) Color(hex, width);
            using var path = SKPath.ParseSvgPathData(data);
            canvas.DrawPath(path, paint);
        }
        void Balloon(float x, float y, float scale)
        {
            canvas.Save();
            canvas.Translate(x, y);
            canvas.Scale(scale);
            Path("M-8 -9L-4 6H4L8-9", "#532a29", 1.2f);
            Path("M-5 4H5L4 11H-4Z", "#67362d");
            using var stripe = SKShader.CreateLinearGradient(new(-33, -64), new(33, -35),
                [SKColor.Parse("#ffb43f"), SKColor.Parse("#fb5536"), SKColor.Parse("#a82947")], null, SKShaderTileMode.Clamp);
            paint.Shader = stripe;
            Path("M0 0C-4-16-33-32-33-58C-33-103 33-103 33-58C33-32 4-16 0 0Z");
            Path("M-3-2C-19-26-50-76-6-91C-33-71-14-21-3-2M3-2C18-26 49-76 6-91C31-71 14-21 3-2M0 0Q-22-84 0-92Q12-84 0 0", "#ffe0a3");
            Path("M-33-56C-27-30-11-18 0 0C13-23 36-35 33-62Q10-24-33-56", "#3070223f");
            Path("M-6 -7H6L4-1H-4Z", "#6b2739");
            canvas.Restore();
        }
        if (mode == "cut")
        {
            for (int y = 0; y < 180; y += 12)
                for (int x = 0; x < 300; x += 12)
                {
                    Color((x + y) % 24 == 0 ? "#f1f3f7" : "#cccfd5");
                    canvas.DrawRect(x, y, 12, 12, paint);
                }
            Balloon(150, 141, 1.28f);
            Color("#1761ae", 2);
            using var dash = SKPathEffect.CreateDash([5, 4], 0);
            paint.PathEffect = dash;
            canvas.DrawRect(99, 16, 102, 145, paint);
        }
        else
        {
            string[] sky = mode == "cli" ? ["#28365b","#7961a2","#ff9b7f"] : ["#4a83c8","#91cdd4","#ffeac4"];
            using var gradient = SKShader.CreateLinearGradient(new(0,0), new(0,135),
                sky.Select(SKColor.Parse).ToArray(), null, SKShaderTileMode.Clamp);
            paint.Shader = gradient;
            canvas.DrawRect(0, 0, 300, 180, paint);
            Color("#ffebaf");
            canvas.DrawCircle(198, 69, 32, paint);
            Path("M5 67Q25 60 47 60Q56 48 71 54Q84 32 106 53Q118 51 126 60L160 67ZM191 87Q205 80 227 78Q242 64 255 74Q276 49 301 69V87Z", "#ffedcc");
            Path("M0 65L52 90L72 85L113 110L132 100L160 109L205 92L227 95L266 66L302 92V180H0Z", "#867ba0");
            Path("M0 81L42 98L74 92L119 123L141 129L180 119L235 87L267 102L300 90V180H0Z", "#506b8c");
            Path("M74 92L119 123L140 129L107 126L99 117L90 116L94 112ZM235 87L219 104L209 105L180 119Z", "#f0b189");
            Path("M0 105L72 114L115 134L169 140L224 113L300 99V180H0Z", "#28566a");
            Path("M0 140H300V180H0Z", "#85b3c2");
            Path("M145 141H211L166 146L192 148L151 154L171 158L126 166L163 174H77L130 161L112 158L159 149L138 147L177 144Z", "#ffe0ab");
            Color("#173b4b");
            for (int i = 0; i < 100; i++)
            {
                float x = i * 3, y = 156 - 38 * Math.Abs(MathF.Sin((x - 155) / 105));
                float h = 5 + MathF.Pow(MathF.Sin(i * 13), 4) * 16;
                using var tree = new SKPath();
                tree.MoveTo(x, y);
                tree.LineTo(x + 3, y - h);
                tree.LineTo(x + 7, y);
                canvas.DrawPath(tree, paint);
                canvas.DrawRect(x, y, 7, 45, paint);
            }
            Balloon(135, 114, 1);
            Balloon(214, 112, .28f);
        }
        switch (mode)
        {
            case "comfy":
                Path("M90 49H106Q121 49 121 88T142 127H194", "#ffffff", 2.5f);
                foreach (var rect in new[] { SKRect.Create(81,35,30,26), SKRect.Create(171,113,44,29) })
                {
                    Color("#192536");
                    canvas.DrawRoundRect(rect, 7, 7, paint);
                    Color("#ffffff", 2.5f);
                    canvas.DrawRoundRect(rect, 7, 7, paint);
                }
                Path("M182 131L189 124L196 130L202 122", "#ffffff", 2.5f);
                Color("#ffffff");
                canvas.DrawCircle(96, 48, 4, paint);
                break;
            case "api":
                Path("M150 141C119 141 127 110 143 109C151 83 184 90 186 110C210 107 214 140 192 141Z", "#f6f8ff");
                Path("M166 133V110M155 121L166 110L177 121", "#4375af", 4);
                break;
            case "cli":
                Color("#191b27");
                canvas.DrawRoundRect(SKRect.Create(121,94,87,57), 9, 9, paint);
                Color("#b8b7e3", 2);
                canvas.DrawRoundRect(SKRect.Create(121,94,87,57), 9, 9, paint);
                Path("M135 111L147 122L135 133M155 134H175", "#ffebce", 4);
                break;
            case "Light":
                Path("M0 0H151V180H0Z", "#99171d2b");
                Path("M151 0V180", "#ffffff", 2);
                break;
            case "Fog":
                using (var fog = SKShader.CreateLinearGradient(new(0,20), new(0,180),
                    [SKColor.Parse("#40ffffff"), SKColor.Parse("#c0ffffff"), SKColor.Parse("#00ffffff")], null, SKShaderTileMode.Clamp))
                {
                    Color("#ffffff");
                    paint.Shader = fog;
                    canvas.DrawRect(0, 0, 300, 180, paint);
                }
                break;
            case "Geometry":
                Path("M0 130L300 110M0 170L300 150M0 140L50 70L140 180L220 78L300 176M0 80L76 180L170 80L250 180", "#ccffffff", 2);
                break;
            case "NMKD": case "Siax": case "UltraSharp": case "SeedVR2":
                Color("#ffffff", 5);
                canvas.DrawCircle(137,65,52,paint);
                Path("M175 102L216 143", "#ffffff", 9);
                break;
        }
        return Ui.ToAvaloniaBitmap(bitmap, 600);
    }
}
#endif
