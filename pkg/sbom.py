#!/usr/bin/env python3
"""Writes the Software Bill of Materials (SBOM) of the built DSF Debian packages, one per architecture,
in CycloneDX 1.7 JSON with the fields BSI TR-03183-2 (version 2.1) requires.

The SBOM lists what the packages deliver, read from the .deb files themselves: each package is an
archive component and each executable file in it a file component with its SHA-512 hash. A file
belongs to the NuGet package, .NET runtime pack or DSF project that the .deps.json files of the
publish assign it to, or to the packaging files in pkg/. The duetwebcontrol package refers to the
SBOM its own DuetWebControl build wrote, which ships on the DSF release beside this one, and the
reprapfirmware dependency to the SBOM of RepRapFirmware; the other Debian dependencies are
identified as external components.

Usage: pkg/sbom.py <directory with the .deb files> [-o <output directory>] [--no-validate]"""

from __future__ import annotations

import argparse
import datetime
import fnmatch
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import uuid
import xml.etree.ElementTree as ElementTree
from collections.abc import Iterator
from dataclasses import dataclass, field
from pathlib import Path, PurePosixPath

CYCLONEDX = '1.7'
ROOT = Path(__file__).resolve().parent.parent
GITHUB = 'https://github.com/Duet3D/DuetSoftwareFramework'
DSF_LICENCE = 'GPL-3.0-only'
DUET3D = {'name': 'Duet3D Ltd', 'url': ['https://www.duet3d.com']}
DEBIAN = {'name': 'Debian', 'url': ['https://www.debian.org']}
MICROSOFT = {'name': 'Microsoft', 'url': ['https://dot.net']}
DWC_SBOM = 'https://github.com/Duet3D/DuetSoftwareFramework/releases/download/v{version}/DuetWebControl-sbom.json'
RRF_SBOM = 'https://github.com/Duet3D/RepRapFirmware/releases/download/{version}/Duet3Firmware-{version}-sbom.json'

# NuGet packages that ship their licence as a file instead of an SPDX expression: the licence of that file
LICENCE_FILES = {'MQTTnet': 'MIT'}


class SbomError(Exception):
    pass


def run(*args: str) -> str:
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout


def sha512(content: bytes) -> str:
    return hashlib.sha512(content).hexdigest()


def spdx(expression: str) -> str:
    """An SPDX expression with the deprecated GNU ids replaced, GPL-3.0 by GPL-3.0-only and GPL-3.0+ by GPL-3.0-or-later"""
    expression = re.sub(r'\b((?:A|L)?GPL-\d\.\d)\+', r'\1-or-later', expression)
    return re.sub(r'\b((?:A|L)?GPL-\d\.\d)(?![\w.+-])', r'\1-only', expression)


def enclosed(expression: str) -> bool:
    """Whether the parenthesis an SPDX expression starts with closes at its end"""
    if not expression.startswith('('):
        return False
    depth = 0
    for i, char in enumerate(expression):
        if char == '(':
            depth += 1
        elif char == ')':
            depth -= 1
            if depth == 0:
                return i == len(expression) - 1
    return False


def and_terms(expression: str) -> list[str]:
    """The top-level AND terms of an SPDX expression"""
    expression = expression.strip()
    if enclosed(expression):
        return and_terms(expression[1:-1])
    terms: list[str] = []
    depth = start = 0
    for i, char in enumerate(expression):
        if char == '(':
            depth += 1
        elif char == ')':
            depth -= 1
        elif depth == 0 and expression.startswith(' AND ', i):
            terms.append(expression[start:i].strip())
            start = i + 5
    return terms + [expression[start:].strip()]


def all_of(expressions: set[str]) -> str:
    terms = {t for e in expressions for t in and_terms(e)}
    return ' AND '.join(f'({t})' if ' ' in t and not enclosed(t) else t for t in sorted(terms))


def licenses(expression: str) -> list[dict[str, object]]:
    """A component's licences as TR-03183-2 maps them to CycloneDX: its distribution licence is the
    concluded one and its original licence, which its creator assigned, the declared one. No licence
    of DSF's components was analysed beyond what their creators declare, so the two are the same."""
    def entry(acknowledgement: str) -> dict[str, object]:
        if re.fullmatch(r'[\w.+-]+', expression):
            return {'license': {'id': expression, 'acknowledgement': acknowledgement}}
        return {'expression': expression, 'acknowledgement': acknowledgement}
    return [entry('concluded'), entry('declared')]


def properties(pairs: list[tuple[str, str]]) -> list[dict[str, str]]:
    return [{'name': name, 'value': value} for name, value in pairs]


def bsi_properties(filename: str, executable: bool, archive: bool) -> list[tuple[str, str]]:
    """The properties TR-03183-2 requires of every file. A .deb is a structured archive, an executable is
    compiled or a script and keeps no record of the components it was made from"""
    return [('bsi:component:filename', filename),
            ('bsi:component:executable', 'executable' if executable else 'non-executable'),
            ('bsi:component:archive', 'archive' if archive else 'no archive'),
            ('bsi:component:structured', 'structured' if archive else 'unstructured')]


def source_reference(path: str, commit: str) -> dict[str, str]:
    return {'type': 'source-distribution', 'url': f'{GITHUB}/tree/{commit}/{path}'.rstrip('/'), 'comment': f'commit {commit}'}


# The packages


@dataclass(frozen=True)
class DebFile:
    path: str  # its install path, or DEBIAN/<name> for a maintainer script
    content: bytes


@dataclass
class Deb:
    path: Path
    fields: dict[str, str]
    files: list[DebFile]

    @property
    def name(self) -> str:
        return self.fields['Package']

    @property
    def version(self) -> str:
        return self.fields['Version']

    @property
    def arch(self) -> str:
        return self.fields['Architecture']

    @property
    def ref(self) -> str:
        return f'deb:{self.name}'


def control_fields(text: str) -> dict[str, str]:
    fields: dict[str, str] = {}
    key = ''
    for line in text.splitlines():
        if line[:1] in (' ', '\t') and key:
            fields[key] += '\n' + line.strip()
        elif ':' in line:
            key, value = line.split(':', 1)
            fields[key] = value.strip()
    return fields


def tar_files(command: list[str], prefix: str) -> list[DebFile]:
    """The regular files of the tar archive a dpkg-deb command writes, with their paths below prefix"""
    with subprocess.Popen(command, stdout=subprocess.PIPE) as process:
        assert process.stdout is not None
        files: list[DebFile] = []
        with tarfile.open(fileobj=process.stdout, mode='r|') as archive:
            for member in archive:
                if member.isfile():
                    reader = archive.extractfile(member)
                    assert reader is not None
                    files.append(DebFile(prefix + member.name.removeprefix('./'), reader.read()))
    if process.returncode != 0:
        raise SbomError(f'{" ".join(command)} failed with exit code {process.returncode}')
    return files


def read_deb(path: Path) -> Deb:
    return Deb(path, control_fields(run('dpkg-deb', '--field', str(path))),
               tar_files(['dpkg-deb', '--fsys-tarfile', str(path)], '/')
               + tar_files(['dpkg-deb', '--ctrl-tarfile', str(path)], 'DEBIAN/'))


@dataclass(frozen=True)
class Requirement:
    """A package of a Depends field with the lowest version it accepts, if it names one"""
    name: str
    minimum: str | None


def depends(deb: Deb) -> list[Requirement]:
    minimums: dict[str, str | None] = {}
    for item in filter(None, (i.strip() for i in deb.fields.get('Depends', '').split(','))):
        match = re.fullmatch(r'([a-z0-9][a-z0-9.+-]*)(?::[a-z0-9-]+)?\s*(?:\(\s*(<<|<=|=|>=|>>)\s*([^\s)]+)\s*\))?', item)
        if not match:
            raise SbomError(f'{deb.path.name}: cannot read the dependency "{item}", alternatives are not supported')
        name, operator, version = match.groups()
        minimums.setdefault(name, None)
        if operator in ('>=', '='):
            minimums[name] = version
    return [Requirement(name, minimum) for name, minimum in minimums.items()]


def copyright_licences(deb: Deb) -> list[tuple[str, str]]:
    """The Files patterns of a package's DEP-5 copyright file with their licences, in file order, as the
    last pattern matching a file decides its licence"""
    path = f'/usr/share/doc/{deb.name}/copyright'
    file = next((f for f in deb.files if f.path == path), None)
    if file is None:
        raise SbomError(f'{deb.path.name} has no {path}')
    patterns: list[tuple[str, str]] = []
    for paragraph in re.split(r'\n\s*\n', file.content.decode()):
        fields = control_fields(paragraph)
        if 'Files' in fields:
            licence = spdx(fields['License'].split('\n')[0].strip())
            patterns += [(pattern, licence) for pattern in fields['Files'].split()]
    return patterns


def executable(file: DebFile) -> bool:
    return file.content.startswith((b'\x7fELF', b'MZ', b'#!')) or file.path.endswith(('.py', '.sh'))


# The libraries of the .NET publishes


@dataclass
class Library:
    """A NuGet package, runtime pack or DSF project of a .deps.json file, by its key name/version"""
    key: str
    kind: str  # package, runtimepack or project
    path: str | None  # its directory in the NuGet package cache
    dependencies: set[str] = field(default_factory=lambda: set[str]())

    @property
    def name(self) -> str:
        return self.key.split('/')[0].removeprefix('runtimepack.')

    @property
    def version(self) -> str:
        return self.key.split('/')[1]


@dataclass
class Publish:
    libraries: dict[str, Library] = field(default_factory=lambda: dict[str, Library]())
    files: dict[str, set[tuple[str, str]]] = field(default_factory=lambda: dict[str, set[tuple[str, str]]]())  # install path: (library key, asset path) it comes from
    runtimes: dict[str, set[str]] = field(default_factory=lambda: dict[str, set[str]]())  # project key: keys of the runtime packs it runs on

    def add(self, deps_path: str, deps: dict[str, object]) -> None:
        directory = str(PurePosixPath(deps_path).parent)
        app = PurePosixPath(deps_path).name.removesuffix('.deps.json')
        runtime_target = deps['runtimeTarget']
        assert isinstance(runtime_target, dict)
        targets = deps['targets']
        assert isinstance(targets, dict)
        target: dict[str, dict[str, dict[str, object]]] = targets[runtime_target['name']]
        libraries: dict[str, dict[str, object]] = deps['libraries']  # type: ignore[assignment]
        packs = {key for key, entry in libraries.items() if entry['type'] == 'runtimepack'}
        for key, entry in target.items():
            info = libraries[key]
            library = self.libraries.setdefault(key, Library(key, str(info['type']), info.get('path')))  # type: ignore[arg-type]
            library.dependencies |= {f'{name}/{version}' for name, version in entry.get('dependencies', {}).items()}
            if entry.get('runtimeTargets'):
                raise SbomError(f'{deps_path}: {key} has runtimeTargets, which a publish for one runtime should not have')
            installed = [(PurePosixPath(asset).name, asset) for group in ('runtime', 'native') for asset in entry.get(group, {})]
            installed += [(f'{resource["locale"]}/{PurePosixPath(asset).name}', asset)  # type: ignore[index]
                          for asset, resource in entry.get('resources', {}).items()]
            if library.kind == 'project' and library.name == app:
                installed.append((app, app))
                self.runtimes.setdefault(key, set()).update(packs)
            for name, asset in installed:
                self.files.setdefault(f'{directory}/{name}', set()).add((key, asset))

    def library_of(self, file: DebFile) -> Library | None:
        """The library a file of a package comes from. All publishes of a package set install into the same
        directory, so the last one to write a file that two of them have decides whose copy is delivered:
        then the copy in the NuGet cache with the same content tells."""
        candidates = self.files.get(file.path, set())
        if len({key for key, _ in candidates}) > 1:
            digest = sha512(file.content)
            candidates = {(key, asset) for key, asset in candidates
                          if any(sha512(p.read_bytes()) == digest for p in cached_assets(self.libraries[key], asset))}
            if len({key for key, _ in candidates}) != 1:
                raise SbomError(f'{file.path} is in several publishes and matches the content of none or more than one of them')
        return self.libraries[next(iter(candidates))[0]] if candidates else None


def cached_assets(library: Library, asset: str) -> list[Path]:
    """The files in the NuGet cache an asset of a .deps.json can have been copied from"""
    if library.kind == 'project':
        return []
    directory = nuget_cache() / (library.path or f'{library.name.lower()}/{library.version}')
    if library.kind == 'package':
        return [directory / asset]
    return list(directory.rglob(PurePosixPath(asset).name))


def nuget_cache() -> Path:
    return Path(os.environ.get('NUGET_PACKAGES', Path.home() / '.nuget' / 'packages'))


def nuspec(library: Library) -> dict[str, ElementTree.Element]:
    """The metadata elements of a NuGet package's .nuspec in the package cache, by local name"""
    directory = nuget_cache() / (library.path or f'{library.name.lower()}/{library.version}')
    specs = list(directory.glob('*.nuspec'))
    if not specs:
        raise SbomError(f'{library.key} has no .nuspec in {directory}: run this on the machine that built the packages')
    metadata = next(e for e in ElementTree.parse(specs[0]).getroot() if e.tag.endswith('metadata'))
    return {e.tag.split('}')[-1]: e for e in metadata}


def package_component(library: Library) -> dict[str, object]:
    spec = nuspec(library)
    name, version = spec['id'].text or library.name, spec['version'].text or library.version
    licence = spec.get('license')
    if licence is not None and licence.get('type') == 'expression' and licence.text:
        expression = spdx(licence.text)
    elif name in LICENCE_FILES:
        expression = LICENCE_FILES[name]
    else:
        raise SbomError(f'{name} {version} has no SPDX licence expression: add the licence of its licence file to LICENCE_FILES')
    repository = spec.get('repository')
    repository_url = repository.get('url', '').removesuffix('.git') if repository is not None else ''
    project_url = spec['projectUrl'].text if 'projectUrl' in spec else None
    authors = spec['authors'].text if 'authors' in spec else name
    creator = {'name': authors, 'url': [project_url or repository_url or f'https://www.nuget.org/packages/{name}']}
    references: list[dict[str, str]] = []
    if project_url:
        references.append({'type': 'website', 'url': project_url})
    if repository_url:
        references.append({'type': 'vcs', 'url': repository_url})
        if repository is not None and repository.get('commit') and repository_url.startswith('https://github.com/'):
            commit = repository.get('commit', '')
            references.append({'type': 'source-distribution', 'url': f'{repository_url}/tree/{commit}', 'comment': f'commit {commit}'})
    references.append({'type': 'distribution', 'url': f'https://api.nuget.org/v3-flatcontainer/{name.lower()}/{version.lower()}/{name.lower()}.{version.lower()}.nupkg'})
    purl = f'pkg:nuget/{name}@{version}'
    return {
        'type': 'framework' if library.kind == 'runtimepack' else 'library',
        'bom-ref': purl,
        'supplier': creator,
        'manufacturer': creator,
        'name': name,
        'version': version,
        'licenses': licenses(expression),
        'purl': purl,
        'externalReferences': references,
        'properties': properties([('duet3d:sbom:kind', library.kind)]),
    }


def project_licence(name: str) -> str:
    project = ROOT / 'src' / name / f'{name}.csproj'
    if not project.exists():
        raise SbomError(f'{name} is a project of a .deps.json file but {project} does not exist')
    expression = ElementTree.parse(project).getroot().findtext('.//PackageLicenseExpression')
    return spdx(expression) if expression else DSF_LICENCE


def project_component(library: Library, commit: str, executable: bool) -> dict[str, object]:
    return {
        'type': 'application' if executable else 'library',
        'bom-ref': f'project:{library.name}',
        'supplier': DUET3D,
        'manufacturer': DUET3D,
        'name': library.name,
        'version': library.version,
        'licenses': licenses(project_licence(library.name)),
        'purl': f'pkg:github/duet3d/duetsoftwareframework@{commit}#src/{library.name}',
        'externalReferences': [{'type': 'vcs', 'url': GITHUB}, source_reference(f'src/{library.name}', commit)],
        'properties': properties([('duet3d:sbom:kind', 'project')]),
    }


# The SBOM


@dataclass
class Sbom:
    arch: str
    debs: list[Deb]
    version: str
    commit: str
    components: dict[str, dict[str, object]] = field(default_factory=lambda: dict[str, dict[str, object]]())
    dependencies: dict[str, set[str]] = field(default_factory=lambda: dict[str, set[str]]())
    external: set[str] = field(default_factory=lambda: set[str]())  # refs whose dependencies this SBOM does not enumerate

    def add(self, component: dict[str, object], depends_on: set[str] | None = None, external: bool = False) -> str:
        ref = str(component['bom-ref'])
        if self.components.setdefault(ref, component) != component:
            raise SbomError(f'{ref} stands for two different components')
        self.dependencies.setdefault(ref, set()).update(depends_on or set())
        if external:
            self.external.add(ref)
        return ref


def publishes(debs: list[Deb]) -> Publish:
    publish = Publish()
    for deb in debs:
        for file in deb.files:
            if file.path.endswith('.deps.json'):
                publish.add(file.path, json.loads(file.content))
    return publish


def file_component(deb: Deb, file: DebFile, version: str, creator: dict[str, object], licence: str,
                   extra: list[dict[str, str]]) -> dict[str, object]:
    filename = PurePosixPath(file.path).name
    hashes = [{'alg': 'SHA-512', 'content': sha512(file.content)}]
    return {
        'type': 'library' if filename.endswith(('.dll', '.so')) or '.so.' in filename else 'application',
        'bom-ref': f'{deb.name}:{file.path}',
        'supplier': creator,
        'manufacturer': creator,
        'name': filename,
        'version': version,
        'licenses': licenses(licence),
        'hashes': hashes,
        # TR-03183-2 looks for the hash of the deployable component on its distribution reference
        'externalReferences': [{'type': 'distribution', 'url': f'{deb.path.name}#{file.path}', 'hashes': hashes}] + extra,
        'properties': properties(bsi_properties(filename, True, False) + [('duet3d:sbom:kind', 'file'), ('duet3d:sbom:path', file.path)]),
    }


def packaging_file(deb: Deb, file: DebFile) -> Path | None:
    """The file of pkg/ a file of a package was copied from"""
    name = deb.name
    candidates = ([ROOT / 'pkg' / 'deb' / name / file.path] if file.path.startswith('DEBIAN/')
                  else [ROOT / 'pkg' / 'common' / name / file.path.lstrip('/'), ROOT / 'pkg' / 'deb' / name / file.path.lstrip('/')])
    return next((c for c in candidates if c.is_file()), None)


def generate(sbom: Sbom) -> dict[str, object]:
    publish = publishes(sbom.debs)
    names = {deb.name: deb for deb in sbom.debs}
    library_refs: dict[str, str] = {}
    library_files: dict[str, set[str]] = {}

    mismatches: list[str] = []
    for deb in sbom.debs:
        contained: set[str] = set()
        licences = {DSF_LICENCE}
        stated = copyright_licences(deb)
        for file in deb.files:
            if not executable(file):
                continue
            if library := publish.library_of(file):
                if library.kind == 'project':
                    component = project_component(library, sbom.commit, library.key in publish.runtimes)
                else:
                    component = package_component(library)
                library_refs[library.key] = str(component['bom-ref'])
                library_files.setdefault(library.key, set())
                sbom.add(component)
                licence = component_licence(component)
                file_ref = sbom.add(file_component(deb, file, library.version, component['manufacturer'], licence, []))  # type: ignore[arg-type]
                library_files[library.key].add(file_ref)
            elif source := packaging_file(deb, file):
                path = str(source.relative_to(ROOT))
                licence = DSF_LICENCE
                file_ref = sbom.add(file_component(deb, file, deb.version, DUET3D, licence, [source_reference(path, sbom.commit)]))
            else:
                raise SbomError(f'{deb.path.name}: no .deps.json and no file of pkg/ accounts for the executable {file.path}')
            contained.add(file_ref)
            licences.add(licence)
            if not file.path.startswith('DEBIAN/'):
                declared = next((l for p, l in reversed(stated) if fnmatch.fnmatch(file.path.lstrip('/'), p)), None)
                if declared != licence:
                    mismatches.append(f'{deb.path.name}: {file.path} is {licence}, its copyright file says {declared or "nothing"}')

        for requirement in depends(deb):
            if requirement.name in names:
                contained.add(names[requirement.name].ref)
            elif requirement.name == 'reprapfirmware':
                contained.add(sbom.add(external_component(requirement, sbom.version, DUET3D, 'duet3d', RRF_SBOM.format(version=sbom.version)), external=True))
            elif requirement.name.startswith('duet'):
                raise SbomError(f'{deb.path.name} depends on {requirement.name}, which was not built')
            elif requirement.minimum is None:
                raise SbomError(f'{deb.path.name} depends on {requirement.name} without a minimum version, which TR-03183-2 needs as its version')
            else:
                contained.add(sbom.add(external_component(requirement, requirement.minimum, DEBIAN, 'debian', None), external=True))

        if deb.name == 'duetwebcontrol':
            contained.add(sbom.add(webcontrol_component(deb, sbom.version), external=True))

        sbom.add(deb_component(deb, all_of(licences)), contained)
    if mismatches:
        raise SbomError('the copyright files of the packages do not match the licences of their files, update pkg/deb/copyright:\n  '
                        + '\n  '.join(mismatches[:30]) + (f'\n  and {len(mismatches) - 30} more' if len(mismatches) > 30 else ''))

    for key, ref in library_refs.items():
        library = publish.libraries[key]
        sbom.dependencies[ref] |= library_files[key]
        sbom.dependencies[ref] |= {library_refs[k] for k in library.dependencies if k in library_refs}
        sbom.dependencies[ref] |= {library_refs[k] for k in publish.runtimes.get(key, set()) if k in library_refs}

    primary = product_component(sbom)
    sbom.dependencies[str(primary['bom-ref'])] = {deb.ref for deb in sbom.debs}
    epoch = os.environ.get('SOURCE_DATE_EPOCH')
    timestamp = (datetime.datetime.fromtimestamp(int(epoch), datetime.timezone.utc) if epoch
                 else datetime.datetime.now(datetime.timezone.utc)).strftime('%Y-%m-%dT%H:%M:%SZ')
    refs = sorted(sbom.dependencies)
    bom: dict[str, object] = {
        '$schema': f'http://cyclonedx.org/schema/bom-{CYCLONEDX}.schema.json',
        'bomFormat': 'CycloneDX',
        'specVersion': CYCLONEDX,
        'version': 1,
        'metadata': {
            'timestamp': timestamp,
            'lifecycles': [{'phase': 'build'}],
            'tools': {'components': [
                {'type': 'application', 'name': 'DuetSoftwareFramework pkg/sbom.py', 'supplier': DUET3D, 'version': sbom.version},
                {'type': 'application', 'name': '.NET SDK', 'supplier': MICROSOFT, 'version': run('dotnet', '--version').strip()},
            ]},
            'manufacturer': DUET3D,
            'supplier': DUET3D,
            'component': primary,
        },
        'components': [sbom.components[ref] for ref in sorted(sbom.components)],
        'dependencies': [{'ref': ref, 'dependsOn': sorted(sbom.dependencies[ref])} for ref in refs],
        # Every executable file of the packages belongs to a component, so the dependencies are complete
        # except for those of the components other SBOMs or the Debian archive describe
        'compositions': [{'aggregate': 'complete', 'dependencies': [r for r in refs if r not in sbom.external]},
                         {'aggregate': 'unknown', 'dependencies': sorted(sbom.external)}],
    }
    content = json.dumps(bom, sort_keys=True).encode()
    return ({'$schema': bom.pop('$schema'), 'bomFormat': bom.pop('bomFormat'), 'specVersion': bom.pop('specVersion'),
             'serialNumber': f'urn:uuid:{uuid.uuid5(uuid.NAMESPACE_URL, hashlib.sha256(content).hexdigest())}'} | bom)


def component_licence(component: dict[str, object]) -> str:
    entry = component['licenses'][0]  # type: ignore[index]
    return entry['license']['id'] if 'license' in entry else entry['expression']  # type: ignore[index]


def deb_component(deb: Deb, licence: str) -> dict[str, object]:
    content = deb.path.read_bytes()
    hashes = [{'alg': 'SHA-512', 'content': sha512(content)}]
    return {
        'type': 'application',
        'bom-ref': deb.ref,
        'supplier': DUET3D,
        'manufacturer': DUET3D,
        'name': deb.name,
        'version': deb.version,
        'description': deb.fields.get('Description', '').split('\n')[0],
        'licenses': licenses(licence),
        'hashes': hashes,
        'purl': f'pkg:deb/duet3d/{deb.name}@{deb.version}?arch={deb.arch}',
        # Where the package will be published is not known when it is built, so the URL is its name
        'externalReferences': [{'type': 'distribution', 'url': deb.path.name, 'hashes': hashes}],
        'properties': properties(bsi_properties(deb.path.name, False, True) + [('duet3d:sbom:kind', 'deb')]),
    }


def external_component(requirement: Requirement, version: str, creator: dict[str, object], namespace: str, bom: str | None) -> dict[str, object]:
    """A dependency the environment provides: TR-03183-2 needs it identified but not described, with the
    minimum version it requires as its version"""
    component: dict[str, object] = {
        'type': 'library' if requirement.name.startswith('lib') else 'application',
        'bom-ref': f'{namespace}:{requirement.name}',
        'supplier': creator,
        'manufacturer': creator,
        'name': requirement.name,
        'version': version,
        'isExternal': True,
        'purl': f'pkg:deb/{namespace}/{requirement.name}',
        'properties': properties([('duet3d:sbom:kind', 'external')]),
    }
    if bom:
        component['externalReferences'] = [{'type': 'bom', 'url': bom}]
    return component


def webcontrol_component(deb: Deb, dsf_version: str) -> dict[str, object]:
    """DuetWebControl in the duetwebcontrol package, which the SBOM of the same build describes"""
    version = deb.version.replace('~', '-')
    return {
        'type': 'application',
        'bom-ref': 'DuetWebControl',
        'supplier': DUET3D,
        'manufacturer': DUET3D,
        'name': 'DuetWebControl',
        'version': version,
        'externalReferences': [{'type': 'bom', 'url': DWC_SBOM.format(version=dsf_version)}],
        'properties': properties([('duet3d:sbom:kind', 'referenced')]),
    }


def product_component(sbom: Sbom) -> dict[str, object]:
    return {
        'type': 'application',
        'bom-ref': 'DuetSoftwareFramework',
        'supplier': DUET3D,
        'manufacturer': DUET3D,
        'name': 'DuetSoftwareFramework',
        'version': sbom.version,
        'description': f'DuetSoftwareFramework Debian packages for {sbom.arch}',
        'licenses': licenses(DSF_LICENCE),
        'purl': f'pkg:github/duet3d/duetsoftwareframework@{sbom.commit}',
        'externalReferences': [{'type': 'website', 'url': 'https://www.duet3d.com'}, {'type': 'vcs', 'url': GITHUB},
                               source_reference('', sbom.commit)],
        'properties': properties([('duet3d:sbom:kind', 'product'), ('duet3d:sbom:arch', sbom.arch),
                                  ('duet3d:sbom:commit', sbom.commit)]),
    }


# Checks


BSI_VALUES = {'bsi:component:executable': {'executable', 'non-executable'},
              'bsi:component:archive': {'archive', 'no archive'},
              'bsi:component:structured': {'structured', 'unstructured'}}


def tr03183_check(bom: dict[str, object]) -> list[str]:
    """Errors for the fields BSI TR-03183-2 (version 2.1) requires, which the CycloneDX schema leaves
    optional. Files and packages are fully described; projects, NuGet packages and runtime packs are
    logical components, which need no filename, hash or file properties; external and referenced
    components only need to be identified."""
    errors: list[str] = []
    metadata: dict[str, object] = bom['metadata']  # type: ignore[assignment]
    components: list[dict[str, object]] = [metadata['component']] + bom['components']  # type: ignore[operator]

    def has_contact(entity: object) -> bool:
        e: dict[str, object] = entity or {}  # type: ignore[assignment]
        return bool(e.get('url')) or any(c.get('email') for c in e.get('contact', []))  # type: ignore[union-attr, attr-defined]

    if not metadata.get('timestamp'):
        errors.append('the SBOM has no timestamp')
    if not has_contact(metadata.get('manufacturer')):
        errors.append('the SBOM has no creator with a URL or email address (metadata.manufacturer)')
    dependencies = {d['ref'] for d in bom['dependencies']}  # type: ignore[index, union-attr]
    stated = {ref for c in bom['compositions'] for ref in c['dependencies']  # type: ignore[union-attr, index]
              if c['aggregate'] in ('complete', 'incomplete', 'unknown')}  # type: ignore[index]
    for c in components:
        props = {p['name']: p['value'] for p in c.get('properties', [])}  # type: ignore[union-attr, index]
        kind = props.get('duet3d:sbom:kind')
        missing = [f for f in ('name', 'version') if not c.get(f)]
        if not has_contact(c.get('manufacturer')):
            missing.append('creator with a URL or email address (manufacturer)')
        if kind in ('file', 'deb'):
            if not props.get('bsi:component:filename'):
                missing.append('bsi:component:filename')
            missing += [f'{name} ({" or ".join(sorted(allowed))})' for name, allowed in BSI_VALUES.items() if props.get(name) not in allowed]
            hashes = [h for r in c.get('externalReferences', []) if r['type'] == 'distribution' for h in r.get('hashes', [])]  # type: ignore[union-attr, index]
            if not any(h['alg'] == 'SHA-512' for h in hashes):
                missing.append('SHA-512 hash on a distribution reference')
        if kind not in ('external', 'referenced') and not c.get('licenses'):
            missing.append('licence')
        if kind == 'referenced' and not any(r['type'] == 'bom' for r in c.get('externalReferences', [])):  # type: ignore[union-attr, index]
            missing.append('reference to its SBOM')
        if kind is None:
            missing.append('duet3d:sbom:kind')
        if c['bom-ref'] not in dependencies:
            missing.append('entry in dependencies')
        if c['bom-ref'] not in stated:
            missing.append('composition saying whether its dependencies are complete')
        if missing:
            errors.append(f'{c["bom-ref"]} has no ' + ', '.join(missing))
    return errors


def validate(path: Path) -> None:
    """Checks an SBOM against the CycloneDX schema with cyclonedx-cli"""
    if shutil.which('cyclonedx') is None:
        raise SbomError('cyclonedx (cyclonedx-cli) is not installed: install it or pass --no-validate')
    result = subprocess.run(['cyclonedx', 'validate', '--input-file', str(path), '--input-format', 'json',
                             '--input-version', f'v{CYCLONEDX.replace(".", "_")}', '--fail-on-errors'], capture_output=True, text=True)
    if result.returncode != 0:
        raise SbomError(f'{path.name} is not valid CycloneDX {CYCLONEDX}:\n' + (result.stdout + result.stderr).strip())


def dsf_version() -> str:
    version = ElementTree.parse(ROOT / 'src' / 'Directory.Build.props').getroot().findtext('.//Version')
    if not version:
        raise SbomError('src/Directory.Build.props has no Version')
    return version


def find_debs(directory: Path) -> Iterator[Deb]:
    for path in sorted(directory.rglob('*.deb')):
        yield read_deb(path)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('directory', type=Path, help='directory with the built .deb files, searched recursively')
    parser.add_argument('-o', '--output', type=Path, default=Path('.'), help='directory to write the SBOMs to')
    parser.add_argument('--no-validate', action='store_true', help='skip the CycloneDX schema validation')
    args = parser.parse_args()

    try:
        # build.sh writes the packages of each architecture into a directory of their own, its
        # architecture-independent ones included, which are built again for every architecture
        builds: dict[Path, list[Deb]] = {}
        for deb in find_debs(args.directory):
            builds.setdefault(deb.path.parent, []).append(deb)
        arches: dict[str, list[Deb]] = {}
        for directory, debs in builds.items():
            found = {deb.arch for deb in debs} - {'all'}
            if len(found) != 1:
                raise SbomError(f'{directory} must have the packages of exactly one architecture, it has {", ".join(sorted(found)) or "none"}')
            if (arch := found.pop()) in arches:
                raise SbomError(f'{args.directory} has more than one directory of {arch} packages')
            arches[arch] = debs
        if not arches:
            raise SbomError(f'{args.directory} has no .deb files')
        version = dsf_version()
        commit = run('git', '-C', str(ROOT), 'rev-parse', 'HEAD').strip()
        if run('git', '-C', str(ROOT), 'status', '--porcelain', '--untracked-files=no').strip():
            print(f'warning: {ROOT} has uncommitted changes, the SBOM names commit {commit}', file=sys.stderr)
        args.output.mkdir(parents=True, exist_ok=True)
        for arch, debs in sorted(arches.items()):
            bom = generate(Sbom(arch, debs, version, commit))
            path = args.output / f'DuetSoftwareFramework-{version}-{arch}-sbom.json'
            path.write_text(json.dumps(bom, indent=2) + '\n')
            if errors := tr03183_check(bom):
                raise SbomError(f'{path.name} does not meet BSI TR-03183-2:\n  ' + '\n  '.join(errors))
            if not args.no_validate:
                validate(path)
            print(f'Wrote {path} with {len(bom["components"])} components')  # type: ignore[arg-type]
    except SbomError as e:
        print(f'error: {e}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
