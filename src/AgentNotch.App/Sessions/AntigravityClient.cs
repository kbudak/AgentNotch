using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Usage;
using Microsoft.Data.Sqlite;

namespace AgentNotch.App.Sessions;

/// <summary>
/// Collects Antigravity (Google) agent tasks — "cascade trajectories" — from the
/// local language_server RPC. A C# port of the agent-task part of the proven
/// Electron collector (collectors/antigravity.js), with discovery done fully
/// in-process instead of spawning PowerShell: the language_server process via
/// <see cref="Process"/>, the CSRF token from Antigravity's own startup logs, and
/// the listening loopback ports via GetExtendedTcpTable. Never throws; while
/// Antigravity isn't running <see cref="Latest"/> is simply empty.
/// </summary>
public sealed class AntigravityClient : IDisposable
{
    private const string RpcPath =
        "/exa.language_server_pb.LanguageServerService/GetAllCascadeTrajectories";
    private const string QuotaPath =
        "/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary";
    private const string ConfigPath =
        "/exa.language_server_pb.LanguageServerService/GetCascadeModelConfigData";
    private const string CsrfHeader = "x-codeium-csrf-token";
    private const string AltCsrfHeader = "x-antigravity-csrf-token";

    /// <summary>How much of each Antigravity log we read from the end looking for the token.</summary>
    private const int LogTailBytes = 512 * 1024;

    /// <summary>Default cap for unit-tested MapTrajectories.</summary>
    private const int MaxTasks = 4;

    /// <summary>Live cap so parallel chats and subagent hosts aren't dropped.</summary>
    private const int LiveMaxTasks = 12;

    /// <summary>Floor between actual refresh attempts — callers may invoke <see cref="RefreshIfDue"/> freely.</summary>
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a discovered (token, ports) endpoint is trusted before re-discovery.</summary>
    private static readonly TimeSpan ServerTtl = TimeSpan.FromSeconds(60);

    /// <summary>Short retry delay while Antigravity is still booting its language_server.</summary>
    private static readonly TimeSpan StartupRpcRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>Steady-state retry delay when RPC remains unreachable.</summary>
    private static readonly TimeSpan SteadyRpcRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>How long quotas and model configs are cached before re-fetching.</summary>
    internal static readonly TimeSpan QuotaRefreshInterval = TimeSpan.FromSeconds(25);

    /// <summary>Retry interval when quotas have not been populated yet.</summary>
    internal static readonly TimeSpan QuotaEmptyRetryInterval = TimeSpan.FromSeconds(3);

    /// <summary>Non-working trajectories idle longer than this are leftovers — drop them.</summary>
    private static readonly TimeSpan TaskKeep = TimeSpan.FromMinutes(10);

    /// <summary>Active working trajectories/subagents stay visible up to this long between writes.</summary>
    private static readonly TimeSpan WorkingKeep = TimeSpan.FromMinutes(45);

    // Loopback-only HTTP client: never route 127.0.0.1 RPC calls through a system/env HTTP proxy.
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
    }) { Timeout = TimeSpan.FromSeconds(8) };

    // Loopback-only HTTPS client for language_server endpoints serving a self-signed cert on 127.0.0.1.
    private static readonly HttpClient HttpsHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        SslOptions =
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        },
    }) { Timeout = TimeSpan.FromSeconds(8) };

    private readonly object _gate = new();
    private volatile IReadOnlyList<AgentSession> _latest = Array.Empty<AgentSession>();
    private (List<(string Token, string Source)> Tokens, int[] Ports)? _server;
    private (string Token, string Source, int Port, bool UseHttps)? _activeEndpoint;
    private DateTime _serverCheckedUtc = DateTime.MinValue;
    private DateTime _lastAttemptUtc = DateTime.MinValue;
    private DateTime _nextRpcProbeUtc;
    private int _consecutiveRpcFailures;
    private DateTime _quotasLastFetchedUtc = DateTime.MinValue;
    private volatile IReadOnlyList<UsageWindow> _geminiUsage = Array.Empty<UsageWindow>();
    private volatile IReadOnlyList<UsageWindow> _claudeGptUsage = Array.Empty<UsageWindow>();
    private volatile IReadOnlyList<UsageWindow> _argonUsage = Array.Empty<UsageWindow>();
    private volatile IReadOnlyDictionary<string, string> _modelLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    internal static volatile IReadOnlyList<UsageWindow> SharedGeminiUsage = Array.Empty<UsageWindow>();
    private string? _lastRpcDiagLog;
    private string? _lastBrainDiagLog;

    /// <summary>Latest Gemini usage windows for use across providers (e.g. OpenCode with Gemini).</summary>
    public static IReadOnlyList<UsageWindow> LatestGeminiUsage => ClaudeUsageClient.RollOver(SharedGeminiUsage, DateTime.UtcNow);
    private bool _refreshing;
    private volatile bool _disposed;

    /// <summary>Result of the last successful fetch; empty while Antigravity isn't running.</summary>
    public IReadOnlyList<AgentSession> Latest => _latest;

    /// <summary>Fired whenever Antigravity sessions are updated.</summary>
    public event Action? Refreshed;

    /// <summary>
    /// Requests a refresh. Non-blocking and safe to call as often as convenient:
    /// at most one refresh runs at a time, actual attempts are ≥1.5s apart, and the
    /// work happens on a fire-and-forget threadpool task. Never throws.
    /// </summary>
    public void RefreshIfDue()
    {
        try
        {
            if (_disposed) return;
            lock (_gate)
            {
                if (_refreshing) return;
                if (DateTime.UtcNow - _lastAttemptUtc < MinRefreshInterval) return;
                _refreshing = true;
                _lastAttemptUtc = DateTime.UtcNow;
            }
            _ = Task.Run(RefreshAsync);
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: refresh scheduling failed: " + ex.Message);
            lock (_gate) { _refreshing = false; }
        }
    }

    public void Dispose() => _disposed = true;

    // ---------- refresh pipeline ----------

    private async Task RefreshAsync()
    {
        try
        {
            if (!IsAntigravityRunning())
            {
                ClearSessions();
                _nextRpcProbeUtc = DateTime.MinValue;
                _consecutiveRpcFailures = 0;
                return;
            }

            if (DateTime.UtcNow < _nextRpcProbeUtc)
            {
                PublishLocalSessions();
                return;
            }

            bool rpcConnected = false;

            // Fast path: reuse last verified (token, port, scheme) without probing other ports/tokens.
            if (_activeEndpoint is { } active)
            {
                var (fastResp, _) = await CallRpcWithDiagAsync(active.Port, active.Token, RpcPath, active.UseHttps).ConfigureAwait(false);
                if (fastResp is { } okResp && IsValidTrajectoriesResponse(okResp))
                {
                    rpcConnected = true;
                    _consecutiveRpcFailures = 0;
                    await RefreshQuotasAndConfigsAsync(active.Port, active.Token, active.UseHttps).ConfigureAwait(false);
                    var nowUtc = DateTime.UtcNow;
                    var tasks = MergeActiveBrainSessions(MapTrajectories(okResp, nowUtc, LiveMaxTasks), CollectFromBrainDir(nowUtc));
                    if (tasks.Count > 0)
                    {
                        var first = tasks[0];
                        LogRpcDiagOnce($"antigravity: rpc ok port={active.Port} https={active.UseHttps} token={active.Source} tasks={tasks.Count} first=[proj={first.ProjectName} model={first.Model} tokens={first.TokensSpent} usage={first.Usage.Count} subs={first.Subagents.Count}]");
                        _latest = tasks;
                        Refreshed?.Invoke();
                        return;
                    }
                    LogRpcDiagOnce($"antigravity: rpc empty port={active.Port} https={active.UseHttps} token={active.Source} usage={_geminiUsage.Count}");
                }
                else
                {
                    _activeEndpoint = null;
                }
            }

            if (!rpcConnected)
            {
                var server = GetServer();
                if (server is { } srv)
                {
                    var probeNotes = new List<string>(srv.Ports.Length);
                    var rpcPorts = new List<(int Port, bool UseHttps)>();

                    // Pass 1: try the primary token across all listening ports, recording any port that
                    // speaks Connect RPC (even if it answered 401 unauthenticated with the first token).
                    var primary = srv.Tokens[0];
                    foreach (var port in srv.Ports)
                    {
                        if (_disposed) return;
                        var (hit, note, authPort) = await ProbePortAsync(port, primary.Token).ConfigureAwait(false);
                        if (hit is { } ok)
                        {
                            rpcConnected = true;
                            _consecutiveRpcFailures = 0;
                            _activeEndpoint = (primary.Token, primary.Source, port, ok.UseHttps);
                            await RefreshQuotasAndConfigsAsync(port, primary.Token, ok.UseHttps).ConfigureAwait(false);
                            var nowUtc = DateTime.UtcNow;
                            var tasks = MergeActiveBrainSessions(MapTrajectories(ok.Response, nowUtc, LiveMaxTasks), CollectFromBrainDir(nowUtc));
                            if (tasks.Count > 0)
                            {
                                var first = tasks[0];
                                LogRpcDiagOnce($"antigravity: rpc ok port={port} https={ok.UseHttps} token={primary.Source} tasks={tasks.Count} first=[proj={first.ProjectName} model={first.Model} tokens={first.TokensSpent} usage={first.Usage.Count} subs={first.Subagents.Count}]");
                                _latest = tasks;
                                Refreshed?.Invoke();
                                return;
                            }
                            LogRpcDiagOnce($"antigravity: rpc empty port={port} https={ok.UseHttps} token={primary.Source} usage={_geminiUsage.Count}");
                            break;
                        }
                        if (authPort is { } ap) rpcPorts.Add(ap);
                        probeNotes.Add($"{port}:{note}");
                    }

                    // Pass 2: if a Connect RPC port answered 401 with the first token, try remaining candidate tokens on those ports only.
                    if (!rpcConnected && rpcPorts.Count > 0 && srv.Tokens.Count > 1)
                    {
                        for (int ti = 1; ti < srv.Tokens.Count && !rpcConnected; ti++)
                        {
                            var cand = srv.Tokens[ti];
                            foreach (var (port, useHttps) in rpcPorts)
                            {
                                if (_disposed) return;
                                var (resp, _) = await CallRpcWithDiagAsync(port, cand.Token, RpcPath, useHttps).ConfigureAwait(false);
                                if (resp is { } okResp && IsValidTrajectoriesResponse(okResp))
                                {
                                    rpcConnected = true;
                                    _consecutiveRpcFailures = 0;
                                    _activeEndpoint = (cand.Token, cand.Source, port, useHttps);
                                    await RefreshQuotasAndConfigsAsync(port, cand.Token, useHttps).ConfigureAwait(false);
                                    var nowUtc = DateTime.UtcNow;
                                    var tasks = MergeActiveBrainSessions(MapTrajectories(okResp, nowUtc, LiveMaxTasks), CollectFromBrainDir(nowUtc));
                                    if (tasks.Count > 0)
                                    {
                                        var first = tasks[0];
                                        LogRpcDiagOnce($"antigravity: rpc ok port={port} https={useHttps} token={cand.Source} tasks={tasks.Count} first=[proj={first.ProjectName} model={first.Model} tokens={first.TokensSpent} usage={first.Usage.Count} subs={first.Subagents.Count}]");
                                        _latest = tasks;
                                        Refreshed?.Invoke();
                                        return;
                                    }
                                    LogRpcDiagOnce($"antigravity: rpc empty port={port} https={useHttps} token={cand.Source} usage={_geminiUsage.Count}");
                                    break;
                                }
                            }
                        }
                    }

                    if (!rpcConnected)
                    {
                        LogRpcDiagOnce($"antigravity: rpc unavailable (authPorts={rpcPorts.Count}, fallback=brain)");
                    }
                }
                else
                {
                    LogRpcDiagOnce("antigravity: rpc discovery returned null (using brain fallback)");
                }
            }

            if (!rpcConnected)
            {
                _consecutiveRpcFailures++;
                var retryDelay = _consecutiveRpcFailures <= 3 ? StartupRpcRetryDelay : SteadyRpcRetryDelay;
                _nextRpcProbeUtc = DateTime.UtcNow + retryDelay;
                lock (_gate)
                {
                    _server = null;
                    _serverCheckedUtc = DateTime.MinValue;
                    _activeEndpoint = null;
                }
            }

            PublishLocalSessions();
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: refresh failed: " + ex.Message);
        }
        finally
        {
            lock (_gate) { _refreshing = false; }
        }
    }

    internal static List<AgentSession> MergeActiveBrainSessions(
        List<AgentSession> rpcTasks,
        IReadOnlyList<AgentSession> local)
    {
        try
        {
            if (local.Count == 0) return rpcTasks;

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void MarkSeen(string? id)
            {
                if (string.IsNullOrWhiteSpace(id)) return;
                seenIds.Add(id);
                if (id.StartsWith("antigravity:", StringComparison.OrdinalIgnoreCase))
                    seenIds.Add(id["antigravity:".Length..]);
            }

            foreach (var t in rpcTasks)
            {
                MarkSeen(t.SessionId);
                MarkSeen(t.NativeId);
                foreach (var sa in t.Subagents)
                    MarkSeen(sa.Id);
            }

            foreach (var b in local)
            {
                if (b.Status is not (SessionStatus.Working or SessionStatus.NeedsYou)) continue;
                var rawId = b.SessionId.StartsWith("antigravity:", StringComparison.OrdinalIgnoreCase)
                    ? b.SessionId["antigravity:".Length..]
                    : b.SessionId;
                if (seenIds.Contains(b.SessionId)
                    || seenIds.Contains(rawId)
                    || (!string.IsNullOrEmpty(b.NativeId) && seenIds.Contains(b.NativeId)))
                    continue;
                rpcTasks.Add(b);
                MarkSeen(b.SessionId);
                MarkSeen(b.NativeId);
            }
        }
        catch { /* never break live RPC results */ }
        return rpcTasks;
    }

    private void PublishLocalSessions()
    {
        var tasks = CollectFromBrainDir(DateTime.UtcNow);
        bool changed = tasks.Count > 0 || _latest.Count > 0;
        _latest = tasks;
        if (tasks.FirstOrDefault() is { } first)
            LogBrainDiagOnce($"antigravity: local sessions={tasks.Count} first=[proj={first.ProjectName} model={first.Model} tokens={first.TokensSpent} usage={first.Usage.Count}]");
        if (changed) Refreshed?.Invoke();
    }

    private void ClearSessions()
    {
        bool wasNotEmpty = _latest.Count > 0;
        _latest = Array.Empty<AgentSession>();
        _server = null;
        _serverCheckedUtc = DateTime.MinValue;
        _activeEndpoint = null;
        if (wasNotEmpty) Refreshed?.Invoke();
    }

    private void LogRpcDiagOnce(string message)
    {
        if (string.Equals(_lastRpcDiagLog, message, StringComparison.Ordinal)) return;
        _lastRpcDiagLog = message;
        AppLog.Write(message);
    }

    private void LogBrainDiagOnce(string message)
    {
        if (string.Equals(_lastBrainDiagLog, message, StringComparison.Ordinal)) return;
        _lastBrainDiagLog = message;
        AppLog.Write(message);
    }

    private static bool IsAntigravityRunning()
    {
        if (Interop.ProcessTree.AnyRunning("antigravity", "language_server", "language_server_windows_x64"))
            return true;
        foreach (var entry in Interop.ProcessTree.Snapshot().Values)
        {
            var name = Interop.ProcessTree.TrimExe(entry.ExeFile);
            if (name.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Cached (tokens, ports) endpoint when fresh; otherwise re-discovers.</summary>
    private (List<(string Token, string Source)> Tokens, int[] Ports)? GetServer()
    {
        lock (_gate)
        {
            if (_server is { } cached && DateTime.UtcNow - _serverCheckedUtc < ServerTtl)
                return cached;
        }
        var discovered = DiscoverServer();
        lock (_gate)
        {
            _server = discovered;
            _serverCheckedUtc = DateTime.UtcNow;
        }
        return discovered;
    }

    private static async Task<((JsonElement Response, bool UseHttps)? Hit, string Note, (int Port, bool UseHttps)? AuthPort)> ProbePortAsync(
        int port, string token)
    {
        var (first, note1) = await CallRpcWithDiagAsync(port, token, RpcPath, useHttps: false).ConfigureAwait(false);
        if (first is { } r1 && IsValidTrajectoriesResponse(r1))
            return ((r1, false), "ok", null);

        (int Port, bool UseHttps)? authPort = null;
        if (note1.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase))
            authPort = (port, false);

        // Only try HTTPS when HTTP said it's an HTTPS server or failed transport.
        if (note1.Contains("HTTPS server", StringComparison.OrdinalIgnoreCase)
            || note1.StartsWith("HttpRequestException", StringComparison.Ordinal))
        {
            var (second, note2) = await CallRpcWithDiagAsync(port, token, RpcPath, useHttps: true).ConfigureAwait(false);
            if (second is { } r2 && IsValidTrajectoriesResponse(r2))
                return ((r2, true), "ok", null);
            if (note2.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase))
                authPort ??= (port, true);
            return (null, $"http={note1}/https={note2}", authPort);
        }

        return (null, $"http={note1}", authPort);
    }

    private static bool IsValidTrajectoriesResponse(JsonElement root)
    {
        if (FirstContainer(root, 0) is not null) return true;
        // Proto3 JSON omits empty repeated/map fields, so an empty 200 OK response is "{}".
        return root.ValueKind == JsonValueKind.Object && !root.EnumerateObject().MoveNext();
    }

    private static async Task<JsonElement?> CallRpcAsync(
        int port, string token, string path, bool useHttps = false, string jsonPayload = "{}")
    {
        var (doc, _) = await CallRpcWithDiagAsync(port, token, path, useHttps, jsonPayload).ConfigureAwait(false);
        return doc;
    }

    private static async Task<(JsonElement? Doc, string Note)> CallRpcWithDiagAsync(
        int port, string token, string path, bool useHttps = false, string jsonPayload = "{}")
    {
        try
        {
            var scheme = useHttps ? "https" : "http";
            var client = useHttps ? HttpsHttp : Http;
            var content = new StringContent(jsonPayload, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"{scheme}://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}{path}")
            {
                Content = content,
                Version = useHttps ? new Version(2, 0) : new Version(1, 1),
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            request.Headers.TryAddWithoutValidation(CsrfHeader, token);
            request.Headers.TryAddWithoutValidation(AltCsrfHeader, token);
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");

            using var response = await client.SendAsync(request).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var snippet = CollapseExcerpt(body, 60) ?? "";
                return (null, $"{(int)response.StatusCode}({snippet})");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False)
                return (null, "empty-json");
            return (root.Clone(), "200");
        }
        catch (Exception ex)
        {
            var detail = ex.InnerException?.Message ?? ex.Message;
            return (null, $"{ex.GetType().Name}({CollapseExcerpt(detail, 60)})");
        }
    }

    internal static bool IsQuotaRefreshDue(DateTime lastFetchedUtc, DateTime nowUtc, bool hasQuotas)
        => nowUtc - lastFetchedUtc >= (hasQuotas ? QuotaRefreshInterval : QuotaEmptyRetryInterval);

    private async Task RefreshQuotasAndConfigsAsync(int port, string token, bool useHttps)
    {
        bool hasQuotas = _geminiUsage.Count > 0 || _claudeGptUsage.Count > 0;
        var now = DateTime.UtcNow;
        if (!IsQuotaRefreshDue(_quotasLastFetchedUtc, now, hasQuotas)) return;
        _quotasLastFetchedUtc = now;

        try
        {
            var quotaTask = CallRpcAsync(port, token, QuotaPath, useHttps);
            var configTask = CallRpcAsync(port, token, ConfigPath, useHttps);
            // Parse named account windows (5h / 7d) first so per-model fallback estimates never clobber them.
            var quotaDoc = await quotaTask.ConfigureAwait(false);
            bool gotQuotas = quotaDoc is { } qRoot && ParseQuotas(qRoot);
            var configDoc = await configTask.ConfigureAwait(false);
            if (configDoc is { } cRoot) ParseModelConfigs(cRoot, allowQuotaFallback: !gotQuotas);
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: quota/config refresh failed: " + ex.Message);
        }
    }

    internal bool ParseQuotas(JsonElement root)
    {
        try
        {
            JsonElement groupsElem = default;
            if (root.TryGetProperty("response", out var resp) && resp.TryGetProperty("groups", out var g1))
                groupsElem = g1;
            else if (root.TryGetProperty("quotaSummary", out var qs) && qs.TryGetProperty("groups", out var g3))
                groupsElem = g3;
            else if (root.TryGetProperty("groups", out var g2))
                groupsElem = g2;

            if (groupsElem.ValueKind != JsonValueKind.Array) return false;

            var gemini = new List<UsageWindow>(2);
            var claudeGpt = new List<UsageWindow>(2);
            var argon = new List<UsageWindow>(1);

            foreach (var group in groupsElem.EnumerateArray())
            {
                var name = FirstString(group, "displayName", "label", "name") ?? "";
                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var b in buckets.EnumerateArray())
                {
                    var window = FirstString(b, "window", "windowName", "period") ?? "";
                    var windowHint = string.IsNullOrWhiteSpace(window)
                        ? FirstString(b, "bucketId", "displayName") ?? ""
                        : window;
                    DateTime? resetUtc = null;
                    if (FirstString(b, "resetTime", "resetsAt") is { } rtStr &&
                        DateTimeOffset.TryParse(rtStr, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                    {
                        resetUtc = dto.UtcDateTime;
                    }

                    double? usedPct = ExtractUsedPercent(b, resetUtc.HasValue);
                    if (usedPct is null) continue;

                    string label = NormalizeQuotaWindowLabel(windowHint);

                    if (name.Contains("Argon", StringComparison.OrdinalIgnoreCase))
                    {
                        UpsertWindow(argon, new UsageWindow("Argon", usedPct.Value, resetUtc));
                    }
                    else if (name.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("GPT", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("Anthropic", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("OpenAI", StringComparison.OrdinalIgnoreCase))
                    {
                        UpsertWindow(claudeGpt, new UsageWindow(label, usedPct.Value, resetUtc));
                    }
                    else
                    {
                        UpsertWindow(gemini, new UsageWindow(label, usedPct.Value, resetUtc));
                    }
                }
            }

            bool updated = false;
            if (gemini.Count > 0)
            {
                gemini.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
                _geminiUsage = gemini;
                SharedGeminiUsage = gemini;
                updated = true;
            }
            if (claudeGpt.Count > 0)
            {
                claudeGpt.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
                _claudeGptUsage = claudeGpt;
                updated = true;
            }
            if (argon.Count > 0)
            {
                _argonUsage = argon;
                updated = true;
            }
            return updated;
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: parse quotas failed: " + ex.Message);
            return false;
        }
    }

    private static double? ExtractUsedPercent(JsonElement obj, bool hasResetTime)
    {
        if (obj.TryGetProperty("remainingFraction", out var rf) && rf.TryGetDouble(out var rem))
            return Math.Clamp(Math.Round((1.0 - rem) * 100), 0, 100);
        if (obj.TryGetProperty("usedFraction", out var uf) && uf.TryGetDouble(out var used))
            return Math.Clamp(Math.Round(used * 100), 0, 100);
        if (obj.TryGetProperty("remainingPercent", out var rp) && rp.TryGetDouble(out var remPct))
            return Math.Clamp(Math.Round(100.0 - remPct), 0, 100);
        if (obj.TryGetProperty("usedPercent", out var up) && up.TryGetDouble(out var usedPct))
            return Math.Clamp(Math.Round(usedPct), 0, 100);
        // Proto3 JSON omits 0.0 float fields (0% remaining == 100% used) when resetTime is present.
        return hasResetTime ? 100 : null;
    }

    private static string NormalizeQuotaWindowLabel(string window)
    {
        var w = window.Trim().ToLowerInvariant();
        if (w is "5h" or "five_hour" or "5_hour" or "5hr" or "short"
            || w.Contains("5h") || w.Contains("five hour") || w.Contains("5-hour") || w.Contains("five_hour"))
            return "5h";
        if (w is "weekly" or "7d" or "seven_day" or "7_day" or "week"
            || w.Contains("weekly") || w.Contains("7d") || w.Contains("seven_day"))
            return "7d";
        if (w.Length > 0) return window;
        // The time until a reset does not identify the length of the window.
        return "Quota";
    }

    private static void UpsertWindow(List<UsageWindow> list, UsageWindow candidate)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Label, candidate.Label, StringComparison.OrdinalIgnoreCase))
            {
                if (candidate.UsedPct > list[i].UsedPct) list[i] = candidate;
                return;
            }
        }
        list.Add(candidate);
    }

    internal void ParseModelConfigs(JsonElement root, bool allowQuotaFallback = true)
    {
        try
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fallbackGemini = new List<UsageWindow>(2);
            var fallbackClaudeGpt = new List<UsageWindow>(2);
            var fallbackArgon = new List<UsageWindow>(1);

            if (root.TryGetProperty("clientModelConfigs", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    string? label = FirstString(item, "label");
                    string? modelId = FirstString(item, "modelId");
                    string? placeholder = null;
                    if (item.TryGetProperty("modelOrAlias", out var moa))
                        placeholder = FirstString(moa, "model");

                    if (!string.IsNullOrEmpty(label))
                    {
                        var clean = CleanModelLabel(label);
                        if (!string.IsNullOrEmpty(modelId)) map[modelId] = clean;
                        if (!string.IsNullOrEmpty(placeholder)) map[placeholder] = clean;
                    }

                    // Fallback quota extraction when RetrieveUserQuotaSummary is empty or unavailable.
                    if (allowQuotaFallback && item.TryGetProperty("quotaInfo", out var qi) && qi.ValueKind == JsonValueKind.Object)
                    {
                        DateTime? resetUtc = null;
                        if (FirstString(qi, "resetTime", "resetsAt") is { } rtStr &&
                            DateTimeOffset.TryParse(rtStr, CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                        {
                            resetUtc = dto.UtcDateTime;
                        }
                        if (ExtractUsedPercent(qi, resetUtc.HasValue) is { } usedPct)
                        {
                            var family = (label ?? modelId ?? placeholder ?? "");
                            var winLabel = NormalizeQuotaWindowLabel(FirstString(qi, "window") ?? "");
                            if (family.Contains("Argon", StringComparison.OrdinalIgnoreCase))
                                UpsertWindow(fallbackArgon, new UsageWindow("Argon", usedPct, resetUtc));
                            else if (family.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                                     || family.Contains("GPT", StringComparison.OrdinalIgnoreCase))
                                UpsertWindow(fallbackClaudeGpt, new UsageWindow(winLabel, usedPct, resetUtc));
                            else
                                UpsertWindow(fallbackGemini, new UsageWindow(winLabel, usedPct, resetUtc));
                        }
                    }
                }
            }

            if (root.TryGetProperty("defaultOverrideModelConfig", out var def) &&
                def.TryGetProperty("modelOrAlias", out var defMoa))
            {
                var defModel = FirstString(defMoa, "model");
                if (!string.IsNullOrEmpty(defModel) && map.TryGetValue(defModel, out var clean))
                    map["default"] = clean;
            }

            if (map.Count > 0) _modelLabels = map;

            if (allowQuotaFallback)
            {
                if (fallbackGemini.Count > 0 && _geminiUsage.Count == 0)
                {
                    fallbackGemini.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
                    _geminiUsage = fallbackGemini;
                    SharedGeminiUsage = fallbackGemini;
                }
                if (fallbackClaudeGpt.Count > 0 && _claudeGptUsage.Count == 0)
                {
                    fallbackClaudeGpt.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
                    _claudeGptUsage = fallbackClaudeGpt;
                }
                if (fallbackArgon.Count > 0 && _argonUsage.Count == 0)
                {
                    _argonUsage = fallbackArgon;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: parse model configs failed: " + ex.Message);
        }
    }

    public static string CleanModelLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "Gemini";
        int idx = label.IndexOf('(');
        if (idx > 0) label = label[..idx].Trim();
        return label.Trim();
    }

    public IReadOnlyList<UsageWindow> GetUsageForModel(string? model)
    {
        var m = (model ?? "").ToLowerInvariant();
        if (m.Contains("claude") || m.Contains("gpt") || m.Contains("3p"))
            return _claudeGptUsage;
        if (m.Contains("argon"))
        {
            var list = new List<UsageWindow>();
            var g5h = _geminiUsage.FirstOrDefault(w => w.Label == "5h");
            if (g5h is not null) list.Add(g5h);
            var argon = _argonUsage.FirstOrDefault() ?? _geminiUsage.FirstOrDefault(w => w.Label == "7d");
            if (argon is not null) list.Add(argon);
            return list.Count > 0 ? list : _geminiUsage;
        }
        return _geminiUsage;
    }

    // ---------- discovery (daemon metadata + process + token + ports) ----------

    private static readonly string DaemonDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity", "daemon");

    internal sealed record DaemonEndpoint(int Pid, int HttpPort, int HttpsPort, string CsrfToken, string Source);

    /// <summary>
    /// Reads live Antigravity language_server daemon descriptors (<c>hub_*.json</c> and <c>ls_*.json</c>)
    /// written under <c>~/.gemini/antigravity/daemon/</c>. Stale files whose pid is no longer alive are ignored.
    /// </summary>
    internal static List<DaemonEndpoint> ReadDaemonEndpoints(
        string daemonDir,
        Func<int, bool> isPidAlive,
        IReadOnlySet<int>? preferredPids = null)
    {
        var results = new List<(DaemonEndpoint Endpoint, bool Preferred, bool IsHub, DateTime MtimeUtc)>();
        if (!Directory.Exists(daemonDir)) return new List<DaemonEndpoint>();

        try
        {
            foreach (var file in Directory.EnumerateFiles(daemonDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                bool isHub = name.StartsWith("hub_", StringComparison.OrdinalIgnoreCase);
                bool isLs = name.StartsWith("ls_", StringComparison.OrdinalIgnoreCase);
                if (!isHub && !isLs) continue;

                try
                {
                    var mtimeUtc = File.GetLastWriteTimeUtc(file);
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;

                    int pid = root.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out var p) ? p : 0;
                    if (pid <= 0 || !isPidAlive(pid)) continue;

                    string? token = FirstString(root, "csrfToken", "csrf_token");
                    if (string.IsNullOrEmpty(token)) continue;

                    int httpPort = root.TryGetProperty("httpPort", out var hp) && hp.TryGetInt32(out var h) && h > 0 ? h : 0;
                    int httpsPort = root.TryGetProperty("httpsPort", out var hsp) && hsp.TryGetInt32(out var hs) && hs > 0 ? hs : 0;
                    if (httpPort == 0 && httpsPort == 0) continue;

                    bool preferred = preferredPids is not null && preferredPids.Contains(pid);
                    results.Add((new DaemonEndpoint(pid, httpPort, httpsPort, token, $"daemon({name})"), preferred, isHub, mtimeUtc));
                }
                catch { /* skip corrupt or half-written descriptor */ }
            }
        }
        catch { }

        return results
            .OrderByDescending(x => x.Preferred)
            .ThenByDescending(x => x.IsHub)
            .ThenByDescending(x => x.MtimeUtc)
            .Select(x => x.Endpoint)
            .ToList();
    }

    private static (List<(string Token, string Source)> Tokens, int[] Ports)? DiscoverServer()
    {
        try
        {
            var pids = FindLanguageServerPids();
            var pidSet = pids.Count > 0 ? new HashSet<int>(pids) : null;

            // Primary path (Antigravity 2.0+): daemon/hub_*.json and ls_*.json carry the live pid,
            // exact httpPort/httpsPort, and current CSRF token directly.
            var daemons = ReadDaemonEndpoints(DaemonDir, Interop.ProcessTree.IsAlive, pidSet);
            if (daemons.Count > 0)
            {
                var primary = daemons[0];
                var tokens = new List<(string Token, string Source)>(6);
                var seenTokens = new HashSet<string>(StringComparer.Ordinal);
                foreach (var d in daemons)
                {
                    if (seenTokens.Add(d.CsrfToken))
                        tokens.Add((d.CsrfToken, d.Source));
                }

                var ports = new List<int>(4);
                void AddPort(int port) { if (port > 0 && !ports.Contains(port)) ports.Add(port); }
                AddPort(primary.HttpPort);
                AddPort(primary.HttpsPort);
                foreach (var p in ListeningLoopbackPorts(primary.Pid))
                    AddPort(p);

                if (tokens.Count > 0 && ports.Count > 0)
                    return (tokens, ports.ToArray());
            }

            // Legacy fallback: process cmdline + startup logs + listening loopback ports.
            if (pids.Count == 0) return null;
            foreach (var pid in pids)
            {
                var ports = ListeningLoopbackPorts(pid);
                if (ports.Length == 0) continue;
                var tokens = FindCsrfTokens(pid);
                if (tokens.Count == 0) continue;
                return (tokens, ports);
            }
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: server discovery failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Running language_server processes belonging to Antigravity (ordered confirmed
    /// Antigravity-owned first, newest first). Tolerates renamed binaries such as
    /// language_server_windows_x64.
    /// </summary>
    private static List<int> FindLanguageServerPids()
    {
        var candidatePids = new List<int>();
        foreach (var (pid, entry) in Interop.ProcessTree.Snapshot())
        {
            var name = Interop.ProcessTree.TrimExe(entry.ExeFile);
            if (name.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                candidatePids.Add(pid);
        }
        if (candidatePids.Count == 0) return candidatePids;

        var confirmed = new List<(int Pid, DateTime Start)>();
        var fallback = new List<(int Pid, DateTime Start)>();

        foreach (var pid in candidatePids)
        {
            Process? process = null;
            try
            {
                process = Process.GetProcessById(pid);
                string? path = null;
                try { path = process.MainModule?.FileName; }
                catch { /* elevated or already-exited process — path unknown */ }

                var start = DateTime.MinValue;
                try { start = process.StartTime; } catch { }

                if (path is null)
                    fallback.Add((pid, start));
                else if (path.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
                    confirmed.Add((pid, start));
            }
            catch { }
            finally
            {
                try { process?.Dispose(); } catch { }
            }
        }

        return confirmed.OrderByDescending(x => x.Start)
            .Concat(fallback.OrderByDescending(x => x.Start))
            .Select(x => x.Pid)
            .ToList();
    }

    private static readonly Regex CsrfTokenPattern = new(
        @"(?:--)?csrf_token[\s=:\x22]+([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F-]{16,})",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Candidate CSRF tokens in priority order: live language_server command line first,
    /// then newest Antigravity startup logs (tail + head, deduplicated).
    /// </summary>
    private static List<(string Token, string Source)> FindCsrfTokens(int pid = 0)
    {
        var result = new List<(string Token, string Source)>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string token, string source)
        {
            if (result.Count >= 6 || string.IsNullOrEmpty(token)) return;
            if (seen.Add(token)) result.Add((token, source));
        }

        if (pid > 0)
        {
            var cmd = Interop.ProcessTree.GetCommandLine(pid);
            if (!string.IsNullOrEmpty(cmd))
            {
                var match = CsrfTokenPattern.Match(cmd);
                if (match.Success) Add(match.Groups[1].Value, $"cmdline(pid={pid})");
            }
        }

        var logs = new List<FileInfo>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        void TryAddLogs(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.log", SearchOption.AllDirectories))
                {
                    try { logs.Add(new FileInfo(file)); } catch { }
                }
            }
            catch { }
        }

        TryAddLogs(Path.Combine(appData, "Antigravity", "logs"));
        TryAddLogs(Path.Combine(appData, "Antigravity IDE", "logs"));
        TryAddLogs(Path.Combine(localAppData, "Antigravity", "logs"));
        TryAddLogs(Path.Combine(userProfile, ".gemini", "antigravity", "logs"));

        foreach (var log in logs.OrderByDescending(SafeLastWriteUtc))
        {
            if (result.Count >= 6) break;
            var tail = ReadTailText(log.FullName);
            if (tail is not null)
            {
                var matches = CsrfTokenPattern.Matches(tail);
                for (int i = matches.Count - 1; i >= 0 && result.Count < 6; i--)
                    Add(matches[i].Groups[1].Value, $"log-tail({log.Name})");
            }
            var head = ReadHeadText(log.FullName);
            if (head is not null)
            {
                var matches = CsrfTokenPattern.Matches(head);
                for (int i = matches.Count - 1; i >= 0 && result.Count < 6; i--)
                    Add(matches[i].Groups[1].Value, $"log-head({log.Name})");
            }
        }
        return result;
    }

    private static DateTime SafeLastWriteUtc(FileInfo file)
    {
        try { return file.LastWriteTimeUtc; } catch { return DateTime.MinValue; }
    }

    /// <summary>First ≤64KB of a log file — startup flags including --csrf_token land here.</summary>
    private static string? ReadHeadText(string path)
    {
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            int len = (int)Math.Min(fs.Length, 64 * 1024);
            if (len <= 0) return null;
            var buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                fs.ReadExactly(buf, 0, len);
                return Encoding.UTF8.GetString(buf, 0, len);
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Last ≤<paramref name="maxBytes"/> of a (possibly still-open) file; null when unreadable.</summary>
    private static string? ReadTailText(string path, int maxBytes = LogTailBytes)
    {
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long size = fs.Length;
            int len = (int)Math.Min(size, maxBytes);
            if (len <= 0) return null;
            fs.Position = size - len;
            var buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                fs.ReadExactly(buf, 0, len);
                return Encoding.UTF8.GetString(buf, 0, len);
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }
        catch
        {
            return null;
        }
    }

    // ---------- listening ports (GetExtendedTcpTable) ----------

    private const int AfInet = 2;                    // AF_INET
    private const int TcpTableOwnerPidListener = 3;  // TCP_TABLE_OWNER_PID_LISTENER
    private const uint ErrorInsufficientBuffer = 122;

    /// <summary>127.0.0.1 in network byte order, read back as a little-endian uint.</summary>
    private const uint LoopbackNetworkOrder = 0x0100007F;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable, ref int size, bool order, int addressFamily, int tableClass, uint reserved);

    /// <summary>IPv4 loopback ports the given pid is LISTENing on (the in-process netstat).</summary>
    private static int[] ListeningLoopbackPorts(int pid)
    {
        try
        {
            // The table can grow between the size query and the fetch — retry a few times.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int size = 0;
                _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
                if (size < sizeof(int)) return Array.Empty<int>();

                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    uint result = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
                    if (result == ErrorInsufficientBuffer) continue;
                    if (result != 0 || size < sizeof(int)) return Array.Empty<int>();

                    int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
                    int count = Marshal.ReadInt32(buffer);
                    int maxRows = (size - sizeof(int)) / rowSize;
                    if (count <= 0) return Array.Empty<int>();
                    if (count > maxRows) count = maxRows; // never read past the buffer

                    var ports = new List<int>();
                    var rowPtr = IntPtr.Add(buffer, sizeof(int));
                    for (int i = 0; i < count; i++, rowPtr = IntPtr.Add(rowPtr, rowSize))
                    {
                        var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                        if (row.OwningPid != (uint)pid) continue;
                        if (row.LocalAddr != LoopbackNetworkOrder) continue; // 127.0.0.1 only, like the JS netstat match
                        int port = (int)(((row.LocalPort & 0xFF) << 8) | ((row.LocalPort >> 8) & 0xFF));
                        if (port > 0 && !ports.Contains(port)) ports.Add(port);
                    }
                    return ports.ToArray();
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            return Array.Empty<int>();
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: port lookup failed: " + ex.Message);
            return Array.Empty<int>();
        }
    }

    // ---------- pure mapping (unit-tested) ----------

    // The live server returns {"trajectorySummaries": {"<guid>": {trajectory}, ...}}
    // — an OBJECT map, not an array — so the container search accepts both and the
    // trajectory list is the map's values. Other keys are kept for forward-compat.
    private static readonly string[] ContainerKeys =
        { "trajectorySummaries", "trajectories", "cascadeTrajectories", "summaries", "items" };
    private static readonly string[] StatusKeys = { "status", "state", "executionStatus", "executorStatus" };
    private static readonly string[] SummaryKeys = { "summary", "title", "description", "lastAgentMessage" };
    private static readonly string[] TimeKeys = { "lastModifiedTime", "updatedAt", "updateTime", "modifiedAt", "createdAt" };
    private static readonly string[] CwdKeys = { "cwd", "workspacePath", "projectPath", "repositoryPath" };
    // Real trajectories carry no top-level cwd — it's a file:// URI on the workspace.
    private static readonly string[] WorkspaceUriKeys = { "workspaceFolderAbsoluteUri", "gitRootAbsoluteUri" };
    private static readonly string[] CreatedKeys = { "createdTime", "createdAt", "creationTime" };
    private static readonly string[] IdKeys = { "trajectoryId", "trajectory_id", "id" };
    private static readonly string[] SecondsKeys = { "seconds", "_seconds" };

    private static readonly Regex NeedsYouStatus = new(
        "waiting.*(user|input|approval)|needs.*(user|input)|blocked|" +
        "pending.*(approval|user|input)|awaiting|user_action|user_input|require",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WorkingStatus = new(
        "running|active|executing|generating|in.?progress|streaming",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FinishedStatus = new(
        "complete|finished|done|idle|stopped|cancelled",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(
        "\\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public struct TranscriptInfo
    {
        public SessionStatus? Status;
        public string? Tool;
        public string? Target;
        public string? Message;
        public string? Cwd;
        public string? Model;
        public long TokensSpent;
        public DateTime? StartedUtc;
        public DateTime? TimestampUtc;
        public IReadOnlyList<SubagentInfo>? BackgroundTasks;
    }

    private static readonly Regex AgBgStartRegex = new(
        @"^Tool is running as a background task with task id:\s*([^\s\r\n]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex AgBgDescRegex = new(
        @"^Task Description:\s*([^\r\n]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex AgBgFinishRegex = new(
        @"Task id\s+""([^""]+)""\s+finished",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ModelSelectionPattern = new(
        @"Model Selection(?:`|\\u0060)?\s+from\s+.*?\s+to\s+(.*?)(?:\.|\r|\n|\\n)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly record struct TranscriptCacheEntry(DateTime MtimeUtc, long Size, TranscriptInfo Info);

    private static readonly ConcurrentDictionary<string, TranscriptCacheEntry> TranscriptCache =
        new(StringComparer.OrdinalIgnoreCase);

    private const int TranscriptTailBytes = 256 * 1024;
    private const int TokenScanWindowBytes = 256 * 1024;
    private static readonly byte[] OutputTokensKey = Encoding.UTF8.GetBytes("\"output_tokens\"");
    private static readonly byte[] InputTokensKey = Encoding.UTF8.GetBytes("\"input_tokens\"");

    private static readonly string BrainDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity", "brain");

    /// <summary>
    /// Reads a conversation's transcript.jsonl to discover the live step:
    /// questions asked by the model (ask_question -> NeedsYou), active tool calls,
    /// final answers, model, workspace/project root, start time, and token spend.
    /// Memoized on (mtime, size) so unchanged transcripts aren't re-read every 1.5s.
    /// </summary>
    public static TranscriptInfo InspectTranscript(string? conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return default;
        var transcriptPath = Path.Combine(BrainDir, conversationId, ".system_generated", "logs", "transcript.jsonl");
        return InspectTranscriptFile(transcriptPath);
    }

    internal static TranscriptInfo InspectTranscriptFile(string transcriptPath)
    {
        DateTime mtimeUtc;
        long size;
        try
        {
            var fi = new FileInfo(transcriptPath);
            if (!fi.Exists) return default;
            mtimeUtc = fi.LastWriteTimeUtc;
            size = fi.Length;
        }
        catch
        {
            return default;
        }

        if (TranscriptCache.TryGetValue(transcriptPath, out var cached)
            && cached.MtimeUtc == mtimeUtc && cached.Size == size)
            return cached.Info;

        var info = ParseTranscriptTail(transcriptPath);
        if (TranscriptCache.Count >= 256)
            TranscriptCache.Clear();
        TranscriptCache[transcriptPath] = new TranscriptCacheEntry(mtimeUtc, size, info);
        return info;
    }

    internal static TranscriptInfo ParseTranscriptTail(string transcriptPath)
    {
        try
        {
            var tail = ReadTailText(transcriptPath, TranscriptTailBytes);
            if (string.IsNullOrEmpty(tail)) return default;

            var lines = tail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0) return default;

            SessionStatus? status = null;
            string? activeTool = null;
            string? activeTarget = null;
            string? activeMessage = null;
            bool needWorkingActivity = false;
            DateTime? latestTimestampUtc = null;
            string? detectedCwd = null;
            string? fallbackCwd = null;
            string? detectedModel = null;
            string? detectedRawModel = null;

            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (!line.StartsWith('{') || !line.EndsWith('}')) continue;

                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch { continue; }

                using (doc)
                {
                    var root = doc.RootElement;

                    var type = FirstString(root, "type") ?? "";
                    var source = FirstString(root, "source") ?? "";

                    if (detectedModel is null && (type == "USER_INPUT" || source == "USER_EXPLICIT"))
                    {
                        var userText = FirstString(root, "content");
                        if (!string.IsNullOrEmpty(userText) && userText.Contains("Model Selection", StringComparison.OrdinalIgnoreCase))
                        {
                            var m = ModelSelectionPattern.Match(userText);
                            if (m.Success) detectedModel = CleanModelLabel(m.Groups[1].Value);
                        }
                    }

                    if (detectedRawModel is null
                        && root.TryGetProperty("model", out var mProp)
                        && mProp.ValueKind == JsonValueKind.String)
                    {
                        var ms = mProp.GetString();
                        if (!string.IsNullOrEmpty(ms)) detectedRawModel = CleanModelLabel(ms);
                    }

                    DateTime? timeUtc = TryParseIsoUtc(FirstString(root, "created_at", "timestamp"));
                    latestTimestampUtc ??= timeUtc;

                    if (detectedCwd is null)
                    {
                        ExtractCwdFromLine(root, ref detectedCwd, ref fallbackCwd);
                    }

                    if (status is null)
                    {
                        if (type == "USER_INPUT" || source == "USER_EXPLICIT")
                        {
                            status = SessionStatus.Working;
                            activeMessage = "Thinking…";
                        }
                        else if (type != "PLANNER_RESPONSE")
                        {
                            // Tool result or execution step (GENERIC, RUN_COMMAND, etc.) —
                            // agent is mid-turn. Keep walking backwards to the preceding
                            // PLANNER_RESPONSE to learn what tool/command/focus is running.
                            status = SessionStatus.Working;
                            needWorkingActivity = true;
                        }
                        else
                        {
                            if (TryDescribePlannerToolCalls(root, out var toolStatus, out var tool, out var target, out var msg))
                            {
                                status = toolStatus;
                                activeTool = tool;
                                activeTarget = target;
                                activeMessage = msg;
                            }
                            else
                            {
                                var content = FirstString(root, "content");
                                if (!string.IsNullOrEmpty(content))
                                {
                                    status = SessionStatus.Finished;
                                    activeMessage = CollapseExcerpt(content, 100) ?? "Task complete";
                                }
                            }
                        }
                    }
                    else if (needWorkingActivity && type == "PLANNER_RESPONSE")
                    {
                        if (TryDescribePlannerToolCalls(root, out _, out var tool, out var target, out var msg))
                        {
                            activeTool = tool;
                            activeTarget = target;
                            activeMessage = msg;
                        }
                        needWorkingActivity = false;
                    }
                }

                // Stop scanning early once we have status, concrete activity, model, and explicit cwd.
                if (status is not null && !needWorkingActivity && detectedModel is not null && detectedCwd is not null)
                    break;
            }

            // Always inspect head for start timestamp and human-readable Model Selection label
            // (and fallback workspace clues if the tail was all tool results).
            DateTime? startedUtc = null;
            var head = ReadHeadText(transcriptPath);
            if (!string.IsNullOrEmpty(head))
            {
                int nl = head.IndexOf('\n');
                var firstLine = (nl >= 0 ? head[..nl] : head).Trim();
                if (firstLine.StartsWith('{') && firstLine.EndsWith('}'))
                {
                    try
                    {
                        using var firstDoc = JsonDocument.Parse(firstLine);
                        var firstRoot = firstDoc.RootElement;
                        startedUtc = TryParseIsoUtc(FirstString(firstRoot, "created_at", "timestamp"));
                        if (detectedModel is null)
                        {
                            var firstContent = FirstString(firstRoot, "content");
                            if (!string.IsNullOrEmpty(firstContent)
                                && firstContent.Contains("Model Selection", StringComparison.OrdinalIgnoreCase))
                            {
                                var m = ModelSelectionPattern.Match(firstContent);
                                if (m.Success) detectedModel = CleanModelLabel(m.Groups[1].Value);
                            }
                        }
                    }
                    catch { }
                }
            }

            if (startedUtc is null)
            {
                try { startedUtc = File.GetCreationTimeUtc(transcriptPath); } catch { }
            }

            long tokensSpent = CountTranscriptTokens(transcriptPath);
            string? finalModel = detectedModel ?? detectedRawModel;
            string? finalCwd = detectedCwd ?? fallbackCwd;
            var activeBgTasks = ExtractActiveBackgroundTasks(lines);

            if (status is not null)
            {
                if (status == SessionStatus.Working && string.IsNullOrEmpty(activeMessage))
                {
                    activeTarget ??= "Working…";
                    activeMessage = "Working…";
                }
                return new TranscriptInfo
                {
                    Status = status,
                    Tool = activeTool,
                    Target = activeTarget,
                    Message = activeMessage,
                    Cwd = finalCwd,
                    Model = finalModel,
                    TokensSpent = tokensSpent,
                    StartedUtc = startedUtc,
                    TimestampUtc = latestTimestampUtc,
                    BackgroundTasks = activeBgTasks.Count > 0 ? activeBgTasks : null,
                };
            }

            if (finalModel is not null || tokensSpent > 0 || finalCwd is not null || activeBgTasks.Count > 0)
            {
                return new TranscriptInfo
                {
                    Model = finalModel,
                    Cwd = finalCwd,
                    TokensSpent = tokensSpent,
                    StartedUtc = startedUtc,
                    BackgroundTasks = activeBgTasks.Count > 0 ? activeBgTasks : null,
                };
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: transcript tail parse failed: " + ex.Message);
        }

        return default;
    }

    private static List<SubagentInfo> ExtractActiveBackgroundTasks(string[] lines)
    {
        var active = new Dictionary<string, SubagentInfo>(StringComparer.OrdinalIgnoreCase);
        bool lastWasDaemon = false;
        string? lastRunSummary = null;

        foreach (var line in lines)
        {
            if (line.Length < 20 || !line.StartsWith('{') || !line.EndsWith('}')) continue;
            bool interesting = line.Contains("run_command", StringComparison.Ordinal)
                || line.Contains("manage_task", StringComparison.Ordinal)
                || line.Contains("background task with task id", StringComparison.Ordinal)
                || line.Contains("finished with result:", StringComparison.Ordinal)
                || line.Contains("background tasks have been stopped", StringComparison.Ordinal);
            if (!interesting) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = FirstString(root, "type") ?? "";
                var ts = TryParseIsoUtc(FirstString(root, "created_at", "timestamp")) ?? DateTime.UtcNow;

                if (type == "PLANNER_RESPONSE"
                    && root.TryGetProperty("tool_calls", out var tcs)
                    && tcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in tcs.EnumerateArray())
                    {
                        var name = FirstString(call, "name") ?? "";
                        if (name.Equals("run_command", StringComparison.OrdinalIgnoreCase))
                        {
                            lastWasDaemon = false;
                            lastRunSummary = null;
                            if (call.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                            {
                                if (args.TryGetProperty("IsDaemon", out var dm))
                                {
                                    lastWasDaemon = dm.ValueKind == JsonValueKind.True
                                        || (dm.ValueKind == JsonValueKind.String
                                            && string.Equals(UnwrapJsonString(dm.GetString()), "true", StringComparison.OrdinalIgnoreCase));
                                }
                                var sum = UnwrapJsonString(FirstString(args, "toolSummary"));
                                var cmd = UnwrapJsonString(FirstString(args, "CommandLine", "command"));
                                lastRunSummary = !string.IsNullOrEmpty(sum)
                                    ? CollapseExcerpt(sum, 60)
                                    : (!string.IsNullOrEmpty(cmd) ? ShortCommand(cmd) : null);
                            }
                        }
                        else if (name.Equals("manage_task", StringComparison.OrdinalIgnoreCase)
                                 && call.TryGetProperty("args", out var mArgs)
                                 && mArgs.ValueKind == JsonValueKind.Object)
                        {
                            var action = UnwrapJsonString(FirstString(mArgs, "Action", "action"));
                            var tid = UnwrapJsonString(FirstString(mArgs, "TaskId", "taskId"));
                            if (string.Equals(action, "kill", StringComparison.OrdinalIgnoreCase)
                                && !string.IsNullOrEmpty(tid))
                            {
                                active.Remove(tid);
                            }
                        }
                    }
                    continue;
                }

                var content = FirstString(root, "content");
                if (string.IsNullOrEmpty(content)) continue;

                if (type == "SYSTEM_MESSAGE")
                {
                    if (content.Contains("All your subagents and background tasks have been stopped", StringComparison.OrdinalIgnoreCase))
                    {
                        active.Clear();
                        continue;
                    }

                    var finMatch = AgBgFinishRegex.Match(content);
                    if (finMatch.Success)
                        active.Remove(finMatch.Groups[1].Value.Trim());
                    continue;
                }

                if (type == "GENERIC"
                    && !content.Contains("\nCompleted At:", StringComparison.Ordinal))
                {
                    var header = content.Length <= 512 ? content : content[..512];
                    var startMatch = AgBgStartRegex.Match(header);
                    if (startMatch.Success)
                    {
                        var taskId = startMatch.Groups[1].Value.Trim();
                        if (!lastWasDaemon && taskId.Length > 0)
                        {
                            var descMatch = AgBgDescRegex.Match(header);
                            var title = descMatch.Success
                                ? CollapseExcerpt(descMatch.Groups[1].Value, 60)
                                : lastRunSummary;
                            active[taskId] = new SubagentInfo(
                                Id: taskId,
                                Title: title ?? "Background command",
                                Agent: "bg-cmd",
                                Model: null,
                                Status: SessionStatus.Working,
                                StartedUtc: ts);
                        }
                        lastWasDaemon = false;
                    }
                }
            }
            catch { }
        }

        return active.Values.OrderByDescending(x => x.StartedUtc).ToList();
    }

    private static List<SubagentInfo> FilterLiveBackgroundTasks(IReadOnlyList<SubagentInfo>? tasks, DateTime nowUtc)
    {
        if (tasks is null || tasks.Count == 0) return new List<SubagentInfo>();
        var live = new List<SubagentInfo>(tasks.Count);
        foreach (var t in tasks)
        {
            if (t.StartedUtc > nowUtc.AddMinutes(5)) continue;
            if (nowUtc - t.StartedUtc > TimeSpan.FromHours(4)) continue;
            live.Add(t);
        }
        return live;
    }

    private static DateTime? TryParseIsoUtc(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto)
            ? dto.UtcDateTime
            : null;
    }

    private static bool TryDescribePlannerToolCalls(
        JsonElement root,
        out SessionStatus status,
        out string? tool,
        out string? target,
        out string? message)
    {
        status = SessionStatus.Working;
        tool = null;
        target = null;
        message = null;

        if (!root.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
            return false;

        string? fallbackFocus = null;
        string? fallbackTool = null;
        string? fallbackTarget = null;

        foreach (var call in toolCalls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object) continue;
            var toolName = FirstString(call, "name");
            if (string.IsNullOrEmpty(toolName)) continue;

            if (toolName.Equals("ask_question", StringComparison.OrdinalIgnoreCase))
            {
                string? qText = null;
                if (call.TryGetProperty("args", out var args) &&
                    args.TryGetProperty("questions", out var qs) &&
                    qs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var q in qs.EnumerateArray())
                    {
                        qText = UnwrapJsonString(FirstString(q, "question", "title", "text"));
                        if (!string.IsNullOrEmpty(qText)) break;
                    }
                }
                var msg = CollapseExcerpt(qText, 100) ?? "Asking you a question";
                status = SessionStatus.NeedsYou;
                tool = "ask_question";
                target = msg;
                message = msg;
                return true;
            }

            if (toolName.Equals("update_focus", StringComparison.OrdinalIgnoreCase))
            {
                if (call.TryGetProperty("args", out var fArgs))
                {
                    var focus = UnwrapJsonString(FirstString(fArgs, "focus"));
                    if (!string.IsNullOrEmpty(focus))
                        fallbackFocus = CollapseExcerpt(focus, 100);
                }
                continue;
            }

            if (toolName.Equals("update_steps", StringComparison.OrdinalIgnoreCase))
            {
                fallbackTool ??= toolName;
                continue;
            }

            string? described = null;
            if (call.TryGetProperty("args", out var toolArgs) && toolArgs.ValueKind == JsonValueKind.Object)
            {
                if (toolName.Equals("run_command", StringComparison.OrdinalIgnoreCase))
                {
                    var summary = UnwrapJsonString(FirstString(toolArgs, "toolSummary"));
                    var cmd = UnwrapJsonString(FirstString(toolArgs, "CommandLine", "command", "cmd"));
                    var firstLine = cmd?.Split('\n')[0].Trim() ?? "";
                    bool noisyScript = firstLine.StartsWith("@'", StringComparison.Ordinal)
                        || firstLine.StartsWith("@\"", StringComparison.Ordinal)
                        || firstLine.StartsWith("<<", StringComparison.Ordinal)
                        || firstLine.Length <= 2;
                    if (!string.IsNullOrEmpty(summary) && (string.IsNullOrEmpty(cmd) || noisyScript))
                        described = CollapseExcerpt(summary, 80);
                    else if (!string.IsNullOrEmpty(cmd))
                        described = "Running " + ShortCommand(cmd);
                }
                else if (toolName.Equals("read_file", StringComparison.OrdinalIgnoreCase)
                         || toolName.Equals("view_file", StringComparison.OrdinalIgnoreCase)
                         || toolName.Equals("view_file_outline", StringComparison.OrdinalIgnoreCase)
                         || toolName.Equals("view_code_item", StringComparison.OrdinalIgnoreCase))
                {
                    var path = UnwrapJsonString(FirstString(toolArgs, "Path", "AbsolutePath", "TargetFile", "file_path", "path"));
                    if (!string.IsNullOrEmpty(path))
                        described = "Reading " + SafeFileName(path);
                }
                else if (toolName.Contains("edit", StringComparison.OrdinalIgnoreCase)
                         || toolName.Contains("replace", StringComparison.OrdinalIgnoreCase)
                         || toolName.Contains("write", StringComparison.OrdinalIgnoreCase)
                         || toolName.Contains("file", StringComparison.OrdinalIgnoreCase))
                {
                    var path = UnwrapJsonString(FirstString(toolArgs, "Path", "TargetFile", "AbsolutePath", "file_path", "path"));
                    if (!string.IsNullOrEmpty(path))
                        described = "Editing " + SafeFileName(path);
                }
                else if (toolName.Equals("invoke_subagent", StringComparison.OrdinalIgnoreCase))
                {
                    var role = UnwrapJsonString(FirstString(toolArgs, "Role", "role", "TypeName", "typeName"));
                    described = !string.IsNullOrEmpty(role)
                        ? "Subagent: " + CollapseExcerpt(role, 45)
                        : "Running a subagent";
                }
                else if (toolName.Equals("swarm", StringComparison.OrdinalIgnoreCase))
                {
                    var name = UnwrapJsonString(FirstString(toolArgs, "name", "title"));
                    described = !string.IsNullOrEmpty(name)
                        ? "Swarm: " + CollapseExcerpt(name, 45)
                        : "Coordinating swarm";
                }
                else if (toolName.Contains("search", StringComparison.OrdinalIgnoreCase)
                         || toolName.Contains("find", StringComparison.OrdinalIgnoreCase))
                {
                    var query = UnwrapJsonString(FirstString(toolArgs, "Query", "query", "Pattern", "pattern"));
                    if (!string.IsNullOrEmpty(query))
                        described = "Searching " + CollapseExcerpt(query, 40);
                }
            }

            described ??= "Running " + toolName;
            status = SessionStatus.Working;
            tool = toolName;
            target = described;
            message = described;
            return true;
        }

        if (!string.IsNullOrEmpty(fallbackFocus))
        {
            status = SessionStatus.Working;
            tool = "update_focus";
            target = fallbackFocus;
            message = fallbackFocus;
            return true;
        }

        if (fallbackTool is not null)
        {
            status = SessionStatus.Working;
            tool = fallbackTool;
            target = fallbackTarget ?? "Working…";
            message = target;
            return true;
        }

        return false;
    }

    private static void ExtractCwdFromLine(JsonElement root, ref string? explicitCwd, ref string? inferredCwd)
    {
        if (!root.TryGetProperty("tool_calls", out var tc) || tc.ValueKind != JsonValueKind.Array)
            return;

        foreach (var call in tc.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object) continue;
            if (!call.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object) continue;

            var direct = UnwrapJsonString(FirstString(args, "Cwd", "cwd", "workdir", "WorkingDirectory"));
            if (!string.IsNullOrEmpty(direct) && !IsInternalPath(direct))
            {
                explicitCwd = NormalizePathUri(direct);
                return;
            }

            if (inferredCwd is null)
            {
                var path = UnwrapJsonString(FirstString(
                    args, "Path", "TargetFile", "AbsolutePath", "file_path", "path", "SearchPath", "DirectoryPath", "ScriptPath"));
                if (!string.IsNullOrEmpty(path) && !IsInternalPath(path))
                {
                    inferredCwd = InferProjectRootFromPath(path);
                }
            }
        }
    }

    /// <summary>
    /// Unwraps JSON-encoded string values emitted inside Antigravity transcript tool_calls args
    /// (e.g. "\"C:\\\\work\\\\app\\\\file.cs\"" → "C:\work\app\file.cs").
    /// </summary>
    internal static string? UnwrapJsonString(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            try
            {
                var unwrapped = JsonSerializer.Deserialize<string>(raw);
                if (unwrapped is not null) return unwrapped;
            }
            catch { }
        }
        return raw;
    }

    private static string SafeFileName(string path)
    {
        try
        {
            var name = Path.GetFileName(path.TrimEnd('\\', '/'));
            return !string.IsNullOrEmpty(name) ? name : path;
        }
        catch { return path; }
    }

    private static bool IsInternalPath(string path)
        => path.Contains(@"\.gemini\", StringComparison.OrdinalIgnoreCase)
           || path.Contains("/.gemini/", StringComparison.OrdinalIgnoreCase)
           || path.Contains(@"\AgentNotch\logs\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Walks upward from a touched source file to the enclosing repo/project root
    /// (.git, *.sln, package.json, Cargo.toml, pyproject.toml, go.mod).
    /// </summary>
    internal static string? InferProjectRootFromPath(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var cleaned = NormalizePathUri(path).Trim();
            if (!Path.IsPathRooted(cleaned)) return null;

            string? dir = Directory.Exists(cleaned) ? cleaned : Path.GetDirectoryName(cleaned);
            string? fallback = dir;
            for (int depth = 0; depth < 12 && !string.IsNullOrEmpty(dir); depth++)
            {
                if (Directory.Exists(dir))
                {
                    if (Directory.Exists(Path.Combine(dir, ".git"))
                        || File.Exists(Path.Combine(dir, ".git"))
                        || File.Exists(Path.Combine(dir, "package.json"))
                        || File.Exists(Path.Combine(dir, "Cargo.toml"))
                        || File.Exists(Path.Combine(dir, "pyproject.toml"))
                        || File.Exists(Path.Combine(dir, "go.mod"))
                        || Directory.EnumerateFiles(dir, "*.sln", SearchOption.TopDirectoryOnly).Any())
                    {
                        return dir;
                    }
                }
                dir = Path.GetDirectoryName(dir);
            }
            return fallback;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Streams a transcript.jsonl file and sums cumulative token spend
    /// (input_tokens + cache_creation_input_tokens + output_tokens) across all turns,
    /// matching Claude's TranscriptTail accounting.
    /// </summary>
    internal static long CountTranscriptTokens(string transcriptPath)
    {
        long total = 0;
        try
        {
            using var fs = new FileStream(
                transcriptPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var buf = ArrayPool<byte>.Shared.Rent(TokenScanWindowBytes);
            try
            {
                var lineBuf = new List<byte>(4096);
                int read;
                while ((read = fs.Read(buf, 0, TokenScanWindowBytes)) > 0)
                {
                    int start = 0;
                    for (int i = 0; i < read; i++)
                    {
                        if (buf[i] == (byte)'\n')
                        {
                            if (lineBuf.Count == 0)
                            {
                                total += ParseLineTokens(buf.AsSpan(start, i - start));
                            }
                            else
                            {
                                for (int j = start; j < i; j++) lineBuf.Add(buf[j]);
                                total += ParseLineTokens(CollectionsMarshal.AsSpan(lineBuf));
                                lineBuf.Clear();
                            }
                            start = i + 1;
                        }
                    }
                    if (start < read)
                    {
                        if (lineBuf.Count + (read - start) <= 4 * 1024 * 1024)
                        {
                            for (int j = start; j < read; j++) lineBuf.Add(buf[j]);
                        }
                        else
                        {
                            lineBuf.Clear();
                        }
                    }
                }
                if (lineBuf.Count > 0)
                    total += ParseLineTokens(CollectionsMarshal.AsSpan(lineBuf));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        catch
        {
            // tolerate locked or disappearing transcript
        }
        return total;
    }

    private static long ParseLineTokens(ReadOnlySpan<byte> line)
    {
        if (line.Length < 20) return 0;
        if (line.IndexOf(OutputTokensKey) < 0 && line.IndexOf(InputTokensKey) < 0) return 0;

        try
        {
            var reader = new Utf8JsonReader(line);
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return 0;

            long input = GetLong(root, "input_tokens");
            long cacheCreation = GetLong(root, "cache_creation_input_tokens");
            long output = GetLong(root, "output_tokens");
            long turn = input + cacheCreation + output;
            if (turn > 0) return turn;

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                return GetLong(usage, "input_tokens")
                     + GetLong(usage, "cache_creation_input_tokens")
                     + GetLong(usage, "output_tokens");
            }
        }
        catch { }
        return 0;
    }

    private static long GetLong(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var prop)
           && prop.ValueKind == JsonValueKind.Number
           && prop.TryGetInt64(out var val)
           && val > 0
            ? val
            : 0;

    public List<AgentSession> CollectFromBrainDir(DateTime nowUtc)
        => CollectFromBrainDir(nowUtc, _modelLabels, GetUsageForModel, LiveMaxTasks);

    /// <summary>Fallback: scans recent conversation directories in ~/.gemini/antigravity/brain.</summary>
    public static List<AgentSession> CollectFromBrainDir(
        DateTime nowUtc,
        IReadOnlyDictionary<string, string>? modelLabels = null,
        Func<string?, IReadOnlyList<UsageWindow>>? usageSelector = null,
        int maxTasks = MaxTasks,
        string? brainDir = null,
        string? summariesDbPath = null)
    {
        var entries = new List<MappedTrajectory>();
        var effectiveBrainDir = string.IsNullOrWhiteSpace(brainDir) ? BrainDir : brainDir!;
        if (!Directory.Exists(effectiveBrainDir)) return new List<AgentSession>();

        var effectiveDbPath = string.IsNullOrWhiteSpace(summariesDbPath)
            ? Path.Combine(effectiveBrainDir, "..", "conversation_summaries.db")
            : summariesDbPath!;

        using var summaries = OpenConversationSummaries(effectiveDbPath);
        var relations = ReadConversationRelations(summaries);

        try
        {
            var dirs = Directory.GetDirectories(effectiveBrainDir);
            foreach (var dir in dirs)
            {
                var dirInfo = new DirectoryInfo(dir);
                var id = dirInfo.Name;
                if (id.StartsWith('.')) continue;

                var transcriptPath = Path.Combine(dir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(transcriptPath)) continue;

                var mtimeUtc = File.GetLastWriteTimeUtc(transcriptPath);
                if (nowUtc - mtimeUtc > WorkingKeep) continue;

                var info = InspectTranscriptFile(transcriptPath);
                if (info.Status is not { } status) continue;

                var liveBg = FilterLiveBackgroundTasks(info.BackgroundTasks, nowUtc);
                if (liveBg.Count > 0 && status == SessionStatus.Finished)
                    status = SessionStatus.Working;

                var updatedAtUtc = info.TimestampUtc ?? mtimeUtc;
                var keep = status is SessionStatus.Working or SessionStatus.NeedsYou ? WorkingKeep : TaskKeep;
                if (liveBg.Count == 0 && nowUtc - updatedAtUtc > keep) continue;

                relations.TryGetValue(id, out var rel);
                var cwd = ReadWorkspace(summaries, id) ?? info.Cwd ?? "";
                var projectName = !string.IsNullOrWhiteSpace(cwd)
                    ? ProjectNameOf(cwd)
                    : ReadProjectLabel(summaries, id) ?? "Antigravity";
                string model = ResolveModelLabel(info.Model, modelLabels) ?? "Gemini";
                var tool = status == SessionStatus.Working || status == SessionStatus.NeedsYou ? info.Tool : null;
                var target = status == SessionStatus.Working || status == SessionStatus.NeedsYou ? info.Target : null;
                var msg = info.Message ?? (status == SessionStatus.Working ? "Working…" : "Task complete");
                if (liveBg.Count > 0 && string.IsNullOrEmpty(target))
                {
                    tool ??= "run_command";
                    target = liveBg.Count > 1
                        ? $"{liveBg.Count} background commands running"
                        : "Background cmd: " + liveBg[0].Title;
                    msg = target;
                }

                var usage = usageSelector?.Invoke(model);
                var rolledUsage = usage is { Count: > 0 }
                    ? ClaudeUsageClient.RollOver(usage, nowUtc)
                    : Array.Empty<UsageWindow>();

                var session = new AgentSession
                {
                    SessionId = "antigravity:" + id,
                    NativeId = id,
                    Agent = "antigravity",
                    Host = "antigravity",
                    Model = model,
                    Usage = rolledUsage,
                    HostLabel = "Antigravity",
                    Cwd = cwd,
                    ProjectName = projectName,
                    Entrypoint = "",
                    StartedUtc = info.StartedUtc ?? updatedAtUtc,
                    Pid = 0,
                    Status = status,
                    IsThinking = status == SessionStatus.Working && string.IsNullOrEmpty(tool) && liveBg.Count == 0,
                    NeedsApproval = status == SessionStatus.NeedsYou
                        && !string.Equals(tool, "ask_question", StringComparison.OrdinalIgnoreCase),
                    CurrentTool = tool,
                    CurrentTarget = target,
                    LastMessage = msg,
                    TokensSpent = info.TokensSpent,
                    LastActivityUtc = updatedAtUtc,
                    Subagents = liveBg,
                };

                string? parentId = !string.IsNullOrWhiteSpace(rel?.ParentConversationId)
                    && !string.Equals(rel!.ParentConversationId, id, StringComparison.OrdinalIgnoreCase)
                    ? rel.ParentConversationId
                    : null;

                entries.Add(new MappedTrajectory(session, id, id, parentId, rel?.AgentName, rel?.Title));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: brain scan failed: " + ex.Message);
        }

        return LinkAntigravitySubagents(entries, relations, summaries, effectiveBrainDir, nowUtc, modelLabels, usageSelector, maxTasks);
    }

    internal static SqliteConnection? OpenConversationSummaries(string path)
    {
        if (!File.Exists(path)) return null;
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch (SqliteException)
        {
            connection.Dispose();
            return null;
        }
    }

    internal static string? ReadWorkspace(SqliteConnection? connection, string? conversationId)
    {
        if (connection is null || string.IsNullOrEmpty(conversationId)) return null;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT workspace_uris FROM conversation_summaries WHERE conversation_id = $id";
            command.Parameters.AddWithValue("$id", conversationId);
            if (command.ExecuteScalar() is not string uris || string.IsNullOrWhiteSpace(uris)) return null;
            using var document = JsonDocument.Parse(uris);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                string? value = item.GetString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !uri.IsFile) continue;
                string path = NormalizePathUri(value);
                if (Path.IsPathFullyQualified(path)) return path;
            }
        }
        catch (Exception ex) when (ex is SqliteException or JsonException)
        {
            // Older builds or an index being migrated can still use the transcript's path.
        }
        return null;
    }

    internal static string? ReadProjectLabel(SqliteConnection? connection, string? conversationId)
    {
        if (connection is null || string.IsNullOrEmpty(conversationId)) return null;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT project, workspace FROM conversations_fts WHERE conversation_id = $id AND (project <> '' OR workspace <> '') LIMIT 1";
            command.Parameters.AddWithValue("$id", conversationId);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                var project = reader.IsDBNull(0) ? null : reader.GetString(0)?.Trim();
                if (!string.IsNullOrEmpty(project)) return project;
                var workspace = reader.IsDBNull(1) ? null : reader.GetString(1)?.Trim();
                if (!string.IsNullOrEmpty(workspace))
                {
                    try { return Uri.UnescapeDataString(workspace); }
                    catch { return workspace; }
                }
            }
        }
        catch (SqliteException)
        {
            // conversations_fts may not exist in older or unit-test DBs.
        }
        return null;
    }

    private static string? ResolveModelLabel(string? rawModel, IReadOnlyDictionary<string, string>? modelLabels)
    {
        if (!string.IsNullOrEmpty(rawModel))
        {
            if (modelLabels is not null && modelLabels.TryGetValue(rawModel, out var resolved))
                return resolved;
            return CleanModelLabel(rawModel);
        }
        if (modelLabels is not null && modelLabels.TryGetValue("default", out var defModel))
            return defModel;
        return null;
    }

    private sealed record SummaryMeta(
        string ConversationId,
        string? ParentConversationId,
        string? AgentName,
        string? Title,
        string? Status,
        DateTime? LastModifiedUtc);

    private sealed record MappedTrajectory(
        AgentSession Session,
        string OwnId,
        string? MapKey,
        string? ParentId,
        string? AgentName,
        string? SummaryTitle);

    private static Dictionary<string, SummaryMeta> ReadConversationRelations(SqliteConnection? connection)
    {
        var map = new Dictionary<string, SummaryMeta>(StringComparer.OrdinalIgnoreCase);
        if (connection is null) return map;
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "SELECT conversation_id, parent_conversation_id, agent_name, title, status, last_modified_time " +
                "FROM conversation_summaries";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.IsDBNull(0) ? null : reader.GetString(0)?.Trim();
                if (string.IsNullOrEmpty(id)) continue;
                var parent = reader.IsDBNull(1) ? null : reader.GetString(1)?.Trim();
                var agentName = reader.IsDBNull(2) ? null : reader.GetString(2)?.Trim();
                var title = reader.IsDBNull(3) ? null : reader.GetString(3)?.Trim();
                var status = reader.IsDBNull(4) ? null : reader.GetString(4)?.Trim();
                DateTime? lastMod = null;
                if (!reader.IsDBNull(5))
                {
                    var raw = reader.GetValue(5);
                    if (raw is string s) lastMod = TryParseIsoUtc(s);
                    else if (raw is long l && l > 0) lastMod = FromEpochNumber(l, DateTime.MinValue);
                    else if (raw is double d && d > 0) lastMod = FromEpochNumber(d, DateTime.MinValue);
                    if (lastMod == DateTime.MinValue) lastMod = null;
                }
                map[id] = new SummaryMeta(
                    id,
                    string.IsNullOrEmpty(parent) ? null : parent,
                    string.IsNullOrEmpty(agentName) ? null : agentName,
                    string.IsNullOrEmpty(title) ? null : title,
                    string.IsNullOrEmpty(status) ? null : status,
                    lastMod);
            }
        }
        catch (SqliteException)
        {
            // Older or minimal unit-test DB schemas may not have parent_conversation_id / agent_name.
        }
        return map;
    }

    private static string? ExtractConversationId(JsonElement t)
    {
        if (FirstString(t, "conversationId", "trajectoryId", "trajectory_id", "id") is { } s)
            return s;
        if (t.TryGetProperty("trajectoryMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            if (FirstString(meta, "conversationId", "trajectoryId", "trajectory_id", "id") is { } ms)
                return ms;
            if (FirstString(meta, "rootConversationId") is { } mr)
                return mr;
        }
        return FirstString(t, "rootConversationId");
    }

    private static string? ExtractParentConversationId(JsonElement t, string? ownId)
    {
        string? candidate = FirstString(t, "parentConversationId", "parent_conversation_id");
        if (string.IsNullOrEmpty(candidate)
            && t.TryGetProperty("trajectoryMetadata", out var meta)
            && meta.ValueKind == JsonValueKind.Object)
        {
            candidate = FirstString(meta, "parentConversationId", "parent_conversation_id");
            if (string.IsNullOrEmpty(candidate))
                candidate = FirstString(meta, "rootConversationId");
        }
        if (string.IsNullOrEmpty(candidate))
            candidate = FirstString(t, "rootConversationId");

        if (string.IsNullOrWhiteSpace(candidate)) return null;
        if (!string.IsNullOrEmpty(ownId) && string.Equals(candidate, ownId, StringComparison.OrdinalIgnoreCase))
            return null;
        return candidate;
    }

    private static string? ExtractAgentName(JsonElement t)
    {
        if (FirstString(t, "agentName", "agent_name", "subagentName", "role") is { } s)
            return s;
        if (t.TryGetProperty("trajectoryMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            if (FirstString(meta, "agentName", "agent_name", "subagentName", "role") is { } ms)
                return ms;
        }
        return null;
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

    public List<AgentSession> MapTrajectories(JsonElement response, DateTime nowUtc, int maxTasks = MaxTasks)
        => MapTrajectories(response, nowUtc, _modelLabels, GetUsageForModel, maxTasks);

    /// <summary>
    /// Maps a GetAllCascadeTrajectories response to display sessions — the pure,
    /// unit-tested core. Tolerates any response shape: the trajectory list is the
    /// first array found under trajectories/cascadeTrajectories/summaries/items
    /// (recursively, depth ≤3); items with an unrecognized status are skipped;
    /// non-working items idle over 10 minutes are dropped; child trajectories are
    /// linked onto their parent session as <see cref="AgentSession.Subagents"/>.
    /// </summary>
    public static List<AgentSession> MapTrajectories(
        JsonElement response,
        DateTime nowUtc,
        IReadOnlyDictionary<string, string>? modelLabels = null,
        Func<string?, IReadOnlyList<UsageWindow>>? usageSelector = null,
        int maxTasks = MaxTasks,
        string? summariesDbPath = null,
        string? brainDir = null)
    {
        var entries = new List<MappedTrajectory>();
        var effectiveBrainDir = string.IsNullOrWhiteSpace(brainDir) ? BrainDir : brainDir!;
        var effectiveDbPath = string.IsNullOrWhiteSpace(summariesDbPath)
            ? Path.Combine(effectiveBrainDir, "..", "conversation_summaries.db")
            : summariesDbPath!;

        using var summaries = OpenConversationSummaries(effectiveDbPath);
        var relations = ReadConversationRelations(summaries);

        try
        {
            if (FirstContainer(response, 0) is not { } container) return new List<AgentSession>();

            foreach (var (mapKey, t) in EnumerateItems(container))
            {
                var rawStatus = (FirstString(t, StatusKeys) ?? "").ToLowerInvariant();
                var rpcUpdatedAtUtc = CoerceTimestamp(FirstTruthy(t, TimeKeys), nowUtc);
                bool rpcWorking = WorkingStatus.IsMatch(rawStatus);

                // The object-map key in trajectorySummaries is the conversation/brain folder id,
                // while trajectoryId inside the value can be a separate GUID. Try both, only
                // matching a disk transcript whose mtime is consistent with this trajectory's time.
                var convId = ExtractConversationId(t) ?? mapKey;
                string? transcriptConvId = !string.IsNullOrEmpty(mapKey) && TranscriptMatchesTime(effectiveBrainDir, mapKey, rpcUpdatedAtUtc, nowUtc)
                    ? mapKey
                    : (!string.IsNullOrEmpty(convId) && TranscriptMatchesTime(effectiveBrainDir, convId, rpcUpdatedAtUtc, nowUtc) ? convId : null);

                // Skip disk inspection for historical finished trajectories that haven't been
                // touched in > TaskKeep — avoids reading 80+ old transcripts on startup.
                if (!rpcWorking && nowUtc - rpcUpdatedAtUtc > TaskKeep)
                {
                    if (string.IsNullOrEmpty(transcriptConvId)) continue;
                    var tp = Path.Combine(effectiveBrainDir, transcriptConvId, ".system_generated", "logs", "transcript.jsonl");
                    try
                    {
                        var fi = new FileInfo(tp);
                        if (!fi.Exists || nowUtc - fi.LastWriteTimeUtc > TaskKeep) continue;
                    }
                    catch { continue; }
                }

                var summary = CollapseExcerpt(FirstString(t, SummaryKeys), 100);
                var transcript = transcriptConvId is not null
                    ? InspectTranscriptFile(Path.Combine(effectiveBrainDir, transcriptConvId, ".system_generated", "logs", "transcript.jsonl"))
                    : default;

                SessionStatus? mapped = null;
                bool rpcNeedsYou = NeedsYouStatus.IsMatch(rawStatus);
                if (rpcNeedsYou)
                {
                    mapped = SessionStatus.NeedsYou;
                }
                else if (transcript.Status == SessionStatus.NeedsYou)
                {
                    mapped = SessionStatus.NeedsYou;
                }
                else if (rpcWorking && transcript.Status == SessionStatus.Finished
                         && transcript.TimestampUtc is { } tsUtc && rpcUpdatedAtUtc > tsUtc.AddSeconds(1))
                {
                    mapped = SessionStatus.Working;
                }
                else if (transcript.Status is { } tsStatus)
                {
                    mapped = tsStatus;
                }
                else if (rpcWorking) mapped = SessionStatus.Working;
                else if (FinishedStatus.IsMatch(rawStatus))
                    mapped = SessionStatus.Finished;
                if (mapped is not { } status) continue;

                var liveBg = FilterLiveBackgroundTasks(transcript.BackgroundTasks, nowUtc);
                if (liveBg.Count > 0 && status == SessionStatus.Finished)
                    status = SessionStatus.Working;

                var updatedAtUtc = transcript.TimestampUtc is { } tt && tt > rpcUpdatedAtUtc ? tt : rpcUpdatedAtUtc;
                if (liveBg.Count == 0 && status != SessionStatus.Working && status != SessionStatus.NeedsYou && nowUtc - updatedAtUtc > TaskKeep) continue;

                var cwd = ExtractCwd(t) ?? ReadWorkspace(summaries, mapKey)
                    ?? (convId != mapKey ? ReadWorkspace(summaries, convId) : null) ?? transcript.Cwd;
                var projectName = !string.IsNullOrWhiteSpace(cwd)
                    ? ProjectNameOf(cwd)
                    : ReadProjectLabel(summaries, mapKey)
                      ?? (convId != mapKey ? ReadProjectLabel(summaries, convId) : null)
                      ?? "Antigravity";
                var id = FirstIdString(t) ?? convId ??
                         (cwd ?? "agent") + ":" + ToEpochMs(updatedAtUtc).ToString(CultureInfo.InvariantCulture);

                var message = transcript.Message ?? summary ?? status switch
                {
                    SessionStatus.Working => "Working…",
                    SessionStatus.Finished => "Task complete",
                    _ => "Waiting for you",
                };
                var tool = (status == SessionStatus.Working || status == SessionStatus.NeedsYou) ? transcript.Tool : null;
                var target = (status == SessionStatus.Working || status == SessionStatus.NeedsYou) ? transcript.Target : null;
                if (liveBg.Count > 0 && string.IsNullOrEmpty(target))
                {
                    tool ??= "run_command";
                    target = liveBg.Count > 1
                        ? $"{liveBg.Count} background commands running"
                        : "Background cmd: " + liveBg[0].Title;
                    message = target;
                }

                string? rawModel = !string.IsNullOrEmpty(transcript.Model)
                    ? transcript.Model
                    : FirstString(t, "model", "modelId");
                string model = ResolveModelLabel(rawModel, modelLabels) ?? "Gemini";

                var usage = usageSelector?.Invoke(model);
                var rolledUsage = usage is { Count: > 0 }
                    ? ClaudeUsageClient.RollOver(usage, nowUtc)
                    : Array.Empty<UsageWindow>();

                SummaryMeta? rel = null;
                if (!string.IsNullOrEmpty(mapKey)) relations.TryGetValue(mapKey, out rel);
                if (rel is null && !string.IsNullOrEmpty(convId)) relations.TryGetValue(convId, out rel);
                if (rel is null) relations.TryGetValue(id, out rel);

                string? parentId = ExtractParentConversationId(t, id)
                    ?? (!string.IsNullOrEmpty(mapKey) ? ExtractParentConversationId(t, mapKey) : null)
                    ?? rel?.ParentConversationId;
                if (!string.IsNullOrEmpty(parentId)
                    && (string.Equals(parentId, id, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(parentId, mapKey, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(parentId, convId, StringComparison.OrdinalIgnoreCase)))
                {
                    parentId = null;
                }

                string? agentName = ExtractAgentName(t) ?? rel?.AgentName;

                var session = new AgentSession
                {
                    SessionId = "antigravity:" + id,
                    NativeId = mapKey ?? convId ?? id,
                    Agent = "antigravity",
                    Host = "antigravity",
                    Model = model,
                    Usage = rolledUsage,
                    HostLabel = "Antigravity",
                    Cwd = cwd ?? "",
                    ProjectName = projectName,
                    Entrypoint = "",
                    StartedUtc = CoerceTimestamp(FirstTruthy(t, CreatedKeys), transcript.StartedUtc ?? updatedAtUtc),
                    Pid = 0,
                    Status = status,
                    IsThinking = status == SessionStatus.Working && string.IsNullOrEmpty(tool) && liveBg.Count == 0,
                    NeedsApproval = status == SessionStatus.NeedsYou
                        && (rpcNeedsYou || !string.Equals(tool, "ask_question", StringComparison.OrdinalIgnoreCase)),
                    CurrentTool = tool,
                    CurrentTarget = target,
                    LastMessage = message,
                    TokensSpent = transcript.TokensSpent,
                    LastActivityUtc = updatedAtUtc,
                    Subagents = liveBg,
                };

                entries.Add(new MappedTrajectory(session, id, mapKey ?? convId, parentId, agentName, summary ?? rel?.Title));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("antigravity: map failed: " + ex.Message);
        }

        return LinkAntigravitySubagents(entries, relations, summaries, effectiveBrainDir, nowUtc, modelLabels, usageSelector, maxTasks);
    }

    private static List<AgentSession> LinkAntigravitySubagents(
        List<MappedTrajectory> entries,
        Dictionary<string, SummaryMeta> relations,
        SqliteConnection? summaries,
        string brainDir,
        DateTime nowUtc,
        IReadOnlyDictionary<string, string>? modelLabels,
        Func<string?, IReadOnlyList<UsageWindow>>? usageSelector,
        int maxTasks)
    {
        static int StatusRank(SessionStatus s) => s switch
        {
            SessionStatus.NeedsYou => 0,
            SessionStatus.Working => 1,
            _ => 2,
        };

        var parents = new List<MappedTrajectory>();
        var parentByKey = new Dictionary<string, MappedTrajectory>(StringComparer.OrdinalIgnoreCase);
        var children = new List<MappedTrajectory>();

        foreach (var e in entries)
        {
            if (string.IsNullOrEmpty(e.ParentId))
            {
                parents.Add(e);
                parentByKey[e.OwnId] = e;
                if (!string.IsNullOrEmpty(e.MapKey)) parentByKey[e.MapKey] = e;
            }
            else
            {
                children.Add(e);
            }
        }

        // Build parent lookup across entries + DB relations to resolve multi-hop nesting to root parent.
        var parentLink = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in relations)
        {
            if (!string.IsNullOrEmpty(kv.Value.ParentConversationId))
                parentLink[kv.Key] = kv.Value.ParentConversationId;
        }
        foreach (var c in children)
        {
            if (!string.IsNullOrEmpty(c.ParentId))
            {
                parentLink[c.OwnId] = c.ParentId;
                if (!string.IsNullOrEmpty(c.MapKey)) parentLink[c.MapKey] = c.ParentId;
            }
        }

        string ResolveRoot(string id)
        {
            var cur = id;
            for (int depth = 0; depth < 8; depth++)
            {
                if (!parentLink.TryGetValue(cur, out var p)
                    || string.IsNullOrEmpty(p)
                    || string.Equals(p, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = p;
            }
            return cur;
        }

        var attachedByParent = new Dictionary<AgentSession, List<(SubagentInfo Info, DateTime ActivityUtc)>>();
        var seenChildIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AttachSubagent(AgentSession parent, SubagentInfo info, DateTime activityUtc)
        {
            if (!attachedByParent.TryGetValue(parent, out var list))
            {
                list = new List<(SubagentInfo, DateTime)>();
                attachedByParent[parent] = list;
            }
            list.Add((info, activityUtc));
        }

        static string FormatSubagentTitle(string? agentName, string? title, string? activity, string fallbackId)
        {
            var label = !string.IsNullOrWhiteSpace(agentName)
                ? agentName!.Trim()
                : !string.IsNullOrWhiteSpace(title)
                    ? title!.Trim()
                    : null;
            var detail = !string.IsNullOrWhiteSpace(activity)
                && !string.Equals(activity, "Working…", StringComparison.Ordinal)
                && !string.Equals(activity, "Task complete", StringComparison.Ordinal)
                ? activity!.Trim()
                : null;

            if (label is not null && detail is not null
                && !detail.Equals(label, StringComparison.OrdinalIgnoreCase))
                return CollapseExcerpt($"{label}: {detail}", 70) ?? label;
            if (label is not null) return CollapseExcerpt(label, 70) ?? label;
            if (detail is not null) return CollapseExcerpt(detail, 70) ?? detail;
            return fallbackId.Length > 10 ? "subagent-" + fallbackId[..8] : "subagent-" + fallbackId;
        }

        // 1. Attach children that came directly from RPC / brain scan.
        foreach (var child in children)
        {
            seenChildIds.Add(child.OwnId);
            if (!string.IsNullOrEmpty(child.MapKey)) seenChildIds.Add(child.MapKey);

            var rootId = ResolveRoot(child.ParentId!);
            MappedTrajectory? parent = null;
            if (!parentByKey.TryGetValue(rootId, out parent) && !parentByKey.TryGetValue(child.ParentId!, out parent))
            {
                // If child is active but parent dropped from RPC/brain window, synthesize parent from DB/brain or show child directly.
                if (child.Session.Status is SessionStatus.Working or SessionStatus.NeedsYou)
                {
                    parent = TrySynthesizeParent(rootId, relations, summaries, brainDir, nowUtc, modelLabels, usageSelector, child.Session);
                    if (parent is not null)
                    {
                        parents.Add(parent);
                        parentByKey[rootId] = parent;
                    }
                    else
                    {
                        parents.Add(child);
                        continue;
                    }
                }
                else
                {
                    continue;
                }
            }

            var subTitle = FormatSubagentTitle(
                child.AgentName,
                child.SummaryTitle,
                child.Session.CurrentTarget ?? child.Session.LastMessage,
                child.OwnId);
            var subInfo = new SubagentInfo(
                Id: child.OwnId,
                Title: subTitle,
                Agent: "antigravity",
                Model: child.Session.Model,
                Status: child.Session.Status,
                StartedUtc: child.Session.StartedUtc);
            AttachSubagent(parent.Session, subInfo, child.Session.LastActivityUtc);
        }

        // 2. Also attach any DB-recorded child conversations whose parent is present in our mapped parents
        //    (catches subagents that GetAllCascadeTrajectories omits).
        if (parents.Count > 0 && relations.Count > 0)
        {
            foreach (var rel in relations.Values)
            {
                if (string.IsNullOrEmpty(rel.ParentConversationId)) continue;
                if (seenChildIds.Contains(rel.ConversationId)) continue;

                var rootId = ResolveRoot(rel.ParentConversationId);
                if (!parentByKey.TryGetValue(rootId, out var parent)
                    && !parentByKey.TryGetValue(rel.ParentConversationId, out parent))
                    continue;

                var rawStatus = (rel.Status ?? "").ToLowerInvariant();
                bool dbWorking = WorkingStatus.IsMatch(rawStatus);
                bool dbNeeds = NeedsYouStatus.IsMatch(rawStatus);

                var tp = Path.Combine(brainDir, rel.ConversationId, ".system_generated", "logs", "transcript.jsonl");
                TranscriptInfo tInfo = default;
                DateTime? fileMtime = null;
                try
                {
                    var fi = new FileInfo(tp);
                    if (fi.Exists)
                    {
                        fileMtime = fi.LastWriteTimeUtc;
                        if (fileMtime <= nowUtc.AddMinutes(5) && nowUtc - fileMtime <= WorkingKeep)
                            tInfo = InspectTranscriptFile(tp);
                    }
                }
                catch { }

                var activityUtc = tInfo.TimestampUtc ?? fileMtime ?? rel.LastModifiedUtc ?? DateTime.MinValue;
                if (activityUtc == DateTime.MinValue || activityUtc > nowUtc.AddMinutes(5)) continue;

                SessionStatus childStatus = dbNeeds || tInfo.Status == SessionStatus.NeedsYou
                    ? SessionStatus.NeedsYou
                    : dbWorking || tInfo.Status == SessionStatus.Working
                        ? SessionStatus.Working
                        : SessionStatus.Finished;

                var keep = childStatus is SessionStatus.Working or SessionStatus.NeedsYou ? WorkingKeep : TaskKeep;
                if (nowUtc - activityUtc > keep) continue;

                var subModel = ResolveModelLabel(tInfo.Model, modelLabels) ?? parent.Session.Model;
                var subTitle = FormatSubagentTitle(rel.AgentName, rel.Title, tInfo.Target ?? tInfo.Message, rel.ConversationId);
                var subInfo = new SubagentInfo(
                    Id: rel.ConversationId,
                    Title: subTitle,
                    Agent: "antigravity",
                    Model: subModel,
                    Status: childStatus,
                    StartedUtc: tInfo.StartedUtc ?? activityUtc);
                AttachSubagent(parent.Session, subInfo, activityUtc);
                seenChildIds.Add(rel.ConversationId);
            }
        }

        // 3. Finalize parents: attach sorted subagents and elevate parent status/activity.
        var result = new List<AgentSession>(parents.Count);
        foreach (var p in parents)
        {
            var s = p.Session;
            if (attachedByParent.TryGetValue(s, out var subs) && subs.Count > 0)
            {
                var dedup = new Dictionary<string, (SubagentInfo Info, DateTime ActivityUtc)>(StringComparer.OrdinalIgnoreCase);
                foreach (var existingSub in s.Subagents)
                    dedup[existingSub.Id] = (existingSub, existingSub.StartedUtc);
                foreach (var item in subs)
                {
                    if (!dedup.TryGetValue(item.Info.Id, out var prev) || item.ActivityUtc > prev.ActivityUtc)
                        dedup[item.Info.Id] = item;
                }

                var ordered = dedup.Values
                    .OrderBy(x => StatusRank(x.Info.Status))
                    .ThenByDescending(x => x.ActivityUtc)
                    .ToList();

                s.Subagents = ordered.Select(x => x.Info).ToList();

                var newestSubActivity = ordered.Max(x => x.ActivityUtc);
                if (newestSubActivity > s.LastActivityUtc) s.LastActivityUtc = newestSubActivity;

                var topSub = ordered[0].Info;
                if (StatusRank(topSub.Status) < StatusRank(s.Status))
                {
                    s.Status = topSub.Status;
                    s.IsThinking = false;
                    if (string.IsNullOrEmpty(s.CurrentTarget))
                    {
                        s.CurrentTarget = "Subagent: " + topSub.Title;
                        s.LastMessage = s.CurrentTarget;
                    }
                }
            }

            result.Add(s);
        }

        return result
            .OrderBy(t => StatusRank(t.Status))
            .ThenByDescending(t => t.LastActivityUtc)
            .Take(maxTasks)
            .ToList();
    }

    private static MappedTrajectory? TrySynthesizeParent(
        string parentId,
        Dictionary<string, SummaryMeta> relations,
        SqliteConnection? summaries,
        string brainDir,
        DateTime nowUtc,
        IReadOnlyDictionary<string, string>? modelLabels,
        Func<string?, IReadOnlyList<UsageWindow>>? usageSelector,
        AgentSession activeChild)
    {
        relations.TryGetValue(parentId, out var rel);
        var tp = Path.Combine(brainDir, parentId, ".system_generated", "logs", "transcript.jsonl");
        var tInfo = File.Exists(tp) ? InspectTranscriptFile(tp) : default;
        if (rel is null && tInfo.Status is null && string.IsNullOrEmpty(tInfo.Cwd))
            return null;

        var cwd = ReadWorkspace(summaries, parentId) ?? tInfo.Cwd ?? activeChild.Cwd ?? "";
        var projectName = !string.IsNullOrWhiteSpace(cwd)
            ? ProjectNameOf(cwd)
            : ReadProjectLabel(summaries, parentId) ?? activeChild.ProjectName;
        var model = ResolveModelLabel(tInfo.Model, modelLabels) ?? activeChild.Model ?? "Gemini";
        var usage = usageSelector?.Invoke(model);
        var rolledUsage = usage is { Count: > 0 }
            ? ClaudeUsageClient.RollOver(usage, nowUtc)
            : activeChild.Usage;

        var session = new AgentSession
        {
            SessionId = "antigravity:" + parentId,
            Agent = "antigravity",
            Host = "antigravity",
            Model = model,
            Usage = rolledUsage,
            HostLabel = "Antigravity",
            Cwd = cwd,
            ProjectName = projectName,
            Entrypoint = "",
            StartedUtc = tInfo.StartedUtc ?? activeChild.StartedUtc,
            Pid = 0,
            Status = activeChild.Status,
            IsThinking = false,
            NeedsApproval = activeChild.NeedsApproval,
            CurrentTool = "invoke_subagent",
            CurrentTarget = "Running a subagent",
            LastMessage = rel?.Title ?? activeChild.LastMessage ?? "Running a subagent",
            TokensSpent = tInfo.TokensSpent,
            LastActivityUtc = activeChild.LastActivityUtc,
        };
        return new MappedTrajectory(session, parentId, parentId, null, null, rel?.Title);
    }

    private static bool TranscriptMatchesTime(string brainDir, string conversationId, DateTime rpcUpdatedAtUtc, DateTime nowUtc)
    {
        try
        {
            var fi = new FileInfo(Path.Combine(brainDir, conversationId, ".system_generated", "logs", "transcript.jsonl"));
            if (!fi.Exists) return false;
            // Ignore unrelated transcripts from a different date/clock (e.g. unit tests with fixed timestamps).
            if (fi.LastWriteTimeUtc > nowUtc.AddMinutes(5)) return false;
            return Math.Abs((fi.LastWriteTimeUtc - rpcUpdatedAtUtc).TotalMinutes) <= 30
                   || nowUtc - fi.LastWriteTimeUtc <= TaskKeep;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The trajectory container in the response: an array or an object-map, found
    /// directly, under a known key, or nested at most 3 objects deep. The live
    /// server nests trajectories under the object-map key "trajectorySummaries".
    /// </summary>
    private static JsonElement? FirstContainer(JsonElement value, int depth)
    {
        if (depth > 3) return null;
        if (value.ValueKind == JsonValueKind.Array) return value;
        if (value.ValueKind != JsonValueKind.Object) return null;

        foreach (var key in ContainerKeys)
            if (value.TryGetProperty(key, out var named) &&
                named.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                return named;

        foreach (var property in value.EnumerateObject())
            if (FirstContainer(property.Value, depth + 1) is { } found)
                return found;

        return null;
    }

    /// <summary>Object trajectories in a container — array elements or object-map entries (preserving the map key).</summary>
    private static IEnumerable<(string? MapKey, JsonElement Item)> EnumerateItems(JsonElement container)
    {
        if (container.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in container.EnumerateArray())
                if (element.ValueKind == JsonValueKind.Object)
                    yield return (null, element);
        }
        else if (container.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in container.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Object)
                    yield return (property.Name, property.Value);
        }
    }

    /// <summary>
    /// Working directory of a trajectory: a direct cwd-style key, else the first
    /// workspace's file:// URI (workspaces[].workspaceFolderAbsoluteUri, or
    /// trajectoryMetadata.workspaceUris[0]), decoded to a local path.
    /// </summary>
    private static string? ExtractCwd(JsonElement t)
    {
        if (FirstString(t, CwdKeys) is { } direct) return NormalizePathUri(direct);

        if (t.TryGetProperty("workspaces", out var workspaces) &&
            workspaces.ValueKind == JsonValueKind.Array)
        {
            foreach (var ws in workspaces.EnumerateArray())
                if (ws.ValueKind == JsonValueKind.Object && FirstString(ws, WorkspaceUriKeys) is { } uri)
                    return NormalizePathUri(uri);
        }

        if (t.TryGetProperty("trajectoryMetadata", out var meta) &&
            meta.ValueKind == JsonValueKind.Object)
        {
            if (meta.TryGetProperty("workspaces", out var metaWorkspaces) &&
                metaWorkspaces.ValueKind == JsonValueKind.Array)
            {
                foreach (var ws in metaWorkspaces.EnumerateArray())
                    if (ws.ValueKind == JsonValueKind.Object && FirstString(ws, WorkspaceUriKeys) is { } uri)
                        return NormalizePathUri(uri);
            }

            if (meta.TryGetProperty("workspaceUris", out var uris) &&
                uris.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in uris.EnumerateArray())
                    if (u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } s)
                        return NormalizePathUri(s);
            }
        }

        return null;
    }

    /// <summary>"file:///c:/Users/..." or "file:///c%3A/Users/..." → "c:\Users\..."; non-URI values pass through.</summary>
    internal static string NormalizePathUri(string value)
    {
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    // Antigravity's Electron build percent-encodes the Windows drive colon (file:///c%3A/...),
                    // which Uri.LocalPath decodes with a leading slash ("\c:\...").
                    string path = uri.LocalPath;
                    if (path.Length >= 4 && (path[0] is '/' or '\\') && char.IsAsciiLetter(path[1]) && path[2] == ':')
                        path = path[1..];
                    return path.Replace('/', '\\');
                }
            }
            catch { /* malformed — fall through */ }
        }
        return value;
    }


    /// <summary>Whitespace-collapsed, trimmed, ≤<paramref name="max"/> chars; null when empty.</summary>
    private static string? CollapseExcerpt(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var collapsed = Whitespace.Replace(text, " ").Trim();
        if (collapsed.Length > max) collapsed = collapsed[..max];
        return collapsed.Length == 0 ? null : collapsed;
    }

    /// <summary>Last path segment of a cwd; "Antigravity" when unknown.</summary>
    private static string ProjectNameOf(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "Antigravity";
        try
        {
            var trimmed = cwd.TrimEnd('\\', '/');
            var name = Path.GetFileName(trimmed);
            if (!string.IsNullOrEmpty(name)) return name;
            return trimmed.Length > 0 ? trimmed : "Antigravity";
        }
        catch
        {
            return "Antigravity";
        }
    }

    /// <summary>
    /// Coerces a trajectory timestamp: epoch number (seconds when &lt; 1e12, else ms —
    /// also as a numeric string), ISO-8601 string, or a protobuf-style
    /// {seconds: ...} object. Anything else yields <paramref name="fallbackUtc"/>.
    /// </summary>
    private static DateTime CoerceTimestamp(JsonElement? value, DateTime fallbackUtc)
    {
        if (value is not { } v) return fallbackUtc;
        try
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Number:
                    return v.TryGetDouble(out var n) ? FromEpochNumber(n, fallbackUtc) : fallbackUtc;

                case JsonValueKind.String:
                {
                    var s = v.GetString() ?? "";
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                        return FromEpochNumber(num, fallbackUtc);
                    if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                        return dto.UtcDateTime;
                    return fallbackUtc;
                }

                case JsonValueKind.Object:
                {
                    foreach (var key in SecondsKeys)
                    {
                        if (!v.TryGetProperty(key, out var sec)) continue;
                        if (sec.ValueKind == JsonValueKind.Number &&
                            sec.TryGetDouble(out var sn) && sn != 0)
                            return EpochMsToUtc(sn * 1000, fallbackUtc);
                        if (sec.ValueKind == JsonValueKind.String && sec.GetString() is { Length: > 0 } ss)
                            return double.TryParse(ss, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv)
                                ? EpochMsToUtc(sv * 1000, fallbackUtc)
                                : fallbackUtc;
                    }
                    return fallbackUtc;
                }

                default:
                    return fallbackUtc;
            }
        }
        catch
        {
            return fallbackUtc;
        }
    }

    /// <summary>The JS heuristic: values under 1e12 are epoch seconds, otherwise epoch ms.</summary>
    private static DateTime FromEpochNumber(double value, DateTime fallbackUtc)
        => EpochMsToUtc(value < 1e12 ? value * 1000 : value, fallbackUtc);

    private static DateTime EpochMsToUtc(double ms, DateTime fallbackUtc)
    {
        if (!double.IsFinite(ms)) return fallbackUtc;
        try { return DateTimeOffset.FromUnixTimeMilliseconds((long)ms).UtcDateTime; }
        catch { return fallbackUtc; }
    }

    private static long ToEpochMs(DateTime utc)
    {
        try
        {
            return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>First key holding a non-empty string (mirrors the JS truthy-chain for strings).</summary>
    private static string? FirstString(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
            if (obj.TryGetProperty(key, out var v) &&
                v.ValueKind == JsonValueKind.String &&
                v.GetString() is { Length: > 0 } s)
                return s;
        return null;
    }

    /// <summary>First key holding a JS-truthy value of any type (for timestamp fields).</summary>
    private static JsonElement? FirstTruthy(JsonElement obj, string[] keys)
    {
        foreach (var key in keys)
        {
            if (!obj.TryGetProperty(key, out var v)) continue;
            switch (v.ValueKind)
            {
                case JsonValueKind.String when (v.GetString()?.Length ?? 0) > 0:
                    return v;
                case JsonValueKind.Number:
                    if (v.TryGetDouble(out var n) && n != 0) return v;
                    break;
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                case JsonValueKind.True:
                    return v;
            }
        }
        return null;
    }

    /// <summary>Trajectory id as a string; numeric ids are stringified like the JS template literal.</summary>
    private static string? FirstIdString(JsonElement obj)
    {
        foreach (var key in IdKeys)
        {
            if (!obj.TryGetProperty(key, out var v)) continue;
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s;
            if (v.ValueKind == JsonValueKind.Number)
            {
                if (v.TryGetDouble(out var n) && n == 0) continue; // falsy in JS
                return v.GetRawText();
            }
        }
        return null;
    }
}
