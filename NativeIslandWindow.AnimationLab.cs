using System.Windows;

namespace DynamicIslandWindows
{
    // Ganchos usados pelo AnimationLab (ativo só com --anim-lab)
    public partial class NativeIslandWindow
    {
        internal void LabOpen() => OpenIsland();
        internal void LabClose() => CloseIsland("AnimationLab");
        internal FrameworkElement LabRoot => (FrameworkElement)Content;
    }
}
