using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.ColorManagement;
using Composa.App.Controls;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class SmartMockupUiTests
{
    [AvaloniaFact]
    public async Task Opening_smart_mockup_analyzes_photo_before_artwork_is_chosen()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_STAMP_TEST_PHOTO") is not { } path) return;
        var cache = Directory.CreateTempSubdirectory("composa-stamp-");
        var analyzer = new MoGeDepth(cache.FullName, () => MoGeVersion.MoGe2);
        var window = new MainWindow(analyzer);
        try
        {
            window.Show();
            var session = (await window.OpenPath(path))!;
            var draft = window.StartSmartMockup(fromPhoto: true)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (draft.Current.Shape?.Photo?.Stamp == null)
            {
                await Task.Delay(20, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Null(draft.Current.Content);
            var fitted = draft.Current.Shape.Photo;
            Assert.InRange(Math.Abs(fitted.Anchor.X - session.Document.Width * .5f), 0, .01f);
            draft.ReplaceContent(Artwork(SKColors.Red, 192, 128));
            Assert.Equal(1.5f, draft.Current.Shape!.Photo!.Stamp!.Aspect);
            Assert.Equal(1, analyzer.InferenceCount);
            session.ApplySmartMockup(draft);
            var layer = session.ActiveLayer;
            Assert.NotNull(layer);
            using var saved = new MemoryStream();
            ProjectFile.Write(session.Document, saved);
            saved.Position = 0;
            var restored = ProjectFile.Read(saved).Find(layer!.Id)!.SmartMockup!;
            Assert.Equal(draft.Current.Shape.Photo.Stamp, restored.Shape!.Photo!.Stamp);
            Assert.NotNull(restored.PhotoDepth);
            session.MarkSaved("stamp-test.cmps", session.History.CurrentId);
        }
        finally
        {
            window.Close();
            cache.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public void Cylinder_direction_is_editable_undoable_and_saved_with_the_mockup()
    {
        var window = new MainWindow { Width = 1320, Height = 840 };
        var owner = EditorSession.NewCanvas(720, 540, SKColors.SlateGray);
        window.Show();
        window.AddSession(owner);
        try
        {
            var draft = window.StartSmartMockup(fromPhoto: true, analyze: false)!;
            draft.ReplaceContent(Artwork(SKColors.Gold, 193, 128));
            var outline = window.GetVisualDescendants().OfType<CheckBox>().Single(control => control.Name == "MockupOutline");
            var masking = window.GetVisualDescendants().OfType<CheckBox>().Single(control => control.Name == "MockupMasking");
            var maskColor = window.GetVisualDescendants().OfType<SliderField>().Single(control => control.Name == "MockupMaskColor");
            Assert.False(outline.IsChecked);
            Assert.True(maskColor.IsVisible);
            Assert.False(maskColor.IsEnabled);
            masking.IsChecked = true;
            Assert.True(maskColor.IsEnabled);
            masking.IsChecked = false;
            Press(window, "MockupCylinder");
            var horizontal = draft.Current.Shape!;
            Assert.False(horizontal.CylinderBendsVertically);
            Press(window, "MockupCylinderBendVertical");
            var vertical = draft.Current.Shape!;
            Assert.True(vertical.CylinderBendsVertically);
            Assert.NotEqual(horizontal.First, vertical.First);
            Assert.Equal(horizontal.Arc, vertical.Arc);
            Assert.Equal(horizontal.Rim, vertical.Rim);
            Press(window, "MockupUndo");
            Assert.Equal(horizontal, draft.Current.Shape);
            Press(window, "MockupRedo");
            Assert.Equal(vertical, draft.Current.Shape);
            Press(window, "MockupCylinderBendHorizontal");
            Assert.False(draft.Current.Shape!.CylinderBendsVertically);
            Press(window, "MockupCylinderBendVertical");
            var rim = window.GetVisualDescendants().OfType<SliderField>().Single(field => field.Name == "MockupCylinderRim");
            Assert.Equal(0, rim.Value);
            Assert.Equal(-24, rim.Minimum);
            Assert.Equal(24, rim.Maximum);
            var neutral = draft.Current.Shape!.First;
            rim.Nudge(-12);
            var negative = draft.Current.Shape!;
            Assert.Equal(-.12f, negative.Rim);
            rim.Nudge(24);
            Assert.Equal(.12f, draft.Current.Shape!.Rim);
            Assert.InRange((draft.Current.Shape.First + negative.First - new SKPoint(2 * neutral.X, 2 * neutral.Y)).Length, 0, .001f);
            rim.Nudge(-24);
            Press(window, "MockupApply");

            using var project = new MemoryStream();
            ProjectFile.Write(owner.Document, project);
            project.Position = 0;
            var opened = ProjectFile.Read(project);
            Assert.True(opened.ActiveLayer!.SmartMockup!.Shape!.CylinderBendsVertically);
            Assert.Equal(-.12f, opened.ActiveLayer.SmartMockup.Shape.Rim);
        }
        finally
        {
            owner.MarkSaved("cylinder-test.cmps", owner.History.CurrentId);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Tanker_photo_places_the_supplied_logo_on_the_cylinder()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TANKER_FIXTURE") is not { } fixture) return;
        var analyzer = new MoGeDepth(Path.Combine(fixture, "map-cache", Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1400, Height = 900 };
        EditorSession? owner = null;
        try
        {
            window.Show();
            owner = (await window.OpenPath(Path.Combine(fixture, "tanker.png")))!;
            var draft = window.StartSmartMockup(fromPhoto: true)!;
            Assert.True(await window.ReplaceMockupFromPath(Path.Combine(fixture, "logo.png"), draft, review: false));
            var width = owner.Document.Width;
            var height = owner.Document.Height;
            foreach (var (u, v, name) in new[] { (.29f, .713f, "side"), (.426f, .713f, "ladder") })
            {
                var anchor = new SKPoint(u * width, v * height);
                Press(window, "MockupFitPhotoSurface");
                if (name == "side")
                {
                    var click = At(window, anchor);
                    window.MouseDown(click, MouseButton.Left);
                    window.MouseUp(click, MouseButton.Left);
                    var started = Stopwatch.StartNew();
                    while (draft.Current.Shape?.Photo == null && started.Elapsed < TimeSpan.FromSeconds(30))
                    {
                        await Task.Delay(10, TestContext.Current.CancellationToken);
                        Dispatcher.UIThread.RunJobs();
                    }
                }
                else Assert.True(await window.FitSmartMockupSurface(anchor));
                var fit = Assert.IsType<PhotoSurfaceMesh>(draft.Current.Shape?.Photo);
                Assert.True(fit.Corners.IsValid);
                Assert.Contains(fit.Coverage, alpha => alpha > 128);
                using var output = DocumentRenderer.Flatten(draft.Preview(false));
                using var png = output.Encode(SKEncodedImageFormat.Png, 100);
                using var file = File.Create(Path.Combine(fixture, $"tanker-{name}.png"));
                png.SaveTo(file);
            }
            Assert.Equal(1, analyzer.InferenceCount);
            Press(window, "MockupCancel");
        }
        finally
        {
            if (owner != null) owner.MarkSaved("tanker-test.cmps", owner.History.CurrentId);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Artwork_moves_distorts_rotates_and_resets_on_canvas()
    {
        var window = new MainWindow { Width = 1320, Height = 840 };
        var owner = EditorSession.NewCanvas(720, 540, SKColors.SlateGray);
        window.Show();
        window.AddSession(owner);
        try
        {
            var draft = window.StartSmartMockup(fromPhoto: true, analyze: false)!;
            draft.ReplaceContent(Artwork(SKColors.Gold, 193, 128));
            var initial = draft.Current;
            var center = initial.Artwork.Matrix.MapPoint(.5f, .5f);
            var destination = center + new SKPoint(55, 13);
            window.MouseDown(At(window, center), MouseButton.Left, RawInputModifiers.Shift);
            window.MouseMove(At(window, destination), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
            window.MouseUp(At(window, destination), MouseButton.Left, RawInputModifiers.Shift);
            center = draft.Current.Artwork.Matrix.MapPoint(.5f, .5f);
            Assert.InRange(Math.Abs(center.X - (destination.X)), 0, 1);
            Assert.InRange(Math.Abs(center.Y - initial.Artwork.Matrix.MapPoint(.5f, .5f).Y), 0, 1);

            window.GetVisualDescendants().OfType<CheckBox>().Single(control => control.Name == "MockupOutline").IsChecked = true;
            var quad = draft.Current.Artwork;
            var top = new SKPoint((quad.TopLeft.X + quad.TopRight.X) / 2, (quad.TopLeft.Y + quad.TopRight.Y) / 2);
            var rotation = At(window, top) - new Vector(0, 26);
            var pivot = At(window, center);
            var to = pivot + new Vector(pivot.Y - rotation.Y, 10);
            window.MouseDown(rotation, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
            window.MouseUp(to, MouseButton.Left, RawInputModifiers.Shift);
            Assert.Equal(90, draft.Current.ManualAngle);

            var corner = draft.Current.Artwork.TopLeft;
            Drag(window, corner, corner + new SKPoint(13, -7));
            Assert.InRange(SKPoint.Distance(corner + new SKPoint(13, -7), draft.Current.Artwork.TopLeft), 0, 1);
            Assert.True(Screenshots.Save(window, "studio-mockup-controls"));
            Press(window, "MockupReset");
            Assert.Equal(initial.Artwork, draft.Current.Artwork);
            Assert.Same(initial.Content, draft.Current.Content);
            Press(window, "MockupCancel");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Native_manual_draft_mask_linked_tab_history_and_project_roundtrip()
    {
        var window = new MainWindow { Width = 1320, Height = 840 };
        var dir = Path.Combine(Path.GetTempPath(), "mockup-project-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(Environment.GetEnvironmentVariable("COMPOSA_MOCKUP_QA") ?? dir, "Ordinary RGB16 mockup.cmps");
        var owner = EditorSession.NewCanvas(720, 540, SKColors.White);
        try
        {
            owner.ChangeColorDepth(ColorDepth.Sixteen);
            owner.AssignColorProfile(RgbProfile.DisplayP3);
            var photo = Pixels.NewWorkingColor(720, 540, ColorDepth.Sixteen, RgbProfile.DisplayP3);
            using (var canvas = new SKCanvas(photo))
            using (var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0,0), new(720, 320),
                [new SKColor(87, 73, 62), new SKColor(218, 190, 150)], null, SKShaderTileMode.Clamp) })
                canvas.DrawRect(0, 0, 720, 540, paint);
            owner.AddImageLayer("Receiving photo", photo, fit: false);
            window.Show();
            window.AddSession(owner);
            var draft = window.StartSmartMockup(fromPhoto: true, analyze: false)!;
            var history = owner.History.Count;
            Assert.NotNull(draft);
            Assert.Same(owner, draft.Parent);
            draft.ReplaceContent(Artwork(SKColors.Gold, 193, 128));
            var photoId = draft.Current.Receiver;
            Assert.NotNull(draft.Current.Content);

            var from = draft.Current.Artwork.TopLeft;
            var to = from + new SKPoint(-34, -10);

            Drag(window, from, to);
            Assert.InRange(SKPoint.Distance(to, draft.Current.Artwork.TopLeft), 0, .1f);
            Assert.Equal(history, owner.History.Count);

            var finalShape = draft.Current.Artwork;
            Press(window, "MockupUndo");
            Assert.NotEqual(finalShape, draft.Current.Artwork);
            Press(window, "MockupRedo");
            Assert.Equal(finalShape, draft.Current.Artwork);
            draft.ReplaceContent(Artwork(SKColors.OrangeRed, 380, 120));
            Assert.Equal(finalShape, draft.Current.Artwork);

            var maskPoint = finalShape.Matrix.MapPoint(.42f, .5f);
            using var previewBeforeMask = DocumentRenderer.Flatten(draft.Preview(false));
            var beforeMask = previewBeforeMask.GetPixel((int)maskPoint.X, (int)maskPoint.Y);
            draft.Paint(maskPoint, maskPoint + new SKPoint(4, -6), 22, reveal: false);
            Assert.NotNull(draft.Current.Cover);
            using var previewAfterMask = DocumentRenderer.Flatten(draft.Preview(false));
            Assert.NotEqual(beforeMask, previewAfterMask.GetPixel((int)maskPoint.X, (int)maskPoint.Y));
            using var actualBefore = DocumentRenderer.Flatten(draft.Preview(true));
            Assert.Equal(actualBefore.GetPixel((int)maskPoint.X, (int)maskPoint.Y),
                previewAfterMask.GetPixel((int)maskPoint.X, (int)maskPoint.Y));

            var retainedMask = draft.Current.Cover;
            draft.ReplaceContent(Artwork(SKColors.OrangeRed, 390, 120));
            Assert.Same(retainedMask, draft.Current.Cover);
            Assert.Equal(finalShape, draft.Current.Artwork);
            draft.SetLighting(.67);
            Press(window, "MockupLinkedDraft");
            Assert.Equal(2, window.Sessions.Count);
            Assert.Same(retainedMask, draft.Current.Cover);
            Press(window, "MockupBefore");
            Assert.True(Screenshots.Save(window, "mockup-draft-before-rgb16"));
            Press(window, "MockupBefore");
            Press(window, "MockupPlane");
            Assert.True(Screenshots.Save(window, "mockup-linked-rgb16"));
            Press(window, "MockupApply");

            Assert.Single(window.Sessions);
            Assert.Equal(history + 1, owner.History.Count);
            var layer = owner.ActiveLayer!;
            Assert.Equal(photoId, layer.SmartMockup!.Receiver);
            Assert.Equal(.67, layer.SmartMockup.Lighting);
            Assert.Same(retainedMask, layer.Mask);
            Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(layer.Pixels!));
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(layer.Pixels!));
            var original = layer.SmartObject!.OpenDocument();
            Assert.Equal(RgbProfile.DisplayP3, original.Profile);
            Assert.Equal(ColorDepth.Sixteen, original.Depth);
        Assert.Equal(0, original.ActiveLayer!.Pixels!.GetPixel(0, 0).Alpha);
        Assert.Equal(370, layer.Pixels!.Width);
        Assert.Equal(100, layer.Pixels.Height);
        Assert.Equal(173, layer.Pixels.GetPixel(0, 0).Alpha);
            var id = layer.Id;
            owner.Undo();
            Assert.Null(owner.Document.Find(id));
            owner.Redo();
            Assert.NotNull(owner.Document.Find(id));

            Assert.Null(await window.SaveTo(owner, file));
            var reopened = ProjectFile.Load(file);
            var reloaded = reopened.Find(id)!;
            Assert.Equal(layer.SmartMockup, reloaded.SmartMockup);
            Assert.Equal(layer.MaskMatrix, reloaded.MaskMatrix);
            Assert.Equal(layer.SmartObject.Width, reloaded.SmartObject!.Width);
            Assert.Equal(RgbProfile.DisplayP3, reopened.Profile);
            using var a = owner.Flatten();
            using var b = DocumentRenderer.Flatten(reopened);
            Assert.InRange(MaxChannelDelta(a.Bytes, b.Bytes), 0, 2f / 65535);
            var second = window.StartSmartMockup()!;
            for (var i = 0; i < 4; i++)
                Assert.InRange(SKPoint.Distance(draft.Current.Artwork.Corners[i], second.Current.Artwork.Corners[i]), 0, .001f);
            Press(window, "MockupCancel");
            Assert.False(owner.IsModified);
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "MockupCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            owner.MarkSaved(file, owner.History.CurrentId);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Real_box_local_model_cache_and_native_gestures()
    {
        // With no local fixture this remains a manual fallback coverage test in ordinary CI.
        var fixtures = Environment.GetEnvironmentVariable("COMPOSA_MOCKUP_QA");
        if (fixtures == null) return;
        var photoPath = Path.Combine(fixtures, "boxship.jpg");
        var decalPath = Path.Combine(fixtures, "editable-label-source.png");
        var evidence = Path.Combine(fixtures, "boxship-native.json");
        var project = Path.Combine(fixtures, "Box with fingers.cmps");
        var cache = Path.Combine(fixtures, "model-cache", Guid.NewGuid().ToString("N"));
        var window = new MainWindow(new MoGeDepth(cache)) { Width = 1440, Height = 920 };
        EditorSession? owner = null;
        try
        {
            window.Show();
            owner = (await window.OpenPath(photoPath))!;
            var draft = window.StartSmartMockup(fromPhoto: true)!;
            Assert.True(await window.ReplaceMockupFromPath(decalPath, draft, review: false));
            var analyzer = window.MockupDepthAnalyzer;
            var load = Stopwatch.StartNew();
            var modelHint = await window.SuggestSmartMockup(new(784, 558));
            var analyzeTime = load.Elapsed.TotalMilliseconds;
            Assert.True(modelHint);
            Assert.Equal(1, analyzer.InferenceCount);
            var suggestion = draft.Current.Artwork;
            load.Restart();
            Assert.True(await window.SuggestSmartMockup(new(784, 558)));
            var cacheTime = load.Elapsed.TotalMilliseconds;
            Assert.Equal(1, analyzer.InferenceCount);
            Assert.Equal(suggestion, draft.Current.Artwork);
            Assert.InRange(suggestion.Bounds.Left, 680, 740);
            Assert.InRange(suggestion.Bounds.Right, 800, 851);
            var manualCorners = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == "MockupPlane");
            var canceled = window.SuggestSmartMockup(new(782, 557));
            manualCorners.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(await canceled);
            Assert.Equal(suggestion, draft.Current.Artwork);
            Assert.True(Screenshots.Save(window, "mockup-box-model-suggestion"));

            // The stage 1 annotations fix the physical face independently of the model.
            draft.SetSurface(new(new(694,544), new(842,551), new(835,668), new(693,667)));
            Press(window, "MockupPlane");
            window.Canvas.ZoomTo(1.2);
            window.Canvas.CenterOn(new SKPoint(745, 607));
            Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<CheckBox>().Single(control => control.Name == "MockupOutline").IsChecked = true;

            var manual = draft.Current.Artwork;
            var top = new SKPoint((manual.TopLeft.X + manual.TopRight.X) / 2, (manual.TopLeft.Y + manual.TopRight.Y) / 2);
            var position = window.Canvas.ToScreen(top);
            var p = window.Canvas.TranslatePoint(position, window)!.Value - new Vector(0, 26);
            var samples = new List<double>();
            window.MouseDown(p, MouseButton.Left);
            for (var i = 1; i <= 24; i++)
            {
                var start = Stopwatch.GetTimestamp();
                window.MouseMove(p + new Vector(i * 0.6, i * 0.18), RawInputModifiers.LeftMouseButton);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            window.MouseUp(p + new Vector(14.4, 4.32), MouseButton.Left);
            Assert.NotEqual(manual, draft.Current.Artwork);
            Press(window, "MockupUndo");
            Assert.Equal(manual, draft.Current.Artwork);

            draft.Paint(new(730, 585), new(738, 608), 5, reveal: false);
            draft.Paint(new(738, 604), new(748, 627), 8.5f, reveal: false);
            draft.Paint(new(749, 626), new(768, 646), 12, reveal: false);
            draft.Paint(new(768, 650), new(855, 680), 17, reveal: false);
            draft.Paint(new(766, 644), new(838, 669), 12, reveal: false);
            Assert.NotNull(draft.Current.Cover);
            Assert.Equal(1, analyzer.InferenceCount);
            Press(window, "MockupPlane");
            Assert.True(Screenshots.Save(window, "mockup-box-fingers-native"));
            window.Width = 1024;
            window.Height = 640;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(window, "mockup-box-compact"));
            Press(window, "MockupApply");
            Assert.Null(await window.SaveTo(owner, project));
            var loaded = ProjectFile.Load(project);
            Assert.NotNull(loaded.ActiveLayer!.SmartMockup);
            Assert.NotNull(loaded.ActiveLayer.Mask);
            Assert.Equal(project, owner.FilePath);
            var freshCache = new MoGeDepth(cache);
            var fromDisk = await freshCache.Analyze(loaded.Find(draft.Current.Receiver)!.Pixels!, CancellationToken.None);
            Assert.Equal(0, freshCache.InferenceCount);
            Assert.True(fromDisk.Width >= 600);
            samples.Sort();
            File.WriteAllText(evidence, JsonSerializer.Serialize(new
            {
                analyzeMs = analyzeTime, cacheMs = cacheTime, depthRuns = analyzer.InferenceCount,
                diskCacheRuns = freshCache.InferenceCount, nativePath = "Avalonia Headless, actual CanvasView and Skia readback",
                width = 1440, height = 920, moveSamplesMs = samples,
                p95MoveMs = samples[(int)Math.Ceiling(samples.Count * .95) - 1],
                proposedCorners = suggestion.Corners.Select(p => new[] { p.X, p.Y }), project,
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "MockupCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            owner?.MarkSaved(project);
            window.Close();
        }
    }


    [AvaloniaTheory]
    [InlineData("raster")]
    [InlineData("text")]
    [InlineData("smart")]
    public async Task Selected_artwork_is_embedded_over_photo_and_Undo_restores_the_two_layer_document(string kind)
    {
        var fixture = Environment.GetEnvironmentVariable("COMPOSA_MOCKUP_QA");
        var path = Path.Combine(fixture ?? Path.GetTempPath(), fixture == null ? Guid.NewGuid().ToString("N") + ".cmps" : $"Two layers — {kind}.cmps");
        var window = new MainWindow { Width = 1280, Height = 820 };
        var owner = EditorSession.NewCanvas(640, 470, new SKColor(197, 172, 133));
        try
        {
            var receiver = owner.ActiveLayer!;
            receiver.Name = "Receiving photograph";
            var design = kind switch
            {
                "text" => owner.AddText(new(60, 54), new TextStyle { Text = "LABEL 42", Size = 36 }),
                "smart" => owner.PlaceSmartObject(Artwork(SKColors.Gold, 160, 100), "Editable smart artwork"),
                _ => owner.AddImageLayer("Raster artwork", Artwork(SKColors.Gold, 160, 100).ActiveLayer!.Pixels!, fit: false)
            };
            var originalSource = design.SmartObject;
            var originalTransform = design.Transform;
            var layerId = design.Id;
            var before = owner.History.Count;
            window.Show();
            window.AddSession(owner);
            var command = window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>()
                .SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => item.Header?.ToString() == "Smart Mockup…");
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "MockupApply");
            var draft = window.StartSmartMockup(design)!;
            Assert.Equal(receiver.Id, draft.Current.Receiver);
            Assert.NotNull(draft.Current.Content);
            var visual = draft.Preview(before: false);
            Assert.Equal(2, visual.Layers.Count);
            Assert.Equal(layerId, visual.ActiveLayer!.Id);
            Assert.NotEqual(originalTransform, visual.ActiveLayer.Transform);
            Press(window, "MockupPlane");
            Press(window, "MockupApply");
            Assert.Equal(2, owner.Document.Layers.Count);
            Assert.Equal(before + 1, owner.History.Count);
            var placed = owner.Document.Find(layerId)!;
            Assert.NotNull(placed.SmartMockup);
            if (kind == "smart") Assert.Same(originalSource, placed.SmartObject);
            Assert.Equal(receiver.Id, placed.SmartMockup!.Receiver);
            owner.Undo();
            Assert.Equal(2, owner.Document.Layers.Count);
            var restored = owner.Document.Find(layerId)!;
            Assert.Null(restored.SmartMockup);
            Assert.Equal(originalTransform, restored.Transform);
            if (kind == "text") Assert.Equal("LABEL 42", restored.Text!.Text);
            owner.Redo();
            Assert.NotNull(owner.Document.Find(layerId)!.SmartMockup);
            Assert.Null(await window.SaveTo(owner, path));
            var reloaded = ProjectFile.Load(path);
            Assert.Equal(2, reloaded.Layers.Count);
            if (kind == "text")
            {
                var close = window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>()
                    .SelectMany(item => item.Items.OfType<MenuItem>()).First(item => item.Header?.ToString() == "Close Project");
                close.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain(owner, window.Sessions);
                var reopened = (await window.OpenPath(path))!;
                var contents = window.OpenSmartObject(reopened.Document.Find(layerId)!);
                var text = contents.ActiveLayer!;
                Assert.Equal("LABEL 42", text.Text!.Text);
                var editor = contents.EditText(text);
                Assert.NotNull(editor);
                editor!.SelectAll();
                editor.Insert("LABEL 43");
                contents.FinishText();
                Assert.Equal("LABEL 43", contents.ActiveLayer!.Text!.Text);
                Assert.True(await window.SaveSmartObjectContents(contents));
                Assert.Equal("LABEL 43", reopened.Document.Find(layerId)!.SmartObject!.OpenDocument().ActiveLayer!.Text!.Text);
                Assert.Null(await window.SaveTo(reopened, path));
                Assert.Equal("LABEL 43", ProjectFile.Load(path).Find(layerId)!.SmartObject!.OpenDocument().ActiveLayer!.Text!.Text);
            }
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "MockupCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            owner.MarkSaved(path);
            window.Close();
        }
    }


    [AvaloniaFact]
    public async Task Mockup_surfaces_from_the_menu_share_editable_artwork_and_a_document_mask()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_MOCKUP_SURFACE_QA") is not { } qa) return;
        var analyzer = new MoGeDepth(Path.Combine(qa, "cache-" + Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1400, Height = 865 };
        window.Show();
        try
        {
            var art = SurfaceLabel("NORTH FIELD", new SKColor(30, 55, 86));
            var alternate = SurfaceLabel("FIELD EDITION", new SKColor(76, 48, 105));
            ProjectFile.Save(art, Path.Combine(qa, "North Field · replaceable artwork.cmps"));
            foreach (var (file, mode) in new[] { ("boxclean", MockupSurfaceKind.LinkedPlanes), ("cylinder", MockupSurfaceKind.Cylinder), ("fabric", MockupSurfaceKind.Fabric) })
            {
                var owner = (await window.OpenPath(Path.Combine(qa, "inputs", file + ".jpg")))!;
                owner.ChangeColorDepth(ColorDepth.Sixteen);
                owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
                var receiver = owner.ActiveLayer!;
                using var original = owner.Flatten();
                Save(original, file + "-before");
                var width = owner.Document.Width;
                var height = owner.Document.Height;
                SKPoint P(float x, float y) => new(x * width, y * height);
                var quad = mode switch
                {
                    MockupSurfaceKind.LinkedPlanes => new MockupQuad(P(.18342f,.29442f), P(.81491f,.31907f), P(.80867f,.69170f), P(.19344f,.65228f)),
                    MockupSurfaceKind.Cylinder => new MockupQuad(P(.15384f,.26195f), P(.81499f,.26195f), P(.81499f,.62409f), P(.15384f,.62409f)),
                    _ => new MockupQuad(P(.07811f,.41358f), P(.23078f,.46424f), P(.19540f,.61520f), P(.04992f,.56629f))
                };
                Menu("Smart Mockup from Photo…");
                var draft = window.StartSmartMockup(fromPhoto: true)!;
                Assert.Equal(receiver.Id, draft.Current.Receiver);
                draft.ReplaceContent(art);
                draft.SetSurface(quad);
                draft.SetLighting(.85);
                    using var flat = DocumentRenderer.Flatten(draft.Preview(false));
                Save(flat, file + "-flat");
                var source = draft.Current.Content;
                    Press(window, mode switch
                {
                    MockupSurfaceKind.LinkedPlanes => "MockupFaces",
                    MockupSurfaceKind.Cylinder => "MockupCylinder",
                    _ => "MockupFabric"
                });
                Assert.Equal(mode, draft.SurfaceKind);
                Assert.Same(source, draft.Current.Content);
                var profile = draft.Current.Shape!;
                // Start one handle off its calibrated position and drag it onto the photo landmark.
                var target = mode switch
                {
                    MockupSurfaceKind.LinkedPlanes => P(.43182f, .40682f),
                    MockupSurfaceKind.Cylinder => P(.48441f, .28279f),
                    _ => P(.12188f, .50176f)
                };
                var startHandle = target + P(.008f, -.012f);
                if (mode == MockupSurfaceKind.LinkedPlanes)
                    profile = profile with { First = startHandle, Second = P(.43444f,.82790f), Join = .44f };
                else if (mode == MockupSurfaceKind.Fabric)
                    profile = profile with { Fabric = new(P(.14032f,.42184f), P(.21217f,.53765f),
                        P(.10669f,.58570f), P(.06490f,.48862f), startHandle) };
                else profile = profile with { Arc = 144, First = startHandle, Second = P(.48441f,.65882f) };
                Assert.True(draft.SetSurfaceGeometry(quad, profile));
                var index = mode == MockupSurfaceKind.Fabric ? 8 : 4;
                var handle = draft.Handles(draft.Current)[index];
                var desired = target;
                var samples = new List<double>();
                var from = At(window, handle);
                var to = At(window, desired);
                window.MouseDown(from, MouseButton.Left, RawInputModifiers.Control);
                for (var i = 1; i <= 16; i++)
                {
                    var started = Stopwatch.GetTimestamp();
                    window.MouseMove(from + (to - from) * (i / 16.0), RawInputModifiers.LeftMouseButton);
                    Assert.True(await window.WaitMockupGesture());
                    Dispatcher.UIThread.RunJobs();
                    _ = Screenshots.RenderAndReadback(window);
                    samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                window.MouseUp(to, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                var savedShape = draft.Current.Shape!;
                var errorPx = SKPoint.Distance(desired, draft.Handles(draft.Current)[index]);
                Assert.InRange(errorPx, 0, 1.2f);
                Assert.Equal(0, analyzer.InferenceCount);
                Press(window, "MockupUndo");
                Assert.Equal(profile, draft.Current.Shape);
                Press(window, "MockupRedo");
                Assert.Equal(savedShape, draft.Current.Shape);
                draft.SetLighting(0);
                using var unlit = DocumentRenderer.Flatten(draft.Preview(false));
                Save(unlit, file + "-surface-no-light");
                draft.SetLighting(.85);
                using var lit = DocumentRenderer.Flatten(draft.Preview(false));
                Save(lit, file + "-surface-with-light");
                var lightChange = Differences(lit, unlit, quad.Bounds);
                var warpChange = Differences(lit, flat, quad.Bounds);
                Assert.True(lightChange.Changed > 250, $"{mode}: light changes {lightChange.Changed}px.");
                Assert.True(warpChange.Changed > 250, $"{mode}: shape changes {warpChange.Changed}px.");

                var mark = mode switch
                {
                    MockupSurfaceKind.LinkedPlanes => P(.31f,.51f), MockupSurfaceKind.Cylinder => P(.51f,.47f), _ => P(.122f,.501f)
                };
                draft.Paint(mark, mark + P(.012f,.012f), 22, reveal: false);
                var mask = draft.Current.Cover;
                Assert.NotNull(mask);
                using var masked = DocumentRenderer.Flatten(draft.Preview(false));
                Assert.Equal(original.GetPixel((int)mark.X, (int)mark.Y), masked.GetPixel((int)mark.X, (int)mark.Y));
                draft.ReplaceContent(alternate);
                Assert.Equal(savedShape, draft.Current.Shape);
                Assert.Same(mask, draft.Current.Cover);
                Assert.True(await window.ReplaceMockupFromPath(Path.Combine(qa, "North Field · replaceable artwork.cmps"), draft, review: false));
                Assert.Equal(savedShape, draft.Current.Shape);
                Assert.Same(mask, draft.Current.Cover);
                Assert.True(Screenshots.Save(window, "stage7-mockup-" + file));
                if (mode == MockupSurfaceKind.Fabric)
                {
                    Press(window, "MockupLinkedDraft");
                    Assert.Equal(2, window.Sessions.Count);
                    Assert.Equal(savedShape, draft.Current.Shape);
                    Assert.Same(mask, draft.Current.Cover);
                }
                Press(window, "MockupApply");
                var applied = owner.ActiveLayer!;
                Assert.Equal(savedShape, applied.SmartMockup!.Shape);
                Assert.Equal(quad, applied.SmartMockup.Artwork);
                Assert.Same(mask, applied.Mask);
                owner.Undo();
                Assert.Null(owner.Document.Find(applied.Id));
                owner.Redo();
                Assert.NotNull(owner.Document.Find(applied.Id)!.SmartMockup);
                var output = Path.Combine(qa, file + " · editable surface.cmps");
                Assert.Null(await window.SaveTo(owner, output));
                using var final = owner.Flatten();
                Save(final, file + "-after");
                Menu("Close Project");
                Assert.DoesNotContain(owner, window.Sessions);
                var loaded = (await window.OpenPath(output))!;
                var restored = loaded.Document.Find(applied.Id)!;
                Assert.Equal(savedShape, restored.SmartMockup!.Shape);
                Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(restored.Pixels!));
                Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(restored.Pixels!));
                Assert.Equal(mask!.Bytes, restored.Mask!.Bytes);
                using var reopen = loaded.Flatten();
                var reopenChange = Differences(reopen, final, quad.Bounds);
                Assert.Equal(0, reopenChange.Changed);
                var oldSource = restored.SmartObject!;
                var oldAppearance = restored.Pixels!;
                var oldTransform = restored.Transform;
                var oldMask = restored.Mask;
                loaded.ReplaceSmartObject(oldSource, alternate);
                var changed = loaded.Document.Find(applied.Id)!;
                Assert.Equal(oldSource.Id, changed.SmartObject!.Id);
                Assert.Equal(savedShape, changed.SmartMockup!.Shape);
                Assert.Equal(oldTransform, changed.Transform);
                Assert.Same(oldMask, changed.Mask);
                Assert.NotSame(oldAppearance, changed.Pixels);
                Assert.False(oldAppearance.Bytes.SequenceEqual(changed.Pixels!.Bytes));
                loaded.Undo();
                var editor = window.StartSmartMockup(loaded.Document.Find(applied.Id))!;
                Assert.Equal(savedShape, editor.Current.Shape);
                Assert.Equal(quad, editor.Current.Artwork);
                Press(window, "MockupCancel");
                loaded.MarkEmbeddedSaved();
                Menu("Close Project");
                Assert.DoesNotContain(loaded, window.Sessions);
                File.WriteAllText(Path.Combine(qa,file + "-metrics.json"), JsonSerializer.Serialize(new
                {
                    surface = mode.ToString(), width, height, errorPx, lightChange, warpChange, reopenChange,
                    p95Ms = samples.Order().ElementAt((int)Math.Ceiling(samples.Count * .95) - 1),
                    samples, inferenceCount = analyzer.InferenceCount, output
                }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            }
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "MockupCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var owner in window.Sessions) owner.MarkEmbeddedSaved();
            window.Close();
        }

        void Save(SKBitmap bitmap, string name) => ImageFiles.Save(bitmap, Path.Combine(qa, name + ".png"), ExportFormat.Png);
        void Menu(string name)
        {
            window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>()
                .SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => item.Header?.ToString() == name)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        static (int Changed, double MeanDelta) Differences(SKBitmap a, SKBitmap b, SKRect rect)
        {
            var count = 0;
            var total = 0d;
            var samples = 0;
            for (var y = Math.Max(0, (int)rect.Top); y < Math.Min(a.Height, (int)rect.Bottom); y += 2)
            for (var x = Math.Max(0, (int)rect.Left); x < Math.Min(a.Width, (int)rect.Right); x += 2)
            {
                var p = a.GetPixel(x,y);
                var q = b.GetPixel(x,y);
                var diff = (Math.Abs(p.Red-q.Red) + Math.Abs(p.Green-q.Green) + Math.Abs(p.Blue-q.Blue)) / 3d;
                if (diff > 2) count++;
                total += diff;
                samples++;
            }
            return (count, total / Math.Max(1,samples));
        }
    }

    private static Document SurfaceLabel(string title, SKColor tone)
    {
        var doc = new Document(630, 370) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        var image = Pixels.NewWorkingColor(doc.Width, doc.Height, doc.Depth, doc.Profile);
        using var canvas = new SKCanvas(image);
        using var paint = new SKPaint { IsAntialias = true, Color = tone.WithAlpha(232) };
        canvas.DrawRoundRect(new SKRect(8,10,622,360),18,18,paint);
        paint.Color = new SKColor(241,229,204);
        paint.StrokeWidth = 3;
        paint.Style = SKPaintStyle.Stroke;
        using (var path = new SKPath())
        {
            path.MoveTo(38, 258);
            path.LineTo(128, 175);
            path.LineTo(189, 221);
            path.LineTo(280, 156);
            path.LineTo(353, 217);
            path.LineTo(417, 173);
            path.LineTo(522, 244);
            path.LineTo(588, 201);
            canvas.DrawPath(path,paint);
        }
        canvas.DrawLine(39,277,590,277,paint);
        foreach (var x in Enumerable.Range(0,12).Select(i => 40 + i * 50))
            canvas.DrawLine(x,292,x,299,paint);
        paint.Style = SKPaintStyle.Fill;
        using var face = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);
        using var heading = new SKFont(face, 55);
        using var label = new SKFont(face, 20);
        canvas.DrawText(title,38,100,heading,paint);
        canvas.DrawText("EXPLORATION SERIES  /  023",40,135,label,paint);
        canvas.DrawText("ATLAS  ·  RESEARCH EDITION",40,333,label,paint);
        doc.Layers.Add(Layer.Raster("North Field · graphic", image));
        return doc;
    }

    private static float MaxChannelDelta(byte[] first, byte[] second)
    {
        Assert.Equal(first.Length, second.Length);
        var a = MemoryMarshal.Cast<byte, float>(first);
        var b = MemoryMarshal.Cast<byte, float>(second);
        float max = 0;
        for (var i = 0; i < a.Length; i++) max = Math.Max(max, Math.Abs(a[i] - b[i]));
        return max;
    }

    private static Document Artwork(SKColor color, int width, int height)
    {
        var document = new Document(width, height) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        var image = Pixels.NewWorkingColor(width, height, document.Depth, document.Profile);
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint { Color = color.WithAlpha(173) })
            canvas.DrawRect(10, 10, width - 20, height - 20, paint);
        document.InsertAboveActive(Layer.Raster("Artwork", image));
        return document;
    }

    private static void Press(MainWindow window, string id, bool requireEnabled = true)
    {
        Dispatcher.UIThread.RunJobs();
        if (id is "MockupUndo" or "MockupRedo")
        {
            window.Canvas.Focus();
            window.KeyPressQwerty(id == "MockupUndo" ? PhysicalKey.Z : PhysicalKey.Y, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            return;
        }
        if (id is "MockupLinkedDraft" or "MockupFaces" or "MockupCylinder" or "MockupFabric")
        {
            var compare = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == "MockupBefore");
            var menu = (MenuFlyout)compare.ContextFlyout!;
            menu.Items.OfType<MenuItem>().Single(item => item.Name == id).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            return;
        }
        var control = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == id);
        if (requireEnabled) Assert.True(control.IsEnabled, id);
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static Point At(MainWindow window, SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;

    private static void Drag(MainWindow window, SKPoint from, SKPoint to)
    {
        var a = At(window, from);
        var b = At(window, to);
        window.MouseDown(a, MouseButton.Left, RawInputModifiers.Control);
        for (var i = 1; i <= 8; i++) window.MouseMove(a + (b - a) * (i / 8d), RawInputModifiers.LeftMouseButton);
        window.MouseUp(b, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}
