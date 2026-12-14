using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>The control channel's messages on the wire, as pen and pen-proxy both read and write them.</summary>
public class ControlProtocolTests
{
    private static string Write(ControlRequest request) =>
        JsonSerializer.Serialize(request, ControlJson.Default.ControlRequest);

    private static ControlReply? Read(string line) => ProxyControl.ParseReply(System.Text.Encoding.UTF8.GetBytes(line));

    [Fact]
    public void RequestsAreOneLineEach_TypeFirst()
    {
        var policy = new PolicyData(["a.com"], Open: true, Deny: [".b.com"], ToolDomains: ["a.com"]);

        Assert.Equal("""{"type":"hello","version":1}""", Write(new ControlRequest.Hello(1)));
        Assert.Equal(
            """{"type":"set-policy","revision":3,"policy":{"namedAllow":["a.com"],"open":true,"deny":[".b.com"],"toolDomains":["a.com"]}}""",
            Write(new ControlRequest.SetPolicy(3, policy)));
        Assert.Equal("""{"type":"subscribe"}""", Write(new ControlRequest.Subscribe()));
        Assert.Equal("""{"type":"status"}""", Write(new ControlRequest.Status()));
    }

    [Fact]
    public void RepliesAreRead_WithOptionalMembersLeftOut()
    {
        Assert.Equal(new ControlReply.Applied(3), Read("""{"type":"applied","revision":3}"""));
        Assert.Equal(
            new ControlReply.Error("busy", "too many"), Read("""{"type":"error","code":"busy","message":"too many"}"""));
        Assert.Equal(
            new ControlReply.Event(new PolicyApplied(2)),
            Read("""{"type":"event","event":{"kind":"policy-applied","revision":2}}"""));
        Assert.Equal(new ControlReply.Dropped(9), Read("""{"type":"dropped","count":9}"""));
        var status = Assert.IsType<ControlReply.Status>(
            Read("""{"type":"status","ready":true,"components":[],"policyRevision":1,"counters":{}}"""));
        Assert.Null(status.Dumpable);
        var linux = Assert.IsType<ControlReply.Status>(Read(
            """{"type":"status","ready":true,"components":[],"policyRevision":1,"counters":{},"dumpable":false}"""));
        Assert.False(linux.Dumpable);
    }

    [Theory]
    [InlineData("""{"type":"applied"}""")]
    [InlineData("""{"type":"applied","revision":3,"extra":true}""")]
    [InlineData("""{"type":"applied","revision":null}""")]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"type":"event","event":{"kind":"unknown"}}""")]
    [InlineData("""{"type":"error","code":null,"message":"x"}""")]
    [InlineData("not json")]
    public void ALineThatIsntAReplyIsRefused(string line) => Assert.Null(Read(line));

    [Fact]
    public void PolicyData_CarriesThePolicyWhole()
    {
        var policy = new EgressPolicy(["a.com"], open: true, deny: [".b.com"], toolDomains: ["a.com"]);

        var carried = PolicyData.From(policy).ToPolicy();

        Assert.Equal(policy.NamedAllow, carried.NamedAllow);
        Assert.True(carried.IsOpen);
        Assert.Equal(policy.Deny, carried.Deny);
        Assert.Equal(policy.ToolDomains, carried.ToolDomains);
    }

    [Theory]
    [InlineData(new[] { "a.com", "*" }, new string[0], "*")]
    [InlineData(new[] { "a.com" }, new[] { "B.com" }, "B.com")]
    [InlineData(new[] { "a.com" }, new[] { "b.com" }, null)]
    public void PolicyData_FindsAnEntryThePolicyWouldRefuse(string[] allow, string[] deny, string? invalid) =>
        Assert.Equal(invalid, new PolicyData(allow, false, deny, []).FindInvalidEntry());
}
