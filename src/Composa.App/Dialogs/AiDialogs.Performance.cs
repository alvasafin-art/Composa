using Avalonia.Controls;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Rendering;
using Composa.Vision;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private static Control[] PerformanceSections(Window owner, Settings settings, CanvasView? canvas, CheckBox editorGpu, CheckBox rasterGpu,
        CheckBox selectionGpu, OnnxModel[] models, CancellationToken lifetime, out Action applyGeometry)
    {
        CheckBox[] options = [editorGpu, rasterGpu, selectionGpu];
        var supported = options.Where(option => option.IsEnabled).ToArray();
        var master = new ToggleSwitch
        {
            Name = "UseHardwareAcceleration", IsEnabled = supported.Length > 0,
            IsChecked = supported.Any(option => option.IsChecked == true),
            OnContent = Locale.T("On"), OffContent = Locale.T("Off")
        };
        Avalonia.Automation.AutomationProperties.SetName(master, Locale.T("Hardware acceleration"));
        var syncing = false;
        master.IsCheckedChanged += (_, _) =>
        {
            if (syncing) return;
            syncing = true;
            foreach (var option in supported) option.IsChecked = master.IsChecked == true;
            syncing = false;
        };
        foreach (var option in supported)
            option.IsCheckedChanged += (_, _) =>
            {
                if (syncing) return;
                syncing = true;
                master.IsChecked = supported.Any(item => item.IsChecked == true);
                syncing = false;
            };

        var geometry = GeometryPerformance(settings, selectionGpu, lifetime, out var refreshGeometry, out applyGeometry);
        var adapter = Caption("");
        var deviceRows = Ui.Column(14);
        var skia = AddDevice("Canvas preview (Skia)", "CanvasPreviewDevice");
        var composite = AddDevice("Canvas compositing (OpenCL)", "CanvasCompositeDevice");
        var coverage = AddDevice("Brush and eraser coverage (OpenCL)", "BrushCoverageDevice");
        var blending = AddDevice("Brush and eraser blending (OpenCL)", "BrushBlendingDevice");
        var blur = AddDevice("Shadow and glow blur (OpenCL)", "LayerBlurDevice");
        var stroke = AddDevice("Layer strokes (OpenCL)", "LayerStrokeDevice");
        var rgb16 = AddDevice("Large RGB16 blur filters", "Rgb16BlurDevice");
        var sam = AddDevice("EfficientSAM S", "SelectionModelDevice");
        var scene = AddDevice("Scene depth model", "SceneDepthDevice");
        var matte = AddDevice("ViTMatte Small", "MattingModelDevice");

        TextBlock AddDevice(string module, string name)
        {
            var value = Caption("Not loaded");
            value.Name = name;
            value.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            var badge = Ui.Warning(value);
            badge.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            badge.Padding = new Avalonia.Thickness(6, 2);
            badge.Background = Avalonia.Media.Brushes.Transparent;
            var label = Ui.Label(Locale.T(module));
            label.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
            label.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            deviceRows.Children.Add(Columns("*,Auto", label, badge));
            return value;
        }

        void RefreshDevices()
        {
            var openCl = GpuAcceleration.OpenCl;
            var editorEnabled = editorGpu.IsEnabled && settings.UseEditorGpu;
            var filtersEnabled = rasterGpu.IsEnabled && settings.UseRasterFilterGpu;
            var adapterText = (editorEnabled || filtersEnabled) && openCl.Device is { } name ? $"OpenCL · {name}" : "";
            if (adapter.Text != adapterText) adapter.Text = adapterText;
            adapter.IsVisible = adapterText.Length > 0;
            SetDevice(skia, editorEnabled ? canvas?.HardwareViewportAvailable switch { true => "GPU", false => "CPU", _ => null } : "CPU");
            SetOpenCl(composite, editorEnabled, openCl.Composite);
            SetOpenCl(coverage, editorEnabled, openCl.BrushCoverage);
            SetOpenCl(blending, editorEnabled, openCl.BrushBlending);
            SetOpenCl(blur, editorEnabled, openCl.LayerBlur);
            SetOpenCl(stroke, editorEnabled, openCl.LayerStroke);
            SetOpenCl(rgb16, filtersEnabled, openCl.Rgb16Blur);
            var selectionEnabled = PanoramaSetup.UseOnnxGpu(settings);
            SetDevice(sam, selectionEnabled ? ModelRunner.DeviceFor(models[0]) ?? ModelRunner.DeviceFor(models[1]) : "CPU");
            SetDevice(matte, selectionEnabled ? ModelRunner.DeviceFor(models[2]) : "CPU");
            var local = PanoramaSetup.Runtime(settings);
            SetDevice(scene, MoGeDepth.RequiresGeometryRuntime(settings.DepthModel)
                ? local.IsAvailable ? LocalGeometryRuntime.DeviceName(local.ComputeDevice) : null
                : selectionEnabled
                    ? ModelRunner.DeviceFor(MoGeDepth.LocalModel, preferGpu: true) : "CPU");
            refreshGeometry();

            void SetOpenCl(TextBlock row, bool enabled, bool supported) =>
                SetDevice(row, !enabled ? "CPU" : !openCl.Probed ? null : supported ? "GPU" : "CPU");
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => RefreshDevices();
        deviceRows.AttachedToVisualTree += (_, _) =>
        {
            GpuAcceleration.ProbeOpenCl();
            RefreshDevices();
            timer.Start();
        };
        deviceRows.DetachedFromVisualTree += (_, _) => timer.Stop();
        var deviceTable = SettingsGroup(deviceRows, 20);
        var diagnostics = Disclosure(Locale.Language == "ru" ? "Устройства по модулям" : "Devices by module",
            deviceTable, out var toggle);
        toggle.Name = "DeviceDiagnostics";
        return [
            SettingsGroup(Ui.Column(12, Columns("*,Auto", SettingsTitle("Hardware acceleration",
                Locale.Language == "ru" ? "Общий переключатель управляет всеми доступными задачами." :
                "The main switch controls all supported tasks."), master), editorGpu, rasterGpu, selectionGpu)),
            geometry, Ui.Column(10, SettingsTitle("Devices"), adapter, diagnostics)];
    }

    private static void SetDevice(TextBlock value, string? device)
    {
        var text = Locale.T(device ?? "Not loaded");
        if (value.Text != text) value.Text = text;
        value.Foreground = device == "CPU" ? Palette.SettingsWarningText : device == null ? Palette.Secondary : Palette.SettingsSuccessText;
        if (value.Parent is Border badge)
            badge.Background = device == "CPU" ? Palette.SettingsWarning : Avalonia.Media.Brushes.Transparent;
    }
}
