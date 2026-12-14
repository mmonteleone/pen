# Contributing to Pen

For code changes, build and run unit tests, rebuild the CLI, then run the affected integration tests. Container files, templates, and tool recipes are embedded in the CLI, so changes to those need a rebuild too.

For installation and everyday use, start with the [README](README.md#getting-started). Commands below run from the repo root unless shown otherwise. Everyone taking part is expected to follow the [code of conduct](CODE_OF_CONDUCT.md).

## Development setup

You need Docker with Compose v2, Python 3 for the integration tests that need a terminal, and the .NET 11 SDK pinned in [`cli/global.json`](cli/global.json). On macOS, also install Xcode command-line tools (`xcode-select --install`).

On Linux, the installer can build without a host SDK, but the `dotnet` commands below need one. The installer uses Azure Linux 3.0 by default and produces a binary that runs on glibc 2.34+ (Ubuntu 22.04+, Debian 12+). Set `PEN_BUILD_IMAGE` to use a different build image.

```sh
cd cli
dotnet build      # warnings are errors
dotnet test       # unit tests for the CLI and pen-proxy (not the integration tests)
cd ..
cli/install.sh    # install the dev build to ~/.local/bin/pen
```

Check `command -v pen` and `pen --version` to confirm you're using the binary you just installed.

## Test a change

After building, running unit tests, and rebuilding the binary to test:

```sh
cd cli
dotnet run --project Pen.IntegrationTests                                        # every class: the full suite
dotnet run --project Pen.IntegrationTests -- --filter-class "*CliDispatchTests"  # one class
dotnet run --project Pen.IntegrationTests -- --filter-method "*Symlink*"         # methods by name, in any class
```

Integration tests need Docker and run against the installed `pen`, or the binary named by `PEN`. Rebuild before testing. To leave your installed binary alone, use `cli/install.sh --out DIR`, then set `PEN=/absolute/path/to/pen` when running the suite.

Run the classes affected by your change, and the full suite for larger changes:

| Change | Integration test classes |
|---|---|
| Tools | `ToolsImageTests`, `ToolRecipeTests` |
| Agents | The tool classes above, plus `AgentTests` |
| .NET | The tool classes above, plus `DotNetTests` |
| `image/` | `BaseImageTests`, `BaseRuntimeTests` |

See [`cli/Pen.IntegrationTests`](cli/Pen.IntegrationTests) for the other classes. Filters go after `--`. Each class uses its own throwaway projects and, for config checks, a throwaway `HOME`, so classes run independently. The tests don't edit your existing `~/.config/pen`, though a first run may create it.

Filter checks by their descriptions with `--filter-display-name "refuses*"`, or use `--output detailed` to list each check as it passes. Checks that need credentials are skipped when those credentials are missing. To run slow checks, set `INTEGRATION_SLOW=1`. You can select just those checks with `--filter-trait "Category=Slow"`.

To narrow unit tests or run the CLI without installing (from `cli/`):

```sh
dotnet test --filter-class Pen.Tests.CliTests
dotnet test --filter-method "*Name*"
dotnet test --project Pen.Proxy.Tests        # pen-proxy's tests only
dotnet run --project Pen/Pen.csproj -- <args>
```

`pen-proxy`'s benchmarks are run by hand, never by `dotnet test` or CI. Run them in Release from `cli/`, and compare allocations and timings before and after a change to a hot path:

```sh
dotnet run -c Release --project Pen.Proxy.Benchmarks -- --filter '*'                         # every benchmark
dotnet run -c Release --project Pen.Proxy.Benchmarks -- --filter '*EventPublisherBenchmarks*'  # one class
```

Results go to `cli/BenchmarkDotNet.Artifacts/`, which Git ignores.

Optional integration checks:

- `INTEGRATION_SLOW=1` also runs the slow checks, such as `pen upgrade`.
- `CLAUDE_CODE_OAUTH_TOKEN` and `OPENAI_API_KEY` enable agent-prompt checks, which are skipped without them. The suite writes them only to a throwaway config file (mode 600) and removes it on exit.
- [`tests/pty-run.py`](tests/pty-run.py) runs commands on a real pseudo-terminal for signal and hangup checks. Its header lists the options.

Before merging, run the suite on macOS arm64 and Linux amd64, with both rootful and rootless Docker on Linux. macOS testing so far uses OrbStack, and the suite has also been run on Docker Desktop for Mac. On both, a rename on the host above a served repo can take the agent's mounts away, as [limitations](docs/limitations.md#git-during-and-after-a-session) says, so tests of a host rename accept either outcome. Results from other engines are welcome.

### Run the tests in a Pen session

An agent can build Pen and run its tests in a Pen session on this repo. The session needs Docker and the `dotnet:11` tool. The repo's `.pen/config.toml` already asks for both, so a plain `pen` or `pen claude` gets them once you approve the request. The Pen that starts the session must include [#15](https://github.com/mmonteleone/pen/pull/15), which shares `/tmp` and `/var/tmp` with the session's Docker. In a session without Docker, the integration suite stops at the start and says so.

There's no `pen` on the sandbox's `PATH`, so build the Pen under test in a container and name it with `PEN`. `cli/install.sh` also builds Pen's proxy image, which pulls images from Docker Hub and `mcr.microsoft.com`, Ubuntu's packages from `archive.ubuntu.com`, `security.ubuntu.com`, and `ports.ubuntu.com`, and NuGet packages. Pen's default allowlist and the `dotnet:11` tool cover all of them, so the build needs no `pen allow`. (`--proxy-image REF` skips that build, but the Pen it builds then runs `REF`, which the session's Docker must be able to pull.)

```sh
out=$(mktemp -d)
cli/install.sh --container --out "$out"
cd cli
PEN="$out/pen" dotnet run --project Pen.IntegrationTests
```

The harness adjusts to the session by itself, and each skip gives its reason:

- It moves `HOME` for the run to a new `pen-integration-home.*` directory under `/tmp`, since the session's Docker sees only the project, `/tmp`, and `/var/tmp`. It says so at the start and removes the directory at the end.
- It skips the checks where a session started inside the session needs the network, since its proxy has no route out.
- It skips the checks of forwarded ports, which publish on the session's Docker rather than in the sandbox.
- It skips the checks that need a newer Git than the image's, such as hooks named in config (Git 2.54+). `dotnet test` skips those unit tests as well.

A run in a session doesn't replace the host run. Changes to the proxy, `pen allow` and `pen deny`, ports, tools, agents, Docker-in-Docker (`--docker`), or the base image (`image/`) still need the suite on the host, as described above.

## Where to make changes

| Path | Purpose |
|---|---|
| `cli/Pen/` | Host CLI (.NET 11, Native AOT) |
| `cli/Pen.Tests/` | Unit tests (xunit v3 on Microsoft.Testing.Platform) |
| `cli/Pen.IntegrationTests/` | Integration tests against the installed pen (xunit v3, run with `dotnet run`) |
| `cli/Pen.TestSupport/` | Helpers the test projects share (`TempDir`, `Git`) |
| `cli/Pen.Proxy/` | `pen-proxy`, the service in Pen's proxy container (.NET 11, Linux Native AOT) |
| `cli/Pen.Proxy.Tests/` | `pen-proxy`'s unit and service tests (xunit v3 on Microsoft.Testing.Platform) |
| `cli/Pen.Proxy.Benchmarks/` | `pen-proxy`'s benchmarks (BenchmarkDotNet, run by hand) |
| `cli/Pen.Shared/` | Pure code the CLI and `pen-proxy` both use, with no I/O (its tests are in `cli/Pen.Tests/`) |
| `compose.yaml` | Agent, proxy, and optional Docker-in-Docker services |
| `image/` | Base image and entrypoint |
| `proxy/` | The default domain allowlist (embedded in the CLI), and Pen's proxy image (`Dockerfile`, `start.sh`) |
| `templates/` | Initial user config and agent home seed |
| `tools/` | Tool and agent recipes: `tools/<name>/tool.toml` and `install.sh` |
| `tests/` | Helpers for the integration tests (`pty-run.py`) |
| `docs/` | User guides and references, linked from the README |

**Container files and templates are embedded in the CLI.** The installed pen never reads this checkout. Reinstall after changing `compose.yaml`, `image/`, `proxy/`, `templates/`, or `tools/`, just as you would after a CLI change. Changes under `image/` trigger an image rebuild on the next session. The rest of `proxy/`, `cli/Pen.Proxy/`, and `cli/Pen.Shared/` go into Pen's proxy image, which `cli/install.sh` builds (see [Build and update options](#build-and-update-options)).

See [Entry points in AGENTS.md](AGENTS.md#entry-points) for command dispatch, configuration approval, session locking, and host Git safeguards.

Keep code AOT/trim-safe: use source-generated serialization rather than reflection-based APIs. Native calls belong in `Native.cs`. Tests access internals through `InternalsVisibleTo` and share the `TempDir` and `Git` helpers in `Pen.TestSupport`.

### Add a tool or agent

Create `tools/<name>/` with two files:

- `tool.toml` defines the default and accepted versions, allowed domains, and environment variables.
- `install.sh` receives versions as separate arguments and runs as root during the image build. Recipes must work independently.

Rebuild the CLI and try `pen --tool <name>`. Set `kind = "agent"` for an agent: `pen tools` lists it separately, and `pen <name>` selects it automatically. Set `hidden = true` for test-only recipes such as `pen-test` and `pen-test-b`.

For npm-distributed agents, use `/opt/pen/lib/npm-agent.sh`. It installs with the base image's Node into `/opt/pen/<command>`, then links a native binary or wraps a JavaScript entry in `/usr/local/bin`. It also enforces the oldest supported release and verifies pinned versions. See the [helper's header](image/npm-agent.sh) for flags and the existing agent recipes for examples.

Keep agent-specific setup, including auto-update switches and managed config, in the recipe's `install.sh`. Changing the shared helper rebuilds the base and reinstalls all agents on next use.

Update the [tools reference](docs/tools.md) and run the relevant integration classes under rootful and rootless Docker.

### Documentation

Check examples against the CLI and reread each edited page in full. Keep the README focused on what Pen is, installation, and a first session. Each page under `docs/` covers one topic: everyday sessions, network, configuration, the command reference, troubleshooting, and detailed behavior in the remaining pages. Add common errors to `docs/troubleshooting.md`. The README's architecture diagram comes from `docs/assets/how-it-works.py`: edit the script and run it to redraw both SVGs, rather than editing them by hand.

Don't name doc files in code, messages, or templates. The docs aren't installed with the binary, and the paths break when pages move. Make messages and template comments complete on their own, pointing at `pen <command> --help` when more is needed. The config templates may link the project's home page, but nothing deeper. Check relative links and heading anchors after moving sections. Docs-only edits outside the embedded folders don't need a CLI rebuild.

## Code style

Use the C# conventions in [AGENTS.md](AGENTS.md#c-engineering-guidelines), and for `pen-proxy` also [its own](AGENTS.md#pen-proxy). The rules below apply to `cli/Pen/`, `cli/Pen.IntegrationTests/`, `cli/Pen.TestSupport/`, `cli/Pen.Shared/`, and the `cli/Pen.Proxy*` projects. Unit tests in `cli/Pen.Tests/` have looser formatting rules.

The build enforces formatting and style through [`.editorconfig`](.editorconfig) and treats warnings as errors. `SourceStyleTests` also checks line length, restricts native imports to `Platform/Native.cs`, and keeps `RepoGuard` from calling `HostGit` or `Proc`.

In the host CLI, [`BannedSymbols.txt`](cli/Pen/BannedSymbols.txt) restricts APIs to their owners. Use `Proc` for processes and task waits, `HostEnv` for the environment and working directory, `Out` for console output, `Retry` for delays, and the supplied `TimeProvider` for the clock. Pass the recipe catalog from `Program`. The analyzer's owner exemptions live in `.editorconfig`. It doesn't cover test projects. `pen-proxy` has its own [`BannedSymbols.txt`](cli/Pen.Proxy/BannedSymbols.txt): its `Program` owns the console, the environment, and `TimeProvider.System`, and nothing in it starts processes, blocks on tasks, or sleeps.

- **Files:** one main top-level type per file, named after the type (small records and enums used with it may live alongside it), in a folder matching its namespace. A small type used only by one class may be nested in it.
- **Static or instance:** use static for stateless helpers (`EgressDomains.IsValidDomain`, `Out.Field`, `Native`, `Proc`) and instances for context or accumulated state.
- **Commands:** each subcommand is a sealed `…Command` class in `Pen.Commands`, as is run, pen's default command (`RunCommand`, which hands the session to `SessionRunner` in `Pen.Sessions`). Each gets its context and dependencies through its constructor and has one `Run(...)` returning the exit code. Code that needs the host, project, user config, and project config takes one `ProjectContext`.
- **Collected results:** a check or planner that collects results keeps them in its own fields and returns a result object, instead of taking lists to fill in. A step that runs inside a check may record into a collector its owner passes in, so what it did is kept if it stops part way (`ProtectedFileRestore` records into `CheckChanges` this way).
- **Dependencies:** whatever production code would otherwise get by default (`Answers`, `RecipeCatalog`, stdin) is passed explicitly, through constructors. No optional parameters as test seams.
- **Signatures:** at most about 5 parameters, or a parameter object. Records with more than 3 optional members use `init` properties instead of positional optionals. Return a result type rather than a tuple whenever the meaning of its parts isn't obvious.
- **Statements:** one statement per line, and an embedded statement goes on its own line. A multi-line body has braces. No one-line `try { } catch { }`, nested ternaries, or conditional collection spreads (`[.. (c ? new[] { … } : [])]`): use `if`, `yield`, or a list.
- **Line length:** at most 120 characters. Raw strings are exempt (help text, multi-line messages, scripts), as is, in `cli/Pen.IntegrationTests/` only, a line that holds nothing but one string literal (an integration check's description must stay one literal, and a few are longer than a line).
- **Method and property names:** methods are verbs (`FindUnapproved`, `SaveWith`), or `Is`/`Has`/`Try` predicates. Properties are nouns.
- **Local and parameter names:** words (`result`, `dindLock`). Single letters are fine only for short lambda parameters and loop indices.
- **Field names:** use `_camelCase` for private instance fields and `PascalCase` for constants and static readonly fields.
- **Doc comments:** use one plain sentence for `<summary>`. Add `<returns>` when null, false, or another result needs explanation. Put intent, security constraints, and platform quirks in `<remarks>` or a short inline comment.

## Messages and output

Everything Pen prints goes through `Out`, which sanitizes each part and then adds its own labels and colors. See [Output](docs/reference.md#output) for what users see.

- **Levels:** use `Out.Error` when something the user asked for didn't happen and the command exits non-zero. A command that fails partway prints one error per failure. Use `Out.Warning` when the request succeeded but carries a risk the user should act on or know about (a warning doesn't change the exit code by itself: `pen clean --stale` warns for each item it skips and exits 1 because a skip counts as a failure), and `Out.Note` for information only. There is one warning level: don't raise one's importance with capitals.
- **Labels:** `Out` adds `pen: error:`, `pen: warning:`, and `pen: `. Call sites and `PenException` messages never contain a label, and they don't repeat the command name (no `pen worktree add:` prefix). `Program` and `AgentRunner` label caught `PenException`s as errors.
- **Message parts:** each level method takes a headline, optional details, and an optional hint (`MessageParts` carries all three). Never build a message's headline, details, or hint with `\n`. In a listing, a newline in a `ListingSection` title starts another title line and a newline in a nested line continues it, which `FormatListing` splits and indents, so those may use `\n` for long Pen-written text. Details are indented 2 spaces, nested items 4. A hint is a next step and gets its own `hint:` line. Point at output "above" only when that output is guaranteed to come first. A `PenException` takes the same `details` and `hint`, which the top-level catch passes through. Rewrapping one with `PenException.WithHeadline` keeps them.
- **Streams:** data goes to stdout: tables through `Out.WriteTable`, grouped listings through `Out.WriteListing` (a `ListingSection` per group, a `ListingItem` per line), and plain values through `Out.WriteStdout`. Use `WriteListing(…, toStderr: true)` for a listing that precedes a prompt. Diagnostics, empty states, hints, and prompts (`Out.Confirm`) go to stderr. Renderers never embed escape codes, since `WriteStdout` strips them. Pass agent-supplied text through `Out.Field` so it can't forge a line or label. `Out.WriteRaw` is only for passing through output Pen didn't write, such as Docker's build lines.
- **Vocabulary:** refuse with the command's own verb: `not starting:` only for a session or its start-up, `refusing to run in X:` for the repo and directory guard, and `not signing:`, `refusing to clean:`, and so on elsewhere. Use `couldn't` for an attempt that failed and might succeed later and `can't` for a condition that retrying won't change. End advice with `try again` (`fix its permissions, then try again`). Write truncation as `… and N more`, with any reason in the surrounding sentence. Word Docker failures with `Docker.DescribeFailure` or `Docker.DescribeError`, which ask "is Docker running?" when the daemon can't be reached. For a read-only query (`daemonQuery: true`) they also ask on a failure that isn't a daemon refusal, such as empty or unrecognised stderr, and a refusal from a running daemon never asks. A skip that wraps a caught failure is a warning. A skip of an item with nothing to do is a note.
- **Help:** System.CommandLine renders help, which `DetailedHelpAction` rewrites through `HelpText`. Keep a command's description short, with the first line of its own help saying what it does, and put the rest in its longer help. The root help's commands list may wrap a longer description.
- **Tests:** formatting is pure. Test `OutputStyle.FormatMessage`, `FormatTable`, and `FormatListing` with `color: false` and `color: true`, and assert on a `PenException` with `MessageText.Text()`. Tests that capture `Console` run in the `LockAndProcessTests` collection. Color is off until `Program.Main` calls `Out.DetectTerminals`, so captured output has no escapes unless a test calls `Out.UseTerminals`.

## Build and update options

```sh
cli/install.sh                   # build and install for this machine
cli/install.sh --out DIR         # build only; leave the binary in DIR
cli/install.sh --container --out DIR  # build a Linux binary in a container, even on macOS
```

Every build also builds Pen's proxy image locally, for the host's architecture. `cli/install.sh` has Docker (BuildKit) build it from the repo root with `proxy/Dockerfile`, whose `proxy/Dockerfile.dockerignore` keeps the context to the files the image builds from. The Dockerfile's build stage compiles `pen-proxy` (glibc Native AOT) and `pen-mount` from source in a .NET SDK image, cross-compiling where the image's platform isn't the build's, so building `pen-proxy` needs no SDK on the host. `cli/install.sh` tags the image `pen-proxy:<version>-<commit>-<image ID>` and `pen-proxy:dev`, and bakes the first tag into the CLI, `--out` builds included. The image ID keeps a test build from retagging the image the installed pen runs, even from the same commit. `--proxy-image REF` skips the image and bakes `REF` instead.

Each rebuild leaves the previous build's `pen-proxy:<version>-<commit>-<image ID>` tag in Docker. `cli/install.sh` doesn't remove them, because it can't tell which one the installed pen or an `--out` binary still runs, and removing that tag would stop its sessions starting. List them with `docker image ls pen-proxy` and remove the ones no binary you keep runs with `docker image rm pen-proxy:<tag>`.

A plain `dotnet build` or `dotnet run` bakes in `pen-proxy:dev`, the image the latest `cli/install.sh` built. To bake another reference, pass `-p:PenProxyImage=REF`. Pen never pulls a reference without a `/`, such as `pen-proxy:dev`, because only a local build has one. It says to run `cli/install.sh` when that image is missing.

To run a different proxy image without rebuilding the CLI, set `PEN_PROXY_IMAGE` in the environment you start `pen` in. Pen reads it only from the host environment, never from `.pen/` or the user config. An empty value counts as unset, and a value that isn't an image reference is refused. `pen upgrade` makes sure the image is present and pulls it if needed.

Container builds target the host machine's architecture. To install on another machine, build there or copy a binary built for the same OS and architecture to its `~/.local/bin/pen`.

The first session builds `pen:latest` from the embedded files. Tool recipes build on that base in `pen-tools:<hash>` images. `pen upgrade` rebuilds the base with a new ID, then rebuilds configured tools and the current project's approved tools and Dockerfile. Other tool combinations rebuild on their next use. Logins and config persist.

To update a source installation, pull this repo and reinstall:

```sh
git pull
cli/install.sh
```

## Continuous integration

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs `dotnet build` and `dotnet test` on macOS and Linux, then `cli/install.sh` and the integration suite on Linux with rootful Docker and fish. The integration job records the proxy image's size in its summary and fails when it's over 15 MB compressed, about one and a half times its size today, so a distro or .NET runtime base, or debug symbols, can't slip in. Alongside, CI builds the proxy image for `linux/amd64` and `linux/arm64` on an x64 runner, as the release does, and runs the arm64 image on an arm64 runner with [`.github/scripts/check-proxy-image.sh`](.github/scripts/check-proxy-image.sh), so a change that breaks the cross-build or the arm64 image fails before a release. The CI integration run uses no agent credentials and leaves the slow checks disabled. Run macOS and rootless Docker integration tests locally as described above.

Pull requests skip the build, unit tests, integration tests, and proxy image build when every path in the PR diff, counting both paths of a rename, is under `docs/`, is `LICENSE`, or is Markdown outside `cli/`, `image/`, `proxy/`, `templates/`, and `tools/`. Those folders are excluded because the CLI embeds some of their Markdown. All other PRs, manual runs, and release runs use the full CI workflow. The `CI result` check reports the docs-only skip or the test outcomes.

A ruleset on `main` blocks direct pushes, force pushes, and deletion. It also requires a pull request with a passing `CI result` on a branch that is up to date with `main`. Because the merged tree is the tree CI tested, pushes to `main` don't run CI again. Admins can bypass these requirements, but only when merging a pull request. For a change that can't affect behavior but isn't covered by the docs-only skip, such as comment edits, put `[skip ci]` in the head commit's message so no run starts, then merge with the bypass.

## Releasing

Push a `vX.Y.Z` tag to make a release. Other pushes don't trigger releases.

1. Bump `<Version>` in `cli/Pen/Pen.csproj` and commit.
2. Tag and push: `git tag vX.Y.Z && git push origin main vX.Y.Z`.

Dependabot opens a monthly PR for the image digests in `proxy/Dockerfile`, busybox and the .NET SDK image its build stage runs in, and another for the workflows' Actions pins. The build stage builds with the SDK `cli/global.json` pins, so when you bump that past the SDK image's, move the image's digest in `proxy/Dockerfile` in the same change. The Ubuntu packages the proxy image takes its libraries and `setpriv` from aren't pinned, so each release picks up the latest fixes in the pinned SDK image's Ubuntu release.

[`.github/workflows/release.yml`](.github/workflows/release.yml) checks that the tag matches `<Version>` and runs CI. Once CI passes, the `Publish the proxy image` job builds the `linux/amd64` and `linux/arm64` image in one Buildx build on an x64 runner, from the repo root with `proxy/Dockerfile`, pushes it to `ghcr.io/<owner>/pen-proxy:X.Y.Z` and attests its build provenance in the registry. The Dockerfile's build stage runs on the runner's platform and cross-compiles the arm64 `pen-proxy` and `pen-mount`, and the final stage runs nothing, so no step is emulated. There's no `latest` tag, so prereleases push too and move nothing.

The image is public as soon as it's pushed, so if `build`, `release`, or `homebrew` then fails, an attested `X.Y.Z` image is left with no release. Re-running `proxy-image` pushes the tag again at a new digest and leaves the old digest untagged.

The workflow then builds Native AOT binaries for `osx-arm64`, `osx-x64`, `linux-x64`, and `linux-arm64` with `cli/install.sh --out DIR --proxy-image ghcr.io/<owner>/pen-proxy@sha256:<digest>`, building natively for each target. Every binary pins the pushed image by digest, so no leg builds the image, and the macOS legs need no Docker. Linux builds use the Azure Linux container to support glibc 2.34+. After checking each binary's architecture, `pen --version`, and the pinned reference, the Linux legs, one on each architecture, pull the image and run [`.github/scripts/check-proxy-image.sh`](.github/scripts/check-proxy-image.sh) on it. It starts the image with an empty `proxy.json` as an arbitrary user and checks that it runs with no capabilities and `no_new_privs`, and that stopping it exits 0. Before publishing, the `release` job checks that the image can be pulled without logging in, and fails if the package is still private: make it public as below, then re-run the failed jobs. The workflow then publishes `pen-X.Y.Z-<rid>.tar.gz` archives, `SHA256SUMS`, and build provenance attestations to a GitHub release. Its notes name the image's digest, followed by the generated notes.

For a stable release, it also renders the Homebrew formula with [`packaging/homebrew/render-formula.sh`](packaging/homebrew/render-formula.sh) and commits it to `Formula/pen.rb` in [`mmonteleone/homebrew-tap`](https://github.com/mmonteleone/homebrew-tap). Versions with a `-` suffix, such as `0.2.0-rc.1`, are published as prereleases without updating the tap.

Before the first release:

1. Create the `mmonteleone/homebrew-tap` repo with a default branch.
2. Create a fine-grained token with Contents read and write on that repo only.
3. In this repo's settings, add an environment named `release` and limit its deployments to `v*` tags. Store the token there as `HOMEBREW_TAP_TOKEN`.

On the first release, make the proxy image's package public, once, after `proxy-image` pushes it and before `release` runs, or re-run the failed `release` job after: a new GHCR package is private, and Pen pulls the image without logging in. Under the owner's **Packages**, open `pen-proxy`, then **Package settings**, **Change visibility**, **Public**. `release` fails until you do, so no pen is published that can't pull its proxy image. Check that `docker pull ghcr.io/<owner>/pen-proxy:X.Y.Z` works on a machine that isn't logged in to `ghcr.io`.

To verify a release's proxy image, take the reference from its notes:

```sh
docker buildx imagetools inspect ghcr.io/<owner>/pen-proxy@sha256:<digest>   # linux/amd64 and linux/arm64
gh attestation verify oci://ghcr.io/<owner>/pen-proxy@sha256:<digest> --repo <owner>/pen
```

Releases distribute the CLI and Pen's proxy image. The binary embeds the base image's Dockerfile and supporting files so Docker can build it on the user's machine, and pulls the proxy image it pins.

Binaries aren't signed with a Developer ID or notarized. Homebrew doesn't quarantine what it installs, but a binary downloaded in a browser needs `xattr -d com.apple.quarantine pen`.

When switching to Homebrew from a source installation, remove `~/.local/bin/pen` or put Homebrew earlier on your `PATH`. Config, sandbox homes (with their logins), and project volumes don't depend on the installation method.
