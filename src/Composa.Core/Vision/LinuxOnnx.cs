using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Composa.Vision;

/// <summary>Runs vendor ORT libraries in isolation from Composa's bundled CPU runtime.</summary>
internal static class LinuxOnnx
{
    private sealed record Input(string Name, string Type, int[] Shape, int Length);
    private sealed record Request(string Model, Input[] Inputs, string[]? Outputs);
    private sealed record Response(string? Error, string? Provider, bool CpuNodes, int[][]? Shapes);

    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly ConcurrentDictionary<string, string> Devices = new(StringComparer.Ordinal);
    private static Worker? current;

    internal static string Bridge => Path.Combine(LocalGeometryRuntime.ScriptDirectory, "onnx_gpu.py");
    internal static string? DeviceFor(OnnxModel model) => Devices.GetValueOrDefault(model.Path);

    internal static void Release()
    {
        Gate.Wait();
        try
        {
            if (ModelRunner.PreferGpu) return;
            current?.Dispose();
            current = null;
            Devices.Clear();
        }
        finally { Gate.Release(); }
    }

    internal static ModelRunner.Output[] Run((string Python, string Device) runtime, OnnxModel model,
        IReadOnlyList<NamedOnnxValue> inputs, string[]? outputs, CancellationToken cancellation)
    {
        Gate.Wait(cancellation);
        try
        {
            if (current != null && (current.Exited || current.Runtime != runtime))
            {
                current.Dispose();
                current = null;
                Devices.Clear();
            }
            current ??= new Worker(runtime);
            var inference = current.Run(model.Path, inputs, outputs, cancellation);
            var name = inference.Provider switch
            {
                "MIGraphXExecutionProvider" => "AMD MIGraphX",
                "OpenVINOExecutionProvider" => "Intel OpenVINO",
                _ => LocalGeometryRuntime.DeviceName(runtime.Device)
            };
            Devices[model.Path] = name + (inference.CpuNodes ? " + CPU" : "");
            return inference.Outputs;
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or JsonException)
        {
            var diagnostics = current?.Diagnostics;
            current?.Dispose();
            current = null;
            cancellation.ThrowIfCancellationRequested();
            Devices[model.Path] = LocalGeometryRuntime.DeviceName(runtime.Device) + " — " + error.Message;
            throw new InvalidOperationException($"Could not run {model.Name} using {LocalGeometryRuntime.DeviceName(runtime.Device)}. " +
                error.Message + (string.IsNullOrWhiteSpace(diagnostics) ? "" : Environment.NewLine + diagnostics), error);
        }
        finally { Gate.Release(); }
    }

    private sealed class Worker : IDisposable
    {
        internal readonly (string Python, string Device) Runtime;
        private readonly Process process;
        private readonly BinaryReader receive;
        private readonly BinaryWriter send;
        private volatile string? diagnostics;
        internal string? Diagnostics => diagnostics;
        internal bool Exited => process.HasExited;

        internal Worker((string Python, string Device) runtime)
        {
            Runtime = runtime;
            var launch = LocalGeometryRuntime.Launch(runtime.Python, [Bridge, runtime.Device, "serve"]);
            launch.RedirectStandardInput = true;
            process = Process.Start(launch) ?? throw new IOException("The GPU worker did not start.");
            receive = new BinaryReader(process.StandardOutput.BaseStream);
            send = new BinaryWriter(process.StandardInput.BaseStream);
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (!string.IsNullOrWhiteSpace(eventArgs.Data)) diagnostics = eventArgs.Data;
            };
            process.BeginErrorReadLine();
        }

        internal (ModelRunner.Output[] Outputs, string? Provider, bool CpuNodes) Run(string model, IReadOnlyList<NamedOnnxValue> values,
            string[]? outputs, CancellationToken cancellation)
        {
            using var stop = cancellation.Register(Stop);
            var inputs = values.Select(value => value.Value switch
            {
                Tensor<float> f => new Input(value.Name, "float32", f.Dimensions.ToArray(), checked((int)f.Length)),
                Tensor<long> i => new Input(value.Name, "int64", i.Dimensions.ToArray(), checked((int)i.Length)),
                _ => throw new InvalidDataException("Unsupported input tensor type.")
            }).ToArray();
            var header = JsonSerializer.SerializeToUtf8Bytes(new Request(model, inputs, outputs));
            send.Write(header.Length);
            send.Write(header);
            foreach (var value in values)
            {
                if (value.Value is DenseTensor<float> floats)
                    send.Write(MemoryMarshal.AsBytes(floats.Buffer.Span));
                else if (value.Value is DenseTensor<long> longs)
                    send.Write(MemoryMarshal.AsBytes(longs.Buffer.Span));
                else if (value.Value is Tensor<float> sparseFloats)
                    send.Write(MemoryMarshal.AsBytes(sparseFloats.ToArray().AsSpan()));
                else if (value.Value is Tensor<long> sparseLongs)
                    send.Write(MemoryMarshal.AsBytes(sparseLongs.ToArray().AsSpan()));
            }
            send.Flush();

            var size = receive.ReadInt32();
            if (size is <= 0 or > 1024 * 1024) throw new InvalidDataException("Invalid GPU response.");
            var response = JsonSerializer.Deserialize<Response>(receive.ReadBytes(size)) ??
                throw new InvalidDataException("Missing GPU response.");
            if (response.Error != null) throw new InvalidOperationException(response.Error);
            if (response.Shapes?.Length != (outputs?.Length ?? 1)) throw new InvalidDataException("Missing GPU output.");
            var result = response.Shapes.Select(shape =>
            {
                var data = new float[shape.Aggregate(1, (length, dimension) => checked(length * dimension))];
                receive.BaseStream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
                return new ModelRunner.Output(data, shape);
            }).ToArray();
            cancellation.ThrowIfCancellationRequested();
            return (result, response.Provider, response.CpuNodes);
        }

        private void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }

        public void Dispose()
        {
            Stop();
            process.WaitForExit();
            receive.Dispose();
            try { send.Dispose(); }
            catch (IOException) { }
            process.Dispose();
        }
    }
}
