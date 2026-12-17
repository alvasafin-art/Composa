using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class TextGradientUiTests
{
    [AvaloniaFact]
    public void Inspector_previews_gradients_on_selected_letters_and_preserves_local_undo()
    {
        var window = new MainWindow { Width = 1280, Height = 900 };
        var session = EditorSession.NewCanvas(540, 230, SKColors.White);
        void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
        try
        {
            window.Show();
            window.AddSession(session);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Sidebar, firstArrangement: true);
            window.SelectTool(Tool.Text);
            var edit = session.BeginText(new SKPoint(20, 80));
            window.Canvas.Focus();
            window.KeyTextInput("Studio");
            edit.MoveTo(1, false);
            edit.MoveTo(3, true);
            Pump();
            var initial = edit.Style;
            var swatch = window.GetVisualDescendants().OfType<ColorSwatch>().Single(c => c.Name == "TextColorSwatch");
            swatch.BringIntoView();
            Pump();
            var at = swatch.TranslatePoint(new Point(swatch.Bounds.Width / 2, swatch.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
            var picker = PropertiesTest.Color(window);
            var mode = picker.GetVisualDescendants().OfType<ComboBox>().Single(c => c.ItemCount == 4);
            mode.SelectedIndex = 1;
            Pump();
            Assert.True(picker.GetVisualDescendants().OfType<VectorStopsEditor>().Single().IsEffectivelyVisible);
            Assert.NotNull(edit.Style.GradientAt(1));
            Assert.Null(edit.Style.GradientAt(0));
            Assert.Null(edit.Style.GradientAt(3));
            mode.SelectedIndex = 2;
            Pump();
            Assert.True(edit.Style.GradientAt(1)!.Radial);
            mode.SelectedIndex = 3;
            Pump();
            Assert.True(edit.Style.GradientAt(1)!.Angular);
            Assert.True(Screenshots.Save(window, "selected-text-gradient"));
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.Same(edit, session.TextEdit);
            Assert.Equal("tu", edit.SelectedText);
            Assert.True(edit.Style.GradientAt(2)!.Angular);
            Assert.True(edit.Undo());
            Assert.Equal(initial, edit.Style);
        }
        finally
        {
            session.FinishText();
            session.MarkSaved("text-gradient.cmps");
            window.Close();
        }
    }
}
