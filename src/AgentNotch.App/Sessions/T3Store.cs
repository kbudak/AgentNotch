using System.Globalization;
using System.Text.Json;
using AgentNotch.App.Diagnostics;
using Microsoft.Data.Sqlite;

namespace AgentNotch.App.Sessions;

/// <summary>
/// T3 Code collector — reads T3 Code's SQLite projection store
/// (<c>~/.t3/userdata/statev2.sqlite</c>) read-only and derives one
/// <see cref="AgentSession"/> per non-archived, non-deleted top-level thread,
/// attaching delegated/app-owned subagents underneath their parent row.
///
/// Everything is best-effort and never throws: a missing, locked, or
/// schema-changed database yields no rows.
/// </summary>
public static class T3Store
{
    public static readonly TimeSpan IdleKeep = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan WorkingKeep = TimeSpan.FromMinutes(45);

    /// <summary>%USERPROFILE%\.t3\userdata\statev2.sqlite — T3 Code's v2 state store.</summary>
    public static string DefaultDbPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".t3", "userdata", "statev2.sqlite");

    public static List<AgentSession> Collect(string dbPath, DateTime nowUtc)
    {
        var sessions = new List<AgentSession>();
        try
        {
            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                return sessions;

            using var conn = Open(dbPath);
            if (conn is null)
                return sessions;

            var projects = ReadProjects(conn);
            var threads = ReadThreads(conn);
            if (threads.Count == 0)
                return sessions;

            var latestRuns = ReadLatestRuns(conn);
            var pendingRequests = ReadPendingRequests(conn);
            var (subagentsByParent, childThreadIds) = ReadSubagents(conn);
            var nativeIds = ReadNativeIds(conn);

            foreach (var thread in threads.Values)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(thread.ArchivedAt) ||
                        !string.IsNullOrWhiteSpace(thread.DeletedAt))
                        continue;

                    // Delegated child threads appear under their parent's Subagents list,
                    // never as separate top-level rows.
                    if (childThreadIds.Contains(thread.ThreadId) ||
                        !string.IsNullOrWhiteSpace(thread.ParentThreadId))
                        continue;

                    var session = BuildSession(
                        conn, thread, projects, threads, latestRuns, pendingRequests,
                        subagentsByParent, nowUtc);
                    if (session is null) continue;
                    session.NativeId = nativeIds.GetValueOrDefault(thread.ThreadId);
                    if (subagentsByParent.TryGetValue(thread.ThreadId, out var children))
                        session.ChildNativeIds = children
                            .Select(c => nativeIds.GetValueOrDefault(c.ChildThreadId ?? ""))
                            .OfType<string>()
                            .ToList();
                    sessions.Add(session);
                }
                catch (Exception ex)
                {
                    AppLog.Write("t3store: build thread failed: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: collect failed: " + ex.Message);
        }

        return sessions
            .OrderBy(s => Rank(s.Status))
            .ThenByDescending(s => s.LastActivityUtc)
            .ToList();
    }

    private static int Rank(SessionStatus s) => s switch
    {
        SessionStatus.NeedsYou => 0,
        SessionStatus.Working => 1,
        _ => 2,
    };

    private static SqliteConnection? Open(string dbPath)
    {
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,    // never pin the WAL between polls
                DefaultTimeout = 2, // seconds
            }.ToString();
            var conn = new SqliteConnection(cs);
            conn.Open();
            return conn;
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: open failed: " + ex.Message);
            return null;
        }
    }

    // ---------- table readers ----------

    private sealed record ProjectRow(string ProjectId, string? Title, string? WorkspaceRoot);

    private sealed record ThreadRow(
        string ThreadId,
        string? ProjectId,
        string? Title,
        string? DefaultProvider,
        DateTime UpdatedUtc,
        string? ArchivedAt,
        string? DeletedAt,
        string? Model,
        string? ProviderInstanceId,
        string? WorktreePath,
        string? ParentThreadId,
        DateTime CreatedUtc);

    private sealed record RunRow(
        string RunId,
        string ThreadId,
        long Ordinal,
        string? Provider,
        string Status,
        DateTime RequestedUtc,
        DateTime CompletedUtc);

    private sealed record PendingRequestRow(string Kind, string Status, string? PayloadJson);

    private sealed record SubagentRow(
        string SubagentId,
        string ParentThreadId,
        string? RunId,
        string? ChildThreadId,
        string? Provider,
        string Status,
        DateTime StartedUtc,
        DateTime CompletedUtc,
        DateTime UpdatedUtc,
        string? PayloadJson);

    private static Dictionary<string, ProjectRow> ReadProjects(SqliteConnection conn)
    {
        var map = new Dictionary<string, ProjectRow>(StringComparer.Ordinal);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select project_id, title, workspace_root from projection_projects";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = ReadStr(reader, 0);
                if (string.IsNullOrEmpty(id)) continue;
                map[id] = new ProjectRow(id, ReadNullableStr(reader, 1), ReadNullableStr(reader, 2));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read projects failed: " + ex.Message);
        }
        return map;
    }

    private static Dictionary<string, ThreadRow> ReadThreads(SqliteConnection conn)
    {
        var map = new Dictionary<string, ThreadRow>(StringComparer.Ordinal);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select thread_id, project_id, title, default_provider, updated_at, archived_at, deleted_at, payload_json " +
                "from orchestration_v2_projection_threads";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = ReadStr(reader, 0);
                if (string.IsNullOrEmpty(id)) continue;

                var payload = ReadNullableStr(reader, 7);
                ParseThreadPayload(payload, out var model, out var instanceId, out var worktreePath,
                    out var parentThreadId, out var createdUtc);

                map[id] = new ThreadRow(
                    id,
                    ReadNullableStr(reader, 1),
                    ReadNullableStr(reader, 2),
                    ReadNullableStr(reader, 3),
                    ParseIso(ReadNullableStr(reader, 4)),
                    ReadNullableStr(reader, 5),
                    ReadNullableStr(reader, 6),
                    model,
                    instanceId,
                    worktreePath,
                    parentThreadId,
                    createdUtc);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read threads failed: " + ex.Message);
        }
        return map;
    }

    private static Dictionary<string, RunRow> ReadLatestRuns(SqliteConnection conn)
    {
        var map = new Dictionary<string, RunRow>(StringComparer.Ordinal);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select run_id, thread_id, ordinal, provider, status, requested_at, completed_at " +
                "from orchestration_v2_projection_runs";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var runId = ReadStr(reader, 0);
                var threadId = ReadStr(reader, 1);
                if (string.IsNullOrEmpty(threadId)) continue;

                long ordinal = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                var row = new RunRow(
                    runId,
                    threadId,
                    ordinal,
                    ReadNullableStr(reader, 3),
                    ReadStr(reader, 4),
                    ParseIso(ReadNullableStr(reader, 5)),
                    ParseIso(ReadNullableStr(reader, 6)));

                if (!map.TryGetValue(threadId, out var existing) ||
                    row.Ordinal > existing.Ordinal ||
                    (row.Ordinal == existing.Ordinal && row.RequestedUtc > existing.RequestedUtc))
                {
                    map[threadId] = row;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read runs failed: " + ex.Message);
        }
        return map;
    }

    private static Dictionary<string, PendingRequestRow> ReadPendingRequests(SqliteConnection conn)
    {
        var map = new Dictionary<string, PendingRequestRow>(StringComparer.Ordinal);
        try
        {
            var cols = TableColumns(conn, "orchestration_v2_projection_runtime_requests");
            if (!cols.Contains("thread_id") || !cols.Contains("status"))
                return map;

            bool hasKind = cols.Contains("kind");
            bool hasResolvedAt = cols.Contains("resolved_at");
            bool hasPayload = cols.Contains("payload_json");

            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select thread_id, " +
                (hasKind ? "kind, " : "'' as kind, ") +
                "status, " +
                (hasResolvedAt ? "resolved_at, " : "null as resolved_at, ") +
                (hasPayload ? "payload_json " : "null as payload_json ") +
                "from orchestration_v2_projection_runtime_requests";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var threadId = ReadStr(reader, 0);
                if (string.IsNullOrEmpty(threadId)) continue;
                var kind = ReadStr(reader, 1);
                var status = ReadStr(reader, 2);
                var resolvedAt = ReadNullableStr(reader, 3);
                var payload = ReadNullableStr(reader, 4);

                if (!IsPendingRequest(status, resolvedAt)) continue;
                map[threadId] = new PendingRequestRow(kind, status, payload);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read runtime requests failed: " + ex.Message);
        }
        return map;
    }

    private static (Dictionary<string, List<SubagentRow>> ByParent, HashSet<string> ChildThreadIds)
        ReadSubagents(SqliteConnection conn)
    {
        var byParent = new Dictionary<string, List<SubagentRow>>(StringComparer.Ordinal);
        var childIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select subagent_id, thread_id, run_id, child_thread_id, provider, status, " +
                "       started_at, completed_at, updated_at, payload_json " +
                "from orchestration_v2_projection_subagents";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var subId = ReadStr(reader, 0);
                var parentId = ReadStr(reader, 1);
                if (string.IsNullOrEmpty(subId) || string.IsNullOrEmpty(parentId)) continue;

                var childId = ReadNullableStr(reader, 3);
                if (!string.IsNullOrWhiteSpace(childId))
                    childIds.Add(childId!);

                var row = new SubagentRow(
                    subId,
                    parentId,
                    ReadNullableStr(reader, 2),
                    childId,
                    ReadNullableStr(reader, 4),
                    ReadStr(reader, 5),
                    ParseIso(ReadNullableStr(reader, 6)),
                    ParseIso(ReadNullableStr(reader, 7)),
                    ParseIso(ReadNullableStr(reader, 8)),
                    ReadNullableStr(reader, 9));

                if (!byParent.TryGetValue(parentId, out var list))
                {
                    list = new List<SubagentRow>();
                    byParent[parentId] = list;
                }
                list.Add(row);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read subagents failed: " + ex.Message);
        }
        return (byParent, childIds);
    }

    /// <summary>thread_id -> the provider's own session id (Claude sessionId, Codex/Antigravity id).</summary>
    private static Dictionary<string, string> ReadNativeIds(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select thread_id, json_extract(payload_json, '$.nativeThreadRef.nativeId') " +
                "from orchestration_v2_projection_provider_threads order by updated_at";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                    map[reader.GetString(0)] = reader.GetString(1);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read provider threads failed: " + ex.Message);
        }
        return map;
    }

    private static HashSet<string> TableColumns(SqliteConnection conn, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"pragma table_info({tableName})";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var name = ReadNullableStr(reader, 1);
                if (!string.IsNullOrEmpty(name)) cols.Add(name!);
            }
        }
        catch { /* missing table */ }
        return cols;
    }

    // ---------- session assembly ----------

    private static AgentSession? BuildSession(
        SqliteConnection conn,
        ThreadRow thread,
        Dictionary<string, ProjectRow> projects,
        Dictionary<string, ThreadRow> allThreads,
        Dictionary<string, RunRow> latestRuns,
        Dictionary<string, PendingRequestRow> pendingRequests,
        Dictionary<string, List<SubagentRow>> subagentsByParent,
        DateTime nowUtc)
    {
        latestRuns.TryGetValue(thread.ThreadId, out var latestRun);

        // Build subagent entries and track their freshest activity (including child threads).
        var subagentInfos = new List<SubagentInfo>();
        DateTime latestSubActivity = default;
        PendingRequestRow? childPendingReq = null;

        if (subagentsByParent.TryGetValue(thread.ThreadId, out var rawSubs))
        {
            foreach (var raw in rawSubs)
            {
                ThreadRow? childThread = null;
                if (!string.IsNullOrWhiteSpace(raw.ChildThreadId))
                    allThreads.TryGetValue(raw.ChildThreadId!, out childThread);

                RunRow? childRun = null;
                if (!string.IsNullOrWhiteSpace(raw.ChildThreadId))
                    latestRuns.TryGetValue(raw.ChildThreadId!, out childRun);

                PendingRequestRow? subPending = null;
                if (!string.IsNullOrWhiteSpace(raw.ChildThreadId))
                    pendingRequests.TryGetValue(raw.ChildThreadId!, out subPending);

                var subStatus = subPending is not null
                    ? SessionStatus.NeedsYou
                    : MapSubagentStatus(raw.Status);

                var subActivity = MaxUtc(
                    raw.UpdatedUtc,
                    raw.CompletedUtc,
                    raw.StartedUtc,
                    childThread?.UpdatedUtc ?? default,
                    childRun?.CompletedUtc ?? default,
                    childRun?.RequestedUtc ?? default);

                bool isLive = subStatus is SessionStatus.Working or SessionStatus.NeedsYou;
                if (isLive)
                {
                    // A crashed T3 can leave a subagent marked 'running' forever; ignore if stale.
                    if (subActivity != default && nowUtc - subActivity > WorkingKeep)
                        continue;
                }
                else
                {
                    bool fromLatestRun = latestRun is not null &&
                                         !string.IsNullOrEmpty(raw.RunId) &&
                                         string.Equals(raw.RunId, latestRun.RunId, StringComparison.Ordinal);
                    bool recentFinished = subActivity != default && nowUtc - subActivity <= IdleKeep;
                    if (!fromLatestRun && !recentFinished)
                        continue;
                }

                if (subActivity > latestSubActivity)
                    latestSubActivity = subActivity;
                if (subPending is not null && childPendingReq is null)
                    childPendingReq = subPending;

                ParseSubagentPayload(raw.PayloadJson, out var subTitle, out var subModel);
                var title = FirstNonEmpty(subTitle, childThread?.Title, "Subagent")!;
                var agent = NormalizeProvider(FirstNonEmpty(raw.Provider, childThread?.DefaultProvider, childThread?.ProviderInstanceId));
                var model = CleanModel(FirstNonEmpty(subModel, childThread?.Model));
                var started = raw.StartedUtc != default ? raw.StartedUtc : raw.UpdatedUtc;

                subagentInfos.Add(new SubagentInfo(
                    raw.SubagentId,
                    Squash(FirstLine(title), 80),
                    agent,
                    model,
                    subStatus,
                    started));
            }
        }

        subagentInfos = subagentInfos
            .OrderBy(sa => Rank(sa.Status))
            .ThenByDescending(sa => sa.StartedUtc)
            .ThenBy(sa => sa.Id, StringComparer.Ordinal)
            .ToList();

        // Fast freshness pre-check before hitting turn_items.
        var coarseActivity = MaxUtc(
            thread.UpdatedUtc,
            latestRun?.CompletedUtc ?? default,
            latestRun?.RequestedUtc ?? default,
            latestSubActivity);

        bool hasParentPending = pendingRequests.TryGetValue(thread.ThreadId, out var pendingReq);
        bool anySubLive = subagentInfos.Any(sa => sa.Status is SessionStatus.Working or SessionStatus.NeedsYou);
        bool anySubNeedsYou = subagentInfos.Any(sa => sa.Status == SessionStatus.NeedsYou);
        bool runLive = latestRun is not null && IsLiveRunStatus(latestRun.Status);

        SessionStatus status;
        if (hasParentPending || anySubNeedsYou)
            status = SessionStatus.NeedsYou;
        else if (runLive || anySubLive)
            status = SessionStatus.Working;
        else
            status = SessionStatus.Finished;

        var keep = status is SessionStatus.Working or SessionStatus.NeedsYou ? WorkingKeep : IdleKeep;

        // Only query turn items when the thread could plausibly be within the keep window.
        if (coarseActivity != default && nowUtc - coarseActivity > WorkingKeep)
            return null;

        var turnInfo = ReadTurnInfo(conn, thread.ThreadId);
        var lastActivity = MaxUtc(coarseActivity, turnInfo.LatestUpdatedUtc);
        if (lastActivity == default || nowUtc - lastActivity > keep)
            return null;

        // Cwd & project name: worktreePath overrides project workspace_root.
        ProjectRow? project = null;
        if (!string.IsNullOrWhiteSpace(thread.ProjectId))
            projects.TryGetValue(thread.ProjectId!, out project);

        var cwd = FirstNonEmpty(thread.WorktreePath, project?.WorkspaceRoot) ?? "";
        var projectName = !string.IsNullOrWhiteSpace(cwd)
            ? ProjectNameOf(cwd)
            : FirstNonEmpty(project?.Title, "session")!;

        var rawProvider = FirstNonEmpty(latestRun?.Provider, thread.DefaultProvider, thread.ProviderInstanceId);
        var agentName = NormalizeProvider(rawProvider) ?? "claude";
        var modelName = CleanModel(thread.Model);

        // Current tool / target / thinking / summary.
        string? currentTool = null;
        string? currentTarget = null;
        bool isThinking = false;
        bool needsApproval = false;
        string summary;

        if (status == SessionStatus.NeedsYou)
        {
            var effectiveReq = pendingReq ?? childPendingReq;
            needsApproval = IsApprovalRequest(effectiveReq);
            var askText = ExtractPendingText(effectiveReq)
                          ?? (needsApproval ? "Waiting for approval" : "Waiting for your answer");
            currentTool = needsApproval ? "approval" : "question";
            currentTarget = askText;
            summary = Squash(askText, 120);
        }
        else if (status == SessionStatus.Working)
        {
            if (!string.IsNullOrEmpty(turnInfo.RunningTool))
            {
                currentTool = turnInfo.RunningTool;
                currentTarget = turnInfo.RunningTarget;
                isThinking = false;
                summary = currentTarget ?? currentTool!;
            }
            else
            {
                // Running reasoning item, or no running tool item -> thinking.
                isThinking = true;
                var liveSubs = subagentInfos.Count(sa => sa.Status is SessionStatus.Working or SessionStatus.NeedsYou);
                summary = liveSubs > 0 && !runLive
                    ? $"Running {liveSubs} subagent{(liveSubs == 1 ? "" : "s")}"
                    : "Working…";
            }
        }
        else
        {
            summary = Squash(FirstNonEmpty(turnInfo.LastAssistantText, thread.Title, "Done")!, 100);
        }

        var startedUtc = thread.CreatedUtc != default
            ? thread.CreatedUtc
            : (latestRun?.RequestedUtc ?? lastActivity);
        if (startedUtc == default) startedUtc = lastActivity;

        return new AgentSession
        {
            SessionId = "t3:" + thread.ThreadId,
            Agent = agentName,
            Host = "t3code",
            HostLabel = "T3 Code",
            Model = modelName,
            Cwd = cwd,
            ProjectName = projectName,
            Entrypoint = "t3-code",
            Pid = 0,
            Status = status,
            IsThinking = isThinking,
            NeedsApproval = needsApproval,
            CurrentTool = currentTool,
            CurrentTarget = currentTarget,
            LastMessage = summary,
            StartedUtc = startedUtc,
            LastActivityUtc = lastActivity,
            Subagents = subagentInfos,
        };
    }

    // ---------- turn items ----------

    private sealed class TurnInfo
    {
        public DateTime LatestUpdatedUtc;
        public string? RunningTool;
        public string? RunningTarget;
        public bool HasRunningReasoning;
        public string? LastAssistantText;
    }

    private static TurnInfo ReadTurnInfo(SqliteConnection conn, string threadId)
    {
        var info = new TurnInfo();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select type, status, updated_at, payload_json " +
                "from orchestration_v2_projection_turn_items " +
                "where thread_id = $tid " +
                "order by updated_at desc " +
                "limit 40";
            cmd.Parameters.AddWithValue("$tid", threadId);

            using var reader = cmd.ExecuteReader();
            DateTime runningToolAt = default;
            DateTime lastAssistantAt = default;

            while (reader.Read())
            {
                var type = ReadStr(reader, 0);
                var status = ReadStr(reader, 1);
                var updated = ParseIso(ReadNullableStr(reader, 2));
                var payload = ReadNullableStr(reader, 3);

                if (updated > info.LatestUpdatedUtc)
                    info.LatestUpdatedUtc = updated;

                if (type == "assistant_message" &&
                    (info.LastAssistantText is null || updated > lastAssistantAt))
                {
                    var text = ExtractAssistantText(payload);
                    if (!string.IsNullOrEmpty(text))
                    {
                        info.LastAssistantText = text;
                        lastAssistantAt = updated;
                    }
                }

                if (!IsRunningItemStatus(status))
                    continue;

                if (type == "reasoning")
                {
                    info.HasRunningReasoning = true;
                    continue;
                }

                // T3 leaves todo_list in 'running' status throughout a turn; skip it
                // so real tool calls or reasoning win.
                if (type is "todo_list" or "checkpoint" or "system_notice" or "user_message" or "assistant_message")
                    continue;

                if (info.RunningTool is null || updated > runningToolAt)
                {
                    var (tool, target) = DescribeRunningTurnItem(type, payload);
                    if (!string.IsNullOrEmpty(tool))
                    {
                        info.RunningTool = tool;
                        info.RunningTarget = target;
                        runningToolAt = updated;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("t3store: read turn items failed: " + ex.Message);
        }
        return info;
    }

    private static (string? Tool, string? Target) DescribeRunningTurnItem(string type, string? payloadJson)
    {
        JsonElement root = default;
        JsonDocument? doc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(payloadJson))
            {
                doc = JsonDocument.Parse(payloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    root = doc.RootElement;
            }

            switch (type)
            {
                case "command_execution":
                {
                    var title = GetString(root, "title");
                    var input = GetString(root, "input");
                    var cmd = !string.IsNullOrEmpty(title) ? title : input;
                    return ("Bash", "Running " + ShortCommand(cmd));
                }

                case "file_change":
                {
                    var filePath = FirstNonEmpty(GetString(root, "fileName"), GetString(root, "path"), GetString(root, "filePath"));
                    var file = string.IsNullOrEmpty(filePath) ? null : Path.GetFileName(filePath!.TrimEnd('\\', '/'));
                    return ("Edit", "Editing " + (file ?? "a file"));
                }

                case "dynamic_tool":
                {
                    var toolName = FirstNonEmpty(GetString(root, "toolName"), GetString(root, "name"), "tool")!;
                    var title = GetString(root, "title");
                    JsonElement input = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("input", out var inp)
                        ? inp : default;
                    return (toolName, TargetPhrase(toolName, input, title));
                }

                case "subagent":
                {
                    var title = GetString(root, "title");
                    var target = !string.IsNullOrEmpty(title)
                        ? Squash(FirstLine(title), 60)
                        : "Running a subagent";
                    return ("Subagent", target);
                }

                default:
                    return (null, null);
            }
        }
        catch (JsonException)
        {
            return (type, null);
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private static string? TargetPhrase(string tool, JsonElement input, string? fallbackTitle)
    {
        var path = FirstNonEmpty(
            GetString(input, "path"),
            GetString(input, "Path"),
            GetString(input, "file_path"),
            GetString(input, "filePath"),
            GetString(input, "file"));
        var pattern = FirstNonEmpty(GetString(input, "pattern"), GetString(input, "query"));
        var command = FirstNonEmpty(GetString(input, "command"), GetString(input, "description"));
        var file = string.IsNullOrEmpty(path) ? null : Path.GetFileName(path!.TrimEnd('\\', '/'));

        var lower = tool.ToLowerInvariant();
        if (lower.Contains("delegate_task"))
        {
            var title = GetString(input, "title");
            return !string.IsNullOrEmpty(title)
                ? "Delegating " + Squash(FirstLine(title), 45)
                : "Running a subagent";
        }

        return lower switch
        {
            "read" or "read_file" or "view" or "view_file" => "Reading " + (file ?? "a file"),
            "write" or "write_file" or "write_to_file" or "create" => "Writing " + (file ?? "a file"),
            "edit" or "edit_file" or "patch" or "str_replace" or "multiedit" => "Editing " + (file ?? "a file"),
            "glob" or "list" or "find" => "Finding " + Squash(FirstLine(pattern ?? "files"), 40),
            "grep" or "search" or "ripgrep" or "grep_search" => "Searching " + Squash(FirstLine(pattern ?? "the code"), 40),
            "shell" or "bash" or "powershell" or "exec" or "run" or "run_command" => "Running " + ShortCommand(command),
            _ => !string.IsNullOrEmpty(fallbackTitle) ? Squash(FirstLine(fallbackTitle!), 60) : "Running " + tool,
        };
    }

    // ---------- payload parsing ----------

    private static void ParseThreadPayload(
        string? json,
        out string? model,
        out string? providerInstanceId,
        out string? worktreePath,
        out string? parentThreadId,
        out DateTime createdUtc)
    {
        model = null;
        providerInstanceId = null;
        worktreePath = null;
        parentThreadId = null;
        createdUtc = default;

        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("modelSelection", out var ms) && ms.ValueKind == JsonValueKind.Object)
            {
                model = FirstNonEmpty(GetString(ms, "model"));
                providerInstanceId = FirstNonEmpty(GetString(ms, "instanceId"), GetString(ms, "provider"));
            }
            model ??= FirstNonEmpty(GetString(root, "model"));
            providerInstanceId ??= FirstNonEmpty(GetString(root, "providerInstanceId"));

            // Real DB uses camelCase worktreePath; also accept snake_case worktree_path.
            worktreePath = FirstNonEmpty(GetString(root, "worktreePath"), GetString(root, "worktree_path"));

            if (root.TryGetProperty("lineage", out var lineage) && lineage.ValueKind == JsonValueKind.Object)
                parentThreadId = FirstNonEmpty(GetString(lineage, "parentThreadId"), GetString(lineage, "parent_thread_id"));
            parentThreadId ??= FirstNonEmpty(GetString(root, "parentThreadId"), GetString(root, "parent_thread_id"));

            createdUtc = ParseIso(FirstNonEmpty(GetString(root, "createdAt"), GetString(root, "created_at")));
        }
        catch (JsonException) { }
    }

    private static void ParseSubagentPayload(string? json, out string? title, out string? model)
    {
        title = null;
        model = null;
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            title = FirstNonEmpty(GetString(root, "title"), GetString(root, "role"), GetString(root, "name"));
            model = FirstNonEmpty(GetString(root, "model"));
            if (model is null && root.TryGetProperty("modelSelection", out var ms) && ms.ValueKind == JsonValueKind.Object)
                model = FirstNonEmpty(GetString(ms, "model"));
        }
        catch (JsonException) { }
    }

    private static string? ExtractAssistantText(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var text = FirstNonEmpty(GetString(root, "text"), GetString(root, "message"));
            if (string.IsNullOrEmpty(text)) return null;
            var line = FirstLine(text!);
            return line.Length > 0 ? line : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ExtractPendingText(PendingRequestRow? req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.PayloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(req.PayloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            foreach (var key in new[] { "question", "title", "prompt", "description", "message", "command", "summary" })
            {
                var s = GetString(root, key);
                var line = FirstLine(s);
                if (line.Length > 0) return Squash(line, 120);
            }
            if (root.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qs.EnumerateArray())
                {
                    var s = FirstNonEmpty(GetString(q, "question"), GetString(q, "prompt"), GetString(q, "header"));
                    var line = FirstLine(s ?? "");
                    if (line.Length > 0) return Squash(line, 120);
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    // ---------- status & provider normalization ----------

    internal static string? NormalizeProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return null;
        var p = provider.Trim().ToLowerInvariant();
        if (p == "claudeagent" || p.Contains("claude")) return "claude";
        if (p.Contains("codex") || p == "openai") return "codex";
        if (p.Contains("antigravity") || p.Contains("gemini")) return "antigravity";
        if (p.Contains("cursor")) return "cursor";
        if (p.Contains("opencode")) return "opencode";
        return p;
    }

    private static bool IsLiveRunStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "running" or "starting" or "queued" or "pending" or "preparing" or "in_progress" or "working" => true,
        _ => false,
    };

    private static bool IsRunningItemStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "running" or "pending" or "in_progress" or "streaming" => true,
        _ => false,
    };

    private static SessionStatus MapSubagentStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "running" or "starting" or "queued" or "pending" or "preparing" or "in_progress" or "working" => SessionStatus.Working,
        "waiting" or "needs_you" or "approval" or "blocked" => SessionStatus.NeedsYou,
        _ => SessionStatus.Finished,
    };

    private static bool IsPendingRequest(string? status, string? resolvedAt)
    {
        if (!string.IsNullOrWhiteSpace(resolvedAt)) return false;
        return status?.Trim().ToLowerInvariant() switch
        {
            "resolved" or "completed" or "answered" or "approved" or "denied"
                or "rejected" or "cancelled" or "canceled" or "dismissed" or "expired" or "failed" => false,
            _ => true,
        };
    }

    private static bool IsApprovalRequest(PendingRequestRow? req)
    {
        if (req is null) return false;
        var kind = req.Kind.ToLowerInvariant();
        return kind.Contains("approval") || kind.Contains("permission") || kind.Contains("confirm");
    }

    // ---------- small helpers ----------

    private static string? CleanModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var trimmed = model.Trim();
        return trimmed.Contains('/') ? trimmed[(trimmed.LastIndexOf('/') + 1)..] : trimmed;
    }

    private static string ReadStr(SqliteDataReader r, int i)
        => r.IsDBNull(i) ? "" : r.GetString(i);

    private static string? ReadNullableStr(SqliteDataReader r, int i)
        => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTime ParseIso(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return default;
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
            return dto.UtcDateTime;
        return default;
    }

    private static DateTime MaxUtc(params DateTime[] values)
    {
        DateTime max = default;
        foreach (var v in values)
            if (v > max) max = v;
        return max;
    }

    private static string GetString(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c)) return c;
        return null;
    }

    private static string FirstLine(string text)
    {
        var idx = text.IndexOfAny(new[] { '\r', '\n' });
        return (idx >= 0 ? text[..idx] : text).Trim();
    }

    private static string ShortCommand(string? command)
    {
        var line = FirstLine(command ?? "");
        if (line.Length == 0) return "a command";
        return line.Length <= 48 ? line : line[..45] + "…";
    }

    private static string Squash(string text, int max)
    {
        text = text.Trim();
        return text.Length <= max ? text : text[..Math.Max(0, max - 1)] + "…";
    }

    private static string ProjectNameOf(string cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "session";
        var trimmed = cwd.TrimEnd('\\', '/');
        var cut = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        var name = cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(name) ? "session" : name;
    }
}
