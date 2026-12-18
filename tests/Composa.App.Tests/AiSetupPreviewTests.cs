#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public sealed class AiSetupPreviewTests
{
    [AvaloniaFact]
    public void Native_setup_and_settings()
    {
        var app = Assert.IsType<App>(Application.Current);
        var language = Locale.Language;
        var theme = app.CurrentTheme;
        try
        {
            foreach (var variant in Enum.GetValues<EditorTheme>())
            foreach (var lang in new[] { "ru", "en" })
            {
                Locale.Language = lang;
                app.ApplyTheme(variant);
                Run(variant == EditorTheme.Classic && lang == "ru", lang + "-" + variant);
            }
        }
        finally
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
        }
    }

    private static void Run(bool full, string variant)
    {
        var setup = new AiSetupWizard();
        var wizard = setup.CreateWindow();
        if (!full) { wizard.Width = 820; wizard.Height = 650; }
        wizard.Show();
        Window view = wizard;
        void Pump() => Dispatcher.UIThread.RunJobs();
        T Find<T>(string name) where T : Control =>
            Assert.Single(view.GetVisualDescendants().OfType<T>(), c => c.Name == name);
        void Click(string id)
        {
            Pump();
            Find<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        void Shot(string name)
        {
            Pump();
            if (full || name is "suggestion-server" or "server-expanded" or "suggestion" or "expanded-model" or "api-catalog" or "01-start" or "02-address" or "03-install" or "28-cli" or "07-upscale" or "18-settings-api" or "04-models" or "09-tools" or "14-library" or "19-api")
                Assert.True(Screenshots.Save(view, "native-" + (full ? "" : variant + "-") + name));
        }
        try
        {
            Shot("01-start");
            Click("Start_comfy");
            Shot("02-address");
            if (full || variant == "ru-LightNeutral")
            {
                Click("Next");
                Shot("suggestion-server");
                Click("ManualModels");
                Find<ToggleButton>("Expand_ideogram-4.6-dev").IsChecked = true;
                Shot("server-expanded");
                Click("Match_ideogram-4.6-dev");
                var dialog = Assert.Single(wizard.OwnedWindows);
                Assert.Contains(dialog.GetVisualDescendants().OfType<ComboBox>(), c => c.Name == "File_Lora_magicPromptLora");
                Assert.True(Screenshots.Save(dialog, full ? "native-match" : "native-" + variant + "-match"));
                dialog.Close(false);
                Pump();
                Click("Back");
            }
            Click("Tab_install");
            Shot("03-install");
            foreach (var vendor in new[] { "AMD", "Intel", "CPU", "NVIDIA" })
            {
                Click("Device_" + vendor);
                Assert.Equal(1.5, Find<Button>("Device_" + vendor).BorderThickness.Left);
            }
            Click("Next");
            Shot("suggestion");
            Click("ManualModels");
            Shot("04-models");
            Find<ToggleButton>("Expand_ideogram-4.6-dev").IsChecked = true;
            Shot("expanded-model");
            Find<ToggleButton>("Expand_ideogram-4.6-dev").IsChecked = false;
            Assert.True(Find<ToggleButton>("Select_ideogram-4.6-dev").IsChecked);
            Find<Button>("License_ideogram-4.6-dev");
            Find<ToggleButton>("Select_flux3-image-klein").IsChecked = true;
            Shot("05-help");
            var scroll = wizard.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.ScrollToEnd();
            Shot("24-more-models");
            scroll.ScrollToHome();
            Click("Tab_paid");
            Find<ToggleButton>("Select_nano-banana-3").IsChecked = true;
            Shot("06-paid");
            Click("Next");
            Shot("07-upscale");
            void StaticExample(string id)
            {
                var thumbnail = Find<Border>("Example_" + id);
                Assert.False(thumbnail.IsHitTestVisible);
                Assert.Null(FlyoutBase.GetAttachedFlyout(thumbnail));
            }
            StaticExample("cut");
            StaticExample("Siax");
            string[] Files() => setup.PortablePlan.Select(item => item.File).ToArray();
            Assert.Contains("4x_NMKD-Siax_200k.pth", Files());
            Assert.Contains("birefnet_v2_lite_dis5k_bf16.safetensors", Files());
            Click("ExtraDetail");
            Assert.Contains("birefnet-matting.safetensors", Files());
            Assert.Contains("birefnet_v2_dis5k_bf16.safetensors", Files());
            Assert.Contains("seedvr2_7b_int8_convrot.safetensors", Files());
            Assert.DoesNotContain("4x_NMKD-Siax_200k.pth", Files());
            Shot("36-upscalers");
            Find<ToggleButton>("ExtraDetails").IsChecked = true;
            var priorHeight = wizard.Height;
            wizard.Height = 650;
            Shot("extra-licences");
            wizard.Height = priorHeight;
            Click("SkipExtras");
            Assert.DoesNotContain("birefnet-matting.safetensors", Files());
            Assert.DoesNotContain("seedvr2_7b_int8_convrot.safetensors", Files());
            Click("Back");
            Click("ExtraFast");
            Click("Next");
            Shot("08-local");
            foreach (var id in new[] { "Siax", "Fog", "Light", "Geometry" }) StaticExample(id);
            Click("LocalDetail");
            Shot("09-tools");
            Click("LocalFast");
            Click("Next");
            Shot("10-review");
            var start = Find<Button>("Settings");
            var right = start.TranslatePoint(new Point(start.Bounds.Width, 0), wizard)!.Value.X;
            Assert.True(right <= wizard.Bounds.Width, $"Review button ends at {right} of {wizard.Bounds.Width}");
            Click("Settings");
            view = Assert.Single(wizard.OwnedWindows);
            view.Width = full ? 1090 : 820;
            view.Height = full ? 800 : 650;
            Pump();
            var pages = Assert.Single(view.GetVisualDescendants().OfType<StudioSettingsPages>());
            pages.SelectedIndex = 1;
            Shot("42-queue");
            var transfer = Find<Button>("Transfers");
            var flyout = Assert.IsType<Flyout>(transfer.Flyout);
            flyout.ShowAt(transfer);
            Pump();
            var detail = Assert.IsType<StackPanel>(flyout.Content);
            if (full && TopLevel.GetTopLevel(detail) is { } popup) Assert.True(Screenshots.Save(popup, "native-43-progress"));
            detail.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "FinishDemo")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            flyout.Hide();
            Pump();
            pages.SelectedIndex = 6;
            Shot("11-operations");
            var generation = Find<ComboBox>("Operation_GenerateImage");
            Assert.Equal(2, generation.Items.OfType<ComboBoxItem>().Count(i => !i.IsEnabled));
            if (full)
            {
                generation.IsDropDownOpen = true;
                Pump();
                var header = generation.Items.OfType<ComboBoxItem>().First();
                if (TopLevel.GetTopLevel(header) is { } popupList) Assert.True(Screenshots.Save(popupList, "native-44-groups"));
                generation.IsDropDownOpen = false;
            }
            generation.SelectedIndex = 2;
            Pump();
            Click("Advanced");
            Shot("12-advanced");
            Assert.Equal(5, Find<ComboBox>("Operation_GenerativeExpand").ItemCount);
            pages.SelectedIndex = 0;
            Shot("13-connections");
            pages.SelectedIndex = 1;
            Shot("14-library");
            var firstCategory = Find<Button>("Category_Images");
            var firstCard = Find<ToggleButton>("Select_ideogram-4.6-dev").GetVisualAncestors().OfType<Border>()
                .First(b => b.Child is StackPanel && b.BorderThickness.Left == 1);
            Assert.InRange(Math.Abs(firstCategory.TranslatePoint(default, view)!.Value.Y - firstCard.TranslatePoint(default, view)!.Value.Y), 0, 1);
            Click("Details_flux3-image-klein");
            Assert.Equal(Locale.Language == "ru" ? "Свернуть" : "Collapse", Find<Button>("Details_flux3-image-klein").Content);
            Shot("23-model-details");
            Click("Details_flux3-image-klein");
            Assert.Equal(Locale.Language == "ru" ? "Подробнее" : "Details", Find<Button>("Details_flux3-image-klein").Content);
            Click("Files_flux3-image-klein");
            var file = view.GetVisualDescendants().OfType<ComboBox>().First(box => box.Name?.StartsWith("File_") == true);
            Assert.True(file.IsEnabled);
            file.SelectedIndex = 1;
            Click("Region_Overlay");
            Shot("25-files");
            pages.SelectedIndex = 1;
            Click("Files_flux3-image-klein");
            Assert.Equal(1, Find<ComboBox>(file.Name!).SelectedIndex);
            Assert.Equal(Palette.Selected, Find<Button>("Region_Overlay").Background);
            Click("Region_Coordinates");
            Shot("26-coordinates");
            pages.SelectedIndex = 1;
            Pump();
            Find<ToggleButton>("Select_ideogram-4.6-dev").IsChecked = true;
            Assert.False(Find<Button>("Tab_API").IsEnabled);
            Find<ToggleButton>("Select_flux3-image-klein").IsChecked = false;
            Assert.False(Find<ToggleButton>("Select_flux3-image-klein").IsChecked);
            pages.SelectedIndex = 6;
            Pump();
            Assert.Equal(4, Find<ComboBox>("Operation_GenerateImage").ItemCount);
            pages.SelectedIndex = 1;
            Click("Delete_flux3-image-klein");
            Shot("37-delete");
            Click("Confirm_flux3-image-klein");
            Click("Install_flux3-image-klein");
            Assert.True(Find<ToggleButton>("Select_flux3-image-klein").IsChecked);
            Click("Category_Background");
            Shot("38-background");
            Click("Files_BiRefNet");
            Assert.Equal(8, pages.SelectedIndex);
            pages.SelectedIndex = 1;
            Click("Category_Upscale");
            Shot("39-upscale");
            Click("Category_Credits");
            Shot("40-credits");
            Click("Tab_Composa");
            var light = Find<ComboBox>("BuiltIn_Light");
            Assert.Equal(3, light.ItemCount);
            light.SelectedIndex = 1;
            Pump();
            Click("Install_Light");
            Find<ComboBox>("BuiltIn_Geometry").SelectedIndex = 1;
            Click("Install_Geometry");
            Pump();
            Assert.True(Find<ToggleButton>("Geometry").IsChecked);
            Assert.False(Find<ToggleButton>("Fog").IsEnabled);
            Shot("15-built-in");
            Find<Button>("Delete_Local4").BringIntoView();
            Find<Button>("Delete_Local4").GetVisualAncestors().OfType<ScrollViewer>().First().ScrollToEnd();
            Shot("41-installed");
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), b => b.Name == "Delete_Local0");
            Click("Delete_Local4");
            Click("Confirm_Local4");
            pages.SelectedIndex = 6;
            Click("PromptSettings");
            Assert.Equal(2, pages.SelectedIndex);
            Find<ComboBox>("TextEnhancerRoute");
            Shot("27-enhancer");
            if (full)
            {
                var flux = view.GetVisualDescendants().OfType<TextBlock>().First(b => b.Text == "FLUX 3 Image Klein");
                flux.GetVisualAncestors().OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Shot("47-prompts");
            }
            var prompt = Find<TextBox>("EnhancerInstructions");
            if (full)
            {
                // A short instruction now fits the wider single editor. Exercise scrolling with a long draft.
                prompt.Text = string.Join("\n", Enumerable.Repeat(prompt.Text, 8));
                Pump();
                var viewer = prompt.GetVisualDescendants().OfType<ScrollViewer>().First();
                view.MouseWheel(prompt.TranslatePoint(new Point(25, 25), view)!.Value, new Vector(0, -1), RawInputModifiers.None);
                Pump();
                Assert.True(viewer.Offset.Y > 0);
            }
            Assert.True(prompt.Padding.Left >= 16 && prompt.Padding.Top >= 14);
            Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetVerticalScrollBarVisibility(prompt));
            Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetVerticalScrollBarVisibility(Find<TextBox>("EnhancerEditInstructions")));
            pages.SelectedIndex = 0;
            if (full) { view.Height = 1160; view.Width = 1248; }
            Click("Connect_CLI");
            Assert.Equal(0, pages.SelectedIndex);
            Shot("28-cli");
            Find<ComboBox>("PreviewCliLocation").SelectedIndex = 1;
            Shot("33-cli-server");
            Find<ComboBox>("PreviewCliLocation").SelectedIndex = 0;
            Click("Apply_CLI");
            if (full) { view.Height = 800; view.Width = 1090; }
            pages.SelectedIndex = 1;
            Pump();
            Assert.Equal(1, Find<ComboBox>("BuiltIn_Light").SelectedIndex);
            Assert.Equal(1, Find<ComboBox>("BuiltIn_Geometry").SelectedIndex);
            Click("Tab_CLI");
            Shot("29-cli-library");
            Click("CliSettings");
            Assert.Equal(0, pages.SelectedIndex);
            Click("Apply_CLI");
            Assert.Equal(1, pages.SelectedIndex);
            pages.SelectedIndex = AiDialogs.GenerationsPageIndex;
            Shot("16-generations");
            pages.SelectedIndex = 7;
            Shot("17-performance");
            pages.SelectedIndex = 0;
            if (full) view.Height = 1060;
            Click("Connect_API");
            var enhance = Find<CheckBox>("EnablePromptApi");
            Assert.False(enhance.IsChecked);
            Assert.False(Find<TextBox>("PromptModelId").IsEffectivelyVisible);
            Shot("54-settings-images");
            enhance.IsChecked = true;
            Shot("18-settings-api");
            void AssertFormatAlignment()
            {
                var imageX = Find<ComboBox>("ApiFormat").TranslatePoint(default, view)!.Value.X;
                var textX = Find<TextBox>("TextApiFormat").TranslatePoint(default, view)!.Value.X;
                var nameX = Find<TextBox>("PromptModelId").TranslatePoint(default, view)!.Value.X;
                Assert.True(textX > nameX && Math.Abs(imageX - textX) <= 1);
            }
            AssertFormatAlignment();
            var promptTitle = view.GetVisualDescendants().OfType<TextBlock>().Last(t =>
                t.Text == (Locale.Language == "ru" ? "Улучшение промптов" : "Prompt enhancement"));
            var addById = Find<Button>("AddById");
            Assert.True(promptTitle.TranslatePoint(default, view)!.Value.Y -
                addById.TranslatePoint(new Point(0, addById.Bounds.Height), view)!.Value.Y >= 34);
            var share = Find<CheckBox>("ShareApi");
            share.IsChecked = false;
            Assert.True(Find<TextBox>("PromptServiceUrl").IsEffectivelyVisible);
            Assert.Empty(Find<TextBox>("PromptServiceKey").Text ?? "");
            Shot("53-separate-api");
            share.IsChecked = true;
            enhance.IsChecked = false;
            Assert.False(Find<TextBox>("PromptModelId").IsEffectivelyVisible);
            enhance.IsChecked = true;
            Click("Apply_API");
            pages.SelectedIndex = 2;
            Pump();
            Assert.Equal(0, Find<ComboBox>("TextEnhancerRoute").SelectedIndex);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBox>(), box => box.Text == "openai/gpt-4.1-mini" && box.IsEffectivelyVisible);
            if (full) view.Height = 800;
            pages.SelectedIndex = 1;
            Click("Tab_API");
            Shot("30-api-library");
            Click("ApiRegions_0");
            Click("Region_Coordinates");
            Shot("34-api-regions");
            pages.SelectedIndex = 1;
            Click("ApiAdd");
            Assert.Equal(0, pages.SelectedIndex);
            Assert.True(Find<TextBox>("ApiAlias").IsEffectivelyVisible);
            Click("AddModel");
            Click("EditApi_1");
            Find<TextBox>("ApiAlias").Text = "Studio 4×";
            Find<TextBox>("ApiId").Text = "studio/detail-4x";
            Find<ComboBox>("ApiRole").SelectedIndex = 2;
            Shot("31-edit-api");
            Click("AddModel");
            Click("Apply_API");
            Assert.Equal(1, pages.SelectedIndex);
            Pump();
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Studio 4×");
            Shot("32-updated-api");
            pages.SelectedIndex = 0;
            Click("Connect_API");
            var promptEnabled = Find<CheckBox>("EnablePromptApi");
            Assert.True(promptEnabled.IsChecked);
            promptEnabled.IsChecked = false;
            Click("Apply_API");
            pages.SelectedIndex = 2;
            Pump();
            Assert.NotEqual(0, Find<ComboBox>("TextEnhancerRoute").SelectedIndex);
            Click("ClosePreview");
            view = wizard;
            for (var i = 0; i < 5; i++) Click("Back");
            Click("Start_api");
            var promptSwitch = Find<ToggleButton>("EnablePromptApi");
            Assert.False(promptSwitch.IsChecked);
            Shot("55-api-images");
            Assert.False(Find<TextBox>("TextApiFormat").IsEffectivelyVisible);
            promptSwitch.IsChecked = true;
            Shot("35-api-start");
            AssertFormatAlignment();
            Find<ComboBox>("ApiFormat").SelectedIndex = 2;
            Shot("45-gemini");
            Find<ComboBox>("ApiFormat").SelectedIndex = 1;
            Shot("46-gpt");
            Find<ComboBox>("ApiFormat").SelectedIndex = 0;
            Shot("api-catalog");
            Click("AddById");
            Shot("19-api");
            Find<TextBox>("ApiId").Text = "studio/image-v2";
            Click("AddModel");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("studio/image-v2") == true);
            Click("Back");
            Click("Start_cli");
            Shot("20-codex");
            Click("Back");
            Click("Start_comfy");
            Click("Tab_cloud");
            Shot("21-cloud");
            Click("Back");
            Click("Start_none");
            Click("Next");
            Shot("22-no-ai");
            Click("Edit_local");
            Click("Next");
            Click("Settings");
            view = Assert.Single(wizard.OwnedWindows);
            Pump();
            var localPages = Assert.Single(view.GetVisualDescendants().OfType<StudioSettingsPages>());
            localPages.SelectedIndex = 1;
            Pump();
            Assert.False(Find<Button>("Tab_ComfyUI").IsEnabled);
            Click("ClosePreview");
        }
        finally { wizard.Close(); }
    }
}
#endif
