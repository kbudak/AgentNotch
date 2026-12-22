using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Interop;
using AgentNotch.App.Jump;
using AgentNotch.App.ViewModels;
using Microsoft.Win32;

namespace AgentNotch.App.UI;

/// <summary>
/// The frameless, non-activating, always-on-top notch window.
///
/// The transparent window resizes at the ends of the panel morph. The panel
/// opens "dynamic island"-style: the curtain (RevealHost.Height) and the panel
/// width animate together while the content slides down and fades in — the
/// content is never scaled, so text keeps its shape. All animations are
/// To-only, which makes quick hover in/out reversals continue from the
/// current value instead of jumping.
/// </summary>
public partial class OverlayWindow
{
    // Geometry is per theme. The island is a 248px pill that opens to a 576px
    // capsule; the console is a status LINE that fits its own text and opens to the
    // handoff's 812px panel, which needs a wider surface to sit in.
    private const double IslandCollapsedWidth = 248; // matches OverlayWindow.xaml NotchPanel.Width
    private const double MinimalCollapsedWidth = 156;
    private const double AtelierCollapsedWidth = 216;
    private const double IslandExpandedWidth = 576;  // 560 content + 8+8 panel padding
    private const double AtelierExpandedWidth = 622; // 620 content + 1+1 border
    private const double ConsoleExpandedWidth = 700; // 700 content, no panel padding
    private const double IslandWindowWidth = 640;
    private const double AtelierWindowWidth = 690;
    private const double MinimalCompactWindowWidth = 216; // panel + shadow gutters
    private const double ConsoleWindowWidth = 780;   // 700 + the 28+28 shadow margins, rounded up

    // AllowsTransparency makes this a layered window: WPF hands the ENTIRE window
    // surface to UpdateLayeredWindow on every frame, so cost scales with the
    // window's AREA, not with what actually changed — during an open/close that is
    // a full-surface CPU blit per frame, which is what made the morph stutter. So
    // the surface is sized to the content it is about to hold rather than to a
    // worst case, and it is still only ever resized at the ends, never mid-flight.
    private const double MaxWindowHeight = 800;
    // Space outside the curtain: the header, scene, panel border and shadow gutter.
    private double WindowChrome => IsConsole ? 44
        : IsAtelier ? 44
        : IsMinimal ? BuddyScene.OpenHeight + MinimalHeaderHeight + 34 + MinimalToastHeight
        : 104;
    private const double IslandCollapsedHeight = 108; // pill (34) + room for the drop shadow
    private const double MinimalCollapsedHeight = 76;
    private const double AtelierCollapsedHeight = 84;
    private const double MinimalHeaderHeight = 25; // 18 gear + 7 top margin
    private const double ConsoleCollapsedHeight = 80; // the line is only 26 tall

    private MainViewModel? _vm;
    private string? _layoutTheme;
    private double _revealTarget;
    private int _revealRevision;
    private bool _open;
    private bool _opening;               // suppress content-driven re-targeting mid-open
    private bool _animatingCurtain;      // true while curtain height animation is in flight
    private bool _cardTransitioning;     // true while ActivePrompt visual swap is settling
    private int _cardTransitionRevision;
    private PromptViewModel? _committedPrompt;
    private double _consoleLineWidth = 240; // the collapsed line's natural width, for a smooth close
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private uint _taskbarCreatedMsg;
    private readonly DispatcherTimer _healthTimer;
    private bool _suppressShowRecovery;
    private int _recoveryRevision;
    private long _lastPosRecoveryMs;
    private DateTime _lastOccludedRecoveryUtc = DateTime.MinValue;
    private DateTime _lastCloakedRecoveryUtc = DateTime.MinValue;

    /// <summary>Only set true by App.OnExit — blocks accidental Alt+F4 / WM_CLOSE from stranding the app invisible.</summary>
    public bool AllowClose { get; set; }

    /// <summary>True while this window still has a valid live HWND and WPF PresentationSource.</summary>
    public bool IsHandleHealthy =>
        !AllowClose
        && PresentationSource.FromVisual(this) is not null
        && (_hwnd == IntPtr.Zero || NativeMethods.IsWindow(_hwnd));

    /// <summary>Fired when explorer.exe restarts so the tray icon can be re-registered.</summary>
    public event Action? TaskbarRecreated;

    /// <summary>Fired when the Win32 HWND or WPF PresentationSource is lost and the overlay must be recreated.</summary>
    public event Action<string>? SurfaceLost;

    private bool IsConsole => ThemeManager.Normalize(_vm?.Theme) == ThemeManager.Console;
    private bool IsMinimal => ThemeManager.Normalize(_vm?.Theme) == ThemeManager.Minimal;
    private bool IsAtelier => ThemeManager.Normalize(_vm?.Theme) == ThemeManager.Atelier;
    private bool AnimatePanel => !IsMinimal || SystemParameters.ClientAreaAnimation;
    private double ExpandedWindowWidth => IsConsole ? ConsoleWindowWidth : IsAtelier ? AtelierWindowWidth : IslandWindowWidth;
    private double ExpandedPanelWidth => IsConsole ? ConsoleExpandedWidth : IsAtelier ? AtelierExpandedWidth : IslandExpandedWidth;

    /// <summary>
    /// Collapsed width. The island pill is a fixed 248 and morphs; the console line
    /// is "as wide as its own text and marks", which no animation target can know
    /// ahead of time — NaN hands that width back to layout.
    /// </summary>
    private double CollapsedPanelWidth => IsConsole ? double.NaN
        : IsMinimal ? MinimalCollapsedWidth
        : IsAtelier ? AtelierCollapsedWidth
        : IslandCollapsedWidth;

    private double CollapsedWindowHeight => IsConsole ? ConsoleCollapsedHeight
        : IsAtelier ? AtelierCollapsedHeight
        : IsMinimal ? MinimalCollapsedHeight + MinimalToastHeight
        : IslandCollapsedHeight;
    private double MinimalToastHeight => _vm?.HasToast == true ? 30 : 0;

    public OverlayWindow()
    {
        InitializeComponent();

        Loaded += (_, _) => ApplyThemeGeometry();
        MouseEnter += (_, _) => _vm?.SetHover(true);
        MouseLeave += (_, _) => _vm?.SetHover(false);
        DataContextChanged += OnDataContextChanged;
        ExpandedContent.SizeChanged += OnContentSizeChanged;
        ConsoleLine.SizeChanged += (_, e) =>
        {
            if (double.IsNaN(NotchPanel.Width) && e.NewSize.Width > 1)
                _consoleLineWidth = Math.Ceiling(e.NewSize.Width);
        };

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        StateChanged += OnStateChanged;
        IsVisibleChanged += (_, _) => PublishPresentation();

        // Lightweight self-healing watchdog: DWM restarts, Win+D, fullscreen transitions,
        // virtual desktop cloaking, or monitor sleep/wake can bury, cloak, move off-screen,
        // or blank out a layered WPF overlay without firing DisplaySettingsChanged.
        _healthTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _healthTimer.Tick += (_, _) => VerifyOverlayHealth();
        _healthTimer.Start();

        Closed += (_, _) =>
        {
            _healthTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            StateChanged -= OnStateChanged;
            try { _hwndSource?.RemoveHook(WndProc); } catch { }
            _hwndSource = null;
            _vm?.UpdatePresentation(false, false, null);
            if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            AppLog.Write("overlay: blocked unexpected window close");
            EnsureVisibleAndTopmost("blocked-close");
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            Focusable = false;
            _hwnd = new WindowInteropHelper(this).Handle;
            _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);
            NativeMethods.MakeOverlay(_hwnd);
        }
        catch (Exception ex)
        {
            AppLog.Write("overlay MakeOverlay: " + ex.Message);
        }
        Recenter();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_DISPLAYCHANGE || msg == NativeMethods.WM_DPICHANGED)
        {
            ScheduleRecovery("display-change", multiStage: true, refreshSurface: true);
        }
        else if (msg == NativeMethods.WM_DWMCOMPOSITIONCHANGED)
        {
            ScheduleRecovery("dwm-changed", multiStage: true, refreshSurface: true);
        }
        else if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            ScheduleRecovery("taskbar-recreated", multiStage: true, refreshSurface: true);
            try { TaskbarRecreated?.Invoke(); } catch { }
        }
        else if (msg == NativeMethods.WM_SHOWWINDOW && wParam == IntPtr.Zero && !_suppressShowRecovery && !AllowClose && IsLoaded)
        {
            ScheduleRecovery("unexpected-hide", multiStage: false, refreshSurface: false);
        }
        else if (msg == NativeMethods.WM_WINDOWPOSCHANGED && !_suppressShowRecovery && !AllowClose && IsLoaded && _hwnd != IntPtr.Zero)
        {
            long now = Environment.TickCount64;
            if (now - _lastPosRecoveryMs >= 250
                && (!NativeMethods.HasTopmostStyle(_hwnd) || !NativeMethods.IsWindowVisible(_hwnd) || NativeMethods.IsIconic(_hwnd)))
            {
                _lastPosRecoveryMs = now;
                ScheduleRecovery("pos-demoted", multiStage: false, refreshSurface: false);
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Brings the notch back if hidden, minimized, cloaked, off-screen, blanked, or knocked out of topmost Z-order.</summary>
    public void EnsureVisibleAndTopmost(string? reason = null, bool forceSurfaceRefresh = false)
    {
        try
        {
            if (AllowClose) return;

            if (IsLoaded && (PresentationSource.FromVisual(this) is null || (_hwnd != IntPtr.Zero && !NativeMethods.IsWindow(_hwnd))))
            {
                AppLog.Write($"overlay: handle/source lost ({reason ?? "check"}) — requesting recreate");
                try { SurfaceLost?.Invoke(reason ?? "handle-lost"); } catch { }
                return;
            }

            if (WindowState != WindowState.Normal)
                WindowState = WindowState.Normal;
            if (!IsVisible)
                Show();
            if (Opacity < 1)
                Opacity = 1;
            if (NotchPanel.Visibility != Visibility.Visible)
                NotchPanel.Visibility = Visibility.Visible;
            if (NotchPanel.Opacity < 1)
                NotchPanel.Opacity = 1;

            // Repair collapsed/corrupted geometry (e.g. interrupted animation or stale DPI resize).
            if (IsLoaded && (!double.IsFinite(Width) || !double.IsFinite(Height)
                             || Width < 80 || Height < 30
                             || NotchPanel.ActualWidth < 40 || NotchPanel.ActualHeight < 16))
            {
                ApplyThemeGeometry();
            }

            Topmost = true;
            Recenter();

            if (_hwnd != IntPtr.Zero)
            {
                if (forceSurfaceRefresh)
                {
                    // Avoid visible blink if the user is actively hovering/reading the open panel,
                    // unless recovery was explicitly triggered for cloaking/user-request/display-reset.
                    bool bounce = !_open || reason is "tray-click" or "tray-menu" or "tray-double-click"
                                  or "second-instance" or "cloaked" or "display-change" or "dwm-changed" or "power-resume";
                    if (bounce)
                    {
                        _suppressShowRecovery = true;
                        try { NativeMethods.BounceLayeredVisibility(_hwnd); }
                        finally { _suppressShowRecovery = false; }
                    }
                    else
                    {
                        NativeMethods.MakeOverlay(_hwnd, forceZOrderReset: true);
                    }
                    InvalidateVisual();
                    UpdateLayout();
                }
                else
                {
                    NativeMethods.MakeOverlay(_hwnd, forceZOrderReset: true);
                }
            }

            if (!string.IsNullOrEmpty(reason))
                AppLog.Write($"overlay: restored ({reason})");
        }
        catch (Exception ex)
        {
            AppLog.Write("overlay restore failed: " + ex.Message);
        }
    }

    private void VerifyOverlayHealth()
    {
        try
        {
            if (AllowClose || !IsLoaded) return;

            bool handleValid = PresentationSource.FromVisual(this) is not null
                               && (_hwnd == IntPtr.Zero || NativeMethods.IsWindow(_hwnd));
            bool nativeVisible = _hwnd == IntPtr.Zero || NativeMethods.IsWindowVisible(_hwnd);
            bool iconic = _hwnd != IntPtr.Zero && NativeMethods.IsIconic(_hwnd);
            bool hasTopmost = _hwnd == IntPtr.Zero || NativeMethods.HasTopmostStyle(_hwnd);
            int cloaked = _hwnd != IntPtr.Zero ? NativeMethods.GetCloakedState(_hwnd) : 0;
            NativeMethods.RECT nativeRect = default;
            bool hasNativeRect = _hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out nativeRect);
            bool hasMonRect = NativeMethods.TryGetPrimaryMonitorRect(out var monRect);
            bool occluded = _hwnd != IntPtr.Zero && nativeVisible && !iconic && cloaked == 0
                            && NativeMethods.IsOccludedInZOrder(_hwnd);

            var snapshot = new OverlayHealthSnapshot(
                HandleValid: handleValid,
                IsVisible: IsVisible,
                IsNativeVisible: nativeVisible,
                IsNormalState: WindowState == WindowState.Normal,
                IsIconic: iconic,
                Opacity: Opacity,
                Left: Left,
                Top: Top,
                Width: Width,
                Height: Height,
                PanelVisible: NotchPanel.Visibility == Visibility.Visible,
                PanelOpacity: NotchPanel.Opacity,
                PanelActualWidth: NotchPanel.ActualWidth,
                PanelActualHeight: NotchPanel.ActualHeight,
                HasTopmostStyle: hasTopmost,
                CloakedState: cloaked,
                IsOccluded: occluded,
                HasNativeRect: hasNativeRect,
                NativeLeft: nativeRect.Left,
                NativeTop: nativeRect.Top,
                NativeRight: nativeRect.Right,
                NativeBottom: nativeRect.Bottom,
                HasMonitorRect: hasMonRect,
                MonitorLeft: monRect.Left,
                MonitorTop: monRect.Top,
                MonitorRight: monRect.Right,
                MonitorBottom: monRect.Bottom);

            var drift = OverlayHealthEvaluator.DetectDrift(snapshot);
            if (drift is null)
            {
                _lastOccludedRecoveryUtc = DateTime.MinValue;
                _lastCloakedRecoveryUtc = DateTime.MinValue;
                return;
            }

            if (drift == "handle-lost")
            {
                AppLog.Write("overlay: health check detected lost handle/source — requesting recreate");
                try { SurfaceLost?.Invoke("health-handle-lost"); } catch { }
                return;
            }

            var nowUtc = DateTime.UtcNow;
            if (drift == "zorder-occluded")
            {
                // Rate-limit repeated Z-order bounces against exclusive fullscreen games so we
                // never fight DirectX every 3s, while still recovering on the very first tick
                // whenever occlusion begins or after fullscreen exits.
                if (nowUtc - _lastOccludedRecoveryUtc < TimeSpan.FromSeconds(12)) return;
                _lastOccludedRecoveryUtc = nowUtc;
                EnsureVisibleAndTopmost("health-zorder-occluded", forceSurfaceRefresh: false);
                return;
            }

            if (drift == "cloaked")
            {
                if (nowUtc - _lastCloakedRecoveryUtc < TimeSpan.FromSeconds(12)) return;
                _lastCloakedRecoveryUtc = nowUtc;
                EnsureVisibleAndTopmost("cloaked", forceSurfaceRefresh: true);
                return;
            }

            bool needSurfaceRefresh = drift is "off-screen" or "hidden" or "minimized" or "panel-collapsed" or "size-collapsed";
            EnsureVisibleAndTopmost("health-" + drift, forceSurfaceRefresh: needSurfaceRefresh);
        }
        catch (Exception ex)
        {
            AppLog.Write("overlay health check: " + ex.Message);
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        PublishPresentation();
        if (!AllowClose && WindowState != WindowState.Normal)
            EnsureVisibleAndTopmost("state-changed", forceSurfaceRefresh: true);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            ScheduleRecovery("power-resume", multiStage: true, refreshSurface: true);
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock
            or SessionSwitchReason.ConsoleConnect
            or SessionSwitchReason.RemoteConnect)
            ScheduleRecovery("session-" + e.Reason, multiStage: true, refreshSurface: true);
    }

    private void ScheduleRecovery(string reason, bool multiStage = false, bool refreshSurface = false)
    {
        try
        {
            if (AllowClose) return;
            int rev = ++_recoveryRevision;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => EnsureVisibleAndTopmost(reason, refreshSurface));

            if (!multiStage) return;

            // Display/sleep/DWM transitions on Windows 10/11 often settle 500–2000ms AFTER
            // the initial WM_DISPLAYCHANGE / PowerResume message. Re-assert geometry, Z-order,
            // and layered surface commit once Windows finishes re-initializing the desktop.
            foreach (var delayMs in new[] { 650, 2000 })
            {
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (AllowClose || rev != _recoveryRevision) return;
                    try
                    {
                        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
                        {
                            if (AllowClose || rev != _recoveryRevision) return;
                            EnsureVisibleAndTopmost(reason + $"+{delayMs}ms", forceSurfaceRefresh: refreshSurface && delayMs == 650);
                        });
                    }
                    catch { }
                }, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("overlay schedule recovery: " + ex.Message);
        }
    }

    // ------------------------------------------------------------ view-model

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
        SyncExpansion();
        if (IsLoaded) ApplyThemeGeometry();
        Recenter(); // apply the saved notch position now the view model is available
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsExpanded))
            SyncExpansion();
        else if (e.PropertyName == nameof(MainViewModel.Position))
            Recenter();
        else if (e.PropertyName == nameof(MainViewModel.Theme) && IsLoaded
                 && _layoutTheme != ThemeManager.Normalize(_vm?.Theme))
            ApplyThemeGeometry();
        else if (e.PropertyName == nameof(MainViewModel.HasToast) && IsMinimal && IsLoaded)
        {
            if (_open)
                Height = OpenWindowHeight(Math.Max(RevealHost.Height, _revealTarget));
            else if (RevealHost.Visibility == Visibility.Collapsed)
                Height = CollapsedWindowHeight;
        }
        else if (e.PropertyName == nameof(MainViewModel.ActivePrompt))
        {
            if (_vm?.ActivePrompt is not null)
                EnsureVisibleAndTopmost("prompt-arrived");
            if (_open && IsLoaded)
                ScheduleCardSettle();
            else
                PublishPresentation();
        }
    }

    private bool IsWindowSurfaceVisible =>
        IsLoaded && IsVisible && WindowState == WindowState.Normal && Opacity > 0;

    private void PublishPresentation()
    {
        if (_vm is null) return;
        if (!IsWindowSurfaceVisible || !_open || RevealHost.Visibility != Visibility.Visible)
        {
            _committedPrompt = null;
            _vm.UpdatePresentation(isPanelVisible: false, isTransitioning: _opening || _animatingCurtain, displayedPrompt: null);
            return;
        }

        if (_opening || _animatingCurtain || _cardTransitioning)
        {
            _vm.UpdatePresentation(isPanelVisible: true, isTransitioning: true, displayedPrompt: _committedPrompt);
            return;
        }

        _committedPrompt = _vm.ActivePrompt;
        _vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: _committedPrompt);
    }

    private void ScheduleCardSettle()
    {
        int rev = ++_cardTransitionRevision;
        _cardTransitioning = true;
        PublishPresentation();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (rev != _cardTransitionRevision) return;
            _cardTransitioning = false;
            PublishPresentation();
        });
    }

    /// <summary>
    /// Re-sizes the surface and panel for the active layout. Console is 812 wide;
    /// Island and Glass share the 576-wide rounded layout.
    /// </summary>
    private void ApplyThemeGeometry()
    {
        try
        {
            _layoutTheme = ThemeManager.Normalize(_vm?.Theme);
            _revealRevision++;
            _opening = false;
            _animatingCurtain = false;
            SyncHeader(animate: false);
            if (_open)
            {
                Width = ExpandedWindowWidth;
                RevealHost.Visibility = Visibility.Visible;
                NotchPanel.BeginAnimation(WidthProperty, null);
                NotchPanel.Width = ExpandedPanelWidth;
                RevealHost.BeginAnimation(HeightProperty, null);
                _revealTarget = ContentHeight();
                RevealHost.Height = _revealTarget;
                ExpandedContent.BeginAnimation(OpacityProperty, null);
                ExpandedContent.Opacity = 1;
                Height = OpenWindowHeight(_revealTarget);
                ScheduleCardSettle();
            }
            else CompleteClose();
            Recenter();
        }
        catch (Exception ex) { AppLog.Write("overlay theme geometry: " + ex.Message); }
    }

    private void SyncExpansion()
    {
        bool open = _vm?.IsExpanded == true;
        if (open == _open) return;
        _open = open;
        if (!IsLoaded) return; // the Loaded handler animates the initial state
        if (open) AnimateOpen();
        else AnimateClose();
    }

    /// <summary>Content grew or shrank while open (prompt card swapped) — morph the curtain.</summary>
    private void OnContentSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // HEIGHT only. The panel's width animates while opening, and ExpandedContent
        // is centre-aligned, so its arranged width changes every frame — reacting to
        // that re-started the curtain from wherever it had got to, on every frame,
        // and it crawled to 4px instead of opening.
        if (!_open || !IsLoaded || !e.HeightChanged) return;
        double content = ContentHeight();
        if (content == _revealTarget) return;
        int duration = _opening ? (IsMinimal ? BuddyScene.OpenDuration : 240) : 200;
        RevealContent(content, duration);
    }

    private double OpenWindowHeight(double contentHeight) => Math.Min(MaxWindowHeight, Math.Ceiling(contentHeight) + WindowChrome);

    private void RevealContent(double content, int duration)
    {
        _revealTarget = content;
        int revision = ++_revealRevision;
        double wanted = OpenWindowHeight(content);
        if (!AnimatePanel)
        {
            RevealHost.BeginAnimation(HeightProperty, null);
            RevealHost.Height = content;
            Height = wanted;
            _opening = false;
            _animatingCurtain = false;
            ScheduleCardSettle();
            return;
        }
        _animatingCurtain = true;
        PublishPresentation();
        if (wanted > Height) Height = wanted;
        var curtain = new DoubleAnimation(content, TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = IsMinimal ? BuddyScene.MorphEase : Ease.Morph,
        };
        curtain.Completed += (_, _) =>
        {
            if (!_open || revision != _revealRevision) return;
            _opening = false;
            _animatingCurtain = false;
            if (IsMinimal) Height = OpenWindowHeight(content);
            PublishPresentation();
        };
        RevealHost.BeginAnimation(HeightProperty, curtain, HandoffBehavior.SnapshotAndReplace);
    }

    // -------------------------------------------------------------- settings

    private void OnSettingsClick(object sender, RoutedEventArgs e) => _vm?.ToggleSettings();

    private void OnBuddyClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_open || _vm?.LeadSession is not { } session) return;
        try { TerminalJump.FocusSession(session); }
        catch (Exception ex) { AppLog.Write("buddy jump: " + ex.Message); }
    }

    // ------------------------------------------------------------- animation

    private static class Ease
    {
        // The island morph: cubic ease-in-out — smooth in and out but quicker off the
        // mark than a higher-power curve, so it feels fast without snapping.
        public static readonly IEasingFunction Morph = new CubicEase { EasingMode = EasingMode.EaseInOut };
        // Gentle decel for the content fade.
        public static readonly IEasingFunction Out = new SineEase { EasingMode = EasingMode.EaseOut };
    }

    private void SyncHeader(bool animate)
    {
        double target = IsMinimal ? (_open ? MinimalHeaderHeight : 0) : double.NaN;
        if (IsMinimal && animate && AnimatePanel)
        {
            Animate(ExpandedHeader, HeightProperty, target,
                _open ? BuddyScene.OpenDuration : BuddyScene.CloseDuration, BuddyScene.MorphEase);
        }
        else
        {
            ExpandedHeader.BeginAnimation(HeightProperty, null);
            ExpandedHeader.Height = target;
        }
    }

    // Width and height share one duration and one curve, and the content neither
    // travels nor waits — the panel opens as one shape in both axes at once.
    private void AnimateOpen()
    {
        // Pin the width BEFORE anything can lay the panel out again. The collapsed
        // console panel is auto-sized, so the moment the 700-wide body becomes
        // visible any layout pass snaps the panel straight to 700 — and the width
        // animation below then had nothing left to travel. That snap, followed by
        // the curtain, is what read as "widens first, then opens downward".
        if (double.IsNaN(NotchPanel.Width)) NotchPanel.Width = _consoleLineWidth;
        Width = ExpandedWindowWidth;
        Recenter();

        RevealHost.Visibility = Visibility.Visible; // before measuring — a collapsed element measures 0
        ExpandedContent.UpdateLayout();             // ...and a just-shown subtree measures short until it arranges
        double content = ContentHeight();
        int duration = IsMinimal ? BuddyScene.OpenDuration : 240;
        _opening = true;
        _cardTransitioning = false;
        _committedPrompt = null;
        PublishPresentation();
        SyncHeader(animate: true);
        RevealContent(content, duration);

        if (!AnimatePanel)
        {
            NotchPanel.BeginAnimation(WidthProperty, null);
            NotchPanel.Width = ExpandedPanelWidth;
            ExpandedContent.BeginAnimation(OpacityProperty, null);
            ExpandedContent.Opacity = 1;
            return;
        }
        var ease = IsMinimal ? BuddyScene.MorphEase : Ease.Morph;
        Animate(NotchPanel, WidthProperty, ExpandedPanelWidth, duration, ease);
        // No delay and no travel: the panel growing IS the animation, so the content
        // has to already be there as the curtain uncovers it.
        Animate(ExpandedContent, OpacityProperty, 1, IsMinimal ? 175 : 140, Ease.Out);
    }

    private void AnimateClose()
    {
        // Height 0 + ClipToBounds only HIDES the panel — WPF still lays it out and
        // re-rasterizes it every frame, and this is a layered window (software
        // compositing), so the row spinners kept burning CPU while collapsed.
        // Collapsing once the curtain is shut takes the whole subtree out of the
        // render pass; the notch spends nearly all its life in this state.
        _opening = false;
        _animatingCurtain = AnimatePanel;
        _cardTransitioning = false;
        _cardTransitionRevision++;
        _committedPrompt = null;
        PublishPresentation();
        int revision = ++_revealRevision;
        SyncHeader(animate: true);
        if (!AnimatePanel)
        {
            CompleteClose();
            return;
        }

        int duration = IsMinimal ? BuddyScene.CloseDuration : 200;
        var ease = IsMinimal ? BuddyScene.MorphEase : Ease.Morph;
        var height = new DoubleAnimation(0, TimeSpan.FromMilliseconds(duration)) { EasingFunction = ease };
        height.Completed += (_, _) =>
        {
            if (!_open && revision == _revealRevision) CompleteClose();
        };
        RevealHost.BeginAnimation(HeightProperty, height, HandoffBehavior.SnapshotAndReplace);

        Animate(NotchPanel, WidthProperty, IsConsole ? _consoleLineWidth : CollapsedPanelWidth, duration, ease);
        // Fade the content out a touch faster than the shape closes, so it's gone
        // before the panel finishes shrinking (also masks the prompt card unloading).
        Animate(ExpandedContent, OpacityProperty, 0, 110, Ease.Out);
    }

    private void CompleteClose()
    {
        _opening = false;
        _animatingCurtain = false;
        _cardTransitioning = false;
        _committedPrompt = null;
        SyncHeader(animate: false);
        RevealHost.Visibility = Visibility.Collapsed;
        RevealHost.BeginAnimation(HeightProperty, null);
        RevealHost.Height = 0;
        _revealTarget = 0;
        ExpandedContent.BeginAnimation(OpacityProperty, null);
        ExpandedContent.Opacity = 0;
        NotchPanel.BeginAnimation(WidthProperty, null);
        NotchPanel.Width = CollapsedPanelWidth;
        Width = IsMinimal ? MinimalCompactWindowWidth : ExpandedWindowWidth;
        Height = CollapsedWindowHeight;
        Recenter();
        PublishPresentation();
    }

    // Unconstrained: each theme's body carries its own width (island 560, console
    // 812), so the measure must not impose one.
    private double ContentHeight()
    {
        ExpandedContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double h = ExpandedContent.DesiredSize.Height;
        return double.IsFinite(h) && h > 0 ? Math.Ceiling(h) : 0;
    }

    private static void Animate(FrameworkElement target, DependencyProperty property,
                                double to, int ms, IEasingFunction ease, int beginMs = 0)
    {
        var animation = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease,
            BeginTime = TimeSpan.FromMilliseconds(beginMs),
        };
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    // ------------------------------------------------------------- placement

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        ScheduleRecovery("display-settings-changed", multiStage: true, refreshSurface: true);
    }

    private void Recenter()
    {
        try
        {
            double monLeft = 0;
            double monTop = 0;
            double monWidth = SystemParameters.PrimaryScreenWidth;

            // Prefer actual Win32 primary monitor bounds converted through the live DPI
            // matrix — SystemParameters.PrimaryScreenWidth can lag behind display/DPI switches.
            if (NativeMethods.TryGetPrimaryMonitorRect(out var phys))
            {
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget is { } target)
                {
                    var tl = target.TransformFromDevice.Transform(new Point(phys.Left, phys.Top));
                    var br = target.TransformFromDevice.Transform(new Point(phys.Right, phys.Bottom));
                    if (double.IsFinite(tl.X) && double.IsFinite(tl.Y) && double.IsFinite(br.X) && br.X - tl.X >= 200)
                    {
                        monLeft = tl.X;
                        monTop = tl.Y;
                        monWidth = br.X - tl.X;
                    }
                }
            }

            if (!double.IsFinite(monWidth) || monWidth < 200) return;

            double w = double.IsFinite(Width) && Width > 0 ? Width : IslandWindowWidth;
            // The panel is centred inside the fixed-width window, so aligning the
            // window's centre to a fraction of the screen places the pill there.
            double frac = _vm?.Position switch { "left" => 0.20, "right" => 0.80, _ => 0.50 };
            double targetLeft = Math.Round(monLeft + monWidth * frac - w / 2.0);

            // Clamp so the visible pill (inset 28px from window gutters) can never drift off-screen.
            double minLeft = monLeft - 28;
            double maxLeft = monLeft + monWidth - w + 28;
            if (maxLeft >= minLeft)
                targetLeft = Math.Clamp(targetLeft, minLeft, maxLeft);

            Left = targetLeft;
            Top = Math.Round(monTop); // the notch hangs off the top edge, flush with it
        }
        catch (Exception ex)
        {
            AppLog.Write("overlay recenter: " + ex.Message);
        }
    }
}

/// <summary>Snapshot of WPF + Win32 visibility signals checked by the overlay watchdog.</summary>
internal readonly record struct OverlayHealthSnapshot(
    bool HandleValid,
    bool IsVisible,
    bool IsNativeVisible,
    bool IsNormalState,
    bool IsIconic,
    double Opacity,
    double Left,
    double Top,
    double Width,
    double Height,
    bool PanelVisible,
    double PanelOpacity,
    double PanelActualWidth,
    double PanelActualHeight,
    bool HasTopmostStyle,
    int CloakedState,
    bool IsOccluded,
    bool HasNativeRect,
    int NativeLeft,
    int NativeTop,
    int NativeRight,
    int NativeBottom,
    bool HasMonitorRect,
    int MonitorLeft,
    int MonitorTop,
    int MonitorRight,
    int MonitorBottom);

/// <summary>Pure, unit-tested drift classifier for <see cref="OverlayWindow"/>.</summary>
internal static class OverlayHealthEvaluator
{
    public static string? DetectDrift(OverlayHealthSnapshot s)
    {
        if (!s.HandleValid) return "handle-lost";
        if (!s.IsVisible || !s.IsNativeVisible) return "hidden";
        if (!s.IsNormalState || s.IsIconic) return "minimized";
        if (!double.IsFinite(s.Opacity) || s.Opacity < 0.99) return "opacity";
        if (!double.IsFinite(s.Width) || !double.IsFinite(s.Height) || s.Width < 80 || s.Height < 30)
            return "size-collapsed";
        if (!s.PanelVisible || !double.IsFinite(s.PanelOpacity) || s.PanelOpacity < 0.99
            || s.PanelActualWidth < 40 || s.PanelActualHeight < 16)
            return "panel-collapsed";
        if (!double.IsFinite(s.Left) || !double.IsFinite(s.Top))
            return "off-screen";

        if (s.HasNativeRect)
        {
            int nw = s.NativeRight - s.NativeLeft;
            int nh = s.NativeBottom - s.NativeTop;
            if (nw <= 10 || nh <= 10) return "size-collapsed";

            if (s.HasMonitorRect)
            {
                bool horizontallyOff = s.NativeRight <= s.MonitorLeft + 40 || s.NativeLeft >= s.MonitorRight - 40;
                bool verticallyOff = Math.Abs(s.NativeTop - s.MonitorTop) > 16;
                if (horizontallyOff || verticallyOff)
                    return "off-screen";
            }
        }

        if (s.CloakedState != 0) return "cloaked";
        if (!s.HasTopmostStyle) return "lost-topmost";
        if (s.IsOccluded) return "zorder-occluded";
        return null;
    }
}
