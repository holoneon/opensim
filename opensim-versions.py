#!/usr/bin/env python3
"""List local OpenSim builds on Linux. Run as root or the OpenSim user."""
import concurrent.futures
import http.client
import json
import os
from pathlib import Path
import re


def discover():
    processes = {}
    listeners = {}
    for table in ('/proc/net/tcp', '/proc/net/tcp6'):
        if not Path(table).exists():
            continue
        for row in Path(table).read_text().splitlines()[1:]:
            fields = row.split()
            if fields[3] == '0A':
                listeners[fields[9]] = int(fields[1].split(':')[1], 16)
    for proc in Path('/proc').glob('[0-9]*'):
        try:
            args = (proc / 'cmdline').read_bytes().decode(errors='replace').split('\0')
            if os.path.basename(args[0]).lower() not in ('opensim', 'opensim.exe') and not (
                    os.path.basename(args[0]) == 'dotnet' and any(
                        os.path.basename(arg).lower() == 'opensim.dll' for arg in args[1:])):
                continue
            match = re.search(r'opensim@([^/]+)\.service', (proc / 'cgroup').read_text())
            processes[int(proc.name)] = (match[1] if match else '-', set())
        except OSError:
            continue
    for pid, (_, ports) in processes.items():
        for fd in Path(f'/proc/{pid}/fd').glob('*'):
            try:
                match = re.fullmatch(r'socket:\[(\d+)\]', os.readlink(fd))
                if match and match[1] in listeners:
                    ports.add(listeners[match[1]])
            except OSError:
                continue
    return processes


def query(item):
    pid, (instance, ports) = item
    for port in sorted(ports):
        for host in ('127.0.0.1', '::1'):
            conn = http.client.HTTPConnection(host, port, timeout=1.5)
            try:
                conn.request('GET', '/get_version')
                response = conn.getresponse()
                if response.status != 200:
                    continue
                info = json.loads(response.read(8192))
                if isinstance(info, dict) and info.get('pid') == pid and 'build_id' in info:
                    return (instance, pid, port, info.get('build_utc') or 'unstamped',
                            info['build_id'], info.get('started_utc'), info.get('version'))
            except (OSError, ValueError, http.client.HTTPException):
                pass
            finally:
                conn.close()
    return (instance, pid, ','.join(map(str,sorted(ports))) or '-', 'no version response', '-', '-', '-')


if __name__ == '__main__':
    rows = [('INSTANCE','PID','PORT','BUILD UTC','BUILD ID','STARTED UTC','VERSION')]
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        rows.extend(pool.map(query, sorted(discover().items())))
    widths = [max(len(str(x)) for x in column) for column in zip(*rows)]
    for row in rows:
        print('  '.join(str(v).ljust(w) for v, w in zip(row, widths)))
    if len(rows) == 1:
        print('No visible OpenSim processes. Check user permissions.')

