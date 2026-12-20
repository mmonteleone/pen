using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>The built-in tool recipes: each builds a small project through the proxy, with nothing blocked.</summary>
public sealed class ToolRecipeTests(ToolRecipeTests.Fixture fixture) : IClassFixture<ToolRecipeTests.Fixture>
{
    [Fact(DisplayName = "go: a module with dependencies builds and runs")]
    public void GoBuildsAndRuns()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        AssertHas(fixture.Go, "Hello Go");
    }

    [Fact(DisplayName = "...with the recipe's default, the newest Go 1.27")]
    public void GoDefaultIs127()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        AssertMatches(fixture.Go, @"^go version go1\.27(\.[0-9]+)? linux/");
    }

    [Fact(DisplayName = "...with nothing blocked")]
    public void GoHasNothingBlocked()
    {
        IntegrationEnvironment.SkipIfNestedUnless(fixture.Go.Output.Contains("Hello Go", StringComparison.Ordinal));

        AssertNothingBlocked(fixture.Go);
    }

    [Fact(DisplayName = "go: cgo is on, and a package that imports \"C\" passes go test -race")]
    public void GoCgoPassesRace()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        Assert.True(HasLine(fixture.Cgo, "cgo=1") && HasLine(fixture.Cgo, "race-ok"), fixture.Cgo.Describe());
    }

    [Fact(DisplayName = "rust: a crate with a dependency builds, runs and passes clippy and rustfmt")]
    public void RustBuildsAndRuns()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        AssertHas(fixture.Rust, "hello rust 42");
    }

    [Fact(DisplayName = "...and its build script compiles C++ with the cc crate")]
    public void RustBuildsCpp()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        Assert.True(
            HasLine(fixture.Rust, "hello rust 42 5") && fixture.Rust.HasLineStartingWith("GNU Make "),
            fixture.Rust.Describe());
    }

    [Fact(DisplayName = "...with rustup in the image and cargo's cache in the sandbox home")]
    public void RustupInImageCargoCacheInHome()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        var last = fixture.Rust.OutputLines.LastOrDefault(line => !line.StartsWith("pen:", StringComparison.Ordinal));

        Assert.True(
            HasLine(fixture.Rust, "RUSTUP_HOME=/usr/local/rustup CARGO_HOME=unset") && last == "1",
            fixture.Rust.Describe());
    }

    [Fact(DisplayName = "...with nothing blocked")]
    public void RustHasNothingBlocked()
    {
        IntegrationEnvironment.SkipIfNestedUnless(HasLine(fixture.Rust, "hello rust 42 5"));

        AssertNothingBlocked(fixture.Rust);
    }

    [Fact(DisplayName = "java: a Maven project with a dependency builds and runs")]
    public void JavaBuildsAndRuns()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        AssertHas(fixture.Java, "Hello java");
    }

    [Fact(DisplayName = "...with the recipe's default, JDK 21")]
    public void JavaDefaultIs21() => AssertMatches(fixture.Java, "^openjdk version \"21\\.");

    [Fact(DisplayName = "...with Java's user.home the sandbox home, even as rootless Docker's root")]
    public void JavaUserHomeIsTheSandboxHome() => AssertMatches(fixture.Java, @"^ +user\.home = /home/agent$");

    [Fact(DisplayName = "...with nothing blocked")]
    public void JavaHasNothingBlocked()
    {
        IntegrationEnvironment.SkipIfNestedUnless(fixture.Java.Output.Contains("Hello java", StringComparison.Ordinal));

        AssertNothingBlocked(fixture.Java);
    }

    [Fact(DisplayName = "codegraph: indexes a project and finds a symbol")]
    public void CodeGraphFindsASymbol() =>
        Assert.Multiple(() => AssertHas(fixture.CodeGraph, "greet"), () => AssertHas(fixture.CodeGraph, "a.ts:1"));

    [Fact(DisplayName = "...and git ignores its .codegraph/")]
    public void GitIgnoresCodeGraph() => AssertHas(fixture.CodeGraph, "!! cg/.codegraph/");

    [Fact(DisplayName = "...with nothing blocked")]
    public void CodeGraphHasNothingBlocked() => AssertNothingBlocked(fixture.CodeGraph);

    [Fact(DisplayName = "codegraph serve: a checkout with no index gets one in the background, no staging dir left")]
    public void CodeGraphServeIndexesTheProject() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "root: [.codegraph]"),
            () => AssertHasLine(fixture.AutoIndex, "root query: found"));

    [Fact(DisplayName = "...a workspace folder of clones gets one index at its root, finding a symbol in each clone")]
    public void CodeGraphServeIndexesAWorkspace() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "ws: [.codegraph]"),
            () => AssertHasLine(fixture.AutoIndex, "ws/a: []"),
            () => AssertHasLine(fixture.AutoIndex, "ws query: alpha found"),
            () => AssertHasLine(fixture.AutoIndex, "ws query: beta found"));

    [Fact(DisplayName = "...an index from an older extraction engine is rebuilt and swapped in")]
    public void CodeGraphServeRebuildsAStaleIndex() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "stale: reindex recommended"),
            () => AssertHasLine(fixture.AutoIndex, "stale: rebuilt"),
            () => AssertHasLine(fixture.AutoIndex, "stale: replaced"),
            () => AssertHasLine(fixture.AutoIndex, "stale: [.codegraph]"));

    [Fact(DisplayName = "...an empty .codegraph/ is rebuilt into a working index")]
    public void CodeGraphServeRebuildsAnEmptyIndex() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "empty: rebuilt"),
            () => AssertHasLine(fixture.AutoIndex, "empty query: found"),
            () => AssertHasLine(fixture.AutoIndex, "empty: [.codegraph]"));

    [Fact(DisplayName = "...a current index is left as it is")]
    public void CodeGraphServeLeavesACurrentIndex() => AssertHasLine(fixture.AutoIndex, "current: unchanged");

    [Fact(DisplayName = "...the build's output in /tmp is deleted once it's done")]
    public void CodeGraphServeLeavesNoOutputInTmp() => AssertHasLine(fixture.AutoIndex, "tmp: []");

    [Fact(DisplayName = "...a failed build's output is kept in /tmp/pen-codegraph/, and no build runs again there")]
    public void CodeGraphServeDoesNotRetryAFailedBuild() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "links failed: output kept"),
            () => AssertHasLine(fixture.AutoIndex, "links again: not built"),
            () => AssertHasLine(
                fixture.AutoIndex,
                "links again: [.codegraph-build-failed.log .codegraph-building.AAAAAA .codegraph-building.lock "
                + ".codegraph-old .codegraph-old.BBBBBB]"));

    [Fact(DisplayName = "...an index in a clone below the project dir is left alone, and none is built at the root")]
    public void CodeGraphServeLeavesANestedIndex() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "nested/clone: reindex recommended"),
            () => AssertHasLine(fixture.AutoIndex, "nested/clone: unchanged"),
            () => AssertHasLine(fixture.AutoIndex, "nested/clone: still stale"),
            () => AssertHasLine(fixture.AutoIndex, "nested/clone: [.codegraph]"),
            () => AssertHasLine(fixture.AutoIndex, "nested: [clone]"));

    [Fact(DisplayName = "...where exchange is refused, two renames swap in the rebuilt index")]
    public void CodeGraphServeFallsBackToTwoRenames() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "fallback: reindex recommended"),
            () => AssertHasLine(fixture.AutoIndex, "fallback: exchange refused"),
            () => AssertHasLine(fixture.AutoIndex, "fallback: rebuilt"),
            () => AssertHasLine(fixture.AutoIndex, "fallback: replaced"),
            () => AssertHasLine(fixture.AutoIndex, "fallback query: found"),
            () => AssertHasLine(fixture.AutoIndex, "fallback: [.codegraph]"));

    [Fact(DisplayName = "...a held lock on the project dir builds nothing")]
    public void CodeGraphServeHonoursTheLock() => AssertHasLine(fixture.AutoIndex, "held: []");

    [Fact(DisplayName = "...symlinks planted at the build's names are never written through")]
    public void CodeGraphServeWritesThroughNoSymlink() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "links failed: build failed"),
            () => AssertHasLine(fixture.AutoIndex, "links failed: targets unchanged"),
            () => AssertHasLine(fixture.AutoIndex, "links failed: still symlinks"),
            () => AssertHasLine(fixture.AutoIndex, "links built: targets unchanged"),
            () => AssertHasLine(fixture.AutoIndex, "links rebuilt: rebuilt"),
            () => AssertHasLine(fixture.AutoIndex, "links rebuilt: targets unchanged"),
            () => AssertHasLine(
                fixture.AutoIndex,
                "links: [.codegraph .codegraph-build-failed.log .codegraph-building.AAAAAA .codegraph-building.lock "
                + ".codegraph-old .codegraph-old.BBBBBB]"));

    [Fact(DisplayName = "...serve from a directory outside $PROJECT_DIR builds nothing, and leaves no job running")]
    public void CodeGraphServeOutsideTheProjectBuildsNothing() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "outside: nothing built"),
            () => AssertHasLine(fixture.AutoIndex, "outside: []"),
            () => AssertHasLine(fixture.AutoIndex, "elsewhere: []"),
            () => AssertHasLine(fixture.AutoIndex, "jobs: none left"));

    [Fact(DisplayName = "...Pen sets PEN_ENCLOSED=0 in a session no other encloses, so its project is indexed")]
    public void CodeGraphServeIndexesWhereNotEnclosed() =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, "env: PEN_ENCLOSED=0"),
            () => AssertHasLine(fixture.AutoIndex, "root: [.codegraph]"));

    [Theory(DisplayName = "...serve with PEN_ENCLOSED anything but 0 builds nothing")]
    [InlineData("enclosed")]
    [InlineData("unset")]
    public void CodeGraphServeWhereEnclosedBuildsNothing(string name) =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, $"{name}: nothing built"),
            () => AssertHasLine(fixture.AutoIndex, $"{name}: []"));

    [Theory(DisplayName = "...anything but a directory at .codegraph is left as it is, and nothing is built")]
    [InlineData("cgfile")]
    [InlineData("cgfifo")]
    [InlineData("cglink")]
    public void CodeGraphServeLeavesANonDirectoryIndex(string name) =>
        Assert.Multiple(
            () => AssertHasLine(fixture.AutoIndex, $"{name}: nothing built"),
            () => AssertHasLine(fixture.AutoIndex, $"{name}: [.codegraph]"));

    [Fact(DisplayName = "...the wrapper passes arguments through unchanged")]
    public void CodeGraphWrapperPassesArgumentsThrough() =>
        Assert.Multiple(
            () => AssertMatches(fixture.AutoIndex, @"^version=1\.[0-9]+\.[0-9]+$"),
            () => AssertHas(fixture.AutoIndex, "Search Results for \"a b $(echo hi)\":"));

    [Fact(DisplayName = "...the proxy's watcher moved nothing aside")]
    public void CodeGraphBuildsMoveNothingAside() =>
        Assert.True(fixture.AutoIndexMovedAside.Count == 0, string.Join('\n', fixture.AutoIndexMovedAside));

    [Theory(DisplayName = "...and git ignores what the build leaves beside the index")]
    [InlineData(".codegraph-building.AbC123/")]
    [InlineData(".codegraph-old.XyZ789/")]
    public void GitIgnoresCodeGraphBuildFiles(string name) => AssertHasLine(fixture.AutoIndex, $"!! ai/names/{name}");

    [Fact(DisplayName = "...with nothing blocked")]
    public void CodeGraphServeHasNothingBlocked() => AssertNothingBlocked(fixture.AutoIndex);

    private static bool HasLine(CommandResult result, string line) => result.OutputLines.Contains(line);

    private static bool Matches(CommandResult result, string pattern) =>
        Regex.IsMatch(result.Output, pattern, RegexOptions.Multiline);

    private static void AssertHas(CommandResult result, string text) =>
        Assert.True(result.Output.Contains(text, StringComparison.Ordinal), $"no \"{text}\"; {result.Describe()}");

    private static void AssertHasLine(CommandResult result, string line) =>
        Assert.True(HasLine(result, line), $"no line \"{line}\"; {result.Describe()}");

    private static void AssertMatches(CommandResult result, string pattern) =>
        Assert.True(Matches(result, pattern), $"no line matching {pattern}; {result.Describe()}");

    private static void AssertNothingBlocked(CommandResult result) =>
        Assert.True(
            result.OutputComplete && !result.Output.Contains("blocked:", StringComparison.Ordinal),
            result.Describe());

    /// <summary>Runs one session per recipe that builds a small project, stdout and stderr together; the user's
    /// config names no tools.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal CommandResult Go { get; private set; } = null!;

        internal CommandResult Cgo { get; private set; } = null!;

        internal CommandResult Rust { get; private set; } = null!;

        internal CommandResult Java { get; private set; } = null!;

        internal CommandResult CodeGraph { get; private set; } = null!;

        internal CommandResult AutoIndex { get; private set; } = null!;

        /// <summary>Gets the git-moved-aside and git-not-moved-aside events in the auto-index session's event
        /// log.</summary>
        internal IReadOnlyList<string> AutoIndexMovedAside { get; private set; } = [];

        protected override void Prepare()
        {
            Home.MakeToolFree();
            RunGo();
            RunRust();
            RunJava();
            RunCodeGraph();
            RunCodeGraphAutoIndex();
        }

        private CommandResult RunWithTool(string tool, string script) =>
            Cli.Run("--tool", tool, "run", "bash", "-c", script);

        private void Delete(string relative) => Files.DeleteTree(Path.Combine(Project.Dir, relative));

        private string WriteFile(string relative, string text)
        {
            var path = Path.Combine(Project.Dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        private void RunGo()
        {
            Go = RunWithTool("go", """
                mkdir -p gohi && cd gohi && go mod init example.com/hi >/dev/null 2>&1
                printf "package main\nimport (\"fmt\"; \"github.com/google/uuid\"; \"golang.org/x/text/cases\"; \"golang.org/x/text/language\")\nfunc main() { _ = uuid.New(); fmt.Println(cases.Title(language.English).String(\"hello go\")) }\n" >main.go
                go mod tidy && go build -o hi . && ./hi && go version
                """);
            Delete("gohi");

            // gcc (the base's, and the recipe's) keeps cgo on, which -race needs too.
            Cgo = RunWithTool("go", """
                mkdir -p gocgo && cd gocgo && go mod init example.com/cgo >/dev/null 2>&1 &&
                printf "package cgo\n\n// int twice(int x) { return 2 * x; }\nimport \"C\"\n\nfunc Twice(x int) int { return int(C.twice(C.int(x))) }\n" >cgo.go &&
                printf "package cgo\n\nimport \"testing\"\n\nfunc TestTwice(t *testing.T) {\n\tdone := make(chan int)\n\tgo func() { done <- Twice(21) }()\n\tif <-done != 42 {\n\t\tt.Fatal(\"twice\")\n\t}\n}\n" >cgo_test.go &&
                echo "cgo=$(go env CGO_ENABLED)" && go test -race . && echo race-ok
                """);
            Delete("gocgo");
        }

        private void RunRust()
        {
            Rust = RunWithTool("rust", """
                cargo new --quiet rshi && cd rshi && cargo add --quiet itoa@1 && cargo add --quiet --build cc@1 &&
                printf "#include <string>\nextern \"C\" int hi_len() { return std::string(\"hello\").size(); }\n" >hi.cpp &&
                printf "fn main() {\n    cc::Build::new().cpp(true).file(\"hi.cpp\").compile(\"hi\");\n}\n" >build.rs &&
                printf "unsafe extern \"C\" {\n    fn hi_len() -> i32;\n}\n\nfn main() {\n    let n = unsafe { hi_len() };\n    println!(\"hello rust {} {}\", itoa::Buffer::new().format(42), n);\n}\n" >src/main.rs &&
                cargo run --quiet && cargo clippy --quiet && cargo fmt --check && make --version | head -1 &&
                echo "RUSTUP_HOME=$RUSTUP_HOME CARGO_HOME=${CARGO_HOME-unset}" && ls ~/.cargo/registry/cache/*/ | grep -c "^itoa-"
                """);
            Delete("rshi");
        }

        /// <summary>Builds a Maven project, with Maven fetched as a wrapper would and a dependency from Maven
        /// Central, through the proxy the recipe tells Java about.</summary>
        private void RunJava()
        {
            WriteFile("jv/pom.xml", """
                <project xmlns="http://maven.apache.org/POM/4.0.0">
                  <modelVersion>4.0.0</modelVersion>
                  <groupId>hi</groupId><artifactId>hi</artifactId><version>1</version>
                  <properties><maven.compiler.release>21</maven.compiler.release><project.build.sourceEncoding>UTF-8</project.build.sourceEncoding></properties>
                  <dependencies><dependency><groupId>org.apache.commons</groupId><artifactId>commons-lang3</artifactId><version>3.17.0</version></dependency></dependencies>
                </project>

                """);
            WriteFile("jv/src/main/java/hi/Hi.java", """
                package hi;
                public class Hi { public static void main(String[] a) { System.out.println(org.apache.commons.lang3.StringUtils.capitalize("hello java")); } }

                """);
            Java = RunWithTool("java", """
                set -euo pipefail
                java -version
                java -XshowSettings:properties -version 2>&1 | grep -E "^ +user\.home = "
                work=$(mktemp -d)
                trap 'rm -rf -- "$work"' EXIT
                mvn=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.16/apache-maven-3.9.16-bin.tar.gz
                # Maven Central rate-limits shared CI addresses with 429s: back off for up to 5 minutes,
                # honoring Retry-After, before failing.
                curl -fsSL --retry 7 --retry-all-errors --retry-max-time 300 --max-time 60 -o "$work/maven.tar.gz" "$mvn"
                tar -xzf "$work/maven.tar.gz" -C "$work"
                cd jv
                "$work/apache-maven-3.9.16/bin/mvn" -B -q package
                java -cp "target/hi-1.jar:$HOME/.m2/repository/org/apache/commons/commons-lang3/3.17.0/commons-lang3-3.17.0.jar" hi.Hi
                """);
            Delete("jv");
        }

        private void RunCodeGraph()
        {
            WriteFile("cg/a.ts", """
                export function greet(name: string) { return helper(name); }
                function helper(n: string) { return "hi " + n; }

                """);
            CodeGraph = RunWithTool("codegraph", """
                cd cg && codegraph init . >/dev/null 2>&1 && codegraph query greet && git status --porcelain --ignored .
                """);
            Delete("cg");
        }

        /// <summary>Starts codegraph serve as an MCP client would, in a scratch project dir per case (each its own
        /// PROJECT_DIR, which is what the wrapper reads, so the background jobs run side by side), after the
        /// session's own project dir has been indexed. Serve exits at stdin's end; its job goes on. The cases that
        /// build are waited for, which also gives a wrongly started job in the others time to show.</summary>
        private void RunCodeGraphAutoIndex()
        {
            WriteFile("autoindexed.ts", "export function autoGreet(name: string) { return name; }\n");
            (string Clone, string Symbol)[] clones = [("a", "alpha"), ("b", "beta")];
            foreach (var (clone, symbol) in clones)
            {
                IntegrationGit.CreateRepo(Path.Combine(Project.Dir, "ws", clone), clone);
                WriteFile($"ws/{clone}/{symbol}.ts", $"export function {symbol}Fn(n: string) {{ return n; }}\n");
            }
            AutoIndex = RunWithTool("codegraph", """
                top=$PWD
                waitfor() { for _ in $(seq 180); do "$@" && return 0; sleep 0.5; done; return 1; }
                entries() { (cd "$1" && LC_ALL=C ls -dA .codegraph* 2>/dev/null | paste -sd " "); }
                report() { echo "$1: [$(entries "$2")]"; }
                # serve <project dir> <dir to run in> [env's options and VAR=value…]: as an MCP client starts it,
                # without the held lock.
                serve() { (cd "$2" && env "${@:3}" PROJECT_DIR="$1" codegraph serve --mcp </dev/null >/dev/null 2>&1 8>&-); }
                case_dir() { mkdir -p "$top/ai/$1" && echo "export function $1Fn(n: string) { return n; }" >"$top/ai/$1/$1.ts"; }
                current_version() { codegraph status --json "$1" | grep -qF '"reindexRecommended":false'; }
                make_stale() {
                  node -e 'new (require("node:sqlite").DatabaseSync)(process.argv[1]).prepare("update project_metadata set value = ? where key = ?").run("1", "indexed_with_extraction_version")' \
                    "$1/.codegraph/codegraph.db" 2>/dev/null
                  codegraph status --json "$1" | grep -qF '"reindexRecommended":true'
                }
                # A job's lock is free once it has ended.
                unlocked() { flock -n "$1" true; }
                # An mv that refuses to exchange, so the job falls back to two renames; it notes where.
                shim=/tmp/codegraph-shim
                mkdir -p "$shim" && printf '%s\n' '#!/bin/sh' \
                  'for a; do [ "$a" = --exchange ] && { echo "$PWD" >>/tmp/codegraph-shim/refused; exit 1; }; done' \
                  'exec /usr/bin/mv "$@"' >"$shim/mv" && chmod +x "$shim/mv"
                # A mktemp that notes each call, so a job that starts no build shows none.
                spy=/tmp/codegraph-spy
                mkdir -p "$spy" && printf '%s\n' '#!/bin/sh' 'echo "$*" >>/tmp/codegraph-spy/calls' \
                  'exec /usr/bin/mktemp "$@"' >"$spy/mktemp" && chmod +x "$spy/mktemp" && : >"$spy/calls"
                no_build() { ! grep -qF "$top/ai/$1/" "$spy/calls"; }
                # Files outside the links case's dir that its planted symlinks point at.
                targets() {
                  cat "$top/ai/targets/log" "$top/ai/targets/lock" "$top/ai/targets/old" "$top/ai/targets/building"
                  (cd "$top/ai/targets/olddir" && LC_ALL=C ls -A && cat f)
                }
                planted=(.codegraph-build-failed.log .codegraph-building.AAAAAA .codegraph-building.lock .codegraph-old
                  .codegraph-old.BBBBBB)
                links_are_symlinks() {
                  for n in "${planted[@]}"; do
                    [ -L "$top/ai/links/$n" ] || return 1
                  done
                }
                # A failed build's kept output, in the container's /tmp.
                failures() { (cd /tmp/pen-codegraph 2>/dev/null && LC_ALL=C ls -A | paste -sd " "); }
                failed() { [ -n "$(failures)" ]; }
                plant() {
                  ln -sfn "$top/ai/targets/log" "$top/ai/links/.codegraph-build-failed.log"
                  ln -sfn "$top/ai/targets/lock" "$top/ai/links/.codegraph-building.lock"
                  ln -sfn "$top/ai/targets/old" "$top/ai/links/.codegraph-old"
                  ln -sfn "$top/ai/targets/building" "$top/ai/links/.codegraph-building.AAAAAA"
                  ln -sfn "$top/ai/targets/olddir" "$top/ai/links/.codegraph-old.BBBBBB"
                }
                # No wrapper's job is left running: a walk that never ends would keep one.
                no_jobs() { ! grep -qsa 'codegraph-inde[x]' /proc/[0-9]*/cmdline; }

                echo "env: PEN_ENCLOSED=${PEN_ENCLOSED-unset}"
                echo "version=$(codegraph --version)"
                serve "$top" "$top"
                waitfor test -d "$top/.codegraph"
                report root "$top"
                codegraph query autoGreet | grep -q "autoindexed.ts:1" && echo "root query: found"
                codegraph query 'a b $(echo hi)' | grep -F 'Search Results'

                for c in stale current empty held fallback links nested outside names enclosed unset cgfile cgfifo \
                  cglink; do
                  case_dir "$c"
                done
                # A clone with its own index in the nested case's project dir, made stale.
                mkdir "$top/ai/nested/clone" && mv "$top/ai/nested/nested.ts" "$top/ai/nested/clone/"
                (cd "$top/ai/nested/clone" && CODEGRAPH_NO_DAEMON=1 codegraph init -y . >/dev/null 2>&1)
                make_stale "$top/ai/nested/clone" && echo "nested/clone: reindex recommended"
                nested_inode=$(stat -c %i "$top/ai/nested/clone/.codegraph")
                for c in stale current fallback; do (cd "$top/ai/$c" && CODEGRAPH_NO_DAEMON=1 codegraph init -y . >/dev/null 2>&1); done
                make_stale "$top/ai/stale" && echo "stale: reindex recommended"
                make_stale "$top/ai/fallback" && echo "fallback: reindex recommended"
                stale_inode=$(stat -c %i "$top/ai/stale/.codegraph")
                current_inode=$(stat -c %i "$top/ai/current/.codegraph")
                fallback_inode=$(stat -c %i "$top/ai/fallback/.codegraph")
                mkdir "$top/ai/empty/.codegraph"
                # Not directories at .codegraph: a file, a FIFO and a symlink to a file.
                echo index >"$top/ai/cgfile/.codegraph"
                mkfifo "$top/ai/cgfifo/.codegraph"
                echo target >"$top/ai/cglink.target" && ln -s "$top/ai/cglink.target" "$top/ai/cglink/.codegraph"
                exec 8<"$top/ai/held" && flock -n 8

                serve "$top/ws" "$top/ws/a"
                for c in stale current empty held; do serve "$top/ai/$c" "$top/ai/$c"; done
                serve "$top/ai/nested" "$top/ai/nested/clone"
                serve "$top/ai/fallback" "$top/ai/fallback" PATH="$shim:$PATH"
                # From a directory outside the project with no index on the way to /.
                mkdir -p /tmp/elsewhere
                serve "$top/ai/outside" /tmp/elsewhere PATH="$spy:$PATH"
                serve "$top/ai/enclosed" "$top/ai/enclosed" PATH="$spy:$PATH" PEN_ENCLOSED=1
                serve "$top/ai/unset" "$top/ai/unset" -u PEN_ENCLOSED PATH="$spy:$PATH"
                for c in cgfile cgfifo cglink; do serve "$top/ai/$c" "$top/ai/$c" PATH="$spy:$PATH"; done

                # A failed build (the launcher can't start in so little memory), a serve after it that builds
                # nothing, then (after the other cases) a build and a rebuild (through the two renames), each with
                # symlinks planted at the build's names. No other case fails, so the failure kept is this one's.
                mkdir "$top/ai/targets" "$top/ai/targets/olddir"
                for t in log lock old building olddir/f; do echo "$t target" >"$top/ai/targets/$t"; done
                before=$(targets)
                links="$top/ai/links"
                plant
                (ulimit -v 300000; serve "$links" "$links")
                waitfor failed && waitfor unlocked "$links" && [ ! -e "$links/.codegraph" ] &&
                  echo "links failed: build failed"
                kept=$(failures)
                [ "${kept/ /}" = "$kept" ] && grep -qF "codegraph init -y $links (" "/tmp/pen-codegraph/$kept" &&
                  echo "links failed: output kept"
                [ "$(targets)" = "$before" ] && echo "links failed: targets unchanged"
                links_are_symlinks && echo "links failed: still symlinks"
                serve "$links" "$links"

                waitfor test -d "$top/ws/.codegraph"
                waitfor current_version "$top/ai/stale" && echo "stale: rebuilt"
                waitfor current_version "$top/ai/empty" && echo "empty: rebuilt"
                waitfor current_version "$top/ai/fallback" && echo "fallback: rebuilt"
                for c in stale empty fallback links nested; do waitfor unlocked "$top/ai/$c"; done
                exec 8<&-

                [ ! -e "$links/.codegraph" ] && [ "$(failures)" = "$kept" ] && echo "links again: not built"
                report "links again" "$links"
                rm -f "/tmp/pen-codegraph/$kept"
                plant
                serve "$links" "$links"
                waitfor test -d "$links/.codegraph" && waitfor unlocked "$links"
                [ "$(targets)" = "$before" ] && echo "links built: targets unchanged"
                make_stale "$links"
                plant
                serve "$links" "$links" PATH="$shim:$PATH"
                waitfor current_version "$links" && waitfor unlocked "$links" && echo "links rebuilt: rebuilt"
                [ "$(targets)" = "$before" ] && echo "links rebuilt: targets unchanged"
                report links "$links"

                report ws "$top/ws"
                report ws/a "$top/ws/a"
                (cd "$top/ws" && codegraph query alphaFn | grep -Eq '^ +a/alpha\.ts:1' && echo "ws query: alpha found")
                (cd "$top/ws" && codegraph query betaFn | grep -Eq '^ +b/beta\.ts:1' && echo "ws query: beta found")
                report stale "$top/ai/stale"
                [ "$(stat -c %i "$top/ai/stale/.codegraph")" != "$stale_inode" ] && echo "stale: replaced"
                report empty "$top/ai/empty"
                (cd "$top/ai/empty" && codegraph query emptyFn | grep -q "empty.ts:1" && echo "empty query: found")
                [ "$(stat -c %i "$top/ai/current/.codegraph")" = "$current_inode" ] && echo "current: unchanged"
                grep -qx "$top/ai/fallback" "$shim/refused" && echo "fallback: exchange refused"
                [ "$(stat -c %i "$top/ai/fallback/.codegraph")" != "$fallback_inode" ] && echo "fallback: replaced"
                (cd "$top/ai/fallback" && codegraph query fallbackFn | grep -q "fallback.ts:1" && echo "fallback query: found")
                report fallback "$top/ai/fallback"
                report held "$top/ai/held"
                [ "$(stat -c %i "$top/ai/nested/clone/.codegraph")" = "$nested_inode" ] &&
                  echo "nested/clone: unchanged"
                codegraph status --json "$top/ai/nested/clone" | grep -qF '"reindexRecommended":true' &&
                  echo "nested/clone: still stale"
                report nested/clone "$top/ai/nested/clone"
                echo "nested: [$(cd "$top/ai/nested" && LC_ALL=C ls -A | grep -v '^nested\.ts$' | paste -sd " ")]"
                report outside "$top/ai/outside"
                report elsewhere /tmp/elsewhere
                for c in outside enclosed unset cgfile cgfifo cglink; do
                  waitfor unlocked "$top/ai/$c" && no_build "$c" && echo "$c: nothing built"
                done
                report enclosed "$top/ai/enclosed"
                report unset "$top/ai/unset"
                [ "$(cat "$top/ai/cgfile/.codegraph")" = index ] && report cgfile "$top/ai/cgfile"
                [ -p "$top/ai/cgfifo/.codegraph" ] && report cgfifo "$top/ai/cgfifo"
                [ "$(readlink "$top/ai/cglink/.codegraph")" = "$top/ai/cglink.target" ] &&
                  [ "$(cat "$top/ai/cglink.target")" = target ] && report cglink "$top/ai/cglink"

                waitfor unlocked "$top/ws"
                waitfor no_jobs && echo "jobs: none left"
                echo "tmp: [$(cd /tmp && LC_ALL=C ls -dA codegraph-build.* 2>/dev/null | paste -sd " ")]"
                echo "failures: [$(failures)]"
                cd "$top/ai/names" && mkdir .codegraph-building.AbC123 .codegraph-old.XyZ789 &&
                  touch .codegraph-building.AbC123/x .codegraph-old.XyZ789/x &&
                  git status --porcelain --ignored .
                """);
            AutoIndexMovedAside =
            [
                .. ProxyEventLog.ReadEvents(IntegrationProject.FindLastSession(RuntimeDir))
                    .Where(body => body.GetProperty("kind").GetString() is "git-moved-aside" or "git-not-moved-aside")
                    .Select(body => body.ToString()),
            ];
            foreach (var path in (string[])["ws", "ai", "autoindexed.ts", ".codegraph"])
                Delete(path);
        }
    }
}
