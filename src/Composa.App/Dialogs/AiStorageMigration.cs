using Avalonia.Controls;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed class AiStorageMigration : DialogWindow
{
    private readonly string source;
    private readonly string destination;
    private readonly Control transfer;
    private bool copying;

    private static string T(string ru, string en) => Locale.Language == "ru" ? ru : en;

    private AiStorageMigration(string source, string destination, Control transfer)
        : base(T("Где хранить файлы ИИ?", "Where should AI files be stored?"),
            Ui.Column(14,
                Heading(T("Файлы ИИ рядом с Composa", "Keep AI files with Composa"), 18),
                Caption(T("Можно скопировать модели, движки и установленный редактором ComfyUI без повторной загрузки. Исходные файлы останутся на месте.",
                    "Copy models, runtimes and Composa-managed ComfyUI without downloading them again. Original files will be kept.")),
                Card(Ui.Column(6, Caption("Current AI folder"), PathLabel(source))),
                Card(Ui.Column(6, Caption(T("Новая папка", "New folder")), PathLabel(destination),
                    Caption(AiSetupWizard.SpaceLabel(destination)))),
                transfer),
            T("Скопировать и продолжить", "Copy and continue"))
    {
        this.transfer = transfer;
        transfer.IsVisible = false;
        this.source = source;
        this.destination = destination;
        ((StackPanel)Content!).Width = 540;
        SetCancelLabel(T("Оставить в старой папке", "Keep current folder"));
        Closing += (_, e) =>
        {
            if (!copying) return;
            e.Cancel = true;
            SettingsTransfer.Cancel();
        };
    }

    private static TextBlock PathLabel(string path) => new()
    {
        Text = path, TextWrapping = Avalonia.Media.TextWrapping.Wrap
    };

    protected override async void Accept()
    {
        if (copying || SettingsTransfer.IsBusy) return;
        copying = true;
        transfer.IsVisible = true;
        Buttons.IsEnabled = false;
        try
        {
            var success = await SettingsTransfer.Run("Preparing AI storage…", (progress, cancel) =>
                Task.Run(() => AiStorage.CopyAsync(source, destination, progress, cancel), cancel));
            if (success)
            {
                copying = false;
                Close(true);
            }
        }
        finally
        {
            copying = false;
            Buttons.IsEnabled = true;
        }
    }

    internal static async Task Choose(Window owner, Settings settings, string legacy, string destination)
    {
        using var lifetime = new CancellationTokenSource();
        try
        {
            var dialog = new AiStorageMigration(legacy, destination, SettingsTransfer.View(lifetime.Token));
            var copy = await dialog.ShowDialog<bool?>(owner);
            // Closing the window leaves the old library active for this launch.
            // Only the explicit Keep action pins the legacy folder.
            settings.AiStorageDirectory = copy == true ? "." : legacy;
            settings.KeepLegacyAiStorage = copy == false;
        }
        finally { lifetime.Cancel(); }
    }
}
