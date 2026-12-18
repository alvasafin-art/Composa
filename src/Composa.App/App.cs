using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;

namespace Composa.App;

public sealed class App : Application
{
    static App()
    {
        // Blank panel surfaces do not take focus themselves. Finish the old input
        // before routing the press, leaving the original click available to its target.
        InputElement.PointerPressedEvent.AddClassHandler<Window>((window, e) =>
        {
            if (e.Source is not Visual source || TopLevel.GetTopLevel(source) != window ||
                !e.GetCurrentPoint(window).Properties.IsLeftButtonPressed ||
                window.FocusManager?.GetFocusedElement() is not TextBox field) return;
            Visual scope = field.FindAncestorOfType<NumericUpDown>() as Visual ?? field;
            if (scope == source || scope.IsVisualAncestorOf(source)) return;
            window.FocusManager.Focus(null);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        Popup.ChildProperty.Changed.AddClassHandler<Popup>((popup, change) =>
        {
            // The popup host otherwise intercepts clicks even if its tooltip content ignores them.
            if (change.GetNewValue<Control?>() is ToolTip) popup.IsHitTestVisible = false;
        });
    }

    private FluentTheme fluent = null!;
    internal EditorTheme CurrentTheme { get; private set; } = (EditorTheme)(-1);

    internal string CurrentAccent { get; private set; } = "neutral";
    internal void ApplyTheme(EditorTheme selection, string? accent = null)
    {
        accent ??= CurrentAccent;
        if (selection == CurrentTheme && accent == CurrentAccent) return;
        CurrentAccent = accent;
        CurrentTheme = selection;
        Palette.Use(selection);
        Palette.ApplyAccent(selection, CurrentAccent);
        var variant = selection == EditorTheme.LightNeutral ? ThemeVariant.Light : ThemeVariant.Dark;
        fluent.Palettes[variant].Accent = Palette.Accent.Color;
        // Use a neutral fill for selected controls while keeping focus rings and links legible.
        void State(string key, object value) => Resources[key] = value;
        foreach (var (state, fill) in new[] { ("", Palette.Active), ("PointerOver", Palette.ActiveHover), ("Pressed", Palette.ActivePressed) })
        {
            State("ToggleButtonBackgroundChecked" + state, fill);
            State("ToggleButtonForegroundChecked" + state, Palette.OnActive);
            State("ToggleButtonBorderBrushChecked" + state, Palette.Edge);
            State("CheckBoxCheckBackgroundFillChecked" + state, fill);
            State("CheckBoxCheckBackgroundStrokeChecked" + state, Palette.Edge);
            State("CheckBoxCheckGlyphForegroundChecked" + state, Palette.OnActive);
            State("AccentButtonForeground" + state, Palette.OnActive);
            State("ToggleSwitchFillOn" + state, fill);
            State("ToggleSwitchKnobFillOn" + state, Palette.OnActive);
            State("ToggleSwitchKnobFillOff" + state, Palette.Foreground);
        }
        RequestedThemeVariant = variant;
    }

    internal void ApplyIconStyle(IconStyle style) => Resources[Icons.StyleResource] = style;

    public override void Initialize()
    {
        var settings = Settings.Load();
        Locale.Language = settings.Language;
        ApplyIconStyle(settings.IconStyle);
        Composa.Vision.ModelRunner.LinuxRuntimeCache = AiStorage.Root;
        Composa.Vision.ModelRunner.PreferGpu = PanoramaSetup.UseOnnxGpu(settings);
        Composa.Rendering.GpuAcceleration.Configure(settings.UseRasterFilterGpu, settings.UseEditorGpu);
        Palette.Use(EditorTheme.Classic);
        RequestedThemeVariant = ThemeVariant.Dark;
        // Keep native controls in the same neutral palette even with a custom OS accent.
        fluent = new FluentTheme { DensityStyle = DensityStyle.Compact };
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Palette.Accent.Color };
        fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = Palette.Accent.Color };
        Styles.Add(fluent);
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://composa/")) { Source = new Uri("avares://Avalonia.Controls.ColorPicker/Themes/Fluent/Fluent.xaml") });
        Styles.Add(Palette.Styles());
        ApplyTheme(EditorTheme.Classic);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
#if DEBUG
            if (desktop.Args is ["--ai-setup-preview"])
            {
                Locale.Language = "ru";
                desktop.MainWindow = new Dialogs.AiSetupWizard().CreateWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif
            var window = new MainWindow();
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => AI.ManagedComfy.Stop();
            if (desktop.Args is ["--photoshop-transfer", var path])
                window.Opened += (_, _) => _ = window.OpenPhotoshopTransfer(path);
            else
                _ = window.OpenPaths(desktop.Args ?? []);
            // An exception in an input handler would otherwise take the whole app down, and unsaved work with it.
            // The failure is reported and logged; the document stays open so it can be saved.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Console.Error.WriteLine(e.Exception);
                e.Handled = true;
                window.ReportFailure(e.Exception);
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
