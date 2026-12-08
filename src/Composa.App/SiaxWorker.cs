using System.Diagnostics;
using System.Runtime.InteropServices;
using Composa.Vision;

namespace Composa.App;

/// <summary>Isolates DirectML initialization and inference on shared-memory Intel graphics.
/// The editor can stop a stalled driver call without interrupting another model's session.</summary>
internal sealed class SiaxWorker : IDisposable
{
    private Process? process;
    private bool gpu = true;

    internal float[] Run(float[] input, int width, int height, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try { return Exchange(input, width, height, cancellation); }
        catch (Exception error) when (gpu && !cancellation.IsCancellationRequested &&
            error is IOException or OperationCanceledException)
        {
            Trace.TraceWarning("Siax GPU worker stopped. Retrying the tile on CPU: {0}", error.Message);
            Dispose();
            gpu = false;
            return Exchange(input, width, height, cancellation);
        }
    }

    private float[] Exchange(float[] input, int width, int height, CancellationToken cancellation)
    {
        process ??= Start();
        var child = process;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (gpu) deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var stop = deadline.Token.Register(() => Stop(child));
        try
        {
            var request = child.StandardInput.BaseStream;
            using var header = new BinaryWriter(request, System.Text.Encoding.UTF8, leaveOpen: true);
            header.Write(width);
            header.Write(height);
            request.Write(MemoryMarshal.AsBytes(input.AsSpan()));
            request.Flush();
            var output = new float[checked(width * height * 48)];
            child.StandardOutput.BaseStream.ReadExactly(MemoryMarshal.AsBytes(output.AsSpan()));
            return output;
        }
        finally { deadline.Token.ThrowIfCancellationRequested(); }
    }

    private Process Start()
    {
        var executable = Environment.ProcessPath ?? throw new IOException("Cannot locate the upscale worker.");
        var launch = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            launch.ArgumentList.Add(typeof(Program).Assembly.Location);
        launch.ArgumentList.Add("--siax-worker");
        launch.ArgumentList.Add(gpu ? "gpu" : "cpu");
        launch.Environment["COMPOSA_MODELS_DIR"] = Path.GetDirectoryName(SiaxUpscaler.Model.Path);
        return Process.Start(launch) ?? throw new IOException("Cannot start the upscale worker.");
    }

    internal static int Serve(bool gpu)
    {
        ModelRunner.PreferGpu = gpu;
        using var input = Console.OpenStandardInput();
        using var header = new BinaryReader(input);
        using var output = Console.OpenStandardOutput();
        try
        {
            while (true)
            {
                int width = header.ReadInt32(), height = header.ReadInt32();
                if (width is < 1 or > 176 || height is < 1 or > 176) return 2;
                var tensor = new float[width * height * 3];
                input.ReadExactly(MemoryMarshal.AsBytes(tensor.AsSpan()));
                var (planes, w, h) = ModelRunner.RunImage(SiaxUpscaler.Model, tensor, width, height);
                if (w != width * 4 || h != height * 4 || planes.Length != w * h * 3) return 2;
                output.Write(MemoryMarshal.AsBytes(planes.AsSpan()));
                output.Flush();
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    private static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (process == null) return;
        Stop(process);
        process.Dispose();
        process = null;
    }
}
