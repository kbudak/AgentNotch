using System.Text.Json;
using AgentNotch.App.Sessions;
using AgentNotch.App.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentNotch.Tests;

public sealed class SubagentDetectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "agentnotch-subagent-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public SubagentDetectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---------- Claude Code ----------

    [Fact]
    public void Claude_WorkingSubagent_ElevatesFinishedParentAndPopulatesSubagents()
    {
        var home = Path.Combine(_dir, "claude-home");
        var sessionsDir = Path.Combine(home, "sessions");
        var projDir = Path.Combine(home, "projects", "c--work-demo");
        var sid = "parent-session-1";
        var subDir = Path.Combine(projDir, sid, "subagents");
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(subDir);

        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var parentTime = now.AddMinutes(-2);
        var subTime = now.AddSeconds(-10);

        File.WriteAllText(Path.Combine(sessionsDir, "4242.json"), JsonSerializer.Serialize(new
        {
            pid = 4242,
            sessionId = sid,
            cwd = @"C:\work\demo",
            startedAt = new DateTimeOffset(now.AddMinutes(-10)).ToUnixTimeMilliseconds(),
            status = "idle",
        }));

        var parentPath = Path.Combine(projDir, sid + ".jsonl");
        File.WriteAllText(parentPath,
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = parentTime.ToString("O"),
                message = new
                {
                    model = "claude-sonnet-4-6",
                    stop_reason = "end_turn",
                    content = new object[] { new { type = "text", text = "Spawned background researcher." } },
                },
            }) + "\n");
        File.SetLastWriteTimeUtc(parentPath, parentTime);

        var subPath = Path.Combine(subDir, "agent-abc12345.jsonl");
        File.WriteAllText(subPath,
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = subTime.ToString("O"),
                message = new
                {
                    model = "claude-haiku-4-5",
                    content = new object[]
                    {
                        new { type = "tool_use", id = "t1", name = "Read", input = new { file_path = @"C:\work\demo\README.md" } },
                    },
                },
            }) + "\n");
        File.SetLastWriteTimeUtc(subPath, subTime);

        var metaPath = Path.Combine(subDir, "agent-abc12345.meta.json");
        File.WriteAllText(metaPath, JsonSerializer.Serialize(new
        {
            agentType = "Explore",
            description = "Inspect architecture docs",
            model = "claude-haiku-4-5",
            finished = false,
        }));
        File.SetLastWriteTimeUtc(metaPath, subTime);

        var spend = new Dictionary<string, TranscriptTail.SpendState>(StringComparer.OrdinalIgnoreCase);
        var sessions = TranscriptTail.BuildSnapshot(home, spend, _ => true, now);

        var session = Assert.Single(sessions);
        Assert.Equal(SessionStatus.Working, session.Status);
        Assert.Equal(subTime, session.LastActivityUtc);
        var sub = Assert.Single(session.Subagents);
        Assert.Equal("abc12345", sub.Id);
        Assert.Equal("Inspect architecture docs", sub.Title);
        Assert.Equal(SessionStatus.Working, sub.Status);
        Assert.Equal("claude", sub.Agent);
    }

    [Fact]
    public void Claude_CollectUnregisteredActive_FindsTranscriptWithoutRegistryFile()
    {
        var home = Path.Combine(_dir, "claude-unreg");
        var projDir = Path.Combine(home, "projects", "c--work-chat");
        Directory.CreateDirectory(projDir);

        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var turnTime = now.AddSeconds(-15);
        var transcript = Path.Combine(projDir, "unreg-chat-1.jsonl");
        File.WriteAllText(transcript,
            JsonSerializer.Serialize(new
            {
                type = "user",
                cwd = @"C:\work\chat",
                timestamp = turnTime.ToString("O"),
                message = new { role = "user", content = "Explain this module" },
            }) + "\n");
        File.SetLastWriteTimeUtc(transcript, turnTime);

        var spend = new Dictionary<string, TranscriptTail.SpendState>(StringComparer.OrdinalIgnoreCase);
        var extra = TranscriptTail.CollectUnregisteredActive(
            home, new HashSet<string>(StringComparer.OrdinalIgnoreCase), spend, now);

        var s = Assert.Single(extra);
        Assert.Equal("unreg-chat-1", s.SessionId);
        Assert.Equal(SessionStatus.Working, s.Status);
        Assert.Equal("chat", s.ProjectName);
    }

    // ---------- Codex ----------

    [Fact]
    public void Codex_SubagentRollout_AttachesToParentAndElevatesStatus()
    {
        var codexHome = Path.Combine(_dir, "codex-home");
        var sessionsDir = Path.Combine(codexHome, "sessions", "2026", "12", "15");
        Directory.CreateDirectory(sessionsDir);

        var now = DateTime.UtcNow;
        var parentPath = Path.Combine(sessionsDir, "rollout-2026-12-15T12-00-00-parent-1.jsonl");
        File.WriteAllLines(parentPath, new[]
        {
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddMinutes(-2).ToString("O"),
                type = "session_meta",
                payload = new { id = "parent-1", cwd = @"C:\work\app", source = "cli" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddMinutes(-2).ToString("O"),
                type = "event_msg",
                payload = new { type = "task_started" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddMinutes(-1).ToString("O"),
                type = "event_msg",
                payload = new { type = "task_complete", last_agent_message = "Delegated to Kepler." },
            }),
        });
        File.SetLastWriteTimeUtc(parentPath, now.AddMinutes(-1));

        var childPath = Path.Combine(sessionsDir, "rollout-2026-12-15T12-01-00-child-1.jsonl");
        File.WriteAllLines(childPath, new[]
        {
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddSeconds(-15).ToString("O"),
                type = "session_meta",
                payload = new
                {
                    id = "child-1",
                    cwd = @"\\?\C:\work\app",
                    agent_nickname = "Kepler",
                    agent_role = "explorer",
                    source = new
                    {
                        subagent = new
                        {
                            thread_spawn = new
                            {
                                parent_thread_id = "parent-1",
                                agent_nickname = "Kepler",
                                agent_role = "explorer",
                            },
                        },
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddSeconds(-15).ToString("O"),
                type = "event_msg",
                payload = new { type = "task_started" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddSeconds(-10).ToString("O"),
                type = "response_item",
                payload = new { type = "function_call", name = "shell", call_id = "c1", arguments = "{}" },
            }),
        });
        File.SetLastWriteTimeUtc(childPath, now.AddSeconds(-10));

        var sessions = CodexTail.CollectWithSubagents(Path.Combine(codexHome, "sessions"), codexHome, now);

        var parent = Assert.Single(sessions);
        Assert.Equal("codex:parent-1", parent.SessionId);
        Assert.Equal(SessionStatus.Working, parent.Status);
        var sub = Assert.Single(parent.Subagents);
        Assert.Equal("child-1", sub.Id);
        Assert.Contains("Kepler", sub.Title);
        Assert.Equal(SessionStatus.Working, sub.Status);
    }

    [Fact]
    public void Codex_StateDbAndActiveChatTurns_SynthesizeParentAndSurfaceActiveChat()
    {
        var codexHome = Path.Combine(_dir, "codex-db");
        var sessionsDir = Path.Combine(codexHome, "sessions", "2026", "12", "15");
        var sqliteDir = Path.Combine(codexHome, "sqlite");
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(sqliteDir);

        var now = DateTime.UtcNow;

        // Create state_5.sqlite with a parent thread and spawn edge to child-2
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(codexHome, "state_5.sqlite")};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE threads (
                    id TEXT PRIMARY KEY,
                    title TEXT,
                    cwd TEXT,
                    model TEXT,
                    agent_nickname TEXT,
                    agent_role TEXT,
                    attached_thread_parent_id TEXT,
                    updated_at INTEGER,
                    archived INTEGER DEFAULT 0
                );
                CREATE TABLE thread_spawn_edges (
                    parent_thread_id TEXT,
                    child_thread_id TEXT,
                    status TEXT
                );
                INSERT INTO threads VALUES ('root-p', 'Build auth flow', 'C:\work\backend', 'gpt-5.4', NULL, NULL, NULL, $ts, 0);
                INSERT INTO threads VALUES ('child-2', 'Check tests', 'C:\work\backend', 'gpt-5.4-mini', 'Dirac', 'worker', NULL, $ts, 0);
                INSERT INTO thread_spawn_edges VALUES ('root-p', 'child-2', 'running');
            ";
            cmd.Parameters.AddWithValue("$ts", new DateTimeOffset(now).ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }

        // Create sqlite/codex.db with an active chat turn (no rollout file needed)
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(sqliteDir, "codex.db")};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE active_chat_turns (thread_id TEXT PRIMARY KEY, observed_at_ms INTEGER);
                CREATE TABLE local_thread_catalog (thread_id TEXT PRIMARY KEY, display_title TEXT, cwd TEXT);
                INSERT INTO active_chat_turns VALUES ('chat-turn-9', $ms);
                INSERT INTO local_thread_catalog VALUES ('chat-turn-9', 'Quick architecture Q&A', 'C:\work\notes');
            ";
            cmd.Parameters.AddWithValue("$ms", new DateTimeOffset(now.AddSeconds(-5)).ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }

        // Only child-2 has a fresh rollout; root-p rollout is absent/stale.
        var childPath = Path.Combine(sessionsDir, "rollout-2026-12-15T12-00-00-child-2.jsonl");
        File.WriteAllLines(childPath, new[]
        {
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddSeconds(-10).ToString("O"),
                type = "session_meta",
                payload = new { id = "child-2", cwd = @"C:\work\backend", source = "subagent" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = now.AddSeconds(-10).ToString("O"),
                type = "event_msg",
                payload = new { type = "task_started" },
            }),
        });
        File.SetLastWriteTimeUtc(childPath, now.AddSeconds(-10));

        var sessions = CodexTail.CollectWithSubagents(Path.Combine(codexHome, "sessions"), codexHome, now);

        Assert.Equal(2, sessions.Count);
        var root = Assert.Single(sessions, s => s.SessionId == "codex:root-p");
        Assert.Equal(SessionStatus.Working, root.Status);
        var sub = Assert.Single(root.Subagents);
        Assert.Equal("child-2", sub.Id);
        Assert.Contains("Dirac", sub.Title);

        var chat = Assert.Single(sessions, s => s.SessionId == "codex:chat-turn-9");
        Assert.Equal(SessionStatus.Working, chat.Status);
        Assert.Equal("notes", chat.ProjectName);
        Assert.Contains("Quick architecture Q&A", chat.LastMessage);
    }

    [Fact]
    public void SessionWatcher_CollapseIdleDuplicatesByCwd_KeepsAllParallelActiveChats()
    {
        var now = DateTime.UtcNow;
        var list = new[]
        {
            new AgentSession { SessionId = "codex:a", Cwd = @"C:\work\repo", Status = SessionStatus.Working, LastActivityUtc = now },
            new AgentSession { SessionId = "codex:b", Cwd = @"C:\work\repo", Status = SessionStatus.Working, LastActivityUtc = now.AddSeconds(-5) },
            new AgentSession { SessionId = "codex:c", Cwd = @"C:\work\repo", Status = SessionStatus.Finished, LastActivityUtc = now.AddSeconds(-20) },
        };

        var collapsed = SessionWatcher.CollapseIdleDuplicatesByCwd(list);
        Assert.Equal(2, collapsed.Count);
        Assert.Contains(collapsed, s => s.SessionId == "codex:a");
        Assert.Contains(collapsed, s => s.SessionId == "codex:b");
    }

    // ---------- Antigravity ----------

    [Fact]
    public void Antigravity_ChildTrajectoryAndDbSubagent_AttachToParentAndElevate()
    {
        var antiRoot = Path.Combine(_dir, "antigravity");
        var brainDir = Path.Combine(antiRoot, "brain");
        Directory.CreateDirectory(brainDir);
        var dbPath = Path.Combine(antiRoot, "conversation_summaries.db");

        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE conversation_summaries (
                    conversation_id TEXT PRIMARY KEY,
                    title TEXT,
                    workspace_uris TEXT,
                    status TEXT,
                    parent_conversation_id TEXT,
                    agent_name TEXT,
                    last_modified_time TEXT
                );
                INSERT INTO conversation_summaries VALUES (
                    'db-sub-1', 'Generate icon', '[]', 'CASCADE_RUN_STATUS_RUNNING',
                    'ag-parent-1', 'image-generator', $ts
                );
            ";
            cmd.Parameters.AddWithValue("$ts", now.AddSeconds(-5).ToString("O"));
            cmd.ExecuteNonQuery();
        }

        var json = JsonSerializer.Serialize(new
        {
            trajectorySummaries = new Dictionary<string, object>
            {
                ["ag-parent-1"] = new
                {
                    conversationId = "ag-parent-1",
                    status = "CASCADE_RUN_STATUS_IDLE",
                    summary = "Main task",
                    cwd = @"C:\work\app",
                    lastModifiedTime = now.AddMinutes(-2).ToString("O"),
                },
                ["rpc-sub-1"] = new
                {
                    conversationId = "rpc-sub-1",
                    parentConversationId = "ag-parent-1",
                    agentName = "research",
                    status = "CASCADE_RUN_STATUS_RUNNING",
                    summary = "Scanning repo",
                    lastModifiedTime = now.AddSeconds(-8).ToString("O"),
                },
            },
        });
        using var doc = JsonDocument.Parse(json);

        var sessions = AntigravityClient.MapTrajectories(
            doc.RootElement, now, maxTasks: 12, summariesDbPath: dbPath, brainDir: brainDir);

        var parent = Assert.Single(sessions);
        Assert.Equal("antigravity:ag-parent-1", parent.SessionId);
        Assert.Equal(SessionStatus.Working, parent.Status);
        Assert.Equal(2, parent.Subagents.Count);
        Assert.Contains(parent.Subagents, s => s.Id == "rpc-sub-1" && s.Status == SessionStatus.Working);
        Assert.Contains(parent.Subagents, s => s.Id == "db-sub-1" && s.Status == SessionStatus.Working);
    }

    // ---------- Cursor ----------

    [Fact]
    public void Cursor_ElevateWithSubagents_PopulatesSubagentsList()
    {
        var sessionDir = Path.Combine(_dir, "cursor-sess");
        var subDir = Path.Combine(sessionDir, "subagents");
        Directory.CreateDirectory(subDir);

        var now = DateTime.UtcNow;
        var parentPath = Path.Combine(sessionDir, "parent.jsonl");
        File.WriteAllText(parentPath, "{\"role\":\"assistant\",\"message\":\"Done\"}\n{\"type\":\"turn_ended\"}\n");
        var subPath = Path.Combine(subDir, "worker-1.jsonl");
        File.WriteAllText(subPath,
            "{\"role\":\"assistant\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"name\":\"Shell\",\"input\":{\"command\":\"npm test\"}}]}}\n");
        File.SetLastWriteTimeUtc(subPath, now.AddSeconds(-5));

        var parent = new AgentSession
        {
            SessionId = "cursor:parent",
            Agent = "cursor",
            Host = "cursor",
            HostLabel = "Cursor",
            ProjectName = "demo",
            Status = SessionStatus.Finished,
            LastActivityUtc = now.AddMinutes(-1),
            StartedUtc = now.AddMinutes(-2),
        };

        var elevated = CursorTail.ElevateWithSubagents(parentPath, "c-Users-test-Desktop-demo", parent, CursorTail.TailBytes, now);
        Assert.Equal(SessionStatus.Working, elevated.Status);
        var sub = Assert.Single(elevated.Subagents);
        Assert.Equal("worker-1", sub.Id);
        Assert.Equal(SessionStatus.Working, sub.Status);
        Assert.Empty(parent.Subagents); // original cached object is not mutated
    }

    // ---------- OpenCode ----------

    [Fact]
    public void OpenCode_ParentIdLinksSubagentAndKeepsParallelActiveSessions()
    {
        var db = Path.Combine(_dir, "opencode.db");
        var now = DateTime.UtcNow;
        long nowMs = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        long oldMs = new DateTimeOffset(now.AddMinutes(-1)).ToUnixTimeMilliseconds();

        using (var conn = new SqliteConnection($"Data Source={db};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE session_v2 (
                    id TEXT PRIMARY KEY,
                    directory TEXT,
                    title TEXT,
                    model TEXT,
                    tokens_input INTEGER,
                    tokens_output INTEGER,
                    tokens_cache_read INTEGER,
                    tokens_cache_write INTEGER,
                    time_created INTEGER,
                    time_updated INTEGER,
                    time_idle INTEGER,
                    time_archived INTEGER,
                    parent_id TEXT
                );
                CREATE TABLE session_message (session_id TEXT, seq INTEGER, type TEXT, data TEXT);
                CREATE TABLE session_pending (session_id TEXT, type TEXT, data TEXT);

                INSERT INTO session_v2 VALUES ('p1', 'C:\work\oc', 'Main task', '{""id"":""gpt-5""}', 10, 5, 0, 0, $old, $old, $old, 0, NULL);
                INSERT INTO session_message VALUES ('p1', 1, 'idle', '{}');

                INSERT INTO session_v2 VALUES ('sub1', 'C:\work\oc', 'Code reviewer', '{""id"":""gpt-5-mini""}', 5, 2, 0, 0, $now, $now, 0, 0, 'p1');
                INSERT INTO session_message VALUES ('sub1', 1, 'assistant', '{""content"":[]}');

                INSERT INTO session_v2 VALUES ('p2', 'C:\work\oc', 'Second chat', '{""id"":""gpt-5""}', 10, 5, 0, 0, $now, $now, 0, 0, NULL);
                INSERT INTO session_message VALUES ('p2', 1, 'assistant', '{""content"":[]}');
            ";
            cmd.Parameters.AddWithValue("$now", nowMs);
            cmd.Parameters.AddWithValue("$old", oldMs);
            cmd.ExecuteNonQuery();
        }

        var sessions = OpenCodeStore.Collect(db, now);
        Assert.Equal(2, sessions.Count);

        var p1 = Assert.Single(sessions, s => s.SessionId == "opencode:p1");
        Assert.Equal(SessionStatus.Working, p1.Status);
        var sub = Assert.Single(p1.Subagents);
        Assert.Equal("sub1", sub.Id);
        Assert.Equal("Code reviewer", sub.Title);
        Assert.Equal(SessionStatus.Working, sub.Status);

        Assert.Contains(sessions, s => s.SessionId == "opencode:p2" && s.Status == SessionStatus.Working);
    }

    // ---------- Minimal UI visibility ----------

    [Fact]
    public void MainViewModel_HasLeadSubagents_TracksSingleSessionSubagents()
    {
        var vm = new MainViewModel();
        var s = new AgentSession
        {
            SessionId = "s1",
            Agent = "claude",
            ProjectName = "demo",
            Status = SessionStatus.Working,
            LastActivityUtc = DateTime.UtcNow,
            Subagents = new[] { new SubagentInfo("sub1", "Explore", "claude", "haiku", SessionStatus.Working, DateTime.UtcNow) },
        };

        vm.UpdateSessions(new[] { s });
        Assert.True(vm.HasLeadSubagents);

        var sNoSubs = new AgentSession
        {
            SessionId = "s1",
            Agent = "claude",
            ProjectName = "demo",
            Status = SessionStatus.Working,
            LastActivityUtc = DateTime.UtcNow,
        };
        vm.UpdateSessions(new[] { sNoSubs });
        Assert.False(vm.HasLeadSubagents);
    }
}
