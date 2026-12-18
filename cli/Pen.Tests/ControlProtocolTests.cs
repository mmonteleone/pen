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
        Assert.Equal("""{"type":"ask"}""", Write(new ControlRequest.Ask()));
        Assert.Equal(
            """{"type":"answer","id":4,"verdict":"once"}""", Write(new ControlRequest.Answer(4, AskVerdict.Once)));
        Assert.Equal(
            """{"type":"answer","id":5,"verdict":"refuse"}""",
            Write(new ControlRequest.Answer(5, AskVerdict.Refuse)));
    }

    [Theory]
    [InlineData("""{"type":"ask"}""")]
    [InlineData("""{"type":"answer","id":4,"verdict":"once"}""")]
    [InlineData("""{"type":"answer","id":5,"verdict":"refuse"}""")]
    public void TheNewRequestsReadBackAsWritten(string line)
    {
        var request = JsonSerializer.Deserialize(line, ControlJson.Default.ControlRequest);

        Assert.NotNull(request);
        Assert.Equal(line, Write(request));
    }

    [Theory]
    [InlineData("""{"type":"ask","extra":1}""")]
    [InlineData("""{"type":"answer","id":4}""")]
    [InlineData("""{"type":"answer","verdict":"once"}""")]
    [InlineData("""{"type":"answer","id":4,"verdict":"always"}""")]
    [InlineData("""{"type":"answer","id":4,"verdict":"once","extra":true}""")]
    public void AMalformedAskOrAnswerIsRefused(string line) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize(line, ControlJson.Default.ControlRequest));

    [Fact]
    public void TheNewRepliesAndEventsRoundTrip()
    {
        (string Line, ControlReply Reply)[] cases =
        [
            ("""{"type":"asking"}""", new ControlReply.Asking()),
            ("""{"type":"asking","listed":2}""", new ControlReply.Asking(2)),
            ("""{"type":"answered","id":3}""", new ControlReply.Answered(3)),
            (
                """{"type":"event","event":{"kind":"egress-asked","id":1,"time":"2026-12-17T09:00:00+00:00","client":"172.18.0.3","method":"CONNECT","host":"pypi.org","port":443,"deadline":"2026-12-17T09:00:45+00:00"}}""",
                new ControlReply.Event(new EgressAsked(
                    1, new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), "172.18.0.3", "CONNECT",
                    "pypi.org", 443, new DateTimeOffset(2026, 12, 17, 9, 0, 45, TimeSpan.Zero)))
            ),
            (
                """{"type":"event","event":{"kind":"egress-ask-ended","id":1,"time":"2026-12-17T09:00:02+00:00","outcome":"no-askers"}}""",
                new ControlReply.Event(new EgressAskEnded(
                    1, new DateTimeOffset(2026, 12, 17, 9, 0, 2, TimeSpan.Zero), AskOutcome.NoAskers))
            ),
            (
                """{"type":"event","event":{"kind":"egress","time":"2026-12-17T09:00:02+00:00","client":"c","method":"CONNECT","host":"pypi.org","port":443,"decision":"allowed","reason":"allowed-once","heldMilliseconds":2000}}""",
                new ControlReply.Event(new EgressDecided(
                    new DateTimeOffset(2026, 12, 17, 9, 0, 2, TimeSpan.Zero), "c", "CONNECT", "pypi.org", 443,
                    EgressOutcome.Allowed, EgressReason.AllowedOnce, 2000))
            ),
            (
                """{"type":"status","ready":true,"components":[],"policyRevision":1,"counters":{},"stalls":0,"askers":2,"held":3}""",
                new ControlReply.Status(true, [], 1, new Dictionary<string, long>(), Askers: 2, Held: 3)
            ),
        ];

        foreach (var (line, reply) in cases)
        {
            var read = Read(line);

            Assert.NotNull(read);
            Assert.Equal(line, JsonSerializer.Serialize(read, ControlJson.Default.ControlReply));
            if (reply is ControlReply.Status status)
            {
                var readStatus = Assert.IsType<ControlReply.Status>(read);
                Assert.Equal((status.Askers, status.Held), (readStatus.Askers, readStatus.Held));
            }
            else
            {
                Assert.Equal(reply, read);
            }
        }
    }

    [Theory]
    [InlineData(nameof(AskOutcome.Allowed), "allowed")]
    [InlineData(nameof(AskOutcome.Denied), "denied")]
    [InlineData(nameof(AskOutcome.Once), "once")]
    [InlineData(nameof(AskOutcome.Refused), "refused")]
    [InlineData(nameof(AskOutcome.Timeout), "timeout")]
    [InlineData(nameof(AskOutcome.NoAskers), "no-askers")]
    [InlineData(nameof(AskOutcome.Stopping), "stopping")]
    public void NamesEachAskOutcome(string named, string name)
    {
        var outcome = Enum.Parse<AskOutcome>(named);
        var line = JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(new EgressAskEnded(1, DateTimeOffset.UnixEpoch, outcome)),
            ControlJson.Default.ControlReply);

        Assert.Contains($"\"outcome\":\"{name}\"", line, StringComparison.Ordinal);
        Assert.Equal(new ControlReply.Event(new EgressAskEnded(1, DateTimeOffset.UnixEpoch, outcome)), Read(line));
    }

    [Fact]
    public void ADecisionThatWasntHeld_AndAStatusWithoutAsks_LeaveTheNewMembersOut()
    {
        var decided = JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Event(new EgressDecided(
                DateTimeOffset.UnixEpoch, "c", "CONNECT", "pypi.org", 443, EgressOutcome.Refused,
                EgressReason.NotAllowed)),
            ControlJson.Default.ControlReply);
        var status = JsonSerializer.Serialize<ControlReply>(
            new ControlReply.Status(true, [], 1, new Dictionary<string, long>()), ControlJson.Default.ControlReply);

        Assert.DoesNotContain("heldMilliseconds", decided, StringComparison.Ordinal);
        Assert.DoesNotContain("askers", status, StringComparison.Ordinal);
        Assert.DoesNotContain("held", status, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"type":"event","event":{"kind":"egress-asked","id":1}}""")]
    [InlineData("""{"type":"event","event":{"kind":"egress-ask-ended","id":1,"time":"2026-12-17T09:00:02+00:00","outcome":"limit"}}""")]
    [InlineData("""{"type":"answered"}""")]
    [InlineData("""{"type":"asking","id":1}""")]
    public void AMalformedAskReplyIsRefused(string line) => Assert.Null(Read(line));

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
