using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;
using Xunit;
using static Composa.App.Tests.StudioAcceptanceMatrixTests;

namespace Composa.App.Tests;

public class ShapeOperationUiTests
{
    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.DarkNeutral, 1280)]
    [InlineData("en", EditorTheme.LightNeutral, 560)]
    [InlineData("ru", EditorTheme.Classic, 900)]
    public void Primitive_stroke_alignment_and_mask_actions_work_in_properties(string language, EditorTheme theme, int width)
    {
        var app = (App)Application.Current!;
        var previous = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var window = new MainWindow { Width = width, Height = 800 };
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            var editor = EditorSession.NewCanvas(250, 200, SKColors.White);
            window.AddSession(editor);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Move);
            var style = new ShapeStyle(ShapeKind.Rectangle, (uint)SKColors.Red, 0) { Stroke = (uint)SKColors.Black };
            var rect = editor.AddShape(style, new SKRect(10, 10, 200, 180))!;
            void Press(string name)
            {
                Pump(window);
                var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == name && b.IsEffectivelyVisible);
                button.BringIntoView();
                Pump(window);
                var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseMove(at);
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Pump(window);
            }
            Press("ShapeStrokePosition");
            Screenshots.Save(window, $"shape-stroke-options-{language}-{theme}");
            Press("ShapeStrokeOutside");
            Screenshots.Save(window, $"shape-stroke-{language}-{theme}");
            Assert.Equal(StrokePosition.Outside, rect.Shape!.StrokeOptions!.Position);
            var circle = editor.AddShape(style with { Kind = ShapeKind.Ellipse }, new SKRect(50, 50, 110, 110))!;
            editor.SelectLayer(rect.Id, extend: true);
            Pump(window);
            Assert.DoesNotContain(window.GetVisualDescendants(), v => v is Control { Name: "PathAsMask" });
            Screenshots.Save(window, $"shape-compact-{language}-{theme}");
            Press("PathOperations");
            Press("PathAsMask");
            Screenshots.Save(window, $"shape-combine-{language}-{theme}");
            Press("PathDifference");
            Assert.False(circle.Visible);
            Screenshots.Save(window, $"shape-mask-{language}-{theme}");
            Assert.NotNull(rect.VectorMask);
            Press("ToggleVectorMask");
            Assert.False(rect.VectorMaskEnabled);
            Press("ToggleVectorMask");
            Press("EditVectorMask");
            Assert.Equal(Tool.Pen, editor.Tool);
            Assert.True(window.Canvas.EditVectorMask);
        }
        finally
        {
            Close(window);
            Locale.Language = previous.Language;
            app.ApplyTheme(previous.CurrentTheme);
        }
    }
}
