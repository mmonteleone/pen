namespace Pen.Tests;

/// <summary>
/// Approvals carried over from one other directory of the repo: only for exactly what's asked, from one store at a
/// time, and never into a combination no single store approved.
/// </summary>
[Collection(nameof(LockAndProcessTests))] // they start git, which briefly holds others' flocks through fork
public class TrustInheritanceTests
{
    private const string Hex1 = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string Hex2 = "2222222222222222222222222222222222222222222222222222222222222222";

    private const string Everything =
        "allow = [\"a.example\", \"*\"]\ntools = [\"pen-test:1\"]\ndocker = true\ngithub_owner = \"other\"\n";

    private const string Dockerfile = "FROM pen:latest\nRUN true\n";

    private const string Refusal = "not starting without a terminal";

    private sealed class Fixture : IDisposable
    {
        public readonly TempDir T = new();
        public readonly HostEnv Host;
        public readonly Project Main;

        public Fixture()
        {
            Host = T.Host();
            var repo = Git.Repo(T.Sub("repo"));
            Git.Run(repo, "remote", "add", "origin", "https://github.com/acme/repo.git");
            Main = Project.Resolve(repo, Host);
            ProjectRuntime.EnsureRuntimeDir(Host, Main);
        }

        public string RuntimeDir => Host.GetRuntimeDir(Main.Key);

        /// <summary>Adds a linked worktree at <paramref name="name"/> in the temp directory.</summary>
        public Project Worktree(string name)
        {
            var dir = Path.Combine(T.Path, name);
            Git.Run(Main.Dir, "worktree", "add", "-q", dir, "-b", name);
            var worktree = Project.Resolve(dir, Host);
            Assert.Equal(Main.Key, worktree.Key);
            return worktree;
        }

        /// <summary>Writes <paramref name="project"/>'s .pen/: its config, and a Dockerfile unless null.</summary>
        public static void WritePen(Project project, string toml, string? dockerfile = null)
        {
            Directory.CreateDirectory(project.PenDir);
            File.WriteAllText(project.ProjectConfigPath, toml);
            var path = Path.Combine(project.PenDir, "Dockerfile");
            if (dockerfile is not null)
                File.WriteAllText(path, dockerfile);
            else
                File.Delete(path);
        }

        public TrustGate Gate(Project project, Answers answers) =>
            new(Context(project), answers, RecipeCatalog.Embedded, TimeProvider.System);

        public TrustCommand Command(Project project, Answers answers) =>
            new(Context(project), answers, RecipeCatalog.Embedded, TimeProvider.System);

        private ProjectContext Context(Project project) =>
            new(Host, project, UserConfiguration.Empty,
                ConfigLoader.LoadProject(project.PenDir, ".pen", RecipeCatalog.Embedded));

        public TrustStore Store(Project project) => TrustStore.For(Host, project);

        public TrustRequest Requested(Project project) => Gate(project, NoTerminal).FindUnapproved(Store(project), []);

        /// <summary>Approves everything <paramref name="project"/>'s .pen/ asks for now, in its own store.</summary>
        public void Approve(Project project) => Store(project).Approve(Requested(project));

        public string StorePath(Project project) => TrustStore.GetPath(RuntimeDir, project.Dir);

        public void Dispose() => T.Dispose();
    }

    /// <summary>A terminal whose user answers once <paramref name="meanwhile"/> has run, as another Pen would.</summary>
    private sealed class AnsweringAfter(Action meanwhile, string answer) : TextReader
    {
        public override string ReadLine()
        {
            meanwhile();
            return answer;
        }
    }

    private static Answers AfterMeanwhile(Action meanwhile, string answer = "y") =>
        new(new AnsweringAfter(meanwhile, answer), IsTerminal: true);

    private static Answers NoTerminal => new(new StringReader("y\n"), IsTerminal: false);
    private static Answers Saying(string answer) => new(new StringReader(answer + "\n"), IsTerminal: true);

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }

    private static string CapturingStdout(Action action)
    {
        var stdout = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try { action(); }
        finally { Console.SetOut(stdout); }
        return captured.ToString();
    }

    private static string RefusalOf(Fixture f, Project project) =>
        Assert.Throws<PenException>(() => f.Gate(project, NoTerminal).RequireForSession([])).Text();

    [Fact]
    public void IdenticalSettings_StartANoninteractiveSessionWithoutAsking_AndAreCopiedIntoTheWorktreesOwnStore()
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, Everything, Dockerfile);
        f.Approve(f.Main);
        var mainStore = File.ReadAllText(f.StorePath(f.Main));
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, Everything, Dockerfile);
        Assert.False(f.Requested(wt).IsEmpty);

        TrustStore? store = null;
        var said = CapturingStderr(() => store = f.Gate(wt, NoTerminal).RequireForSession([]));

        Assert.Equal($"pen: approved in {f.Main.Dir}: allow *, .pen/Dockerfile, docker = true, github_owner = other, "
            + "tool pen-test:1, allow a.example\n", said);
        Assert.True(f.Requested(wt).IsEmpty);
        Assert.Equal(wt.Dir, store!.Dir);
        Assert.True(store.Docker);
        Assert.Equal(mainStore.Replace("dir " + f.Main.Dir, "dir " + wt.Dir), File.ReadAllText(f.StorePath(wt)));
        Assert.Equal(mainStore, File.ReadAllText(f.StorePath(f.Main)));
        Assert.Empty(Directory.GetDirectories(f.RuntimeDir, "layer-*-review-*"));
    }

    [Fact]
    public void ThroughPenTrust_IdenticalSettingsAreApprovedWithoutAsking_AndTheListLeavesThemOut()
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, Everything, Dockerfile);
        f.Approve(f.Main);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, Everything, Dockerfile);

        var listed = "";
        var said = CapturingStderr(() => listed = CapturingStdout(() =>
            Assert.Equal(0, f.Command(wt, NoTerminal).Run(TrustMode.List))));
        Assert.Equal("", listed);
        Assert.Contains($"approved in {f.Main.Dir}: allow *", said);
        Assert.False(File.Exists(f.StorePath(wt))); // listing approves nothing

        said = CapturingStderr(() => Assert.Equal(0, f.Command(wt, NoTerminal).Run(TrustMode.Review)));
        Assert.Contains($"approved in {f.Main.Dir}: allow *", said);
        Assert.EndsWith("pen: approved\n", said);
        Assert.DoesNotContain(TrustGate.UnapprovedHeading, said);
        Assert.True(f.Requested(wt).IsEmpty);
    }

    [Theory]
    [InlineData("allow = [\"b.example\", \"*\"]\ntools = [\"pen-test:1\"]\ndocker = true\ngithub_owner = \"other\"\n", Dockerfile, "allow b.example")]
    [InlineData("allow = [\"a.example\", \"*\"]\ntools = [\"pen-test:2\"]\ndocker = true\ngithub_owner = \"other\"\n", Dockerfile, "tool pen-test:2")]
    [InlineData(Everything, "FROM pen:latest\nRUN false\n", ".pen/Dockerfile")]
    [InlineData("allow = [\"a.example\", \"*\"]\ntools = [\"pen-test:1\"]\ndocker = true\ngithub_owner = \"another\"\n", Dockerfile, "github_owner = another")]
    public void ADifferentDomainToolVersionOwnerOrLayer_StillNeedsApproval_AndOnlyThatIsAsked(string toml, string dockerfile, string asked)
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, Everything, Dockerfile);
        f.Approve(f.Main);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, toml, dockerfile);

        var message = "";
        var said = CapturingStderr(() => message = RefusalOf(f, wt));

        Assert.Contains(Refusal, message);
        Assert.Contains(asked, message);
        var items = message.Split('\n').Where(line => line.StartsWith("  ", StringComparison.Ordinal))
            .Where(line => line != "  " + TrustRequest.NamedBesideAnyLine) // b.example still beside the "*" carried over
            .Where(line => !line.StartsWith("  hint: ", StringComparison.Ordinal))
            .ToList();
        Assert.Single(items, line => !line.StartsWith("    ", StringComparison.Ordinal));
        Assert.StartsWith($"pen: approved in {f.Main.Dir}: ", said);
        Assert.DoesNotContain(asked, said);
        Assert.False(File.Exists(f.StorePath(wt))); // a refused session records nothing

        // With a terminal, the rest is asked about, and approving it records what was carried over too.
        said = CapturingStderr(() => f.Gate(wt, Saying("y")).RequireForSession([]));
        Assert.Contains(TrustGate.UnapprovedHeading, said);
        Assert.True(f.Requested(wt).IsEmpty);
    }

    [Fact]
    public void DecliningTheRest_RecordsNothingCarriedOver()
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, "docker = true\n");
        f.Approve(f.Main);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "docker = true\nallow = [\"new.example\"]\n");

        var said = CapturingStderr(() => Assert.Throws<PenException>(() => f.Gate(wt, Saying("n")).RequireForSession([])));

        Assert.Contains($"approved in {f.Main.Dir}: docker = true", said);
        Assert.Contains("allow new.example", said);
        Assert.False(File.Exists(f.StorePath(wt)));
    }

    [Fact]
    public void AToolApprovedWithFewerDomainsIsntCarriedOver()
    {
        using var f = new Fixture();
        var other = TrustStore.Load(f.RuntimeDir, "/other").Approve(new TrustRequest([], false, null, null, null)
        {
            Tools = [new(new("pen-test", "1"), true, ["example.org"])],
        });
        var request = new TrustRequest([], false, null, null, null)
        {
            Tools = [new(new("pen-test", "1"), true, ["example.org", "example.net"])],
        };
        Assert.Null(TrustGate.FindInherited(request, f.Store(f.Main), [other], null));
    }

    [Fact]
    public void TheStarIsntCarriedOverFromNamedDomains_NorNamedDomainsFromTheStar()
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, "allow = [\"a.example\", \".wild.example\"]\n");
        f.Approve(f.Main);
        var named = f.Worktree("named");
        Fixture.WritePen(named, "allow = [\"*\"]\n");
        Assert.Contains("allow *", RefusalOf(f, named));

        var star = f.Worktree("star");
        Fixture.WritePen(star, "allow = [\"*\"]\n");
        f.Approve(star);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"b.example\"]\n");
        Assert.Contains("allow b.example", RefusalOf(f, wt));

        // A domain under an approved wildcard is approved there, so it carries over.
        Fixture.WritePen(wt, "allow = [\"x.wild.example\"]\n");
        Assert.Contains($"approved in {f.Main.Dir}: allow x.wild.example",
            CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([])));
    }

    [Fact]
    public void TwoStoresThatTogetherCoverARequest_DontCombine()
    {
        using var f = new Fixture();
        var a = f.Worktree("wt-a");
        Fixture.WritePen(a, "allow = [\"*\"]\n");
        f.Approve(a);
        var b = f.Worktree("wt-b");
        Fixture.WritePen(b, "github_owner = \"other\"\n");
        f.Approve(b);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"*\"]\ngithub_owner = \"other\"\n");

        var message = "";
        var said = CapturingStderr(() => message = RefusalOf(f, wt));

        // Each covers one: the tie goes to wt-a, the first path, and the github_owner is still asked.
        Assert.Equal($"pen: approved in {a.Dir}: allow *\n", said);
        Assert.Contains("github_owner = other", message);
        Assert.DoesNotContain("allow *", message);
        Assert.False(File.Exists(f.StorePath(wt)));
    }

    [Fact]
    public void NorOverTwoSessions_ThroughTheDirectorysOwnStore()
    {
        using var f = new Fixture();
        var a = f.Worktree("wt-a");
        Fixture.WritePen(a, "allow = [\"*\"]\n");
        f.Approve(a);
        var b = f.Worktree("wt-b");
        Fixture.WritePen(b, "github_owner = \"other\"\n");
        f.Approve(b);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"*\"]\n");
        CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([]));
        Assert.True(f.Store(wt).CoversDomain("*"));

        // wt-b approves the github_owner but not the "*" wt now holds, so it doesn't count.
        Fixture.WritePen(wt, "allow = [\"*\"]\ngithub_owner = \"other\"\n");
        var message = "";
        var said = CapturingStderr(() => message = RefusalOf(f, wt));
        Assert.Equal("", said);
        Assert.Contains("github_owner = other", message);
        Assert.False(f.Store(wt).CoversOwner("other"));
    }

    /// <summary>
    /// wt-a approves "*", wt-b the github_owner, and wt's .pen/ asks for "*" and new.example: what a start in wt asks
    /// about, while the agent turns .pen/ into wt-b's for a second start there.
    /// </summary>
    private static (Project A, Project B, Project Wt) TwoStoresAndAPromptInBetween(Fixture f)
    {
        var a = f.Worktree("wt-a");
        Fixture.WritePen(a, "allow = [\"*\"]\n");
        f.Approve(a);
        var b = f.Worktree("wt-b");
        Fixture.WritePen(b, "github_owner = \"other\"\n");
        f.Approve(b);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"*\", \"new.example\"]\n");
        return (a, b, wt);
    }

    /// <summary>The second start: .pen/ now asks for wt-b's github_owner, which it carries over.</summary>
    private static void StartWithWtBsSettings(Fixture f, Project b, Project wt)
    {
        Fixture.WritePen(wt, "github_owner = \"other\"\n");
        Assert.Equal($"pen: approved in {b.Dir}: github_owner = other\n",
            CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([])));
        Assert.True(f.Store(wt).CoversOwner("other"));
    }

    [Fact]
    public void AStartWhoseDirectorysApprovalsChangeWhileItAsks_IsRefused_RatherThanCombiningTwoStores()
    {
        using var f = new Fixture();
        var (a, b, wt) = TwoStoresAndAPromptInBetween(f);

        var message = "";
        var said = CapturingStderr(() => message = Assert.Throws<PenException>(() =>
            f.Gate(wt, AfterMeanwhile(() => StartWithWtBsSettings(f, b, wt))).RequireForSession([])).Text());

        Assert.StartsWith($"pen: approved in {a.Dir}: allow *\n", said);
        Assert.Contains("allow new.example", said);
        Assert.Equal("pen: error: approvals for this directory changed while pen was checking them\n" +
            "  hint: try again", message);
        var store = f.Store(wt);
        Assert.False(store.CoversDomain("*"));
        Assert.False(store.CoversDomain("new.example"));
        Assert.True(store.CoversOwner("other"));

        // Asked for "*" with the github_owner, nothing approves both together, so it's asked about.
        Fixture.WritePen(wt, "allow = [\"*\"]\ngithub_owner = \"other\"\n");
        Assert.Contains("allow *", RefusalOf(f, wt));
    }

    [Fact]
    public void PenTrustToo_RefusesWhenTheDirectorysApprovalsChangeWhileItAsks()
    {
        using var f = new Fixture();
        var (a, b, wt) = TwoStoresAndAPromptInBetween(f);

        var message = "";
        var said = CapturingStderr(() => message = Assert.Throws<PenException>(() =>
            f.Command(wt, AfterMeanwhile(() => StartWithWtBsSettings(f, b, wt))).Run(TrustMode.Review)).Text());

        Assert.Contains($"approved in {a.Dir}: allow *", said);
        Assert.Contains("changed while pen was checking them", message);
        Assert.False(f.Store(wt).CoversDomain("*"));
        Assert.False(f.Store(wt).CoversDomain("new.example"));
    }

    [Fact]
    public void ACarryOverFromTheSameStoreMeanwhile_LeavesTheStartToRecordItsOwn()
    {
        using var f = new Fixture();
        var (a, _, wt) = TwoStoresAndAPromptInBetween(f);

        void SecondStart()
        {
            Fixture.WritePen(wt, "allow = [\"*\"]\n");
            Assert.Equal($"pen: approved in {a.Dir}: allow *\n",
                CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([])));
        }
        CapturingStderr(() => f.Gate(wt, AfterMeanwhile(SecondStart)).RequireForSession([]));

        var store = f.Store(wt);
        Assert.True(store.CoversDomain("*"));
        Assert.True(store.CoversDomain("new.example"));
    }

    [Fact]
    public void TwoStartsInTheSameDirectoryAskingAboutTheSameItem_BothRecord()
    {
        using var f = new Fixture();
        var (a, _, wt) = TwoStoresAndAPromptInBetween(f);

        // The second start answers first: it carries "*" over from wt-a and records new.example too. The first one
        // then finds its own store approving the whole request, with nothing left to combine.
        void SecondStart() =>
            CapturingStderr(() => f.Gate(wt, Saying("y")).RequireForSession([]));
        var said = CapturingStderr(() => f.Gate(wt, AfterMeanwhile(SecondStart)).RequireForSession([]));

        Assert.StartsWith($"pen: approved in {a.Dir}: allow *\n", said);
        Assert.True(f.Requested(wt).IsEmpty);
    }

    [Fact]
    public void ARecordingWhoseFoundStoreNoLongerWins_IsRefused_EvenWhenAnotherSiblingTakesTheSameKindOfItem()
    {
        using var f = new Fixture();
        var request = new TrustRequest(["*"], false, "other", null, null);
        var first = TrustStore.Load(f.RuntimeDir, "/s1").ApproveDomains(["*"]);
        var second = TrustStore.Load(f.RuntimeDir, "/s2").Approve(new TrustRequest([], false, "other", null, null));
        var found = TrustGate.FindInherited(request, f.Store(f.Main), [first, second], null);
        Assert.Equal("/s1", found?.Dir); // a tie: the first path
        var inheritance = new Inheritance(request, found, [first, second], null);
        Assert.True(inheritance.HoldsFor(f.Store(f.Main)));

        // Meanwhile the directory approves the github_owner: only /s2 approves all it holds now, and takes that.
        var changed = f.Store(f.Main).Approve(new TrustRequest([], false, "other", null, null));
        Assert.Equal("/s2", TrustGate.FindInherited(request, changed, [first, second], null)?.Dir);
        Assert.False(inheritance.HoldsFor(changed));
    }

    [Fact]
    public void AToolWithNoDomainsIsApprovedAtItsVersionOnly()
    {
        using var f = new Fixture();
        ToolRequest ToolAt(string version) => new(new("pen-test-b", version), true, []);
        var other = TrustStore.Load(f.RuntimeDir, "/other")
            .Approve(new TrustRequest([], false, null, null, null) { Tools = [ToolAt("1")] });
        var request = new TrustRequest([], false, null, null, null) { Tools = [ToolAt("2")] };

        Assert.False(other.CoversTool(new("pen-test-b", "2")));
        Assert.Null(TrustGate.FindInherited(request, f.Store(f.Main), [other], null));
        Assert.Equal("/other", TrustGate.FindInherited(
            request with { Tools = [ToolAt("1")] }, f.Store(f.Main), [other], null)?.Dir);
    }

    [Fact]
    public void AStartThatCarriesNothingOver_RecordsWhatTheUserApproves_WhateverWasWrittenMeanwhile()
    {
        using var f = new Fixture();
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"new.example\"]\n");

        CapturingStderr(() => f.Gate(wt, AfterMeanwhile(() => f.Store(wt).ApproveDomains(["typed.example"])))
            .RequireForSession([]));

        var store = f.Store(wt);
        Assert.True(store.CoversDomain("new.example"));
        Assert.True(store.CoversDomain("typed.example"));
    }

    /// <summary>A request for one item of <paramref name="kind"/>.</summary>
    private static TrustRequest Item(string kind) => kind switch
    {
        "owner" => new([], false, "other", null, null),
        "docker" => new([], true, null, null, null),
        "tool" => new([], false, null, null, null) { Tools = [new(new("pen-test", "1"), true, [])] },
        "tool domain" => new([], false, null, null, null)
        {
            Tools = [new(new("pen-test", "1"), true, ["example.org"])],
        },
        "domain" => new(["a.example"], false, null, null, null),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [InlineData("owner")]
    [InlineData("docker")]
    [InlineData("tool")]
    [InlineData("tool domain")]
    [InlineData("domain")]
    public void NorOverTwoSessions_ForEachKindOfItem(string kind)
    {
        using var f = new Fixture();
        var own = f.Store(f.Main).Approve(Item(kind));
        var asked = kind == "docker" ? new TrustRequest(["b.example"], false, null, null, null) : Item("docker");
        // The tool's domain is the one thing the other store lacks; the tool itself it approves.
        var lacking = TrustStore.Load(f.RuntimeDir, "/lacking").Approve(asked);
        if (kind == "tool domain")
            lacking = lacking.Approve(Item("tool"));
        var holding = TrustStore.Load(f.RuntimeDir, "/holding").Approve(asked).Approve(Item(kind));

        Assert.Null(TrustGate.FindInherited(asked, own, [lacking], null));
        Assert.Equal("/holding", TrustGate.FindInherited(asked, own, [lacking, holding], null)?.Dir);
    }

    [Fact]
    public void TheMostItemsCount_ToolsAmongThem()
    {
        using var f = new Fixture();
        var own = f.Store(f.Main);
        var tools = new TrustRequest([], false, null, null, null)
        {
            Tools = [new(new("pen-test", "1"), true, []), new(new("pen-test-b", "1"), true, [])],
        };
        var request = new TrustRequest(["a.example"], false, null, null, null) { Tools = tools.Tools };
        var domain = TrustStore.Load(f.RuntimeDir, "/a").ApproveDomains(["a.example"]);
        var both = TrustStore.Load(f.RuntimeDir, "/z").Approve(tools);

        var found = TrustGate.FindInherited(request, own, [domain, both], null);
        Assert.Equal("/z", found?.Dir);
        Assert.Equal(2, found!.Inherited.Count);
        Assert.Equal(["a.example"], found.Rest.Domains);
    }

    [Theory]
    [InlineData("allow = [\"*\"]\n", "allow b.example")]
    [InlineData("allow = [\"b.example\"]\n", "allow *")]
    public void TheWarningAboutStarBesideNamedDomains_StaysWhenOneSideIsCarriedOver(string approved, string asked)
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, approved);
        f.Approve(f.Main);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"*\", \"b.example\"]\n");

        var message = "";
        var said = CapturingStderr(() => message = RefusalOf(f, wt));

        Assert.StartsWith($"pen: approved in {f.Main.Dir}: ", said);
        Assert.Contains(asked, message);
        Assert.Contains(TrustRequest.NamedBesideAnyLine, message);
        var listed = CapturingStdout(() => CapturingStderr(() => f.Command(wt, NoTerminal).Run(TrustMode.List)));
        Assert.Contains(TrustRequest.NamedBesideAnyLine, listed);
    }

    [Fact]
    public void AStoreThatApprovesEverythingTheDirectoryHolds_CarriesOverTheRest()
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, "allow = [\"*\"]\ngithub_owner = \"other\"\n");
        f.Approve(f.Main);
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "allow = [\"*\"]\n");
        CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([]));

        Fixture.WritePen(wt, "allow = [\"*\"]\ngithub_owner = \"other\"\n");
        Assert.Equal($"pen: approved in {f.Main.Dir}: github_owner = other\n",
            CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([])));
        Assert.True(f.Store(wt).CoversOwner("other"));
    }

    [Fact]
    public void TheStoreCoveringTheMostIsTaken_AndATieGoesToTheFirstPath()
    {
        using var f = new Fixture();
        var own = f.Store(f.Main);
        var request = new TrustRequest(["a.example", "b.example"], true, null, null, null);
        var one = TrustStore.Load(f.RuntimeDir, "/a").ApproveDomains(["a.example"]);
        var two = TrustStore.Load(f.RuntimeDir, "/b").Approve(new TrustRequest(["a.example", "b.example"], false, null, null, null));
        var three = TrustStore.Load(f.RuntimeDir, "/c").Approve(request);

        var found = TrustGate.FindInherited(request, own, [one, two, three], null);
        Assert.Equal("/c", found?.Dir);
        Assert.True(found!.Rest.IsEmpty);

        found = TrustGate.FindInherited(request, own, [two, one], null);
        Assert.Equal("/b", found?.Dir);
        Assert.Equal(["a.example", "b.example"], found!.Inherited.Domains);
        Assert.True(found.Rest.Docker);

        var twin = TrustStore.Load(f.RuntimeDir, "/0").Approve(new TrustRequest(["a.example", "b.example"], false, null, null, null));
        Assert.Equal("/0", TrustGate.FindInherited(request, own, [two, twin], null)?.Dir);
        Assert.Equal("/0", TrustGate.FindInherited(request, own, [twin, two], null)?.Dir);
    }

    [Fact]
    public void TheLayerCountsOnlyByTheReviewedCopysHash()
    {
        using var f = new Fixture();
        var own = f.Store(f.Main);
        var other = TrustStore.Load(f.RuntimeDir, "/other").Approve(new TrustRequest([], false, null, null, new LayerRequest.Unapproved(Hex1)));
        var request = new TrustRequest([], false, null, null, new LayerRequest.Unapproved(Hex1));

        Assert.Null(TrustGate.FindInherited(request, own, [other], reviewedHash: null));
        Assert.Null(TrustGate.FindInherited(request, own, [other], reviewedHash: Hex2));
        Assert.NotNull(TrustGate.FindInherited(request, own, [other], reviewedHash: Hex1)?.Inherited.Layer);
        Assert.Null(TrustGate.FindInherited(request with { Layer = new LayerRequest.Uncheckable("x") }, own, [other], Hex1));
    }

    [Fact]
    public void ANewLayerReplacesTheDirectorysOldOne_SoOnlyThenIsItsOldHashSetAside()
    {
        using var f = new Fixture();
        var own = f.Store(f.Main).Approve(new TrustRequest(["a.example"], false, null, null, new LayerRequest.Unapproved(Hex1)));
        var other = TrustStore.Load(f.RuntimeDir, "/other").Approve(new TrustRequest(["a.example", "b.example"], false, null, null, new LayerRequest.Unapproved(Hex2)));

        var newLayer = new TrustRequest(["b.example"], false, null, null, new LayerRequest.Unapproved(Hex2));
        var found = TrustGate.FindInherited(newLayer, own, [other], Hex2);
        Assert.NotNull(found);
        Assert.True(found.Rest.IsEmpty);

        // Keeping its own layer, a.example and b.example would sit beside a hash the other store never approved.
        Assert.Null(TrustGate.FindInherited(new TrustRequest(["b.example"], false, null, null, null), own, [other], null));
    }

    [Fact]
    public void ACorruptStore_GrantsNothing()
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, "docker = true\n");
        f.Approve(f.Main);
        File.AppendAllText(f.StorePath(f.Main), "nonsense\n");
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "docker = true\n");

        Assert.False(Assert.Single(TrustStore.LoadOthers(f.RuntimeDir, wt.Dir)).Docker);
        var said = CapturingStderr(() => Assert.Contains("docker = true", RefusalOf(f, wt)));
        Assert.Equal("", said);
    }

    [Theory]
    [InlineData("trust-00000000")]
    [InlineData("trust-other")]
    public void AStoreWhoseNameDoesntMatchItsDirLine_GrantsNothing(string name)
    {
        using var f = new Fixture();
        Fixture.WritePen(f.Main, "docker = true\n");
        f.Approve(f.Main);
        File.Move(f.StorePath(f.Main), Path.Combine(f.RuntimeDir, name));
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "docker = true\n");

        Assert.Empty(TrustStore.LoadOthers(f.RuntimeDir, wt.Dir));
        Assert.Contains("docker = true", RefusalOf(f, wt));
    }

    [Fact]
    public void AStoreNamingThisDirectory_OrTheDirectorysOwnFile_IsntAnother()
    {
        using var f = new Fixture();
        var wt = f.Worktree("wt");
        var store = f.Store(wt).Approve(new TrustRequest([], true, null, null, null));
        File.Copy(f.StorePath(wt), Path.Combine(f.RuntimeDir, "trust-copy"));
        Assert.True(store.Docker);
        Assert.Empty(TrustStore.LoadOthers(f.RuntimeDir, wt.Dir));
        Assert.Single(TrustStore.LoadOthers(f.RuntimeDir, f.Main.Dir));
    }

    [Fact]
    public void AStoreOfAWorktreeRemovedWithPlainGit_StillCarriesOver()
    {
        using var f = new Fixture();
        var gone = f.Worktree("gone");
        Fixture.WritePen(gone, "docker = true\n");
        f.Approve(gone);
        Git.Run(f.Main.Dir, "worktree", "remove", "--force", gone.Dir);
        Assert.False(Directory.Exists(gone.Dir));
        var wt = f.Worktree("wt");
        Fixture.WritePen(wt, "docker = true\n");

        Assert.Equal($"pen: approved in {gone.Dir}: docker = true\n",
            CapturingStderr(() => f.Gate(wt, NoTerminal).RequireForSession([])));
    }

    [Fact]
    public void AnotherRepositorysStoresArentRead()
    {
        using var f = new Fixture();
        var otherRepo = Project.Resolve(Git.Repo(f.T.Sub("other")), f.Host);
        Assert.NotEqual(f.Main.Key, otherRepo.Key);
        Fixture.WritePen(otherRepo, "docker = true\n");
        ProjectRuntime.EnsureRuntimeDir(f.Host, otherRepo);
        f.Approve(otherRepo);
        Fixture.WritePen(f.Main, "docker = true\n");
        Assert.Contains("docker = true", RefusalOf(f, f.Main));
    }

    [Fact]
    public void TheSummaryEscapesItsItems_AndIsCut()
    {
        var request = new TrustRequest([.. Enumerable.Range(0, 30).Select(i => $"d{i}.example"), "x\x1b[2J.example"], false, "o\nwner", null, null);
        var summary = request.FormatSummary();
        Assert.DoesNotContain('\x1b', summary);
        Assert.DoesNotContain('\n', summary);
        Assert.StartsWith("github_owner = o\\nwner, allow d0.example, ", summary);
        Assert.EndsWith($" and {request.Count - TrustRequest.MaxSummarized} more", summary);
        Assert.Equal(32, request.Count);
    }

    [Fact]
    public void ThePathSaidIsEscaped()
    {
        using var f = new Fixture();
        var other = TrustStore.Load(f.RuntimeDir, "/a\x1b[2Jb").ApproveDomains(["a.example"]);
        Assert.Single(TrustStore.LoadOthers(f.RuntimeDir, f.Main.Dir));
        Fixture.WritePen(f.Main, "allow = [\"a.example\"]\n");
        var said = CapturingStderr(() => f.Gate(f.Main, NoTerminal).RequireForSession([]));
        Assert.True(other.CoversDomain("a.example"));
        Assert.Equal("pen: approved in /a\\x1b[2Jb: allow a.example\n", said);
    }
}
