using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.Tests;

public class QuickExportTests
{
    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Quick_png_picks_a_path_once_and_exports_the_uncropped_document(string language)
    {
        var old = Locale.Language;
        Locale.Language = language;
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(140, 80, SKColors.Transparent);
        window.AddSession(session);
        var path = Path.Combine(Path.GetTempPath(), $"quick-{Guid.NewGuid():N}.png");
        try
        {
            session.Fill(new SKColor(30, 70, 110, 128));
            var history = session.History.CurrentId;
            session.CropRatio = "1:1";
            window.SelectTool(Tool.Crop);
            Dispatcher.UIThread.RunJobs();
            var crop = window.Canvas.CropRect;
            Assert.NotNull(crop);
            var menu = window.GetVisualDescendants().OfType<Menu>().First();
            var items = menu.Items.OfType<MenuItem>().First().Items.OfType<MenuItem>().ToList();
            var quick = Assert.Single(items, i => Equals(i.Header, Locale.T("Export PNG…")));
            Assert.Equal(Key.E, quick.InputGesture!.Key);
            Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, quick.InputGesture.KeyModifiers);
            var export = Assert.Single(items, i => Equals(i.Header, Locale.T("Export…")));
            Assert.Equal(Key.W, export.InputGesture!.Key);
            Assert.Equal(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift, export.InputGesture.KeyModifiers);
            Assert.DoesNotContain(items, i => new[] { "Export JPEG…", "Export WebP…", "Export TIFF…" }
                .Any(name => Equals(i.Header, Locale.T(name))));
            var pickers = new List<Avalonia.Platform.Storage.FilePickerSaveOptions>();
            var hadDialog = false;
            Task<string?> Choose(Avalonia.Platform.Storage.FilePickerSaveOptions picker)
            {
                pickers.Add(picker);
                hadDialog |= window.OwnedWindows.Any();
                return Task.FromResult(pickers.Count == 1 ? null : path);
            }
            await window.ExportImage(true, Choose);
            var picker = Assert.Single(pickers);
            Assert.Equal("png", picker.DefaultExtension);
            Assert.EndsWith(".png", picker.SuggestedFileName);
            Assert.Empty(window.OwnedWindows);
            Assert.False(File.Exists(path));
            await window.ExportImage(true, Choose);
            Assert.Equal(2, pickers.Count);
            Assert.False(hadDialog);
            using var image = ImageFiles.Load(path);
            Assert.Equal((140, 80), (image.Width, image.Height));
            Assert.Equal(128, image.GetPixel(1, 1).Alpha);
            Assert.Equal(crop, window.Canvas.CropRect);
            Assert.Equal(history, session.History.CurrentId);
            Assert.Null(session.FilePath);
            Assert.True(session.IsModified);
            Assert.False(window.IsSaving(session));
            window.SelectTool(Tool.Move);
            Assert.Null(window.Canvas.CropRect);
        }
        finally
        {
            session.MarkSaved("quick.cmps", session.History.CurrentId);
            window.Close();
            Locale.Language = old;
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Configurable_export_shows_all_formats_before_the_file_picker()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(160, 90, SKColors.Coral);
        window.AddSession(session);
        try
        {
            var picked = false;
            var pending = window.ExportImage(false, _ => { picked = true; return Task.FromResult<string?>(null); });
            Window? dialog = null;
            for (var i = 0; i < 300 && dialog == null; i++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                Dispatcher.UIThread.RunJobs();
                dialog = window.OwnedWindows.FirstOrDefault(w =>
                    w.GetVisualDescendants().OfType<Control>().Any(c => c.Name == "ExportWidth"));
            }
            Assert.NotNull(dialog);
            var formats = dialog.GetVisualDescendants().OfType<RadioButton>().Where(r => r.GroupName == "ExportFormat").ToArray();
            Assert.Equal(new[] { "PNG", "JPEG", "WebP", "TIFF" }, formats.Select(r => r.Content as string));
            Assert.True(formats[1].IsChecked);
            Assert.True(Screenshots.Save(dialog, "export-image-shortcut"));
            var cancel = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, Locale.T("Cancel")));
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(picked);
        }
        finally { window.Close(); }
    }
}
