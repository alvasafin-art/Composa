namespace Composa.App;

internal enum EditorLayoutPreset { Classic, Modern, Compact }
internal enum AiPanelPlacement { Sidebar, UnderSelection, Toolbar }

internal readonly record struct EditorSetup(EditorTheme Theme, EditorLayoutPreset Layout, AiPanelPlacement AiPanel)
{
    // Keep the serialized enum values stable for profiles from previous versions.
    internal static readonly EditorTheme[] Themes = [EditorTheme.Classic, EditorTheme.LightNeutral];

    internal static string ThemeLabel(EditorTheme theme) => theme switch
    {
        EditorTheme.LightNeutral => "Light neutral",
        _ => "Graphite"
    };

    internal static string LayoutLabel(EditorLayoutPreset preset) => preset switch
    {
        EditorLayoutPreset.Modern => "Split layout",
        EditorLayoutPreset.Compact => "Compact layout",
        _ => "Classic layout"
    };
}
