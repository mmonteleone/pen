using System.Text;
using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// A home's manifest and pending record read back only what Pen writes: one version, every member, home-relative
/// paths each named once, fingerprints that fit what they describe, within bounds. Layer snapshots are laid out like
/// a home.
/// </summary>
public class HomeRecordTests
{
    private static readonly string Digest = FakeHome.Fingerprint("x").Digest;

    private static ManagedEntry File(string path) =>
        new(path, ManagedKind.File, HomeLayer.Seed, ManagedState.Following, Digest, false);

    private static HomeManifest Manifest(params ManagedEntry[] entries) =>
        new(HomeManifest.CurrentVersion, 3, new HomeIdentity(1, 2, null), entries);

    private const string HomeJson = """{"device":1,"inode":2,"birthTime":null}""";

    private static string ManifestJson(string entries, int version = 1, string extra = "") =>
        $$"""{"version":{{version}},"generation":1,"home":{{HomeJson}},"entries":[{{entries}}]{{extra}}}""";

    private static string EntryJson(string path, string kind = "file", string state = "following",
        string digest = "\"" + "{digest}" + "\"", string layer = "\"seed\"", string executable = "false") =>
        $$"""{"path":{{path}},"kind":"{{kind}}","layer":{{layer}},"state":"{{state}}","digest":{{digest}},"executable":{{executable}}}""";

    private static HomeManifest ParseManifest(string json) => HomeManifest.Parse(Encoding.UTF8.GetBytes(json
        .Replace("{digest}", Digest, StringComparison.Ordinal).Replace("{home}", HomeJson, StringComparison.Ordinal)));

    // ---- the manifest ----

    [Fact]
    public void AManifest_RoundTrips()
    {
        var manifest = Manifest(
            File(".codex/AGENTS.md"),
            new(".codex", ManagedKind.Directory, HomeLayer.Inherited, ManagedState.Deleted, null, false),
            new(".bashrc", ManagedKind.File, HomeLayer.Defaults, ManagedState.Local, null, false),
            new("bin/é \"quoted\"\n", ManagedKind.File, HomeLayer.Seed, ManagedState.Deleted, Digest, true));

        var read = HomeManifest.Parse(manifest.Format());

        Assert.Equal(manifest.Entries, read.Entries);
        Assert.Equal((manifest.Version, manifest.Generation, manifest.Home),
            (read.Version, read.Generation, read.Home));
    }

    [Fact]
    public void TheManifestsJson_IsAsPenWritesIt()
    {
        var read = ParseManifest(ManifestJson(EntryJson("\".bashrc\"")));

        Assert.Equal([File(".bashrc")], read.Entries);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":{home},\"entries\":[")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":{home}}")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":{home},\"entries\":null}")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":{home},\"entries\":[],\"more\":1}")]
    [InlineData("{\"version\":1,\"generation\":1,\"generation\":2,\"home\":{home},\"entries\":[]}")]
    [InlineData("{\"version\":\"1\",\"generation\":1,\"home\":{home},\"entries\":[]}")]
    [InlineData("{\"version\":1,\"generation\":-1,\"home\":{home},\"entries\":[]}")]
    [InlineData("{\"version\":1,\"generation\":9223372036854775807,\"home\":{home},\"entries\":[]}")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":{home},\"entries\":[null]}")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":null,\"entries\":[]}")]
    [InlineData("{\"version\":1,\"generation\":1,\"home\":{\"device\":null,\"inode\":2,\"birthTime\":null},"
        + "\"entries\":[]}")]
    public void AManifestThatIsntOnePenWrites_IsRefused(string json) =>
        Assert.Throws<FormatException>(() => ParseManifest(json));

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void AManifestFromAnotherVersion_IsRefusedAsSuch(int version)
    {
        var error = Assert.Throws<FormatException>(() => ParseManifest(ManifestJson("", version, ",\"new\":true")));

        Assert.Equal("it was written by another version of Pen", error.Message);
    }

    [Theory]
    [InlineData("\"/etc/passwd\"")]
    [InlineData("\"\"")]
    [InlineData("\"a//b\"")]
    [InlineData("\"a/./b\"")]
    [InlineData("\"a/../b\"")]
    [InlineData("\"..\"")]
    [InlineData("\".\"")]
    [InlineData("\"a/\"")]
    [InlineData("\"a\\u0000b\"")]
    [InlineData("\"a\\ud800b\"")]
    [InlineData("null")]
    public void AManifestEntryWithABadPath_IsRefused(string path) =>
        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(EntryJson(path))));

    [Fact]
    public void AManifestEntryWithATooLongPath_IsRefused()
    {
        var path = "\"" + new string('a', HomePath.MaxLength + 1) + "\"";

        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(EntryJson(path))));
    }

    [Fact]
    public void AManifestNamingAPathTwice_IsRefused() =>
        Assert.Throws<FormatException>(() =>
            ParseManifest(ManifestJson(EntryJson("\"a\"") + "," + EntryJson("\"a\"", state: "local"))));

    [Theory]
    [InlineData("directory", "following", "\"{digest}\"", "\"seed\"", "false")]
    [InlineData("directory", "deleted", "null", "\"seed\"", "true")]
    [InlineData("file", "following", "null", "\"seed\"", "false")]
    [InlineData("file", "local", "null", "\"seed\"", "true")]
    [InlineData("file", "following", "\"ABCDEF\"", "\"seed\"", "false")]
    [InlineData("file", "following", "\"{digest}\"", "7", "false")]
    [InlineData("file", "following", "\"{digest}\"", "\"home\"", "false")]
    [InlineData("file", "copied", "\"{digest}\"", "\"seed\"", "false")]
    [InlineData("link", "following", "\"{digest}\"", "\"seed\"", "false")]
    public void AManifestEntryThatDoesntFitItsKindOrState_IsRefused(string kind, string state, string digest,
        string layer, string executable) =>
        Assert.Throws<FormatException>(() =>
            ParseManifest(ManifestJson(EntryJson("\"a\"", kind, state, digest, layer, executable))));

    [Theory]
    [InlineData("""{"path":"a","kind":0,"layer":"seed","state":"local","digest":null,"executable":false}""")]
    [InlineData("""{"path":"a","kind":"file","layer":3,"state":"local","digest":null,"executable":false}""")]
    [InlineData("""{"path":"a","kind":"file","layer":"seed","state":1,"digest":null,"executable":false}""")]
    [InlineData("""{"path":"a","kind":"0","layer":"3","state":"1","digest":null,"executable":false}""")]
    public void AManifestEntryNamingAKindLayerOrStateByNumber_IsRefused(string entry) =>
        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(entry)));

    [Theory]
    [InlineData("\"defaults, inherited\"")]
    [InlineData("\"defaults,seed\"")]
    [InlineData("\" seed\"")]
    [InlineData("\"seed \"")]
    [InlineData("\"Seed\"")]
    [InlineData("\"SEED\"")]
    [InlineData("\"Defaults\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void AManifestEntryNamingItsLayerAnyWayButExactly_IsRefused(string layer) =>
        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(EntryJson("\"a\"", layer: layer))));

    [Theory]
    [InlineData("\"file, directory\"", "\"following\"")]
    [InlineData("\"File\"", "\"following\"")]
    [InlineData("\"file\"", "\" following\"")]
    [InlineData("\"file\"", "\"local,deleted\"")]
    public void AManifestEntryNamingItsKindOrStateAnyWayButExactly_IsRefused(string kind, string state) =>
        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(
            $$"""{"path":"a","kind":{{kind}},"layer":"seed","state":{{state}},"digest":null,"executable":false}""")));

    [Fact]
    public void AManifestEntryMissingAMember_IsRefused() =>
        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(
            "{\"path\":\"a\",\"kind\":\"file\",\"layer\":\"seed\",\"state\":\"local\",\"digest\":null}")));

    [Fact]
    public void AManifestWithTooManyEntries_IsRefused_AndNeverWritten()
    {
        var entries = Enumerable.Range(0, HomeManifest.MaxEntries + 1).Select(i => File($"f{i}")).ToArray();
        var json = ManifestJson(string.Join(",", entries.Select(entry => EntryJson($"\"{entry.Path}\""))));

        Assert.Throws<FormatException>(() => ParseManifest(json));
        Assert.Throws<FormatException>(() => Manifest(entries).Format());
    }

    [Fact]
    public void AManifestLargerThanPenReads_IsRefusedUnread()
    {
        var bytes = new byte[HomeManifest.MaxBytes + 1];

        var error = Assert.Throws<FormatException>(() => HomeManifest.Parse(bytes));

        Assert.Equal("it's larger than Pen writes", error.Message);
    }

    [Fact]
    public void AManifestPenWouldRefuse_IsNeverWritten()
    {
        Assert.Throws<FormatException>(() => Manifest(File("../escape")).Format());
        Assert.Throws<FormatException>(() => Manifest(File("a"), File("a")).Format());
    }

    [Theory]
    [InlineData("\"executable\":false,\"installed\":null")]
    [InlineData("\"executable\":false,\"isOverride\":false")]
    public void AManifestEntryNamingAMemberPenComputes_IsRefused(string members) =>
        Assert.Throws<FormatException>(() => ParseManifest(ManifestJson(
            EntryJson("\"a\"").Replace("\"executable\":false", members, StringComparison.Ordinal))));

    [Fact]
    public void AManifestNamingNoHome_IsNeverWritten() =>
        Assert.Throws<FormatException>(() => (Manifest() with { Home = null! }).Format());

    [Theory]
    [InlineData(1UL, 2UL, 3L, true)]
    [InlineData(9UL, 2UL, 3L, true)]
    [InlineData(9UL, 2UL, null, true)]
    [InlineData(1UL, 8UL, 3L, false)]
    [InlineData(9UL, 8UL, null, false)]
    [InlineData(1UL, 2UL, 4L, false)]
    public void AHomeIdentity_NamesTheHomeByItsInodeAndBirthTime_WhateverItsDeviceIsNumberedNow(
        ulong device, ulong inode, long? birthTime, bool names) =>
        Assert.Equal(names, new HomeIdentity(1, 2, 3).Names(new(device, inode, birthTime)));

    [Theory]
    [InlineData(9UL, 2UL, true)]
    [InlineData(1UL, 8UL, false)]
    public void AHomeIdentity_WithNoBirthTime_NamesTheHomeByItsInode(ulong device, ulong inode, bool names) =>
        Assert.Equal(names, new HomeIdentity(1, 2, null).Names(new(device, inode, null)));

    // ---- the pending record ----

    private static HomeAction Install(string path) =>
        new(HomeActionKind.InstallFile, path, PathFingerprint.Missing, PathFingerprint.Of(new(Digest, true)),
            HomeLayer.Seed);

    private static HomePendingRecord Pending(params HomeAction[] actions) =>
        new(HomePendingRecord.CurrentVersion, 7, new HomeIdentity(1, 2, 3), [], actions);

    private static HomePendingRecord Updating(params ManagedEntryUpdate[] updates) =>
        new(HomePendingRecord.CurrentVersion, 7, new HomeIdentity(1, 2, 3), updates, []);

    [Fact]
    public void APendingRecord_RoundTrips_WithEachActionsBeforeAndAfter()
    {
        var record = Pending(
            new(HomeActionKind.RemoveDirectory, "a", PathFingerprint.Directory, PathFingerprint.Missing, null),
            Install("a"),
            new(HomeActionKind.ReplaceFile, "b", PathFingerprint.Symlink, PathFingerprint.Of(new(Digest, false)),
                HomeLayer.Defaults),
            new(HomeActionKind.RemoveFile, "c", PathFingerprint.Special, PathFingerprint.Missing, null),
            new(HomeActionKind.CreateDirectory, "d", PathFingerprint.Missing, PathFingerprint.Directory,
                HomeLayer.Inherited));

        var read = HomePendingRecord.Parse(record.Format());

        Assert.Equal(record.Actions, read.Actions);
        Assert.Equal((7L, record.Home), (read.BaseGeneration, read.Home));
        Assert.Equal(ManagedEntry.FollowingFile("a", HomeLayer.Seed, new(Digest, true)), read.Actions[1].EntryAfter);
        Assert.Null(read.Actions[0].EntryAfter);
    }

    [Fact]
    public void APendingRecord_IsForThePlansBaseGeneration()
    {
        var manifest = Manifest();
        var plan = new HomePlan(manifest, [], [Install("a")], []);

        var record = HomePendingRecord.For(plan);

        Assert.Equal(3, record.BaseGeneration);
        Assert.Equal(4, plan.Manifest.Generation);
        Assert.Equal(manifest.Home, record.Home);
    }

    [Theory]
    [InlineData("InstallFile", "File", "File", true)]
    [InlineData("CreateDirectory", "Missing", "Directory", false)]
    [InlineData("ReplaceFile", "Directory", "File", true)]
    [InlineData("RemoveFile", "Directory", "Missing", false)]
    [InlineData("RemoveFile", "File", "Missing", true)]
    [InlineData("RemoveDirectory", "File", "Missing", false)]
    public void APendingActionWhoseFingerprintsDontFitIt_IsRefused(string kind, string before, string after,
        bool withSource)
    {
        static PathFingerprint Of(string name) => Enum.Parse<PathKind>(name) is var kind && kind == PathKind.File
            ? PathFingerprint.Of(new(Digest, false))
            : new(kind, null, false);
        var action = new HomeAction(Enum.Parse<HomeActionKind>(kind), "a", Of(before), Of(after),
            withSource ? HomeLayer.Seed : null);
        var record = Pending(action);

        Assert.Throws<FormatException>(() => record.Format());
    }

    [Fact]
    public void APendingRecord_IsRefused_WhereAPathsActionsDontFollowOn()
    {
        Assert.Throws<FormatException>(() => Pending(Install("a"), Install("a")).Format());
        var json = Encoding.UTF8.GetString(Pending(Install("a"), Install("b")).Format()).Replace("\"b\"", "\"a\"",
            StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => HomePendingRecord.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("\"path\":\"a\"", "\"path\":\"/a\"")]
    [InlineData("\"path\":\"a\"", "\"path\":\"a/..\"")]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"kind\":\"installFile\"", "\"kind\":\"copy\"")]
    [InlineData("\"digest\":\"", "\"digest\":\"0")]
    [InlineData("\"source\":\"seed\"", "\"source\":null")]
    [InlineData("\"source\":\"seed\"", "\"source\":\"seed\",\"extra\":1")]
    [InlineData("\"source\":\"seed\"", "\"source\":\"seed\",\"entryAfter\":null")]
    [InlineData("\"home\":{\"device\":1,\"inode\":2,\"birthTime\":3}", "\"home\":null")]
    [InlineData("\"updates\":[]", "\"updates\":null")]
    [InlineData("\"updates\":[]", "\"updates\":[null]")]
    [InlineData("\"updates\":[]", "\"updates\":[{\"path\":\"/a\",\"entry\":null}]")]
    [InlineData("\"updates\":[],", "")]
    [InlineData("\"baseGeneration\":7", "\"baseGeneration\":-1")]
    [InlineData("\"baseGeneration\":7", "\"baseGeneration\":9223372036854775807")]
    [InlineData("\"kind\":\"installFile\"", "\"kind\":1")]
    [InlineData("\"kind\":\"missing\"", "\"kind\":0")]
    [InlineData("\"source\":\"seed\"", "\"source\":3")]
    [InlineData("\"source\":\"seed\"", "\"source\":\"3\"")]
    [InlineData("\"before\":{\"kind\":\"missing\",\"digest\":null,\"executable\":false}", "\"before\":null")]
    public void APendingRecordThatIsntOnePenWrites_IsRefused(string written, string damaged)
    {
        var json = Encoding.UTF8.GetString(Pending(Install("a")).Format());
        Assert.Contains(written, json, StringComparison.Ordinal);

        var bytes = Encoding.UTF8.GetBytes(json.Replace(written, damaged, StringComparison.Ordinal));

        Assert.Throws<FormatException>(() => HomePendingRecord.Parse(bytes));
    }

    [Fact]
    public void APendingRecordWithAnEmptyAction_IsRefused_AndNeverWritten()
    {
        var json = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Pending().Format())
            .Replace("\"actions\":[]", "\"actions\":[null]", StringComparison.Ordinal));

        Assert.Throws<FormatException>(() => HomePendingRecord.Parse(json));
        Assert.Throws<FormatException>(() => Pending(Install("a"), null!).Format());
    }

    [Fact]
    public void APendingRecordWithTooManyActions_IsNeverWritten()
    {
        var actions = Enumerable.Range(0, HomePendingRecord.MaxActions + 1).Select(i => Install($"f{i}")).ToArray();

        Assert.Throws<FormatException>(() => Pending(actions).Format());
    }

    [Fact]
    public void APendingRecordNamingNoHome_IsNeverWritten() =>
        Assert.Throws<FormatException>(() => (Pending(Install("a")) with { Home = null! }).Format());

    [Fact]
    public void APendingRecord_KeepsThePlansUpdates_AndRecoversItsManifest_FromTheActionsDone()
    {
        var manifest = Manifest(File(".a"), File(".b"));
        ManagedEntryUpdate[] updates = [new(".a", null), new(".b", File(".b") with { State = ManagedState.Local })];
        var plan = new HomePlan(manifest, updates, [Install(".c"), Install(".d")], []);

        var record = HomePendingRecord.Parse(HomePendingRecord.For(plan).Format());
        var recovered = record.ComposeManifest(manifest, action => action.Path == ".c");

        Assert.Equal(updates, record.Updates);
        Assert.Equal(plan.ComposeManifest(action => action.Path == ".c").Entries, recovered.Entries);
        Assert.Equal([".b", ".c"], recovered.Entries.Select(entry => entry.Path));
        Assert.Equal(ManagedState.Local, recovered.Entries[0].State);
        Assert.Equal(4, recovered.Generation);
        // Only the manifest it was saved for: a later one has committed it.
        Assert.True(record.AppliesTo(manifest));
        Assert.False(record.AppliesTo(recovered));
        Assert.Throws<ArgumentException>(() => record.ComposeManifest(recovered, _ => true));
        Assert.Throws<ArgumentException>(() =>
            record.ComposeManifest(manifest with { Home = new(9, 9, null) }, _ => true));
    }

    [Fact]
    public void APendingRecordsUpdates_AreOnePerPathInOrder_EachWithAnEntryForItsPath()
    {
        Assert.Throws<FormatException>(() => Updating([new("b", null), new("a", null)]).Format());
        Assert.Throws<FormatException>(() => Updating([new("a", null), new("a", null)]).Format());
        Assert.Throws<FormatException>(() => Updating([new("a", File("b"))]).Format());
        Assert.Throws<FormatException>(() => Updating([new("../a", null)]).Format());
        Assert.Throws<FormatException>(() => Updating([new("a", File("a") with { Digest = null })]).Format());
        Assert.Throws<FormatException>(() => Updating([null!]).Format());
        var tooMany = Enumerable.Range(0, HomeManifest.MaxEntries + 1)
            .Select(i => new ManagedEntryUpdate($"f{i:D6}", null));
        Assert.Throws<FormatException>(() => Updating([.. tooMany]).Format());

        ManagedEntryUpdate[] valid = [new("a", null), new("b", File("b"))];
        Assert.Equal(valid, HomePendingRecord.Parse(Updating(valid).Format()).Updates);
    }

    [Fact]
    public void APlanWhoseManifestCouldHaveTooManyEntries_CantBeCommitted_WhicheverOfItsActionsAreDone()
    {
        var full = Manifest([.. Enumerable.Range(0, HomeManifest.MaxEntries).Select(i => File($"f{i:D6}"))]);
        var removal = new HomeAction(HomeActionKind.RemoveFile, "f000000", PathFingerprint.Of(new(Digest, false)),
            PathFingerprint.Missing, null);

        // Done whole, it leaves as many entries as it found; with the removal failed, one more.
        var plan = new HomePlan(full, [], [removal, Install("new")], []);

        Assert.Equal(HomeManifest.MaxEntries, plan.Manifest.Entries.Count);
        Assert.Equal("the manifest it leaves would have more entries than Pen writes", plan.FindWhyNotCommittable());
        Assert.Null(new HomePlan(full, [], [removal], []).FindWhyNotCommittable());
    }

    [Fact]
    public void APlanFromAManifestWhoseGenerationCantGoHigher_CantBeCommitted()
    {
        var last = Manifest() with { Generation = long.MaxValue };

        var plan = new HomePlan(last, [], [Install("a")], []);

        Assert.Equal("its generation can't go any higher", plan.FindWhyNotCommittable());
        Assert.Throws<FormatException>(() => last.Format());
        Assert.Throws<OverflowException>(() => plan.Manifest);
    }

    [Fact]
    public void APlanThatWouldCommitTheLastGeneration_CantBeCommitted_AndSaysWhy()
    {
        var nextToLast = Manifest() with { Generation = long.MaxValue - 1 };

        var plan = new HomePlan(nextToLast, [], [Install("a")], []);

        Assert.Equal("its generation can't go any higher", plan.FindWhyNotCommittable());
    }

    [Fact]
    public void APlanWhoseManifestWouldBeLargerThanPenWrites_CantBeCommitted()
    {
        // Each '<' is written escaped, in six bytes.
        static string LongPath(int i) => $"{i:D4}" + new string('<', HomePath.MaxLength - 4);
        var header = Manifest().Format().Length;
        var entry = Manifest(File(LongPath(0))).Format().Length - header;
        var count = (HomeManifest.MaxBytes - header) / (entry + 1);
        var fits = Manifest([.. Enumerable.Range(0, count).Select(i => File(LongPath(i)))]);
        fits.Format();

        var plan = new HomePlan(fits, [], [Install(LongPath(count)), Install(LongPath(count + 1))], []);

        Assert.Throws<FormatException>(() => plan.Manifest.Format());
        Assert.Equal("the manifest it leaves would be larger than Pen writes", plan.FindWhyNotCommittable());
        Assert.Null(new HomePlan(fits, [], [], []).FindWhyNotCommittable());
    }

    // ---- paths and snapshots ----

    [Theory]
    [InlineData(".codex/AGENTS.md", true)]
    [InlineData("a b/ü/😀", true)]
    [InlineData("...", true)]
    [InlineData("", false)]
    [InlineData("/a", false)]
    [InlineData("a/", false)]
    [InlineData("a//b", false)]
    [InlineData("./a", false)]
    [InlineData("a/..", false)]
    public void HomePaths_AreRelative_WithoutEmptyDotOrParentComponents(string path, bool valid) =>
        Assert.Equal(valid, HomePath.IsValid(path));

    [Fact]
    public void HomePaths_HaveNoNulOrUnpairedSurrogate_AndAreBounded()
    {
        Assert.False(HomePath.IsValid("a\0b"));
        Assert.False(HomePath.IsValid("a\ud800"));
        Assert.False(HomePath.IsValid("\udc00a"));
        Assert.False(HomePath.IsValid(null));
        Assert.True(HomePath.IsValid(new string('a', HomePath.MaxLength)));
        Assert.False(HomePath.IsValid(new string('a', HomePath.MaxLength + 1)));
    }

    [Fact]
    public void ASnapshot_IsRefused_UnlessItsLaidOutLikeAHome()
    {
        var file = FakeHome.Fingerprint("x");
        Dictionary<string, FileFingerprint> NoFiles() => new(StringComparer.Ordinal);
        Dictionary<string, SourceProblem> NoUnknown() => new(StringComparer.Ordinal);

        // A file in a directory the layer doesn't supply, under a file, or both a file and a directory.
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create(HomeLayer.Seed,
            new Dictionary<string, FileFingerprint> { ["a/b"] = file }, [], NoUnknown()));
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create(HomeLayer.Seed,
            new Dictionary<string, FileFingerprint> { ["a"] = file, ["a/b"] = file }, [], NoUnknown()));
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create(HomeLayer.Seed,
            new Dictionary<string, FileFingerprint> { ["a"] = file }, ["a"], NoUnknown()));
        Assert.Throws<ArgumentException>(() =>
            HomeLayerSnapshot.Create(HomeLayer.Seed, NoFiles(), ["../a"], NoUnknown()));
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create(HomeLayer.Seed,
            new Dictionary<string, FileFingerprint> { ["a"] = new("bad", false) }, [], NoUnknown()));
        // An incomplete listing is of a directory the layer has; any other unknown path isn't otherwise named.
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create(HomeLayer.Seed, NoFiles(), [],
            new Dictionary<string, SourceProblem> { ["a"] = SourceProblem.IncompleteListing }));
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create(HomeLayer.Seed, NoFiles(), ["a"],
            new Dictionary<string, SourceProblem> { ["a"] = SourceProblem.Unreadable }));
        Assert.Throws<ArgumentException>(() => HomeLayerSnapshot.Create((HomeLayer)4, NoFiles(), [], NoUnknown()));

        var valid = HomeLayerSnapshot.Create(HomeLayer.Seed, new Dictionary<string, FileFingerprint> { ["a/b"] = file },
            ["a"], new Dictionary<string, SourceProblem> { ["a/c"] = SourceProblem.Collision });
        Assert.True(valid.TryFindUnknown("a/c", out var root, out var problem));
        Assert.Equal(("a/c", SourceProblem.Collision), (root, problem));
        Assert.False(valid.TryFindUnknown("a/b", out _, out _));
    }

    [Fact]
    public void SourcesTakeOneSnapshotForEachLayer()
    {
        var defaults = HomeLayerSnapshot.Empty(HomeLayer.Defaults);
        var inherited = HomeLayerSnapshot.Unavailable(HomeLayer.Inherited, SourceProblem.Unreadable);
        var seed = HomeLayerSnapshot.Empty(HomeLayer.Seed);

        Assert.Throws<ArgumentException>(() => new HomeSources([defaults, inherited, seed, seed]));
        // A layer left out isn't taken to be empty, which would withdraw all it supplied.
        Assert.Throws<ArgumentException>(() => new HomeSources([defaults, seed]));
        Assert.IsType<SourceWinner.Unknown>(new HomeSources([seed, inherited, defaults]).Resolve(".bashrc"));
    }
}
