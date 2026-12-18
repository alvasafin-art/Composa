using Avalonia.Controls;
using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.AI;
using Composa.Editing;
using Composa.Selections;
using Composa.Vision;
using SkiaSharp;
using SelectionMode = Composa.Selections.SelectionMode;

namespace Composa.App;

public sealed partial class MainWindow
{
    private bool localSelectionBusy;
    private SubjectDetect LocalDetect => settings.ObjectSelectionModel switch
    {
        ObjectSelectionSource.Person => SubjectDetect.Person,
        ObjectSelectionSource.PlainBackdrop => SubjectDetect.Backdrop,
        _ => SubjectDetect.Any
    };

    private sealed record ObjectModelChoice(ObjectSelectionSource Source, string Label, string? ServerModel = null, string? SlotKey = null,
        ObjectSelectionProfile Profile = ObjectSelectionProfile.Normal, ImageGenerationRoute Route = ImageGenerationRoute.BuiltIn);
    private ComboBox? objectModelsCombo;
    private string? objectModelChoicesStamp;
    private bool refreshingObjectModels;
    private List<ObjectModelChoice> objectModelChoices = [];

    private Composa.AI.EngineProfile? ObjectSelectionEngine() => aiTasks.EngineFor(AiTaskKind.ObjectSelection)
        ?? aiTasks.Engines.Profiles.FirstOrDefault(pack => pack.Binding(AiTaskKind.ObjectSelection) != null);

    private List<ObjectModelChoice> AvailableObjectModels()
    {
        var choices = new List<ObjectModelChoice>
        {
            new(ObjectSelectionSource.Local, Locale.T("Normal")),
            new(ObjectSelectionSource.Local, Locale.T("Hair and fur"), Profile: ObjectSelectionProfile.HairAndFur),
            new(ObjectSelectionSource.Local, Locale.T("Fine details and text"), Profile: ObjectSelectionProfile.FineDetailsAndText)
        };
        const AiTaskKind task = AiTaskKind.ObjectSelection;
        foreach (var route in new[] { ImageGenerationRoute.LocalCodex, ImageGenerationRoute.DirectApi })
            if ((DirectImageGenerator.For(settings, task) with { Route = route }).Availability(task) == null)
                choices.Add(new(ObjectSelectionSource.Local, route == ImageGenerationRoute.LocalCodex ? "rembg · CLI" : "BiRefNet · fal API", Route: route));
        var engine = ObjectSelectionEngine();
        if (engine != null && aiTasks.ServerCapabilities is { } server && aiTasks.ConnectionState == ComfyConnectionState.Connected)
        {
            try
            {
                if (ComfyServerAddress.Parse(settings.ComfyServerUrl).ToString() != aiTasks.ConnectedServerUrl) return choices;
                foreach (var model in ImageOperationModels.InstalledUtilityModels(aiTasks.Engines, engine, task, server))
                    choices.Add(new(ObjectSelectionSource.ComfyUI, model.Identifier + " · ComfyUI", model.Identifier,
                        model.FileSlot!.Key, Route: ImageGenerationRoute.ComfyWorkflow));
            }
            catch (Exception error) when (error is IOException or FormatException or System.Text.Json.JsonException) { }
        }
        return choices;
    }

    private void RefreshObjectModelChoices()
    {
        if (objectModelsCombo == null) return;
        var route = PanelRoute(AiTaskKind.ObjectSelection);
        var selectedWeight = PanelChoice(AiTaskKind.ObjectSelection)?.Identifier ?? settings.ObjectSelectionComfyModel;
        var choices = AvailableObjectModels();
        var stamp = string.Join("\n", choices.Select(c => c.Label + c.SlotKey)) + route + selectedWeight + settings.LocalSelectionProfile;
        if (objectModelChoicesStamp == stamp) return;
        objectModelChoicesStamp = stamp; objectModelChoices = choices;
        refreshingObjectModels = true;
        objectModelsCombo.ItemsSource = choices.Select(c => c.Label).ToArray();
        objectModelsCombo.SelectedIndex = choices.FindIndex(c => c.Route == route && (route == ImageGenerationRoute.ComfyWorkflow
            ? c.ServerModel == selectedWeight : route != ImageGenerationRoute.BuiltIn || c.Profile == settings.LocalSelectionProfile));
        if (objectModelsCombo.SelectedIndex < 0 && route == ImageGenerationRoute.ComfyWorkflow)
            objectModelsCombo.SelectedIndex = choices.FindIndex(c => c.Route == route);
        objectModelsCombo.PlaceholderText = route == ImageGenerationRoute.ComfyWorkflow
            ? selectedWeight ?? "Connect ComfyUI to list models" : Locale.T("Choose an installed model");
        refreshingObjectModels = false;
    }

    private Control ObjectSelectionModelMenu()
    {
        var combo = objectModelsCombo = new ComboBox { Width = 200, Name = "ObjectSelectionModel", Classes = { "model-field" } };
        objectModelChoicesStamp = null;
        combo.SelectionChanged += (_, _) =>
        {
            if (refreshingObjectModels || combo.SelectedIndex < 0 || combo.SelectedIndex >= objectModelChoices.Count) return;
            var choice = objectModelChoices[combo.SelectedIndex];
            settings.ImageOperationRoutes[AiTaskKind.ObjectSelection] = choice.Route;
            if (choice.Route == ImageGenerationRoute.BuiltIn)
            {
                settings.ObjectSelectionModel = choice.Source;
                settings.LocalSelectionProfile = choice.Profile;
            }
            if (choice.SlotKey != null && choice.ServerModel != null)
            {
                settings.ObjectSelectionModel = ObjectSelectionSource.ComfyUI;
                settings.ObjectSelectionComfyModel = choice.ServerModel;
                var address = aiTasks.ConnectedServerUrl ?? settings.ComfyServerUrl;
                var selected = new Dictionary<string, string>(settings.ComfyModelsFor(address)) { [choice.SlotKey] = choice.ServerModel };
                var engine = ObjectSelectionEngine();
                settings.SetComfyModels(address, selected);
                if (engine != null)
                {
                    settings.AiTaskModelKeys[nameof(AiTaskKind.ObjectSelection)] = aiTasks.Engines.ModelFor(engine, AiTaskKind.ObjectSelection, selected).ModelKey;
                    settings.AiTaskEngineIds[nameof(AiTaskKind.ObjectSelection)] = engine.Id;
                }
            }
            if (session != null) session.Detect = LocalDetect;
            settings.Save();
            RefreshAiUi();
        };
        RefreshObjectModelChoices();
        Locale.Tip(combo, "Click an object or drag a box around it. Use Alt for corrections.");
        return combo;
    }

    internal async Task RunObjectSelection(SKRectI? region, SelectionMode mode, SKPointI? point = null)
    {
        var target = session;
        if (target == null || localSelectionBusy || canvas.IsDragging || target.IsInteracting) return;
        var route = PanelRoute(AiTaskKind.ObjectSelection);
        if (DirectImageGenerator.IsDirect(route))
        {
            if (point is { } clicked && !target.Document.Bounds.Contains(clicked.X, clicked.Y)) return;
            await RunAi(AiTaskKind.ObjectSelection, useInlinePrompt: true, selectionRegion: region ?? target.Document.Bounds, selectionOperation: mode, selectionPoint: point);
            return;
        }
        if (route == ImageGenerationRoute.BuiltIn)
        {
            localSelectionBusy = true;
            RefreshOpeningsButton();
            refreshOptions?.Invoke();
            try
            {
                var found = await ProgressWindow.Run(this, "Selecting with MagicTouch…", async (c, progress) =>
                {
                    return await SelectLocalObject(target, region, point, mode, c, progress);
                });
                if (found == false && session == target)
                    ShowNote(target.SampleAllLayers ? "No object found. Try a tighter box or click inside the object."
                        : "No object found on this layer. Try a tighter box or enable Sample all layers.");
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { ShowProblem("Object selection failed: " + error.Message); }
            finally
            {
                localSelectionBusy = false;
                RefreshOpeningsButton();
                refreshOptions?.Invoke();
            }
            return;
        }
        if (route == ImageGenerationRoute.ComfyWorkflow)
        {
            if (point is { } p)
            {
                // A ComfyUI workflow consumes a search image, so a point uses the whole picture.
                if (p.X < 0 || p.Y < 0 || p.X >= target.Document.Width || p.Y >= target.Document.Height) return;
                region = target.Document.Bounds;
            }
            await RunAi(AiTaskKind.ObjectSelection, useInlinePrompt: true, selectionRegion: region ?? target.Document.Bounds, selectionOperation: mode, selectionPoint: point);
            return;
        }
    }

    private Task<bool?> SelectLocalObject(EditorSession target, SKRectI? region, SKPointI? point,
        SelectionMode mode, CancellationToken cancellation, IProgress<string>? progress = null, bool assistant = false) =>
        target.SelectLocalObjectAsync(point, region ?? (point == null ? target.Document.Bounds : null),
            settings.LocalSelectionProfile, mode, cancellation, progress,
            canApply: () => sessions.Contains(target) && (assistant || session == target), allowTransaction: assistant);

    internal async Task SelectSubjectForAssistant(EditorSession target, SelectionMode mode, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!sessions.Contains(target) || localSelectionBusy || IsDragging || (target.IsInteracting && !target.IsInTransaction))
            throw new InvalidOperationException("Finish the current interaction before selecting a subject.");
        var region = target.Selection is { } selection ? SelectionMask.Bounds(selection) : target.Document.Bounds;
        if (PanelRoute(AiTaskKind.ObjectSelection) == ImageGenerationRoute.BuiltIn)
        {
            localSelectionBusy = true;
            try
            {
                var found = await SelectLocalObject(target, region, null, mode, cancellation, assistant: true);
                if (found == null) throw new InvalidOperationException("The document changed during object selection.");
                if (found == false) throw new InvalidOperationException("No object found. Try a tighter selection or enable Sample all layers.");
            }
            finally
            {
                localSelectionBusy = false;
                RefreshOpeningsButton();
                refreshOptions?.Invoke();
            }
            return;
        }

        await RunAi(AiTaskKind.ObjectSelection, useInlinePrompt: true, selectionRegion: region, selectionOperation: mode,
            assistantSelectionTarget: target, cancellation: cancellation);
    }

    private bool CanRefineObjectOpenings => !localSelectionBusy && session is { IsInteracting: false, Selection: { } selected }
        && !SelectionMask.IsEmpty(selected);

    internal async Task RefineObjectOpenings()
    {
        if (!CanRefineObjectOpenings || session is not { } target || canvas.IsDragging) return;
        if (!ModelRunner.CanRun(LocalSelectionModels.Openings))
        {
            ShowProblem("Install BiRefNet V2 Lite DIS5K in AI Settings → Models.");
            return;
        }
        localSelectionBusy = true;
        RefreshOpeningsButton();
        try
        {
            var applied = await ProgressWindow.Run(this, "Refining openings…", cancellation =>
                target.RefineSelectionOpeningsAsync(cancellation, () => session == target && sessions.Contains(target)));
            if (applied == false && session == target) ShowNote("No openings changed.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowProblem("Could not refine openings: " + error.Message); }
        finally { localSelectionBusy = false; RefreshOpeningsButton(); }
    }

    private Button? openingsButton;
    private void RefreshOpeningsButton()
    {
        if (openingsButton != null) openingsButton.IsEnabled = CanRefineObjectOpenings;
    }

    private Control ObjectOpeningsButton()
    {
        var button = openingsButton = Flat("Refine openings", () => _ = RefineObjectOpenings());
        button.Name = "RefineObjectOpenings";
        RefreshOpeningsButton();
        return button;
    }
}
