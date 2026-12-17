using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private static Button InspectorCommand(string name, Icons.Icon icon, string label, Action action)
    {
        var button = Ui.TextButton(label, action);
        button.Name = name;
        button.Content = Ui.Row(10, Icons.Create(icon, 17), Ui.Label(Locale.T(label)));
        button.Classes.Add("flat");
        button.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        button.Padding = new Thickness(8, 0);
        button.Height = 32;
        button.MinHeight = 0;
        button.CornerRadius = Palette.FieldRadius;
        AutomationProperties.SetName(button, Locale.T(label));
        return button;
    }

    private Action AddStrokeAlignment(StackPanel row, Control width, Func<ShapeStyle?> read,
        Action<Func<ShapeStyle, ShapeStyle>, bool> change, Func<bool> mixed)
    {
        static Icons.Icon Glyph(StrokePosition? position) => new("M2 12H22", position switch
        {
            StrokePosition.Inside => "M6 12H18V19H6Z",
            StrokePosition.Outside => "M6 5H18V12H6Z",
            StrokePosition.Center => "M6 8H18V16H6Z",
            _ => "M5 6H11V11H5Z M13 13H19V18H13Z"
        });
        var anchor = StyleIcon(Glyph(null), "Stroke position", () => { });
        anchor.Name = "ShapeStrokePosition";
        row.Children.Add(InspectorRail(width, anchor));
        StrokePosition? active = null;
        anchor.Click += (_, _) =>
        {
            if (read() is not { } current) return;
            var choices = Ui.Column(3, InspectorHeading("Stroke position", StyleIcon(Icons.Close, "Close", CloseInspectorPopup)));
            foreach (var position in new[] { StrokePosition.Inside, StrokePosition.Center, StrokePosition.Outside })
            {
                var choice = InspectorCommand("ShapeStroke" + position, Glyph(position), position.ToString(), () =>
                {
                    CloseInspectorPopup();
                    if (read() is not null)
                        change(style => style with { StrokeOptions = (style.StrokeOptions ?? new VectorStroke()) with { Position = position } }, false);
                });
                if (position == active) choice.Background = Palette.Selected;
                choices.Children.Add(choice);
            }
            ShowInspectorPopup(anchor, choices, 218);
        };
        return () =>
        {
            if (read() is not { } style) return;
            anchor.IsVisible = style.Kind != ShapeKind.Line && (style.Kind != ShapeKind.Path || style.Path?.IsFullyClosed == true);
            anchor.IsEnabled = style.Stroke != null && style.StrokeEnabled;
            StrokePosition? next = mixed() ? null : style.StrokeOptions?.Position ?? StrokePosition.Center;
            if (active == next) return;
            active = next;
            anchor.Content = Icons.Create(Glyph(next), 17);
            Locale.Tip(anchor, Locale.T("Stroke position") + " · " + Locale.T(next?.ToString() ?? "Mixed"));
        };
    }

    private static (bool Shape, bool Mask, bool FirstMask) PathOperationState(EditorSession editor)
    {
        if (editor.Document.SelectedLayerIds.Count < 2) return default;
        var mask = editor.CanCombineShapes(true);
        return (mask && editor.CanCombineShapes(false), mask,
            mask && editor.SelectedRoots() is [ { VectorMask: null }, _ ]);
    }

    private Button? PathOperationsButton(EditorSession editor)
    {
        var (canShape, canMask, firstMask) = optionsPresentation.PathOperations;
        if (!canShape && !canMask) return null;
        var owner = new WeakReference<EditorSession>(editor);
        const string outline = "M3 3H15V15H3Z M9 9H21V21H9Z";
        var anchor = StyleIcon(new Icons.Icon(outline, "M9 9H15V15H9Z"), "Path operations", () => { });
        anchor.Name = "PathOperations";
        anchor.Click += (_, _) =>
        {
            bool asMask = !canShape;
            Button Command(ShapeOperation operation, string label, string fill) =>
                InspectorCommand("Path" + operation, new Icons.Icon(outline, fill), label, () =>
                {
                    if (!owner.TryGetTarget(out var current) || current != session || canvas.IsDragging) return;
                    CloseInspectorPopup();
                    if (!current.CombineShapes(operation, asMask))
                        ShowProblem("The result is empty or too complex. Try different paths.");
                });
            var union = Command(ShapeOperation.Union, "Unite shapes", "M3 3H15V9H21V21H9V15H3Z");
            var difference = Command(ShapeOperation.Difference, "Subtract upper shapes", "M3 3H15V9H9V15H3Z");
            var intersection = Command(ShapeOperation.Intersect, "Intersect shapes", "M9 9H15V15H9Z");
            var exclude = Command(ShapeOperation.Exclude, "Exclude overlaps", "M3 3H15V9H9V15H3Z M15 9H21V21H9V15H15Z");
            void Mode(bool mask)
            {
                asMask = mask;
                union.IsEnabled = exclude.IsEnabled = !mask || !firstMask;
                Locale.Tip(intersection, mask && firstMask ? "Keep the area inside the upper shape" : "Intersect shapes");
            }
            var mode = Ui.Switch("As vector mask", asMask, Mode);
            mode.Name = "PathAsMask";
            mode.IsEnabled = canMask && canShape;
            Locale.Tip(mode, "Mask the bottom layer and hide the upper shapes. Edit the mask with the pen.");
            Mode(asMask);
            var panel = Ui.Column(7, InspectorHeading("Path operations", StyleIcon(Icons.Close, "Close", CloseInspectorPopup)),
                Ui.Column(2, union, difference, intersection, exclude), InspectorRule(), mode);
            ShowInspectorPopup(anchor, panel, 258);
        };
        return anchor;
    }

    private void AddVectorMaskActions(StackPanel body, Func<Layer?> resolve)
    {
        if (resolve()?.VectorMask == null) return;
        var edit = Ui.TextButton("Edit vector mask", () =>
        {
            if (resolve()?.VectorMask == null || canvas.IsDragging) return;
            SelectTool(Tool.Pen);
            canvas.EditVectorMask = true;
            canvas.SwitchPenMode(PenEditMode.Move);
            refreshOptions?.Invoke();
        });
        edit.Name = "EditVectorMask";
        edit.MinWidth = 0;
        edit.Padding = Palette.CompactCapsulePadding;
        var show = Ui.IconButton(Icons.Eye, "Vector mask", () =>
        {
            if (resolve() is { } live) session?.SetVectorMaskEnabled(live, !live.VectorMaskEnabled);
        });
        show.Name = "ToggleVectorMask";
        var remove = Ui.IconButton(Icons.Trash, "Delete vector mask", () =>
        {
            if (resolve() is { } live && !canvas.IsDragging) session?.RemoveVectorMask(live);
        });
        remove.Name = "DeleteVectorMask";
        var commands = PaintLayout.Columns("*,28,28", 4, edit, show, remove);
        Locale.Tip(edit, "Edit vector mask");
        AutomationProperties.SetName(edit, Locale.T("Edit vector mask"));
        commands.SizeChanged += (_, e) => edit.Content = e.NewSize.Width < 220
            ? Icons.Create(Icons.Pen, 16) : Locale.T("Edit vector mask");
        bool? shown = null;
        void Refresh()
        {
            commands.IsVisible = resolve() is { VectorMask: not null };
            if (resolve() is not { } current) return;
            commands.IsEnabled = session?.PixelsLocked(current) == false;
            if (shown == current.VectorMaskEnabled) return;
            shown = current.VectorMaskEnabled;
            show.Content = Icons.Create(current.VectorMaskEnabled ? Icons.Eye : Icons.EyeOff, 16);
        }
        refreshOptions += Refresh;
        Refresh();
        body.Children.Add(commands);
    }
}
