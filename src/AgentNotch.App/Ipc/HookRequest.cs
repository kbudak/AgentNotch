using System.Text.Json;
using AgentNotch.App.Diagnostics;
using AgentNotch.Protocol;

namespace AgentNotch.App.Ipc;

/// <summary>
/// One hook event received from a helper process over the named pipe.
/// Blocking events (<see cref="ExpectsReply"/> = true) hold their pipe
/// connection open until <see cref="RespondAsync"/> writes a decision line,
/// the client vanishes (<see cref="Abandoned"/>), or the app shuts down.
/// Thread-safe; events may fire on any thread.
/// </summary>
public sealed class HookRequest
{
    private enum State { Pending, Resolving, Resolved, Abandoned }

    private static long _nextInstanceId;

    private readonly object _gate = new();
    private readonly IPermissionDecisionAdapter? _adapter;
    private readonly Func<PipeDecision, Task>? _legacyResponder;
    private readonly TaskCompletionSource _resolution = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action? _abandonedHandlers;
    private State _state;

    internal HookRequest(PipeEnvelope envelope, Func<PipeDecision, Task>? responder)
        : this(envelope, adapter: null, legacyResponder: responder)
    {
    }

    internal HookRequest(
        PipeEnvelope envelope,
        IPermissionDecisionAdapter? adapter,
        Func<PipeDecision, Task>? legacyResponder = null)
    {
        _legacyResponder = legacyResponder;
        Id = envelope.Id;
        Mode = envelope.Mode;
        ExpectsReply = envelope.ExpectsReply;
        InstanceId = Interlocked.Increment(ref _nextInstanceId);
        // Clone so the element stays valid after the transport buffers are gone.
        // (default(JsonElement) has ValueKind Undefined and cannot be cloned.)
        Event = envelope.Event.ValueKind == JsonValueKind.Undefined ? default : envelope.Event.Clone();

        HookEventName = GetString("hook_event_name");
        PermissionMode = GetString("permission_mode");

        // Cursor names the same facts differently (conversation_id / workspace_roots)
        // and sends a bare `command` string for beforeShellExecution instead of a
        // tool. Normalising here — the one place raw hook JSON becomes typed facts —
        // means every consumer downstream (PromptViewModel, the diff renderer, the
        // views) keeps working against the Claude Code shape it already knows.
        SessionId = FirstNonEmpty(GetString("session_id"), GetString("conversation_id"), GetString("sessionId"));
        Agent = FirstNonEmpty(GetString("agent"), InferAgentFromMode(Mode)).Trim().ToLowerInvariant();
        Cwd = FirstNonEmpty(GetString("cwd"), FirstWorkspaceRoot());

        var shellCommand = GetString("command");
        ToolName = FirstNonEmpty(GetString("tool_name"), shellCommand.Length > 0 ? "Bash" : "");
        ToolInput = Event.ValueKind == JsonValueKind.Object
                    && Event.TryGetProperty("tool_input", out JsonElement toolInput)
                    && toolInput.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? toolInput
            : shellCommand.Length > 0
                ? JsonSerializer.SerializeToElement(new { command = shellCommand })
                : null;

        Target = new ApprovalTarget(Agent, SessionId, Id, InstanceId);

        _adapter = adapter ?? (legacyResponder is not null
            ? new DelegateDecisionAdapter(Target, legacyResponder)
            : null);
    }

    private static string InferAgentFromMode(string mode) => mode switch
    {
        Proto.ModeCursorPermission or Proto.ModeCursorNotify => "cursor",
        Proto.ModePermissionRequest or Proto.ModeAskUserQuestion
            or Proto.ModeNotify or Proto.ModeStop or Proto.ModePrompt => "claude",
        _ => "",
    };

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
            if (!string.IsNullOrEmpty(value)) return value;
        return "";
    }

    /// <summary>Cursor sends the open folders as an array; the first is the session's project.</summary>
    private string FirstWorkspaceRoot()
    {
        try
        {
            if (Event.ValueKind == JsonValueKind.Object
                && Event.TryGetProperty("workspace_roots", out var roots)
                && roots.ValueKind == JsonValueKind.Array)
            {
                foreach (var root in roots.EnumerateArray())
                    if (root.ValueKind == JsonValueKind.String && root.GetString() is { Length: > 0 } value)
                        return value;
            }
        }
        catch { /* tolerate */ }
        return "";
    }

    /// <summary>Envelope correlation id (echoed back in the decision).</summary>
    public string Id { get; }

    /// <summary>Unique per-instance token distinguishing reused request ids.</summary>
    public long InstanceId { get; }

    /// <summary>Agent identifier ("claude", "cursor", etc.; "" when unknown).</summary>
    public string Agent { get; }

    /// <summary>Full immutable target identity for this request instance.</summary>
    public ApprovalTarget Target { get; }

    /// <summary>Helper mode — one of the <c>Proto.Mode*</c> constants.</summary>
    public string Mode { get; }

    /// <summary>True when the helper blocks until a decision line is written.</summary>
    public bool ExpectsReply { get; }

    /// <summary>
    /// True only when this request has a valid identity and an adapter that can
    /// atomically enforce identity-bound decision acceptance.
    /// </summary>
    public bool SupportsIdentityBoundDecision =>
        ExpectsReply && Target.IsValid && _adapter is { SupportsIdentityBoundDecision: true };

    /// <summary>Raw hook event JSON as Claude Code piped it to the helper (clone, safe to hold).</summary>
    public JsonElement Event { get; }

    /// <summary>e.g. "PermissionRequest", "Notification" ("" when absent).</summary>
    public string HookEventName { get; }

    /// <summary>e.g. "Edit", "Bash" ("" when absent).</summary>
    public string ToolName { get; }

    /// <summary>Claude Code session id ("" when absent).</summary>
    public string SessionId { get; }

    /// <summary>Working directory of the session ("" when absent).</summary>
    public string Cwd { get; }

    /// <summary>e.g. "default", "acceptEdits" ("" when absent).</summary>
    public string PermissionMode { get; }

    /// <summary>The tool's input object, when the event carries one.</summary>
    public JsonElement? ToolInput { get; }

    /// <summary>True while this request is still awaiting a decision and not yet in-flight or closed.</summary>
    public bool IsPending
    {
        get { lock (_gate) return _state == State.Pending; }
    }

    /// <summary>True when the client/terminal closed this request before a decision was accepted.</summary>
    public bool IsAbandoned
    {
        get { lock (_gate) return _state == State.Abandoned; }
    }

    /// <summary>True once this request can no longer be responded to (answered or abandoned).</summary>
    public bool IsResolved
    {
        get { lock (_gate) return _state is State.Resolved or State.Abandoned; }
    }

    /// <summary>
    /// Raised (once, any thread) when the client vanished before a reply —
    /// the UI should dismiss the prompt. Subscribing after the fact invokes
    /// the handler immediately so a late-marshaled UI never misses it.
    /// </summary>
    public event Action? Abandoned
    {
        add
        {
            if (value is null) return;
            bool fireNow;
            lock (_gate)
            {
                fireNow = _state == State.Abandoned;
                if (!fireNow) _abandonedHandlers += value;
            }
            if (fireNow) InvokeAbandonedHandlers(value);
        }
        remove
        {
            lock (_gate) _abandonedHandlers -= value;
        }
    }

    /// <summary>
    /// Attempts to deliver a decision strictly bound to <paramref name="expectedTarget"/>.
    /// Refuses when identity does not match, the request is not pending, or the adapter
    /// does not support identity-bound decisions. Never throws.
    /// </summary>
    public async Task<DecisionResult> TryRespondAsync(
        ApprovalTarget expectedTarget,
        DecisionBody decision,
        CancellationToken ct = default)
    {
        if (!ExpectsReply)
            return new DecisionResult(DecisionStatus.Unsupported, expectedTarget, "does-not-expect-reply");

        if (!expectedTarget.IsValid || expectedTarget != Target)
            return new DecisionResult(DecisionStatus.IdentityMismatch, expectedTarget, "target-mismatch");

        if (_adapter is null || !_adapter.SupportsIdentityBoundDecision)
            return new DecisionResult(DecisionStatus.Unsupported, expectedTarget, "adapter-not-identity-bound");

        lock (_gate)
        {
            if (_state != State.Pending)
                return new DecisionResult(DecisionStatus.AlreadyClosed, expectedTarget, _state.ToString());
            _state = State.Resolving;
        }

        DecisionResult result;
        try
        {
            result = await _adapter.TryDecideAsync(expectedTarget, decision, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Write($"ipc: respond failed for {Id}: {ex.Message}");
            result = new DecisionResult(DecisionStatus.Failed, expectedTarget, ex.Message);
        }

        Action? abandonedHandlers = null;
        bool completeResolution = false;
        lock (_gate)
        {
            if (_state == State.Abandoned)
            {
                // Terminal closed the request while the adapter call was in-flight:
                // keep it abandoned and never report late acceptance.
                completeResolution = true;
                result = new DecisionResult(DecisionStatus.AlreadyClosed, expectedTarget, "abandoned-while-resolving");
            }
            else if (result.IsAccepted)
            {
                _state = State.Resolved;
                completeResolution = true;
            }
            else if (result.Status == DecisionStatus.AlreadyClosed)
            {
                _state = State.Abandoned;
                completeResolution = true;
                abandonedHandlers = _abandonedHandlers;
                _abandonedHandlers = null;
            }
            else
            {
                _state = State.Pending;
            }
        }

        if (completeResolution)
            _resolution.TrySetResult();

        InvokeAbandonedHandlers(abandonedHandlers);
        return result;
    }

    /// <summary>
    /// Writes the decision line to the waiting helper. Idempotent and never
    /// throws: a no-op when the request expects no reply, was already
    /// responded to, or was abandoned. IO errors are swallowed and logged
    /// (the client may have timed out and gone away).
    /// </summary>
    public async Task RespondAsync(DecisionBody decision)
    {
        if (!ExpectsReply) return;
        lock (_gate)
        {
            if (_state != State.Pending) return;
            _state = State.Resolving;
        }

        try
        {
            if (_adapter is not null && Target.IsValid)
            {
                await _adapter.TryDecideAsync(Target, decision).ConfigureAwait(false);
            }
            else if (_legacyResponder is not null)
            {
                await _legacyResponder(new PipeDecision { Id = Id, Decision = decision }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"ipc: respond failed for {Id}: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (_state == State.Resolving)
                    _state = State.Resolved;
            }
            _resolution.TrySetResult();
        }
    }

    /// <summary>Completes when the request is responded to or abandoned (server-internal).</summary>
    internal Task Resolution => _resolution.Task;

    /// <summary>Marks the request abandoned (client gone before a reply); no-op if already resolved.</summary>
    internal void MarkAbandoned()
    {
        Action? handlers;
        lock (_gate)
        {
            if (_state is State.Resolved or State.Abandoned) return;
            _state = State.Abandoned;
            handlers = _abandonedHandlers;
            _abandonedHandlers = null;
        }
        _resolution.TrySetResult();
        InvokeAbandonedHandlers(handlers);
    }

    private void InvokeAbandonedHandlers(Action? handlers)
    {
        if (handlers is null) return;
        try { handlers(); }
        catch (Exception ex) { AppLog.Write($"ipc: Abandoned handler threw for {Id}: {ex}"); }
    }

    private string GetString(string name)
        => Event.ValueKind == JsonValueKind.Object
           && Event.TryGetProperty(name, out JsonElement value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private sealed class DelegateDecisionAdapter : IPermissionDecisionAdapter
    {
        private readonly ApprovalTarget _boundTarget;
        private readonly Func<PipeDecision, Task> _responder;

        public DelegateDecisionAdapter(ApprovalTarget boundTarget, Func<PipeDecision, Task> responder)
        {
            _boundTarget = boundTarget;
            _responder = responder;
        }

        public bool SupportsIdentityBoundDecision => _boundTarget.IsValid;

        public async Task<DecisionResult> TryDecideAsync(
            ApprovalTarget target,
            DecisionBody decision,
            CancellationToken ct = default)
        {
            if (!_boundTarget.IsValid || target != _boundTarget)
                return new DecisionResult(DecisionStatus.IdentityMismatch, target, "target-mismatch");

            try
            {
                await _responder(new PipeDecision { Id = target.RequestId, Decision = decision }).ConfigureAwait(false);
                return new DecisionResult(DecisionStatus.Accepted, target);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return new DecisionResult(DecisionStatus.AlreadyClosed, target, ex.Message);
            }
            catch (Exception ex)
            {
                return new DecisionResult(DecisionStatus.Failed, target, ex.Message);
            }
        }
    }
}
