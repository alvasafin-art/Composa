using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public class StudioWindowTests
{
    private static T Part<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic)]
    [InlineData(EditorTheme.LightNeutral)]
    public async Task Caption_close_cancels_canvas_size_and_keeps_the_owner(EditorTheme theme)
    {
        var app = Assert.IsType<App>(Application.Current);
        var before = (Locale.Language, app.CurrentTheme);
        Locale.Language = "ru";
        var owner = new StudioWindow { Width = 840, Height = 640, Title = "Composa" };
        try
        {
            app.ApplyTheme(theme);
            owner.Show();
            var pending = CanvasDialogs.CanvasSize(owner, 1440, 960);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(owner.OwnedWindows);
            Assert.True(Screenshots.Save(dialog, "studio-canvas-size-" + theme));
            Assert.Equal(StudioWindow.FrameRadius, Part<Border>(dialog, "WindowFrame").CornerRadius);
            Assert.Equal(Locale.T("Canvas Size"), Part<TextBlock>(dialog, "WindowCaptionText").Text);
            Assert.False(Part<Button>(dialog, "WindowMaximize").IsEffectivelyVisible);
            Assert.False(Part<Button>(dialog, "WindowMinimize").IsEffectivelyVisible);
            var close = Part<Button>(dialog, "WindowClose");
            Assert.Equal(Locale.T("Close"), AutomationProperties.GetName(close));
            var center = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), dialog)!.Value;
            Assert.InRange(dialog.ClientSize.Width - center.X, 18, 24);
            dialog.MouseDown(center, MouseButton.Left);
            dialog.MouseUp(center, MouseButton.Left);
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(owner.IsVisible);
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            owner.Close();
            Locale.Language = before.Language;
            app.ApplyTheme(before.CurrentTheme);
        }
    }

    [AvaloniaFact]
    public void Frame_tracks_the_title_and_respects_close_cancellation()
    {
        var window = new StudioWindow { Title = "Composa", Width = 560, Height = 420 };
        try
        {
            window.Show();
            window.Title = "Document •";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(window.Title, Part<TextBlock>(window, "WindowCaptionText").Text);
            Assert.True(Part<Button>(window, "WindowMinimize").IsEffectivelyVisible);
            Assert.True(Part<Button>(window, "WindowMaximize").IsEffectivelyVisible);
            var attempts = 0;
            window.Closing += (_, e) => e.Cancel = ++attempts == 1;
            var close = Part<Button>(window, "WindowClose");
            close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.IsVisible);
            close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.IsVisible);
            Assert.Equal(2, attempts);
        }
        finally { if (window.IsVisible) window.Close(); }
    }
}
