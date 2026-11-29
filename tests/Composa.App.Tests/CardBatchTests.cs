using System.Buffers.Binary;
using System.Text.Json;
using Composa.App.Automation;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class CardBatchTests : IDisposable
{
    private const string Recipe = """
        const card = app.activeDocument;
        card.findLayersByName('Title')[0].text = batch.data.title;
        const hero = batch.addImage('hero');
        hero.name = 'Hero';
        hero.transform = { x: 5, y: 24, width: 32, height: 20 };
        """;

    private readonly string root = Directory.CreateTempSubdirectory("composa-card-test-").FullName;
    private CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Published_pair_is_editable_profiled_and_byte_identical_in_a_fresh_output(ColorDepth depth)
    {
        var request = CreateInputs(depth);
        var (status, events) = await Run(request);
        Assert.Equal(0, status);
        var first = Published(events, "spring");
        var comparison = request with { Output = Path.Combine(root, "comparison") };
        var (compareStatus, compareEvents) = await Run(comparison);
        Assert.Equal(0, compareStatus);
        AssertPairEqual(first, Published(compareEvents, "spring"));

        var loaded = ProjectFile.Load(Path.Combine(first, "card.cmps"));
        Assert.Equal(depth, loaded.Depth);
        Assert.Equal(300, loaded.Resolution);
        Assert.Equal(RgbProfile.DisplayP3, loaded.Profile);
        Assert.Contains(loaded.AllLayers(), layer => layer.Name == "Hero" && layer.Pixels != null);
        var title = Assert.Single(loaded.AllLayers(), layer => layer.Name == "Title");
        Assert.Equal("Spring test", title.Text?.Text);
        var edit = new EditorSession(loaded);
        var edited = new JavaScriptRuntime().Execute(edit, "doc.findLayersByName('Title')[0].text = 'Still editable';");
        Assert.Null(edited.ExportedPath);
        Assert.Equal("Still editable", edit.Document.AllLayers().Single(layer => layer.Name == "Title").Text!.Text);
        edit.Undo();
        Assert.Equal("Spring test", edit.Document.AllLayers().Single(layer => layer.Name == "Title").Text!.Text);
        edit.Redo();
        Assert.Equal("Still editable", edit.Document.AllLayers().Single(layer => layer.Name == "Title").Text!.Text);

        var pngPath = Path.Combine(first, "card.png");
        var png = File.ReadAllBytes(pngPath);
        Assert.Equal(depth == ColorDepth.Sixteen ? 16 : 8, png[24]);
        var ppi = PngChunk(png, "pHYs"u8);
        Assert.InRange(BinaryPrimitives.ReadInt32BigEndian(ppi), 11810, 11812);
        Assert.Equal(ppi[..4], ppi[4..8]);
        Assert.Equal(1, ppi[8]);
        using var decoded = ImageFiles.Load(pngPath, depth, preserveProfile: true);
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(decoded));
        using var flatten = new EditorSession(ProjectFile.Load(Path.Combine(first, "card.cmps"))).Flatten();
        Assert.Equal(ImageFiles.Encode(flatten, ExportFormat.Png, quality: 100, resolution: 300), png);
        Assert.Equal("Original title", ProjectFile.Load(request.Template).AllLayers().Single(layer => layer.Name == "Title").Text!.Text);
    }

    [Fact]
    public async Task Resume_verifies_pair_and_inputs_and_keeps_previous_generations()
    {
        var request = CreateInputs();
        var (firstCode, firstEvents) = await Run(request);
        Assert.Equal(0, firstCode);
        var spring = Published(firstEvents, "spring");
        var autumn = Published(firstEvents, "autumn");
        var original = File.ReadAllBytes(Path.Combine(spring, "card.png"));
        var previous = DateTime.UtcNow.Date.AddDays(-3);
        File.SetLastWriteTimeUtc(Path.Combine(spring, "card.png"), previous);

        var (resumeCode, resumeEvents) = await Run(request);
        Assert.Equal(0, resumeCode);
        Assert.Equal(["spring", "autumn"], resumeEvents.Where(e => e.Status == "skipped").Select(e => e.Id));
        Assert.Equal(previous, File.GetLastWriteTimeUtc(Path.Combine(spring, "card.png")));

        SaveImage(Path.Combine(root, "autumn.png"), SKColors.Purple);
        var (inputCode, inputEvents) = await Run(request);
        Assert.Equal(0, inputCode);
        Assert.Contains(inputEvents, e => e.Status == "skipped" && e.Id == "spring");
        var newAutumn = Published(inputEvents, "autumn");
        Assert.NotEqual(newAutumn, autumn);
        Assert.False(File.ReadAllBytes(Path.Combine(autumn, "card.png")).SequenceEqual(File.ReadAllBytes(Path.Combine(newAutumn, "card.png"))));

        File.AppendAllText(request.Script, "\n// changed recipe");
        var (scriptCode, scriptEvents) = await Run(request);
        Assert.Equal(0, scriptCode);
        Assert.Equal(2, scriptEvents.Count(e => e.Status == "published"));
        Assert.NotEqual(spring, Published(scriptEvents, "spring"));
        var newTemplate = ProjectFile.Load(request.Template);
        newTemplate.Resolution = 144;
        ProjectFile.Save(newTemplate, request.Template);
        var (templateCode, templateEvents) = await Run(request);
        Assert.Equal(0, templateCode);
        Assert.Equal(2, templateEvents.Count(e => e.Status == "published"));
        var latest = Published(templateEvents, "spring");
        Assert.NotEqual(Published(scriptEvents, "spring"), latest);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(spring, "card.png")));

        var collided = Path.Combine(latest, "card.png");
        File.WriteAllText(collided, "foreign data");
        var (conflictCode, conflictEvents) = await Run(request);
        Assert.Equal(1, conflictCode);
        Assert.Contains("cannot be verified", conflictEvents.Last().Error);
        Assert.Equal("foreign data", File.ReadAllText(collided));
        File.Delete(collided);
        var (partialCode, partialEvents) = await Run(request);
        Assert.Equal(1, partialCode);
        Assert.DoesNotContain(partialEvents, e => e.Status == "skipped" || e.Status == "published");
        Assert.True(File.Exists(Path.Combine(latest, "card.cmps")));
    }

    [Fact]
    public async Task Cancel_and_script_failure_leave_the_previous_pair_and_no_partial_result()
    {
        var request = CreateInputs();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        List<CardBatch.Progress> progress = [];
        var code = await CardBatch.RunAsync(request, e =>
        {
            progress.Add(e);
            if (e is { Status: "writing-png", Id: "autumn" }) cancel.Cancel();
        }, cancel.Token);
        Assert.Equal(130, code);
        Assert.Equal("cancelled", progress.Last().Status);
        Assert.NotNull(Published(progress, "spring"));
        Assert.Single(Directory.GetDirectories(request.Output));

        var (resumeCode, resumed) = await Run(request);
        Assert.Equal(0, resumeCode);
        Assert.Contains(resumed, e => e.Status == "skipped" && e.Id == "spring");
        Assert.NotNull(Published(resumed, "autumn"));

        File.AppendAllText(request.Script, "\ncard.export('forbidden.png');");
        var (failure, failed) = await Run(request);
        Assert.Equal(1, failure);
        Assert.Contains("export permission", failed.Last().Error);
        Assert.Equal(2, Directory.GetDirectories(request.Output).Length);
    }

    [Fact]
    public async Task Script_is_one_undo_transaction_and_rolls_back_after_a_missing_alias()
    {
        var request = CreateInputs();
        var editor = new EditorSession(ProjectFile.Load(request.Template));
        var runtime = new JavaScriptRuntime();
        var data = JsonSerializer.SerializeToElement(new { title = "Batch title" });
        var batch = new JavaScriptRuntime.BatchInputs("spring", data, alias => alias == "hero"
            ? (ImageFiles.Load(Path.Combine(root, "spring.png")), Guid.NewGuid())
            : throw new InvalidDataException("Alias unavailable"));
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.ExecuteBatchAsync(editor, Recipe + "\nbatch.addImage('missing');", batch, Token));
        Assert.Equal(0, editor.History.Count);
        Assert.DoesNotContain(editor.Document.AllLayers(), layer => layer.Name == "Hero");
        Assert.Equal("Original title", editor.Document.AllLayers().Single(layer => layer.Name == "Title").Text!.Text);
        await runtime.ExecuteBatchAsync(editor, Recipe, batch, Token);
        Assert.Equal(1, editor.History.Count);
        editor.Undo();
        Assert.DoesNotContain(editor.Document.AllLayers(), layer => layer.Name == "Hero");
        editor.Redo();
        Assert.Contains(editor.Document.AllLayers(), layer => layer.Name == "Hero");
    }

    private CardBatch.Request CreateInputs(ColorDepth depth = ColorDepth.Eight)
    {
        var template = Path.Combine(root, "template.cmps");
        var script = Path.Combine(root, "recipe.js");
        var variants = Path.Combine(root, "variants.json");
        var editor = EditorSession.NewCanvas(80, 60, SKColors.White, depth);
        editor.AssignColorProfile(RgbProfile.DisplayP3);
        editor.Document.Resolution = 300;
        var title = editor.AddText(new(2, 2), new() { Text = "Original title", Size = 12 });
        editor.Rename(title, "Title");
        ProjectFile.Save(editor.Document, template);
        File.WriteAllText(script, Recipe);
        SaveImage(Path.Combine(root, "spring.png"), SKColors.Green);
        SaveImage(Path.Combine(root, "autumn.png"), SKColors.Orange);
        File.WriteAllText(variants, """
            {"variants":[
               {"id":"spring","data":{"title":"Spring test"},"files":{"hero":"spring.png"}},
               {"id":"autumn","data":{"title":"Autumn test"},"files":{"hero":"autumn.png"}}
            ]}
            """);
        return new(template, variants, script, Path.Combine(root, "out"));
    }

    private async Task<(int, List<CardBatch.Progress>)> Run(CardBatch.Request request)
    {
        List<CardBatch.Progress> events = [];
        var code = await CardBatch.RunAsync(request, events.Add, Token);
        return (code, events);
    }

    private static string Published(List<CardBatch.Progress> events, string id) =>
        Assert.Single(events, e => e.Status == "published" && e.Id == id).Directory!;

    private static void AssertPairEqual(string a, string b)
    {
        foreach (var file in new[] { "card.cmps", "card.png", "result.json" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(a, file)), File.ReadAllBytes(Path.Combine(b, file)));
    }

    private static void SaveImage(string path, SKColor color)
    {
        using var bitmap = Pixels.NewColor(40, 25);
        bitmap.Erase(color);
        ImageFiles.Save(bitmap, path, ExportFormat.Png);
    }

    private static byte[] PngChunk(ReadOnlySpan<byte> png, ReadOnlySpan<byte> kind)
    {
        png = png[8..];
        while (png.Length >= 12)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(png);
            if (png[4..8].SequenceEqual(kind)) return png.Slice(8, size).ToArray();
            png = png[(size + 12)..];
        }
        throw new InvalidDataException("PNG chunk not found.");
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
