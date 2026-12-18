using System.Reflection;
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Controls;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using Composa.Text;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class EditorWorkflowUiTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_align_move_enter_and_edit_a_card(bool autoLayout)
    {
        var s = EditorSession.NewCanvas(560, 360, new SKColor(245, 237, 223));
        var photoPixels = Pixels.NewColor(178, 94);
        var photoFile = Environment.GetEnvironmentVariable("COMPOSA_LAYOUT_PREVIEW_PHOTO");
        using (var c = new SKCanvas(photoPixels))
        {
            c.Clear(SKColors.Sienna);
            if (File.Exists(photoFile))
            {
                using var bitmap = SKBitmap.Decode(photoFile);
                c.DrawBitmap(bitmap, new SKRect(0, 0, 178, 94));
            }
        }
        var photo = s.AddImageLayer("Фото", photoPixels, new(170, 100), fit: false);
        var title = s.AddText(new(117, 175), new TextStyle { Text = "Горный кофе", FontFamily = "Arial", Size = 24 });
        var price = s.AddText(new(140, 224), new TextStyle { Text = "690 ₽", FontFamily = "Arial", Size = 23 });
        var language = Locale.Language;
        Locale.Language = "ru";
        var w = Open(s);
        try
        {
            w.SelectTool(Tool.Move);
            s.View = s.View with { Snap = false };
            w.Canvas.ZoomTo(1);
            s.SelectLayer(price.Id);
            s.SelectLayer(photo.Id, extend: true);
            s.SelectLayer(title.Id, extend: true);
            Pump();
            var initialPhoto = photo.ControlBounds;
            float left = photo.ControlBounds.Left;
            ClickButton(Find<Button>(w, "AlignLeft"));
            Assert.Equal(initialPhoto, photo.ControlBounds);
            Assert.Equal(left, title.ControlBounds.Left, 3);
            Assert.Equal(left, price.ControlBounds.Left, 3);

            // Keep the anchor click separate from the later group click at the center.
            // Grouping via the session does not reset the platform's double-click counter.
            var photoAt = At(w, photo.ControlBounds.MidX + 24, photo.ControlBounds.MidY);
            Click(w, photoAt);
            Assert.Equal(photo.Id, s.AlignmentAnchor?.Id);
            Assert.Equal(3, s.Document.SelectedLayerIds.Count);
            Save(w, "workflow-alignment-anchor");

            photo = s.Document.Find(photo.Id)!;
            title = s.Document.Find(title.Id)!;
            price = s.Document.Find(price.Id)!;
            if (autoLayout) Assert.True(s.CreateAutoLayout(s.ProposeAutoLayout(out _)!));
            else s.GroupSelectedLayers();
            var group = s.ActiveLayer!;
            s.Rename(group, "Карточка");
            s.ClearLayerSelection();
            w.MouseMove(At(w, photo.ControlBounds.MidX, photo.ControlBounds.MidY));
            Save(w, autoLayout ? "workflow-hover-layout" : "workflow-hover-group");
            Click(w, At(w, photo.ControlBounds.MidX, photo.ControlBounds.MidY));
            Assert.Equal(group.Id, s.ActiveLayer?.Id);
            photo = s.Document.Find(photo.Id)!;
            price = s.Document.Find(price.Id)!;
            var oldPhoto = photo.ControlBounds;
            var at = At(w, photo.ControlBounds.MidX, photo.ControlBounds.MidY);
            w.MouseDown(at, MouseButton.Left);
            w.MouseMove(at + new Vector(34, 18), RawInputModifiers.LeftMouseButton);
            w.MouseUp(at + new Vector(34, 18), MouseButton.Left);
            Pump();
            Assert.Equal(oldPhoto.Left + 34, s.Document.Find(photo.Id)!.ControlBounds.Left, 1);
            Assert.Equal(oldPhoto.Top + 18, s.Document.Find(photo.Id)!.ControlBounds.Top, 1);

            Point AtPrice() => At(w, s.Document.Find(price.Id)!.ControlBounds.MidX, s.Document.Find(price.Id)!.ControlBounds.MidY);
            Click(w, AtPrice());
            Click(w, AtPrice());
            Assert.Equal(price.Id, s.ActiveLayer?.Id);
            Assert.False(s.IsEditingText);
            Save(w, autoLayout ? "workflow-inside-layout" : "workflow-inside-group");
            await Task.Delay(550, TestContext.Current.CancellationToken);
            Click(w, AtPrice());
            Click(w, AtPrice());
            Assert.True(s.IsEditingText);
            w.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            w.KeyTextInput("790 ₽");
            s.FinishText();
            Assert.Equal("790 ₽", s.Document.Find(price.Id)!.Text!.Text);
            w.SelectTool(Tool.Move);
            w.Canvas.Focus();
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Equal(group.Id, s.ActiveLayer?.Id);
        }
        finally { Close(w); Locale.Language = language; }
    }

    [AvaloniaFact]
    public async Task Nested_groups_enter_one_level_and_control_can_pick_a_child()
    {
        var s = EditorSession.NewCanvas(420, 280, SKColors.White);
        var child = s.AddText(new(158, 107), new TextStyle { Text = "Price", FontFamily = "Arial", Size = 28 });
        s.GroupSelectedLayers();
        var inner = s.ActiveLayer!;
        s.GroupSelectedLayers();
        var outer = s.ActiveLayer!;
        s.ClearLayerSelection();
        var w = Open(s);
        try
        {
            w.SelectTool(Tool.Move);
            var point = At(w, child.ControlBounds.MidX, child.ControlBounds.MidY);
            Click(w, point);
            Assert.Equal(outer.Id, s.ActiveLayer?.Id);
            Click(w, point);
            Assert.Equal(inner.Id, s.ActiveLayer?.Id);
            await Task.Delay(550, TestContext.Current.CancellationToken);
            Click(w, point);
            Click(w, point);
            Assert.Equal(child.Id, s.ActiveLayer?.Id);
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Equal(inner.Id, s.ActiveLayer?.Id);
            w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Equal(outer.Id, s.ActiveLayer?.Id);
            Click(w, point, RawInputModifiers.Control);
            Assert.Equal(child.Id, s.ActiveLayer?.Id);
        }
        finally { Close(w); }
    }

    [AvaloniaFact]
    public async Task Deselecting_clears_group_guides_and_move_can_drag_another_group_from_its_pixels()
    {
        var s = EditorSession.NewCanvas(470, 300, SKColors.White);
        var title = s.AddText(new(48, 55), new TextStyle { Text = "Первая\nгруппа", FontFamily = "Arial", Size = 26 });
        s.GroupSelectedLayers();
        var firstGroup = s.ActiveLayer!;
        Layer Swatch(string name, SKColor color, SKPoint center)
        {
            var pixels = Pixels.NewColor(54, 44);
            pixels.Erase(color);
            return s.AddImageLayer(name, pixels, center, fit: false);
        }
        var first = Swatch("Синий", SKColors.SteelBlue, new(290, 125));
        var second = Swatch("Жёлтый", SKColors.Goldenrod, new(374, 167));
        s.SelectLayer(firstGroup.Id);
        var w = Open(s);
        try
        {
            s.View = s.View with { Snap = false };
            w.Canvas.ShowTransformControls = false;
            w.Canvas.ZoomTo(1);
            s.ClearLayerSelection();
            w.MouseMove(new(2, 2));
            Save(w, "workflow-group-before-entry");
            var titlePoint = At(w, title.ControlBounds.MidX, title.ControlBounds.MidY);
            Click(w, titlePoint); Click(w, titlePoint);
            Assert.Equal(title.Id, s.ActiveLayer?.Id);
            s.ClearLayerSelection();
            w.MouseMove(new(2, 2));
            Save(w, "workflow-group-unselected");
            using var before = SKBitmap.Decode(Path.Combine(Screenshots.Folder, "workflow-group-before-entry.png"));
            using var after = SKBitmap.Decode(Path.Combine(Screenshots.Folder, "workflow-group-unselected.png"));
            var topLeft = At(w, 5, 5);
            var bottomRight = At(w, 460, 290);
            for (int y = (int)topLeft.Y; y < (int)bottomRight.Y; y++)
                for (int x = (int)topLeft.X; x < (int)bottomRight.X; x++)
                    Assert.Equal(before.GetPixel(x, y), after.GetPixel(x, y));

            await Task.Delay(550, TestContext.Current.CancellationToken);
            Click(w, titlePoint); Click(w, titlePoint);
            Assert.Equal(title.Id, s.ActiveLayer?.Id);
            s.SelectLayer(first.Id);
            s.SelectLayer(second.Id, extend: true);
            w.KeyPressQwerty(PhysicalKey.G, RawInputModifiers.Control);
            Pump();
            var group = s.ActiveLayer!;
            Assert.True(group.IsGroup);
            Assert.Equal(new[] { first.Id, second.Id }, group.Children.Select(child => child.Id));
            var firstPosition = s.Document.Find(first.Id)!.ControlBounds;
            var secondPosition = s.Document.Find(second.Id)!.ControlBounds;
            var at = At(w, firstPosition.MidX, firstPosition.MidY);
            var destination = at + new Vector(24, 18);
            w.MouseDown(at, MouseButton.Left);
            w.MouseMove(destination, RawInputModifiers.LeftMouseButton);
            w.MouseUp(destination, MouseButton.Left);
            Pump();
            Assert.True(s.ActiveLayer?.Id == group.Id, $"Active: {s.ActiveLayer?.Name}, tool: {s.Tool}, history: {s.History.UndoName}");
            Assert.Equal(firstPosition.Left + 24, s.Document.Find(first.Id)!.ControlBounds.Left, 1);
            Assert.Equal(secondPosition.Top + 18, s.Document.Find(second.Id)!.ControlBounds.Top, 1);
            Save(w, "workflow-group-moved");
        }
        finally { Close(w); }
    }

    [AvaloniaTheory]
    [InlineData(Tool.CloneStamp)]
    [InlineData(Tool.HealingBrush)]
    [InlineData(Tool.SpotHealing)]
    public void Retouch_remembers_visible_sampling_after_the_selection_toggle_is_changed(Tool tool)
    {
        var color = new SKColor(130, 150, 175);
        var s = EditorSession.NewCanvas(256, 170, color);
        var original = s.ActiveLayer!;
        s.SelectRect(new SKRect(118, 76, 135, 93)); s.Fill(SKColors.Black); s.Deselect();
        var donor = original.Pixels!;
        var blank = s.AddBlankLayer();
        s.Rename(blank, "Retouch");
        s.SampleAllLayers = true;
        var w = Open(s);
        try
        {
            w.SelectTool(tool);
            ToggleSample(w, true);
            w.SelectTool(Tool.Wand);
            ToggleSample(w, false);
            w.SelectTool(tool);
            Assert.True(s.RetouchSampleAllLayers);
            Assert.False(s.SampleAllLayers);
            s.Brush = new() { Size = 33, Hardness = 1 };
            if (tool != Tool.SpotHealing) s.SetCloneSource(new(49, 61));
            var point = At(w, 126, 84);
            w.MouseDown(point, MouseButton.Left); w.MouseUp(point, MouseButton.Left); Pump();
            Assert.Same(donor, original.Pixels);
            Assert.True(blank.Pixels!.GetPixel(126,84).Alpha > 0);
            Assert.Equal(0, blank.Pixels.GetPixel(10,10).Alpha);
            if (tool is Tool.CloneStamp or Tool.SpotHealing) Assert.Equal(color, blank.Pixels.GetPixel(126,84));
            Save(w, "workflow-retouch-" + tool);
        }
        finally { Close(w); }
    }

    [AvaloniaFact]
    public void Brush_options_and_the_engine_accept_a_3000_pixel_diameter()
    {
        var s = EditorSession.NewCanvas(3200, 3200);
        var w = Open(s);
        try
        {
            w.SelectTool(Tool.Brush);
            Pump();
            var size = w.GetVisualDescendants().OfType<SliderField>().Single(field => field.IsEffectivelyVisible && field.Label == "Size");
            Assert.Equal(3000, size.Maximum);
            var at = size.TranslatePoint(new Rect(size.Bounds.Size).Center, w)!.Value;
            Click(w, at); Click(w, at);
            Assert.True(size.IsEditing);
            w.KeyTextInput("2990");
            w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(2990, s.Brush.Size);
            w.Canvas.Focus();
            w.KeyPressQwerty(PhysicalKey.BracketRight, RawInputModifiers.None);
            Assert.Equal(3000, size.Value);
            Assert.Equal(3000, s.Brush.Size);
            s.Brush = s.Brush with { Hardness = 1, FullCursor = true };
            Assert.Equal(1500, s.Brush.CursorRadius());
            Assert.True(s.BeginStroke(new(1600, 1600), out var problem), problem);
            s.EndStroke();
            var footprint = Pixels.ContentBounds(s.ActiveLayer!.Pixels!);
            Assert.InRange(footprint.Width, 2997, 3002);
            Assert.InRange(footprint.Height, 2997, 3002);
            w.MouseMove(At(w, 1600, 1600));
            Save(w, "workflow-brush-3000");
        }
        finally { Close(w); }
    }

    [AvaloniaFact]
    public void Text_frame_uses_typographic_metrics_without_moving_glyphs_or_mouse_targets()
    {
        var s = EditorSession.NewCanvas(520, 280, new SKColor(248,244,234));
        var point = s.AddText(new(100,55), new TextStyle { Text = "Й Ё р у", FontFamily = "Arial", Size = 32 });
        var paragraph = s.AddText(new(100,133), point.Text! with {
            Text = "Й Ё р у пьют чай\nУтром в саду", Italic = true, BoxWidth = 278, BoxHeight = 140, AutoBoxHeight = true });
        var w = Open(s);
        try
        {
            w.SelectTool(Tool.Move); w.Canvas.ZoomTo(1);
            var pointLayout = new TextLayout(point.Text!);
            Assert.Equal(point.Bounds.Left + TextLayout.Padding, point.ControlBounds.Left, 3);
            Assert.Equal(point.Bounds.Top + TextLayout.Padding, point.ControlBounds.Top, 3);
            Assert.Equal(MathF.Ceiling(pointLayout.Lines[0].VisibleWidth), point.ControlBounds.Width, 3);
            Assert.Equal(pointLayout.Height - 2 * TextLayout.Padding, point.ControlBounds.Height, 3);
            Assert.Equal(paragraph.Bounds.Width, paragraph.ControlBounds.Width);
            var layout = new TextLayout(paragraph.Text!);
            Assert.Equal(3, layout.Lines.Count);
            Assert.Equal(paragraph.Bounds.Top + TextLayout.Padding, paragraph.ControlBounds.Top, 3);
            Assert.Equal(layout.Height - 2 * TextLayout.Padding, paragraph.ControlBounds.Height, 3);
            var baseline = layout.Lines[0].Baseline;
            s.SelectLayer(paragraph.Id); Save(w, "workflow-text-paragraph");
            s.ClearLayerSelection();
            Pump();
            var original = point.Transform;
            Click(w, At(w, point.Bounds.Left + 3, point.Bounds.MidY));
            Assert.Equal(point.Id, s.ActiveLayer?.Id);
            Assert.Equal(original, s.Document.Find(point.Id)!.Transform);
            Assert.Equal(baseline, new TextLayout(paragraph.Text!).Lines[0].Baseline);
            Save(w, "workflow-text-point");

            var fixedBox = s.AddText(new(250, 48), paragraph.Text! with { AutoBoxHeight = false });
            Assert.Equal(fixedBox.Bounds, fixedBox.ControlBounds);
            var plain = s.AddText(new(82, 48), point.Text! with { Text = "И Е п и" });
            Assert.Equal(point.ControlBounds.Height, plain.ControlBounds.Height);
        }
        finally { Close(w); }
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Models_and_inline_progress_render_at_narrow_width(string currentLanguage)
    {
        var language = Locale.Language; Locale.Language = currentLanguage;
        var suffix = currentLanguage == "ru" ? "" : "-en";
        var s = EditorSession.NewCanvas(540, 360, SKColors.White);
        var w = new MainWindow { Width = 900, Height = 760 };
        w.Settings.CheckForUpdates = false;
        w.Settings.ImageGenerationCodexPath = Path.Combine(Path.GetTempPath(),"no-codex-fixture.exe");
        w.Settings.ImageGenerationApiUrl = "invalid";
        w.Settings.AiTaskEngineIds[AiTaskKind.GenerativeFill.ToString()] = "chatgpt-image-2.5";
        w.AiTasks.ApiKey = () => "fixture";
        w.Show(); w.AddSession(s); s.SelectRect(new(160,100,290,175));
        try
        {
            var dock = w.GetVisualDescendants().OfType<SideDock>().Single();
            dock.SetVisible(dock.Section("Properties"),false);
            dock.SetVisible(dock.Section("History"),false);
            var section = dock.Section("AI Generation");
            var layout = dock.CaptureLayout().ToDictionary();
            layout[section.Title] = layout[section.Title] with { Height = 244 };
            dock.RestoreLayout(layout, persist:false);
            dock.SetVisible(section,true); Pump();
            var connect = Find<Button>(section.Content,"ConnectAiModels");
            Assert.True(connect.IsEffectivelyVisible);
            Assert.False(Find<Button>(section.Content,"AiAdvanced").IsEffectivelyEnabled);
            Save(w,"workflow-ai-no-models" + suffix);
            w.AiTasks.SetConnectedForTests(PartnerImageTests.Capabilities());
            Pump();
            var picker = section.Content.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.All(picker.Items.OfType<ImageModelChoice>(), item => Assert.True(item.Available));
            Assert.Equal("chatgpt-image-2.5", Assert.IsType<ImageModelChoice>(picker.SelectedItem).Engine.Id);
            Assert.False(connect.IsEffectivelyVisible);
            var popup = Assert.Single(picker.GetVisualDescendants().OfType<Popup>());
            popup.ShouldUseOverlayLayer = true;
            picker.IsDropDownOpen = true;
            Save(w,"workflow-ai-models" + suffix);
            Assert.InRange(Math.Abs(popup.Child!.TranslatePoint(default,w)!.Value.X - picker.TranslatePoint(default,w)!.Value.X), 0, 1);
            picker.IsDropDownOpen = false;
            var operation = Find<Button>(Assert.IsType<DockGroup>(section.Frame),"AiDockOperation");
            var operations = Assert.IsType<MenuFlyout>(operation.Flyout);
            operations.ShowAt(operation); Pump();
            Assert.Contains(operations.Items.OfType<MenuItem>(),item => !item.IsEnabled);
            Assert.Contains(operations.Items.OfType<MenuItem>(),item => item.IsEnabled);
            Save(w,"workflow-ai-operations" + suffix);
            operations.Hide();
            var prompt = section.Content.GetVisualDescendants().OfType<TextBox>().Single(item => item.AcceptsReturn);
            prompt.Text = "Поставь рядом керамическую чашку.";
            var tail = Find<Button>(section.Content,"AiRunVariants");
            var run = Find<Button>(section.Content,"AiRun");
            var flyout = Assert.IsAssignableFrom<MenuFlyout>(tail.Flyout);
            flyout.ShowAt(tail); Save(w,"workflow-ai-variants" + suffix);
            Assert.Equal(new[] { Locale.T("2 variants"), Locale.T("3 variants") }, flyout.Items.OfType<MenuItem>().Select(item => item.Header));
            var variants = Assert.Single(w.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
            var tailOrigin = tail.TranslatePoint(default,w)!.Value;
            var menuOrigin = variants.TranslatePoint(default,w)!.Value;
            Assert.InRange(Math.Abs(tailOrigin.X + tail.Bounds.Width - menuOrigin.X - variants.Bounds.Width), 0, 1);
            Assert.InRange(Math.Abs(tailOrigin.Y + tail.Bounds.Height - menuOrigin.Y), 0, 1);
            flyout.Hide();
            Save(w,"workflow-ai-ready" + suffix);
            AssertCaption(currentLanguage == "ru" ? "Старт" : "Run");
            void SetState(AiOperationState? state)
            {
                typeof(AiTaskService).GetProperty(nameof(AiTaskService.Operation))!.SetValue(w.AiTasks,state);
                typeof(MainWindow).GetMethod("RefreshAiUi", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w,null);
            }
            if (currentLanguage == "ru" && Environment.GetEnvironmentVariable("COMPOSA_RECORD_RUN_ANIMATION") == "1")
            {
                await RecordRunAnimation(w, run, SetState);
                SetState(null);
                await Task.Delay(350, TestContext.Current.CancellationToken);
            }
            void AssertCaption(string expected)
            {
                var caption = run.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == expected);
                var origin = caption.TranslatePoint(default, run)!.Value;
                Assert.InRange(origin.X, 0, run.Bounds.Width);
                Assert.InRange(origin.X + caption.Bounds.Width, 0, run.Bounds.Width);
                var clip = Assert.IsType<Grid>(run.Content).Clip!;
                Assert.False(clip.FillContains(new Point(.25, .25)));
                Assert.False(clip.FillContains(new Point(.25, run.Bounds.Height - .25)));
                Assert.True(clip.FillContains(new Point(run.Bounds.Width - .25, .25)));
            }
            async Task State(string filename, AiOperationState state)
            {
                SetState(state);
                await Task.Delay(300, TestContext.Current.CancellationToken);
                Save(w, filename + suffix);
            }
            await State("workflow-ai-queue",new() { Status = AiOperationStatus.Queued });
            AssertCaption(Locale.T("Queued"));
            await State("workflow-ai-waiting",new() { Status = AiOperationStatus.Running, Stage = "Waiting for the model", ElapsedSeconds = 17 });
            AssertCaption("0:17");
            await State("workflow-ai-progress",new() { Status = AiOperationStatus.Running, Value = 13, Maximum = 24, ElapsedSeconds = 17 });
            AssertCaption("0:17 · 54%");
            var face = Assert.IsType<Grid>(run.Content);
            var line = Assert.Single(face.Children.OfType<Border>());
            Assert.InRange(Assert.IsType<Avalonia.Media.ScaleTransform>(line.RenderTransform).ScaleX, .53, .55);
            var colorField = Assert.Single(face.Children.OfType<Canvas>());
            var colorSurface = Assert.Single(colorField.Children.OfType<Border>());
            var colorMotion = Assert.IsType<Avalonia.Media.TransformGroup>(colorSurface.RenderTransform)
                .Children.OfType<Avalonia.Media.TranslateTransform>().Single();
            var startX = colorMotion.X;
            await Task.Delay(120, TestContext.Current.CancellationToken);
            Pump();
            Assert.True(Math.Abs(colorMotion.X - startX) > 1);
            s.AddPromptRegion(new(20,30,100,100));
            s.AddPromptRegion(new(120,30,200,100));
            s.AddPromptRegion(new(220,30,300,100));
            await State("workflow-ai-progress-long",new() { Status = AiOperationStatus.Running, Value = 13, Maximum = 24, ElapsedSeconds = 48297 });
            AssertCaption($"{13.4:0.#}{Locale.T("h")} · 54%");
            Assert.Equal("13:24:57 · 54%", ToolTip.GetTip(run));
            var regionButton = Find<Button>(section.Content, "DeleteAllPromptRegions");
            Assert.False(regionButton.IsEffectivelyEnabled);
            var regionCaptions = section.Content.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.Text == Locale.T("Region prompt")).ToArray();
            Assert.Equal(3, regionCaptions.Length);
            Assert.All(regionCaptions, text => Assert.Equal(.48, text.Opacity));
            var surface = Assert.Single(regionButton.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>());
            Assert.Equal(Avalonia.Media.Colors.Transparent, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(surface.Background).Color);
            Assert.Null(tail.Flyout);
            Assert.False(picker.IsEffectivelyEnabled);
            Assert.InRange(picker.Opacity, 0.5, 0.7);
            await State("workflow-ai-applying",new() { Status = AiOperationStatus.Running, Stage = "Applying result", ElapsedSeconds = 30 });
            AssertCaption(Locale.T("Inserting"));
            SetState(new() { Status = AiOperationStatus.Completed, CreditsUsed = 10.86, ElapsedSeconds = 31 });
            // Check the announcement before capturing the frame: a slow render can advance to the charge.
            var doneLabel = Assert.IsType<StackPanel>(face.Children.Last());
            Assert.Equal($"{Locale.T("Done")} · 0:31", Assert.Single(doneLabel.Children.OfType<TextBlock>()).Text);
            doneLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.InRange(doneLabel.DesiredSize.Width, 1, run.Bounds.Width);
            Assert.All(regionCaptions, text => Assert.Equal(1, text.Opacity));
            Assert.False(tail.IsEffectivelyEnabled);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Save(w,"workflow-ai-done" + suffix);
            await Task.Delay(890, TestContext.Current.CancellationToken);
            Save(w,"workflow-ai-charge" + suffix);
            await State("workflow-ai-error",new() { Status = AiOperationStatus.Failed, Error = "Сервер не ответил" });
            await State("workflow-ai-cancel",new() { Status = AiOperationStatus.Cancelled });
            w.AiTasks.AcceptSettingsPreview(w.AiTasks.SettingsPreview(),"http://127.0.0.1:8");
            Pump();
            Assert.Null(picker.SelectedItem);
        }
        finally { Close(w); Locale.Language = language; }
    }

    private static async Task RecordRunAnimation(MainWindow window, Button run, Action<AiOperationState?> setState)
    {
        const string folder = "workflow-ai-motion";
        var destination = Path.Combine(Screenshots.Folder, folder);
        Directory.CreateDirectory(destination);
        var clock = Stopwatch.StartNew();
        var origin = run.TranslatePoint(default, window)!.Value;
        var changes = new (int Milliseconds, AiOperationState State)[]
        {
            (360, new() { Status = AiOperationStatus.Queued }),
            (650, new() { Status = AiOperationStatus.Running, Stage = "Waiting for the model" }),
            (2000, new() { Status = AiOperationStatus.Running, Value = 38, Maximum = 100 }),
            (3300, new() { Status = AiOperationStatus.Running, Value = 62, Maximum = 100 }),
            (4700, new() { Status = AiOperationStatus.Running, Value = 84, Maximum = 100 }),
            (6150, new() { Status = AiOperationStatus.Running, Value = 100, Maximum = 100 }),
            (7300, new() { Status = AiOperationStatus.Completed, CreditsUsed = 10.86 })
        };
        var frames = new List<int>();
        var change = 0;
        while (clock.ElapsedMilliseconds < 9700)
        {
            var time = (int)clock.ElapsedMilliseconds;
            if (change < changes.Length && time >= changes[change].Milliseconds)
                setState(changes[change++].State);
            frames.Add(time);
            Assert.True(Screenshots.Save(window, $"{folder}/frame-{frames.Count:D4}", recording: true));
            var delay = time + 33 - (int)clock.ElapsedMilliseconds;
            if (delay > 0) await Task.Delay(delay, TestContext.Current.CancellationToken);
            else await Task.Yield();
        }
        File.WriteAllText(Path.Combine(destination, "frames.json"), JsonSerializer.Serialize(new
        {
            X = origin.X, Y = origin.Y, Times = frames
        }));
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Region_roles_are_editable_only_in_coordinate_mode(bool flux, bool light)
    {
        var language = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var previousTheme = app.CurrentTheme;
        var theme = light ? EditorTheme.LightNeutral : EditorTheme.Classic;
        Locale.Language = light ? "en" : "ru";
        var suffix = light ? "-light-en" : "";
        var s = EditorSession.NewCanvas(480, 320, new SKColor(241, 231, 218));
        if (!flux) s.AddText(new(50, 28), new TextStyle { Text = "Горный кофе", FontFamily = "Arial", Size = 30 });
        var region = s.AddPromptRegion(new(110, 102, 360, 202))!;
        s.ChangePromptRegion(region with { Prompt = flux ? "Поставь чашку сюда" : "Золотые буквы на этикетке" });
        var w = Open(s);
        try
        {
            w.Settings.Theme = theme;
            app.ApplyTheme(theme);
            Pump();
            Assert.Equal(light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark, w.ActualThemeVariant);
            var task = flux ? AiTaskKind.ImageEdit : AiTaskKind.GenerateImage;
            var id = flux ? Flux3Workflow.EngineId : IdeogramWorkflow.EngineId;
            w.Settings.ImageOperationRoutes[task] = ImageGenerationRoute.ComfyWorkflow;
            w.Settings.AiTaskEngineIds[task.ToString()] = id;
            var engine = w.AiTasks.Engines.Find(id)!;
            var graph = w.AiTasks.Engines.ReadWorkflow(engine, EngineCatalog.WorkflowFor(engine, task));
            w.AiTasks.SetConnectedForTests(new()
            {
                NodeTypes = graph.Select(node => node.Value?["class_type"]?.GetValue<string>()).OfType<string>()
                    .Concat(engine.RequiredNodeTypes).ToHashSet(),
                ModelChoices = WorkflowModels.Slots(graph, id).GroupBy(slot => slot.LoaderKey)
                    .ToDictionary(group => group.Key, group => group.Select(slot => slot.Default).ToHashSet()),
                Assets = engine.RequiredAssets.GroupBy(item => item.Kind)
                    .ToDictionary(group => group.Key, group => group.Select(item => item.Name).ToHashSet())
            });
            var dock = w.GetVisualDescendants().OfType<SideDock>().Single();
            dock.SetVisible(dock.Section("Properties"), false);
            dock.SetVisible(dock.Section("History"), false);
            dock.SetVisible(dock.Section("AI Generation"), true);
            if (light) w.Width = 900;
            w.Height = 900;
            Pump();
            typeof(MainWindow).GetMethod("ChooseAiOperation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(w, [task, false]);
            Pump();
            Assert.DoesNotContain(w.GetVisualDescendants().OfType<ComboBox>(), box => box.Name == "RegionRole1");
            if (!flux && !light) Save(w, "bbox-region-collapsed");
            if (flux)
            {
                using var reference = Pixels.NewColor(420, 270);
                using (var scene = new SKCanvas(reference))
                using (var paint = new SKPaint { IsAntialias = true, Color = new SKColor(37, 105, 104) })
                {
                    scene.Clear(new SKColor(232, 226, 215));
                    scene.DrawRoundRect(new SKRect(125, 78, 266, 210), 20, 20, paint);
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeWidth = 15;
                    scene.DrawOval(new SKRect(235, 100, 321, 173), paint);
                }
                w.AddAiReferenceForTests(Pixels.Clone(reference));
                Pump();
            }
            ClickButton(Find<Button>(w, "RegionPrompt1"));
            var role = Find<ComboBox>(w, "RegionRole1");
            Assert.True(role.IsEffectivelyEnabled);
            role.SelectedIndex = 1;
            Pump();
            if (flux)
            {
                ClickButton(Find<Button>(w, "RegionSource1"));
                var dialog = Assert.Single(w.OwnedWindows);
                var sources = Find<ComboBox>(dialog, "RegionSourceImage");
                sources.SelectedIndex = 1;
                Pump();
                var preview = Find<Grid>(dialog, "RegionSourcePreview");
                var from = preview.TranslatePoint(new Point(preview.Bounds.Width * .27, preview.Bounds.Height * .24), dialog)!.Value;
                var to = preview.TranslatePoint(new Point(preview.Bounds.Width * .81, preview.Bounds.Height * .83), dialog)!.Value;
                dialog.MouseDown(from, MouseButton.Left);
                dialog.MouseMove(to, RawInputModifiers.LeftMouseButton);
                dialog.MouseUp(to, MouseButton.Left);
                Pump();
                Assert.True(Screenshots.Save(dialog, "bbox-flux-source-picker" + suffix));
                ClickButton(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault));
                await Wait(() => Find<Button>(w, "RegionSource1").Content is TextBlock { Text: "Test reference" });
            }
            else
            {
                var lettering = Find<TextBox>(w, "RegionLettering1");
                lettering.Focus();
                lettering.Text = "ГОРНЫЙ КОФЕ";
            }
            Save(w, (flux ? "bbox-flux-source" : "bbox-ideogram-text") + suffix);
            Click(w, At(w, 20, 220));
            var changed = Assert.Single(s.Document.PromptRegions);
            if (flux)
            {
                Assert.True(changed.Transfer);
                Assert.NotNull(changed.Source?.Reference);
            }
            else
            {
                Assert.True(changed.IsText);
                Assert.Equal("ГОРНЫЙ КОФЕ", changed.Lettering);
            }
            if (!flux)
            {
                typeof(MainWindow).GetMethod("OpenRegionPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(w, [Assert.Single(s.Document.PromptRegions), w.Canvas.ToScreen(new SKPoint(110, 102))]);
                Save(w, "bbox-ideogram-popup" + suffix);
                Click(w, At(w, 20, 220));
            }
            w.Settings.RegionModes[id] = RegionDelivery.Overlay;
            typeof(MainWindow).GetMethod("RefreshAiUi", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, []);
            Pump();
            ClickButton(Find<Button>(w, "RegionPrompt1"));
            Assert.DoesNotContain(w.GetVisualDescendants().OfType<ComboBox>(), box => box.Name == "RegionRole1");
        }
        finally { Close(w); Locale.Language = language; app.ApplyTheme(previousTheme); }
    }

    [AvaloniaFact]
    public void A_new_prompt_box_is_visible_even_when_other_frames_are_hidden()
    {
        var first = EditorSession.NewCanvas(460,300,SKColors.White);
        var w = Open(first);
        try
        {
            var dock = w.GetVisualDescendants().OfType<SideDock>().Single();
            dock.SetVisible(dock.Section("AI Generation"), true);
            w.SelectTool(Tool.PromptRegion);
            first.AddPromptRegion(new(20,20,70,70));
            w.Canvas.ShowPromptRegions = false;
            Pump();
            var start = At(w,110,82);
            var end = At(w,245,168);
            w.MouseDown(start,MouseButton.Left);
            w.MouseMove(end,RawInputModifiers.LeftMouseButton);
            w.MouseUp(end,MouseButton.Left);
            Pump();
            Assert.Equal(2,first.Document.PromptRegions.Count);
            Assert.Equal(2,first.RevealedPromptRegion);
            Save(w,"workflow-bbox-new-visible");
            var second = EditorSession.NewCanvas(460,300,SKColors.White);
            w.AddSession(second);
            Assert.True(w.Canvas.ShowPromptRegions);
            Assert.False(first.PromptRegionsVisible);
        }
        finally { Close(w); }
    }

    [AvaloniaFact]
    public async Task Resources_save_from_a_layer_drop_and_keep_groups_and_cursor_placement()
    {
        var path = Directory.CreateTempSubdirectory("composa-library-workflow-").FullName;
        var library = new ElementLibrary(path);
        var s = EditorSession.NewCanvas(520,320,SKColors.White);
        var text = s.AddText(new(95,80),new TextStyle { Text = "Карточка", FontFamily = "Arial", Size = 22 });
        var language = Locale.Language;
        Locale.Language = "ru";
        var w = new MainWindow(null,url => new ComfyClient(url),path) { Width = 1280, Height = 750 };
        w.Settings.CheckForUpdates = false;
        w.Show(); w.AddSession(s);
        try
        {
            var dock = w.GetVisualDescendants().OfType<SideDock>().Single();
            var section = dock.Section("Resources");
            dock.SetVisible(section,true);
            var panel = (ResourceLibraryPanel)section.Content;
            await panel.Refresh();
            Save(w,"workflow-library-empty");
            Assert.Equal(Locale.T("Open Library Folder"),AutomationProperties.GetName(Find<Button>(panel,"OpenLibraryFolder")));
            Assert.DoesNotContain(panel.GetVisualDescendants().OfType<Button>(),button => button.Name == "SaveLibraryElement");
            var layerPanel = w.GetVisualDescendants().OfType<LayersPanel>().Single();
            typeof(LayersPanel).GetField("externalReferenceDrag",BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(layerPanel,(s,text.Id));
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(LayersPanel.LibrarySelectionDragFormat,text.Id.ToString("N")));
            var panelPoint = new Point(95,100);
            void Drag(Control target, RoutedEvent<DragEventArgs> routed, IDataTransfer transferable, Point point)
                => target.RaiseEvent(new DragEventArgs(routed,transferable,target,point,KeyModifiers.None)
                    { DragEffects = DragDropEffects.Copy | DragDropEffects.Move });
            Drag(panel,DragDrop.DragOverEvent,data,panelPoint);
            Save(w,"workflow-library-save-drop");
            Drag(panel,DragDrop.DropEvent,data,panelPoint);
            await Wait(() => Tiles().Length == 1);
            Drag(panel,DragDrop.DropEvent,data,panelPoint);
            await Wait(() => Tiles().Length == 2);
            Button[] Tiles() => panel.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "LibraryResource").ToArray();
            Point Center(Button button) => button.TranslatePoint(new Rect(button.Bounds.Size).Center,w)!.Value;
            Click(w,Center(Tiles()[0]));
            w.Canvas.Focus(); // A panel rebuild can return keyboard focus to the canvas.
            w.KeyPressQwerty(PhysicalKey.G,RawInputModifiers.Control);
            var layerCount = s.Document.Layers.Count;
            w.KeyPressQwerty(PhysicalKey.J,RawInputModifiers.Control);
            Assert.Equal(layerCount, s.Document.Layers.Count);
            Assert.Equal(text.Id, s.ActiveLayer?.Id);
            Assert.Empty(library.ReadOrganization().Groups);
            Click(w,Center(Tiles()[1]),RawInputModifiers.Control);
            w.Canvas.Focus();
            w.KeyPressQwerty(PhysicalKey.G,RawInputModifiers.Control);
            await Wait(() => library.ReadOrganization().Groups.Length == 1);
            await Wait(() => panel.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "LibraryGroup"));
            Save(w,"workflow-library-expanded");
            var group = Find<Button>(panel,"LibraryGroup");
            Click(w,Center(group));
            await Wait(() => library.ReadOrganization().Groups[0].Collapsed);
            await Wait(() => Tiles().Length == 0);
            Save(w,"workflow-library-collapsed");
            w.Canvas.Focus();
            w.KeyPressQwerty(PhysicalKey.G,RawInputModifiers.Control | RawInputModifiers.Shift);
            await Wait(() => library.ReadOrganization().Groups.Length == 0 && Tiles().Length == 2);
            var before = library.ReadOrganization().Order;
            var dragEntry = ResourceLibraryPanel.DragData(before[1]);
            Drag(Tiles()[0],DragDrop.DropEvent,dragEntry,new Point(8,2));
            await Wait(() => library.ReadOrganization().Order.FirstOrDefault() == before[1]);
            var drop = w.Canvas.ToScreen(new SKPoint(387,232));
            Drag(w.Canvas,DragDrop.DragOverEvent,dragEntry,drop);
            Save(w,"workflow-library-placement");
            Drag(w.Canvas,DragDrop.DropEvent,dragEntry,drop);
            await Wait(() => s.ActiveLayer?.Id != text.Id);
            var frame = EditorSession.LayoutBounds(s.ActiveLayer!);
            Assert.InRange(frame.MidX,386.5f,387.5f);
            Assert.InRange(frame.MidY,231.5f,232.5f);
            Save(w,"workflow-library-inserted");
        }
        finally
        {
            Close(w); Locale.Language = language;
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private static async Task Wait(Func<bool> ready)
    {
        for (int attempt = 0; attempt < 140 && !ready(); attempt++)
        {
            Pump();
            await Task.Delay(15,TestContext.Current.CancellationToken);
        }
        Pump();
        Assert.True(ready());
    }

    private static void ToggleSample(MainWindow window, bool value)
    {
        var check = window.GetVisualDescendants().OfType<CheckBox>().Single(box => box.IsEffectivelyVisible &&
            Equals(box.Content, Locale.T("Sample all layers")));
        check.IsChecked = value;
        Pump();
    }
    private static T Find<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
    private static MainWindow Open(EditorSession s)
    {
        var w = new MainWindow { Width = 1100, Height = 780 };
        w.Settings.CheckForUpdates = false;
        w.Show(); w.AddSession(s); Pump();
        return w;
    }
    private static void Close(MainWindow w)
    {
        foreach (var session in w.Sessions) session.MarkSaved("workflow.cmps");
        w.Close();
    }
    private static Point At(MainWindow w, float x, float y) =>
        w.Canvas.TranslatePoint(w.Canvas.ToScreen(new SKPoint(x,y)),w)!.Value;
    private static void Click(MainWindow w, Point point, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        w.MouseDown(point,MouseButton.Left,modifiers);
        w.MouseUp(point,MouseButton.Left,modifiers);
        Pump();
    }
    private static void ClickButton(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(); }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Save(MainWindow w, string name) { Pump(); Assert.True(Screenshots.Save(w,name)); }
}
