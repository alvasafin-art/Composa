using Avalonia;
using Avalonia.Headless;
using Composa.App.Tests;

[assembly: AvaloniaTestApplication(typeof(TestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Composa.App.Tests;

public static class TestApp
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize()
    {
        Settings.Persist = false;
        // Compare the same controls on the same build without adding an editor preference.
        if (Environment.GetEnvironmentVariable("COMPOSA_VISUAL_FONT") is { } family)
            UiTypography.Family = family switch
            {
                "Variable" => new("Segoe UI Variable Text, Segoe UI Variable, Segoe UI"),
                "OpenSans" => new("avares://Composa.App.Tests/Assets/Fonts/OpenSans#Open Sans"),
                "Inter" => new("avares://Avalonia.Fonts.Inter/Assets#Inter"),
                _ => UiTypography.Family
            };
        Composa.IO.ImageMagick.Bundled = BundledImageMagick.TryLoad;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
