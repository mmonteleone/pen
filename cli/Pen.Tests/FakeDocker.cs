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
    /// pen-proxy does: hello, <c>applied</c> for each set-policy, <c>subscribed</c>, <c>asking</c> and
    /// <c>answered</c>. Each line it reads is appended to <c>received</c> and to <c>&lt;project&gt;.received</c>,
    /// where &lt;project&gt; is the session's compose project. Other calls go on to the rest of the body.
    /// </summary>
    /// <remarks>
    /// Its n-th bridge to a session (counted in <c>&lt;project&gt;.bridges</c>) scripts events after it subscribes:
    /// first each line of <c>&lt;project&gt;.before&lt;n&gt;</c> at once, then each line appended to
    /// <c>&lt;project&gt;.events&lt;n&gt;</c> as it's added, where a line <c>close</c> ends the bridge. An ask is
    /// answered by the lines of <c>&lt;project&gt;.ask-reply</c> if it's there, and otherwise by <c>asking</c>, listing
    /// the lines of <c>&lt;project&gt;.asking&lt;n&gt;</c>, and those lines; an answer for id i by <c>ask-ended</c> if
    /// <c>&lt;project&gt;.ended-&lt;i&gt;</c> is there, and otherwise by <c>answered</c>.
    /// </remarks>
    public const string ServingProxyControl = """
        case "$*" in *" exec -T -u "*" proxy pen-proxy control")
          proj=$(printf '%s\n' "$*" | sed -n 's/.* -p \([^ ]*\) .*/\1/p')
          n=$(cat "$proj.bridges" 2>/dev/null || echo 0); n=$((n + 1)); echo $n > "$proj.bridges"
          forwarder=
          while IFS= read -r line; do
            printf '%s\n' "$line" >> received
            printf '%s\n' "$line" >> "$proj.received"
            case $line in
              *'"type":"hello"'*) echo '{"type":"hello","version":1}' ;;
              *'"type":"set-policy"'*)
                revision=$(printf '%s' "$line" | sed 's/.*"revision":\([0-9]*\).*/\1/')
                echo "{\"type\":\"applied\",\"revision\":$revision}" ;;
              *'"type":"subscribe"'*)
                echo '{"type":"subscribed"}'
                if [ -e "$proj.before$n" ]; then cat "$proj.before$n"; fi
                events="$proj.events$n"
                (
                  sent=0
                  while :; do
                    total=0
                    if [ -e "$events" ]; then total=$(wc -l < "$events" | tr -d ' '); fi
                    while [ "$sent" -lt "$total" ]; do
                      sent=$((sent + 1))
                      event=$(sed -n "${sent}p" "$events")
                      if [ "$event" = close ]; then kill $$; exit 0; fi
                      printf '%s\n' "$event"
                    done
                    sleep 0.05
                  done
                ) &
                forwarder=$! ;;
              *'"type":"ask"'*)
                if [ -e "$proj.ask-reply" ]; then
                  cat "$proj.ask-reply"
                else
                  if [ -e "$proj.asking$n" ]; then
                    echo "{\"type\":\"asking\",\"listed\":$(wc -l < "$proj.asking$n" | tr -d ' ')}"
                    cat "$proj.asking$n"
                  else
                    echo '{"type":"asking"}'
                  fi
                fi ;;
              *'"type":"answer"'*)
                id=$(printf '%s' "$line" | sed 's/.*"id":\([0-9]*\).*/\1/')
                if [ -e "$proj.ended-$id" ]; then
                  echo "{\"type\":\"error\",\"code\":\"ask-ended\",\"message\":\"ask $id has ended\"}"
                else
                  echo "{\"type\":\"answered\",\"id\":$id}"
                fi ;;
            esac
          done
          if [ -n "$forwarder" ]; then kill "$forwarder" 2>/dev/null || true; fi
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
