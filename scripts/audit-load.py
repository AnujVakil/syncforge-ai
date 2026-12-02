#!/usr/bin/env python3
"""Bounded loopback benchmark using synthetic orders and shipments."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import getpass
import http.cookiejar
import json
import os
from pathlib import Path
from statistics import median, quantiles
import time
from urllib.request import Request, build_opener, HTTPCookieProcessor, urlopen
import uuid

BASE = 'http://localhost:5174/api'
ROOT = Path(__file__).resolve().parents[1]
FIXTURES = (
    ('DEMO-SUPPLY', 'PurchaseOrder', 'json/supplier-purchase-order.json', 'PO-DEMO-100'),
    ('DEMO-CARRIER', 'Shipment', 'xml/carrier-shipment.xml', 'SHIP-CARRIER-100'),
    ('DEMO-WAREHOUSE', 'Shipment', 'csv/warehouse-shipment.csv', 'SHIP-DEMO-100'),
    ('DEMO-RETAIL', 'PurchaseOrder', 'edi/PurchaseOrder-retail.edi', 'PO-RETAIL-100'),
)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--clients', type=int, choices=(1, 5, 10, 20), default=5)
    parser.add_argument('--documents', type=int, choices=range(4, 33), default=20)
    args = parser.parse_args()
    password = os.getenv('SYNCFORGE_AUDIT_ADMIN_PASSWORD') or getpass.getpass('Local admin password: ')
    jar = http.cookiejar.CookieJar()
    opener = build_opener(HTTPCookieProcessor(jar))
    login = Request(BASE + '/auth/login', json.dumps({'username': 'admin', 'password': password}).encode(),
                    {'Content-Type': 'application/json'})
    with opener.open(login, timeout=10):
        pass
    cookie = '; '.join(f'{item.name}={item.value}' for item in jar)

    def api(path, data=None):
        req = Request(BASE + path, json.dumps(data).encode() if data is not None else None,
                      {'Cookie': cookie, 'Content-Type': 'application/json'})
        with urlopen(req, timeout=12) as response:
            return json.load(response)

    partners = {row['code']: row['id'] for row in api('/partners')}
    suffix = uuid.uuid4().hex[:8]
    jobs = []
    for index in range(args.documents):
        code, kind, file, marker = FIXTURES[index % len(FIXTURES)]
        source = (ROOT / 'samples' / file).read_text().replace(marker, f'LOAD-{suffix}-{index}')
        jobs.append(dict(partnerId=partners[code], type=kind, content=source))

    def submit(job):
        start = time.monotonic()
        receipt = api('/transactions/ingest', job)
        return start, time.monotonic() - start, receipt

    def measure(values):
        return dict(count=len(values), p50Ms=round(median(values)*1000, 2),
                    p95Ms=round(quantiles(values, n=100, method='inclusive')[94]*1000, 2))

    with ThreadPoolExecutor(max_workers=args.clients) as pool:
        start = time.monotonic()
        receipts = list(pool.map(submit, jobs))
        accept_time = time.monotonic() - start
        assert all(not row['duplicate'] for _, _, row in receipts)
        assert len({row['id'] for _, _, row in receipts}) == len(jobs)
        duplicates = list(pool.map(submit, jobs[:4]))
        assert all(row['duplicate'] and row['id'] == receipts[index][2]['id']
                   for index, (_, _, row) in enumerate(duplicates))
        pending = {row['id']: submit_time for submit_time, _, row in receipts}
        latency, attempts = [], []
        final = {}
        peak_backlog = 0
        deadline = time.monotonic() + 100
        while pending and time.monotonic() < deadline:
            peak_backlog = max(peak_backlog, api('/health/worker')['dueOutbox'])
            for row in api('/transactions?size=100&search=LOAD-' + suffix)['items']:
                if row['id'] in pending and row['status'] in {'Processed', 'Delivered', 'Failed', 'ValidationFailed', 'DeadLettered'}:
                    latency.append(time.monotonic() - pending.pop(row['id']))
                    attempts.append(row['attempts'])
                    final[row['status']] = final.get(row['status'], 0) + 1
            if pending:
                time.sleep(2)
        elapsed = time.monotonic() - start
        assert not pending and sum(final.get(state, 0) for state in ('Processed', 'Delivered')) == len(jobs), (len(pending), final)

        def read(path):
            then = time.monotonic()
            api(path)
            return time.monotonic() - then

        explorer = list(pool.map(read, ['/transactions?size=25'] * 12))
        dashboard = list(pool.map(read, ['/dashboard/summary'] * 12))
    print(json.dumps(dict(clients=args.clients, documents=len(jobs), acceptance=measure([t for _, t, _ in receipts]),
                          acceptancePerSecond=round(len(jobs)/accept_time, 2), endToEnd=measure(latency),
                          processedPerSecond=round(len(jobs)/elapsed, 2), final=final, duplicates=len(duplicates),
                          retries=sum(max(0, count-1) for count in attempts), observedPeakDueOutbox=peak_backlog,
                          explorer=measure(explorer), dashboard=measure(dashboard)), indent=2))


if __name__ == '__main__':
    main()
