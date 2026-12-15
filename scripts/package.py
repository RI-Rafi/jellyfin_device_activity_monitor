"""Build a new catalog version with the .NET 10 SDK."""
import hashlib
import json
import subprocess
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile

root = Path(__file__).resolve().parents[1]
project = root / 'src' / 'Jellyfin.Plugin.DeviceActivityMonitor.csproj'
version = ET.parse(project).findtext('./PropertyGroup/Version')
manifest = root / 'manifest.json'
catalog = json.loads(manifest.read_text(encoding='utf-8'))
plugin, = catalog
versions = plugin['versions']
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
    with ZipFile(stage / archive.name, 'w', ZIP_DEFLATED) as package:
        package.write(stage / dll, dll)
        package.write(icon, icon.name)
        package.writestr('meta.json', json.dumps(metadata, indent=2))
    versions.insert(0, dict(version=version, targetAbi=metadata['targetAbi'],
        sourceUrl='https://raw.githubusercontent.com/RI-Rafi/jellyfin_device_activity_monitor/main/packages/' + archive.name,
        checksum=hashlib.md5((stage / archive.name).read_bytes(), usedforsecurity=False).hexdigest(),
        timestamp=datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')))
    staged_manifest = stage / manifest.name
    staged_manifest.write_text(json.dumps(catalog, indent=2) + '\n', encoding='utf-8')
    archive.hardlink_to(stage / archive.name)
    try:
        staged_manifest.replace(manifest)
    except OSError:
        archive.unlink()
        raise
