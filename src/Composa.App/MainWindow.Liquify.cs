using Composa.App.Dialogs;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    internal LiquifyDialog? ActiveLiquify { get; private set; }

    private async Task Liquify()
    {
        var target = session!;
        if (!target.CanLiquify || target.ActiveLayer?.Pixels is not { } source) return;
        try
        {
            var revision = target.Revision; var layerId = target.ActiveLayer.Id;
            using var selection = target.SelectionInLayerSpace(target.ActiveLayer);
            using var converted = Pixels.DepthOf(source) != target.Document.WorkingDepth || !Pixels.ProfileOf(source).Equals(target.Document.Profile)
                ? Pixels.ConvertWorking(source, target.Document.WorkingDepth, target.Document.Profile) : null;
            await using var dialog = new LiquifyDialog(converted ?? source, selection, DisplayProfile);
            var mapping = target.ActiveLayer.Matrix;
            if (!target.BeginPreview("Liquify")) return;
            bool accepted;
            ActiveLiquify = dialog;
            try
            {
                accepted = await dialog.ShowOnCanvas(canvas, mapping,
                    controls => ShowFilterEditor(target, target.ActiveLayer, "Liquify", controls, actions: dialog.HeaderActions), pixels =>
                {
                    if (ReferenceEquals(session, target) && target.IsPreviewing) target.PreviewComputedFill(pixels);
                });
            }
            finally { ActiveLiquify = null; target.CancelPreview(); }
            if (!accepted) return;
            var enabled = IsEnabled;
            SKBitmap? result;
            IsEnabled = false;
            try { result = await dialog.RenderDockedResult(); }
            finally { IsEnabled = enabled; }
            if (result == null) return;
            if (!sessions.Contains(target) || target.Revision != revision || target.ActiveLayer?.Id != layerId)
            { result.Dispose(); ShowProblem("The document or active layer changed while Liquify was open; the result was not applied."); return; }
#if CANVAS_PERFORMANCE
            var adopt = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var adopted = false;
            try { adopted = target.ApplyLiquify(source, dialog.Field, result); }
            finally { if (!adopted) result.Dispose(); }
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("Liquify Apply adopt", adopt);
#endif
        }
        catch (Exception error) { ShowProblem("Liquify failed: " + error.Message); }
    }
}
