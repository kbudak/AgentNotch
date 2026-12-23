using System.Collections.ObjectModel;
using System.Linq;
using System.ComponentModel;
using System.Windows.Threading;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Ipc;
using AgentNotch.App.Sessions;
using AgentNotch.App.Usage;
using AgentNotch.Protocol;

namespace AgentNotch.App.ViewModels;

/// <summary>A status count shared by the compact pill and expanded header.</summary>
public sealed record StatusPart(string Count, string Kind)
{
    public string Label => Kind switch
    {
        "prompt" => $"{Count} in queue",
        "needsyou" => $"{Count} waiting for input",
        "working" => $"{Count} running",
        "finished" => $"{Count} done",
        _ => "No sessions",
    };

    public string AtelierLabel => Kind switch
    {
        "prompt" => $"{Count} Queue",
        "needsyou" => $"{Count} Needs you",
        "working" => $"{Count} Working",
        "finished" => $"{Count} Finished",
        _ => "Idle",
    };
}

/// <summary>One agent's mark on the console collapsed line. Colour is identity —
/// which agent — never state, so this carries the agent id and nothing else.</summary>
public sealed record AgentMark(string Agent);

/// <summary>
/// The single view model behind the notch. All mutation happens on the UI thread
/// (the composition root marshals pipe/watcher events before calling in); the
/// only cross-thread entry point is a prompt's Abandoned callback, which is
/// re-marshalled here.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged
{
    /// <summary>
    /// Cadence for clock-only UI refreshes (session age, background subagent elapsed
    /// duration, and rate-limit reset countdowns) so timers stay current without
    /// rebuilding WPF row containers on every 2s poll.
    /// </summary>
    internal static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(25);

    private sealed record RenderedSessionRow(string ContentKey, string ClockKey, DateTime RenderedAtUtc);

    private readonly List<PromptViewModel> _queue = new();
    private readonly HashSet<ApprovalTarget> _inFlightAllowTargets = new();
    private readonly List<RenderedSessionRow> _renderedSessions = new();
    private string _renderedUsageContentKey = "";
    private string _renderedUsageClockKey = "";
    private DateTime _usageRenderedAtUtc = DateTime.MinValue;
    private readonly Integration.AppConfig _config = Integration.AppConfig.Load();
    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _toastTimer;
    private bool _hover;      // pointer is currently over the notch
    private bool _hoverHeld;  // expansion held by hover (kept through the collapse delay)

    public MainViewModel()
    {
        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _collapseTimer.Tick += OnCollapseTick;
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        _toastTimer.Tick += OnToastTick;
        UI.ThemeManager.Apply(_config.Theme); // before any window is built, so it opens in the right skin
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<AgentSession> Sessions { get; } = new();

    /// <summary>Plan rate-limit windows ("5h 20% · 2h14m") shown above the sessions.</summary>
    public ObservableCollection<UsageWindow> Usage { get; } = new();

    /// <summary>
    /// Short-lived confirmation after you resolve a prompt ("Allowed", "Denied",
    /// "Answered") — the notch reports what it sent back so you never have to switch
    /// to the terminal to check. Null when nothing to show.
    /// </summary>
    public string? ToastText { get; private set; }


    /// <summary>"ok" | "deny" | "pass" — picks the badge glyph and colour.</summary>
    public string ToastKind { get; private set; } = "ok";

    public bool HasToast => ToastText is { Length: > 0 };

    /// <summary>Head of the FIFO prompt queue; null when nothing is pending.</summary>
    public PromptViewModel? ActivePrompt => _queue.Count > 0 ? _queue[0] : null;

    /// <summary>
    /// What the overlay window is actually rendering right now (visibility,
    /// transition state, and displayed card). Separate from the FIFO queue head.
    /// </summary>
    public PromptPresentationSnapshot PresentedPrompt { get; private set; } = PromptPresentationSnapshot.Hidden;

    /// <summary>Raised whenever <see cref="PresentedPrompt"/> changes.</summary>
    public event Action<PromptPresentationSnapshot>? PresentationChanged;

    /// <summary>Optional async barrier invoked after target pinning and before sending allow to the adapter (tests).</summary>
    internal Func<ApprovalTarget, Task>? BeforeAllowSendAsync { get; set; }

    /// <summary>True while an allow decision for <paramref name="target"/> is currently awaiting the adapter.</summary>
    public bool IsDecisionInFlight(ApprovalTarget target) => _inFlightAllowTargets.Contains(target);

    /// <summary>Updates what the overlay is currently displaying on screen.</summary>
    public void UpdatePresentation(bool isPanelVisible, bool isTransitioning, PromptViewModel? displayedPrompt)
    {
        var next = new PromptPresentationSnapshot(isPanelVisible, isTransitioning, displayedPrompt);
        if (next == PresentedPrompt) return;
        PresentedPrompt = next;
        Raise(nameof(PresentedPrompt));
        PresentationChanged?.Invoke(next);
    }

    /// <summary>Pending prompts including the active one.</summary>
    public int QueueCount => _queue.Count;

    /// <summary>Snapshot of the FIFO queue order for diagnostics and tests.</summary>
    internal IReadOnlyList<PromptViewModel> QueuedPrompts => _queue;

    internal PromptViewModel? FindPromptByTarget(ApprovalTarget target) => FindQueuedPrompt(target);

    /// <summary>"1 of 3" badge text (only shown when QueueCount > 1).</summary>
    public string QueueBadgeText => $"1 of {_queue.Count}";

    public bool IsExpanded => _hoverHeld || _queue.Count > 0 || _settingsOpen;

    private bool _settingsOpen;

    /// <summary>Whether the settings flyout is showing (gear toggles it).</summary>
    public bool SettingsOpen => _settingsOpen;

    /// <summary>Launch AgentNotch at Windows login. Reads/writes the HKCU Run entry.</summary>
    public bool LaunchAtLogin
    {
        get => Integration.StartupManager.IsEnabled();
        set { Integration.StartupManager.SetEnabled(value); Raise(nameof(LaunchAtLogin)); }
    }

    /// <summary>Show the plan-limit row (5h/7d) at the top of the panel.</summary>
    public bool ShowUsage
    {
        get => _config.ShowUsage;
        set
        {
            _config.ShowUsage = value;
            _config.Save();
            Raise(nameof(ShowUsage));
            Raise(nameof(LeadUsageText));
        }
    }

    /// <summary>Notch position along the top edge: "left" | "center" | "right".</summary>
    public string Position
    {
        get => _config.Position;
        set
        {
            if (string.Equals(value, _config.Position, StringComparison.Ordinal)) return;
            _config.Position = value;
            _config.Save();
            Raise(nameof(Position));
        }
    }

    private string? _themeOverride; // --theme for a self-test run; never persisted

    /// <summary>
    /// Which skin the notch wears: "island" | "glass" | "atari" | "atari-dark" | "console". It selects
    /// the palette and layout (only Console has its own tree; the rest dress Island's
    /// rounded one), so all changes go through here.
    /// </summary>
    public string Theme
    {
        get => _themeOverride ?? UI.ThemeManager.Normalize(_config.Theme);
        set
        {
            var next = UI.ThemeManager.Normalize(value);
            if (string.Equals(next, Theme, StringComparison.Ordinal)) return;
            _themeOverride = null;
            _config.Theme = next;
            // Landing on an Atari variant by any route records it as the preference.
            if (UI.ThemeManager.IsAtari(next)) _config.AtariDark = next == UI.ThemeManager.AtariDark;
            _config.Save();
            ApplyTheme(next);
        }
    }

    /// <summary>
    /// The picker's single "Atari" choice, covering both variants. Checking it
    /// returns to whichever variant the dark-mode switch last chose; unchecking is
    /// ignored — another radio in the group being checked is what moves the theme.
    /// </summary>
    public bool IsAtari
    {
        get => UI.ThemeManager.IsAtari(Theme);
        set { if (value && !IsAtari) Theme = UI.ThemeManager.AtariVariant(_config.AtariDark); }
    }

    /// <summary>
    /// Atari's dark-mode switch. While Atari is showing it reports the live variant;
    /// otherwise it reports (and sets) the variant Atari will open in next time.
    /// </summary>
    public bool AtariDarkMode
    {
        get => IsAtari ? Theme == UI.ThemeManager.AtariDark : _config.AtariDark;
        set
        {
            if (value == AtariDarkMode) return;
            if (IsAtari)
            {
                Theme = UI.ThemeManager.AtariVariant(value); // also records the preference
            }
            else
            {
                _config.AtariDark = value;
                _config.Save();
                Raise(nameof(AtariDarkMode));
            }
        }
    }

    /// <summary>Self-test only (--demo --theme): switch skin for this run, leaving config.json alone.</summary>
    public void PreviewTheme(string name)
    {
        _themeOverride = UI.ThemeManager.Normalize(name);
        ApplyTheme(_themeOverride);
    }

    private void ApplyTheme(string name)
    {
        UI.ThemeManager.Apply(name);
        RepaintConverterBindings();
        Raise(nameof(Theme));
        Raise(nameof(IsAtari));
        Raise(nameof(AtariDarkMode));
    }

    /// <summary>
    /// Swapping the palette updates every DynamicResource on its own, but the
    /// status/usage colours come from converters, which returned a Brush once and
    /// are not re-run by a resource change. Handing the list back through a
    /// Clear/re-Add rebuilds the row containers, which re-runs them; the computed
    /// properties just need a notify. Rare enough (a settings click) that the
    /// container churn does not matter.
    /// </summary>
    private void RepaintConverterBindings()
    {
        var now = DateTime.UtcNow;
        var sessions = Sessions.ToList();
        Sessions.Clear();
        _renderedSessions.Clear();
        foreach (var s in sessions)
        {
            Sessions.Add(s);
            _renderedSessions.Add(new RenderedSessionRow(
                SessionContentKey(s), SessionClockKey(s, now), now));
        }

        var usage = Usage.ToList();
        Usage.Clear();
        foreach (var u in usage) Usage.Add(u);
        _renderedUsageContentKey = UsageContentKey(usage);
        _renderedUsageClockKey = UsageClockKey(usage, now);
        _usageRenderedAtUtc = now;

        Raise(nameof(StateKind));
        Raise(nameof(ShellState));
        Raise(nameof(AtelierPillText));
        Raise(nameof(CollapsedParts));
        Raise(nameof(ExpandedStatusParts));
        Raise(nameof(ToastKind));
        Raise(nameof(TightestUsage));
        Raise(nameof(AgentMarks));
    }

    /// <summary>Open/close the settings flyout; keeps the notch expanded while open.</summary>
    public void ToggleSettings()
    {
        _settingsOpen = !_settingsOpen;
        Raise(nameof(SettingsOpen));
        Raise(nameof(LaunchAtLogin)); // re-read the live registry state as it opens
        Raise(nameof(ShowUsage));
        Raise(nameof(Position));
        Raise(nameof(Theme));
        Raise(nameof(IsExpanded));
    }

    /// <summary>
    /// The collapsed pill's summary as one chip per state — a count wearing that
    /// state's colour, no wording. Spelling the states out ("1 working · 1 done")
    /// filled the pill with text that the colour already says.
    /// Empty when idle — the pill then shows nothing but the grey mark.
    /// </summary>
    public IReadOnlyList<StatusPart> CollapsedParts => QueueCount > 0
        ? new[] { PromptCount }
        : BuildSessionStatusParts();

    private StatusPart PromptCount => new(QueueCount.ToString(), "prompt");

    /// <summary>The request queue and the session counts are separate in the open notch.</summary>
    public IReadOnlyList<StatusPart> ExpandedStatusParts
    {
        get
        {
            var parts = BuildSessionStatusParts();
            if (QueueCount > 0) parts.Insert(0, PromptCount);
            if (parts.Count == 0) parts.Add(new StatusPart("0", "idle"));
            return parts;
        }
    }

    private List<StatusPart> BuildSessionStatusParts()
    {
        int needs = 0, working = 0, done = 0;
        foreach (var s in Sessions)
        {
            switch (s.Status)
            {
                case SessionStatus.NeedsYou: needs++; break;
                case SessionStatus.Working: working++; break;
                default: done++; break;
            }
        }

        var parts = new List<StatusPart>(4);
        if (needs > 0) parts.Add(new StatusPart(needs.ToString(), "needsyou"));
        if (working > 0) parts.Add(new StatusPart(working.ToString(), "working"));
        if (done > 0) parts.Add(new StatusPart(done.ToString(), "finished"));
        return parts;
    }

    /// <summary>
    /// Agent whose mark the collapsed pill shows ("" when idle). Picked to match
    /// <see cref="StateKind"/>, so the pill's shape and colour always describe the
    /// same session: the agent behind an open prompt or the state being reported.
    /// </summary>
    public string LeadAgent
    {
        get
        {
            if (ActivePrompt is { } prompt) return AgentOf(prompt);
            foreach (var s in Sessions)
                if (s.Status == SessionStatus.NeedsYou) return s.Agent;
            foreach (var s in Sessions)
                if (s.Status == SessionStatus.Working) return s.Agent;
            // Finished-only: still show the agent's mark (Cursor cube, etc.) so the
            // pill does not collapse to a generic grey idle dot while a session row exists.
            foreach (var s in Sessions)
                if (!string.IsNullOrEmpty(s.Agent)) return s.Agent;
            return "";
        }
    }

    /// <summary>The project shown beside Buddy in Minimal's expanded header.</summary>
    public string LeadProjectName => LeadSession?.ProjectName ?? "";

    public string LeadUsageText
    {
        get
        {
            if (!ShowUsage || Sessions.Count != 1 || LeadSession is not { } session) return "";
            if (session.AntigravityQuotaUnavailable) return "Quota unavailable";
            return string.Join("   ·   ", session.Usage.Select(w =>
                string.IsNullOrEmpty(w.ResetText)
                    ? $"{w.Label} {w.PercentText}"
                    : $"{w.Label} {w.PercentText}  {w.ResetText}"));
        }
    }

    public AgentSession? LeadSession
    {
        get
        {
            if (ActivePrompt is { } prompt)
                return Sessions.FirstOrDefault(s => s.SessionId == prompt.Request.SessionId);
            return Sessions.FirstOrDefault(s => s.Status == SessionStatus.NeedsYou)
                ?? Sessions.FirstOrDefault(s => s.Status == SessionStatus.Working)
                ?? Sessions.FirstOrDefault();
        }
    }

    /// <summary>True when the single lead session has delegated subagents that should be shown in Minimal theme.</summary>
    public bool HasLeadSubagents => LeadSession?.Subagents is { Count: > 0 };

    /// <summary>"idle" | "working" | "needsyou" | "prompt" | "finished" — drives the pill dot.</summary>
    public string StateKind
    {
        get
        {
            if (_queue.Count > 0) return "prompt";
            bool needs = false, working = false, any = false;
            foreach (var s in Sessions)
            {
                any = true;
                if (s.Status == SessionStatus.NeedsYou) needs = true;
                else if (s.Status == SessionStatus.Working) working = true;
            }
            if (needs) return "needsyou";
            if (working) return "working";
            return any ? "finished" : "idle";
        }
    }

    /// <summary>Buddy distinguishes reasoning/streaming from executing a tool.
    /// Attention states keep the same priority as the rest of the notch.</summary>
    public string BuddyState
    {
        get
        {
            if (ActivePrompt is { } prompt)
                return prompt.Kind == PromptKind.Question ? "needsyou" : "prompt";
            if (StateKind == "needsyou")
                return LeadSession?.NeedsApproval == true ? "prompt" : "needsyou";
            if (StateKind != "working") return StateKind;
            var session = Sessions.FirstOrDefault(s => s.Status == SessionStatus.Working);
            if (session?.IsThinking == true) return "thinking";
            var tool = session?.CurrentTool;
            return string.IsNullOrWhiteSpace(tool)
                || tool.Contains("think", StringComparison.OrdinalIgnoreCase)
                || tool.Contains("reason", StringComparison.OrdinalIgnoreCase)
                ? "thinking" : "working";
        }
    }

    // ------------------------------------------------- console shell (theme 2)
    // The console theme states things in words where the island theme uses shape
    // and colour, so it needs a headline, a four-way shell state (the island
    // pill's StateKind cannot tell "everything finished" from "nothing running"),
    // and the single constraining quota window.

    /// <summary>"blocked" | "working" | "done" | "empty" — picks the shell glyph and its ink.</summary>
    public string ShellState
    {
        get
        {
            if (_queue.Count > 0) return "blocked";
            bool needs = false, working = false;
            foreach (var s in Sessions)
            {
                if (s.Status == SessionStatus.NeedsYou) needs = true;
                else if (s.Status == SessionStatus.Working) working = true;
            }
            if (needs) return "blocked";
            if (working) return "working";
            return Sessions.Count > 0 ? "done" : "empty";
        }
    }

    /// <summary>True while something is waiting on you — the only thing allowed to turn the shell amber.</summary>
    public bool BlockedOnYou => ShellState == "blocked";

    /// <summary>Compact editorial label for Atelier's collapsed notch pill.</summary>
    public string AtelierPillText
    {
        get
        {
            if (_queue.Count > 0) return $"{_queue.Count} Needs You";
            int needs = 0, working = 0, done = 0;
            foreach (var s in Sessions)
            {
                switch (s.Status)
                {
                    case SessionStatus.NeedsYou: needs++; break;
                    case SessionStatus.Working: working++; break;
                    default: done++; break;
                }
            }
            if (needs > 0) return $"{needs} Needs You";
            if (working > 0) return $"{working} Working";
            if (done > 0) return $"{done} Finished";
            return "AgentNotch";
        }
    }

    /// <summary>The console shell's one line: "claude needs you", "2 running · 1 done", "watching · 0 agents".</summary>
    public string Headline
    {
        get
        {
            if (ActivePrompt is { } prompt)
            {
                var agent = AgentOf(prompt);
                return prompt.Kind == PromptKind.Question ? $"{agent} is asking" : $"{agent} needs you";
            }

            int needs = 0, working = 0, done = 0;
            foreach (var s in Sessions)
            {
                switch (s.Status)
                {
                    case SessionStatus.NeedsYou: needs++; break;
                    case SessionStatus.Working: working++; break;
                    default: done++; break;
                }
            }
            if (Sessions.Count == 0) return "watching · 0 agents";

            var parts = new List<string>(3);
            if (needs > 0) parts.Add(needs == 1 ? "1 needs you" : $"{needs} need you");
            if (working > 0) parts.Add($"{working} running");
            if (done > 0) parts.Add($"{done} done");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Agent behind a prompt.</summary>
    private string AgentOf(PromptViewModel prompt)
    {
        try
        {
            var id = prompt.Request.SessionId;
            if (!string.IsNullOrEmpty(id))
                foreach (var s in Sessions)
                    if (string.Equals(s.SessionId, id, StringComparison.Ordinal) && s.Agent is { Length: > 0 })
                        return s.Agent;
            if (!string.IsNullOrEmpty(prompt.Request.Agent))
                return prompt.Request.Agent;
        }
        catch { /* headline must never throw */ }
        return "claude";
    }

    /// <summary>
    /// The window that will cut you off first — the console header shows only this
    /// one, by design; the full set is a separate view in the spec.
    /// </summary>
    public UsageWindow? TightestUsage
    {
        get
        {
            UsageWindow? tightest = null;
            foreach (var w in Usage)
                if (tightest is null || w.UsedPct > tightest.UsedPct) tightest = w;
            return tightest;
        }
    }

    /// <summary>
    /// One mark per AGENT on the collapsed line, not per session — the marks say
    /// which agents are on the machine, and the headline beside them already
    /// carries the counts. Three Claude sessions is one Claude mark.
    /// </summary>
    public IReadOnlyList<AgentMark> AgentMarks
    {
        get
        {
            var marks = new List<AgentMark>(4);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in Sessions)
            {
                var agent = s.Agent ?? "";
                if (seen.Add(agent)) marks.Add(new AgentMark(agent));
            }
            return marks;
        }
    }

    // ---------------------------------------------------------------- intake

    public void AddHookRequest(HookRequest request)
    {
        try
        {
            // Gate on ExpectsReply, NOT on a list of known modes. The helper and
            // PipeServer already decided from this same flag whether to hold the
            // connection open — a mode enumerated in only one of the two places is
            // a blocking request nobody ever answers, and the agent hangs for the
            // helper's full timeout before falling through.
            if (request.ExpectsReply)
            {
                if (request.IsResolved)
                {
                    AppLog.Write($"prompt already closed on arrival: {request.Mode} id={request.Id}");
                    return;
                }

                var prompt = new PromptViewModel(request);
                _queue.Add(prompt);
                request.Abandoned += () => RunOnUi(() =>
                {
                    if (_queue.Remove(prompt))
                    {
                        AppLog.Write($"prompt abandoned: {prompt.Title} (queue={_queue.Count})");
                        RaiseQueueChanged();
                    }
                });
                AppLog.Write($"prompt queued: {request.Mode} \"{prompt.Title}\" (queue={_queue.Count})");
                RaiseQueueChanged();
            }
            else
            {
                // Observe-only modes (notify/stop/prompt/cursor-notify): freshness
                // nudge, no UI card and nothing waiting on a reply.
                AppLog.Write($"observe: {request.Mode} {request.HookEventName} session={request.SessionId}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("AddHookRequest: " + ex);
        }
    }

    /// <summary>Replaces the rate-limit windows shown in the header (UI thread).</summary>
    public void UpdateUsage(IReadOnlyList<UsageWindow> windows)
        => UpdateUsage(windows, DateTime.UtcNow);

    internal void UpdateUsage(IReadOnlyList<UsageWindow> windows, DateTime nowUtc)
    {
        try
        {
            var incoming = windows ?? Array.Empty<UsageWindow>();
            var contentKey = UsageContentKey(incoming);
            var clockKey = UsageClockKey(incoming, nowUtc);

            bool contentChanged = Usage.Count != incoming.Count
                || !string.Equals(contentKey, _renderedUsageContentKey, StringComparison.Ordinal);
            bool clockDue = !contentChanged
                && nowUtc - _usageRenderedAtUtc >= StatusRefreshInterval
                && !string.Equals(clockKey, _renderedUsageClockKey, StringComparison.Ordinal);

            if (!contentChanged && !clockDue) return;

            Usage.Clear();
            foreach (var w in incoming)
                Usage.Add(w with { });

            _renderedUsageContentKey = contentKey;
            _renderedUsageClockKey = clockKey;
            _usageRenderedAtUtc = nowUtc;
        }
        catch (Exception ex)
        {
            AppLog.Write("UpdateUsage: " + ex.Message);
        }
        Raise(nameof(Usage));
        Raise(nameof(TightestUsage));
    }

    private static string UsageContentKey(IReadOnlyList<UsageWindow> windows) =>
        windows.Count == 0
            ? ""
            : string.Join('|', windows.Select(w => $"{w.Label}:{w.UsedPct}:{w.ResetsAtUtc?.Ticks}"));

    private static string UsageClockKey(IReadOnlyList<UsageWindow> windows, DateTime nowUtc) =>
        windows.Count == 0
            ? ""
            : string.Join('|', windows.Select(w => UsageWindow.FormatResetText(w.ResetsAtUtc, nowUtc)));

    /// <summary>Flashes a confirmation in the notch for a couple of seconds.</summary>
    private void ShowToast(string text, string kind)
    {
        ToastText = text;
        ToastKind = kind;
        Raise(nameof(ToastText));
        Raise(nameof(ToastKind));
        Raise(nameof(HasToast));

        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void OnToastTick(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        ToastText = null;
        Raise(nameof(ToastText));
        Raise(nameof(HasToast));
    }

    private static string? _lastUiSessionLog;

    public void UpdateSessions(IReadOnlyList<AgentSession> sessions)
        => UpdateSessions(sessions, DateTime.UtcNow);

    internal void UpdateSessions(IReadOnlyList<AgentSession> sessions, DateTime nowUtc)
    {
        bool changed = false;
        try
        {
            IReadOnlyList<AgentSession> incoming = sessions ?? Array.Empty<AgentSession>();

            // The watcher re-sorts by last activity, so a working session climbs
            // the list every tick. While the panel is open that pulls rows out
            // from under the pointer mid-click — you jump to the wrong project,
            // or miss entirely and have to click again. Freeze the order the
            // user can actually see; only the contents keep refreshing.
            if (IsExpanded && Sessions.Count > 0)
                incoming = InVisibleOrder(incoming);

            // Reconcile row-by-row instead of Clear()+Add(): an unchanged row
            // keeps its own container (and its hover/press state), so a rebuild
            // no longer destroys the Border the click is landing on.
            for (int i = 0; i < incoming.Count; i++)
            {
                var item = incoming[i];
                var contentKey = SessionContentKey(item);
                var clockKey = SessionClockKey(item, nowUtc);

                if (i >= Sessions.Count)
                {
                    Sessions.Add(item);
                    _renderedSessions.Add(new RenderedSessionRow(contentKey, clockKey, nowUtc));
                    changed = true;
                }
                else
                {
                    var prev = _renderedSessions[i];
                    bool contentChanged = !string.Equals(prev.ContentKey, contentKey, StringComparison.Ordinal);
                    bool clockDue = !contentChanged
                        && nowUtc - prev.RenderedAtUtc >= StatusRefreshInterval
                        && !string.Equals(prev.ClockKey, clockKey, StringComparison.Ordinal);

                    if (contentChanged || clockDue)
                    {
                        // Guarantee a distinct object reference when a cached AgentSession is reused
                        // so WPF ContentPresenter re-evaluates clock-driven converters.
                        Sessions[i] = ReferenceEquals(Sessions[i], item) ? item.ShallowCopy() : item;
                        _renderedSessions[i] = new RenderedSessionRow(contentKey, clockKey, nowUtc);
                        changed = true;
                    }
                }
            }
            while (Sessions.Count > incoming.Count)
            {
                int last = Sessions.Count - 1;
                Sessions.RemoveAt(last);
                if (last < _renderedSessions.Count) _renderedSessions.RemoveAt(last);
                changed = true;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("UpdateSessions: " + ex.Message);
        }
        if (!changed) return;
        RaiseShellChanged();

        try
        {
            var summary = string.Join(", ", Sessions.Select(s => $"{s.Agent}:{s.Status}"));
            var line = $"ui: sessions={Sessions.Count} kind={StateKind} lead={LeadAgent}"
                       + (summary.Length > 0 ? " [" + summary + "]" : "");
            if (line != _lastUiSessionLog)
            {
                _lastUiSessionLog = line;
                AppLog.Write(line);
            }
        }
        catch { /* logging must never break the pill */ }
    }

    /// <summary>Incoming rows re-ordered to match what is already on screen; new ones land last.</summary>
    private IReadOnlyList<AgentSession> InVisibleOrder(IReadOnlyList<AgentSession> incoming)
    {
        var slot = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < Sessions.Count; i++)
            slot.TryAdd(Sessions[i].SessionId, i);

        return incoming
            .OrderBy(s => slot.TryGetValue(s.SessionId, out int i) ? i : int.MaxValue)
            .ToList();
    }

    /// <summary>
    /// Non-clock content rendered by the row template. Any change here rebuilds the
    /// row immediately so status transitions, tool updates, and fresh limit values
    /// appear without waiting for the clock refresh cadence.
    /// </summary>
    private static string SessionContentKey(AgentSession s) => string.Join('\u001f',
        s.SessionId, s.Agent, (int)s.Status, s.ProjectName, s.Cwd, s.Model, s.HostLabel,
        s.CurrentTool, s.CurrentTarget, s.LastMessage, s.TokensSpent, s.IsThinking, s.NeedsApproval,
        s.StartedUtc.Ticks,
        s.Usage is { Count: > 0 } u ? string.Join(',', u.Select(w => $"{w.Label}:{w.UsedPct}:{w.ResetsAtUtc?.Ticks}")) : "",
        s.Subagents is { Count: > 0 } subs ? string.Join(',', subs.Select(sa => $"{sa.Id}:{(int)sa.Status}:{sa.Title}:{sa.Model}:{sa.Agent}:{sa.StartedUtc.Ticks}")) : "");

    /// <summary>
    /// Clock-driven text rendered by the row template (session age, usage reset
    /// countdowns, and background-subagent elapsed badges). Evaluated against the
    /// last-rendered key on the 25s <see cref="StatusRefreshInterval"/>.
    /// </summary>
    private static string SessionClockKey(AgentSession s, DateTime nowUtc) => string.Join('\u001f',
        UI.SessionAgeConverter.FormatAge(s.StartedUtc, nowUtc),
        s.Usage is { Count: > 0 } u ? string.Join(',', u.Select(w => UsageWindow.FormatResetText(w.ResetsAtUtc, nowUtc))) : "",
        s.Subagents is { Count: > 0 } subs ? string.Join(',', subs.Select(sa => UI.SubagentModelOrAgentConverter.Format(sa, nowUtc))) : "");

    // ---------------------------------------------------------------- hover

    public void SetHover(bool over)
    {
        if (over)
        {
            _collapseTimer.Stop();
            _hover = true;
            if (!_hoverHeld)
            {
                _hoverHeld = true;
                Raise(nameof(IsExpanded));
            }
        }
        else
        {
            _hover = false;
            _collapseTimer.Stop();
            _collapseTimer.Start(); // collapse ~250ms after leave (unless re-entered)
        }
    }

    private void OnCollapseTick(object? sender, EventArgs e)
    {
        _collapseTimer.Stop();
        if (!_hover && _hoverHeld)
        {
            _hoverHeld = false;
            if (_settingsOpen) { _settingsOpen = false; Raise(nameof(SettingsOpen)); }
            Raise(nameof(IsExpanded));
        }
    }

    // ------------------------------------------------------------- resolution

    /// <summary>
    /// Attempts to approve ONLY the exact permission request identified by
    /// <paramref name="pinnedTarget"/>. Never falls back to the FIFO head,
    /// selected session, or most recently arrived prompt.
    /// </summary>
    public async Task<DecisionResult> TryAllowTargetAsync(ApprovalTarget pinnedTarget)
    {
        if (!pinnedTarget.IsValid)
            return new DecisionResult(DecisionStatus.IdentityMismatch, pinnedTarget, "invalid-target");

        var prompt = FindQueuedPrompt(pinnedTarget);
        if (prompt is null)
            return new DecisionResult(DecisionStatus.AlreadyClosed, pinnedTarget, "not-in-queue");

        if (prompt.Kind != PromptKind.Permission)
            return new DecisionResult(DecisionStatus.Unsupported, pinnedTarget, "not-permission");

        if (!prompt.CanApproveByShortcut)
            return new DecisionResult(DecisionStatus.Unsupported, pinnedTarget, "not-identity-bound");

        if (!prompt.Request.IsPending)
        {
            if (prompt.Request.IsAbandoned && _queue.Remove(prompt))
            {
                AppLog.Write($"prompt already closed before allow: \"{prompt.Title}\" (queue={_queue.Count})");
                RaiseQueueChanged();
            }
            return new DecisionResult(DecisionStatus.AlreadyClosed, pinnedTarget, "not-pending");
        }

        if (!_inFlightAllowTargets.Add(pinnedTarget))
            return new DecisionResult(DecisionStatus.AlreadyClosed, pinnedTarget, "already-in-flight");

        try
        {
            if (BeforeAllowSendAsync is { } beforeSend)
            {
                await beforeSend(pinnedTarget);
                if (!ReferenceEquals(FindQueuedPrompt(pinnedTarget), prompt) || !prompt.Request.IsPending)
                    return new DecisionResult(DecisionStatus.AlreadyClosed, pinnedTarget, "closed-before-send");
            }

            var result = await prompt.Request.TryRespondAsync(
                pinnedTarget,
                new DecisionBody { Behavior = "allow" });

            ApplyAllowResult(prompt, pinnedTarget, result);
            return result;
        }
        finally
        {
            _inFlightAllowTargets.Remove(pinnedTarget);
        }
    }

    private void ApplyAllowResult(PromptViewModel prompt, ApprovalTarget pinnedTarget, DecisionResult result)
    {
        RunOnUi(() =>
        {
            bool stillQueued = _queue.Contains(prompt);
            bool supersededByOtherCard = PresentedPrompt.DisplayedPrompt is { } displayed
                                         && displayed.Target != pinnedTarget;

            if (result.IsAccepted)
            {
                if (!stillQueued || prompt.Request.IsAbandoned)
                    return;

                _queue.Remove(prompt);
                AppLog.Write($"prompt resolved (allow): \"{prompt.Title}\" (queue={_queue.Count})");
                RaiseQueueChanged();

                if (!supersededByOtherCard)
                    ShowToast("Allowed", "ok");
                return;
            }

            if (result.Status == DecisionStatus.AlreadyClosed && stillQueued)
            {
                _queue.Remove(prompt);
                AppLog.Write($"prompt closed during allow: \"{prompt.Title}\" (queue={_queue.Count})");
                RaiseQueueChanged();
            }
        });
    }

    private PromptViewModel? FindQueuedPrompt(ApprovalTarget target)
    {
        foreach (var prompt in _queue)
            if (prompt.Target == target)
                return prompt;
        return null;
    }

    /// <summary>Approves a specific card clicked in the UI (pinned to that card's identity).</summary>
    public void AllowPrompt(PromptViewModel? prompt)
    {
        if (prompt is null || prompt.Kind != PromptKind.Permission) return;
        if (prompt.CanApproveByShortcut)
        {
            _ = TryAllowTargetAsync(prompt.Target);
            return;
        }
        // Demo mode requests have no backing IPC adapter.
        if (!_queue.Contains(prompt) || !prompt.Request.IsPending) return;
        Resolve(prompt, new DecisionBody { Behavior = "allow" }, "allow");
        ShowToast("Allowed", "ok");
    }

    public void AllowActive() => AllowPrompt(ActivePrompt);

    public void DenyActive()
    {
        var prompt = ActivePrompt;
        if (prompt is null || prompt.Kind != PromptKind.Permission) return;
        Resolve(prompt, new DecisionBody { Behavior = "deny", Message = "Denied from AgentNotch" }, "deny");
        ShowToast("Denied", "deny");
    }

    public void PassActive()
    {
        var prompt = ActivePrompt;
        if (prompt is null) return;
        Resolve(prompt, new DecisionBody { Behavior = "pass" }, "pass");
        ShowToast("Handed back", "pass");
    }


    public void ChooseOption(int index)
    {
        var prompt = ActivePrompt;
        if (prompt is null || prompt.Kind != PromptKind.Question) return;
        if (index < 0 || index >= prompt.Options.Count) return;

        var option = prompt.Options[index];
        var body = new DecisionBody
        {
            Behavior = "answer",
            Answers = new List<QuestionAnswer>
            {
                new() { Question = prompt.QuestionText, Labels = new List<string> { option.Label } },
            },
        };
        Resolve(prompt, body, $"answer #{index + 1}");
        ShowToast("Answered", "ok");
    }

    private void Resolve(PromptViewModel prompt, DecisionBody body, string what)
    {
        try
        {
            var task = prompt.Request.RespondAsync(body);
            _ = task.ContinueWith(
                t => AppLog.Write("respond failed: " + t.Exception?.GetBaseException().Message),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            AppLog.Write("respond: " + ex.Message);
        }

        _queue.Remove(prompt);
        AppLog.Write($"prompt resolved ({what}): \"{prompt.Title}\" (queue={_queue.Count})");
        RaiseQueueChanged();
    }

    // ---------------------------------------------------------------- helpers

    private void RaiseQueueChanged()
    {
        Raise(nameof(ActivePrompt));
        Raise(nameof(QueueCount));
        Raise(nameof(QueueBadgeText));
        Raise(nameof(IsExpanded));
        RaiseShellChanged();
    }

    /// <summary>Everything the collapsed line and the console header derive from the session list and queue.</summary>
    private void RaiseShellChanged()
    {
        Raise(nameof(CollapsedParts));
        Raise(nameof(ExpandedStatusParts));
        Raise(nameof(StateKind));
        Raise(nameof(BuddyState));
        Raise(nameof(LeadAgent));
        Raise(nameof(LeadProjectName));
        Raise(nameof(LeadUsageText));
        Raise(nameof(LeadSession));
        Raise(nameof(HasLeadSubagents));
        Raise(nameof(ShellState));
        Raise(nameof(BlockedOnYou));
        Raise(nameof(Headline));
        Raise(nameof(AtelierPillText));
        Raise(nameof(AgentMarks));
    }

    private void Raise(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static void RunOnUi(Action action)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            AppLog.Write("RunOnUi: " + ex.Message);
        }
    }
}
