using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Pen.IntegrationTests;

/// <summary>The proxy's allowlist and the sandbox's network: what gets out, what doesn't, and the event log.</summary>
public sealed class ProxyNetworkTests(ProxyNetworkTests.Fixture fixture) : IClassFixture<ProxyNetworkTests.Fixture>
{
    private ProbeResult Probes => fixture.Probes;

    [Fact(DisplayName = "github.com → 200 through the proxy")]
    public void GitHubIsAllowed()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        AssertCode("github", "200", connect: false);
    }

    [Fact(DisplayName = "example.com → 403 from the proxy")]
    public void ExampleComIsDenied() => AssertCode("example", "403", connect: true);

    [Fact(DisplayName = "plain http://example.com → 403 from the proxy")]
    public void PlainHttpIsDenied() => AssertCode("plain", "403", connect: false);

    [Fact(DisplayName = "bare IP → 403 from the proxy")]
    public void BareIpIsDenied() => AssertCode("bare_ip", "403", connect: true);

    [Fact(DisplayName = "--noproxy '*' fails (fail-closed)")]
    public void NoProxyFails()
    {
        IntegrationEnvironment.SkipIfNestedUnless(HasGitHubAnswered);

        Assert.True(Probes.HasPassed("noproxy_fails"), Probes.Describe());
    }

    [Fact(DisplayName = "api.anthropic.com → 403 in a session without agents or tools (they bring their domains)")]
    public void AnthropicIsDeniedWithoutAgents() => AssertCode("api_anthropic_com", "403", connect: true);

    [Fact(DisplayName = "api.openai.com → 403 in a session without agents or tools (they bring their domains)")]
    public void OpenAiIsDeniedWithoutAgents() => AssertCode("api_openai_com", "403", connect: true);

    [Fact(DisplayName = "opencode.ai → 403 in a session without agents or tools (they bring their domains)")]
    public void OpenCodeIsDeniedWithoutAgents() => AssertCode("opencode_ai", "403", connect: true);

    [Fact(DisplayName = "registry.npmjs.org and pypi.org are allowed in a session without agents or tools (defaults)")]
    public void PackageRegistriesAreAllowedWithoutTools()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        Assert.Multiple(
            () => AssertCode("registry_npmjs_org", "200", connect: true),
            () => AssertCode("pypi_org", "200", connect: true));
    }

    [Fact(DisplayName = "port other than 443 refused for CONNECT")]
    public void OtherPortsAreRefused() => AssertCode("port_8443", "403", connect: true);

    [Fact(DisplayName = "a session leaves no anonymous volumes behind")]
    public void LeavesNoAnonymousVolumes() =>
        Assert.True(fixture.NewDanglingVolumes.Count == 0, string.Join('\n', fixture.NewDanglingVolumes));

    [Fact(DisplayName = "the proxy's name resolves inside the sandbox")]
    public void ProxyNameResolves() => Assert.True(Probes.HasPassed("proxy_resolves"), Probes.Describe());

    [Fact(DisplayName = "external names don't resolve inside the sandbox")]
    public void ExternalNamesDontResolve()
    {
        IntegrationEnvironment.SkipIfNestedUnless(HasGitHubAnswered);

        Assert.True(Probes.HasPassed("external_doesnt_resolve"), Probes.Describe());
    }

    [Fact(DisplayName = "the event log records the refusal (CONNECT example.com:443, not-allowed)")]
    public void EventLogRecordsTheRefusal() =>
        Assert.True(
            fixture.Events.Contains(new EgressEvent("CONNECT", "example.com", 443, "refused", "not-allowed")),
            DescribeEvents());

    [Fact(DisplayName = "...and the allowed request (CONNECT github.com:443, allowed by name)")]
    public void EventLogRecordsTheAllowedRequest() =>
        // Where nothing gets out (a nested run), the policy still lets it through, and the connection fails.
        Assert.True(
            fixture.Events.Any(each => each is { Method: "CONNECT", Host: "github.com", Port: 443 }
                && each.Decision != "refused"),
            DescribeEvents());

    // The entrypoint waits for the proxy by opening a connection and closing it without a request, which the proxy
    // doesn't record. A probe held open until the request timeout would be a malformed refusal with no method, one
    // sending a request without an http:// URL an unsupported one, and one sending CONNECT proxy:3128 a refusal of
    // host proxy.
    [Fact(DisplayName = "...and nothing from the entrypoint's readiness probe")]
    public void EventLogHasNoReadinessProbe() =>
        Assert.True(
            fixture.Events.Count > 0 && fixture.Events.All(each => each.Reason is not ("malformed" or "unsupported")
                && each.Method != "" && each.Host != "proxy"),
            DescribeEvents());

    [Fact(DisplayName = "first request after start succeeds 10/10 (the entrypoint waits for the proxy)")]
    public void FirstRequestAfterStartSucceeds()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        Assert.True(fixture.FirstRequestFailures.Count == 0, string.Join("\n\n", fixture.FirstRequestFailures));
    }

    private string DescribeEvents() => $"events:\n{string.Join('\n', fixture.Events)}";

    /// <summary>Gets whether github.com answered through the proxy, which shows that a request or lookup that skipped
    /// it could have got out too.</summary>
    private bool HasGitHubAnswered =>
        Probes.Session.StdoutLines.Any(line => line.StartsWith("github=200 ", StringComparison.Ordinal));

    /// <summary>Checks a request's curl -w '%{http_code} %{http_connect}': the HTTP code, or the CONNECT
    /// code for a tunnel the proxy refused.</summary>
    private void AssertCode(string name, string expected, bool connect)
    {
        var prefix = $"{name}=";
        var line = Probes.Session.StdoutLines.FirstOrDefault(each => each.StartsWith(prefix, StringComparison.Ordinal));
        var codes = line?[prefix.Length..].Split(' ');
        var actual = codes?.ElementAtOrDefault(connect ? 1 : 0);

        Assert.True(actual == expected, $"{name}: expected {expected}, got \"{line}\"; {Probes.Describe()}");
    }

    /// <summary>Runs the requests and name lookups in one session, then ten sessions that each make one request
    /// right after start.</summary>
    /// <remarks>
    /// The proxy decides each request on its own, so one
    /// session makes them all. The first-request check still needs its ten sessions.
    /// </remarks>
    public sealed class Fixture : IntegrationFixture
    {
        /// <summary>Gets the session's "name=code connect-code" lines and its probes.</summary>
        internal ProbeResult Probes { get; private set; } = null!;

        /// <summary>Gets the dangling volumes there after the session that weren't there before it.</summary>
        internal IReadOnlyList<string> NewDanglingVolumes { get; private set; } = [];

        /// <summary>Gets the egress decisions in the session's event log.</summary>
        internal IReadOnlyList<EgressEvent> Events { get; private set; } = [];

        /// <summary>Gets the results of the first-request sessions that didn't get a 200.</summary>
        internal IReadOnlyList<string> FirstRequestFailures { get; private set; } = [];

        protected override void Prepare()
        {
            (string Name, string Url)[] requests =
            [
                ("github", "https://github.com"),
                ("example", "https://example.com"),
                ("plain", "http://example.com"),
                ("bare_ip", $"https://{FindGitHubAddress()}"),
                ("api_anthropic_com", "https://api.anthropic.com"),
                ("api_openai_com", "https://api.openai.com"),
                ("opencode_ai", "https://opencode.ai"),
                ("registry_npmjs_org", "https://registry.npmjs.org"),
                ("pypi_org", "https://pypi.org"),
                ("port_8443", "https://github.com:8443"),
            ];
            var setup = new StringBuilder();
            foreach (var (name, url) in requests)
            {
                setup.Append($$"""
                    echo "{{name}}=$(curl -s -o /dev/null -w '%{http_code} %{http_connect}' -I {{url}})"

                    """);
            }
            var probe = new SandboxProbe { Setup = setup.ToString(), Runner = SandboxProbe.EvalInSubshell }
                .Add("noproxy_fails", "! curl -s -m 10 -o /dev/null --noproxy '*' https://github.com")
                // Docker Engine 23.0.11, 25.0.5 and 26.0+ don't forward DNS from an internal network
                // (CVE-2024-29018), so DNS can't carry data out past the proxy.
                .Add("proxy_resolves", "getent hosts proxy >/dev/null")
                .Add("external_doesnt_resolve", "! getent hosts example.com >/dev/null");

            var danglingBefore = ListDanglingVolumes();
            Probes = probe.Run(Cli);
            NewDanglingVolumes = [.. ListDanglingVolumes().Except(danglingBefore)];
            Events = ProxyEventLog.ReadEgress(IntegrationProject.FindLastSession(RuntimeDir));

            // No nested request gets past the proxy, so a nested run leaves out the first-request sessions.
            if (IntegrationEnvironment.IsNested)
                return;
            List<string> failures = [];
            for (var i = 0; i < 10; i++)
            {
                var request = Cli.Run("run", "curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "-I",
                    "https://github.com");
                if (request.CapturedStdout != "200")
                    failures.Add(request.Describe());
            }
            FirstRequestFailures = failures;
        }

        private static IReadOnlyList<string> ListDanglingVolumes() =>
            Docker.ReadLines("volume", "ls", "-q", "--filter", "dangling=true");

        /// <summary>Finds an IPv4 address of github.com, or one of GitHub's where the test host can't resolve
        /// names, as in a nested run: the proxy refuses a bare IP by its form either way.</summary>
        private static string FindGitHubAddress()
        {
            try
            {
                return Dns.GetHostAddresses("github.com")
                    .First(address => address.AddressFamily == AddressFamily.InterNetwork).ToString();
            }
            catch (SocketException)
            {
                return "140.82.112.4";
            }
        }
    }
}
