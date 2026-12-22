#!/usr/bin/env python3
"""Exercise the worker PCM boundary after fixture custody verification."""

import argparse
import hashlib
import os
from pathlib import Path
import struct
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("worker", type=Path, help="compiled tests/test-audio2face-pcm.cpp executable")
    worker = parser.parse_args().worker.resolve(strict=True)
    digest_key = "BUBO_AUDIO2FACE_PCM_SHA256"
    direct_environment = dict(os.environ)
    direct_environment.pop(digest_key, None)
    original = struct.pack("<8sIIff", b"BUBOPCM1", 16000, 2, .5, -.25)
    replacement = struct.pack("<8sIIff", b"BUBOPCM1", 16000, 2, 1, -.25)
    expected = hashlib.sha256(original).hexdigest()
    protected_environment = {**direct_environment, digest_key: expected}

    with tempfile.TemporaryDirectory(prefix="bubo-offline-pcm-") as folder:
        packet = Path(folder) / "audio.pcm"
        packet.write_bytes(original)

        def invoke(mode, environment, *extras):
            return subprocess.run([str(worker), mode, str(packet), *extras],
                                  env=environment, capture_output=True, text=True, timeout=10)

        assert invoke("--offline-fixture", protected_environment).returncode == 0
        assert invoke("--offline-fixture", protected_environment, expected).returncode == 0
        disagreement = invoke("--offline-fixture", protected_environment, "0" * 64)
        assert disagreement.returncode != 0 and "Explicit PCM digest differs" in disagreement.stderr

        # The fixture models the interval between the guardian's final byte
        # check and startup. The replacement is an otherwise valid take.
        assert hashlib.sha256(packet.read_bytes()).hexdigest() == expected
        foreign = packet.with_suffix(".replacement")
        foreign.write_bytes(replacement)
        foreign.replace(packet)
        refused = invoke("--offline-fixture", protected_environment)
        assert refused.returncode != 0 and "PCM bytes differ from the admitted packet digest" in refused.stderr
        assert invoke("--legacy-fixture", protected_environment).returncode == 0
        assert invoke("--offline-fixture", direct_environment).returncode == 0
        assert invoke("--offline-fixture", direct_environment, expected).returncode != 0

    print("Buffered PCM custody rejected the post-verification replacement and preserved legacy and explicit CLI controls.")


if __name__ == "__main__":
    main()
