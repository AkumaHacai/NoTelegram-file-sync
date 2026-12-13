"""Rebuild the public test vector with independent libraries. Test keys only."""

import hashlib
import hmac
import json
import struct
from pathlib import Path

from blake3 import blake3
from nacl.bindings import crypto_aead_xchacha20poly1305_ietf_encrypt
from zstandard import ZstdCompressor

archive_id = bytes(range(16))
master = bytes(range(16, 48))
volume = bytes(range(48, 64)).hex()
prefix = b"TFSARC01" + archive_id
key = b"TFSKEY01" + archive_id + master
key += blake3(key).digest()


def seal(kind, suffix, message, counter):
    prk = hmac.digest(archive_id, master, hashlib.sha256)
    info = b"TFSARC01/data" if kind == b"B" else b"TFSARC01/meta"
    subkey = hmac.digest(prk, info + b"\x01", hashlib.sha256)
    nonce = bytes(range(counter, counter + 24))
    aad = prefix + kind + suffix
    return crypto_aead_xchacha20poly1305_ietf_encrypt(message, aad, nonce, subkey) + nonce


def block(plain, offset, compress, counter):
    digest = blake3(plain).hexdigest()
    payload = ZstdCompressor(level=1).compress(plain) if compress else plain
    suffix = volume.encode() + struct.pack("<QQ", offset, len(plain)) + digest.encode()
    record = seal(b"B", suffix, payload + bytes([compress]), counter)
    ref = dict(hash=digest, volume=volume, len=len(plain), offset=offset, stored_len=len(record))
    return record, ref


def entry(path, ref):
    return dict(path=path, directory=False, size=ref["len"], hash=ref["hash"],
                modified_ns=None, blocks=[ref])


raw, one = block(b"abc", 0, False, 64)
compressed, two = block(b"z" * 4096, len(raw), True, 88)
manifest = dict(entries=[entry("txt", one), entry("тест", two)])
snapshot = seal(b"S", struct.pack("<Q", 1), json.dumps(manifest).encode(), 112)
fixture = {
    "key": key.hex(),
    "header": seal(b"H", b"", b"", 136).hex(),
    "snapshot": snapshot.hex(),
    "volume": volume,
    "records": (raw + compressed).hex(),
}
Path(__file__).with_name("v1.json").write_text(json.dumps(fixture, indent=2) + "\n", encoding="utf-8")
