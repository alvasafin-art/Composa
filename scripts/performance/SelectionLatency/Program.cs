using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.Editing;
using Composa.Model;
using Composa.Selections;
using SkiaSharp;

if (args.Length != 1) throw new ArgumentException("Pass an output JSON path outside git.");
var rows = new List<object>();
string? Hash(SKBitmap? bitmap) => bitmap == null ? null : Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));
void Measure(string name, int width, int height, Action<int> action, Func<object> state)
{
    for (var i = 0; i < 5; i++) action(i);
    var samples = new double[31];
    for (var i = 0; i < samples.Length; i++)
    {
        var start = Stopwatch.GetTimestamp();
        action(i + 5);
        samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    var sorted = samples.Order().ToArray();
    rows.Add(new { name, width, height, samples, p50 = sorted[15], p95 = sorted[29], state = state() });
    Console.WriteLine($"{name} {width}x{height}: {sorted[15]:F3} / {sorted[29]:F3} ms");
}
foreach (var (width, height) in new[] { (427, 233), (2048, 1536), (6000, 4000) })
{
    foreach (var feather in new[] { 0, 17 })
    foreach (var mode in Enum.GetValues<SelectionMode>())
    {
        var session = EditorSession.NewCanvas(width, height);
        session.Feather = 9;
        session.SelectRect(new(40, 20, width - 20, height - 10));
        var basis = Hash(session.Selection);
        session.SelectionBrushSize = 53;
        session.SelectionBrushFeather = feather;
        session.BeginSelectionBrush(new(65, 65), mode);
        Measure($"brush-{mode}-feather{feather}", width, height,
            i => session.ContinueSelectionBrush(new(65 + i % 7 * 4, 65 + i % 5 * 3)),
            () => new { mask = Hash(session.Selection), basis });
        session.EndSelectionBrush();
        var committed = Hash(session.Selection);
        session.Undo(); var undo = Hash(session.Selection);
        session.Redo(); var redo = Hash(session.Selection);
        session.BeginSelectionBrush(new(width - 1, height - 1), mode);
        session.CancelSelectionBrush();
        rows.Add(new { name = $"history-{mode}-feather{feather}", width, height, committed, undo, redo, cancel = Hash(session.Selection) });
        GC.Collect(); GC.WaitForPendingFinalizers();
    }
    foreach (var depth in Enum.GetValues<ColorDepth>())
    {
        var session = EditorSession.NewCanvas(width, height, new SKColor(120, 90, 60, 180), depth);
        session.Feather = 3;
        session.SelectRect(new(40, 30, 170, 180));
        session.BeginMovePixels(false);
        Measure($"move-{depth}", width, height, i => session.MovePixelsBy(i % 7 + 1, i % 5 + 1),
            () => new { mask = Hash(session.Selection), pixels = Hash(session.ActiveLayer!.Pixels) });
        session.EndMovePixels(false);
        GC.Collect(); GC.WaitForPendingFinalizers();
    }
}
File.WriteAllText(args[0], JsonSerializer.Serialize(new { runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString(), rows }, new JsonSerializerOptions { WriteIndented = true }));
