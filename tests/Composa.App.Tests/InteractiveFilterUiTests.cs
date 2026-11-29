using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Camera_Raw_thumbnail_matches_selection_and_preceding_smart_filters(bool smart, bool editExisting)
    {
        var session = EditorSession.NewCanvas(144, 90, new SKColor(100, 100, 100));
        var layer = session.ActiveLayer!;
        SmartFilter? existing = null;
        if (!smart) session.SelectRect(new SKRect(0, 0, 72, 90));
        else
        {
            session.AddSmartFilter(layer, new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = 1 } });
            if (editExisting)
            {
                session.AddSmartFilter(layer, new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = .25 } });
                existing = layer.SmartFilters[^1];
            }
        }
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenDialog(window, smart ? "SmartFilter" : "Filter", smart ? [FilterKind.CameraRaw, layer, existing] : [FilterKind.CameraRaw]);
            var image = dialog.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "CameraRawPreview");
            SetField(dialog, "Exposure", 1);
            var expected = (Left: smart ? 189 : 138, Right: smart ? 189 : 100);
            await Await(() => Thumbnail() == expected);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(expected, Shades(session.Composite()));

            (int, int) Thumbnail()
            {
                if (image.Source is not Bitmap bitmap) return (-1, -1);
                using var stream = new MemoryStream();
                bitmap.Save(stream);
                stream.Position = 0;
                using var rendered = SKBitmap.Decode(stream);
                return Shades(rendered);
            }
        }
        finally { Close(window, session); }

        static (int, int) Shades(SKBitmap bitmap) => (bitmap.GetPixel(bitmap.Width / 4, bitmap.Height / 2).Red,
            bitmap.GetPixel(bitmap.Width * 3 / 4, bitmap.Height / 2).Red);
    }

    [AvaloniaFact]
    public async Task Editing_auto_temperature_updates_white_balance_mode()
    {
        var session = EditorSession.NewCanvas(144, 90, new SKColor(140, 112, 94));
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenDialog(window, "SmartFilter", [FilterKind.CameraRaw, null, null]);
            var balance = dialog.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Items.Cast<object>().Contains("Custom") && box.Items.Cast<object>().Contains("Auto"));
            balance.SelectedIndex = 1;
            SetField(dialog, "Temperature", 22);
            Assert.Equal("Custom", balance.SelectedItem);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(CameraRawWhiteBalance.Custom, session.ActiveLayer!.SmartFilters.Single().Settings.CameraRaw.WhiteBalance);
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(FilterKind.Sharpen, "Amount")]
    [InlineData(FilterKind.AddNoise, "Amount")]
    [InlineData(FilterKind.Vignette, "Amount")]
    [InlineData(FilterKind.BloomGlow, "Amount")]
    [InlineData(FilterKind.TonalContrast, "Amount")]
    [InlineData(FilterKind.LensCorrection, "Remove Distortion")]
    [InlineData(FilterKind.CameraRaw, "Exposure")]
    public async Task Apply_retains_a_neutral_edit_of_an_existing_smart_filter(FilterKind kind, string field)
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var layer = session.ActiveLayer!;
        var source = layer.Pixels!;
        session.AddSmartFilter(layer, new FilterSettings { Kind = kind, Amount = 60, Distortion = 40, CameraRaw = new() { Exposure = 1 } });
        var existing = layer.SmartFilters.Single();
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenDialog(window, "SmartFilter", [kind, layer, existing]);
            SetField(dialog, field, 0);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var updated = session.ActiveLayer!.SmartFilters.Single();
            Assert.True(updated.Settings.IsIdentity);
            Assert.Equal(existing.Id, updated.Id);
            Assert.Same(source, session.ActiveLayer.Pixels);
            session.Undo(); Assert.Equal(existing, session.ActiveLayer!.SmartFilters.Single());
            session.Redo(); Assert.Equal(updated, session.ActiveLayer!.SmartFilters.Single());
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(AdjustmentKind.BrightnessContrast, "Brightness", 1)]
    [InlineData(AdjustmentKind.HueSaturation, "Hue", 1)]
    [InlineData(AdjustmentKind.Levels, "Midtones", .02)]
    [InlineData(AdjustmentKind.Exposure, "Exposure", .01)]
    public async Task Direct_adjustments_render_during_a_stream_of_slider_changes(AdjustmentKind kind, string label, double increment)
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var window = Open(session);
        try
        {
            var history = session.History.Count;
            var (operation, dialog) = await OpenDialog(window, "Adjust", [kind]);
            var field = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
            var start = field.Value;
            var last = session.ActiveLayer!.Pixels;
            var frames = 0;
            for (var i = 1; i <= 64; i++)
            {
                SetField(dialog, label, start + i * increment);
                await Task.Delay(8, TestContext.Current.CancellationToken);
                Pump();
                if (ReferenceEquals(last, session.ActiveLayer.Pixels)) continue;
                last = session.ActiveLayer.Pixels;
                frames++;
            }
            Assert.True(frames >= 8, $"Only {frames} previews published during 64 slider changes.");
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(history + 1, session.History.Count);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public async Task Levels_displays_the_clamped_inputs_before_apply()
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenDialog(window, "NewAdjustmentLayer", [AdjustmentKind.Levels]);
            SetField(dialog, "Input white", 65);
            SetField(dialog, "Input black", 100);
            Assert.Equal(63, dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Input black").Value);
            SetField(dialog, "Input white", 10);
            Assert.Equal(65, dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Input white").Value);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var levels = Assert.IsType<LevelsAdjustment>(session.ActiveLayer!.Adjustment);
            Assert.Equal((63d, 65d), (levels.Ranges[0].InputBlack, levels.Ranges[0].InputWhite));
        }
        finally { Close(window, session); }
    }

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

    private static MainWindow Open(EditorSession session)
    {
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Show(); window.AddSession(session); Pump();
        return window;
    }

    private static async Task<(Task Task, DialogWindow Dialog)> OpenDialog(MainWindow window, string method, object?[] args)
    {
        var task = (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;
        await Await(() => window.OwnedWindows.OfType<DialogWindow>().Any());
        Pump();
        return (task, window.OwnedWindows.OfType<DialogWindow>().Single());
    }

    private static void SetField(DialogWindow dialog, string label, double value)
    {
        var field = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
        typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(field, [value]);
    }

    private static void Accept(DialogWindow dialog) => dialog.GetVisualDescendants().OfType<Button>()
        .Single(b => b.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Close(MainWindow window, EditorSession session)
    {
        foreach (var modal in window.OwnedWindows.ToArray()) modal.Close();
        session.MarkSaved("interactive-filters.cmps", session.History.CurrentId);
        window.Close();
    }

    private static async Task Await(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "No matching preview was published.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
            Pump();
        }
    }
}
