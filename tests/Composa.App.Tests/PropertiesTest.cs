using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Composa.App.Tests;

internal static class PropertiesTest
{
    internal static Grid? Find(MainWindow window) => window.GetVisualDescendants().OfType<Grid>()
        .SingleOrDefault(grid => grid.Name == "FilterWorkspace");

    internal static Grid? FindColor(MainWindow window) => window.GetVisualDescendants().OfType<Grid>()
        .SingleOrDefault(grid => grid.Name == "LocalColorPicker");

    internal static Grid Color(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(window.OwnedWindows);
        Assert.Null(Find(window));
        return Assert.IsType<Grid>(FindColor(window));
    }

    internal static Grid Open(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        return Assert.IsType<Grid>(Find(window));
    }

    internal static StackPanel Actions(Control panel) => panel.GetVisualDescendants().OfType<StackPanel>()
        .SingleOrDefault(row => row.Name == "PropertiesEditorActions")
        ?? TopLevel.GetTopLevel(panel)!.GetVisualDescendants().OfType<StackPanel>().Single(row => row.Name == "PropertiesEditorActions");

    internal static void Press(Control panel, string action) => (panel.Name == "FilterWorkspace" ? Actions(panel) : panel).GetVisualDescendants().OfType<Button>()
        .Single(button => Equals(button.Content, Locale.T(action))).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
