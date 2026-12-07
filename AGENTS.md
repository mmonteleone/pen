# Working on Pen

Pen's host CLI lives in `cli/Pen/` and ships as a .NET Native AOT binary. See [CONTRIBUTING.md](CONTRIBUTING.md) for the repository map, test commands, recipe workflow and C# style. See the [docs](docs/) (starting with [sessions](docs/sessions.md), [configuration](docs/configuration.md) and [limitations](docs/limitations.md)) for the behavior Pen promises users.

## Verifying changes

- Run `dotnet build` and `dotnet test` from `cli/` for code changes. The SDK is pinned in `cli/global.json` and warnings fail the build.
- Integration tests need Docker and run against the installed binary or the binary named by `PEN`. Rebuild before running affected classes with `dotnet run --project Pen.IntegrationTests -- --filter-class "*CliDispatchTests"` from `cli/`. Run the full suite for larger changes. `cli/install.sh --out DIR` builds a test binary without replacing the installed one.
- The CLI embeds `compose.yaml`, `image/`, `proxy/allowlist.txt`, `proxy/squid.conf`, `templates/` and `tools/`. Rebuild the CLI to test edits to any of them. Changes under `image/` trigger a base image rebuild on the next session. `cli/install.sh` builds Pen's proxy image from the rest of `proxy/`, `cli/Pen.Proxy/` and `cli/Pen.Shared/`, so rebuild with it to test edits there.

## Entry points

- **Commands.** Add a sealed `CliInvocation` variant, define the syntax in `CommandTree`, map the parse in `CommandParser`, and dispatch a sealed `…Command` from `Program` at the earliest tier that has its dependencies. Commands that can work with broken user or project config should keep working. Preserve `CommandBoundary`'s pass-through of agent arguments.
- **Configuration.** `ConfigLoader`, `TomlReader` and `ConfigParser` validate input. `TrustGate` and `TrustStore` govern what agent-writable `.pen/` may request. Check both paths when adding a setting and keep secrets in user config. Build a project Dockerfile only from the private `LayerContext` copy whose hash was approved.
- **Sessions.** Start with `SessionRunner` for lifecycle order and `SessionRegistry` for locks. Sessions hold project and worktree locks shared, cleaning takes the project lock exclusive, signing and `pen worktree remove` take the project lock shared and the worktree lock exclusive, and sessions take `worktree-admin.lock` shared around their start checks, their end check and the owner's `--stop-agent` exec, `pen attach` around its check that the container runs and each signal it passes on, and `pen sign` around its Git checks and signing, while `pen worktree add` and `remove` take it exclusive and pause the repo's sessions. A session's gate (`attach.lock`) is held shared by each `pen attach`, which also holds an attach file in the session's `attach/` (`AttachFile`). `AttachCommand` takes the session's project and worktree locks shared from its own runtime dir and recorded `PROJECT_DIR`, never the current directory's, never reads `.pen/` or `.git/` to choose the session, its locks or its env, and runs only `/usr/local/bin/pen-entrypoint --attach` and `--signal` by full path. Once it has released its attach file and the gate, it ends a session that is no longer owned or attached through `FinishAbandoned`. `SessionRegistry.IsRunning` counts a session as running while its `session.lock` or its gate is held. While the gate is held, the owner's first SIGHUP or SIGTERM runs `pen-entrypoint --stop-agent` instead of removing the container, and a second removes it (`SessionSignals`). SIGHUPs within `HangupWindow` of the one that counted are the same stop, since closing a terminal on Linux hangs up Pen's process group and then its shell passes the hangup on. If compose exits while the gate is held and the container still runs or is paused, `AgentRunner` stops the agent if no stop has, waits on the container with `docker wait`, ends with its status, and only then tears down. The entrypoint counts `--stop-agent` and the hangup of the container's terminal that closing the owner's terminal causes as one stop. Lock order is `project.lock`, the directory's worktree lock, the dind lock, `session.lock`, the gate, an attach file, then `worktree-admin.lock`. A session's `trim.lock` is a leaf that `ProxyLogTrimmer` takes alone. Normal exits and abandoned sessions use the same `SessionTeardown` path. Recovery ends an abandoned session holding its `session.lock` and its gate exclusive, and skips one whose gate is held, reporting its check as unfinished so callers that run host Git refuse. `compose.yaml` marks a session open. Write it last and remove it before deleting recovery records. Keep session files for retry when container removal or protected-file restoration cannot finish.
- **Host Git.** `RepoGuard` inspects files directly and must never invoke Git. Before checking Git state at session end, teardown must remove the agent and dind containers or confirm their absence through Docker. Restore protected files and complete the checks before Pen runs host Git against the repo. See [Git precautions and recovery](docs/git-safety.md#at-session-end).
- **Egress.** `EgressPolicyResolver` serves session startup, listings and live updates. Keep deny rules ahead of allowances and use each running session's recorded tool domains when updating its ACL. `SessionAclUpdater` holds the session ACL lock through verifying that the proxy sees the new files and reloading Squid.

## C# engineering guidelines

### Writing readable C#

- Use descriptive names and guard clauses so readers can follow the main path. Use expression-bodied members and switch expressions when the whole operation is easy to read at a glance. Use statements for multi-step decisions and avoid nested ternaries or long chains that hide intermediate steps.
- Prefer standard .NET APIs. Use LINQ for straightforward transformations and a loop when it makes branching, early exits, or side effects clearer. Avoid repeated enumeration and unnecessary copies. Measure before adding optimizations that make the code harder to understand.
- Use Pen's idioms: file-scoped namespaces, `var` wherever legal, predefined type names, `is null` and `is not null`, type patterns, collection expressions, and target-typed `new`. Use primary constructors where they make dependencies easy to see. Follow the [contributor style guide](CONTRIBUTING.md#code-style) for formatting, including the 120-column limit and its exceptions.
- Keep related behavior together. Extract a method when its name helps explain the caller or it owns a distinct operation. Prefer composition and explicit constructor dependencies. Add an interface only when a second production implementation needs it. Give each main type its own file in the folder matching its namespace.
- Use records where value equality is meaningful and prefer immutable data. Return read-only snapshots from collectors and keep mutable lists private. Use `Try…` for expected failures where a Boolean and output suffice, with `NotNullWhen` or `MaybeNullWhen` as appropriate. Use the null-forgiving operator only when the invariant is established.
- Dispose resources you own with `using` or an explicit lifetime. Handle exceptions where the code can recover or add useful context, and preserve failures that callers need to act on.
- Write short comments that explain intent, invariants, security constraints, or platform quirks. Document a private helper's parameters or return value when they carry a constraint.
- Test observable behavior with focused inputs and expected outcomes, including relevant failure paths and boundaries. Use the shared `TempDir` and `Git` helpers in `Pen.TestSupport`. Follow existing test seams and keep production code straightforward.

### Pen's runtime conventions

- Keep the CLI AOT- and trim-safe. Use source-generated serialization and put native imports in `Platform/Native.cs`.
- Write every message and listing through `Out`, following the [message conventions](CONTRIBUTING.md#messages-and-output).
- Keep CLI code synchronous. Handle cancellation through POSIX signals in `SessionSignals`. Use `Proc` for process calls and task waits, `HostEnv` for the environment and working directory, `Out` for console output, `Retry` for delays, and the `TimeProvider` supplied by `Program` for the clock. `Program` loads and passes the embedded recipe catalog. See `cli/Pen/BannedSymbols.txt` and `.editorconfig` for the enforced API boundaries.

### pen-proxy

`pen-proxy` (`cli/Pen.Proxy/`) is the long-running service in Pen's proxy container, a Linux Native AOT executable. The CLI's synchronous rule and its banned symbols apply to `cli/Pen/` only. Pure code both need (no I/O) lives in `cli/Pen.Shared/`, which both reference. It stays pure and synchronous and uses none of either project's banned APIs (`cli/Pen.Shared/BannedSymbols.txt`). In `pen-proxy`:

- Code is async. Await rather than block: `cli/Pen.Proxy/BannedSymbols.txt` bans task waits, `Thread.Sleep`, starting processes, and the clock, console and environment outside `Program`. Delays go through the injected `TimeProvider`.
- P/Invoke lives in one `Native` class.
- It's built on the Generic Host with dependency injection. Each feature has one registration extension (`AddEgressProxy`, `AddGitFilter`, `AddTreeWatcher`, `AddControlChannel`), listed in `ProxyFeatures` with the readiness components it reports, and `proxy.json` chooses which run. Long-running parts derive from `ProxyService`, report readiness to `Readiness` and drain within the shutdown deadline. A `ProxyService` that ends before the host stops it fails the process.
- Services are singletons by default. Per-connection and per-request objects are plain objects their owners create, not resolved from the container.
- Statics are only for pure functions (parsers, rules, matching). Anything with state or touching I/O, time or the network is an injected service. No static mutable state and no service locator.
- Interfaces only at I/O seams tests have to replace. Time is `TimeProvider`.
- Settings are options with defaults, bound from `proxy.json` by the configuration-binding source generator and checked at start by a source-generated validator. Unknown keys are errors, so each feature's settings are a property of `ProxyOptions`.
- Diagnostics go through `ILogger` with source-generated `LoggerMessage` methods, as JSON on the console. Domain events are data, published through `EventPublisher`, not log lines.
- Hot paths (the publisher and, later, protocol parsing and relaying) don't allocate per operation: no LINQ, closures, boxing or string formatting there. Measure them with `Pen.Proxy.Benchmarks`.

## Prose

Use “Pen” in prose and `pen` for the command. Leave Markdown prose soft-wrapped.
