using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

/// <summary>Common setup and capture path for the baseline and Studio release.</summary>
public class StudioAcceptanceMatrixTests
{
    public static bool Enabled => Path.IsPathFullyQualified(OutputDirectory ?? "");
    internal static string? OutputDirectory => Environment.GetEnvironmentVariable("COMPOSA_STUDIO_ACCEPTANCE");

    // All surfaces at 100%, including the minimum layout. The two DPI runs at the smallest and
    // largest physical sizes and the full theme/language matrix at 1280×720 cover the extremities.
    public static IEnumerable<TheoryDataRow<int, int, EditorTheme, string, int>> Surfaces()
    {
        foreach (var theme in Enum.GetValues<EditorTheme>())
            foreach (var language in new[] { "en", "ru" })
                yield return new(1280, 720, theme, language, 100);
        yield return new(1366, 768, EditorTheme.Classic, "en", 100);
        yield return new(1440, 900, EditorTheme.LightNeutral, "ru", 100);
        yield return new(1920, 1080, EditorTheme.DarkNeutral, "ru", 100);
        yield return new(1920, 1200, EditorTheme.LightNeutral, "en", 100);
        yield return new(2560, 1440, EditorTheme.Classic, "ru", 100);
        yield return new(3440, 1440, EditorTheme.DarkNeutral, "en", 100);
        yield return new(1280, 720, EditorTheme.LightNeutral, "ru", 125);
        yield return new(1280, 720, EditorTheme.DarkNeutral, "en", 150);
        yield return new(3440, 1440, EditorTheme.Classic, "ru", 125);
        yield return new(3440, 1440, EditorTheme.LightNeutral, "en", 150);
        yield return new(560, 460, EditorTheme.Classic, "ru", 100);
    }

    [AvaloniaTheory(Skip = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.", SkipUnless = nameof(Enabled))]
    [MemberData(nameof(Surfaces))]
    public void Workspace_at_physical_resolution(int width, int height, EditorTheme theme, string language, int dpi)
    {
        VerifyProfile();
        var app = (App)Application.Current!;
        var oldTheme = app.CurrentTheme;
        var oldLanguage = Locale.Language;
        Locale.Language = language;
        var window = new MainWindow();
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            var scale = dpi / 100.0;
            window.SetRenderScaling(scale);
            window.Width = width / scale;
            window.Height = height / scale;
            Assert.Equal(scale, window.RenderScaling, 2);

            var (poster, title, geometry) = MakePoster();
            window.AddSession(poster);
            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            Pump(window);
            window.Canvas.Fit();
            var dir = Folder("matrix", $"{width}x{height}-{dpi}-{theme}-{language}");
            window.SelectTool(Tool.Move);
            Capture(window, dir, "01-move");
            poster.SelectLayer(title.Id);
            window.SelectTool(Tool.Text);
            Capture(window, dir, "02-type");
            poster.SelectLayer(geometry.Id);
            window.SelectTool(Tool.Shape);
            Capture(window, dir, "03-vector");
            Assert.Equal(geometry.Id, poster.ActiveLayer?.Id);
        }
        finally
        {
            Close(window);
            Locale.Language = oldLanguage;
            app.ApplyTheme(oldTheme);
        }
    }

    internal static (EditorSession Session, Layer Title, Layer Geometry) MakePoster()
    {
        const uint ink = 0xFF172B36, orange = 0xFFEE552D, blue = 0xFF247471, paper = 0xFFF7F0DF;
        var poster = EditorSession.NewCanvas(860, 580, (SKColor)paper);
        Layer Label(float x, float y, string text, double size, bool bold = false) =>
            poster.AddText(new(x, y), new TextStyle { Text = text, Size = size, Color = ink, FontFamily = "Arial", Bold = bold });
        Label(50, 37, "01 / 04                              OPEN STUDIO", 17, true);
        var title = Label(48, 149, "FORMA", 93, true);
        Label(52, 262, "дизайн  /  музыка  /  кино", 22);
        Label(52, 500, "16 — 18   МАЯ", 24, true);
        poster.AddShape(new ShapeStyle(ShapeKind.Ellipse, orange, 0), new SKRect(475, 50, 810, 385));
        var geometry = poster.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, blue, 0)
        {
            Corners = new CornerRadii(95, 24, 118, 48)
        }, new SKRect(475, 259, 810, 530))!;
        poster.AddShape(new ShapeStyle(ShapeKind.Ellipse, paper, 0), new SKRect(555, 305, 730, 480));
        poster.SelectLayer(geometry.Id);
        return (poster, title, geometry);
    }

    internal static void VerifyProfile()
    {
        var profile = Environment.GetEnvironmentVariable("COMPOSA_PROFILE_DIR");
        Assert.True(Path.IsPathFullyQualified(profile ?? ""), "Set COMPOSA_PROFILE_DIR to an absolute test profile path.");
        Assert.Equal(Path.Combine(profile!, "config"), AppPaths.Config);
        Assert.False(Settings.Persist);
    }

    internal static string Folder(params string[] components)
    {
        var path = Path.Combine([OutputDirectory!, .. components]);
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    internal static void Capture(Window window, string folder, string name)
    {
        Pump(window);
        var start = Stopwatch.GetTimestamp();
        var path = Path.Combine(folder, name);
        Assert.True(Screenshots.Save(window, path), $"No rendered frame for {path}.");
        var captureMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var png = path + ".png";
        using var codec = SKCodec.Create(png);
        Assert.NotNull(codec);
        Assert.True(new FileInfo(png).Length > 0);
        var inv = CultureInfo.InvariantCulture;
        var values = new List<string>
        {
            FormattableString.Invariant($"windowDips={window.Bounds} dpi={window.RenderScaling} png={codec.Info.Width}x{codec.Info.Height}"),
            $"readyAndCaptureMs={captureMs.ToString("F1", inv)}"
        };
        if (window is MainWindow editor)
        {
            var dock = editor.GetVisualDescendants().OfType<SideDock>().Single();
            var origin = editor.Canvas.TranslatePoint(default, editor);
            values.Add(FormattableString.Invariant($"canvas={origin} {editor.Canvas.Bounds.Size} zoom={editor.Canvas.Zoom:P1}"));
            values.Add($"tool={editor.Session?.Tool} layer={editor.Session?.ActiveLayer?.Name} context={dock.Section("Properties").ContextTitle}");
            foreach (var section in dock.Ordered(true).Concat(dock.Ordered(false)).Where(section => section.State.Visible))
            {
                var panelOrigin = section.Content.TranslatePoint(default, editor);
                values.Add($"panel={section.Title} side={(section.State.Left ? "left" : "right")} column={section.State.Column} present={dock.Presents(section)} collapsed={section.State.Collapsed} origin={panelOrigin} size={section.Content.Bounds.Size}");
            }
        }
        File.WriteAllLines(path + ".txt", values);
    }

    internal static void Close(MainWindow window)
    {
        foreach (var session in window.Sessions)
        {
            session.FinishText();
            session.MarkSaved(session.FilePath ?? "studio-acceptance.cmps", session.History.CurrentId);
        }
        window.Close();
        Pump(window);
    }
}
