#!/usr/bin/env python3
"""Adds a release to manifest.json, the plugin repository file Jellyfin reads.
Usage: update-manifest.py manifest.json <plugin zip> <download url> <version, e.g. 0.2.0>"""
import datetime, hashlib, json, os, re, sys

manifest_path, zip_path, url, version = sys.argv[1:5]
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
plugin_cs = open(os.path.join(root, "server/Jellyfin.Plugin.DvdMenus/Plugin.cs")).read()
csproj = open(os.path.join(root, "server/Jellyfin.Plugin.DvdMenus/Jellyfin.Plugin.DvdMenus.csproj")).read()
guid = re.search(r'Guid\.Parse\("([0-9a-f-]+)"\)', plugin_cs).group(1)
jellyfin = re.search(r'Include="Jellyfin\.Controller" Version="([0-9.]+)"', csproj).group(1)

if os.path.exists(manifest_path):
    manifest = json.load(open(manifest_path))
else:
    manifest = [{
        "guid": guid,
        "name": "DVD Menus",
        "description": "Play DVD images and VIDEO_TS folders with their original menus.",
        "overview": "Intros, animated menus, scene selection and extras, in the web client and the phone apps.",
        "owner": "watswat5",
        "category": "General",
        "imageUrl": "https://raw.githubusercontent.com/watswat5/Jellyfin-DVD/main/docs/img/icon.png",
        "versions": [],
    }]

entry = manifest[0]
full_version = version + ".0" * (3 - version.count("."))
entry["versions"] = [v for v in entry["versions"] if v["version"] != full_version]
entry["versions"].insert(0, {
    "version": full_version,
    "changelog": f"https://github.com/watswat5/Jellyfin-DVD/releases/tag/v{version}",
    "targetAbi": jellyfin + ".0",
    "sourceUrl": url,
    "checksum": hashlib.md5(open(zip_path, "rb").read()).hexdigest(),
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
})
with open(manifest_path, "w") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")
print(f"{manifest_path}: {entry['name']} {full_version} -> {url}")
