#!/usr/bin/env python3
"""Run a command on a fresh pseudo-terminal, as if typed in a terminal window.

  pty-run.py [--send-on REGEX BYTES]... [--send-after REGEX SECS BYTES]... [--hangup-on REGEX]
             [--timeout SECS] [--pid-file PATH] [--log PATH] -- cmd...

--send-on     once the output matches REGEX, write BYTES (Python escapes, e.g. '\\x03' for Ctrl-C);
              repeatable, applied in order
--send-after  as --send-on, but SECS seconds after the output first matches REGEX; in the same order
--hangup-on   once the output matches REGEX, close the terminal (SIGHUP to its foreground group)
--pid-file    write the command's PID to PATH once it has started, e.g. to signal it alone
--log         append the output to PATH as it comes, e.g. to wait for it while the command runs
Prints the output (CRs removed), then "EXIT <code>" and, after a hangup,
"AFTER-HANGUP <seconds>" (how long the command took to exit after it).
Exits 1 on timeout.
"""
import argparse, os, pty, re, select, sys, time

ap = argparse.ArgumentParser()
ap.add_argument("--send-on", nargs=2, action="append", dest="sends", default=[], metavar=("REGEX", "BYTES"))
ap.add_argument("--send-after", nargs=3, action="append", dest="sends", metavar=("REGEX", "SECS", "BYTES"))
ap.add_argument("--hangup-on")
ap.add_argument("--timeout", type=float, default=120)
ap.add_argument("--pid-file")
ap.add_argument("--log")
ap.add_argument("cmd", nargs=argparse.REMAINDER)
a = ap.parse_args()
cmd = a.cmd[1:] if a.cmd[:1] == ["--"] else a.cmd

pid, fd = pty.fork()
if pid == 0:
    os.execvp(cmd[0], cmd)
if a.pid_file:
    with open(a.pid_file + ".tmp", "w") as f:
        f.write("%d\n" % pid)
    os.replace(a.pid_file + ".tmp", a.pid_file)

def to_send(spec):
    r, secs, b = spec if len(spec) == 3 else (spec[0], "0", spec[1])
    return re.compile(r), float(secs), b.encode().decode("unicode_escape").encode("latin-1")

sends = [to_send(spec) for spec in a.sends]
matched_at = None
log = open(a.log, "ab", buffering=0) if a.log else None
out = b""
hung_at = None
deadline = time.time() + a.timeout

# Read until the terminal closes (child gone) or we hang it up.
while time.time() < deadline:
    r, _, _ = select.select([fd], [], [], 0.1)
    if r:
        try:
            data = os.read(fd, 4096)
        except OSError:
            data = b""
        if not data:
            break
        out += data
        if log:
            log.write(data)
    text = out.decode(errors="replace")
    while sends and sends[0][0].search(text):
        if matched_at is None:
            matched_at = time.time()
        if time.time() - matched_at < sends[0][1]:
            break
        os.write(fd, sends.pop(0)[2])
        matched_at = None
    if a.hangup_on and re.search(a.hangup_on, text):
        hung_at = time.time()
        break
os.close(fd)

status = None
while time.time() < deadline:
    done, st = os.waitpid(pid, os.WNOHANG)
    if done:
        status = st
        break
    time.sleep(0.05)

print(out.decode(errors="replace").replace("\r", ""))
if status is None:
    os.kill(pid, 9)
    print("TIMEOUT")
    sys.exit(1)
print("EXIT", os.waitstatus_to_exitcode(status))
if hung_at is not None:
    print("AFTER-HANGUP %.1f" % (time.time() - hung_at))
