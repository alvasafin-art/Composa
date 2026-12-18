using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.IO;
using Composa.IO.Psd;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class CanvasLayoutUiTests
{
    [AvaloniaFact]
    public async Task New_document_can_start_directly_with_an_artboard()
    {
        var app = (App)Application.Current!;
        var previousTheme = app.CurrentTheme;
        var previousLanguage = Locale.Language;
        var previousPersist = Settings.Persist;
        Settings.Persist = false;
        Locale.Language = "ru";
        var window = new MainWindow();
        app.ApplyTheme(EditorTheme.Classic);
        window.Show();
        try
        {
            var creation = CanvasDialogs.NewCanvas(window, SKColors.White, settings: window.Settings);
            var dialog = window.OwnedWindows.Single();
            var toggle = Find<EditorSwitch>(dialog, "NewCanvasArtboards");
            var view = dialog.GetVisualDescendants().OfType<NewCanvasView>().Single();
            Assert.False(view.Options.Artboards);
            Assert.Empty(view.Options.CreateSession().Artboards);
            toggle.IsChecked = true;
            Assert.True(view.Options.Artboards);
            Assert.True(Screenshots.Save(dialog, "workspace-new-artboards-ru"));
            dialog.Close(true);
            var chosen = Assert.IsType<NewCanvasOptions>(await creation);
            var session = chosen.CreateSession();
            var board = Assert.Single(session.Artboards);
            Assert.Equal(SKRectI.Create(0, 0, chosen.Width, chosen.Height), board.Bounds);
            Assert.Equal(chosen.Background, board.Background);
            Assert.NotEqual(board.BackgroundLayerId, session.ActiveLayer!.Id);
            Assert.False(session.IsModified);
            Assert.False(session.History.CanUndo);
            using var project = new MemoryStream();
            ProjectFile.Write(session.CaptureProject(), project);
            project.Position = 0;
            var native = Assert.Single(ProjectFile.Read(project).Artboards);
            Assert.Equal(board.Id, native.Id);
            Assert.Equal(board.Bounds, native.Bounds);
            Assert.Equal(board.Background, native.Background);
            using var psd = new MemoryStream();
            PsdExport.Write(session.CaptureProject(), psd);
            var photoshop = Assert.Single(PsdImport.Load(psd.ToArray()).ToDocument().Artboards);
            Assert.Equal(board.Name, photoshop.Name);
            Assert.Equal(board.Bounds, photoshop.Bounds);
            Assert.Equal(board.Background, photoshop.Background);
            Assert.Single(photoshop.Contents.Layers, layer => layer.Pixels != null && layer.Id != photoshop.BackgroundLayerId);
        }
        finally
        {
            window.Close();
            app.ApplyTheme(previousTheme);
            Locale.Language = previousLanguage;
            Settings.Persist = previousPersist;
        }
    }

    [AvaloniaFact]
    public void Resize_handle_snaps_to_a_hidden_layout_and_respects_the_snap_toggle()
    {
        var window = new MainWindow { Width = 1280, Height = 850 };
        window.Show();
        var session = EditorSession.NewCanvas(600, 400, SKColors.White);
        window.AddSession(session);
        var shape = session.AddShape(new SKRect(100, 100, 200, 200))!;
        window.SelectTool(Tool.Move);
        window.Canvas.ZoomTo(1);
        try
        {
            session.SetCanvasLayout(new CanvasLayout { Columns = new CanvasTracks() });
            session.View = session.View with { ShowCanvasLayout = false };
            Dispatcher.UIThread.RunJobs();
            DragRightHandle();
            Assert.Equal(312, shape.ControlBounds.Right, 3);
            Assert.Equal(100, shape.ControlBounds.Left, 3);
            Assert.Equal(shape.ControlBounds.Width, shape.ControlBounds.Height, 3);
            session.Undo();
            session.View = session.View with { SnapToCanvasLayout = false };
            Dispatcher.UIThread.RunJobs();
            DragRightHandle();
            Assert.Equal(308, session.Document.Find(shape.Id)!.ControlBounds.Right, 3);
        }
        finally { session.MarkSaved("document.cmps", session.History.CurrentId); window.Close(); }

        void DragRightHandle()
        {
            var from = At(200, 150);
            var to = At(308, 150);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, y)), window)!.Value;
    }

    [AvaloniaTheory]
    [InlineData(.5)]
    [InlineData(1)]
    [InlineData(2)]
    public void Layer_resize_snaps_in_screen_points_and_releases_the_smart_guide(double zoom)
    {
        var window = new MainWindow { Width = 1280, Height = 850 };
        window.Show();
        var session = EditorSession.NewCanvas(300, 240, SKColors.White);
        window.AddSession(session);
        var source = Composa.Rendering.Pixels.NewColor(80, 80);
        source.Erase(SKColors.CornflowerBlue);
        var layer = session.AddImageLayer("Image", source, new SKPoint(140, 80), fit: false);
        window.SelectTool(Tool.Move);
        window.Canvas.ZoomTo(zoom);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var right = At(180, 80);
            var near = At(300 - (float)(4 / zoom), 80);
            window.MouseDown(right, MouseButton.Left);
            window.MouseMove(near, RawInputModifiers.LeftMouseButton);
            Assert.Equal(300, layer.ControlBounds.Right, 2);
            Assert.Equal(100, layer.ControlBounds.Left, 2);
            Assert.Equal(layer.ControlBounds.Width, layer.ControlBounds.Height, 2);
            if (zoom == 1) Assert.True(HasRightGuide("resize-canvas-guide-active"));

            window.Canvas.ModifierKeyChanged(Key.LeftCtrl, KeyModifiers.None, down: true);
            Assert.Equal(300 - 4 / zoom, layer.ControlBounds.Right, 2);
            window.Canvas.ModifierKeyChanged(Key.LeftCtrl, KeyModifiers.Control, down: false);
            Assert.Equal(300, layer.ControlBounds.Right, 2);
            window.MouseUp(near, MouseButton.Left);
            Assert.Null(session.Transform);
            Assert.Equal(300, layer.ControlBounds.Right, 2);
            if (zoom == 1) Assert.False(HasRightGuide("resize-canvas-guide-released"));
            session.Undo();

            // The button-up is the first event to reach the snap range.
            var corner = At(180, 120);
            var outside = At(300 + (float)(10 / zoom), 240 + (float)(10 / zoom));
            var close = At(300 - (float)(3 / zoom), 240 - (float)(3 / zoom));
            window.MouseDown(corner, MouseButton.Left);
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            var restored = session.ActiveLayer!;
            Assert.Equal(300 + 10 / zoom, restored.ControlBounds.Right, 2);
            window.MouseUp(close, MouseButton.Left);
            Assert.Equal(300, restored.ControlBounds.Right, 2);
            Assert.Equal(240, restored.ControlBounds.Bottom, 2);
            Assert.Equal(100, restored.ControlBounds.Left, 2);
            Assert.Equal(40, restored.ControlBounds.Top, 2);
            session.Undo();

            foreach (var view in new[] { session.View with { Snap = false }, session.View with { SnapToDocumentBounds = false } })
            {
                session.View = view;
                window.MouseDown(right, MouseButton.Left);
                window.MouseMove(near, RawInputModifiers.LeftMouseButton);
                window.MouseUp(near, MouseButton.Left);
                Assert.Equal(300 - 4 / zoom, session.ActiveLayer!.ControlBounds.Right, 2);
                session.Undo();
            }
        }
        finally { session.MarkSaved("resize.cmps", session.History.CurrentId); window.Close(); }

        Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, y)), window)!.Value;
        bool HasRightGuide(string screenshot)
        {
            Assert.True(Screenshots.Save(window, screenshot));
            using var frame = SKBitmap.Decode(Path.Combine(Screenshots.Folder, screenshot + ".png"));
            var point = At(300, 25);
            for (var x = (int)point.X - 2; x <= (int)point.X + 2; x++)
            {
                var pixel = frame.GetPixel(x, (int)point.Y);
                if (pixel.Red > 230 && pixel.Green < 100 && pixel.Blue > 170) return true;
            }
            return false;
        }
    }

    [AvaloniaFact]
    public async Task Compact_new_canvas_leaves_room_for_the_settings_scrollbar()
    {
        var window = new MainWindow();
        window.Show();
        var creation = CanvasDialogs.NewCanvas(window, SKColors.White);
        var dialog = window.OwnedWindows.Single();
        try
        {
            dialog.Height = 560;
            Dispatcher.UIThread.RunJobs();
            Click(dialog, "LayoutColumns");
            Find<NumericUpDown>(dialog, "LayoutCount").Value = 4;
            Assert.True(Screenshots.Save(dialog, "new-canvas-scrollbar"));

            var scroll = Find<ScrollViewer>(dialog, "NewCanvasSettings");
            Assert.True(scroll.AllowAutoHide);
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
            var bar = scroll.GetVisualDescendants().OfType<ScrollBar>()
                .Single(control => control.Name == "PART_VerticalScrollBar" && control.TemplatedParent == scroll);
            Assert.True(bar.IsVisible);
            var content = Assert.IsAssignableFrom<Control>(scroll.Content);
            var actions = Find<Grid>(dialog, "NewCanvasActions");
            var link = Find<ToggleButton>(dialog, "LinkSafeArea");
            double Left(Control control) => control.TranslatePoint(default, dialog)!.Value.X;
            double Right(Control control) => Left(control) + control.Bounds.Width;
            Assert.Equal(Left(content), Left(actions), 3);
            Assert.Equal(Right(content), Right(actions), 3);
            Assert.Equal(Right(content), Right(link), 3);
            Assert.True(Right(content) < Left(bar));
            dialog.MouseMove(bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2), dialog)!.Value);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            Assert.True(Right(content) < Left(bar));
        }
        finally
        {
            dialog.Close(false);
            await creation;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Canvas_dimensions_commit_from_properties_and_swap_in_one_undo_step()
    {
        var window = new MainWindow { Width = 1280, Height = 850 };
        window.Show();
        var session = EditorSession.NewCanvas(300, 200);
        window.AddSession(session);
        var text = session.AddText(new SKPoint(64, 50), new TextStyle { Text = "Headline" });
        var placement = text.ControlBounds;
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "CanvasPropertiesTarget");
            Assert.Empty(window.GetVisualDescendants().OfType<CanvasLayoutEditor>());
            DeselectOnPasteboard(window, session);
            var width = Find<NumericUpDown>(window, "CanvasPropertyWidth");
            var input = width.GetVisualDescendants().OfType<TextBox>().Single();
            input.Focus();
            input.Text = "360";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(360, session.Document.Width);
            Find<NumericUpDown>(window, "CanvasPropertyResolution").Value = 300;
            Assert.Equal(300, session.Document.Resolution);
            var history = session.History.Count;
            Click(window, "SwapCanvasPropertiesDimensions");
            Assert.Equal((200, 360), (session.Document.Width, session.Document.Height));
            Assert.Equal(history + 1, session.History.Count);
            Assert.Equal(placement, text.ControlBounds);
            Assert.NotNull(text.Text);
            session.Undo();
            Assert.Equal((360, 200), (session.Document.Width, session.Document.Height));
            Assert.Equal(360m, width.Value);
            session.SelectLayer(text.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.GetVisualDescendants().OfType<CanvasLayoutEditor>());
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "Headline");
        }
        finally { session.MarkSaved("document.cmps", session.History.CurrentId); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Custom_and_recent_presets_restore_the_layout_from_preferences()
    {
        var path = Path.Combine(Path.GetTempPath(), "composa-layout-preset-" + Guid.NewGuid().ToString("N") + ".json");
        var window = new MainWindow();
        window.Show();
        try
        {
            var creation = CanvasDialogs.NewCanvas(window, SKColors.White, settings: window.Settings);
            var dialog = window.OwnedWindows.Single();
            Click(dialog, "LayoutColumns");
            Assert.Null(Find<NumericUpDown>(dialog, "LayoutCount").Value);
            Find<NumericUpDown>(dialog, "LayoutCount").Value = 12;
            Click(dialog, "LayoutRows");
            Assert.Null(Find<NumericUpDown>(dialog, "LayoutCount").Value);
            Click(dialog, "NewCanvasSavePreset");
            var prompt = dialog.OwnedWindows.Single();
            prompt.GetVisualDescendants().OfType<TextBox>().Single().Text = "Editorial card";
            prompt.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Until(() => window.Settings.UserCanvasPresets.Count == 1);
            dialog.Close(true);
            var created = await creation;
            Assert.NotNull(created);
            window.Settings.SaveTo(path);
            var restored = Settings.LoadFrom(path);
            var recent = Assert.Single(restored.RecentCanvasPresets);
            var custom = Assert.Single(restored.UserCanvasPresets);
            Assert.Equal(("Editorial card", created), (custom.Name, custom.Options));
            Assert.Equal(custom, recent);
            Assert.Equal(12, custom.Options.Layout.Columns?.Count);
            Assert.Equal(0, custom.Options.Layout.Rows?.Count);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task New_card_snaps_text_edits_grid_reopens_and_exports_without_guides()
    {
        var temp = Path.Combine(Path.GetTempPath(), "composa-layout-" + Guid.NewGuid().ToString("N"));
        var path = temp + ProjectFile.Extension;
        var png = temp + ".png";
        var window = new MainWindow { Width = 1280, Height = 860 };
        window.Show();
        try
        {
            window.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Control);
            await Until(() => window.OwnedWindows.Any());
            var dialog = window.OwnedWindows.Single();
            var design = dialog.GetVisualDescendants().OfType<NewCanvasView>().Single();
            dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "Portrait card"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal((1080, 1350), (design.Options.Width, design.Options.Height));
            Assert.Equal(CanvasLayout.Empty, design.Options.Layout);
            var backgrounds = Assert.IsType<MenuFlyout>(Find<Button>(dialog, "NewCanvasBackground").Flyout).Items.OfType<MenuItem>().ToArray();
            Assert.Equal(new[] { "White", "Black", "Transparent", "Choose color" }, backgrounds.Select(item => item.Header?.ToString()));
            backgrounds[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(SKColors.Black, design.Options.Background);
            backgrounds[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.True(Screenshots.Save(dialog, "new-canvas-layout"));
            var safeTop = Find<NumericUpDown>(dialog, "Topinset");
            Assert.Null(safeTop.Value);
            Assert.Equal("0", safeTop.PlaceholderText);
            safeTop.Value = 64;
            Click(dialog, "LayoutSquares");
            var square = Find<NumericUpDown>(dialog, "LayoutSquareSize");
            Assert.Null(square.Value);
            Assert.Equal(0, design.Options.Layout.SquareSize);
            Click(dialog, "RemoveLayoutGrid");
            Click(dialog, "LayoutColumns");
            var count = Find<NumericUpDown>(dialog, "LayoutCount");
            Assert.Null(count.Value);
            Assert.Null(design.Options.Layout.Columns!.Geometry(1080));
            count.Value = 4;
            count.Value = null;
            Assert.Null(design.Options.Layout.Columns.Geometry(1080));
            count.Value = 4;
            Assert.Equal(new CanvasTracks(), design.Options.Layout.Columns);
            Assert.True(Screenshots.Save(dialog, "new-canvas-configured-grid"));
            Find<ComboBox>(dialog, "NewCanvasColorMode").SelectedIndex = (int)CanvasColorMode.CMYK;
            Assert.Equal(CanvasColorMode.CMYK, design.Options.ColorMode);
            dialog.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault).Focus();
            dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Until(() => window.Session != null);
            var session = window.Session!;
            Assert.Equal(new CanvasTracks(), session.Document.Layout.Columns);

            // Text is moved by the normal canvas Move tool, close enough to the first column to snap.
            var text = session.AddText(new SKPoint(109, 260), new TextStyle { Text = "Headline", Size = 80 });
            window.SelectTool(Tool.Move);
            session.View = session.View with { SnapToLayers = false, SnapToDocumentBounds = false };
            Dispatcher.UIThread.RunJobs();
            var origin = text.ControlBounds;
            var from = At(origin.Left + 25, origin.MidY);
            var to = At(68 + 25, origin.MidY);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(new Point((from.X + to.X) / 2, to.Y), RawInputModifiers.LeftMouseButton);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(64, text.ControlBounds.Left, 3);

            DeselectOnPasteboard(window, session);
            var editor = window.GetVisualDescendants().OfType<CanvasLayoutEditor>().Single();
            var margin = Find<NumericUpDown>(editor, "LayoutMargin");
            Assert.Equal(64m, margin.Value);
            margin.Value = 80;
            Assert.Equal(80, session.Document.Layout.Columns!.Margin);
            var opacity = Find<NumericUpDown>(editor, "LayoutOpacity");
            Assert.Equal(100m, opacity.Value);
            opacity.Value = 35;
            Assert.Equal(35, session.Document.Layout.Columns.Opacity);
            Find<NumericUpDown>(editor, "Topinset").Value = 72;
            Assert.Equal(new CanvasMargins(72), session.Document.Layout.SafeArea);
            var link = Find<ToggleButton>(editor, "LinkSafeArea");
            link.IsChecked = false;
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Find<NumericUpDown>(editor, "Rightinset").Value = 82;
            Click(editor, "LayoutRows");
            Assert.Equal(100m, opacity.Value);
            Find<NumericUpDown>(editor, "LayoutCount").Value = 4;
            Find<ComboBox>(editor, "LayoutSizing").SelectedIndex = (int)GridSizing.Fixed;
            Find<NumericUpDown>(editor, "LayoutTrackSize").Value = 1;
            Find<NumericUpDown>(editor, "LayoutGap").Value = 7;
            Assert.Equal(8, session.Document.Layout.Rows!.Geometry(1350)!.Value.Position(1) -
                session.Document.Layout.Rows.Geometry(1350)!.Value.Position(0));
            Click(editor, "LayoutSquares");
            Assert.Null(Find<NumericUpDown>(editor, "LayoutSquareSize").Value);
            Find<NumericUpDown>(editor, "LayoutSquareSize").Value = 8;
            Assert.Equal(8, session.Document.Layout.SquareSize);
            Click(editor, "RemoveLayoutGrid");
            Assert.Null(session.Document.Layout.SquareSize);
            var bleed = Find<NumericUpDown>(editor, "LayoutBleed");
            Assert.Null(bleed.Value);
            Assert.Equal("0", bleed.PlaceholderText);
            bleed.Value = 3;
            Assert.Equal(3, session.Document.Layout.BleedMm);
            Assert.True(Screenshots.Save(window, "canvas-layout-properties"));
            var layout = session.Document.Layout;
            var found = session.SnapPoint(new SKPoint(82, 15), 4);
            Assert.Equal(80, found.SnapX);
            session.View = session.View with { ShowCanvasLayout = false };
            Assert.Equal(found, session.SnapPoint(new SKPoint(82, 15), 4));
            session.View = session.View with { SnapToCanvasLayout = false };
            Assert.Null(session.SnapPoint(new SKPoint(82, 15), 4).SnapX);

            Assert.Null(await window.SaveTo(session, path));
            var close = window.GetLogicalDescendants().OfType<MenuItem>().Single(item => Equals(item.Header, "Close Project"));
            close.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Until(() => window.Session == null);
            var reopened = await window.OpenPath(path);
            Assert.NotNull(reopened);
            Assert.Equal(layout, reopened.Document.Layout);
            Assert.Equal(CanvasColorMode.CMYK, reopened.Document.ColorMode);
            Assert.Equal(new CanvasMargins(72, 82, 72, 72), reopened.Document.Layout.SafeArea);
            Assert.Equal(64, reopened.Document.AllLayers().Single(layer => layer.Text != null).ControlBounds.Left, 3);

            using var export = reopened.Flatten();
            ImageFiles.Save(export, png, ExportFormat.Png, resolution: reopened.Document.Resolution);
            using var result = SKBitmap.Decode(png);
            Assert.Equal((1080, 1350), (result.Width, result.Height));
            Assert.Equal(SKColors.White, result.GetPixel(80, 500));
            Assert.Equal(SKColors.White, result.GetPixel(500, 72));
            var designPixels = result.Pixels;
            Assert.Contains(designPixels, pixel => pixel.Red < 80);
            var before = File.ReadAllBytes(png);
            reopened.View = reopened.View with { ShowCanvasLayout = !reopened.View.ShowCanvasLayout };
            using var repeat = reopened.Flatten();
            ImageFiles.Save(repeat, png, ExportFormat.Png, resolution: reopened.Document.Resolution);
            Assert.Equal(before, File.ReadAllBytes(png));
        }
        finally
        {
            window.Close();
            File.Delete(path);
            File.Delete(png);
        }

        Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, y)), window)!.Value;
    }

    private static T Find<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Click(Visual root, string name) => Find<Button>(root, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void DeselectOnPasteboard(MainWindow window, EditorSession session)
    {
        window.SelectTool(Tool.Move);
        Dispatcher.UIThread.RunJobs();
        var empty = window.Canvas.TranslatePoint(new Point(8, 8), window)!.Value;
        window.MouseDown(empty, MouseButton.Left);
        window.MouseUp(empty, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(session.ActiveLayer);
        Assert.Empty(session.Document.SelectedLayerIds);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 60 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Assert.True(condition());
    }
}
