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

    // ---------- Background Commands ----------

    [Fact]
    public void Claude_RunningBackgroundBash_ElevatesFinishedParent_AndClearsOnCompletion()
    {
        var home = Path.Combine(_dir, "claude-bg-bash");
        var sessionsDir = Path.Combine(home, "sessions");
        var projDir = Path.Combine(home, "projects", "c--work-characters");
        var sid = "bg-session-1";
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(projDir);

        var now = new DateTime(2026, 12, 18, 18, 12, 0, DateTimeKind.Utc);
        var procStart = now.AddHours(-1);
        var bgStart = now.AddMinutes(-4);
        var endTurn = now.AddMinutes(-3).AddSeconds(-55);

        File.WriteAllText(Path.Combine(sessionsDir, "37236.json"), JsonSerializer.Serialize(new
        {
            pid = 37236,
            sessionId = sid,
            cwd = @"C:\Users\kaan_\Downloads\Characters",
            entrypoint = "claude-desktop",
            procStart = procStart.ToFileTimeUtc().ToString(),
            status = "idle",
            statusUpdatedAt = new DateTimeOffset(endTurn).ToUnixTimeMilliseconds(),
        }));

        var transcript = Path.Combine(projDir, sid + ".jsonl");
        File.WriteAllLines(transcript, new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = bgStart.AddSeconds(-2).ToString("O"),
                message = new
                {
                    model = "claude-opus-5-5",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_use",
                            id = "toolu_bg1",
                            name = "Bash",
                            input = new
                            {
                                command = "Unity.exe -batchmode -runTests",
                                description = "Final full EditMode and PlayMode run",
                                run_in_background = true,
                            },
                        },
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "user",
                timestamp = bgStart.ToString("O"),
                message = new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_result",
                            tool_use_id = "toolu_bg1",
                            content = "Command running in background with ID: be7cgaula.",
                        },
                    },
                },
                toolUseResult = new
                {
                    backgroundTaskId = "be7cgaula",
                    backgroundOutputPath = Path.Combine(_dir, "nonexistent.output"),
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = endTurn.ToString("O"),
                message = new
                {
                    model = "claude-opus-5-5",
                    stop_reason = "end_turn",
                    content = new object[]
                    {
                        new { type = "text", text = "Son tam test koşusu arka planda başladı." },
                    },
                },
            }),
        });
        File.SetLastWriteTimeUtc(transcript, endTurn);

        var spend = new Dictionary<string, TranscriptTail.SpendState>(StringComparer.OrdinalIgnoreCase);
        var running = Assert.Single(TranscriptTail.BuildSnapshot(home, spend, _ => true, now));

        Assert.Equal(SessionStatus.Working, running.Status);
        Assert.False(running.IsThinking);
        Assert.Equal("Background cmd: Final full EditMode and PlayMode run", running.CurrentTarget);
        var bg = Assert.Single(running.Subagents);
        Assert.Equal("be7cgaula", bg.Id);
        Assert.Equal("Final full EditMode and PlayMode run", bg.Title);
        Assert.Equal("bg-cmd", bg.Agent);
        Assert.Equal(SessionStatus.Working, bg.Status);

        // Now append the completion <task-notification> and verify parent returns to Finished.
        var doneTime = now.AddSeconds(30);
        File.AppendAllText(transcript, JsonSerializer.Serialize(new
        {
            type = "queue-operation",
            operation = "enqueue",
            timestamp = doneTime.ToString("O"),
            content = "<task-notification>\n<task-id>be7cgaula</task-id>\n<status>completed</status>\n<summary>Background command completed</summary>\n</task-notification>",
        }) + "\n");
        File.SetLastWriteTimeUtc(transcript, doneTime);

        var finished = Assert.Single(TranscriptTail.BuildSnapshot(home, spend, _ => true, doneTime.AddSeconds(5)));
        Assert.Equal(SessionStatus.Finished, finished.Status);
        var bgDone = Assert.Single(finished.Subagents);
        Assert.Equal("be7cgaula", bgDone.Id);
        Assert.Equal(SessionStatus.Finished, bgDone.Status);
    }

    [Fact]
    public void Claude_MonitorExpiry_TaskStop_AndProcStartGuard_PreventStaleBackgroundTasks()
    {
        var home = Path.Combine(_dir, "claude-bg-guards");
        var sessionsDir = Path.Combine(home, "sessions");
        var projDir = Path.Combine(home, "projects", "c--work-guards");
        var sid = "guard-session-1";
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(projDir);

        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        var procStart = now.AddMinutes(-30);

        File.WriteAllText(Path.Combine(sessionsDir, "5555.json"), JsonSerializer.Serialize(new
        {
            pid = 5555,
            sessionId = sid,
            cwd = @"C:\work\guards",
            procStart = procStart.ToFileTimeUtc().ToString(),
            status = "idle",
            statusUpdatedAt = new DateTimeOffset(now.AddMinutes(-1)).ToUnixTimeMilliseconds(),
        }));

        var transcript = Path.Combine(projDir, sid + ".jsonl");
        File.WriteAllLines(transcript, new[]
        {
            // 1. Old background task started BEFORE procStart (dead previous process) -> must be ignored.
            JsonSerializer.Serialize(new
            {
                type = "user",
                timestamp = procStart.AddMinutes(-10).ToString("O"),
                message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "tu-old", content = "Command running in background with ID: b_old_proc." } } },
                toolUseResult = new { backgroundTaskId = "b_old_proc" },
            }),
            // 2. Monitor started after procStart and later expired via [Monitor expired ...].
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = now.AddMinutes(-25).ToString("O"),
                message = new
                {
                    content = new object[]
                    {
                        new { type = "tool_use", id = "tu-mon", name = "Monitor", input = new { description = "watch renders", command = "tail -f x" } },
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "user",
                timestamp = now.AddMinutes(-25).ToString("O"),
                message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "tu-mon", content = "Monitor started (task b_mon1, expires in 20m)" } } },
                toolUseResult = new { taskId = "b_mon1", timeoutMs = 1200000 },
            }),
            JsonSerializer.Serialize(new
            {
                type = "queue-operation",
                operation = "enqueue",
                timestamp = now.AddMinutes(-15).ToString("O"),
                content = "<task-notification>\n<task-id>b_mon1</task-id>\n<event>[Monitor expired after 20m]</event>\n</task-notification>",
            }),
            // 3. Background command explicitly stopped via TaskStop.
            JsonSerializer.Serialize(new
            {
                type = "user",
                timestamp = now.AddMinutes(-20).ToString("O"),
                message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "tu-stop", content = "Command running in background with ID: b_stopped." } } },
                toolUseResult = new { backgroundTaskId = "b_stopped" },
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = now.AddMinutes(-15).ToString("O"),
                message = new
                {
                    content = new object[]
                    {
                        new { type = "tool_use", id = "tu-kill", name = "TaskStop", input = new { task_id = "b_stopped" } },
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = now.AddMinutes(-1).ToString("O"),
                message = new { stop_reason = "end_turn", content = new object[] { new { type = "text", text = "All clean." } } },
            }),
        });
        File.SetLastWriteTimeUtc(transcript, now.AddMinutes(-1));

        var spend = new Dictionary<string, TranscriptTail.SpendState>(StringComparer.OrdinalIgnoreCase);
        var session = Assert.Single(TranscriptTail.BuildSnapshot(home, spend, _ => true, now));
        Assert.Equal(SessionStatus.Finished, session.Status);
        Assert.Empty(session.Subagents);
    }

    [Fact]
    public void Antigravity_RunningBackgroundCommand_ElevatesFinishedSession_AndClearsOnFinish()
    {
        var antiRoot = Path.Combine(_dir, "ag-bg");
        var convId = "conv-bg-1";
        var logDir = Path.Combine(antiRoot, "brain", convId, ".system_generated", "logs");
        Directory.CreateDirectory(logDir);

        var now = DateTime.UtcNow;
        var tp = Path.Combine(logDir, "transcript.jsonl");
        File.WriteAllLines(tp, new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "PLANNER_RESPONSE",
                created_at = now.AddSeconds(-30).ToString("O"),
                tool_calls = new object[]
                {
                    new { name = "run_command", args = new { CommandLine = "dotnet test", toolSummary = "Run unit tests" } },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "GENERIC",
                created_at = now.AddSeconds(-25).ToString("O"),
                content = $"Tool is running as a background task with task id: {convId}/task-77\nTask Description: dotnet test full suite",
            }),
            JsonSerializer.Serialize(new
            {
                type = "PLANNER_RESPONSE",
                created_at = now.AddSeconds(-20).ToString("O"),
                content = "Tests are running in the background.",
            }),
        });
        File.SetLastWriteTimeUtc(tp, now.AddSeconds(-20));

        var running = Assert.Single(AntigravityClient.CollectFromBrainDir(now, brainDir: Path.Combine(antiRoot, "brain")));
        Assert.Equal(SessionStatus.Working, running.Status);
        Assert.Equal("Background cmd: dotnet test full suite", running.CurrentTarget);
        var bg = Assert.Single(running.Subagents);
        Assert.Equal("bg-cmd", bg.Agent);
        Assert.Equal(SessionStatus.Working, bg.Status);

        // Append completion SYSTEM_MESSAGE and verify it returns to Finished.
        File.AppendAllText(tp, JsonSerializer.Serialize(new
        {
            type = "SYSTEM_MESSAGE",
            created_at = now.AddSeconds(-5).ToString("O"),
            content = $"Task id \"{convId}/task-77\" finished with result:\nCommand exited with code 0.",
        }) + "\n" + JsonSerializer.Serialize(new
        {
            type = "PLANNER_RESPONSE",
            created_at = now.AddSeconds(-2).ToString("O"),
            content = "All tests passed.",
        }) + "\n");
        File.SetLastWriteTimeUtc(tp, now.AddSeconds(-2));

        var finished = Assert.Single(AntigravityClient.CollectFromBrainDir(now, brainDir: Path.Combine(antiRoot, "brain")));
        Assert.Equal(SessionStatus.Finished, finished.Status);
        Assert.Empty(finished.Subagents);
    }

    [Fact]
    public void Codex_BackgroundExecCommand_ElevatesFinishedRollout_AndClearsOnExit()
    {
        var sessionsDir = Path.Combine(_dir, "codex-bg", "2026", "12", "18");
        Directory.CreateDirectory(sessionsDir);
        var now = DateTime.UtcNow;

        var rollout = Path.Combine(sessionsDir, "rollout-2026-12-18T18-00-00-bg1.jsonl");
        File.WriteAllLines(rollout, new[]
        {
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-40).ToString("O"), type = "session_meta", payload = new { id = "bg1", cwd = @"C:\work\app", source = "cli" } }),
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-35).ToString("O"), type = "event_msg", payload = new { type = "task_started" } }),
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-30).ToString("O"), type = "response_item", payload = new { type = "function_call", name = "exec_command", call_id = "c1", arguments = "{\"cmd\":\"npm run test:e2e\"}" } }),
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-25).ToString("O"), type = "response_item", payload = new { type = "function_call_output", call_id = "c1", output = "Process running with session ID 35834\nOutput:\nStarting..." } }),
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-20).ToString("O"), type = "event_msg", payload = new { type = "task_complete", last_agent_message = "E2E running in background." } }),
        });
        File.SetLastWriteTimeUtc(rollout, now.AddSeconds(-20));

        var running = Assert.Single(CodexTail.Collect(Path.Combine(_dir, "codex-bg"), now));
        Assert.Equal(SessionStatus.Working, running.Status);
        Assert.False(running.IsThinking);
        Assert.Equal("Background cmd: npm run test:e2e", running.CurrentTarget);
        var bg = Assert.Single(running.Subagents);
        Assert.Equal("bg:35834", bg.Id);
        Assert.Equal("bg-cmd", bg.Agent);
        Assert.Equal(SessionStatus.Working, bg.Status);

        // Append write_stdin exit and verify it returns to Finished.
        File.AppendAllLines(rollout, new[]
        {
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-10).ToString("O"), type = "response_item", payload = new { type = "function_call", name = "write_stdin", call_id = "c2", arguments = "{\"session_id\":35834}" } }),
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-8).ToString("O"), type = "response_item", payload = new { type = "function_call_output", call_id = "c2", output = "Process exited with code 0" } }),
            JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-5).ToString("O"), type = "event_msg", payload = new { type = "task_complete", last_agent_message = "All green." } }),
        });
        File.SetLastWriteTimeUtc(rollout, now.AddSeconds(-5));

        var finished = Assert.Single(CodexTail.Collect(Path.Combine(_dir, "codex-bg"), now));
        Assert.Equal(SessionStatus.Finished, finished.Status);
        Assert.Empty(finished.Subagents);
    }

    [Fact]
    public void SubagentModelOrAgentConverter_FormatsBackgroundCommandBadges()
    {
        var conv = new AgentNotch.App.UI.SubagentModelOrAgentConverter();
        var workingBg = new SubagentInfo("b1", "Run tests", "bg-cmd", null, SessionStatus.Working, DateTime.UtcNow.AddMinutes(-4).AddSeconds(-10));
        var finishedBg = new SubagentInfo("b2", "Run tests", "bg-cmd", null, SessionStatus.Finished, DateTime.UtcNow.AddMinutes(-4));
        var monitorBg = new SubagentInfo("b3", "Watch log", "bg-monitor", null, SessionStatus.Working, DateTime.UtcNow.AddSeconds(-15));

        Assert.Equal("bg cmd · 4m", conv.Convert(workingBg, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("bg cmd", conv.Convert(finishedBg, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("monitor", conv.Convert(monitorBg, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
    }

    // ---------- Deduplication regressions ----------

    [Fact]
    public void Antigravity_MergeActiveBrainSessions_DoesNotDuplicateSameConversationWithDifferentTrajectoryId()
    {
        var antiRoot = Path.Combine(_dir, "ag-dedup");
        var brainDir = Path.Combine(antiRoot, "brain");
        var convId = "22806aee-9ea6-4d98-9012-c2ad5b64a436";
        var trajId = "5d237d2b-8314-4f79-93c1-77a38fd2cbef";
        var logDir = Path.Combine(brainDir, convId, ".system_generated", "logs");
        Directory.CreateDirectory(logDir);

        var now = DateTime.UtcNow;
        var tp = Path.Combine(logDir, "transcript.jsonl");
        File.WriteAllLines(tp, new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "PLANNER_RESPONSE",
                created_at = now.AddSeconds(-5).ToString("O"),
                tool_calls = new object[]
                {
                    new { name = "run_command", args = new { CommandLine = "@'\nprint(1)\n'@ | python -", toolSummary = "Inspect workspace" } },
                },
            }),
        });
        File.SetLastWriteTimeUtc(tp, now.AddSeconds(-5));

        var rpcJson = JsonSerializer.Serialize(new
        {
            trajectorySummaries = new Dictionary<string, object>
            {
                [convId] = new
                {
                    trajectoryId = trajId,
                    status = "CASCADE_RUN_STATUS_RUNNING",
                    summary = "Test session",
                    cwd = @"C:\work\AgentNotch",
                    lastModifiedTime = now.AddSeconds(-3).ToString("O"),
                },
            },
        });
        using var doc = JsonDocument.Parse(rpcJson);

        var rpc = AntigravityClient.MapTrajectories(doc.RootElement, now, maxTasks: 12, brainDir: brainDir);
        var local = AntigravityClient.CollectFromBrainDir(now, brainDir: brainDir);
        var merged = AntigravityClient.MergeActiveBrainSessions(rpc, local);

        var single = Assert.Single(merged);
        Assert.Equal("antigravity:" + trajId, single.SessionId);
        Assert.Equal(convId, single.NativeId);
        Assert.Equal("Inspect workspace", single.CurrentTarget);
    }

    [Fact]
    public void Claude_RotatedTranscript_RecordsNativeId_PreventingUnregisteredDuplicate()
    {
        var home = Path.Combine(_dir, "claude-rotated");
        var sessionsDir = Path.Combine(home, "sessions");
        var projDir = Path.Combine(home, "projects", "C--work-demo");
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(projDir);

        var now = new DateTime(2026, 12, 18, 18, 30, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(sessionsDir, "7777.json"), JsonSerializer.Serialize(new
        {
            pid = 7777,
            sessionId = "old-session-id",
            cwd = @"C:\work\demo",
            status = "busy",
            statusUpdatedAt = new DateTimeOffset(now.AddSeconds(-5)).ToUnixTimeMilliseconds(),
        }));

        var rotated = Path.Combine(projDir, "rotated-session-id.jsonl");
        File.WriteAllText(rotated, JsonSerializer.Serialize(new
        {
            type = "user",
            cwd = @"C:\work\demo",
            timestamp = now.AddSeconds(-5).ToString("O"),
            message = new { role = "user", content = "Keep working" },
        }) + "\n");
        File.SetLastWriteTimeUtc(rotated, now.AddSeconds(-5));

        var spend = new Dictionary<string, TranscriptTail.SpendState>(StringComparer.OrdinalIgnoreCase);
        var built = TranscriptTail.BuildSnapshot(home, spend, _ => true, now);
        var regRow = Assert.Single(built);
        Assert.Equal("old-session-id", regRow.SessionId);
        Assert.Equal("rotated-session-id", regRow.NativeId);

        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { regRow.SessionId, regRow.NativeId! };
        var extra = TranscriptTail.CollectUnregisteredActive(home, knownIds, spend, now);
        Assert.Empty(extra);
    }
}
