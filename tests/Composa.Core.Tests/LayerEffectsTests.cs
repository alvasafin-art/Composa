using Composa.Editing;
using Composa.IO;
using Composa.IO.Psd;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using static Composa.Core.Tests.TestImages;

namespace Composa.Core.Tests;

[Collection(ClipboardCollection.Name)]
public class LayerEffectsTests
{
    private static (EditorSession Session, Layer Layer) RedBoxOnWhite()
    {
        var session = EditorSession.NewCanvas(120, 120, SKColors.White);
        var layer = session.AddImageLayer("box", Solid(40, 40, SKColors.Red), new SKPoint(60, 60));
        return (session, layer);
    }

    [Fact]
    public void Drop_shadow_falls_away_from_the_light_and_stays_out_of_the_pixels()
    {
        var (session, layer) = RedBoxOnWhite();
        Assert.True(session.AddEffect(layer, LayerEffectKind.DropShadow));
        session.SetEffects(layer, layer.Effects! with { Shadow = new ShadowEffect { Angle = 90, Distance = 20, Blur = 0, Opacity = 1, Color = 0xFF0000FF } });
        var flat = session.Composite();
        AssertColor(SKColors.Red, flat.GetPixel(60, 60));                 // The pixels themselves are untouched.
        AssertColor(SKColors.Blue, flat.GetPixel(60, 95));                // Straight below the box: the shadow.
        AssertColor(SKColors.White, flat.GetPixel(60, 30));               // Nothing above it.
        AssertColor(SKColors.White, flat.GetPixel(20, 60));               // Nothing beside it.
        Assert.Equal("Add Drop Shadow", session.History.UndoName);
        session.Undo();
        AssertColor(SKColors.White, session.Composite().GetPixel(60, 95));
    }

    [Fact]
    public void Stroke_rings_the_shape_outside_or_inside()
    {
        var (session, layer) = RedBoxOnWhite();
        session.AddEffect(layer, LayerEffectKind.Stroke);
        session.SetEffects(layer, new LayerEffects { Stroke = new StrokeEffect { Size = 6, Color = 0xFF00FF00, Opacity = 1 } });
        var flat = session.Composite();
        AssertColor(new SKColor(0, 255, 0), flat.GetPixel(37, 60));      // Just outside the left edge.
        AssertColor(SKColors.Red, flat.GetPixel(42, 60));                 // Inside: pixels win over an outside stroke.
        AssertColor(SKColors.White, flat.GetPixel(30, 60));               // Beyond the stroke's reach.
        session.SetEffects(layer, new LayerEffects { Stroke = new StrokeEffect { Size = 6, Color = 0xFF00FF00, Opacity = 1, Inside = true } });
        flat = session.Composite();
        AssertColor(new SKColor(0, 255, 0), flat.GetPixel(42, 60));      // Inside stroke covers the edge pixels.
        AssertColor(SKColors.Red, flat.GetPixel(60, 60));                 // The middle stays.
        AssertColor(SKColors.White, flat.GetPixel(37, 60));
    }

    [Fact]
    public void Color_overlay_and_inner_shadow_stay_inside_the_shape()
    {
        var (session, layer) = RedBoxOnWhite();
        session.SetEffects(layer, new LayerEffects { ColorOverlay = new ColorOverlayEffect { Color = 0xFF0000FF, Opacity = 1 } });
        AssertColor(SKColors.Blue, session.Composite().GetPixel(60, 60));
        AssertColor(SKColors.White, session.Composite().GetPixel(20, 60));
        session.SetEffects(layer, new LayerEffects { InnerShadow = new ShadowEffect { Angle = 90, Distance = 10, Blur = 0, Opacity = 1, Color = 0xFF000000 } });
        var flat = session.Composite();
        AssertColor(SKColors.Black, flat.GetPixel(60, 43));               // The band along the top edge, inside.
        AssertColor(SKColors.Red, flat.GetPixel(60, 70));                 // Further in the pixels show.
        AssertColor(SKColors.White, flat.GetPixel(60, 30));               // Nothing spills outside.
    }

    [Fact]
    public void Outer_glow_lights_every_side_and_stays_out_of_the_pixels()
    {
        var (session, layer) = RedBoxOnWhite();
        Assert.True(session.AddEffect(layer, LayerEffectKind.OuterGlow));
        Assert.Equal(0xFFFFFFFFu, layer.Effects!.OuterGlow!.Color);        // White by default, as Photoshop's is.
        session.SetEffects(layer, new LayerEffects { OuterGlow = new OuterGlowEffect { Size = 10, Color = 0xFF0000FF, Opacity = 1 } });
        var flat = session.Composite();
        AssertColor(SKColors.Red, flat.GetPixel(60, 60));                 // The pixels themselves are untouched.
        foreach (var (x, y) in new[] { (60, 37), (60, 82), (37, 60), (82, 60) })
        {
            var glow = flat.GetPixel(x, y);                                // Just outside each edge: blue over white.
            Assert.True(glow.Blue > 200 && glow.Red < 200, $"Expected a blue glow at {x},{y} but found {glow}");
        }
        AssertColor(SKColors.White, flat.GetPixel(60, 12));               // Well beyond its reach.
        Assert.True(layer.VisibleBounds.Top < layer.Bounds.Top);
        Assert.Equal("Add Outer Glow", session.History.UndoName);
        session.SetEffects(layer, new LayerEffects { OuterGlow = new OuterGlowEffect { Size = 10, Color = 0xFF0000FF, Opacity = 1, Enabled = false } });
        AssertColor(SKColors.White, session.Composite().GetPixel(60, 37));
    }

    [Fact]
    public void Inner_glow_lights_the_inside_of_the_edges_and_stays_within_the_shape()
    {
        var (session, layer) = RedBoxOnWhite();
        Assert.True(session.AddEffect(layer, LayerEffectKind.InnerGlow));
        Assert.Equal((10d, 0xFFFFFFFFu, 0.75), (layer.Effects!.InnerGlow!.Size, layer.Effects.InnerGlow.Color, layer.Effects.InnerGlow.Opacity));
        session.SetEffects(layer, new LayerEffects { InnerGlow = new InnerGlowEffect { Size = 12, Color = 0xFF0000FF, Opacity = 1 } });
        var flat = session.Composite();
        foreach (var (x, y) in new[] { (60, 41), (60, 78), (41, 60), (78, 60) })
        {
            var glow = flat.GetPixel(x, y);                                // Just inside each edge: blue over red.
            Assert.True(glow.Blue > 80 && glow.Red < 200, $"Expected a blue glow at {x},{y} but found {glow}"); // Half strength at the edge itself, as a Gaussian of the shape is.
        }
        AssertColor(SKColors.Red, flat.GetPixel(60, 60), 8);              // The middle is barely touched.
        AssertColor(SKColors.White, flat.GetPixel(60, 37));               // Nothing spills outside.
        Assert.Equal(2, layer.Effects!.Margin());                          // An inside effect needs no room around the layer.
        Assert.Equal("Add Inner Glow", session.History.UndoName);
        session.SetEffects(layer, new LayerEffects { InnerGlow = new InnerGlowEffect { Size = 12, Color = 0xFF0000FF, Opacity = 1, Enabled = false } });
        AssertColor(SKColors.Red, session.Composite().GetPixel(60, 41));
    }

    [Fact]
    public void Effects_follow_the_mask_and_the_transform()
    {
        var (session, layer) = RedBoxOnWhite();
        session.AddMask(layer, hideAll: true);
        session.EditingMask = false;
        session.SetEffects(layer, new LayerEffects { Stroke = new StrokeEffect { Size = 4, Color = 0xFF00FF00, Opacity = 1 } });
        // Fully hidden: nothing to stroke around.
        AssertColor(SKColors.White, session.Composite().GetPixel(38, 60));
        session.DeleteMask(layer);
        session.SetTransform(layer, layer.Transform with { X = 20, Y = 20, Width = 80, Height = 80 });
        var flat = session.Composite();
        // Scaled up two times: the 4 px stroke reads as 8 document pixels wide.
        AssertColor(new SKColor(0, 255, 0), flat.GetPixel(15, 60));
        AssertColor(SKColors.White, flat.GetPixel(9, 60));
        Assert.True(layer.VisibleBounds.Left < layer.Bounds.Left);
    }

    [Fact]
    public void Changing_the_selection_drops_the_highlighted_effect()
    {
        var (session, layer) = RedBoxOnWhite();
        session.AddEffect(layer, LayerEffectKind.Stroke);
        Assert.NotNull(session.SelectedEffect);
        var layersChanged = 0;
        session.LayersChanged += () => layersChanged++;
        session.SelectRect(new SKRect(0, 0, 10, 10));
        Assert.Null(session.SelectedEffect);
        Assert.Equal(1, layersChanged);
        // Delete now has no effect to take: it is left to clear the selected pixels.
        Assert.False(session.RemoveSelectedEffect());
        Assert.NotNull(layer.Effects!.Stroke);
    }

    [Fact]
    public void Disabled_effects_keep_their_settings_and_deleting_the_selected_one_removes_it()
    {
        var (session, layer) = RedBoxOnWhite();
        session.SetEffects(layer, new LayerEffects { Shadow = new ShadowEffect { Distance = 20, Blur = 0, Opacity = 1 }, Stroke = new StrokeEffect() });
        session.ToggleEffect(layer, LayerEffectKind.DropShadow);
        Assert.False(layer.Effects!.IsEnabled(LayerEffectKind.DropShadow));
        Assert.Equal(20, layer.Effects.Shadow!.Distance);
        AssertColor(SKColors.White, session.Composite().GetPixel(60, 95));
        Assert.Equal([LayerEffectKind.Stroke, LayerEffectKind.DropShadow], layer.Effects.Kinds);
        session.SelectedEffect = (layer.Id, LayerEffectKind.Stroke);
        Assert.True(session.RemoveSelectedEffect());
        Assert.Null(layer.Effects.Stroke);
        Assert.Null(session.SelectedEffect);
        session.Undo();
        Assert.NotNull(session.Document.Find(layer.Id)!.Effects!.Stroke);
    }

    [Fact]
    public void Copying_an_effect_and_folders_cannot_take_one()
    {
        var (session, layer) = RedBoxOnWhite();
        var other = session.AddImageLayer("other", Solid(10, 10, SKColors.Blue), new SKPoint(20, 20));
        session.SetEffects(layer, new LayerEffects { Stroke = new StrokeEffect { Size = 3, Color = 0xFF123456 } });
        Assert.True(session.CanCopyEffect(LayerEffectKind.Stroke, layer, other));
        Assert.False(session.CanCopyEffect(LayerEffectKind.DropShadow, layer, other));
        session.CopyEffect(LayerEffectKind.Stroke, layer, other);
        Assert.Equal(layer.Effects!.Stroke, other.Effects!.Stroke);
        session.GroupSelectedLayers();
        Assert.False(session.AddEffect(session.ActiveLayer!, LayerEffectKind.Stroke));
    }

    [Fact]
    public void Effects_round_trip_through_the_project_file_and_render_the_same()
    {
        var (session, layer) = RedBoxOnWhite();
        session.SetEffects(layer, new LayerEffects
        {
            Stroke = new StrokeEffect { Size = 5, Color = 0xFF00FF00, Inside = true, Enabled = false },
            Shadow = new ShadowEffect { Angle = 45, Distance = 12, Blur = 6, Opacity = 0.7, Color = 0xFF102030 },
            ColorOverlay = new ColorOverlayEffect { Color = 0xFFFF00FF, Opacity = 0.4 },
            OuterGlow = new OuterGlowEffect { Size = 9, Color = 0xFFFFEE00, Opacity = 0.8 },
            InnerGlow = new InnerGlowEffect { Size = 7, Color = 0xFF00FFEE, Opacity = 0.6 }
        });
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        var loaded = ProjectFile.Read(stream);
        Assert.Equal(layer.Effects, loaded.Find(layer.Id)!.Effects);
        using var expected = DocumentRenderer.Flatten(session.Document);
        using var actual = DocumentRenderer.Flatten(loaded);
        Assert.Equal(expected.Bytes, actual.Bytes);
    }

    [Fact]
    public void Independent_outlines_reorder_toggle_copy_and_restore_across_native_and_PSD_round_trips()
    {
        var (session, layer) = RedBoxOnWhite();
        const LayerEffectKind kind = LayerEffectKind.Stroke;
        var wide = new LayerEffects { Stroke = new StrokeEffect { Size = 10, Color = 0xFF0000FF } };
        var narrow = new LayerEffects { Stroke = new StrokeEffect { Size = 3, Color = 0xFF00FF00 } };
        session.SetEffects(layer, wide);
        Assert.True(session.AddEffect(layer, kind));
        session.ChangeEffect(layer, kind, narrow, index: 0);
        Assert.Equal(2, layer.Effects!.Count);
        Assert.Equal(12, layer.Effects.Margin());
        AssertColor(SKColors.Blue, session.Composite().GetPixel(32, 60));
        AssertColor(SKColors.Lime, session.Composite().GetPixel(38, 60));
        session.MoveEffect(layer, kind, 0, 1);
        Assert.Equal(1, session.SelectedEffectIndex);
        AssertColor(SKColors.Blue, session.Composite().GetPixel(38, 60));
        session.ToggleEffect(layer, kind, 0);
        AssertColor(SKColors.Lime, session.Composite().GetPixel(38, 60));
        AssertColor(SKColors.White, session.Composite().GetPixel(32, 60));
        session.Undo();
        layer = session.ActiveLayer!;
        session.MoveEffect(layer, kind, 0, 1);
        Assert.Equal(narrow, layer.Effects!.Entries[0]);
        Assert.Equal(wide, layer.Effects.Entries[1]);
        var style = session.CreateLayerStyle(layer, LayerStyleKind.Appearance, "Double")!;
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        var loaded = ProjectFile.Read(stream);
        Assert.Equal(layer.Effects, loaded.Find(layer.Id)!.Effects);
        Assert.Equal(layer.Effects, loaded.Styles[style.Id].Appearance!.Effects);
        Assert.NotEmpty(PsdExport.Conversions(loaded));
        using var psd = new MemoryStream();
        PsdExport.Write(loaded, psd);
        using var actual = DocumentRenderer.Flatten(PsdImport.Load(psd.ToArray()).ToDocument());
        AssertColor(SKColors.Lime, actual.GetPixel(38, 60));
        AssertColor(SKColors.Blue, actual.GetPixel(32, 60));
        var other = session.AddImageLayer("other", Solid(10, 10, SKColors.Red), new SKPoint(20, 20));
        Assert.True(session.ApplyLayerStyle(other, style.Id));
        Assert.Equal(layer.Effects, other.Effects);
        session.CopyEffect(kind, layer, other, 1);
        Assert.Equal(3, other.Effects!.Count);
        Assert.Equal(wide, other.Effects.Entries[0]);
        session.SelectEffect(other, kind, 1);
        Assert.True(session.RemoveSelectedEffect());
        Assert.All(other.Effects!.Entries, item => Assert.Equal(wide, item));
        session.Undo();
        Assert.Equal(narrow, session.Document.Find(other.Id)!.Effects!.Entries[1]);
    }

    [Fact]
    public void Every_effect_can_be_duplicated_and_its_visibility_or_color_edited_in_isolation()
    {
        var (session, layer) = RedBoxOnWhite();
        foreach (var kind in Enum.GetValues<LayerEffectKind>())
        {
            session.AddEffect(layer, kind);
            int first = layer.Effects!.IndexOf(kind);
            session.DuplicateEffect(layer, kind, first);
            var original = layer.Effects!.Entries[first];
            session.ChangeEffect(layer, kind, original.WithColor(kind, 0xFF123456), index: first + 1);
            session.ToggleEffect(layer, kind, first);
            Assert.False(layer.Effects!.Entries[first].IsEnabled(kind));
            Assert.True(layer.Effects.Entries[first + 1].IsEnabled(kind));
            Assert.Equal(original.ColorOf(kind), layer.Effects.Entries[first].ColorOf(kind));
            Assert.Equal(0xFF123456u, layer.Effects.Entries[first + 1].ColorOf(kind));
            session.ToggleEffect(layer, kind, first);
        }
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        var loaded = ProjectFile.Read(stream);
        Assert.Equal(layer.Effects, loaded.Find(layer.Id)!.Effects);
        using var expected = DocumentRenderer.Flatten(session.Document);
        using var actual = DocumentRenderer.Flatten(loaded);
        Assert.Equal(expected.Bytes, actual.Bytes);
        var before = LayerEffectsRenderer.Cached(layer.Pixels!, null, layer.Effects);
        var after = LayerEffectsRenderer.Cached(layer.Pixels!, null, loaded.Find(layer.Id)!.Effects);
        Assert.Same(before!.Value.Image, after!.Value.Image);
    }

    [Fact]
    public void Layer_copy_duplicate_and_legacy_helpers_preserve_sibling_effects_and_respect_capacity()
    {
        var (session, layer) = RedBoxOnWhite();
        const LayerEffectKind kind = LayerEffectKind.Stroke;
        var original = new LayerEffects { Stroke = new StrokeEffect { Size = 8 } };
        var pair = EditorSession.AddDefaultStyleEffect(original, kind, 0xFF000000, 0xFFFFFFFF);
        Assert.Equal(2, pair.Count);
        var changed = pair.WithColor(kind, 0xFF112233).WithEnabled(kind, false);
        Assert.Equal(original, changed.Visible());
        Assert.Equal(original, changed.Without(kind));
        Assert.Equal(pair, changed.WithFrom(kind, pair));
        Assert.Equal(0xFF112233u, changed.Entries[0].Stroke!.Color);
        session.SetEffects(layer, pair);
        session.DuplicateSelectedLayers();
        var copy = session.ActiveLayer!;
        Assert.NotEqual(layer.Id, copy.Id);
        Assert.Equal(pair, copy.Effects);
        session.ToggleEffect(copy, kind, 0);
        Assert.Equal(pair, layer.Effects);
        Assert.True(session.Copy());
        var pasted = session.Paste()!;
        Assert.Equal(copy.Effects, pasted.Effects);
        Assert.NotEqual(copy.Id, pasted.Id);
        session.SetEffects(pasted, LayerEffects.FromEntries(Enumerable.Repeat(original, LayerEffects.MaxInstances)));
        Assert.True(session.CanEditEffects);
        Assert.False(session.CanAddEffect);
        Assert.False(session.AddEffect(pasted, kind));
        var stack = pasted.Effects!;
        Assert.Same(stack.Visible(), stack.Visible());
        session.RemoveEffect(pasted, kind, 12);
        Assert.True(session.CanAddEffect);
    }

    [Fact]
    public void Local_effects_cannot_overflow_when_a_linked_style_changes()
    {
        var (session, layer) = RedBoxOnWhite();
        var style = session.CreateLayerStyle(layer, LayerStyleKind.Appearance, "Empty")!;
        var stroke = new LayerEffects { Stroke = new StrokeEffect() };
        var local = LayerEffects.FromEntries(Enumerable.Repeat(stroke, LayerEffects.MaxInstances));
        session.SetEffects(layer, local);
        var updated = style with
        {
            Appearance = style.Appearance! with { Effects = new LayerEffects { Shadow = new ShadowEffect() } }
        };
        Assert.False(session.UpdateLayerStyle(updated));
        Assert.Equal(style, session.LinkedStyle(layer, LayerStyleKind.Appearance));
        Assert.Equal(local, layer.Effects);
    }

    [Fact]
    public void Margin_reaches_as_far_as_the_visible_effects()
    {
        Assert.Equal(0, LayerEffects.Empty.Margin());
        Assert.Equal(12, new LayerEffects { Stroke = new StrokeEffect { Size = 10 } }.Margin());
        Assert.Equal(2, new LayerEffects { Stroke = new StrokeEffect { Size = 10, Inside = true } }.Margin());
        Assert.Equal(0, new LayerEffects { Stroke = new StrokeEffect { Size = 10, Enabled = false } }.Margin());
        Assert.Equal(20 + 30 + 2, new LayerEffects { Shadow = new ShadowEffect { Distance = 20, Blur = 10 } }.Margin());
        Assert.Equal(2, new LayerEffects { ColorOverlay = new ColorOverlayEffect() }.Margin());
        Assert.Equal(30 + 2, new LayerEffects { OuterGlow = new OuterGlowEffect { Size = 20 } }.Margin());
        Assert.Equal(2, new LayerEffects { InnerGlow = new InnerGlowEffect { Size = 40 } }.Margin());
    }
}
