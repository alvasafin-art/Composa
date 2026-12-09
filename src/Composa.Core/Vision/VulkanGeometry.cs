namespace Composa.Vision;

public static class VulkanGeometry
{
    public static async Task ValidateRunner(string executable, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new IOException("A local Vulkan runner executable is required.");
        var launch = new System.Diagnostics.ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        launch.ArgumentList.Add("--probe");
        using var process = System.Diagnostics.Process.Start(launch) ?? throw new IOException("Could not start the Vulkan runner.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            throw new IOException("The Vulkan runner did not respond to its probe.");
        }
        var diagnostics = (await error.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0 || !(await output.ConfigureAwait(false)).Split('\n')
                .Any(line => line.Trim() == "composa-moge-vulkan/1"))
            throw new IOException("Expected a Composa MoGe-3 Vulkan runner. " + diagnostics);
    }
}
