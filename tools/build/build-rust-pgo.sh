#!/usr/bin/env bash
set -Eeuo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repository_root="$(cd -- "$script_dir/../.." && pwd)"
manifest_path="$repository_root/rust/Cargo.toml"
harness_dll="$repository_root/.local/tool-build/OfflineSearchHarness/bin/Release/net9.0/OfflineSearchHarness.dll"
staged_so="$repository_root/.godot/mono/temp/bin/Release/rust-kernel/libsts2_combat_rs.so"

target_triple=""
profile_in=""
profile_out=""
train_mode="auto"
stage_linux_so=false
dop="${PGO_DOP:-8}"

usage() {
    cat <<'EOF'
Usage: build-rust-pgo.sh [options]

Build sts2-ffi (--release) with LLVM Profile-Guided Optimization.
Temporary profile data is written under .local/tool-tasks/ and removed on exit.

Options:
  --target TRIPLE          Cargo target triple (default: native host).
                           Cross-target builds require a matching --profile-in collected
                           on the same target ABI (LLVM CFG hashes differ across ABIs).
  --train-mode MODE        auto | harness | rust | both (default: auto)
                           - harness: OfflineSearchHarness dev slice only (never touches holdout)
                           - rust: pure Rust same-hash cdylib driver (pgo_train)
                           - both: combine both workloads
  --profile-in PATH        Reuse an existing merged .profdata (skips training)
  --profile-out PATH       Save merged .profdata to PATH before cleanup
  --dop N                  Parallelism for OfflineSearchHarness training (default: 8)
  --stage                  Copy native Linux PGO libsts2_combat_rs.so into .godot/.../rust-kernel/
  -h, --help               Show this help
EOF
}

die() {
    echo "build-rust-pgo.sh: $*" >&2
    exit 1
}

resolve_llvm_profdata() {
    if [[ -n "${LLVM_PROFDATA:-}" && -x "${LLVM_PROFDATA}" ]]; then
        printf '%s\n' "$LLVM_PROFDATA"
        return 0
    fi
    if command -v llvm-profdata >/dev/null 2>&1; then
        command -v llvm-profdata
        return 0
    fi
    if [[ -x /usr/bin/llvm-profdata ]]; then
        printf '%s\n' /usr/bin/llvm-profdata
        return 0
    fi
    local sysroot host_triple candidate
    sysroot="$(rustc --print sysroot 2>/dev/null | tr -d '\r' | tr '\\' '/' || true)"
    host_triple="$(rustc -vV 2>/dev/null | tr -d '\r' | awk '/^host:/ {print $2}')"
    candidate="$sysroot/lib/rustlib/$host_triple/bin/llvm-profdata"
    if [[ -x "$candidate" ]]; then
        printf '%s\n' "$candidate"
        return 0
    fi
    return 1
}

while (($# > 0)); do
    case "$1" in
        --target)
            (($# >= 2)) || die "missing value for $1"
            target_triple="$2"
            shift 2
            ;;
        --train-mode)
            (($# >= 2)) || die "missing value for $1"
            train_mode="$2"
            shift 2
            ;;
        --profile-in)
            (($# >= 2)) || die "missing value for $1"
            profile_in="$2"
            shift 2
            ;;
        --profile-out)
            (($# >= 2)) || die "missing value for $1"
            profile_out="$2"
            shift 2
            ;;
        --dop)
            (($# >= 2)) || die "missing value for $1"
            dop="$2"
            shift 2
            ;;
        --stage)
            stage_linux_so=true
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            die "unknown argument: $1"
            ;;
    esac
done

case "$train_mode" in
    auto|harness|rust|both) ;;
    *) die "invalid --train-mode: $train_mode" ;;
esac

command -v cargo >/dev/null 2>&1 || die "cargo is required"
[[ -f "$manifest_path" ]] || die "missing Cargo manifest: $manifest_path"

host_triple="$(rustc -vV | tr -d '\r' | awk '/^host:/ {print $2}')"
if [[ -n "$target_triple" && "$target_triple" != "$host_triple" && -z "$profile_in" ]]; then
    die "cross-target PGO ($host_triple -> $target_triple) requires --profile-in collected on $target_triple; host-collected profiles mismatch LLVM CFG hashes across ABIs"
fi

if [[ -n "$profile_out" ]]; then
    mkdir -p "$(dirname -- "$profile_out")"
    profile_out="$(cd -- "$(dirname -- "$profile_out")" && pwd)/$(basename -- "$profile_out")"
fi
if [[ -n "$profile_in" ]]; then
    [[ -f "$profile_in" ]] || die "missing --profile-in file: $profile_in"
    profile_in="$(cd -- "$(dirname -- "$profile_in")" && pwd)/$(basename -- "$profile_in")"
fi

pgo_dir="$repository_root/.local/tool-tasks/pgo-build-$$"
staged_backup=""
staged_restored=false

restore_staged_so() {
    if [[ -n "$staged_backup" && "$staged_restored" == false ]]; then
        if [[ -f "$staged_backup" ]]; then
            cp "$staged_backup" "$staged_so"
        else
            rm -f "$staged_so"
        fi
        staged_restored=true
    fi
}

cleanup() {
    restore_staged_so
    rm -rf "$pgo_dir"
}
trap cleanup EXIT

mkdir -p "$pgo_dir"
export CARGO_BUILD_JOBS="${CARGO_BUILD_JOBS:-8}"

merged_profdata="$pgo_dir/merged.profdata"

if [[ -n "$profile_in" ]]; then
    merged_profdata="$profile_in"
    echo "[1/2] Reusing existing profile: $merged_profdata"
else
    llvm_profdata="$(resolve_llvm_profdata)" || die "llvm-profdata not found; install LLVM tools or llvm-tools-preview"

    if [[ "$train_mode" == "auto" ]]; then
        if [[ -f "$harness_dll" ]] && command -v dotnet >/dev/null 2>&1; then
            train_mode="harness"
        else
            train_mode="rust"
        fi
    fi

    gen_rustflags="-Cprofile-generate=$pgo_dir"
    export LLVM_PROFILE_FILE="$pgo_dir/sts2-%p-%m.profraw"

    if [[ "$train_mode" == "harness" || "$train_mode" == "both" ]]; then
        [[ -f "$harness_dll" ]] || die "OfflineSearchHarness not found at $harness_dll"
        command -v dotnet >/dev/null 2>&1 || die "dotnet is required for harness training mode"

        echo "[1/4] Building instrumented sts2-ffi for OfflineSearchHarness training..."
        RUSTFLAGS="$gen_rustflags" cargo build \
            --manifest-path "$manifest_path" \
            -p sts2-ffi \
            --release

        mkdir -p "$(dirname -- "$staged_so")"
        staged_backup="$pgo_dir/staged_backup.so"
        if [[ -f "$staged_so" ]]; then
            cp "$staged_so" "$staged_backup"
        fi
        cp "$repository_root/rust/target/release/libsts2_combat_rs.so" "$staged_so"

        echo "[2/4] Collecting profile on dev slice (Medium + heavy dev-09, excluding holdout)..."
        dotnet "$harness_dll" \
            --bench-corpora --backend rust --tier dev --profile Medium --dop "$dop" --budget-ms 15000 \
            --dump-outcomes "$pgo_dir/train_dev_med.json" >/dev/null
        dotnet "$harness_dll" \
            --bench-corpora --backend rust --tier dev --filter dev-09-necrobinder-boss \
            --profile VeryHigh --beam 256 --nodes 1000000 --budget-ms 60000 --dop "$dop" \
            --dump-outcomes "$pgo_dir/train_dev09_vh.json" >/dev/null

        restore_staged_so
    fi

    if [[ "$train_mode" == "rust" || "$train_mode" == "both" ]]; then
        echo "[rust-train] Building uninstrumented pgo_train driver and instrumented sts2-ffi cdylib..."
        cargo build \
            --manifest-path "$manifest_path" \
            -p sts2-ffi \
            --example pgo_train \
            --release
        driver_bin="$pgo_dir/pgo_train"
        cp "$repository_root/rust/target/release/examples/pgo_train" "$driver_bin"

        RUSTFLAGS="$gen_rustflags" cargo build \
            --manifest-path "$manifest_path" \
            -p sts2-ffi \
            --release
        "$driver_bin" "$repository_root/rust/target/release/libsts2_combat_rs.so" "$dop"
    fi

    shopt -s nullglob
    profraw_files=("$pgo_dir"/*.profraw)
    shopt -u nullglob
    ((${#profraw_files[@]} > 0)) || die "no .profraw files produced in $pgo_dir"

    echo "[3/4] Merging ${#profraw_files[@]} raw profile(s) with $llvm_profdata..."
    "$llvm_profdata" merge -o "$merged_profdata" "${profraw_files[@]}"
    [[ -s "$merged_profdata" ]] || die "merged profile is empty: $merged_profdata"

    if [[ -n "$profile_out" ]]; then
        cp "$merged_profdata" "$profile_out"
        echo "Saved merged profile to $profile_out"
    fi
fi

use_rustflags="-Cprofile-use=$merged_profdata -Cllvm-args=-pgo-warn-missing-function=false"

if [[ -z "$target_triple" ]]; then
    echo "[4/4] Building native sts2-ffi (--release) with PGO..."
    RUSTFLAGS="$use_rustflags" cargo build \
        --manifest-path "$manifest_path" \
        -p sts2-ffi \
        --release
    built_artifact="$repository_root/rust/target/release/libsts2_combat_rs.so"
    if [[ "$stage_linux_so" == true ]]; then
        mkdir -p "$(dirname -- "$staged_so")"
        cp "$built_artifact" "$staged_so"
        echo "Staged $built_artifact -> $staged_so"
    fi
else
    echo "[4/4] Building sts2-ffi (--release --target $target_triple) with PGO..."
    if [[ "$target_triple" == *windows-msvc* && "$(uname -s)" == "Linux" ]]; then
        command -v cargo-xwin >/dev/null 2>&1 || die "cargo-xwin is required to cross-compile $target_triple on Linux"
        RUSTFLAGS="$use_rustflags" cargo xwin build \
            --manifest-path "$manifest_path" \
            -p sts2-ffi \
            --release \
            --target "$target_triple"
    else
        RUSTFLAGS="$use_rustflags" cargo build \
            --manifest-path "$manifest_path" \
            -p sts2-ffi \
            --release \
            --target "$target_triple"
    fi
    if [[ "$target_triple" == *windows* ]]; then
        built_artifact="$repository_root/rust/target/$target_triple/release/sts2_combat_rs.dll"
    else
        built_artifact="$repository_root/rust/target/$target_triple/release/libsts2_combat_rs.so"
    fi
fi

[[ -f "$built_artifact" ]] || die "expected build output not found: $built_artifact"
echo "PGO build succeeded: $built_artifact ($(du -h "$built_artifact" | awk '{print $1}'))"
