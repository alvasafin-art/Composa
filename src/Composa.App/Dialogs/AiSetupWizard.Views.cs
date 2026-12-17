using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Composa.AI;
using Composa.App.AI;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

// The preview and the editor supply different data, but share the actual layout.
internal sealed partial class AiSetupWizard
{
    internal static readonly AiTaskKind[] EditTasks = [AiTaskKind.GenerativeFill, AiTaskKind.RemoveObject,
        AiTaskKind.GenerativeExpand, AiTaskKind.ChangeBackground, AiTaskKind.Harmonize];

    internal static Control OperationLayout(Func<AiTaskKind, string, Control> row, StackPanel advanced,
        Action promptSettings, bool expanded = false, Action<bool>? remember = null, Button? resetEdits = null)
    {
        advanced.IsVisible = expanded;
        var expand = SetupLink(T("Выбрать модели для отдельных операций", "Choose models per operation"), () =>
        {
            advanced.IsVisible = !advanced.IsVisible;
            remember?.Invoke(advanced.IsVisible);
        }, 13);
        expand.Name = "Advanced";
        expand.HorizontalAlignment = HorizontalAlignment.Left;
        expand.VerticalAlignment = VerticalAlignment.Center;
        Control editActions = resetEdits == null ? expand : Columns("2*,3*", expand, resetEdits);
        return Ui.Column(16, Heading(T("Модели по умолчанию", "Default models"), 16),
            Card(Ui.Column(13, row(AiTaskKind.GenerateImage, T("Создание изображений", "Image generation")),
                row(AiTaskKind.ImageEdit, T("Редактирование изображений", "Image editing")),
                editActions, advanced), 18),
            Heading(T("Другие инструменты", "Other tools"), 16),
            Card(Ui.Column(13, row(AiTaskKind.ObjectSelection, T("Выделение и отделение от фона", "Selection and background removal")),
                row(AiTaskKind.Upscale, T("Апскейл", "Upscale"))), 18),
            Columns("*,Auto", Heading("Prompt enhancer", 15), ActionButton("PromptSettings", T("Настроить", "Configure"), promptSettings)));
    }
    internal static Control CategoryColumns(StackPanel nav, StackPanel rows)
    {
        if (rows.Children.Count == 0) return nav;
        // The first heading sits above both columns so category and card align at any text scale.
        var heading = rows.Children[0];
        rows.Children.RemoveAt(0);
        heading.Margin = rows.Margin;
        rows.Margin = default;
        nav.VerticalAlignment = VerticalAlignment.Top;
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("164,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 16, RowSpacing = rows.Spacing };
        Grid.SetColumn(heading, 1);
        Grid.SetColumn(rows, 1);
        Grid.SetRow(nav, 1);
        Grid.SetRow(rows, 1);
        columns.Children.Add(heading);
        columns.Children.Add(nav);
        columns.Children.Add(rows);
        return columns;
    }
}
