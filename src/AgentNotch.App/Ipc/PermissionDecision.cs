using AgentNotch.Protocol;

namespace AgentNotch.App.Ipc;

/// <summary>
/// Immutable, unique identity of a single permission request instance.
/// Pins agent + session + request id + monotonic instance id so decisions can
/// never cross sessions, collide on reused local request numbers, or apply to a
/// different request instance.
/// </summary>
public sealed record ApprovalTarget(
    string Agent,
    string SessionId,
    string RequestId,
    long InstanceId)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Agent)
        && !string.IsNullOrWhiteSpace(SessionId)
        && !string.IsNullOrWhiteSpace(RequestId)
        && InstanceId > 0;
}

public enum DecisionStatus
{
    Accepted,
    AlreadyClosed,
    IdentityMismatch,
    Unsupported,
    Failed,
}

public sealed record DecisionResult(
    DecisionStatus Status,
    ApprovalTarget Target,
    string? Reason = null)
{
    public bool IsAccepted => Status == DecisionStatus.Accepted;
}

/// <summary>
/// Boundary between AgentNotch and an agent transport/session that can accept
/// permission decisions. Implementations must validate the target identity and
/// live pending state atomically together with decision acceptance.
/// </summary>
public interface IPermissionDecisionAdapter
{
    /// <summary>
    /// True only when this adapter can safely verify and apply a decision bound
    /// strictly to an <see cref="ApprovalTarget"/>. Shortcuts must refuse approval
    /// when this is false.
    /// </summary>
    bool SupportsIdentityBoundDecision { get; }

    /// <summary>
    /// Atomically verifies that <paramref name="target"/> is still pending and
    /// approvable and delivers <paramref name="decision"/> exclusively to it.
    /// </summary>
    Task<DecisionResult> TryDecideAsync(
        ApprovalTarget target,
        DecisionBody decision,
        CancellationToken ct = default);
}
