using System.Collections.Concurrent;
using System.Globalization;
using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Usage;
using Microsoft.Data.Sqlite;

// Lets the test project call the tailBytes overload and inspect the cache.
// InternalsVisibleTo is AllowMultiple, so other files declaring it too is fine.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AgentNotch.Tests")]

namespace AgentNotch.App.Sessions;

/// <summary>
/// Codex CLI/IDE rollout-session collector — a faithful C# port of the proven
/// Electron collector (collectors/codex-tasks.js). Codex writes one rollout
/// *.jsonl per session under ~\.codex\sessions\yyyy\MM\dd\; the tail of that
/// file says what the agent is doing right now. Pure static parsing over temp
/// fixture-testable inputs; never throws.
/// </summary>
public static class CodexTail
{
    /// <summary>Initial tail window per rollout file (doubles backwards when needed).</summary>
    public const int TailBytes = 1024 * 1024;

    /// <summary>
    /// ANY session (working or not) whose rollout mtime is older than this is a
    /// leftover — dropped. A stale unmatched task_started usually means Codex was
    /// killed mid-turn.
    /// </summary>
    public static readonly TimeSpan IdleKeep = TimeSpan.FromMinutes(10);

    /// <summary>Only the newest rollout files are considered per poll.</summary>
    private const int MaxFiles = 60;

    /// <summary>Sanity cap for the backwards-doubling tail window.</summary>
    private const long MaxGrowBytes = 512L * 1024 * 1024;

    // ---------- public entry ----------

    /// <summary>
    /// Scans <paramref name="sessionsDir"/> (~\.codex\sessions) for the 20 newest
    /// rollout *.jsonl files and returns one <see cref="AgentSession"/> per live
    /// session, newest-first. Sub-agent rollouts (thread_source != "user"), files
    /// with no lifecycle event, and anything idle beyond <see cref="IdleKeep"/>
    /// are dropped. Never throws.
    /// </summary>
    private static volatile IReadOnlyList<UsageWindow> _latestUsage = Array.Empty<UsageWindow>();
    private static DateTime _latestUsageMtimeUtc = DateTime.MinValue;
    private static volatile string _latestUsageDir = "";

    /// <summary>Latest known Codex rate-limit windows (5h / 7d), rolled over against <paramref name="nowUtc"/>.</summary>
    public static IReadOnlyList<UsageWindow> GetLatestUsage(string sessionsDir, DateTime nowUtc)
    {
        if (_latestUsage.Count == 0 && Directory.Exists(sessionsDir))
        {
            try
            {
                foreach (var file in ListRecentFiles(sessionsDir).Take(5))
                {
                    _ = CollectOne(file.Path, file.MtimeUtc, file.Size, TailBytes);
                    if (_latestUsage.Count > 0) break;
                }
            }
            catch { }
        }
        return ClaudeUsageClient.RollOver(_latestUsage, nowUtc);
    }

    public static List<AgentSession> Collect(string sessionsDir, DateTime nowUtc)
        => Collect(sessionsDir, nowUtc, TailBytes);

    /// <summary>
    /// Full production collector: tails rollouts, links delegated subagents via both
    /// <c>session_meta</c> and <c>state_5.sqlite</c> (<c>thread_spawn_edges</c>),
    /// checks <c>sqlite/codex.db</c> (<c>active_chat_turns</c>) for chat-mode turns,
    /// elevates parent status when subagents are working, and keeps parallel active
    /// chats in the same workspace visible.
    /// </summary>
    public static List<AgentSession> CollectWithSubagents(string sessionsDir, string? codexHome, DateTime nowUtc)
    {
        var raw = CollectInternal(sessionsDir, nowUtc, TailBytes);
        return LinkSubagentsAndChats(raw, codexHome, nowUtc);
    }

    private static long _lastPruneMs;
    private const long PruneIntervalMs = 60_000;

    /// <summary>Testable overload: <paramref name="tailBytes"/> is the initial tail window.</summary>
    internal static List<AgentSession> Collect(string sessionsDir, DateTime nowUtc, int tailBytes)
    {
        var parsed = CollectInternal(sessionsDir, nowUtc, tailBytes);
        return LinkSubagentsAndChats(parsed, codexHome: null, nowUtc);
    }

    private static List<ParsedRollout> CollectInternal(string sessionsDir, DateTime nowUtc, int tailBytes)
    {
        var items = new List<ParsedRollout>();
        try
        {
            // Periodically evict cache entries whose rollout file vanished (avoids 300+ File.Exists calls every 2s).
            long tick = Environment.TickCount64;
            if (tick - Interlocked.Read(ref _lastPruneMs) >= PruneIntervalMs)
            {
                Interlocked.Exchange(ref _lastPruneMs, tick);
                foreach (var key in Cache.Keys)
                    if (!File.Exists(key)) Cache.TryRemove(key, out _);
                foreach (var key in ActivityCache.Keys)
                    if (!File.Exists(key)) ActivityCache.TryRemove(key, out _);
            }

            var rawItems = new List<ParsedRollout>();
            IReadOnlyList<UsageWindow> batchUsage = Array.Empty<UsageWindow>();
            DateTime batchUsageUtc = DateTime.MinValue;

            foreach (var file in ListRecentFiles(sessionsDir))
            {
                var parsed = CollectOneParsed(file.Path, file.MtimeUtc, file.Size, tailBytes);
                if (parsed is null) continue;
                var session = parsed.Session;
                var keep = session.Subagents.Any(s => s.Status == SessionStatus.Working)
                    ? TimeSpan.FromMinutes(45)
                    : IdleKeep;
                if (nowUtc - session.LastActivityUtc > keep) continue;
                if (session.Usage.Count > 0 && session.LastActivityUtc >= batchUsageUtc)
                {
                    batchUsage = session.Usage;
                    batchUsageUtc = session.LastActivityUtc;
                }
                rawItems.Add(parsed);
            }

            if (batchUsage.Count > 0 && (batchUsageUtc >= _latestUsageMtimeUtc || !string.Equals(_latestUsageDir, sessionsDir, StringComparison.OrdinalIgnoreCase)))
            {
                _latestUsage = batchUsage;
                _latestUsageMtimeUtc = batchUsageUtc;
                _latestUsageDir = sessionsDir;
            }

            IReadOnlyList<UsageWindow> dirFallbackUsage = string.Equals(_latestUsageDir, sessionsDir, StringComparison.OrdinalIgnoreCase)
                ? _latestUsage
                : Array.Empty<UsageWindow>();

            foreach (var parsed in rawItems)
            {
                var session = parsed.Session;
                IReadOnlyList<UsageWindow> rawUsage = batchUsage.Count > 0 && (session.Usage.Count == 0 || batchUsageUtc > session.LastActivityUtc)
                    ? batchUsage
                    : session.Usage.Count > 0
                        ? session.Usage
                        : dirFallbackUsage;
                if (rawUsage.Count > 0)
                {
                    var rolled = ClaudeUsageClient.RollOver(rawUsage, nowUtc);
                    if (!UsageEqual(session.Usage, rolled))
                    {
                        var cloned = CloneSession(session);
                        cloned.Usage = rolled;
                        items.Add(parsed with { Session = cloned });
                        continue;
                    }
                }
                items.Add(parsed);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("codex: collect failed: " + ex.Message);
        }
        return items.OrderByDescending(p => p.Session.LastActivityUtc).ToList();
    }

    private static AgentSession CloneSession(AgentSession s) => s.ShallowCopy();

    private static bool UsageEqual(IReadOnlyList<UsageWindow> a, IReadOnlyList<UsageWindow> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    // ---------- per-file cache ----------

    internal sealed record ParsedRollout(
        AgentSession Session,
        string ThreadId,
        string? ParentThreadId,
        string? AgentLabel);

    internal sealed record CacheEntry(DateTime MtimeUtc, long Size, ParsedRollout? Parsed)
    {
        public AgentSession? Session => Parsed?.Session;
    }

    /// <summary>
    /// Full path -> (mtime, size, parsed result). Rollouts only change by
    /// appending, so an unchanged (mtime, size) pair means the parse — including
    /// a "skip this file" null — is still valid and the file is not re-read.
    /// </summary>
    internal static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parses one rollout file via the cache. Null = not a live user session.</summary>
    internal static AgentSession? CollectOne(string path, DateTime mtimeUtc, long size, int tailBytes)
        => CollectOneParsed(path, mtimeUtc, size, tailBytes)?.Session;

    private static ParsedRollout? CollectOneParsed(string path, DateTime mtimeUtc, long size, int tailBytes)
    {
        if (Cache.TryGetValue(path, out var hit) && hit.MtimeUtc == mtimeUtc && hit.Size == size)
            return hit.Parsed;

        ParsedRollout? parsed = null;
        try
        {
            parsed = Parse(path, mtimeUtc, tailBytes);
        }
        catch (Exception ex)
        {
            AppLog.Write("codex: parse of " + path + " failed: " + ex.Message);
        }
        Cache[path] = new CacheEntry(mtimeUtc, size, parsed);
        return parsed;
    }

    // ---------- discovery ----------

    private readonly record struct RolloutFile(string Path, long Size, DateTime MtimeUtc);
    private sealed record ActivityStamp(DateTime MtimeUtc, long Size, DateTime ActivityUtc);
    private static readonly ConcurrentDictionary<string, ActivityStamp> ActivityCache =
        new(StringComparer.OrdinalIgnoreCase);

    // Windows may defer mtime updates until Codex closes its append handle.
    // Probe only the tail of changed files, and use event timestamps for ranking.
    private static DateTime ActivityOf(RolloutFile file)
    {
        if (ActivityCache.TryGetValue(file.Path, out var cached)
            && cached.MtimeUtc == file.MtimeUtc && cached.Size == file.Size)
            return cached.ActivityUtc;
        var activity = file.MtimeUtc;
        try
        {
            using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            int count = (int)Math.Min(stream.Length, 64 * 1024);
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, count));
            try
            {
                stream.Position = stream.Length - count;
                stream.ReadExactly(buffer, 0, count);
                activity = LatestTimestamp(TranscriptTail.ParseLines(buffer, 0, count), activity);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch { /* A racing/incomplete write retains filesystem fallback. */ }
        ActivityCache[file.Path] = new ActivityStamp(file.MtimeUtc, file.Size, activity);
        return activity;
    }

    private static DateTime LatestTimestamp(IEnumerable<JsonElement> events, DateTime fallback)
    {
        var latest = fallback;
        foreach (var ev in events)
            if (DateTime.TryParse(GetString(ev, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var stamp)
                && stamp > latest)
                latest = stamp;
        return latest;
    }

    /// <summary>The <see cref="MaxFiles"/> newest *.jsonl under root (recursive), by activity.</summary>
    private static List<RolloutFile> ListRecentFiles(string root)
    {
        var files = new List<RolloutFile>();
        try
        {
            var dir = new DirectoryInfo(root);
            if (!dir.Exists) return files;
            foreach (var info in dir.EnumerateFiles("*.jsonl", SearchOption.AllDirectories))
            {
                try
                {
                    files.Add(new RolloutFile(info.FullName, info.Length, info.LastWriteTimeUtc));
                }
                catch
                {
                    // file vanished mid-scan — skip it
                }
            }
        }
        catch
        {
            // missing dir / permission race — no Codex sessions then
            return new List<RolloutFile>();
        }
        return files.OrderByDescending(ActivityOf).Take(MaxFiles).ToList();
    }

    // ---------- tail reading ----------

    /// <summary>
    /// Reads a tail of the rollout and parses it line-by-line. Long tool output can
    /// push the latest lifecycle event (task_started/task_complete) beyond the
    /// initial window, so the window DOUBLES backwards until a lifecycle event is
    /// included or the whole file is covered. Partial first line and malformed
    /// lines are tolerated. Never throws.
    /// </summary>
    internal static List<JsonElement> ReadEvents(string path, int tailBytes)
    {
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long size = fs.Length;
            long len = Math.Min(size, (long)tailBytes);
            while (true)
            {
                if (len <= 0) return new List<JsonElement>();
                int want = (int)Math.Min(len, MaxGrowBytes);
                // Pooled, and parsed straight from the bytes: the widening retry means
                // this window can reach MaxGrowBytes, and a fresh array plus a UTF-16
                // copy of it per poll is exactly the large-object churn that grew the
                // process. See TranscriptTail.ParseLines.
                var buf = ArrayPool<byte>.Shared.Rent(want);
                List<JsonElement> events;
                try
                {
                    fs.Position = Math.Max(0, size - want);
                    fs.ReadExactly(buf, 0, want);
                    events = TranscriptTail.ParseLines(buf, 0, want);
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
                if (events.Any(IsLifecycle) || want >= size || len >= MaxGrowBytes)
                    return events;
                len = Math.Min(size, len * 2);
            }
        }
        catch
        {
            return new List<JsonElement>();
        }
    }

    private static bool IsLifecycle(JsonElement ev)
    {
        if (GetString(ev, "type") != "event_msg") return false;
        var type = GetString(Payload(ev), "type");
        return type == "task_started" || type == "task_complete";
    }

    // ---------- rollout parsing ----------

    private static readonly Regex BgProcRunningRegex = new(
        @"^Process running with session ID\s+(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private readonly record struct CallBgMeta(string? CmdTitle, string? SessionId);

    /// <summary>One pass over the tail events -> session snapshot (JS collectOne).</summary>
    private static ParsedRollout? Parse(string path, DateTime mtimeUtc, int tailBytes)
    {
        var events = ReadEvents(path, tailBytes);
        if (events.Count == 0) return null;

        var id = FileId(path);
        string? cwd = null, model = null, threadSource = null;
        string? source = null, originator = null;
        string? parentThreadId = null, agentNickname = null, agentRole = null;
        string? lastMessage = null, lastTool = null, lastTarget = null;
        JsonElement? stateEvent = null;
        IReadOnlyList<UsageWindow> rateLimits = Array.Empty<UsageWindow>();
        var pending = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var callBgMeta = new Dictionary<string, CallBgMeta>(StringComparer.Ordinal);
        var activeBgProcs = new Dictionary<string, (string Title, DateTime StartedUtc)>(StringComparer.Ordinal);

        foreach (var ev in events)
        {
            var type = GetString(ev, "type");
            var p = Payload(ev);
            DateTime evTs = DateTime.TryParse(GetString(ev, "timestamp"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedStamp)
                ? parsedStamp
                : mtimeUtc;
            if (type == "session_meta")
            {
                id = Keep(Keep(GetString(p, "id"), GetString(p, "session_id")), id)!;
                cwd = Keep(StripExtendedPrefix(GetString(p, "cwd")), cwd);
                model = Keep(GetString(p, "model"), model);
                threadSource = Keep(GetString(p, "thread_source"), threadSource);
                source = Keep(GetString(p, "source"), source);
                originator = Keep(GetString(p, "originator"), originator);
                agentNickname = Keep(GetString(p, "agent_nickname"), agentNickname);
                agentRole = Keep(GetString(p, "agent_role"), agentRole);
                parentThreadId = Keep(GetString(p, "parent_thread_id"), parentThreadId);

                // Codex Desktop writes subagent lineage inside payload.source.subagent.thread_spawn
                if (p.ValueKind == JsonValueKind.Object &&
                    p.TryGetProperty("source", out var srcObj) &&
                    srcObj.ValueKind == JsonValueKind.Object &&
                    srcObj.TryGetProperty("subagent", out var subObj) &&
                    subObj.ValueKind == JsonValueKind.Object)
                {
                    if (subObj.TryGetProperty("thread_spawn", out var spawn) && spawn.ValueKind == JsonValueKind.Object)
                    {
                        parentThreadId = Keep(GetString(spawn, "parent_thread_id"), parentThreadId);
                        agentNickname = Keep(GetString(spawn, "agent_nickname"), agentNickname);
                        agentRole = Keep(GetString(spawn, "agent_role"), agentRole);
                    }
                    else
                    {
                        parentThreadId = Keep(GetString(subObj, "parent_thread_id"), parentThreadId);
                    }
                    threadSource ??= "subagent";
                }
            }
            else if (type == "turn_context")
            {
                cwd = Keep(StripExtendedPrefix(GetString(p, "cwd")), cwd);
                model = Keep(GetString(p, "model"), model);
            }
            else if (type == "event_msg")
            {
                var pt = GetString(p, "type");
                if (pt == "task_started" || pt == "task_complete")
                {
                    stateEvent = p;
                    pending.Clear();
                    lastTool = lastTarget = null;
                }
                else if (pt == "agent_message" && GetString(p, "phase") == "final_answer")
                    lastMessage = Keep(GetString(p, "message"), lastMessage);
                else if (pt == "token_count")
                {
                    var parsedLimits = ParseRateLimits(p);
                    if (parsedLimits.Count > 0)
                    {
                        rateLimits = parsedLimits;
                        if (mtimeUtc >= _latestUsageMtimeUtc)
                        {
                            _latestUsageMtimeUtc = mtimeUtc;
                            _latestUsage = parsedLimits;
                        }
                    }
                }
            }
            else if (type == "response_item")
            {
                var pt = GetString(p, "type");
                if (pt == "function_call" || pt == "custom_tool_call")
                {
                    var rawTool = GetString(p, "name");
                    var rawInput = GetString(p, "input") ?? GetString(p, "arguments");
                    var (parsedTool, parsedTarget) = ExtractActivity(rawTool, rawInput);
                    lastTool = Keep(parsedTool, lastTool);
                    lastTarget = Keep(parsedTarget, lastTarget);
                    var callId = Keep(GetString(p, "call_id"), GetString(p, "id"));
                    if (callId is not null)
                    {
                        pending[callId] = p;
                        TrackBgCallMeta(callId, rawTool, rawInput, callBgMeta);
                    }
                }
                else if (pt == "function_call_output" || pt == "custom_tool_call_output")
                {
                    if (GetString(p, "call_id") is { } callId)
                    {
                        pending.Remove(callId);
                        TrackBgCallOutput(callId, GetString(p, "output"), evTs, callBgMeta, activeBgProcs);
                    }
                }
            }
        }

        // Only internal safety-guardian and compaction threads stay hidden; user chats,
        // subagents, voice, review, automation, and exec threads are all surfaced.
        if (threadSource is { Length: > 0 } ts &&
            (ts.Equals("guardian", StringComparison.OrdinalIgnoreCase)
             || ts.Equals("compaction", StringComparison.OrdinalIgnoreCase)))
            return null;
        if (stateEvent is not { } state) return null;

        SessionStatus status;
        var stateType = GetString(state, "type");
        if (stateType == "task_started")
        {
            status = SessionStatus.Working;
            foreach (var call in pending.Values)
            {
                if (IsQuestionCall(call) || IsApprovalCall(call))
                {
                    status = SessionStatus.NeedsYou;
                    break;
                }
            }
        }
        else
        {
            lastMessage = Keep(GetString(state, "last_agent_message"), lastMessage);
            // The task is over. A question in its final message is not an active ask —
            // only a pending request_user_input / escalation call is (see above).
            status = SessionStatus.Finished;
        }

        var bgSubagents = activeBgProcs.Count > 0
            ? activeBgProcs
                .OrderByDescending(kv => kv.Value.StartedUtc)
                .Select(kv => new SubagentInfo("bg:" + kv.Key, kv.Value.Title, "bg-cmd", null, SessionStatus.Working, kv.Value.StartedUtc))
                .ToList()
            : (IReadOnlyList<SubagentInfo>)Array.Empty<SubagentInfo>();

        if (bgSubagents.Count > 0 && status == SessionStatus.Finished)
        {
            status = SessionStatus.Working;
            lastTool ??= "exec_command";
            lastTarget = bgSubagents.Count > 1
                ? $"{bgSubagents.Count} background commands running"
                : "Background cmd: " + bgSubagents[0].Title;
        }

        string summary;
        if (status == SessionStatus.Working)
            summary = lastTarget ?? (string.IsNullOrEmpty(lastTool) ? "Working…" : "Running " + lastTool);
        else if (status == SessionStatus.NeedsYou && stateType == "task_started")
            summary = "Waiting for your approval or answer";
        else
            summary = Squash(Keep(lastMessage, "Task complete")!, 100);

        bool vscode =
            (source?.Contains("vscode", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (originator?.Contains("vscode", StringComparison.OrdinalIgnoreCase) ?? false);

        var session = new AgentSession
        {
            SessionId = "codex:" + id,
            NativeId = id,
            Agent = "codex",
            Host = vscode ? "vscode" : null,
            Model = PrettyModel(model),
            Usage = rateLimits,
            Cwd = cwd ?? "",
            ProjectName = string.IsNullOrWhiteSpace(cwd) ? "Codex" : TranscriptTail.ProjectNameOf(cwd),
            Entrypoint = "",
            Pid = 0,
            Status = status,
            CurrentTool = status == SessionStatus.Working ? lastTool : null,
            CurrentTarget = status == SessionStatus.Working ? lastTarget : null,
            LastMessage = summary,
            TokensSpent = 0,
            StartedUtc = StartedFromName(path, mtimeUtc),
            LastActivityUtc = LatestTimestamp(events, mtimeUtc),
            IsThinking = status == SessionStatus.Working && pending.Count == 0 && bgSubagents.Count == 0,
            NeedsApproval = status == SessionStatus.NeedsYou && pending.Values.Any(IsApprovalCall),
            Subagents = bgSubagents,
        };

        var label = FormatAgentLabel(agentNickname, agentRole);
        return new ParsedRollout(session, id, parentThreadId, label);
    }

    private static void TrackBgCallMeta(
        string callId, string? rawTool, string? rawInput, Dictionary<string, CallBgMeta> map)
    {
        if (string.IsNullOrEmpty(rawTool) || string.IsNullOrEmpty(rawInput)) return;
        bool isExec = rawTool.Equals("exec_command", StringComparison.OrdinalIgnoreCase)
            || rawTool.Equals("shell_command", StringComparison.OrdinalIgnoreCase)
            || rawTool.Equals("exec", StringComparison.OrdinalIgnoreCase);
        bool isStdin = rawTool.Equals("write_stdin", StringComparison.OrdinalIgnoreCase);
        if (!isExec && !isStdin) return;

        try
        {
            using var doc = JsonDocument.Parse(rawInput);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (isExec)
            {
                var cmd = GetString(root, "cmd") ?? GetString(root, "command");
                if (!string.IsNullOrWhiteSpace(cmd))
                    map[callId] = new CallBgMeta(ShortCommand(cmd), null);
            }
            else if (isStdin && root.TryGetProperty("session_id", out var sidProp))
            {
                string? sid = sidProp.ValueKind == JsonValueKind.Number
                    ? sidProp.GetRawText()
                    : (sidProp.ValueKind == JsonValueKind.String ? sidProp.GetString() : null);
                if (!string.IsNullOrEmpty(sid))
                    map[callId] = new CallBgMeta(null, sid);
            }
        }
        catch (JsonException)
        {
            if (isExec)
            {
                var m = CmdRegex.Match(rawInput);
                if (m.Success)
                    map[callId] = new CallBgMeta(ShortCommand(m.Groups[1].Value), null);
            }
        }
    }

    private static void TrackBgCallOutput(
        string callId,
        string? output,
        DateTime evTs,
        Dictionary<string, CallBgMeta> callMeta,
        Dictionary<string, (string Title, DateTime StartedUtc)> activeBgProcs)
    {
        if (string.IsNullOrEmpty(output)) return;
        callMeta.TryGetValue(callId, out var meta);

        var outIdx = output.IndexOf("\nOutput:", StringComparison.Ordinal);
        var header = outIdx >= 0 ? output[..outIdx] : (output.Length <= 256 ? output : output[..256]);
        var runMatch = BgProcRunningRegex.Match(header);
        if (runMatch.Success)
        {
            var sid = runMatch.Groups[1].Value;
            if (!activeBgProcs.ContainsKey(sid))
            {
                activeBgProcs[sid] = (meta.CmdTitle ?? "Background command", evTs);
            }
            return;
        }

        if (meta.SessionId is not null
            && (header.Contains("Process exited with code", StringComparison.OrdinalIgnoreCase)
                || header.Contains("Unknown session ID", StringComparison.OrdinalIgnoreCase)
                || header.Contains("not found", StringComparison.OrdinalIgnoreCase)))
        {
            activeBgProcs.Remove(meta.SessionId);
        }
    }

    private static string? FormatAgentLabel(string? nickname, string? role)
    {
        var n = nickname?.Trim();
        var r = role?.Trim();
        if (!string.IsNullOrEmpty(n) && !string.IsNullOrEmpty(r)) return $"{n} ({r})";
        if (!string.IsNullOrEmpty(n)) return n;
        if (!string.IsNullOrEmpty(r)) return r;
        return null;
    }

    private static string? StripExtendedPrefix(string? path)
        => path is not null && path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    private sealed record StateThreadInfo(
        string Id,
        string? Title,
        string? Cwd,
        string? Model,
        string? Nickname,
        string? Role,
        string? ParentThreadId,
        DateTime UpdatedUtc);

    internal static List<AgentSession> LinkSubagentsAndChats(
        List<ParsedRollout> parsed,
        string? codexHome,
        DateTime nowUtc)
    {
        var stateThreads = new Dictionary<string, StateThreadInfo>(StringComparer.OrdinalIgnoreCase);
        var spawnParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(codexHome))
        {
            ReadStateDb(Path.Combine(codexHome, "state_5.sqlite"), stateThreads, spawnParents);
        }

        // Index parsed rollouts by thread id so we can attach subagents to their parents.
        var byId = new Dictionary<string, ParsedRollout>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in parsed)
            byId.TryAdd(item.ThreadId, item);

        var parentToChildren = new Dictionary<string, List<ParsedRollout>>(StringComparer.OrdinalIgnoreCase);
        var attachedItems = new HashSet<ParsedRollout>();
        var synthesizedParents = new List<ParsedRollout>();

        foreach (var item in parsed)
        {
            string? parentId = item.ParentThreadId;
            if (string.IsNullOrEmpty(parentId) && spawnParents.TryGetValue(item.ThreadId, out var edgeParent))
                parentId = edgeParent;
            if (string.IsNullOrEmpty(parentId)
                && stateThreads.TryGetValue(item.ThreadId, out var st)
                && !string.IsNullOrEmpty(st.ParentThreadId))
                parentId = st.ParentThreadId;

            if (string.IsNullOrEmpty(parentId) || string.Equals(parentId, item.ThreadId, StringComparison.OrdinalIgnoreCase))
                continue;

            // Walk to root parent if nested.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.ThreadId };
            while (seen.Add(parentId))
            {
                string? grand = null;
                if (byId.TryGetValue(parentId, out var pItem) && !string.IsNullOrEmpty(pItem.ParentThreadId))
                    grand = pItem.ParentThreadId;
                else if (spawnParents.TryGetValue(parentId, out var gp))
                    grand = gp;
                else if (stateThreads.TryGetValue(parentId, out var pst) && !string.IsNullOrEmpty(pst.ParentThreadId))
                    grand = pst.ParentThreadId;

                if (string.IsNullOrEmpty(grand)) break;
                parentId = grand;
            }

            // Ensure the parent exists in byId — if the parent went idle while its subagent
            // is still running, synthesize the parent row from state_5.sqlite so the running
            // subagent stays anchored under its project instead of disappearing.
            if (!byId.ContainsKey(parentId))
            {
                if (stateThreads.TryGetValue(parentId, out var parentInfo))
                {
                    var pCwd = parentInfo.Cwd ?? item.Session.Cwd;
                    var pSession = new AgentSession
                    {
                        SessionId = "codex:" + parentId,
                        NativeId = parentId,
                        Agent = "codex",
                        Host = item.Session.Host,
                        Model = PrettyModel(parentInfo.Model) ?? item.Session.Model,
                        Usage = item.Session.Usage,
                        Cwd = pCwd,
                        ProjectName = string.IsNullOrWhiteSpace(pCwd) ? "Codex" : TranscriptTail.ProjectNameOf(pCwd),
                        Entrypoint = "",
                        Pid = 0,
                        Status = SessionStatus.Finished,
                        LastMessage = Squash(Keep(parentInfo.Title, "Task complete")!, 100),
                        StartedUtc = parentInfo.UpdatedUtc != default ? parentInfo.UpdatedUtc : item.Session.StartedUtc,
                        LastActivityUtc = item.Session.LastActivityUtc,
                    };
                    var synth = new ParsedRollout(pSession, parentId, null, null);
                    byId[parentId] = synth;
                    synthesizedParents.Add(synth);
                }
                else
                {
                    // Parent unknown: keep the subagent visible as a top-level row rather than losing it.
                    continue;
                }
            }

            attachedItems.Add(item);
            if (!parentToChildren.TryGetValue(parentId, out var children))
            {
                children = new List<ParsedRollout>();
                parentToChildren[parentId] = children;
            }
            children.Add(item);
        }

        var topLevel = new List<AgentSession>();
        foreach (var item in parsed.Concat(synthesizedParents))
        {
            if (attachedItems.Contains(item)) continue;
            var tid = item.ThreadId;
            var session = item.Session;

            if (parentToChildren.TryGetValue(tid, out var children) && children.Count > 0)
            {
                // Clone before mutating so cached AgentSession instances remain immutable.
                session = CloneSession(session);
                var subs = new List<(SubagentInfo Info, DateTime ActivityUtc)>(children.Count + session.Subagents.Count);
                foreach (var existingSub in session.Subagents)
                    subs.Add((existingSub, existingSub.StartedUtc));
                int workingCount = 0;
                SubagentInfo? leadSub = null;

                foreach (var child in children)
                {
                    stateThreads.TryGetValue(child.ThreadId, out var cInfo);
                    var label = child.AgentLabel
                        ?? FormatAgentLabel(cInfo?.Nickname, cInfo?.Role);
                    var activity = child.Session.Status == SessionStatus.Working
                        ? (child.Session.CurrentTarget ?? child.Session.LastMessage)
                        : null;
                    var title = !string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(activity)
                        ? $"{label} — {activity}"
                        : (label ?? activity ?? child.Session.LastMessage ?? "Subagent");

                    var sub = new SubagentInfo(
                        child.ThreadId,
                        Squash(title, 70),
                        "codex",
                        child.Session.Model ?? PrettyModel(cInfo?.Model),
                        child.Session.Status,
                        child.Session.StartedUtc);
                    subs.Add((sub, child.Session.LastActivityUtc));

                    if (child.Session.LastActivityUtc > session.LastActivityUtc)
                        session.LastActivityUtc = child.Session.LastActivityUtc;
                    if (child.Session.Status == SessionStatus.NeedsYou)
                    {
                        session.Status = SessionStatus.NeedsYou;
                        session.NeedsApproval = session.NeedsApproval || child.Session.NeedsApproval;
                        leadSub ??= sub;
                    }
                    else if (child.Session.Status == SessionStatus.Working)
                    {
                        workingCount++;
                        if (session.Status == SessionStatus.Finished)
                            session.Status = SessionStatus.Working;
                        leadSub ??= sub;
                    }
                }

                static int SubRank(SessionStatus s) => s switch
                {
                    SessionStatus.NeedsYou => 0,
                    SessionStatus.Working => 1,
                    _ => 2,
                };

                session.Subagents = subs
                    .OrderBy(x => SubRank(x.Info.Status))
                    .ThenByDescending(x => x.ActivityUtc)
                    .Select(x => x.Info)
                    .ToList();

                if (leadSub is not null && string.IsNullOrEmpty(session.CurrentTarget))
                {
                    session.CurrentTarget = leadSub.Status == SessionStatus.NeedsYou
                        ? "Subagent waiting: " + leadSub.Title
                        : (workingCount > 1 ? $"{workingCount} subagents running" : "Subagent: " + leadSub.Title);
                }
            }

            topLevel.Add(session);
        }

        // Also surface active Codex Desktop / ChatGPT chat turns that aren't in rollouts yet.
        if (!string.IsNullOrEmpty(codexHome))
        {
            var seenIds = new HashSet<string>(byId.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var chat in ReadActiveChatTurns(Path.Combine(codexHome, "sqlite", "codex.db"), stateThreads, seenIds, nowUtc))
            {
                if (_latestUsage.Count > 0)
                    chat.Usage = ClaudeUsageClient.RollOver(_latestUsage, nowUtc);
                topLevel.Add(chat);
            }
        }

        return topLevel
            .OrderByDescending(s => s.LastActivityUtc)
            .ToList();
    }

    private static void ReadStateDb(
        string dbPath,
        Dictionary<string, StateThreadInfo> threads,
        Dictionary<string, string> spawnParents)
    {
        if (!File.Exists(dbPath)) return;
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1,
            }.ToString());
            conn.Open();

            try
            {
                using var edgeCmd = conn.CreateCommand();
                edgeCmd.CommandText = "select parent_thread_id, child_thread_id from thread_spawn_edges";
                using var er = edgeCmd.ExecuteReader();
                while (er.Read())
                {
                    if (!er.IsDBNull(0) && !er.IsDBNull(1))
                    {
                        var parent = er.GetString(0);
                        var child = er.GetString(1);
                        if (!string.IsNullOrEmpty(parent) && !string.IsNullOrEmpty(child))
                            spawnParents[child] = parent;
                    }
                }
            }
            catch (SqliteException) { }

            try
            {
                using var tCmd = conn.CreateCommand();
                tCmd.CommandText =
                    "select id, title, cwd, model, agent_nickname, agent_role, attached_thread_parent_id, updated_at " +
                    "from threads where coalesce(archived, 0) = 0 order by updated_at desc limit 120";
                using var tr = tCmd.ExecuteReader();
                while (tr.Read())
                {
                    if (tr.IsDBNull(0)) continue;
                    var id = tr.GetString(0);
                    var cwd = StripExtendedPrefix(tr.IsDBNull(2) ? null : tr.GetString(2));
                    DateTime updatedUtc = default;
                    if (!tr.IsDBNull(7))
                    {
                        long ts = tr.GetInt64(7);
                        try
                        {
                            updatedUtc = (ts < 100_000_000_000L
                                ? DateTimeOffset.FromUnixTimeSeconds(ts)
                                : DateTimeOffset.FromUnixTimeMilliseconds(ts)).UtcDateTime;
                        }
                        catch { }
                    }
                    threads[id] = new StateThreadInfo(
                        id,
                        tr.IsDBNull(1) ? null : tr.GetString(1),
                        cwd,
                        tr.IsDBNull(3) ? null : tr.GetString(3),
                        tr.IsDBNull(4) ? null : tr.GetString(4),
                        tr.IsDBNull(5) ? null : tr.GetString(5),
                        tr.IsDBNull(6) ? null : tr.GetString(6),
                        updatedUtc);
                }
            }
            catch (SqliteException) { }
        }
        catch { /* missing/locked/migrating db is fine */ }
    }

    private static List<AgentSession> ReadActiveChatTurns(
        string dbPath,
        Dictionary<string, StateThreadInfo> stateThreads,
        HashSet<string> seenIds,
        DateTime nowUtc)
    {
        var chats = new List<AgentSession>();
        if (!File.Exists(dbPath)) return chats;
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1,
            }.ToString());
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select a.thread_id, a.observed_at_ms, c.display_title, c.cwd " +
                "from active_chat_turns a " +
                "left join local_thread_catalog c on c.thread_id = a.thread_id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                var tid = reader.GetString(0);
                if (string.IsNullOrEmpty(tid) || !seenIds.Add(tid)) continue;

                DateTime observedUtc = nowUtc;
                if (!reader.IsDBNull(1))
                {
                    try { observedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)).UtcDateTime; }
                    catch { }
                }
                if (nowUtc - observedUtc > TimeSpan.FromMinutes(45)) continue;

                stateThreads.TryGetValue(tid, out var st);
                var title = (!reader.IsDBNull(2) ? reader.GetString(2) : null) ?? st?.Title;
                var cwd = StripExtendedPrefix((!reader.IsDBNull(3) ? reader.GetString(3) : null) ?? st?.Cwd) ?? "";

                chats.Add(new AgentSession
                {
                    SessionId = "codex:" + tid,
                    NativeId = tid,
                    Agent = "codex",
                    Host = null,
                    Model = PrettyModel(st?.Model),
                    Cwd = cwd,
                    ProjectName = string.IsNullOrWhiteSpace(cwd) ? "Codex" : TranscriptTail.ProjectNameOf(cwd),
                    Status = SessionStatus.Working,
                    IsThinking = true,
                    LastMessage = Squash(Keep(title, "Chatting…")!, 100),
                    StartedUtc = observedUtc,
                    LastActivityUtc = observedUtc,
                });
            }
        }
        catch { /* missing table or locked db is fine */ }
        return chats;
    }

    internal static List<UsageWindow> ParseRateLimits(JsonElement tokenCountPayload)
    {
        var list = new List<UsageWindow>(2);
        try
        {
            if (tokenCountPayload.ValueKind != JsonValueKind.Object ||
                !tokenCountPayload.TryGetProperty("rate_limits", out var rl) ||
                rl.ValueKind != JsonValueKind.Object)
                return list;

            if (TryParseLimitBucket(rl, "primary", "5h") is { } primary)
                list.Add(primary);
            if (TryParseLimitBucket(rl, "secondary", "7d") is { } secondary)
                list.Add(secondary);
        }
        catch { }
        return list;
    }

    private static UsageWindow? TryParseLimitBucket(JsonElement rateLimits, string key, string fallbackLabel)
    {
        if (!rateLimits.TryGetProperty(key, out var bucket) || bucket.ValueKind != JsonValueKind.Object)
            return null;
        if (!bucket.TryGetProperty("used_percent", out var up) || up.ValueKind != JsonValueKind.Number)
            return null;
        double usedPct = up.GetDouble();
        if (!double.IsFinite(usedPct)) return null;

        string label = fallbackLabel;
        if (bucket.TryGetProperty("window_minutes", out var wm) && wm.ValueKind == JsonValueKind.Number && wm.TryGetInt32(out int mins))
        {
            if (mins == 300) label = "5h";
            else if (mins == 10080) label = "7d";
            else if (mins >= 1440 && mins % 1440 == 0) label = $"{mins / 1440}d";
            else if (mins >= 60 && mins % 60 == 0) label = $"{mins / 60}h";
        }

        DateTime? resetsUtc = null;
        if (bucket.TryGetProperty("resets_at", out var ra) && ra.ValueKind == JsonValueKind.Number && ra.TryGetInt64(out long epochSec) && epochSec > 0)
        {
            try
            {
                resetsUtc = (epochSec < 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeSeconds(epochSec)
                    : DateTimeOffset.FromUnixTimeMilliseconds(epochSec)).UtcDateTime;
            }
            catch { }
        }

        return new UsageWindow(label, Math.Clamp(usedPct, 0, 100), resetsUtc);
    }

    private static readonly Regex CmdRegex = new(@"cmd\s*[:=]\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex UpdateFileRegex = new(@"Update File:\s*([^\r\n""]+)", RegexOptions.Compiled);

    private static (string? tool, string? target) ExtractActivity(string? rawTool, string? rawInput)
    {
        if (string.IsNullOrEmpty(rawTool)) return (null, null);

        if (string.Equals(rawTool, "exec", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rawInput))
        {
            if (rawInput.Contains("exec_command", StringComparison.OrdinalIgnoreCase))
            {
                var m = CmdRegex.Match(rawInput);
                var cmd = m.Success ? m.Groups[1].Value.Replace(@"\\", @"\") : "";
                var target = cmd.Length > 0 ? "Running " + ShortCommand(cmd) : "Running a command";
                return ("exec_command", target);
            }
            if (rawInput.Contains("apply_patch", StringComparison.OrdinalIgnoreCase))
            {
                var m = UpdateFileRegex.Match(rawInput);
                string file = "";
                if (m.Success)
                {
                    var raw = m.Groups[1].Value;
                    int escN = raw.IndexOf(@"\n", StringComparison.Ordinal);
                    if (escN >= 0) raw = raw[..escN];
                    int escR = raw.IndexOf(@"\r", StringComparison.Ordinal);
                    if (escR >= 0) raw = raw[..escR];
                    raw = raw.Replace(@"\\", @"\").Trim();
                    file = Path.GetFileName(raw);
                }
                var target = file.Length > 0 ? "Editing " + file : "Editing files";
                return ("apply_patch", target);
            }
            if (rawInput.Contains("read_file", StringComparison.OrdinalIgnoreCase))
                return ("read_file", "Reading a file");
            if (rawInput.Contains("web_search", StringComparison.OrdinalIgnoreCase))
                return ("web_search", "Searching the web");
            if (rawInput.Contains("search", StringComparison.OrdinalIgnoreCase))
                return ("search", "Searching the code");
        }

        return (rawTool, null);
    }

    private static string ShortCommand(string command)
    {
        var line = command.Split('\n')[0].Trim();
        line = string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= 34) return line;

        var first = line.Split(' ')[0];
        bool readable = first.Length is > 0 and <= 18 &&
                        first.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '\\');
        return readable ? first + "…" : "a command";
    }

    // ---------- text helpers ----------


    // Inspect the actual tool/permission fields, never arbitrary words in a shell
    // command or patch. Reading a test containing "approval" must not block Buddy.
    private static bool IsQuestionCall(JsonElement call)
    {
        var name = GetString(call, "name") ?? "";
        if (name.EndsWith("request_user_input", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("request_user_input_async", StringComparison.OrdinalIgnoreCase))
            return true;
        var input = GetString(call, "input") ?? GetString(call, "arguments") ?? "";
        return name.EndsWith("exec", StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(CodeWithoutStrings(input), @"\btools\.request_user_input(?:_async)?\s*\(");
    }

    // Code-mode can wrap a question in exec. Ignore string literals and comments:
    // a patch containing a tool's name is data, not a call to that tool.
    private static string CodeWithoutStrings(string input)
    {
        var code = input.ToCharArray();
        for (int i = 0; i < code.Length; i++)
        {
            char ch = code[i];
            if (ch == '"' || ch == (char)39 || ch == (char)96)
            {
                char quote = ch;
                code[i] = ' ';
                while (++i < code.Length)
                {
                    ch = code[i];
                    code[i] = ' ';
                    if (ch == (char)92 && i + 1 < code.Length) code[++i] = ' ';
                    else if (ch == quote) break;
                }
            }
            else if (ch == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                while (i < code.Length && code[i] != '\n') code[i++] = ' ';
            }
            else if (ch == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                code[i++] = ' ';
                code[i] = ' ';
                while (++i < code.Length)
                {
                    ch = code[i];
                    code[i] = ' ';
                    if (ch == '*' && i + 1 < code.Length && code[i + 1] == '/')
                    {
                        code[++i] = ' ';
                        break;
                    }
                }
            }
        }
        return new string(code);
    }

    private static bool IsApprovalCall(JsonElement call)
    {
        var name = GetString(call, "name") ?? "";
        if (name.Equals("request_approval", StringComparison.OrdinalIgnoreCase)) return true;
        var raw = GetString(call, "arguments") ?? GetString(call, "input");
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && (GetString(root, "sandbox_permissions") == "require_escalated"
                    || (root.TryGetProperty("require_escalated", out var flag)
                        && flag.ValueKind == JsonValueKind.True));
        }
        catch (JsonException) { return false; }
    }

    private static readonly Regex WhitespaceRun =
        new("\\s+", RegexOptions.Compiled);

    private static readonly Regex RolloutPrefix =
        new("^rollout-[^-]+-[^-]+-", RegexOptions.Compiled);

    /// <summary>"gpt-5.2-codex" -> "GPT-5.2-codex"; null stays null.</summary>
    internal static string? PrettyModel(string? id)
        => string.IsNullOrEmpty(id) ? null : Regex.Replace(id, "^gpt-", "GPT-", RegexOptions.IgnoreCase);

    /// <summary>Fallback session id: file name stripped of its rollout-date prefix.</summary>
    internal static string FileId(string path)
        => RolloutPrefix.Replace(Path.GetFileNameWithoutExtension(path), "", 1);

    private static readonly Regex RolloutStamp =
        new(@"rollout-(\d{4})-(\d{2})-(\d{2})T(\d{2})-(\d{2})-(\d{2})", RegexOptions.Compiled);

    /// <summary>
    /// Session start time, taken from the rollout file name
    /// (rollout-2026-07-18T17-04-32-&lt;id&gt;.jsonl, local time), falling back to the
    /// file's creation time and finally to its mtime.
    /// </summary>
    internal static DateTime StartedFromName(string path, DateTime fallbackUtc)
    {
        var m = RolloutStamp.Match(Path.GetFileName(path));
        if (m.Success)
        {
            try
            {
                var local = new DateTime(
                    int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
                    DateTimeKind.Local);
                return local.ToUniversalTime();
            }
            catch { /* out-of-range parts — fall through */ }
        }
        try { return File.GetCreationTimeUtc(path); }
        catch { return fallbackUtc; }
    }

    /// <summary>Whitespace-collapsed, capped at <paramref name="max"/> chars (JS .slice semantics).</summary>
    private static string Squash(string text, int max)
    {
        var s = WhitespaceRun.Replace(text, " ");
        return s.Length <= max ? s : s[..max];
    }

    /// <summary>JS "a || b": candidate unless null/empty, else current.</summary>
    private static string? Keep(string? candidate, string? current)
        => string.IsNullOrEmpty(candidate) ? current : candidate;

    // ---------- low-level JSON helpers ----------

    /// <summary>ev.payload when present; a default (Undefined) element otherwise.</summary>
    private static JsonElement Payload(JsonElement ev)
        => ev.ValueKind == JsonValueKind.Object && ev.TryGetProperty("payload", out var p)
            ? p
            : default;

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
