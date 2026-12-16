namespace Composa.App;

internal enum EditorLayoutPreset { Classic, Modern, Compact }
internal enum AiPanelPlacement { Sidebar, UnderSelection }

internal readonly record struct EditorSetup(EditorTheme Theme, EditorLayoutPreset Layout, AiPanelPlacement AiPanel)
{
    internal static string ThemeLabel(EditorTheme theme) => theme switch
    {
        EditorTheme.DarkNeutral => "Dark neutral",
        EditorTheme.LightNeutral => "Light neutral",
        _ => "Graphite"
    };

    internal static string LayoutLabel(EditorLayoutPreset preset) => preset switch
    {
        EditorLayoutPreset.Modern => "Split layout",
        EditorLayoutPreset.Compact => "Compact layout",
        _ => "Classic layout"
    };

    internal static string AiPanelLabel(AiPanelPlacement placement) => placement == AiPanelPlacement.Sidebar
        ? "Side panel" : "Under selection";
}
