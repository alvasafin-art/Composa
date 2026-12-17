using Composa.Model;
using SkiaSharp;

namespace Composa.Text;

/// <summary>
/// The state of text being typed on the canvas: the style (with the content), the caret, the selection anchor and a
/// local undo history for typing. It knows nothing about layers; the session re-renders the layer after each change.
/// </summary>
public sealed class TextEditor
{
    private readonly List<(TextStyle Style, int Caret, int Anchor)> undo = [];
    private readonly List<(TextStyle Style, int Caret, int Anchor)> redo = [];
    private TextLayout? layout;
    private bool lastWasTyping;
    private TextStyle? pathStartBefore;

    public TextEditor(TextStyle style)
    {
        Style = style.Clamped();
        Caret = Anchor = Style.Text.Length;
    }

    public TextStyle Style { get; private set; }
    public string Text => Style.Text;
    public int Caret { get; private set; }
    public int Anchor { get; private set; }
    public bool HasSelection => Caret != Anchor;
    public int SelectionStart => Math.Min(Caret, Anchor);
    public int SelectionEnd => Math.Max(Caret, Anchor);
    public string SelectedText => Text.Substring(SelectionStart, SelectionEnd - SelectionStart);
    public TextStyle CopyFormattedSelection() => Style.CopyCharacters(SelectionStart, SelectionEnd);
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    /// <summary>The layout of the current style, rebuilt only when the style changes.</summary>
    public TextLayout Layout => layout ??= new TextLayout(Style);

    /// <summary>Raised after every change to the style or the content.</summary>
    public event Action? Changed;

    // ---- Editing --------------------------------------------------------------------------------------------------

    /// <summary>Types text over the selection. Consecutive typing undoes as one step.</summary>
    public void Insert(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
        if (text.Length == 0 && !HasSelection) return;
        Record(typing: text.Length <= 2 && text.AsSpan().IndexOfAny('\n', '\u2028') < 0);
        int start = SelectionStart, end = SelectionEnd;
        var content = Text.Remove(start, end - start).Insert(start, text);
        if (content.Length > TextStyle.MaxLength) return;
        Apply(Style.WithReplacedCharacters(start, end, text.Length) with { Text = content }, start + text.Length);
    }

    public void InsertFormatted(TextStyle fragment)
    {
        // Clipboard fragments describe character styles only. The receiving layer owns its box and path.
        fragment = (fragment with { BoxWidth = null, BoxHeight = null, Path = null }).Clamped();
        int start = SelectionStart, end = SelectionEnd;
        var length = fragment.Text.Length;
        if (length == 0 || Text.Length - (end - start) + length > TextStyle.MaxLength) return;
        Record(typing: false);
        Apply(Style.PasteCharacters(start, end, fragment), start + length);
    }

    public void Backspace(bool word = false)
    {
        if (HasSelection) { DeleteSelection(); return; }
        if (Caret == 0) return;
        var to = word ? Layout.WordStart(Caret) : Caret - Step(Caret, -1);
        Record(typing: !word);
        Apply(Style.WithReplacedCharacters(to, Caret, 0) with { Text = Text.Remove(to, Caret - to) }, to);
    }

    public void Delete(bool word = false)
    {
        if (HasSelection) { DeleteSelection(); return; }
        if (Caret >= Text.Length) return;
        var to = word ? Layout.WordEnd(Caret) : Caret + Step(Caret, 1);
        Record(typing: false);
        Apply(Style.WithReplacedCharacters(Caret, to, 0) with { Text = Text.Remove(Caret, to - Caret) }, Caret);
    }

    private void DeleteSelection()
    {
        Record(typing: false);
        int start = SelectionStart, end = SelectionEnd;
        Apply(Style.WithReplacedCharacters(start, end, 0) with { Text = Text.Remove(start, end - start) }, start);
    }

    /// <summary>A surrogate pair is one character to the caret.</summary>
    private int Step(int index, int direction)
    {
        if (direction < 0) return index >= 2 && char.IsLowSurrogate(Text[index - 1]) && char.IsHighSurrogate(Text[index - 2]) ? 2 : 1;
        return index + 1 < Text.Length && char.IsHighSurrogate(Text[index]) && char.IsLowSurrogate(Text[index + 1]) ? 2 : 1;
    }

    /// <summary>Changes anything but the content (font, size, color, spacing, box). Undoable within the editor.</summary>
    public void ChangeStyle(Func<TextStyle, TextStyle> change)
    {
        var next = change(Style) with { Text = Text };
        next = next.Clamped();
        if (next == Style) return;
        Record(typing: false);
        Apply(next, Caret, Anchor);
    }

    public void BeginPathStartDrag() => pathStartBefore = Style.Path == null ? null : Style;

    public void PreviewPathStart(double? parameter)
    {
        if (pathStartBefore?.Path is not { } path) return;
        var next = Style with { Path = parameter is { } start ? path.WithStart(start) : path };
        if (next != Style) Apply(next, Caret, Anchor);
    }

    public void EndPathStartDrag(bool keep)
    {
        var before = pathStartBefore;
        pathStartBefore = null;
        if (before == null || Style == before) return;
        if (keep) Record(typing: false, before);
        else Apply(before, Caret, Anchor);
    }

    /// <summary>Paints the selected letters in a color, or all of the text (dropping its per-letter colors) when nothing is selected. Undoable within the editor.</summary>
    public void SetColor(uint color) => SetPaint(color, null);

    public void SetPaint(uint color, VectorGradient? gradient)
    {
        var next = Style.WithPaint(color, gradient, SelectionStart, SelectionEnd);
        if (next == Style) return;
        Record(typing: false);
        Apply(next, Caret, Anchor);
    }

    // A palette drag preserves the range and records just the accepted color.
    public void PreviewColor(TextStyle original, uint color, VectorGradient? gradient = null)
    {
        var next = original.WithPaint(color, gradient, SelectionStart, SelectionEnd);
        if (next != Style) Apply(next, Caret, Anchor);
    }

    public void FinishColor(TextStyle original, bool accept)
    {
        if (original == Style) return;
        if (accept) Record(typing: false, original);
        else Apply(original, Caret, Anchor);
    }

    /// <summary>The color the Type bar shows: the first selected letter's, otherwise the letter before the caret's, which is what typing next takes.</summary>
    public uint ColorAtCaret => Style.ColorAt(HasSelection ? SelectionStart : Math.Max(0, Caret - 1));

    /// <summary>Changes the face (family, weight or slant) of the selected letters, or of all of the text when nothing is selected. Undoable within the editor.</summary>
    public void SetFace(Func<TextFace, TextFace> change)
    {
        var next = Style.WithFace(change, SelectionStart, SelectionEnd);
        if (next == Style) return;
        Record(typing: false);
        Apply(next, Caret, Anchor);
    }

    public void SetSize(double size) => ChangeStyle(st => st.WithSize(size, SelectionStart, SelectionEnd));
    public double SizeAtCaret => Style.SizeAt(HasSelection ? SelectionStart : Math.Max(0, Caret - 1));

    /// <summary>The first selected letter's face, otherwise the letter before the caret's.</summary>
    public TextFace FaceAtCaret => Style.FaceAt(HasSelection ? SelectionStart : Math.Max(0, Caret - 1));

    /// <summary>The family the Type bar's font menu shows: the one every selected letter is in, or null when they mix families.</summary>
    public string? UniformFamilyInSelection => HasSelection ? Style.UniformFamilyIn(SelectionStart, SelectionEnd) : FaceAtCaret.FontFamily;

    public TextFace? UniformFaceInSelection => HasSelection ? Style.UniformFaceIn(SelectionStart, SelectionEnd) : FaceAtCaret;

    // ---- Caret ----------------------------------------------------------------------------------------------------

    public void MoveTo(int index, bool select)
    {
        Caret = Math.Clamp(index, 0, Text.Length);
        if (!select) Anchor = Caret;
        lastWasTyping = false;
        Changed?.Invoke();
    }

    public void MoveHorizontal(int direction, bool select, bool word = false)
    {
        if (!select && HasSelection && !word) { MoveTo(direction < 0 ? SelectionStart : SelectionEnd, false); return; }
        var target = word
            ? (direction < 0 ? Layout.WordStart(Caret) : Layout.WordEnd(Caret))
            : Caret + direction * Step(Caret, direction);
        MoveTo(target, select);
    }

    public void MoveVertical(int direction, bool select) => MoveTo(Layout.IndexOnAdjacentLine(Caret, direction), select);

    public void MoveToLineEdge(bool end, bool select)
    {
        var line = Layout.Lines[Layout.LineOf(Caret)];
        MoveTo(end ? line.End : line.Start, select);
    }

    public void MoveToDocumentEdge(bool end, bool select) => MoveTo(end ? Text.Length : 0, select);

    public void SelectAll()
    {
        Anchor = 0;
        Caret = Text.Length;
        lastWasTyping = false;
        Changed?.Invoke();
    }

    public void SelectWordAt(int index)
    {
        Anchor = Layout.WordStart(Math.Min(index + 1, Text.Length));
        Caret = Layout.WordEnd(Anchor);
        lastWasTyping = false;
        Changed?.Invoke();
    }

    /// <summary>Puts the caret at a point in layout pixels; with <paramref name="select"/> the anchor stays.</summary>
    public void ClickAt(SKPoint point, bool select) => MoveTo(Layout.IndexAt(point), select);

    // ---- Undo -----------------------------------------------------------------------------------------------------

    private void Record(bool typing, TextStyle? before = null)
    {
        if (typing && lastWasTyping && undo.Count > 0) return;
        undo.Add((before ?? Style, Caret, Anchor));
        if (undo.Count > 200) undo.RemoveAt(0);
        redo.Clear();
        lastWasTyping = typing;
    }

    private void Apply(TextStyle style, int caret, int? anchor = null)
    {
        Style = style;
        layout = null;
        Caret = Math.Clamp(caret, 0, Text.Length);
        Anchor = Math.Clamp(anchor ?? Caret, 0, Text.Length);
        Changed?.Invoke();
    }

    public bool Undo()
    {
        if (undo.Count == 0) return false;
        redo.Add((Style, Caret, Anchor));
        var (style, caret, anchor) = undo[^1];
        undo.RemoveAt(undo.Count - 1);
        lastWasTyping = false;
        Apply(style, caret, anchor);
        return true;
    }

    public bool Redo()
    {
        if (redo.Count == 0) return false;
        undo.Add((Style, Caret, Anchor));
        var (style, caret, anchor) = redo[^1];
        redo.RemoveAt(redo.Count - 1);
        lastWasTyping = false;
        Apply(style, caret, anchor);
        return true;
    }
}
