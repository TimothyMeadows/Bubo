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
#include <string_view>

extern "C" int fixture_symbol();
int main(int argc, char** argv) {
    try {
        const bool managed = argc == 2 && std::string_view(argv[1]) == "--managed";
        // The fallback probe skips the mapping guard to prove the loader reached main.
        if (argc == 1 || managed)
            bubo_audio2face::require_linux_crypto_mapping(std::array{reinterpret_cast<std::uintptr_t>(&fixture_symbol)}, managed);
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

# Hold the same descriptor used to verify fixture bytes. Replace the adjacent
# library after admission without changing its bytes or ability to load.
python3 - "$fixture/worker" "$(sha256sum "$fixture/worker/libcrypto.so.3" | cut -d ' ' -f 1)" <<'PY'
import hashlib
import os
from pathlib import Path
import subprocess
import sys

root, expected = Path(sys.argv[1]), sys.argv[2]
worker = root / "fixture"
companion = root / "libcrypto.so.3"
name = "BUBO_AUDIO2FACE_LIBCRYPTO_IDENTITY"
environment = dict(os.environ)
environment.pop(name, None)


def invoke(*args, env=environment):
    return subprocess.run([str(worker), *args], env=env, capture_output=True, text=True, timeout=10)


def admitted_env(file):
    assert hashlib.sha256(file.read()).hexdigest() == expected
    info = os.fstat(file.fileno())
    seconds, nanoseconds = divmod(info.st_ctime_ns, 1_000_000_000)
    stamp = ":".join(map(str, (os.major(info.st_dev), os.minor(info.st_dev), info.st_ino,
                              info.st_size, seconds, nanoseconds)))
    return {**environment, name: stamp}


unbound = invoke("--managed")
assert unbound.returncode != 0 and "requires the admitted OpenSSL companion identity" in unbound.stderr
with companion.open("rb") as held:
    protected = admitted_env(held)
    assert invoke("--managed", env=protected).returncode == 0
    payload = companion.read_bytes()
    companion.unlink()
    companion.write_bytes(payload)
    assert companion.stat().st_ino != os.fstat(held.fileno()).st_ino
    assert invoke().returncode == 0
    rejected = invoke("--managed", env=protected)
    assert rejected.returncode != 0 and "differs from the admitted physical identity" in rejected.stderr

with companion.open("rb") as held:
    protected = admitted_env(held)
    with companion.open("ab") as changed:
        changed.write(b"\0")
    assert companion.stat().st_ino == os.fstat(held.fileno()).st_ino
    assert invoke().returncode == 0
    rejected = invoke("--managed", env=protected)
    assert rejected.returncode != 0 and "differs from the admitted physical identity" in rejected.stderr
print("Linux rejected both a post-admission replacement and a same-inode change to the inventoried library.")
PY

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
