#!/usr/bin/env python3
"""Builds results.json (machine-readable, compared by compare.py) and report.md
from one bench/run.sh (or bench/alternatives.sh) output directory.

Only measured values are reported. Where a value could not be measured (for
example no sample fell inside a phase), the field is null, never estimated.
"""
import csv
import json
import os
import statistics
import sys
from collections import defaultdict

MIB = 1024 * 1024


def load_json(path, default=None):
    try:
        with open(path) as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def load_jsonl(path):
    rows = []
    try:
        with open(path) as f:
            for line in f:
                line = line.strip()
                if line:
                    rows.append(json.loads(line))
    except OSError:
        pass
    return rows


def pct(values, p):
    if not values:
        return None
    v = sorted(values)
    i = max(0, min(len(v) - 1, int(round(p * len(v) + 0.5)) - 1))
    return v[i]


def r(x, n=2):
    return None if x is None else round(x, n)


def resources(samples, start, end):
    by = defaultdict(lambda: ([], []))
    for s in samples:
        if start <= s["ts"] <= end:
            cpu, mem = by[(s["kind"], s["name"])]
            cpu.append(s["cpu"])
            mem.append(s["mem"])
    out = {}
    for (kind, name), (cpu, mem) in sorted(by.items()):
        out[f"{kind}:{name}"] = {
            "samples": len(cpu),
            "cpu_cores_mean": r(statistics.fmean(cpu), 3),
            "cpu_cores_p95": r(pct(cpu, 0.95), 3),
            "cpu_cores_max": r(max(cpu), 3),
            "mem_mib_mean": r(statistics.fmean(mem) / MIB, 1),
            "mem_mib_max": r(max(mem) / MIB, 1),
        }
    return out


def mem_trend(samples, start, end, key):
    """Memory at the start and end of a long phase (5-minute windows) and the slope of a least-squares fit."""
    pts = [(s["ts"], s["mem"]) for s in samples if start <= s["ts"] <= end and f'{s["kind"]}:{s["name"]}' == key]
    if len(pts) < 20:
        return None
    first = [m for t, m in pts if t <= start + 300]
    last = [m for t, m in pts if t >= end - 300]
    n = len(pts)
    mt = sum(t for t, _ in pts) / n
    mm = sum(m for _, m in pts) / n
    den = sum((t - mt) ** 2 for t, _ in pts)
    slope = sum((t - mt) * (m - mm) for t, m in pts) / den if den else 0.0
    return {
        "first_5min_mib": r(statistics.fmean(first) / MIB, 1) if first else None,
        "last_5min_mib": r(statistics.fmean(last) / MIB, 1) if last else None,
        "slope_mib_per_hour": r(slope * 3600 / MIB, 1),
    }


def recovery(out_dir, case, events):
    ev = {e["event"]: e for e in events}
    br, rs, rd = ev.get(f"{case}_break"), ev.get(f"{case}_restore"), ev.get(f"{case}_ready")
    if not (br and rs):
        return None
    res = {"outage_s": r(rs["t"] - br["t"], 1), "ready_after_restore_s": r(rd["after_restore_s"], 2) if rd else None}
    for kind in ("metrics", "logs"):
        data = load_json(os.path.join(out_dir, f"recovery_{case}_{kind}.json"))
        if not data:
            continue
        tl = data.get("timeline", [])
        fails = [p["t"] for p in tl if p["failures"] > 0]
        last_fail = max(fails) if fails else None
        first_ok_after = next((p["t"] for p in tl if last_fail is not None and p["t"] > last_fail and p["acked"] > 0), None)
        res[kind] = {
            "failed_attempts": data.get("failed_attempts"),
            "failures_from_break_s": r(fails[0] - br["t"], 1) if fails else None,
            "ingest_ok_after_restore_s": r(first_ok_after - rs["t"], 1) if first_ok_after else (0.0 if not fails else None),
            "gave_up": data.get("gave_up"),
        }
    return res


def main():
    out_dir = sys.argv[1]
    env = load_json(os.path.join(out_dir, "environment.json"), {})
    phases = load_jsonl(os.path.join(out_dir, "phases.jsonl"))
    events = load_jsonl(os.path.join(out_dir, "events.jsonl"))
    verify = {v["name"]: v for v in load_jsonl(os.path.join(out_dir, "verify.jsonl"))}
    samples = []
    try:
        with open(os.path.join(out_dir, "samples.csv")) as f:
            for row in csv.DictReader(f):
                samples.append({"ts": float(row["ts"]), "kind": row["kind"], "name": row["name"], "cpu": float(row["cpu_cores"]), "mem": float(row["mem_bytes"])})
    except OSError:
        pass

    env_keys = ("vcpus", "cpu_model", "memory_bytes", "kernel", "os", "docker", "azure_vm_size", "git_commit")
    res = {
        "schema": 1,
        "system": load_json(os.path.join(out_dir, "system.json"), {"name": "hostlight"}),
        "environment": {k: env.get(k) for k in env_keys},
        "ingest": {}, "query": {}, "resources": {}, "recovery": {}, "sustained": {},
        "storage": load_jsonl(os.path.join(out_dir, "storage.jsonl")),
        "events": events,
    }

    for ph in phases:
        res["resources"][ph["name"]] = resources(samples, ph["start"], ph["end"])

    for name in sorted({p["name"] for p in phases} | set(verify)):
        for candidate in (name, f"{name}_metrics", f"{name}_logs"):
            data = load_json(os.path.join(out_dir, f"{candidate}.json"))
            if not data or "kind" not in data or candidate in res["ingest"]:
                continue
            v = verify.get(candidate, {})
            stored, distinct = v.get("stored_rows"), v.get("distinct_rows")
            stored = int(stored) if stored is not None else None
            distinct = int(distinct) if distinct is not None else None
            res["ingest"][candidate] = {
                "kind": data["kind"], "mode": data["mode"], "hosts": data["hosts"],
                "series_per_host": data.get("series_per_host"), "records_per_batch": data.get("records_per_batch"),
                "concurrency": data.get("concurrency"), "generate_s": data["generate_s"],
                "offered": data["offered"], "acked": data["acked"], "rejected": data["rejected"], "gave_up": data["gave_up"],
                "acked_per_s": data["acked_per_s"], "requests": data["requests"], "failed_attempts": data["failed_attempts"],
                "request_latency_ms": data.get("request_latency_ms"),
                "stored_rows": stored, "distinct_rows": distinct,
                "missing": (data["acked"] - distinct) if distinct is not None else None,
                "duplicates": (stored - distinct) if stored is not None and distinct is not None else None,
            }

    for name in ("query_1user", "query_8users"):
        data = load_json(os.path.join(out_dir, f"{name}.json"))
        if data:
            res["query"][name] = data

    for case in ("clickhouse_stop", "server_kill", "postgres_stop"):
        rec = recovery(out_dir, case, events)
        if rec:
            res["recovery"][case] = rec

    sus = next((p for p in phases if p["name"] == "sustained"), None)
    if sus:
        res["sustained"] = {"duration_min": r((sus["end"] - sus["start"]) / 60, 1), "memory": {}}
        for key in sorted({f'{s["kind"]}:{s["name"]}' for s in samples}):
            t = mem_trend(samples, sus["start"], sus["end"], key)
            if t:
                res["sustained"]["memory"][key] = t

    with open(os.path.join(out_dir, "results.json"), "w") as f:
        json.dump(res, f, indent=2)
    with open(os.path.join(out_dir, "report.md"), "w") as f:
        f.write(markdown(res))
    print(f"wrote {out_dir}/results.json and report.md")


def fmt(x, unit=""):
    if x is None:
        return "n/a"
    if isinstance(x, float):
        x = f"{x:,.2f}".rstrip("0").rstrip(".")
    elif isinstance(x, int):
        x = f"{x:,}"
    return f"{x}{unit}"


def markdown(res):
    e = res["environment"]
    gib = fmt(round((e.get('memory_bytes') or 0) / 2**30, 2))
    machine = (
        f"Machine: {e.get('vcpus')} vCPU ({e.get('cpu_model')}), {gib} GiB RAM, "
        f"{e.get('os')}, kernel {e.get('kernel')}, Docker {e.get('docker')}"
    )
    if e.get("azure_vm_size"):
        machine += f", Azure size {e['azure_vm_size']}"
    machine += f". Commit `{(e.get('git_commit') or '')[:12]}`."
    lines = [f"# Benchmark results: {res['system'].get('name', 'hostlight')}", "", machine, ""]
    if res["ingest"]:
        lines += ["## Ingestion", "",
                  "| Scenario | Mode | Acked/s | Offered | Acked | Rejected | Never acked | Stored | Missing | Duplicates | p50 ms | p95 ms | p99 ms | Failed attempts |",
                  "|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"]
        for name, i in res["ingest"].items():
            lat = i.get("request_latency_ms") or {}
            cells = [
                name, i["mode"], fmt(i["acked_per_s"]), fmt(i["offered"]), fmt(i["acked"]), fmt(i["rejected"]),
                fmt(i["gave_up"]), fmt(i["stored_rows"]), fmt(i["missing"]), fmt(i["duplicates"]),
                fmt(lat.get("p50")), fmt(lat.get("p95")), fmt(lat.get("p99")), fmt(i["failed_attempts"]),
            ]
            lines.append("| " + " | ".join(cells) + " |")
        lines.append("")
    if res["query"]:
        lines += ["## Query latency (dashboard API, signed in, while agent-like ingestion continues)", "",
                  "| Phase | Endpoint | Requests | Errors | p50 ms | p95 ms | p99 ms | max ms |", "|---|---|---:|---:|---:|---:|---:|---:|"]
        for name, q in res["query"].items():
            for ep, v in sorted(q["endpoints"].items()):
                l = v.get("latency_ms") or {}
                lines.append(f"| {name} ({fmt(q['requests_per_s'])} req/s) | {ep} | {fmt(v['requests'])} | {fmt(v['errors'])} | {fmt(l.get('p50'))} | {fmt(l.get('p95'))} | {fmt(l.get('p99'))} | {fmt(l.get('max'))} |")
        lines.append("")
    if res["recovery"]:
        lines += ["## Recovery", "", "| Case | Outage s | /readyz OK after restore s | Metrics ingest OK after restore s | Logs ingest OK after restore s | Never acked |",
                  "|---|---:|---:|---:|---:|---:|"]
        for case, v in res["recovery"].items():
            m, l = v.get("metrics", {}), v.get("logs", {})
            lines.append(f"| {case} | {fmt(v['outage_s'])} | {fmt(v['ready_after_restore_s'])} | {fmt(m.get('ingest_ok_after_restore_s'))} | {fmt(l.get('ingest_ok_after_restore_s'))} | {fmt((m.get('gave_up') or 0) + (l.get('gave_up') or 0))} |")
        lines += ["", "Data checks for the recovery runs are in the ingestion table (recovery_* rows).", ""]
    if res["resources"]:
        lines += ["## CPU and memory per phase", "", "CPU in cores (1.0 = one vCPU fully busy); memory without page cache.", "",
                  "| Phase | Component | CPU mean | CPU p95 | Mem mean MiB | Mem max MiB |", "|---|---|---:|---:|---:|---:|"]
        for ph, comps in res["resources"].items():
            for c, v in comps.items():
                lines.append(f"| {ph} | {c} | {fmt(v['cpu_cores_mean'])} | {fmt(v['cpu_cores_p95'])} | {fmt(v['mem_mib_mean'])} | {fmt(v['mem_mib_max'])} |")
        lines.append("")
    if res["sustained"].get("memory"):
        lines += [f"## Sustained load ({fmt(res['sustained']['duration_min'])} min): memory trend", "",
                  "| Component | First 5 min MiB | Last 5 min MiB | Slope MiB/h |", "|---|---:|---:|---:|"]
        for c, v in res["sustained"]["memory"].items():
            lines.append(f"| {c} | {fmt(v['first_5min_mib'])} | {fmt(v['last_5min_mib'])} | {fmt(v['slope_mib_per_hour'])} |")
        lines.append("")
    if res["storage"]:
        lines += ["## Storage (ClickHouse, end of run)", "", "| Table | Rows | Compressed MiB | Uncompressed MiB |", "|---|---:|---:|---:|"]
        for s in res["storage"]:
            lines.append(f"| {s['table']} | {fmt(int(s['rows']))} | {fmt(round(int(s['compressed_bytes']) / MIB, 1))} | {fmt(round(int(s['uncompressed_bytes']) / MIB, 1))} |")
        lines.append("")
    return "\n".join(lines)


if __name__ == "__main__":
    main()
