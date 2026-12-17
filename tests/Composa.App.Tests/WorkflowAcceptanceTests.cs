using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.Tests;

public class WorkflowAcceptanceTests
{
    private static async Task<Window> WaitForDialog(MainWindow owner, Func<Window, bool> match)
    {
        for (var i = 0; i < 300; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (owner.OwnedWindows.FirstOrDefault(match) is { } dialog) return dialog;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException("Expected editor dialog did not open.");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_uses_only_committed_crop_and_leaves_history_intact(bool quick)
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(140, 80, SKColors.Coral);
        window.AddSession(session);
        try
        {
            session.CropRatio = "1:1";
            window.SelectTool(Tool.Crop);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(window.Canvas.CropRect);
            await CheckExport(140, 80);
            window.Canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((80, 80), (session.Document.Width, session.Document.Height));
            await CheckExport(80, 80);
        }
        finally
        {
            session.MarkSaved("crop.cmps");
            window.Close();
        }

        async Task CheckExport(int width, int height)
        {
            var history = session.History.CurrentId;
            var crop = window.Canvas.CropRect;
            var path = Path.Combine(Path.GetTempPath(), $"crop-{Guid.NewGuid():N}." + (quick ? "png" : "jpg"));
            try
            {
                var pending = window.ExportImage(quick, _ => Task.FromResult<string?>(path));
                if (!quick)
                {
                    var dialog = await WaitForDialog(window, w =>
                        w.GetVisualDescendants().OfType<NumericUpDown>().Any(c => c.Name == "ExportWidth"));
                    var controls = dialog.GetVisualDescendants().OfType<NumericUpDown>().ToList();
                    Assert.Equal(width, controls.Single(c => c.Name == "ExportWidth").Value);
                    Assert.Equal(height, controls.Single(c => c.Name == "ExportHeight").Value);
                    dialog.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault)
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                using var image = ImageFiles.Load(path);
                Assert.Equal((width, height), (image.Width, image.Height));
                Assert.Equal(history, session.History.CurrentId);
                Assert.Equal(crop, window.Canvas.CropRect);
                Assert.Null(session.FilePath);
            }
            finally { File.Delete(path); }
        }
    }

    [AvaloniaFact]
    public async Task Closing_dirty_tabs_prompts_in_order_and_stops_at_cancel()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var docs = Enumerable.Range(1, 3).Select(i =>
        {
            var session = EditorSession.NewCanvas(140, 80, SKColors.White);
            window.AddSession(session);
            session.MarkSaved($"tab{i}.cmps");
            session.Fill(SKColors.Blue);
            return session;
        }).ToArray();
        try
        {
            window.Close();
            var first = await Prompt(docs[0]);
            first.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Locale.T("Don't Save")))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var second = await Prompt(docs[1]);
            second.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(window.IsVisible);
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(docs.Skip(1), window.Sessions);
            Assert.Same(docs[1], window.Session);
            Assert.All(window.Sessions, s => Assert.True(s.IsModified));
        }
        finally
        {
            foreach (var session in window.Sessions) session.MarkSaved("cleanup.cmps");
            window.Close();
        }

        async Task<Window> Prompt(EditorSession expected)
        {
            var dialog = await WaitForDialog(window, w => w.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == Locale.Message($"Save changes to \"{expected.Title}\" before closing?")));
            Assert.Same(expected, window.Session);
            return dialog;
        }
    }
}
