namespace Pen.Tests;

/// <summary>Use only in the nonparallel process-test collection: PATH is process-wide.</summary>
internal sealed class FakeDocker : IDisposable
{
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");

    /// <param name="temp">Where the fake docker and its calls go.</param>
    /// <param name="body">What it does, after <see cref="ReadyProxyDind"/> unless <paramref name="readyProxyDind"/> is
    /// false.</param>
    /// <param name="readyProxyDind">Whether a docker session's proxy-dind answers ready before the body runs.</param>
    public FakeDocker(TempDir temp, string body, bool readyProxyDind = true)
    {
        var bin = temp.Sub("bin");
        var script = Path.Combine(bin, "docker");
        File.WriteAllText(script, "#!/bin/sh\nset -eu\ncd -- \"$(dirname -- \"$0\")/..\"\nprintf '%s\\n' \"$*\" >> calls\n" +
            (readyProxyDind ? ReadyProxyDind : "") + body);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("PATH", bin + ":" + _path);
    }

    /// <summary>
    /// What every fake docker does first: a docker session's proxy-dind, over its control channel, is ready.
    /// </summary>
    private const string ReadyProxyDind = """
        case "$*" in *" exec -T -u "*" proxy-dind pen-proxy control")
          while IFS= read -r line; do
            case $line in
              *'"type":"hello"'*) echo '{"type":"hello","version":1}' ;;
              *'"type":"status"'*) echo '{"type":"status","ready":true,"components":[],"policyRevision":0,"counters":{}}' ;;
            esac
          done
          exit 0 ;;
        esac

        """;

    /// <summary>
    /// A body's first lines, answering a session proxy's control channel (<c>compose exec … pen-proxy control</c>) as
    /// pen-proxy does: hello, and <c>applied</c> for each set-policy. Each line it reads is appended to
    /// <c>received</c>. Other calls go on to the rest of the body.
    /// </summary>
    public const string ServingProxyControl = """
        case "$*" in *" exec -T -u "*" proxy pen-proxy control")
          while IFS= read -r line; do
            printf '%s\n' "$line" >> received
            case $line in
              *'"type":"hello"'*) echo '{"type":"hello","version":1}' ;;
              *'"type":"set-policy"'*)
                revision=$(printf '%s' "$line" | sed 's/.*"revision":\([0-9]*\).*/\1/')
                echo "{\"type\":\"applied\",\"revision\":$revision}" ;;
            esac
          done
          exit 0
          ;;
        esac

        """;

    /// <summary>
    /// Like <see cref="ServingProxyControl"/>, but refusing every set-policy as an invalid policy, with
    /// <paramref name="message"/>.
    /// </summary>
    public static string RefusingPolicies(string message) => ServingProxyControl.Replace(
        """
        echo "{\"type\":\"applied\",\"revision\":$revision}" ;;
        """,
        $$"""
        echo '{"type":"error","code":"invalid-policy","message":"{{message}}"}' ;;
        """,
        StringComparison.Ordinal);

    public void Dispose() => Environment.SetEnvironmentVariable("PATH", _path);
}
