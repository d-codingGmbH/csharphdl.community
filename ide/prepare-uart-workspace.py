#!/usr/bin/env python3
"""Verify the locally built UART example and register it with the Community extensions."""

import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys


ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / 'artifacts' / 'ide-uart'
PROJECT = 'examples/Uart/UartExample.csproj'
SERVICE = ROOT / 'src/CSharpHDL.Services.Projects.Cli/bin/Release/net10.0/CSharpHDL.Services.Projects.Cli.dll'
CURRENT = ROOT / 'examples/Uart/bin/Release/net10.0/Current'
ORACLE = 'specs/services/m25/r1-oracle-v1.json'
FREEZE = 'specs/services/m25/r1-oracle-freeze-v1.json'


def executable(value):
    located = shutil.which(value)
    if not located:
        raise ValueError(f'Executable not found: {value}')
    return str(Path(located).resolve(strict=True))


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2) + '\n', encoding='utf-8', newline='\n')


def check_host(dotnet, config):
    request = {
        'schema': 'chdl.services.r1.request.v1',
        'requestId': 'uart-example-discovery',
        'operation': 'r1.discover',
        'resourceId': 'm25-r1-investigation-v1',
        'expectedContextId': None,
        'parameters': {},
    }
    run = subprocess.run([dotnet, str(SERVICE), '--config', str(config)], cwd=ROOT, timeout=90,
                         input=json.dumps(request) + '\n', capture_output=True, encoding='utf-8')
    if not run.stdout.strip():
        raise ValueError(f'Project service exited {run.returncode}: {run.stderr.strip()}')
    reply = json.loads(run.stdout)
    if run.returncode != 0 or reply['outcome'] != 'Succeeded':
        code = (reply.get('error') or {}).get('code', reply['outcome'])
        raise ValueError(f'Project service refused discovery ({code}). Build the service and UART project together.')
    data = reply['data']
    if data['project']['sourceStatus'] != 'Current' or len(data['hierarchy']) != 8 or len(data['tests']) != 2:
        raise ValueError('Expected the current UART project with eight instances and two tests.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='dotnet', help='Path to .NET SDK 10.0.403')
    parser.add_argument('--node', help='Path to Node.js for Visual Studio Waveforms')
    args = parser.parse_args()
    dotnet = executable(args.dotnet)
    node = executable(args.node or 'node') if sys.platform == 'win32' and (args.node or shutil.which('node')) else None
    version = subprocess.check_output([dotnet, '--version'], cwd=ROOT, encoding='utf-8').strip()
    if version != '10.0.403':
        raise ValueError('The UART example requires .NET SDK 10.0.403.')
    if not SERVICE.is_file() or not (CURRENT / 'sources.txt').is_file():
        raise ValueError('Build CSharpHDL.Services.Projects.Cli in Release as described in BUILD.md.')
    if hashlib.sha256((ROOT / ORACLE).read_bytes()).hexdigest() != json.loads((ROOT / FREEZE).read_bytes())['oracle']['sha256']:
        raise ValueError('The UART test definitions differ from their checked-in reference.')

    WORK.mkdir(parents=True, exist_ok=True)
    config = WORK / 'code-service.json'
    state = WORK / 'code-state.json'
    waves = WORK / 'code-waveforms'
    waves.mkdir(exist_ok=True)
    code = {
        'dotnetPath': dotnet, 'servicePath': str(SERVICE),
        'serviceConfigPath': str(config), 'workspaceStatePath': str(state),
    }
    workspace_registration = ROOT / '.chdl-r1-host.json'
    if workspace_registration.exists() and json.loads(workspace_registration.read_bytes()) != code:
        raise ValueError('The workspace already contains a different .chdl-r1-host.json registration.')
    binding = {
        'workspaceRoot': str(ROOT), 'projectPath': PROJECT, 'currentRoot': str(CURRENT),
        'oraclePath': ORACLE, 'freezePath': FREEZE,
    }
    write_json(state, {'schema': 'chdl.services.r1.workspace-state.v1', 'ownerId': 'uart-example', 'generation': 1, 'dirty': False})
    write_json(config, {**binding, 'workspaceStatePath': str(state), 'waveforms': {'workRoot': str(waves), 'recordings': []}})
    check_host(dotnet, config)
    write_json(workspace_registration, code)

    if sys.platform == 'win32':
        project_work = WORK / 'vs-project'
        wave_work = WORK / 'vs-waveforms'
        for directory in (project_work, wave_work):
            directory.mkdir(exist_ok=True)
            write_json(directory / 'registration.json', {
                **binding, 'schema': 'chdl.services.m27.registration.v1',
                'dotnetPath': dotnet, 'servicePath': str(SERVICE), 'workRoot': str(directory),
            })
        if node:
            write_json(WORK / 'vs-wave-registration.json', {
                'schema': 'chdl.services.m28.vs-wave-registration.v1',
                'projectRegistrationPath': str(wave_work / 'registration.json'),
                'nodePath': node, 'recordings': [], 'mixedRecordings': [],
            })
    (WORK / 'CSharpHDL.Uart.slnx').write_text(
        f'<Solution>\n  <Project Path="../../{PROJECT}" />\n</Solution>\n', encoding='utf-8', newline='\n',
    )
    print('UART project is Current with eight instances and two tests.')
    print('Open the source folder in VS Code or artifacts/ide-uart/CSharpHDL.Uart.slnx in Visual Studio.')


if __name__ == '__main__':
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(str(error))
