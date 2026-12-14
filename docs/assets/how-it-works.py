#!/usr/bin/env python3
"""Draws the README's "How it works" diagram as how-it-works-light.svg and how-it-works-dark.svg.

Run it from anywhere after editing the layout or labels below: it writes both files beside itself. The colors follow
GitHub's light and dark themes, and the README shows each with #gh-light-mode-only or #gh-dark-mode-only. Keep the
README's alt text in step with the labels.

Whitespace carries the hierarchy: boxes in a group sit closest together, a group's padding is wider, and the two
top-level groups (Docker and the host) are furthest apart. Columns line up from top to bottom, so every arrow is one
straight line.
"""

from pathlib import Path

THEMES = {
    "light": dict(
        text="#1f2328", muted="#59636e", line="#818b98",
        box="#ffffff", box_stroke="#d1d9e0",
        group="#f6f8fa", group_stroke="#d1d9e0",
        accent="#ddf4ff", accent_stroke="#54aeff",
    ),
    "dark": dict(
        text="#f0f6fc", muted="#9198a1", line="#656c76",
        box="#0d1117", box_stroke="#3d444d",
        group="#151b23", group_stroke="#3d444d",
        accent="#0f1f35", accent_stroke="#1f6feb",
    ),
}

# The spacing scale, smallest to largest.
GAP = 24          # between sibling boxes
INSET = 20        # a nested group's padding
PAD = 32          # a top-level group's padding
LABEL = 40        # room for a group's label above its contents
RANK = 80         # between the agent and the proxy, where the edge labels sit
SECTION = 72      # between the Docker and host groups
MARGIN = 24

BOX_W = 200       # watcher, git filter, egress, .git and pen share a column width
LANE_W = 144      # the read-write arrow's lane, left of the proxy
NODE_H = 72
LEAF_H = 56
RADIUS = 44       # the internet's circle


def text(x, y, s, fill, size=14, weight=None, anchor="middle", spacing=None):
    attrs = f'x="{x}" y="{y}" fill="{fill}" font-size="{size}" text-anchor="{anchor}"'
    if weight:
        attrs += f' font-weight="{weight}"'
    if spacing:
        attrs += f' letter-spacing="{spacing}"'
    return f"<text {attrs}>{s}</text>"


def node(x, y, w, h, c, title=None, lines=(), fill=None, stroke=None):
    out = [f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="8" '
           f'fill="{fill or c["box"]}" stroke="{stroke or c["box_stroke"]}"/>']
    rows = ([(title, c["text"], 15, 600)] if title else []) + [
        (s, c["muted"] if title else c["text"], 13 if title else 14, None) for s in lines]
    step = 20
    first = y + h / 2 - (len(rows) - 1) * step / 2 + 5
    for i, (s, fill_, size, weight) in enumerate(rows):
        out.append(text(x + w / 2, first + i * step, s, fill_, size, weight))
    return "\n".join(out)


def group(x, y, w, h, label, c, fill, stroke):
    return (f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="12" fill="{fill}" stroke="{stroke}"/>\n'
            + text(x + INSET, y + 26, label.upper(), c["muted"], 11, 600, "start", "0.08em"))


def arrow(x1, y1, x2, y2, c, dashed=False):
    dash = ' stroke-dasharray="4 4"' if dashed else ""
    return (f'<line x1="{x1}" y1="{y1}" x2="{x2}" y2="{y2}" stroke="{c["line"]}" '
            f'stroke-width="1.5"{dash} marker-end="url(#arrow)"/>')


def edge_label(x, y, s, c, behind):
    w = len(s) * 7 + 16
    return (f'<rect x="{x - w / 2}" y="{y - 11}" width="{w}" height="22" fill="{behind}"/>\n'
            + text(x, y + 4, s, c["muted"], 12))


def svg(c):
    # Columns, left to right.
    docker_x = MARGIN
    inner_x = docker_x + PAD
    lane_x = inner_x
    proxy_x = lane_x + LANE_W + GAP
    watcher_x = proxy_x + INSET
    filter_x = watcher_x + BOX_W + GAP
    egress_x = filter_x + BOX_W + GAP
    proxy_w = egress_x + BOX_W + INSET - proxy_x
    inner_w = proxy_x + proxy_w - inner_x
    docker_w = inner_w + 2 * PAD
    internet_cx = docker_x + docker_w + 56 + RADIUS
    width = internet_cx + RADIUS + MARGIN

    # Rows, top to bottom.
    docker_y = MARGIN
    agent_y = docker_y + LABEL + 8
    proxy_y = agent_y + NODE_H + RANK
    proxy_nodes_y = proxy_y + LABEL
    docker_h = proxy_nodes_y + NODE_H + INSET + PAD - docker_y
    host_y = docker_y + docker_h + SECTION
    project_y = host_y + LABEL + 8
    leaves_y = project_y + LABEL
    project_h = LABEL + LEAF_H + INSET
    host_h = project_y + project_h + PAD - host_y
    height = host_y + host_h + MARGIN

    # Arrows run down the middle of the column they serve.
    rw_x = lane_x + LANE_W - 32  # clear of the project's label
    git_x = filter_x + BOX_W / 2
    http_x = egress_x + BOX_W / 2
    watch_x = watcher_x + BOX_W / 2
    pen_x = egress_x + INSET  # under the egress column, a gap from the project
    pen_w = BOX_W
    edge_y = agent_y + NODE_H + RANK / 2

    p = [
        group(docker_x, docker_y, docker_w, docker_h, "Docker, per session", c, c["group"], c["group_stroke"]),
        node(inner_x, agent_y, inner_w, NODE_H, c, "agent container",
             ["your project at the same path, the repo's sandbox home as ~"]),
        group(proxy_x, proxy_y, proxy_w, NODE_H + LABEL + INSET, "Pen's proxy", c, c["accent"], c["accent_stroke"]),
        node(watcher_x, proxy_nodes_y, BOX_W, NODE_H, c, "watcher", ["moves aside new repos"],
             c["box"], c["accent_stroke"]),
        node(filter_x, proxy_nodes_y, BOX_W, NODE_H, c, "git filter", ["refuses hazardous writes"],
             c["box"], c["accent_stroke"]),
        node(egress_x, proxy_nodes_y, BOX_W, NODE_H, c, "egress", ["allowed domains only"],
             c["box"], c["accent_stroke"]),
        group(docker_x, host_y, docker_w, host_h, "Host", c, c["group"], c["group_stroke"]),
        group(inner_x, project_y, filter_x + BOX_W + INSET - inner_x, project_h, "Project", c, c["box"],
              c["group_stroke"]),
        node(inner_x + INSET, leaves_y, watcher_x + BOX_W - inner_x - INSET, LEAF_H, c, None, ["working tree"]),
        node(filter_x, leaves_y, BOX_W, LEAF_H, c, None, [".git"]),
        node(pen_x, project_y, pen_w, project_h, c, "pen",
             ["starts the session,", "keeps watch over the proxy,", "checks the project at the end"]),
        f'<circle cx="{internet_cx}" cy="{proxy_nodes_y + NODE_H / 2}" r="{RADIUS}" '
        f'fill="{c["box"]}" stroke="{c["box_stroke"]}"/>',
        text(internet_cx, proxy_nodes_y + NODE_H / 2 + 5, "Internet", c["text"]),
        arrow(rw_x, agent_y + NODE_H, rw_x, leaves_y - 2, c),
        arrow(git_x, agent_y + NODE_H, git_x, proxy_nodes_y - 2, c),
        arrow(git_x, proxy_nodes_y + NODE_H, git_x, leaves_y - 2, c),
        arrow(http_x, agent_y + NODE_H, http_x, proxy_nodes_y - 2, c),
        arrow(egress_x + BOX_W, proxy_nodes_y + NODE_H / 2, internet_cx - RADIUS - 2, proxy_nodes_y + NODE_H / 2, c),
        arrow(watch_x, proxy_nodes_y + NODE_H, watch_x, leaves_y - 2, c, dashed=True),
        arrow(pen_x + pen_w / 2, project_y, pen_x + pen_w / 2, proxy_y + NODE_H + LABEL + INSET + 2, c, dashed=True),
        edge_label(rw_x, edge_y, "read-write", c, c["group"]),
        edge_label(git_x, edge_y, ".git", c, c["group"]),
        edge_label(http_x, edge_y, "HTTP, HTTPS", c, c["group"]),
    ]
    body = "\n".join(p)
    return f'''<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}" \
font-family="-apple-system, BlinkMacSystemFont, 'Segoe UI', 'Noto Sans', Helvetica, Arial, sans-serif">
<title>How Pen works</title>
<defs><marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" \
orient="auto-start-reverse"><path d="M0,0 L10,5 L0,10 z" fill="{c["line"]}"/></marker></defs>
{body}
</svg>
'''


if __name__ == "__main__":
    here = Path(__file__).resolve().parent
    for name, c in THEMES.items():
        (here / f"how-it-works-{name}.svg").write_text(svg(c))
