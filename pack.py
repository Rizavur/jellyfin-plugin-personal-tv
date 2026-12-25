#!/usr/bin/env python3
"""Makes the zip that Jellyfin installs, and the manifest that tells it where to find that."""

import hashlib
import json
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parent
PLUGIN = {
    "guid": "7c0b7f0e-4a55-4f0a-9d55-3f1b1f6d2a41",
    "name": "Personal TV",
    "overview": "Live TV, films and shows from Xtream providers, with a login for each person",
    "description": "Each login belongs to the people who may watch with it. Everyone else sees nothing of it.",
    "owner": "Rizavur",
    "category": "LiveTV",
}
JELLYFIN = "12.4.0.0"


def main(build: Path, address: str) -> None:
    project = ElementTree.parse(ROOT / "src/PersonalTv/PersonalTv.csproj")
    version = project.findtext(".//Version") + ".0"
    now = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    dist = ROOT / "dist"
    dist.mkdir(exist_ok=True)

    archive = dist / f"personal-tv_{version}.zip"
    about = PLUGIN | {"version": version, "targetAbi": JELLYFIN, "timestamp": now, "status": "Active", "autoUpdate": True}
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as file:
        file.write(build / "PersonalTv.dll", "PersonalTv.dll")
        file.writestr("meta.json", json.dumps(about, indent=2))

    # Jellyfin keeps offering the versions before this one, so they stay in the list.
    manifest = dist / "manifest.json"
    earlier = json.loads(manifest.read_text())[0]["versions"] if manifest.exists() else []
    this = {
        "version": version,
        "changelog": project.findtext(".//PackageReleaseNotes") or "",
        "targetAbi": JELLYFIN,
        "sourceUrl": f"{address.rstrip('/')}/{archive.name}",
        # Jellyfin asks for this one, which is why it is not a better one.
        "checksum": hashlib.md5(archive.read_bytes()).hexdigest(),
        "timestamp": now,
    }
    versions = [this] + [other for other in earlier if other["version"] != version]
    manifest.write_text(json.dumps([PLUGIN | {"versions": versions}], indent=2) + "\n")
    print(archive.relative_to(ROOT), manifest.relative_to(ROOT))


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("How to use it: pack.py <folder with the built plugin> <address where the zip will be>")
    main(Path(sys.argv[1]), sys.argv[2])
