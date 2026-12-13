"""Update the amalgamation from an explicitly verified upstream release."""
import hashlib
import io
import pathlib
import re
import sys
import urllib.request
import zipfile

if len(sys.argv) != 4:
    sys.exit("usage: update.py VERSION YEAR ARCHIVE_SHA3")
version, year, expected = sys.argv[1:]
if not re.fullmatch(r"\d+\.\d+\.\d+", version) or not re.fullmatch(r"\d{4}", year) or not re.fullmatch(r"[0-9a-f]{64}", expected):
    sys.exit("invalid version, year, or SHA3-256")
major, minor, patch = map(int, version.split("."))
number = major * 1000000 + minor * 10000 + patch * 100
archive = f"sqlite-amalgamation-{number}.zip"
url = f"https://www.sqlite.org/{year}/{archive}"
with urllib.request.urlopen(url) as response:
    data = response.read()
if hashlib.sha3_256(data).hexdigest() != expected:
    sys.exit("archive SHA3-256 mismatch")
with zipfile.ZipFile(io.BytesIO(data)) as source:
    files = {name: source.read(f"sqlite-amalgamation-{number}/{name}") for name in ("sqlite3.c", "sqlite3.h")}
if f'#define SQLITE_VERSION        "{version}"'.encode() not in files["sqlite3.h"]:
    sys.exit("header version mismatch")
root = pathlib.Path(__file__).resolve().parent
for name, content in files.items():
    (root / name).write_bytes(content)
hashes = "\n".join(f"{hashlib.sha3_256(content).hexdigest()}  {name}" for name, content in files.items())
(root / "README.md").write_text(
    f"SQLite {version} amalgamation, public domain: https://www.sqlite.org/copyright.html\n\n"
    f"Source: {url}\n\nSHA3-256:\n\n```\n{expected}  {archive}\n{hashes}\n```\n\n"
    "Run `python third_party/sqlite/update.py VERSION YEAR ARCHIVE_SHA3` to update from\n"
    "an independently verified upstream checksum. Review the resulting source and hashes.\n", encoding="utf-8")
