"""Verify Rust output with a separate decoder. Only reads its own synthetic fixtures."""
import argparse
import hashlib
import hmac
import json
from pathlib import Path
import random
import struct
import subprocess
import tempfile

from blake3 import blake3
from nacl.bindings import crypto_aead_xchacha20poly1305_ietf_decrypt
import zstandard


def decode(repo, key, expected):
    recovery = key.read_bytes()
    assert recovery[:8] == b"TFSKEY01"
    assert blake3(recovery[:56]).digest() == recovery[56:]
    identity = recovery[8:24]
    extracted = hmac.digest(identity, recovery[24:56], "sha256")

    def unseal(blob, context, purpose=b"meta"):
        subkey = hmac.digest(extracted, b"TFSARC01/" + purpose + b"\x01", "sha256")
        aad = b"TFSARC01" + identity + context
        return crypto_aead_xchacha20poly1305_ietf_decrypt(blob[:-24], aad, blob[-24:], subkey)

    assert not unseal((repo / "archive.tfs").read_bytes(), b"H")
    snapshot = (repo / "snapshots" / f"{1:020}.tfs").read_bytes()
    manifest = json.loads(unseal(snapshot, b"S" + struct.pack("<Q", 1)))
    assert {e["path"] for e in manifest["entries"]} == set(expected)
    codecs = set()
    for entry in manifest["entries"]:
        sha = hashlib.sha256()
        content = blake3()
        for ref in entry["blocks"]:
            context = (b"B" + ref["volume"].encode()
                       + struct.pack("<QQ", ref["offset"], ref["len"]) + ref["hash"].encode())
            with (repo / "volumes" / (ref["volume"] + ".tfs")).open("rb") as f:
                f.seek(ref["offset"])
                record = unseal(f.read(ref["stored_len"]), context, b"data")
            codec = record[-1]
            codecs.add(codec)
            data = record[:-1]
            if codec == 1:
                data = zstandard.ZstdDecompressor().decompress(data, max_output_size=ref["len"])
            assert len(data) == ref["len"] and blake3(data).hexdigest() == ref["hash"]
            sha.update(data)
            content.update(data)
        assert content.hexdigest() == entry["hash"]
        assert sha.digest() == expected[entry["path"]]
    assert codecs == {0, 1}


def digest(path):
    with path.open("rb") as src:
        return hashlib.file_digest(src, "sha256").digest()


def exercise(binary, root, large):
    repo, key, source = root / "repo", root / "secret.tfskey", root / "source"
    source.mkdir()
    (source / "empty").touch()
    (source / "журнал.txt").write_bytes(b"synthetic log data\n" * 10000)
    rng = random.Random(223)
    with (source / "random.bin").open("wb") as stream:
        for _ in range(257 if large else 1):
            stream.write(rng.randbytes(1024 * 1024))
    if large:
        with (source / "large.bin").open("wb") as stream:
            stream.seek(2**32)
            stream.write(b"tail")

    expected = {p.name: digest(p) for p in source.iterdir()}
    cmd = [binary, "--repo", repo, "--key", key, "--state"]
    subprocess.run([*cmd, root / "writer", "init"], check=True)
    subprocess.run([*cmd, root / "writer", "backup", source], check=True)
    volumes = list((repo / "volumes").glob("*.tfs"))
    assert len(volumes) >= (2 if large else 1)
    assert all(v.stat().st_size <= 256 * 1024 * 1024 for v in volumes)
    decode(repo, key, expected)
    out = root / "restored"
    subprocess.run([*cmd, root / "reader", "restore", out], check=True)
    assert expected == {p.name: digest(p) for p in out.iterdir()}
    print(f"OK. {len(volumes)} volume(s), {len(expected)} files. Independent AEAD and SHA-256 checks passed.")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without -O so validation assertions are enabled")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--large", action="store_true", help="requires at least 10 GiB of free disk")
    parser.add_argument("--binary", type=Path, default=Path("target/release/tfs.exe"))
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(dir="target") as tmp:
        exercise(args.binary.resolve(), Path(tmp).resolve(), args.large)
