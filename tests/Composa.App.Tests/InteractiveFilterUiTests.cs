using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class InteractiveFilterUiTests
{
    [AvaloniaTheory]
    [InlineData(FilterKind.CameraRaw, "Exposure", false)]
    [InlineData(FilterKind.CameraRaw, "Exposure", true)]
    [InlineData(FilterKind.GaussianBlur, "Radius", false)]
    [InlineData(FilterKind.MotionBlur, "Distance", true)]
    public async Task Frequent_input_updates_the_draft_and_apply_commits_the_latest_exact_settings(FilterKind kind, string label, bool smart)
    {
        var session = EditorSession.NewCanvas(302, 200, SKColors.CornflowerBlue, ColorDepth.Sixteen);
        session.AssignColorProfile(RgbProfile.DisplayP3);
        var source = Pixels.Clone(session.ActiveLayer!.Pixels!);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = SKColors.Goldenrod }) canvas.DrawRect(90, 65, 65, 87, paint);
        session.ActiveLayer.Pixels = source;
        var history = session.History.Count;
        var reference = new EditorSession(session.Document.Clone());
        var window = new MainWindow { Width = 1280, Height = 820 }; window.Show(); window.AddSession(session);
        try
        {
            var operation = (Task)typeof(MainWindow).GetMethod(smart ? "SmartFilter" : "Filter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, smart ? [kind, null, null] : [kind])!;
            var dialog = window.OwnedWindows.OfType<DialogWindow>().Single(); Pump();
            var image = dialog.GetVisualDescendants().OfType<Image>().Single(i => i.Name is "CameraRawPreview" or "FilterLayerPreview");
            var field = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
            var set = typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var frames = 0;
            var previous = image.Source;
            var token = TestContext.Current.CancellationToken;
            for (var i = 1; i <= 40; i++)
            {
                set.Invoke(field, [kind == FilterKind.CameraRaw ? i * .05 : 8d + i]);
                await Task.Delay(8, token); Pump();
                if (image.Source != null && !ReferenceEquals(image.Source, previous)) { previous = image.Source; frames++; }
            }
            Assert.True(frames >= 2, $"{kind}: received {frames} drafts while changing the value.");
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await operation.WaitAsync(TimeSpan.FromSeconds(20), token);
            var settings = new FilterSettings { Kind = kind, Radius = field.Value, CameraRaw = new() { Exposure = field.Value } };
            if (smart) reference.AddSmartFilter(reference.ActiveLayer!, settings);
            else reference.ApplyFilter(settings);
            Assert.Equal(history + 1, session.History.Count);
            Assert.Equal(reference.ActiveLayer!.Pixels!.Bytes, session.ActiveLayer!.Pixels!.Bytes);
            Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(session.ActiveLayer.Pixels));
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(session.ActiveLayer.Pixels));
            session.Undo(); Assert.Same(source, session.ActiveLayer!.Pixels);
            session.Redo(); Assert.Equal(reference.ActiveLayer.Pixels.Bytes, session.ActiveLayer!.Pixels!.Bytes);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            session.MarkSaved("interactive-filter.cmps", session.History.CurrentId); window.Close();
        }
    }

    [AvaloniaFact]
    public async Task A_stale_exact_request_cannot_publish_after_input_changes_or_a_session_switch()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<double>();
        var currentSession = true;
        var queue = new FilterPreviewQueue(async (value, current) =>
        {
            started.Add(value.Radius);
            await gate.Task;
            return current();
        }, () => currentSession);
        var original = queue.Render(new() { Radius = 2 });
        var superseded = queue.Render(new() { Radius = 10 });
        var latest = queue.Render(new() { Radius = 30 });
        Assert.False(await superseded);
        gate.SetResult();
        Assert.False(await original);
        Assert.True(await latest);
        Assert.Equal([2, 30], started);
        currentSession = false;
        Assert.False(await queue.Render(new() { Radius = 40 }));
        Assert.Equal([2, 30], started);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
