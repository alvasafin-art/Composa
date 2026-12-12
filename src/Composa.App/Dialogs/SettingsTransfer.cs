using Avalonia.Controls;
using Avalonia.Media;
using Composa.IO;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

/// <summary>Installation owns its cancellation independently of the settings window.</summary>
internal static class SettingsTransfer
{
    internal static string Status => Locale.Message(progress.Stage ?? "") +
        (progress.Total is > 0 ? $"  ·  {Math.Clamp(progress.Bytes * 100 / progress.Total.Value, 0, 100)} %" : "");
    private static CancellationTokenSource? running;
    private static TransferProgress progress;
    private static bool waitingForServer;
    internal static bool IsBusy => running != null;
    internal static event Action? Changed;

    internal static async Task<bool> Run(string stage, Func<IProgress<TransferProgress>, CancellationToken, Task> work,
        bool waitForServer = false)
    {
        if (IsBusy) return false;
        using var cancel = new CancellationTokenSource();
        running = cancel;
        waitingForServer = waitForServer;
        progress = new(stage);
        var reporter = new Progress<TransferProgress>(value =>
        {
            if (!ReferenceEquals(running, cancel) || cancel.IsCancellationRequested) return;
            progress = value;
            Changed?.Invoke();
        });
        try
        {
            Changed?.Invoke();
            await work(reporter, cancel.Token);
            progress = new("Done");
            return true;
        }
        catch (OperationCanceledException)
        {
            progress = new(cancel.IsCancellationRequested
                ? waitForServer ? "Stopped waiting. The server may still be downloading the model." : "Model operation canceled."
                : "Model download timed out.");
            return false;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or
            InvalidDataException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            progress = new("AI operation failed. · " + error.Message);
            return false;
        }
        finally
        {
            running = null;
            waitingForServer = false;
            Changed?.Invoke();
        }
    }

    internal static void Cancel()
    {
        if (running == null) return;
        running.Cancel();
        Changed?.Invoke();
    }

    internal static Control View(CancellationToken window)
    {
        var bar = new ProgressBar { Name = "SettingsTransferProgress", Maximum = 1 };
        var cancel = Ui.TextButton("Cancel", Cancel);
        cancel.Name = "CancelSettingsTransfer";
        var caption = Caption("");
        caption.TextWrapping = TextWrapping.Wrap;
        var panel = Ui.Column(4, Columns("*,Auto", bar, cancel), caption);

        void Refresh()
        {
            panel.IsVisible = IsBusy || !string.IsNullOrEmpty(progress.Stage);
            bar.IsVisible = IsBusy && progress.Total > 0;
            bar.Value = progress.Total is > 0 ? Math.Clamp((double)progress.Bytes / progress.Total.Value, 0, 1) : 0;
            cancel.Content = Locale.T(waitingForServer ? "Stop waiting" : "Cancel");
            cancel.IsVisible = IsBusy;
            cancel.IsEnabled = running?.IsCancellationRequested == false;
            var text = running?.IsCancellationRequested == true ? Locale.T("Stopping") : Locale.Message(progress.Stage ?? "");
            if (IsBusy && (progress.Bytes > 0 || progress.Total > 0))
            {
                var bytes = progress.Bytes / 1_000_000d;
                text += " · " + (progress.Total is > 0
                    ? string.Format(Locale.T("{0:0.0} / {1:0.0} MB"), bytes, progress.Total.Value / 1_000_000d)
                    : string.Format(Locale.T("{0:0.0} MB"), bytes));
            }
            caption.Text = text;
        }
        Changed += Refresh;
        window.Register(() => Changed -= Refresh);
        Refresh();
        return panel;
    }
}
