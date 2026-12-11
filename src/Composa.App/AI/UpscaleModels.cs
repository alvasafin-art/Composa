using Composa.AI;

namespace Composa.App.AI;

public sealed record UpscaleModelChoice(EngineProfile Engine, WorkflowModelSlot Slot, string Model)
{
    public override string ToString() => Model + (Engine.Id.StartsWith("seedvr2", StringComparison.Ordinal) ? " · " + Engine.DisplayName : "");
}

public static class UpscaleModels
{
    public static IReadOnlyList<WorkflowModelSlot> Slots(EngineCatalog catalog, EngineProfile engine) => engine.Binding(AiTaskKind.Upscale) is { } binding
        ? WorkflowModels.Slots(catalog.ReadWorkflow(engine, engine.Workflow(binding.Workflow)), engine.Id) : [];

    public static IReadOnlyList<UpscaleModelChoice> Choices(AiTaskService service)
    {
        if (service.ServerCapabilities is not { } capabilities || service.ConnectionState != ComfyConnectionState.Connected) return [];
        return service.Engines.Profiles.Where(engine => engine.Binding(AiTaskKind.Upscale) is { } binding
            && service.Engines.ReadWorkflow(engine, engine.Workflow(binding.Workflow)).Select(pair => pair.Value?["class_type"]?.GetValue<string>())
                .Where(type => type != null).All(type => capabilities.NodeTypes.Contains(type!)))
            .SelectMany(engine => ImageOperationModels.InstalledUtilityModels(service.Engines, engine, AiTaskKind.Upscale,
                    capabilities, service.ModelSelections(service.ConnectedServerUrl ?? ""))
                .Select(model => new UpscaleModelChoice(engine, model.FileSlot!, model.Identifier)))
            .DistinctBy(choice => (choice.Engine.Id.StartsWith("seedvr2", StringComparison.Ordinal) ? choice.Engine.Id : "upscaler", choice.Model))
            .OrderBy(choice => choice.Model, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
