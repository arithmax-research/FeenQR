#!/usr/bin/env python3
"""
FeenQR persistent framed Python worker daemon modeled on Fincept's PythonWorker protocol.
Wire framing: 4-byte big-endian unsigned length prefix + UTF-8 JSON payload on stdin/stdout.
"""
import json
import os
import struct
import sys

MAX_FRAME_BYTES = 16 * 1024 * 1024
_PROTO_OUT = sys.stdout.buffer
# Redirect stray prints to stderr so they cannot corrupt the framed protocol.
sys.stdout = sys.stderr


def read_frame():
    header = sys.stdin.buffer.read(4)
    if not header or len(header) < 4:
        return None
    (length,) = struct.unpack(">I", header)
    if length == 0:
        return {}
    if length > MAX_FRAME_BYTES:
        sys.stderr.write(f"frame too large: {length}\n")
        return None
    body = sys.stdin.buffer.read(length)
    if not body or len(body) < length:
        return None
    return json.loads(body.decode("utf-8"))


def write_frame(obj):
    raw = json.dumps(obj, separators=(",", ":")).encode("utf-8")
    _PROTO_OUT.write(struct.pack(">I", len(raw)))
    _PROTO_OUT.write(raw)
    _PROTO_OUT.flush()


def handle_request(req):
    req_id = req.get("id", 0)
    gen = req.get("gen", 0)
    op = req.get("op", "")
    payload = req.get("payload") or {}

    try:
        if op == "handshake":
            return {"id": req_id, "gen": gen, "ok": True, "result": {"ready": True, "pid": os.getpid()}}
        if op == "ping":
            return {"id": req_id, "gen": gen, "ok": True, "result": {"pong": True, "pid": os.getpid()}}
        if op == "echo":
            return {"id": req_id, "gen": gen, "ok": True, "result": payload}
        if op == "stats":
            vals = payload.get("values") or []
            nums = [float(x) for x in vals]
            n = len(nums)
            if n == 0:
                return {"id": req_id, "gen": gen, "ok": True, "result": {"count": 0}}
            mean = sum(nums) / n
            var = sum((x - mean) ** 2 for x in nums) / max(1, n - 1) if n > 1 else 0.0
            return {
                "id": req_id,
                "gen": gen,
                "ok": True,
                "result": {
                    "count": n,
                    "mean": mean,
                    "std": var ** 0.5,
                    "min": min(nums),
                    "max": max(nums),
                },
            }
        return {"id": req_id, "gen": gen, "ok": False, "error": f"Unknown op: {op}"}
    except Exception as exc:
        return {"id": req_id, "gen": gen, "ok": False, "error": str(exc)}


def main():
    while True:
        req = read_frame()
        if req is None:
            break
        resp = handle_request(req)
        write_frame(resp)


if __name__ == "__main__":
    main()
