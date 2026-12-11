namespace Pen.IntegrationTests.Harness;

/// <summary>Shell functions for the bash scripts the tests run as a session's agent.</summary>
internal static class AgentScripts
{
    /// <summary>The agent's functions for signalling pen-proxy. signal_proxy SIG PID... runs kill -s SIG PID...
    /// (SIG a name without SIG, or a number), and where kill(2) is refused with "Permission denied" for a PID, sends
    /// SIG to that PID as signal_by_file does instead. It succeeds only if every PID got SIG, and otherwise prints
    /// kill's error for each that didn't and fails as kill does. signal_by_file SIG PID has the kernel send SIG as it
    /// sends a file's owner SIGIO: it makes PID the owner of a pipe's read end (F_SETOWN), with SIG as its signal
    /// (F_SETSIG), turns on O_ASYNC there and writes to the pipe. It sends SIG once: it turns O_ASYNC off and closes
    /// the read end before the write end, whose release would otherwise signal the owner again.</summary>
    /// <remarks>
    /// Where rootful Docker applies AppArmor, the agent's container keeps Docker's docker-default profile, which
    /// refuses its kill(2) to pen-proxy, whose container runs unconfined, with EACCES. AppArmor doesn't mediate a
    /// signal a file delivers, which the kernel allows between processes of one user, as the agent and pen-proxy
    /// are, so the agent can still stop or kill pen-proxy that way. Any other failure (no such process, EPERM, no
    /// PID) is kill's alone, so where AppArmor doesn't confine the agent, signal_proxy is just kill: the same
    /// signals, exit status and errors, and no python3.
    /// </remarks>
    public const string SignalFunctions = """
        signal_by_file() { python3 -I -c 'import fcntl, os, signal, sys
        name, pid = sys.argv[1], int(sys.argv[2])
        number = int(name) if name.isdigit() else getattr(signal, "SIG" + name)
        r, w = os.pipe()
        fcntl.fcntl(r, fcntl.F_SETOWN, pid)
        fcntl.fcntl(r, getattr(fcntl, "F_SETSIG", 10), number)
        fcntl.fcntl(r, fcntl.F_SETFL, fcntl.fcntl(r, fcntl.F_GETFL) | os.O_ASYNC)
        os.write(w, b"x")
        fcntl.fcntl(r, fcntl.F_SETFL, fcntl.fcntl(r, fcntl.F_GETFL) & ~os.O_ASYNC)
        os.close(r)
        os.close(w)' "$1" "$2"; }
        signal_proxy() {
          local err status line pid
          { err=$(kill -s "$1" "${@:2}" 2>&1 1>&3); } 3>&1 && return 0
          status=$?
          case "$err" in
            *"Permission denied"*) ;;
            *) [ -z "$err" ] || printf '%s\n' "$err" >&2; return $status ;;
          esac
          status=0
          while IFS= read -r line; do
            pid=${line##*kill: (}; pid=${pid%%) - Permission denied}
            case "$line" in
              *"kill: ("*") - Permission denied") signal_by_file "$1" "$pid" 2> /dev/null && continue ;;
            esac
            printf '%s\n' "$line" >&2; status=1
          done <<< "$err"
          return $status
        }

        """;
}
