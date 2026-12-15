namespace Composa.Filters;

/// <summary>Lets nested CPU kernels share the cancellation and CPU budget of one preview job.</summary>
internal static class FilterExecution
{
    private static readonly AsyncLocal<ParallelOptions?> current = new();

    public static IDisposable? Begin(CancellationToken cancellation, bool background = false)
    {
        if (!cancellation.CanBeCanceled || current.Value?.CancellationToken == cancellation) return null;
        var previous = current.Value;
        current.Value = new ParallelOptions
        {
            CancellationToken = cancellation,
            MaxDegreeOfParallelism = background ? Math.Max(1, Environment.ProcessorCount / 2) : -1
        };
        return new Restore(previous);
    }

    public static void Checkpoint() => current.Value?.CancellationToken.ThrowIfCancellationRequested();

    public static void For(int from, int to, Action<int> body, CancellationToken cancellation = default)
    {
        if (current.Value is { } options && (!cancellation.CanBeCanceled || cancellation == options.CancellationToken))
            Parallel.For(from, to, options, body);
        else if (cancellation.CanBeCanceled)
            Parallel.For(from, to, new ParallelOptions { CancellationToken = cancellation }, body);
        else
            Parallel.For(from, to, body);
    }

    private sealed class Restore(ParallelOptions? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}
