using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private Document? mockupViewport;

    public void ApplySmartMockup(SmartMockupDraft draft)
    {
        if (draft.Parent != this) throw new InvalidOperationException("The draft belongs to a different document.");
        draft.Commit();
    }

    /// <summary>Install a display-only scene. Exports, history, recovery and document saves still read the real document.</summary>
    public void ShowMockupViewport(Document? preview, SKRect? changed = null)
    {
        if (preview == null && mockupViewport == null) return;
        if (preview == null || mockupViewport == null) changed = null;
        mockupViewport = preview;
        NotifyCanvasChanged(changed is { } area ? Geometry.RoundOut(area) : null);
    }
}
