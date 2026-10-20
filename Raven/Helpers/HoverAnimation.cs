using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace Raven.Helpers;

/// <summary>The cards' hover effect: a spring scale to 102.5% and back.</summary>
internal static class HoverAnimation
{
    public static void ScaleUp(object sender, ref SpringVector3NaturalMotionAnimation? animation, Compositor compositor) =>
        Animate(sender, ref animation, compositor, 1.025f);

    public static void ScaleDown(object sender, ref SpringVector3NaturalMotionAnimation? animation, Compositor compositor) =>
        Animate(sender, ref animation, compositor, 1f);

    private static void Animate(
        object sender,
        ref SpringVector3NaturalMotionAnimation? animation,
        Compositor compositor,
        float scale
    )
    {
        animation ??= compositor.CreateSpringVector3Animation();
        animation.Target = "Scale";
        animation.FinalValue = new Vector3(scale);

        if (sender is FrameworkElement element)
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.CenterPoint = new Vector3((float)(element.ActualWidth / 2.0), (float)(element.ActualHeight / 2.0), 1f);
            visual.StartAnimation("Scale", animation);
        }
    }
}
