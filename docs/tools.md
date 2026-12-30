# Tools and agents

Every session includes Node LTS, npm, Python, pip, uv, Git, and C build tools. Choose an agent and any extra toolchains you need. Pen builds the image once for that combination and reuses it across projects.

- [Adding tools](#adding-tools)
- [Agents](#agents)
- [Node and Python](#node-and-python)
- Toolchain notes: [.NET](#net), [Go](#go), [Rust](#rust), [Java](#java), and [CodeGraph](#codegraph)

## Adding tools

```sh
pen tools                                   # list agents, tools and default versions
pen --tool go:1.27 claude                   # use the latest Go 1.27 patch release
pen --tool dotnet:8 --tool dotnet:10 codex  # pick versions
```

Use `name` for the default version or `name:version` to choose one. To use the same tools every time, add them to your [user or project config](configuration.md):

```toml
tools = ["go", "rust"]
```

Pen combines both config files with every `--tool` flag. It adds each tool's domains to the [session allowlist](network.md). When a project requests a new tool or version, Pen shows you those domains as part of the [approval request](configuration.md#approving-project-settings).

| Tool | Version format | Multiple versions together |
|---|---|---|
| `dotnet` | SDK major, `6` through `11` | Yes |
| `go` | Major and minor, such as `1.27` | No |
| `rust` | `stable`, a supported minor such as `1.85`, or a patch the recipe lists | Yes |
| `java` | JDK major, `8`, `11`, `17`, `21`, or `25` | Yes |
| `codegraph` | Major version `1` | No |

Versions are literal, so `go:1.27` works and `go:1.27.0` is refused. Run `pen tools` for the defaults in your build. The [recipes](../tools/) define the accepted versions and the domains each tool adds to the allowlist.

For software that isn't available as a tool, use a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).

## Agents

| Agent | Start a session |
|---|---|
| Claude Code | `pen claude` |
| Codex | `pen codex` |
| OpenCode | `pen opencode` |
| Pi | `pen pi` |

Pen installs the agent you name on the command line. Use `--tool` to pin a version, open a shell with the agent installed, or call it through another program.

```sh
pen --tool claude:2.1.300 claude
pen --tool claude run timeout 60 claude
pen --tool claude                    # open a shell with Claude installed
```

You can also pin an agent in `tools` in either config file. With the default version, `latest`, Pen installs the newest release available when it builds the image. Run [`pen upgrade`](reference.md#upgrading-and-cleaning-up) to refresh it.

Log in once per repo or [configure an API key](configuration.md#logins-and-api-keys). To share instructions, skills, and settings across repos, see [Sandbox home](sandbox-home.md#where-its-files-come-from).

OpenCode and Pi can reach Anthropic and OpenAI by default. Use `pen allow` for another provider's API domain.

## Node and Python

Use `npx` or project dependencies for Node packages. `npm install -g` can't write to the image's installation directory during a session.

For Python packages, use `uv sync` or a virtual environment from `uv venv` or `python3 -m venv`. The system Python is read-only. uv can download a project's Python version and cache it in the sandbox home.

For a different system Node or Python, use a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile). Put the new binary ahead of the base image's on `PATH`, or install it in place of the original.

## .NET

SDKs install in `/usr/share/dotnet`, with the newest release of each selected major version. The default is .NET 11. PowerShell (`pwsh`) is included at a version pinned by Pen.

Sandboxes share a NuGet package cache (`~/.cache/pen/nuget/packages` on the host) and lock directory (`NUGET_SCRATCH`), even without the .NET tool. Keep host tools out of [this shared cache](limitations.md#shared-caches) because any sandbox can change its contents.

Inside the sandbox, Pen mounts the cache at the path your host uses for `NUGET_PACKAGES`. This keeps paths in `obj/project.assets.json` usable on the host. Run a host restore if your own cache lacks the packages.

To reach an ASP.NET Core dev server from the host, see [dev servers](sessions.md#dev-servers).

<details>
<summary>SDK image defaults and environment variables</summary>

The tool follows the [Ubuntu .NET SDK image's defaults](https://github.com/dotnet/dotnet-docker/tree/main/src/sdk), including an optional `app` user and group with UID/GID `1654`, home `/home/app`, shell `/bin/sh`, and a locked password. Like the SDK image, the tools image defaults to `root`. A project Dockerfile can use `USER app` or `USER $APP_UID` for build steps, then switch back to `USER root` for Pen's entrypoint.

Pen sessions use the host's UID/GID and `/home/agent` as their home. When the host UID is `1654`, Pen reuses `app` with that home, `/bin/bash`, and the host's primary GID. SDK 10 and later also expose `dnx` on `PATH`.

Pen keeps telemetry disabled and omits `DOTNET_VERSION`, `ASPNET_VERSION`, and `DOTNET_SDK_VERSION`, since multiple SDK versions can coexist.

The tool sets these environment variables:

| Variable | Value |
|---|---|
| `APP_UID` | `1654` |
| `ASPNETCORE_HTTP_PORTS` | `8080` |
| `DOTNET_RUNNING_IN_CONTAINER` | `true` |
| `DOTNET_GENERATE_ASPNET_CERTIFICATE` | `false` |
| `DOTNET_USE_POLLING_FILE_WATCHER` | `true` |
| `VSTEST_ARTIFACTS_BASE_DIRECTORY` | `/tmp` |
| `NUGET_XMLDOC_MODE` | `skip` |
| `POWERSHELL_DISTRIBUTION_CHANNEL` | `PSDocker-DotnetSDK-Ubuntu-26.04` |
| `DOTNET_NOLOGO` | `1` |
| `DOTNET_CLI_TELEMETRY_OPTOUT` | `1` |

</details>

## Go

Go installs in `/usr/local/go` from the official tarball, with the newest patch release of the selected version. Ubuntu's `gcc` and `libc6-dev` are included, so cgo and `go test -race` work.

Pen allows access to Go's module proxy and checksum database. If a module requires a newer Go version, Go downloads the toolchain through the module proxy and caches it in the sandbox home.

The module proxy redirects toolchain and large module downloads to `storage.googleapis.com`. Selecting Go allows access to every bucket on that domain. See [network and credential limits](limitations.md#network-and-credentials).

`go install` puts commands in `~/go/bin`, which isn't on `PATH`. Run them by path or add that directory to `PATH` in your shell config.

## Rust

Toolchains install through rustup in `/usr/local/rustup`, with clippy, rustfmt, and Ubuntu's `build-essential` for linking and build scripts. The default toolchain is `stable` if selected, otherwise the newest installed version.

Use `--tool` or config to include any toolchain requested by `rust-toolchain.toml` in the image. Rust can't install another toolchain during a session.

Cargo's cache and installed commands go to `~/.cargo` in the sandbox home. Run installed commands by path, or add `~/.cargo/bin` to `PATH` in your shell config.

## Java

Ubuntu's headless JDKs install in `/usr/lib/jvm`. `java` and `javac` use the newest installed version. Maven and Gradle aren't installed, so use the project's wrappers (`mvnw`, `gradlew`).

Java ignores `HTTPS_PROXY`. Pen configures each JDK to use `proxy:3128` and sets `MAVEN_OPTS` for Maven. Dockerfile builds run outside the proxy, so a step that downloads with Java needs `JAVA_TOOL_OPTIONS="-Dhttp.proxyHost= -Dhttps.proxyHost="` to connect directly.

## CodeGraph

[CodeGraph](https://www.npmjs.com/package/@colbymchenry/codegraph) indexes a project's code and gives agents access to the index through an MCP server. To use it, add `tools = ["codegraph"]` to your user config, then register the server with your agent. Pen doesn't register it for you, and nothing is indexed until an agent starts the server.

**Claude Code.** Run this once in each repo:

```sh
pen claude mcp add --scope user codegraph -- codegraph serve --mcp
```

Claude saves the server in `.claude.json` in the repo's [sandbox home](sandbox-home.md), so the repo's worktrees share it. Pen doesn't copy that file between repos.

**Codex.** Create `~/.config/pen/home/.codex/config.toml`, which [every repo follows](sandbox-home.md#how-updates-reach-a-repo):

```toml
approval_policy = "never"
sandbox_mode = "danger-full-access"

[mcp_servers.codegraph]
command = "codegraph"
args = ["serve", "--mcp"]
env_vars = ["PROJECT_DIR", "PEN_ENCLOSED", "CODEGRAPH_TELEMETRY", "CODEGRAPH_NO_UPDATE_CHECK"]
```

This file replaces Pen's default, so it repeats the two settings at the top. Codex passes MCP servers only a few environment variables. The first two in `env_vars` tell Pen which project to index and whether it's safe to. The other two turn off CodeGraph's usage statistics and update check. If Codex has already changed its config in a repo, run `pen home reset .codex/config.toml` there to pick up yours.

### Indexing

The first time an agent starts the server in a project, Pen builds the index in the background. That takes a few seconds for a few hundred files and about a minute for several thousand. Until it's ready, CodeGraph answers "No CodeGraph project is loaded". The agent's next call after that gets results without a restart.

Pen also rebuilds an index that CodeGraph reports as out of date, for example after `pen upgrade` installs a newer version. The agent keeps getting results from the old index until the new one is ready.

- **Worktrees** each get their own index.
- **A folder of clones** gets one index at its root. If a clone has its own `.codegraph/` and the agent starts the server inside that clone, Pen leaves the clone's index alone and builds nothing at the root.
- **A project inside another session's project** isn't indexed. Leave CodeGraph out of the inner session, as [nested projects](limitations.md#nested-projects) explains.
- **A failed build** leaves its output in `/tmp/pen-codegraph/` in the container, where the agent can read it. Pen tries again in the next session.

Git in the sandbox ignores `.codegraph/` and the temporary build directories beside it. On the host, add `.codegraph*` to your global gitignore, such as `~/.config/git/ignore`, to keep them out of `git status`.
