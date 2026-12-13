using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Composa.App.AI;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public sealed class AiStoragePreferenceTests
{
    [Fact]
    public void Legacy_files_do_not_redirect_a_new_installation_or_override_a_custom_folder()
    {
        var temp = Directory.CreateTempSubdirectory("composa-storage-");
        try
        {
            var current = temp.CreateSubdirectory("current").FullName;
            Assert.Equal(Path.Combine(current, "AI"), AiStorage.InstallationFolder(current));
            File.WriteAllText(Path.Combine(current, "sq.version"), "portable");
            var target = AiStorage.InstallationFolder(current + Path.DirectorySeparatorChar);
            Assert.Equal(Path.Combine(temp.FullName, "AI"), target);
            var old = temp.CreateSubdirectory("AppData");
            var settings = new Settings();
            Assert.False(AiStorage.ShouldOfferMigration(settings, old.FullName, target));
            File.WriteAllText(Path.Combine(old.CreateSubdirectory("models").FullName, "installed.onnx"), "legacy");
            Assert.Equal(target, AiStorage.Resolve(settings, target));
            Assert.True(AiStorage.ShouldOfferMigration(settings, old.FullName, target));
            Assert.False(AiStorage.ShouldOfferMigration(settings, old.FullName, old.FullName));
            settings.AiStorageDirectory = temp.CreateSubdirectory("Custom").FullName;
            Assert.Equal(settings.AiStorageDirectory, AiStorage.Resolve(settings, target));
            Assert.False(AiStorage.ShouldOfferMigration(settings, old.FullName, target));
        }
        finally { temp.Delete(true); }
    }

    private static void Click(AiStorageMigration dialog, bool copy)
    {
        Dispatcher.UIThread.RunJobs();
        var button = dialog.FooterButtons.Children.OfType<Button>().Single(b => copy ? b.IsDefault : b.IsCancel);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Old_pinned_cache_is_a_one_time_choice_and_originals_are_preserved(bool copy)
    {
        var temp = Directory.CreateTempSubdirectory("composa-storage-");
        var owner = new Window();
        var previous = Locale.Language;
        Locale.Language = "ru";
        owner.Show();
        try
        {
            var old = temp.CreateSubdirectory("AppData").FullName;
            var target = Path.Combine(temp.FullName, "AI");
            var settings = new Settings { AiStorageDirectory = old };
            string[] files = [Path.Combine("models", "model.onnx"), Path.Combine("geometry-runtime", "data"),
                Path.Combine("ComfyUI", ManagedComfy.OwnerMarker), Path.Combine("ComfyUI", "ComfyUI", "models", "model.bin")];
            foreach (var relative in files)
            {
                var path = Path.Combine(old, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, relative);
            }
            Assert.True(AiStorage.ShouldOfferMigration(settings, old, target));
            var pending = AiStorageMigration.Choose(owner, settings, old, target);
            if (pending.IsCompleted) await pending;
            var dialog = Assert.IsType<AiStorageMigration>(Assert.Single(owner.OwnedWindows));
            if (copy) Assert.True(Screenshots.Save(dialog, "storage-migration-ru"));
            Click(dialog, copy);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var restored = settings.CopyPreferences();
            Assert.False(AiStorage.ShouldOfferMigration(restored, old, target));
            Assert.Equal(copy ? target : old, AiStorage.Resolve(restored, target));
            foreach (var relative in files)
            {
                Assert.Equal(relative, File.ReadAllText(Path.Combine(old, relative)));
                if (copy) Assert.Equal(relative, File.ReadAllText(Path.Combine(target, relative)));
                else Assert.False(File.Exists(Path.Combine(target, relative)));
            }
        }
        finally { owner.Close(); Locale.Language = previous; temp.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Conflicting_model_leaves_choice_open_and_does_not_overwrite_either_copy()
    {
        var temp = Directory.CreateTempSubdirectory("composa-storage-");
        var owner = new Window();
        owner.Show();
        try
        {
            var old = temp.CreateSubdirectory("AppData");
            var target = temp.CreateSubdirectory("AI");
            var original = Path.Combine(old.CreateSubdirectory("models").FullName, "same.onnx");
            var other = Path.Combine(target.CreateSubdirectory("models").FullName, "same.onnx");
            File.WriteAllText(original, "old");
            File.WriteAllText(other, "new");
            var settings = new Settings { AiStorageDirectory = old.FullName };
            var pending = AiStorageMigration.Choose(owner, settings, old.FullName, target.FullName);
            var dialog = Assert.IsType<AiStorageMigration>(Assert.Single(owner.OwnedWindows));
            Click(dialog, true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (SettingsTransfer.IsBusy) await Task.Delay(10, deadline.Token);
            Assert.False(pending.IsCompleted);
            Assert.Equal(old.FullName, settings.AiStorageDirectory);
            Assert.Equal("old", File.ReadAllText(original));
            Assert.Equal("new", File.ReadAllText(other));
            dialog.Close();
            await pending.WaitAsync(deadline.Token);
            Assert.True(AiStorage.ShouldOfferMigration(settings, old.FullName, target.FullName));
        }
        finally { owner.Close(); temp.Delete(true); }
    }

    [Fact]
    public async Task Copy_never_claims_an_existing_unmanaged_server()
    {
        var temp = Directory.CreateTempSubdirectory("composa-storage-");
        try
        {
            var old = temp.CreateSubdirectory("old");
            var target = temp.CreateSubdirectory("AI");
            File.WriteAllText(Path.Combine(old.CreateSubdirectory("ComfyUI").FullName, ManagedComfy.OwnerMarker), "owned");
            var other = target.CreateSubdirectory("ComfyUI").FullName;
            File.WriteAllText(Path.Combine(other, "main.py"), "existing");
            await Assert.ThrowsAsync<IOException>(() => AiStorage.CopyAsync(old.FullName, target.FullName, null,
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(Path.Combine(other, ManagedComfy.OwnerMarker)));
            Assert.Equal("existing", File.ReadAllText(Path.Combine(other, "main.py")));
        }
        finally { temp.Delete(true); }
    }
}
