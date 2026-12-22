# Contributing to Pen

For installation and everyday use, start with the [README](README.md#getting-started). Please follow the [code of conduct](CODE_OF_CONDUCT.md).

- **Code changes** — [Build and run unit tests](#development-setup), rebuild the CLI, then [run the affected integration tests](#test-a-change). Run the full suite for larger changes.
- **Tools and agents** — [Add a recipe](#add-a-tool-or-agent) and test it with rootful and rootless Docker.
- **Documentation** — [Check examples and links](#documentation). Edits outside embedded folders need no rebuild.

[Repository map](#where-to-make-changes) · [Code style](#code-style) · [Messages](#messages-and-output) · [Build options](#build-and-update-options) · [CI](#continuous-integration) · [Releasing](#releasing)

Commands run from the repo root unless shown otherwise.

## Development setup

Install Docker with Compose v2 and the .NET 11 SDK pinned in [`cli/global.json`](cli/global.json). Integration tests that use a terminal need Python 3. On macOS, also install Xcode command-line tools (`xcode-select --install`).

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

Integration tests need Docker and use the installed `pen`. To test a separate build, run `cli/install.sh --out DIR` and set `PEN=/absolute/path/to/pen` when running the suite. Rebuild after every change to [embedded files or the proxy](#where-to-make-changes).

```sh
cd cli
dotnet run --project Pen.IntegrationTests                                        # every class: the full suite
dotnet run --project Pen.IntegrationTests -- --filter-class "*CliDispatchTests"  # one class
dotnet run --project Pen.IntegrationTests -- --filter-method "*Symlink*"         # methods by name, in any class
```

Choose a filter after `--` to run just the affected classes.

| Change | Integration test classes |
|---|---|
| Tools | `ToolsImageTests`, `ToolRecipeTests` |
| Agents | The tool classes above, plus `AgentTests` |
| .NET | The tool classes above, plus `DotNetTests` |
| `image/` | `BaseImageTests`, `BaseRuntimeTests` |

See [`cli/Pen.IntegrationTests`](cli/Pen.IntegrationTests) for the other classes. Each class uses its own throwaway projects and, for config checks, a throwaway `HOME`, so classes run independently. The tests don't edit your existing `~/.config/pen`, though a first run may create it.

Filter checks by their descriptions with `--filter-display-name "refuses*"`, or use `--output detailed` to list each check as it passes.

### Unit tests and benchmarks

From `cli/`, you can also filter unit tests or run the CLI without installing it.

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

### Integration test options and platforms

- Set `INTEGRATION_SLOW=1` to include slow checks such as `pen upgrade`. Add `--filter-trait "Category=Slow"` to select only those checks.
- `CLAUDE_CODE_OAUTH_TOKEN` and `OPENAI_API_KEY` enable agent-prompt checks, which are skipped without them. The suite writes them only to a throwaway config file (mode 600) and removes it on exit.
- [`tests/pty-run.py`](tests/pty-run.py) runs commands on a real pseudo-terminal for signal and hangup checks. Its header lists the options.

Before merging, run the suite on macOS arm64 and Linux amd64, with both rootful and rootless Docker on Linux. macOS testing so far uses OrbStack, and the suite has also been run on Docker Desktop for Mac. On both, a rename on the host above a served repo can take the agent's mounts away, as [limitations](docs/limitations.md#git-during-and-after-a-session) says, so tests of a host rename accept either outcome. Results from other engines are welcome.

### Run the tests in a Pen session

Run `pen` or `pen claude` at the repo root and approve the Docker and `dotnet:11` requests from `.pen/config.toml`. Use a build that [shares temporary directories with Docker](https://github.com/mmonteleone/pen/pull/15). Without Docker the integration suite stops immediately. As with any [Docker-in-Docker session](docs/sessions.md#docker-in-docker), keep host Git out of the repo while it runs.

Inside the sandbox, build the binary under test and point `PEN` at it. The sandbox doesn't have `pen` on `PATH`.

```sh
out=$(mktemp -d)
cli/install.sh --container --out "$out"
cd cli
PEN="$out/pen" dotnet run --project Pen.IntegrationTests
```

The default allowlist and `dotnet:11` cover the proxy build's dependencies from Docker Hub, `mcr.microsoft.com`, Ubuntu's archive, security and ports mirrors, and NuGet. With `--proxy-image REF`, the installer skips the proxy build and the session's Docker must be able to pull `REF`.

The harness creates a temporary `HOME` under `/tmp` because Docker sees only the project, `/tmp`, and `/var/tmp`. It reports the location and removes it at exit.

Run the suite on the host as well, especially for changes to networking, ports, tools, agents, Docker-in-Docker, or the base image. Nested sessions skip several checks.

- Their proxy has no route to the internet.
- They publish ports on the session's Docker daemon, outside the agent's container.
- The image's Git may be too old for features such as hooks named in config (Git 2.54+). This also affects unit tests.

## Where to make changes

| Path | Purpose |
|---|---|
| `cli/Pen/` | Host CLI (.NET 11, Native AOT) |
| `cli/Pen.Tests/` | Unit tests (xunit v3 on Microsoft.Testing.Platform) |
| `cli/Pen.IntegrationTests/` | Integration tests against the installed `pen` (xunit v3, run with `dotnet run`) |
| `cli/Pen.TestSupport/` | Helpers the test projects share (`TempDir`, `Git`) |
| `cli/Pen.Proxy/` | `pen-proxy`, the service in Pen's proxy container (.NET 11, Linux Native AOT) |
| `cli/Pen.Proxy.Tests/` | `pen-proxy`'s unit and service tests (xunit v3 on Microsoft.Testing.Platform) |
| `cli/Pen.Proxy.Benchmarks/` | `pen-proxy`'s benchmarks (BenchmarkDotNet, run by hand) |
| `cli/Pen.Shared/` | Pure code the CLI and `pen-proxy` both use, with no I/O (its tests are in `cli/Pen.Tests/`) |
| `compose.yaml` | Agent, proxy, and optional Docker-in-Docker services |
| `image/` | Base image and entrypoint |
| `proxy/` | The default domain allowlist (embedded in the CLI), and Pen's proxy image (`Dockerfile`, `start.sh`) |
| `templates/` | Initial user and project config, the paths `pen init` suggests protecting (`project/protect.txt`), the agent files every sandbox home starts with (`home-defaults/`), and the template of the default Git identity (`defaults/.gitconfig`) |
| `tools/` | Tool and agent recipes: `tools/<name>/tool.toml`, `install.sh` and any files it installs |
| `tests/` | Helpers for the integration tests (`pty-run.py`) |
| `docs/` | User guides and references, linked from the README, and notes for people and agents working on Pen (`internals/`) |

Rebuild with `cli/install.sh` when you change the CLI or either set of inputs below. The installed binary doesn't read this checkout.

- **Embedded in the CLI** — `compose.yaml`, `image/`, `proxy/allowlist.txt`, `templates/`, and `tools/`. Changing `image/` triggers a base image rebuild on the next session.
- **Built into the proxy image** — the rest of `proxy/`, `cli/Pen.Proxy/`, and `cli/Pen.Shared/`. See [build options](#build-and-update-options).

See [Entry points](docs/internals/entry-points.md) for command dispatch, configuration approval, session locking, and host Git safeguards.

Keep code AOT/trim-safe: use source-generated serialization rather than reflection-based APIs. Native calls belong in `Native.cs`. Tests access internals through `InternalsVisibleTo` and share the `TempDir` and `Git` helpers in `Pen.TestSupport`.

### Add a tool or agent

Create `tools/<name>/` with `tool.toml` and `install.sh`:

- `tool.toml` defines the default and accepted versions, allowed domains, and environment variables.
- `install.sh` receives versions as separate arguments and runs as root during the image build. Recipes must work independently.

A recipe may also carry other flat files beside `install.sh`, such as a config file or a wrapper script to install. Name them with lowercase letters, digits, dots, dashes and underscores, starting with a letter or digit, and keep them out of subdirectories. They must be UTF-8 text files, since Pen loads them as text and doesn't support binary files. During the install, `install.sh` finds each at `/pen-recipe/<file>`, read-only, and installs what it needs with the owner and mode it needs. Each file's name and content are part of the tools image's tag, so editing, adding or removing one rebuilds the image on next use.

Rebuild the CLI and try `pen --tool <name>`. Set `kind = "agent"` for an agent: `pen tools` lists it separately, and `pen <name>` selects it automatically. Set `hidden = true` for test-only recipes such as `pen-test` and `pen-test-b`.

For npm-distributed agents, use `/opt/pen/lib/npm-agent.sh`. It installs with the base image's Node into `/opt/pen/<command>`, then links a native binary or wraps a JavaScript entry in `/usr/local/bin`. It also enforces the oldest supported release and verifies pinned versions. See the [helper's header](image/npm-agent.sh) for flags and the existing agent recipes for examples.

Keep agent-specific setup, including auto-update switches and managed config, in the recipe (its `install.sh` or a file it installs). Changing the shared helper rebuilds the base and reinstalls all agents on next use.

Update the [tools reference](docs/tools.md) and run the relevant integration classes under rootful and rootless Docker.

### Documentation

Keep the README focused on why developers would use Pen, what it sets up, and how to start a session. Put detailed workflows and reference material in the relevant guide under `docs/`. Add common errors and fixes to [Troubleshooting](docs/troubleshooting.md).

- Check examples against the CLI, verify relative links and heading anchors, and reread each edited page in full.
- To update the README diagram, edit [the generator](docs/assets/how-it-works.py) and run it to redraw both SVGs.
- Keep CLI messages and template comments self-contained. The binary ships without the docs, so avoid naming doc files in code, messages, or templates. Point readers to `pen <command> --help` for details. Config templates may link to the project's home page.

Docs-only edits outside the embedded folders don't need a CLI rebuild.

## Code style

Use the C# conventions in [AGENTS.md](AGENTS.md#c-engineering-guidelines), and for `pen-proxy` also [its own](docs/internals/pen-proxy.md). The rules below apply to `cli/Pen/`, `cli/Pen.IntegrationTests/`, `cli/Pen.TestSupport/`, `cli/Pen.Shared/`, and the `cli/Pen.Proxy*` projects. Unit tests in `cli/Pen.Tests/` have looser formatting rules.

The build enforces formatting and style through [`.editorconfig`](.editorconfig) and treats warnings as errors. `SourceStyleTests` also checks line length, restricts native imports to `Platform/Native.cs`, and keeps `RepoGuard` from calling `HostGit` or `Proc`.

In the host CLI, [`BannedSymbols.txt`](cli/Pen/BannedSymbols.txt) restricts APIs to their owners. Use `Proc` for processes and task waits, `HostEnv` for the environment and working directory, `Out` for console output, `Retry` for delays, and the supplied `TimeProvider` for the clock. Pass the recipe catalog from `Program`. The analyzer's owner exemptions live in `.editorconfig`. It doesn't cover test projects. `pen-proxy` has its own [`BannedSymbols.txt`](cli/Pen.Proxy/BannedSymbols.txt): its `Program` owns the console, the environment, and `TimeProvider.System`, and nothing in it starts processes, blocks on tasks, or sleeps.

- **Files:** one main top-level type per file, named after the type (small records and enums used with it may live alongside it), in a folder matching its namespace. A small type used only by one class may be nested in it.
- **Static or instance:** use static for stateless helpers (`EgressDomains.IsValidDomain`, `Out.Field`, `Native`, `Proc`) and instances for context or accumulated state.
- **Commands:** each subcommand is a sealed `…Command` class in `Pen.Commands`, as is `run`, Pen's default command (`RunCommand`, which hands the session to `SessionRunner` in `Pen.Sessions`). Each gets its context and dependencies through its constructor and has one `Run(...)` returning the exit code. Code that needs the host, project, user config, and project config takes one `ProjectContext`.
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

### Choose a message level

| Method | Use it when |
|---|---|
| `Out.Error` | The command failed and exits nonzero. Report each failure if it stopped partway. |
| `Out.Warning` | The user should know about a risk, or Pen skipped an item because of a caught failure. |
| `Out.Note` | You're providing information, including a skip because there was nothing to do. |

A warning alone doesn't change the exit code. For example, `pen clean --stale` warns about each skipped item and exits 1 because a skip counts as a failure. Use the same capitalization for all warnings.

`Out` adds `pen: error:`, `pen: warning:`, or `pen: `, and `Out.Ask` adds `pen: ask:` for a question the user answers with a typed line. Leave labels and command prefixes out of messages. `Program` and `AgentRunner` report caught `PenException` instances as errors.

### Write the message

Pass a headline, optional details, and an optional hint separately. `MessageParts` carries all three. `PenException` accepts the same details and hint, and `PenException.WithHeadline` preserves them.

- Keep newlines out of each part. Pen indents details two spaces, a question's (`Out.Ask`) one, and nested items four. A next step gets its own `hint:` line. Refer to output "above" only if it always appears first.
- Use the command's verb for refusals. Reserve `not starting:` for sessions, `refusing to run in X:` for the directory guard, and use phrases such as `not signing:` or `refusing to clean:` elsewhere.
- Use `couldn't` for an attempt that might succeed later and `can't` for conditions a retry won't change. End retry advice with `try again`, as in `fix its permissions, then try again`.
- Write truncation as `… and N more`. Explain why in the surrounding sentence.

Use `Docker.DescribeFailure` or `Docker.DescribeError` for Docker errors. They ask "is Docker running?" if the daemon is unreachable. For read-only queries (`daemonQuery: true`), they also ask on ambiguous failures such as empty or unrecognized stderr. A refusal from a running daemon never triggers that question.

### Choose the stream

Use `Out.WriteTable`, `Out.WriteListing`, and `Out.WriteStdout` for data on stdout. Diagnostics, empty states, hints, and prompts (`Out.Confirm`) go to stderr. Use `WriteListing(…, toStderr: true)` for a listing before a prompt.

Group listings by `ListingSection` with one `ListingItem` per line. For long Pen-written text, `FormatListing` splits and indents `\n` in titles and nested lines. In a title it starts another title line. In a nested line it continues the item.

Pass agent-supplied text through `Out.Field` so it can't forge a line or label. Keep escape codes out of renderers because `WriteStdout` strips them. Reserve `Out.WriteRaw` for output from other programs, such as Docker's build logs.

### Help and tests

- **Help:** System.CommandLine renders help, which `DetailedHelpAction` rewrites through `HelpText`. Keep a command's description short, with the first line of its own help saying what it does, and put the rest in its longer help. The root help's commands list may wrap a longer description.
- **Tests:** formatting is pure. Test `OutputStyle.FormatMessage`, `FormatTable`, and `FormatListing` with `color: false` and `color: true`, and assert on a `PenException` with `MessageText.Text()`. Tests that capture `Console` run in the `LockAndProcessTests` collection. Color is off until `Program.Main` calls `Out.DetectTerminals`, so captured output has no escapes unless a test calls `Out.UseTerminals`.

## Build and update options

```sh
cli/install.sh                   # build and install for this machine
cli/install.sh --out DIR         # build only; leave the binary in DIR
cli/install.sh --container --out DIR  # build a Linux binary in a container, even on macOS
```

### Proxy image

By default, `cli/install.sh` uses Docker BuildKit to build the proxy locally for your architecture. It tags the result `pen-proxy:dev` and `pen-proxy:<version>-<commit>-<image ID>`. The CLI uses the second tag, even for `--out` builds. The image ID keeps a test build from replacing the image your installed CLI uses.

Each rebuild leaves older tags in Docker. Use `docker image ls pen-proxy` to list them. Remove a tag with `docker image rm pen-proxy:<tag>` only when no installed or test binary still uses it. Without its tag, that binary can't start sessions.

The build uses `proxy/Dockerfile` from the repo root. `proxy/Dockerfile.dockerignore` limits the context. The SDK stage compiles `pen-proxy` (glibc Native AOT) and `pen-mount`, cross-compiling when needed. You don't need a host SDK to build the proxy. Pass `--proxy-image REF` to skip the build and pin an existing image.

A plain `dotnet build` or `dotnet run` bakes in `pen-proxy:dev`, the image the latest `cli/install.sh` built. To bake another reference, pass `-p:PenProxyImage=REF`. Pen never pulls a reference without a `/`, such as `pen-proxy:dev`, because only a local build has one. It says to run `cli/install.sh` when that image is missing.

To run a different proxy image without rebuilding the CLI, set `PEN_PROXY_IMAGE` in the environment you start `pen` in. Pen reads it only from the host environment, never from `.pen/` or the user config. An empty value counts as unset, and a value that isn't an image reference is refused. `pen upgrade` makes sure the image is present and pulls it if needed.

### Installing and updating

Container builds target the host machine's architecture. To install on another machine, build there or copy a binary built for the same OS and architecture to its `~/.local/bin/pen`.

The first session builds `pen:latest` from the embedded files. Tool recipes build on that base in `pen-tools:<hash>` images. `pen upgrade` rebuilds the base with a new ID, then rebuilds configured tools and the current project's approved tools and Dockerfile. Other tool combinations rebuild on their next use. Logins and config persist.

To update a source installation, pull this repo and reinstall:

```sh
git pull
cli/install.sh
```

## Continuous integration

[CI](.github/workflows/ci.yml) runs these checks before merging.

- Build and run unit tests on macOS and Linux.
- Install Pen and run integration tests on Linux with rootful Docker and fish, without agent credentials or slow checks. Run macOS and rootless Docker integration tests locally.
- Record the compressed proxy image size and fail above 15 MB to catch accidental additions such as debug symbols or a runtime base.
- Build `linux/amd64` and `linux/arm64` proxy images on x64, then [check the arm64 image](.github/scripts/check-proxy-image.sh) on an arm64 runner.

Pull requests skip the build, unit tests, integration tests, and proxy image build when every path in the PR diff, counting both paths of a rename, is under `docs/` or `site/`, is `.github/workflows/site.yml` or `LICENSE`, or is Markdown outside `cli/`, `image/`, `proxy/`, `templates/`, and `tools/`. Those folders are excluded because the CLI embeds some of their Markdown. Edits confined to the `changes` job in `.github/workflows/ci.yml` also qualify for this skip. All other PRs, manual runs, and release runs use the full CI workflow. The `CI result` check reports the skip for docs and site changes or the test outcomes.

A ruleset on `main` blocks direct pushes, force pushes, and deletion. It also requires a pull request with a passing `CI result` on a branch that is up to date with `main`. Because the merged tree is the tree CI tested, pushes to `main` don't run CI again. Admins can bypass these requirements, but only when merging a pull request. For a change that can't affect behavior but isn't covered by the skip for docs and site changes, such as comment edits, put `[skip ci]` in the head commit's message so no run starts, then merge with the bypass.

## Releasing

1. Bump `<Version>` in `cli/Pen/Pen.csproj` and merge the change into `main`.
2. From the updated `main`, run `git tag vX.Y.Z && git push origin vX.Y.Z`. Only version tags trigger [the release workflow](.github/workflows/release.yml).
3. [Verify the published proxy image](#verify-the-proxy-image) using the digest in the release notes.

Versions with a `-` suffix, such as `0.2.0-rc.1`, publish as prereleases and leave the Homebrew tap unchanged. For the first release, [prepare the tap and registry](#first-release-setup).

### Build dependencies

Dependabot opens monthly PRs for the BusyBox and .NET SDK image digests in `proxy/Dockerfile` and for workflow Action pins. When `cli/global.json` moves beyond the SDK in the build image, update the Dockerfile digest in the same change. The Ubuntu libraries and `setpriv` come from unpinned packages, so each release picks up fixes for that Ubuntu release.

### What the workflow publishes

The workflow checks that the tag matches `<Version>` and runs CI. After CI passes, it publishes in stages.

1. **Proxy image.** Buildx builds `linux/amd64` and `linux/arm64` together on x64 with `proxy/Dockerfile` from the repo root. The SDK stage cross-compiles `pen-proxy` and `pen-mount` for arm64. The final stage runs no commands, so neither build needs emulation. The workflow pushes `ghcr.io/<owner>/pen-proxy:X.Y.Z` and its provenance attestation. There's no `latest` tag.
2. **Native AOT binaries.** Each target (`osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`) builds natively with `cli/install.sh --out DIR --proxy-image ghcr.io/<owner>/pen-proxy@sha256:<digest>`. All binaries pin the same image. The macOS builds need no Docker. Linux builds use Azure Linux for glibc 2.34+.
3. **Verification.** Each job checks the architecture, `pen --version`, and pinned reference. Both Linux jobs pull the image and [test it](.github/scripts/check-proxy-image.sh) as an arbitrary user with an empty `proxy.json`. The test checks for zero capabilities, `no_new_privs`, and exit status 0 on stop.
4. **GitHub release.** Once an anonymous image pull succeeds, the workflow publishes `pen-X.Y.Z-<rid>.tar.gz` archives, `SHA256SUMS`, and build provenance attestations. The notes start with the image digest.

For a stable release, the workflow also renders the Homebrew formula with [`packaging/homebrew/render-formula.sh`](packaging/homebrew/render-formula.sh) and commits it to `Formula/pen.rb` in [`mmonteleone/homebrew-tap`](https://github.com/mmonteleone/homebrew-tap).

If a later job fails, the published proxy image can remain without a matching release. Re-running `proxy-image` pushes the same tag at a new digest and leaves the old digest untagged.

### First release setup

Before pushing the tag, set up Homebrew publishing.

1. Create the `mmonteleone/homebrew-tap` repo with a default branch.
2. Create a fine-grained token with Contents read and write on that repo only.
3. In this repo's settings, add an environment named `release` and limit its deployments to `v*` tags. Store the token there as `HOMEBREW_TAP_TOKEN`.

After `proxy-image` first pushes the package, open **Packages → pen-proxy → Package settings → Change visibility → Public** under the owner's account. GHCR creates private packages by default. Verify `docker pull ghcr.io/<owner>/pen-proxy:X.Y.Z` works without logging in. If `release` already failed its anonymous pull check, rerun the failed jobs.

### Verify the proxy image

Use the digest from the release notes.

```sh
docker buildx imagetools inspect ghcr.io/<owner>/pen-proxy@sha256:<digest>   # linux/amd64 and linux/arm64
gh attestation verify oci://ghcr.io/<owner>/pen-proxy@sha256:<digest> --repo <owner>/pen
```

### Installation notes for releases

Releases distribute the CLI and Pen's proxy image. The binary embeds the base image's Dockerfile and supporting files so Docker can build it on the user's machine, and pulls the proxy image it pins.

Binaries aren't signed with a Developer ID or notarized. Homebrew doesn't quarantine what it installs, but a binary downloaded in a browser needs `xattr -d com.apple.quarantine pen`.

When switching to Homebrew from a source installation, remove `~/.local/bin/pen` or put Homebrew earlier on your `PATH`. Config, sandbox homes (with their logins), and project volumes don't depend on the installation method.
