using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Automation;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.Tests;

public class AuditDb5UiTests
{
    static EditorSession TwoBoards()
    {
        var s = EditorSession.NewCanvas(16,12,SKColors.Coral);
        s.ConvertToArtboards("A");
        s.AddArtboard("B",SKRectI.Create(40,0,20,10));
        s.AddBlankLayer();
        return s;
    }

    [AvaloniaFact] public async Task LinkedSourceSurvivesEditorSave()
    {
        var path = Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".cmps");
        var window = new MainWindow { Width=1100, Height=760 };
        window.Show();
        try {
            ProjectFile.Save(TwoBoards().CaptureProject(),path);
            window.AddSession(EditorSession.NewCanvas(240,180));
            var layer = (await window.PlaceSmartObjectPath(path))!;
            var contents = window.OpenSmartObject(layer);
            Assert.Equal(2,contents.Artboards.Count);
            contents.AddBlankLayer();
            Assert.True(await window.SaveSmartObjectContents(contents));
            Assert.False(contents.IsModified);
            Assert.Equal(2,ProjectFile.Load(path).Artboards.Count);
        } finally {window.Close(); File.Delete(path);}
    }

    [AvaloniaFact]
    public async Task LinkedContentsDoNotOverwriteADuplicateBoard()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        var window = new MainWindow();
        window.Show();
        try
        {
            ProjectFile.Save(EditorSession.NewCanvas(8, 8).Document, path);
            var parent = EditorSession.NewCanvas(20, 20);
            parent.ConvertToArtboards("Original");
            var first = parent.ActiveArtboard!.Id;
            window.AddSession(parent);
            var layer = (await window.PlaceSmartObjectPath(path))!;
            parent.DuplicateArtboard("Duplicate", 30, 0);
            var second = parent.ActiveArtboard!.Id;
            parent.SelectArtboard(first);
            var contents = window.OpenSmartObject(parent.Document.Find(layer.Id)!);
            contents.AddBlankLayer();
            parent.SelectArtboard(second);
            Assert.True(await window.SaveSmartObjectContents(contents));
            Assert.Equal(2, ProjectFile.Load(path).Layers.Count);
            Assert.Equal(second, parent.ActiveArtboard!.Id);
            Assert.Single(parent.ActiveLayer!.SmartObject!.OpenDocument().Layers);
            Assert.Equal(2, parent.Artboards.Single(b => b.Id == first).Contents.Find(layer.Id)!
                .SmartObject!.OpenDocument().Layers.Count);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Fact] public async Task AutoSaveReportsInvalidProjectAndContinues()
    {
        var root = Directory.CreateTempSubdirectory("audit-recovery-");
        try {
            var deep = EditorSession.NewCanvas(4, 4);
            deep.AddBlankLayer();
            var layers = deep.Document.Layers;
            for (var i = 0; i < 66; i++)
            {
                var group = Composa.Model.Layer.Group("Nested");
                layers.Add(group);
                layers = group.Children;
            }
            var second = EditorSession.NewCanvas(6,6);
            second.AddBlankLayer();
            var recovery = new Recovery(root.FullName);
            await recovery.Save([deep, second]);
            Assert.Contains("Autosave failed", recovery.Warning);
            Assert.Contains(root.GetFiles("*.cmps"),file=>ProjectFile.Load(file.FullName).Width==6);
        } finally {root.Delete(true);}
    }

    [Fact] public async Task BatchKeepsAllBoards()
    {
        var root = Directory.CreateTempSubdirectory("audit-batch-");
        try {
            string F(string name)=>Path.Combine(root.FullName,name);
            ProjectFile.Save(TwoBoards().CaptureProject(),F("t.cmps"));
            File.WriteAllText(F("v.json"),"""{"variants":[{"id":"example"}]}""");
            File.WriteAllText(F("s.js"),"const card = app.activeDocument;");
            var status = await CardBatch.RunAsync(new(F("t.cmps"),F("v.json"),F("s.js"),F("out")), _=>{},TestContext.Current.CancellationToken);
            Assert.Equal(0,status);
            var result = Assert.Single(root.GetFiles("card.cmps",SearchOption.AllDirectories));
            var project = ProjectFile.Load(result.FullName);
            Assert.Equal(2, project.Artboards.Count);
            Assert.Equal(project.Artboards[1].Id, project.ActiveArtboardId);
            var preview = Assert.Single(root.GetFiles("card.png", SearchOption.AllDirectories));
            using var image = ImageFiles.Load(preview.FullName);
            Assert.Equal(new SKSizeI(20, 10), new(image.Width, image.Height));
        } finally {root.Delete(true);}
    }

    private static T Find<T>(Window w,string id) where T:Control =>
        w.GetVisualDescendants().OfType<T>().Single(c=>c.Name==id);
    private static void Press(Window w,string id)
    {
        Find<Button>(w,id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    [AvaloniaFact] public async Task ChangingApiDoesNotKeepOldEditModel()
    {
        Assert.False(Settings.Persist);
        var settings = new Settings {ImageGenerationApiUrl="https://example.org/v1",ImageApiDisplayName="Studio",ImageGenerationApiModel="old"};
        var scope = DirectImageGenerator.From(settings).Api.CredentialEndpoint.AbsoluteUri;
        settings.ImageApiCatalogs[scope]=new(){["old"]="Old"};
        settings.ImageOperationRoutes[AiTaskKind.ImageEdit]=ImageGenerationRoute.DirectApi;
        settings.ImageOperationApiModels[AiTaskKind.ImageEdit]="old";
        var owner=new Window();
        owner.Show();
        try {
            var wizard = new AiSetupWizard(settings,new AiTaskService(()=>settings.ComfyServerUrl,Path.Combine(AppContext.BaseDirectory,"ai","engines")),null);
            var dialog=wizard.CreateWindow(owner);
            var result=dialog.Ask(owner);
            Dispatcher.UIThread.RunJobs();
            Press(dialog,"Start_api");
            Find<TextBox>(dialog,"ImageServiceKey").Text="dummy";
            Find<TextBox>(dialog,"ImageServiceUrl").Text="https://example.net/v1";
            Press(dialog,"EditApi_0");
            Find<TextBox>(dialog,"ApiId").Text="new";
            Find<ComboBox>(dialog,"ApiRole").SelectedIndex=1;
            Press(dialog,"AddModel");
            Press(dialog,"Next");
            Press(dialog,"Next");
            Press(dialog,"Finish");
            Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal("new",DirectImageGenerator.For(settings,AiTaskKind.GenerateImage).Model);
            var edit=DirectImageGenerator.For(settings,AiTaskKind.ImageEdit);
            Assert.False(edit.Route==ImageGenerationRoute.DirectApi && edit.Model=="old");
        } finally {owner.Close();}
    }

    [AvaloniaFact] public async Task AiEditStaysOnOriginalBoard()
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var server=new TcpListener(IPAddress.Loopback,0);
        server.Start();
        var previous=Environment.GetEnvironmentVariable("COMPOSA_IMAGE_API_KEY");
        Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY","test-image-key");
        try {
            var doc=EditorSession.NewCanvas(256,256,SKColors.CornflowerBlue);
            doc.ConvertToArtboards("First");
            var first=doc.ActiveArtboard!.Id;
            doc.AddArtboard("Second",SKRectI.Create(300,0,256,256));
            var second=doc.ActiveArtboard!.Id;
            doc.SelectArtboard(first);
            doc.SelectRect(new(104,104,152,152));
            var task=AiTaskKind.RemoveObject;
            var settings=new Settings { ImageGenerationApiUrl=$"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/v1",ImageGenerationApiModel="gpt-image-2" };
            settings.ImageOperationRoutes[task]=ImageGenerationRoute.DirectApi;
            var service=new AiTaskService(()=>"http://127.0.0.1:1",Path.Combine(AppContext.BaseDirectory,"ai","engines"));
            var method=typeof(DirectImageEditTests).GetMethod("ServeMaskedEditAsync",System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            Action switchBoard=()=>Assert.True(doc.SelectArtboard(second));
            var reply=(Task)method.Invoke(null,[server,timeout.Token,true,switchBoard,null,null,null])!;
            var run=service.RunDirectImageAsync(new EditorCommandService(doc),DirectImageGenerator.For(settings,task),
                new AiTaskRequest {Task=task},()=>true,timeout.Token);
            await reply;
            var error = await Assert.ThrowsAsync<AiArtboardChangedException>(() => run);
            Assert.Contains("active artboard changed", error.Message);
            Assert.Equal(AiOperationStatus.Cancelled, service.Operation?.Status);
            Assert.Empty(doc.Artboards.Single(b=>b.Id==second).Contents.Layers);
        } finally {Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY",previous);}
    }

    [AvaloniaFact] public async Task SaveAsCannotReplaceOwnLinkedSource()
    {
        var path=Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".cmps");
        var window = new MainWindow { Width=1100, Height=760 };
        window.Show();
        try {
            ProjectFile.Save(EditorSession.NewCanvas(20,20,SKColors.Blue).Document,path);
            var parent=EditorSession.NewCanvas(100,100);
            window.AddSession(parent);
            parent.ConvertToArtboards("Source");
            Assert.NotNull(await window.PlaceSmartObjectPath(path));
            var original = File.ReadAllBytes(path);
            parent.AddArtboard("Other", SKRectI.Create(150, 0, 20, 20));
            var state = parent.History.CurrentId;
            var error = await window.SaveTo(parent, path);
            Assert.Contains("linked source", error?.Message);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(state, parent.History.CurrentId);
            Assert.Null(parent.FilePath);
        } finally {window.Close(); File.Delete(path);}
    }

    [AvaloniaFact]
    public async Task LargeProjectHashMatchesDiskAcrossRepeatedSaves()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        var window = new MainWindow();
        window.Show();
        try
        {
            ProjectFile.Save(EditorSession.NewCanvas(16, 16).Document, path);
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
            using (var padding = archive.CreateEntry("extra.bin", CompressionLevel.NoCompression).Open())
                padding.Write(new byte[1024 * 1024]);
            Assert.True(new FileInfo(path).Length > 1024 * 1024);
            var document = Assert.IsType<EditorSession>(await window.OpenPath(path));
            document.AddBlankLayer();
            Assert.Null(await window.SaveTo(document, path));
            document.AddBlankLayer();
            Assert.Null(await window.SaveTo(document, path));
            Assert.Equal(3, ProjectFile.Load(path).Layers.Count);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task SaveDetectsChangedBytesDespiteSameLengthAndTime()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        var window = new MainWindow();
        window.Show();
        try
        {
            ProjectFile.Save(EditorSession.NewCanvas(12, 12).Document, path);
            var document = Assert.IsType<EditorSession>(await window.OpenPath(path));
            var originalTime = File.GetLastWriteTimeUtc(path);
            var replacement = File.ReadAllBytes(path);
            replacement[0] ^= 1;
            File.WriteAllBytes(path, replacement);
            File.SetLastWriteTimeUtc(path, originalTime);
            document.AddBlankLayer();
            var error = await window.SaveTo(document, path);
            Assert.Contains("changed", error?.Message);
            Assert.Equal(replacement, File.ReadAllBytes(path));
            Assert.True(document.IsModified);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Fact]
    public void ExportRejectsDocumentExtensions()
    {
        Assert.Throws<IOException>(() => MainWindow.ValidateRasterExportPath("original.cmps", ExportFormat.Png, "png"));
        Assert.Throws<IOException>(() => MainWindow.ValidateRasterExportPath("original.psd", ExportFormat.Png, "png"));
        MainWindow.ValidateRasterExportPath("photo.JPEG", ExportFormat.Jpeg, "jpg");
    }

    [AvaloniaFact]
    public async Task ContentsFollowOriginalBoardAcrossDuplicationAndUndo()
    {
        var window = new MainWindow();
        window.Show();
        var parent = EditorSession.NewCanvas(20, 20);
        parent.ConvertToArtboards("Original");
        var first = parent.ActiveArtboard!.Id;
        var layer = parent.PlaceSmartObject(EditorSession.NewCanvas(8, 8).Document, "Embedded");
        parent.DuplicateArtboard("Duplicate", 30, 0);
        var second = parent.ActiveArtboard!.Id;
        parent.SelectArtboard(first);
        window.AddSession(parent);
        var contents = window.OpenSmartObject(parent.Document.Find(layer.Id)!);
        int Count(Guid board) => parent.Artboards.Single(b => b.Id == board).Contents.ActiveLayer!
            .SmartObject!.OpenDocument().Layers.Count;
        try
        {
            contents.AddBlankLayer();
            parent.SelectArtboard(second);
            Assert.True(await window.SaveSmartObjectContents(contents));
            Assert.Equal(second, parent.ActiveArtboard!.Id);
            Assert.Equal(2, Count(first));
            Assert.Equal(1, Count(second));
            Assert.False(contents.IsModified);
            parent.Undo();
            Assert.Equal(1, Count(first));
            parent.Redo();
            Assert.Equal(2, Count(first));
            parent.SelectArtboard(first);
            parent.DeleteArtboard();
            contents.AddBlankLayer();
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.SaveSmartObjectContents(contents));
            Assert.True(contents.IsModified);
            Assert.Equal(1, Count(second));
        }
        finally
        {
            contents.MarkEmbeddedSaved();
            parent.MarkEmbeddedSaved();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EditingEmbeddedArtboardsKeepsTheWholeProject()
    {
        var window = new MainWindow();
        window.Show();
        try
        {
            var parent = EditorSession.NewCanvas(80, 80);
            var layer = parent.PlaceSmartObject(TwoBoards().CaptureProject(), "Boards");
            window.AddSession(parent);
            var contents = window.OpenSmartObject(layer);
            contents.AddBlankLayer();
            Assert.True(await window.SaveSmartObjectContents(contents));
            var saved = parent.ActiveLayer!.SmartObject!.OpenDocument();
            Assert.Equal(2, saved.Artboards.Count);
            Assert.Equal(2, saved.Artboards[1].Contents.Layers.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SaveSelectionSuggestsFreeNameAndConfirmsReplacement()
    {
        var window = new MainWindow { Width = 800, Height = 650 };
        var previousLanguage = Locale.Language;
        Locale.Language = "en";
        window.Show();
        try
        {
            var session = EditorSession.NewCanvas(16, 16);
            window.AddSession(session);
            session.SelectRect(SKRectI.Create(5, 5));
            session.SaveSelection("Selection 1");
            session.SaveSelection("Selection 2");
            session.DeleteSelectionChannel("Selection 1");
            var saved = session.Document.AlphaChannels["Selection 2"];
            session.SelectRect(SKRectI.Create(12, 12));

            var pending = window.SaveSelectionChannel();
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.IsType<DialogWindow>(Assert.Single(window.OwnedWindows));
            var name = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("Selection 1", name.Text);
            name.Text = "Selection 2";
            dialog.Close(true);
            Dispatcher.UIThread.RunJobs();
            var confirm = Assert.IsType<DialogWindow>(Assert.Single(window.OwnedWindows));
            Assert.Equal("Replace alpha channel?", confirm.Title);
            confirm.Close(false);
            await pending;
            Assert.Same(saved, session.Document.AlphaChannels["Selection 2"]);
        }
        finally { window.Close(); Locale.Language = previousLanguage; }
    }

    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic, "en")]
    [InlineData(EditorTheme.DarkNeutral, "ru")]
    [InlineData(EditorTheme.LightNeutral, "ru")]
    public async Task SaveSelectionAtLimitExplainsHowToReplace(EditorTheme theme, string language)
    {
        var window = new MainWindow { Width = 800, Height = 520 };
        var previousLanguage = Locale.Language;
        var app = Assert.IsType<App>(Avalonia.Application.Current);
        Locale.Language = language;
        app.ApplyTheme(theme);
        window.Show();
        try
        {
            var session = EditorSession.NewCanvas(16, 16);
            window.AddSession(session);
            session.SelectRect(SKRectI.Create(8, 8));
            for (var i = 1; i <= 64; i++) session.SaveSelection(Locale.Message("Selection " + i));
            var pending = window.SaveSelectionChannel();
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.IsType<DialogWindow>(Assert.Single(window.OwnedWindows));
            var ok = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            Assert.False(ok.IsEnabled);
            var warning = language == "ru" ? "В проекте уже 64 альфа-канала" : "The project already has 64 alpha channels";
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.StartsWith(warning, StringComparison.Ordinal) == true);
            Assert.True(Screenshots.Save(dialog, $"audit-save-selection-limit-{theme}-{language}"));
            Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>()).Text = Locale.Message("Selection 1");
            Dispatcher.UIThread.RunJobs();
            Assert.True(ok.IsEnabled);
            dialog.Close(false);
            await pending;
            Assert.Equal(64, session.Document.AlphaChannels.Count);
        }
        finally
        {
            window.Close();
            Locale.Language = previousLanguage;
            app.ApplyTheme(EditorTheme.Classic);
        }
    }

    [AvaloniaFact]
    public async Task PortableInstallFailureLeavesPreviousConnection()
    {
        var settings = new Settings { ComfyServerUrl = "http://previous.test:8188", AiEngineId = "previous" };
        var service = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var wizard = new AiSetupWizard(settings, service, null);
        wizard.PrepareInstallation();
        wizard.AcceptChoices([], installPortable: true);
        Assert.Equal("http://previous.test:8188", settings.ComfyServerUrl);
        Assert.False(await wizard.InstallAsync((_, _) => throw new IOException("Synthetic install failure")));
        Assert.Equal("http://previous.test:8188", settings.ComfyServerUrl);
        Assert.Equal("previous", settings.AiEngineId);
        Assert.Empty(settings.ComfyLocalInstallations);
    }

    [Fact]
    public void ManagedServerRejectsAnOccupiedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ExclusiveAddressUse = true;
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Contains("Free the port", Assert.Throws<IOException>(() => ManagedComfy.CheckPortAvailable(port)).Message);
    }

    [AvaloniaFact] public async Task SaveAndOpenDoNotCreateTwoOwners()
    {
        var path=Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".cmps");
        var window = new MainWindow { Width=1100, Height=760 };
        window.Show();
        try {
            ProjectFile.Save(EditorSession.NewCanvas(60,60,SKColors.Blue).Document,path);
            var parent=EditorSession.NewCanvas(800,800,SKColors.Red);
            window.AddSession(parent);
            var loading=window.OpenPath(path);
            var saving=window.SaveTo(parent,path);
            await loading;
            await saving;
            Assert.Single(window.Sessions, session => session.FilePath == path);
        } finally {window.Close(); File.Delete(path);}
    }
}
