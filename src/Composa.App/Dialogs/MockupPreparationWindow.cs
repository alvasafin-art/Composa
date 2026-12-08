using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.Editing;

namespace Composa.App.Dialogs;

internal sealed class MockupPreparationWindow : Window
{
    private readonly TextBlock title;
    private readonly TextBlock status;
    private readonly ProgressBar progress;
    private readonly CheckBox[] steps;
    private readonly Image[] cards;
    private readonly Action cancel;
    private bool finished;

    public MockupPreparationWindow(Action cancel, string? calculation = null, string? previewStage = null)
    {
        this.cancel = cancel;
        Title = Locale.T("Preparing photo");
        Width = 545;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Palette.Panel;
        title = Ui.Label(Title, size: 17, weight: FontWeight.SemiBold);
        var close = Ui.IconButton(Icons.Close, "Cancel", Close, 14);
        close.IsCancel = true;
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, close } };
        Grid.SetColumn(close, 1);
        steps = new[] { "Loading model", calculation ?? "Estimating depth and surface normals", previewStage ?? "Preparing surface and lighting" }
            .Select(text => new CheckBox
            {
                Content = Locale.T(text), IsHitTestVisible = false, Focusable = false,
                IsChecked = false, MinHeight = 20
            }).ToArray();
        var stages = Ui.Column(5, steps);

        var maps = new Grid { IsVisible = calculation == null, ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 8 };
        cards = new Image[4];
        var labels = new[] { "Base color", "Depth", "Lighting", "Surface normals" };
        for (var index = 0; index < cards.Length; index++)
        {
            cards[index] = new Image { Stretch = Stretch.UniformToFill };
            var preview = new Border
            {
                Height = 132, Background = Palette.Field, CornerRadius = new CornerRadius(6),
                ClipToBounds = true, Child = cards[index]
            };
            var caption = Ui.Label(Locale.T(labels[index]), Palette.Secondary, 11);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            var column = Ui.Column(6, preview, caption);
            Grid.SetColumn(column, index);
            maps.Children.Add(column);
        }
        status = Ui.Label(Locale.T("Preparing the surface for your artwork…"), Palette.Secondary, 12);
        status.TextWrapping = TextWrapping.Wrap;
        status.IsVisible = calculation == null;
        progress = new ProgressBar { Height = 4, Minimum = 0, Maximum = 3, Value = 0 };
        Content = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.Field, BorderThickness = new Thickness(1),
            Padding = new Thickness(21), CornerRadius = new CornerRadius(9),
            Child = Ui.Column(13, heading, stages, maps, status, progress)
        };
        Closing += (_, _) => { if (!finished) this.cancel(); };
        Closed += (_, _) =>
        {
            foreach (var card in cards)
            {
                var image = card.Source as IDisposable;
                card.Source = null;
                image?.Dispose();
            }
        };
    }

    public void ShowGeometry(MockupPreparation.Geometry geometry)
    {
        ShowCard(1, geometry.Depth);
        ShowCard(3, geometry.Normals);
    }

    public void ShowMaterial(MockupPreparation.Material material)
    {
        ShowCard(0, material.BaseColor);
        ShowCard(2, material.Lighting);
        if (material.LightMap == null)
            status.Text = Locale.T("Lighting estimated locally without CRefNet-E.");
    }

    public void CompleteStage(int count)
    {
        for (var index = 0; index < steps.Length; index++) steps[index].IsChecked = index < count;
        progress.Value = count;
    }

    public void SetReady()
    {
        finished = true;
        CompleteStage(3);
        title.Text = Locale.T("Photo ready");
    }

    public void Dismiss()
    {
        finished = true;
        if (IsVisible) Close();
    }

    private void ShowCard(int index, byte[] data)
    {
        using var stream = new MemoryStream(data);
        cards[index].Source = new Bitmap(stream);
    }
}
