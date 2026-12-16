using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.Tests;

public class ExportDestinationTests
{
    [AvaloniaFact]
    public async Task Quick_png_replaces_a_confirmed_file_but_protects_open_and_linked_destinations()
    {
        var path = Path.Combine(Path.GetTempPath(), $"destination-{Guid.NewGuid():N}.png");
        var window = new MainWindow { Width = 960, Height = 740 };
        var session = EditorSession.NewCanvas(96, 72, SKColors.Coral);
        var language = Locale.Language;
        Locale.Language = "en";
        try
        {
            window.Show();
            window.AddSession(session);
            var requests = 0;
            Task Export() => window.ExportImage(true, options =>
            {
                requests++;
                Assert.Empty(window.OwnedWindows);
                Assert.Equal("png", options.DefaultExtension);
                return Task.FromResult<string?>(path);
            });
            File.WriteAllBytes(path, [1, 2, 3]);
            await Export();
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(1, requests);
            using (var image = ImageFiles.Load(path)) Assert.Equal(SKColors.Coral, image.GetPixel(10, 10));
            var saved = File.ReadAllBytes(path);
            session.Fill(SKColors.Blue);
            async Task Reject(string message)
            {
                var pending = Export();
                Dispatcher.UIThread.RunJobs();
                var error = Assert.Single(window.OwnedWindows);
                Assert.Contains(error.GetVisualDescendants().OfType<TextBlock>(), label => label.Text?.Contains(message) == true);
                error.Close(true);
                await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                Assert.Equal(saved, File.ReadAllBytes(path));
                Assert.False(window.IsSaving(session));
            }
            session.FilePath = path;
            await Reject("open or in use");
            session.FilePath = null;
            var linked = await window.PlaceSmartObjectPath(path, review: false);
            Assert.NotNull(linked?.SmartObject?.Link);
            await Reject("linked source");
            Assert.Equal(3, requests);
        }
        finally
        {
            session.MarkSaved("destination.cmps");
            window.Close();
            File.Delete(path);
            Locale.Language = language;
        }
    }
}
