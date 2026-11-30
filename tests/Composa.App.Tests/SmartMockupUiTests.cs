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
            var draft = window.StartSmartMockup(fromPhoto: true)!;
            var history = owner.History.Count;
            Assert.NotNull(draft);
            Assert.Same(owner, draft.Parent);
            draft.ReplaceContent(Artwork(SKColors.Gold, 193, 128));
            var photoId = draft.Current.Receiver;
            Assert.NotNull(draft.Current.Content);
            Press(window, "MockupAfter", requireEnabled: false);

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
            Press(window, "MockupAfter", requireEnabled: false);

            var maskPoint = finalShape.Matrix.MapPoint(.42f, .5f);
            using var previewBeforeMask = DocumentRenderer.Flatten(draft.Preview(false));
            var beforeMask = previewBeforeMask.GetPixel((int)maskPoint.X, (int)maskPoint.Y);
            Press(window, "MockupHide");
            Drag(window, maskPoint, maskPoint + new SKPoint(4, -6));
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
            Press(window, "MockupAfter");
            Press(window, "MockupEditCorners");
            Assert.True(Screenshots.Save(window, "mockup-linked-rgb16"));
            Press(window, "MockupCompactApply");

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
            Assert.Equal(0, layer.Pixels!.GetPixel(0, 0).Alpha);
            Assert.Equal(173, layer.Pixels.GetPixel(30, 30).Alpha);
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
            OpenManualControls(window);
            var manualCorners = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == "MockupEditCorners");
            var canceled = window.SuggestSmartMockup(new(782, 557));
            manualCorners.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(await canceled);
            Assert.Equal(suggestion, draft.Current.Artwork);
            Assert.True(Screenshots.Save(window, "mockup-box-model-suggestion"));

            // The stage 1 annotations fix the physical face independently of the model.
            draft.SetSurface(new(new(694,544), new(842,551), new(835,668), new(693,667)));
            Press(window, "MockupEditCorners");
            window.Canvas.ZoomTo(1.2);
            window.Canvas.CenterOn(new SKPoint(745, 607));
            Dispatcher.UIThread.RunJobs();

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

            Press(window, "MockupHide");
            BrushSize(window, 10);
            Drag(window, new(730, 585), new(738, 608));
            BrushSize(window, 17);
            Drag(window, new(738, 604), new(748, 627));
            BrushSize(window, 24);
            Drag(window, new(749, 626), new(768, 646));
            BrushSize(window, 34);
            Drag(window, new(768, 650), new(855, 680));
            BrushSize(window, 24);
            Drag(window, new(766, 644), new(838, 669));
            Assert.NotNull(draft.Current.Cover);
            Assert.Equal(1, analyzer.InferenceCount);
            Press(window, "MockupEditCorners");
            Assert.True(Screenshots.Save(window, "mockup-box-fingers-native"));
            window.Width = 1024;
            window.Height = 640;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(window, "mockup-box-compact"));
            Press(window, "MockupCompactApply");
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
            if (SceneGeometryChannel.Enabled)
            {
                var command = window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>()
                    .SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => item.Header?.ToString() == "Smart Mockup…");
                command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "MockupApply");
            }
            var draft = window.StartSmartMockup(design)!;
            Assert.Equal(receiver.Id, draft.Current.Receiver);
            Assert.NotNull(draft.Current.Content);
            var visual = draft.Preview(before: false);
            Assert.Equal(2, visual.Layers.Count);
            Assert.Equal(layerId, visual.ActiveLayer!.Id);
            Assert.NotEqual(originalTransform, visual.ActiveLayer.Transform);
            Press(window, "MockupEditCorners");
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
                    MockupSurfaceKind.LinkedPlanes => new MockupQuad(P(.165f,.222f), P(.842f,.228f), P(.842f,.764f), P(.177f,.744f)),
                    MockupSurfaceKind.Cylinder => new MockupQuad(P(.156f,.254f), P(.815f,.253f), P(.815f,.823f), P(.146f,.823f)),
                    _ => new MockupQuad(P(.367f,.302f), P(.890f,.347f), P(.843f,.811f), P(.312f,.755f))
                };
                Menu("Smart Mockup from Photo…");
                var draft = window.StartSmartMockup(fromPhoto: true)!;
                Assert.Equal(receiver.Id, draft.Current.Receiver);
                draft.ReplaceContent(art);
                draft.SetSurface(quad);
                draft.SetLighting(.85);
                Press(window, "MockupAfter", requireEnabled: false);
                using var flat = DocumentRenderer.Flatten(draft.Preview(false));
                Save(flat, file + "-flat");
                var source = draft.Current.Content;
                OpenManualControls(window);
                var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(control => control.Name == "MockupSurfaceKind");
                picker.SelectedIndex = (int)mode;
                Assert.Equal(mode, draft.SurfaceKind);
                Assert.Same(source, draft.Current.Content);
                var profile = draft.Current.Shape!;
                if (mode == MockupSurfaceKind.LinkedPlanes)
                    profile = profile with { First = P(.420f,.300f), Second = P(.431f,.940f), Join = .37f };
                else if (mode == MockupSurfaceKind.Fabric)
                    profile = profile with { Fabric = profile.Fabric! with { Top = P(.63f,.265f), Right = P(.925f,.552f), Center = P(.625f,.474f) } };
                else profile = profile with { Arc = 161 };
                Assert.True(draft.SetSurfaceGeometry(quad, profile));
                Press(window, "MockupEditCorners");
                var index = mode == MockupSurfaceKind.Fabric ? 8 : 4;
                var handle = draft.Handles(draft.Current)[index];
                var desired = handle + (mode == MockupSurfaceKind.Fabric ? P(.027f,.035f) : mode == MockupSurfaceKind.LinkedPlanes ? P(.010f,.014f) : P(.018f,.022f));
                var samples = new List<double>();
                var from = At(window, handle);
                var to = At(window, desired);
                window.MouseDown(from, MouseButton.Left);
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
                    MockupSurfaceKind.LinkedPlanes => P(.31f,.51f), MockupSurfaceKind.Cylinder => P(.51f,.47f), _ => P(.64f,.47f)
                };
                Press(window, "MockupHide");
                Drag(window, mark, mark + P(.012f,.012f));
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
                Press(window, "MockupEditCorners");
                Assert.True(Screenshots.Save(window, "stage7-mockup-" + file));
                if (mode == MockupSurfaceKind.Fabric)
                {
                    Press(window, "MockupLinkedDraft");
                    Assert.Equal(2, window.Sessions.Count);
                    Assert.Equal(savedShape, draft.Current.Shape);
                    Assert.Same(mask, draft.Current.Cover);
                }
                Press(window, "MockupCompactApply");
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
                Press(window, "MockupCompactCancel");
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
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "MockupCompactCancel") is { } cancel)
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

    private static void OpenManualControls(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        var toggle = window.GetVisualDescendants().OfType<Expander>().Single(control => control.Name == "MockupManualControls");
        toggle.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(MainWindow window, string id, bool requireEnabled = true)
    {
        if (id is "MockupEditCorners" or "MockupSuggestPlane") OpenManualControls(window);
        Dispatcher.UIThread.RunJobs();
        var control = window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == id);
        if (requireEnabled) Assert.True(control.IsEnabled, id);
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void BrushSize(MainWindow window, int diameter)
    {
        var field = window.GetVisualDescendants().OfType<SliderField>().Single(c => c.Name == "MockupBrushSize");
        Assert.True(field.Focus());
        var direction = diameter < field.Value ? PhysicalKey.ArrowLeft : PhysicalKey.ArrowRight;
        int steps = (int)Math.Abs(diameter - field.Value);
        for (var i = 0; i < steps; i++) window.KeyPressQwerty(direction, RawInputModifiers.None);
        Assert.Equal(diameter, field.Value);
    }

    private static Point At(MainWindow window, SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;

    private static void Drag(MainWindow window, SKPoint from, SKPoint to)
    {
        var a = At(window, from);
        var b = At(window, to);
        window.MouseDown(a, MouseButton.Left);
        for (var i = 1; i <= 8; i++) window.MouseMove(a + (b - a) * (i / 8d), RawInputModifiers.LeftMouseButton);
        window.MouseUp(b, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}
