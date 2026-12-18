using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pen.Proxy.Configuration;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;
using Pen.Shared.Egress;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public partial class ProxyOptionsLoaderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void AnEmptyObjectKeepsEveryDefault()
    {
        using var dir = new TempDir();

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, "{}"));

        Assert.Empty(options.Features);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownTimeout);
        Assert.Equal(ControlOptions.DefaultSocketPath, options.Control.SocketPath);
        Assert.Equal(4096, options.Events.SubscriberCapacity);
        Assert.Null(options.Events.Directory);
        Assert.Equal(16 * 1024 * 1024, options.Events.MaxFileBytes);
        Assert.Equal(16, options.Control.MaxConnections);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Control.HandshakeTimeout);
        Assert.Equal(0, options.Policy.Revision);
        Assert.Equal(EgressDecision.NotAllowed, options.Policy.CreatePolicy().Decide("example.com"));
        Assert.Equal(ProxyConfigFile.InternalNetwork, options.Egress.ListenAddress);
        Assert.Equal(3128, options.Egress.Port);
        Assert.Equal(512, options.Egress.MaxConnections);
        Assert.Equal(64 * 1024, options.Egress.MaxRequestHeaderBytes);
        Assert.Equal(64 * 1024, options.Egress.MaxResponseHeaderBytes);
        Assert.Equal(TimeSpan.FromMinutes(1), options.Egress.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Egress.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), options.Egress.IdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), options.Egress.Ask.HoldTimeout);
        Assert.Equal(128, options.Egress.Ask.MaxHeldConnections);
        Assert.Equal(32, options.Egress.Ask.MaxAsks);
        Assert.Equal(512, options.GitFilter.MaxKeptDescriptors);
        Assert.Equal(TimeSpan.FromSeconds(1), options.GitFilter.KeptDescriptorIdleTimeout);
        Assert.Equal(4096, options.GitFilter.MaxCachedDirectories);
        Assert.Equal(TimeSpan.FromSeconds(2), options.GitFilter.RacyListingWindow);
        Assert.Equal(TimeSpan.FromSeconds(1), options.GitFilter.UntrustedListingLifetime);
        Assert.Equal(256 * 1024 * 1024, options.GitFilter.MaxIndexSize);
        Assert.Equal(TimeSpan.FromMilliseconds(400), options.GitFilter.SnapshotPatience);
        Assert.Equal(TimeSpan.FromSeconds(1), options.GitFilter.ExportCheckInterval);
        Assert.Equal(4, options.GitFilter.MaxSupersededVersions);
        Assert.Equal(1 << 26, options.GitFilter.MaxSnapshotBytes);
        Assert.Equal(16, options.GitFilter.MaxConcurrentRequests);
        Assert.Equal(32, options.GitFilter.MaxBufferPairs);
        Assert.Equal(4096, options.GitFilter.MaxOpenFiles);
        Assert.Null(options.Watcher.Tree);
        Assert.Null(options.Watcher.GitDir);
        Assert.Empty(options.Watcher.Kept);
        Assert.Equal(65536, options.Watcher.MaxPendingNotices);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Watcher.RewatchInterval);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Watcher.GitFilePatience);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Watcher.MaxLag);
        Assert.Equal("/run/pen-proxy", options.Watcher.CanaryDirectory);
    }

    [Fact]
    public void LoadsTheProxyJsonPenWritesForASession()
    {
        using var dir = new TempDir();
        var policy = new EgressPolicy([".github.com"], open: true, deny: ["gist.github.com"], ["api.example.com"]);
        var file = ProxyConfigFile.ForSession("/var/log/pen-proxy", policy, revision: 7,
            new("/home/u/project", "/home/u/project/.git", []),
            new([new("/home/u/project/.git"), new("/home/u/project/lib", ProxyConfigFile.WorkingTreeKind)]));

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(
            dir, JsonSerializer.Serialize(file, ProxyConfigJson.Default.ProxyConfigFile)));

        Assert.Equal(["control", "egress", "watcher", "git-filter"], options.Features);
        Assert.All(options.Features, name => Assert.Contains(ProxyFeatures.All, feature => feature.Name == name));
        Assert.Equal("/home/u/project", options.Watcher.Tree);
        Assert.Equal("/home/u/project/.git", options.Watcher.GitDir);
        Assert.Empty(options.Watcher.Kept);
        Assert.Collection(
            options.GitFilter.Exports,
            export =>
            {
                Assert.Equal("/home/u/project/.git", export.Root);
                Assert.Equal(GitFilterExportKind.GitDir, export.Kind);
            },
            export =>
            {
                Assert.Equal("/home/u/project/lib", export.Root);
                Assert.Equal(GitFilterExportKind.WorkingTree, export.Kind);
            });
        Assert.Equal(ProxyConfigFile.InternalNetwork, options.Egress.ListenAddress);
        Assert.Equal("/var/log/pen-proxy", options.Events.Directory);
        Assert.Equal(7, options.Policy.Revision);
        Assert.Equal([".github.com"], options.Policy.NamedAllow);
        Assert.True(options.Policy.Open);
        Assert.Equal(["gist.github.com"], options.Policy.Deny);
        Assert.Equal(["api.example.com"], options.Policy.ToolDomains);
        Assert.Equal(EgressDecision.Denied, options.Policy.CreatePolicy().Decide("gist.github.com"));
    }

    [Fact]
    public void LoadsTheProxyJsonPenWritesForASessionOutsideARepo()
    {
        using var dir = new TempDir();
        var policy = new EgressPolicy([], open: false, deny: [], []);
        var file = ProxyConfigFile.ForSession("/var/log/pen-proxy", policy, revision: 1,
            new("/home/u/plain", null, []), gitFilter: null);

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(
            dir, JsonSerializer.Serialize(file, ProxyConfigJson.Default.ProxyConfigFile)));

        Assert.Equal(["control", "egress", "watcher"], options.Features);
        Assert.Equal("/home/u/plain", options.Watcher.Tree);
        Assert.Null(options.Watcher.GitDir);
        Assert.Empty(options.GitFilter.Exports);
    }

    [Fact]
    public void BindsEverySetting()
    {
        using var dir = new TempDir();
        const string json = """
            {
              "Features": ["a", "b"],
              "ShutdownTimeout": "00:00:01.500",
              "Control": { "SocketPath": "/run/x/control.sock", "MaxConnections": 3, "HandshakeTimeout": "00:00:02" },
              "Events": { "SubscriberCapacity": 8, "Directory": "/run/pen-proxy/events", "MaxFileBytes": 4096 },
              "Egress": {
                "ListenAddress": "172.30.0.2",
                "Port": 8080,
                "MaxConnections": 7,
                "MaxRequestHeaderBytes": 2048,
                "MaxResponseHeaderBytes": 3072,
                "RequestTimeout": "00:00:03",
                "ConnectTimeout": "00:00:04",
                "IdleTimeout": "00:00:05",
                "Ask": { "HoldTimeout": "00:00:06", "MaxHeldConnections": 6, "MaxAsks": 2 }
              },
              "Policy": {
                "Revision": 12,
                "NamedAllow": ["github.com", ".example.com"],
                "Open": true,
                "Deny": [".bad.example.com"],
                "ToolDomains": ["github.com"]
              }
            }
            """;

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Equal(["a", "b"], options.Features);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), options.ShutdownTimeout);
        Assert.Equal("/run/x/control.sock", options.Control.SocketPath);
        Assert.Equal(8, options.Events.SubscriberCapacity);
        Assert.Equal("/run/pen-proxy/events", options.Events.Directory);
        Assert.Equal(4096, options.Events.MaxFileBytes);
        Assert.Equal(3, options.Control.MaxConnections);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Control.HandshakeTimeout);
        Assert.Equal(12, options.Policy.Revision);
        Assert.Equal(["github.com", ".example.com"], options.Policy.NamedAllow);
        Assert.True(options.Policy.Open);
        Assert.Equal([".bad.example.com"], options.Policy.Deny);
        Assert.Equal(["github.com"], options.Policy.ToolDomains);
        Assert.Equal("172.30.0.2", options.Egress.ListenAddress);
        Assert.Equal(8080, options.Egress.Port);
        Assert.Equal(7, options.Egress.MaxConnections);
        Assert.Equal(2048, options.Egress.MaxRequestHeaderBytes);
        Assert.Equal(3072, options.Egress.MaxResponseHeaderBytes);
        Assert.Equal(TimeSpan.FromSeconds(3), options.Egress.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(4), options.Egress.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Egress.IdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(6), options.Egress.Ask.HoldTimeout);
        Assert.Equal(6, options.Egress.Ask.MaxHeldConnections);
        Assert.Equal(2, options.Egress.Ask.MaxAsks);
        var policy = options.Policy.CreatePolicy();
        Assert.Equal(EgressDecision.Denied, policy.Decide("x.bad.example.com"));
        Assert.Equal(EgressDecision.AllowedByName, policy.Decide("a.example.com"));
    }

    [Theory]
    [InlineData("""{ "Unknown": 1 }""", "Unknown")]
    [InlineData("""{ "Unknown": null }""", "Unknown")]
    [InlineData("""{ "Control": { "Unknown": [] } }""", "Unknown")]
    [InlineData("""{ "Control": { "Socket": "/x" } }""", "Socket")]
    [InlineData("""{ "ShutdownTimeout": "soon" }""", "ShutdownTimeout")]
    [InlineData("""{ "Events": { "SubscriberCapacity": "many" } }""", "SubscriberCapacity")]
    [InlineData("""{ "Events": { "SubscriberCapacity": 0 } }""", "SubscriberCapacity")]
    [InlineData("""{ "Events": { "Directory": "events" } }""", "Events:Directory")]
    [InlineData("""{ "Events": { "Directory": "" } }""", "Events:Directory")]
    [InlineData("""{ "Events": { "Directory": null } }""", "Events:Directory")]
    [InlineData("""{ "Events": { "MaxFileBytes": 1023 } }""", "MaxFileBytes")]
    [InlineData("""{ "Events": { "MaxFileBytes": 1073741825 } }""", "MaxFileBytes")]
    [InlineData("""{ "Control": { "SocketPath": "" } }""", "SocketPath")]
    [InlineData("""{ "ShutdownTimeout": "-00:00:01" }""", "ShutdownTimeout")]
    [InlineData("""{ "ShutdownTimeout": "00:05:01" }""", "ShutdownTimeout")]
    [InlineData("""{ "Control": { "MaxConnections": 0 } }""", "MaxConnections")]
    [InlineData("""{ "Control": { "HandshakeTimeout": "00:00:00" } }""", "HandshakeTimeout")]
    [InlineData("""{ "Control": { "HandshakeTimeout": "00:05:01" } }""", "HandshakeTimeout")]
    [InlineData("""{ "Policy": { "Revision": -1 } }""", "Revision")]
    [InlineData("""{ "Policy": { "NamedAllow": ["*"] } }""", "Policy")]
    [InlineData("""{ "Policy": { "NamedAllow": ["Example.com"] } }""", "Example.com")]
    [InlineData("""{ "Policy": { "Deny": ["10.0.0.1"] } }""", "10.0.0.1")]
    [InlineData("""{ "Policy": { "Open": "yes" } }""", "Open")]
    [InlineData("""{ "Egress": { "Unknown": 1 } }""", "Unknown")]
    [InlineData("""{ "Egress": { "ListenAddress": "proxy" } }""", "Egress:ListenAddress")]
    [InlineData("""{ "Egress": { "ListenAddress": "" } }""", "ListenAddress")]
    [InlineData("""{ "Egress": { "Port": 65536 } }""", "Port")]
    [InlineData("""{ "Egress": { "Port": -1 } }""", "Port")]
    [InlineData("""{ "Egress": { "MaxConnections": 0 } }""", "MaxConnections")]
    [InlineData("""{ "Egress": { "MaxRequestHeaderBytes": 1023 } }""", "MaxRequestHeaderBytes")]
    [InlineData("""{ "Egress": { "MaxResponseHeaderBytes": 1023 } }""", "MaxResponseHeaderBytes")]
    [InlineData("""{ "Egress": { "RequestTimeout": "00:00:00" } }""", "Egress:RequestTimeout")]
    [InlineData("""{ "Egress": { "ConnectTimeout": "-00:00:01" } }""", "Egress:ConnectTimeout")]
    [InlineData("""{ "Egress": { "IdleTimeout": "1.00:00:01" } }""", "Egress:IdleTimeout")]
    [InlineData("""{ "Egress": { "Ask": { "Unknown": 1 } } }""", "Unknown")]
    [InlineData("""{ "Egress": { "Ask": { "HoldTimeout": "00:00:00" } } }""", "Egress:Ask:HoldTimeout")]
    [InlineData("""{ "Egress": { "Ask": { "HoldTimeout": "1.00:00:01" } } }""", "Egress:Ask:HoldTimeout")]
    [InlineData("""{ "Egress": { "Ask": { "MaxHeldConnections": -1 } } }""", "MaxHeldConnections")]
    [InlineData("""{ "Egress": { "Ask": { "MaxAsks": 0 } } }""", "MaxAsks")]
    [InlineData("""{ "Egress": { "Ask": { "MaxAsks": 4097 } } }""", "MaxAsks")]
    [InlineData("""{ "Egress": { "MaxConnections": 128 } }""",
        "Egress:Ask:MaxHeldConnections must be below Egress:MaxConnections (128)")]
    [InlineData("""{ "Egress": { "MaxConnections": 8, "Ask": { "MaxHeldConnections": 8 } } }""",
        "Egress:Ask:MaxHeldConnections must be below Egress:MaxConnections (8)")]
    [InlineData("""{ "Egress": { "Ask": "on" } }""", "Ask")]
    [InlineData("""{ "GitFilter": { "Unknown": 1 } }""", "Unknown")]
    [InlineData("""{ "Features": ["git-filter"] }""", "GitFilter:Exports must name an export")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Kind": "GitDir" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "w/.git" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/.git/" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w//.git" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/./.git" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/x/../.git" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/.git\n/etc" }] } }""", "GitFilter:Exports:0:Root")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/.git" }, { "Root": "/w/.git" }] } }""",
        "GitFilter:Exports:1:Root repeats")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/sub" }, { "Root": "/w/sub/inner" }] } }""",
        "GitFilter:Exports:1:Root is inside another export")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/sub/inner" }, { "Root": "/w/sub" }] } }""",
        "GitFilter:Exports:0:Root is inside another export")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/.git", "Kind": "7" }] } }""",
        "GitFilter:Exports:0:Kind")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/w/.git", "Kind": "Tree" }] } }""", "Kind")]
    [InlineData("""{ "GitFilter": { "Exports": { "Root": "/w/.git" } } }""", "GitFilter:Exports must be a list")]
    [InlineData("""{ "GitFilter": { "MaxKeptDescriptors": 0 } }""", "MaxKeptDescriptors")]
    [InlineData("""{ "GitFilter": { "MaxCachedDirectories": 0 } }""", "MaxCachedDirectories")]
    [InlineData("""{ "GitFilter": { "MaxConcurrentRequests": 0 } }""", "MaxConcurrentRequests")]
    [InlineData("""{ "GitFilter": { "MaxBufferPairs": 0 } }""", "MaxBufferPairs")]
    [InlineData("""{ "GitFilter": { "MaxBufferPairs": 1025 } }""", "MaxBufferPairs")]
    [InlineData("""{ "GitFilter": { "MaxOpenFiles": 0 } }""", "MaxOpenFiles")]
    [InlineData("""{ "GitFilter": { "MaxIndexSize": 1048575 } }""", "MaxIndexSize")]
    [InlineData("""{ "GitFilter": { "MaxIndexSize": 1073741825 } }""", "MaxIndexSize")]
    [InlineData("""{ "GitFilter": { "KeptDescriptorIdleTimeout": "0:0:0" } }""", "GitFilter:KeptDescriptor")]
    [InlineData("""{ "GitFilter": { "KeptDescriptorIdleTimeout": "0:0:0.001" } }""", "GitFilter:KeptDescriptor")]
    [InlineData("""{ "GitFilter": { "KeptDescriptorIdleTimeout": "0:0:0.999" } }""", "GitFilter:KeptDescriptor")]
    [InlineData("""{ "GitFilter": { "KeptDescriptorIdleTimeout": "0:1:1" } }""", "GitFilter:KeptDescriptor")]
    [InlineData("""{ "GitFilter": { "RacyListingWindow": "-00:00:01" } }""", "GitFilter:RacyListingWindow")]
    [InlineData("""{ "GitFilter": { "RacyListingWindow": "00:00:00" } }""", "GitFilter:RacyListingWindow")]
    [InlineData("""{ "GitFilter": { "RacyListingWindow": "00:00:00.999" } }""", "GitFilter:RacyListingWindow")]
    [InlineData("""{ "GitFilter": { "RacyListingWindow": "00:01:01" } }""", "GitFilter:RacyListingWindow")]
    [InlineData("""{ "GitFilter": { "UntrustedListingLifetime": "-00:00:00.001" } }""", "GitFilter:Untrusted")]
    [InlineData("""{ "GitFilter": { "UntrustedListingLifetime": "00:01:01" } }""", "GitFilter:Untrusted")]
    [InlineData("""{ "GitFilter": { "ExportCheckInterval": "00:00:00.099" } }""", "GitFilter:ExportCheckInterval")]
    [InlineData("""{ "GitFilter": { "ExportCheckInterval": "00:01:01" } }""", "GitFilter:ExportCheckInterval")]
    [InlineData("""{ "GitFilter": { "SnapshotPatience": "-00:00:00.001" } }""", "GitFilter:SnapshotPatience")]
    [InlineData("""{ "GitFilter": { "SnapshotPatience": "00:00:05.001" } }""", "GitFilter:SnapshotPatience")]
    [InlineData("""{ "GitFilter": { "MaxSupersededVersions": 0 } }""", "MaxSupersededVersions")]
    [InlineData("""{ "GitFilter": { "MaxSupersededVersions": 65 } }""", "MaxSupersededVersions")]
    [InlineData("""{ "GitFilter": { "MaxSnapshotBytes": 1048575 } }""", "MaxSnapshotBytes")]
    [InlineData("""{ "Watcher": { "Unknown": 1 } }""", "Unknown")]
    [InlineData("""{ "Features": ["watcher"] }""", "Watcher:Tree must be set")]
    [InlineData("""{ "Watcher": { "Tree": "tree" } }""", "Watcher:Tree")]
    [InlineData("""{ "Watcher": { "Tree": "" } }""", "Watcher:Tree")]
    [InlineData("""{ "Watcher": { "GitDir": "tree/.git" } }""", "Watcher:GitDir")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "GitDir": "/w/t/" } }""", "Watcher:GitDir must not be")]
    [InlineData("""{ "Watcher": { "Kept": ["a/.git", "/a/.git"] } }""", "Watcher:Kept:1")]
    [InlineData("""{ "Watcher": { "Kept": ["a/b"] } }""", "Watcher:Kept:0")]
    [InlineData("""{ "Watcher": { "Kept": ["a//.git"] } }""", "Watcher:Kept:0")]
    [InlineData("""{ "Watcher": { "Kept": ["a/../.git"] } }""", "Watcher:Kept:0")]
    [InlineData("""{ "Watcher": { "Kept": ["./.git"] } }""", "Watcher:Kept:0")]
    [InlineData("""{ "Watcher": { "Kept": ["a/.git/"] } }""", "Watcher:Kept:0")]
    [InlineData("""{ "Watcher": { "Kept": ["a/.git\u0000"] } }""", "Watcher:Kept:0")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "Kept": ["a/.git"] } }""", "Watcher:Kept:0 must be the root of")]
    [InlineData(
        """{ "Watcher": { "Tree": "/t", "Kept": ["a/.git"] }, "GitFilter": { "Exports": [{ "Root": "/t/a/.git" }]}}""",
        "Watcher:Kept:0 must be the root of a pinned")]
    [InlineData(
        """{ "GitFilter": { "Exports": [{ "Root": "/w/t/a", "Kind": "WorkingTree", "Pinned": true }] } }""",
        "GitFilter:Exports:0:Pinned")]
    [InlineData(
        """{ "GitFilter": { "Exports": [{ "Root": "/w/t/a", "Kind": "WorkingTree", "Worktrees": ["x"] }] } }""",
        "GitFilter:Exports:0:Worktrees and MainWorktree")]
    [InlineData(
        """{ "GitFilter": { "Exports": [{ "Root": "/w/t/a", "Kind": "WorkingTree", "MainWorktree": false }] } }""",
        "GitFilter:Exports:0:Worktrees and MainWorktree")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/r/.git", "Worktrees": ["a/b"] }] } }""",
        "GitFilter:Exports:0:Worktrees:0")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/r/.git", "Worktrees": ["a", ".."] }] } }""",
        "GitFilter:Exports:0:Worktrees:1")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/r/.git", "Worktrees": [""] }] } }""",
        "GitFilter:Exports:0:Worktrees:0")]
    [InlineData("""{ "GitFilter": { "Exports": [{ "Root": "/r/.git", "Worktrees": ["a\nb"] }] } }""",
        "GitFilter:Exports:0:Worktrees:0")]
    [InlineData("""{ "Watcher": { "KeptFiles": [{ "Path": "a/b", "Content": "gitdir: /x" }] } }""",
        "Watcher:KeptFiles:0:Path")]
    [InlineData("""{ "Watcher": { "KeptFiles": [{ "Path": "/a/.git", "Content": "gitdir: /x" }] } }""",
        "Watcher:KeptFiles:0:Path")]
    [InlineData("""{ "Watcher": { "KeptFiles": [{ "Content": "gitdir: /x" }] } }""", "Watcher:KeptFiles:0:Path")]
    [InlineData("""{ "Watcher": { "KeptFiles": [{ "Path": "a/.git" }] } }""", "Watcher:KeptFiles:0:Content")]
    [InlineData("""{ "Watcher": { "KeptFiles": [{ "Path": "a/.git", "Content": "" }] } }""",
        "Watcher:KeptFiles:0:Content")]
    [InlineData("""{ "Watcher": { "KeptFiles": [{ "Path": "a/.git", "Content": "x\u0000" }] } }""",
        "Watcher:KeptFiles:0:Content")]
    [InlineData(
        """{ "Watcher": { "KeptFiles": [{ "Path": "a/.git", "Content": "x" }, """ +
            """{ "Path": "a/.GIT", "Content": "y" }] }}""",
        "Watcher:KeptFiles:1:Path is in the same directory")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "CommonDirs": ["/r/.git"] } }""",
        "Watcher:CommonDirs:0 must be the root of a pinned GitFilter export outside")]
    [InlineData(
        """{ "Watcher": { "Tree": "/w/t", "CommonDirs": ["/w/t/r/.git"] }, """ +
            """ "GitFilter": { "Exports": [{ "Root": "/w/t/r/.git", "Pinned": true }] } }""",
        "Watcher:CommonDirs:0 must be the root of a pinned GitFilter export outside")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "LinkDirs": ["/w/t/links"] } }""", "Watcher:LinkDirs:0")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "LinkDirs": ["/w"] } }""", "Watcher:LinkDirs:0")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "LinkDirs": ["links"] } }""", "Watcher:LinkDirs:0")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "LinkDirs": ["/l/../links"] } }""", "Watcher:LinkDirs:0")]
    [InlineData("""{ "Watcher": { "MaxPendingNotices": 1023 } }""", "MaxPendingNotices")]
    [InlineData("""{ "Watcher": { "RewatchInterval": "00:00:00.099" } }""", "Watcher:RewatchInterval")]
    [InlineData("""{ "Watcher": { "RewatchInterval": "00:01:00.001" } }""", "Watcher:RewatchInterval")]
    [InlineData("""{ "Watcher": { "GitFilePatience": "-00:00:00.001" } }""", "Watcher:GitFilePatience")]
    [InlineData("""{ "Watcher": { "GitFilePatience": "00:00:10.001" } }""", "Watcher:GitFilePatience")]
    [InlineData("""{ "Watcher": { "MaxLag": "00:00:00.099" } }""", "Watcher:MaxLag")]
    [InlineData("""{ "Watcher": { "MaxLag": "00:01:00.001" } }""", "Watcher:MaxLag")]
    [InlineData("""{ "Watcher": { "CanaryDirectory": "run/pen-proxy" } }""", "Watcher:CanaryDirectory")]
    [InlineData("""{ "Watcher": { "CanaryDirectory": "" } }""", "Watcher:CanaryDirectory")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "CanaryDirectory": "/w/t" } }""", "Watcher:CanaryDirectory")]
    [InlineData("""{ "Watcher": { "Tree": "/w/t", "CanaryDirectory": "/w/t/c/" } }""", "Watcher:CanaryDirectory")]
    [InlineData("""{ "Watcher": { "Tree": "/", "CanaryDirectory": "/run" } }""", "Watcher:CanaryDirectory")]
    public void RefusesAnInvalidSetting_NamingIt(string json, string named)
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir, json);

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.StartsWith($"invalid {path}: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindsTheWatchersSettings()
    {
        using var dir = new TempDir();
        const string json = """
            {
              "Features": ["watcher"],
              "Watcher": {
                "Tree": "/work/project",
                "GitDir": "/work/project/.git",
                "Kept": ["vendor/lib/.git", "a/b/.GIT"],
                "MaxPendingNotices": 2048,
                "RewatchInterval": "00:00:00.250",
                "GitFilePatience": "00:00:00",
                "MaxLag": "00:00:02"
              },
              "GitFilter": {
                "Exports": [
                  { "Root": "/work/project/vendor/lib/.git", "Pinned": true },
                  { "Root": "/work/project/a/b/.GIT", "Pinned": true }
                ]
              }
            }
            """;

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Equal("/work/project", options.Watcher.Tree);
        Assert.Equal("/work/project/.git", options.Watcher.GitDir);
        Assert.Equal(["vendor/lib/.git", "a/b/.GIT"], options.Watcher.Kept);
        Assert.Equal(2048, options.Watcher.MaxPendingNotices);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.Watcher.RewatchInterval);
        Assert.Equal(TimeSpan.Zero, options.Watcher.GitFilePatience);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Watcher.MaxLag);
        Assert.Contains(ProxyFeatures.All, feature => feature.Name == "watcher");
    }

    [Fact]
    public void BindsTheWorktreeSettings()
    {
        using var dir = new TempDir();
        const string json = """
            {
              "Features": ["watcher", "git-filter"],
              "Watcher": {
                "Tree": "/work/ws",
                "KeptFiles": [
                  { "Path": ".git", "Content": "gitdir: /work/main/.git/worktrees/ws\n" },
                  { "Path": "a/.git", "Content": "gitdir: /work/links/a\n" }
                ]
              },
              "GitFilter": {
                "Exports": [
                  { "Root": "/work/main/.git", "Pinned": true, "Worktrees": ["ws", "a"], "MainWorktree": false }
                ]
              }
            }
            """;

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Equal([(".git", "gitdir: /work/main/.git/worktrees/ws\n"), ("a/.git", "gitdir: /work/links/a\n")],
            options.Watcher.KeptFiles.Select(kept => (kept.Path, kept.Content)));
        var export = Assert.Single(options.GitFilter.Exports);
        Assert.Equal(["ws", "a"], export.Worktrees);
        Assert.False(export.MainWorktree);
        Assert.True(export.Pinned);
    }

    [Fact]
    public void BindsTheGitFiltersExports()
    {
        using var dir = new TempDir();
        const string json = """
            {
              "Features": ["git-filter"],
              "GitFilter": {
                "Exports": [
                  { "Root": "/work/project/.git" },
                  { "Root": "/work/project/lib", "Kind": "WorkingTree" },
                  { "Root": "/work/project/vendor/x/.git", "Pinned": true }
                ]
              }
            }
            """;

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Collection(
            options.GitFilter.Exports,
            export =>
            {
                Assert.Equal("/work/project/.git", export.Root);
                Assert.Equal((GitFilterExportKind.GitDir, false), (export.Kind, export.Pinned));
                Assert.Empty(export.Worktrees);
                Assert.True(export.MainWorktree);
            },
            export =>
            {
                Assert.Equal("/work/project/lib", export.Root);
                Assert.Equal((GitFilterExportKind.WorkingTree, false), (export.Kind, export.Pinned));
            },
            export =>
            {
                Assert.Equal("/work/project/vendor/x/.git", export.Root);
                Assert.Equal((GitFilterExportKind.GitDir, true), (export.Kind, export.Pinned));
            });
        Assert.Contains(ProxyFeatures.All, feature => feature.Name == "git-filter");
    }

    [Theory]
    [InlineData(ProxyConfigFile.MaxExports, true)]
    [InlineData(ProxyConfigFile.MaxExports + 1, false)]
    public void TakesAtMostMaxExports(int count, bool takes)
    {
        using var dir = new TempDir();
        var exports = string.Join(", ", Enumerable.Range(0, count).Select(i => $$"""{ "Root": "/p/r{{i}}/.git" }"""));
        var path = TestProxyHost.WriteConfig(dir, $$"""{ "GitFilter": { "Exports": [{{exports}}] } }""");

        if (takes)
        {
            Assert.Equal(count, ProxyOptionsLoader.Load(path).GitFilter.Exports.Count);
            return;
        }
        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));
        Assert.Contains($"GitFilter:Exports must name at most {ProxyConfigFile.MaxExports}", error.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void AcceptsTheSnapshotPatienceAtItsBounds(int seconds)
    {
        using var dir = new TempDir();
        var json = $$"""{ "GitFilter": { "SnapshotPatience": "{{TimeSpan.FromSeconds(seconds)}}" } }""";

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Equal(TimeSpan.FromSeconds(seconds), options.GitFilter.SnapshotPatience);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public void AcceptsTheUntrustedListingLifetimeAtItsBounds(int seconds)
    {
        using var dir = new TempDir();
        var json = $$"""{ "GitFilter": { "UntrustedListingLifetime": "{{TimeSpan.FromSeconds(seconds)}}" } }""";

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Equal(TimeSpan.FromSeconds(seconds), options.GitFilter.UntrustedListingLifetime);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public void AcceptsTheGitFiltersTimeSpansAtTheirBounds(int seconds)
    {
        using var dir = new TempDir();
        var span = TimeSpan.FromSeconds(seconds);
        var json = $$"""
            { "GitFilter": { "KeptDescriptorIdleTimeout": "{{span}}", "RacyListingWindow": "{{span}}" } }
            """;

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Equal(span, options.GitFilter.KeptDescriptorIdleTimeout);
        Assert.Equal(span, options.GitFilter.RacyListingWindow);
    }

    [Theory]
    [InlineData("""{ "Features": "egress" }""", "Features must be a list")]
    [InlineData("""{ "Control": "x" }""", "Control must be an object")]
    [InlineData("""{ "Events": 5 }""", "Events must be an object")]
    [InlineData("""{ "Control": [] }""", "Control must be an object")]
    [InlineData("""{ "Features": "" }""", "Features must be a list")]
    [InlineData("""{ "ShutdownTimeout": { "a": 1 } }""", "ShutdownTimeout must be a value")]
    [InlineData("""{ "ShutdownTimeout": [] }""", "ShutdownTimeout must be a value")]
    [InlineData("""{ "Events": { "SubscriberCapacity": { "x": 1 } } }""", "Events:SubscriberCapacity must be a value")]
    [InlineData("""{ "Control": { "SocketPath": { "x": 1 } } }""", "Control:SocketPath must be a value")]
    [InlineData("""{ "control": { "socketPath": [ "/x" ] } }""", "control:socketPath must be a value")]
    [InlineData("""{ "Features": [ [ "egress" ] ] }""", "Features:0 must be a value")]
    [InlineData("""{ "Features": [ { "Name": "egress" } ] }""", "Features:0 must be a value")]
    [InlineData("""{ "Features": null }""", "Features must not be null")]
    [InlineData("""{ "Features": [ null ] }""", "Features:0 must not be null")]
    [InlineData("""{ "Control": null }""", "Control must not be null")]
    [InlineData("""{ "ShutdownTimeout": null }""", "ShutdownTimeout must not be null")]
    [InlineData("""{ "Events": { "SubscriberCapacity": null } }""", "Events:SubscriberCapacity must not be null")]
    [InlineData("""{ "Features": [""] }""", "Features:0 must not be empty")]
    [InlineData("""{ "Policy": { "Deny": ["a.com", ""] } }""", "Policy:Deny:1 must not be empty")]
    [InlineData("""{ "Control:SocketPath": { "x": 1 } }""", "'Control:SocketPath' isn't a setting name")]
    [InlineData("""{ "Control": { "Socket:Path": "/x" } }""", "'Socket:Path' in Control isn't a setting name")]
    [InlineData("""{ "": 1 }""", "'' isn't a setting name")]
    [InlineData("""{ "Features": ["a", "b"], "Features": [] }""", "Features is repeated")]
    [InlineData("""{ "Features": [], "features": ["a"] }""", "features is repeated")]
    [InlineData("""{ "Control": {}, "Control": { "SocketPath": "/x" } }""", "Control is repeated")]
    [InlineData("""{ "Policy": { "Deny": [], "deny": ["a.com"] } }""", "Policy:deny is repeated")]
    public void RefusesJsonOfTheWrongKind(string json, string reason)
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir, json);

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.Equal($"invalid {path}: {reason}", error.Message);
    }

    [Theory]
    [InlineData("""{ "Inner": { "Deeper": 1 } }""", "Inner:Deeper must be an object")]
    [InlineData("""{ "Inner": { "Items": "x" } }""", "Inner:Items must be a list")]
    [InlineData("""{ "Inner": { "Items": [ { "Name": "a" }, "b" ] } }""", "Inner:Items:1 must be an object")]
    [InlineData("""{ "inner": { "deeper": "x" } }""", "inner:deeper must be an object")]
    [InlineData("""{ "Inner": { "Items": [ { "Name": { "a": 1 } } ] } }""", "Inner:Items:0:Name must be a value")]
    [InlineData("""{ "Inner": { "Items": [ { "name": [] } ] } }""", "Inner:Items:0:name must be a value")]
    [InlineData("""{ "Inner": { "Items": [ null ] } }""", "Inner:Items:0 must not be null")]
    public void RefusesJsonOfTheWrongKind_AtAnyDepth(string json, string reason)
    {
        using var document = JsonDocument.Parse(json);

        var error = Assert.Throws<ProxyConfigurationException>(() =>
            ProxyOptionsLoader.RejectMisshapenValues("proxy.json", document.RootElement, NestedShape.Default.Outer));

        Assert.Equal($"invalid proxy.json: {reason}", error.Message);
    }

    [Theory]
    [InlineData("""{ "Inner": { "Deeper": { "Name": "a" }, "Items": [ { "Name": "b" } ] }, "Name": "c" }""")]
    [InlineData("""{ "Inner": { "Deeper": {}, "Items": [] } }""")]
    [InlineData("""{ "Unknown": null, "Inner": { "Other": [ { } ] } }""")]
    public void AcceptsObjectsAndListsAtAnyDepth(string json)
    {
        using var document = JsonDocument.Parse(json);

        ProxyOptionsLoader.RejectMisshapenValues("proxy.json", document.RootElement, NestedShape.Default.Outer);
    }

    [Theory]
    [InlineData("""{ "Features": [] }""")]
    [InlineData("""{ "features": [], "Control": {}, "Events": {} }""")]
    public void AcceptsEmptyListsAndObjects(string json)
    {
        using var dir = new TempDir();

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, json));

        Assert.Empty(options.Features);
        Assert.Equal(ControlOptions.DefaultSocketPath, options.Control.SocketPath);
    }

    public sealed class Outer
    {
        public string Name { get; set; } = "";

        public Inner Inner { get; set; } = new();
    }

    public sealed class Inner
    {
        public Leaf Deeper { get; set; } = new();

        public List<Leaf> Items { get; set; } = [];
    }

    public sealed class Leaf
    {
        public string Name { get; set; } = "";
    }

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(Outer))]
    internal sealed partial class NestedShape : JsonSerializerContext;

    [Theory]
    [InlineData("run/control.sock", "Control:SocketPath must be an absolute path")]
    [InlineData("./control.sock", "Control:SocketPath must be an absolute path")]
    // 108 bytes: one over, counted in UTF-8 (é is two bytes).
    [InlineData("/run/é", "Control:SocketPath must be at most 107 bytes", 101)]
    public void RefusesASocketPathThatCantBeBound(string socketPath, string reason, int padding = 0)
    {
        using var dir = new TempDir();
        socketPath += new string('s', padding);
        var path = TestProxyHost.WriteConfig(dir, $$"""{ "Control": { "SocketPath": "{{socketPath}}" } }""");

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.Equal($"invalid {path}: {reason}", error.Message);
    }

    [Fact]
    public void AcceptsASocketPathOfTheLongestLength()
    {
        using var dir = new TempDir();
        var socketPath = "/" + new string('s', ControlOptions.MaxSocketPathBytes - 1);
        var path = TestProxyHost.WriteConfig(dir, $$"""{ "Control": { "SocketPath": "{{socketPath}}" } }""");

        Assert.Equal(socketPath, ProxyOptionsLoader.Load(path).Control.SocketPath);
    }

    [Fact]
    public void RefusesADirectory()
    {
        using var dir = new TempDir();

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(dir.Path));

        Assert.Equal($"can't read {dir.Path}: it's a directory", error.Message);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[1]")]
    [InlineData("""{ "ShutdownTimeout": "00:00:01", "ShutdownTimeout": "00:00:02" }""")]
    public void RefusesAFileThatIsntAJsonObject(string json)
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir, json);

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.StartsWith($"{path} isn't valid JSON", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SkipsAByteOrderMark()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "proxy.json");
        File.WriteAllBytes(path, [.. Encoding.UTF8.Preamble, .. """{ "Features": ["a"] }"""u8]);

        Assert.Equal(["a"], ProxyOptionsLoader.Load(path).Features);
    }

    [Fact]
    public void NamesTheLineOfASyntaxError()
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir, "{\n  \"Features\": [],\n  oops\n}");

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.Equal($"{path} isn't valid JSON at line 3", error.Message);
    }

    [Fact]
    public void RefusesAMissingFile()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "proxy.json");

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.Equal($"can't read {path}: no such file", error.Message);
    }

    [Theory]
    [InlineData("{ \"Features\": [\"a")]
    [InlineData(null)]
    public async Task LoadAsyncTriesAgainWhileTheFileIsTornOrMissing(string? first)
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "proxy.json");
        if (first is not null)
            File.WriteAllText(path, first);
        var time = new ManualTimeProvider(Start);

        var loading = ProxyOptionsLoader.LoadAsync(path, time, Cancellation);
        Assert.False(loading.IsCompleted);
        TestProxyHost.WriteConfig(dir, """{ "Features": ["a"] }""");
        time.Advance(ProxyOptionsLoader.TransientRetryDelay);

        Assert.Equal(["a"], (await loading.WaitAsync(Patience, Cancellation)).Features);
    }

    [Fact]
    public async Task LoadAsyncGivesUpOnceTheWindowIsOver()
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir, "{\n  \"Features\": [");
        var time = new ManualTimeProvider(Start);

        var loading = ProxyOptionsLoader.LoadAsync(path, time, Cancellation);
        // Each try after the first starts on the thread pool once the delay before it ends.
        for (var step = 0; !loading.IsCompleted && step < 10_000; step++)
        {
            time.Advance(ProxyOptionsLoader.TransientRetryDelay);
            await Task.Delay(1, Cancellation);
        }

        var error = await Assert.ThrowsAsync<ProxyConfigurationException>(() => loading);
        Assert.StartsWith($"{path} isn't valid JSON", error.Message, StringComparison.Ordinal);
        Assert.True(time.GetTimestamp() >= ProxyOptionsLoader.TransientRetryWindow.Ticks);
    }

    [Theory]
    [InlineData("""{ "ShutdownTimeout": "-00:00:01" }""")]
    [InlineData("""{ "Nope": 1 }""")]
    public void LoadAsyncDoesntWaitOnAnInvalidSetting(string json)
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir, json);

        var loading = ProxyOptionsLoader.LoadAsync(path, new ManualTimeProvider(Start), Cancellation);

        Assert.True(loading.IsFaulted);
        Assert.IsType<ProxyConfigurationException>(loading.Exception?.InnerException);
    }

    [Theory]
    [InlineData(null, ProxyOptionsLoader.DefaultPath)]
    [InlineData("", ProxyOptionsLoader.DefaultPath)]
    [InlineData("/session/proxy.json", "/session/proxy.json")]
    public void ResolvesThePathFromTheEnvironment(string? fromEnvironment, string expected) =>
        Assert.Equal(expected, ProxyOptionsLoader.ResolvePath(fromEnvironment));
}
