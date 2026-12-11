# Network

Outbound HTTPS to port 443 and plain HTTP to port 80 go through a proxy that allows only listed domains. Other outbound protocols are blocked. The defaults cover common developer services including GitHub, npm and PyPI, and each agent and tool you select adds the domains it needs. Run `pen allow --defaults` to see the built-in list.

If a download or API call fails, run these commands on the host from the same project directory:

```sh
pen allow                       # show domains blocked in the last 7 days
pen allow example.com           # allow one hostname
pen allow .example.com          # include subdomains
pen allow example.com --global  # allow it in every project
```

Then retry the request in the agent. `pen allow` saves the rule to the project's `.pen/config.toml`, creating it if needed, approves it for this checkout and updates the project's running sessions. With `--global`, it saves the rule in your user config and updates sessions in every project. If a live update fails, run the command again, even though the rule was saved. To remove a rule, edit the config file that contains it and restart the affected sessions.

Allowed destinations can receive uploads. See [network and credential limits](limitations.md#network-and-credentials).

## What a block looks like

The proxy refuses a blocked request with `403 Forbidden`. The response names the host and why it was refused. For a host refused only because no rule allows it, it also gives the `pen allow <host>` command to run on the host, unless `pen allow` doesn't accept the name, such as `localhost` or one with an underscore. Other refusals, including a name that resolves to a private address in [open egress](#open-egress), get no such line. HTTPS clients usually show only the status, such as curl's `CONNECT tunnel failed, response 403`. An allowed destination the proxy can't reach gets `503 Service Unavailable`.

When a session ends, Pen lists the hosts its proxy blocked, with a `pen allow` line for the names no rule allows that `pen allow` accepts. That includes a name refused only for its port, since the proxy carries only ports 443 and 80, and allowing the name doesn't let through a request to another port. A request to another port for a host a rule allows by name isn't listed. A name is listed in lowercase without a trailing dot, as the proxy matched it. An IP address is listed as the agent wrote it, so `2354212868` and `0x8c.0x52.0x70.0x04` appear separately from `140.82.112.4`. The proxy records its decisions in the session's directory under `~/.local/state/pen/<key>/sessions/`, which Pen keeps for 7 days after the session ends. `pen allow` reads them from there.

## If the proxy stops

Each session has its own proxy container, so an agent that stops it takes down only its own session's network. If the proxy stops, as after a crash or a `kill` or `kill -9` from inside the sandbox, Docker or the session's Pen restarts it with the session's current rules. Pen [pauses the agent](sessions.md#when-pen-pauses-the-agent) meanwhile, and ends the session after the third such stop. Without the session's Pen, as when it was killed, Docker restarts only a proxy that exits with an error: one stopped cleanly, or stopped or killed with `docker stop` or `docker kill`, stays down, and the session has no network until you end it and start another. `pen allow` and `pen deny` say so when they find a session's proxy stopped.

## Denying domains

```sh
pen deny gist.github.com
pen deny                        # list denied domains and where they came from
```

Deny takes precedence over the defaults, tool domains, your own allow rules and `*`. An exact deny such as `gist.github.com` blocks that host even when `.github.com` is allowed. Use a leading dot to include subdomains, or `--global` to apply the rule across projects. Like `pen allow`, `pen deny` saves the rule and updates running sessions. Deny rules need no approval.

Rules match the hostname requested through the proxy, not what's sent over the connection. See [matching by name](limitations.md#matching-by-name).

## Open egress

If the project needs arbitrary domains, allow all of them with a quoted star. Add `--global` to open egress across projects.

```sh
pen allow '*'
```

Open egress still blocks:

- raw IP addresses and names that fail to resolve
- private destinations reached through the wildcard
- anything in `deny`

A domain allowed by name can still resolve to a private address. A project asking for `*` needs approval unless your user config already allows `*`. Pen warns at startup and shows `open` under EGRESS in `pen ps`. [Read the limits of open egress](limitations.md#open-egress).
