#!/usr/bin/env bash
# Diagram audit: the pictures in docs/ must say what the code does today.
#
#   1. Every docs/*.svg holds the same text as its .excalidraw source. Whoever edits the source
#      and forgets to render it leaves reviewers on github.com with the old picture.
#   2. docs/nextaurora-architecture names what the code has: services, exchanges, queues, events,
#      tables, our counters, REST routes, and the gRPC calls OrderService makes. A new queue or a
#      removed table fails here until the picture shows it.
#   3. The code names in that picture still exist in the code.
#   4. No version numbers in it: Dependabot raises them, and nobody redraws the picture for that.
#
# What it can't see: a sentence that uses only valid names and is still wrong, such as how the
# outbox works. That needs a reader. Add such a sentence to .claude/tombstones.txt once it's false.
#
# Render after an edit: .claude/scripts/rebuild-diagrams.sh docs/<name>.excalidraw
# Usage: .claude/scripts/check-diagrams.sh   (CI runs it per PR, step "Diagram audit")
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
python3 - <<'PYEOF'
import glob, html, json, re, subprocess, sys
from collections import Counter

ARCH = "docs/nextaurora-architecture.excalidraw"
problems = []

def texts(path):
    return [e["text"] for e in json.load(open(path, encoding="utf-8"))["elements"]
            if e["type"] == "text" and not e.get("isDeleted")]

def read(pattern):
    return "\n".join(open(f, encoding="utf-8").read() for f in sorted(glob.glob(pattern, recursive=True)))

def found(what, pattern, code):
    # An empty result means the code moved and this check would pass without looking at anything.
    names = sorted(set(re.findall(pattern, code)))
    if not names:
        problems.append(f"check-diagrams.sh finds no {what} in the code any more: correct its pattern")
    return names

# 1. The rendered picture matches its source. Counted, because the same label can be there twice.
def lines(chunks):
    return Counter(line for c in chunks for l in c.split("\n") if (line := " ".join(l.split())))

for src in sorted(glob.glob("docs/**/*.excalidraw", recursive=True)):
    svg = src.removesuffix(".excalidraw") + ".svg"
    shown = lines(html.unescape(t) for t in
                  re.findall(r"<text[^>]*>(.*?)</text>", open(svg, encoding="utf-8").read(), re.S))
    wanted = lines(texts(src))
    for line in sorted((wanted - shown) | (shown - wanted)):
        problems.append(f"{svg} was not rendered after the last edit of its source: \"{line}\"")

# 2. What the code has. Section 3 compares it with the picture.
picture = "\n".join(texts(ARCH))
topology = read("NextAurora.Contracts/Messaging/MessagingTopology.cs")
services = read("*Service/**/*.cs")
endpoints = [open(f, encoding="utf-8").read() for f in sorted(glob.glob("*Service/Endpoints/*Endpoints.cs"))]
# Without the demo's own endpoints: the picture says in words what they do.
routes = "\n".join(f"{verb.upper()} /api/v1/{re.sub(r':[a-z]+}', '}', group + path).rstrip('/')}"
                   for c in endpoints for group in re.findall(r'MapV1ApiGroup\("\w+", "([\w-]+)"\)', c) if group != "demo"
                   for verb, path in re.findall(r'\bMap(Get|Post|Put|Patch|Delete)\("([^"]*)"', c))
have = {
    "service": found("services", r"Projects\.(\w+Service)\b", read("NextAurora.AppHost/AppHost.cs")),
    "exchange or queue": found("exchanges or queues", r'const string \w+ = "([^"]+)"', topology),
    "event": found("events", r"(?:record|class) (\w+)Event\b", read("NextAurora.Contracts/Events/*.cs")),
    "table": found("tables", r"DbSet<\w+> (\w+)", services),
    "counter": found("counters", r'CreateCounter<\w+>\("([^"]+)"', services),
    "gRPC call": found("gRPC calls", r"\bclient\.(\w+)Async\(", read("OrderService/Infrastructure/GrpcCatalogClient.cs")),
    "route": found("routes", r".+", routes),
}

# 3. What the picture names, the code has.
tracked = subprocess.run(["git", "ls-files", "*.cs", "*.proto", "*.ts", "*.tsx"],
                         capture_output=True, text=True, check=True).stdout.split("\n")[:-1]
code = "\n".join(open(f, encoding="utf-8").read() for f in tracked)
unbroken = re.sub(r"-\n\s*", "", picture)  # "OpenTele-" on one line, "metry" on the next
for name in sorted(set(re.findall(r"\bI?[A-Z][a-z]+(?:[A-Z][a-z]+)+\b", unbroken))):
    # The whole name, or what the picture shortens: PaymentCompleted for PaymentCompletedEvent.
    if not re.search(rf"\b{name}(?:Event|Async)?\b", code):
        problems.append(f"{ARCH} names {name}, which the code doesn't have")
# The names below stand in lists of their own, so both lists must be equal. Being somewhere in the code
# isn't enough: an RPC that OrderService no longer calls is still in the .proto file. And being somewhere
# in the picture isn't either: "GET /products" is also in "GET /products/{id}".
def spot(pattern):
    return [m for box in texts(ARCH) for m in re.findall(pattern, box, re.S)]

named = {
    # A service has a box of its own for its name.
    "service": spot(r"^(\w+Service)\Z"),
    "event": [n.removesuffix("Event") for l in spot(r"Events?:\s+(\w+(?:,\s*\w+)*)") for n in re.split(r",\s*", l)],
    "exchange or queue": spot(r"(?:queue|exchange):\s+([\w-]+)"),
    "gRPC call": [n for l in spot(r"gRPC\s+([A-Z]\w+(?:,\s*[A-Z]\w+)*)") for n in re.split(r",\s*", l)],
    # "orders-db (SQL Server)", an empty line, then the tables, each between dots or on its own line.
    "table": [n.strip() for l in spot(r"^\w+-db\b.*?\n\n(.*)") for n in re.split(r"[·\n]", l)
              if not re.search(r"UNIQUE\(|concurrency|wolverine schema", n)],
    "counter": [n for l in spot(r'"NextAurora"\):(.*?)(?:\n\n|\Z)') for n in re.sub(r"\s", "", l).split("·") if n],
    "route": [" ".join(r.split()) for r in spot(r"\b(?:GET|POST|PUT|PATCH|DELETE)\s+/api/[\w/{}-]+")],
}
for what, names in named.items():
    if not names:
        problems.append(f"check-diagrams.sh finds no {what} in {ARCH} any more: correct its pattern")
    problems += [f"{ARCH} names the {what} {n}; the code has {', '.join(have[what])}" for n in sorted(set(names) - set(have[what]))]
    problems += [f"{ARCH} doesn't show the {what} {n}" for n in sorted(set(have[what]) - set(names))]

# 4. No version numbers.
for version in re.findall(r"(?:\.NET|Aspire|React|Vite|PostgreSQL|Postgres|SQL Server|Redis|RabbitMQ|Keycloak|Wolverine)\s+v?\d[\d.]*", picture):
    problems.append(f"{ARCH} names a version, which goes stale with the next update: {version}")

for p in problems:
    print(f"DIAGRAM AUDIT: {p}")
if problems:
    sys.exit(1)
print("Diagram audit clean.")
PYEOF
