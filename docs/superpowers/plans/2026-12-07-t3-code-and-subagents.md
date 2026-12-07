# T3 Code + Subagent Visibility Implementation Plan

**Goal:** Work running inside T3 Code (any provider) shows in the notch, labelled "T3 Code", with its subagents and their status.

**Architecture:** New read-only source `T3Store` reads `%USERPROFILE%\.t3\userdata\statev2.sqlite`, following the `Sessions/OpenCodeStore.cs` pattern. `SessionWatcher` merges it with the existing sources without producing duplicate rows. No new dependencies (`Microsoft.Data.Sqlite` is already referenced).

**Tech Stack:** .NET 8 WPF, existing test project `tests/AgentNotch.Tests`.

## Global Constraints

- Open the database with `Mode=ReadOnly`, `Pooling=false`, short timeout. Never write to anything under `~/.t3`.
- A missing, locked or schema-changed database yields no rows. Never throws.
- Unit tests stay hermetic: T3 reading is disabled when `SessionWatcher` gets an injected `claudeHome` (`_multiSource == false`).
- Do not commit. Do not restart or kill the running AgentNotch or T3 Code processes.

## What the data looks like (verified 2026-12-07)

- `orchestration_v2_projection_threads(thread_id, project_id, title, default_provider, updated_at, archived_at, deleted_at, payload_json)`; `payload_json.modelSelection.model` is the model.
- `projection_projects(project_id, title, workspace_root)` gives the cwd. `projection_threads` is empty; do not use it.
- `orchestration_v2_projection_runs(run_id, thread_id, ordinal, provider, status, requested_at, completed_at)`; seen statuses `running`, `completed`.
- `orchestration_v2_projection_turn_items(thread_id, type, status, updated_at, payload_json)`; types `command_execution`, `dynamic_tool`, `file_change`, `reasoning`, `assistant_message`, `user_message`.
- `orchestration_v2_projection_runtime_requests(thread_id, kind, status, ...)` holds pending approvals/questions (empty when inspected).
- `orchestration_v2_projection_subagents(subagent_id, thread_id, run_id, child_thread_id, origin, provider, status, started_at, completed_at, updated_at, payload_json)`.
- Providers seen: `claudeAgent`, `codex`, `antigravity`. They map to `AgentSession.Agent` values `claude`, `codex`, `antigravity`.
- A T3 Claude session also appears in `~/.claude/sessions/<pid>.json` with `"entrypoint":"t3-code"`.

Inspect real payloads before writing parsers. If you are running as a T3 subagent, your own row is in the subagents table: use it to learn the payload shape. If the schema differs from the list above, trust the database.

## Review Focus

- A T3 thread must not appear twice (once from T3, once from the Claude/Codex/Antigravity collector).
- Claude permission prompts match rows by `SessionId`; the Claude row's `SessionId` and `Pid` must survive the merge.
- A run left `running` by a crashed or closed T3 must not stay "Working" forever.
- A change in subagent status alone must refresh the UI.
- A delegated child thread shows under its parent, not as a separate top-level row.

### Task 1: `T3Store`

**Files:** create `src/AgentNotch.App/Sessions/T3Store.cs`, test `tests/AgentNotch.Tests/T3StoreTests.cs`; modify `Sessions/AgentSession.cs`.

**Produces:**
- `public sealed record SubagentInfo(string Id, string Title, string? Agent, string? Model, SessionStatus Status, DateTime StartedUtc)`
- `AgentSession.Subagents : IReadOnlyList<SubagentInfo>` (default empty)
- `public static List<AgentSession> T3Store.Collect(string dbPath, DateTime nowUtc)`

Rules: one row per non-archived, non-deleted, non-child thread. `SessionId = "t3:" + thread_id`, `Host = "t3code"`, `HostLabel = "T3 Code"`. Pending runtime request means `NeedsYou`; latest run `running` or any live subagent means `Working`; otherwise `Finished`. Same keep windows as `OpenCodeStore` (idle 10 min, working 45 min since last activity). Current tool/target comes from the newest `running` turn item; a running `reasoning` item or none sets `IsThinking`.

- [ ] Write tests against a temp SQLite fixture with the columns above: running run is Working; completed run is Finished; pending request is NeedsYou; stale `running` run older than 45 min is dropped; running child shows in `Subagents` and not as its own row; completed run with a running subagent stays Working; missing database returns empty.
- [ ] Run them, see them fail, implement, see them pass.

### Task 2: merge, jump, process gate

**Files:** `Sessions/SessionWatcher.cs`; `Jump/TerminalJump.cs`; `Interop/ProcessTree.cs` if the host lookup needs it; test beside the existing ones.

- Add a `RefreshT3Fast()` like `RefreshOpenCodeFast()`, gated on the T3 Code process (observed name `T3 Code (Beta)`; also accept `T3 Code`). Its change signature includes subagent ids and statuses.
- Merge: for `claude`, enrich the existing Claude row whose `Entrypoint == "t3-code"` and cwd matches (set Host/HostLabel, copy Subagents, keep SessionId and Pid); add the T3 row only if there is none. For `codex` and `antigravity`, the T3 row replaces the same-agent, same-cwd row. Threads in a worktree use `worktree_path` as cwd when the payload has one.
- Clicking a T3 row focuses the T3 Code window.
- [ ] Test the merge as a pure function: Claude enrich keeps SessionId/Pid; codex duplicate removed; unrelated rows untouched.

### Task 3: show subagents in the notch

**Files:** `ViewModels/MainViewModel.cs` (include subagents in the row signature near line 724), `UI/SessionsView.xaml`, `UI/ConsoleBodyView.xaml`, `UI/AtelierBodyView.xaml`.

- Under each session row, one compact line per subagent: status dot, title (ellipsized), model or agent. Reuse the existing status brushes and theme resources; all themes must still load. Show at most 4, then `+N`. Rows without subagents look exactly as before.
- [ ] `dotnet build AgentNotch.sln` and `dotnet test tests/AgentNotch.Tests` pass.

## Out of scope

Subagents for sessions run outside T3 (Claude CLI `subagents\*.jsonl`); answering T3 approvals from the notch.
