namespace Pane.Hosting;

public sealed partial class GlassPanel
{
    internal bool SetCaptureExclusion(bool exclude) => windows.SetCaptureExclusion(exclude);
}
