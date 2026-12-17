using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class ModalColorSamplingTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Control control)
    {
        control.RaiseEvent(new RoutedEventArgs(control is MenuItem ? MenuItem.ClickEvent : Button.ClickEvent));
        Pump();
    }

    private static void KeyPress(Control control, Key key)
    {
        control.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        Pump();
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static StackPanel Panel(Control anchor)
    {
        Pump();
        var flyout = Assert.IsType<Flyout>(FlyoutBase.GetAttachedFlyout(anchor));
        Assert.True(flyout.IsOpen);
        return Assert.IsType<StackPanel>(flyout.Content);
    }

    private static DialogCanvasSampler.SampleView OpenSampler(Control panel)
    {
        Click(Find<Button>(panel, "DialogColorEyedropper"));
        var view = Find<DialogCanvasSampler.SampleView>(panel, "DialogCanvasSample");
        Assert.True(view.IsEffectivelyVisible);
        Assert.True(view.Bounds.Width > 100 && view.Bounds.Height > 100);
        Assert.Equal(28, Find<Button>(panel, "DialogSampleFit").Bounds.Height);
        return view;
    }

    private static void Close(MainWindow window, EditorSession editor)
    {
        foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
        if (editor.IsInteracting) editor.Cancel();
        editor.MarkSaved("sample.cmps");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Modal_sample_restores_draft_on_Escape_preserves_profile_and_keeps_the_parent_transaction()
    {
        var window = new MainWindow { Width = 1200, Height = 900 };
        var s = EditorSession.NewCanvas(320, 160, new SKColor(80, 150, 122));
        try
        {
            window.Show();
            window.AddSession(s);
            s.AssignColorProfile(RgbProfile.Rgb1998);
            s.AddShape(new ShapeStyle(ShapeKind.Rectangle, 0xFF81A8CD, 0), new SKRect(160, 0, 320, 160));
            var initial = s.History.CurrentId;
            var original = s.Foreground;
            var expected = s.Document.Profile.ConvertColor(s.SampleColor(240, 80), RgbProfile.Srgb);
            s.Begin("Edit Shared Style");
            var swatch = new Button { Content = "Color" };
            var owner = new DialogWindow("Edit Style…", swatch);
            var parent = owner.Ask(window);
            Pump();
            var color = SKColors.Red;
            var picking = Prompts.Color(owner, "Color", color, next => color = next, RgbProfile.Srgb, swatch);
            var body = Panel(swatch);
            var picker = body.GetVisualDescendants().OfType<WorkingColorPicker>().Single();
            picker.Set(SKColors.Blue);
            var view = OpenSampler(body);
            KeyPress(view, Key.Escape);
            Assert.False(picking.IsCompleted);
            Assert.Equal(SKColors.Blue, color);
            Assert.True(picker.IsEffectivelyVisible);
            view = OpenSampler(body);
            view.Sample(new Point(view.Bounds.Width * .75, 2));
            Assert.True(view.IsEffectivelyVisible);
            view.Zoom(2);
            view.Sample(new Point(view.Bounds.Width * .75, view.Bounds.Height * .5));
            Pump();
            Assert.Equal(expected, color);
            Assert.Equal(expected, picker.Color);
            KeyPress(body, Key.Enter);
            Assert.Equal(expected, await picking.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(parent.IsCompleted);
            Assert.True(s.IsInteracting);
            Assert.Equal(initial, s.History.CurrentId);
            Assert.Equal(original, s.Foreground);
            owner.Close(false);
            Assert.False(await parent);
            s.Cancel();
            Assert.Equal(initial, s.History.CurrentId);
        }
        finally { Close(window, s); }
    }

    [AvaloniaFact]
    public async Task Text_style_sampling_keeps_other_draft_fields_and_commits_once_on_parent_apply()
    {
        var window = new MainWindow { Width = 1280, Height = 900 };
        var s = EditorSession.NewCanvas(360, 240, SKColors.Aquamarine);
        try
        {
            window.Show();
            window.AddSession(s);
            var layer = s.AddText(new SKPoint(10, 50), new TextStyle { Text = "Test", Color = 0xFFAA5500, Size = 28 });
            s.CreateLayerStyle(layer, LayerStyleKind.Text, "Sample");
            window.SelectTool(Tool.Move);
            Pump();
            var initial = s.History.CurrentId;
            var steps = s.History.Count;
            Click(Find<Button>(window, "SharedTextStylePicker"));
            var actions = Find<Button>(window, "SharedTextStyleActions");
            Click(actions);
            var menu = Assert.IsType<ContextMenu>(actions.ContextMenu);
            Click(menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Locale.T("Edit Style…"))));
            menu.Close();
            Pump();
            var dialog = Find<StackPanel>(window, "SharedTextStyleEditor");
            var size = Find<NumericUpDown>(dialog, "SharedStyleFontSize");
            size.Value = 36;
            var chip = dialog.GetVisualDescendants().OfType<ColorSwatch>().Single();
            var anchor = chip.FindAncestorOfType<Button>()!;
            Click(anchor);
            var panel = PropertiesTest.Color(window);
            Click(Find<Button>(panel, "LocalColorEyedropper"));
            var at = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(130, 160)), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
            Click(panel.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Locale.T("Apply"))));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(36, size.Value);
            Assert.Equal(28, layer.Text!.Size);
            Assert.Equal(initial, s.History.CurrentId);
            Click(Find<Button>(dialog, "SaveStyleChanges"));
            Assert.Equal(36, layer.Text.Size);
            Assert.Equal((uint)SKColors.Aquamarine, layer.Text.Color);
            Assert.Equal(steps + 1, s.History.Count);
            s.Undo();
            Assert.Equal(28, s.ActiveLayer!.Text!.Size);
            Assert.Equal(0xFFAA5500u, s.ActiveLayer.Text.Color);
        }
        finally { Close(window, s); }
    }

    [AvaloniaTheory]
    [InlineData("Grid")]
    [InlineData("New")]
    [InlineData("GradientMap")]
    public async Task Sample_in_a_real_dialog_then_cancel_only_the_picker(string kind)
    {
        var window = new MainWindow { Width = 1280, Height = 900 };
        var s = EditorSession.NewCanvas(200, 120, SKColors.Coral);
        try
        {
            window.Show();
            window.AddSession(s);
            var history = s.History.CurrentId;
            var grid = new GridAppearance();
            Task request = kind switch
            {
                "Grid" => GridSettingsDialog.Show(window, new LayoutGrid(), grid, (_, appearance) => grid = appearance),
                "New" => CanvasDialogs.NewCanvas(window, SKColors.White),
                _ => AdjustmentDialogs.Edit(window, new GradientMapAdjustment(), _ => { }, null, SKColors.Black, SKColors.White)
            };
            Pump();
            var owner = Assert.Single(window.OwnedWindows);
            Control anchor;
            var before = grid;
            var newCanvas = owner.GetVisualDescendants().OfType<NewCanvasView>().SingleOrDefault();
            var fill = newCanvas?.Options.Fill;
            if (kind == "Grid")
            {
                anchor = owner.GetVisualDescendants().OfType<ColorSwatch>().Single();
                var at = anchor.TranslatePoint(new Point(10, 10), owner)!.Value;
                owner.MouseMove(at);
                owner.MouseDown(at, MouseButton.Left);
                owner.MouseUp(at, MouseButton.Left);
            }
            else if (kind == "New")
            {
                var button = Find<Button>(owner, "NewCanvasBackground");
                anchor = button;
                var menu = Assert.IsType<MenuFlyout>(button.Flyout);
                Click(menu.Items.OfType<MenuItem>().Last());
            }
            else
            {
                anchor = owner.GetVisualDescendants().OfType<Button>().Single(b =>
                    Equals(b.Content, Locale.T("Shadows…")) || Equals(b.Content, "Shadows…"));
                Click(anchor);
            }
            var body = Panel(anchor);
            var picker = body.GetVisualDescendants().OfType<WorkingColorPicker>().Single();
            var view = OpenSampler(body);
            view.Sample(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2));
            Pump();
            Assert.Equal(SKColors.Coral, picker.Color);
            if (kind == "Grid") Assert.Equal(SKColors.Coral, grid.Color);
            if (kind == "New") Assert.Equal((uint)SKColors.Coral, newCanvas!.Options.Fill);
            KeyPress(body, Key.Escape);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(owner.IsVisible);
            Assert.False(request.IsCompleted);
            Assert.Equal(before, grid);
            Assert.Equal(fill, newCanvas?.Options.Fill);
            Assert.Equal(history, s.History.CurrentId);
            owner.Close(false);
            await request.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { Close(window, s); }
    }

    [AvaloniaTheory]
    [InlineData(FilterKind.Dither, "FilterDarkHex")]
    [InlineData(FilterKind.Dither, "FilterLightHex")]
    [InlineData(FilterKind.Scanlines, "FilterDarkHex")]
    [InlineData(FilterKind.Scanlines, "FilterLightHex")]
    [InlineData(FilterKind.Vignette, "VignetteColorHex")]
    public async Task Specialized_filter_swatch_samples_the_document_without_changing_the_other_color(FilterKind kind, string field)
    {
        var window = new MainWindow { Width = 1280, Height = 920 };
        var s = EditorSession.NewCanvas(200, 120, SKColors.Orchid);
        try
        {
            window.Show();
            window.AddSession(s);
            var original = new FilterSettings
            {
                Kind = kind,
                Dither = new DitherSettings { Colors = ScreenColors.TwoColors },
                Scanlines = new ScanlinesSettings { Colors = ScreenColors.TwoColors }
            };
            var request = AdjustmentDialogs.EditFilter(window, original, _ => { });
            Pump();
            var owner = Assert.Single(window.OwnedWindows);
            var hex = Find<PaintValueField>(owner, field);
            var anchor = Assert.IsType<StackPanel>(hex.Parent).Children.OfType<ColorSwatch>().Single();
            anchor.BringIntoView();
            Pump();
            var at = anchor.TranslatePoint(new Point(8, 8), owner)!.Value;
            owner.MouseMove(at);
            owner.MouseDown(at, MouseButton.Left);
            owner.MouseUp(at, MouseButton.Left);
            var body = Panel(anchor);
            var view = OpenSampler(body);
            view.Sample(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2));
            Pump();
            KeyPress(body, Key.Enter);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("DA70D6", hex.Text);
            Click(owner.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault));
            var result = Assert.IsType<FilterSettings>(await request);
            uint sampled = (uint)SKColors.Orchid;
            bool dark = field == "FilterDarkHex";
            if (kind == FilterKind.Vignette) Assert.Equal(sampled, result.VignetteColor);
            if (kind == FilterKind.Dither) Assert.Equal(dark ? original.Dither with { Dark = sampled }
                : original.Dither with { Light = sampled }, result.Dither);
            if (kind == FilterKind.Scanlines) Assert.Equal(dark ? original.Scanlines with { Dark = sampled }
                : original.Scanlines with { Light = sampled }, result.Scanlines);
        }
        finally { Close(window, s); }
    }

    [AvaloniaFact]
    public async Task Harmonize_contact_and_cast_shadows_keep_separate_colors_and_cancel_as_one_draft()
    {
        var window = new MainWindow { Width = 1320, Height = 960 };
        var s = EditorSession.NewCanvas(320, 240, SKColors.Coral);
        try
        {
            window.Show();
            window.AddSession(s);
            s.AddShape(new ShapeStyle(ShapeKind.Rectangle, 0xFF1B2932, 0), new SKRect(120, 60, 200, 150));
            var history = s.History.CurrentId;
            var draft = Assert.IsType<GeometryHarmonizeDraft>(window.StartGeometricHarmonize());
            Assert.True(await window.WaitGeometricHarmonize());
            Pump();
            var before = draft.Settings;
            var swatches = window.GetVisualDescendants().OfType<Button>()
                .Where(button => Equals(button.Content, Locale.T("Shadow color…"))).ToArray();
            Assert.Equal(2, swatches.Length);
            Click(swatches[0]);
            var picker = PropertiesTest.Color(window).GetVisualDescendants().OfType<WorkingColorPicker>().Single();
            picker.Set(SKColors.Lime);
            Assert.Equal((uint)SKColors.Lime, draft.Settings.Contact.Color);
            Assert.Equal(before.Cast, draft.Settings.Cast);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
            Assert.Equal(before, draft.Settings);
            Click(swatches[1]);
            Click(Find<Button>(PropertiesTest.Color(window), "LocalColorEyedropper"));
            var at = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(16, 16)), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.Equal((uint)SKColors.Coral, draft.Settings.Cast.Color);
            Assert.Equal(before.Contact, draft.Settings.Contact);
            Assert.True(await window.WaitGeometricHarmonize());
            Click(Find<Button>(window, "HarmonizeCancel"));
            Assert.Equal(history, s.History.CurrentId);
            Assert.Null(s.ActiveLayer!.GeometryHarmonize);
        }
        finally { Close(window, s); }
    }

    [AvaloniaFact]
    public async Task Vector_dialog_uses_the_same_picker_without_losing_alpha_on_sample()
    {
        var window = new MainWindow { Width = 1280, Height = 900 };
        var s = EditorSession.NewCanvas(200, 120, SKColors.Gold);
        try
        {
            window.Show();
            window.AddSession(s);
            uint value = 0x80000000;
            var pending = VectorPaintDialog.Edit(window, "Fill", value, null, (next, _) => value = next);
            Pump();
            var owner = Assert.Single(window.OwnedWindows);
            var hex = Find<PaintValueField>(owner, "ColorHex");
            Assert.True(hex.Focus());
            hex.Text = "04F";
            owner.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump();
            Assert.False(pending.IsCompleted);
            Assert.Equal(0x800044FFu, value);
            var view = OpenSampler(owner);
            Assert.True(Screenshots.Save(owner, "modal-canvas-sampler"));
            var at = view.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), owner)!.Value;
            owner.MouseMove(at);
            owner.MouseDown(at, MouseButton.Left);
            owner.MouseUp(at, MouseButton.Left);
            Pump();
            Assert.Equal((uint)SKColors.Gold.WithAlpha(128), value);
            Assert.True(Screenshots.Save(owner, "modal-vector-sampled"));
            Assert.False(pending.IsCompleted);
            owner.Close(false);
            Assert.False(await pending);
        }
        finally { Close(window, s); }
    }
}
