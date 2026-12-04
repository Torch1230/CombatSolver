#!/usr/bin/env python3
"""
Cross-platform unified Vast.ai sharded benchmark, gate, soak, fuzz, and bundle runner
for CombatSolver (Windows / macOS / Linux, Python 3.10+ stdlib only).

Reads private cluster connection details from `.local/vast-cluster.json` (gitignored; see
`tools/search/vast-cluster.example.json`), `CS_VAST_CONFIG`, or `--config`.
Env overrides: `CS_VAST_HOST`, `CS_VAST_PORT`, `CS_VAST_BENCH_ROOT`, `CS_VAST_PYTHON`.

Subcommands:
  touchstone     39-case touchstone screen (pbs0x,m1x), default 16w x dop4 (64 cores / 1 band)
  full219        219-case full golden set (corpora,choices,m1x,pbs0x), default 24w x dop4
  soak           Sharded --soak-deploy (0..N-1 + custom_beam135), default 32w x dop4
  fuzz           Sharded --fuzz-combat with deterministic per-shard seeds, default 16w x dop4
  batch-bundles  Sharded --batch-bundles (lockstep-only or deploy), default 16w x dop4
  gates-dop8     Parallel OfflineSearchHarness gate suite (4w x dop8, 32 cores / 1 band)
  status         Inspect /workspace/cs-bench/slots locks, 3x64-core bands, and active PIDs
  clean          Clean a remote slot, expired runs, and leftover /dev/shm/cs-bench-* dirs
"""
from __future__ import annotations

import argparse
import hashlib
import io
import json
import math
import os
import pathlib
import posixpath
import re
import shlex
import subprocess
import sys
import tarfile
import time
from dataclasses import dataclass
from typing import Any

SCRIPT_PATH = pathlib.Path(__file__).resolve()
DEFAULT_REPO_ROOT = SCRIPT_PATH.parents[2]
EXAMPLE_CONFIG_PATH = SCRIPT_PATH.with_name("vast-cluster.example.json")

ALLOWED_REMOTE_ROOT = "/workspace/cs-bench"
FORBIDDEN_REMOTE_SUBSTRINGS = ("deckprofiler", "/workspace/deckprofiler")
REMOTE_MIRROR_BIN_REL = ".local/tool-build/OfflineSearchHarness/bin/Release/net9.0"

SSH_OPTS = [
    "-o", "BatchMode=yes",
    "-o", "ConnectTimeout=15",
    "-o", "ServerAliveInterval=15",
    "-o", "ServerAliveCountMax=3",
]

SAFE_TOKEN_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")
PLACEHOLDER_HOST_RE = re.compile(r"<[^>]+>")


@dataclass(frozen=True)
class ClusterConfig:
    ssh_host: str
    ssh_port: str
    remote_bench_root: str
    remote_python: str
    template_portables: tuple[str, ...]
    template_mirrors: tuple[str, ...]
    default_baseline_dir: str
    host_physical_cores: int
    numa_nodes: int
    num_bands: int
    config_source: str


def validate_token(name: str, value: str) -> str:
    if not SAFE_TOKEN_RE.match(value) or ".." in value:
        raise SystemExit(
            f"Invalid {name} '{value}': must match {SAFE_TOKEN_RE.pattern} and not contain '..'"
        )
    return value


def validate_remote_path(label: str, path: str, allowed_root: str = ALLOWED_REMOTE_ROOT) -> str:
    if not path or not path.startswith("/"):
        raise SystemExit(f"Invalid remote path for {label}: '{path}' (must be absolute POSIX path)")
    norm = posixpath.normpath(path)
    low = norm.lower()
    for bad in FORBIDDEN_REMOTE_SUBSTRINGS:
        if bad in low:
            raise SystemExit(f"REFUSED: remote path for {label} touches forbidden area: {norm}")
    root_norm = posixpath.normpath(allowed_root)
    if norm != root_norm and not norm.startswith(root_norm + "/"):
        raise SystemExit(
            f"REFUSED: remote path for {label} '{norm}' escapes allowed whitelist '{root_norm}'"
        )
    return norm


def find_git_common_root(repo_root: pathlib.Path) -> pathlib.Path | None:
    try:
        res = subprocess.run(
            ["git", "-C", str(repo_root), "rev-parse", "--git-common-dir"],
            text=True,
            capture_output=True,
            check=False,
            timeout=10,
        )
        if res.returncode == 0 and res.stdout.strip():
            common = pathlib.Path(res.stdout.strip())
            if not common.is_absolute():
                common = (repo_root / common).resolve()
            else:
                common = common.resolve()
            if common.name == ".git":
                return common.parent
    except OSError:
        pass
    return None


def git_info(repo_root: pathlib.Path) -> str:
    try:
        sha = subprocess.run(
            ["git", "-C", str(repo_root), "rev-parse", "--short", "HEAD"],
            text=True,
            capture_output=True,
            check=False,
            timeout=10,
        )
        br = subprocess.run(
            ["git", "-C", str(repo_root), "rev-parse", "--abbrev-ref", "HEAD"],
            text=True,
            capture_output=True,
            check=False,
            timeout=10,
        )
        if sha.returncode == 0:
            branch = br.stdout.strip() if br.returncode == 0 else "?"
            return f"{branch}@{sha.stdout.strip()}"
    except OSError:
        pass
    return "unknown"


def load_cluster_config(
    repo_root: pathlib.Path,
    explicit_config: str | None,
    dry_run: bool,
) -> ClusterConfig:
    candidates: list[pathlib.Path] = []
    if explicit_config:
        candidates.append(pathlib.Path(explicit_config).expanduser().resolve())
    elif os.environ.get("CS_VAST_CONFIG"):
        candidates.append(pathlib.Path(os.environ["CS_VAST_CONFIG"]).expanduser().resolve())
    else:
        candidates.append(repo_root / ".local" / "vast-cluster.json")
        common_root = find_git_common_root(repo_root)
        if common_root and common_root != repo_root:
            candidates.append(common_root / ".local" / "vast-cluster.json")
        if DEFAULT_REPO_ROOT != repo_root:
            candidates.append(DEFAULT_REPO_ROOT / ".local" / "vast-cluster.json")

    chosen: pathlib.Path | None = None
    for cand in candidates:
        if cand.is_file():
            chosen = cand
            break

    if chosen is None:
        if explicit_config or os.environ.get("CS_VAST_CONFIG"):
            raise SystemExit(f"Specified Vast.ai cluster config not found: {candidates[0]}")
        if dry_run and EXAMPLE_CONFIG_PATH.is_file():
            chosen = EXAMPLE_CONFIG_PATH
        elif os.environ.get("CS_VAST_HOST") and os.environ.get("CS_VAST_PORT"):
            chosen = EXAMPLE_CONFIG_PATH if EXAMPLE_CONFIG_PATH.is_file() else None
        else:
            raise SystemExit(
                "Missing private Vast.ai cluster config '.local/vast-cluster.json'.\n"
                f"Copy '{EXAMPLE_CONFIG_PATH}' to '{repo_root / '.local' / 'vast-cluster.json'}' "
                "and fill in ssh_host / ssh_port (or pass --config / set CS_VAST_CONFIG / CS_VAST_HOST + CS_VAST_PORT)."
            )

    raw: dict[str, Any] = {}
    if chosen is not None and chosen.is_file():
        raw = json.loads(chosen.read_text(encoding="utf-8-sig"))

    ssh_host = os.environ.get("CS_VAST_HOST") or str(raw.get("ssh_host") or "")
    ssh_port = str(os.environ.get("CS_VAST_PORT") or raw.get("ssh_port") or "22")
    remote_bench_root = validate_remote_path(
        "remote_bench_root",
        os.environ.get("CS_VAST_BENCH_ROOT") or str(raw.get("remote_bench_root") or ALLOWED_REMOTE_ROOT),
        ALLOWED_REMOTE_ROOT,
    )
    remote_python = os.environ.get("CS_VAST_PYTHON") or str(raw.get("remote_python") or "/venv/main/bin/python")
    raw_portables = raw.get("template_portables") or [
        f"{remote_bench_root}/portable_wave45_final_219",
        f"{remote_bench_root}/portable_wave3b_clean_23109e6a",
        f"{remote_bench_root}/portable",
    ]
    raw_mirrors = raw.get("template_mirrors") or [
        f"{remote_bench_root}/repo_mirror_wave45_final_219",
        f"{remote_bench_root}/repo_mirror_wave3b_clean_23109e6a",
        f"{remote_bench_root}/repo_mirror",
    ]
    template_portables = tuple(
        validate_remote_path("template_portables", str(p), remote_bench_root) for p in raw_portables
    )
    template_mirrors = tuple(
        validate_remote_path("template_mirrors", str(m), remote_bench_root) for m in raw_mirrors
    )
    default_baseline_dir = str(raw.get("default_baseline_dir") or ".local/baselines/wave6_e7f4b154")
    host_physical_cores = int(raw.get("host_physical_cores") or 192)
    numa_nodes = int(raw.get("numa_nodes") or 2)
    num_bands = int(raw.get("num_bands") or 3)

    if host_physical_cores <= 0 or numa_nodes <= 0 or num_bands <= 0:
        raise SystemExit("Cluster topology values (host_physical_cores, numa_nodes, num_bands) must be positive")
    if host_physical_cores % (numa_nodes * num_bands) != 0:
        raise SystemExit(
            f"host_physical_cores ({host_physical_cores}) must be divisible by numa_nodes*num_bands ({numa_nodes * num_bands})"
        )

    if not dry_run:
        if not ssh_host or PLACEHOLDER_HOST_RE.search(ssh_host):
            raise SystemExit(
                f"Invalid or placeholder ssh_host '{ssh_host}' from {chosen}. "
                "Configure a real host in .local/vast-cluster.json or set CS_VAST_HOST."
            )
        if not re.fullmatch(r"\d{1,5}", ssh_port):
            raise SystemExit(f"Invalid ssh_port '{ssh_port}'")

    return ClusterConfig(
        ssh_host=ssh_host,
        ssh_port=ssh_port,
        remote_bench_root=remote_bench_root,
        remote_python=remote_python,
        template_portables=template_portables,
        template_mirrors=template_mirrors,
        default_baseline_dir=default_baseline_dir,
        host_physical_cores=host_physical_cores,
        numa_nodes=numa_nodes,
        num_bands=num_bands,
        config_source=str(chosen) if chosen else "env",
    )


def enforce_anti_1w_gate(
    command: str,
    workers: int,
    dop: int,
    item_count: int,
    allow_serial_debug: bool,
    host_physical_cores: int = 192,
) -> None:
    if workers <= 0 or dop <= 0:
        print("ERROR: --workers and --dop must be positive integers", file=sys.stderr)
        raise SystemExit(2)
    if workers * dop > host_physical_cores:
        print(
            f"ERROR: Refusing oversubscription: workers({workers}) * dop({dop}) = {workers * dop} > "
            f"host_physical_cores({host_physical_cores})",
            file=sys.stderr,
        )
        raise SystemExit(2)
    multi_case_commands = {"touchstone", "full219", "soak", "fuzz", "batch-bundles"}
    if command in multi_case_commands and item_count > 3 and workers < 4 and not allow_serial_debug:
        print(
            f"[ANTI-1W GATE REJECTED] 禁止在 Vast.ai {host_physical_cores} 核主机使用 --workers {workers} (<4) "
            f"串行跑多用例任务 '{command}' (items={item_count})！\n"
            "请使用默认并行度（如 --workers 16 --dop 4 或 --workers 24/32 --dop 4）；\n"
            "仅在明确单步调试时可追加 --allow-single-worker-debug（或 --allow-serial-debug）放行。",
            file=sys.stderr,
        )
        raise SystemExit(2)


def sha256_file(path: pathlib.Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def discover_local_binaries(repo_root: pathlib.Path) -> tuple[list[pathlib.Path], dict[str, str]]:
    mod_candidates = [
        repo_root / ".godot" / "mono" / "temp" / "bin" / "Release" / "CombatSolver.dll",
        repo_root / "bin" / "Release" / "net9.0" / "CombatSolver.dll",
    ]
    local_mod_dll = next((p for p in mod_candidates if p.is_file()), mod_candidates[0])
    local_mod_pdb = local_mod_dll.with_suffix(".pdb")

    harness_dir = repo_root / ".local" / "tool-build" / "OfflineSearchHarness" / "bin" / "Release" / "net9.0"
    local_harness_dll = harness_dir / "OfflineSearchHarness.dll"
    local_harness_pdb = harness_dir / "OfflineSearchHarness.pdb"
    local_harness_mod_dll = harness_dir / "CombatSolver.dll"

    missing = [p for p in (local_mod_dll, local_harness_dll) if not p.is_file()]
    if missing:
        build_hint = (
            "Missing Release build artifact(s):\n"
            + "\n".join(f"  - {m}" for m in missing)
            + "\nBuild them locally with low CPU impact (-m:2):\n"
            f"  dotnet build {repo_root / 'CombatSolver.csproj'} -c Release "
            "-p:CopyModOnBuild=false -p:BuildRustCombatKernelOnBuild=false -p:StageRustCombatKernelEnabled=false -m:2\n"
            f"  dotnet build {repo_root / 'tools/search/OfflineSearchHarness/OfflineSearchHarness.csproj'} -c Release "
            "-p:CopyModOnBuild=false -p:BuildRustCombatKernelOnBuild=false -p:StageRustCombatKernelEnabled=false -m:2"
        )
        raise SystemExit(build_hint)

    upload_files: list[pathlib.Path] = [local_mod_dll, local_harness_dll]
    for opt_pdb in (local_mod_pdb, local_harness_pdb):
        if opt_pdb.is_file():
            upload_files.append(opt_pdb)
        else:
            print(f"[warn] Optional PDB missing (skipping): {opt_pdb}", file=sys.stderr)

    hashes = {p.name: sha256_file(p) for p in upload_files}
    if local_harness_mod_dll.is_file() and sha256_file(local_harness_mod_dll) != hashes["CombatSolver.dll"]:
        print(
            "[warn] Harness copy of CombatSolver.dll differs from mod Release CombatSolver.dll; "
            "uploading mod Release copy to both remote locations.",
            file=sys.stderr,
        )
    return upload_files, hashes


def run_ssh(
    cfg: ClusterConfig,
    cmd: str,
    *,
    check: bool = True,
    timeout: int = 180,
    retries: int = 2,
) -> subprocess.CompletedProcess[str]:
    full = ["ssh", *SSH_OPTS, "-p", cfg.ssh_port, cfg.ssh_host, cmd]
    last_exc: subprocess.TimeoutExpired | None = None
    attempts = max(1, retries)
    res: subprocess.CompletedProcess[str] | None = None
    for attempt in range(attempts):
        try:
            res = subprocess.run(full, text=True, capture_output=True, timeout=timeout, encoding="utf-8", errors="replace")
            break
        except subprocess.TimeoutExpired as exc:
            last_exc = exc
            if attempt + 1 < attempts:
                print(f"[ssh] TIMEOUT after {timeout}s (retrying once): {cmd[:120]}", flush=True)
                continue
            print(f"[ssh] TIMEOUT after {timeout}s (retry exhausted): {cmd[:120]}", file=sys.stderr)
            raise SystemExit(124) from last_exc
    assert res is not None
    if check and res.returncode != 0:
        print(f"[ssh] FAILED (rc={res.returncode}): {cmd[:200]}", file=sys.stderr)
        if res.stdout:
            print("STDOUT:", res.stdout[-2000:], file=sys.stderr)
        if res.stderr:
            print("STDERR:", res.stderr[-2000:], file=sys.stderr)
        raise SystemExit(res.returncode)
    return res


def run_scp_up(cfg: ClusterConfig, local: pathlib.Path, remote: str, timeout: int = 240) -> None:
    validate_remote_path("scp_up", remote, cfg.remote_bench_root)
    full = ["scp", *SSH_OPTS, "-P", cfg.ssh_port, str(local), f"{cfg.ssh_host}:{remote}"]
    last_exc: subprocess.TimeoutExpired | None = None
    res: subprocess.CompletedProcess[str] | None = None
    for attempt in range(2):
        try:
            res = subprocess.run(full, text=True, capture_output=True, timeout=timeout, encoding="utf-8", errors="replace")
            break
        except subprocess.TimeoutExpired as exc:
            last_exc = exc
            if attempt == 0:
                print(f"[scp] UP TIMEOUT after {timeout}s (retrying once): {local.name} -> {remote}", flush=True)
                continue
            print(f"[scp] UP TIMEOUT after {timeout}s (retry exhausted): {local.name} -> {remote}", file=sys.stderr)
            raise SystemExit(124) from last_exc
    assert res is not None
    if res.returncode != 0:
        print(f"[scp] UP FAILED: {local} -> {remote}", file=sys.stderr)
        print("STDERR:", res.stderr[-1500:], file=sys.stderr)
        raise SystemExit(res.returncode)


def run_scp_down(cfg: ClusterConfig, remote: str, local: pathlib.Path, timeout: int = 240) -> None:
    validate_remote_path("scp_down", remote, cfg.remote_bench_root)
    local.parent.mkdir(parents=True, exist_ok=True)
    full = ["scp", *SSH_OPTS, "-P", cfg.ssh_port, f"{cfg.ssh_host}:{remote}", str(local)]
    last_exc: subprocess.TimeoutExpired | None = None
    res: subprocess.CompletedProcess[str] | None = None
    for attempt in range(2):
        try:
            res = subprocess.run(full, text=True, capture_output=True, timeout=timeout, encoding="utf-8", errors="replace")
            break
        except subprocess.TimeoutExpired as exc:
            last_exc = exc
            if attempt == 0:
                print(f"[scp] DOWN TIMEOUT after {timeout}s (retrying once): {remote} -> {local.name}", flush=True)
                continue
            print(f"[scp] DOWN TIMEOUT after {timeout}s (retry exhausted): {remote} -> {local.name}", file=sys.stderr)
            raise SystemExit(124) from last_exc
    assert res is not None
    if res.returncode != 0:
        print(f"[scp] DOWN FAILED: {remote} -> {local}", file=sys.stderr)
        print("STDERR:", res.stderr[-1500:], file=sys.stderr)
        raise SystemExit(res.returncode)


def build_artifacts_tgz(dest: pathlib.Path, files: list[pathlib.Path]) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    with tarfile.open(dest, "w:gz") as tf:
        for p in files:
            tf.add(str(p), arcname=p.name)


def build_control_tgz(dest: pathlib.Path, scripts: dict[str, str]) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    with tarfile.open(dest, "w:gz") as tf:
        for fname, content in scripts.items():
            raw = content.replace("\r\n", "\n").encode("utf-8")
            ti = tarfile.TarInfo(name=fname)
            ti.size = len(raw)
            ti.mode = 0o755
            ti.mtime = int(time.time())
            tf.addfile(ti, io.BytesIO(raw))


def safe_extract_tgz(tgz_path: pathlib.Path, dest_dir: pathlib.Path) -> None:
    dest_resolved = dest_dir.resolve()
    with tarfile.open(tgz_path, "r:gz") as tf:
        for member in tf.getmembers():
            if member.issym() or member.islnk():
                raise RuntimeError(f"Refusing link tar member: {member.name}")
            target = (dest_dir / member.name).resolve()
            try:
                target.relative_to(dest_resolved)
            except ValueError as exc:
                raise RuntimeError(f"Refusing unsafe tar member path: {member.name}") from exc
        if sys.version_info >= (3, 12):
            tf.extractall(dest_dir, filter="data")
        else:
            tf.extractall(dest_dir)


# ---------------------------------------------------------------------------
# Embedded pure-LF remote helpers (executed on Vast.ai Linux host)
# ---------------------------------------------------------------------------

REMOTE_BAND_ALLOC_PY = '''#!/venv/main/bin/python
"""Shared NUMA 3-band flock allocator for /workspace/cs-bench/slots/.band_locks/."""
from __future__ import annotations

import fcntl
import math
import os
from pathlib import Path

_HELD_FDS: list[int] = []


def acquire_bands(
    bench_root: str,
    slot_name: str,
    tag: str,
    total_cores: int,
    requested_band: str = "auto",
    host_cores: int = 192,
    numa_nodes: int = 2,
    num_bands: int = 3,
) -> tuple[list[int], list[tuple[int, int]]]:
    band_locks_dir = Path(bench_root) / "slots" / ".band_locks"
    band_locks_dir.mkdir(parents=True, exist_ok=True)
    cores_per_band = host_cores // num_bands
    bands_needed = max(1, math.ceil(total_cores / cores_per_band))
    if bands_needed > num_bands:
        raise SystemExit(f"Requested {total_cores} cores exceeds host capacity {host_cores}")

    def try_lock(band: int) -> int | None:
        lock_path = band_locks_dir / f"band_{band}.lock"
        fd = os.open(str(lock_path), os.O_CREAT | os.O_RDWR, 0o666)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            os.close(fd)
            return None
        os.ftruncate(fd, 0)
        os.write(fd, f"slot={slot_name} tag={tag} pid={os.getpid()} band={band}\\n".encode("utf-8"))
        return fd

    def release(fds: list[int]) -> None:
        for fd in fds:
            try:
                os.close(fd)
            except OSError:
                pass

    candidate_sets: list[list[int]] = []
    if requested_band != "auto":
        parsed = [int(x.strip()) for x in requested_band.split(",") if x.strip()]
        if not parsed or any(b < 0 or b >= num_bands for b in parsed):
            raise SystemExit(f"Invalid core band spec '{requested_band}' for num_bands={num_bands}")
        if len(parsed) < bands_needed:
            # Expand with remaining bands in order 2, 1, 0
            for b in (2, 1, 0):
                if b not in parsed and len(parsed) < bands_needed:
                    parsed.append(b)
        candidate_sets.append(parsed[:bands_needed])
    else:
        if bands_needed == 1:
            candidate_sets = [[2], [1], [0]]
        elif bands_needed == 2:
            candidate_sets = [[0, 1], [1, 2], [0, 2]]
        else:
            candidate_sets = [list(range(num_bands))]

    acquired: list[int] | None = None
    for group in candidate_sets:
        fds: list[int] = []
        ok = True
        for b in group:
            fd = try_lock(b)
            if fd is None:
                ok = False
                break
            fds.append(fd)
        if ok:
            _HELD_FDS.extend(fds)
            acquired = sorted(group)
            break
        release(fds)

    if acquired is None:
        busy_info: list[str] = []
        for b in range(num_bands):
            lp = band_locks_dir / f"band_{b}.lock"
            txt = lp.read_text(encoding="utf-8", errors="replace").strip() if lp.is_file() else "unknown"
            busy_info.append(f"band_{b}=({txt})")
        raise SystemExit(
            f"ERROR: Cannot acquire {bands_needed} free 64-core band(s) for {total_cores} cores. "
            f"Current locks: {'; '.join(busy_info)}"
        )

    cores_per_numa = host_cores // numa_nodes
    band_cores_per_node = cores_per_numa // num_bands
    ranges: list[tuple[int, int]] = []
    for b in acquired:
        base = b * band_cores_per_node
        for node in range(numa_nodes):
            lo = node * cores_per_numa + base
            hi = lo + band_cores_per_node - 1
            ranges.append((lo, hi))
    return acquired, ranges


def build_worker_core_slices(
    bands: list[int],
    workers: int,
    dop: int,
    host_cores: int = 192,
    numa_nodes: int = 2,
    num_bands: int = 3,
) -> list[str]:
    cores_per_numa = host_cores // numa_nodes
    band_cores_per_node = cores_per_numa // num_bands
    slices_by_node: list[list[str]] = [[] for _ in range(numa_nodes)]
    for b in bands:
        base = b * band_cores_per_node
        for node in range(numa_nodes):
            node_start = node * cores_per_numa + base
            node_end = node_start + band_cores_per_node - 1
            cur = node_start
            while cur + dop - 1 <= node_end:
                slices_by_node[node].append(f"{cur}-{cur + dop - 1}")
                cur += dop

    interleaved: list[str] = []
    max_len = max((len(s) for s in slices_by_node), default=0)
    for i in range(max_len):
        for node in range(numa_nodes):
            if i < len(slices_by_node[node]):
                interleaved.append(slices_by_node[node][i])

    if not interleaved:
        raise SystemExit(f"No valid core slices for bands={bands} dop={dop}")
    return [interleaved[w % len(interleaved)] for w in range(workers)]
'''


REMOTE_SUITE_WRAPPER_PY = '''#!/venv/main/bin/python
"""Slot-isolated multi-band wrapper around /workspace/cs-bench/scripts/run_suite.py."""
from __future__ import annotations

import os
import sys

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import band_alloc  # noqa: E402

BENCH_ROOT = os.environ.get("CS_BENCH_ROOT", "/workspace/cs-bench")
SCRIPTS_DIR = f"{BENCH_ROOT}/scripts"
if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import run_suite  # type: ignore  # noqa: E402


def parse_int_arg(argv: list[str], flag: str, default: int) -> int:
    for i, tok in enumerate(argv):
        if tok == flag and i + 1 < len(argv):
            return int(argv[i + 1])
        if tok.startswith(flag + "="):
            return int(tok.split("=", 1)[1])
    return default


def main() -> int:
    slot_name = os.environ.get("CS_SLOT_NAME", "default")
    tag = os.environ.get("CS_SLOT_TAG", "run")
    requested_band = os.environ.get("CS_SLOT_CORE_BAND", "auto")
    host_cores = int(os.environ.get("CS_HOST_CORES", "192"))
    numa_nodes = int(os.environ.get("CS_NUMA_NODES", "2"))
    num_bands = int(os.environ.get("CS_NUM_BANDS", "3"))
    workers = parse_int_arg(sys.argv[1:], "--workers", 16)
    dop = parse_int_arg(sys.argv[1:], "--dop", 4)

    bands, ranges = band_alloc.acquire_bands(
        BENCH_ROOT, slot_name, tag, workers * dop, requested_band,
        host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    slices = band_alloc.build_worker_core_slices(
        bands, workers, dop, host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )

    def slot_assign_core_range(worker_idx: int, _dop: int) -> str:
        return slices[worker_idx % len(slices)]

    run_suite.assign_core_range = slot_assign_core_range
    range_desc = ", ".join(f"{lo}-{hi}" for lo, hi in ranges)
    print(
        f"[slot={slot_name}] Core bands={bands} ({range_desc}, requested={requested_band}, "
        f"workers={workers}, dop={dop})",
        flush=True,
    )
    return int(run_suite.main())


if __name__ == "__main__":
    raise SystemExit(main())
'''


REMOTE_SOAK_RUNNER_PY = '''#!/venv/main/bin/python
"""Band-isolated parallel Vast.ai runner for OfflineSearchHarness --soak-deploy."""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import math
import os
import queue
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import band_alloc  # noqa: E402


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    s = sorted(values)
    idx = p * (len(s) - 1)
    lo = int(math.floor(idx))
    hi = int(math.ceil(idx))
    if lo == hi:
        return float(s[lo])
    return float(s[lo] + (s[hi] - s[lo]) * (idx - lo))


def run_job(
    slice_pool: queue.Queue[str],
    job_name: str,
    cmd: list[str],
    dop: int,
    log_path: Path,
) -> dict[str, Any]:
    core_slice = slice_pool.get()
    try:
        full_cmd = ["/usr/bin/taskset", "-c", core_slice] + cmd
        env = os.environ.copy()
        env["DOTNET_gcServer"] = "0"
        env["DOTNET_PROCESSOR_COUNT"] = str(dop)
        t0 = time.monotonic()
        proc = subprocess.run(
            full_cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
            text=True, env=env, timeout=360,
        )
        elapsed = time.monotonic() - t0
        if proc.returncode != 0:
            log_path.write_text(proc.stdout, encoding="utf-8")
        return {"job": job_name, "rc": proc.returncode, "elapsed_s": round(elapsed, 2), "cores": core_slice}
    finally:
        slice_pool.put(core_slice)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--portable-script", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--fights", type=int, default=200)
    ap.add_argument("--seed", type=int, default=4026)
    ap.add_argument("--pool", default="high-risk")
    ap.add_argument("--profile", default="Medium")
    ap.add_argument("--dop", type=int, default=4)
    ap.add_argument("--workers", type=int, default=32)
    ap.add_argument("--budget-ms", type=int, default=15000)
    args = ap.parse_args()

    bench_root = os.environ.get("CS_BENCH_ROOT", "/workspace/cs-bench")
    slot_name = os.environ.get("CS_SLOT_NAME", "default")
    tag = os.environ.get("CS_SLOT_TAG", "soak")
    req_band = os.environ.get("CS_SLOT_CORE_BAND", "auto")
    host_cores = int(os.environ.get("CS_HOST_CORES", "192"))
    numa_nodes = int(os.environ.get("CS_NUMA_NODES", "2"))
    num_bands = int(os.environ.get("CS_NUM_BANDS", "3"))

    bands, ranges = band_alloc.acquire_bands(
        bench_root, slot_name, tag, args.workers * args.dop, req_band,
        host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    slices = band_alloc.build_worker_core_slices(
        bands, args.workers, args.dop, host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    print(f"[slot={slot_name}] SOAK bands={bands} ranges={ranges} workers={args.workers}x{args.dop}", flush=True)

    out_dir = Path(args.out_dir)
    shards_dir = out_dir / "shards"
    logs_dir = out_dir / "fail_logs"
    shards_dir.mkdir(parents=True, exist_ok=True)
    logs_dir.mkdir(parents=True, exist_ok=True)

    slice_pool: queue.Queue[str] = queue.Queue()
    for s in slices:
        slice_pool.put(s)

    jobs: list[tuple[str, list[str], Path]] = []
    beam135_json = shards_dir / "custom_beam135.json"
    jobs.append((
        "custom_beam135",
        [
            args.portable_script, "--soak-deploy", "--fights", "1",
            "--seed", str(args.seed), "--pool", args.pool, "--profile", args.profile,
            "--dop", str(args.dop), "--budget-ms", str(args.budget_ms),
            "--out", str(beam135_json),
        ],
        logs_dir / "custom_beam135.log",
    ))
    for f in range(args.fights):
        jobs.append((
            f"f{f:03d}",
            [
                args.portable_script, "--soak-deploy", "--fights", str(args.fights),
                "--seed", str(args.seed), "--pool", args.pool, "--profile", args.profile,
                "--dop", str(args.dop), "--budget-ms", str(args.budget_ms),
                "--only-fight", str(f),
                "--out", str(shards_dir / f"f{f:03d}.json"),
                "--dump-outcomes", str(shards_dir / f"f{f:03d}_outcomes.json"),
            ],
            logs_dir / f"f{f:03d}.log",
        ))

    t_start = time.monotonic()
    results: list[dict[str, Any]] = []
    done = 0
    with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as ex:
        futs = [ex.submit(run_job, slice_pool, name, cmd, args.dop, lp) for name, cmd, lp in jobs]
        for fut in concurrent.futures.as_completed(futs):
            results.append(fut.result())
            done += 1
            if done % 25 == 0 or done == len(jobs):
                fails = sum(1 for r in results if r["rc"] != 0)
                print(f"[progress] {done}/{len(jobs)} done | proc_fails={fails} | {time.monotonic() - t_start:.1f}s", flush=True)

    wall_s = round(time.monotonic() - t_start, 2)
    wins = defeats = hard_errors = unplanned_replans = planned_boundary_replans = 0
    continuations_reused = total_turns_deployed = total_solves = choice_mismatches = 0
    replan_samples: list[Any] = []
    error_samples: list[Any] = []
    missing_shards: list[int] = []
    hp_losses: list[float] = []
    potions_used: list[float] = []
    econ_vs: list[float] = []
    max_rss_mb = 0.0

    for f in range(args.fights):
        sp = shards_dir / f"f{f:03d}.json"
        if not sp.is_file():
            missing_shards.append(f)
            continue
        d = json.loads(sp.read_text(encoding="utf-8"))
        wins += int(d.get("wins", 0))
        defeats += int(d.get("defeats", 0))
        hard_errors += int(d.get("hard_error_count", 0))
        unplanned_replans += int(d.get("unplanned_replan_count", 0))
        planned_boundary_replans += int(d.get("planned_boundary_replans", 0))
        continuations_reused += int(d.get("continuations_reused", 0))
        total_turns_deployed += int(d.get("total_turns_deployed", 0))
        total_solves += int(d.get("total_solves", 0))
        choice_mismatches += int(d.get("choice_mismatch_count", 0))
        replan_samples.extend(d.get("replan_samples", []))
        error_samples.extend(d.get("error_samples", []))
        max_rss_mb = max(max_rss_mb, float(d.get("peak_rss_mb", 0.0)))
        op = shards_dir / f"f{f:03d}_outcomes.json"
        if op.is_file():
            od = json.loads(op.read_text(encoding="utf-8"))
            for rec in od.get("outcomes", od.get("Outcomes", [])):
                hp = rec.get("hp_lost", rec.get("HpLost"))
                pot = rec.get("potions_used", rec.get("PotionsUsed"))
                ev = rec.get("economic_value_v", rec.get("EconomicValueV"))
                if hp is not None:
                    hp_losses.append(float(hp))
                if pot is not None:
                    potions_used.append(float(pot))
                if ev is not None:
                    econ_vs.append(float(ev))

    custom_beam135_ok = False
    if beam135_json.is_file():
        custom_beam135_ok = bool(json.loads(beam135_json.read_text(encoding="utf-8")).get("custom_beam135_stage2_ok", False))

    proc_failures = [r for r in results if r["rc"] != 0]
    fights_completed = wins + defeats
    ok = (
        len(missing_shards) == 0
        and len(proc_failures) == 0
        and fights_completed == args.fights
        and hard_errors == 0
        and unplanned_replans == 0
        and choice_mismatches == 0
        and custom_beam135_ok
    )
    summary = {
        "fights_requested": args.fights,
        "fights_completed": fights_completed,
        "missing_shards": missing_shards,
        "seed": args.seed,
        "pool": args.pool,
        "profile": args.profile,
        "workers": args.workers,
        "dop": args.dop,
        "bands": bands,
        "budget_ms": args.budget_ms,
        "wall_clock_seconds": wall_s,
        "wins": wins,
        "defeats": defeats,
        "win_rate": round(wins / args.fights, 4) if args.fights > 0 else 0.0,
        "hard_error_count": hard_errors,
        "choice_mismatch_count": choice_mismatches,
        "unplanned_replan_count": unplanned_replans,
        "planned_boundary_replans": planned_boundary_replans,
        "continuations_reused": continuations_reused,
        "total_turns_deployed": total_turns_deployed,
        "total_solves": total_solves,
        "avg_hp_loss": round(sum(hp_losses) / len(hp_losses), 2) if hp_losses else None,
        "avg_potions_used": round(sum(potions_used) / len(potions_used), 2) if potions_used else None,
        "avg_economic_value_v": round(sum(econ_vs) / len(econ_vs), 2) if econ_vs else None,
        "max_worker_peak_rss_mb": round(max_rss_mb, 2),
        "custom_beam135_stage2_ok": custom_beam135_ok,
        "process_failure_count": len(proc_failures),
        "process_failures": proc_failures[:20],
        "replan_samples": replan_samples[:50],
        "error_samples": error_samples[:25],
        "soak_verdict": "PASS" if ok else "FAIL",
    }
    (out_dir / "soak_summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False) + "\\n", encoding="utf-8")
    print(f"SOAK_VERDICT={'PASS' if ok else 'FAIL'} wins={wins}/{args.fights} hard_err={hard_errors} replans={unplanned_replans} wall={wall_s}s", flush=True)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
'''


REMOTE_FUZZ_RUNNER_PY = '''#!/venv/main/bin/python
"""Band-isolated parallel Vast.ai runner for OfflineSearchHarness --fuzz-combat."""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import band_alloc  # noqa: E402


def run_shard(
    shard_idx: int,
    core_slice: str,
    portable_script: str,
    fights: int,
    seed: int,
    phase: str,
    max_turns: int,
    dop: int,
    shard_dir: Path,
) -> dict[str, Any]:
    shard_dir.mkdir(parents=True, exist_ok=True)
    cmd = [
        "/usr/bin/taskset", "-c", core_slice,
        portable_script, "--fuzz-combat",
        "--fights", str(fights),
        "--seed", str(seed),
        "--phase", phase,
        "--max-turns", str(max_turns),
        "--dump-dir", str(shard_dir),
    ]
    env = os.environ.copy()
    env["DOTNET_gcServer"] = "0"
    env["DOTNET_PROCESSOR_COUNT"] = str(dop)
    t0 = time.monotonic()
    proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, env=env, timeout=600)
    elapsed = round(time.monotonic() - t0, 2)
    (shard_dir / "shard.log").write_text(proc.stdout, encoding="utf-8")
    return {"shard": shard_idx, "seed": seed, "fights": fights, "rc": proc.returncode, "elapsed_s": elapsed, "cores": core_slice}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--portable-script", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--fights", type=int, default=500)
    ap.add_argument("--seed", type=int, default=1337)
    ap.add_argument("--phase", default="high-risk")
    ap.add_argument("--max-turns", type=int, default=18)
    ap.add_argument("--workers", type=int, default=16)
    ap.add_argument("--dop", type=int, default=4)
    args = ap.parse_args()

    bench_root = os.environ.get("CS_BENCH_ROOT", "/workspace/cs-bench")
    slot_name = os.environ.get("CS_SLOT_NAME", "default")
    tag = os.environ.get("CS_SLOT_TAG", "fuzz")
    req_band = os.environ.get("CS_SLOT_CORE_BAND", "auto")
    host_cores = int(os.environ.get("CS_HOST_CORES", "192"))
    numa_nodes = int(os.environ.get("CS_NUMA_NODES", "2"))
    num_bands = int(os.environ.get("CS_NUM_BANDS", "3"))

    eff_workers = min(args.workers, max(1, args.fights))
    bands, ranges = band_alloc.acquire_bands(
        bench_root, slot_name, tag, eff_workers * args.dop, req_band,
        host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    slices = band_alloc.build_worker_core_slices(
        bands, eff_workers, args.dop, host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    print(f"[slot={slot_name}] FUZZ bands={bands} ranges={ranges} workers={eff_workers}x{args.dop}", flush=True)

    out_dir = Path(args.out_dir)
    shards_root = out_dir / "shards"
    repro_dir = out_dir / "repros"
    shards_root.mkdir(parents=True, exist_ok=True)
    repro_dir.mkdir(parents=True, exist_ok=True)

    base_q, rem = divmod(args.fights, eff_workers)
    t_start = time.monotonic()
    shard_runs: list[dict[str, Any]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=eff_workers) as ex:
        futs = []
        for s in range(eff_workers):
            n_fights = base_q + (1 if s < rem else 0)
            shard_seed = args.seed + s * 10007
            futs.append(ex.submit(
                run_shard, s, slices[s], args.portable_script, n_fights,
                shard_seed, args.phase, args.max_turns, args.dop, shards_root / f"s{s:02d}",
            ))
        for fut in concurrent.futures.as_completed(futs):
            r = fut.result()
            shard_runs.append(r)
            print(f"[progress] shard={r['shard']} seed={r['seed']} rc={r['rc']} {r['elapsed_s']}s", flush=True)

    wall_s = round(time.monotonic() - t_start, 2)
    fights_run = pass_fights = total_steps = 0
    buckets_merged: dict[str, dict[str, Any]] = {}
    max_cov: dict[str, int] = {}

    for s in range(eff_workers):
        sp = shards_root / f"s{s:02d}" / "_fuzz-summary.json"
        if not sp.is_file():
            continue
        d = json.loads(sp.read_text(encoding="utf-8"))
        fights_run += int(d.get("fights_run", 0))
        pass_fights += int(d.get("pass_fights", 0))
        total_steps += int(d.get("total_steps", 0))
        for k, v in (d.get("unique_entities_covered") or {}).items():
            max_cov[k] = max(max_cov.get(k, 0), int(v or 0))
        for b in d.get("buckets") or []:
            key = str(b.get("BucketKey") or b.get("bucketKey") or "unknown")
            saved = b.get("SavedPath") or b.get("savedPath")
            repro_name = None
            if saved and Path(saved).is_file():
                repro_name = f"repro_s{s:02d}_{Path(saved).name}"
                shutil.copy2(saved, repro_dir / repro_name)
            if key not in buckets_merged:
                buckets_merged[key] = {
                    "bucket_key": key,
                    "is_crash": bool(b.get("IsCrash", b.get("isCrash", False))),
                    "count": int(b.get("Count", b.get("count", 1))),
                    "first_diff": b.get("FirstDiffLine") or b.get("firstDiffLine"),
                    "repro_file": repro_name,
                }
            else:
                buckets_merged[key]["count"] += int(b.get("Count", b.get("count", 1)))

    diff_buckets = sum(1 for b in buckets_merged.values() if not b["is_crash"])
    crash_buckets = sum(1 for b in buckets_merged.values() if b["is_crash"])
    bad_shards = [r for r in shard_runs if r["rc"] not in (0, 1)]
    ok = (fights_run == args.fights and diff_buckets == 0 and crash_buckets == 0 and len(bad_shards) == 0)

    summary = {
        "fights_requested": args.fights,
        "fights_run": fights_run,
        "pass_fights": pass_fights,
        "total_steps": total_steps,
        "seed": args.seed,
        "phase": args.phase,
        "max_turns": args.max_turns,
        "workers": eff_workers,
        "dop": args.dop,
        "bands": bands,
        "wall_clock_seconds": wall_s,
        "diff_buckets": diff_buckets,
        "crash_buckets": crash_buckets,
        "max_shard_coverage": max_cov,
        "buckets": sorted(buckets_merged.values(), key=lambda x: (-x["count"], x["bucket_key"])),
        "shard_runs": sorted(shard_runs, key=lambda x: x["shard"]),
        "fuzz_verdict": "PASS" if ok else "FAIL",
    }
    (out_dir / "fuzz_summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False) + "\\n", encoding="utf-8")
    print(f"FUZZ_VERDICT={'PASS' if ok else 'FAIL'} fights={pass_fights}/{fights_run} diffs={diff_buckets} crashes={crash_buckets} wall={wall_s}s", flush=True)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
'''


REMOTE_BATCH_BUNDLES_RUNNER_PY = '''#!/venv/main/bin/python
"""Band-isolated parallel Vast.ai runner for OfflineSearchHarness --batch-bundles."""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import band_alloc  # noqa: E402


def run_shard(
    shard_idx: int,
    shard_total: int,
    core_slice: str,
    portable_script: str,
    input_path: str,
    mode: str,
    skip_mod_mismatch: bool,
    profile: str,
    dop: int,
    budget_ms: int,
    out_dir: Path,
) -> dict[str, Any]:
    shards_dir = out_dir / "shards"
    diffs_dir = out_dir / "diffs"
    shards_dir.mkdir(parents=True, exist_ok=True)
    diffs_dir.mkdir(parents=True, exist_ok=True)
    summary_path = shards_dir / f"shard_{shard_idx:02d}_summary.json"
    jsonl_path = shards_dir / f"shard_{shard_idx:02d}.jsonl"
    log_path = shards_dir / f"shard_{shard_idx:02d}.log"

    cmd = [
        "/usr/bin/taskset", "-c", core_slice,
        portable_script, "--batch-bundles", input_path,
        "--shard", f"{shard_idx}/{shard_total}",
        "--profile", profile,
        "--dop", str(dop),
        "--budget-ms", str(budget_ms),
        "--summary-json", str(summary_path),
        "--out-jsonl", str(jsonl_path),
        "--dump-diff-dir", str(diffs_dir),
    ]
    if mode == "lockstep-only":
        cmd.append("--lockstep-only")
    elif mode == "deploy":
        cmd.append("--deploy")
    elif mode == "lockstep-and-deploy":
        cmd.extend(["--lockstep-actions", "--deploy"])
    elif mode == "solve":
        cmd.append("--solve")
    if skip_mod_mismatch:
        cmd.append("--skip-mod-mismatch")

    env = os.environ.copy()
    env["DOTNET_gcServer"] = "0"
    env["DOTNET_PROCESSOR_COUNT"] = str(dop)
    t0 = time.monotonic()
    proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, env=env, timeout=1800)
    elapsed = round(time.monotonic() - t0, 2)
    log_path.write_text(proc.stdout, encoding="utf-8")
    return {
        "shard": shard_idx,
        "rc": proc.returncode,
        "elapsed_s": elapsed,
        "cores": core_slice,
        "summary_path": str(summary_path),
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--portable-script", required=True)
    ap.add_argument("--input-path", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--mode", choices=["lockstep-only", "deploy", "lockstep-and-deploy", "solve"], default="lockstep-only")
    ap.add_argument("--skip-mod-mismatch", action="store_true")
    ap.add_argument("--profile", default="Medium")
    ap.add_argument("--dop", type=int, default=4)
    ap.add_argument("--workers", type=int, default=16)
    ap.add_argument("--budget-ms", type=int, default=15000)
    args = ap.parse_args()

    bench_root = os.environ.get("CS_BENCH_ROOT", "/workspace/cs-bench")
    slot_name = os.environ.get("CS_SLOT_NAME", "default")
    tag = os.environ.get("CS_SLOT_TAG", "batch-bundles")
    req_band = os.environ.get("CS_SLOT_CORE_BAND", "auto")
    host_cores = int(os.environ.get("CS_HOST_CORES", "192"))
    numa_nodes = int(os.environ.get("CS_NUMA_NODES", "2"))
    num_bands = int(os.environ.get("CS_NUM_BANDS", "3"))

    bands, ranges = band_alloc.acquire_bands(
        bench_root, slot_name, tag, args.workers * args.dop, req_band,
        host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    slices = band_alloc.build_worker_core_slices(
        bands, args.workers, args.dop, host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    print(f"[slot={slot_name}] BATCH-BUNDLES bands={bands} ranges={ranges} workers={args.workers}x{args.dop} mode={args.mode}", flush=True)

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    t_start = time.monotonic()
    shard_runs: list[dict[str, Any]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as ex:
        futs = [
            ex.submit(
                run_shard, s, args.workers, slices[s], args.portable_script,
                args.input_path, args.mode, args.skip_mod_mismatch,
                args.profile, args.dop, args.budget_ms, out_dir,
            )
            for s in range(args.workers)
        ]
        for fut in concurrent.futures.as_completed(futs):
            r = fut.result()
            shard_runs.append(r)
            print(f"[progress] shard={r['shard']}/{args.workers} rc={r['rc']} {r['elapsed_s']}s", flush=True)

    wall_s = round(time.monotonic() - t_start, 2)
    all_results: list[dict[str, Any]] = []
    runtime_game_version = ""
    runtime_model_hash = 0
    total_discovered = 0
    failed_shards = [r for r in shard_runs if r["rc"] != 0]

    for s in range(args.workers):
        sp = out_dir / "shards" / f"shard_{s:02d}_summary.json"
        if not sp.is_file():
            continue
        sd = json.loads(sp.read_text(encoding="utf-8"))
        if sd.get("runtime_game_version"):
            runtime_game_version = sd["runtime_game_version"]
        if sd.get("runtime_model_hash"):
            runtime_model_hash = int(sd["runtime_model_hash"])
        total_discovered = max(total_discovered, int(sd.get("total_discovered", 0)))
        all_results.extend(sd.get("results") or [])

    all_results.sort(key=lambda r: (str(r.get("status", "")), str(r.get("bundle_id", ""))))

    skipped = [r for r in all_results if r.get("status") == "skipped_mod_mismatch"]
    hot_diff = [r for r in all_results if int(r.get("hot_diffs") or 0) > 0]
    cp_mm = [r for r in all_results if int(r.get("checkpoint_mismatches") or 0) > 0]
    deploy_rep = [r for r in all_results if int(r.get("deploy_replans") or 0) > 0 or int(r.get("deploy_choice_mismatches") or 0) > 0]
    errors = [r for r in all_results if r.get("status") == "error"]
    clean = [r for r in all_results if r.get("status") == "clean"]

    merged = {
        "schema_version": 1,
        "mode": args.mode,
        "workers": args.workers,
        "dop": args.dop,
        "bands": bands,
        "profile": args.profile,
        "budget_ms": args.budget_ms,
        "runtime_game_version": runtime_game_version,
        "runtime_model_hash": runtime_model_hash,
        "total_discovered": total_discovered,
        "total": len(all_results),
        "lockstep_clean": len(clean) if args.mode == "lockstep-only" else sum(1 for r in all_results if r.get("model_hash_matches") and int(r.get("hot_diffs") or 0) == 0 and int(r.get("checkpoint_mismatches") or 0) == 0 and not r.get("error")),
        "deploy_clean": len(clean) if "deploy" in args.mode else 0,
        "skipped_mod_mismatch": len(skipped),
        "hot_diff_cases": len(hot_diff),
        "checkpoint_mismatch_cases": len(cp_mm),
        "deploy_replan_cases": len(deploy_rep),
        "error_cases": len(errors),
        "total_hot_diffs": sum(int(r.get("hot_diffs") or 0) for r in all_results),
        "total_checkpoint_mismatches": sum(int(r.get("checkpoint_mismatches") or 0) for r in all_results),
        "total_deploy_replans": sum(int(r.get("deploy_replans") or 0) for r in all_results),
        "total_actions_replayed": sum(int(r.get("actions_replayed") or 0) for r in all_results),
        "elapsed_s": wall_s,
        "failed_shards": failed_shards,
        "hot_diff_ids": [r["bundle_id"] for r in hot_diff],
        "deploy_replan_ids": [r["bundle_id"] for r in deploy_rep],
        "error_ids": [r["bundle_id"] for r in errors],
        "results": all_results,
    }
    (out_dir / "batch_summary.json").write_text(json.dumps(merged, indent=2, ensure_ascii=False) + "\\n", encoding="utf-8")

    md_lines = [
        f"# Batch Bundles Report (`{args.mode}`)",
        "",
        f"- **Runtime**: `{runtime_game_version}` (`modelHash={runtime_model_hash}`)",
        f"- **Concurrency**: `{args.workers}w x dop{args.dop}` (bands `{bands}`), **Wall**: `{wall_s:.2f}s`",
        f"- **Totals**: `total={merged['total']}` | `clean={len(clean)}` | `skipped_mod_mismatch={len(skipped)}` | `hot_diff={len(hot_diff)}` | `cp_mismatch={len(cp_mm)}` | `deploy_replan={len(deploy_rep)}` | `error={len(errors)}`",
        "",
        "| Bundle | Status | Character | Encounter | Mode | Actions | HotDiff | Replans | Time(ms) | Detail |",
        "|---|---|---|---|---|---:|---:|---:|---:|---|",
    ]
    for r in all_results:
        bid = str(r.get("bundle_id", ""))[:12]
        detail = r.get("first_hot_diff") or r.get("error") or ("mod_hash=" + str(r.get("bundle_model_hash")) if r.get("status") == "skipped_mod_mismatch" else "")
        detail_esc = str(detail).replace("|", "\\\\|")[:100]
        md_lines.append(
            f"| `{bid}` | `{r.get('status')}` | {r.get('character_id') or '-'} | {r.get('encounter_id') or '-'} | "
            f"{r.get('game_mode') or '-'} | {r.get('actions_replayed', 0)} | {r.get('hot_diffs', 0)} | "
            f"{r.get('deploy_replans', 0)} | {r.get('elapsed_ms', 0)} | {detail_esc} |"
        )
    (out_dir / "batch_report.md").write_text("\\n".join(md_lines) + "\\n", encoding="utf-8")
    print(
        f"BATCH_BUNDLES_DONE total={merged['total']} clean={len(clean)} skipped={len(skipped)} "
        f"hot_diff={len(hot_diff)} deploy_replan={len(deploy_rep)} err={len(errors)} wall={wall_s}s",
        flush=True,
    )
    return 0 if not failed_shards else 1


if __name__ == "__main__":
    raise SystemExit(main())
'''


REMOTE_GATES_RUNNER_PY = '''#!/venv/main/bin/python
"""Band-isolated parallel Vast.ai runner for OfflineSearchHarness verification gates."""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import band_alloc  # noqa: E402


def run_gate(
    name: str,
    harness_args: list[str],
    core_slice: str,
    portable_script: str,
    dop: int,
    out_dir: Path,
) -> dict[str, Any]:
    cmd = ["/usr/bin/taskset", "-c", core_slice, portable_script] + harness_args
    env = os.environ.copy()
    env["DOTNET_gcServer"] = "0"
    env["DOTNET_PROCESSOR_COUNT"] = str(dop)
    t0 = time.monotonic()
    proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, env=env, timeout=900)
    elapsed = round(time.monotonic() - t0, 2)
    log_path = out_dir / f"gate_{name}.log"
    log_path.write_text(proc.stdout, encoding="utf-8")
    tail = [ln.strip() for ln in proc.stdout.splitlines() if ln.strip()][-3:]
    return {
        "gate": name,
        "args": harness_args,
        "rc": proc.returncode,
        "passed": proc.returncode == 0,
        "elapsed_s": elapsed,
        "cores": core_slice,
        "log_file": log_path.name,
        "tail": tail,
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--portable-script", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--dop", type=int, default=8)
    ap.add_argument("--workers", type=int, default=4)
    args = ap.parse_args()

    bench_root = os.environ.get("CS_BENCH_ROOT", "/workspace/cs-bench")
    slot_name = os.environ.get("CS_SLOT_NAME", "default")
    tag = os.environ.get("CS_SLOT_TAG", "gates")
    req_band = os.environ.get("CS_SLOT_CORE_BAND", "auto")
    host_cores = int(os.environ.get("CS_HOST_CORES", "192"))
    numa_nodes = int(os.environ.get("CS_NUMA_NODES", "2"))
    num_bands = int(os.environ.get("CS_NUM_BANDS", "3"))

    gates: list[tuple[str, list[str]]] = [
        ("hot_layout", ["--check-hot-layout"]),
        ("hot_parity", ["--verify-hot-parity", "--dop", str(args.dop)]),
        ("strategy_policies", ["--verify-strategy-policies"]),
        ("hot_import", ["--verify-hot-import"]),
        ("hot_coverage", ["--audit-hot-coverage"]),
    ]
    eff_workers = min(args.workers, len(gates))
    bands, ranges = band_alloc.acquire_bands(
        bench_root, slot_name, tag, eff_workers * args.dop, req_band,
        host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    slices = band_alloc.build_worker_core_slices(
        bands, eff_workers, args.dop, host_cores=host_cores, numa_nodes=numa_nodes, num_bands=num_bands,
    )
    print(f"[slot={slot_name}] GATES bands={bands} ranges={ranges} workers={eff_workers}x{args.dop}", flush=True)

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    t_start = time.monotonic()
    results: list[dict[str, Any]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=eff_workers) as ex:
        futs = [
            ex.submit(run_gate, name, g_args, slices[i % len(slices)], args.portable_script, args.dop, out_dir)
            for i, (name, g_args) in enumerate(gates)
        ]
        for fut in concurrent.futures.as_completed(futs):
            r = fut.result()
            results.append(r)
            print(f"[gate] {r['gate']}: {'PASS' if r['passed'] else 'FAIL'} (rc={r['rc']}, {r['elapsed_s']}s)", flush=True)

    wall_s = round(time.monotonic() - t_start, 2)
    results.sort(key=lambda r: [g[0] for g in gates].index(r["gate"]))
    all_ok = all(r["passed"] for r in results)
    summary = {
        "dop": args.dop,
        "workers": eff_workers,
        "bands": bands,
        "wall_clock_seconds": wall_s,
        "all_passed": all_ok,
        "gates": results,
    }
    (out_dir / "gates_summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False) + "\\n", encoding="utf-8")
    print(f"GATES_VERDICT={'PASS' if all_ok else 'FAIL'} passed={sum(1 for r in results if r['passed'])}/{len(results)} wall={wall_s}s", flush=True)
    return 0 if all_ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
'''


# ---------------------------------------------------------------------------
# Touchstone / Full219 local baseline comparison helpers
# ---------------------------------------------------------------------------

def load_outcomes(path: pathlib.Path) -> dict[str, dict[str, Any]]:
    raw = json.loads(path.read_text(encoding="utf-8"))
    rows = raw if isinstance(raw, list) else raw.get("outcomes", [])
    return {r["fight_id"]: r for r in rows}


def load_scoreboard(path: pathlib.Path) -> dict[str, dict[str, Any]]:
    raw = json.loads(path.read_text(encoding="utf-8"))
    if isinstance(raw, list):
        rows = raw
    elif "cases" in raw and isinstance(raw["cases"], list):
        rows = raw["cases"]
    else:
        rows = next(v for v in raw.values() if isinstance(v, list) and v)
    return {r["case_id"]: r for r in rows}


def short_id(cid: str) -> str:
    parts = cid.split("-")
    return f"{parts[0]}-{parts[1]}" if len(parts) >= 2 else cid


def canonical_player_verdict(row: dict[str, Any]) -> str:
    v = row.get("vs_player_canonical_v")
    if v in ("BeatPlayer", "TiedPlayer", "BehindPlayer", "Error"):
        return str(v)
    if row.get("hard_error"):
        return "Error"
    sw = bool(row.get("solver_won"))
    pw = bool(row.get("player_won", True))
    scv = float(row.get("solver_canonical_v") or 0.0)
    pcv = float(row.get("player_canonical_v") or 0.0)
    if sw and not pw:
        return "BeatPlayer"
    if not sw and pw:
        return "BehindPlayer"
    if not sw and not pw:
        return "TiedPlayer"
    if scv > pcv + 1e-6:
        return "BeatPlayer"
    if abs(scv - pcv) <= 1e-6:
        return "TiedPlayer"
    return "BehindPlayer"


def short_verdict(verdict: str) -> str:
    return {"BeatPlayer": "Beat", "TiedPlayer": "Tied", "BehindPlayer": "Behind", "Error": "Err"}.get(verdict, verdict)


def tally_player_subset(sb_map: dict[str, dict[str, Any]], fids: list[str], ready_only: bool) -> dict[str, int]:
    beat = tied = behind = err = total = 0
    for fid in fids:
        row = sb_map.get(fid)
        if not row:
            continue
        if ready_only and not row.get("ready_stamp_matched"):
            continue
        total += 1
        v = canonical_player_verdict(row)
        if v == "BeatPlayer":
            beat += 1
        elif v == "TiedPlayer":
            tied += 1
        elif v == "BehindPlayer":
            behind += 1
        else:
            err += 1
    return {"total": total, "beat": beat, "tied": tied, "behind": behind, "error": err}


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    s = sorted(values)
    idx = p * (len(s) - 1)
    lo = int(idx)
    hi = min(len(s) - 1, lo + 1)
    return s[lo] + (s[hi] - s[lo]) * (idx - lo)


def find_baseline_file(baseline_dir: pathlib.Path | None, filename: str) -> pathlib.Path | None:
    if baseline_dir is None or not baseline_dir.exists():
        return None
    direct = baseline_dir / filename
    if direct.is_file():
        return direct
    nested = baseline_dir / "vast_results" / filename
    if nested.is_file():
        return nested
    matches = sorted(baseline_dir.rglob(filename))
    return matches[0] if matches else None


def compare_suite(
    name: str,
    base_map: dict[str, dict[str, Any]],
    cand_map: dict[str, dict[str, Any]],
    base_sb: dict[str, dict[str, Any]] | None = None,
    cand_sb: dict[str, dict[str, Any]] | None = None,
    wall_s: float | None = None,
    baseline_label: str = "baseline",
) -> tuple[list[str], dict[str, Any]]:
    lines: list[str] = []
    fids = sorted(cand_map.keys())
    better = equal = worse = w_base = w_cand = matched_count = 0
    v_base_sum = v_cand_sum = 0.0
    changes: list[str] = []
    change_records: list[dict[str, Any]] = []

    for fid in fids:
        c = cand_map[fid]
        b = base_map.get(fid)
        if not b:
            continue
        matched_count += 1
        if b.get("won"):
            w_base += 1
        if c.get("won"):
            w_cand += 1
        bv = float(b.get("economic_value_centi", 0)) / 100.0
        cv = float(c.get("economic_value_centi", 0)) / 100.0
        v_base_sum += bv
        v_cand_sum += cv

        b_key = (1 if b.get("won") else 0, -(b.get("death_save_use_count") or 0), b.get("economic_value_centi", 0))
        c_key = (1 if c.get("won") else 0, -(c.get("death_save_use_count") or 0), c.get("economic_value_centi", 0))
        if c_key > b_key:
            better += 1
            tag = "BETTER"
        elif c_key < b_key:
            worse += 1
            tag = "WORSE"
        else:
            equal += 1
            continue

        extra = ""
        sb_rec: dict[str, Any] = {}
        if cand_sb and fid in cand_sb:
            cr = cand_sb[fid]
            br = base_sb.get(fid) if base_sb else None
            ready_flag = bool(cr.get("ready_stamp_matched"))
            pv = cr.get("player_canonical_v")
            scv = cr.get("solver_canonical_v")
            c_v = short_verdict(canonical_player_verdict(cr))
            if br:
                b_v = short_verdict(canonical_player_verdict(br))
                bcv = br.get("solver_canonical_v")
                extra = f" | ready={'Y' if ready_flag else 'N'} p_cV={pv} cV:{bcv}->{scv} ({b_v}->{c_v})"
                sb_rec = {
                    "ready_stamp_matched": ready_flag,
                    "player_canonical_v": pv,
                    "base_solver_canonical_v": bcv,
                    "cand_solver_canonical_v": scv,
                    "base_vs_player": b_v,
                    "cand_vs_player": c_v,
                }
            else:
                extra = f" | ready={'Y' if ready_flag else 'N'} p_cV={pv} cand_cV={scv} ({c_v})"
                sb_rec = {
                    "ready_stamp_matched": ready_flag,
                    "player_canonical_v": pv,
                    "cand_solver_canonical_v": scv,
                    "cand_vs_player": c_v,
                }

        b_ms = float(b.get("elapsed_ms", 0) or 0)
        c_ms = float(c.get("elapsed_ms", 0) or 0)
        changes.append(
            f"  [{tag:6}] {short_id(fid):<8} "
            f"base=({'W' if b.get('won') else 'L'} {b.get('hp_loss')}h/{b.get('potions_used')}p V={bv:+.2f} {b_ms/1000:.1f}s) "
            f"-> cand=({'W' if c.get('won') else 'L'} {c.get('hp_loss')}h/{c.get('potions_used')}p V={cv:+.2f} {c_ms/1000:.1f}s){extra}"
        )
        change_records.append({
            "case_id": fid, "short_id": short_id(fid), "delta": tag,
            "base": {"won": bool(b.get("won")), "hp_loss": b.get("hp_loss"), "potions_used": b.get("potions_used"), "v": round(bv, 2)},
            "cand": {"won": bool(c.get("won")), "hp_loss": c.get("hp_loss"), "potions_used": c.get("potions_used"), "v": round(cv, 2)},
            **sb_rec,
        })

    hard_errs = sum(1 for c in cand_map.values() if int(c.get("hard_errors") or 0) > 0 or bool(c.get("hard_error")))
    replans = sum(int(c.get("unplanned_replans") or 0) for c in cand_map.values())
    cand_times = [float(c.get("elapsed_ms") or 0.0) for c in cand_map.values()]
    p50_ms = round(percentile(cand_times, 0.50), 1)
    p95_ms = round(percentile(cand_times, 0.95), 1)
    max_ms = round(max(cand_times), 1) if cand_times else 0.0
    avg_v_base = round(v_base_sum / matched_count, 2) if matched_count else 0.0
    avg_v_cand = round(v_cand_sum / matched_count, 2) if matched_count else 0.0
    wall_str = f" | Wall={wall_s:.2f}s" if wall_s is not None else ""

    lines.append(f"\n=== {name} ({len(cand_map)} cases vs {baseline_label}) ===")
    lines.append(
        f"  Wins: {w_base} -> {w_cand} ({w_cand - w_base:+d}) | "
        f"Better/Equal/Worse: {better}/{equal}/{worse} | "
        f"AvgV: {avg_v_base:+.2f} -> {avg_v_cand:+.2f} ({avg_v_cand - avg_v_base:+.2f}) | "
        f"HardErr={hard_errs} Replans={replans}"
    )
    lines.append(f"  Timing: p50={p50_ms}ms p95={p95_ms}ms max={max_ms}ms{wall_str}")

    ready_summary: dict[str, Any] | None = None
    all_vs_player: dict[str, Any] | None = None
    if cand_sb:
        cand_ready = tally_player_subset(cand_sb, fids, ready_only=True)
        cand_all = tally_player_subset(cand_sb, fids, ready_only=False)
        ready_summary = {"cand": cand_ready}
        all_vs_player = {"cand": cand_all}
        if base_sb:
            base_ready = tally_player_subset(base_sb, fids, ready_only=True)
            base_all = tally_player_subset(base_sb, fids, ready_only=False)
            ready_summary["base"] = base_ready
            all_vs_player["base"] = base_all
            lines.append(
                f"  Ready-matched=True vs Player ({cand_ready['total']}/{len(fids)} same-start, canonical_v): "
                f"base beat={base_ready['beat']} tied={base_ready['tied']} behind={base_ready['behind']} -> "
                f"cand beat={cand_ready['beat']} tied={cand_ready['tied']} behind={cand_ready['behind']} "
                f"(delta: beat={cand_ready['beat'] - base_ready['beat']:+d}, behind={cand_ready['behind'] - base_ready['behind']:+d})"
            )
        else:
            lines.append(
                f"  Ready-matched=True vs Player ({cand_ready['total']}/{len(fids)} same-start, canonical_v): "
                f"beat={cand_ready['beat']} tied={cand_ready['tied']} behind={cand_ready['behind']}"
            )

    lines.extend(changes if changes else [f"  (No per-case changes vs {baseline_label})"])
    metrics = {
        "cases": len(cand_map), "wins_base": w_base, "wins_cand": w_cand, "wins_delta": w_cand - w_base,
        "better": better, "equal": equal, "worse": worse,
        "avg_v_base": avg_v_base, "avg_v_cand": avg_v_cand, "avg_v_delta": round(avg_v_cand - avg_v_base, 2),
        "hard_errors": hard_errs, "unplanned_replans": replans,
        "p50_ms": p50_ms, "p95_ms": p95_ms, "max_ms": max_ms, "wall_seconds": wall_s,
        "ready_matched_vs_player": ready_summary, "all_vs_player": all_vs_player, "changes": change_records,
    }
    return lines, metrics


# ---------------------------------------------------------------------------
# Slot lifecycle: setup, hardlink-safe upload + SHA-256/nlink verify, launch, poll, download
# ---------------------------------------------------------------------------

def slot_paths(cfg: ClusterConfig, slot: str, tag: str) -> dict[str, str]:
    slots_root = validate_remote_path("slots_root", f"{cfg.remote_bench_root}/slots", cfg.remote_bench_root)
    slot_dir = validate_remote_path("slot_dir", f"{slots_root}/{slot}", cfg.remote_bench_root)
    return {
        "slots_root": slots_root,
        "slot_dir": slot_dir,
        "portable": f"{slot_dir}/portable",
        "mirror": f"{slot_dir}/repo_mirror",
        "mirror_bin": f"{slot_dir}/repo_mirror/{REMOTE_MIRROR_BIN_REL}",
        "out": f"{slot_dir}/runs/{tag}",
        "slot_lock": f"{slot_dir}/.slot.lock",
        "tmp_root": f"/dev/shm/cs-bench-slot-{slot}-{tag}",
    }


def setup_slot_and_upload(
    cfg: ClusterConfig,
    sp: dict[str, str],
    slot: str,
    tag: str,
    upload_files: list[pathlib.Path],
    local_hashes: dict[str, str],
    control_scripts: dict[str, str],
    local_scratch_dir: pathlib.Path,
) -> None:
    t0 = time.monotonic()
    q_slot_dir = shlex.quote(sp["slot_dir"])
    q_portable = shlex.quote(sp["portable"])
    q_mirror = shlex.quote(sp["mirror"])
    q_mirror_bin = shlex.quote(sp["mirror_bin"])
    q_out = shlex.quote(sp["out"])
    q_slot_lock = shlex.quote(sp["slot_lock"])

    p_checks = " ".join(
        f"{'if' if i == 0 else 'elif'} [ -d {shlex.quote(p)} ]; then src_p={shlex.quote(p)};"
        for i, p in enumerate(cfg.template_portables)
    )
    m_checks = " ".join(
        f"{'if' if i == 0 else 'elif'} [ -d {shlex.quote(m)} ]; then src_m={shlex.quote(m)};"
        for i, m in enumerate(cfg.template_mirrors)
    )

    # Unlink previous DLL/PDB targets BEFORE uploading so read-only template inodes are NEVER mutated.
    unlink_targets: list[str] = []
    for fname in ("CombatSolver.dll", "CombatSolver.pdb", "OfflineSearchHarness.dll", "OfflineSearchHarness.pdb"):
        unlink_targets.append(shlex.quote(f"{sp['portable']}/harness/{fname}"))
        unlink_targets.append(shlex.quote(f"{sp['mirror_bin']}/{fname}"))

    bench = shlex.quote(cfg.remote_bench_root)
    setup_cmd = (
        f"set -euo pipefail; "
        f"mkdir -p {q_slot_dir} {shlex.quote(sp['slot_dir'] + '/runs')} {shlex.quote(sp['slots_root'] + '/.band_locks')}; "
        f"if ! flock -n {q_slot_lock} true; then "
        f"  echo 'ERROR: slot {slot} is busy with another running job; pick a different --slot.' >&2; exit 2; "
        f"fi; "
        f"if [ ! -f {q_portable}/sts2_data/sts2.dll ]; then "
        f"  {p_checks} else echo 'ERROR: no remote template portable dir found' >&2; exit 3; fi; "
        f"  rm -rf {q_portable} && cp -al \"$src_p\" {q_portable}; echo \"INIT_PORTABLE:$src_p\"; "
        f"else echo 'REUSE_PORTABLE'; fi; "
        f"if [ ! -f {q_mirror_bin}/OfflineSearchHarness.runtimeconfig.json ]; then "
        f"  {m_checks} else echo 'ERROR: no remote template repo_mirror dir found' >&2; exit 4; fi; "
        f"  rm -rf {q_mirror} && cp -al \"$src_m\" {q_mirror}; echo \"INIT_MIRROR:$src_m\"; "
        f"else echo 'REUSE_MIRROR'; fi; "
        f"rm -f {' '.join(unlink_targets)}; "
        f"rm -rf {q_out} && mkdir -p {q_out}; "
        f"if [ -d {bench}/corpora_touchstone/player-beat-solver ] && [ ! -e {bench}/corpora_touchstone/player-beat-solver/bundles ]; then "
        f"  ln -sfn {bench}/corpora/player-beat-solver/bundles {bench}/corpora_touchstone/player-beat-solver/bundles; fi; "
        f"if [ -d {bench}/corpora_touchstone/miaovps-1x ] && [ ! -e {bench}/corpora_touchstone/miaovps-1x/bundles ]; then "
        f"  ln -sfn {bench}/corpora/miaovps-1x/bundles {bench}/corpora_touchstone/miaovps-1x/bundles; fi"
    )
    sres = run_ssh(cfg, setup_cmd)
    notes = [ln.strip() for ln in sres.stdout.splitlines() if ln.strip().startswith(("INIT_", "REUSE_"))]
    if notes:
        print(f"[{tag}] Slot setup: {', '.join(notes)}", flush=True)

    local_scratch_dir.mkdir(parents=True, exist_ok=True)
    artifacts_tgz = local_scratch_dir / f"_{slot}_{tag}_artifacts.tar.gz"
    control_tgz = local_scratch_dir / f"_{slot}_{tag}_control.tar.gz"
    try:
        build_artifacts_tgz(artifacts_tgz, upload_files)
        build_control_tgz(control_tgz, control_scripts)
        run_scp_up(cfg, artifacts_tgz, f"{sp['out']}/artifacts.tar.gz")
        run_scp_up(cfg, control_tgz, f"{sp['out']}/control.tar.gz")
    finally:
        artifacts_tgz.unlink(missing_ok=True)
        control_tgz.unlink(missing_ok=True)

    expected_hashes: dict[str, str] = {}
    copy_cmds: list[str] = []
    sha_targets: list[str] = []
    for fname, fsha in local_hashes.items():
        p_dst = f"{sp['portable']}/harness/{fname}"
        m_dst = f"{sp['mirror_bin']}/{fname}"
        expected_hashes[p_dst] = fsha
        expected_hashes[m_dst] = fsha
        copy_cmds.append(f"cp -f {shlex.quote(p_dst)} {shlex.quote(m_dst)}")
        sha_targets.extend([shlex.quote(p_dst), shlex.quote(m_dst)])

    chmod_targets = " ".join(shlex.quote(f"{sp['out']}/{k}") for k in control_scripts)
    verify_cmd = (
        f"set -euo pipefail; "
        f"tar -xzf {q_out}/artifacts.tar.gz -C {q_portable}/harness/ && rm -f {q_out}/artifacts.tar.gz; "
        f"tar -xzf {q_out}/control.tar.gz -C {q_out}/ && rm -f {q_out}/control.tar.gz; "
        f"chmod +x {chmod_targets}; "
        + "; ".join(copy_cmds)
        + "; echo '===NLINK_BEGIN==='; "
        + f"stat -c '%h %n' {' '.join(sha_targets)}; "
        + "echo '===NLINK_END==='; echo '===SHA256_BEGIN==='; "
        + f"sha256sum {' '.join(sha_targets)}; "
        + "echo '===SHA256_END==='"
    )
    vres = run_ssh(cfg, verify_cmd)

    observed_hashes: dict[str, str] = {}
    observed_nlinks: dict[str, int] = {}
    section = ""
    for line in vres.stdout.splitlines():
        s = line.strip()
        if s == "===NLINK_BEGIN===":
            section = "nlink"
            continue
        if s == "===NLINK_END===":
            section = ""
            continue
        if s == "===SHA256_BEGIN===":
            section = "sha"
            continue
        if s == "===SHA256_END===":
            section = ""
            continue
        if section == "nlink" and s:
            parts = s.split(None, 1)
            if len(parts) == 2:
                observed_nlinks[parts[1].strip()] = int(parts[0].strip())
        elif section == "sha" and s:
            parts = s.split(None, 1)
            if len(parts) == 2:
                observed_hashes[parts[1].strip()] = parts[0].strip()

    for rpath, exp_sha in expected_hashes.items():
        if observed_nlinks.get(rpath) != 1:
            raise SystemExit(
                f"HARDLINK POLLUTION GUARD FAILED for {rpath}: expected nlink=1, observed={observed_nlinks.get(rpath)}"
            )
        if observed_hashes.get(rpath) != exp_sha:
            raise SystemExit(
                f"SHA-256 verification FAILED for {rpath}: expected={exp_sha}, observed={observed_hashes.get(rpath)}"
            )

    print(
        f"[{tag}] Uploaded {len(upload_files)} files ({len(expected_hashes)} remote targets, nlink=1) "
        f"& SHA-256 verified in {time.monotonic() - t0:.1f}s",
        flush=True,
    )


def make_launch_sh(
    cfg: ClusterConfig,
    sp: dict[str, str],
    slot: str,
    tag: str,
    dop: int,
    core_band: str,
    inner_cmd: str,
) -> str:
    return (
        "#!/usr/bin/env bash\n"
        "set -euo pipefail\n"
        f"RUN_OUT={shlex.quote(sp['out'])}\n"
        f"SLOT_LOCK={shlex.quote(sp['slot_lock'])}\n"
        f"export TMPDIR={shlex.quote(sp['tmp_root'])}\n"
        "on_exit() {\n"
        "  local rc=$?\n"
        "  echo \"$rc\" > \"$RUN_OUT/exit_code.txt\"\n"
        "  rm -rf \"$TMPDIR\"\n"
        "}\n"
        "trap on_exit EXIT\n"
        "exec 9>\"$SLOT_LOCK\"\n"
        "if ! flock -n 9; then\n"
        f"  echo \"ERROR: slot {slot} lock busy at launch time\" >&2\n"
        "  exit 2\n"
        "fi\n"
        "mkdir -p \"$TMPDIR\"\n"
        "export DOTNET_gcServer=0\n"
        f"export DOTNET_PROCESSOR_COUNT={dop}\n"
        f"export CS_BENCH_ROOT={shlex.quote(cfg.remote_bench_root)}\n"
        f"export CS_SLOT_NAME={shlex.quote(slot)}\n"
        f"export CS_SLOT_TAG={shlex.quote(tag)}\n"
        f"export CS_SLOT_CORE_BAND={shlex.quote(core_band)}\n"
        f"export CS_HOST_CORES={cfg.host_physical_cores}\n"
        f"export CS_NUMA_NODES={cfg.numa_nodes}\n"
        f"export CS_NUM_BANDS={cfg.num_bands}\n"
        "ulimit -n 65536 || true\n"
        f"{inner_cmd}\n"
    )


def launch_poll_and_download(
    cfg: ClusterConfig,
    sp: dict[str, str],
    tag: str,
    timeout_sec: int,
    local_out_dir: pathlib.Path,
    *,
    allow_nonzero_exit: bool = False,
) -> int:
    q_out = shlex.quote(sp["out"])
    launch_cmd = f"nohup setsid {q_out}/launch.sh </dev/null >{q_out}/nohup.log 2>&1 & echo PID=$!"
    lres = run_ssh(cfg, launch_cmd, retries=1)
    pid_line = next((ln.strip() for ln in reversed(lres.stdout.splitlines()) if ln.strip().startswith("PID=")), "PID=?")
    print(f"[{tag}] Launched remote job: {pid_line}", flush=True)

    t_run = time.monotonic()
    last_status = ""
    remote_rc = 0
    while True:
        time.sleep(8)
        poll_cmd = (
            f"if [ -f {q_out}/exit_code.txt ]; then "
            f"  echo DONE:$(cat {q_out}/exit_code.txt); "
            f"else echo RUNNING; tail -n 3 {q_out}/nohup.log 2>/dev/null || true; fi"
        )
        pres = run_ssh(cfg, poll_cmd)
        out_txt = pres.stdout.strip()
        if "DONE:" in out_txt:
            remote_rc = int(out_txt.split("DONE:", 1)[1].splitlines()[0].strip())
            print(f"[{tag}] Remote finished in {time.monotonic() - t_run:.1f}s (exit={remote_rc})", flush=True)
            break
        tail_lines = [
            ln.strip() for ln in out_txt.splitlines()
            if ln.strip() and not ln.strip().startswith(("Welcome to", "Have fun", "AI agents:", "RUNNING"))
        ]
        status_msg = tail_lines[-1] if tail_lines else "running..."
        if status_msg != last_status:
            print(f"[{tag}] [{time.monotonic() - t_run:5.1f}s] {status_msg}", flush=True)
            last_status = status_msg
        if time.monotonic() - t_run > timeout_sec:
            raise SystemExit(f"Timed out after {timeout_sec}s waiting for remote run {tag}")

    local_out_dir.mkdir(parents=True, exist_ok=True)
    remote_tar = f"{sp['out']}.tar.gz"
    run_ssh(cfg, f"tar -czf {shlex.quote(remote_tar)} -C {q_out} .")
    local_tar = local_out_dir / f"{tag}.tar.gz"
    run_scp_down(cfg, remote_tar, local_tar)
    safe_extract_tgz(local_tar, local_out_dir)

    if remote_rc != 0 and not allow_nonzero_exit:
        nohup = local_out_dir / "nohup.log"
        if nohup.is_file():
            print("\n".join(nohup.read_text(encoding="utf-8", errors="replace").splitlines()[-40:]), file=sys.stderr)
        raise SystemExit(remote_rc)
    return remote_rc


# ---------------------------------------------------------------------------
# Subcommand handlers
# ---------------------------------------------------------------------------

def default_out_dir(repo_root: pathlib.Path, cmd: str, tag: str) -> pathlib.Path:
    return repo_root / ".local" / "tool-tasks" / "vast-runs" / f"{cmd}_{tag}"


def resolve_baseline_dir(repo_root: pathlib.Path, cfg: ClusterConfig, explicit: str | None) -> pathlib.Path | None:
    if explicit:
        return pathlib.Path(explicit).expanduser().resolve()
    candidates = [
        repo_root / cfg.default_baseline_dir,
        repo_root / ".local" / "tool-tasks" / "wave3b-clean-ab",
    ]
    common = find_git_common_root(repo_root)
    if common and common != repo_root:
        candidates.extend([
            common / cfg.default_baseline_dir,
            common / ".local" / "tool-tasks" / "wave3b-clean-ab",
        ])
    for cand in candidates:
        if cand.exists():
            return cand.resolve()
    return None


def default_tag(cmd: str, raw_tag: str | None) -> str:
    if raw_tag:
        return validate_token("tag", raw_tag)
    return validate_token("tag", f"{cmd.replace('-', '_')}_{time.strftime('%Y%m%d_%H%M%S')}")


def cmd_suite(args: argparse.Namespace, mode: str) -> int:
    item_count = 39 if mode == "touchstone" else 219
    enforce_anti_1w_gate(mode, args.workers, args.dop, item_count, args.allow_single_worker_debug)
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    enforce_anti_1w_gate(mode, args.workers, args.dop, item_count, args.allow_single_worker_debug, cfg.host_physical_cores)
    tag = default_tag(mode, args.tag)
    slot = validate_token("slot", args.slot)

    upload_files, local_hashes = discover_local_binaries(repo_root)
    sp = slot_paths(cfg, slot, tag)
    corpora_dir = f"{cfg.remote_bench_root}/corpora_touchstone" if mode == "touchstone" else f"{cfg.remote_bench_root}/corpora"
    suites = "pbs0x,m1x" if mode == "touchstone" else "corpora,choices,m1x,pbs0x"
    timeout_sec = args.timeout_sec if args.timeout_sec > 0 else (900 if mode == "touchstone" else 2400)
    local_dir = pathlib.Path(args.out_dir).resolve() if args.out_dir else default_out_dir(repo_root, mode, tag)
    baseline_dir = resolve_baseline_dir(repo_root, cfg, args.baseline)
    git_rev = git_info(repo_root)
    bands_needed = max(1, math.ceil((args.workers * args.dop) / (cfg.host_physical_cores // cfg.num_bands)))

    print(f"[{tag}] cmd={mode} slot={slot} repo={repo_root} ({git_rev}) config={cfg.config_source}")
    print(
        f"[{tag}] host={cfg.ssh_host}:{cfg.ssh_port} suites={suites} workers={args.workers} dop={args.dop} "
        f"({args.workers * args.dop} cores, {bands_needed} band(s), band={args.core_band}) budget={args.budget_ms}ms"
    )
    print(f"[{tag}] Local SHA-256: " + " ".join(f"{k}={v[:12]}" for k, v in local_hashes.items()))
    print(f"[{tag}] Remote slot: {sp['slot_dir']} | out={sp['out']} | local_out={local_dir}")
    print(f"[{tag}] Baseline dir: {baseline_dir or '(none found; raw metrics only)'}")

    if args.dry_run:
        print(f"[{tag}] DRY-RUN OK (no remote SSH/SCP executed)")
        return 0

    inner_cmd = (
        f"{shlex.quote(cfg.remote_python)} \"$RUN_OUT/run_slot_suite.py\" \\\n"
        f"  --tag {shlex.quote(tag)} \\\n"
        f"  --portable-dir {shlex.quote(sp['portable'])} \\\n"
        f"  --repo-mirror {shlex.quote(sp['mirror'])} \\\n"
        f"  --corpora-dir {shlex.quote(corpora_dir)} \\\n"
        f"  --out-dir {shlex.quote(sp['out'])} \\\n"
        f"  --tmp-root \"$TMPDIR\" \\\n"
        f"  --suites {shlex.quote(suites)} \\\n"
        f"  --workers {args.workers} --dop {args.dop} \\\n"
        f"  --profile {shlex.quote(args.profile)} \\\n"
        f"  --budget-ms {args.budget_ms} \\\n"
        f"  --potion-policy {shlex.quote(args.potion_policy)} \\\n"
        f"  --search-mode {shlex.quote(args.search_mode)}"
    )
    launch_sh = make_launch_sh(cfg, sp, slot, tag, args.dop, args.core_band, inner_cmd)
    scripts = {
        "launch.sh": launch_sh,
        "band_alloc.py": REMOTE_BAND_ALLOC_PY,
        "run_slot_suite.py": REMOTE_SUITE_WRAPPER_PY,
    }
    setup_slot_and_upload(cfg, sp, slot, tag, upload_files, local_hashes, scripts, local_dir)
    launch_poll_and_download(cfg, sp, tag, timeout_sec, local_dir)

    # Generate comparison report against baseline if available
    prof_l = args.profile.lower()
    run_summary_p = local_dir / "run_summary.json"
    run_summary = json.loads(run_summary_p.read_text(encoding="utf-8")) if run_summary_p.is_file() else {}
    suite_walls = {
        k: v.get("wall_seconds") for k, v in (run_summary.get("suites") or {}).items() if isinstance(v, dict)
    }
    baseline_label = baseline_dir.name if baseline_dir else "none"
    suite_specs: list[tuple[str, str, str, str, str | None, str | None]] = [
        ("pbs0x", "0.x pbs0x", "pbs0x_all_medium_dop4.outcomes.json", f"pbs0x_all_{prof_l}_dop{args.dop}.outcomes.json",
         "pbs0x_all_medium_dop4.scoreboard.json", f"pbs0x_all_{prof_l}_dop{args.dop}.scoreboard.json"),
        ("m1x", "1.x m1x", "m1x_all_medium_dop4.outcomes.json", f"m1x_all_{prof_l}_dop{args.dop}.outcomes.json",
         "m1x_all_medium_dop4.scoreboard.json", f"m1x_all_{prof_l}_dop{args.dop}.scoreboard.json"),
    ]
    if mode == "full219":
        suite_specs.extend([
            ("corpora", "corpora", "corpora_all_medium_dop4.outcomes.json", f"corpora_all_{prof_l}_dop{args.dop}.outcomes.json", None, None),
            ("choices", "choices", "choices_medium_dop4.outcomes.json", f"choices_{prof_l}_dop{args.dop}.outcomes.json", None, None),
        ])

    report_lines = [
        "=" * 60,
        f"Vast Runner Report: {tag} ({mode})",
        f"  slot={slot} | repo={repo_root} ({git_rev}) | workers={args.workers}x{args.dop} | budget={args.budget_ms}ms",
        f"  local_sha256: " + " ".join(f"{k}={v[:12]}" for k, v in local_hashes.items()),
        "=" * 60,
    ]
    suite_metrics: dict[str, Any] = {}
    tot_cases = tot_w_base = tot_w_cand = tot_better = tot_equal = tot_worse = tot_errs = tot_replans = 0
    for skey, title, base_oc, cand_oc, base_sb, cand_sb in suite_specs:
        cand_oc_p = local_dir / cand_oc
        base_oc_p = find_baseline_file(baseline_dir, base_oc)
        if not cand_oc_p.is_file() or not base_oc_p:
            continue
        base_sb_map = load_scoreboard(p) if (base_sb and (p := find_baseline_file(baseline_dir, base_sb))) else None
        cand_sb_map = load_scoreboard(local_dir / cand_sb) if (cand_sb and (local_dir / cand_sb).is_file()) else None
        lines, metrics = compare_suite(
            title, load_outcomes(base_oc_p), load_outcomes(cand_oc_p),
            base_sb=base_sb_map, cand_sb=cand_sb_map, wall_s=suite_walls.get(skey), baseline_label=baseline_label,
        )
        report_lines.extend(lines)
        suite_metrics[skey] = metrics
        tot_cases += metrics["cases"]
        tot_w_base += metrics["wins_base"]
        tot_w_cand += metrics["wins_cand"]
        tot_better += metrics["better"]
        tot_equal += metrics["equal"]
        tot_worse += metrics["worse"]
        tot_errs += metrics["hard_errors"]
        tot_replans += metrics["unplanned_replans"]

    total_wall_s = run_summary.get("total_wall_seconds")
    report_lines.append("")
    report_lines.append(
        f"=== TOTAL ({tot_cases} cases vs {baseline_label}) ===\n"
        f"  Wins: {tot_w_base} -> {tot_w_cand} ({tot_w_cand - tot_w_base:+d}) | "
        f"Better/Equal/Worse: {tot_better}/{tot_equal}/{tot_worse} | "
        f"HardErr={tot_errs} Replans={tot_replans} | Wall={total_wall_s}s | Saved={local_dir}"
    )
    report_text = "\n".join(report_lines) + "\n"
    print(report_text)
    (local_dir / "compare_report.txt").write_text(report_text, encoding="utf-8", newline="\n")
    compare_json = {
        "tag": tag, "slot": slot, "mode": mode, "repo_root": str(repo_root), "git_rev": git_rev,
        "workers": args.workers, "dop": args.dop, "budget_ms": args.budget_ms, "profile": args.profile,
        "local_sha256": local_hashes, "remote_wall_seconds": total_wall_s,
        "totals": {
            "cases": tot_cases, "wins_base": tot_w_base, "wins_cand": tot_w_cand,
            "wins_delta": tot_w_cand - tot_w_base, "better": tot_better, "equal": tot_equal,
            "worse": tot_worse, "hard_errors": tot_errs, "unplanned_replans": tot_replans,
        },
        "suites": suite_metrics,
    }
    (local_dir / "compare_summary.json").write_text(
        json.dumps(compare_json, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n"
    )
    return 0


def cmd_soak(args: argparse.Namespace) -> int:
    enforce_anti_1w_gate("soak", args.workers, args.dop, args.fights, args.allow_single_worker_debug)
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    enforce_anti_1w_gate("soak", args.workers, args.dop, args.fights, args.allow_single_worker_debug, cfg.host_physical_cores)
    tag = default_tag("soak", args.tag)
    slot = validate_token("slot", args.slot)

    upload_files, local_hashes = discover_local_binaries(repo_root)
    sp = slot_paths(cfg, slot, tag)
    local_dir = pathlib.Path(args.out_dir).resolve() if args.out_dir else default_out_dir(repo_root, "soak", tag)
    timeout_sec = args.timeout_sec if args.timeout_sec > 0 else 1800

    print(
        f"[{tag}] cmd=soak slot={slot} fights={args.fights} seed={args.seed} pool={args.pool} "
        f"workers={args.workers}x{args.dop} ({args.workers * args.dop} cores) band={args.core_band}"
    )
    print(f"[{tag}] Local SHA-256: " + " ".join(f"{k}={v[:12]}" for k, v in local_hashes.items()))
    print(f"[{tag}] Remote slot: {sp['slot_dir']} | out={sp['out']} | local_out={local_dir}")

    if args.dry_run:
        print(f"[{tag}] DRY-RUN OK (no remote SSH/SCP executed)")
        return 0

    inner_cmd = (
        f"{shlex.quote(cfg.remote_python)} \"$RUN_OUT/run_soak_remote.py\" \\\n"
        f"  --portable-script {shlex.quote(sp['portable'] + '/run_portable.sh')} \\\n"
        f"  --out-dir {shlex.quote(sp['out'])} \\\n"
        f"  --fights {args.fights} --seed {args.seed} \\\n"
        f"  --pool {shlex.quote(args.pool)} --profile {shlex.quote(args.profile)} \\\n"
        f"  --dop {args.dop} --workers {args.workers} --budget-ms {args.budget_ms}"
    )
    scripts = {
        "launch.sh": make_launch_sh(cfg, sp, slot, tag, args.dop, args.core_band, inner_cmd),
        "band_alloc.py": REMOTE_BAND_ALLOC_PY,
        "run_soak_remote.py": REMOTE_SOAK_RUNNER_PY,
    }
    setup_slot_and_upload(cfg, sp, slot, tag, upload_files, local_hashes, scripts, local_dir)
    rc = launch_poll_and_download(cfg, sp, tag, timeout_sec, local_dir, allow_nonzero_exit=True)
    summary_p = local_dir / "soak_summary.json"
    if summary_p.is_file():
        s = json.loads(summary_p.read_text(encoding="utf-8"))
        print(
            f"[{tag}] SOAK_VERDICT={s.get('soak_verdict')} wins={s.get('wins')}/{s.get('fights_requested')} "
            f"hard_err={s.get('hard_error_count')} replans={s.get('unplanned_replan_count')} "
            f"choice_mm={s.get('choice_mismatch_count')} wall={s.get('wall_clock_seconds')}s"
        )
    return rc


def cmd_fuzz(args: argparse.Namespace) -> int:
    enforce_anti_1w_gate("fuzz", args.workers, args.dop, args.fights, args.allow_single_worker_debug)
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    enforce_anti_1w_gate("fuzz", args.workers, args.dop, args.fights, args.allow_single_worker_debug, cfg.host_physical_cores)
    tag = default_tag("fuzz", args.tag)
    slot = validate_token("slot", args.slot)

    upload_files, local_hashes = discover_local_binaries(repo_root)
    sp = slot_paths(cfg, slot, tag)
    local_dir = pathlib.Path(args.out_dir).resolve() if args.out_dir else default_out_dir(repo_root, "fuzz", tag)
    timeout_sec = args.timeout_sec if args.timeout_sec > 0 else 1200

    print(
        f"[{tag}] cmd=fuzz slot={slot} fights={args.fights} seed={args.seed} phase={args.phase} "
        f"max_turns={args.max_turns} workers={args.workers}x{args.dop} band={args.core_band}"
    )
    print(f"[{tag}] Local SHA-256: " + " ".join(f"{k}={v[:12]}" for k, v in local_hashes.items()))
    print(f"[{tag}] Remote slot: {sp['slot_dir']} | out={sp['out']} | local_out={local_dir}")

    if args.dry_run:
        print(f"[{tag}] DRY-RUN OK (no remote SSH/SCP executed)")
        return 0

    inner_cmd = (
        f"{shlex.quote(cfg.remote_python)} \"$RUN_OUT/run_fuzz_remote.py\" \\\n"
        f"  --portable-script {shlex.quote(sp['portable'] + '/run_portable.sh')} \\\n"
        f"  --out-dir {shlex.quote(sp['out'])} \\\n"
        f"  --fights {args.fights} --seed {args.seed} \\\n"
        f"  --phase {shlex.quote(args.phase)} --max-turns {args.max_turns} \\\n"
        f"  --workers {args.workers} --dop {args.dop}"
    )
    scripts = {
        "launch.sh": make_launch_sh(cfg, sp, slot, tag, args.dop, args.core_band, inner_cmd),
        "band_alloc.py": REMOTE_BAND_ALLOC_PY,
        "run_fuzz_remote.py": REMOTE_FUZZ_RUNNER_PY,
    }
    setup_slot_and_upload(cfg, sp, slot, tag, upload_files, local_hashes, scripts, local_dir)
    rc = launch_poll_and_download(cfg, sp, tag, timeout_sec, local_dir, allow_nonzero_exit=True)
    summary_p = local_dir / "fuzz_summary.json"
    if summary_p.is_file():
        s = json.loads(summary_p.read_text(encoding="utf-8"))
        print(
            f"[{tag}] FUZZ_VERDICT={s.get('fuzz_verdict')} pass={s.get('pass_fights')}/{s.get('fights_run')} "
            f"diff_buckets={s.get('diff_buckets')} crash_buckets={s.get('crash_buckets')} wall={s.get('wall_clock_seconds')}s"
        )
    return rc


def discover_local_bundle_items(bundles_path: pathlib.Path) -> list[pathlib.Path]:
    if bundles_path.is_file():
        if bundles_path.suffix.lower() == ".zip":
            return [bundles_path]
        if bundles_path.suffix.lower() == ".json":
            raw = json.loads(bundles_path.read_text(encoding="utf-8-sig"))
            arr = raw if isinstance(raw, list) else next(
                (raw[k] for k in ("bundles", "cases", "items", "reports", "entries", "targets") if isinstance(raw.get(k), list)),
                [],
            )
            items: list[pathlib.Path] = []
            for entry in arr:
                p_str = entry if isinstance(entry, str) else next(
                    (entry.get(k) for k in ("bundle_path", "bundlePath", "zip_path", "zipPath", "extracted_path", "path") if entry.get(k)),
                    None,
                )
                if not p_str:
                    continue
                p = pathlib.Path(p_str)
                if not p.is_absolute():
                    p = (bundles_path.parent / p).resolve()
                if p.exists():
                    items.append(p)
            return items
        raise SystemExit(f"Unsupported --bundles file: {bundles_path}")

    if bundles_path.is_dir():
        zips = sorted(bundles_path.glob("*.zip"))
        dirs = sorted(
            d for d in bundles_path.iterdir()
            if d.is_dir() and ((d / "replay" / "checkpoint.json").is_file() or (d / "report.json").is_file())
        )
        return zips + dirs

    raise SystemExit(f"Bundle input path does not exist: {bundles_path}")


def pack_bundles_tgz(dest: pathlib.Path, items: list[pathlib.Path]) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    with tarfile.open(dest, "w:gz") as tf:
        for item in items:
            tf.add(str(item), arcname=item.name)


def cmd_batch_bundles(args: argparse.Namespace) -> int:
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    if bool(args.bundles) == bool(args.remote_bundles):
        raise SystemExit("Specify exactly one of --bundles <local_dir|manifest.json> or --remote-bundles <remote_dir>")

    local_items: list[pathlib.Path] = []
    if args.bundles:
        local_items = discover_local_bundle_items(pathlib.Path(args.bundles).expanduser().resolve())
        if not local_items:
            raise SystemExit(f"No bundles discovered under: {args.bundles}")
        bundle_count = len(local_items)
    else:
        bundle_count = args.bundle_count if args.bundle_count > 0 else 16

    enforce_anti_1w_gate("batch-bundles", args.workers, args.dop, bundle_count, args.allow_single_worker_debug)
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    if args.remote_bundles:
        validate_remote_path("remote_bundles", args.remote_bundles, cfg.remote_bench_root)
    enforce_anti_1w_gate("batch-bundles", args.workers, args.dop, bundle_count, args.allow_single_worker_debug, cfg.host_physical_cores)
    tag = default_tag("batch-bundles", args.tag)
    slot = validate_token("slot", args.slot)
    eff_workers = min(args.workers, max(1, bundle_count))

    mode = args.mode
    if args.lockstep_only and args.deploy:
        raise SystemExit("--lockstep-only and --deploy cannot both be set; use --mode lockstep-and-deploy")
    if args.deploy:
        mode = "deploy"
    elif args.lockstep_only:
        mode = "lockstep-only"

    upload_files, local_hashes = discover_local_binaries(repo_root)
    sp = slot_paths(cfg, slot, tag)
    local_dir = pathlib.Path(args.out_dir).resolve() if args.out_dir else default_out_dir(repo_root, "batch_bundles", tag)
    remote_input_dir = args.remote_bundles or f"{sp['out']}/input_bundles"
    timeout_sec = args.timeout_sec if args.timeout_sec > 0 else 1800

    print(
        f"[{tag}] cmd=batch-bundles slot={slot} mode={mode} bundles={bundle_count} "
        f"workers={eff_workers}x{args.dop} (requested={args.workers}) band={args.core_band} budget={args.budget_ms}ms"
    )
    print(f"[{tag}] Local SHA-256: " + " ".join(f"{k}={v[:12]}" for k, v in local_hashes.items()))
    print(f"[{tag}] Remote input: {remote_input_dir} | out={sp['out']} | local_out={local_dir}")

    if args.dry_run:
        print(f"[{tag}] DRY-RUN OK (no remote SSH/SCP executed)")
        return 0

    skip_flag = "--skip-mod-mismatch " if args.skip_mod_mismatch else ""
    inner_cmd = (
        f"{shlex.quote(cfg.remote_python)} \"$RUN_OUT/run_batch_bundles_remote.py\" \\\n"
        f"  --portable-script {shlex.quote(sp['portable'] + '/run_portable.sh')} \\\n"
        f"  --input-path {shlex.quote(remote_input_dir)} \\\n"
        f"  --out-dir {shlex.quote(sp['out'])} \\\n"
        f"  --mode {shlex.quote(mode)} {skip_flag}\\\n"
        f"  --profile {shlex.quote(args.profile)} \\\n"
        f"  --dop {args.dop} --workers {eff_workers} --budget-ms {args.budget_ms}"
    )
    scripts = {
        "launch.sh": make_launch_sh(cfg, sp, slot, tag, args.dop, args.core_band, inner_cmd),
        "band_alloc.py": REMOTE_BAND_ALLOC_PY,
        "run_batch_bundles_remote.py": REMOTE_BATCH_BUNDLES_RUNNER_PY,
    }
    setup_slot_and_upload(cfg, sp, slot, tag, upload_files, local_hashes, scripts, local_dir)

    if local_items:
        bundles_tgz = local_dir / f"_{slot}_{tag}_bundles.tar.gz"
        try:
            pack_bundles_tgz(bundles_tgz, local_items)
            run_scp_up(cfg, bundles_tgz, f"{sp['out']}/input_bundles.tar.gz", timeout=300)
        finally:
            bundles_tgz.unlink(missing_ok=True)
        run_ssh(
            cfg,
            f"set -euo pipefail; mkdir -p {shlex.quote(remote_input_dir)}; "
            f"tar -xzf {shlex.quote(sp['out'] + '/input_bundles.tar.gz')} -C {shlex.quote(remote_input_dir)}; "
            f"rm -f {shlex.quote(sp['out'] + '/input_bundles.tar.gz')}",
        )
        print(f"[{tag}] Uploaded & unpacked {len(local_items)} bundles to {remote_input_dir}", flush=True)

    rc = launch_poll_and_download(cfg, sp, tag, timeout_sec, local_dir, allow_nonzero_exit=True)
    summary_p = local_dir / "batch_summary.json"
    if summary_p.is_file():
        s = json.loads(summary_p.read_text(encoding="utf-8"))
        print(
            f"[{tag}] BATCH_BUNDLES total={s.get('total')} clean={s.get('lockstep_clean') if mode == 'lockstep-only' else s.get('deploy_clean')} "
            f"skipped_mod_mismatch={s.get('skipped_mod_mismatch')} hot_diff={s.get('hot_diff_cases')} "
            f"deploy_replan={s.get('deploy_replan_cases')} err={s.get('error_cases')} wall={s.get('elapsed_s')}s"
        )
    return rc


def cmd_gates_dop8(args: argparse.Namespace) -> int:
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    tag = default_tag("gates-dop8", args.tag)
    slot = validate_token("slot", args.slot)
    enforce_anti_1w_gate("gates-dop8", args.workers, args.dop, 5, True, cfg.host_physical_cores)

    upload_files, local_hashes = discover_local_binaries(repo_root)
    sp = slot_paths(cfg, slot, tag)
    local_dir = pathlib.Path(args.out_dir).resolve() if args.out_dir else default_out_dir(repo_root, "gates", tag)
    timeout_sec = args.timeout_sec if args.timeout_sec > 0 else 1200

    print(
        f"[{tag}] cmd=gates-dop8 slot={slot} workers={args.workers}x{args.dop} "
        f"({args.workers * args.dop} cores) band={args.core_band}"
    )
    print(f"[{tag}] Local SHA-256: " + " ".join(f"{k}={v[:12]}" for k, v in local_hashes.items()))
    print(f"[{tag}] Remote slot: {sp['slot_dir']} | out={sp['out']} | local_out={local_dir}")

    if args.dry_run:
        print(f"[{tag}] DRY-RUN OK (no remote SSH/SCP executed)")
        return 0

    inner_cmd = (
        f"{shlex.quote(cfg.remote_python)} \"$RUN_OUT/run_gates_remote.py\" \\\n"
        f"  --portable-script {shlex.quote(sp['portable'] + '/run_portable.sh')} \\\n"
        f"  --out-dir {shlex.quote(sp['out'])} \\\n"
        f"  --dop {args.dop} --workers {args.workers}"
    )
    scripts = {
        "launch.sh": make_launch_sh(cfg, sp, slot, tag, args.dop, args.core_band, inner_cmd),
        "band_alloc.py": REMOTE_BAND_ALLOC_PY,
        "run_gates_remote.py": REMOTE_GATES_RUNNER_PY,
    }
    setup_slot_and_upload(cfg, sp, slot, tag, upload_files, local_hashes, scripts, local_dir)
    rc = launch_poll_and_download(cfg, sp, tag, timeout_sec, local_dir, allow_nonzero_exit=True)
    summary_p = local_dir / "gates_summary.json"
    if summary_p.is_file():
        s = json.loads(summary_p.read_text(encoding="utf-8"))
        print(f"[{tag}] GATES all_passed={s.get('all_passed')} wall={s.get('wall_clock_seconds')}s")
        for g in s.get("gates") or []:
            print(f"  - {g['gate']}: {'PASS' if g['passed'] else 'FAIL'} ({g['elapsed_s']}s)")
    return rc


def cmd_status(args: argparse.Namespace) -> int:
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    slots_root = validate_remote_path("slots_root", f"{cfg.remote_bench_root}/slots", cfg.remote_bench_root)

    print(f"[status] host={cfg.ssh_host}:{cfg.ssh_port} bench_root={cfg.remote_bench_root} config={cfg.config_source}")
    if args.dry_run:
        print("[status] DRY-RUN OK (would inspect .band_locks, slots/*/.slot.lock, /dev/shm/cs-bench-*)")
        return 0

    q_slots = shlex.quote(slots_root)
    cmd = (
        f"set -euo pipefail; "
        f"echo '=== BAND LOCKS ==='; "
        f"for b in 0 1 2; do "
        f"  lf={q_slots}/.band_locks/band_${{b}}.lock; "
        f"  if [ -f \"$lf\" ]; then "
        f"    if flock -n \"$lf\" true 2>/dev/null; then state=FREE; else state=BUSY; fi; "
        f"    echo \"band_$b: $state | $(cat \"$lf\" 2>/dev/null || true)\"; "
        f"  else echo \"band_$b: FREE (no lockfile)\"; fi; "
        f"done; "
        f"echo '=== SLOTS ==='; "
        f"if [ -d {q_slots} ]; then "
        f"  for d in {q_slots}/*/; do "
        f"    [ -d \"$d\" ] || continue; "
        f"    name=$(basename \"$d\"); "
        f"    if [ -f \"$d/.slot.lock\" ]; then "
        f"      if flock -n \"$d/.slot.lock\" true 2>/dev/null; then sstate=IDLE; else sstate=RUNNING; fi; "
        f"    else sstate=IDLE; fi; "
        f"    runs=$(ls -1 \"$d/runs\" 2>/dev/null | wc -l || echo 0); "
        f"    echo \"slot=$name state=$sstate runs=$runs\"; "
        f"  done; "
        f"else echo '(no slots dir)'; fi; "
        f"echo '=== /dev/shm/cs-bench-* ==='; "
        f"ls -ld /dev/shm/cs-bench-* 2>/dev/null || echo '(none)'"
    )
    res = run_ssh(cfg, cmd, timeout=30)
    print(res.stdout.rstrip())
    return 0


def cmd_clean(args: argparse.Namespace) -> int:
    repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
    cfg = load_cluster_config(repo_root, args.config, args.dry_run)
    slots_root = validate_remote_path("slots_root", f"{cfg.remote_bench_root}/slots", cfg.remote_bench_root)

    if not args.slot and not args.older_than_hours and not args.shm_only:
        raise SystemExit("Specify --slot <name>, --older-than-hours <H>, or --shm-only")

    actions: list[str] = []
    cmds: list[str] = ["set -euo pipefail"]

    if args.slot:
        slot = validate_token("slot", args.slot)
        slot_dir = validate_remote_path("slot_dir", f"{slots_root}/{slot}", cfg.remote_bench_root)
        q_sd = shlex.quote(slot_dir)
        actions.append(f"remove slot {slot_dir}")
        if not args.force:
            cmds.append(
                f"if [ -f {q_sd}/.slot.lock ] && ! flock -n {q_sd}/.slot.lock true; then "
                f"echo 'ERROR: slot {slot} is currently busy (pass --force to override)' >&2; exit 2; fi"
            )
        cmds.append(f"rm -rf {q_sd}")

    if args.older_than_hours and args.older_than_hours > 0:
        mins = args.older_than_hours * 60
        q_slots = shlex.quote(slots_root)
        actions.append(f"prune runs under {slots_root}/*/runs older than {args.older_than_hours}h")
        cmds.append(
            f"if [ -d {q_slots} ]; then find {q_slots} -mindepth 3 -maxdepth 3 -path '*/runs/*' -mmin +{mins} -exec rm -rf {{}} +; fi"
        )

    actions.append("clean stale /dev/shm/cs-bench-* dirs")
    cmds.append("find /dev/shm -maxdepth 1 -name 'cs-bench-*' -mmin +60 -exec rm -rf {} + 2>/dev/null || true")

    print(f"[clean] host={cfg.ssh_host}:{cfg.ssh_port} actions: " + "; ".join(actions))
    if args.dry_run:
        print("[clean] DRY-RUN OK (no remote commands executed)")
        return 0

    run_ssh(cfg, "; ".join(cmds), timeout=60)
    print("[clean] DONE")
    return 0


# ---------------------------------------------------------------------------
# CLI Parser
# ---------------------------------------------------------------------------

def add_common_exec_args(
    p: argparse.ArgumentParser,
    *,
    default_workers: int,
    default_dop: int,
    default_budget_ms: int = 15000,
    include_budget: bool = True,
    include_profile: bool = True,
) -> None:
    p.add_argument("tag", nargs="?", default=None, help="Unique run tag (default: <cmd>_<timestamp>)")
    p.add_argument("--slot", default="default", help="Isolated remote slot name under /workspace/cs-bench/slots/<slot>/")
    p.add_argument("--repo-root", default=str(DEFAULT_REPO_ROOT), help="CombatSolver repo or worktree root")
    p.add_argument("--config", default=None, help="Path to cluster config JSON (default: .local/vast-cluster.json)")
    p.add_argument("--workers", type=int, default=default_workers, help=f"Parallel workers (default: {default_workers})")
    p.add_argument("--dop", type=int, default=default_dop, help=f"Search DOP per worker (default: {default_dop})")
    if include_profile:
        p.add_argument("--profile", default="Medium", help="Search profile (default: Medium)")
    if include_budget:
        p.add_argument("--budget-ms", type=int, default=default_budget_ms, help=f"Search budget ms (default: {default_budget_ms})")
    p.add_argument("--core-band", default="auto", help="64-core band: auto | 0 | 1 | 2 | 0,1")
    p.add_argument("--out-dir", default=None, help="Local output directory for downloaded results")
    p.add_argument("--timeout-sec", type=int, default=0, help="Remote wait timeout seconds (0 = command default)")
    p.add_argument(
        "--allow-single-worker-debug", "--allow-serial-debug",
        dest="allow_single_worker_debug",
        action="store_true",
        help="Explicitly override the anti-1w gate for serial debugging only",
    )
    p.add_argument("--dry-run", action="store_true", help="Validate config, gates, and local artifacts without SSH calls")


def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(
        prog="vast_runner.py",
        description="Unified cross-platform Vast.ai 192-core sharded runner for CombatSolver",
    )
    sub = ap.add_subparsers(dest="command", required=True)

    # 1. touchstone
    p_ts = sub.add_parser("touchstone", help="39-case touchstone screen (pbs0x,m1x)")
    add_common_exec_args(p_ts, default_workers=16, default_dop=4)
    p_ts.add_argument("--potion-policy", default="Smart")
    p_ts.add_argument("--search-mode", default="Coordinator")
    p_ts.add_argument("--baseline", default=None, help="Local baseline directory for comparison")

    # 2. full219
    p_f219 = sub.add_parser("full219", help="219-case full golden benchmark (corpora,choices,m1x,pbs0x)")
    add_common_exec_args(p_f219, default_workers=24, default_dop=4)
    p_f219.add_argument("--potion-policy", default="Smart")
    p_f219.add_argument("--search-mode", default="Coordinator")
    p_f219.add_argument("--baseline", default=None, help="Local baseline directory for comparison")

    # 3. soak
    p_soak = sub.add_parser("soak", help="Sharded --soak-deploy (0..N-1 + custom_beam135)")
    add_common_exec_args(p_soak, default_workers=32, default_dop=4)
    p_soak.add_argument("--fights", type=int, default=200)
    p_soak.add_argument("--seed", type=int, default=4026)
    p_soak.add_argument("--pool", default="high-risk")

    # 4. fuzz
    p_fuzz = sub.add_parser("fuzz", help="Sharded --fuzz-combat with deterministic per-shard seeds")
    add_common_exec_args(p_fuzz, default_workers=16, default_dop=4, include_budget=False, include_profile=False)
    p_fuzz.add_argument("--fights", type=int, default=500)
    p_fuzz.add_argument("--seed", type=int, default=1337)
    p_fuzz.add_argument("--phase", default="high-risk")
    p_fuzz.add_argument("--max-turns", type=int, default=18)

    # 5. batch-bundles
    p_bb = sub.add_parser("batch-bundles", help="Sharded --batch-bundles (lockstep-only or deploy)")
    add_common_exec_args(p_bb, default_workers=16, default_dop=4)
    p_bb.add_argument("--bundles", default=None, help="Local directory of bundles or manifest JSON to upload")
    p_bb.add_argument("--remote-bundles", default=None, help="Existing remote bundle dir/manifest under /workspace/cs-bench/")
    p_bb.add_argument("--bundle-count", type=int, default=0, help="Expected bundle count when using --remote-bundles")
    p_bb.add_argument("--mode", choices=["lockstep-only", "deploy", "lockstep-and-deploy", "solve"], default="lockstep-only")
    p_bb.add_argument("--lockstep-only", action="store_true", help="Alias for --mode lockstep-only")
    p_bb.add_argument("--deploy", action="store_true", help="Alias for --mode deploy")
    p_bb.add_argument("--skip-mod-mismatch", action="store_true")

    # 6. gates-dop8
    p_gates = sub.add_parser("gates-dop8", help="Parallel verification gate suite (layout, parity dop8, strategy, import, coverage)")
    add_common_exec_args(p_gates, default_workers=4, default_dop=8, include_budget=False, include_profile=False)

    # 7. status
    p_st = sub.add_parser("status", help="Inspect remote slot locks, 3x64-core bands, and /dev/shm")
    p_st.add_argument("--repo-root", default=str(DEFAULT_REPO_ROOT))
    p_st.add_argument("--config", default=None)
    p_st.add_argument("--dry-run", action="store_true")

    # 8. clean
    p_cl = sub.add_parser("clean", help="Clean a remote slot, expired runs, or stale /dev/shm temp dirs")
    p_cl.add_argument("--repo-root", default=str(DEFAULT_REPO_ROOT))
    p_cl.add_argument("--config", default=None)
    p_cl.add_argument("--slot", default=None, help="Remote slot name to remove")
    p_cl.add_argument("--older-than-hours", type=int, default=0, help="Remove remote runs older than N hours")
    p_cl.add_argument("--shm-only", action="store_true", help="Only prune stale /dev/shm/cs-bench-* dirs")
    p_cl.add_argument("--force", action="store_true", help="Force removal even if slot lock is busy")
    p_cl.add_argument("--dry-run", action="store_true")

    return ap


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.command == "touchstone":
        return cmd_suite(args, "touchstone")
    if args.command == "full219":
        return cmd_suite(args, "full219")
    if args.command == "soak":
        return cmd_soak(args)
    if args.command == "fuzz":
        return cmd_fuzz(args)
    if args.command == "batch-bundles":
        return cmd_batch_bundles(args)
    if args.command == "gates-dop8":
        return cmd_gates_dop8(args)
    if args.command == "status":
        return cmd_status(args)
    if args.command == "clean":
        return cmd_clean(args)
    parser.error(f"Unknown command: {args.command}")
    return 2


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    raise SystemExit(main())
