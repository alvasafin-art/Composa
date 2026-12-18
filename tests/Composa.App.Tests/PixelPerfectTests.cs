using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class PixelPerfectTests
{
    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic, "en")]
    [InlineData(EditorTheme.DarkNeutral, "ru")]
    [InlineData(EditorTheme.LightNeutral, "ru")]
    public void Toggle_shows_the_full_localized_tooltip_in_the_narrow_panel(EditorTheme theme, string language)
    {
        var app = Assert.IsType<App>(Application.Current);
        var previous = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var window = new MainWindow { Width = 800, Height = 520 };
        try
        {
            app.ApplyTheme(theme);
            window.Settings.CheckForUpdates = false;
            window.Show();
            window.AiTasks.SetConnectedForTests(PartnerImageTests.Capabilities());
            var session = EditorSession.NewCanvas(420, 320, SKColors.White);
            window.AddSession(session);
            session.SelectRect(new SKRect(50, 50, 160, 100));
            var panel = GenerationDockTests.OpenEditPrompt(window);
            Screenshots.WaitForCanvas(window);
            var toggle = Assert.Single(panel.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
                button => button.Name == "AiPixelAlignment");
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.Equal("Pixel Perfect", AutomationProperties.GetName(toggle));
            var text = Assert.IsType<TextBlock>(ToolTip.GetTip(toggle));
            var pointer = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window);
            window.MouseMove(pointer!.Value);
            ToolTip.SetIsOpen(toggle, true);
            Assert.True(Screenshots.Save(window, $"pixel-perfect-{theme}-{language}"));
            Assert.Contains(window.GetVisualDescendants().OfType<ToolTip>(),
                tip => tip.IsEffectivelyVisible && ReferenceEquals(tip.Content, text));
            var expected = language == "ru"
                ? "Позволяет сохранить исходные пиксели вне области редактирования без искажений и в оригинальном качестве. Иногда может некорректно отработать при удалении, перемещении объектов или с полупрозрачными вставками"
                : "Preserves the original pixels outside the edited area without distortion or loss of quality. It may sometimes work incorrectly when removing or moving objects or when working with semi-transparent inserts.";
            Assert.Equal(expected, text.Text);
        }
        finally
        {
            window.Close();
            Locale.Language = previous.Language;
            app.ApplyTheme(previous.CurrentTheme);
        }
    }

    [Fact]
    public void Original_size_repeats_edges_and_corners_and_never_extends_the_mask()
    {
        using var source = Pixels.NewColor(573, 379);
        using var mask = Pixels.NewMask(573, 379);
        source.Erase(SKColors.Green);
        source.SetPixel(0, 0, SKColors.Red);
        source.SetPixel(572, 378, SKColors.Blue);
        source.SetPixel(100, 0, SKColors.Yellow);
        mask.Erase(SKColors.White);
        var bounds = source.Info.Rect;
        var frame = PixelPerfectFrame.Create(bounds, new() { Task = AiTaskKind.ImageEdit,
            Settings = new() { Width = 1024, Height = 1024, Values = new() { ["imageOriginalSize"] = true } } });
        Assert.Equal(new SKSizeI(576, 384), frame.Size);
        Assert.Equal(SKRectI.Create(1, 2, 573, 379), frame.Content);
        using var padded = frame.Pad(source, bounds);
        using var coverage = frame.Pad(mask, bounds, mask: true);
        Assert.Equal(SKColors.Red, padded.GetPixel(0, 0));
        Assert.Equal(SKColors.Yellow, padded.GetPixel(101, 0));
        Assert.Equal(SKColors.Blue, padded.GetPixel(575, 383));
        Assert.Equal(0, coverage.GetPixel(0, 0).Alpha);
        Assert.Equal(255, coverage.GetPixel(1, 2).Alpha);
        Assert.Equal(0, coverage.GetPixel(574, 380).Alpha);
        using var restored = frame.Restore(Pixels.Clone(padded), source, bounds, TestContext.Current.CancellationToken);
        Assert.True(source.GetPixelSpan().SequenceEqual(restored.GetPixelSpan()));
    }

    [Theory]
    [InlineData(QwenImageWorkflow.EngineId)]
    [InlineData(Flux3Workflow.EngineId)]
    [InlineData(IdeogramWorkflow.EngineId)]
    public void Fill_keeps_the_clean_latent_and_noise_mask_in_the_same_frame(string engine)
    {
        var session = EditorSession.NewCanvas(173, 121, SKColors.Gray);
        session.SelectRect(new SKRect(55, 30, 104, 86));
        var request = new AiTaskRequest { Task = AiTaskKind.GenerativeFill, EngineId = engine, Prompt = "Recolor" };
        using var inputs = AiTaskInputPreparer.Prepare(session, request);
        using var edit = new QwenImageInputs(inputs, request);
        var box = edit.ContentBounds;
        Assert.Equal(edit.Bounds.Size, box.Size);
        Assert.Equal(edit.Images["sourceImage"].Bytes, edit.Images["latentSource"].Bytes);
        var noise = edit.Images["noiseMask"];
        Assert.Equal(edit.Images["sourceImage"].Info.Size, noise.Info.Size);
        Assert.Equal(255, noise.GetPixel(box.Left + 80 - edit.Bounds.Left, box.Top + 55 - edit.Bounds.Top).Alpha);
        if (box.Top > 0) Assert.Equal(0, noise.GetPixel(box.MidX, 0).Alpha);
        var model = Pixels.Clone(edit.Images["sourceImage"]);
        using (var canvas = new SKCanvas(model))
        using (var paint = new SKPaint { Color = SKColors.Red })
            canvas.DrawRect(box.Left + 65 - edit.Bounds.Left, box.Top + 40 - edit.Bounds.Top, 30, 30, paint);
        using var output = edit.Finish(model, TestContext.Current.CancellationToken);
        Assert.Equal(SKColors.Red, output.GetPixel(65, 40));
        Assert.Equal(SKColors.Gray, output.GetPixel(64, 40));
        Assert.Equal(SKColors.Gray, inputs.ContextImage.GetPixel(65, 40));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Flux2_restores_only_unchanged_pixels_and_keeps_the_edit_undoable(bool enabled, bool fill)
    {
        var session = EditorSession.NewCanvas(173, 121, SKColors.Gray);
        if (fill) session.SelectRect(new SKRect(53, 30, 116, 94));
        var request = new AiTaskRequest
        {
            Task = fill ? AiTaskKind.GenerativeFill : AiTaskKind.ImageEdit,
            AlignMaskedEdits = enabled, Prompt = "Make it red", EngineId = "flux2-klein-intel-xpu",
            Settings = new() { Width = 173, Height = 121, Values = new() { ["imageOriginalSize"] = true } }
        };
        using var prepared = AiTaskInputPreparer.Prepare(session, request);
        var bounds = fill ? prepared.MaskPlan!.Bounds : prepared.SourceImage.Info.Rect;
        var frame = PixelPerfectFrame.Create(bounds, request);
        var dx = enabled ? frame.Content.Left - bounds.Left : 0;
        var dy = enabled ? frame.Content.Top - bounds.Top : 0;
        SKBitmap ModelResult()
        {
            var size = enabled ? frame.Size : bounds.Size;
            var bitmap = Pixels.NewColor(size.Width, size.Height);
            bitmap.Erase(new SKColor(130, 130, 130));
            using var canvas = new SKCanvas(bitmap);
            using var paint = new SKPaint { Color = SKColors.Red, IsAntialias = true };
            canvas.DrawRect(66 + dx, 45 + dy, 32, 32, paint);
            canvas.DrawCircle(98 + dx, 63 + dy, 7.5f, paint);
            return bitmap;
        }

        // Render the previous, full-frame insertion with the same finishing
        // and placement, including the independent selection mask for Fill.
        var expected = EditorSession.NewCanvas(173, 121, SKColors.Gray);
        if (enabled)
        {
            using var editable = fill ? new EditableMaskedWorkflow(prepared, request) : null;
            var finished = editable != null ? editable.Finish(ModelResult(), TestContext.Current.CancellationToken)
                : frame.Restore(ModelResult(), prepared.ContextImage, bounds, TestContext.Current.CancellationToken);
            AiTaskService.Insert(new EditorCommandService(expected), request.Task,
                fill ? AiOutputMode.NewLayerWithMask : AiOutputMode.NewLayer, [finished], prepared.TargetBounds,
                prepared, localOutputMask: editable?.Mask);
        }
        var fake = new AiVariantsTests.Connection
        {
            InspectUpload = (name, image) =>
            {
                if (name != "sourceImage") return;
                Assert.Equal(enabled ? frame.Size : bounds.Size, image.Info.Size);
                Assert.Equal(SKColors.Gray, image.GetPixel(0, 0));
            },
            DownloadImage = ModelResult
        };
        var service = new AiTaskService(() => "http://localhost:8188",
            Path.Combine(AppContext.BaseDirectory, "ai", "engines"), _ => fake);
        await service.RunAsync(new EditorCommandService(session), request, TestContext.Current.CancellationToken);
        var graph = Assert.Single(fake.Graphs);
        if (fill)
        {
            var mask = graph["composa_edit_padded_mask"]!["inputs"]!;
            Assert.Equal(frame.Content.Left, mask["x"]!.GetValue<int>());
            Assert.Equal(frame.Content.Top, mask["y"]!.GetValue<int>());
            Assert.Equal("sourceImage.png", graph["composa_edit_size"]!["inputs"]!["image"]!.GetValue<string>());
            Assert.NotNull(session.ActiveLayer!.Mask);
        }
        else if (enabled)
        {
            var scale = graph["scaleSource"]!["inputs"]!;
            Assert.Equal(frame.Size.Width, scale["width"]!.GetValue<int>());
            Assert.Equal(frame.Size.Height, scale["height"]!.GetValue<int>());
        }
        var layer = session.ActiveLayer!;
        using var rendered = session.Flatten();
        Assert.Equal(SKColors.Red, rendered.GetPixel(66, 45));
        Assert.Equal(enabled ? SKColors.Gray : new SKColor(130, 130, 130), rendered.GetPixel(54, 31));
        if (enabled)
        {
            using var previous = expected.Flatten();
            Assert.True(previous.GetPixelSpan().SequenceEqual(rendered.GetPixelSpan()));
            Assert.True(layer.Pixels!.Width < 173);
            Assert.True(layer.Pixels.Height < 121);
            Assert.Equal(layer.Pixels.Info.Size, layer.Mask!.Info.Size);
            Assert.True(layer.MaskEnabled);
            Assert.Equal(SKColorType.Alpha8, layer.Mask.ColorType);
            Assert.True(layer.Transform.X > 0 && layer.Transform.Y > 0);

            session.EditingMask = true;
            session.Fill(SKColors.Black);
            using var hidden = session.Flatten();
            Assert.Equal(SKColors.Gray, hidden.GetPixel(66, 45));
            session.Undo();
            using var restored = session.Flatten();
            Assert.True(rendered.GetPixelSpan().SequenceEqual(restored.GetPixelSpan()));
        }
        else
        {
            Assert.Equal(new SKSizeI(173, 121), layer.Pixels!.Info.Size);
            Assert.Null(layer.Mask);
        }
        session.Undo();
        Assert.Single(session.Document.Layers);
        Assert.Equal(SKColors.Gray, session.ActiveLayer!.Pixels!.GetPixel(66, 45));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Size_hint_and_fill_use_the_same_frame(bool original)
    {
        var catalog = new EngineCatalog(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var engine = catalog.Find(Flux3Workflow.EngineId)!;
        var canvas = SKRectI.Create(573, 379);
        var selection = SKRectI.Create(33, 43, 80, 90);
        var percent = AutomaticAiMask.DefaultContextPercent;
        var bounds = AutomaticAiMask.Geometry(selection, canvas, percent).Bounds;
        var frame = PixelPerfectFrame.Create(bounds, new() { Task = AiTaskKind.GenerativeFill, EngineId = engine.Id,
            Settings = new() { Width = 1024, Height = 768, Values = new() { ["imageOriginalSize"] = original } } });
        var hint = Dialogs.SelectionOutput.Describe(canvas, selection, engine, original, 1024, 768, "low", percent, pixelPerfect: true);
        Assert.Contains($"Model request  {frame.Size.Width} × {frame.Size.Height} px", hint);
        if (original) Assert.Equal(bounds.Size, frame.Content.Size);
        else Assert.InRange(frame.Content.Width * frame.Content.Height, 784000, 789000);
    }

    [Fact]
    public void Corrects_a_verifiable_shift_without_copying_over_the_new_object()
    {
        using var source = Pixels.NewColor(384, 288);
        var random = new Random(83);
        source.Erase(SKColors.White);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint())
            for (var i = 0; i < 500; i++)
            {
                paint.Color = new SKColor((byte)random.Next(180), (byte)random.Next(180), (byte)random.Next(180));
                canvas.DrawCircle(random.Next(384), random.Next(288), random.Next(2, 9), paint);
            }
        using var generated = Pixels.NewColor(384, 288);
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = SKColors.Red })
        {
            canvas.DrawImage(Pixels.ImageOf(source), 4, 2);
            canvas.DrawRect(164, 122, 50, 50, paint);
        }
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);
        Assert.Equal(SKColors.Red, generated.GetPixel(161, 125));
        Assert.Equal(source.GetPixel(55, 155), generated.GetPixel(55, 155));
    }

    [Theory]
    [InlineData(150)]
    [InlineData(170)]
    public void Color_correction_leaves_identical_background_beside_the_edit(int distantGray)
    {
        using var source = Pixels.NewColor(256, 256);
        using var generated = Pixels.NewColor(256, 256);
        var gray = new SKColor(160, 160, 160);
        var distant = (byte)distantGray;
        source.Erase(gray);
        generated.Erase(new SKColor(distant, distant, distant));
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = gray })
        {
            canvas.DrawCircle(128, 128, 52, paint);
            paint.Color = SKColors.OrangeRed;
            canvas.DrawCircle(128, 128, 28, paint);
        }

        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        Assert.Equal(SKColors.OrangeRed, generated.GetPixel(128, 128));
        for (var x = 156; x < 180; x++)
            Assert.Equal(gray, generated.GetPixel(x, 128));
        Assert.Equal(gray, generated.GetPixel(200, 128));
    }

    [Theory]
    [InlineData(150)]
    [InlineData(170)]
    public void Moving_an_object_matches_the_reconstructed_background_at_its_old_position(int editedGray)
    {
        using var source = Pixels.NewColor(256, 192);
        using var generated = Pixels.NewColor(256, 192);
        source.Erase(new SKColor(160, 160, 160));
        var gray = (byte)editedGray;
        generated.Erase(new SKColor(gray, gray, gray));
        using var paint = new SKPaint { Color = SKColors.OrangeRed };
        using (var canvas = new SKCanvas(source))
            canvas.DrawCircle(69, 93, 31, paint);
        using (var canvas = new SKCanvas(generated))
            canvas.DrawCircle(166, 90, 31, paint);
        // A sharp stray detail beside the new position should not enter the wider fade.
        generated.SetPixel(215, 90, SKColors.DarkSlateGray);

        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        Assert.Equal(SKColors.OrangeRed, generated.GetPixel(166, 90));
        Assert.Equal(source.GetPixel(18, 93), generated.GetPixel(18, 93));
        Assert.Equal(source.GetPixel(215, 90), generated.GetPixel(215, 90));
        for (var x = 25; x < 105; x++)
        {
            var color = generated.GetPixel(x, 93);
            Assert.InRange((int)color.Red, 159, 161);
            Assert.InRange((int)color.Green, 159, 161);
            Assert.InRange((int)color.Blue, 159, 161);
        }

        // The background beside the relocated object should ease from the generated
        // shade into the reference without overshooting either one.
        for (var x = 200; x < 232; x++)
        {
            int channel = generated.GetPixel(x, 90).Red;
            Assert.InRange(channel, Math.Min(160, editedGray), Math.Max(160, editedGray));
            Assert.InRange(Math.Abs(channel - generated.GetPixel(x + 1, 90).Red), 0, 3);
        }
    }

    [Fact]
    public void Reduced_analysis_preserves_full_resolution_texture_at_the_seam()
    {
        const int side = 2048;
        using var source = Pixels.NewColor(side, side);
        source.Erase(new SKColor(112, 112, 112));
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = new SKColor(208, 208, 208) })
            for (var x = 1; x < side; x += 2)
                canvas.DrawRect(x, 0, 1, side, paint);
        using var generated = Pixels.Clone(source);
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = SKColors.OrangeRed })
            canvas.DrawCircle(side / 2, side / 2, 28, paint);

        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        Assert.Equal(SKColors.OrangeRed, generated.GetPixel(side / 2, side / 2));
        for (var dx = 28; dx < 52; dx++)
            Assert.Equal(source.GetPixel(side / 2 + dx, side / 2), generated.GetPixel(side / 2 + dx, side / 2));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(96, 128)]
    [InlineData(81, 113)]
    public void Crop_does_not_sample_padding_or_touch_surrounding_pixels(int w, int h)
    {
        using var source = Pixels.NewColor(150, 150);
        source.Erase(SKColors.White);
        var bounds = SKRectI.Create(8, 9, w, h);
        var frame = PixelPerfectFrame.Create(bounds, new() { Task = AiTaskKind.GenerativeFill });
        var model = Pixels.NewColor(frame.Size.Width, frame.Size.Height);
        model.Erase(SKColors.Magenta);
        using (var canvas = new SKCanvas(model))
        using (var paint = new SKPaint { Color = SKColors.Blue })
            canvas.DrawRect(frame.Content, paint);
        using var output = frame.Restore(model, source, bounds, TestContext.Current.CancellationToken);
        Assert.Equal(SKColors.Blue, output.GetPixel(bounds.Left, bounds.Top));
        Assert.Equal(SKColors.Blue, output.GetPixel(bounds.Right - 1, bounds.Bottom - 1));
        Assert.Equal(0, output.GetPixel(bounds.Right, bounds.Bottom).Alpha);
    }

    [Fact]
    public void Global_changes_survive_and_cancellation_leaves_the_source_intact()
    {
        using var source = Pixels.NewColor(81, 67);
        using var answer = Pixels.NewColor(81, 67);
        source.Erase(SKColors.White);
        answer.Erase(SKColors.Blue);
        PixelPerfect.Apply(answer, source, source.Info.Rect, TestContext.Current.CancellationToken);
        Assert.Equal(SKColors.Blue, answer.GetPixel(0, 0));
        Assert.Throws<OperationCanceledException>(() => PixelPerfect.Apply(answer, source,
            source.Info.Rect, new CancellationToken(true)));
        Assert.Equal(SKColors.White, source.GetPixel(0, 0));
    }

    [Fact]
    public void A_small_addition_survives_a_frame_wide_colour_cast_without_replacing_the_sky()
    {
        using var source = Pixels.NewColor(384, 288);
        using var generated = Pixels.NewColor(384, 288);
        source.Erase(new SKColor(4, 154, 252));
        generated.Erase(new SKColor(56, 127, 188));
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = SKColors.OrangeRed })
        {
            canvas.DrawRect(227, 125, 55, 10, paint);
            canvas.DrawRect(241, 118, 9, 27, paint);
        }

        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        Assert.Equal(SKColors.OrangeRed, generated.GetPixel(243, 120));
        Assert.Equal(SKColors.OrangeRed, generated.GetPixel(273, 128));
        for (var y = 0; y < source.Height; y++)
        for (var x = 0; x < source.Width; x++)
            if (x < 227 || x >= 282 || y < 118 || y >= 145)
                Assert.Equal(source.GetPixel(x, y), generated.GetPixel(x, y));
    }

    [Fact]
    public void A_connected_patch_of_weak_drift_cannot_extend_the_edit_across_the_background()
    {
        using var source = Pixels.NewColor(384, 256);
        source.Erase(new SKColor(15, 147, 249));
        using var generated = Pixels.Clone(source);
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = new SKColor(24, 137, 237) })
        {
            canvas.DrawRect(0, 48, 266, 132, paint);
            paint.Color = SKColors.Brown;
            canvas.DrawCircle(265, 130, 38, paint);
        }
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        Assert.Equal(SKColors.Brown, generated.GetPixel(265, 130));
        for (var y = 0; y < source.Height; y++)
            Assert.Equal(source.GetPixel(140, y), generated.GetPixel(140, y));
    }

    [Fact]
    public void Removal_matches_both_surfaces_and_clears_the_faint_edge_of_the_old_object()
    {
        using var source = Pixels.NewColor(320, 240);
        using var generated = Pixels.NewColor(320, 240);
        var left = new SKColor(105, 22, 16);
        var right = new SKColor(190, 54, 33);
        source.Erase(left);
        generated.Erase(new SKColor(91, 17, 14));
        using (var a = new SKCanvas(source))
        using (var b = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = right })
        {
            a.DrawRect(160, 0, 160, 240, paint);
            paint.Color = new SKColor(201, 61, 37);
            b.DrawRect(160, 0, 160, 240, paint);
            paint.Color = new SKColor(133, 49, 45);
            a.DrawRect(121, 44, 30, 60, paint);
            paint.Color = SKColors.BlanchedAlmond;
            a.DrawCircle(160, 130, 60, paint);
        }
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        for (var x = 70; x < 250; x++)
            Assert.Equal(x < 160 ? left : right, generated.GetPixel(x, 130));
        Assert.Equal(left, generated.GetPixel(135, 54));
    }

    [Fact]
    public void A_new_outline_does_not_claim_a_redrawn_detail_inside_the_opening()
    {
        using var source = Pixels.NewColor(256, 256);
        using var generated = Pixels.NewColor(256, 256);
        source.Erase(new SKColor(215, 215, 215));
        generated.Erase(new SKColor(205, 205, 205));
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = SKColors.SaddleBrown, Style = SKPaintStyle.Stroke, StrokeWidth = 14 })
            canvas.DrawCircle(128, 128, 64, paint);
        generated.SetPixel(128, 128, SKColors.Black);
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);
        Assert.Equal(SKColors.SaddleBrown, generated.GetPixel(192, 128));
        Assert.Equal(source.GetPixel(128, 128), generated.GetPixel(128, 128));
    }

    [Fact]
    public void A_low_contrast_fringe_next_to_a_disappearing_edge_is_removed()
    {
        using var source = Pixels.NewColor(300, 220);
        var wall = new SKColor(104, 25, 24);
        source.Erase(wall);
        using var generated = Pixels.Clone(source);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = new SKColor(111, 32, 31) })
        {
            canvas.DrawCircle(114, 110, 63, paint);
            paint.Color = SKColors.White;
            canvas.DrawCircle(114, 110, 51, paint);
        }
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);
        for (var x = 40; x < 190; x++)
            Assert.Equal(wall, generated.GetPixel(x, 110));
    }

    [Fact]
    public void Moving_a_thin_coloured_detail_keeps_it_only_at_the_new_position()
    {
        using var source = Pixels.NewColor(320, 192);
        var wall = new SKColor(154, 154, 154);
        var accent = new SKColor(138, 167, 143);
        source.Erase(wall);
        using var generated = Pixels.Clone(source);

        void Draw(SKBitmap target, int x)
        {
            using var canvas = new SKCanvas(target);
            using var paint = new SKPaint { Color = SKColors.Black };
            canvas.DrawCircle(x, 90, 18, paint);
            paint.Color = accent;
            canvas.DrawRect(x + 14, 89, 42, 3, paint);
        }
        Draw(source, 58);
        Draw(generated, 207);
        generated.SetPixel(155, 90, SKColors.Black);

        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);

        for (var dx = 20; dx < 55; dx++)
        {
            Assert.Equal(wall, generated.GetPixel(58 + dx, 90));
            Assert.Equal(accent, generated.GetPixel(207 + dx, 90));
        }
        Assert.Equal(wall, generated.GetPixel(155, 90));
    }

    [Fact]
    public void A_soft_contact_shadow_tapers_without_a_cut_or_a_second_dark_rim()
    {
        using var source = Pixels.NewColor(256, 256);
        var wall = new SKColor(160, 160, 160);
        source.Erase(wall);
        using var generated = Pixels.Clone(source);
        using (var canvas = new SKCanvas(generated))
        using (var paint = new SKPaint { Color = SKColors.OrangeRed })
        {
            canvas.DrawCircle(110, 120, 32, paint);
            for (var x = 120; x < 186; x++)
            {
                var shade = (byte)(160 - (186 - x) / 2);
                paint.Color = new SKColor(shade, shade, shade);
                canvas.DrawRect(x, 138, 1, 16, paint);
            }
        }
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);
        Assert.InRange((int)generated.GetPixel(170, 145).Red, 151, 153);
        for (var x = 154; x < 193; x++)
            Assert.InRange(Math.Abs(generated.GetPixel(x, 145).Red - generated.GetPixel(x + 1, 145).Red), 0, 2);
    }

    [Fact]
    public void A_moderate_exposure_shift_alone_does_not_replace_the_whole_frame()
    {
        using var source = Pixels.NewColor(192, 128);
        using var generated = Pixels.NewColor(192, 128);
        source.Erase(new SKColor(149, 175, 191));
        generated.Erase(new SKColor(117, 143, 159));
        PixelPerfect.Apply(generated, source, source.Info.Rect, TestContext.Current.CancellationToken);
        Assert.True(source.GetPixelSpan().SequenceEqual(generated.GetPixelSpan()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_identical_result_preserves_the_original_canvas(bool withEditedVariant)
    {
        var session = EditorSession.NewCanvas(160, 96, SKColors.White);
        var before = session.History.CurrentId;
        var calls = 0;
        var fake = new AiVariantsTests.Connection
        {
            DownloadImage = () =>
            {
                var model = Pixels.NewColor(160, 96);
                model.Erase(SKColors.White);
                if (++calls == 2)
                {
                    using var canvas = new SKCanvas(model);
                    using var paint = new SKPaint { Color = SKColors.Red };
                    canvas.DrawCircle(80, 48, 14, paint);
                }
                return model;
            }
        };
        var service = new AiTaskService(() => "http://localhost:8188",
            Path.Combine(AppContext.BaseDirectory, "ai", "engines"), _ => fake);
        await service.RunAsync(new EditorCommandService(session), new AiTaskRequest
        {
            Task = AiTaskKind.ImageEdit, AlignMaskedEdits = true, EngineId = "flux2-klein-intel-xpu", Prompt = "Add red",
            Settings = new() { Variants = withEditedVariant ? 2 : 1, VariantMode = AiVariantMode.List }
        }, TestContext.Current.CancellationToken);

        Assert.Equal(SKColors.White, session.Composite().GetPixel(80, 48));
        if (!withEditedVariant)
        {
            Assert.Equal(before, session.History.CurrentId);
            Assert.Single(session.Document.Layers);
            return;
        }
        var group = session.AiVariantGroup!;
        Assert.Equal(2, group.Children.Count);
        Assert.True(group.Children[0].Visible);
        Assert.False(group.Children[1].Visible);
        session.SelectAiVariant(group, 1);
        Assert.Equal(SKColors.Red, session.Composite().GetPixel(80, 48));
    }
}
