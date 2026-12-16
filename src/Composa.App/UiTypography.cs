using Avalonia.Media;

namespace Composa.App;

/// <summary>Editor chrome only. Artwork uses the document's own typefaces and metrics.</summary>
internal static class UiTypography
{
    internal const double Body = 13;
    internal const double Caption = 12;
    internal const double Heading = 14;
    // Use installed Segoe on Windows. Inter ships with the editor for other platforms.
    internal static FontFamily Family { get; set; } = OperatingSystem.IsWindows()
        ? new("Segoe UI")
        : new("avares://Avalonia.Fonts.Inter/Assets#Inter");
}
