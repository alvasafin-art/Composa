namespace Composa.Model;

public sealed partial record TextStyle
{
    internal TextStyle CopyCharacters(int start, int end) => AsDefaults() with
    {
        Text = Text[start..end],
        ColorRuns = Slice(ColorRuns, start, end, run => run.Start, run => run.End,
            (run, offset, size) => run with { Start = offset, Length = size }),
        FontRuns = Slice(FontRuns, start, end, run => run.Start, run => run.End,
            (run, offset, size) => run with { Start = offset, Length = size }),
        SizeRuns = Slice(SizeRuns, start, end, run => run.Start, run => run.End,
            (run, offset, size) => run with { Start = offset, Length = size }),
        FormatRuns = Slice(FormatRuns, start, end, run => run.Start, run => run.End,
            (run, offset, size) => run with { Start = offset, Length = size })
    };

    internal TextStyle PasteCharacters(int start, int end, TextStyle source) => this with
    {
        Text = string.Concat(Text.AsSpan(0, start), source.Text, Text.AsSpan(end)),
        ColorRuns = Splice(ColorRuns, source.ColorRuns, new TextColorRun(0, source.Text.Length, source.Color) { FillGradient = source.FillGradient },
            start, end, source.Text.Length, run => run.Start, run => run.End, run => run.Color == Color && run.FillGradient == FillGradient,
            (run, offset, size) => run with { Start = offset, Length = size }),
        FontRuns = Splice(FontRuns, source.FontRuns,
            new TextFontRun(0, source.Text.Length, source.FontFamily, source.Bold, source.Italic) { FontStyle = source.FontStyle },
            start, end, source.Text.Length, run => run.Start, run => run.End, run => run.Face == Face,
            (run, offset, size) => run with { Start = offset, Length = size }),
        SizeRuns = Splice(SizeRuns, source.SizeRuns, new TextSizeRun(0, source.Text.Length, source.Size),
            start, end, source.Text.Length, run => run.Start, run => run.End, run => run.Size == Size,
            (run, offset, size) => run with { Start = offset, Length = size }),
        FormatRuns = Splice(FormatRuns, source.FormatRuns, new TextFormatRun(0, source.Text.Length, source.Format),
            start, end, source.Text.Length, run => run.Start, run => run.End, run => run.Format == Format,
            (run, offset, size) => run with { Start = offset, Length = size })
    };

    private static IReadOnlyList<T>? Slice<T>(IReadOnlyList<T>? runs, int start, int end,
        Func<T, int> first, Func<T, int> last, Func<T, int, int, T> resize)
    {
        if (runs == null) return null;
        var output = new List<T>();
        foreach (var run in runs)
        {
            var from = Math.Max(first(run), start);
            var to = Math.Min(last(run), end);
            if (to > from) output.Add(resize(run, from - start, to - from));
        }
        return output.Count > 0 ? output : null;
    }

    private static IReadOnlyList<T>? Splice<T>(IReadOnlyList<T>? destination, IReadOnlyList<T>? source, T sourceDefault,
        int start, int end, int length, Func<T, int> first, Func<T, int> last, Func<T, bool> isDefault,
        Func<T, int, int, T> resize)
    {
        var output = new List<T>();
        void Append(T run, int from, int to)
        {
            if (from < to && !isDefault(run)) output.Add(resize(run, from, to - from));
        }
        foreach (var run in destination ?? []) Append(run, first(run), Math.Min(start, last(run)));
        var offset = 0;
        foreach (var run in source ?? [])
        {
            Append(sourceDefault, start + offset, start + first(run));
            Append(run, start + first(run), start + last(run));
            offset = last(run);
        }
        Append(sourceDefault, start + offset, start + length);
        var shift = length - (end - start);
        foreach (var run in destination ?? []) Append(run, Math.Max(end, first(run)) + shift, last(run) + shift);
        return output.Count > 0 ? output : null;
    }
}
