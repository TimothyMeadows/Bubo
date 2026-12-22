#!/usr/bin/env bash
set -euo pipefail

if [[ "$(uname -s)" != Linux ]]; then
    printf '%s\n' 'This fixture requires the Linux ELF loader.'
    exit 1
fi

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
fixture="$(mktemp -d)"
trap 'rm -rf -- "$fixture"' EXIT
mkdir -- "$fixture/worker" "$fixture/alternate"

cat > "$fixture/companion.cpp" <<'CPP'
extern "C" int fixture_symbol() { return 29; }
CPP
cat > "$fixture/worker.cpp" <<'CPP'
#include "linux_crypto_identity.h"
#include <array>
#include <iostream>

extern "C" int fixture_symbol();
int main(int argc, char**) {
    try {
        // The extra argument is a positive control proving the loader reached main.
        if (argc == 1)
            bubo_audio2face::require_linux_crypto_mapping(std::array{reinterpret_cast<std::uintptr_t>(&fixture_symbol)});
        return fixture_symbol() == 29 ? 0 : 1;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
CPP

"${CXX:-c++}" -fPIC -shared -Wl,-soname,libcrypto.so.3 "$fixture/companion.cpp" -o "$fixture/worker/libcrypto.so.3"
"${CXX:-c++}" -std=c++20 -fPIC -I"$root/resources/model-to-performance/audio2face" "$fixture/worker.cpp" \
    "$fixture/worker/libcrypto.so.3" -o "$fixture/worker/fixture"
cp -- "$fixture/worker/libcrypto.so.3" "$fixture/alternate/libcrypto.so.3"
export LD_LIBRARY_PATH="$fixture/worker:$fixture/alternate"
"$fixture/worker/fixture"

# Make the expected synthetic companion an ELF for the other architecture.
python3 - "$fixture/worker/libcrypto.so.3" <<'PY'
from pathlib import Path
import struct
import sys

path = Path(sys.argv[1])
data = bytearray(path.read_bytes())
assert data[:6] == b'\x7fELF\x02\x01'
machine, = struct.unpack_from('<H', data, 18)
assert machine in (62, 183)
struct.pack_into('<H', data, 18, 183 if machine == 62 else 62)
path.write_bytes(data)
PY

"$fixture/worker/fixture" --prove-loader-fallback
if "$fixture/worker/fixture" 2>"$fixture/diagnostic"; then
    printf '%s\n' 'The worker accepted a substituted crypto library.' >&2
    exit 1
fi
grep -Fq -- 'not mapped from the inventoried companion libcrypto.so.3' "$fixture/diagnostic"
printf '%s\n' 'Linux loaded an alternate fixture library, and the mapping guard refused it.'
