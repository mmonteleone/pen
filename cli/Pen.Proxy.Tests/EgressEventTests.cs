using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

public class EgressEventTests
{
    [Fact]
    public void AnEgressDecisionIsSentAsData()
    {
        ProxyEvent decided = new EgressDecided(
            new DateTimeOffset(2026, 12, 7, 10, 30, 0, TimeSpan.Zero), "172.18.0.3", "CONNECT", "pypi.org", 443,
            EgressOutcome.Refused, EgressReason.NotAllowed);

        var json = JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(decided), ControlJson.Default.ControlReply);

        var expected = """
            {"type":"event","event":{"kind":"egress","time":"2026-12-07T10:30:00+00:00","client":"172.18.0.3",
            "method":"CONNECT","host":"pypi.org","port":443,"decision":"refused","reason":"not-allowed"}}
            """.ReplaceLineEndings("");
        Assert.Equal(expected, json);
        Assert.Equal(
            new ControlReply.Event(decided), JsonSerializer.Deserialize(json, ControlJson.Default.ControlReply));
    }

    [Theory]
    [InlineData(nameof(EgressReason.NamedAllow), "named-allow")]
    [InlineData(nameof(EgressReason.OpenEgress), "open-egress")]
    [InlineData(nameof(EgressReason.AllowedOnce), "allowed-once")]
    [InlineData(nameof(EgressReason.Port), "port")]
    [InlineData(nameof(EgressReason.IpLiteral), "ip-literal")]
    [InlineData(nameof(EgressReason.InvalidName), "invalid-name")]
    [InlineData(nameof(EgressReason.Denied), "denied")]
    [InlineData(nameof(EgressReason.NotAllowed), "not-allowed")]
    [InlineData(nameof(EgressReason.PrivateAddress), "private-address")]
    [InlineData(nameof(EgressReason.Unresolved), "unresolved")]
    [InlineData(nameof(EgressReason.ConnectFailed), "connect-failed")]
    [InlineData(nameof(EgressReason.Timeout), "timeout")]
    [InlineData(nameof(EgressReason.Malformed), "malformed")]
    [InlineData(nameof(EgressReason.Unsupported), "unsupported")]
    public void NamesEachReason(string reason, string name)
    {
        ProxyEvent decided = new EgressDecided(
            DateTimeOffset.UnixEpoch, "c", "CONNECT", "h", 443, EgressOutcome.Allowed,
            Enum.Parse<EgressReason>(reason));

        var json = JsonSerializer.Serialize(decided, ControlJson.Default.ProxyEvent);

        Assert.Contains($"\"reason\":\"{name}\"", json, StringComparison.Ordinal);
    }
}
