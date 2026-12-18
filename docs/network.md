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

Run `pen watch` on the host to see each request as the proxy decides it and to answer blocked requests before the agent gives up. Run it from the checkout whose sessions you want to watch, or add `--all` to watch every running session in every project from any directory. Sessions that start later are picked up.

```sh
pen watch             # this checkout's sessions
pen watch --all       # every project's sessions
pen watch --no-ask    # only show decisions
pen watch --no-notify # ask without a bell or desktop notification
```

Each line shows the time, the session, the method, the host and port, and whether the request went through and why.

While `pen watch` runs in a terminal, the proxy **holds a request no rule allows** instead of refusing it, for up to 45 seconds. Without a `pen watch` asking, those requests are refused at once, as before. Only requests that an allow rule could fix are held. Denied hosts, raw IP addresses, other ports, and malformed requests are still refused at once. For a name no rule can name, such as a single-label host, only `o` and Enter are offered.

`pen watch` shows one held request at a time, oldest first, with its session and how many more are waiting. Type a letter and press Enter:

| Answer | Effect | How long it lasts |
|---|---|---|
| `o` | Let the held request through, changing no rule | The requests waiting for this host and port. The client's next connection is asked about again |
| `s` | Allow the exact host in the asking session | Until that session ends |
| `p` | Add the host to `allow` in the asking session's `.pen/config.toml` and approve it | Saved. Applies to that checkout's running and future sessions |
| `g` | Add the host to `allow` in `~/.config/pen/config.toml` | Saved. Applies to every project's sessions |
| `d` | Deny the exact host in the asking session | Until that session ends |
| Enter | Refuse the request | The requests waiting for this host and port |

`p` always writes the config of the checkout the asking session started in, not the directory where you ran `pen watch`. Session answers (`s` and `d`) name one exact host, never subdomains. Use `pen allow .example.com` to widen a rule.

When `pen watch` shows a held request, it rings the terminal's bell and sends a desktop notification, so you see it from another window. It does so at most once every 5 seconds, because a request shown sooner is already on screen. The notification names only the session's project, never the host, which you read in full in `pen watch`. Add `--no-notify` to turn both off. They're sent only while `pen watch` asks and its asks (on stderr) go to a terminal. iTerm2 gets the notification as OSC 9, and every other terminal as OSC 777, which Ghostty, WezTerm, kitty, foot, and some VTE-based terminals (for example, GNOME Terminal on Fedora) show. Terminals with neither, such as Terminal.app and Alacritty, only ring the bell. With `TERM=dumb`, `pen watch` rings the bell alone. Ghostty on macOS needs permission to show notifications and shows none while its tab is focused. With tmux's default bell settings, the bell gets through. The notification needs `set -g allow-passthrough on` in tmux 3.3 or later, which lets it through only while the pane is visible, or `all` in tmux 3.4 or later, which lets it through from any pane; without it, tmux drops the notification.

**Read each host name in full before you allow it.** The agent chooses the names it requests, so a name can be made to look like one you trust. `pen watch` shows the full name the proxy matches, with internationalized names left in their `xn--` form.

A name let through with `o` or allowed with `s` is allowed by name, like any name in `allow`, so it can still resolve to a private address and reach it. See [open egress](limitations.md#open-egress).

An answer always applies to the request on screen. If that request ends first, because nobody answered in time, another rule decided it, or the session ended, it stays on screen until your next line. `s`, `p`, `g`, and `d` still save their rule where it can apply, so the agent's next try is decided by it. `pen watch` says which still apply. An empty line moves on. `pen watch` drops a line typed before a request appeared or within a second after, and asks you to answer again.

Any rule that takes effect also decides held requests. `pen allow` in another terminal lets matching held requests through, and `pen deny` refuses them at once. **Deny rules still win**, including over `s`.

Quitting `pen watch` with Ctrl-C refuses the requests held, unless another `pen watch` still asks about that session. With `--no-ask`, or when stdin isn't a terminal, `pen watch` only shows decisions and this `pen watch` holds nothing. If two `pen watch` processes ask about the same session, the first answer decides.

Session answers are listed by `pen allow` and `pen deny` with no arguments, under the session they apply to. They're part of the session's policy, so they survive a restart of its proxy, and later `pen allow` or `pen deny` commands keep them. They end with the session. pip and uv stop waiting sooner than 45 seconds on each try. See [held requests](limitations.md#held-requests).

To run a program named `watch` in the sandbox, use `pen run watch`.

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
