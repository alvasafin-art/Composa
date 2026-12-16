using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class EffectsUiTests
{
    [AvaloniaFact]
    public void Selecting_the_second_outline_in_properties_targets_the_right_layer_row_and_delete()
    {
        var window = new MainWindow { Width = 1200, Height = 850 };
        var editor = EditorSession.NewCanvas(180, 180, SKColors.Beige);
        void Pump() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Click(string name)
        {
            var button = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == name);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        try
        {
            window.Show();
            window.AddSession(editor);
            var layer = editor.ActiveLayer!;
            editor.AddEffect(layer, LayerEffectKind.Stroke);
            editor.DuplicateEffect(layer, LayerEffectKind.Stroke, 0);
            Pump();
            Click("InspectEffect1");
            Assert.Equal(1, editor.SelectedEffectIndex);
            var size = window.GetVisualDescendants().OfType<StackPanel>().Single(c => c.Name == "LayerEffectProperties")
                .GetVisualDescendants().OfType<SliderField>().Single(c => c.Label == "Size");
            size.Nudge(5);
            Pump();
            Assert.Equal(4, layer.Effects!.Entries[0].Stroke!.Size);
            Assert.Equal(9, layer.Effects.Entries[1].Stroke!.Size);
            Assert.True(Screenshots.Save(window, "ordered-layer-effects"));
            Click("RemoveEffect");
            Assert.Single(layer.Effects!.Entries);
            Assert.Equal(4, layer.Effects.Stroke!.Size);
            editor.Undo();
            Assert.Equal(9, editor.ActiveLayer!.Effects!.Entries[1].Stroke!.Size);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Shadow_card_shares_one_instance_between_coordinates_polar_controls_and_layer_commands()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        var editor = EditorSession.NewCanvas(220, 130, SKColors.Beige);
        void Pump() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        T Find<T>(string name) where T : Control =>
            window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        void Click(string name)
        {
            Find<Button>(name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        try
        {
            window.Show();
            window.AddSession(editor);
            var layer = editor.ActiveLayer!;
            editor.AddEffect(layer, LayerEffectKind.DropShadow);
            editor.DuplicateEffect(layer, LayerEffectKind.DropShadow, 0);
            Pump();
            Click("InspectEffect1");
            var first = layer.Effects!.Entries[0].Shadow;
            var card = Find<StackPanel>("LayerEffectProperties");
            var x = Find<NumericUpDown>("EffectOffsetX");
            x.Value = -3;
            Find<NumericUpDown>("EffectOffsetY").Value = 4;
            Find<NumericUpDown>("EffectOpacity").Value = 27;
            Pump();
            var shadow = layer.Effects!.Entries[1].Shadow!;
            Assert.Equal(5, shadow.Distance, 6);
            Assert.Equal(-3, shadow.Offset.X, 6);
            Assert.Equal(4, shadow.Offset.Y, 6);
            Assert.Equal(.27, shadow.Opacity, 6);
            Assert.Equal(first, layer.Effects.Entries[0].Shadow);
            Assert.Same(card, Find<StackPanel>("LayerEffectProperties"));
            Click("ShadowAdvanced");
            card.GetVisualDescendants().OfType<SliderField>().Single(c => c.Label == "Distance").Nudge(5);
            Pump();
            Assert.Equal(-6m, x.Value);
            Assert.Equal(8m, Find<NumericUpDown>("EffectOffsetY").Value);
            Click("InspectEffect0");
            Assert.Equal(0, editor.SelectedEffectIndex);
            x.Value = 55;
            Assert.Equal(first, layer.Effects!.Entries[0].Shadow);
            Click("RemoveLayerEffect0");
            Assert.Null(editor.SelectedEffect);
            Assert.Single(layer.Effects!.Entries);
            Assert.Equal(10, layer.Effects.Shadow!.Distance, 6);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<StackPanel>(), p => p.Name == "LayerEffectProperties");
        }
        finally { editor.MarkSaved("shadows.cmps"); window.Close(); }
    }

    [AvaloniaFact]
    public void Direct_gestures_keep_focus_style_links_and_target_across_undo_and_tabs()
    {
        var window = new MainWindow { Width = 1180, Height = 870 };
        var s = EditorSession.NewCanvas(320, 220, SKColors.SlateGray);
        var other = EditorSession.NewCanvas(200, 100, SKColors.White);
        void Pump() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        void Click(string name)
        {
            var button = Find<Button>(name);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        SliderField Size() => Find<StackPanel>("LayerEffectProperties").GetVisualDescendants()
            .OfType<SliderField>().Single(f => f.Label == "Size");
        try
        {
            window.Show();
            window.AddSession(s);
            var first = s.ActiveLayer!;
            s.AddBlankLayer();
            var second = s.ActiveLayer!;
            s.SelectLayer(first.Id);
            s.AddEffect(first, LayerEffectKind.Stroke);
            var style = s.CreateLayerStyle(first, LayerStyleKind.Appearance, "Outline")!;
            Pump();
            var slider = Size();
            var step = s.History.Count;
            var track = slider.TrackBounds;
            Point At(double t) => slider.TranslatePoint(new Point(track.Left + track.Width * t, track.Center.Y), window)!.Value;
            window.MouseDown(At(.4), MouseButton.Left);
            window.MouseMove(At(.6), RawInputModifiers.LeftMouseButton);
            window.MouseMove(At(.8), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(.8), MouseButton.Left);
            Pump();
            Assert.Equal(step + 1, s.History.Count);
            Assert.Same(slider, Size());
            Assert.True(slider.IsKeyboardFocusWithin);
            var changed = first.Effects!.Stroke!.Size;
            Assert.True(changed > 10);
            Assert.True(s.StyleOverrides(first, LayerStyleKind.Appearance).HasFlag(StyleFields.EffectStroke));
            s.Undo();
            Pump();
            Assert.Equal(4, Size().Value);
            s.Redo();
            Pump();
            Assert.Equal(changed, Size().Value);
            Assert.Equal(style.Id, s.LinkedStyle(s.ActiveLayer!, LayerStyleKind.Appearance)!.Id);
            Find<CheckBox>("EffectEnabled").IsChecked = false;
            Pump();
            Assert.False(s.ActiveLayer!.Effects!.Stroke!.Enabled);
            Click("ResetEffect");
            Assert.False(s.ActiveLayer.Effects.Stroke.Enabled);
            Assert.Equal(4, Size().Value);
            s.Undo();
            Pump();
            Assert.Equal(changed, Size().Value);
            var old = Size();
            window.SelectTool(Tool.Brush);
            Assert.Equal(Tool.Brush, s.Tool);
            window.AddSession(other);
            other.AddEffect(other.ActiveLayer!, LayerEffectKind.Stroke);
            old.Nudge(5);
            Assert.Equal(4, other.ActiveLayer!.Effects!.Stroke!.Size);
            window.AddSession(s);
            Pump();
            Assert.Equal(changed, Size().Value);
            var stale = Size();
            s.SelectLayer(second.Id);
            stale.Nudge(-1);
            Assert.Null(s.SelectedEffect);
            Assert.Null(s.ActiveLayer!.Effects);
            Assert.Equal(changed, s.Document.Find(first.Id)!.Effects!.Stroke!.Size);
            s.SelectLayer(first.Id);
            s.SelectEffect(s.ActiveLayer!, LayerEffectKind.Stroke);
            s.NotifyLayersChanged();
            Pump();
            Click("BackToLayer");
            Assert.Null(s.SelectedEffect);
            Assert.NotNull(Find<StackPanel>("ObjectProperties"));
            s.SelectEffect(s.ActiveLayer!, LayerEffectKind.Stroke);
            s.NotifyLayersChanged();
            Pump();
            Click("RemoveEffect");
            Assert.Null(s.SelectedEffect);
            Assert.Null(s.ActiveLayer!.Effects);
            s.Undo();
            Assert.Equal(changed, s.ActiveLayer!.Effects!.Stroke!.Size);
            s.SelectEffect(s.ActiveLayer, LayerEffectKind.Stroke);
            s.NotifyLayersChanged();
            Pump();
            var beforeMask = Size();
            s.AddMask(s.ActiveLayer!);
            Pump();
            Assert.Null(s.SelectedEffect);
            Assert.False(s.CanAddEffect);
            beforeMask.Nudge(-1);
            Assert.Equal(changed, s.ActiveLayer!.Effects!.Stroke!.Size);
            s.EditRgbChannels();
            s.SelectLayer(second.Id, extend: true);
            Assert.False(s.CanAddEffect);
        }
        finally
        {
            s.MarkSaved("effects.cmps");
            other.MarkSaved("other.cmps");
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Effect_rows_select_edit_and_delete()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(800, 500, SKColors.White);
        window.AddSession(session);
        var box = Rendering.Pixels.NewColor(260, 160);
        using (var canvas = new SKCanvas(box))
        using (var paint = new SKPaint { Color = new SKColor(0xFF, 0x8A, 0x3D), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(0, 0, 260, 160), 30, 30, paint);
        var layer = session.AddImageLayer("Card", box);
        session.Background = new SKColor(0x20, 0x60, 0xC0);
        session.AddEffect(layer, LayerEffectKind.DropShadow);
        session.AddEffect(layer, LayerEffectKind.Stroke);
        session.AddEffect(layer, LayerEffectKind.OuterGlow);
        session.SetEffects(layer, layer.Effects! with
        {
            Shadow = layer.Effects.Shadow! with { Distance = 18, Blur = 24, Opacity = 0.6 }, Stroke = layer.Effects.Stroke! with { Size = 8 },
            OuterGlow = layer.Effects.OuterGlow! with { Size = 30, Color = 0xFFFFD040 }
        });
        Dispatcher.UIThread.RunJobs();
        Screenshots.Save(window, "22-layer-effects");

        var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
        var rows = panel.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is ValueTuple<Layer, LayerEffectKind>).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(LayerEffectKind.DropShadow, ((ValueTuple<Layer, LayerEffectKind>)rows[^1].Tag!).Item2);
        var strokeRow = rows.Single(r => ((ValueTuple<Layer, LayerEffectKind>)r.Tag!).Item2 == LayerEffectKind.Stroke);
        var point = strokeRow.TranslatePoint(new Point(120, strokeRow.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((layer.Id, LayerEffectKind.Stroke), session.SelectedEffect);

        Assert.Empty(window.OwnedWindows);
        Assert.Null(PropertiesTest.Find(window));
        var editor = window.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Name == "LayerEffectProperties");
        Assert.False(session.IsInteracting);
        Assert.Empty(editor.GetVisualAncestors().OfType<DockGroup>());
        Assert.Contains(window.GetVisualDescendants().OfType<StackPanel>(), p => p.Name == "ObjectProperties" && p.IsEffectivelyVisible);
        Assert.Contains(editor.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Stroke");
        Screenshots.Save(window, "23-stroke-properties");
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(session.SelectedEffect);
        Assert.Equal(8, session.Document.Find(layer.Id)!.Effects!.Stroke!.Size);

        // Delete removes the highlighted effect rather than the layer.
        session.SelectedEffect = (layer.Id, LayerEffectKind.Stroke);
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(session.Document.Find(layer.Id)!.Effects!.Stroke);
        Assert.NotNull(session.Document.Find(layer.Id));
        Assert.Equal("Remove Stroke", session.History.UndoName);
    }

    [AvaloniaFact]
    public void Alt_dragging_an_effect_row_copies_it_to_another_layer()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(300, 200, SKColors.White);
        window.AddSession(session);
        var first = session.AddImageLayer("first", Rendering.Pixels.NewColor(40, 40), new SKPoint(60, 60));
        var second = session.AddImageLayer("second", Rendering.Pixels.NewColor(40, 40), new SKPoint(200, 100));
        session.AddEffect(first, LayerEffectKind.ColorOverlay);
        Dispatcher.UIThread.RunJobs();
        var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
        var effectRow = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is ValueTuple<Layer, LayerEffectKind>);
        var targetRow = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Tag == second);
        var from = effectRow.TranslatePoint(new Point(120, effectRow.Bounds.Height / 2), window)!.Value;
        var to = targetRow.TranslatePoint(new Point(120, targetRow.Bounds.Height / 2), window)!.Value;
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.Alt);
        window.MouseMove(new Point(from.X, (from.Y + to.Y) / 2), RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
        window.MouseMove(to, RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(session.Document.Find(second.Id)!.Effects?.ColorOverlay);
        Assert.Equal("Copy Color Overlay", session.History.UndoName);
    }
}
