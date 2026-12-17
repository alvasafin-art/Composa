using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using SkiaSharp;

namespace Composa.App.Tests;

public class MenuSurfaceTests
{
    internal static void CheckSurface(Border frame, bool commands = true)
    {
        Assert.Equal(new CornerRadius(12), frame.CornerRadius);
        Assert.Equal(default(Thickness), frame.BorderThickness);
        Assert.Same(Palette.Panel, frame.Background);
        if (commands) Assert.Equal(new Thickness(6), frame.Padding);
    }

    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic, "ru")]
    [InlineData(EditorTheme.LightNeutral, "en")]
    public void Main_submenu_tab_and_combo_share_the_command_surface(EditorTheme theme, string language)
    {
        var app = Assert.IsType<App>(Application.Current);
        var before = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var w = new MainWindow { Width = 1280, Height = 850 };
        var session = EditorSession.NewCanvas(500, 300, SKColors.White);
        void Pump() { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); }
        void Capture(string name)
        {
            Pump();
            Assert.True(Screenshots.Save(w, $"menu-{name}-{theme}"));
        }
        Border Frame(TemplatedControl host) => w.GetVisualDescendants().OfType<Border>().Single(b =>
            b.IsEffectivelyVisible && b.TemplatedParent == host && b.Parent is Popup);
        try
        {
            app.ApplyTheme(theme);
            w.Show();
            w.AddSession(session);
            Pump();
            var menu = w.GetVisualDescendants().OfType<Menu>().Single();
            var edit = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, Locale.T("_Edit")));
            edit.IsSubMenuOpen = true;
            Pump();
            var paste = edit.Items.OfType<MenuItem>().Single(i => Equals(i.Header, Locale.T("Paste Special")));
            paste.IsSubMenuOpen = true;
            Capture("main");
            CheckSurface(Frame(edit));
            CheckSurface(Frame(paste));
            Assert.Equal(32, paste.Bounds.Height);
            Assert.Equal(Palette.FieldRadius, paste.CornerRadius);
            Assert.True(Frame(paste).TranslatePoint(default, w)!.Value.X >= Frame(edit).TranslatePoint(default, w)!.Value.X + Frame(edit).Bounds.Width);
            paste.IsSubMenuOpen = edit.IsSubMenuOpen = false;
            menu.Close();
            Pump();

            var tab = w.GetVisualDescendants().OfType<Border>().Single(c => c.Tag == session && c.ContextMenu != null);
            w.MouseMove(tab.TranslatePoint(new Point(62, 20), w)!.Value);
            tab.ContextMenu!.Open(tab);
            Capture("tab");
            Assert.Contains(tab.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, Locale.T("Copy Image")));
            CheckSurface(tab.ContextMenu.GetVisualDescendants().OfType<Border>().Single(b => b.TemplatedParent == tab.ContextMenu));
            tab.ContextMenu.Close();
            Pump();

            w.SelectTool(Tool.Crop);
            Pump();
            var combo = w.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "CropRatio");
            combo.IsDropDownOpen = true;
            Capture("combo");
            CheckSurface(Frame(combo));
            var selected = w.GetVisualDescendants().OfType<ComboBoxItem>().Single(c => c.IsEffectivelyVisible && c.IsSelected);
            Assert.Equal(Locale.T("Free"), selected.Content);
            Assert.Equal(32, selected.Bounds.Height);
            Assert.Equal(Palette.FieldRadius, selected.CornerRadius);
            combo.IsDropDownOpen = false;
            Pump();

            var flyout = new Flyout { Content = new TextBlock { Text = "Composa" } };
            flyout.ShowAt(combo);
            Pump();
            CheckSurface(w.GetVisualDescendants().OfType<Border>().Single(b =>
                b.Name == "LayoutRoot" && b.TemplatedParent is FlyoutPresenter), commands: false);
            flyout.Hide();
        }
        finally
        {
            w.Close();
            Locale.Language = before.Language;
            app.ApplyTheme(before.CurrentTheme);
        }
    }
}
