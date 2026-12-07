using System.Text.Json;
using AgentNotch.App.Sessions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentNotch.Tests;

/// <summary>
/// T3 Code stores live orchestration state in ~/.t3/userdata/statev2.sqlite.
/// These tests build a throwaway SQLite store with the v2 projection tables and
/// verify status, staleness, tool/thinking derivation, worktree cwd, and subagent
/// nesting without touching the user's real ~/.t3 directory.
/// </summary>
public class T3StoreTests : IDisposable
{
    private readonly string _dir;
    private readonly string _db;

    public T3StoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "t3-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "statev2.sqlite");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void WithConn(Action<SqliteConnection> act)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _db }.ToString());
        conn.Open();
        EnsureSchema(conn);
        act(conn);
    }

    private static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            create table if not exists projection_projects (
                project_id text primary key,
                title text,
                workspace_root text
            );
            create table if not exists orchestration_v2_projection_threads (
                thread_id text primary key,
                project_id text,
                title text,
                default_provider text,
                updated_at text,
                archived_at text,
                deleted_at text,
                payload_json text
            );
            create table if not exists orchestration_v2_projection_runs (
                run_id text primary key,
                thread_id text,
                ordinal integer,
                provider text,
                status text,
                requested_at text,
                completed_at text
            );
            create table if not exists orchestration_v2_projection_turn_items (
                thread_id text,
                type text,
                status text,
                updated_at text,
                payload_json text
            );
            create table if not exists orchestration_v2_projection_runtime_requests (
                runtime_request_id text,
                thread_id text,
                kind text,
                status text,
                resolved_at text,
                payload_json text
            );
            create table if not exists orchestration_v2_projection_subagents (
                subagent_id text primary key,
                thread_id text,
                run_id text,
                child_thread_id text,
                origin text,
                provider text,
                status text,
                started_at text,
                completed_at text,
                updated_at text,
                payload_json text
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("O");

    private void SeedProject(string projectId, string title, string workspaceRoot) => WithConn(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "insert or replace into projection_projects (project_id, title, workspace_root) values ($id,$t,$r)";
        cmd.Parameters.AddWithValue("$id", projectId);
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$r", workspaceRoot);
        cmd.ExecuteNonQuery();
    });

    private void SeedThread(
        string threadId, string projectId, string title, string provider, DateTime updatedUtc,
        string? payloadJson = null, DateTime? archivedUtc = null, DateTime? deletedUtc = null) => WithConn(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert or replace into orchestration_v2_projection_threads
            (thread_id, project_id, title, default_provider, updated_at, archived_at, deleted_at, payload_json)
            values ($id,$pid,$t,$p,$u,$a,$d,$j)
            """;
        cmd.Parameters.AddWithValue("$id", threadId);
        cmd.Parameters.AddWithValue("$pid", projectId);
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$u", Iso(updatedUtc));
        cmd.Parameters.AddWithValue("$a", archivedUtc is DateTime a ? Iso(a) : DBNull.Value);
        cmd.Parameters.AddWithValue("$d", deletedUtc is DateTime d ? Iso(d) : DBNull.Value);
        cmd.Parameters.AddWithValue("$j", (object?)payloadJson ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    private void SeedRun(
        string runId, string threadId, int ordinal, string provider, string status,
        DateTime requestedUtc, DateTime? completedUtc = null) => WithConn(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert or replace into orchestration_v2_projection_runs
            (run_id, thread_id, ordinal, provider, status, requested_at, completed_at)
            values ($id,$tid,$ord,$p,$s,$req,$cmp)
            """;
        cmd.Parameters.AddWithValue("$id", runId);
        cmd.Parameters.AddWithValue("$tid", threadId);
        cmd.Parameters.AddWithValue("$ord", ordinal);
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$req", Iso(requestedUtc));
        cmd.Parameters.AddWithValue("$cmp", completedUtc is DateTime c ? Iso(c) : DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    private void SeedTurnItem(
        string threadId, string type, string status, DateTime updatedUtc, string payloadJson) => WithConn(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into orchestration_v2_projection_turn_items
            (thread_id, type, status, updated_at, payload_json)
            values ($tid,$t,$s,$u,$j)
            """;
        cmd.Parameters.AddWithValue("$tid", threadId);
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$u", Iso(updatedUtc));
        cmd.Parameters.AddWithValue("$j", payloadJson);
        cmd.ExecuteNonQuery();
    });

    private void SeedRequest(
        string requestId, string threadId, string kind, string status,
        DateTime? resolvedUtc = null, string? payloadJson = null) => WithConn(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into orchestration_v2_projection_runtime_requests
            (runtime_request_id, thread_id, kind, status, resolved_at, payload_json)
            values ($id,$tid,$k,$s,$r,$j)
            """;
        cmd.Parameters.AddWithValue("$id", requestId);
        cmd.Parameters.AddWithValue("$tid", threadId);
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$r", resolvedUtc is DateTime r ? Iso(r) : DBNull.Value);
        cmd.Parameters.AddWithValue("$j", (object?)payloadJson ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    private void SeedSubagent(
        string subId, string parentThreadId, string runId, string? childThreadId,
        string provider, string status, DateTime startedUtc, DateTime updatedUtc,
        DateTime? completedUtc = null, string? payloadJson = null) => WithConn(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert or replace into orchestration_v2_projection_subagents
            (subagent_id, thread_id, run_id, child_thread_id, origin, provider, status, started_at, completed_at, updated_at, payload_json)
            values ($id,$tid,$rid,$cid,'app_owned',$p,$s,$st,$cmp,$upd,$j)
            """;
        cmd.Parameters.AddWithValue("$id", subId);
        cmd.Parameters.AddWithValue("$tid", parentThreadId);
        cmd.Parameters.AddWithValue("$rid", runId);
        cmd.Parameters.AddWithValue("$cid", (object?)childThreadId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$st", Iso(startedUtc));
        cmd.Parameters.AddWithValue("$cmp", completedUtc is DateTime c ? Iso(c) : DBNull.Value);
        cmd.Parameters.AddWithValue("$upd", Iso(updatedUtc));
        cmd.Parameters.AddWithValue("$j", (object?)payloadJson ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    [Fact]
    public void RunningRunWithTool_ReadsAsWorking()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "demo-api", @"C:\work\demo-api");
        SeedThread("thr-1", "proj-1", "Implement endpoint", "claudeAgent", now.AddSeconds(-5),
            """{"modelSelection":{"instanceId":"claudeAgent","model":"claude-sonnet-5-5"}}""");
        SeedRun("run-1", "thr-1", 1, "claudeAgent", "running", now.AddMinutes(-2));
        SeedTurnItem("thr-1", "dynamic_tool", "running", now.AddSeconds(-2),
            """{"toolName":"Read","input":{"file_path":"C:\\work\\demo-api\\Program.cs"}}""");

        var sessions = T3Store.Collect(_db, now);

        var s = Assert.Single(sessions);
        Assert.Equal("t3:thr-1", s.SessionId);
        Assert.Equal("claude", s.Agent);
        Assert.Equal("t3code", s.Host);
        Assert.Equal("T3 Code", s.HostLabel);
        Assert.Equal("claude-sonnet-5-5", s.Model);
        Assert.Equal(@"C:\work\demo-api", s.Cwd);
        Assert.Equal("demo-api", s.ProjectName);
        Assert.Equal(SessionStatus.Working, s.Status);
        Assert.False(s.IsThinking);
        Assert.Equal("Read", s.CurrentTool);
        Assert.Contains("Program.cs", s.CurrentTarget);
    }

    [Fact]
    public void RunningRunWithReasoningItemOnly_SetsIsThinking()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "demo-api", @"C:\work\demo-api");
        SeedThread("thr-think", "proj-1", "Analyze architecture", "codex", now.AddSeconds(-4),
            """{"modelSelection":{"instanceId":"codex","model":"gpt-6.2-sol"}}""");
        SeedRun("run-1", "thr-think", 1, "codex", "running", now.AddMinutes(-1));
        SeedTurnItem("thr-think", "reasoning", "running", now.AddSeconds(-2), """{"text":"planning"}""");

        var sessions = T3Store.Collect(_db, now);

        var s = Assert.Single(sessions);
        Assert.Equal(SessionStatus.Working, s.Status);
        Assert.Equal("codex", s.Agent);
        Assert.True(s.IsThinking);
        Assert.Null(s.CurrentTool);
    }

    [Fact]
    public void CompletedRun_ReadsAsFinished()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "web", @"C:\work\web");
        SeedThread("thr-done", "proj-1", "Fix styling", "antigravity", now.AddMinutes(-2),
            """{"modelSelection":{"instanceId":"antigravity","model":"gemini-4-neon"}}""");
        SeedRun("run-1", "thr-done", 1, "antigravity", "completed", now.AddMinutes(-5), now.AddMinutes(-2));
        SeedTurnItem("thr-done", "assistant_message", "completed", now.AddMinutes(-2),
            """{"text":"Updated the layout styles."}""");

        var sessions = T3Store.Collect(_db, now);

        var s = Assert.Single(sessions);
        Assert.Equal(SessionStatus.Finished, s.Status);
        Assert.Equal("antigravity", s.Agent);
        Assert.Equal("gemini-4-neon", s.Model);
        Assert.False(s.IsThinking);
        Assert.Contains("Updated the layout styles.", s.LastMessage);
    }

    [Fact]
    public void PendingRuntimeRequest_ReadsAsNeedsYou()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "cli", @"C:\work\cli");
        SeedThread("thr-ask", "proj-1", "Run tests", "claudeAgent", now.AddSeconds(-3));
        SeedRun("run-1", "thr-ask", 1, "claudeAgent", "running", now.AddMinutes(-1));
        SeedRequest("req-1", "thr-ask", "approval", "pending",
            payloadJson: """{"title":"Allow running dotnet test?"}""");

        var sessions = T3Store.Collect(_db, now);

        var s = Assert.Single(sessions);
        Assert.Equal(SessionStatus.NeedsYou, s.Status);
        Assert.True(s.NeedsApproval);
        Assert.Contains("dotnet test", s.LastMessage);
    }

    [Fact]
    public void StaleRunningRunOlderThan45Minutes_IsDropped()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "stale-app", @"C:\work\stale-app");
        SeedThread("thr-stale", "proj-1", "Crashed run", "claudeAgent", now.AddMinutes(-50));
        SeedRun("run-1", "thr-stale", 1, "claudeAgent", "running", now.AddMinutes(-55));

        var sessions = T3Store.Collect(_db, now);

        Assert.Empty(sessions);
    }

    [Fact]
    public void RunningChildThread_ShowsInSubagentsAndNotAsTopLevelRow()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "app", @"C:\work\app");
        SeedThread("thr-parent", "proj-1", "Parent task", "claudeAgent", now.AddSeconds(-10),
            """{"modelSelection":{"instanceId":"claudeAgent","model":"claude-sonnet-5-5"}}""");
        SeedRun("run-parent", "thr-parent", 1, "claudeAgent", "running", now.AddMinutes(-3));

        SeedThread("thr-child", "proj-1", "Implement parser", "antigravity", now.AddSeconds(-2),
            """{"modelSelection":{"instanceId":"antigravity","model":"gemini-4-neon"},"lineage":{"parentThreadId":"thr-parent","relationshipToParent":"subagent"}}""");
        SeedRun("run-child", "thr-child", 1, "antigravity", "running", now.AddMinutes(-1));

        SeedSubagent("sub-1", "thr-parent", "run-parent", "thr-child", "antigravity", "running",
            now.AddMinutes(-1), now.AddMinutes(-1),
            payloadJson: """{"title":"Implement parser","model":"gemini-4-neon"}""");

        var sessions = T3Store.Collect(_db, now);

        var parent = Assert.Single(sessions);
        Assert.Equal("t3:thr-parent", parent.SessionId);
        var sub = Assert.Single(parent.Subagents);
        Assert.Equal("sub-1", sub.Id);
        Assert.Equal("Implement parser", sub.Title);
        Assert.Equal("antigravity", sub.Agent);
        Assert.Equal("gemini-4-neon", sub.Model);
        Assert.Equal(SessionStatus.Working, sub.Status);
    }

    [Fact]
    public void CompletedParentRunWithRunningSubagent_StaysWorking()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "app", @"C:\work\app");
        // Parent run completed 15 min ago (past IdleKeep), while delegated child updated 5s ago.
        SeedThread("thr-parent", "proj-1", "Coordinator", "claudeAgent", now.AddMinutes(-15));
        SeedRun("run-parent", "thr-parent", 1, "claudeAgent", "completed", now.AddMinutes(-20), now.AddMinutes(-15));

        SeedThread("thr-child", "proj-1", "Background worker", "antigravity", now.AddSeconds(-5),
            """{"lineage":{"parentThreadId":"thr-parent","relationshipToParent":"subagent"}}""");
        SeedRun("run-child", "thr-child", 1, "antigravity", "running", now.AddMinutes(-15));

        SeedSubagent("sub-bg", "thr-parent", "run-parent", "thr-child", "antigravity", "running",
            now.AddMinutes(-15), now.AddMinutes(-15),
            payloadJson: """{"title":"Background worker","model":"gemini-4-neon"}""");

        var sessions = T3Store.Collect(_db, now);

        var parent = Assert.Single(sessions);
        Assert.Equal("t3:thr-parent", parent.SessionId);
        Assert.Equal(SessionStatus.Working, parent.Status);
        var sub = Assert.Single(parent.Subagents);
        Assert.Equal(SessionStatus.Working, sub.Status);
    }

    [Fact]
    public void WorktreePathInPayload_OverridesProjectWorkspaceRoot()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "repo", @"C:\work\repo");
        SeedThread("thr-wt", "proj-1", "Feature branch", "codex", now.AddSeconds(-5),
            """{"worktreePath":"C:\\work\\repo-wt-feat","modelSelection":{"instanceId":"codex","model":"gpt-6.2-sol"}}""");
        SeedRun("run-wt", "thr-wt", 1, "codex", "running", now.AddMinutes(-1));

        var sessions = T3Store.Collect(_db, now);

        var s = Assert.Single(sessions);
        Assert.Equal(@"C:\work\repo-wt-feat", s.Cwd);
        Assert.Equal("repo-wt-feat", s.ProjectName);
    }

    [Fact]
    public void ArchivedOrDeletedThreads_AreExcluded()
    {
        var now = new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc);
        SeedProject("proj-1", "repo", @"C:\work\repo");
        SeedThread("thr-arch", "proj-1", "Archived", "claudeAgent", now.AddSeconds(-5), archivedUtc: now.AddSeconds(-1));
        SeedRun("run-a", "thr-arch", 1, "claudeAgent", "running", now.AddMinutes(-1));
        SeedThread("thr-del", "proj-1", "Deleted", "claudeAgent", now.AddSeconds(-5), deletedUtc: now.AddSeconds(-1));
        SeedRun("run-d", "thr-del", 1, "claudeAgent", "running", now.AddMinutes(-1));

        Assert.Empty(T3Store.Collect(_db, now));
    }

    [Fact]
    public void MissingDatabase_ReturnsEmpty()
        => Assert.Empty(T3Store.Collect(Path.Combine(_dir, "missing.sqlite"), DateTime.UtcNow));
}
