using System.Reflection;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;

namespace Composa.App.Tests;

internal static class FilterPreviewAssertions
{
    private static readonly MethodInfo DisplayOptions = typeof(EditorSession).GetMethod(
        "DisplayOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static Layer? DisplayedLayer(EditorSession session) =>
        ((RenderOptions?)DisplayOptions.Invoke(session, null))?.Overrides?.GetValueOrDefault(session.ActiveLayer!.Id);
}
