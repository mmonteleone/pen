# Network

Outbound HTTP and HTTPS traffic goes through a proxy that allows only listed domains. Other outbound protocols are blocked. The defaults cover common developer services including GitHub, npm and PyPI, and each agent and tool you select adds the domains it needs. Run `pen allow --defaults` to see the built-in list.

If a download or API call fails, run these commands on the host from the same project directory:

```sh
pen allow                       # show domains blocked in the last 7 days
pen allow example.com           # allow one hostname
pen allow .example.com          # include subdomains
pen allow example.com --global  # allow it in every project
```

Then retry the request in the agent. `pen allow` saves the rule to the project's `.pen/config.toml`, creating it if needed, approves it for this checkout and updates the project's running sessions. With `--global`, it saves the rule in your user config and updates sessions in every project. If a live update fails, run the command again, even though the rule was saved. To remove a rule, edit the config file that contains it and restart the affected sessions.

Allowed destinations can receive uploads. See [network and credential limits](limitations.md#network-and-credentials).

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
