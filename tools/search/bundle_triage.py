#!/usr/bin/env python3
"""
End-to-end issue bundle triage CLI for CombatSolver (Python 3.10+ stdlib only,
cross-platform Windows / macOS / Linux).

Subcommands:
  fetch        Query /api/agent/v1 with filters and download issue bundle ZIPs (0 SSH)
  inspect      Zero-extract static triage of ZIPs or extracted dirs (triage-summary.json
               first, backward-compatible with 1.0.7 legacy bundles; supports --dedup)
  screen       Run lockstep/deploy screening (<=3 bundles local --dop 2; >3 auto-delegates
               to tools/search/vast_runner.py batch-bundles)
  report       Generate standardized Markdown triage report from inspect + screen outputs
  mark-remote  Safe remote triage status write-back (defaults to --dry-run; requires --apply)
"""
from __future__ import annotations

import argparse
from collections import Counter
import hashlib
import json
import os
import pathlib
import re
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from typing import Any

SCRIPT_PATH = pathlib.Path(__file__).resolve()
REPO_ROOT = SCRIPT_PATH.parents[2]
VAST_RUNNER_PATH = SCRIPT_PATH.with_name("vast_runner.py")

DEFAULT_VANILLA_MODEL_HASH_V01140 = 3397020519
MAX_JSON_BYTES = 16 * 1024 * 1024
MAX_ARCHIVE_BYTES = 128 * 1024 * 1024
MAX_ZIP_ENTRY_BYTES = 4 * 1024 * 1024

SYSTEM_ASSEMBLY_PREFIXES = (
    "System", "Microsoft", "mscorlib", "netstandard", "WindowsBase", "GodotSharp", "sts2", "0Harmony",
    "Mono.", "MonoMod", "Newtonsoft", "Antlr4", "Sentry", "Steamworks", "YamlDotNet",
    "SkiaSharp", "FMOD", "MessagePack", "K4os", "Zstd", "Google.", "Grpc.",
    "ICSharpCode", "Harmony", "CombatSolver", "Krafs", "Anonymously", "\u211b",
    "Utf8Json", "CommunityToolkit", "Serilog", "NLog", "SharpZipLib", "SixLabors",
    "IronPython", "DynamicLanguageRuntime", "MegaCrit", "DMDASM.",
    "SharpGen.Runtime", "SmartFormat", "Vortice.", "JetBrains.Annotations",
    "DynamicProxyGenAssembly",
)

KNOWN_FRAMEWORK_MOD_PREFIXES = (
    "STS2-RitsuLib", "RitsuLib", "BaseLib", "JmcModLib",
)

TRAINER_PATTERNS = ("trdotnetipc", "wemod", "fling", "cheatengine")
MOBILE_PATTERNS = ("sts2mobile",)
TIMELINE_HOOK_MODS = ("holdyourturn", "undoandrestart", "ancientsl")
HARD_FAILURE_ISSUES = {
    "ChoiceExecutionFailure",
    "TurnSetupFailure",
    "DeploymentFailure",
    "FullAutoStoppedAfterWorseRecalculation",
    "FullAutoStoppedAtDeathTurn",
    "SearchFailure",
}

REPORT_ID_RE = re.compile(r"^[0-9a-f]{32}$")
SEMVER_RE = re.compile(r"^\d+\.\d+\.\d+$")


# ---------------------------------------------------------------------------
# Authenticated /api/agent/v1 stdlib HTTP client
# ---------------------------------------------------------------------------

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class AgentApiClient:
    def __init__(self, config_path: str | None) -> None:
        cfg: dict[str, Any] = {}
        resolved_path = (
            pathlib.Path(config_path).expanduser().resolve()
            if config_path
            else pathlib.Path(
                os.environ.get(
                    "COMBATSOLVER_REPORT_AGENT_CONFIG",
                    str(pathlib.Path.home() / ".codex" / "private" / "combatsolver-reports.json"),
                )
            ).expanduser().resolve()
        )
        if resolved_path.is_file():
            cfg = json.loads(resolved_path.read_text(encoding="utf-8-sig"))
        elif config_path:
            raise SystemExit(f"Agent API config not found: {resolved_path}")

        self.config_source = str(resolved_path) if resolved_path.is_file() else "env"
        self.base_url = (os.environ.get("COMBATSOLVER_REPORT_BASE_URL") or str(cfg.get("baseUrl") or "")).rstrip("/")
        self.read_token = os.environ.get("COMBATSOLVER_REPORT_READ_TOKEN") or str(cfg.get("readToken") or "")
        self.write_token = os.environ.get("COMBATSOLVER_REPORT_WRITE_TOKEN") or str(cfg.get("writeToken") or "")
        self.ca_file = os.environ.get("COMBATSOLVER_REPORT_CA_FILE") or cfg.get("caFile")

        if not self.base_url:
            raise SystemExit(
                "Missing bugreport service baseUrl. Configure ~/.codex/private/combatsolver-reports.json "
                "(or pass --config / set COMBATSOLVER_REPORT_BASE_URL)."
            )
        parsed = urllib.parse.urlsplit(self.base_url)
        if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment:
            raise SystemExit(f"baseUrl must be a clean HTTPS service URL, got: {self.base_url}")

        context = ssl.create_default_context(cafile=self.ca_file) if self.ca_file else ssl.create_default_context()
        self.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}),
            urllib.request.HTTPSHandler(context=context),
            NoRedirect(),
        )

    def _open(self, path: str, *, method: str = "GET", payload: Any = None, write: bool = False, accept: str = "application/json", timeout: int = 60):
        token = self.write_token if write else (self.read_token or self.write_token)
        if not token:
            kind = "writeToken" if write else "readToken"
            raise SystemExit(f"Required agent {kind} is not configured in {self.config_source}")
        headers = {"Authorization": f"Bearer {token}", "Accept": accept}
        data = None
        if payload is not None:
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(self.base_url + "/api/agent/v1" + path, data=data, method=method, headers=headers)
        return self.opener.open(req, timeout=timeout)

    def request_json(self, path: str, *, method: str = "GET", payload: Any = None, write: bool = False, timeout: int = 45) -> Any:
        with self._open(path, method=method, payload=payload, write=write, timeout=timeout) as resp:
            ctype = resp.headers.get("Content-Type", "")
            if "application/json" not in ctype:
                raise ValueError(f"Expected JSON response from {path}, got Content-Type={ctype}")
            body = resp.read(MAX_JSON_BYTES + 1)
            if len(body) > MAX_JSON_BYTES:
                raise ValueError(f"JSON response exceeds {MAX_JSON_BYTES} bytes")
            return json.loads(body.decode("utf-8"))

    def download_report_zip(self, report_id: str, dest_dir: pathlib.Path, *, skip_existing: bool = True) -> dict[str, Any]:
        if not REPORT_ID_RE.fullmatch(report_id):
            raise ValueError(f"Invalid report ID: {report_id}")
        dest_dir.mkdir(parents=True, exist_ok=True)
        destination = dest_dir / f"{report_id}.zip"
        if destination.is_file() and skip_existing:
            return {"id": report_id, "path": str(destination), "skipped_existing": True}

        fd, temp_name = tempfile.mkstemp(prefix=report_id + ".", suffix=".part", dir=dest_dir)
        temp = pathlib.Path(temp_name)
        try:
            with os.fdopen(fd, "wb") as out, self._open(f"/reports/{report_id}/archive", accept="application/zip", timeout=120) as resp:
                if resp.headers.get("X-Report-Id") != report_id or resp.headers.get_content_type() != "application/zip":
                    raise ValueError("Archive identity or content type mismatch")
                expected_len = int(resp.headers.get("Content-Length") or "0")
                if expected_len > MAX_ARCHIVE_BYTES:
                    raise ValueError(f"Archive exceeds limit: {expected_len}")
                expected_sha = resp.headers.get("X-Report-Sha256")
                digest = hashlib.sha256()
                size = 0
                while True:
                    chunk = resp.read(1 << 20)
                    if not chunk:
                        break
                    size += len(chunk)
                    if size > MAX_ARCHIVE_BYTES:
                        raise ValueError("Archive stream exceeds limit")
                    digest.update(chunk)
                    out.write(chunk)
            if expected_len > 0 and size != expected_len:
                raise ValueError(f"Archive length mismatch: expected={expected_len} actual={size}")
            if expected_sha and digest.hexdigest() != expected_sha:
                raise ValueError("Archive SHA-256 mismatch")
            if not zipfile.is_zipfile(temp):
                raise ValueError("Downloaded payload is not a valid ZIP")
            temp.replace(destination)
            return {
                "id": report_id,
                "path": str(destination),
                "sizeBytes": size,
                "sha256": digest.hexdigest(),
                "serverHashVerified": bool(expected_sha),
            }
        finally:
            temp.unlink(missing_ok=True)

    def try_batch_download(self, ids: list[str], dest_dir: pathlib.Path) -> list[dict[str, Any]] | None:
        dest_dir.mkdir(parents=True, exist_ok=True)
        fd, temp_name = tempfile.mkstemp(prefix="batch.", suffix=".zip.part", dir=dest_dir)
        temp = pathlib.Path(temp_name)
        try:
            try:
                resp = self._open(
                    "/reports/batch-download",
                    method="POST",
                    payload={"ids": ids, "filters": None, "includeManifest": True, "maxItems": len(ids)},
                    accept="application/zip",
                    timeout=240,
                )
            except urllib.error.HTTPError as err:
                os.close(fd)
                if err.code in (404, 405, 501):
                    return None
                raise
            with os.fdopen(fd, "wb") as out, resp:
                size = 0
                digest = hashlib.sha256()
                while True:
                    chunk = resp.read(1 << 20)
                    if not chunk:
                        break
                    size += len(chunk)
                    if size > MAX_ARCHIVE_BYTES:
                        raise ValueError("Batch archive exceeds 128 MiB limit")
                    digest.update(chunk)
                    out.write(chunk)
                expected_sha = resp.headers.get("X-Batch-Sha256")
                if expected_sha and digest.hexdigest() != expected_sha:
                    raise ValueError("Batch archive SHA-256 mismatch")

            extracted: list[dict[str, Any]] = []
            with zipfile.ZipFile(temp, "r") as zf:
                for info in zf.infolist():
                    if info.is_dir():
                        continue
                    norm = info.filename.replace("\\", "/")
                    if norm.startswith("reports/") and norm.endswith(".zip"):
                        rid = pathlib.PurePosixPath(norm).stem
                        if not REPORT_ID_RE.fullmatch(rid):
                            continue
                        target = dest_dir / f"{rid}.zip"
                        data = zf.read(info)
                        target.write_bytes(data)
                        extracted.append({
                            "id": rid,
                            "path": str(target),
                            "sizeBytes": len(data),
                            "sha256": hashlib.sha256(data).hexdigest(),
                            "viaBatch": True,
                        })
            return extracted
        finally:
            temp.unlink(missing_ok=True)


# ---------------------------------------------------------------------------
# Subcommand 1: fetch
# ---------------------------------------------------------------------------

def build_fetch_params(args: argparse.Namespace) -> dict[str, str]:
    params: dict[str, str] = {}
    if args.version:
        params["version"] = args.version
    if args.version_group:
        params["version_group"] = args.version_group
    if args.since:
        params["since"] = args.since
    if args.until:
        params["until"] = args.until
    if args.vanilla_only:
        params["vanilla_only"] = "true"
    if args.has_solver_deploy:
        params["has_solver_deploy"] = "true"
    if args.triage_status:
        params["triage_status"] = args.triage_status
    if args.status:
        params["status"] = args.status
    if args.issue:
        params["issue"] = args.issue
    if args.issue_group:
        params["issue_group"] = args.issue_group
    if args.exclude_issue:
        params["exclude_issue"] = args.exclude_issue
    if args.character:
        params["character"] = args.character
    if args.game_mode:
        params["game_mode"] = args.game_mode
    if args.dedup:
        params["dedup"] = args.dedup
    if args.compact:
        params["compact"] = "true"
    for expr in args.filter or []:
        k, sep, v = expr.partition("=")
        if not sep or not k:
            raise SystemExit(f"Invalid --filter '{expr}': expected key=value")
        params[k] = v
    return params


def cmd_fetch(args: argparse.Namespace) -> int:
    params = build_fetch_params(args)
    out_dir = pathlib.Path(args.out).expanduser().resolve()
    bundles_dir = out_dir / "bundles"

    if args.dry_run:
        q = urllib.parse.urlencode({**params, "page": 1, "limit": args.limit})
        print(f"[fetch] DRY-RUN query=/api/agent/v1/reports?{q}")
        print(f"[fetch] out_dir={out_dir} bundles_dir={bundles_dir} max_pages={args.max_pages}")
        return 0

    client = AgentApiClient(args.config)
    items: list[dict[str, Any]] = []
    seen_ids: set[str] = set()

    for page in range(1, args.max_pages + 1):
        q = urllib.parse.urlencode({**params, "page": page, "limit": args.limit})
        listing = client.request_json(f"/reports?{q}")
        page_items = listing.get("items") or []
        for it in page_items:
            rid = str(it.get("id") or "")
            if rid and rid not in seen_ids:
                seen_ids.add(rid)
                items.append(it)
        total = int(listing.get("total") or len(items))
        print(f"[fetch] page {page}: got {len(page_items)} items (collected {len(items)}/{total})", flush=True)
        if not page_items or len(items) >= total or len(page_items) < args.limit:
            break

    out_dir.mkdir(parents=True, exist_ok=True)
    downloads: list[dict[str, Any]] = []
    errors: list[dict[str, Any]] = []

    if not args.metadata_only and items:
        download_ids = [
            str(it["id"]) for it in items
            if (it.get("archive") or {}).get("available", True) and not (bundles_dir / f"{it['id']}.zip").is_file()
        ]
        used_batch = False
        if download_ids and not args.no_batch_download and len(download_ids) <= 100:
            batch_res = client.try_batch_download(download_ids, bundles_dir)
            if batch_res is not None:
                downloads.extend(batch_res)
                used_batch = True
                print(f"[fetch] Batch-downloaded {len(batch_res)} archive(s)", flush=True)
        if not used_batch:
            for it in items:
                rid = str(it["id"])
                if not (it.get("archive") or {}).get("available", True):
                    errors.append({"id": rid, "error": "archive_unavailable"})
                    continue
                try:
                    downloads.append(client.download_report_zip(rid, bundles_dir, skip_existing=True))
                except (OSError, ValueError, urllib.error.URLError) as exc:
                    errors.append({"id": rid, "error": str(exc)})

    manifest = {
        "schemaVersion": 1,
        "fetchedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "filters": params,
        "totalFetched": len(items),
        "downloadedCount": len(downloads),
        "errorCount": len(errors),
        "items": items,
        "downloads": downloads,
        "errors": errors,
    }
    manifest_path = out_dir / "fetch_manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"[fetch] DONE: items={len(items)} downloaded={len(downloads)} errors={len(errors)} manifest={manifest_path}")
    return 0 if not errors else 1


# ---------------------------------------------------------------------------
# Subcommand 2: inspect (zero-extract for ZIPs, triage-summary.json + 1.0.7 compat)
# ---------------------------------------------------------------------------

class BundleReader:
    """Unified bounded reader over either a .zip archive (0 disk extraction) or an extracted directory."""

    def __init__(self, path: pathlib.Path) -> None:
        self.path = path
        self.is_zip = path.is_file() and path.suffix.lower() == ".zip"
        self._zf: zipfile.ZipFile | None = None
        self._zip_names: dict[str, str] = {}

    def __enter__(self) -> "BundleReader":
        if self.is_zip:
            self._zf = zipfile.ZipFile(self.path, "r")
            for name in self._zf.namelist():
                norm = name.replace("\\", "/").lstrip("./")
                self._zip_names[norm] = name
                self._zip_names[norm.lower()] = name
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        if self._zf is not None:
            self._zf.close()
            self._zf = None

    def exists(self, rel_path: str) -> bool:
        norm = rel_path.replace("\\", "/").lstrip("./")
        if self.is_zip:
            return norm in self._zip_names or norm.lower() in self._zip_names
        return (self.path / norm).is_file()

    def read_text(self, rel_path: str, max_bytes: int = MAX_ZIP_ENTRY_BYTES) -> str | None:
        norm = rel_path.replace("\\", "/").lstrip("./")
        try:
            if self.is_zip:
                assert self._zf is not None
                actual = self._zip_names.get(norm) or self._zip_names.get(norm.lower())
                if actual is None:
                    return None
                with self._zf.open(actual, "r") as stream:
                    raw = stream.read(max_bytes)
                return raw.decode("utf-8-sig", errors="replace")
            target = self.path / norm
            if not target.is_file():
                return None
            with target.open("rb") as stream:
                raw = stream.read(max_bytes)
            return raw.decode("utf-8-sig", errors="replace")
        except (OSError, KeyError, zipfile.BadZipFile):
            return None

    def read_json(self, rel_path: str, max_bytes: int = MAX_ZIP_ENTRY_BYTES) -> dict[str, Any] | None:
        txt = self.read_text(rel_path, max_bytes=max_bytes)
        if not txt:
            return None
        try:
            obj = json.loads(txt)
            return obj if isinstance(obj, dict) else None
        except json.JSONDecodeError:
            return None

    def list_matching(self, prefix: str, suffix: str) -> list[str]:
        pref = prefix.replace("\\", "/").lstrip("./").rstrip("/") + "/"
        if self.is_zip:
            assert self._zf is not None
            return sorted(
                n.replace("\\", "/").lstrip("./")
                for n in self._zf.namelist()
                if n.replace("\\", "/").lstrip("./").startswith(pref) and n.lower().endswith(suffix.lower())
            )
        base = self.path / pref
        if not base.is_dir():
            return []
        return sorted(str(p.relative_to(self.path)).replace("\\", "/") for p in base.glob(f"*{suffix}") if p.is_file())


def discover_inspect_targets(root: pathlib.Path) -> list[pathlib.Path]:
    if root.is_file() and root.suffix.lower() == ".zip":
        return [root]
    if not root.is_dir():
        raise SystemExit(f"Inspect target does not exist: {root}")

    # Single extracted bundle directory
    if (root / "report.json").is_file() or (root / "triage-summary.json").is_file() or (root / "replay" / "checkpoint.json").is_file():
        return [root]

    # Prefer bundles/*.zip when pointing at a workspace dir containing bundles/ (avoid double-counting extracted/)
    bundles_sub = root / "bundles"
    if bundles_sub.is_dir():
        zips = sorted(bundles_sub.glob("*.zip"))
        if zips:
            return zips

    direct_zips = sorted(root.glob("*.zip"))
    if direct_zips:
        return direct_zips

    extracted_sub = root / "extracted"
    if extracted_sub.is_dir():
        sub_dirs = sorted(
            d for d in extracted_sub.iterdir()
            if d.is_dir() and ((d / "report.json").is_file() or (d / "triage-summary.json").is_file() or (d / "replay" / "checkpoint.json").is_file())
        )
        if sub_dirs:
            return sub_dirs

    direct_dirs = sorted(
        d for d in root.iterdir()
        if d.is_dir() and ((d / "report.json").is_file() or (d / "triage-summary.json").is_file() or (d / "replay" / "checkpoint.json").is_file())
    )
    return direct_dirs


def classify_legacy_assemblies(
    env: dict[str, Any] | None,
    checkpoint: dict[str, Any] | None,
    model_id_hash: int | None,
    expected_model_hash: int,
) -> dict[str, Any]:
    os_desc = str((env or {}).get("os") or "")
    arch = str((env or {}).get("processArchitecture") or "")
    exe = str((env or {}).get("gameExecutable") or "")
    os_low = os_desc.lower()
    if "windows" in os_low:
        platform_os = "Windows"
    elif "darwin" in os_low or "macos" in os_low:
        platform_os = "macOS"
    elif "android" in os_low or exe.lower() == "apk":
        platform_os = "Android"
    elif "unix" in os_low or "linux" in os_low:
        platform_os = "Linux"
    else:
        platform_os = "Unknown"

    # Collect raw assemblies (support env v2 loadedAssemblies + env v3 fields)
    installed_mods_raw: set[str] = set()
    for m in ((checkpoint or {}).get("build") or {}).get("mods") or []:
        name = m.get("name") if isinstance(m, dict) else str(m)
        if name:
            installed_mods_raw.add(str(name))
    for m in (env or {}).get("installedMods") or []:
        name = m.get("name") if isinstance(m, dict) else str(m)
        if name:
            installed_mods_raw.add(str(name))

    filtered_dynamic = int((env or {}).get("filteredDynamicPatchAssemblyCount") or 0)
    filtered_system = int((env or {}).get("filteredSystemAssemblyCount") or 0)
    third_party_asms: list[str] = []
    suspicious_asms: list[str] = list((env or {}).get("suspiciousAssemblies") or [])
    flags: set[str] = set((env or {}).get("suspiciousEnvFlags") or [])

    for a in (env or {}).get("loadedAssemblies") or []:
        name = a.get("name", "") if isinstance(a, dict) else str(a)
        if not name:
            continue
        if name.startswith(("DMDASM.", "Anonymously Hosted DynamicMethods")):
            filtered_dynamic += 1
            continue
        if any(name.startswith(p) for p in SYSTEM_ASSEMBLY_PREFIXES):
            filtered_system += 1
            continue
        third_party_asms.append(name)

    all_non_sys = sorted(set(third_party_asms) | installed_mods_raw | set((env or {}).get("nonSystemThirdPartyAssemblies") or []))
    non_framework_mods = [
        m for m in all_non_sys
        if not any(m.startswith(p) for p in SYSTEM_ASSEMBLY_PREFIXES)
        and not any(m.startswith(p) for p in KNOWN_FRAMEWORK_MOD_PREFIXES)
    ]

    is_mobile = bool((env or {}).get("isMobile")) or exe.lower() == "apk" or "android" in os_low or "ios" in os_low
    for name in all_non_sys:
        low = name.lower()
        if any(p in low for p in TRAINER_PATTERNS):
            flags.add("trainer_ipc")
            if name not in suspicious_asms:
                suspicious_asms.append(name)
        if any(p in low for p in MOBILE_PATTERNS):
            is_mobile = True
            flags.add("mobile_port")
            if name not in suspicious_asms:
                suspicious_asms.append(name)
        if any(p in low for p in TIMELINE_HOOK_MODS):
            flags.add("timeline_or_turn_hook_mod")
            if name not in suspicious_asms:
                suspicious_asms.append(name)

    if is_mobile:
        flags.add("mobile_port")
        if platform_os in ("Linux", "Unknown"):
            platform_os = "Android"

    hash_matches: bool | None = None
    if model_id_hash is not None and expected_model_hash > 0:
        hash_matches = (model_id_hash == expected_model_hash)
        if not hash_matches:
            flags.add("model_hash_mismatch")

    return {
        "platformOs": platform_os,
        "osDescription": os_desc,
        "architecture": arch,
        "isMobile": is_mobile,
        "modelIdHash": model_id_hash,
        "expectedVanillaModelIdHash": expected_model_hash,
        "modelHashMatchesVanilla": hash_matches,
        "thirdPartyMods": sorted(non_framework_mods),
        "nonSystemModCount": len(non_framework_mods),
        "suspiciousAssemblies": sorted(set(suspicious_asms)),
        "suspiciousEnvFlags": sorted(flags),
        "filteredSystemAssemblyCount": filtered_system,
        "filteredDynamicPatchAssemblyCount": filtered_dynamic,
    }


def parse_replan_audit(text: str | None) -> dict[str, Any]:
    out: dict[str, Any] = {
        "searches": 0,
        "reused": 0,
        "restored": 0,
        "state_mismatch": 0,
        "deployment_drift": 0,
        "continuation_missing": 0,
        "plan_exhausted": 0,
        "manual_divergence": 0,
        "deploys": None,
        "solver_actions": None,
        "player_actions": None,
        "system_actions": None,
        "control_mode": None,
        "last_solver_deployed_turn": 0,
        "engine": None,
        "first_state_diff": None,
    }
    if not text:
        return out
    lines = [ln.strip() for ln in text.splitlines() if ln.strip()]
    if not lines:
        return out
    header = lines[0]
    for m in re.finditer(r"([A-Za-z0-9_]+)=([^\s]+)", header):
        k, v = m.group(1), m.group(2)
        if k in ("control_mode", "engine"):
            out[k] = v
        elif k in out:
            try:
                out[k] = int(v)
            except ValueError:
                pass
    for ln in lines[1:]:
        if ln.startswith("last_state_differences="):
            out["first_state_diff"] = ln.split("=", 1)[1].strip()[:180]
            break
        if ln.startswith("field="):
            out["first_state_diff"] = ln[:180]
            break
    return out


def extract_first_combat_log_error(reader: BundleReader) -> tuple[dict[str, Any] | None, str | None]:
    idx_json = reader.read_json("diagnostics/logs/index.json") or {}
    last_error = str((idx_json.get("combat") or {}).get("lastError") or "").strip()
    saw_rust_fallback = False
    saw_rust_succeeded = False
    explicit_backend: str | None = None
    first_err: dict[str, Any] | None = None

    for log_rel in reader.list_matching("diagnostics/logs/combat", ".jsonl")[:3]:
        txt = reader.read_text(log_rel, max_bytes=1024 * 1024)
        if not txt:
            continue
        for line in txt.splitlines():
            if not line.strip():
                continue
            try:
                ev = json.loads(line)
            except json.JSONDecodeError:
                continue
            lvl = str(ev.get("level") or ev.get("Level") or "")
            msg = str(ev.get("message") or ev.get("Message") or "")
            if not saw_rust_fallback:
                if "RUST_KERNEL_INCOMBAT_FALLBACK" in msg:
                    saw_rust_fallback = True
                elif "RUST_KERNEL_INCOMBAT_SUCCEEDED" in msg:
                    saw_rust_succeeded = True
                else:
                    m_b = re.search(r"\b(?:backend|engine)=(csharp|rust_fallback|rust)\b", msg, re.I)
                    if m_b:
                        val = m_b.group(1).lower()
                        if val == "rust_fallback":
                            saw_rust_fallback = True
                        elif val == "rust":
                            saw_rust_succeeded = True
                        elif explicit_backend is None:
                            explicit_backend = val
            if first_err is None and (lvl.lower() in ("error", "fatal") or "Exception" in msg):
                first_err = {
                    "timeUtcMs": ev.get("time") or ev.get("Time"),
                    "level": lvl or "Error",
                    "message": msg[:260],
                }
        if first_err and saw_rust_fallback:
            break

    if first_err is None and last_error:
        first_err = {"timeUtcMs": None, "level": "Error", "message": last_error.splitlines()[0][:260]}
    if saw_rust_fallback:
        engine_backend: str | None = "rust_fallback"
    elif saw_rust_succeeded:
        engine_backend = "rust"
    else:
        engine_backend = explicit_backend
    return first_err, engine_backend


def classify_bucket(rec: dict[str, Any]) -> tuple[str, str]:
    env = rec["environment"]
    exe = rec["execution"]
    sig = rec["signals"]
    flags = set(env.get("suspiciousEnvFlags") or [])
    issues = set(sig.get("issueKinds") or [])
    ur = int(sig.get("unexpectedReplans") or 0)
    replan_counts = sig.get("replanCounts") or {}
    cont_missing = int(replan_counts.get("continuationMissing") or 0)

    if "model_hash_mismatch" in flags or env.get("modelHashMatchesVanilla") is False:
        return "non_vanilla_hash", f"modelHash={env.get('modelIdHash')}!={env.get('expectedVanillaModelIdHash')}"
    if flags & {"trainer_ipc", "mobile_port", "timeline_or_turn_hook_mod"}:
        return "suspicious_env", ",".join(sorted(flags & {"trainer_ipc", "mobile_port", "timeline_or_turn_hook_mod"}))
    if (issues & HARD_FAILURE_ISSUES) or (sig.get("firstError") and sig["firstError"].get("message")):
        reason = ",".join(sorted(issues & HARD_FAILURE_ISSUES)) or str(sig["firstError"]["message"])[:60]
        return "hard_failure", reason
    if "BetterWorldline" in issues or sig.get("worldlineVerdict") == "BetterWorldline":
        delta = sig.get("worldlineDeltaCenti")
        return "better_worldline", f"dV={delta}" if delta is not None else "BetterWorldline"
    if ur > 0 and exe.get("hasSolverDeploy"):
        return "replan_with_deploy", f"ur={ur},deploys={exe.get('solverDeployCount')},lastTurn={exe.get('lastSolverDeployedTurn')}"
    if not exe.get("hasSolverDeploy"):
        return "pure_manual", f"solver_actions={exe.get('eventOriginCounts', {}).get('solver', 0)},lastTurn={exe.get('lastSolverDeployedTurn', 0)}"
    if ur == 0 and not issues and cont_missing > 0:
        return "benign_continuation_missing", f"continuation_missing={cont_missing}"
    return "other_vanilla", f"ur={ur},issues={','.join(sorted(issues)) or 'none'}"


def inspect_single_bundle(path: pathlib.Path, expected_model_hash: int) -> dict[str, Any]:
    t0 = time.monotonic()
    size_bytes = path.stat().st_size if path.is_file() else sum(p.stat().st_size for p in path.rglob("*") if p.is_file())
    default_id = path.stem if path.is_file() else path.name
    # Strip leading "<32hex>-" prefix if downloaded as "<id>-<package_name>.zip"
    m_id = re.match(r"^([0-9a-f]{32})(?:[-_.]|$)", default_id)
    fallback_report_id = m_id.group(1) if m_id else default_id

    with BundleReader(path) as reader:
        triage_summary = reader.read_json("triage-summary.json")
        if triage_summary is not None:
            report_meta = reader.read_json("report.json") or reader.read_json("combat-solver/report.json") or {}
            env = dict(triage_summary.get("environment") or {})
            if "expectedVanillaModelIdHash" not in env:
                env["expectedVanillaModelIdHash"] = expected_model_hash
            if "thirdPartyMods" not in env:
                mods = [
                    (m.get("name") if isinstance(m, dict) else str(m))
                    for m in (env.get("installedMods") or [])
                    if not (isinstance(m, dict) and m.get("isKnownFramework"))
                ]
                raw_third_party = set(mods) | set(env.get("nonSystemThirdPartyAssemblies") or [])
                env["thirdPartyMods"] = sorted(
                    m for m in raw_third_party
                    if m
                    and not any(m.startswith(p) for p in SYSTEM_ASSEMBLY_PREFIXES)
                    and not any(m.startswith(p) for p in KNOWN_FRAMEWORK_MOD_PREFIXES)
                )
            combat_fast = dict(triage_summary.get("combat") or {})
            if not combat_fast.get("gameMode"):
                combat_state_fast = reader.read_json("diagnostics/combat-state.json") or reader.read_json("combat-state.json") or {}
                combat_fast["gameMode"] = (
                    triage_summary.get("gameMode")
                    or (report_meta.get("combat") or {}).get("gameMode")
                    or (combat_state_fast.get("combatRules") or {}).get("gameMode")
                    or "Standard"
                )
            player_note = str(
                triage_summary.get("playerNote")
                or triage_summary.get("playerDescription")
                or report_meta.get("playerDescription")
                or (report_meta.get("description") if "playerDescription" not in report_meta else "")
                or ""
            ).strip()
            signals_fast = dict(triage_summary.get("signals") or {})
            signals_fast["playerHasNote"] = bool(player_note) or bool(signals_fast.get("playerHasNote"))
            rec = {
                "source": "triage-summary.json",
                "bundlePath": str(path),
                "sizeBytes": size_bytes,
                "reportId": triage_summary.get("reportId") or fallback_report_id,
                "createdAt": triage_summary.get("createdAt"),
                "modVersion": triage_summary.get("modVersion"),
                "gameVersion": triage_summary.get("gameVersion"),
                "sessionId": triage_summary.get("sessionId") or combat_fast.get("sessionId"),
                "combat": combat_fast,
                "environment": env,
                "execution": triage_summary.get("execution") or {},
                "signals": signals_fast,
                "playerNote": player_note,
                "submitterName": triage_summary.get("submitterName") or report_meta.get("submitterName"),
                "inspectMs": round((time.monotonic() - t0) * 1000.0, 2),
            }
            bucket, bucket_reason = classify_bucket(rec)
            rec["bucket"] = bucket
            rec["bucketReason"] = bucket_reason
            return rec

        # Legacy 1.0.7 backward-compatible synthesis (zero extraction)
        report = reader.read_json("report.json") or reader.read_json("combat-solver/report.json") or {}
        checkpoint = reader.read_json("replay/checkpoint.json") or reader.read_json("checkpoint.json") or {}
        recording = checkpoint.get("recording") or {}
        origin_rel = str(recording.get("originPath") or "replay/current/recording/origin.json")
        origin = reader.read_json(origin_rel) or {}
        env_raw = reader.read_json("diagnostics/environment.json")
        export_ctx = reader.read_json("diagnostics/export-context.json") or {}
        combat_state = reader.read_json("diagnostics/combat-state.json") or reader.read_json("combat-state.json") or {}
        replan_txt = reader.read_text("diagnostics/replan-audit.txt") or reader.read_text("replay/current/replan-audit.txt")
        replan = parse_replan_audit(replan_txt)
        first_err, log_backend = extract_first_combat_log_error(reader)

        combat_raw = report.get("combat") or {}
        cls_raw = report.get("classification") or {}
        triage_raw = report.get("triage") or {}
        wl_raw = report.get("worldlineComparison") or {}

        model_id_hash = triage_raw.get("modelIdHash")
        if model_id_hash is None and origin.get("modelIdHash") is not None:
            model_id_hash = int(origin["modelIdHash"])

        env_info = classify_legacy_assemblies(env_raw, checkpoint, model_id_hash, expected_model_hash)
        input_origins = recording.get("inputOrigins") or {}
        solver_actions = int(triage_raw.get("solverActionCount") if triage_raw.get("solverActionCount") is not None else (replan["solver_actions"] if replan["solver_actions"] is not None else (input_origins.get("solver") or 0)))
        player_actions = int(triage_raw.get("playerActionCount") if triage_raw.get("playerActionCount") is not None else (replan["player_actions"] if replan["player_actions"] is not None else (input_origins.get("player") or 0)))
        system_actions = int(replan["system_actions"] if replan["system_actions"] is not None else (input_origins.get("system") or 0))
        last_deploy_turn = int(replan["last_solver_deployed_turn"] or 0)
        solver_deploy_count = int(
            triage_raw.get("solverDeployCount")
            if triage_raw.get("solverDeployCount") is not None
            else (replan["deploys"] if replan["deploys"] is not None else (1 if (solver_actions > 0 or last_deploy_turn > 0) else 0))
        )
        has_solver_deploy = (solver_deploy_count > 0) or (solver_actions > 0) or (last_deploy_turn > 0)

        state_mm = int(cls_raw.get("stateMismatchReplans") if cls_raw.get("stateMismatchReplans") is not None else replan["state_mismatch"])
        deploy_drift = int(cls_raw.get("deploymentDriftReplans") if cls_raw.get("deploymentDriftReplans") is not None else replan["deployment_drift"])
        cont_missing = int(cls_raw.get("continuationMissingReplans") if cls_raw.get("continuationMissingReplans") is not None else replan["continuation_missing"])
        plan_exhausted = int(cls_raw.get("planExhaustedReplans") if cls_raw.get("planExhaustedReplans") is not None else replan["plan_exhausted"])
        manual_div = int(cls_raw.get("manualDivergenceReplans") if cls_raw.get("manualDivergenceReplans") is not None else replan["manual_divergence"])
        unexpected_replans = state_mm + deploy_drift

        raw_issues = cls_raw.get("issues") or []
        issue_kinds: list[str] = []
        for iss in raw_issues:
            if isinstance(iss, str):
                issue_kinds.append(iss)
            elif isinstance(iss, dict):
                k = iss.get("kind") or iss.get("id") or iss.get("name")
                if k:
                    issue_kinds.append(str(k))

        player_desc = str(
            report.get("playerDescription")
            or (report.get("description") if "playerDescription" not in report else "")
            or ""
        ).strip()
        session_id = str(combat_raw.get("sessionId") or checkpoint.get("sessionId") or "")
        combat_rules = combat_state.get("combatRules") or {}
        game_mode = combat_raw.get("gameMode") or combat_rules.get("gameMode") or export_ctx.get("gameMode") or "Standard"
        engine_backend = combat_raw.get("engineBackend") or replan.get("engine") or log_backend or "csharp"

        rec = {
            "source": "legacy_synthesized",
            "bundlePath": str(path),
            "sizeBytes": size_bytes,
            "reportId": str(report.get("reportId") or fallback_report_id),
            "createdAt": report.get("createdAt"),
            "modVersion": report.get("modVersion"),
            "gameVersion": report.get("gameVersion") or origin.get("gameVersion"),
            "sessionId": session_id or None,
            "combat": {
                "characterId": combat_raw.get("characterId"),
                "encounterId": combat_raw.get("encounterId"),
                "encounterType": combat_raw.get("encounterType"),
                "gameMode": game_mode,
                "ascension": combat_raw.get("ascension"),
                "act": combat_raw.get("act"),
                "floor": combat_raw.get("floor"),
                "controlMode": combat_raw.get("controlMode") or replan.get("control_mode"),
            },
            "environment": env_info,
            "execution": {
                "engineBackend": engine_backend,
                "searchesStarted": replan["searches"],
                "continuationsReused": replan["reused"],
                "routesRestored": replan["restored"],
                "solverDeployCount": solver_deploy_count,
                "lastSolverDeployedTurn": last_deploy_turn,
                "eventOriginCounts": {"player": player_actions, "solver": solver_actions, "system": system_actions},
                "eventCount": int(recording.get("eventCount") or 0),
                "hasSolverDeploy": has_solver_deploy,
                "isPureManual": not has_solver_deploy,
                "recordingComplete": recording.get("complete"),
                "recordingIncompleteReason": recording.get("incompleteReason"),
                "defaultCheckpointId": checkpoint.get("defaultCheckpointId"),
            },
            "signals": {
                "unexpectedReplans": unexpected_replans,
                "replanCounts": {
                    "stateMismatch": state_mm,
                    "deploymentDrift": deploy_drift,
                    "continuationMissing": cont_missing,
                    "planExhausted": plan_exhausted,
                    "manualDivergence": manual_div,
                },
                "issueKinds": sorted(set(issue_kinds)),
                "worldlineVerdict": wl_raw.get("verdict"),
                "worldlineDeltaCenti": (wl_raw.get("deltas") or {}).get("netEconomicValueCenti"),
                "firstStateDiff": replan.get("first_state_diff"),
                "firstError": first_err,
                "playerHasNote": bool(player_desc),
            },
            "playerNote": player_desc,
            "submitterName": report.get("submitterName"),
            "inspectMs": round((time.monotonic() - t0) * 1000.0, 2),
        }
        bucket, bucket_reason = classify_bucket(rec)
        rec["bucket"] = bucket
        rec["bucketReason"] = bucket_reason
        return rec


def apply_dedup(records: list[dict[str, Any]]) -> dict[str, int]:
    """Deduplicate by (sessionId, bucket, primary_cause) keeping the highest-signal / latest item."""
    groups: dict[tuple[str, str, str], list[dict[str, Any]]] = {}
    for rec in records:
        sid = rec.get("sessionId")
        if not sid:
            rec["isDuplicate"] = False
            rec["duplicateOf"] = None
            rec["sessionDuplicateCount"] = 1
            continue
        sig = rec["signals"]
        cause = ",".join(sig.get("issueKinds") or []) or (sig.get("firstStateDiff") or "")[:40] or rec["bucket"]
        key = (str(sid), rec["bucket"], cause)
        groups.setdefault(key, []).append(rec)

    dup_count = 0
    for _, grp in groups.items():
        # Prefer higher eventCount, higher unexpectedReplans, later createdAt
        grp.sort(
            key=lambda r: (
                int((r.get("execution") or {}).get("eventCount") or 0),
                int((r.get("signals") or {}).get("unexpectedReplans") or 0),
                str(r.get("createdAt") or ""),
                str(r.get("reportId") or ""),
            ),
            reverse=True,
        )
        primary = grp[0]
        primary["isDuplicate"] = False
        primary["duplicateOf"] = None
        primary["sessionDuplicateCount"] = len(grp)
        for dup in grp[1:]:
            dup["isDuplicate"] = True
            dup["duplicateOf"] = primary["reportId"]
            dup["sessionDuplicateCount"] = len(grp)
            dup_count += 1
    return {"unique_count": len(records) - dup_count, "duplicate_count": dup_count}


def cmd_inspect(args: argparse.Namespace) -> int:
    target_dir = pathlib.Path(args.dir).expanduser().resolve()
    targets = discover_inspect_targets(target_dir)
    if not targets:
        raise SystemExit(f"No issue bundles (.zip or extracted dirs) found under: {target_dir}")

    t0 = time.monotonic()
    records = [inspect_single_bundle(p, args.expected_model_hash) for p in targets]
    records.sort(key=lambda r: (r["bucket"], str(r.get("createdAt") or ""), str(r.get("reportId") or "")))

    dedup_stats = apply_dedup(records) if args.dedup else {"unique_count": len(records), "duplicate_count": 0}
    if not args.dedup:
        for r in records:
            r["isDuplicate"] = False
            r["duplicateOf"] = None
            r["sessionDuplicateCount"] = 1

    elapsed_s = round(time.monotonic() - t0, 3)
    bucket_counts = Counter(r["bucket"] for r in records)
    flag_counts = Counter(f for r in records for f in (r["environment"].get("suspiciousEnvFlags") or []))
    vanilla_cnt = sum(1 for r in records if r["environment"].get("modelHashMatchesVanilla") is True)
    mismatch_cnt = sum(1 for r in records if r["environment"].get("modelHashMatchesVanilla") is False)
    deploy_cnt = sum(1 for r in records if r["execution"].get("hasSolverDeploy"))
    manual_cnt = len(records) - deploy_cnt
    unique_sessions = len({r["sessionId"] for r in records if r.get("sessionId")})

    payload = {
        "schemaVersion": 1,
        "inspectedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "inputDir": str(target_dir),
        "expectedVanillaModelIdHash": args.expected_model_hash,
        "dedupApplied": bool(args.dedup),
        "elapsedSeconds": elapsed_s,
        "summary": {
            "total": len(records),
            "uniqueSessions": unique_sessions,
            "uniqueAfterDedup": dedup_stats["unique_count"],
            "duplicatesMarked": dedup_stats["duplicate_count"],
            "vanillaHashMatch": vanilla_cnt,
            "vanillaHashMismatch": mismatch_cnt,
            "hasSolverDeploy": deploy_cnt,
            "pureManual": manual_cnt,
            "byBucket": dict(bucket_counts.most_common()),
            "bySuspiciousFlag": dict(flag_counts.most_common()),
        },
        "bundles": records,
    }

    out_path = pathlib.Path(args.out).expanduser().resolve() if args.out else (target_dir / "triage_inspect.json")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    print(
        f"=== bundle_triage inspect ({len(records)} bundles in {elapsed_s:.2f}s, "
        f"sessions={unique_sessions}, vanilla_hash={vanilla_cnt}/{len(records)}, "
        f"deploy={deploy_cnt}, pure_manual={manual_cnt}, dups={dedup_stats['duplicate_count']}) ==="
    )
    print("Buckets: " + ", ".join(f"{k}={v}" for k, v in bucket_counts.most_common()))
    if flag_counts:
        print("Suspicious flags: " + ", ".join(f"{k}={v}" for k, v in flag_counts.most_common()))
    print(f"Saved: {out_path}")
    return 0


# ---------------------------------------------------------------------------
# Subcommand 3: screen (<=3 local --dop 2; >3 auto-delegates to vast_runner.py)
# ---------------------------------------------------------------------------

def resolve_local_harness_cmd(repo_root: pathlib.Path) -> list[str]:
    bin_dir = repo_root / ".local" / "tool-build" / "OfflineSearchHarness" / "bin" / "Release" / "net9.0"
    exe = bin_dir / ("OfflineSearchHarness.exe" if os.name == "nt" else "OfflineSearchHarness")
    dll = bin_dir / "OfflineSearchHarness.dll"
    if exe.is_file():
        return [str(exe)]
    if dll.is_file():
        return ["dotnet", str(dll)]
    raise SystemExit(
        f"OfflineSearchHarness binary not found under {bin_dir}.\n"
        "Build with: dotnet build tools/search/OfflineSearchHarness/OfflineSearchHarness.csproj -c Release "
        "-p:CopyModOnBuild=false -p:BuildRustCombatKernelOnBuild=false -p:StageRustCombatKernelEnabled=false -m:2"
    )


def cmd_screen(args: argparse.Namespace) -> int:
    work_dir = pathlib.Path(args.dir).expanduser().resolve()
    inspect_path = pathlib.Path(args.inspect_json).expanduser().resolve() if args.inspect_json else (work_dir / "triage_inspect.json")
    if not inspect_path.is_file():
        targets = discover_inspect_targets(work_dir)
        if not targets:
            raise SystemExit(f"No triage_inspect.json or bundles found under: {work_dir}")
        bundles = [inspect_single_bundle(p, args.expected_model_hash) for p in targets]
        for r in bundles:
            r.setdefault("isDuplicate", False)
    else:
        data = json.loads(inspect_path.read_text(encoding="utf-8-sig"))
        bundles = data.get("bundles") or []

    only_buckets = {b.strip() for b in (args.only_bucket or "").split(",") if b.strip()}
    selected: list[dict[str, Any]] = []
    for b in bundles:
        if not args.include_duplicates and b.get("isDuplicate"):
            continue
        if only_buckets:
            if b.get("bucket") not in only_buckets:
                continue
        else:
            if b.get("bucket") == "non_vanilla_hash" and not args.include_non_vanilla:
                continue
        selected.append(b)

    if args.max_bundles and len(selected) > args.max_bundles:
        selected = selected[: args.max_bundles]

    if not selected:
        print("[screen] 0 bundles matched filter criteria; nothing to run.")
        return 0

    screen_dir = pathlib.Path(args.out).expanduser().resolve() if args.out else (work_dir / f"screen_{args.mode.replace('-', '_')}")
    screen_dir.mkdir(parents=True, exist_ok=True)
    manifest_path = screen_dir / "screen_manifest.json"
    manifest_payload = {
        "schema_version": 1,
        "mode": args.mode,
        "count": len(selected),
        "bundles": [
            {"bundle_id": b["reportId"], "bundle_path": b["bundlePath"], "bucket": b.get("bucket")}
            for b in selected
        ],
    }
    manifest_path.write_text(json.dumps(manifest_payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    # Routing rule: <= 3 bundles may run locally with --dop 2; > 3 auto-delegate to Vast.ai
    run_local = (len(selected) <= 3) or args.force_local_lockstep
    if args.force_local_lockstep and args.mode != "lockstep-only":
        raise SystemExit("--force-local-lockstep is only permitted with --mode lockstep-only (never run >3 deploy/search bundles locally!)")

    if run_local:
        repo_root = pathlib.Path(args.repo_root).expanduser().resolve()
        harness_cmd = resolve_local_harness_cmd(repo_root)
        local_dop = min(2, max(1, args.dop))
        summary_out = screen_dir / "batch_summary.json"
        jsonl_out = screen_dir / "batch_items.jsonl"
        diff_dir = screen_dir / "diffs"
        cmd = [
            *harness_cmd,
            "--batch-bundles", str(manifest_path),
            "--dop", str(local_dop),
            "--profile", args.profile,
            "--budget-ms", str(args.budget_ms),
            "--summary-json", str(summary_out),
            "--out-jsonl", str(jsonl_out),
            "--dump-diff-dir", str(diff_dir),
        ]
        if args.mode == "lockstep-only":
            cmd.append("--lockstep-only")
        elif args.mode == "deploy":
            cmd.append("--deploy")
        elif args.mode == "lockstep-and-deploy":
            cmd.extend(["--lockstep-actions", "--deploy"])
        elif args.mode == "solve":
            cmd.append("--solve")
        if args.skip_mod_mismatch:
            cmd.append("--skip-mod-mismatch")

        print(f"[screen] LOCAL execution ({len(selected)} bundle(s), dop={local_dop}): {' '.join(cmd)}")
        if args.dry_run:
            print("[screen] DRY-RUN OK (local command not executed)")
            return 0
        proc = subprocess.run(cmd)
        return proc.returncode

    # > 3 bundles -> auto-delegate to tools/search/vast_runner.py batch-bundles
    tag = args.tag or f"triage_{args.mode.replace('-', '_')}_{time.strftime('%Y%m%d_%H%M%S')}"
    cmd = [
        sys.executable, str(VAST_RUNNER_PATH), "batch-bundles", tag,
        "--slot", args.slot,
        "--repo-root", str(pathlib.Path(args.repo_root).expanduser().resolve()),
        "--bundles", str(manifest_path),
        "--mode", args.mode,
        "--workers", str(args.workers),
        "--dop", str(args.dop),
        "--profile", args.profile,
        "--budget-ms", str(args.budget_ms),
        "--out-dir", str(screen_dir),
    ]
    if args.skip_mod_mismatch:
        cmd.append("--skip-mod-mismatch")
    if args.vast_config:
        cmd.extend(["--config", args.vast_config])
    if args.dry_run:
        cmd.append("--dry-run")

    print(f"[screen] VAST.AI delegation ({len(selected)} bundles > 3): {' '.join(cmd)}")
    proc = subprocess.run(cmd)
    return proc.returncode


# ---------------------------------------------------------------------------
# Subcommand 4: report
# ---------------------------------------------------------------------------

def cmd_report(args: argparse.Namespace) -> int:
    work_dir = pathlib.Path(args.dir).expanduser().resolve()
    inspect_path = pathlib.Path(args.inspect_json).expanduser().resolve() if args.inspect_json else (work_dir / "triage_inspect.json")
    if not inspect_path.is_file():
        raise SystemExit(f"Missing inspect summary: {inspect_path} (run `bundle_triage.py inspect --dir ...` first)")

    inspect_data = json.loads(inspect_path.read_text(encoding="utf-8-sig"))
    bundles: list[dict[str, Any]] = inspect_data.get("bundles") or []
    summary = inspect_data.get("summary") or {}

    # Merge optional screen batch_summary.json results
    screen_by_id: dict[str, dict[str, Any]] = {}
    screen_files: list[pathlib.Path] = []
    if args.screen_summary:
        screen_files.append(pathlib.Path(args.screen_summary).expanduser().resolve())
    else:
        for cand in sorted(work_dir.rglob("batch_summary.json")):
            screen_files.append(cand)

    screen_meta: list[str] = []
    for sf in screen_files:
        if not sf.is_file():
            continue
        sd = json.loads(sf.read_text(encoding="utf-8-sig"))
        tail_choice_cnt = sd.get("tail_choice_truncated")
        tail_choice_part = f", tail_choice={tail_choice_cnt}" if tail_choice_cnt is not None else ""
        screen_meta.append(
            f"`{sf.relative_to(work_dir) if sf.is_relative_to(work_dir) else sf.name}` "
            f"(mode=`{sd.get('mode')}`, total={sd.get('total')}, hot_diff={sd.get('hot_diff_cases')}, "
            f"deploy_replan={sd.get('deploy_replan_cases')}{tail_choice_part}, err={sd.get('error_cases')}, elapsed={sd.get('elapsed_s')}s)"
        )
        for item in sd.get("results") or []:
            bid = str(item.get("bundle_id") or "")
            if bid:
                screen_by_id[bid] = item
                if len(bid) >= 8:
                    screen_by_id[bid[:8]] = item

    def lookup_screen(rec: dict[str, Any]) -> dict[str, Any] | None:
        rid = str(rec.get("reportId") or "")
        return screen_by_id.get(rid) or screen_by_id.get(rid[:8])

    lines: list[str] = [
        "# CombatSolver Issue Bundle Triage Report",
        "",
        f"- **Source Dir**: `{inspect_data.get('inputDir')}`",
        f"- **Generated At**: `{time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())}`",
        f"- **Expected Vanilla ModelHash**: `{inspect_data.get('expectedVanillaModelIdHash')}`",
        f"- **Total Bundles**: `{summary.get('total', len(bundles))}` | **Unique Sessions**: `{summary.get('uniqueSessions')}` | **Dedup Unique**: `{summary.get('uniqueAfterDedup')}`",
        f"- **Vanilla Hash Match / Mismatch**: `{summary.get('vanillaHashMatch')}` / `{summary.get('vanillaHashMismatch')}` | **Solver Deploy / Pure Manual**: `{summary.get('hasSolverDeploy')}` / `{summary.get('pureManual')}`",
    ]
    if screen_meta:
        lines.append("- **Screen Summaries**: " + "; ".join(screen_meta))
    lines.append("")

    # Bucket table
    lines.extend([
        "## Bucket Distribution",
        "",
        "| Bucket | Count |",
        "|---|---:|",
    ])
    for bucket, cnt in (summary.get("byBucket") or {}).items():
        lines.append(f"| `{bucket}` | {cnt} |")
    lines.append("")

    # Actionable Priority Findings
    priority: list[tuple[dict[str, Any], dict[str, Any] | None]] = []
    for rec in bundles:
        sc = lookup_screen(rec)
        is_hot = bool(sc and (int(sc.get("hot_diffs") or 0) > 0 or int(sc.get("deploy_replans") or 0) > 0 or int(sc.get("checkpoint_mismatches") or 0) > 0))
        if is_hot or rec.get("bucket") in ("hard_failure", "better_worldline", "replan_with_deploy"):
            priority.append((rec, sc))

    lines.extend([
        f"## Actionable Priority Findings ({len(priority)})",
        "",
        "| Report | Bucket | Character vs Encounter | Mode | UR / Issues | Screen | Key Signal / Diff |",
        "|---|---|---|---|---|---|---|",
    ])
    for rec, sc in priority:
        rid = str(rec.get("reportId") or "")[:8]
        c = rec.get("combat") or {}
        sig = rec.get("signals") or {}
        issues_s = ",".join(sig.get("issueKinds") or []) or "-"
        sc_str = "-"
        detail = rec.get("bucketReason") or ""
        if sc:
            sc_str = f"`{sc.get('status')}` (hd={sc.get('hot_diffs', 0)}, rep={sc.get('deploy_replans', 0)})"
            if sc.get("first_hot_diff"):
                detail = str(sc["first_hot_diff"])
            elif sc.get("error"):
                detail = str(sc["error"])
            elif sc.get("tail_choice_reason"):
                detail = str(sc["tail_choice_reason"])
        elif sig.get("firstStateDiff"):
            detail = str(sig["firstStateDiff"])
        detail_esc = detail.replace("|", "\\|").replace("\n", " ")[:110]
        lines.append(
            f"| `{rid}` | `{rec.get('bucket')}` | {c.get('characterId') or '?'} vs {c.get('encounterId') or '?'} | "
            f"{c.get('gameMode') or '-'} | ur={sig.get('unexpectedReplans', 0)} / {issues_s} | {sc_str} | {detail_esc} |"
        )
    lines.append("")

    # Player Notes (dedicated section for all reports carrying player-written feedback)
    noted = [rec for rec in bundles if str(rec.get("playerNote") or "").strip()]
    lines.extend([
        f"## Player Notes ({len(noted)})",
        "",
    ])
    if noted:
        lines.extend([
            "| Report | Submitter | Bucket | Character vs Encounter | Mode | Engine | Player Note |",
            "|---|---|---|---|---|---|---|",
        ])
        for rec in noted:
            rid = str(rec.get("reportId") or "")[:8]
            submitter = str(rec.get("submitterName") or "-").replace("|", "\\|").replace("\n", " ")
            c = rec.get("combat") or {}
            exe = rec.get("execution") or {}
            note_esc = str(rec.get("playerNote") or "").strip().replace("|", "\\|").replace("\r\n", " ").replace("\n", " ")
            lines.append(
                f"| `{rid}` | {submitter} | `{rec.get('bucket')}` | "
                f"{c.get('characterId') or '?'} vs {c.get('encounterId') or '?'} | "
                f"{c.get('gameMode') or '-'} | `{exe.get('engineBackend') or '-'}` | {note_esc} |"
            )
    else:
        lines.append("_No player notes in this batch._")
    lines.append("")

    # Full Inventory Table
    lines.extend([
        f"## Full Inventory ({len(bundles)})",
        "",
        "| # | Report | Dup | Bucket | Character | Encounter | Deploy | Hash | Flags / 3P Mods | Screen |",
        "|---:|---|---|---|---|---|---|---|---|---|",
    ])
    for idx, rec in enumerate(bundles, 1):
        rid = str(rec.get("reportId") or "")[:8]
        c = rec.get("combat") or {}
        env = rec.get("environment") or {}
        exe = rec.get("execution") or {}
        sc = lookup_screen(rec)
        dup_s = f"dup:{str(rec.get('duplicateOf'))[:8]}" if rec.get("isDuplicate") else "-"
        hash_s = "OK" if env.get("modelHashMatchesVanilla") is True else ("MISMATCH" if env.get("modelHashMatchesVanilla") is False else "?")
        flags_s = ",".join(env.get("suspiciousEnvFlags") or [])
        mods_s = ",".join((env.get("thirdPartyMods") or [])[:3])
        if len(env.get("thirdPartyMods") or []) > 3:
            mods_s += f"(+{len(env['thirdPartyMods']) - 3})"
        env_col = f"{flags_s} {mods_s}".strip().replace("|", "\\|")[:60] or "-"
        sc_col = f"`{sc.get('status')}`" if sc else "-"
        lines.append(
            f"| {idx} | `{rid}` | {dup_s} | `{rec.get('bucket')}` | {c.get('characterId') or '-'} | "
            f"{c.get('encounterId') or '-'} | {'Y' if exe.get('hasSolverDeploy') else 'N'} | {hash_s} | {env_col} | {sc_col} |"
        )

    out_path = pathlib.Path(args.out).expanduser().resolve() if args.out else (work_dir / "triage_report.md")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    print(f"[report] Generated Markdown triage report ({len(bundles)} bundles, {len(priority)} priority) -> {out_path}")
    return 0


# ---------------------------------------------------------------------------
# Subcommand 5: mark-remote (safe --dry-run by default; requires --apply to write)
# ---------------------------------------------------------------------------

def build_mark_proposals(args: argparse.Namespace, work_dir: pathlib.Path) -> list[dict[str, Any]]:
    if args.plan:
        raw = json.loads(pathlib.Path(args.plan).expanduser().resolve().read_text(encoding="utf-8-sig"))
        return raw if isinstance(raw, list) else (raw.get("items") or [])

    fetch_revs: dict[str, str] = {}
    fetch_p = work_dir / "fetch_manifest.json"
    if fetch_p.is_file():
        fm = json.loads(fetch_p.read_text(encoding="utf-8-sig"))
        for it in fm.get("items") or []:
            if it.get("id") and it.get("revision"):
                fetch_revs[str(it["id"])] = str(it["revision"])

    if args.ids:
        if not args.triage_status:
            raise SystemExit("--triage-status is required when passing --ids")
        if args.fixed_in_version and not SEMVER_RE.fullmatch(args.fixed_in_version):
            raise SystemExit(f"--fixed-in-version must match X.Y.Z, got: {args.fixed_in_version}")
        proposals: list[dict[str, Any]] = []
        for raw_id in args.ids.split(","):
            rid = raw_id.strip()
            if not rid:
                continue
            item: dict[str, Any] = {
                "id": rid,
                "revision": fetch_revs.get(rid),
                "triageStatus": args.triage_status,
            }
            if args.triage_category:
                item["triageCategory"] = args.triage_category
            if args.fixed_in_version:
                item["fixedInVersion"] = args.fixed_in_version
            if args.duplicate_of:
                item["duplicateOf"] = args.duplicate_of
            if args.note:
                item["note"] = args.note
                item["appendNote"] = bool(args.append_note)
            proposals.append(item)
        return proposals

    # Auto-derive conservative noise/duplicate proposals from triage_inspect.json
    inspect_p = work_dir / "triage_inspect.json"
    if not inspect_p.is_file():
        raise SystemExit(f"Provide --plan, --ids, or run inspect first (missing {inspect_p})")
    inspect_data = json.loads(inspect_p.read_text(encoding="utf-8-sig"))
    proposals = []
    for rec in inspect_data.get("bundles") or []:
        rid = str(rec.get("reportId") or "")
        if not REPORT_ID_RE.fullmatch(rid):
            continue
        bucket = rec.get("bucket")
        if rec.get("isDuplicate") and rec.get("duplicateOf") and REPORT_ID_RE.fullmatch(str(rec["duplicateOf"])):
            proposals.append({
                "id": rid,
                "revision": fetch_revs.get(rid),
                "triageStatus": "duplicate",
                "duplicateOf": str(rec["duplicateOf"]),
                "note": f"Auto-triage: duplicate session of {str(rec['duplicateOf'])[:8]} ({bucket})",
            })
        elif bucket in ("non_vanilla_hash", "suspicious_env"):
            proposals.append({
                "id": rid,
                "revision": fetch_revs.get(rid),
                "triageStatus": "third_party_mod",
                "triageCategory": "third_party_mod",
                "note": f"Auto-triage: {bucket} ({rec.get('bucketReason')})",
            })
        elif bucket == "benign_continuation_missing" and args.include_benign:
            proposals.append({
                "id": rid,
                "revision": fetch_revs.get(rid),
                "triageStatus": "not_a_bug",
                "triageCategory": "replan_false_positive",
                "note": f"Auto-triage: normal continuation_missing ({rec.get('bucketReason')})",
            })
    return proposals


def cmd_mark_remote(args: argparse.Namespace) -> int:
    work_dir = pathlib.Path(args.dir).expanduser().resolve()
    proposals = build_mark_proposals(args, work_dir)
    is_dry_run = not args.apply or args.dry_run

    plan_path = work_dir / "mark_remote_plan.json"
    plan_path.parent.mkdir(parents=True, exist_ok=True)
    plan_path.write_text(json.dumps({"dryRun": is_dry_run, "count": len(proposals), "items": proposals}, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    print(f"[mark-remote] mode={'DRY-RUN' if is_dry_run else 'APPLY'} proposals={len(proposals)} plan={plan_path}")
    for item in proposals[:20]:
        print(f"  - {item['id'][:8]} -> status={item.get('triageStatus')} dup={item.get('duplicateOf') or '-'} note={str(item.get('note') or '')[:70]}")
    if len(proposals) > 20:
        print(f"  ... ({len(proposals) - 20} more)")

    if is_dry_run or not proposals:
        if is_dry_run and proposals:
            print("[mark-remote] DRY-RUN ONLY (no remote changes made; pass --apply explicitly to commit).")
        return 0

    client = AgentApiClient(args.config)
    # Hydrate missing revisions via GET /reports/{id} so optimistic locking is always satisfied.
    for item in proposals:
        if not item.get("revision"):
            detail = client.request_json(f"/reports/{urllib.parse.quote(item['id'], safe='')}")
            item["revision"] = detail.get("revision")

    # Prefer POST /reports/batch-triage if available, else per-item PATCH /reports/{id}/triage -> legacy PATCH /reports/{id}
    if len(proposals) <= 100:
        try:
            res = client.request_json("/reports/batch-triage", method="POST", payload={"dryRun": False, "items": proposals}, write=True)
            print(f"[mark-remote] batch-triage OK: {json.dumps(res, ensure_ascii=False)[:400]}")
            return 0
        except urllib.error.HTTPError as err:
            if err.code not in (404, 405, 501):
                detail = err.read(2048).decode("utf-8", errors="replace")
                raise SystemExit(f"batch-triage failed (HTTP {err.code}): {detail}")

    ok_cnt = err_cnt = 0
    for item in proposals:
        rid = item["id"]
        payload = {k: v for k, v in item.items() if k != "id" and v is not None}
        try:
            client.request_json(f"/reports/{urllib.parse.quote(rid, safe='')}/triage", method="PATCH", payload=payload, write=True)
            ok_cnt += 1
        except urllib.error.HTTPError as err:
            if err.code in (404, 405, 501):
                legacy_resolved = item.get("triageStatus") in ("fixed", "third_party_mod", "duplicate", "not_a_bug", "wontfix")
                legacy_payload: dict[str, Any] = {"revision": item["revision"], "resolved": legacy_resolved}
                if item.get("note"):
                    legacy_payload["note"] = item["note"]
                client.request_json(f"/reports/{urllib.parse.quote(rid, safe='')}", method="PATCH", payload=legacy_payload, write=True)
                ok_cnt += 1
            else:
                err_cnt += 1
                detail = err.read(1024).decode("utf-8", errors="replace")
                print(f"[mark-remote] ERROR {rid[:8]} HTTP {err.code}: {detail}", file=sys.stderr)
    print(f"[mark-remote] DONE: updated={ok_cnt} errors={err_cnt}")
    return 0 if err_cnt == 0 else 1


# ---------------------------------------------------------------------------
# CLI Parser
# ---------------------------------------------------------------------------

def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(
        prog="bundle_triage.py",
        description="End-to-end issue bundle triage CLI (fetch / inspect / screen / report / mark-remote)",
    )
    sub = ap.add_subparsers(dest="command", required=True)

    # 1. fetch
    pf = sub.add_parser("fetch", help="Fetch filtered reports from /api/agent/v1")
    pf.add_argument("--config", default=None, help="Path to combatsolver-reports.json")
    pf.add_argument("--version", default=None)
    pf.add_argument("--version-group", default=None)
    pf.add_argument("--since", default=None)
    pf.add_argument("--until", default=None)
    pf.add_argument("--vanilla-only", action="store_true")
    pf.add_argument("--has-solver-deploy", action="store_true")
    pf.add_argument("--triage-status", default=None)
    pf.add_argument("--status", default=None)
    pf.add_argument("--issue", default=None)
    pf.add_argument("--issue-group", default=None)
    pf.add_argument("--exclude-issue", default=None)
    pf.add_argument("--character", default=None)
    pf.add_argument("--game-mode", default=None)
    pf.add_argument("--dedup", choices=["none", "session"], default=None)
    pf.add_argument("--compact", action="store_true")
    pf.add_argument("--filter", action="append", default=[], help="Extra key=value query filter")
    pf.add_argument("--limit", type=int, default=100)
    pf.add_argument("--max-pages", type=int, default=5)
    pf.add_argument("--metadata-only", action="store_true")
    pf.add_argument("--no-batch-download", action="store_true")
    pf.add_argument("--out", required=True, help="Output triage workspace directory")
    pf.add_argument("--dry-run", action="store_true")

    # 2. inspect
    pi = sub.add_parser("inspect", help="Static zero-extract triage & dedup of local bundles")
    pi.add_argument("--dir", required=True, help="Directory of ZIPs, extracted bundles, or triage workspace")
    pi.add_argument("--out", default=None, help="Output JSON path (default: <dir>/triage_inspect.json)")
    pi.add_argument("--dedup", action="store_true", help="Deduplicate repeated session/cause reports")
    pi.add_argument("--expected-model-hash", type=int, default=DEFAULT_VANILLA_MODEL_HASH_V01140)

    # 3. screen
    ps = sub.add_parser("screen", help="Screen bundles locally (<=3, --dop 2) or on Vast.ai (>3)")
    ps.add_argument("--dir", required=True, help="Triage workspace or bundle directory")
    ps.add_argument("--inspect-json", default=None)
    ps.add_argument("--out", default=None, help="Output directory for screen results")
    ps.add_argument("--mode", choices=["lockstep-only", "deploy", "lockstep-and-deploy", "solve"], default="lockstep-only")
    ps.add_argument("--only-bucket", default=None, help="Comma-separated buckets to screen (e.g. better_worldline,replan_with_deploy)")
    ps.add_argument("--include-duplicates", action="store_true")
    ps.add_argument("--include-non-vanilla", action="store_true")
    ps.add_argument("--max-bundles", type=int, default=0)
    ps.add_argument("--skip-mod-mismatch", action="store_true", default=True)
    ps.add_argument("--repo-root", default=str(REPO_ROOT))
    ps.add_argument("--slot", default="triage")
    ps.add_argument("--tag", default=None)
    ps.add_argument("--workers", type=int, default=16)
    ps.add_argument("--dop", type=int, default=4)
    ps.add_argument("--profile", default="Medium")
    ps.add_argument("--budget-ms", type=int, default=15000)
    ps.add_argument("--vast-config", default=None)
    ps.add_argument("--expected-model-hash", type=int, default=DEFAULT_VANILLA_MODEL_HASH_V01140)
    ps.add_argument("--force-local-lockstep", action="store_true", help="Allow >3 bundles locally ONLY for --mode lockstep-only (--dop 2)")
    ps.add_argument("--dry-run", action="store_true")

    # 4. report
    pr = sub.add_parser("report", help="Generate Markdown triage report from inspect + screen results")
    pr.add_argument("--dir", required=True, help="Triage workspace directory")
    pr.add_argument("--inspect-json", default=None)
    pr.add_argument("--screen-summary", default=None)
    pr.add_argument("--out", default=None, help="Output Markdown path (default: <dir>/triage_report.md)")

    # 5. mark-remote
    pm = sub.add_parser("mark-remote", help="Write triage labels back to /api/agent/v1 (safe --dry-run by default)")
    pm.add_argument("--dir", required=True, help="Triage workspace directory")
    pm.add_argument("--config", default=None, help="Path to combatsolver-reports.json")
    pm.add_argument("--plan", default=None, help="Explicit JSON plan file of updates")
    pm.add_argument("--ids", default=None, help="Comma-separated 32-hex report IDs")
    pm.add_argument("--triage-status", choices=["open", "triaged", "fixed", "third_party_mod", "duplicate", "not_a_bug", "wontfix"], default=None)
    pm.add_argument("--triage-category", default=None)
    pm.add_argument("--fixed-in-version", default=None)
    pm.add_argument("--duplicate-of", default=None)
    pm.add_argument("--note", default=None)
    pm.add_argument("--append-note", action="store_true")
    pm.add_argument("--include-benign", action="store_true", help="Also propose marking benign continuation_missing as not_a_bug")
    pm.add_argument("--dry-run", action="store_true", help="Dry-run only (this is the default unless --apply is passed)")
    pm.add_argument("--apply", action="store_true", help="Explicitly execute remote write-back")

    return ap


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if args.command == "fetch":
        return cmd_fetch(args)
    if args.command == "inspect":
        return cmd_inspect(args)
    if args.command == "screen":
        return cmd_screen(args)
    if args.command == "report":
        return cmd_report(args)
    if args.command == "mark-remote":
        return cmd_mark_remote(args)
    parser.error(f"Unknown command: {args.command}")
    return 2


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    raise SystemExit(main())
