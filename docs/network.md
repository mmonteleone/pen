# Network

Outbound HTTP and HTTPS traffic goes through a proxy that allows only listed domains. Other outbound protocols are blocked. The defaults cover common developer services including GitHub, npm, and PyPI, and each agent and tool you select adds the domains it needs. Run `pen allow --defaults` to see the built-in list.

If a download or API call fails, run these commands on the host from the same project directory:

```sh
pen allow                       # show domains blocked in the last 7 days
pen allow example.com           # allow one hostname
pen allow .example.com          # include subdomains
pen allow example.com --global  # allow it in every project
```

Then retry the request in the agent. `pen allow` saves the rule to the project's `.pen/config.toml`, creating it if needed, approves it for this checkout, and updates the project's running sessions. With `--global`, it saves the rule in your user config and updates sessions in every project. If a live update fails, run the command again, even though the rule was saved. To remove a rule, edit the config file that contains it and restart the affected sessions.

Allowed destinations can receive uploads. See [network and credential limits](limitations.md#network-and-credentials).

## What a block looks like

The proxy refuses a blocked request with `403 Forbidden`, naming the host and the reason. When no rule allows the host, the response also gives the `pen allow <host>` command to run on the host. HTTPS clients usually show only the status, such as curl's `CONNECT tunnel failed, response 403`. An allowed destination the proxy can't reach gets `503 Service Unavailable`.

When a session ends, Pen lists the hosts its proxy blocked, with a `pen allow` line for each that no rule allows. The proxy only carries ports 443 and 80, so allowing a host won't help a request to another port. IP addresses are listed as the agent wrote them. Pen keeps each session's record of blocks for 7 days, which is where `pen allow` reads them.

## If the proxy stops

Each session has its own proxy, so an agent that stops it takes down only its own session's network. If the proxy crashes or is killed from inside the sandbox, Docker or the session's Pen restarts it with the session's current rules, and Pen [pauses the agent](sessions.md#when-pen-pauses-the-agent) meanwhile. If the session's Pen was killed, a proxy stopped cleanly or with `docker stop` stays down, and the session has no network until you end it and start another. `pen allow` and `pen deny` say so when they find it stopped.

## Denying domains

```sh
pen deny gist.github.com
pen deny                        # list denied domains and where they came from
```

Deny takes precedence over the defaults, tool domains, your own allow rules, and `*`. An exact deny such as `gist.github.com` blocks that host even when `.github.com` is allowed. Use a leading dot to include subdomains, or `--global` to apply the rule across projects. Like `pen allow`, `pen deny` saves the rule and updates running sessions. Deny rules need no approval.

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
