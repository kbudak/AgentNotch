using System.Text.Json;
using AgentNotch.App.Sessions;
using AgentNotch.App.Usage;
using AgentNotch.App.ViewModels;
using Xunit;

namespace AgentNotch.Tests;

/// <summary>
/// Regression tests for the 25-second status/limit refresh cadence:
/// - Provider limit caches (Claude, Cursor, Antigravity) refresh every 25s.
/// - Clock-driven UI text (session age, background subagent duration, usage reset
///   countdowns) refreshes on a 25s cadence rather than freezing indefinitely or
///   churning on every 2s poll.
/// - Cached Cursor/Codex sessions pick up fresh limits without mutating cache entries.
/// </summary>
public sealed class StatusRefreshCadenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "agentnotch-cadence-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public StatusRefreshCadenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---------- MainViewModel 25s clock-driven refresh ----------

    [Fact]
    public void SessionAgeAndBgSubagentDuration_RefreshAt25Seconds_NotBefore()
    {
        var vm = new MainViewModel();
        var t0 = new DateTime(2026, 12, 23, 15, 0, 50, DateTimeKind.Utc);
        var started = t0.AddSeconds(-50); // age = 50s ("now" / "bg cmd"); crosses 1m at t0 + 10s

        var session = new AgentSession
        {
            SessionId = "s1",
            Agent = "claude",
            ProjectName = "demo",
            Status = SessionStatus.Working,
            StartedUtc = started,
            LastActivityUtc = t0,
            Subagents = new[]
            {
                new SubagentInfo("bg1", "Run tests", "bg-cmd", null, SessionStatus.Working, started),
            },
        };

        vm.UpdateSessions(new[] { session }, t0);
        var rendered = vm.Sessions[0];

        int notifications = 0;
        vm.PropertyChanged += (_, _) => notifications++;

        // At t0 + 15s: elapsed is 65s ("1m" / "bg cmd · 1m"), but only 15s since last render (< 25s).
        vm.UpdateSessions(new[] { session }, t0.AddSeconds(15));
        Assert.Same(rendered, vm.Sessions[0]);
        Assert.Equal(0, notifications);

        // At t0 + 25s: 25s cadence elapsed and rendered age/duration changed -> row must refresh
        // with a distinct instance even when the caller passes the same AgentSession reference.
        vm.UpdateSessions(new[] { session }, t0.AddSeconds(25));
        Assert.NotSame(rendered, vm.Sessions[0]);
        Assert.True(notifications > 0);
    }

    [Fact]
    public void SessionUsageResetCountdown_RefreshesAt25Seconds_NotBefore()
    {
        var vm = new MainViewModel();
        var t0 = new DateTime(2026, 12, 23, 15, 0, 0, DateTimeKind.Utc);
        var started = t0.AddHours(-2); // hour-resolution age stays "2h" throughout the test
        var resetsAt = t0.AddMinutes(5).AddSeconds(10); // "5m" at t0, flips to "4m" at t0 + 11s

        AgentSession MakeSession() => new()
        {
            SessionId = "s1",
            Agent = "claude",
            ProjectName = "demo",
            Status = SessionStatus.Working,
            StartedUtc = started,
            LastActivityUtc = t0,
            Usage = new[] { new UsageWindow("5h", 20, resetsAt) },
        };

        vm.UpdateSessions(new[] { MakeSession() }, t0);
        var rendered = vm.Sessions[0];

        int leadUsageNotifs = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.LeadUsageText)) leadUsageNotifs++;
        };

        // 15s later: reset countdown moved from 5m -> 4m, but < 25s since render.
        vm.UpdateSessions(new[] { MakeSession() }, t0.AddSeconds(15));
        Assert.Same(rendered, vm.Sessions[0]);
        Assert.Equal(0, leadUsageNotifs);

        // 25s later: cadence reached and ResetText changed -> row rebuilds and LeadUsageText notifies.
        vm.UpdateSessions(new[] { MakeSession() }, t0.AddSeconds(25));
        Assert.NotSame(rendered, vm.Sessions[0]);
        Assert.True(leadUsageNotifs > 0);
    }

    [Fact]
    public void UnchangedClockDisplay_After25Seconds_KeepsSameRowInstance()
    {
        var vm = new MainViewModel();
        var t0 = new DateTime(2026, 12, 23, 15, 0, 10, DateTimeKind.Utc);
        var started = t0.AddSeconds(-10); // age is "now" at t0 (10s) and still "now" at t0 + 25s (35s)

        AgentSession MakeSession() => new()
        {
            SessionId = "s1",
            Agent = "claude",
            ProjectName = "demo",
            Status = SessionStatus.Working,
            StartedUtc = started,
            LastActivityUtc = t0,
        };

        vm.UpdateSessions(new[] { MakeSession() }, t0);
        var rendered = vm.Sessions[0];

        int notifications = 0;
        vm.PropertyChanged += (_, _) => notifications++;

        vm.UpdateSessions(new[] { MakeSession() }, t0.AddSeconds(25));
        Assert.Same(rendered, vm.Sessions[0]);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void HeaderUsageResetCountdown_RefreshesAt25Seconds_WhilePercentChangeIsImmediate()
    {
        var vm = new MainViewModel();
        var t0 = new DateTime(2026, 12, 23, 15, 0, 0, DateTimeKind.Utc);
        var resetsAt = t0.AddMinutes(5).AddSeconds(10); // "5m" at t0, "4m" at t0 + 11s

        vm.UpdateUsage(new[] { new UsageWindow("5h", 20, resetsAt) }, t0);
        var original = vm.Usage[0];

        int notifications = 0;
        vm.PropertyChanged += (_, _) => notifications++;

        // 15s later: ResetText changed, but < 25s since render -> hold off.
        vm.UpdateUsage(new[] { new UsageWindow("5h", 20, resetsAt) }, t0.AddSeconds(15));
        Assert.Same(original, vm.Usage[0]);
        Assert.Equal(0, notifications);

        // 25s later: cadence reached and ResetText changed -> refreshes.
        vm.UpdateUsage(new[] { new UsageWindow("5h", 20, resetsAt) }, t0.AddSeconds(25));
        var afterClock = vm.Usage[0];
        Assert.NotSame(original, afterClock);
        Assert.True(notifications > 0);

        // 2s later: actual percentage changed (20 -> 24) -> refreshes immediately without waiting 25s.
        notifications = 0;
        vm.UpdateUsage(new[] { new UsageWindow("5h", 24, resetsAt) }, t0.AddSeconds(27));
        Assert.Equal(24, vm.Usage[0].UsedPct);
        Assert.True(notifications > 0);
    }

    // ---------- Provider 25s limit refresh cadences ----------

    [Fact]
    public void ClaudeUsageClient_FreshnessWindow_Is25Seconds()
    {
        var fetched = new DateTime(2026, 12, 23, 15, 0, 0, DateTimeKind.Utc);

        Assert.True(ClaudeUsageClient.IsFresh(fetched, fetched.AddSeconds(24), windowCount: 2));
        Assert.False(ClaudeUsageClient.IsFresh(fetched, fetched.AddSeconds(25), windowCount: 2));
        Assert.False(ClaudeUsageClient.IsFresh(fetched, fetched.AddSeconds(5), windowCount: 0));
    }

    [Fact]
    public void CursorUsageClient_FreshnessWindow_Is25Seconds()
    {
        var fetched = new DateTime(2026, 12, 23, 15, 0, 0, DateTimeKind.Utc);

        Assert.True(CursorUsageClient.IsFresh(fetched, fetched.AddSeconds(24), windowCount: 2));
        Assert.False(CursorUsageClient.IsFresh(fetched, fetched.AddSeconds(25), windowCount: 2));
        Assert.False(CursorUsageClient.IsFresh(fetched, fetched.AddSeconds(5), windowCount: 0));
    }

    [Fact]
    public void AntigravityClient_QuotaRefreshCadence_Is25Seconds_WithFastEmptyRetry()
    {
        var fetched = new DateTime(2026, 12, 23, 15, 0, 0, DateTimeKind.Utc);

        Assert.False(AntigravityClient.IsQuotaRefreshDue(fetched, fetched.AddSeconds(24), hasQuotas: true));
        Assert.True(AntigravityClient.IsQuotaRefreshDue(fetched, fetched.AddSeconds(25), hasQuotas: true));
        Assert.False(AntigravityClient.IsQuotaRefreshDue(fetched, fetched.AddSeconds(2), hasQuotas: false));
        Assert.True(AntigravityClient.IsQuotaRefreshDue(fetched, fetched.AddSeconds(3), hasQuotas: false));
    }

    // ---------- Stale cached usage propagation ----------

    [Fact]
    public void CursorTail_WithFreshUsage_UpdatesWithoutMutatingCachedSession()
    {
        var reset = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        var cached = new AgentSession
        {
            SessionId = "cursor:abc",
            Agent = "cursor",
            Model = "Composer",
            Usage = Array.Empty<UsageWindow>(),
        };

        var freshUsage = new[] { new UsageWindow("Plan", 37, reset) };
        var updated = CursorTail.WithFreshUsage(cached, freshUsage, "Sonnet 3.7");

        Assert.NotSame(cached, updated);
        Assert.Empty(cached.Usage);
        Assert.Equal("Composer", cached.Model);
        Assert.Equal("Sonnet 3.7", updated.Model);
        var w = Assert.Single(updated.Usage);
        Assert.Equal("Plan", w.Label);
        Assert.Equal(37, w.UsedPct);
    }

    [Fact]
    public void CodexTail_Collect_AppliesNewerGlobalUsageToOlderSession_WithoutMutatingCache()
    {
        CodexTail.Cache.Clear();
        try
        {
            var sessionsDir = Path.Combine(_dir, "codex-usage", "2026", "12", "23");
            Directory.CreateDirectory(sessionsDir);
            var now = new DateTime(2026, 12, 23, 15, 10, 0, DateTimeKind.Utc);
            long resetEpoch = new DateTimeOffset(now.AddHours(3)).ToUnixTimeSeconds();

            var olderPath = Path.Combine(sessionsDir, "rollout-2026-12-23T15-00-00-old1.jsonl");
            File.WriteAllLines(olderPath, new[]
            {
                JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-5).ToString("O"), type = "session_meta", payload = new { id = "old1", cwd = @"C:\work\app-a", source = "cli" } }),
                JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-5).ToString("O"), type = "event_msg", payload = new { type = "task_started" } }),
                JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-4).ToString("O"), type = "event_msg", payload = new { type = "token_count", rate_limits = new { primary = new { used_percent = 12.0, window_minutes = 300, resets_at = resetEpoch } } } }),
            });
            File.SetLastWriteTimeUtc(olderPath, now.AddMinutes(-4));

            // Prime cache with older session (12%).
            var firstPass = CodexTail.Collect(Path.Combine(_dir, "codex-usage"), now);
            var oldFirst = Assert.Single(firstPass, s => s.SessionId == "codex:old1");
            Assert.Equal(12, Assert.Single(oldFirst.Usage).UsedPct);

            // A second Codex session reports newer account rate limits (44%).
            var newerPath = Path.Combine(sessionsDir, "rollout-2026-12-23T15-08-00-new2.jsonl");
            File.WriteAllLines(newerPath, new[]
            {
                JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-1).ToString("O"), type = "session_meta", payload = new { id = "new2", cwd = @"C:\work\app-b", source = "cli" } }),
                JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-1).ToString("O"), type = "event_msg", payload = new { type = "task_started" } }),
                JsonSerializer.Serialize(new { timestamp = now.AddSeconds(-10).ToString("O"), type = "event_msg", payload = new { type = "token_count", rate_limits = new { primary = new { used_percent = 44.0, window_minutes = 300, resets_at = resetEpoch } } } }),
            });
            File.SetLastWriteTimeUtc(newerPath, now.AddSeconds(-10));

            var secondPass = CodexTail.Collect(Path.Combine(_dir, "codex-usage"), now);
            var oldSecond = Assert.Single(secondPass, s => s.SessionId == "codex:old1");
            Assert.Equal(44, Assert.Single(oldSecond.Usage).UsedPct);
            Assert.Equal(12, Assert.Single(oldFirst.Usage).UsedPct); // previous snapshot not mutated
        }
        finally
        {
            CodexTail.Cache.Clear();
        }
    }

    [Fact]
    public void SessionWatcher_T3Signature_ChangesWhenUsageChanges()
    {
        var reset = new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc);
        var before = new AgentSession
        {
            SessionId = "cursor:s1",
            Agent = "cursor",
            Status = SessionStatus.Working,
            Usage = new[] { new UsageWindow("Plan", 20, reset) },
        };
        var after = new AgentSession
        {
            SessionId = "cursor:s1",
            Agent = "cursor",
            Status = SessionStatus.Working,
            Usage = new[] { new UsageWindow("Plan", 28, reset) },
        };

        Assert.NotEqual(
            SessionWatcher.T3Signature(new[] { before }),
            SessionWatcher.T3Signature(new[] { after }));
    }
}
