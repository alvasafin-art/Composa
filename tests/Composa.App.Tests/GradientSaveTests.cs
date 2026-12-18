using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class GradientSaveTests
{
    [AvaloniaTheory]
    [InlineData("mask", false)]
    [InlineData("alpha", false)]
    [InlineData("red", false)]
    [InlineData("red", true)]
    public async Task Saving_an_adjustable_gradient_commits_the_visible_pixels_once(string target, bool attemptClose)
    {
        var window = new MainWindow { Width = 1150, Height = 760 };
        var path = Path.Combine(Path.GetTempPath(), $"gradient-{Guid.NewGuid():N}.cmps");
        var session = EditorSession.NewCanvas(160, 100, SKColors.Red);
        window.Show();
        window.AddSession(session);
        try
        {
            if (target == "mask") session.AddMask(session.ActiveLayer!);
            else if (target == "alpha") session.AddAlphaChannel("A", revealAll: true);
            else session.EditRgbChannels(RgbChannels.Red);
            session.Foreground = SKColors.Black;
            session.Background = SKColors.White;
            session.FilePath = path;
            window.SelectTool(Tool.Gradient);
            Dispatcher.UIThread.RunJobs();
            Point At(float x) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, 40)), window)!.Value;
            SKColor Sample(Document doc) => (target switch
            {
                "mask" => doc.Layers[0].Mask!,
                "alpha" => doc.AlphaChannels["A"],
                _ => doc.Layers[0].Pixels!
            }).GetPixel(11, 40);
            var before = Sample(session.Document);
            var initialId = session.History.CurrentId;
            window.MouseDown(At(10), MouseButton.Left);
            window.MouseMove(At(145), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(145), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(session.IsInteracting);
            var visible = Sample(session.Document);
            Assert.NotEqual(before, visible);
            if (attemptClose)
            {
                session.MarkSaved(path, initialId);
                window.Close();
                var confirmation = Assert.Single(window.OwnedWindows);
                Assert.True(session.IsModified);
                Assert.Equal(visible, Sample(session.Document));
                confirmation.Close(false);
                Dispatcher.UIThread.RunJobs();
            }
            window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            for (int i = 0; i < 500 && window.IsSaving(session); i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.False(window.IsSaving(session));
            Assert.False(session.IsInteracting);
            Assert.Equal(visible, Sample(ProjectFile.Load(path)));
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Equal(visible, Sample(session.Document));
            Assert.False(session.IsModified);
            session.Undo();
            Assert.Equal(initialId, session.History.CurrentId);
            Assert.True(session.IsModified);
            Assert.Equal(before, Sample(session.Document));
            session.Redo();
            Assert.False(session.IsModified);
            Assert.Equal(visible, Sample(session.Document));
        }
        finally
        {
            window.Canvas.CancelInteraction();
            session.MarkSaved(path, session.History.CurrentId);
            window.Close();
            File.Delete(path);
        }
    }
}
