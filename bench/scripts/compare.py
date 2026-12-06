#!/usr/bin/env python3
"""Regression check: compares a benchmark results.json with a baseline (for
example bench/baselines/v0.1.0.json) and fails when a tracked value got worse by
more than its tolerance.

Usage: compare.py BASELINE.json CURRENT.json [--markdown OUT.md] [--warn-only]

Tolerances are deliberately wide: shared CI runners vary between runs, and a
regression gate that fires on noise gets ignored. Correctness checks (missing or
duplicated rows, requests never acknowledged) have no tolerance.
"""
import argparse
import json
import sys

# (path pattern, direction, relative tolerance, absolute slack, unit)
# direction: "higher" = higher is better, "lower" = lower is better, "zero" = must be 0.
RULES = [
    ("ingest.{s}.acked_per_s", "higher", 0.15, 0, "/s", "max_"),
    ("ingest.{s}.request_latency_ms.p95", "lower", 0.50, 5, " ms", "steady_"),
    ("ingest.{s}.missing", "zero", 0, 0, "", ""),
    ("ingest.{s}.duplicates", "zero", 0, 0, "", ""),
    ("ingest.{s}.gave_up", "zero", 0, 0, "", ""),
    ("query.{s}.endpoints.{e}.latency_ms.p95", "lower", 0.30, 10, " ms", ""),
    ("query.{s}.errors", "zero", 0, 0, "", ""),
    ("resources.{s}.container:{c}.mem_mib_max", "lower", 0.20, 20, " MiB", "steady_|sustained|idle"),
    ("resources.{s}.container:{c}.cpu_cores_mean", "lower", 0.25, 0.05, " cores", "steady_|sustained|idle"),
    ("recovery.{s}.ready_after_restore_s", "lower", 0, 10, " s", ""),
    ("recovery.{s}.metrics.ingest_ok_after_restore_s", "lower", 0, 10, " s", ""),
    ("recovery.{s}.logs.ingest_ok_after_restore_s", "lower", 0, 10, " s", ""),
]


def get(d, path):
    for part in path:
        if not isinstance(d, dict) or part not in d:
            return None
        d = d[part]
    return d


def expand(results, pattern, scenario_filter):
    """Yields concrete key paths for a pattern, using the keys present in results."""
    parts = pattern.split(".")

    def walk(d, i, acc):
        if i == len(parts):
            yield acc
            return
        p = parts[i]
        if "{" in p and isinstance(d, dict):
            prefix = p.split("{")[0]
            for k in d:
                if k.startswith(prefix):
                    yield from walk(d[k], i + 1, acc + [k])
        elif isinstance(d, dict) and p in d:
            yield from walk(d[p], i + 1, acc + [p])

    for path in walk(results, 0, []):
        if scenario_filter and not any(path[1].startswith(f) for f in scenario_filter.split("|")):
            continue
        yield path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("baseline")
    ap.add_argument("current")
    ap.add_argument("--markdown")
    ap.add_argument("--warn-only", action="store_true")
    a = ap.parse_args()
    base = json.load(open(a.baseline))
    cur = json.load(open(a.current))
    rows, failures = [], 0
    for pattern, direction, rel, slack, unit, filt in RULES:
        for path in expand(cur, pattern, filt):
            c = get(cur, path)
            b = get(base, path)
            if not isinstance(c, (int, float)):
                continue
            key = ".".join(path)
            if direction == "zero":
                ok = c == 0
                limit = 0
            elif b is None:
                rows.append((key, None, c, None, "new", unit))
                continue
            elif direction == "higher":
                limit = b * (1 - rel) - slack
                ok = c >= limit
            else:
                limit = b * (1 + rel) + slack
                ok = c <= limit
            if not ok:
                failures += 1
            if direction == "zero" and ok:
                continue  # keep the table about values that move
            rows.append((key, b, c, limit, "ok" if ok else "REGRESSION", unit))
    lines = ["| Value | Baseline | Current | Limit | Result |", "|---|---:|---:|---:|---|"]
    for key, b, c, limit, status, unit in rows:
        f = lambda x: "n/a" if x is None else (f"{x:,.2f}".rstrip("0").rstrip(".") + unit)
        lines.append(f"| {key} | {f(b)} | {f(c)} | {f(limit)} | {status} |")
    verdict = f"{failures} regression(s) against {a.baseline}" if failures else f"No regressions against {a.baseline}"
    text = f"## Benchmark regression check\n\n{verdict}.\n\n" + "\n".join(lines) + "\n"
    print(text)
    if a.markdown:
        with open(a.markdown, "w") as fh:
            fh.write(text)
    return 1 if failures and not a.warn_only else 0


if __name__ == "__main__":
    sys.exit(main())
