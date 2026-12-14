using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.AI;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using SkiaSharp;

namespace Composa.App.Tests;

public class DeepFixAppTests
{
    private sealed class Server(string stats, string objects) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/system_stats" ? stats : objects)
            });
    }

    private const string Stats = """{"system":{"comfyui_version":"0.9"},"devices":[]}""";

    [Theory]
    [InlineData("{}", "[]")]
    [InlineData("{}", "{}")]
    [InlineData("""{"system":{}}""", "{}")]
    [InlineData("""{"system":{"os":false}}""", "{}")]
    [InlineData("""{"system":{"os":"linux"},"devices":[null]}""", "{}")]
    [InlineData(Stats, "[]")]
    [InlineData(Stats, """{"error":"no access"}""")]
    [InlineData("""{"system":{"os":"linux"}}""", """{"metadata":{"name":"generic proxy"}}""")]
    public async Task ForeignJsonDoesNotConnect(string stats, string objects)
    {
        using var http = new HttpClient(new Server(stats, objects));
        var service = new AiTaskService(() => "http://localhost:8188", Path.Combine(AppContext.BaseDirectory, "ai", "engines"),
            url => new ComfyClient(url, http));
        await Assert.ThrowsAsync<JsonException>(() => service.TestConnectionAsync(TestContext.Current.CancellationToken));
        Assert.Equal(ComfyConnectionState.Error, service.ConnectionState);
        Assert.Null(service.ConnectedServerUrl);
        Assert.Null(service.ServerCapabilities);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void LayersPanelFollowsRenameAndHistory()
    {
        var window = new MainWindow();
        window.Show();
        var session = EditorSession.NewCanvas(50, 50, SKColors.Red);
        window.AddSession(session);
        try
        {
            var original = session.ActiveLayer!.Name;
            var panel = Assert.Single(window.GetVisualDescendants().OfType<LayersPanel>());
            void Check(string name)
            {
                Pump();
                Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), t =>
                    t.Text == name && Equals(ToolTip.GetTip(t), name));
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t =>
                    !panel.IsVisualAncestorOf(t) && t.Text == name && Equals(ToolTip.GetTip(t), name));
            }
            Check(original);
            session.Rename(session.ActiveLayer!, "Новый слой 12");
            Check("Новый слой 12");
            session.Undo();
            Check(original);
            session.Redo();
            Check("Новый слой 12");
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaFact]
    public async Task CompactEditorFitsAndSettingsReflowInBothDirections()
    {
        var app = (App)Application.Current!;
        var previous = Locale.Language;
        var oldTheme = app.CurrentTheme;
        var window = new MainWindow { Width = 622, Height = 306 };
        window.Show();
        var session = EditorSession.NewCanvas(50, 50, SKColors.Blue);
        window.AddSession(session);
        try
        {
            window.SetRenderScaling(2);
            Pump();
            Assert.True(window.ClientSize.Width <= 622 && window.ClientSize.Height <= 306);
            var canvas = Assert.Single(window.GetVisualDescendants().OfType<CanvasView>());
            Assert.True(canvas.Bounds.Width > 0 && canvas.Bounds.Height > 0);
            foreach (var theme in Enum.GetValues<EditorTheme>())
            foreach (var language in new[] { "ru", "en" })
            {
                Locale.Apply(language, window, null);
                window.Settings.Theme = theme;
                app.ApplyTheme(theme);
                window.RefreshLanguage();
                Pump();
                var menu = Assert.Single(window.GetVisualDescendants().OfType<Menu>());
                Assert.NotEmpty(menu.Items);
                Assert.All(menu.Items.OfType<MenuItem>(), item =>
                {
                    var pos = item.TranslatePoint(default, menu)!.Value;
                    Assert.InRange(pos.X + item.Bounds.Width, 1, window.ClientSize.Width + .5);
                    Assert.InRange(pos.Y + item.Bounds.Height, 1, menu.Bounds.Height + .5);
                });
                Assert.True(canvas.Bounds.Height > 0);
                var pending = AiDialogs.SettingsDialog(window, window.Settings, window.AiTasks, page: 3);
                Pump();
                var dialog = Assert.Single(window.OwnedWindows);
                dialog.MinWidth = 622;
                dialog.MinHeight = 306;
                dialog.SetRenderScaling(2);
                dialog.Width = 622;
                dialog.Height = 306;
                Pump();
                ComboBox Picker(string id) => Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), c => c.Name == id);
                foreach (var id in new[] { "EditorLanguagePicker", "EditorThemePicker", "EditorIconStylePicker", "EditorLayoutPicker", "EditorAiPanelPicker" })
                    Assert.True(Picker(id).Bounds.Width >= 189, $"{theme} {language} {id} width {Picker(id).Bounds.Width}");
                var first = Picker("EditorLanguagePicker");
                var second = Picker("EditorThemePicker");
                double Top(ComboBox c) => c.TranslatePoint(default, dialog)!.Value.Y;
                Assert.True(Top(second) >= Top(first) + first.Bounds.Height);
                if (theme == EditorTheme.Classic && language == "ru" &&
                    Environment.GetEnvironmentVariable("COMPOSA_DEEP_AUDIT") is { } folder)
                {
                    Picker("EditorAiPanelPicker").BringIntoView();
                    Pump();
                    Assert.True(Screenshots.Save(dialog, Path.Combine(folder, "settings-layout-ru")));
                }
                dialog.Width = 1250;
                dialog.Height = 740;
                Pump();
                Assert.Equal(Top(first), Top(second), 1);
                dialog.Close();
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            Locale.Language = previous;
            app.ApplyTheme(oldTheme);
            session.MarkEmbeddedSaved();
            window.Close();
        }
    }
}
