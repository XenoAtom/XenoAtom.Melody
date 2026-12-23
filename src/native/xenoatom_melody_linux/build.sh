#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${1:-${SCRIPT_DIR}/out}"
mkdir -p "${OUT_DIR}"

CC="${CC:-clang}"
for tool in "${CC}" readelf nm; do
    command -v "${tool}" >/dev/null
done

build_arch() {
    local arch="$1"
    local target="$2"
    local rid="$3"
    local dest_dir="${OUT_DIR}/${rid}"
    local out_so="${dest_dir}/libxenoatom_melody_linux.so"
    mkdir -p "${dest_dir}"

    echo "==> Building libxenoatom_melody_linux.so for ${arch} (${target}) -> ${out_so}"
    "${CC}" \
        -target "${target}" \
        -fuse-ld=lld \
        -std=c11 \
        -O2 \
        -Wall -Wextra -Werror \
        -ffreestanding \
        -nostdlib \
        -fPIC \
        -shared \
        -fno-stack-protector \
        -fno-builtin \
        -fno-asynchronous-unwind-tables \
        -fvisibility=hidden \
        -Wl,-soname,libxenoatom_melody_linux.so.1 \
        -Wl,-z,noexecstack \
        -Wl,-z,relro \
        -Wl,-z,now \
        -Wl,--build-id=none \
        -Wl,--no-undefined \
        -Wl,--version-script="${SCRIPT_DIR}/xenoatom_melody_linux.map" \
        -o "${out_so}" \
        "${SCRIPT_DIR}/xenoatom_melody_linux.c"

    verify_so "${out_so}" "${arch}"
}

verify_so() {
    local so="$1"
    local arch="$2"

    echo "    Verifying ${so} (${arch})..."

    # 1. Zero DT_NEEDED entries
    if readelf -d "${so}" | grep -q '(NEEDED)'; then
        echo "ERROR: ${so} has unexpected DT_NEEDED dependencies!" >&2
        readelf -d "${so}" >&2
        exit 1
    fi

    # 2. Zero undefined symbols
    local undef
    undef="$(nm -u "${so}" | sed '/^[[:space:]]*$/d')"
    if [[ -n "${undef}" ]]; then
        echo "ERROR: ${so} has undefined symbols:" >&2
        echo "${undef}" >&2
        exit 1
    fi

    # 3. Non-executable GNU_STACK
    if ! readelf -lW "${so}" | grep -E 'GNU_STACK' | grep -q ' RW '; then
        echo "ERROR: ${so} GNU_STACK is not non-executable RW!" >&2
        readelf -lW "${so}" >&2
        exit 1
    fi

    # 4. Enforce the ABI, rather than only printing its symbols.
    local actual expected
    actual="$(nm -D --defined-only "${so}" | awk '{sub(/@@.*/, "", $3); if ($3 != "XENOLINUX_1.0") print $3}' | LC_ALL=C sort)"
    expected="$(printf '%s\n' xenolinux_abi_version xenolinux_spawn xenolinux_syscall{0..6} | LC_ALL=C sort)"
    if [[ "${actual}" != "${expected}" ]]; then
        echo "ERROR: ${so} exported ABI differs from xenoatom_melody_linux.map!" >&2
        exit 1
    fi
    echo "    Exported dynamic symbols:"
    nm -D --defined-only "${so}" | awk '{print "      " $3}'
}

build_arch "x86_64" "x86_64-linux-gnu" "linux-x64"
build_arch "aarch64" "aarch64-linux-gnu" "linux-arm64"

echo "OK: Built and verified both x86_64 and aarch64 freestanding shims in ${OUT_DIR}."
