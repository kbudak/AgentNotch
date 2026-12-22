using AgentNotch.App.UI;
using Xunit;

namespace AgentNotch.Tests;

public sealed class OverlayHealthTests
{
    private static OverlayHealthSnapshot Healthy() => new(
        HandleValid: true,
        IsVisible: true,
        IsNativeVisible: true,
        IsNormalState: true,
        IsIconic: false,
        Opacity: 1.0,
        Left: 960,
        Top: 0,
        Width: 640,
        Height: 108,
        PanelVisible: true,
        PanelOpacity: 1.0,
        PanelActualWidth: 248,
        PanelActualHeight: 34,
        HasTopmostStyle: true,
        CloakedState: 0,
        IsOccluded: false,
        HasNativeRect: true,
        NativeLeft: 960,
        NativeTop: 0,
        NativeRight: 1600,
        NativeBottom: 108,
        HasMonitorRect: true,
        MonitorLeft: 0,
        MonitorTop: 0,
        MonitorRight: 2560,
        MonitorBottom: 1440);

    [Fact]
    public void HealthySnapshot_ReturnsNull()
        => Assert.Null(OverlayHealthEvaluator.DetectDrift(Healthy()));

    [Fact]
    public void LostHandle_ReturnsHandleLost()
        => Assert.Equal("handle-lost", OverlayHealthEvaluator.DetectDrift(Healthy() with { HandleValid = false }));

    [Fact]
    public void NativeHiddenWhileWpfVisible_ReturnsHidden()
        => Assert.Equal("hidden", OverlayHealthEvaluator.DetectDrift(Healthy() with { IsNativeVisible = false }));

    [Fact]
    public void MinimizedOrIconic_ReturnsMinimized()
    {
        Assert.Equal("minimized", OverlayHealthEvaluator.DetectDrift(Healthy() with { IsNormalState = false }));
        Assert.Equal("minimized", OverlayHealthEvaluator.DetectDrift(Healthy() with { IsIconic = true }));
    }

    [Fact]
    public void ZeroOpacity_ReturnsOpacity()
        => Assert.Equal("opacity", OverlayHealthEvaluator.DetectDrift(Healthy() with { Opacity = 0 }));

    [Fact]
    public void CollapsedWindowOrPanelSize_IsDetected()
    {
        Assert.Equal("size-collapsed", OverlayHealthEvaluator.DetectDrift(Healthy() with { Width = 0 }));
        Assert.Equal("size-collapsed", OverlayHealthEvaluator.DetectDrift(Healthy() with { NativeRight = 960 }));
        Assert.Equal("panel-collapsed", OverlayHealthEvaluator.DetectDrift(Healthy() with { PanelActualWidth = 0 }));
        Assert.Equal("panel-collapsed", OverlayHealthEvaluator.DetectDrift(Healthy() with { PanelVisible = false }));
    }

    [Fact]
    public void OffScreenOrDisplacedTop_ReturnsOffScreen()
    {
        // Stranded at -32000 after display disconnect / minimize
        Assert.Equal("off-screen", OverlayHealthEvaluator.DetectDrift(
            Healthy() with { NativeLeft = -32000, NativeTop = -32000, NativeRight = -31360, NativeBottom = -31892 }));

        // Stranded past right edge after secondary monitor unplug
        Assert.Equal("off-screen", OverlayHealthEvaluator.DetectDrift(
            Healthy() with { NativeLeft = 2600, NativeRight = 3240 }));

        // Pushed down away from top edge
        Assert.Equal("off-screen", OverlayHealthEvaluator.DetectDrift(
            Healthy() with { NativeTop = 200, NativeBottom = 308 }));
    }

    [Fact]
    public void VirtualDesktopCloaking_ReturnsCloaked()
        => Assert.Equal("cloaked", OverlayHealthEvaluator.DetectDrift(Healthy() with { CloakedState = 2 }));

    [Fact]
    public void LostTopmostStyle_ReturnsLostTopmost()
        => Assert.Equal("lost-topmost", OverlayHealthEvaluator.DetectDrift(Healthy() with { HasTopmostStyle = false }));

    [Fact]
    public void BuriedInZOrderWhileStillTopmost_ReturnsZOrderOccluded()
        => Assert.Equal("zorder-occluded", OverlayHealthEvaluator.DetectDrift(Healthy() with { IsOccluded = true }));
}
