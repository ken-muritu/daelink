"""
ECDSA P-256 / SHA-256 signature verification in plain Python (no third-party module), for the companion
app's link answer. Verification only handles public values, so constant-time arithmetic is not needed.
"""
import hashlib

P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
A = P - 3
B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
     0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)


def _add(p, q):
    if p is None:
        return q
    if q is None:
        return p
    (x1, y1), (x2, y2) = p, q
    if x1 == x2:
        if (y1 + y2) % P == 0:
            return None
        lam = (3 * x1 * x1 + A) * pow(2 * y1, -1, P) % P
    else:
        lam = (y2 - y1) * pow(x2 - x1, -1, P) % P
    x3 = (lam * lam - x1 - x2) % P
    return x3, (lam * (x1 - x3) - y1) % P


def _mul(k, p):
    r = None
    while k:
        if k & 1:
            r = _add(r, p)
        p = _add(p, p)
        k >>= 1
    return r


def _on_curve(pt):
    x, y = pt
    return 0 <= x < P and 0 <= y < P and (y * y - (x * x * x + A * x + B)) % P == 0


def der_to_rs(der):
    """(r, s) from a DER ECDSA-Sig-Value; raises ValueError on anything malformed."""
    if len(der) < 8 or der[0] != 0x30:
        raise ValueError("not a DER sequence")
    i = 2
    if der[1] & 0x80:
        i += der[1] & 0x7F
    vals = []
    for _ in range(2):
        if i + 2 > len(der) or der[i] != 0x02:
            raise ValueError("not a DER integer")
        ln = der[i + 1]
        if ln == 0 or ln > 33 or i + 2 + ln > len(der):
            raise ValueError("bad integer length")
        vals.append(int.from_bytes(der[i + 2:i + 2 + ln], "big"))
        i += 2 + ln
    return vals[0], vals[1]


def verify(spki, data, sig_der):
    """True when sig_der (Android SHA256withECDSA, DER) signs data under the P-256 SubjectPublicKeyInfo."""
    try:
        if len(spki) < 65 or spki[-65] != 0x04:
            return False
        q = (int.from_bytes(spki[-64:-32], "big"), int.from_bytes(spki[-32:], "big"))
        if not _on_curve(q):
            return False
        r, s = der_to_rs(sig_der)
        if not (1 <= r < N and 1 <= s < N):
            return False
        e = int.from_bytes(hashlib.sha256(data).digest(), "big")
        w = pow(s, -1, N)
        pt = _add(_mul(e * w % N, G), _mul(r * w % N, q))
        return pt is not None and pt[0] % N == r
    except (ValueError, IndexError, TypeError):
        return False
