"""Run after dotnet build -c Release. Only loopback and temporary SQLite files are used."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, closing
from http.client import HTTPConnection
import json
from pathlib import Path
import re
import sqlite3
import subprocess
import tempfile
import time
from urllib.parse import quote

DLL = Path(__file__).resolve().parents[1] / "bin/Release/net9.0/TelephonyCallService.dll"


@contextmanager
def service(folder):
    log = folder / "test.log"
    with log.open("wb") as stream:
        process = subprocess.Popen([
            "dotnet", str(DLL), "--urls=http://127.0.0.1:0", "--Database:Path=test.db",
            "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information",
        ], cwd=folder, stdout=stream, stderr=subprocess.STDOUT)
        try:
            for _ in range(150):
                text = log.read_text(errors="replace")
                match = re.search(r"Now listening on: http://127\.0\.0\.1:(\d+)", text)
                if match:
                    yield int(match[1])
                    return
                if process.poll() is not None:
                    break
                time.sleep(0.1)
            raise RuntimeError(log.read_text(errors="replace"))
        finally:
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=10)


def request(port, path, body=None, status=200):
    if body is not None and not isinstance(body, bytes):
        body = json.dumps(body).encode()
    with closing(HTTPConnection("127.0.0.1", port, timeout=10)) as client:
        client.request("GET" if body is None else "POST", path, body,
                       {"Content-Type": "application/json"})
        response = client.getresponse()
        data = response.read()
        assert response.status == status, (path, response.status, data[:256])
        return json.loads(data) if data else None


def record(xi):
    return {"reportType": "CALL_CONNECT", "ipGroup": "ACS", "sessionId": "A1",
            "contact": f"<sip:acs.example;x-i={xi};x-c=abc/s/1>",
            "from": f'"Test caller" <sip:{xi}@example.org>;tag=abc'}


def check(port):
    def get(xi):
        return request(port, "/from?contact=" + quote(xi))["from"]

    def post(data, path="/cdr"):
        return request(port, path, data)

    paths = request(port, "/swagger/v1/swagger.json")["paths"]
    assert "/from" in paths and "/cdr" in paths
    assert get("existing") == "before-migration"
    a, b = record("5550101"), record("5550102")
    assert get("5550101") == ""
    post({"contact": a["contact"], "from": "old"}, "/from")
    assert get("5550101") == "old"
    post({"contact": a["contact"]}, "/from")
    assert get("5550101") == "old"
    assert post(a) == {"saved": 1, "ignored": 0}
    assert get("<sip:other.example;x-i=5550101;x-c=xyz/d/10>") == a["from"]
    post({"contact": a["contact"], "from": "late"}, "/from")
    assert get("5550101") == a["from"]
    batch = [dict(a, ipGroup="other"), dict(a, reportType="CALL_END"),
             dict(a, contact="no-xi"), dict(a, contact="<sip:x;badx-i=abc>"),
             dict(a, contact=""), dict(a, **{"from": " "}), b]
    assert post({"events": batch}, "/cdr/v1/reports") == {"saved": 1, "ignored": 6}
    assert get("no-xi") == get("abc") == ""
    assert get("5550102") == b["from"]
    assert post([a, b], "/cdr/")["saved"] == 2
    assert post({k.upper(): v for k, v in a.items()})["saved"] == 1
    request(port, "/cdr", b"{bad", 400)
    request(port, "/cdr", b"42", 400)
    assert post([]) == {"saved": 0, "ignored": 0}

    def call(i):
        xi = str(5550200 + i)
        data = record(xi)
        assert post(data)["saved"] == 1
        assert get(xi) == data["from"]

    with ThreadPoolExecutor(max_workers=6) as pool:
        list(pool.map(call, range(16)))


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        with closing(sqlite3.connect(folder / "test.db")) as db:
            db.executescript("""
                CREATE TABLE from_store (xi TEXT PRIMARY KEY, from_ TEXT NOT NULL,
                    updated_at INTEGER NOT NULL DEFAULT 0);
                INSERT INTO from_store VALUES ('existing', 'before-migration', 0);
            """)
        with service(folder) as port:
            check(port)
        log = (folder / "test.log").read_text(errors="replace")
        assert "CDR saved=1" in log and "5550101" not in log and "Test caller" not in log
        with service(folder) as port:
            assert request(port, "/from?contact=5550101")["from"] == record("5550101")["from"]
    with tempfile.TemporaryDirectory() as tmp:
        with service(Path(tmp)) as port:
            assert request(port, "/cdr", record("first"))["saved"] == 1
    print("PASS: new DB, migration, legacy, CDR batches, filtering, restart, logs, 16 calls")
