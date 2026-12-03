using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AgentNotch.App.Ipc;
using AgentNotch.App.Sessions;
using AgentNotch.App.UI;
using AgentNotch.App.ViewModels;
using AgentNotch.Protocol;
using Xunit;

namespace AgentNotch.Tests;

/// <summary>
/// Deterministic regression tests for Ctrl+Y (Allow) target pinning, terminal-close
/// races, FIFO queue separation, key-repeat latching, presentation guards, and stale
/// async responses. Uses fake adapters and TaskCompletionSource barriers — zero sleeps,
/// zero real agent processes.
/// </summary>
public sealed class AllowHotkeyRegressionTests
{
    private sealed record RecordedDecisionCall(ApprovalTarget Target, DecisionBody Decision, DecisionStatus Outcome);

    /// <summary>
    /// Deterministic fake agent adapter with atomic terminal-state checks and optional
    /// per-target async barriers to force exact interleavings without sleeps.
    /// </summary>
    private sealed class FakePermissionAdapter : IPermissionDecisionAdapter
    {
        private readonly object _gate = new();
        private readonly Dictionary<ApprovalTarget, bool> _pending = new();
        private readonly Dictionary<ApprovalTarget, TaskCompletionSource<DecisionResult?>> _barriers = new();
        private readonly Dictionary<ApprovalTarget, TaskCompletionSource> _enteredSignals = new();
        private readonly List<RecordedDecisionCall> _calls = new();

        public FakePermissionAdapter(bool supportsIdentityBoundDecision = true)
        {
            SupportsIdentityBoundDecision = supportsIdentityBoundDecision;
        }

        public bool SupportsIdentityBoundDecision { get; }

        public void RegisterPending(ApprovalTarget target)
        {
            lock (_gate) _pending[target] = true;
        }

        public void CloseInTerminal(ApprovalTarget target)
        {
            lock (_gate) _pending[target] = false;
        }

        public bool IsPendingInTerminal(ApprovalTarget target)
        {
            lock (_gate) return _pending.TryGetValue(target, out bool open) && open;
        }

        /// <summary>
        /// Pauses <see cref="TryDecideAsync"/> for <paramref name="target"/> until the returned
        /// gate is completed. If the gate returns a non-null <see cref="DecisionResult"/>, that
        /// explicit result is returned; if null, live terminal state is checked atomically on resume.
        /// </summary>
        public (Task Entered, TaskCompletionSource<DecisionResult?> Release) ArmBarrier(ApprovalTarget target)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<DecisionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _enteredSignals[target] = entered;
                _barriers[target] = release;
            }
            return (entered.Task, release);
        }

        public IReadOnlyList<RecordedDecisionCall> AllCalls
        {
            get { lock (_gate) return _calls.ToList(); }
        }

        public IReadOnlyList<RecordedDecisionCall> CallsFor(ApprovalTarget target)
        {
            lock (_gate) return _calls.Where(c => c.Target == target).ToList();
        }

        public async Task<DecisionResult> TryDecideAsync(
            ApprovalTarget target,
            DecisionBody decision,
            CancellationToken ct = default)
        {
            if (!SupportsIdentityBoundDecision)
                return Record(target, decision, new DecisionResult(DecisionStatus.Unsupported, target, "unsupported"));

            TaskCompletionSource<DecisionResult?>? barrier;
            TaskCompletionSource? entered;
            lock (_gate)
            {
                _barriers.TryGetValue(target, out barrier);
                _enteredSignals.TryGetValue(target, out entered);
            }

            if (barrier is not null)
            {
                entered?.TrySetResult();
                DecisionResult? forced = await barrier.Task.ConfigureAwait(false);
                if (forced is not null)
                    return Record(target, decision, forced);
            }

            lock (_gate)
            {
                if (!_pending.TryGetValue(target, out bool isOpen))
                    return RecordLocked(target, decision, new DecisionResult(DecisionStatus.IdentityMismatch, target, "unknown-target"));

                if (!isOpen)
                    return RecordLocked(target, decision, new DecisionResult(DecisionStatus.AlreadyClosed, target, "closed-in-terminal"));

                _pending[target] = false;
                return RecordLocked(target, decision, new DecisionResult(DecisionStatus.Accepted, target));
            }
        }

        private DecisionResult Record(ApprovalTarget target, DecisionBody decision, DecisionResult result)
        {
            lock (_gate) return RecordLocked(target, decision, result);
        }

        private DecisionResult RecordLocked(ApprovalTarget target, DecisionBody decision, DecisionResult result)
        {
            _calls.Add(new RecordedDecisionCall(target, decision, result.Status));
            return result;
        }
    }

    private static HookRequest CreatePermissionRequest(
        FakePermissionAdapter adapter,
        string requestId,
        string sessionId,
        string command,
        string mode = Proto.ModePermissionRequest,
        string? agentOverride = null)
    {
        object payload = mode == Proto.ModeCursorPermission
            ? new
            {
                agent = agentOverride,
                conversation_id = sessionId,
                hook_event_name = "beforeShellExecution",
                command,
                cwd = @"C:\work\app",
            }
            : new
            {
                agent = agentOverride,
                session_id = sessionId,
                hook_event_name = "PermissionRequest",
                tool_name = "Bash",
                tool_input = new { command },
                cwd = @"C:\work\app",
            };

        var envelope = new PipeEnvelope
        {
            Id = requestId,
            Mode = mode,
            ExpectsReply = true,
            Event = JsonSerializer.SerializeToElement(payload),
        };

        var request = new HookRequest(envelope, adapter);
        adapter.RegisterPending(request.Target);
        return request;
    }

    private static HookRequest CreateQuestionRequest(
        FakePermissionAdapter adapter,
        string requestId,
        string sessionId,
        string question = "Deploy target?")
    {
        var envelope = new PipeEnvelope
        {
            Id = requestId,
            Mode = Proto.ModeAskUserQuestion,
            ExpectsReply = true,
            Event = JsonSerializer.SerializeToElement(new
            {
                session_id = sessionId,
                hook_event_name = "PreToolUse",
                tool_name = "AskUserQuestion",
                cwd = @"C:\work\app",
                tool_input = new
                {
                    questions = new object[]
                    {
                        new
                        {
                            question,
                            header = "Deploy",
                            multiSelect = false,
                            options = new object[]
                            {
                                new { label = "Staging", description = "Deploy to staging" },
                                new { label = "Production", description = "Deploy to prod" },
                            },
                        },
                    },
                },
            }),
        };

        var request = new HookRequest(envelope, adapter);
        adapter.RegisterPending(request.Target);
        return request;
    }

    // ------------------------------------------------------------ Scenario 1

    [Fact]
    public async Task Scenario1_DisplayedA_QueuedB_CtrlY_ApprovesOnlyA_AndLeavesBPending()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "dotnet test");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "git push");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        Task<DecisionResult>? allowTask = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(allowTask);
        DecisionResult result = await allowTask!;

        Assert.Equal(DecisionStatus.Accepted, result.Status);
        Assert.Equal(reqA.Target, result.Target);

        Assert.Single(adapter.AllCalls);
        var callA = Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Equal(reqA.Target, callA.Target);
        Assert.Equal("allow", callA.Decision.Behavior);
        Assert.Equal(DecisionStatus.Accepted, callA.Outcome);

        Assert.Empty(adapter.CallsFor(reqB.Target));
        Assert.True(adapter.IsPendingInTerminal(reqB.Target));
        Assert.True(reqB.IsPending);

        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.True(vm.HasToast);
        Assert.Equal("Allowed", vm.ToastText);
    }

    // ------------------------------------------------------------ Scenario 2

    [Fact]
    public async Task Scenario2a_AClosesInTerminalAndBOpens_BeforeDecisionSent_NoSuccessForA_ZeroApprovalsForB()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "npm test");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "rm -rf dist");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        var enteredPreSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.BeforeAllowSendAsync = async _ =>
        {
            enteredPreSend.TrySetResult();
            await releasePreSend.Task;
        };

        Task<DecisionResult>? allowTask = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(allowTask);
        await enteredPreSend.Task;

        // Before decision is sent: A closes in terminal and B becomes active & displayed.
        adapter.CloseInTerminal(reqA.Target);
        reqA.MarkAbandoned();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        releasePreSend.TrySetResult();
        DecisionResult result = await allowTask!;

        Assert.Equal(DecisionStatus.AlreadyClosed, result.Status);
        Assert.Equal(reqA.Target, result.Target);

        Assert.Empty(adapter.AllCalls);
        Assert.Empty(adapter.CallsFor(reqA.Target));
        Assert.Empty(adapter.CallsFor(reqB.Target));

        Assert.False(vm.HasToast);
        Assert.Null(vm.ToastText);
        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.True(reqB.IsPending);
        Assert.True(adapter.IsPendingInTerminal(reqB.Target));
    }

    [Fact]
    public async Task Scenario2b_AClosesInTerminalAndBOpens_AtAdapterAtomicCheck_NoSuccessForA_ZeroApprovalsForB()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "npm test");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "git reset --hard");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        var (enteredAdapter, releaseAdapter) = adapter.ArmBarrier(reqA.Target);

        Task<DecisionResult>? allowTask = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(allowTask);
        await enteredAdapter;

        // A closes in terminal before adapter accepts, and B opens on screen.
        adapter.CloseInTerminal(reqA.Target);
        reqA.MarkAbandoned();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        releaseAdapter.TrySetResult(null); // run live atomic check in adapter
        DecisionResult result = await allowTask!;

        Assert.Equal(DecisionStatus.AlreadyClosed, result.Status);
        Assert.Single(adapter.AllCalls);
        var callA = Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Equal(DecisionStatus.AlreadyClosed, callA.Outcome);

        Assert.Empty(adapter.CallsFor(reqB.Target));
        Assert.False(vm.HasToast);
        Assert.Null(vm.ToastText);
        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.True(reqB.IsPending);
        Assert.True(adapter.IsPendingInTerminal(reqB.Target));
    }

    // ------------------------------------------------------------ Scenario 3

    [Fact]
    public async Task Scenario3a_AClosedInTerminal_UiStillDrawsA_CtrlYApprovesNothing_ThenFreshPressApprovesB()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "cargo check");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "cargo publish");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        // Terminal already closed A, but UI hasn't updated and is still drawing A.
        adapter.CloseInTerminal(reqA.Target);

        Task<DecisionResult>? firstPress = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(firstPress);
        DecisionResult firstResult = await firstPress!;

        Assert.Equal(DecisionStatus.AlreadyClosed, firstResult.Status);
        Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Equal(DecisionStatus.AlreadyClosed, adapter.CallsFor(reqA.Target)[0].Outcome);
        Assert.Empty(adapter.CallsFor(reqB.Target));
        Assert.False(vm.HasToast);
        Assert.Null(vm.ToastText);
        Assert.True(reqB.IsPending);
        Assert.True(adapter.IsPendingInTerminal(reqB.Target));

        // Release Y, UI finishes drawing B, fresh Ctrl+Y approves B once.
        controller.OnAllowKeyUp();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        Task<DecisionResult>? secondPress = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(secondPress);
        DecisionResult secondResult = await secondPress!;

        Assert.Equal(DecisionStatus.Accepted, secondResult.Status);
        Assert.Equal(reqB.Target, secondResult.Target);
        var callB = Assert.Single(adapter.CallsFor(reqB.Target));
        Assert.Equal(reqB.Target, callB.Target);
        Assert.Equal("allow", callB.Decision.Behavior);
        Assert.Equal(DecisionStatus.Accepted, callB.Outcome);
        Assert.Equal(0, vm.QueueCount);
        Assert.True(vm.HasToast);
        Assert.Equal("Allowed", vm.ToastText);
    }

    [Fact]
    public async Task Scenario3b_AClosedAndDequeuedToB_UiStillDrawsA_CtrlYDoesNotFallThroughToB()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "make build");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "make deploy");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        // A closed in terminal and left the queue so ActivePrompt is already B,
        // while the UI is STILL drawing A.
        adapter.CloseInTerminal(reqA.Target);
        reqA.MarkAbandoned();
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.Same(promptA, vm.PresentedPrompt.DisplayedPrompt);

        Task<DecisionResult>? firstPress = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(firstPress);
        DecisionResult firstResult = await firstPress!;

        Assert.Equal(DecisionStatus.AlreadyClosed, firstResult.Status);
        Assert.Empty(adapter.AllCalls);
        Assert.Empty(adapter.CallsFor(reqB.Target));
        Assert.False(vm.HasToast);
        Assert.Null(vm.ToastText);
        Assert.True(reqB.IsPending);

        // Once B is drawn and Y is released & pressed again, B can be approved.
        controller.OnAllowKeyUp();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        Task<DecisionResult>? secondPress = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(secondPress);
        DecisionResult secondResult = await secondPress!;

        Assert.Equal(DecisionStatus.Accepted, secondResult.Status);
        Assert.Single(adapter.AllCalls);
        Assert.Single(adapter.CallsFor(reqB.Target));
        Assert.Equal(reqB.Target, adapter.CallsFor(reqB.Target)[0].Target);
        Assert.Equal(0, vm.QueueCount);
        Assert.Equal("Allowed", vm.ToastText);
    }

    // ------------------------------------------------------------ Scenario 4

    [Fact]
    public async Task Scenario4_DifferentAgents_BQueuedFirst_ADisplayed_SameLocalRequestId_ApprovesOnlyA()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        // Identical local request number "1" across two different agents & sessions.
        const string collidingLocalRequestId = "1";
        HookRequest reqB = CreatePermissionRequest(
            adapter,
            collidingLocalRequestId,
            sessionId: "cursor-session-1",
            command: "npm run drop-db",
            mode: Proto.ModeCursorPermission);
        HookRequest reqA = CreatePermissionRequest(
            adapter,
            collidingLocalRequestId,
            sessionId: "claude-session-1",
            command: "dotnet build",
            mode: Proto.ModePermissionRequest);

        // Put B's session first in Sessions (selected/lead) AND enqueue B BEFORE A (FIFO head = B).
        vm.UpdateSessions(new[]
        {
            new AgentSession { SessionId = "cursor-session-1", Agent = "cursor", Status = SessionStatus.NeedsYou },
            new AgentSession { SessionId = "claude-session-1", Agent = "claude", Status = SessionStatus.NeedsYou },
        });
        vm.AddHookRequest(reqB);
        vm.AddHookRequest(reqA);

        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));

        // Verify FIFO order is preserved (B is head of queue) while A is the card displayed on screen.
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.Equal(new[] { promptB, promptA }, vm.QueuedPrompts);
        Assert.Equal(reqA.Id, reqB.Id);
        Assert.NotEqual(reqA.Target, reqB.Target);

        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        Task<DecisionResult>? allowTask = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(allowTask);
        DecisionResult result = await allowTask!;

        Assert.Equal(DecisionStatus.Accepted, result.Status);
        Assert.Equal(reqA.Target, result.Target);
        Assert.Equal("claude", result.Target.Agent);
        Assert.Equal("claude-session-1", result.Target.SessionId);
        Assert.Equal(collidingLocalRequestId, result.Target.RequestId);

        Assert.Single(adapter.AllCalls);
        var callA = Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Equal(reqA.Target, callA.Target);
        Assert.Equal("allow", callA.Decision.Behavior);

        // B received ZERO approvals and stays head of queue.
        Assert.Empty(adapter.CallsFor(reqB.Target));
        Assert.True(adapter.IsPendingInTerminal(reqB.Target));
        Assert.True(reqB.IsPending);
        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.Equal("Allowed", vm.ToastText);
    }

    [Fact]
    public async Task Scenario4b_SameAgentAndSession_ReusedLocalRequestId_DistinguishesByInstanceId()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        const string reusedRequestId = "42";
        HookRequest reqFirst = CreatePermissionRequest(adapter, reusedRequestId, "same-sess", "echo first");
        HookRequest reqSecond = CreatePermissionRequest(adapter, reusedRequestId, "same-sess", "echo second");

        Assert.NotEqual(reqFirst.InstanceId, reqSecond.InstanceId);
        Assert.NotEqual(reqFirst.Target, reqSecond.Target);

        vm.AddHookRequest(reqFirst);
        vm.AddHookRequest(reqSecond);

        PromptViewModel promptFirst = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqFirst.Target));
        PromptViewModel promptSecond = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqSecond.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptSecond);

        Task<DecisionResult>? allowTask = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(allowTask);
        DecisionResult result = await allowTask!;

        Assert.Equal(DecisionStatus.Accepted, result.Status);
        Assert.Equal(reqSecond.Target, result.Target);
        Assert.Single(adapter.CallsFor(reqSecond.Target));
        Assert.Empty(adapter.CallsFor(reqFirst.Target));
        Assert.True(reqFirst.IsPending);
        Assert.Same(promptFirst, vm.ActivePrompt);
    }

    // ------------------------------------------------------------ Scenario 5

    [Fact]
    public async Task Scenario5_HeldCtrlY_KeyRepeatsAfterSwapToB_ApproveOnlyA_UntilReleasedAndPressedAgain()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "echo A");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "echo B");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        // Initial physical press approves A.
        Task<DecisionResult>? press1 = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(press1);
        Assert.Equal(DecisionStatus.Accepted, (await press1!).Status);
        Assert.True(controller.IsKeyLatched);

        // Panel transitions to B while user is STILL holding Ctrl+Y.
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        // Key-repeat events (and even unflagged duplicate WM_HOTKEY while latched) must be ignored.
        Assert.Null(controller.OnAllowKeyDown(isRepeat: true));
        Assert.Null(controller.OnAllowKeyDown(isRepeat: true));
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));

        Assert.Single(adapter.AllCalls);
        Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Empty(adapter.CallsFor(reqB.Target));
        Assert.True(reqB.IsPending);
        Assert.Equal(1, vm.QueueCount);

        // User releases Y, then presses Ctrl+Y fresh while B is visible -> B approved exactly once.
        controller.OnAllowKeyUp();
        Assert.False(controller.IsKeyLatched);

        Task<DecisionResult>? press2 = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(press2);
        DecisionResult resultB = await press2!;

        Assert.Equal(DecisionStatus.Accepted, resultB.Status);
        Assert.Equal(reqB.Target, resultB.Target);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: true));

        Assert.Equal(2, adapter.AllCalls.Count);
        Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Single(adapter.CallsFor(reqB.Target));
        Assert.Equal(0, vm.QueueCount);
    }

    // ------------------------------------------------------------ Scenario 6

    [Fact]
    public void Scenario6_PanelClosed_QuestionCard_OrTransitioning_NeverApprovesHiddenPermission()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqQuestion = CreateQuestionRequest(adapter, "req-Q", "sess-q");
        HookRequest reqPerm = CreatePermissionRequest(adapter, "req-P", "sess-p", "rm -rf /tmp/x");

        vm.AddHookRequest(reqQuestion);
        vm.AddHookRequest(reqPerm);

        PromptViewModel promptQuestion = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqQuestion.Target));
        PromptViewModel promptPerm = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqPerm.Target));

        // 6a. Panel closed while permission is queued.
        vm.UpdatePresentation(isPanelVisible: false, isTransitioning: false, displayedPrompt: null);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));
        controller.OnAllowKeyUp();

        // 6b. Question card is on screen while permission is in queue behind it.
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptQuestion);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));
        controller.OnAllowKeyUp();

        // 6c. Card transition in progress (even if DisplayedPrompt references the permission card).
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: true, displayedPrompt: promptPerm);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));

        // 6d. Still holding Y as transition finishes: repeat must NOT approve until Y is released.
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptPerm);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: true));
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));

        Assert.Empty(adapter.AllCalls);
        Assert.Empty(adapter.CallsFor(reqQuestion.Target));
        Assert.Empty(adapter.CallsFor(reqPerm.Target));
        Assert.False(vm.HasToast);
        Assert.Null(vm.ToastText);
        Assert.Equal(2, vm.QueueCount);
        Assert.True(reqQuestion.IsPending);
        Assert.True(reqPerm.IsPending);
    }

    // ------------------------------------------------------------ Scenario 7

    [Fact]
    public async Task Scenario7_DelayedResponseForA_AfterAClosesAndBVisible_DoesNotCloseOrMutateB_OrShowToastForB()
    {
        var adapter = new FakePermissionAdapter();
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqA = CreatePermissionRequest(adapter, "req-A", "sess-1", "echo A");
        HookRequest reqB = CreatePermissionRequest(adapter, "req-B", "sess-2", "echo B");

        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        var (enteredAdapterA, releaseAdapterA) = adapter.ArmBarrier(reqA.Target);

        // Press Ctrl+Y on A; response is delayed inside adapter.
        Task<DecisionResult>? allowATask = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(allowATask);
        await enteredAdapterA;
        Assert.True(vm.IsDecisionInFlight(reqA.Target));

        // Releasing and pressing Ctrl+Y again while A's result is still pending must NOT send a second decision to A.
        controller.OnAllowKeyUp();
        Task<DecisionResult>? duplicatePress = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(duplicatePress);
        DecisionResult dupResult = await duplicatePress!;
        Assert.Equal(DecisionStatus.AlreadyClosed, dupResult.Status);
        Assert.Empty(adapter.CallsFor(reqB.Target));

        // Now A closes (e.g. terminal closes it) and B becomes visible.
        adapter.CloseInTerminal(reqA.Target);
        reqA.MarkAbandoned();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.Same(promptB, vm.PresentedPrompt.DisplayedPrompt);
        Assert.False(vm.HasToast);

        // Now A's stale/delayed response arrives (even claiming Accepted).
        releaseAdapterA.TrySetResult(new DecisionResult(DecisionStatus.Accepted, reqA.Target));
        DecisionResult staleResult = await allowATask!;

        Assert.Equal(DecisionStatus.AlreadyClosed, staleResult.Status);

        // Only 1 call ever reached adapter for A (no duplicate), and ZERO calls for B.
        Assert.Single(adapter.AllCalls);
        Assert.Single(adapter.CallsFor(reqA.Target));
        Assert.Empty(adapter.CallsFor(reqB.Target));

        // B is completely untouched and no stale toast was shown as if belonging to B.
        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);
        Assert.Same(promptB, vm.PresentedPrompt.DisplayedPrompt);
        Assert.True(reqB.IsPending);
        Assert.False(reqB.IsResolved);
        Assert.False(vm.IsDecisionInFlight(reqB.Target));
        Assert.True(adapter.IsPendingInTerminal(reqB.Target));
        Assert.False(vm.HasToast);
        Assert.Null(vm.ToastText);
    }

    // ------------------------------------------------------------ Safety guards

    [Fact]
    public void UnsafeOrMissingIdentityAdapter_IsRefusedByCtrlYShortcut()
    {
        var unsafeAdapter = new FakePermissionAdapter(supportsIdentityBoundDecision: false);
        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);

        HookRequest reqUnsafe = CreatePermissionRequest(unsafeAdapter, "req-u", "sess-u", "echo unsafe");
        vm.AddHookRequest(reqUnsafe);
        PromptViewModel promptUnsafe = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqUnsafe.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptUnsafe);

        Assert.False(promptUnsafe.CanApproveByShortcut);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));
        Assert.Empty(unsafeAdapter.AllCalls);
        Assert.False(vm.HasToast);
        Assert.True(reqUnsafe.IsPending);

        // Also refuse a request missing session_id even when adapter supports identity-bound decisions.
        var safeAdapter = new FakePermissionAdapter(supportsIdentityBoundDecision: true);
        HookRequest reqNoSession = CreatePermissionRequest(safeAdapter, "req-nosess", sessionId: "", command: "echo no-sess");
        vm.AddHookRequest(reqNoSession);
        PromptViewModel promptNoSession = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqNoSession.Target));
        controller.OnAllowKeyUp();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptNoSession);

        Assert.False(reqNoSession.Target.IsValid);
        Assert.False(promptNoSession.CanApproveByShortcut);
        Assert.Null(controller.OnAllowKeyDown(isRepeat: false));
        Assert.Empty(safeAdapter.AllCalls);
        Assert.False(vm.HasToast);
        Assert.True(reqNoSession.IsPending);
    }

    [Fact]
    public async Task RealPipeServer_DisconnectedClientA_CtrlYReturnsAlreadyClosed_AndDoesNotTouchLiveClientB()
    {
        string pipeName = "agentnotch-allow-test-" + Guid.NewGuid().ToString("N");
        using var server = new PipeServer(pipeName);
        using var cts = new CancellationTokenSource();
        var byId = new ConcurrentDictionary<string, TaskCompletionSource<HookRequest>>();
        TaskCompletionSource<HookRequest> For(string id) =>
            byId.GetOrAdd(id, _ => new TaskCompletionSource<HookRequest>(TaskCreationOptions.RunContinuationsAsynchronously));
        server.RequestReceived += r => For(r.Id).TrySetResult(r);
        server.Start(cts.Token);

        static async Task<NamedPipeClientStream> SendPermissionAsync(string pipe, string id, string sessionId, string cmd)
        {
            var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            var env = new PipeEnvelope
            {
                Id = id,
                Mode = Proto.ModePermissionRequest,
                ExpectsReply = true,
                Event = JsonSerializer.SerializeToElement(new
                {
                    session_id = sessionId,
                    hook_event_name = "PermissionRequest",
                    tool_name = "Bash",
                    tool_input = new { command = cmd },
                }),
            };
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(env, Proto.Json) + "\n");
            await client.WriteAsync(bytes);
            await client.FlushAsync();
            return client;
        }

        var clientA = await SendPermissionAsync(pipeName, "pipe-A", "sess-pipe-A", "echo A");
        using var clientB = await SendPermissionAsync(pipeName, "pipe-B", "sess-pipe-B", "echo B");

        HookRequest reqA = await For("pipe-A").Task.WaitAsync(TimeSpan.FromSeconds(5));
        HookRequest reqB = await For("pipe-B").Task.WaitAsync(TimeSpan.FromSeconds(5));

        var vm = new MainViewModel();
        var controller = new AllowHotkeyController(vm);
        vm.AddHookRequest(reqA);
        vm.AddHookRequest(reqB);

        PromptViewModel promptA = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqA.Target));
        PromptViewModel promptB = Assert.IsType<PromptViewModel>(vm.FindPromptByTarget(reqB.Target));
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptA);

        var abandonedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reqA.Abandoned += () => abandonedA.TrySetResult();

        // Client A disconnects (terminal closed / helper exited) while UI still draws A.
        clientA.Dispose();
        await abandonedA.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<DecisionResult>? pressOnStaleA = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(pressOnStaleA);
        DecisionResult resultA = await pressOnStaleA!;

        Assert.Equal(DecisionStatus.AlreadyClosed, resultA.Status);
        Assert.False(vm.HasToast);
        Assert.True(reqB.IsPending);
        Assert.Equal(1, vm.QueueCount);
        Assert.Same(promptB, vm.ActivePrompt);

        // Now UI draws B and user releases Y + presses Ctrl+Y fresh -> clientB receives decision for pipe-B.
        controller.OnAllowKeyUp();
        vm.UpdatePresentation(isPanelVisible: true, isTransitioning: false, displayedPrompt: promptB);

        Task<DecisionResult>? pressOnB = controller.OnAllowKeyDown(isRepeat: false);
        Assert.NotNull(pressOnB);
        DecisionResult resultB = await pressOnB!;

        Assert.Equal(DecisionStatus.Accepted, resultB.Status);
        Assert.Equal(reqB.Target, resultB.Target);
        Assert.Equal("Allowed", vm.ToastText);

        using var readerB = new StreamReader(clientB, Encoding.UTF8, false, 4096, leaveOpen: true);
        string? lineB = await readerB.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lineB);
        PipeDecision? decisionB = JsonSerializer.Deserialize<PipeDecision>(lineB!, Proto.Json);
        Assert.NotNull(decisionB);
        Assert.Equal("pipe-B", decisionB!.Id);
        Assert.Equal("allow", decisionB.Decision.Behavior);
    }
}
