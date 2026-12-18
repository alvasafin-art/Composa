using Avalonia;
using Avalonia.Automation;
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

public class EditorInteractionTests
{
    [AvaloniaFact]
    public void Old_profile_cannot_hide_a_redo_binding() => Run((w, s) =>
    {
        w.Settings.Shortcuts["Hand tool"] = "Ctrl+Y";
        w.ReloadAutomation();
        Press(w, PhysicalKey.H);
        Assert.Equal(Tool.Hand, s.Tool);
    });

    [AvaloniaFact]
    public void Mixed_layers_and_solo_fit_the_narrow_panel()
    {
        var app = Assert.IsType<App>(Application.Current);
        var language = Locale.Language;
        var oldTheme = app.CurrentTheme;
        try
        {
            foreach (var theme in Enum.GetValues<EditorTheme>())
                foreach (var lang in new[] { "en", "ru" })
                {
                    Locale.Language = lang;
                    app.ApplyTheme(theme);
                    var s = EditorSession.NewCanvas(120, 80, SKColors.Gold);
                    var original = s.ActiveLayer!;
                    s.Rename(original, new string('X', 90));
                    var second = s.AddBlankLayer();
                    s.SetOpacity(second, .5);
                    s.SetBlend(second, BlendMode.Multiply);
                    s.SelectLayer(original.Id, extend: true);
                    s.SoloLayerId = original.Id;
                    var panel = new LayersPanel { Session = s };
                    var w = new Window { Width = 296, Height = 260, Content = panel };
                    w.Show();
                    try
                    {
                        Pump();
                        var exit = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ExitSolo");
                        Assert.True(exit.IsEffectivelyVisible);
                        Assert.InRange(exit.TranslatePoint(new Point(exit.Bounds.Width, 0), w)!.Value.X, 0, w.Width);
                        Assert.Null(panel.GetVisualDescendants().OfType<NumericUpDown>().Single().Value);
                        Assert.Equal(-1, Blend(w).SelectedIndex);
                        Assert.True(Screenshots.Save(w, $"ux-layers-{theme}-{lang}"));
                    }
                    finally { w.Close(); }
                }
        }
        finally { Locale.Language = language; app.ApplyTheme(oldTheme); }
    }

    static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
    static void Click(Window w, Control c, RawInputModifiers key = RawInputModifiers.None)
    {
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), w)!.Value;
        w.MouseDown(p, MouseButton.Left, key);
        w.MouseUp(p, MouseButton.Left, key);
        Pump();
    }
    static void Press(Window w, PhysicalKey k, RawInputModifiers m = RawInputModifiers.None)
    {
        w.KeyPressQwerty(k, m);
        Pump();
    }
    static LayersPanel Panel(Window w) => w.GetVisualDescendants().OfType<LayersPanel>().Single();
    static Button Mask(Window w) => Panel(w).GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == Locale.T("Add layer mask (Alt: hide all)"));
    static void Run(Action<MainWindow, EditorSession> check, string lang = "en")
    {
        Locale.Language = lang;
        var w = new MainWindow { Width = 1240, Height = 820 };
        w.Settings.Language = lang;
        w.Show();
        var s = EditorSession.NewCanvas(320, 220, SKColors.CadetBlue);
        w.AddSession(s);
        w.SelectTool(Tool.Move);
        Pump();
        try { check(w, s); }
        finally
        {
            foreach (var d in w.OwnedWindows.ToArray()) d.Close(false);
            s.MarkSaved("ux.cmps");
            w.Close();
            Pump();
            Locale.Language = "en";
        }
    }

    [AvaloniaFact]
    public void Shift_backspace_opens_fill_and_never_deletes_a_layer() => Run((w, s) =>
    {
        s.SelectRect(new SKRect(10, 10, 80, 80));
        Pump();
        Assert.True(s.CanEditPixels);
        var before = s.ActiveLayer!.Pixels!.GetPixel(35, 35);
        Press(w, PhysicalKey.Backspace, RawInputModifiers.Shift);
        var fill = Assert.Single(w.OwnedWindows);
        Assert.True(s.IsPreviewing);
        fill.Close(false);
        Pump();
        Assert.Equal(before, s.ActiveLayer!.Pixels!.GetPixel(35, 35));
        s.Deselect();
        s.AddBlankLayer();
        Pump();
        var n = s.Document.Layers.Count;
        Press(w, PhysicalKey.Backspace, RawInputModifiers.Shift);
        Assert.Equal(n, s.Document.Layers.Count);
    }, "ru");

    [AvaloniaFact]
    public void Alt_creates_a_black_mask_and_click_creates_white() => Run((w, s) =>
    {
        var b = Mask(w);
        Assert.Null(s.Selection);
        Click(w, b, RawInputModifiers.Alt);
        var v = s.ActiveLayer!.Mask!.GetPixel(4, 4).Alpha;
        Assert.Equal(0, v);
        s.Undo();
        Pump();
        Click(w, b);
        Assert.Equal(255, s.ActiveLayer!.Mask!.GetPixel(4, 4).Alpha);
    }, "ru");

    [AvaloniaFact]
    public void Black_mask_menu_preserves_the_selection() => Run((w, s) =>
    {
        s.SelectRect(new SKRect(10, 10, 80, 80));
        Pump();
        var row = Panel(w).GetVisualDescendants().OfType<Border>().Single(b => b.Tag == s.ActiveLayer);
        var pt = row.TranslatePoint(new Point(110, row.Bounds.Height / 2), w)!.Value;
        w.MouseMove(pt);
        w.MouseDown(pt, MouseButton.Right);
        w.MouseUp(pt, MouseButton.Right);
        Pump();
        var menu = w.GetVisualDescendants().OfType<MenuFlyoutPresenter>().Single();
        var more = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Other Actions"));
        more.IsSubMenuOpen = true;
        Pump();
        var black = more.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Add Black Mask"));
        Assert.True(black.IsEnabled);
        black.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
        var m = s.ActiveLayer!.Mask!;
        Assert.Equal(0, m.GetPixel(40, 40).Alpha);
        Assert.Equal(0, m.GetPixel(100, 100).Alpha);
        Assert.NotNull(s.Selection);
    });

    [AvaloniaFact]
    public void Unchanged_opacity_keeps_redo_and_saved_state() => Run((w, s) =>
    {
        s.MarkSaved("test.cmps");
        s.AddBlankLayer();
        s.Undo();
        Pump();
        Assert.True(s.CanRedo);
        Assert.False(s.IsModified);
        var before = s.ActiveLayer!.Opacity;
        Press(w, PhysicalKey.Digit0);
        Assert.Equal(before, s.ActiveLayer.Opacity);
        Assert.False(s.IsModified);
        Assert.True(s.CanRedo);
    });
    static ComboBox Blend(Window w) => Panel(w).GetVisualDescendants().OfType<ComboBox>().Single(c => c.Items.OfType<ComboBoxItem>().Any());

    [AvaloniaFact]
    public void Blend_and_opacity_edit_both_layers_in_one_undo_each() => Run((w, s) =>
    {
        var a = s.ActiveLayer!;
        var b = s.AddBlankLayer();
        s.SelectLayer(a.Id, extend: true);
        Pump();
        Assert.Equal(2, s.SelectedRoots().Count);
        var blend = Blend(w);
        var mark = s.History.Count;
        blend.SelectedItem = blend.Items.OfType<ComboBoxItem>().Single(x => Equals(x.Content, Locale.T("Multiply")));
        Pump();
        Assert.All(s.Document.Layers, l => Assert.Equal(BlendMode.Multiply, l.Blend));
        Assert.Equal(1, s.History.Count - mark);
        s.Undo();
        Pump();
        Assert.All(s.Document.Layers, l => Assert.Equal(BlendMode.Normal, l.Blend));
        s.Redo();
        Pump();
        var num = Panel(w).GetVisualDescendants().OfType<NumericUpDown>().Single(x => x.Name == "LayerOpacity");
        num.Value = 42;
        Pump();
        Assert.All(s.Document.Layers, l => Assert.Equal(.42, l.Opacity));
        s.Undo();
        Pump();
        Assert.All(s.Document.Layers, l => Assert.Equal(1, l.Opacity));
    }, "ru");

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Property_arrows_do_not_move_the_layer(bool slider) => Run((w, s) =>
    {
        Control c = slider ? Panel(w).GetVisualDescendants().OfType<Slider>().Single() : Blend(w);
        Assert.True(c.Focus());
        Pump();
        Assert.True(c.IsKeyboardFocusWithin);
        var x = s.ActiveLayer!.Transform.X;
        Press(w, PhysicalKey.ArrowLeft);
        Assert.Equal(x, s.ActiveLayer.Transform.X);
    });

    [AvaloniaFact]
    public void Shortcut_search_matches_Russian_and_English() => Run((w, s) =>
    {
        Press(w, PhysicalKey.F1);
        var d = w.OwnedWindows.Single();
        var q = d.GetVisualDescendants().OfType<TextBox>().First();
        int UndoRows() => d.GetVisualDescendants().OfType<Button>().Count(x => Equals(x.Content, "Ctrl+Z"));
        q.Text = "Undo";
        Pump();
        var en = UndoRows();
        q.Text = "Отменить";
        Pump();
        var ru = UndoRows();
        Assert.True(en > 0);
        Assert.Equal(1, ru);
        Assert.Contains(d.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Отменить");
    }, "ru");

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rebinding_checks_hidden_keys_and_updates_tooltips(bool conflict) => Run((w, s) =>
    {
        Press(w, PhysicalKey.F1);
        var d = w.OwnedWindows.Single();
        var q = d.GetVisualDescendants().OfType<TextBox>().First();
        q.Text = "Hand tool";
        Pump();
        var record = d.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "H"));
        Click(d, record);
        void Gesture(Window target) => Press(target, conflict ? PhysicalKey.Y : PhysicalKey.K, conflict ? RawInputModifiers.Control : RawInputModifiers.None);
        Gesture(d);
        var save = d.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save"));
        if (conflict)
        {
            Assert.False(save.IsEffectivelyEnabled);
            return;
        }
        Assert.True(save.IsEffectivelyEnabled);
        Click(d, save);
        Assert.Empty(w.OwnedWindows);
        s.AddBlankLayer();
        s.Undo();
        Pump();
        Assert.True(s.CanRedo);
        Gesture(w);
        var tips = w.GetVisualDescendants().OfType<ToolButton>().Select(b => (ToolTip.GetTip(b) as ToolTip)?.Content as string);
        var tip = tips.FirstOrDefault(t => t?.StartsWith("Hand") == true);
        Assert.Equal(Tool.Hand, s.Tool);
        Assert.Single(s.Document.Layers);
        Assert.Contains("(K)", tip);
    });

    [AvaloniaTheory]
    [InlineData("Alt")]
    [InlineData("Click")]
    [InlineData("Fill")]
    public void Pen_keeps_the_anchor_and_respects_fill_shortcuts(string mode) => Run((w, s) =>
    {
        w.SelectTool(Tool.Pen);
        Pump();
        Point At(float x, float y) => w.Canvas.TranslatePoint(w.Canvas.ToScreen(new SKPoint(x, y)), w)!.Value;
        void Node(float x, float y, RawInputModifiers m = RawInputModifiers.None)
        {
            w.MouseDown(At(x, y), MouseButton.Left, m);
            w.MouseUp(At(x, y), MouseButton.Left, m);
        }
        Node(30, 160);
        w.MouseDown(At(130, 70), MouseButton.Left);
        w.MouseMove(At(165, 50), RawInputModifiers.LeftMouseButton);
        w.MouseUp(At(165, 50), MouseButton.Left);
        w.MouseMove(At(130, 70));
        Pump();
        if (mode == "Alt")
        {
            Press(w, PhysicalKey.AltLeft, RawInputModifiers.Alt);
            w.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);
            Pump();
        }
        if (mode == "Click") Node(130, 70, RawInputModifiers.Alt);
        if (mode == "Fill")
        {
            Assert.True(s.CanFill);
            Press(w, PhysicalKey.Backspace, RawInputModifiers.Control);
        }
        Node(265, 150);
        w.Canvas.FinishPen();
        Pump();
        var nodes = s.ActiveLayer!.Shape!.Path!.Nodes;
        var n = nodes[1];
        Assert.Equal(3, nodes.Length);
        if (mode != "Fill") Assert.Equal(n.X, n.OutX);
        else Assert.Equal(s.Background, s.Document.Layers[0].Pixels!.GetPixel(4, 4));
    });

    [AvaloniaFact]
    public void Mockup_protects_the_original_from_both_delete_keys() => Run((w, s) =>
    {
        var design = s.AddImageLayer("Artwork", EditorSession.NewCanvas(120, 80, SKColors.Gold).ActiveLayer!.Pixels!, fit: false);
        Pump();
        var panel = Panel(w);
        Assert.NotNull(w.StartSmartMockup(design));
        Pump();
        Assert.False(panel.IsEnabled);
        w.Canvas.Focus();
        Pump();
        Press(w, PhysicalKey.Delete);
        var afterDelete = s.Document.Layers.Count;
        Press(w, PhysicalKey.Backspace);
        var afterBack = s.Document.Layers.Count;
        Press(w, PhysicalKey.Escape);
        Assert.Equal(2, afterDelete);
        Assert.Equal(2, afterBack);
        Assert.NotNull(s.Document.Find(design.Id));
    });

    [AvaloniaFact]
    public void Direction_pad_owns_arrows_during_scene_light() => Run((w, s) =>
    {
        var draft = w.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false, newLight: true)!;
        Pump();
        var pad = w.GetVisualDescendants().OfType<LightDirectionPad>().Single();
        Click(w, pad);
        Assert.True(pad.IsFocused);
        int changed = 0;
        pad.Changed += (_, _) => changed++;
        var x = s.ActiveLayer!.Transform.X;
        Press(w, PhysicalKey.ArrowRight);
        Press(w, PhysicalKey.Escape);
        Assert.True(changed > 0);
        Assert.True(draft.IsCurrent);
        Assert.Equal(x, s.ActiveLayer!.Transform.X);
    });

    [AvaloniaFact]
    public void Tab_leaves_mask_button() => Run((w, s) =>
    {
        var b = Mask(w);
        Assert.True(b.Focus());
        Pump();
        Assert.True(b.IsFocused);
        Press(w, PhysicalKey.Tab);
        Assert.False(b.IsFocused);
    });

    [AvaloniaFact]
    public void Warp_menu_and_keyboard_use_local_history() => Run((w, s) =>
    {
        s.Rename(s.ActiveLayer!, "Test");
        w.Canvas.StartWarp();
        Pump();
        var initial = s.WarpEdit!.Mesh;
        w.Canvas.ChangeWarpGrid(4, 4);
        Pump();
        Assert.False(initial.Equals(s.WarpEdit!.Mesh));
        var edit = w.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>().Single(x => x.Items.OfType<MenuItem>().Any(i => i.Header?.ToString()?.StartsWith("Undo") == true));
        edit.IsSubMenuOpen = true;
        Pump();
        var undo = edit.Items.OfType<MenuItem>().First(i => i.Header?.ToString()?.StartsWith("Undo") == true);
        Assert.True(undo.IsEnabled);
        Assert.Equal("Undo Warp Change", undo.Header);
        undo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        edit.IsSubMenuOpen = false;
        Pump();
        Assert.True(initial.Equals(s.WarpEdit.Mesh));
        w.Canvas.Focus();
        Press(w, PhysicalKey.Y, RawInputModifiers.Control);
        Assert.False(initial.Equals(s.WarpEdit.Mesh));
        w.Canvas.FinishWarp(false);
    });

    [AvaloniaFact]
    public void Comparison_button_holds_original_with_space_or_mouse() => Run((w, s) =>
    {
        var g = Layer.Group("Variants");
        g.Tags.Add("ai-variants");
        g.Children.Add(Layer.Raster("1", EditorSession.NewCanvas(320, 220, SKColors.Gold).ActiveLayer!.Pixels!));
        g.Children.Add(Layer.Raster("2", EditorSession.NewCanvas(320, 220, SKColors.Red).ActiveLayer!.Pixels!));
        g.Children[1].Visible = false;
        s.Document.Layers.Add(g);
        s.SelectLayer(g.Id);
        s.NotifyLayersChanged();
        Pump();
        var eye = w.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Hold to compare with the original");
        Assert.True(eye.Focus());
        Pump();
        SKColor Read()
        {
            using var px = Composa.Rendering.Pixels.NewColor(320, 220);
            s.RenderView(px, s.Document.Bounds, new Composa.Rendering.RenderView(1, SKPoint.Empty));
            return px.GetPixel(5, 5);
        }
        var before = Read();
        Press(w, PhysicalKey.Space);
        var during = Read();
        w.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Pump();
        var pt = eye.TranslatePoint(new Point(eye.Bounds.Width / 2, eye.Bounds.Height / 2), w)!.Value;
        w.MouseDown(pt, MouseButton.Left);
        Pump();
        var mouse = Read();
        w.MouseUp(pt, MouseButton.Left);
        Pump();
        Assert.Equal(mouse, during);
        Assert.NotEqual(before, mouse);
        Assert.Equal(before, Read());
    });

    [AvaloniaFact]
    public void Clear_names_the_mask_it_will_delete() => Run((w, s) =>
    {
        s.AddMask(s.ActiveLayer!, hideAll: true);
        Pump();
        Assert.True(s.IsEditingMask);
        Assert.Null(s.Selection);
        var clear = w.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>().SelectMany(x => x.Items.OfType<MenuItem>()).Single(i => Equals(i.Header, "Clear"));
        ((MenuItem)clear.Parent!).IsSubMenuOpen = true;
        Pump();
        Assert.Equal("Delete Mask", clear.Header);
        Assert.True(clear.IsEnabled);
        clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
        Assert.Null(s.ActiveLayer!.Mask);
    });

    [AvaloniaFact]
    public void Layer_search_is_local_to_each_document() => Run((w, s) =>
    {
        var panel = Panel(w);
        var q = panel.GetVisualDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == "Find layers / #tag");
        s.Rename(s.ActiveLayer!, "Top logo");
        q.Text = "logo";
        Pump();
        var other = EditorSession.NewCanvas(120, 80, SKColors.White);
        w.AddSession(other);
        Pump();
        var rows = Panel(w).GetVisualDescendants().OfType<Border>().Count(b => b.Tag is Layer && b.IsEffectivelyVisible);
        Assert.Equal(1, rows);
        Assert.True(string.IsNullOrEmpty(q.Text));
        panel.Session = s;
        Pump();
        Assert.Equal("logo", q.Text);
        panel.Session = other;
        q.Text = "absent";
        Pump();
        var reset = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ResetEmptyLayerFilter");
        Assert.True(reset.IsEffectivelyVisible);
        Click(w, reset);
        Assert.True(string.IsNullOrEmpty(q.Text));
    });

    private static Point HoverVisibilityButton(MainWindow window, Border row)
    {
        window.MouseMove(row.TranslatePoint(new Rect(row.Bounds.Size).Center, window)!.Value);
        Pump();
        var eye = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LayerVisibilityAction");
        Assert.True(eye.IsEffectivelyVisible);
        return eye.TranslatePoint(new Rect(eye.Bounds.Size).Center, window)!.Value;
    }

    [AvaloniaFact]
    public void One_visibility_swipe_takes_one_undo() => Run((w, s) =>
    {
        s.AddBlankLayer();
        s.AddBlankLayer();
        Pump();
        var start = s.History.Count;
        Border Row(int index) => Panel(w).GetVisualDescendants().OfType<Border>().Single(b => b.Tag == s.Document.Layers[index]);
        var startPoint = HoverVisibilityButton(w, Row(2));
        Point Eye(int index)
        {
            var row = Row(index);
            return new Point(startPoint.X, row.TranslatePoint(new Rect(row.Bounds.Size).Center, w)!.Value.Y);
        }
        w.MouseDown(startPoint, MouseButton.Left);
        Pump();
        w.MouseMove(Eye(1), RawInputModifiers.LeftMouseButton);
        Pump();
        w.MouseMove(Eye(0), RawInputModifiers.LeftMouseButton);
        w.MouseUp(Eye(0), MouseButton.Left);
        Pump();
        var steps = s.History.Count - start;
        var invisible = s.Document.Layers.Count(l => !l.Visible);
        s.Undo();
        Pump();
        Assert.Equal(3, invisible);
        Assert.Equal(1, steps);
        Assert.All(s.Document.Layers, l => Assert.True(l.Visible));
    });

    [AvaloniaFact]
    public void Depth_has_one_right_aligned_apply_button_that_waits_for_analysis() => Run((w, s) =>
    {
        var draft = w.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false, newLight: true)!;
        Pump();
        Button B(string name) => w.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        var top = B("DepthApply");
        Assert.True(top.IsEffectivelyVisible);
        Assert.False(top.IsEffectivelyEnabled);
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Button>(), b => b.Name is "DepthApplyProperties" or "DepthCancelProperties");
        Assert.InRange(w.ClientSize.Width - top.TranslatePoint(new Point(top.Bounds.Width, 0), w)!.Value.X, 0, 20);
        Click(w, top);
        Assert.True(B("DepthCancel").IsEffectivelyVisible);
        Click(w, B("DepthCancel"));
    });

    [AvaloniaFact]
    public void Isolated_preview_has_a_visible_exit() => Run((w, s) =>
    {
        var original = s.ActiveLayer!;
        var cover = s.AddImageLayer("Cover", EditorSession.NewCanvas(320, 220, SKColors.Gold).ActiveLayer!.Pixels!, fit: false);
        Pump();
        var row = Panel(w).GetVisualDescendants().OfType<Border>().Single(b => b.Tag == original);
        var pt = HoverVisibilityButton(w, row);
        w.MouseDown(pt, MouseButton.Left, RawInputModifiers.Alt);
        w.MouseUp(pt, MouseButton.Left, RawInputModifiers.Alt);
        Pump();
        Assert.Equal(original.Id, s.SoloLayerId);
        using var view = Composa.Rendering.Pixels.NewColor(320, 220);
        s.RenderView(view, s.Document.Bounds, new Composa.Rendering.RenderView(1, SKPoint.Empty));
        using var flattened = s.Flatten();
        Assert.NotEqual(view.GetPixel(160, 110), flattened.GetPixel(160, 110));
        var exit = Panel(w).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ExitSolo");
        Assert.True(exit.IsEffectivelyVisible);
        Click(w, exit);
        Assert.Null(s.SoloLayerId);
        Assert.False(exit.IsEffectivelyVisible);
    }, "ru");

    [AvaloniaFact]
    public void Locked_pixels_disable_both_mask_actions() => Run((w, s) =>
    {
        s.SetLayerLocks(s.ActiveLayer!, LayerLocks.All);
        Pump();
        var mark = s.History.Count;
        var b = Mask(w);
        Assert.False(b.IsEffectivelyEnabled);
        var parent = w.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>().Single(x => x.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "Add Layer Mask")));
        parent.IsSubMenuOpen = true;
        Pump();
        var cmd = parent.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Add Layer Mask"));
        Assert.False(cmd.IsEnabled);
        cmd.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        parent.IsSubMenuOpen = false;
        Pump();
        Assert.Null(s.ActiveLayer!.Mask);
        Assert.Equal(mark, s.History.Count);
    });
}
