# Working on Pen

Pen's host CLI lives in `cli/Pen/` and ships as a .NET Native AOT binary. See [CONTRIBUTING.md](CONTRIBUTING.md) for the repository map, test commands, recipe workflow and C# style. See the [docs](docs/) (starting with [sessions](docs/sessions.md), [configuration](docs/configuration.md) and [limitations](docs/limitations.md)) for the behavior Pen promises users.

## Verifying changes

- Run `dotnet build` and `dotnet test` from `cli/` for code changes. The SDK is pinned in `cli/global.json` and warnings fail the build.
- Integration tests need Docker and run against the installed binary or the binary named by `PEN`. Rebuild before running affected classes with `dotnet run --project Pen.IntegrationTests -- --filter-class "*CliDispatchTests"` from `cli/`. Run the full suite for larger changes. `cli/install.sh --out DIR` builds a test binary without replacing the installed one.
- The CLI embeds `compose.yaml`, `image/`, `proxy/allowlist.txt`, `templates/`, `tools/` and the shell completion scripts in `cli/Pen/Completion/`. Rebuild the CLI to test edits to any of them. Changes under `image/` trigger a base image rebuild on the next session. `cli/install.sh` builds Pen's proxy image from the rest of `proxy/`, `cli/Pen.Proxy/` and `cli/Pen.Shared/`, so rebuild with it to test edits there.

## Entry points

[docs/internals/entry-points.md](docs/internals/entry-points.md) names the types to start from and the rules each area keeps, many of them security boundaries. Read the section for the area before you change, plan or review code there. Follow its references to other sections when a change crosses areas.

- [Commands](docs/internals/entry-points.md#commands): adding or changing a command, its options or its completion.
- [Configuration](docs/internals/entry-points.md#configuration): settings, trust approval and project Dockerfiles.
- [Sessions](docs/internals/entry-points.md#sessions): session start, locks, attach, signals, mounts, the git filter's exports, Docker-in-Docker, proxy liveness, teardown, recovery and the sandbox home's refresh.
- [Host Git](docs/internals/entry-points.md#host-git): `RepoGuard`, session-end checks, protected files and anything that runs Git on the host.
- [Egress](docs/internals/entry-points.md#egress): network policy, live updates, grants and blocked-host listings.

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
- Keep CLI code synchronous. Handle cancellation through POSIX signals in `SessionSignals` for sessions, and in `StopSignals` for commands that end on Ctrl-C, as `pen watch` does. Use `Proc` for process calls and task waits, `HostEnv` for the environment and working directory, `Out` for console output, `Retry` for delays, and the `TimeProvider` supplied by `Program` for the clock. `Program` loads and passes the embedded recipe catalog. See `cli/Pen/BannedSymbols.txt` and `.editorconfig` for the enforced API boundaries.

### pen-proxy

`pen-proxy` (`cli/Pen.Proxy/`) is the long-running service in Pen's proxy container, with conventions of its own (async, dependency injection, `ILogger`). The CLI's synchronous rule and its banned symbols don't apply to it. Read [docs/internals/pen-proxy.md](docs/internals/pen-proxy.md) before you change, plan or review anything in `cli/Pen.Proxy/`, `cli/Pen.Shared/` or `proxy/`, or the proxy services in `compose.yaml`.

## Prose

Use “Pen” in prose and `pen` for the command. Leave Markdown prose soft-wrapped.
