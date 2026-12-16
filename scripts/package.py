"""Build a new catalog version with the .NET 10 SDK."""
import argparse
import hashlib
import json
import subprocess
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--repack', action='store_true',
                    help='Rebuild the current version for fresh installs with a unique ZIP URL.')
parser.add_argument('--changelog', help='Release notes to display in Jellyfin')
args = parser.parse_args()

root = Path(__file__).resolve().parents[1]
project = root / 'src' / 'Jellyfin.Plugin.DeviceActivityMonitor.csproj'
version = ET.parse(project).findtext('./PropertyGroup/Version')
manifest = root / 'manifest.json'
catalog = json.loads(manifest.read_text(encoding='utf-8'))
plugin, = catalog
versions = plugin['versions']
previous = {}
if args.repack:
    if not versions or versions[0]['version'] != version:
        raise SystemExit('Only the current catalog version can be repacked.')
    previous = versions.pop(0)
if any(tuple(map(int, version.split('.'))) <= tuple(map(int, v['version'].split('.'))) for v in versions):
    raise SystemExit('Bump the project version before packaging a new release.')
dll = project.stem + '.dll'
archive = root / 'packages' / f'{project.stem}_{version}.zip'
archive.parent.mkdir(exist_ok=True)
metadata = {k: v for k, v in plugin.items() if k != 'versions'}
icon = root / 'assets' / metadata.pop('imageUrl').rsplit('/', 1)[-1]
metadata.update(imagePath=icon.name, version=version, targetAbi='12.4.0.0', assemblies=[dll], status='Active')
with TemporaryDirectory(dir=root) as temp:
    stage = Path(temp)
    subprocess.run(['dotnet', 'build', str(project), '-c', 'Release', '-o', temp], check=True)
    built = stage / archive.name
    with ZipFile(built, 'w', ZIP_DEFLATED) as package:
        package.write(stage / dll, dll)
        package.write(icon, icon.name)
        package.writestr('meta.json', json.dumps(metadata, indent=2))
    checksum = hashlib.md5(built.read_bytes(), usedforsecurity=False).hexdigest()
    if args.repack:
        archive = archive.with_name(f'{archive.stem}-{checksum[:12]}.zip')
    versions.insert(0, dict(previous, version=version, targetAbi=metadata['targetAbi'],
        sourceUrl='https://raw.githubusercontent.com/RI-Rafi/jellyfin_device_activity_monitor/main/packages/' + archive.name,
        checksum=checksum,
        timestamp=datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')))
    if args.changelog:
        versions[0]['changelog'] = args.changelog
    staged_manifest = stage / manifest.name
    staged_manifest.write_text(json.dumps(catalog, indent=2) + '\n', encoding='utf-8')
    archive.hardlink_to(built)
    try:
        staged_manifest.replace(manifest)
    except OSError:
        archive.unlink()
        raise
