using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class HttpTargetTests
{
    private static (HttpTargetForm Form, string Host, int Port, string Path) Parse(string text)
    {
        var target = Encoding.ASCII.GetBytes(text);
        var form = HttpTarget.Parse(target, out var parsed);
        if (form != HttpTargetForm.Http)
            return (form, "", 0, "");
        return (form, Encoding.ASCII.GetString(target[parsed.Host]), parsed.Port,
            Encoding.ASCII.GetString(target[parsed.Path]));
    }

    [Theory]
    [InlineData("http://example.com/a?b=c", "example.com", 80, "/a?b=c")]
    [InlineData("http://example.com", "example.com", 80, "")]
    [InlineData("http://example.com?q", "example.com", 80, "?q")]
    [InlineData("HtTp://Example.COM.:80/", "Example.COM.", 80, "/")]
    [InlineData("http://example.com:8080/x", "example.com", 8080, "/x")]
    [InlineData("http://[::1]/", "[::1]", 80, "/")]
    [InlineData("http://[::1]:81", "[::1]", 81, "")]
    [InlineData("http://127.0.0.1:80/", "127.0.0.1", 80, "/")]
    [InlineData("http:///x", "", 80, "/x")]
    [InlineData("http://a/b:c@d", "a", 80, "/b:c@d")]
    public void ParsesAnHttpUrl(string target, string host, int port, string path) =>
        Assert.Equal((HttpTargetForm.Http, host, port, path), Parse(target));

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("HTTPS://example.com/")]
    [InlineData("ftp://example.com/")]
    [InlineData("/index.html")]
    [InlineData("*")]
    [InlineData("example.com:80")]
    [InlineData("http:/example.com/")]
    [InlineData("http:")]
    public void TellsOtherTargetsApart(string target) =>
        Assert.Equal(HttpTargetForm.Unsupported, Parse(target).Form);

    [Theory]
    [InlineData("http://user@example.com/")]
    [InlineData("http://user:pass@example.com/")]
    [InlineData("http://example.com/#frag")]
    [InlineData("http://example.com:/")]
    [InlineData("http://example.com:0/")]
    [InlineData("http://example.com:65536/")]
    [InlineData("http://example.com:123456/")]
    [InlineData("http://example.com:8o/")]
    [InlineData("http://[::1/")]
    [InlineData("http://[::1]x/")]
    public void RefusesAMalformedHttpUrl(string target) =>
        Assert.Equal(HttpTargetForm.Invalid, Parse(target).Form);
}
