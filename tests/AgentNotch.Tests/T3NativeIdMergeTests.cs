using AgentNotch.App.Sessions;
using Xunit;

namespace AgentNotch.Tests;

public class T3NativeIdMergeTests
{
    private const string Cwd = @"C:\work\notch";

    private static AgentSession Row(string id, string agent, string? nativeId = null, string cwd = Cwd) => new()
    {
        SessionId = id, Agent = agent, Cwd = cwd, Entrypoint = "t3-code",
        NativeId = nativeId, Status = SessionStatus.Working,
    };

    [Fact]
    public void TwoThreadsInOneProject_ClaudeRowGetsItsOwnThreadsSubagents()
    {
        var other = Row("t3:a", "claude", "native-a");
        var mine = Row("t3:b", "claude", "native-b");
        mine.Subagents = new[] { new SubagentInfo("s1", "child", "codex", null, SessionStatus.Working, DateTime.UtcNow) };

        var merged = SessionWatcher.MergeT3Sessions(new[] { Row("native-b", "claude") }, new[] { other, mine });

        Assert.Equal(new[] { "native-b", "t3:a" }, merged.Select(s => s.SessionId).Order().ToArray());
        Assert.Single(merged.Single(s => s.SessionId == "native-b").Subagents);
    }

    [Fact]
    public void DelegatedChildRow_IsDroppedEvenWhenItsCwdDiffers()
    {
        var parent = Row("t3:p", "claude", "native-p");
        parent.ChildNativeIds = new[] { "child-1" };
        var child = Row("antigravity:child-1", "antigravity", cwd: @"C:\Users\someone");

        var merged = SessionWatcher.MergeT3Sessions(new[] { child }, new[] { parent });

        Assert.Equal("t3:p", Assert.Single(merged).SessionId);
    }
}
