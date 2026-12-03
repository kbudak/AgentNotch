using AgentNotch.App.Ipc;
using AgentNotch.App.ViewModels;

namespace AgentNotch.App.UI;

/// <summary>
/// Pure, deterministic state machine for Ctrl+Y (Allow).
///
/// Rules enforced here:
///  * One physical keydown produces at most one allow attempt; key-repeat events
///    and any follow-up keydowns before Y is physically released are ignored.
///  * The target is pinned strictly from the card visibly displayed and settled on
///    screen at the initial keydown — never from the FIFO queue head, selected
///    session, or latest-arriving prompt.
///  * If the panel is closed, transitioning, showing a question card, or showing
///    a request without an identity-bound adapter, nothing is approved.
/// </summary>
public sealed class AllowHotkeyController
{
    private readonly MainViewModel _vm;
    private bool _keyLatched;

    public AllowHotkeyController(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
    }

    /// <summary>True from first physical Y keydown until Y keyup is observed.</summary>
    public bool IsKeyLatched => _keyLatched;

    /// <summary>
    /// Handles a Ctrl+Y keydown. Returns the in-flight approval task when a
    /// displayed, settled, identity-bound permission card was pinned and dispatched;
    /// otherwise null.
    /// </summary>
    public Task<DecisionResult>? OnAllowKeyDown(bool isRepeat = false)
    {
        if (isRepeat || _keyLatched)
            return null;

        // Latch on the very first physical press even if nothing is currently approvable,
        // so holding Ctrl+Y across a transition or card arrival never fires a repeat approval.
        _keyLatched = true;

        PromptViewModel? displayed = _vm.PresentedPrompt.ApprovablePermissionPrompt;
        if (displayed is null)
            return null;

        if (!displayed.CanApproveByShortcut)
            return null;

        // Pin full target identity at keydown and never re-read queue head / ActivePrompt.
        ApprovalTarget pinnedTarget = displayed.Target;
        return _vm.TryAllowTargetAsync(pinnedTarget);
    }

    /// <summary>Clears the physical-key latch when Y is released.</summary>
    public void OnAllowKeyUp()
    {
        _keyLatched = false;
    }
}
