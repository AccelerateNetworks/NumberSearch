#!/usr/bin/env python3
"""Log-only receiver for porting.com (PortControl) webhook deliveries.

Each POST is appended as one JSON line to SPOOL/YYYY-MM-DD.jsonl with the
headers (credential-looking values replaced by a match flag and a short hash)
and the raw body. Nothing is acted on here: numbers-reconcile reads the spool
and re-checks every number against the 147L inventory before changing anything.

The access token porting.com returned for this webhook is read from TOKEN_FILE
(root-only); a delivery records whether any header carried it, never the value.
"""
import datetime, hashlib, hmac, json, os, sys, threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LISTEN = os.environ.get("PC_HOOK_LISTEN", "127.0.0.1")
PORT = int(os.environ.get("PC_HOOK_PORT", "5010"))
SPOOL = os.environ.get("PC_HOOK_SPOOL", "/var/lib/portcontrol-hooks")
TOKEN_FILE = os.environ.get("PC_HOOK_TOKEN_FILE", "/etc/portcontrol-hooks/token")
PATH = os.environ.get("PC_HOOK_PATH", "/hooks/portcontrol")
MAX_BODY = 1 << 20
SENSITIVE = ("authorization", "token", "secret", "signature", "key", "cookie")
LOCK = threading.Lock()


def load_token():
    try:
        return open(TOKEN_FILE).read().strip()
    except OSError:
        return ""


def redact(name, value, token):
    if not any(s in name.lower() for s in SENSITIVE):
        return value
    has = bool(token) and token in value
    return {"redacted": True, "has_token": has,
            "sha256_8": hashlib.sha256(value.encode()).hexdigest()[:8], "len": len(value)}


class Handler(BaseHTTPRequestHandler):
    server_version = "pc-hooks/1"

    def log_message(self, fmt, *args):
        sys.stderr.write("%s %s\n" % (self.address_string(), fmt % args))

    def _reply(self, code, text="ok"):
        b = text.encode()
        self.send_response(code)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def do_GET(self):
        self._reply(200 if self.path.split("?")[0] == PATH else 404)

    def do_POST(self):
        if self.path.split("?")[0] != PATH:
            return self._reply(404, "not found")
        n = int(self.headers.get("Content-Length") or 0)
        if n > MAX_BODY:
            return self._reply(413, "too large")
        body = self.rfile.read(n) if n else b""
        token = load_token()
        hdrs = {k: redact(k, v, token) for k, v in self.headers.items()}
        authed = any(isinstance(v, dict) and v.get("has_token") for v in hdrs.values())
        try:
            parsed = json.loads(body)
        except Exception:
            parsed = None
        now = datetime.datetime.now(datetime.timezone.utc)
        rec = {"received": now.isoformat(), "peer": self.headers.get("X-Real-IP") or self.client_address[0],
               "query": self.path.partition("?")[2], "authed": authed, "headers": hdrs,
               "json": parsed, "raw": None if parsed is not None else body.decode("utf-8", "replace")}
        os.makedirs(SPOOL, exist_ok=True)
        with LOCK, open(os.path.join(SPOOL, now.strftime("%Y-%m-%d") + ".jsonl"), "a") as f:
            f.write(json.dumps(rec, separators=(",", ":")) + "\n")
        self._reply(200)


if __name__ == "__main__":
    ThreadingHTTPServer((LISTEN, PORT), Handler).serve_forever()
