#!/usr/bin/env python3
"""SMS honeypot receiver, test mode: log only, block nothing.

Spare 147L numbers that no customer has are registered with Messaging with this
URL as their callback. Messaging POSTs each inbound text here as JSON with the
registration's ClientSecret. A text to a number nobody was ever given is a strong
spam signal; report.py scores the senders from the spool.

Each POST becomes one JSON line in SPOOL/YYYY-MM-DD.jsonl. ClientSecret is compared
with SECRET_FILE and dropped; only the match flag is stored.
"""
import datetime, hmac, json, os, sys, threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LISTEN = os.environ.get("HP_LISTEN", "127.0.0.1")
PORT = int(os.environ.get("HP_PORT", "5011"))
SPOOL = os.environ.get("HP_SPOOL", "/var/lib/sms-honeypot")
SECRET_FILE = os.environ.get("HP_SECRET_FILE", "/etc/sms-honeypot/secret")
PATH = os.environ.get("HP_PATH", "/hooks/sms-honeypot")
MAX_BODY = 1 << 20
LOCK = threading.Lock()
KEEP = ("From", "To", "Content", "MediaURLs", "MessageType", "MessageSource", "DateReceivedUTC")


def secret():
    try:
        return open(SECRET_FILE).read().strip()
    except OSError:
        return ""


class Handler(BaseHTTPRequestHandler):
    server_version = "sms-honeypot/1"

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
        try:
            msg = json.loads(body)
        except Exception:
            msg = None
        authed = False
        rec = {"received": datetime.datetime.now(datetime.timezone.utc).isoformat(),
               "peer": self.headers.get("X-Real-IP") or self.client_address[0]}
        if isinstance(msg, dict):
            got = {k.lower(): v for k, v in msg.items()}
            s = secret()
            authed = bool(s) and hmac.compare_digest(str(got.get("clientsecret") or ""), s)
            rec.update({k: got.get(k.lower()) for k in KEEP})
        else:
            rec["raw"] = body[:2000].decode("utf-8", "replace")
        rec["authed"] = authed
        os.makedirs(SPOOL, exist_ok=True)
        with LOCK, open(os.path.join(SPOOL, rec["received"][:10] + ".jsonl"), "a") as f:
            f.write(json.dumps(rec, separators=(",", ":")) + "\n")
        self._reply(200)


if __name__ == "__main__":
    ThreadingHTTPServer((LISTEN, PORT), Handler).serve_forever()
