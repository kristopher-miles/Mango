"""Refresh the checked-in Webchat codecs. No npm install or package scripts."""
import base64
import gzip
import hashlib
import io
from pathlib import Path
import tarfile
import urllib.request

DEST = Path(__file__).resolve().parents[1] / "src/Mango/wwwroot/webchat/codecs"
PACKAGES = [
    ("fflate", "0.8.4", "31zLjOeUJqsPvFbeH42HtJbWsD1yuoqmx8qkBr34rC7FbWbN8R8wdFydoXLcT2zM+LjOdXZxUQ6e7lcub5vuoQ==",
     {"esm/browser.js": "zip.mjs"}),
    ("pdf-lib", "1.17.1", "V/mpyJAoTsN4cnP31vc0wfNA1+p20evqqnap0KLoRUN0Yk/p3wN52DOEsL4oBFcLdb76hlpKPtzJIgo67j/XLw==",
     {"dist/pdf-lib.esm.min.js": "forms.mjs"}),
    ("pdfjs-dist", "6.5.438", "vg8Pw1x+AFKy4AMDvhuWl5cOYV8d698UoEANoFFhc79hqXDnZQqnOXoxw3HG907WHOg1JYOvLhP756boddFxpA==",
     {"build/pdf.min.mjs": "pdf.mjs", "build/pdf.worker.min.mjs": "pdf.worker.mjs"}),
]

DEST.mkdir(parents=True, exist_ok=True)
notices = []
for name, version, digest, assets in PACKAGES:
    url = f"https://registry.npmjs.org/{name}/-/{name}-{version}.tgz"
    with urllib.request.urlopen(url, timeout=60) as response:
        data = response.read()
    if hashlib.sha512(data).digest() != base64.b64decode(digest):
        raise ValueError(f"Unexpected integrity for {url}")
    with tarfile.open(fileobj=io.BytesIO(data)) as tar:
        license_file = next(p for p in tar.getnames() if p.lower() in ("package/license", "package/license.md"))
        notices.extend([url, tar.extractfile(license_file).read().decode()])
        for source, target in assets.items():
            output = DEST / (target + ".gz")
            payload = tar.extractfile("package/" + source).read()
            output.write_bytes(gzip.compress(payload, compresslevel=9, mtime=0))
            print(output.name, output.stat().st_size)
(DEST / "NOTICE.txt").write_text("\n\n".join(notices), encoding="utf-8", newline="\n")
