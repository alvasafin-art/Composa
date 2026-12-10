using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Composa.App.Tests;

internal static class PropertiesTest
{
    internal static Grid? Find(MainWindow window) => window.GetVisualDescendants().OfType<Grid>()
        .SingleOrDefault(grid => grid.Name == "FilterWorkspace");

    internal static Grid Open(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        return Assert.IsType<Grid>(Find(window));
    }

    internal static void Press(Control panel, string action) => panel.GetVisualDescendants().OfType<Button>()
        .Single(button => Equals(button.Content, Locale.T(action))).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
