using BenchmarkDotNet.Attributes;
using Pen.Shared.Egress;

namespace Pen.Proxy.Benchmarks;

/// <summary>Deciding on one host, normalization included, against a policy the size of a busy session's.</summary>
[MemoryDiagnoser]
public class EgressPolicyBenchmarks
{
    private readonly EgressPolicy _policy = new(
        [.. Enumerable.Range(0, 300).Select(i => $"h{i}.example.com"), ".github.com", ".nuget.org", "pypi.org"],
        open: true,
        [.. Enumerable.Range(0, 50).Select(i => $"d{i}.example.org"), "gist.github.com"],
        []);

    /// <summary>Gets or sets the host the agent asked for.</summary>
    [Params("pypi.org", "Codeload.GitHub.com.", "a.b.c.d.e.nuget.org", "gist.github.com", "unlisted.example.net",
        "0x7f.0.0.1")]
    public string Host { get; set; } = "";

    [Benchmark]
    public bool Decide() => _policy.Decide(Host) is EgressDecision.AllowedByName or EgressDecision.AllowedByOpenEgress;
}
