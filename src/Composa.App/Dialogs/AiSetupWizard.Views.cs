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
        Action promptSettings, bool expanded = false, Action<bool>? remember = null, Button? resetEdits = null, bool unavailable = false)
    {
        Button expand = null!;
        expand = SettingsAction("", () =>
        {
            expanded = !expanded;
            remember?.Invoke(expanded);
            Update();
        });
        expand.Name = "Advanced";
        expand.VerticalAlignment = VerticalAlignment.Center;
        void Update()
        {
            advanced.IsVisible = expanded;
            var text = expanded ? T("Свернуть", "Collapse") : T("Выбрать модели вручную", "Choose models manually");
            expand.Content = Ui.Row(10, Heading(text, 13), Chevron(expanded ? Icons.ChevronUp : Icons.ChevronDown));
            Avalonia.Automation.AutomationProperties.SetName(expand, text);
            if (resetEdits != null) resetEdits.IsVisible = expanded && resetEdits.IsEnabled;
        }
        Update();
        Control editActions = resetEdits == null ? expand : Columns("2*,3*", expand, resetEdits);
        if (resetEdits != null)
        {
            resetEdits.Content = T("Для всех — модель редактирования", "Use editing model for all");
            resetEdits.VerticalAlignment = VerticalAlignment.Center;
            resetEdits.MinHeight = 34;
        }
        var create = T("Создание изображений", "Image generation");
        var edit = T("Редактирование изображений", "Image editing");
        var assignments = Ui.Column(unavailable ? 6 : 18, row(AiTaskKind.GenerateImage, create), row(AiTaskKind.ImageEdit, edit));
        var defaults = Ui.Column(17,
            SettingsTitle(T("Модели по умолчанию", "Default models"),
                unavailable ? T("Для создания и правки достаточно одной модели с поддержкой обеих задач.",
                    "One model that supports both creation and editing is enough.") :
                T("Одна модель может выполнять все правки. Для отдельных задач можно выбрать другую.",
                    "Use one model for editing, or choose a different one for individual tasks.")),
            SettingsGroup(Ui.Column(18, assignments, editActions, advanced)));
        var tools = Ui.Column(16, SettingsTitle(T("Другие инструменты", "Other tools")),
            SettingsGroup(Ui.Column(18, row(AiTaskKind.ObjectSelection, T("Выделение и отделение от фона", "Selection and background removal")),
                row(AiTaskKind.Upscale, T("Апскейл", "Upscale")))));
        return Ui.Column(28, defaults, tools,
            Columns("*,Auto", SettingsTitle("Prompt enhancer",
                T("Языковая модель и инструкции для создания и правки.", "Language model and instructions for generation and editing.")),
                ActionButton("PromptSettings", T("Настроить", "Configure"), promptSettings)));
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
