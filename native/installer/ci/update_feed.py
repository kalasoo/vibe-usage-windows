"""Serve one candidate, on the Windows rehearsal VM's loopback only.

The old apps have a compiled-in HTTPS manifest URL. Their process-local
proxy tunnels that host here. The server has no upstream connection.
"""
import argparse
import hashlib
import json
import math
import ssl
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

MANIFEST = "/vibe-cafe/vibe-usage-windows/releases/latest/download/latest.json"


def serve(asset, version, seconds, context, port):
    length = asset.stat().st_size
    with asset.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    manifest = json.dumps(dict(version=version, sha256=digest,
                               url="https://github.com/candidate.exe")).encode()

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path == MANIFEST:
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(manifest)))
                self.end_headers()
                self.wfile.write(manifest)
                return
            if self.path != "/candidate.exe":
                self.send_error(404)
                return
            self.send_response(200)
            self.send_header("Content-Length", str(length))
            self.end_headers()
            # One chunk per second for slow cases, including on the manual retry.
            chunk_size = math.ceil(length / seconds) if seconds else 256 * 1024
            started = time.monotonic()
            next_report = started
            sent = 0
            try:
                with asset.open("rb") as stream:
                    while chunk := stream.read(chunk_size):
                        if seconds:
                            due = started + (sent + len(chunk)) / length * seconds
                            time.sleep(max(0, due - time.monotonic()))
                        self.wfile.write(chunk)
                        sent += len(chunk)
                        now = time.monotonic()
                        if seconds and now >= next_report:
                            self.log_message("candidate body: sent %d/%d bytes after %.2f s", sent, length, now - started)
                            next_report = now + 15
            except (ConnectionError, ssl.SSLError):
                pass  # 0.7.10 closes the connection at its request-wide deadline.
            finally:
                print(json.dumps(dict(sent=sent, size=length, seconds=time.monotonic() - started)), flush=True)

    with ThreadingHTTPServer(("127.0.0.1", port), Handler) as server:
        server.socket = context.wrap_socket(server.socket, server_side=True)
        host, port = server.server_address
        print(f"Listening on {host}:{port} for {version} sha256={digest}",
              file=sys.stderr, flush=True)
        server.serve_forever()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("asset", type=Path)
    parser.add_argument("version")
    parser.add_argument("seconds", type=int)
    parser.add_argument("cert")
    parser.add_argument("key")
    args = parser.parse_args()
    print(f"Python {sys.version.split()[0]}, {ssl.OPENSSL_VERSION}, asset={args.asset}",
          file=sys.stderr, flush=True)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(args.cert, args.key)
    serve(args.asset, args.version, args.seconds, context, 18443)
