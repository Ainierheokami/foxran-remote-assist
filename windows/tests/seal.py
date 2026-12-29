"""假服务器用的加密，照 docs/protocol.md「零」另写一份，免得两边一起错。"""

import base64
import hashlib
import hmac
import json
import os

from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat


def stretch(code):
    return hashlib.pbkdf2_hmac("sha256", code.encode(), b"foxran-assist/3", 200_000, 32)


def sub(key, label):
    return hmac.digest(key, label.encode(), "sha256")


def tag(key):
    return sub(key, "tag")[:16].hex()


def close(key, aad, plain):
    iv, pad = os.urandom(16), 16 - len(plain) % 16
    lock = Cipher(algorithms.AES(sub(key, "enc")), modes.CBC(iv)).encryptor()
    body = iv + lock.update(plain + bytes([pad]) * pad) + lock.finalize()
    return body + hmac.digest(sub(key, "mac"), len(aad).to_bytes(4, "big") + aad + body, "sha256")


def open_(key, aad, data):
    body = data[:-32]
    if not hmac.compare_digest(data[-32:], hmac.digest(sub(key, "mac"), len(aad).to_bytes(4, "big") + aad + body, "sha256")):
        raise ValueError("解不开")
    lock = Cipher(algorithms.AES(sub(key, "enc")), modes.CBC(body[:16])).decryptor()
    plain = lock.update(body[16:]) + lock.finalize()
    return plain[: -plain[-1]]


def close_json(key, aad, value):
    return base64.b64encode(close(key, aad.encode(), json.dumps(value, ensure_ascii=False).encode())).decode()


def open_json(key, aad, text):
    return json.loads(open_(key, aad.encode(), base64.b64decode(text)))


def agree(key, theirs):
    mine = ec.generate_private_key(ec.SECP256R1())
    ours = base64.b64encode(mine.public_key().public_bytes(Encoding.X962, PublicFormat.UncompressedPoint)).decode()
    shared = mine.exchange(ec.ECDH(), ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), base64.b64decode(theirs)))
    return ours, sub(key, f"session|{theirs}|{ours}|{hashlib.sha256(shared).hexdigest()}")
