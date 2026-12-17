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

public class LayersPanelInputTests
{
    private readonly MainWindow window;
    private readonly EditorSession session;
    private readonly LayersPanel panel;

    public LayersPanelInputTests()
    {
        window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        session = EditorSession.NewCanvas(300, 200, SKColors.White);
        window.AddSession(session);
        for (var i = 0; i < 3; i++) session.AddBlankLayer();
        Dispatcher.UIThread.RunJobs();
        panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
    }

    /// <summary>Rows top to bottom, as shown.</summary>
    private List<Border> Rows() => panel.GetVisualDescendants().OfType<Border>().Where(row => row.Tag is Layer)
        .OrderBy(row => row.TranslatePoint(default, panel)!.Value.Y).ToList();

    private Point Center(Border row, double x) => row.TranslatePoint(new Point(x, row.Bounds.Height / 2), window)!.Value;

    /// <summary>Rows are rebuilt when the selection changes, so the point is taken before the press.</summary>
    private void Click(Border row, double x, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var point = Center(row, x);
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Clicking_selects_and_ctrl_click_extends()
    {
        var rows = Rows();
        Assert.Equal(4, rows.Count);
        Click(rows[2], 150);
        Assert.Equal(((Layer)rows[2].Tag!).Id, session.Document.ActiveLayerId);
        Click(Rows()[0], 150, RawInputModifiers.Control);
        Assert.Equal(2, session.Document.SelectedLayerIds.Count);
    }

    [AvaloniaFact]
    public void Ctrl_click_on_the_pixel_thumbnail_loads_transformed_alpha()
    {
        var pixels = Composa.Rendering.Pixels.NewColor(20, 20);
        pixels.SetPixel(5, 4, SKColors.Red);
        var maskSource = session.AddImageLayer("Subject", pixels, new SKPoint(90, 65));
        var active = session.AddBlankLayer();
        Dispatcher.UIThread.RunJobs();
        var row = Assert.Single(Rows(), row => ReferenceEquals(row.Tag, maskSource));
        var thumb = Assert.Single(row.GetVisualDescendants().OfType<Image>());
        var point = thumb.TranslatePoint(new Rect(thumb.Bounds.Size).Center, window)!.Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Assert.Equal(active.Id, session.Document.ActiveLayerId);
        var selection = Assert.IsType<SKBitmap>(session.Selection);
        Assert.Equal(new SKRectI(85, 59, 86, 60), Composa.Selections.SelectionMask.Bounds(selection));
    }

    [AvaloniaFact]
    public void Control_clicking_nested_pixels_expands_their_parents_and_scrolls_the_layer_into_view()
    {
        var image = Composa.Rendering.Pixels.NewColor(40, 40);
        image.Erase(SKColors.Red);
        var child = Layer.Raster("Nested subject", image, 50, 40);
        var inner = Layer.Group("Inner");
        var outer = Layer.Group("Outer");
        inner.Children.Add(child);
        outer.Children.Add(inner);
        outer.Collapsed = inner.Collapsed = true;
        session.Document.Layers.Insert(1, outer);
        for (int i = 0; i < 50; i++) session.Document.Layers.Add(Layer.Group("Empty " + i));
        session.Document.SetActive(session.Document.Layers[^1].Id);
        session.NotifyLayersChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(Rows(), row => row.Tag is Layer layer && layer.Id == child.Id);

        var point = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(60, 50)), window)!.Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(child.Id, session.Document.ActiveLayerId);
        Assert.False(session.Document.Find(outer.Id)!.Collapsed);
        Assert.False(session.Document.Find(inner.Id)!.Collapsed);
        var row = Assert.Single(Rows(), row => row.Tag is Layer layer && layer.Id == child.Id);
        var viewport = row.FindAncestorOfType<ScrollViewer>()!;
        var top = row.TranslatePoint(default, viewport)!.Value.Y;
        Assert.InRange(top + row.Bounds.Height / 2, 0, viewport.Bounds.Height);
    }

    [AvaloniaFact]
    public void Hover_reveals_lock_and_visibility_on_the_right_without_selecting_the_layer()
    {
        var row = Rows()[1];
        var id = ((Layer)row.Tag!).Id;
        var active = session.Document.ActiveLayerId;
        window.MouseMove(Center(row, 86));
        PumpLayout();
        Button Action(string name) => row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        var toggle = Action("LayerLockAction");
        var hide = Action("LayerVisibilityAction");
        Assert.True(toggle.IsEffectivelyVisible && hide.IsEffectivelyVisible);
        var lockX = toggle.TranslatePoint(new Point(14, 14), row)!.Value.X;
        Assert.InRange(lockX, row.Bounds.Width - 60, row.Bounds.Width - 32);
        Click(row, lockX);
        PumpLayout();
        Assert.Equal(LayerLocks.All, session.Document.Find(id)!.Locks);
        Assert.Equal(active, session.Document.ActiveLayerId);
        session.Undo();
        Assert.Equal(LayerLocks.None, session.Document.Find(id)!.Locks);
    }

    [AvaloniaFact]
    public void Swiping_down_the_eye_column_hides_each_layer_passed()
    {
        var rows = Rows();
        var x = rows[0].Bounds.Width - 22;
        window.MouseMove(Center(rows[0], x));
        Dispatcher.UIThread.RunJobs();
        window.MouseDown(Center(rows[0], x), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        for (var i = 1; i < 3; i++)
        {
            window.MouseMove(Center(Rows()[i], x), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
        }
        window.MouseUp(Center(Rows()[2], x), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var layers = Rows().Select(r => (Layer)r.Tag!).ToList();
        Assert.Equal([false, false, false, true], layers.Select(l => l.Visible));
        // After the swipe ended, merely hovering changes nothing.
        window.MouseMove(Center(Rows()[3], x));
        Assert.True(((Layer)Rows()[3].Tag!).Visible);
    }

    [AvaloniaFact]
    public void Dragging_a_row_reorders_layers()
    {
        var rows = Rows();
        var top = (Layer)rows[0].Tag!;
        window.MouseDown(Center(rows[0], 150), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var target = Rows()[2];
        var below = target.TranslatePoint(new Point(150, target.Bounds.Height - 4), window)!.Value;
        window.MouseMove(Center(Rows()[1], 150), RawInputModifiers.LeftMouseButton);
        window.MouseMove(below, RawInputModifiers.LeftMouseButton);
        window.MouseUp(below, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, session.Document.Layers.IndexOf(top)); // Was index 3 (top); now just above the background.
        Assert.Equal("Reorder Layers", session.History.UndoName);
    }

    [AvaloniaFact]
    public void Large_stack_realizes_the_viewport_and_keeps_unchanged_rows_across_edit_and_undo()
    {
        for (var i = 0; i < 300; i++)
            session.Document.Layers.Add(Layer.Raster($"Raster {i}", Composa.Rendering.Pixels.NewColor(4, 4)));
        session.NotifyLayersChanged();
        PumpLayout();
        Assert.InRange(Rows().Count, 2, 60);
        var top = session.Document.Layers[^1];
        var same = Rows().Single(row => row.Tag == top);
        var other = session.Document.Layers[^2];
        session.Rename(other, "Sky");
        PumpLayout();
        Assert.Same(same, Rows().Single(row => row.Tag == top));

        session.Undo(); PumpLayout();
        var restored = session.Document.Find(top.Id)!;
        Assert.NotSame(top, restored);
        Assert.Same(same, Rows().Single(row => row.Tag == restored));
        window.MouseMove(Center(same, same.Bounds.Width - 22)); PumpLayout();
        Click(same, same.Bounds.Width - 22);
        PumpLayout();
        Assert.Same(same, Rows().Single(row => row.Tag == restored));
        Assert.False(restored.Visible);
        Assert.True(top.Visible);

        var bottom = session.Document.Layers[0];
        session.Rename(bottom, "Offscreen update");
        var scroll = Rows()[0].GetVisualAncestors().OfType<ScrollViewer>().First();
        scroll.ScrollToEnd();
        PumpLayout();
        var revealed = Rows().Single(row => row.Tag == bottom);
        Assert.Contains(revealed.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "Offscreen update");
        Assert.DoesNotContain(Rows(), row => row.Tag == restored);
        var offset = scroll.Offset.Y;
        session.NotifyLayersChanged(); PumpLayout();
        Assert.Equal(offset, scroll.Offset.Y);
        Assert.Same(revealed, Rows().Single(row => row.Tag == bottom));
    }

    [AvaloniaFact]
    public void Restoring_search_reuses_a_recent_row_and_respects_edits_made_while_hidden()
    {
        var layer = session.ActiveLayer!;
        var row = Rows().Single(item => item.Tag == layer);
        var query = panel.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Find layers / #tag");
        query.Text = "Background"; PumpLayout();
        Assert.DoesNotContain(Rows(), item => item.Tag == layer);
        query.Text = ""; PumpLayout();
        Assert.Same(row, Rows().Single(item => item.Tag == layer));

        query.Text = "Background"; PumpLayout();
        session.Rename(layer, "Retouched"); PumpLayout();
        query.Text = ""; PumpLayout();
        var updated = Rows().Single(item => item.Tag == layer);
        Assert.Contains(updated.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Retouched");
        window.MouseMove(Center(updated, updated.Bounds.Width - 22)); PumpLayout();
        Click(updated, updated.Bounds.Width - 22);
        Assert.False(layer.Visible);
    }

    [AvaloniaFact]
    public void Alt_dragging_an_unselected_effect_copies_it_to_the_drop_layer()
    {
        var source = session.Document.Layers[^1];
        var target = session.Document.Layers[^2];
        Assert.True(session.AddEffect(source, LayerEffectKind.Stroke));
        session.SelectLayer(target.Id);
        PumpLayout();
        var effectRow = panel.GetVisualDescendants().OfType<Border>()
            .Single(row => row.Tag is ValueTuple<Layer, LayerEffectKind> pair && pair.Item1 == source);
        window.MouseDown(Center(effectRow, 150), MouseButton.Left, RawInputModifiers.Alt);
        PumpLayout();
        var drop = Center(Rows().Single(row => row.Tag == target), 150);
        window.MouseMove(drop, RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
        window.MouseUp(drop, MouseButton.Left, RawInputModifiers.Alt);
        PumpLayout();
        Assert.NotNull(target.Effects?.Stroke);
        session.Undo();
        Assert.Null(session.Document.Find(target.Id)!.Effects?.Stroke);
        Assert.NotNull(session.Document.Find(source.Id)!.Effects?.Stroke);
    }

    private static void PumpLayout()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Double_click_renames_even_an_unselected_layer()
    {
        var row = Rows()[2];
        var layer = (Layer)row.Tag!;
        Click(row, 150);
        Click(Rows()[2], 150);
        var box = Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement());
        box.Text = "Sky";
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Sky", session.Document.Find(layer.Id)!.Name);
    }
}

public class LayerContextMenuTests
{
    [AvaloniaFact]
    public void The_row_menu_lists_the_layer_mask_and_visibility_actions_and_follows_the_layer()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var session = EditorSession.NewCanvas(300, 200, SKColors.White);
        window.AddSession(session);
        var layer = session.AddBlankLayer();
        Dispatcher.UIThread.RunJobs();
        var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
        List<MenuItem> OpenCommands(bool other = false)
        {
            var row = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Tag == layer);
            var menu = Assert.IsType<MenuFlyout>(row.ContextFlyout);
            Assert.Empty(menu.Items);
            menu.ShowAt(row);
            var items = other ? menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Other Actions")).Items : menu.Items;
            var result = items.OfType<MenuItem>().ToList();
            menu.Hide();
            return result;
        }
        List<string> Headers(bool other = false) => OpenCommands(other).Select(i => (string)i.Header!).ToList();
        MenuItem Item(string header, bool other = false) => OpenCommands(other).Single(i => (string)i.Header! == header);

        var headers = Headers();
        Assert.Equal(["Transform Layer", "Duplicate Layer", "Rename Layer…"], headers.Take(3));
        Assert.Contains("Create Clipping Mask", headers);
        Assert.Contains("Add Layer Mask", headers);
        Assert.Contains("Smart Mockup…", headers);
        Assert.Contains("Convert to Smart Object", headers);
        Assert.True(headers.IndexOf("Convert to Smart Object") < headers.IndexOf("Smart Mockup…"));
        Assert.Equal("Delete Layer", headers[^1]);
        Assert.DoesNotContain("Layer Effects", headers);
        var other = Headers(true);
        Assert.Contains("Group Selected Layers", other);
        Assert.Contains("Merge Down", other);
        Assert.Contains("Add Black Mask", other);
        Assert.Equal("Hide Layer", other[^1]);
        Assert.False(Item("Move Out of Folder", true).IsEnabled);

        session.AddMask(layer);
        session.SetVisible(layer, false);
        Dispatcher.UIThread.RunJobs();
        headers = Headers();
        Assert.Equal("Delete Mask", headers[^1]);
        Assert.Contains("Mask Properties…", headers);
        session.EditingMask = false;
        session.NotifyLayersChanged();
        Dispatcher.UIThread.RunJobs();
        headers = Headers();
        Assert.Equal("Delete Layer", headers[^1]);
        Assert.DoesNotContain("Add Layer Mask", headers);
        Assert.True(Item("Delete Mask", true).IsEnabled);
        Assert.Equal("Show Layer", Headers(true)[^1]);

        // Several selected: the menu says so, and Rename needs one layer.
        session.SelectLayer(session.Document.Layers[0].Id, extend: true);
        Dispatcher.UIThread.RunJobs();
        headers = Headers();
        Assert.Equal("Duplicate Layers", headers[1]);
        Assert.Equal("Delete Selected Layers", headers[^1]);
        Assert.DoesNotContain("Rename Layer…", headers);
    }
}
