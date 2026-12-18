using Composa.App.Dialogs;
using ToolPlacement = Composa.App.Dialogs.EditorWelcomeWindow.ToolPlacement;

namespace Composa.App;

public sealed partial class MainWindow
{
    internal async Task ShowEditorWelcome()
    {
        if (settings.EditorWelcomeSeen) return;

        var originalTheme = settings.Theme;
        var originalLanguage = Locale.Language;
        var originalAccent = settings.InterfaceAccent;
        bool firstArrangement = settings.Dock.Count == 0;
        var originalTools = firstArrangement || settings.ToolsPosition == "Bottom"
            ? ToolPlacement.Bottom : ToolPlacement.Side;
        var choice = new EditorWelcomeWindow.Choice(originalTheme, originalLanguage, originalTools, originalAccent);

        void ApplyTools(ToolPlacement placement)
        {
            if (firstArrangement)
            {
                settings.AiToolbar = true;
                ApplyWorkspace(BuiltinLayout(DefaultPreset, sideAi: false) with
                {
                    ToolsPosition = placement == ToolPlacement.Bottom ? "Bottom" : "Left",
                    CanvasOnly = settings.CanvasOnly, TabbedPanels = settings.TabbedPanels
                });
            }
            // A returning user may have a custom inner or right-hand rail and an open AI draft.
            else if (placement != originalTools)
                PlaceTools(placement == ToolPlacement.Bottom ? "Bottom" : "Left");
        }

        while (true)
        {
            var chosen = await new EditorWelcomeWindow(this, choice).ShowDialog<EditorWelcomeWindow.Choice?>(this);
            if (chosen == null)
            {
                settings.Language = originalLanguage;
                settings.InterfaceAccent = originalAccent;
                settings.Theme = originalTheme;
                Locale.Apply(originalLanguage, this, null);
                (Avalonia.Application.Current as App)?.ApplyTheme(originalTheme, originalAccent);
                ApplyTools(originalTools);
                break;
            }
            choice = chosen;
            settings.Language = choice.Language;
            settings.InterfaceAccent = choice.Accent;
            settings.Theme = choice.Theme;
            var back = false;
            await ShowAiSettings(firstRun: true, firstRunBack: () => back = true);
            if (back) continue;
            ApplyTools(choice.Tools);
            break;
        }
        settings.EditorWelcomeSeen = true;
        settings.Save();
    }
}
