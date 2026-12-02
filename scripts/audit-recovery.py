#!/usr/bin/env python3
"""Exercise controlled local container interruptions against the synthetic Compose stack."""
import argparse
import getpass
import http.cookiejar
import json
import os
import subprocess
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--sql-container', required=True)
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    password = os.environ.get('SYNCFORGE_AUDIT_ADMIN_PASSWORD') or getpass.getpass('Local admin password: ')
    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def request(path, data=None, status=200):
        req = urllib.request.Request('http://localhost:5174/api' + path,
                                     json.dumps(data).encode() if data is not None else None,
                                     {'Content-Type': 'application/json'})
        try:
            response = opener.open(req, timeout=8)
        except urllib.error.HTTPError as error:
            if error.code != status:
                raise
            response = error
        with response:
            if response.status != status:
                raise RuntimeError(f'{path}: expected HTTP {status}, got {response.status}')
            return json.load(response)

    def docker(*command):
        subprocess.run(['docker', *command], cwd=root, check=True)

    def until(check):
        for _ in range(50):
            value = check()
            if value:
                return value
            time.sleep(2)
        raise TimeoutError('Service did not recover within the allotted time')

    request('/auth/login', {'username': 'admin', 'password': password})
    assert request('/health')['status'] == 'Healthy'
    partner = next(p['id'] for p in request('/partners') if p['code'] == 'DEMO-SUPPLY')
    content = (root / 'samples/json/supplier-purchase-order.json').read_text()
    content = content.replace('PO-DEMO-100', f'RECOVERY-{uuid.uuid4().hex[:12]}')
    docker('pause', args.sql_container)
    try:
        request('/health', status=503)
    finally:
        docker('unpause', args.sql_container)
    assert request('/health')['status'] == 'Healthy'

    docker('compose', 'pause', 'azurite')
    try:
        assert request('/health/storage') == {'blob': 'Unavailable', 'queue': 'Unavailable'}
    finally:
        docker('compose', 'unpause', 'azurite')

    docker('compose', 'stop', 'worker')
    try:
        receipt = request('/transactions/ingest', {'partnerId': partner, 'type': 'PurchaseOrder', 'content': content}, 202)
        path = f"/transactions/{receipt['id']}"
        assert not receipt['duplicate'] and request(path)['transaction']['status'] == 'Received'
        worker = until(lambda: (check if (check := request('/health/worker'))['status'] == 'Stale' else None))
        assert worker['dueOutbox'] >= 1
    finally:
        docker('compose', 'start', 'worker')

    until(lambda: request(path)['transaction']['status'] == 'Processed')
    canonical = request(path + '/payload?kind=canonical')
    worker = until(lambda: (check if (check := request('/health/worker'))['status'] == 'Healthy' else None))
    assert request(path + '/payload?kind=canonical') == canonical
    print(json.dumps({'transactionId': receipt['id'], 'status': 'Processed',
                      'canonicalAfterRestart': True, 'sqlOutageStatus': 503,
                      'blobQueueOutageDetected': True, 'workerAfterRestart': worker['status']}))


if __name__ == '__main__':
    main()
