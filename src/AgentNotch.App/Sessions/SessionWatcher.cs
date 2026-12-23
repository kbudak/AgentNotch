using System.Diagnostics;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Usage;
using Timer = System.Threading.Timer;

namespace AgentNotch.App.Sessions;

/// <summary>
/// Watches the Claude Code home directory for live-session activity and emits
/// debounced <see cref="AgentSession"/> snapshots. All parsing/derivation lives in
/// <see cref="TranscriptTail"/> — this class only decides WHEN to rebuild:
///  * FileSystemWatcher on sessions\ (registry churn) and projects\ (transcript
///    appends, recursive),
///  * a 5s fallback poll (FSW misses events on some filesystems, and time-based
///    transitions like "idle too long" need a clock),
///  * a 1s debounce so a busy transcript can't flood the UI.
/// <see cref="SessionsChanged"/> fires on threadpool threads — the composition root
/// marshals to the UI thread.
/// </summary>
public sealed class SessionWatcher : IDisposable
{
    private static readonly TimeSpan MinEmitInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly object _snapshotGate = new();
    private readonly string _claudeHome;
    private readonly Dictionary<string, TranscriptTail.SpendState> _spend =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _emitTimer;
    private Timer? _pollTimer;
    private FileSystemWatcher? _sessionsWatcher;
    private FileSystemWatcher? _projectsWatcher;
    private FileSystemWatcher? _codexWatcher;
    private FileSystemWatcher? _cursorWatcher;
    private AntigravityClient? _antigravity;
    private readonly string _codexHome;
    private readonly string _codexDir;
    private readonly string _cursorProjectsDir;
    private readonly string _openCodeDb;
    private readonly string _t3Db;
    // Non-claude sources and process probing are disabled when a test injects
    // its own claudeHome — unit tests must stay hermetic.
    private readonly bool _multiSource;
    private DateTime _lastEmitUtc = DateTime.MinValue;
    private bool _emitScheduled;
    private bool _emitting;
    private bool _emitPending;
    private int _polling;
    private bool _started;
    private bool _disposed;
    private volatile IReadOnlyList<AgentSession> _cursorLatest = Array.Empty<AgentSession>();
    private volatile IReadOnlyList<AgentSession> _codexLatest = Array.Empty<AgentSession>();
    private volatile bool _codexInitialized;
    private volatile IReadOnlyList<AgentSession> _openCodeLatest = Array.Empty<AgentSession>();
    private volatile IReadOnlyList<AgentSession> _t3Latest = Array.Empty<AgentSession>();
    private volatile bool _t3Initialized;
    private volatile IReadOnlyList<AgentSession> _lastClaude = Array.Empty<AgentSession>();
    private string _cursorSig = "";
    private string _codexSig = "";
    private string _openCodeSig = "";
    private string _t3Sig = "";

    /// <summary>Fresh snapshot after any change. Any thread; emissions are ≥1s apart.</summary>
    public event Action<IReadOnlyList<AgentSession>>? SessionsChanged;

    /// <param name="claudeHome">Override for tests; default %USERPROFILE%\.claude.</param>
    public SessionWatcher(string? claudeHome = null)
    {
        _multiSource = string.IsNullOrWhiteSpace(claudeHome);
        _claudeHome = _multiSource
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
            : claudeHome!;
        _codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        _codexDir = Path.Combine(_codexHome, "sessions");
        _cursorProjectsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cursor", "projects");
        _openCodeDb = OpenCodeStore.DefaultDbPath;
        _t3Db = T3Store.DefaultDbPath;
        _emitTimer = new Timer(_ => Emit(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            if (_multiSource)
            {
                _antigravity = new AntigravityClient();
                _antigravity.Refreshed += Kick;
            }
            // First tick fires immediately -> initial snapshot right after startup.
            _pollTimer = new Timer(_ => PollTick(), null, TimeSpan.Zero, PollInterval);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _pollTimer?.Dispose(); } catch { }
        try { _emitTimer.Dispose(); } catch { }
        try { _sessionsWatcher?.Dispose(); } catch { }
        try { _projectsWatcher?.Dispose(); } catch { }
        try { _codexWatcher?.Dispose(); } catch { }
        try { _cursorWatcher?.Dispose(); } catch { }
        try { _antigravity?.Dispose(); } catch { }
    }

    // ---------- scheduling ----------

    private void PollTick()
    {
        if (_disposed || Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            TryAttachWatchers(); // dirs may appear after startup; watchers may have errored
            _antigravity?.RefreshIfDue(); // non-blocking; result lands in Latest for the next Emit
            RefreshCursorFast(); // must not wait on Claude file IO — that can stall for minutes
            RefreshCodexFast(); // reasoning/tool transitions must not wait on Claude's full snapshot
            RefreshOpenCodeFast(); // OpenCode reads its own SQLite store; keep it off the Claude path
            RefreshT3Fast(); // T3 Code reads its own SQLite store; keep it off the Claude path
            Kick();
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: poll tick failed: " + ex);
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    /// <summary>
    /// Cursor transcripts are small and cache-friendly; Claude's BuildSnapshot can
    /// stall on a large ~/.claude tree and would otherwise starve the pill of
    /// Cursor Working/NeedsYou updates. Push a merged snapshot as soon as Cursor
    /// changes, using the last known Claude list.
    /// </summary>
    private void RefreshCursorFast()
    {
        if (!_multiSource || !Directory.Exists(_cursorProjectsDir)) return;
        try
        {
            // Same gate Codex gets: with Cursor closed there is no live agent, so
            // skip the whole ~\.cursor\projects walk (one dir per project the user
            // has ever opened) instead of paying for it every 2 s forever.
            var cursor = CursorRunning()
                ? CursorTail.Collect(_cursorProjectsDir, DateTime.UtcNow)
                : (IReadOnlyList<AgentSession>)Array.Empty<AgentSession>();
            _cursorLatest = cursor;
            var sig = T3Signature(cursor);
            if (sig == _cursorSig) return;
            _cursorSig = sig;
            Publish(MergeSources(_lastClaude, DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: cursor fast refresh: " + ex.Message);
        }
    }

    private void RefreshCodexFast()
    {
        if (!_multiSource) return;
        try
        {
            var now = DateTime.UtcNow;
            var codex = CollectCodex(now);
            _codexLatest = codex;
            _codexInitialized = true;
            var sig = T3Signature(codex);
            if (sig == _codexSig) return;
            _codexSig = sig;
            Publish(MergeSources(_lastClaude, now));
        }
        catch (Exception ex) { AppLog.Write("SessionWatcher: codex fast refresh: " + ex.Message); }
    }

    private IReadOnlyList<AgentSession> CollectCodex(DateTime now)
    {
        // Same gate the Electron collector used: closing Codex must clear its rows.
        if (!Interop.ProcessTree.AnyRunning(
                "codex", "chatgpt", "codex-code-mode-host", "codex-computer-use-swift",
                "OpenAI.Codex", "Codex Desktop", "ChatGPT Desktop"))
            return Array.Empty<AgentSession>();

        var raw = CodexTail.CollectWithSubagents(_codexDir, _codexHome, now);
        // Subagents are already nested under their parent thread inside CollectWithSubagents.
        // Keep ALL simultaneously active (Working/NeedsYou) chats even in the same project,
        // and only collapse Finished leftovers per cwd.
        var codex = CollapseIdleDuplicatesByCwd(raw);

        // A rollout only says "vscode" (some VS Code fork). Pin down the real
        // editor by walking the running Codex process up to its host window
        // app — the Codex extension is a child of Cursor.exe / Code.exe.
        var codexHost = Interop.ProcessTree.HostOfRunningProcess("codex", "chatgpt", "OpenAI.Codex");
        var codexLabel = Interop.ProcessTree.HostLabelOfRunningProcess("codex", "chatgpt", "OpenAI.Codex");
        foreach (var session in codex)
        {
            if (session.Host == "vscode" && codexHost is not null) session.Host = codexHost;
            session.HostLabel ??= codexLabel ?? "Codex Desktop";
        }
        return codex;
    }

    internal static List<AgentSession> CollapseIdleDuplicatesByCwd(IReadOnlyList<AgentSession> sessions)
    {
        static int StatusRank(SessionStatus s) => s switch
        {
            SessionStatus.NeedsYou => 0,
            SessionStatus.Working => 1,
            _ => 2,
        };

        var result = new List<AgentSession>(sessions.Count);
        foreach (var group in sessions.GroupBy(
                     s => string.IsNullOrEmpty(s.Cwd) ? s.SessionId : NormalizePath(s.Cwd),
                     StringComparer.OrdinalIgnoreCase))
        {
            var active = group
                .Where(s => s.Status is SessionStatus.Working or SessionStatus.NeedsYou)
                .OrderBy(s => StatusRank(s.Status))
                .ThenByDescending(s => s.LastActivityUtc)
                .ToList();
            if (active.Count > 0)
            {
                result.AddRange(active);
            }
            else
            {
                var latest = group.OrderByDescending(s => s.LastActivityUtc).FirstOrDefault();
                if (latest is not null) result.Add(latest);
            }
        }
        return result
            .OrderBy(s => StatusRank(s.Status))
            .ThenByDescending(s => s.LastActivityUtc)
            .ToList();
    }

    /// <summary>
    /// OpenCode keeps its live session state in a SQLite store, so it has to be read
    /// rather than tailed. Like Cursor and Codex it gets its own fast path: the read
    /// is cheap and must not wait on Claude's full ~\.claude walk, and closing
    /// OpenCode must clear its rows at once (gated on the process, same as the others).
    /// </summary>
    private void RefreshOpenCodeFast()
    {
        if (!_multiSource) return;
        try
        {
            var opencode = OpenCodeRunning() && File.Exists(_openCodeDb)
                ? OpenCodeStore.Collect(_openCodeDb, DateTime.UtcNow)
                : (IReadOnlyList<AgentSession>)Array.Empty<AgentSession>();
            _openCodeLatest = opencode;
            var sig = T3Signature(opencode);
            if (sig == _openCodeSig) return;
            _openCodeSig = sig;
            Publish(MergeSources(_lastClaude, DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: opencode fast refresh: " + ex.Message);
        }
    }

    /// <summary>
    /// T3 Code stores live threads and subagents in its own SQLite projection store.
    /// Gated on the T3 Code process so closing T3 clears its rows immediately; its
    /// change signature includes subagent ids and statuses so a subagent update alone
    /// pushes a fresh snapshot.
    /// </summary>
    private void RefreshT3Fast()
    {
        if (!_multiSource) return;
        try
        {
            var now = DateTime.UtcNow;
            var t3 = T3Running() && File.Exists(_t3Db)
                ? T3Store.Collect(_t3Db, now)
                : (IReadOnlyList<AgentSession>)Array.Empty<AgentSession>();
            _t3Latest = t3;
            _t3Initialized = true;
            var sig = T3Signature(t3);
            if (sig == _t3Sig) return;
            _t3Sig = sig;
            Publish(MergeSources(_lastClaude, now));
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: t3 fast refresh: " + ex.Message);
        }
    }

    public static string T3Signature(IReadOnlyList<AgentSession> sessions) =>
        string.Join("|", sessions.Select(s =>
            $"{s.SessionId}:{s.Status}:{s.IsThinking}:{s.NeedsApproval}:{s.CurrentTool}:{s.CurrentTarget}:{s.LastMessage}:[" +
            string.Join(",", s.Usage.Select(w => $"{w.Label}:{w.UsedPct}:{w.ResetsAtUtc?.Ticks}")) + "]:[" +
            string.Join(",", s.Subagents.Select(sa => $"{sa.Id}:{(int)sa.Status}:{sa.Title}")) + "]"));

    private void Publish(IReadOnlyList<AgentSession> snapshot)
    {
        try { SessionsChanged?.Invoke(snapshot); }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: SessionsChanged handler threw: " + ex);
        }
    }

    /// <summary>Request a rebuild; coalesces bursts and keeps emissions ≥1s apart without piling up threads.</summary>
    private void Kick()
    {
        lock (_gate)
        {
            if (_disposed || !_started) return;
            if (_emitting)
            {
                _emitPending = true;
                return;
            }
            if (_emitScheduled) return;
            var elapsed = DateTime.UtcNow - _lastEmitUtc;
            var delay = elapsed >= MinEmitInterval ? TimeSpan.Zero : MinEmitInterval - elapsed;
            _emitScheduled = true;
            try { _emitTimer.Change(delay, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
        }
    }

    private void Emit()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _emitScheduled = false;
            if (_emitting)
            {
                _emitPending = true;
                return;
            }
            _emitting = true;
            _emitPending = false;
            _lastEmitUtc = DateTime.UtcNow;
        }

        IReadOnlyList<AgentSession>? snapshot = null;
        try
        {
            var now = DateTime.UtcNow;
            IReadOnlyList<AgentSession> claude;
            var sw = Stopwatch.StartNew();
            lock (_snapshotGate) // protects _spend from overlapping rebuilds
            {
                // Prefer the editor-hosted session when a project has several open
                // (only in production; tests inject their own home and no classifier).
                Func<int, int>? hostPref = _multiSource ? Interop.ProcessTree.SessionHostRank : null;
                var claudeList = TranscriptTail.BuildSnapshot(_claudeHome, _spend, IsProcessAlive, now, hostPref);
                if (_multiSource && Interop.ProcessTree.AnyRunning("claude", "claude-code", "Claude"))
                {
                    var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var s in claudeList)
                    {
                        if (!string.IsNullOrEmpty(s.SessionId)) knownIds.Add(s.SessionId);
                        if (!string.IsNullOrEmpty(s.NativeId)) knownIds.Add(s.NativeId);
                    }
                    var knownCwds = new HashSet<string>(
                        claudeList.Select(s => NormalizePath(s.Cwd)).Where(p => p.Length > 0),
                        StringComparer.OrdinalIgnoreCase);
                    var extra = TranscriptTail.CollectUnregisteredActive(_claudeHome, knownIds, _spend, now);
                    foreach (var ex in extra)
                    {
                        bool isActive = ex.Status is SessionStatus.Working or SessionStatus.NeedsYou;
                        var normCwd = NormalizePath(ex.Cwd);
                        if (isActive || normCwd.Length == 0 || !knownCwds.Contains(normCwd))
                        {
                            claudeList.Add(ex);
                            knownIds.Add(ex.SessionId);
                            if (normCwd.Length > 0) knownCwds.Add(normCwd);
                        }
                    }
                }
                claude = claudeList;
            }
            if (sw.ElapsedMilliseconds > 1500)
                AppLog.Write($"SessionWatcher: Claude snapshot took {sw.ElapsedMilliseconds} ms");
            _lastClaude = claude;
            snapshot = _multiSource ? MergeSources(claude, now) : claude;
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: snapshot failed: " + ex);
        }
        finally
        {
            lock (_gate)
            {
                _emitting = false;
                if (_emitPending && !_disposed && !_emitScheduled)
                {
                    _emitPending = false;
                    _emitScheduled = true;
                    var elapsed = DateTime.UtcNow - _lastEmitUtc;
                    var delay = elapsed >= MinEmitInterval ? TimeSpan.Zero : MinEmitInterval - elapsed;
                    try { _emitTimer.Change(delay, Timeout.InfiniteTimeSpan); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        if (snapshot is not null)
            Publish(snapshot);
    }

    // ---------- multi-agent merge ----------

    /// <summary>
    /// Joins the Claude snapshot with Codex rollouts, Antigravity trajectories, and
    /// Cursor agent transcripts; resolves which editor hosts each Claude session
    /// (Cursor / Antigravity / VS Code) for labeling and window jumping, then
    /// re-sorts and caps the list.
    /// </summary>
    private List<AgentSession> MergeSources(IReadOnlyList<AgentSession> claude, DateTime now)
    {
        var merged = new List<AgentSession>(claude.Count);
        var claudeUsage = ClaudeUsageClient.SharedWindows;
        bool reusedClaude = ReferenceEquals(claude, _lastClaude);

        foreach (var rawSession in claude)
        {
            var session = reusedClaude ? rawSession.ShallowCopy() : rawSession;
            merged.Add(session);

            if (string.IsNullOrEmpty(session.Model))
                session.Model = "Claude 3.7";
            if (claudeUsage.Count > 0)
                session.Usage = claudeUsage;

            if (session.Entrypoint == "claude-desktop")
            {
                // Not just "Claude" — that would collide with the brand chip and
                // get deduped away, hiding where the session actually runs.
                session.HostLabel = "Claude Desktop";
                continue;
            }
            if (session.Entrypoint == "t3-code")
            {
                session.Host = "t3code";
                session.HostLabel = "T3 Code";
                continue;
            }
            if (session.Pid <= 0) continue;
            try
            {
                // Host = an app we can jump to (editors only); HostLabel also names
                // terminals, so a plain CLI session still says where it runs.
                session.Host = Interop.ProcessTree.HostAppOf(session.Pid);
                session.HostLabel = Interop.ProcessTree.HostLabelOf(session.Pid);
            }
            catch (Exception ex) { AppLog.Write("SessionWatcher: host detect: " + ex.Message); }
        }

        try
        {
            var codex = _codexLatest;
            if (!_codexInitialized)
            {
                codex = CollectCodex(now);
                _codexLatest = codex;
                _codexInitialized = true;
            }
            if (codex.Count > 0) merged.AddRange(codex);
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: codex collect: " + ex.Message);
        }

        try
        {
            var anti = _antigravity?.Latest;
            if (anti is { Count: > 0 }) merged.AddRange(anti);
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: antigravity merge: " + ex.Message);
        }

        try
        {
            var cursor = _cursorLatest;
            if (cursor.Count == 0 && Directory.Exists(_cursorProjectsDir) && CursorRunning())
            {
                // First full emit before a poll tick, or tests without PollTick.
                cursor = CursorTail.Collect(_cursorProjectsDir, now);
                _cursorLatest = cursor;
            }
            if (cursor.Count > 0) merged.AddRange(cursor);
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: cursor collect: " + ex.Message);
        }

        try
        {
            var opencode = _openCodeLatest;
            if (opencode.Count == 0 && File.Exists(_openCodeDb) && OpenCodeRunning())
            {
                // First full emit before a poll tick, or tests without PollTick.
                opencode = OpenCodeStore.Collect(_openCodeDb, now);
                _openCodeLatest = opencode;
            }
            if (opencode.Count > 0) merged.AddRange(opencode);
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: opencode collect: " + ex.Message);
        }

        try
        {
            var t3 = _t3Latest;
            if (!_t3Initialized && File.Exists(_t3Db) && T3Running())
            {
                t3 = T3Store.Collect(_t3Db, now);
                _t3Latest = t3;
                _t3Initialized = true;
            }
            if (t3.Count > 0)
            {
                merged = MergeT3Sessions(merged, t3);
                var geminiUsage = AntigravityClient.LatestGeminiUsage;
                for (int i = 0; i < merged.Count; i++)
                {
                    var s = merged[i];
                    if (s.Host != "t3code") continue;
                    IReadOnlyList<UsageWindow>? freshUsage = null;
                    if (string.Equals(s.Agent, "claude", StringComparison.OrdinalIgnoreCase) && claudeUsage.Count > 0)
                        freshUsage = claudeUsage;
                    else if (string.Equals(s.Agent, "antigravity", StringComparison.OrdinalIgnoreCase) && geminiUsage.Count > 0)
                        freshUsage = geminiUsage;

                    if (freshUsage is not null && !ReferenceEquals(s.Usage, freshUsage))
                    {
                        var copy = s.ShallowCopy();
                        copy.Usage = freshUsage;
                        merged[i] = copy;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("SessionWatcher: t3 merge: " + ex.Message);
        }

        static int Rank(SessionStatus s) => s switch
        {
            SessionStatus.NeedsYou => 0,
            SessionStatus.Working => 1,
            _ => 2,
        };
        var ordered = merged
            .OrderBy(s => Rank(s.Status))
            .ThenByDescending(s => s.LastActivityUtc)
            .ToList();

        // Never drop active (Working/NeedsYou) sessions behind a fixed cap; fill remaining slots
        // with recent Finished sessions up to 20 rows total.
        var activeCount = ordered.Count(s => s.Status is SessionStatus.Working or SessionStatus.NeedsYou);
        var limit = Math.Max(20, activeCount);
        return ordered.Take(limit).ToList();
    }

    /// <summary>
    /// Pure merge of T3 Code rows into an existing multi-source snapshot:
    ///  * For <c>claude</c>: enrich the matching Claude row whose Entrypoint is
    ///    "t3-code" and Cwd matches (keeping its SessionId and Pid so permission
    ///    prompts and process liveness stay intact), copying Subagents and setting
    ///    Host/HostLabel; only append the T3 row if no matching Claude row exists.
    ///  * For <c>codex</c> and <c>antigravity</c>: replace the same-agent, same-cwd
    ///    non-T3 row with the T3 row so a T3 thread never appears twice.
    ///  * Unrelated rows are left untouched.
    /// </summary>
    public static List<AgentSession> MergeT3Sessions(
        IReadOnlyList<AgentSession> existing,
        IReadOnlyList<AgentSession> t3Sessions)
    {
        var result = new List<AgentSession>(existing);
        if (t3Sessions.Count == 0) return result;

        static int StatusRank(SessionStatus s) => s switch
        {
            SessionStatus.NeedsYou => 0,
            SessionStatus.Working => 1,
            _ => 2,
        };

        // Collector ids are either bare (claude) or "<agent>:<id>" (codex, antigravity).
        static bool Is(AgentSession r, string? id) =>
            !string.IsNullOrEmpty(id) && (r.SessionId == id || r.SessionId == r.Agent + ":" + id);

        // A delegated child already shows under its parent, whatever cwd it reports.
        var childIds = t3Sessions.SelectMany(s => s.ChildNativeIds).ToList();
        result.RemoveAll(r => childIds.Any(id => Is(r, id)));

        var enrichedClaudeIndices = new HashSet<int>();

        foreach (var t3 in t3Sessions)
        {
            var t3Cwd = NormalizePath(t3.Cwd);
            var agent = (t3.Agent ?? "").Trim().ToLowerInvariant();

            if (agent == "claude")
            {
                // Exact thread first; cwd is only the fallback for a registry id that went stale.
                int matchIdx = result.FindIndex(r => r.Entrypoint == "t3-code" && Is(r, t3.NativeId));
                if (matchIdx < 0 && t3Cwd.Length > 0)
                {
                    for (int i = 0; i < result.Count; i++)
                    {
                        if (enrichedClaudeIndices.Contains(i)) continue;
                        var r = result[i];
                        if (t3Sessions.Any(o => Is(r, o.NativeId))) continue; // another thread's row
                        if (string.Equals(r.Agent, "claude", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(r.Entrypoint, "t3-code", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(NormalizePath(r.Cwd), t3Cwd, StringComparison.OrdinalIgnoreCase))
                        {
                            matchIdx = i;
                            break;
                        }
                    }
                }

                if (matchIdx >= 0)
                {
                    enrichedClaudeIndices.Add(matchIdx);
                    var r = result[matchIdx];
                    var enriched = new AgentSession
                    {
                        SessionId = r.SessionId,
                        Agent = r.Agent,
                        Host = "t3code",
                        HostLabel = "T3 Code",
                        Model = !string.IsNullOrEmpty(r.Model) ? r.Model : t3.Model,
                        Usage = r.Usage,
                        StartedUtc = r.StartedUtc != default ? r.StartedUtc : t3.StartedUtc,
                        Cwd = r.Cwd,
                        ProjectName = r.ProjectName,
                        Entrypoint = r.Entrypoint,
                        Pid = r.Pid,
                        Status = StatusRank(t3.Status) < StatusRank(r.Status) ? t3.Status : r.Status,
                        IsThinking = StatusRank(t3.Status) < StatusRank(r.Status) ? t3.IsThinking : r.IsThinking,
                        NeedsApproval = r.NeedsApproval || (StatusRank(t3.Status) < StatusRank(r.Status) && t3.NeedsApproval),
                        CurrentTool = r.CurrentTool ?? (StatusRank(t3.Status) < StatusRank(r.Status) ? t3.CurrentTool : null),
                        CurrentTarget = r.CurrentTarget ?? (StatusRank(t3.Status) < StatusRank(r.Status) ? t3.CurrentTarget : null),
                        LastMessage = StatusRank(t3.Status) < StatusRank(r.Status) && string.IsNullOrEmpty(r.CurrentTool)
                            ? t3.LastMessage
                            : r.LastMessage,
                        TokensSpent = r.TokensSpent,
                        LastActivityUtc = t3.LastActivityUtc > r.LastActivityUtc ? t3.LastActivityUtc : r.LastActivityUtc,
                        Subagents = MergeSubagents(r.Subagents, t3.Subagents),
                    };
                    result[matchIdx] = enriched;
                }
                else
                {
                    result.Add(t3);
                }
            }
            else if (agent is "codex" or "antigravity")
            {
                IReadOnlyList<UsageWindow>? preservedUsage = null;
                var preservedSubagents = new List<SubagentInfo>();
                {
                    for (int i = result.Count - 1; i >= 0; i--)
                    {
                        var r = result[i];
                        if (!string.Equals(r.Host, "t3code", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(r.Agent, agent, StringComparison.OrdinalIgnoreCase) &&
                            (Is(r, t3.NativeId) ||
                             (t3Cwd.Length > 0 && string.Equals(NormalizePath(r.Cwd), t3Cwd, StringComparison.OrdinalIgnoreCase))))
                        {
                            if (preservedUsage is null && r.Usage.Count > 0)
                                preservedUsage = r.Usage;
                            if (r.Subagents.Count > 0)
                                preservedSubagents.AddRange(r.Subagents);
                            result.RemoveAt(i);
                        }
                    }
                }
                if (preservedUsage is not null && t3.Usage.Count == 0)
                    t3.Usage = preservedUsage;
                if (preservedSubagents.Count > 0)
                    t3.Subagents = MergeSubagents(preservedSubagents, t3.Subagents);
                result.Add(t3);
            }
            else
            {
                result.Add(t3);
            }
        }

        return result;
    }

    private static IReadOnlyList<SubagentInfo> MergeSubagents(
        IReadOnlyList<SubagentInfo> local,
        IReadOnlyList<SubagentInfo> t3)
    {
        if (local.Count == 0) return t3;
        if (t3.Count == 0) return local;

        static int SubRank(SessionStatus s) => s switch
        {
            SessionStatus.NeedsYou => 0,
            SessionStatus.Working => 1,
            _ => 2,
        };

        var byId = new Dictionary<string, SubagentInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in local) byId[s.Id] = s;
        foreach (var s in t3)
        {
            if (!byId.TryGetValue(s.Id, out var prev) || SubRank(s.Status) <= SubRank(prev.Status))
                byId[s.Id] = s;
        }
        return byId.Values
            .OrderBy(s => SubRank(s.Status))
            .ThenByDescending(s => s.StartedUtc)
            .ToList();
    }

    private static string NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? "" : path.Trim().Replace('/', '\\').TrimEnd('\\');

    /// <summary>Is a Cursor window (or its headless CLI agent) actually running?</summary>
    private static bool CursorRunning() =>
        Interop.ProcessTree.AnyRunning("Cursor", "cursor-agent");

    /// <summary>Is the OpenCode CLI running? (Its store is only meaningful while it is.)</summary>
    private static bool OpenCodeRunning() =>
        Interop.ProcessTree.AnyRunning("opencode", "opencode.exe");

    /// <summary>Is T3 Code running? (Observed process name "T3 Code (Beta)"; also accept "T3 Code".)</summary>
    private static bool T3Running() =>
        Interop.ProcessTree.AnyRunning("T3 Code (Beta)", "T3 Code");

    // ---------- file system watchers ----------

    private void TryAttachWatchers()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (_sessionsWatcher is null)
                {
                    var dir = Path.Combine(_claudeHome, "sessions");
                    if (Directory.Exists(dir))
                        _sessionsWatcher = MakeWatcher(dir, "*.json", includeSubdirectories: false);
                }
                if (_projectsWatcher is null)
                {
                    var dir = Path.Combine(_claudeHome, "projects");
                    if (Directory.Exists(dir))
                        _projectsWatcher = MakeWatcher(dir, "*.jsonl", includeSubdirectories: true);
                }
                if (_multiSource && _codexWatcher is null && Directory.Exists(_codexDir))
                    _codexWatcher = MakeWatcher(_codexDir, "*.jsonl", includeSubdirectories: true);
                if (_multiSource && _cursorWatcher is null && Directory.Exists(_cursorProjectsDir))
                    _cursorWatcher = MakeWatcher(_cursorProjectsDir, "*.jsonl", includeSubdirectories: true);
            }
            catch (Exception ex)
            {
                AppLog.Write("SessionWatcher: watcher attach failed: " + ex.Message);
            }
        }
    }

    private FileSystemWatcher MakeWatcher(string dir, string filter, bool includeSubdirectories)
    {
        var watcher = new FileSystemWatcher(dir, filter)
        {
            IncludeSubdirectories = includeSubdirectories,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName |
                           NotifyFilters.Size | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024, // transcripts append fast; avoid overflow
        };
        // A create/delete/rename can mean a NEW session directory, which is the one
        // thing CursorTail's cached directory structure cannot notice on its own.
        // Appends (Changed) never change the structure, so they must not invalidate it.
        void Structural()
        {
            // One watcher type per directory, but both caches key off "a file appeared
            // or vanished", and rebuilding either is cheap — so drop both rather than
            // thread the distinction through for no measurable gain.
            CursorTail.InvalidateStructure();
            TranscriptTail.InvalidateTranscriptMap();
            Kick();
        }
        watcher.Changed += (_, _) => Kick();
        watcher.Created += (_, _) => Structural();
        watcher.Deleted += (_, _) => Structural();
        watcher.Renamed += (_, _) => Structural();
        watcher.Error += (_, e) => OnWatcherError(watcher, e);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void OnWatcherError(FileSystemWatcher watcher, ErrorEventArgs e)
    {
        AppLog.Write("SessionWatcher: fs watcher error: " + (e.GetException()?.Message ?? "unknown"));
        lock (_gate)
        {
            // Drop it; the next poll tick re-attaches a fresh one.
            if (ReferenceEquals(watcher, _sessionsWatcher)) _sessionsWatcher = null;
            else if (ReferenceEquals(watcher, _projectsWatcher)) _projectsWatcher = null;
            else if (ReferenceEquals(watcher, _codexWatcher)) _codexWatcher = null;
            else if (ReferenceEquals(watcher, _cursorWatcher)) _cursorWatcher = null;
        }
        try { watcher.Dispose(); } catch { }
        Kick(); // a buffer overflow means events were lost — rebuild soon
    }

    // ---------- liveness ----------

    /// <summary>
    /// Closing a session tab removes its registry file, but a hard crash can leave a
    /// stale one — verify the process actually exists before trusting the entry.
    /// </summary>
    private static bool IsProcessAlive(int pid) => Interop.ProcessTree.IsAlive(pid);
}
