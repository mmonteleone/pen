using System.Buffers;
using System.Text;
using BenchmarkDotNet.Attributes;
using Pen.Proxy.Egress;
using Pen.Shared.Egress;

namespace Pen.Proxy.Benchmarks;

/// <summary>Reading a CONNECT request head as the egress proxy does: finding its end, parsing it, splitting its
/// authority and ruling on the host.</summary>
[MemoryDiagnoser]
public class RequestParsingBenchmarks
{
    private readonly EgressPolicy _policy = new(
        [.. Enumerable.Range(0, 300).Select(i => $"h{i}.example.com"), ".github.com", "pypi.org"],
        open: false,
        ["gist.github.com"],
        []);

    private byte[] _head = [];

    /// <summary>Gets or sets the request head a client sends.</summary>
    [Params("short", "curl", "many-headers")]
    public string Request { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        var text = Request switch
        {
            "short" => "CONNECT pypi.org:443 HTTP/1.1\r\n\r\n",
            "curl" => "CONNECT Codeload.GitHub.com.:443 HTTP/1.1\r\nHost: codeload.github.com:443\r\n" +
                "User-Agent: curl/8.11.1\r\nProxy-Connection: Keep-Alive\r\n\r\n",
            _ => "CONNECT api.github.com:443 HTTP/1.1\r\nHost: api.github.com:443\r\n" +
                string.Concat(Enumerable.Range(0, 30).Select(i => $"X-Header-{i}: value {i} with some text\r\n")) +
                "\r\n",
        };
        _head = Encoding.ASCII.GetBytes(text);
    }

    [Benchmark]
    public bool FindParseAndRule()
    {
        if (!RequestHead.TryFindEnd(new ReadOnlySequence<byte>(_head), out var length))
            return false;
        var head = _head.AsSpan(0, (int)length);
        if (!RequestHead.TryParse(head, out var parsed) || !parsed.IsConnect(head))
            return false;
        var target = head[parsed.Target];
        if (!ConnectAuthority.TryParse(target, out var host, out var port))
            return false;
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        return EgressRules.Rule(_policy, target[host], port, name, out _).Route != EgressRoute.Refuse;
    }
}
