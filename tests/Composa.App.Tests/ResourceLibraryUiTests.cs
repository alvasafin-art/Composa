using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class ResourceLibraryUiTests
{
    [AvaloniaFact]
    public async Task Dragging_an_Auto_Layout_child_saves_a_copy_without_reordering()
    {
        var folder = Path.Combine(Path.GetTempPath(), "composa-layout-library-" + Guid.NewGuid().ToString("N"));
        var library = new ElementLibrary(folder);
        var window = new MainWindow(null, url => new Composa.App.AI.ComfyClient(url), folder) { Width = 1280, Height = 720 };
        var session = EditorSession.NewCanvas(640, 420, SKColors.White);
        try
        {
            window.Show(); window.AddSession(session);
            var first = session.AddImageLayer("First", Block(SKColors.Red), new(260, 180), fit: false);
            var child = session.AddImageLayer("Second", Block(SKColors.Blue), new(360, 180), fit: false);
            session.SelectLayer(first.Id);
            session.SelectLayer(child.Id, extend: true);
            Assert.True(session.CreateAutoLayout(session.ProposeAutoLayout(out _)!));
            var group = session.ActiveLayer!;
            session.SelectLayer(child.Id);
            window.SelectTool(Tool.Move);
            ToggleResources(window);
            await Wait(window, () => window.GetVisualDescendants().OfType<ResourceLibraryPanel>()
                .Any(panel => panel.IsEffectivelyVisible && panel.CanSave && panel.Bounds.Height > 90));
            var panel = Find<ResourceLibraryPanel>(window, "ResourceLibrary");
            var state = session.History.CurrentId;
            var order = group.Children.Select(layer => layer.Id).ToArray();
            var transform = child.Transform;
            var bounds = child.Bounds;
            var start = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(bounds.MidX, bounds.MidY)), window)!.Value;
            var drop = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height - 20), window)!.Value;
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(start + new Vector(30, 8), RawInputModifiers.LeftMouseButton);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            var cue = Find<Border>(window, "LibrarySaveDropCue");
            Assert.True(cue.IsEffectivelyVisible);
            window.MouseUp(drop, MouseButton.Left, RawInputModifiers.None);
            Assert.False(cue.IsVisible);
            await Wait(window, () => Tiles(window).Count() == 1 && panel.CanSave);
            var saved = Assert.Single(library.Load(Assert.Single(library.List().Entries)).Layers);
            Assert.Equal(child.Name, saved.Name);
            Assert.Equal(order, session.Document.Find(group.Id)!.Children.Select(layer => layer.Id));
            Assert.Equal(transform, child.Transform);
            Assert.Equal(state, session.History.CurrentId);
        }
        finally
        {
            session.MarkSaved("layout-library.cmps", session.History.CurrentId);
            window.Close();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }

        static SKBitmap Block(SKColor color)
        {
            var pixels = Pixels.NewColor(72, 90);
            pixels.Erase(color);
            return pixels;
        }
    }

    [AvaloniaFact]
    public async Task Dragging_from_the_canvas_copies_a_group_to_the_visible_library_without_moving_it()
    {
        var folder = Path.Combine(Path.GetTempPath(), "composa-canvas-library-" + Guid.NewGuid().ToString("N"));
        var library = new ElementLibrary(folder);
        var window = new MainWindow(null, url => new Composa.App.AI.ComfyClient(url), folder) { Width = 1280, Height = 720 };
        var document = EditorSession.NewCanvas(640, 420, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(document);
            var pixels = Pixels.NewColor(100, 80);
            pixels.Erase(SKColors.Red);
            var child = document.AddImageLayer("Artwork", pixels, new(320, 180), fit: false);
            document.GroupSelectedLayers();
            var group = document.ActiveLayer!;
            document.SelectLayer(group.Id);
            document.SelectLayer(child.Id, extend: true);
            window.SelectTool(Tool.Move);
            ToggleResources(window);
            await Wait(window, () => window.GetVisualDescendants().OfType<ResourceLibraryPanel>()
                .Any(panel => panel.IsEffectivelyVisible && panel.Bounds.Height > 90));
            var panel = Find<ResourceLibraryPanel>(window, "ResourceLibrary");
            var transform = child.Transform;
            var state = document.History.CurrentId;
            var selection = document.Document.SelectedLayerIds.ToHashSet();
            var active = document.Document.ActiveLayerId;
            var start = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(320, 180)), window)!.Value;
            var moved = start + new Vector(35, 15);
            var drop = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height - 20), window)!.Value;

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Assert.NotEqual(transform, document.Document.Find(child.Id)!.Transform);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            var cue = Find<Border>(window, "LibrarySaveDropCue");
            Assert.True(cue.IsEffectivelyVisible);
            window.MouseUp(drop, MouseButton.Left, RawInputModifiers.None);
            Assert.False(cue.IsVisible);
            Assert.Equal(state, document.History.CurrentId);
            Assert.Equal(transform, document.Document.Find(child.Id)!.Transform);
            Assert.True(selection.SetEquals(document.Document.SelectedLayerIds));
            Assert.Equal(active, document.Document.ActiveLayerId);
            await Wait(window, () => Tiles(window).Count() == 1 && panel.CanSave);
            var entry = Assert.Single(library.List().Entries);
            var saved = Assert.Single(library.Load(entry).Layers);
            Assert.True(saved.IsGroup);
            Assert.Equal("Artwork", Assert.Single(saved.Children).Name);

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            window.MouseUp(drop, MouseButton.Left, RawInputModifiers.None);
            await Wait(window, () => Tiles(window).Count() == 2 && panel.CanSave);
            Assert.Contains(library.List().Entries, item => item.Id == entry.Id);
            Assert.Equal(state, document.History.CurrentId);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Cancelled_canvas_drags_do_not_save_and_the_hidden_library_does_not_intercept_move()
    {
        var folder = Path.Combine(Path.GetTempPath(), "composa-canvas-library-" + Guid.NewGuid().ToString("N"));
        var library = new ElementLibrary(folder);
        var window = new MainWindow(null, url => new Composa.App.AI.ComfyClient(url), folder) { Width = 1280, Height = 720 };
        var document = EditorSession.NewCanvas(640, 420, SKColors.White);
        try
        {
            window.Show();
            window.AddSession(document);
            var pixels = Pixels.NewColor(100, 80);
            pixels.Erase(SKColors.Red);
            var layer = document.AddImageLayer("Artwork", pixels, new(320, 180), fit: false);
            window.SelectTool(Tool.Move);
            ToggleResources(window);
            await Wait(window, () => window.GetVisualDescendants().OfType<ResourceLibraryPanel>()
                .Any(panel => panel.IsEffectivelyVisible && panel.Bounds.Height > 90));
            var panel = Find<ResourceLibraryPanel>(window, "ResourceLibrary");
            var cue = Find<Border>(window, "LibrarySaveDropCue");
            Point CanvasCenter() => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(320, 180)), window)!.Value;
            var drop = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height - 20), window)!.Value;
            var state = document.History.CurrentId;
            var transform = layer.Transform;
            IPointer? pointer = null;
            window.Canvas.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, RoutingStrategies.Tunnel);

            void EnterLibrary(Point start)
            {
                window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(start + new Vector(25, 10), RawInputModifiers.LeftMouseButton);
                window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
                Assert.True(cue.IsEffectivelyVisible);
            }

            void CheckCancelled()
            {
                window.MouseUp(drop, MouseButton.Left, RawInputModifiers.None);
                Assert.False(cue.IsVisible);
                Assert.Equal(state, document.History.CurrentId);
                Assert.Equal(transform, document.Document.Find(layer.Id)!.Transform);
                Assert.Empty(library.List().Entries);
            }

            EnterLibrary(CanvasCenter());
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            CheckCancelled();
            EnterLibrary(CanvasCenter());
            Assert.NotNull(pointer);
            pointer.Capture(null);
            CheckCancelled();

            EnterLibrary(CanvasCenter());
            var offCanvas = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(-40, 180)), window)!.Value;
            window.MouseUp(offCanvas, MouseButton.Left, RawInputModifiers.None);
            Assert.False(cue.IsVisible);
            Assert.Equal("Move", document.History.UndoName);
            Assert.NotEqual(transform, document.Document.Find(layer.Id)!.Transform);
            Assert.Empty(library.List().Entries);
            document.Undo();

            var dock = Assert.Single(window.GetVisualDescendants().OfType<SideDock>());
            var layers = dock.Section("Layers");
            dock.JoinTabs("Resources", Assert.IsType<DockGroup>(layers.Frame), null);
            dock.Activate(dock.Section("Resources"));
            await Wait(window, () => panel.IsEffectivelyVisible && panel.Bounds.Height > 90);
            drop = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height - 20), window)!.Value;
            dock.Activate(layers);
            await Wait(window, () => !panel.IsAttachedToVisualTree() || !panel.IsEffectivelyVisible);
            window.MouseDown(CanvasCenter(), MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            window.MouseUp(drop, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal("Move", document.History.UndoName);
            Assert.NotEqual(transform, document.Document.Find(layer.Id)!.Transform);
            Assert.Empty(library.List().Entries);

            document.Undo();
            dock.Activate(dock.Section("Resources"));
            await Wait(window, () => panel.IsAttachedToVisualTree() && panel.IsEffectivelyVisible && panel.Bounds.Height > 90);
            EnterLibrary(CanvasCenter());
            var second = EditorSession.NewCanvas(640, 420, SKColors.Black);
            window.AddSession(second);
            CheckCancelled();
            Assert.Same(second, window.Session);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Save_search_keyboard_insert_drop_and_reopen_two_cards_after_moving_the_library()
    {
        var folder = Path.Combine(Path.GetTempPath(), "composa-library-ui-" + Guid.NewGuid().ToString("N"));
        var libraryFolder = Path.Combine(folder, "Library");
        Directory.CreateDirectory(folder);
        var app = Assert.IsType<App>(Application.Current);
        var previousLanguage = Locale.Language;
        Locale.Language = "ru";
        app.ApplyTheme(EditorTheme.DarkNeutral);
        MainWindow NewWindow() => new(null, url => new Composa.App.AI.ComfyClient(url), libraryFolder) { Width = 1280, Height = 720 };
        var window = NewWindow();
        MainWindow? reopenedWindow = null;
        var source = EditorSession.NewCanvas(640, 420, new SKColor(236, 222, 199));
        try
        {
            window.Show();
            window.AddSession(source);
            var photoPath = Environment.GetEnvironmentVariable("COMPOSA_LAYOUT_PREVIEW_PHOTO");
            var pixels = Pixels.NewColor(170, 102);
            using (var draw = new SKCanvas(pixels))
            {
                if (File.Exists(photoPath))
                {
                    using var photoFile = ImageFiles.Load(photoPath!);
                    draw.DrawBitmap(photoFile, new SKRect(0, 0, 170, 102));
                }
                else draw.Clear(new SKColor(144, 105, 78));
            }
            var photo = source.AddImageLayer("Фото", pixels, new(320, 150), fit: false);
            var heading = source.AddText(new(235, 215), new TextStyle { Text = "Высокогорный кофе", FontFamily = "Arial", Size = 17, Color = 0xff45291d });
            var price = source.AddText(new(235, 248), new TextStyle { Text = "690 ₽", FontFamily = "Arial", Size = 21, Color = 0xff805131 });
            source.SelectLayer(photo.Id);
            source.SelectLayer(heading.Id, extend: true);
            source.SelectLayer(price.Id, extend: true);
            Assert.True(source.CreateAutoLayout(source.ProposeAutoLayout(out _)!));
            var card = source.ActiveLayer!;
            source.SetAutoLayout(card, card.AutoLayout! with { Gap = 12 });
            source.SetAutoLayoutItem(photo, new(LayoutSizeMode.Fixed, LayoutSizeMode.Fixed, 170, 102, LayoutImageFit.Crop));
            source.CreateLayerStyle(heading, LayerStyleKind.Text, "Заголовок");
            source.SelectLayer(card.Id);
            window.SelectTool(Tool.Move);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Directory.Exists(libraryFolder));
            Click(Find<Button>(window, "SaveLayoutToLibrary"));
            await Wait(window, () => window.OwnedWindows.Any());
            var dialog = Assert.Single(window.OwnedWindows);
            Find<TextBox>(dialog, "LibraryResourceName").Text = "Кофе · карточка";
            Assert.True(Screenshots.Save(dialog, "library-save-card"));
            Click(Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault));
            ToggleResources(window);
            await Wait(window, () => Tiles(window).Any(tile => tile.GetVisualDescendants().OfType<Image>().Any(image => image.Source is Bitmap)));
            Assert.True(Screenshots.Save(window, "library-resources-1280"));
            window.Width = 1920;
            window.Height = 1080;
            await Wait(window, () => window.ClientSize.Width >= 1900);
            Assert.True(Screenshots.Save(window, "library-resources-1920"));
            window.Width = 1280;
            window.Height = 720;
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var separate = window.CaptureWorkspace();
            var layers = dock.Section("Layers");
            dock.JoinTabs("Resources", Assert.IsType<DockGroup>(layers.Frame), null);
            dock.JoinTabs("Properties", Assert.IsType<DockGroup>(layers.Frame), null);
            dock.Activate(dock.Section("Resources"));
            await Wait(window, () => Tiles(window).Any(HasPreview));
            Assert.True(Screenshots.Save(window, "native-dock-resources-tabs-1280"));
            window.ApplyWorkspace(separate);

            var projectA = Path.Combine(folder, "A.cmps");
            Assert.Null(await window.SaveTo(source, projectA));
            await CloseProject(window);

            var target = EditorSession.NewCanvas(720, 420, new SKColor(236, 222, 199));
            window.AddSession(target);
            var search = Find<TextBox>(window, "SearchLibrary");
            search.Text = "кисти";
            await Wait(window, () => !Tiles(window).Any(tile => tile.IsEffectivelyVisible));
            search.Text = "кофе";
            await Wait(window, () => Tiles(window).Any());
            search.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            await Wait(window, () => Tiles(window).Any(tile => tile.IsFocused));
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Wait(window, () => target.Document.Layers.Count == 2);
            var first = target.ActiveLayer!;
            Assert.True(Screenshots.Save(window, "library-first-insert"));
            var beforeDrop = target.Revision;
            var entry = Assert.IsType<LibraryEntry>(Assert.Single(Tiles(window)).Tag);
            using var data = ResourceLibraryPanel.DragData(entry.Id);
            var point = window.Canvas.ToScreen(new SKPoint(563, 210));
            var drop = new DragEventArgs(DragDrop.DropEvent, data, window.Canvas, point, KeyModifiers.None) { DragEffects = DragDropEffects.Copy };
            window.Canvas.RaiseEvent(drop);
            Assert.True(drop.Handled);
            await Wait(window, () => target.Revision > beforeDrop);
            var second = target.ActiveLayer!;
            Assert.Equal(563, EditorSession.LayoutBounds(second).MidX, 0);
            Assert.Equal(12, second.AutoLayout!.Gap);
            Assert.Single(target.Document.Styles);
            var head = second.Children.Single(layer => layer.Text?.Text == "Высокогорный кофе");
            var imageLayer = first.Children.Single(layer => layer.LayoutFrame != null);
            var newImage = Pixels.NewColor(88, 120);
            newImage.Erase(new SKColor(124, 141, 112));
            var replacementPath = Environment.GetEnvironmentVariable("COMPOSA_LIBRARY_REPLACEMENT_PHOTO");
            if (File.Exists(replacementPath))
            {
                using var file = ImageFiles.Load(replacementPath!);
                using var draw = new SKCanvas(newImage);
                draw.DrawBitmap(file, new SKRect(0, 0, 88, 120));
            }
            Assert.True(target.ReplaceLayoutImage(imageLayer, newImage));
            var editor = target.EditText(head)!;
            editor.Insert("\nИз Гватемалы");
            Assert.True(target.FinishText());
            var projectB = Path.Combine(folder, "B.cmps");
            Assert.Null(await window.SaveTo(target, projectB));
            Assert.True(Screenshots.Save(window, "library-two-edited-cards"));
            var output = Environment.GetEnvironmentVariable("COMPOSA_LIBRARY_PROOF");
            if (output != null) File.Copy(projectB, output, overwrite: true);
            window.Close();
            Directory.Move(libraryFolder, Path.Combine(folder, "Offline Library"));
            reopenedWindow = NewWindow();
            reopenedWindow.Show();
            var reopened = Assert.IsType<EditorSession>(await reopenedWindow.OpenPath(projectB));
            Assert.Equal(2, reopened.Document.Layers.Count(layer => layer.IsGroup));
            Assert.Equal("Высокогорный кофе\nИз Гватемалы", reopened.Document.Find(head.Id)?.Text?.Text);
            Assert.Equal(88, reopened.Document.Find(imageLayer.Id)?.Pixels?.Width);
            Assert.True(Screenshots.Save(reopenedWindow, "library-reopened-offline"));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            foreach (var session in window.Sessions) session.MarkSaved("test.cmps");
            if (window.IsVisible) window.Close();
            reopenedWindow?.Close();
            Locale.Language = previousLanguage;
            app.ApplyTheme(EditorTheme.Classic);
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task A_shelf_of_200_resources_loads_previews_only_around_the_viewport()
    {
        var folder = Path.Combine(Path.GetTempPath(), "composa-library-scroll-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new ElementLibrary(folder);
            var source = EditorSession.NewCanvas(280, 210);
            var pixels = Pixels.NewColor(210, 128);
            var photoPath = Environment.GetEnvironmentVariable("COMPOSA_LAYOUT_PREVIEW_PHOTO");
            using (var draw = new SKCanvas(pixels))
            {
                if (File.Exists(photoPath))
                {
                    using var image = ImageFiles.Load(photoPath!);
                    draw.DrawBitmap(image, new SKRect(0, 0, 210, 128));
                }
                else draw.Clear(new SKColor(144, 105, 78));
            }
            var photo = source.AddImageLayer("Photo", pixels, new(110, 70), fit: false);
            var title = source.AddText(new(12, 152), new TextStyle { Text = "Coffee card", Size = 20 });
            source.SelectLayer(photo.Id);
            source.SelectLayer(title.Id, extend: true);
            Assert.True(source.CreateAutoLayout(source.ProposeAutoLayout(out _)!));
            var capture = source.CaptureLibraryElement(out _);
            var thumb = ElementLibrary.RenderThumbnail(capture);
            await Task.Run(() =>
            {
                for (int i = 1; i <= 200; i++) library.Save($"Card {i:000}", capture, thumb, false);
            });
            var project = Path.Combine(folder, "catalog.cmps");
            ProjectFile.Save(EditorSession.NewCanvas(720, 420, SKColors.White).Document, project);
            var output = Environment.GetEnvironmentVariable("COMPOSA_LIBRARY_PERFORMANCE");
            var passes = output == null ? 1 : 5;
            var results = new List<object>();
            using var process = Process.GetCurrentProcess();
            double PrivateMiB() { process.Refresh(); return process.PrivateMemorySize64 / 1048576.0; }
            static void Frame()
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            static double Elapsed(long stamp) => Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
            for (int pass = 1; pass <= passes; pass++)
            {
                var start = Stopwatch.GetTimestamp();
                var window = new MainWindow(null, url => new Composa.App.AI.ComfyClient(url), folder) { Width = 1280, Height = 720 };
                try
                {
                    window.Show();
                    var target = Assert.IsType<EditorSession>(await window.OpenPath(project));
                    Frame();
                    var windowMs = Elapsed(start);
                    var closedPrivate = PrivateMiB();
                    Assert.Empty(Tiles(window));
                    Assert.DoesNotContain(window.GetVisualDescendants(), view => view is ResourceLibraryPanel);
                    start = Stopwatch.GetTimestamp();
                    ToggleResources(window);
                    await Wait(window, () => Tiles(window).Any(HasPreview));
                    Frame();
                    var firstShelfMs = Elapsed(start);
                    var openedPrivate = PrivateMiB();
                    CheckRealizedPreviews();
                    void CheckRealizedPreviews()
                    {
                        var tiles = Tiles(window).Where(HasPreview).ToArray();
                        var tile = tiles.First();
                        var viewport = tile.FindAncestorOfType<ScrollViewer>()!;
                        var rowHeight = tile.Bounds.Height + tile.Margin.Top + tile.Margin.Bottom;
                        Assert.InRange(tiles.Length, 1, (int)Math.Ceiling(viewport.Viewport.Height / rowHeight) + 2);
                    }
                    var endToEnd = new List<double>();
                    var frameUpdates = new List<double>();
                    var scrollPrivate = new List<double> { openedPrivate };
                    var moves = output == null ? 2 : 20;
                    for (int i = 0; i < moves; i++)
                    {
                        Assert.True(Tiles(window).First(tile => tile.IsEffectivelyVisible).Focus());
                        var toEnd = i % 2 == 0;
                        var expected = toEnd ? "Card 200" : "Card 001";
                        start = Stopwatch.GetTimestamp();
                        window.KeyPressQwerty(toEnd ? PhysicalKey.End : PhysicalKey.Home, RawInputModifiers.None);
                        await Wait(window, () => Tiles(window).Any(tile => tile.Tag is LibraryEntry entry && entry.Name == expected && HasPreview(tile)));
                        frameUpdates.Add(Screenshots.RenderAndReadback(window));
                        endToEnd.Add(Elapsed(start));
                        scrollPrivate.Add(PrivateMiB());
                        CheckRealizedPreviews();
                    }
                    var tile = Tiles(window).First(HasPreview);
                    tile.Focus();
                    start = Stopwatch.GetTimestamp();
                    window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                    await Wait(window, () => target.Document.Layers.Count == 2);
                    Frame();
                    var insertMs = Elapsed(start);
                    var insertPrivate = PrivateMiB();
                    ToggleResources(window);
                    await Wait(window, () => !Tiles(window).Any());
                    target.MarkSaved(project);
                    await CloseProject(window);
                    Frame();
                    var afterClosePrivate = PrivateMiB();
                    results.Add(new { pass, windowMs, firstShelfMs, endToEnd, frameUpdates, insertMs, closedPrivate, openedPrivate,
                        afterClosePrivate, sampledPeakMiB = Math.Max(insertPrivate, scrollPrivate.Max()) });
                }
                finally
                {
                    foreach (var item in window.Sessions) item.MarkSaved(project);
                    window.Close();
                }
            }
            if (output != null) File.WriteAllText(output, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    private static bool HasPreview(Button tile) => tile.GetVisualDescendants().OfType<Image>().Any(image => image.Source is Bitmap);

    private static IEnumerable<Button> Tiles(Window window) => window.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "LibraryResource");

    private static void ToggleResources(Window window) =>
        Click(Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), item => Equals(item.Header, Locale.T("Resources"))));

    private static T Find<T>(Window window, string name) where T : Control =>
        Assert.Single(window.GetVisualDescendants().OfType<T>(), control => control.Name == name);

    private static void Click(Control target) =>
        target.RaiseEvent(new RoutedEventArgs(target is MenuItem ? MenuItem.ClickEvent : Button.ClickEvent));

    private static async Task CloseProject(MainWindow window)
    {
        var tab = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border => border.ContextMenu?.Items
            .OfType<MenuItem>().Any(item => Equals(item.Header, Locale.T("Close Others"))) == true);
        Click(Assert.Single(tab.ContextMenu!.Items.OfType<MenuItem>(), item => Equals(item.Header, Locale.T("Close"))));
        await Wait(window, () => window.Sessions.Count == 0);
    }

    private static async Task Wait(Window window, Func<bool> ready)
    {
        for (int i = 0; i < 200; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            if (ready()) return;
            await Task.Delay(20);
        }
        Assert.True(ready(), "Resource library action did not finish.");
    }
}
