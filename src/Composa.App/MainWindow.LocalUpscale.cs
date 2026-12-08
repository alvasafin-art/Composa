using Avalonia.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private bool localUpscaleBusy;

    private async Task UpscaleLocal(Layer? target)
    {
        if (localUpscaleBusy || session is not { } editor || IsDragging || editor.IsInteracting) return;
        localUpscaleBusy = true;
        SKBitmap? result = null;
        try
        {
            if (!ModelRunner.CanRun(SiaxUpscaler.Model))
            {
                if (await Prompts.Confirm(this, "Built-in upscale", "Install 4x NMKD Siax 200k in Operations to use local upscale.", "Open settings"))
                    await ShowAiSettings(6);
                if (!ModelRunner.CanRun(SiaxUpscaler.Model)) return;
            }
            var revision = editor.Revision;
            var scale = 2;
            var choice = Ui.Combo(new[] { 2, 4 }, scale, value => value + "×", value => scale = value, width: 150);
            var dialog = new DialogWindow(target == null ? "Upscale image" : "Upscale layer", choice, "Upscale");
            if (!await dialog.Ask(this) || session != editor || editor.Revision != revision) return;
            if (target != null && (!editor.CanUpscaleLayer(target) || target != editor.ActiveLayer)) return;
            var bitmap = target?.Pixels ?? editor.Composite();
            using var source = Pixels.ConvertWorking(bitmap, Pixels.DepthOf(bitmap), Pixels.ProfileOf(bitmap));
            using var cancel = new CancellationTokenSource();
            var progress = new DialogWindow("Upscale", new ProgressBar { IsIndeterminate = true, Width = 250 }, "Cancel", false);
            var shown = progress.Ask(this);
            progress.Closed += (_, _) => cancel.Cancel();
            try
            {
                result = await Task.Run(() => SiaxUpscaler.Run(source, scale, cancel.Token), cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
            }
            finally { if (progress.IsVisible) progress.Close(); await shown; }
            if (session != editor || editor.Revision != revision || editor.IsInteracting || IsDragging) return;
            if (target == null)
            {
                var document = new Document(result.Width, result.Height) { Depth = editor.Document.Depth, Profile = editor.Document.Profile,
                    Resolution = editor.Document.Resolution };
                var enlarged = new EditorSession(document) { SuggestedName = editor.Title + " · " + scale + "×" };
                enlarged.AddImageLayer(editor.Title, result, fit: false);
                result = null;
                AddSession(enlarged);
            }
            else if (target == editor.ActiveLayer && editor.CanUpscaleLayer(target))
            {
                editor.ApplyUpscaledLayer(target, result, scale);
                result = null;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowProblem(error.Message); }
        finally { result?.Dispose(); localUpscaleBusy = false; }
    }
}
