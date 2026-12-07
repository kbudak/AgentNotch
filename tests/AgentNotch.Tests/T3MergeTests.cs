using AgentNotch.App.Sessions;
using AgentNotch.App.Usage;
using Xunit;

namespace AgentNotch.Tests;

/// <summary>
/// Pure merge tests for combining T3 Code rows with the existing collectors:
///  * Claude rows with Entrypoint == "t3-code" and matching Cwd are enriched in place
///    (preserving SessionId and Pid for permission prompts / liveness), never duplicated.
///  * Codex and Antigravity duplicates in the same Cwd are replaced by the T3 row.
///  * Unrelated rows (other cwds, plain CLI Claude, Cursor) stay untouched.
/// </summary>
public class T3MergeTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void ClaudeEnrich_KeepsSessionIdAndPid_CopiesSubagentsAndHost()
    {
        var sub = new SubagentInfo("sub-1", "Build parser", "antigravity", "gemini-4-neon",
            SessionStatus.Working, Now.AddMinutes(-1));

        var existing = new List<AgentSession>
        {
            new()
            {
                SessionId = "claude-uuid-123",
                Agent = "claude",
                Entrypoint = "t3-code",
                Pid = 4242,
                Cwd = @"C:\work\limit-notch-app",
                ProjectName = "limit-notch-app",
                Status = SessionStatus.Finished,
                TokensSpent = 12_345,
                LastActivityUtc = Now.AddMinutes(-3),
            },
        };

        var t3 = new List<AgentSession>
        {
            new()
            {
                SessionId = "t3:thr-1",
                Agent = "claude",
                Host = "t3code",
                HostLabel = "T3 Code",
                Entrypoint = "t3-code",
                Cwd = @"c:/work/limit-notch-app/",
                ProjectName = "limit-notch-app",
                Model = "claude-sonnet-5-5",
                Status = SessionStatus.Working,
                LastMessage = "Running 1 subagent",
                LastActivityUtc = Now.AddSeconds(-5),
                Subagents = new[] { sub },
            },
        };

        var merged = SessionWatcher.MergeT3Sessions(existing, t3);

        var row = Assert.Single(merged);
        Assert.Equal("claude-uuid-123", row.SessionId);
        Assert.Equal(4242, row.Pid);
        Assert.Equal("t3code", row.Host);
        Assert.Equal("T3 Code", row.HostLabel);
        Assert.Equal(SessionStatus.Working, row.Status);
        Assert.Equal(12_345, row.TokensSpent);
        Assert.Equal("claude-sonnet-5-5", row.Model);
        var mergedSub = Assert.Single(row.Subagents);
        Assert.Equal("sub-1", mergedSub.Id);
    }

    [Fact]
    public void ClaudeWithoutMatchingT3Entrypoint_AppendsT3Row_AndLeavesCliRowUntouched()
    {
        var cliClaude = new AgentSession
        {
            SessionId = "cli-session-1",
            Agent = "claude",
            Entrypoint = "cli",
            Pid = 9001,
            HostLabel = "Windows Terminal",
            Cwd = @"C:\work\limit-notch-app",
            ProjectName = "limit-notch-app",
            Status = SessionStatus.Working,
            LastActivityUtc = Now.AddSeconds(-10),
        };

        var t3Claude = new AgentSession
        {
            SessionId = "t3:thr-2",
            Agent = "claude",
            Host = "t3code",
            HostLabel = "T3 Code",
            Entrypoint = "t3-code",
            Cwd = @"C:\work\limit-notch-app",
            ProjectName = "limit-notch-app",
            Status = SessionStatus.Working,
            LastActivityUtc = Now.AddSeconds(-2),
        };

        var merged = SessionWatcher.MergeT3Sessions(new[] { cliClaude }, new[] { t3Claude });

        Assert.Equal(2, merged.Count);
        Assert.Contains(merged, s => s.SessionId == "cli-session-1" && s.HostLabel == "Windows Terminal");
        Assert.Contains(merged, s => s.SessionId == "t3:thr-2" && s.HostLabel == "T3 Code");
    }

    [Fact]
    public void CodexAndAntigravityDuplicates_AreReplacedByT3Rows_UnrelatedRowsUntouched()
    {
        var codexUsage = new[] { new UsageWindow("5h", 18, Now.AddHours(2)) };
        var existing = new List<AgentSession>
        {
            new()
            {
                SessionId = "codex:same-cwd",
                Agent = "codex",
                HostLabel = "Codex Desktop",
                Cwd = @"C:\work\api",
                ProjectName = "api",
                Status = SessionStatus.Working,
                Usage = codexUsage,
                LastActivityUtc = Now.AddSeconds(-10),
            },
            new()
            {
                SessionId = "codex:other-cwd",
                Agent = "codex",
                HostLabel = "Codex Desktop",
                Cwd = @"C:\work\other",
                ProjectName = "other",
                Status = SessionStatus.Working,
                LastActivityUtc = Now.AddSeconds(-20),
            },
            new()
            {
                SessionId = "ag:same-cwd",
                Agent = "antigravity",
                HostLabel = "Antigravity",
                Cwd = @"C:\work\web",
                ProjectName = "web",
                Status = SessionStatus.Working,
                LastActivityUtc = Now.AddSeconds(-15),
            },
            new()
            {
                SessionId = "cursor:same-cwd",
                Agent = "cursor",
                HostLabel = "Cursor",
                Cwd = @"C:\work\api",
                ProjectName = "api",
                Status = SessionStatus.Finished,
                LastActivityUtc = Now.AddMinutes(-1),
            },
        };

        var t3 = new List<AgentSession>
        {
            new()
            {
                SessionId = "t3:codex-1",
                Agent = "codex",
                Host = "t3code",
                HostLabel = "T3 Code",
                Cwd = @"C:\work\api\",
                ProjectName = "api",
                Status = SessionStatus.Working,
                LastActivityUtc = Now.AddSeconds(-2),
            },
            new()
            {
                SessionId = "t3:ag-1",
                Agent = "antigravity",
                Host = "t3code",
                HostLabel = "T3 Code",
                Cwd = @"C:\work\web",
                ProjectName = "web",
                Status = SessionStatus.Working,
                LastActivityUtc = Now.AddSeconds(-3),
            },
        };

        var merged = SessionWatcher.MergeT3Sessions(existing, t3);

        Assert.Equal(4, merged.Count);
        Assert.DoesNotContain(merged, s => s.SessionId == "codex:same-cwd");
        Assert.DoesNotContain(merged, s => s.SessionId == "ag:same-cwd");

        var mergedCodex = Assert.Single(merged, s => s.SessionId == "t3:codex-1");
        Assert.Equal("T3 Code", mergedCodex.HostLabel);
        Assert.Single(mergedCodex.Usage); // preserved from replaced Codex row

        Assert.Contains(merged, s => s.SessionId == "t3:ag-1" && s.HostLabel == "T3 Code");
        Assert.Contains(merged, s => s.SessionId == "codex:other-cwd");
        Assert.Contains(merged, s => s.SessionId == "cursor:same-cwd");
    }

    [Fact]
    public void T3Signature_ChangesWhenSubagentStatusChanges()
    {
        var working = new AgentSession
        {
            SessionId = "t3:thr-1",
            Status = SessionStatus.Working,
            Subagents = new[] { new SubagentInfo("sub-1", "Task", "antigravity", "gemini-4-neon", SessionStatus.Working, Now) },
        };
        var finished = new AgentSession
        {
            SessionId = "t3:thr-1",
            Status = SessionStatus.Working,
            Subagents = new[] { new SubagentInfo("sub-1", "Task", "antigravity", "gemini-4-neon", SessionStatus.Finished, Now) },
        };

        Assert.NotEqual(
            SessionWatcher.T3Signature(new[] { working }),
            SessionWatcher.T3Signature(new[] { finished }));
    }

    [Fact]
    public void SubagentConverters_CapAtFourAndFormatOverflowAndModelOrAgent()
    {
        var list = Enumerable.Range(1, 6)
            .Select(i => new SubagentInfo($"sub-{i}", $"Task {i}", "antigravity", i == 1 ? "gemini-4-neon" : null, SessionStatus.Working, Now))
            .ToList();

        var visible = (IReadOnlyList<SubagentInfo>)new AgentNotch.App.UI.SubagentVisibleItemsConverter()
            .Convert(list, typeof(object), null, System.Globalization.CultureInfo.InvariantCulture);
        var overflow = (string)new AgentNotch.App.UI.SubagentOverflowTextConverter()
            .Convert(list, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
        var noOverflow = (string)new AgentNotch.App.UI.SubagentOverflowTextConverter()
            .Convert(list.Take(4).ToList(), typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
        var modelLabel = (string)new AgentNotch.App.UI.SubagentModelOrAgentConverter()
            .Convert(list[0], typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
        var agentLabel = (string)new AgentNotch.App.UI.SubagentModelOrAgentConverter()
            .Convert(list[1], typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(4, visible.Count);
        Assert.Equal("+2", overflow);
        Assert.Equal("", noOverflow);
        Assert.Equal("gemini-4-neon", modelLabel);
        Assert.Equal("Antigravity", agentLabel);
    }
}
