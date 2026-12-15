"""Exercise the catalog ZIP against a disposable, isolated Jellyfin server on Linux."""

import csv
import hashlib
import io
import json
import os
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import uuid
import zipfile
from contextlib import contextmanager
from datetime import date, timedelta
from pathlib import Path
from urllib.parse import urlencode

ROOT = Path(__file__).resolve().parents[1]
CATALOG = json.loads((ROOT / "manifest.json").read_text())[0]
CONFIG = "/Plugins/" + CATALOG["guid"] + "/Configuration"
API = "/DeviceActivityMonitor/"
URL = "http://127.0.0.1:8096"
SERVER = Path(os.environ["JELLYFIN"]).resolve()
WEB = Path(os.environ.get("JELLYFIN_WEB", SERVER.parent / "jellyfin-web")).resolve()
FFMPEG = Path(os.environ["FFMPEG"]).resolve()
PASSWORD = secrets.token_urlsafe(24)
SIZE = 80_000_000


class Client:
    def __init__(self, device):
        self.device = device
        self.token = ""

    def open(self, path, data=None, method=None, headers=None):
        auth = (f'MediaBrowser Client="Test", Device="Sample {self.device}", '
                f'DeviceId="{self.device}", Version="1", Token="{self.token}"')
        req = urllib.request.Request(
            URL + path, data=None if data is None else json.dumps(data).encode(),
            headers={"Authorization": auth, "Content-Type": "application/json", **(headers or {})},
            method=method,
        )
        return urllib.request.urlopen(req, timeout=30)

    def call(self, path, data=None, method=None):
        with self.open(path, data, method) as response:
            body = response.read()
            return json.loads(body) if body else None

    def login(self, user="testadmin"):
        self.token = ""
        result = self.call("/Users/AuthenticateByName", {"Username": user, "Pw": PASSWORD})
        self.token = result["AccessToken"]

    def row(self, period="1"):
        rows = self.call(API + "Report?range=" + period)["Devices"]
        return next(row for row in rows if row["Id"] == self.device)

    def check_bytes(self, expected):
        for _ in range(20):
            value = self.row()["Media"]
            if value == expected:
                return
            time.sleep(.05)
        raise AssertionError((value, expected))


@contextmanager
def server(work):
    args = [str(SERVER), "--ffmpeg", str(FFMPEG), "--webdir", str(WEB)]
    for arg in ["data", "cache", "config", "log"]:
        args.extend(["--" + arg + "dir", str(work / arg)])
    env = {k: v for k, v in os.environ.items() if not k.startswith("JELLYFIN_")}
    env.update(HOME=str(work), XDG_DATA_HOME=str(work), XDG_CONFIG_HOME=str(work),
               XDG_CACHE_HOME=str(work), TMPDIR=str(work))
    with (work / "server.log").open("w") as log:
        proc = subprocess.Popen(args, cwd=work, stdout=log, stderr=log, env=env)
        try:
            for _ in range(240):
                if proc.poll() is not None:
                    raise RuntimeError("Server exited during startup")
                try:
                    if urllib.request.urlopen(URL + "/health", timeout=.5).read() == b"Healthy":
                        break
                except OSError:
                    pass
                time.sleep(.25)
            else:
                raise RuntimeError("Server startup timeout")
            yield
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=12)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()


def prepare(work):
    version = CATALOG["versions"][0]
    package = ROOT / "packages" / version["sourceUrl"].split("/")[-1]
    assert hashlib.md5(package.read_bytes(), usedforsecurity=False).hexdigest() == version["checksum"]
    directory = work / "data/plugins" / (CATALOG["name"] + "_" + version["version"])
    with zipfile.ZipFile(package) as archive:
        metadata = json.loads(archive.read("meta.json"))
        assert metadata["guid"] == CATALOG["guid"] and metadata["version"] == version["version"]
        icon = metadata["imagePath"]
        assert CATALOG["imageUrl"].endswith("/assets/" + icon)
        assert set(archive.namelist()) == {"meta.json", icon, *metadata["assemblies"]}
        assert archive.read(icon) == (ROOT / "assets" / icon).read_bytes()
        archive.extractall(directory)
    series = work / "shows" / "Sample Show (2025)" / "Season 01"
    series.mkdir(parents=True)
    first = series / "Sample Show S01E01.mp4"
    subprocess.run([str(FFMPEG), "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=384x216:rate=25",
                    "-t", "30", "-c:v", "libx264", "-preset", "ultrafast", "-movflags", "+faststart",
                    str(first)], check=True)
    with first.open("ab") as video:
        video.truncate(SIZE)
    (series / "Sample Show S01E02.mp4").hardlink_to(first)


def library(work, client):
    client.call("/Startup/User")
    client.call("/Startup/User", {"Name": "testadmin", "Password": PASSWORD})
    client.call("/Startup/Complete", method="POST")
    client.login()
    query = urlencode(dict(name="Shows", collectionType="tvshows", refreshLibrary="true", paths=work / "shows"))
    client.call("/Library/VirtualFolders?" + query, {})
    for i in range(100):
        if i in (8, 40):
            client.call("/Library/Refresh", method="POST")
        items = client.call("/Items?Recursive=true&IncludeItemTypes=Episode&Fields=Path")["Items"]
        if len(items) == 2:
            return [entry["Id"] for entry in sorted(items, key=lambda item: item["Path"])]
        time.sleep(.4)
    raise AssertionError("Episode scan failed")


def exercise(work, a, b):
    first, second = library(work, a)
    assert not a.call(API + "Report")["HasResourceMonitor"]
    config = a.call(CONFIG)
    assert config["MaxColumns"] == 4 and not config["ShowSpeed"]
    assert b"DeviceActivityMonitor/Probe.js" not in urllib.request.urlopen(URL + "/web/index.html").read()
    config.update(ShowSpeed=True, ShowSnapshot=True, MaxColumns=6)
    a.call(CONFIG, config)
    assert b"DeviceActivityMonitor/Probe.js" in urllib.request.urlopen(URL + "/web/index.html").read()
    stream = "/Videos/" + first + "/stream.mp4?static=true"
    for offset, amount in ((0, 1_000_000), (31_000_000, 1_200_000), (0, 400_000)):
        with a.open(stream, headers={"Range": f"bytes={offset}-{offset+amount-1}"}) as response:
            assert response.status == 206 and len(response.read()) == amount
    a.check_bytes(2_600_000)
    req = urllib.request.Request(URL + stream + "&ApiKey=" + a.token, headers={"Range": "bytes=100-499"})
    assert len(urllib.request.urlopen(req).read()) == 400
    a.check_bytes(2_600_400)
    parameters = dict(RuntimeTicks=300000000, ActualSegmentLengthTicks=60000000, SegmentLength=6,
                      SegmentContainer="ts", MediaSourceId=first, PlaySessionId=uuid.uuid4().hex,
                      DeviceId=a.device, VideoCodec="h264", AudioCodec="aac")
    segment = len(a.open("/Videos/" + first + "/hls1/main/0.ts?" + urlencode(parameters)).read())
    assert segment > 0
    expected = 2_600_400 + segment
    a.check_bytes(expected)
    print(f"Range, repeat, seek, URL credentials and HLS passed ({segment} segment bytes)")

    for duration in (100, 200):
        play = dict(ItemId=first, PlaySessionId=uuid.uuid4().hex, PlayMethod="DirectPlay", PositionTicks=0)
        a.call("/Sessions/Playing", play)
        time.sleep(.5)
        assert a.row()["Playing"]
        with a.open(API + "Sample", method="POST") as sample:
            ticket = sample.headers["X-Activity-Test"]
            assert "no-store" in sample.headers["Cache-Control"]
            assert len(sample.read()) == 1_000_000
        assert a.open(API + "Sample", method="POST").status == 204
        a.call(API + f"Result?id={ticket}&milliseconds={duration}", method="POST")
        a.call("/Sessions/Playing/Stopped", play)
        time.sleep(.2)
    assert a.row()["Speed"] == 60 and a.row()["Other"] >= 2_000_000
    a.check_bytes(expected)
    with a.open("/Videos/" + second + "/stream.mp4?static=true") as response:
        assert len(response.read(1_000_000)) == 1_000_000
    time.sleep(.7)
    history = {r["Item"]: r for r in a.call(API + "Report?deviceId=alpha")}
    assert history[first]["Bytes"] == expected and len(history[first]["Plays"]) == 2
    partial = history[second]["Bytes"]
    assert 0 < partial < SIZE and a.row()["Media"] == partial + expected
    print(f"Two episode totals, speed average and interruption passed ({partial} server bytes)")

    b.login()
    with b.open("/Items/" + first + "/Download") as response:
        count = 0
        while chunk := response.read(65536):
            count += len(chunk)
        assert count == SIZE
    b.check_bytes(SIZE)
    assert len(b.call(API + "Report")["Devices"]) == 2
    assert b.row()["ConnectionType"] == "Local Network"
    assert "127.0.0.1" in b.call(API + "Addresses?deviceId=alpha")
    text = b.open(API + "Export?range=all").read().decode("utf-8-sig")
    rows = list(csv.DictReader(io.StringIO(text)))
    assert sum(int(row["Bytes"]) for row in rows if row["Device ID"] == "beta" and row["Type"] == "media") == SIZE
    config["Enabled"] = False
    b.call(CONFIG, config)
    before = b.row()["Total"]
    b.open(stream, headers={"Range": "bytes=1-1000"}).read()
    assert b.row()["Total"] == before
    config["Enabled"] = True
    b.call(CONFIG, config)
    b.call("/Users/New", dict(Name="viewer", Password=PASSWORD))
    viewer = Client("viewer")
    viewer.login("viewer")
    for path in ("Report", "Addresses?deviceId=alpha", "Export", "Clear"):
        try:
            viewer.open(API + path, method="POST" if path == "Clear" else "GET")
        except urllib.error.HTTPError as error:
            assert error.code == 403
        else:
            raise AssertionError("Non-admin request allowed")
    print("Separate device download, CSV, disable switch and admin checks passed")


def run(work):
    prepare(work)
    a, b = Client("alpha"), Client("beta")
    with server(work):
        exercise(work, a, b)
    yesterday = (date.today() - timedelta(days=1)).isoformat()
    addresses = {
        "100.63.255.255": "Direct", "100.64.0.0": "Tailscale",
        "100.127.255.255": "Tailscale", "100.128.0.0": "Direct",
        "::ffff:100.72.1.2": "Tailscale", "[fd7a:115c:a1e0::4]:1234": "Tailscale",
        "fd7a:115c:a1e1::4": "Local Network", "fe80::1": "Local Network",
        "192.168.1.2:1234": "Local Network", "10.10.1.1": "Local Network",
        "172.31.0.1": "Local Network", "172.32.0.1": "Direct",
        "2001:db8::1": "Direct", "": "Unknown", "invalid": "Unknown",
    }
    with sqlite3.connect(work / "data/data/device-activity-monitor.db") as database:
        database.execute("UPDATE activity SET day=? WHERE device='alpha'", (yesterday,))
        for i, ip in enumerate(addresses):
            database.execute("""
                INSERT INTO activity(day,device,name,account,client,ip,kind,item,play,title,first,last,bytes,requested)
                VALUES(?,?,'Example','','',?,'other','','','',1,1,0,0)
                """, (yesterday, f"sample-{i}", ip))
    with server(work):
        b.login()
        devices = {row["Id"]: row["ConnectionType"] for row in b.call(API + "Report?range=3")["Devices"]}
        export = b.open(API + "Export?range=3").read().decode("utf-8-sig")
        exported = {r["Device ID"]: r["Connection Type"] for r in csv.DictReader(io.StringIO(export))}
        for i, expected in enumerate(addresses.values()):
            assert devices[f"sample-{i}"] == exported[f"sample-{i}"] == expected
        print("IPv4, IPv6, mapped addresses, missing IPs and CSV classifications passed")
        b.check_bytes(SIZE)
        assert not b.call(API + "Report?deviceId=alpha")
        assert len(b.call(API + "Report?range=3&deviceId=alpha")) == 2
        b.call(API + "Clear", method="POST")
        assert b.call(API + "Report?range=all")["Devices"] == []
    print("Restart, date filtering and clear passed")


if __name__ == "__main__":
    if {name for _, name in socket.if_nameindex()} != {"lo"}:
        raise SystemExit("Run in a fresh network namespace with only loopback. See README.")
    with socket.socket() as check:
        check.bind(("127.0.0.1", 8096))
    with tempfile.TemporaryDirectory(prefix="device-monitor-test-") as directory:
        run(Path(directory))
