using Avalonia.Controls;
using Composa.AI;

namespace Composa.App.Dialogs;

public static partial class AiDialogs
{
    private static Control SceneAdvanced(AiTaskKind task, SceneEditSettings initial, bool paid, Action<SceneEditSettings> changed, bool qwen=false)
    {
        var scene = initial;
        void Update(SceneEditSettings value) { scene = value; changed(value); }
        var fields = new List<(string, Control)>();
        var switches = Ui.Column(7);
        if (task != AiTaskKind.ChangeBackground)
        {
            var mode = Ui.Combo(Enum.GetValues<SceneMatchMode>(), scene.MatchMode,
                value => value switch { SceneMatchMode.LightAndShadows => "Light and shadows", SceneMatchMode.LightOnly => "Light only", _ => "Tone and color · no AI" },
                value => Update(scene with { MatchMode = value }), double.NaN);
            var strength = Ui.SliderField("", scene.Strength * 100, 0, 100, value => Update(scene with { Strength = value / 100 }), 1, "0", double.NaN, reset: 100);
            var reach = Ui.SliderField("", scene.ShadowReach * 100, 10, 200, value => Update(scene with { ShadowReach = value / 100 }), 1, "0", double.NaN, reset: 100);
            var preserve = Ui.Switch("Preserve source detail", scene.PreserveDetails, value => Update(scene with { PreserveDetails = value }));
            var shadows = Ui.Switch("Create a separate shadow layer", scene.AddShadows, value => Update(scene with { AddShadows = value }));
            var angleValue = scene.LightAngle ?? 135;
            var angle = Ui.AngleField("", angleValue, 0, 360, value => { angleValue = value; Update(scene with { LightAngle = value }); }, 180);
            var autoAngle = Ui.Switch("Automatic light direction", scene.LightAngle == null,
                value => Update(scene with { LightAngle = value ? null : angleValue }));
            autoAngle.IsCheckedChanged += (_, _) => angle.IsEnabled = autoAngle.IsChecked != true;
            angle.IsEnabled = scene.LightAngle != null;
            if (task == AiTaskKind.MatchToScene) fields.Add(("Mode", mode));
            fields.Add(("Effect", strength));
            fields.Add(("Direction", angle));
            fields.Add(("Shadow area", reach));
            switches.Children.Add(preserve);
            switches.Children.Add(shadows);
            switches.Children.Add(autoAngle);
        }
        if (!paid && !qwen)
        {
            var harmonize=task is AiTaskKind.Harmonize or AiTaskKind.MatchToScene;
            var denoise=Ui.SliderField("",harmonize?1:scene.Denoise,.1,1,
                value=>Update(scene with {Denoise=value}),.01,"0.00",double.NaN,reset:harmonize?1:.8);
            denoise.IsEnabled=!harmonize;
            fields.Add(("FLUX denoise",denoise));
        }
        var form = GenerationForm(fields);
        var title = task == AiTaskKind.ChangeBackground ? "Background generation" : "Lighting and shadows";
        var heading = Ui.Label(Locale.T(title), weight: Avalonia.Media.FontWeight.SemiBold);
        return switches.Children.Count > 0 ? Ui.Column(12, heading, form, switches) : Ui.Column(12, heading, form);
    }
}
