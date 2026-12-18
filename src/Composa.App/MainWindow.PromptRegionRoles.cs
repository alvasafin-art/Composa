using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;

namespace Composa.App;

public sealed partial class MainWindow
{
    private StackPanel RegionRoleControls(PromptRegion region, RegionRoles roles, EditorSession owner,
        Action<Func<PromptRegion, PromptRegion>> change, bool liveLettering = false)
    {
        bool ideogram = roles == RegionRoles.Ideogram;
        var role = Ui.Label(Locale.T("Region role"), Palette.Secondary, 11);
        role.VerticalAlignment = VerticalAlignment.Center;
        var choices = ideogram ? new[] { "Object", "Text" } : new[] { "Edit in place", "Place from source" };
        var combo = Ui.Combo(new[] { 0, 1 }, (ideogram ? region.IsText : region.Transfer) ? 1 : 0,
            index => Locale.T(choices[index]), index => change(current => ideogram
                ? current with { IsText = index == 1 } : current with { Transfer = index == 1 }), ideogram ? 114 : 176);
        combo.Name = "RegionRole" + region.Number;
        combo.MinHeight = 24;
        combo.IsEnabled = region.Enabled;
        AutomationProperties.SetName(combo, role.Text);
        var fields = Ui.Column(5, Ui.Row(6, role, combo));

        if (ideogram && region.IsText)
        {
            var lettering = new TextBox
            {
                Name = "RegionLettering" + region.Number, Text = region.Lettering, AcceptsReturn = true,
                PlaceholderText = Locale.T("Exact lettering"), TextWrapping = TextWrapping.Wrap, MaxLength = 8192,
                MinHeight = 32, MaxHeight = 90, IsEnabled = region.Enabled, Background = Palette.FieldEditing
            };
            AutomationProperties.SetName(lettering, Locale.T("Exact lettering"));
            void Save() => change(current => current with { Lettering = lettering.Text ?? "" });
            if (liveLettering) lettering.TextChanged += (_, _) => Save();
            else lettering.LostFocus += (_, _) => Save();
            fields.Children.Add(lettering);
        }
        else if (!ideogram && region.Transfer)
        {
            string? ReferenceName(Guid key)
            {
                var reference = aiReferences.Take(6).FirstOrDefault(item => item.Key == key);
                return reference?.Name;
            }
            var label = region.Source switch
            {
                { Reference: null } => Locale.T("Current image"),
                { Reference: { } key } => ReferenceName(key) ?? Locale.T("Source unavailable"),
                _ => Locale.T("Draw source box")
            };
            var edit = Ui.TextButton(label, async () =>
            {
                if (await SelectRegionSource(owner, region) is { } source && ReferenceEquals(session, owner)
                    && ActiveRegionRoles() == RegionRoles.Flux)
                    change(current => current with { Source = source });
            });
            edit.Name = "RegionSource" + region.Number;
            edit.IsEnabled = region.Enabled;
            var selectedSource = Ui.Label(label, size: 12);
            selectedSource.TextTrimming = TextTrimming.CharacterEllipsis;
            edit.Content = selectedSource;
            ToolTip.SetTip(edit, label);
            AutomationProperties.SetName(edit, Locale.T("Draw source box"));
            var sourceRow = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6 };
            var sourceLabel = Ui.Label(Locale.T("Source image"), Palette.Secondary, 11);
            sourceLabel.VerticalAlignment = VerticalAlignment.Center;
            sourceRow.Children.Add(sourceLabel);
            AddAt(sourceRow, edit, 1);
            fields.Children.Add(sourceRow);
            var destination = Ui.Label(Locale.T("This canvas box is the destination."), Palette.Secondary, 11);
            destination.TextWrapping = TextWrapping.Wrap;
            fields.Children.Add(destination);
        }
        return fields;
    }

    private async Task<PromptRegionSource?> SelectRegionSource(EditorSession owner, PromptRegion region)
    {
        var references = aiReferences.Take(6).ToArray();
        Guid?[] keys = [null, .. references.Select(item => (Guid?)item.Key)];
        var body = Ui.Column(10);
        var dialog = new DialogWindow("Draw source box", body, "Apply");
        using var flattened = DocumentRenderer.Flatten(owner.Document);
        using var canvasPreview = Ui.ToAvaloniaBitmap(flattened, 640);
        var referencePreviews = references.Select(item => Ui.ToAvaloniaBitmap(item.Pixels, 640)).ToArray();
        try
        {
            var draw = new Grid { Name = "RegionSourcePreview", ClipToBounds = true, Cursor = new Cursor(StandardCursorType.Cross) };
            var image = new Image { Stretch = Stretch.Fill };
            var overlay = new Canvas { IsHitTestVisible = false };
            var outline = new Border { BorderBrush = Brushes.DeepSkyBlue, BorderThickness = new(2),
                Background = new SolidColorBrush(Color.FromArgb(42, 0, 160, 255)), IsVisible = false };
            overlay.Children.Add(outline);
            draw.Children.Add(image);
            draw.Children.Add(overlay);
            PromptRegionSource? picked = region.Source;
            Guid? currentKey = null;
            Point? start = null;
            void RenderBox(PromptRegionSource? box)
            {
                outline.IsVisible = box is { Valid: true };
                dialog.CanAccept = outline.IsVisible;
                if (!outline.IsVisible || box == null) return;
                Avalonia.Controls.Canvas.SetLeft(outline, box.Left * draw.Width / 1000);
                Avalonia.Controls.Canvas.SetTop(outline, box.Top * draw.Height / 1000);
                outline.Width = (box.Right - box.Left) * draw.Width / 1000;
                outline.Height = (box.Bottom - box.Top) * draw.Height / 1000;
            }

            void ShowSource(Guid? key)
            {
                currentKey = key;
                var index = Array.IndexOf(keys, key);
                Bitmap bitmap = index > 0 ? referencePreviews[index - 1] : canvasPreview;
                image.Source = bitmap;
                double scale = Math.Min(600 / bitmap.Size.Width, 400 / bitmap.Size.Height);
                draw.Width = bitmap.Size.Width * scale;
                draw.Height = bitmap.Size.Height * scale;
                picked = region.Source is { } source && source.Reference == key ? source : null;
                RenderBox(picked);
            }

            Point InImage(PointerEventArgs e)
            {
                var point = e.GetPosition(draw);
                return new(Math.Clamp(Math.Round(point.X / draw.Width * 1000), 0, 1000),
                    Math.Clamp(Math.Round(point.Y / draw.Height * 1000), 0, 1000));
            }
            PromptRegionSource Box(Point a, Point b) => new(currentKey, (int)Math.Min(a.X, b.X), (int)Math.Min(a.Y, b.Y),
                (int)Math.Max(a.X, b.X), (int)Math.Max(a.Y, b.Y));
            draw.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(draw).Properties.IsLeftButtonPressed) return;
                start = InImage(e);
                e.Pointer.Capture(draw);
                e.Handled = true;
            };
            draw.PointerMoved += (_, e) => { if (start is { } a) RenderBox(Box(a, InImage(e))); };
            draw.PointerReleased += (_, e) =>
            {
                if (start is not { } a) return;
                var box = Box(a, InImage(e));
                if (box.Valid) picked = box;
                start = null;
                e.Pointer.Capture(null);
                RenderBox(picked);
            };
            draw.PointerCaptureLost += (_, _) => { start = null; RenderBox(picked); };
            var selected = keys.Contains(region.Source?.Reference) ? region.Source?.Reference : null;
            var sources = Ui.Combo(keys, selected, key => key == null ? Locale.T("Current image")
                : references[Array.IndexOf(keys, key) - 1].Name, ShowSource, 215);
            sources.Name = "RegionSourceImage";
            AutomationProperties.SetName(sources, Locale.T("Source image"));
            ShowSource(selected);
            body.Children.Add(Ui.Row(8, Ui.Label(Locale.T("Source image")), sources));
            body.Children.Add(Ui.Label(Locale.T("Drag a box around the object in the source image."), Palette.Secondary));
            body.Children.Add(draw);
            return await dialog.Ask(this) ? picked : null;
        }
        finally { foreach (var preview in referencePreviews) preview.Dispose(); }
    }
}
