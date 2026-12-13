"""Download the pinned official SQLite amalgamation and verify its upstream SHA3-256."""
import hashlib
import pathlib
import urllib.request
import zipfile

url = "https://www.sqlite.org/2026/sqlite-amalgamation-3550000.zip"
expected = "d1ae05ff834bde94ce8d795034d3727ea12fae09711b96703539ba580b824214"
archive = pathlib.Path("sqlite-amalgamation.zip")
urllib.request.urlretrieve(url, archive)
actual = hashlib.sha3_256(archive.read_bytes()).hexdigest()
if actual != expected:
    raise SystemExit(f"SQLite checksum mismatch: {actual}")
with zipfile.ZipFile(archive) as source:
    data = source.read("sqlite-amalgamation-3550000/sqlite3.c")
pathlib.Path("sqlite-source").mkdir(exist_ok=True)
pathlib.Path("sqlite-source/sqlite3.c").write_bytes(data)
print("SQLite 3.55.0 SHA3-256 verified")
