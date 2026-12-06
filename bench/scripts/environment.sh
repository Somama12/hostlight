#!/usr/bin/env bash
# Prints the machine the benchmark runs on as JSON: what the kernel reports, not
# what a provider advertises.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
vm_size="$(curl -fs --max-time 2 -H Metadata:true \
  'http://169.254.169.254/metadata/instance/compute/vmSize?api-version=2021-02-01&format=text' 2>/dev/null || true)"
python3 - "$root" "$vm_size" <<'PY'
import json, os, platform, re, shutil, subprocess, sys
root, vm_size = sys.argv[1], sys.argv[2]
def run(*cmd):
    try:
        return subprocess.run(cmd, capture_output=True, text=True, timeout=20).stdout.strip()
    except Exception:
        return ""
cpu = open("/proc/cpuinfo").read()
model = re.search(r"model name\s*:\s*(.*)", cpu)
flags = re.search(r"flags\s*:\s*(.*)", cpu)
mem = {l.split(":")[0]: int(l.split()[1]) for l in open("/proc/meminfo")}
osr = dict(l.strip().split("=", 1) for l in open("/etc/os-release") if "=" in l)
du = shutil.disk_usage("/var/lib/docker" if os.path.isdir("/var/lib/docker") else "/")
print(json.dumps({
    "vcpus": os.cpu_count(),
    "cpu_model": model.group(1) if model else "",
    "hypervisor": "hypervisor" in (flags.group(1).split() if flags else []),
    "lscpu": "\n".join(l for l in run("lscpu").splitlines() if not l.startswith(("Vulnerability", "Flags"))),
    "memory_bytes": mem["MemTotal"] * 1024,
    "swap_bytes": mem.get("SwapTotal", 0) * 1024,
    "kernel": platform.release(),
    "os": osr.get("PRETTY_NAME", "").strip('"'),
    "disk_total_bytes": du.total,
    "disk_free_bytes": du.free,
    "docker": run("docker", "version", "--format", "{{.Server.Version}}"),
    "compose": run("docker", "compose", "version", "--short"),
    "go": run("go", "version"),
    "azure_vm_size": vm_size or None,
    "github_runner": {k: os.environ.get(k) for k in ("RUNNER_NAME", "RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "GITHUB_RUN_ID", "GITHUB_SHA")} if os.environ.get("GITHUB_ACTIONS") else None,
    "git_commit": run("git", "-C", root, "rev-parse", "HEAD"),
}, indent=2))
PY
