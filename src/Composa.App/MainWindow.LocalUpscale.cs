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
    private TaskCompletionSource<int>? upscaleChoice;

    private void BuildUpscaleProperties(StackPanel body, TaskCompletionSource<int> choice)
    {
        body.Children.Add(SceneSection("Upscale"));
        body.Children.Add(ScenePair(SceneButton("×2", () => choice.TrySetResult(2), "Upscale2"),
            SceneButton("×4", () => choice.TrySetResult(4), "Upscale4")));
        var cancel = SceneButton("Cancel", () => choice.TrySetResult(0), "UpscaleCancel");
        cancel.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        body.Children.Add(cancel);
    }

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
            var choice = upscaleChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (settings.CanvasOnly) SetCanvasOnly(false);
            var section = dock.Section("Properties");
            dock.SetVisible(section, true);
            dock.Activate(section);
            BuildObjectProperties();
            var scale = await choice.Task;
            upscaleChoice = null;
            BuildObjectProperties();
            if (scale == 0 || session != editor || editor.Revision != revision) return;
            if (target != null && (!editor.CanUpscaleLayer(target) || target != editor.ActiveLayer)) return;
            var bitmap = target?.Pixels ?? editor.Composite();
            using var source = Pixels.ConvertWorking(bitmap, Pixels.DepthOf(bitmap), Pixels.ProfileOf(bitmap));
            using var cancel = new CancellationTokenSource();
            var bar = new ProgressBar { IsIndeterminate = true, Width = 250, Maximum = 1 };
            var status = Ui.Label(Locale.T("Loading model"));
            var report = new Progress<double>(fraction =>
            {
                bar.IsIndeterminate = false;
                bar.Value = fraction;
                status.Text = $"{Locale.T("Upscale")} · {fraction:P0}";
            });
            var progress = new DialogWindow("Upscale", Ui.Column(6, status, bar), "Cancel", false);
            var shown = progress.Ask(this);
            progress.Closed += (_, _) => cancel.Cancel();
            try
            {
                using var worker = SiaxUpscaler.UsesSharedIntelGpu ? new SiaxWorker() : null;
                result = await Task.Run(() => SiaxUpscaler.Run(source, scale, cancel.Token, report,
                    worker == null ? null : worker.Run), cancel.Token);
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
