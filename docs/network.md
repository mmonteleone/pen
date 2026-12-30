# Network

Use `pen allow` and `pen deny` on the host to change network access while the agent works. By default, a rule applies to the current checkout. Add `--global` to apply it across projects.

Pen's proxy allows HTTPS on port 443 and plain HTTP on port 80 to listed domains. It blocks other outbound protocols. Run `pen allow --defaults` to see the built-in list, which includes GitHub, npm, and PyPI. Pen adds the domains listed for each [agent and toolchain](tools.md) you select.

**Allowed destinations can receive uploads.** The proxy checks the requested hostname. It doesn't inspect the contents of an HTTPS connection. See [network and credential limits](limitations.md#network-and-credentials).

## Allow a blocked request

If a download or API call fails, run `pen allow` on the host from the same checkout. Review the blocked names and choose the narrowest rule that covers the request.

```sh
pen allow                       # show recent blocks that still apply
pen allow example.com           # allow one hostname
pen allow .example.com          # include subdomains
pen allow example.com --global  # allow it in every project
```

Retry the request in the sandbox without restarting the session. Pen saves the rule in `.pen/config.toml`, creating the file if needed, and approves it for this checkout. Global rules go in `~/.config/pen/config.toml`.

If a live update fails, **run the command again**. `pen ps` can show the saved policy before the proxy applies it. To remove a rule, edit the config file that contains it and restart affected sessions.

## Decide while the agent waits

Normally a blocked request fails at once, and you find out afterwards. Run `pen watch` in another terminal on the host to decide while the agent waits. The proxy holds each request no rule allows for up to 45 seconds, and the request goes through if you allow it in time.

```sh
pen watch              # sessions started in this checkout, including later ones
pen watch --all        # every project's sessions, from any directory
pen watch --verbose    # also show requests a rule lets through
pen watch --no-ask     # only show decisions, without holding requests
pen watch --no-notify  # no bell or desktop notification
```

`pen watch` shows held requests one at a time, rings the terminal's bell, and sends a desktop notification. Press one key to answer. It takes effect right away, without Enter:

| Key | Effect | Lasts |
|---|---|---|
| `o` | Let this request through, changing no rule | This request only |
| `s` | Allow the exact host in the asking session | Until the session ends |
| `p` | Add the host to the asking session's `.pen/config.toml` and approve it | Saved for that checkout |
| `g` | Add the host to `~/.config/pen/config.toml` | Saved for every project |
| `d` | Deny the exact host in the asking session | Until the session ends |
| Enter | Refuse this request | This request only |

**Read each hostname in full before you allow it.** The agent chooses the names it requests, so one can be made to look like a name you trust. `pen watch` shows internationalized names in their `xn--` form.

- **No answer means no.** Pen refuses held requests when time runs out or you quit `pen watch`, unless another `pen watch` is asking.
- **Some requests are never held.** The proxy still refuses denied hosts, IP addresses, other ports, and malformed requests at once.
- **You can answer late.** A request that ends first stays on screen until you press a key. `s`, `p`, `g`, and `d` still save their rule for the agent's next try. [Some clients give up](limitations.md#held-requests) before 45 seconds.
- **Early key presses are dropped.** `pen watch` ignores a key pressed within a second of a new request appearing, in case you meant it for the last one.
- **`pen allow` and `pen deny` work too.** Rules you add from another terminal decide held requests. Deny rules win, even over `s`. With no arguments, both commands also list the hosts you answered with `s` and `d`, by session.

If you don't get notifications, see [troubleshooting](troubleshooting.md#pen-watch-doesnt-notify). To run a program named `watch` in the sandbox, use `pen run watch`.

## What a block looks like

| Response | What to check |
|---|---|
| `403 Forbidden` from the proxy or `CONNECT tunnel failed, response 403` | The proxy blocked the request. Check `pen allow` and `pen deny`. HTTPS clients often omit the reason. |
| `503 Service Unavailable` from the proxy | The destination was allowed but the proxy couldn't reach it. |

The proxy's refusal names the host and reason. If no rule allows the host, it suggests a `pen allow` command. Pen also prints blocked hosts at session end and keeps each session's records for seven days. IP addresses appear as the agent wrote them. Allowing a hostname won't open additional ports.

## Denying domains

```sh
pen deny gist.github.com
pen deny                        # list denied domains and where they came from
```

**Deny rules take precedence** over built-in domains, agent and toolchain domains, your own allow rules, and `*`. For example, denying `gist.github.com` blocks that host even if you allow `.github.com`. Use a leading dot to block subdomains too.

`pen deny` saves the rule and updates running sessions without asking for approval. To lift the block, remove the deny rule from the config file that contains it and restart affected sessions. The host still needs an allow rule.

An existing connection can stay open after you deny a host. See [matching by name](limitations.md#matching-by-name).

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

## If the proxy stops

If `pen allow` or `pen deny` reports a stopped proxy, end that session and start another to restore network access. Other sessions have their own proxies.

Normally, Pen [pauses the agent](sessions.md#when-pen-pauses-the-agent) while Docker or Pen restarts a crashed proxy with the current rules. If the host `pen` process has died, a proxy that exits cleanly or stops via `docker stop` stays down.
