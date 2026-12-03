using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Interop;
using AgentNotch.App.ViewModels;

namespace AgentNotch.App.UI;

/// <summary>
/// System-wide hotkeys for resolving the active prompt. Because the overlay is
/// WS_EX_NOACTIVATE it never receives keyboard input, so Ctrl+Y / Ctrl+N /
/// Ctrl+1..9 are registered globally — but ONLY while a prompt is pending, and
/// unregistered the instant the queue empties.
///
/// Ctrl+Y is routed through <see cref="AllowHotkeyController"/>, which latches on
/// the first physical keydown, ignores repeats until Y is physically released, and
/// pins ONLY the card actually displayed and settled on screen at keydown.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    // Stable ids (arbitrary but unique within the process).
    private const int IdAllow = 0xB100;      // Ctrl+Y
    private const int IdDenyOrPass = 0xB101; // Ctrl+N
    private const int IdDigit1 = 0xB110;     // Ctrl+1 .. Ctrl+9 → IdDigit1..IdDigit1+8

    private const uint VkY = 0x59;
    private const uint VkN = 0x4E;
    private const uint Vk1 = 0x31;

    private readonly Window _host;
    private readonly MainViewModel _vm;
    private readonly AllowHotkeyController _allowController;
    private readonly DispatcherTimer _keyReleasePollTimer;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _allowRegistered;
    private bool _denyRegistered;
    private int _digitCountRegistered;
    private bool _rawKeyboardRegistered;
    private bool _disposed;

    public HotkeyManager(Window host, MainViewModel vm)
    {
        _host = host;
        _vm = vm;
        _allowController = new AllowHotkeyController(vm);
        _keyReleasePollTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        _keyReleasePollTimer.Tick += OnKeyReleasePollTick;

        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.PresentationChanged += OnPresentationChanged;

        if (new WindowInteropHelper(host).Handle != IntPtr.Zero) Attach();
        else host.SourceInitialized += OnHostSourceInitialized;
    }

    internal AllowHotkeyController AllowController => _allowController;

    private void OnHostSourceInitialized(object? sender, EventArgs e) => Attach();

    private void Attach()
    {
        try
        {
            _hwnd = new WindowInteropHelper(_host).Handle;
            _source = HwndSource.FromHwnd(_hwnd);
            _source?.AddHook(WndProc);
            Update();
        }
        catch (Exception ex)
        {
            AppLog.Write("hotkeys attach: " + ex.Message);
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null
            or nameof(MainViewModel.ActivePrompt)
            or nameof(MainViewModel.IsExpanded))
        {
            Update();
        }
    }

    private void OnPresentationChanged(PromptPresentationSnapshot snapshot) => Update();

    /// <summary>
    /// Incrementally reconciles registered hotkeys. Crucially, Permission A → Permission B
    /// keeps Ctrl+Y registered continuously instead of unregistering/re-registering it,
    /// which would reset Windows' MOD_NOREPEAT latch while the user still holds Ctrl+Y.
    /// </summary>
    private void Update()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        var active = _vm.ActivePrompt;
        var presented = _vm.PresentedPrompt;

        bool wantAllow = false;
        bool wantDeny = false;
        int wantDigits = 0;

        if (presented.IsPanelVisible && !presented.IsTransitioning && presented.DisplayedPrompt is { } displayed)
        {
            if (displayed.Kind == PromptKind.Permission)
            {
                wantAllow = true;
                wantDeny = true;
            }
            else
            {
                wantDeny = true;
                wantDigits = Math.Min(9, displayed.Options.Count);
            }
        }
        else if (active is not null)
        {
            if (active.Kind == PromptKind.Permission)
            {
                // Keep Ctrl+Y registered while opening or swapping between permission cards so
                // RegisterHotKey does not churn and reset MOD_NOREPEAT; AllowHotkeyController
                // still blocks approval until a permission card is visibly settled.
                wantAllow = _vm.IsExpanded || presented.IsPanelVisible || presented.IsTransitioning;
                wantDeny = true;
            }
            else
            {
                wantDeny = true;
                wantDigits = Math.Min(9, active.Options.Count);
            }
        }

        uint mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_NOREPEAT;

        if (wantAllow && !_allowRegistered)
            _allowRegistered = Register(IdAllow, mods, VkY);
        else if (!wantAllow && _allowRegistered)
        {
            Unregister(IdAllow);
            _allowRegistered = false;
        }

        if (wantDeny && !_denyRegistered)
            _denyRegistered = Register(IdDenyOrPass, mods, VkN);
        else if (!wantDeny && _denyRegistered)
        {
            Unregister(IdDenyOrPass);
            _denyRegistered = false;
        }

        if (wantDigits != _digitCountRegistered)
        {
            for (int i = wantDigits; i < _digitCountRegistered; i++)
                Unregister(IdDigit1 + i);
            for (int i = _digitCountRegistered; i < wantDigits; i++)
                Register(IdDigit1 + i, mods, Vk1 + (uint)i);
            _digitCountRegistered = wantDigits;
        }

        SyncRawKeyboardRegistration();
    }

    private void SyncRawKeyboardRegistration()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        bool wantRaw = _allowRegistered || _allowController.IsKeyLatched;
        if (wantRaw == _rawKeyboardRegistered) return;

        try
        {
            var devices = new[]
            {
                new NativeMethods.RAWINPUTDEVICE
                {
                    UsagePage = NativeMethods.HID_USAGE_PAGE_GENERIC,
                    Usage = NativeMethods.HID_USAGE_GENERIC_KEYBOARD,
                    Flags = wantRaw ? NativeMethods.RIDEV_INPUTSINK : NativeMethods.RIDEV_REMOVE,
                    Target = wantRaw ? _hwnd : IntPtr.Zero,
                },
            };
            if (NativeMethods.RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>()))
                _rawKeyboardRegistered = wantRaw;
        }
        catch (Exception ex)
        {
            AppLog.Write("hotkey raw input: " + ex.Message);
        }
    }

    private void StartKeyReleaseTracking()
    {
        SyncRawKeyboardRegistration();
        if (_allowController.IsKeyLatched && !_keyReleasePollTimer.IsEnabled)
            _keyReleasePollTimer.Start();
    }

    private void OnKeyReleasePollTick(object? sender, EventArgs e)
    {
        if (_disposed || !_allowController.IsKeyLatched)
        {
            _keyReleasePollTimer.Stop();
            return;
        }

        try
        {
            bool yDown = (NativeMethods.GetAsyncKeyState((int)VkY) & 0x8000) != 0;
            if (!yDown)
                OnAllowKeyReleased();
        }
        catch
        {
            // Keep raw-input path active.
        }
    }

    private void OnAllowKeyReleased()
    {
        _allowController.OnAllowKeyUp();
        _keyReleasePollTimer.Stop();
        SyncRawKeyboardRegistration();
    }

    private bool Register(int id, uint mods, uint vk)
    {
        try
        {
            if (NativeMethods.RegisterHotKey(_hwnd, id, mods, vk))
                return true;
            AppLog.Write($"hotkey register failed: id=0x{id:X} vk=0x{vk:X}");
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Write("hotkey register: " + ex.Message);
            return false;
        }
    }

    private void Unregister(int id)
    {
        if (_hwnd == IntPtr.Zero) return;
        try { NativeMethods.UnregisterHotKey(_hwnd, id); }
        catch (Exception ex) { AppLog.Write("hotkey unregister: " + ex.Message); }
    }

    private void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            NativeMethods.UnregisterHotKey(_hwnd, IdAllow);
            NativeMethods.UnregisterHotKey(_hwnd, IdDenyOrPass);
            for (int i = 0; i < 9; i++)
                NativeMethods.UnregisterHotKey(_hwnd, IdDigit1 + i);
        }
        catch (Exception ex)
        {
            AppLog.Write("hotkey unregister: " + ex.Message);
        }
        _allowRegistered = false;
        _denyRegistered = false;
        _digitCountRegistered = 0;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;

        if (msg == NativeMethods.WM_INPUT)
        {
            try
            {
                if (_allowController.IsKeyLatched)
                {
                    uint size = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTKEYBOARD>();
                    uint headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
                    uint result = NativeMethods.GetRawInputData(
                        lParam,
                        NativeMethods.RID_INPUT,
                        out NativeMethods.RAWINPUTKEYBOARD raw,
                        ref size,
                        headerSize);
                    if (result != uint.MaxValue
                        && raw.Header.Type == NativeMethods.RIM_TYPEKEYBOARD
                        && raw.Keyboard.VKey == VkY
                        && (raw.Keyboard.Flags & NativeMethods.RI_KEY_BREAK) != 0)
                    {
                        OnAllowKeyReleased();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("hotkey raw input dispatch: " + ex.Message);
            }
            return IntPtr.Zero;
        }

        if (msg == NativeMethods.WM_HOTKEY)
        {
            try
            {
                int id = wParam.ToInt32();
                if (id == IdAllow)
                {
                    handled = true;
                    _ = _allowController.OnAllowKeyDown(isRepeat: false);
                    StartKeyReleaseTracking();
                }
                else
                {
                    var prompt = _vm.ActivePrompt;
                    if (prompt is not null)
                    {
                        if (id == IdDenyOrPass)
                        {
                            handled = true;
                            if (prompt.Kind == PromptKind.Permission) _vm.DenyActive();
                            else _vm.PassActive();
                        }
                        else if (id >= IdDigit1 && id < IdDigit1 + 9)
                        {
                            handled = true;
                            _vm.ChooseOption(id - IdDigit1);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("hotkey dispatch: " + ex);
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _keyReleasePollTimer.Stop(); } catch { }
        try { _vm.PropertyChanged -= OnVmPropertyChanged; } catch { }
        try { _vm.PresentationChanged -= OnPresentationChanged; } catch { }
        try { _host.SourceInitialized -= OnHostSourceInitialized; } catch { }
        try
        {
            if (_rawKeyboardRegistered)
            {
                var remove = new[]
                {
                    new NativeMethods.RAWINPUTDEVICE
                    {
                        UsagePage = NativeMethods.HID_USAGE_PAGE_GENERIC,
                        Usage = NativeMethods.HID_USAGE_GENERIC_KEYBOARD,
                        Flags = NativeMethods.RIDEV_REMOVE,
                        Target = IntPtr.Zero,
                    },
                };
                NativeMethods.RegisterRawInputDevices(remove, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
                _rawKeyboardRegistered = false;
            }
        }
        catch { }
        try { UnregisterAll(); } catch { }
        try { _source?.RemoveHook(WndProc); } catch { }
    }
}
