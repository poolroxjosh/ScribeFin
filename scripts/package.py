"""Package a Release build and update Jellyfin's plugin repository manifest."""

import hashlib
import json
from datetime import datetime, timezone
from pathlib import Path
from xml.etree import ElementTree
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

root = Path(__file__).resolve().parents[1]
project = ElementTree.parse(root / "src/ScribeFin.csproj")
version = project.findtext(".//Version")
target_framework = project.findtext(".//TargetFramework")
assembly = project.findtext(".//AssemblyName") + ".dll"
server_version = project.find(".//PackageReference[@Include='Jellyfin.Controller']").get("Version")
target_abi = server_version + ".0"
output = root / "packages" / f"scribefin-{version}.zip"
output.parent.mkdir(exist_ok=True)
library = root / "src/bin/Release" / target_framework / assembly
with ZipFile(output, "w") as package:
    package.writestr(ZipInfo(assembly), library.read_bytes(), compress_type=ZIP_DEFLATED)

manifest = root / "manifest.json"
repositories = json.loads(manifest.read_text()) if manifest.exists() else [{
    "guid": "9aa219d2-3579-497c-a7c0-e79b84fbc4f6",
    "name": "ScribeFin",
    "overview": "Write Jellyfin book metadata and primary cover art into EPUB files.",
    "description": "Administrator-controlled metadata and cover synchronization from the Jellyfin Web item menu.",
    "owner": "poolroxjosh",
    "category": "Metadata",
    "versions": [],
}]
entry = {
    "version": version,
    "changelog": "Renamed Bookbind to ScribeFin, closed file handles before replacement, and improved permission errors.",
    "targetAbi": target_abi,
    "sourceUrl": "https://raw.githubusercontent.com/poolroxjosh/ScribeFin/main/"
    + output.relative_to(root).as_posix(),
    "checksum": hashlib.md5(output.read_bytes(), usedforsecurity=False).hexdigest(),
    "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}
versions = repositories[0]["versions"]
previous = next((existing for existing in versions if existing["version"] == version), None)
if previous and previous["checksum"] == entry["checksum"]:
    entry["timestamp"] = previous["timestamp"]
repositories[0]["versions"] = [entry] + [existing for existing in versions if existing["version"] != version]
manifest.write_text(json.dumps(repositories, indent=2) + "\n")
print(output.relative_to(root))
