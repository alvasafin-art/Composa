using Composa.Filters;
using Composa.Text;
using SkiaSharp;

namespace Composa.Model;

public enum LayerKind { Raster, Group, Adjustment }

public enum ShapeKind { Rectangle, RoundedRectangle, Ellipse, Line, Path, Polygon, Star }

[Flags]
public enum LayerLocks { None = 0, Pixels = 1, Position = 2, Transparency = 4, All = 7 }

/// <summary>A live shape: redrawn at full sharpness whenever its layer is scaled.</summary>
public sealed partial record ShapeStyle(ShapeKind Kind, uint Fill, double CornerRadius)
{
    public VectorPath? Path { get; init; }
    public VectorGradient? FillGradient { get; init; }
    public VectorGradient? StrokeGradient { get; init; }
    public StrokeDash? Dash { get; init; }
    public bool RoundCaps { get; init; }
    public VectorStroke? StrokeOptions { get; init; }
    public bool FillEnabled { get; init; } = true;
    public uint? Stroke { get; init; }
    public bool StrokeEnabled { get; init; } = true;
    public double StrokeWidth { get; init; } = 2;

    public ShapeStyle Clamped() => this with
    {
        Path = Path?.Normalized(), FillGradient = FillGradient?.Normalized(), StrokeGradient = StrokeGradient?.Normalized(), Dash = Dash?.Normalized(),
        StrokeOptions = StrokeOptions?.Normalized(),
        CornerRadius = double.IsFinite(CornerRadius) ? Math.Clamp(CornerRadius, 0, DocumentLimits.MaxSide) : 0,
        Points = Math.Clamp(Points, 3, 64), InnerRatio = double.IsFinite(InnerRatio) ? Math.Clamp(InnerRatio, .05, .95) : .5,
        Corners = IsRectangle() ? Corners?.Clamped() : null,
        LinkCorners = IsRectangle() ? LinkCorners : null,
        StrokeWidth = double.IsFinite(StrokeWidth) ? Math.Clamp(StrokeWidth, 0, Kind == ShapeKind.Path ? 5000 : 500) : 2,
        LineWidth = double.IsFinite(LineWidth) ? Math.Clamp(LineWidth, Kind == ShapeKind.Line ? 1 : 0, 5000) : (Kind == ShapeKind.Line ? 1 : 0)
    };

    /// <summary>A line's thickness in layer pixels; other shapes ignore it.</summary>
    public double LineWidth { get; init; }
    /// <summary>A line's two ends as fractions of the layer's box (0 to 1), so a scaled line still runs between the same two places. Null runs corner to corner.</summary>
    public double? StartX { get; init; }
    public double? StartY { get; init; }
    public double? EndX { get; init; }
    public double? EndY { get; init; }

    public static string DisplayName(ShapeKind kind) => kind == ShapeKind.RoundedRectangle ? "Rectangle" : kind.ToString();
}

public enum TextAlignment { Left, Center, Right, Justify }
public enum TextVertical { Top, Center, Bottom }
public enum TextLetterCase { Original, Upper, Lower, Title, SmallCaps }
public enum TextWrap { Word, Character, None }
public enum TextList { None, Bullets, Numbers }
public enum FigureStyle { Default, Lining, OldStyle, Tabular, Proportional }
public enum FigurePosition { Baseline, Subscript, Superscript }
public sealed record Typography
{
    public TextVertical Vertical { get; init; }
    public TextLetterCase Case { get; init; }
    public TextWrap Wrap { get; init; }
    public TextList List { get; init; }
    public FigureStyle Figures { get; init; }
    public FigurePosition FigurePosition { get; init; }
    public bool Underline { get; init; }
    public bool Strike { get; init; }
    public bool Trim { get; init; }
    public bool Ellipsis { get; init; }
    public bool HangingPunctuation { get; init; }
    public bool HangingList { get; init; }
    public bool CaseForms { get; init; }
    public bool CapitalSpacing { get; init; }
    public string Axes { get; init; } = "";
    public bool PercentTracking { get; init; }
    public bool PercentLeading { get; init; }
    public double ParagraphSpacing { get; init; }
    public double Indent { get; init; }
    public static Typography Default { get; } = new();
}

/// <summary>A text fill override. The color is opaque for solid paint, and carries the overall opacity of a gradient.</summary>
public sealed record TextColorRun(int Start, int Length, uint Color)
{
    public VectorGradient? FillGradient { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int End => Start + Length;
}

/// <summary>A font family with its weight and slant: what one letter is set in.</summary>
public sealed record TextFontStyle(int Weight, int Width, SKFontStyleSlant Slant)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool IsValid => Weight is >= 1 and <= 1000 && Width is >= 1 and <= 9 && Enum.IsDefined(Slant);
}

/// <summary>A character range with a font size different from the block's default.</summary>
public sealed record TextSizeRun(int Start, int Length, double Size)
{
    [System.Text.Json.Serialization.JsonIgnore] public int End => Start + Length;
}

public readonly record struct TextFace(string FontFamily, bool Bold, bool Italic)
{
    /// <summary>Exact installed weight, width and slant; null keeps older projects' Bold/Italic semantics.</summary>
    public TextFontStyle? FontStyle { get; init; }
}

/// <summary>Letters set in a face other than their style's own: a character range into the text (end exclusive) and the face.</summary>
public sealed record TextFontRun(int Start, int Length, string FontFamily, bool Bold, bool Italic)
{
    public TextFontStyle? FontStyle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int End => Start + Length;
    [System.Text.Json.Serialization.JsonIgnore] public TextFace Face => new(FontFamily, Bold, Italic) { FontStyle = FontStyle };
}

/// <summary>Live text: kept as characters and redrawn sharp whenever it is edited or its layer is scaled.</summary>
public sealed partial record TextStyle
{
    public const int MaxFamilyName = 200;
    public const string DefaultFontFamily = "Inter";
    public const int MaxLength = 100_000;
    public const double MinBox = 16, MaxBox = DocumentLimits.MaxSide;

    public string Text { get; init; } = "";
    public string FontFamily { get; init; } = DefaultFontFamily;
    /// <summary>Font size in layer pixels.</summary>
    public double Size { get; init; } = 72;
    public uint Color { get; init; } = 0xFF000000;
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public TextFontStyle? FontStyle { get; init; }
    public TextAlignment Alignment { get; init; }
    public Typography Type { get; init; } = Typography.Default;
    /// <summary>Extra space after every character, in layer pixels.</summary>
    public double Tracking { get; init; }
    /// <summary>Baseline distance in layer pixels or percent of the base font size. Zero selects automatic line height.</summary>
    public double Leading { get; init; }
    /// <summary>Fixed paragraph bounds in layer pixels; text wraps inside them. Null is point text, which is as big as what is typed.</summary>
    public double? BoxWidth { get; init; }
    public double? BoxHeight { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TextPath? Path { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsVertical { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoBoxHeight { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompactFrame { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesCompactFrame => CompactFrame && Path == null && !IsVertical;
    /// <summary>
    /// Letters in a color other than <see cref="Color"/>, as character indices into <see cref="Text"/>, sorted and not
    /// overlapping. Null when the whole text is one color, which is what every style starts as.
    /// </summary>
    public IReadOnlyList<TextColorRun>? ColorRuns { get; init; }
    public VectorGradient? FillGradient { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasGradients => FillGradient != null || ColorRuns?.Any(run => run.FillGradient != null) == true;
    /// <summary>
    /// Letters in a face other than the style's own (<see cref="FontFamily"/>, <see cref="Bold"/>, <see cref="Italic"/>),
    /// as character indices into <see cref="Text"/>, sorted and not overlapping. Null when the whole text is one face.
    /// </summary>
    public IReadOnlyList<TextFontRun>? FontRuns { get; init; }
    public IReadOnlyList<TextSizeRun>? SizeRuns { get; init; }

    public double SizeAt(int index) => SizeRuns?.FirstOrDefault(r => r.Start <= index && index < r.End)?.Size ?? Size;

    public TextStyle WithSize(double size, int start, int end)
    {
        if (!double.IsFinite(size)) return this;
        size = Math.Clamp(size, 1, 2000);
        start = Math.Clamp(start, 0, Text.Length); end = Math.Clamp(end, start, Text.Length);
        if (start == end || start == 0 && end == Text.Length) return this with { Size = size, SizeRuns = null };
        var sizes = Enumerable.Range(0, Text.Length).Select(SizeAt).ToList();
        for (var i = start; i < end; i++) sizes[i] = size;
        return this with { SizeRuns = SizeRunsOf(sizes, Size) };
    }

    private static IReadOnlyList<TextSizeRun>? SizeRunsOf(List<double> sizes, double baseSize)
    {
        var runs = new List<TextSizeRun>();
        for (var i = 0; i < sizes.Count; i++)
        {
            if (sizes[i] == baseSize) continue;
            if (runs.Count > 0 && runs[^1].End == i && runs[^1].Size == sizes[i]) runs[^1] = runs[^1] with { Length = runs[^1].Length + 1 };
            else runs.Add(new(i, 1, sizes[i]));
        }
        return runs.Count == 0 ? null : runs;
    }

    /// <summary>The style's own face, which every letter outside a font run is set in.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public TextFace Face => new(FontFamily, Bold, Italic) { FontStyle = FontStyle };
    [System.Text.Json.Serialization.JsonIgnore] public double LineHeight => Leading == 0 ? Size * 1.2 : Type.PercentLeading ? Size * Leading / 100 : Leading;
    [System.Text.Json.Serialization.JsonIgnore] public bool IsBox => Path == null && BoxWidth != null && BoxHeight != null;

    /// <summary>Every value inside its range, so a damaged file or a wild drag cannot ask for an impossible layout.</summary>
    public TextStyle Clamped()
    {
        var text = Text.Length > MaxLength ? Text[..MaxLength] : Text;
        var path = Path?.IsValid() == true ? Path : null;
        if (path != null && !Enum.IsDefined(path.Alignment)) path = path with { Alignment = TextPathAlignment.Baseline };
        if (path != null) text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ');
        var box = path == null && BoxWidth is { } w && BoxHeight is { } h && double.IsFinite(w) && double.IsFinite(h);
        return this with
        {
            Text = text,
            IsVertical = path == null && IsVertical,
            FontFamily = IsFamilyName(FontFamily) ? FontFamily : DefaultFontFamily,
            Type = (Type ?? Typography.Default) with
            {
                Axes = Type?.Axes is { Length: <= 512 } axes ? axes : "",
                Indent = double.IsFinite(Type?.Indent ?? 0) ? Math.Clamp(Type?.Indent ?? 0, 0, 5000) : 0,
                ParagraphSpacing = double.IsFinite(Type?.ParagraphSpacing ?? 0) ? Math.Clamp(Type?.ParagraphSpacing ?? 0, 0, 5000) : 0
            },
            Size = double.IsFinite(Size) ? Math.Clamp(Size, 1, 2000) : 72,
            Tracking = double.IsFinite(Tracking) ? Math.Clamp(Tracking, -100, 1000) : 0,
            Leading = double.IsFinite(Leading) ? Math.Clamp(Leading, 0, 5000) : 0,
            BoxWidth = box ? Math.Clamp(Math.Round(BoxWidth!.Value), MinBox, MaxBox) : null,
            BoxHeight = box ? Math.Clamp(Math.Round(BoxHeight!.Value), MinBox, MaxBox) : null,
            Path = path,
            AutoBoxHeight = box && !IsVertical && AutoBoxHeight,
            Color = FillGradient == null ? Color | 0xFF000000 : Color,
            FillGradient = FillGradient?.Normalized(),
            FontStyle = FontStyle is { IsValid: true } ? FontStyle : null,
            ColorRuns = ValidRuns(ColorRuns, text.Length),
            FontRuns = ValidFontRuns(FontRuns, text.Length),
            SizeRuns = ValidSizeRuns(SizeRuns, text.Length),
            FormatRuns = ValidateFormatting(text.Length)
        };
    }

    private static IReadOnlyList<TextSizeRun>? ValidSizeRuns(IReadOnlyList<TextSizeRun>? runs, int length)
    {
        if (runs == null || runs.Count == 0) return null;
        var end = 0;
        foreach (var run in runs)
        {
            if (run.Start < end || run.Length <= 0 || run.Start > length - run.Length || !double.IsFinite(run.Size) || run.Size is < 1 or > 2000) return null;
            end = run.End;
        }
        return runs;
    }

    /// <summary>The font runs when they are sorted, disjoint, inside the text and name a plausible family; otherwise none.</summary>
    private static IReadOnlyList<TextFontRun>? ValidFontRuns(IReadOnlyList<TextFontRun>? runs, int length)
    {
        if (runs == null || runs.Count == 0) return null;
        var end = 0;
        foreach (var run in runs)
        {
            if (run.Start < end || run.Length <= 0 || run.Start > length - run.Length || !IsFamilyName(run.FontFamily) || run.FontStyle is { IsValid: false }) return null;
            end = run.End;
        }
        return runs;
    }

    public static bool IsFamilyName(string? family) => !string.IsNullOrWhiteSpace(family) && family.Length <= MaxFamilyName && !family.Contains('\n') && !family.Contains('\r');

    /// <summary>The face of the character at an index: its run's, or the style's own.</summary>
    public TextFace FaceAt(int index)
    {
        if (FontRuns != null)
            foreach (var run in FontRuns)
                if (run.Start <= index && index < run.End) return run.Face;
        return Face;
    }

    /// <summary>The one family every character from <paramref name="start"/> to <paramref name="end"/> is set in, whatever their weight and slant, or null when the range is empty or mixes families.</summary>
    public string? UniformFamilyIn(int start, int end)
    {
        start = Math.Clamp(start, 0, Text.Length);
        end = Math.Clamp(end, start, Text.Length);
        if (start == end) return null;
        var family = FaceAt(start).FontFamily;
        for (var i = start + 1; i < end; i++)
            if (FaceAt(i).FontFamily != family) return null;
        return family;
    }

    public TextFace? UniformFaceIn(int start, int end)
    {
        start = Math.Clamp(start, 0, Text.Length);
        end = Math.Clamp(end, start, Text.Length);
        if (start == end) return Face;
        var face = FaceAt(start);
        for (var i = start + 1; i < end; i++) if (FaceAt(i) != face) return null;
        return face;
    }

    /// <summary>
    /// Changes the face of the characters from <paramref name="start"/> to <paramref name="end"/> (exclusive): the family,
    /// the weight or the slant, whichever the change touches. An empty range, or one covering the whole text, changes
    /// every letter and the style's own face the same way, so letters that were bold stay bold when all of the text
    /// takes another family.
    /// </summary>
    public TextStyle WithFace(Func<TextFace, TextFace> change, int start, int end)
    {
        var count = Text.Length;
        start = Math.Clamp(start, 0, count);
        end = Math.Clamp(end, start, count);
        var all = start == end || (start == 0 && end == count);
        TextFace Changed(TextFace before)
        {
            var after = change(before);
            // Existing commands still accept Bold/Italic. An explicit face must not swallow those changes.
            if (after.FontStyle == before.FontStyle && (after.Bold != before.Bold || after.Italic != before.Italic)) after = after with { FontStyle = null };
            return after.FontStyle is { IsValid: false } ? after with { FontStyle = null } : after;
        }
        if (all && FontRuns == null)
        {
            var changed = Changed(Face);
            return IsFamilyName(changed.FontFamily)
                ? this with { FontFamily = changed.FontFamily, Bold = changed.Bold, Italic = changed.Italic, FontStyle = changed.FontStyle } : this;
        }
        var faces = UnitFaces();
        var replacements = new Dictionary<TextFace, TextFace>();
        for (var i = all ? 0 : start; i < (all ? count : end); i++)
        {
            var before = faces[i];
            if (!replacements.TryGetValue(before, out var next)) replacements.Add(before, next = Changed(before));
            faces[i] = next;
        }
        var face = all ? Changed(Face) : Face;
        if (!IsFamilyName(face.FontFamily) || faces.Any(f => !IsFamilyName(f.FontFamily))) return this;
        return this with { FontFamily = face.FontFamily, Bold = face.Bold, Italic = face.Italic, FontStyle = face.FontStyle, FontRuns = FontRunsOf(faces, face) };
    }

    /// <summary>The runs as they are when they are sorted, disjoint and inside the text, with their colors opaque; otherwise none, since a damaged file cannot say which letter has which color.</summary>
    private static IReadOnlyList<TextColorRun>? ValidRuns(IReadOnlyList<TextColorRun>? runs, int length)
    {
        if (runs == null || runs.Count == 0) return null;
        var end = 0;
        foreach (var run in runs)
        {
            if (run.Start < end || run.Length <= 0 || run.Start > length - run.Length) return null;
            end = run.End;
        }
        if (runs.All(r => r.FillGradient == null && (r.Color >> 24) == 255)) return runs;
        return runs.Select(r => r.FillGradient is { } gradient
            ? r with { FillGradient = gradient.Normalized() }
            : r with { Color = r.Color | 0xFF000000 }).ToArray();
    }

    internal TextColorRun? PaintRunAt(int index)
    {
        if (ColorRuns == null) return null;
        int lo = 0, hi = ColorRuns.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var run = ColorRuns[mid];
            if (index < run.Start) hi = mid;
            else if (index >= run.End) lo = mid + 1;
            else return run;
        }
        return null;
    }

    public uint ColorAt(int index) => PaintRunAt(index)?.Color ?? Color;

    // A solid override on a gradient base must explicitly clear the inherited shader.
    public VectorGradient? GradientAt(int index) => PaintRunAt(index) is { } run ? run.FillGradient : FillGradient;

    public TextStyle WithColor(uint color, int start, int end) => WithPaint(color, null, start, end);

    /// <summary>An empty range or the full range replaces the base fill and clears local overrides.</summary>
    public TextStyle WithPaint(uint color, VectorGradient? gradient, int start, int end)
    {
        if (gradient == null) color |= 0xFF000000;
        else gradient = gradient.Normalized();
        var count = Text.Length;
        start = Math.Clamp(start, 0, count);
        end = Math.Clamp(end, start, count);
        if (start == end || (start == 0 && end == count))
            return this with { Color = color, FillGradient = gradient, ColorRuns = null };
        var colors = UnitColors();
        for (var i = start; i < end; i++) colors[i] = (color, gradient);
        return this with { ColorRuns = Runs(colors) };
    }

    /// <summary>
    /// Keeps the colors on their letters when the characters from <paramref name="start"/> to <paramref name="end"/>
    /// are replaced by <paramref name="length"/> new ones, which take the color of the letter before them, as typing
    /// does. Call before <see cref="Text"/> changes.
    /// </summary>
    public TextStyle WithReplacedCharacters(int start, int end, int length)
    {
        if (ColorRuns == null && FontRuns == null && SizeRuns == null && FormatRuns == null) return this;
        var count = Text.Length;
        start = Math.Clamp(start, 0, count);
        end = Math.Clamp(end, start, count);
        var result = this with { FormatRuns = ReplaceFormatting(start, end, length) };
        if (SizeRuns != null)
        {
            var sizes = Enumerable.Range(0, count).Select(SizeAt).ToList();
            var inherited = SizeAt(start > 0 ? start - 1 : 0);
            sizes.RemoveRange(start, end - start);
            sizes.InsertRange(start, Enumerable.Repeat(inherited, Math.Max(0, length)));
            result = result with { SizeRuns = SizeRunsOf(sizes, Size) };
        }
        if (ColorRuns != null)
        {
            var colors = UnitColors();
            var inherited = start > 0 ? colors[start - 1] : end > start ? colors[start] : colors.Count > 0 ? colors[0] : (Color, FillGradient);
            colors.RemoveRange(start, end - start);
            colors.InsertRange(start, Enumerable.Repeat(inherited, Math.Max(0, length)));
            result = result with { ColorRuns = Runs(colors) };
        }
        if (FontRuns != null)
        {
            var faces = UnitFaces();
            var inherited = start > 0 ? faces[start - 1] : end > start ? faces[start] : faces.Count > 0 ? faces[0] : Face;
            faces.RemoveRange(start, end - start);
            faces.InsertRange(start, Enumerable.Repeat(inherited, Math.Max(0, length)));
            result = result with { FontRuns = FontRunsOf(faces, Face) };
        }
        return result;
    }

    /// <summary>The style the next text takes: the same look, without this text's wording, box and per-letter colors and faces.</summary>
    public TextStyle AsDefaults() => this with { Text = "", BoxWidth = null, BoxHeight = null, Path = null, IsVertical = false, AutoBoxHeight = false, ColorRuns = null, FontRuns = null, SizeRuns = null, FormatRuns = null };

    private List<TextFace> UnitFaces()
    {
        var faces = Enumerable.Repeat(Face, Text.Length).ToList();
        foreach (var run in FontRuns ?? [])
            for (var i = Math.Max(0, run.Start); i < Math.Min(faces.Count, run.End); i++) faces[i] = run.Face;
        return faces;
    }

    private static IReadOnlyList<TextFontRun>? FontRunsOf(List<TextFace> faces, TextFace baseFace)
    {
        var runs = new List<TextFontRun>();
        for (var i = 0; i < faces.Count; i++)
        {
            if (faces[i] == baseFace) continue;
            if (runs.Count > 0 && runs[^1].End == i && runs[^1].Face == faces[i]) runs[^1] = runs[^1] with { Length = runs[^1].Length + 1 };
            else runs.Add(new TextFontRun(i, 1, faces[i].FontFamily, faces[i].Bold, faces[i].Italic) { FontStyle = faces[i].FontStyle });
        }
        return runs.Count == 0 ? null : runs;
    }

    private List<(uint Color, VectorGradient? Gradient)> UnitColors()
    {
        var colors = Enumerable.Repeat((Color, FillGradient), Text.Length).ToList();
        foreach (var run in ColorRuns ?? [])
            for (var i = Math.Max(0, run.Start); i < Math.Min(colors.Count, run.End); i++) colors[i] = (run.Color, run.FillGradient);
        return colors;
    }

    private IReadOnlyList<TextColorRun>? Runs(List<(uint Color, VectorGradient? Gradient)> colors)
    {
        var runs = new List<TextColorRun>();
        for (var i = 0; i < colors.Count; i++)
        {
            if (colors[i] == (Color, FillGradient)) continue;
            if (runs.Count > 0 && runs[^1].End == i && (runs[^1].Color, runs[^1].FillGradient) == colors[i]) runs[^1] = runs[^1] with { Length = runs[^1].Length + 1 };
            else runs.Add(new TextColorRun(i, 1, colors[i].Color) { FillGradient = colors[i].Gradient });
        }
        return runs.Count == 0 ? null : runs;
    }

    // The runs are a list, which a record compares by reference; styles are compared everywhere to tell a real change
    // from none, so equality is spelled out. A new property belongs in both members.
    public bool Equals(TextStyle? other) =>
        other is not null && Text == other.Text && FontFamily == other.FontFamily && Size == other.Size && Color == other.Color && FillGradient == other.FillGradient
        && Bold == other.Bold && Italic == other.Italic && FontStyle == other.FontStyle && Alignment == other.Alignment && Tracking == other.Tracking && Leading == other.Leading
        && Type == other.Type && BoxWidth == other.BoxWidth && BoxHeight == other.BoxHeight && Path == other.Path && IsVertical == other.IsVertical && AutoBoxHeight == other.AutoBoxHeight && CompactFrame == other.CompactFrame
        && (ColorRuns == null ? other.ColorRuns == null : other.ColorRuns != null && ColorRuns.SequenceEqual(other.ColorRuns))
        && (FontRuns == null ? other.FontRuns == null : other.FontRuns != null && FontRuns.SequenceEqual(other.FontRuns))
        && (FormatRuns == null ? other.FormatRuns == null : other.FormatRuns != null && FormatRuns.SequenceEqual(other.FormatRuns))
        && (SizeRuns == null ? other.SizeRuns == null : other.SizeRuns != null && SizeRuns.SequenceEqual(other.SizeRuns));

    public override int GetHashCode() =>
        HashCode.Combine(HashCode.Combine(Text, Type, AutoBoxHeight, Path, IsVertical, CompactFrame, FillGradient), FontFamily, Size, Color, Bold, Italic, Alignment, HashCode.Combine(Tracking, Leading, BoxWidth, BoxHeight, ColorRuns?.Count ?? 0, FontRuns?.Count ?? 0, FontStyle, SizeRuns?.Count ?? 0));

    /// <summary>The same text drawn <paramref name="factor"/> times as large: size, spacing and box together.</summary>
    public TextStyle Scaled(double factor) => Scaled(factor, factor);

    public TextStyle Scaled(double horizontal, double vertical)
    {
        var inline = IsVertical ? vertical : horizontal;
        var block = IsVertical ? horizontal : vertical;
        return (this with
        {
            FormatRuns = FormatRuns?.Select(r => r with { Format = r.Format.Scale(inline, block) }).ToArray(),
            Size = Size * block,
            SizeRuns = SizeRuns?.Select(r => r with { Size = Math.Clamp(r.Size * block, 1, 2000) }).ToArray(),
            Tracking = Type.PercentTracking ? Tracking : Tracking * inline,
            Leading = Type.PercentLeading ? Leading : Leading * block,
            Type = Type with { Indent = Type.Indent * inline, ParagraphSpacing = Type.ParagraphSpacing * block },
            BoxWidth = BoxWidth * horizontal, BoxHeight = BoxHeight * vertical, Path = Path?.Scaled(horizontal, vertical)
        }).Clamped();
    }

    /// <summary>A text layer's name: its first words on one line, so a paragraph never makes a Layers row taller.</summary>
    public string LayerName()
    {
        var flattened = string.Join(' ', Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flattened.Length == 0 ? "Text" : flattened.Length > 40 ? flattened[..40] : flattened;
    }
}

/// <summary>
/// A node in the layer tree. Bitmaps are treated as immutable once a layer has been committed to the document:
/// every edit swaps in a new bitmap, so history snapshots can share pixels freely.
/// </summary>
public sealed partial class Layer
{
    public Layer() : this(null) { }
    private Layer(Guid? id) => Id = id ?? Guid.NewGuid();

    public Guid Id { get; init; }
    public string Name { get; set; } = "Layer";
    public LayerColorLabel ColorLabel { get; set; }
    /// <summary>Optional normalized metadata for templates, automation and assistant layer lookup.</summary>
    public HashSet<string> Tags { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public LayerKind Kind { get; init; }
    public bool Visible { get; set; } = true;
    public double Opacity { get; set; } = 1;
    public double FillOpacity { get; set; } = 1;
    public BlendIfSettings BlendIf { get; set; } = new();
    private BlendMode? blend;
    public BlendMode Blend { get => blend ?? (IsGroup ? BlendMode.PassThrough : BlendMode.Normal); set => blend = value; }
    /// <summary>RGBA8888 premultiplied source pixels; null for groups and adjustments.</summary>
    public SKBitmap? Pixels { get; set; }
    public LayerTransform Transform { get; set; } = new();
    /// <summary>Alpha8 coverage (white reveals). For raster layers it matches <see cref="Pixels"/>; otherwise the document.</summary>
    public SKBitmap? Mask { get; set; }
    public bool MaskLinked { get; set; } = true;
    /// <summary>Pre-Warp coverage follows the retained surface; masks added afterwards stay editable above Warp.</summary>
    public bool MaskFollowsWarp { get; set; } = true;
    /// <summary>Independent placement: document coordinates when unlinked, unit layer coordinates when linked.
    /// Null preserves legacy placement over the full layer (document origin for folders/adjustments).</summary>
    public LayerTransform? MaskTransform { get; set; }
    public byte MaskDefault { get; set; }
    public bool MaskEnabled { get; set; } = true;
    public double MaskDensity { get; set; } = 1;
    public double MaskFeather { get; set; }
    /// <summary>A clipping mask: this layer only shows where the nearest unclipped sibling below it has coverage.</summary>
    public bool Clipped { get; set; }
    public Adjustment? Adjustment { get; set; }
    public ShapeStyle? Shape { get; set; }
    public TextStyle? Text { get; set; }
    /// <summary>Embedded editable content; Pixels is its shared immutable render cache.</summary>
    public SmartObjectSource? SmartObject { get; set; }
    public SmartMockupSettings? SmartMockup { get; set; }
    public SceneDepthEffect? SceneDepth { get; set; }
    public GeometryHarmonizeSettings? GeometryHarmonize { get; set; }
    public Guid? ShadowOwner { get; set; }
    public SceneModelEffect? SceneModel { get; set; }
    public bool IsCameraRestoration { get; set; }
    public bool IsSmartObject => SmartObject != null;
    /// <summary>Stroke, shadows and overlay drawn around the pixels; null when the layer has none.</summary>
    public LayerEffects? Effects { get; set; }
    /// <summary>Live layers (shapes and text) are regenerated from their settings; they take pixel edits only once rasterized.</summary>
    public bool IsLive => Shape != null || Text != null || SmartObject != null || FilterSource != null || HasWarp;
    public VectorGradient? PlacedGradient => Shape?.FillGradient is { Endpoints.IsShapePaint: false } gradient ? gradient : null;
    /// <summary>Bottom-to-top children of a group.</summary>
    public List<Layer> Children { get; init; } = [];
    public bool Collapsed { get; set; }
    public LayerLocks Locks { get; set; }
    public SKBitmap? FilterSource { get; set; }
    public SmartFilter[] SmartFilters { get; set; } = [];
    public SKBitmap? SmartFilterMask { get; set; }
    public bool SmartFilterMaskEnabled { get; set; } = true;
    public byte SmartFilterMaskDefault { get; set; } = 255;
    /// <summary>Mask origin in the original filter source's pixel grid, independently of filter padding.</summary>
    public double SmartFilterMaskX { get; set; }
    public double SmartFilterMaskY { get; set; }
    public int FilterPaddingX { get; set; }
    public int FilterPaddingY { get; set; }
    public VectorPath? VectorMask { get; set; }
    public bool VectorMaskEnabled { get; set; } = true;
    public bool VectorMaskFollowsWarp { get; set; } = true;

    public bool IsGroup => Kind == LayerKind.Group;
    public bool IsAdjustment => Kind == LayerKind.Adjustment;
    public bool HasPixels => Pixels != null;

    public SKMatrix Matrix => Pixels == null ? SKMatrix.Identity : Transform.Matrix(Pixels.Width, Pixels.Height);

    /// <summary>Document-space bounds of the layer's pixels; empty for groups and adjustments.</summary>
    public SKRect Bounds => Pixels == null ? SKRect.Empty : HasWarp ? Matrix.MapRect(WarpBounds) : Transform.Bounds(Pixels.Width, Pixels.Height);

    /// <summary>Controls use the visual frame without changing the source grid, text layout or masks.</summary>
    public LayerTransform ControlTransform
    {
        get
        {
            if (HasWarp)
            {
                var warpBounds = Geometry.RoundOut(WarpBounds);
                return LayerTransform.FromMatrix(SKMatrix.CreateTranslation(warpBounds.Left, warpBounds.Top).PostConcat(Matrix), warpBounds.Width, warpBounds.Height);
            }
            if (Pixels == null || IsSmartObject) return Transform;
            var bounds = ControlSourceBounds;
            if (bounds == new SKRectI(0, 0, Pixels.Width, Pixels.Height)) return Transform;
            double midX = (bounds.Left + bounds.Right) / 2.0, midY = (bounds.Top + bounds.Bottom) / 2.0;
            var center = new SKPoint((float)(Transform.X + (Transform.FlipHorizontal ? Pixels.Width - midX : midX) * Transform.Width / Pixels.Width),
                (float)(Transform.Y + (Transform.FlipVertical ? Pixels.Height - midY : midY) * Transform.Height / Pixels.Height));
            if (Transform.Rotation != 0) center = SKMatrix.CreateRotationDegrees((float)Transform.Rotation, Transform.Center.X, Transform.Center.Y).MapPoint(center);
            var width = Transform.Width * bounds.Width / Pixels.Width;
            var height = Transform.Height * bounds.Height / Pixels.Height;
            var control = Transform with { X = center.X - width / 2, Y = center.Y - height / 2, Width = width, Height = height };
            if (Transform.Distort == null) return control;
            var points = ControlSourceCorners.Select(Matrix.MapPoint).ToArray();
            var unrotate = SKMatrix.CreateRotationDegrees((float)-control.Rotation, center.X, center.Y);
            var offsets = new float[8];
            for (var i = 0; i < 4; i++)
            {
                var p = unrotate.MapPoint(points[i]);
                offsets[i * 2] = p.X - (float)(control.X + (i is 1 or 2 ? width : 0));
                offsets[i * 2 + 1] = p.Y - (float)(control.Y + (i is 2 or 3 ? height : 0));
            }
            return control with { FlipHorizontal = false, FlipVertical = false, Distort = offsets };
        }
    }

    internal SKRectI ControlSourceBounds
    {
        get
        {
            if (Pixels == null) return SKRectI.Empty;
            if (HasWarp) return Geometry.RoundOut(WarpBounds);
            var source = new SKRectI(0, 0, Pixels.Width, Pixels.Height);
            if (Text is { UsesCompactFrame: true }) return source;
            if (Text is { IsVertical: false, Path: null } text && (!text.IsBox || text.AutoBoxHeight))
            {
                var frame = SKRectI.Intersect(TextLayout.SelectionFrameFor(text), source);
                return frame.IsEmpty ? source : frame;
            }
            var bounds = IsLive || IsSmartObject ? SKRectI.Empty : Rendering.Pixels.ContentBounds(Pixels);
            return bounds.IsEmpty ? source : bounds;
        }
    }

    internal SKPoint[] ControlSourceCorners
    {
        get
        {
            var b = ControlSourceBounds;
            float l = Transform.FlipHorizontal ? b.Right : b.Left, r = Transform.FlipHorizontal ? b.Left : b.Right;
            float t = Transform.FlipVertical ? b.Bottom : b.Top, bottom = Transform.FlipVertical ? b.Top : b.Bottom;
            return [new(l, t), new(r, t), new(r, bottom), new(l, bottom)];
        }
    }

    public SKRect ControlBounds
    {
        get
        {
            if (Pixels == null) return SKRect.Empty;
            var control = ControlTransform;
            if (control.Distort != null) return control.Bounds(Pixels.Width, Pixels.Height);
            var box = SKRect.Create((float)control.X, (float)control.Y, (float)control.Width, (float)control.Height);
            return control.Rotation == 0 ? box : SKMatrix.CreateRotationDegrees((float)control.Rotation, control.Center.X, control.Center.Y).MapRect(box);
        }
    }

    /// <summary>How far the layer's effects reach beyond its pixels, in layer pixels.</summary>
    public int EffectMargin => Pixels != null && Effects != null ? Effects.Margin() : 0;

    /// <summary>The bounds of everything the layer draws: its pixels plus the room its effects take around them.</summary>
    public SKRect VisibleBounds
    {
        get
        {
            if (Pixels == null) return SKRect.Empty;
            var margin = EffectMargin;
            if (LayoutFrame is { } frame) return frame.Bounds;
            if (margin == 0) return Bounds;
            var source = WarpBounds; source.Inflate(margin, margin);
            return Matrix.MapRect(source);
        }
    }

    /// <summary>A structural copy sharing the (immutable) bitmaps.</summary>
    public Layer Clone(bool newIds = false)
    {
        var copy = new Layer
        {
            Id = newIds ? Guid.NewGuid() : Id, Name = Name, ColorLabel = ColorLabel, Kind = Kind, Visible = Visible, Opacity = Opacity, FillOpacity = FillOpacity, Blend = Blend,
            Pixels = Pixels, Transform = Transform, Warp = Warp, warpCache = warpCache, warpGeometry = warpGeometry, Mask = Mask, MaskLinked = MaskLinked, MaskFollowsWarp = MaskFollowsWarp, MaskTransform = MaskTransform, MaskDefault = MaskDefault, MaskEnabled = MaskEnabled, MaskDensity = MaskDensity, MaskFeather = MaskFeather, Clipped = Clipped, BlendIf = BlendIf,
            Adjustment = Adjustment, Shape = Shape, Text = Text, SmartObject = SmartObject, Effects = Effects, Collapsed = Collapsed, Locks = Locks,
            AutoLayout = AutoLayout, AutoLayoutItem = AutoLayoutItem, LayoutFrame = LayoutFrame,
            SharedTextStyle = SharedTextStyle, SharedAppearanceStyle = SharedAppearanceStyle,
            SharedFillStyle = SharedFillStyle, SharedStrokeStyle = SharedStrokeStyle,
            SmartMockup = SmartMockup, SceneDepth = SceneDepth, GeometryHarmonize = GeometryHarmonize, ShadowOwner = ShadowOwner, SceneModel = SceneModel,
            IsCameraRestoration = IsCameraRestoration, FilterSource = FilterSource, SmartFilters = SmartFilters, FilterPaddingX = FilterPaddingX, FilterPaddingY = FilterPaddingY,
            filterMaskCache = filterMaskCache, SmartFilterMaskPlacement = SmartFilterMaskPlacement,
            SmartFilterMask = SmartFilterMask, SmartFilterMaskEnabled = SmartFilterMaskEnabled, SmartFilterMaskDefault = SmartFilterMaskDefault,
            SmartFilterMaskX = SmartFilterMaskX, SmartFilterMaskY = SmartFilterMaskY,
            VectorMask = VectorMask, VectorMaskEnabled = VectorMaskEnabled, VectorMaskFollowsWarp = VectorMaskFollowsWarp
        };
        copy.Tags.UnionWith(Tags);
        foreach (var child in Children) copy.Children.Add(child.Clone(newIds));
        return copy;
    }

    public static Layer Raster(string name, SKBitmap pixels, double x = 0, double y = 0) => Raster(name, pixels, x, y, null);

    internal static Layer Raster(string name, SKBitmap pixels, double x, double y, Guid? id) => new(id)
    {
        Name = name, Kind = LayerKind.Raster, Pixels = pixels,
        Transform = LayerTransform.Identity(pixels.Width, pixels.Height) with { X = x, Y = y }
    };

    public static Layer Group(string name) => new() { Name = name, Kind = LayerKind.Group };

    public static Layer ForAdjustment(Adjustment adjustment) => new()
    {
        Name = adjustment.DisplayName, Kind = LayerKind.Adjustment, Adjustment = adjustment
    };
}

/// <summary>A color marker in the layer list.</summary>
public enum LayerColorLabel
{
    None, Red, Orange, Yellow, Green, Turquoise, Cyan, Blue, Purple, Pink, Gray
}

public static class LayerTags
{
    public static readonly string[] Standard = ["title", "subtitle", "body", "logo", "product", "product-image", "background", "price", "cta", "editable"];

    public static string? Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var normalized = tag.Trim().ToLowerInvariant().Replace(' ', '-');
        if (normalized.Length > 64 || normalized.Any(c => !char.IsLetterOrDigit(c) && c is not '-' and not '_' and not '.')) return null;
        return normalized;
    }
}
