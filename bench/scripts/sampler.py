#!/usr/bin/env python3
"""Samples CPU and memory of Docker containers and named processes once per interval.

Reads cgroup v2 files directly (cheaper and more precise than `docker stats`):
CPU is the delta of cpu.stat usage_usec, memory is memory.current minus
inactive_file (the same "usage" `docker stats` reports). Processes (the agent,
the load generator) are read from /proc. Writes CSV rows:
    ts, kind, name, cpu_cores, mem_bytes
cpu_cores is CPU time used per wall-clock second (1.0 = one full vCPU).
Also writes kind=host, name=total for the whole VM from /proc/stat and
/proc/meminfo (MemTotal - MemAvailable).
Runs until SIGTERM/SIGINT.
"""
import argparse
import csv
import os
import signal
import subprocess
import sys
import time

CLK = os.sysconf("SC_CLK_TCK")
PAGE = os.sysconf("SC_PAGE_SIZE")
stop = False


def on_signal(*_):
    global stop
    stop = True


def containers():
    out = subprocess.run(["docker", "ps", "--no-trunc", "--format", "{{.ID}} {{.Names}}"], capture_output=True, text=True).stdout
    result = {}
    for line in out.splitlines():
        cid, name = line.split(" ", 1)
        bases = (
            f"/sys/fs/cgroup/system.slice/docker-{cid}.scope",
            f"/sys/fs/cgroup/docker/{cid}",
            f"/sys/fs/cgroup/memory/docker/{cid}",
        )
        for base in bases:
            if os.path.isdir(base):
                result[name] = base
                break
    return result


def read_kv(path):
    vals = {}
    try:
        with open(path) as f:
            for line in f:
                k, v = line.split()
                vals[k] = int(v)
    except (OSError, ValueError):
        pass
    return vals


def cgroup_sample(base):
    if base.startswith("/sys/fs/cgroup/memory/"):  # cgroup v1 (development sandboxes)
        cid = base.rsplit("/", 1)[1]
        try:
            with open(f"/sys/fs/cgroup/cpuacct/docker/{cid}/cpuacct.usage") as f:
                cpu = int(f.read()) / 1e9
            with open(f"{base}/memory.usage_in_bytes") as f:
                mem = int(f.read())
        except (OSError, ValueError):
            return None, None
        return cpu, mem - read_kv(f"{base}/memory.stat").get("total_inactive_file", 0)
    cpu = read_kv(f"{base}/cpu.stat").get("usage_usec")
    try:
        with open(f"{base}/memory.current") as f:
            mem = int(f.read())
    except (OSError, ValueError):
        return None, None
    mem -= read_kv(f"{base}/memory.stat").get("inactive_file", 0)
    return (cpu / 1e6 if cpu is not None else None), mem


def procs(names):
    found = {}
    for pid in os.listdir("/proc"):
        if not pid.isdigit():
            continue
        try:
            with open(f"/proc/{pid}/comm") as f:
                comm = f.read().strip()
            if comm not in names:
                continue
            with open(f"/proc/{pid}/stat") as f:
                fields = f.read().rsplit(")", 1)[1].split()
            cpu = (int(fields[11]) + int(fields[12])) / CLK
            rss = int(fields[21]) * PAGE
            prev = found.get(comm, (0.0, 0))
            found[comm] = (prev[0] + cpu, prev[1] + rss)
        except (OSError, IndexError, ValueError):
            continue
    return found


def host_sample():
    with open("/proc/stat") as f:
        parts = [int(x) for x in f.readline().split()[1:]]
    busy = sum(parts) - parts[3] - parts[4]  # minus idle and iowait
    mem = {}
    with open("/proc/meminfo") as f:
        for line in f:
            k, v = line.split(":")
            mem[k] = int(v.split()[0]) * 1024
    return busy / CLK, mem["MemTotal"] - mem["MemAvailable"]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--interval", type=float, default=1.0)
    ap.add_argument("--procs", default="hostlight-agent,loadgen")
    args = ap.parse_args()
    signal.signal(signal.SIGTERM, on_signal)
    signal.signal(signal.SIGINT, on_signal)
    names = set(args.procs.split(","))
    prev = {}
    cmap, refreshed = {}, 0.0
    with open(args.out, "a", newline="") as f:
        w = csv.writer(f)
        if f.tell() == 0:
            w.writerow(["ts", "kind", "name", "cpu_cores", "mem_bytes"])
        while not stop:
            now = time.time()
            if now - refreshed > 5:
                cmap, refreshed = containers(), now
            rows = []
            for name, base in cmap.items():
                rows.append(("container", name) + cgroup_sample(base))
            for name, (cpu, rss) in procs(names).items():
                rows.append(("process", name, cpu, rss))
            rows.append(("host", "total") + host_sample())
            for kind, name, cpu, mem in rows:
                key = (kind, name)
                if cpu is None or mem is None:
                    continue
                if key in prev and cpu >= prev[key][1]:
                    dt = now - prev[key][0]
                    w.writerow([f"{now:.3f}", kind, name, f"{(cpu - prev[key][1]) / dt:.4f}", mem])
                prev[key] = (now, cpu)
            f.flush()
            time.sleep(max(0.0, args.interval - (time.time() - now)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
