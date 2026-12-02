#!/usr/bin/env python3
"""Verify synthetic business scenarios on the loopback Compose development stack."""
import argparse
import csv
import getpass
import hashlib
import http.cookiejar
import io
import json
import os
import pathlib
import subprocess
import tempfile
import time
import urllib.request
import uuid
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[1]
URL = 'http://localhost:5174'
PENDING = {'Received', 'Queued', 'Processing', 'DeliveryPending'}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--sftp-key', required=True, type=pathlib.Path)
    args = parser.parse_args()
    password = os.environ.get('SYNCFORGE_AUDIT_ADMIN_PASSWORD') or getpass.getpass('Local admin password: ')
    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    suffix = uuid.uuid4().hex[:8].upper()

    def request(path, data=None, body=None, headers=None, expected=200):
        if data is not None:
            body = json.dumps(data).encode()
            headers = {'Content-Type': 'application/json'}
        req = urllib.request.Request(URL + '/api' + path, body, headers or {})
        with opener.open(req, timeout=15) as response:
            if response.status != expected:
                raise RuntimeError(f'{path} returned {response.status}, expected {expected}')
            payload = response.read()
            return json.loads(payload) if 'json' in response.headers.get('Content-Type', '') else payload

    def fixture(name):
        return (ROOT / 'samples' / name).read_text()

    def until(predicate, timeout=80):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            value = predicate()
            if value:
                return value
            time.sleep(2)
        raise TimeoutError('Synthetic transaction did not reach the expected state')

    def wait(identifier, wanted):
        def query():
            detail = request(f'/transactions/{identifier}')
            status = detail['transaction']['status']
            if status in PENDING:
                return None
            if status != wanted:
                raise RuntimeError(f'{identifier} reached {status}, expected {wanted}')
            return detail
        return until(query)

    def submit(partner, kind, content):
        return request('/transactions/ingest', {'partnerId': partner, 'type': kind, 'content': content}, expected=202)

    def record(scenario, detail, **extra):
        print(json.dumps({'scenario': scenario, 'transactionId': detail['transaction']['id'],
                          'status': detail['transaction']['status'], **extra}), flush=True)

    request('/auth/login', {'username': 'admin', 'password': password})
    if request('/assistant/status')['configuredProvider'] != 'Rule-based':
        raise RuntimeError('The audit scenario requires the offline assistant.')
    partners = {row['code']: row['id'] for row in request('/partners')}
    retail = partners['DEMO-RETAIL']
    order_id = f'PO-AUDIT-{suffix}'
    order = fixture('edi/PurchaseOrder-retail.edi').replace('PO-RETAIL-100', order_id)
    with tempfile.TemporaryDirectory(prefix='syncforge-sftp-audit-') as work:
        work = pathlib.Path(work)
        known = work / 'known_hosts'
        public = subprocess.check_output(['docker', 'compose', 'exec', '-T', 'sftp', 'cat',
                                          '/keys/ssh_host_ed25519_key.pub'], cwd=ROOT, text=True).strip()
        known.write_text(f'[127.0.0.1]:2222 {public}\n')
        ssh = ['sftp', '-q', '-P', '2222', '-i', str(args.sftp_key.resolve()), '-o', 'IdentitiesOnly=yes',
               '-o', f'UserKnownHostsFile={known}', '-o', 'StrictHostKeyChecking=yes', '-b', '-', 'exchange@127.0.0.1']

        def sftp(*commands):
            return subprocess.check_output(ssh, input='\n'.join(commands) + '\n', text=True)

        original = work / 'input.edi'
        original.write_text(order)
        bad = work / 'invalid.txt'
        bad.write_text('Synthetic unrecognized document format')
        remote = f'PurchaseOrder-audit-{suffix}.edi'
        invalid = f'PurchaseOrder-invalid-{suffix}.txt'
        sftp(f'put {original} /upload/inbound/{remote}.part', f'rename /upload/inbound/{remote}.part /upload/inbound/{remote}',
             f'put {bad} /upload/inbound/{invalid}.part', f'rename /upload/inbound/{invalid}.part /upload/inbound/{invalid}')
        matches = until(lambda: request(f'/transactions?partnerId={retail}&search={order_id}')['items'])
        identifier = matches[0]['id']
        purchase = wait(identifier, 'Delivered')
        captured = work / 'ack.edi'
        sftp(f"get /upload/outbound/{identifier.replace('-', '')}.edi {captured}")
        ack = captured.read_bytes()
        assert b'ST*997*' in ack and b'AK5*A' in ack
        assert request(f'/transactions/{identifier}/payload?kind=outbound&download=true') == ack
        assert request(f'/transactions/{identifier}/payload?kind=original') == order.encode()
        assert remote in sftp('ls /upload/archive') and invalid in sftp('ls /upload/error')
        record('A', purchase, archived=True, invalidFileMovedToError=True, acknowledgmentSha256=hashlib.sha256(ack).hexdigest())
    duplicate = submit(retail, 'PurchaseOrder', order)
    assert duplicate['duplicate'] and duplicate['id'] == identifier
    record('G', purchase, sameTransaction=True)

    for scenario, code, kind, filename in [
        ('B', 'DEMO-SUPPLY', 'PurchaseOrder', 'json/supplier-purchase-order.json'),
        ('C', 'DEMO-WAREHOUSE', 'Shipment', 'csv/warehouse-shipment.csv'),
        ('D', 'DEMO-CARRIER', 'Shipment', 'invalid/malformed-shipment.xml'),
        ('X', 'DEMO-CARRIER', 'Shipment', 'xml/carrier-shipment.xml'),
    ]:
        text = fixture(filename)
        if scenario == 'C':
            text = text.replace('SHIP-DEMO-100', f'SHIP-AUDIT-{suffix}')
            boundary = uuid.uuid4().hex
            parts = [f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n'
                     for name, value in [('partnerId', partners[code]), ('type', kind)]]
            parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="shipment.csv"\r\n'
                         f'Content-Type: text/csv\r\n\r\n{text}\r\n--{boundary}--\r\n')
            accepted = request('/transactions/upload', body=''.join(parts).encode(),
                               headers={'Content-Type': f'multipart/form-data; boundary={boundary}'}, expected=202)
        else:
            text = text.replace('PO-DEMO-100', f'PO-AUDIT-{suffix}').replace(
                'SHIP-DEMO-BAD', f'INVALID-{suffix}').replace('SHIP-CARRIER-100', f'XML-AUDIT-{suffix}')
            accepted = submit(partners[code], kind, text)
        detail = wait(accepted['id'], 'ValidationFailed' if scenario == 'D' else 'Processed')
        if scenario == 'D':
            diagnosis = request(f"/transactions/{accepted['id']}/diagnose", {})
            assert diagnosis['retryRecommended'] is False and len(detail['attempts']) == 1
            record(scenario, detail, diagnosisProvider=diagnosis['provider'], retryRecommended=False)
        else:
            assert request(f"/transactions/{accepted['id']}/payload?kind=canonical")
            record(scenario, detail, accepted=202)

    invoice = fixture('edi/Invoice-retail.edi').replace('PO-RETAIL-100', order_id).replace('INV-RETAIL-100', f'INV-AUDIT-{suffix}')
    result = wait(submit(retail, 'Invoice', invoice)['id'], 'Delivered')
    assert result['order'] == identifier
    record('H', result, relatedOrder=identifier)

    edition = request('/partners', {'name': 'Synthetic audit X12 trading partner', 'code': f'EDI-{suffix}', 'type': 'Retailer',
                                    'active': True, 'protocol': 'Rest', 'inputFormat': 'X12', 'outputFormat': 'Json',
                                    'documentTypes': ['PurchaseOrder', 'Shipment']}, expected=201)['id']
    placed = wait(submit(edition, 'PurchaseOrder', order)['id'], 'Processed')
    shipment = fixture('edi/Shipment-retail.edi').replace('PO-RETAIL-100', order_id)
    delivered = wait(submit(edition, 'Shipment', shipment)['id'], 'Processed')
    assert delivered['order'] == placed['transaction']['id']
    record('I', delivered, relatedOrder=delivered['order'])

    formats = [
        ('Xml', 'Csv', 'PurchaseOrder',
         f'<order><orderNumber>{order_id}</orderNumber><orderDate>2026-12-01</orderDate>'
         '<line><sku>SKU-1</sku><qty>2</qty><unitPrice>13.40</unitPrice></line>'
         '<line><sku>SKU-2</sku><qty>3</qty><unitPrice>2.10</unitPrice></line></order>'),
        ('Csv', 'Xml', 'PurchaseOrder',
         f'poNumber,poDate,sku,qty,priceEach\n{order_id},20261201,SKU-1,2,13.40\n{order_id},20261201,SKU-2,3,2.10'),
        ('Json', 'Json', 'Shipment',
         json.dumps({'dispatchId': f'ASN-{suffix}', 'orderNo': order_id, 'shipDate': '20261201',
                     'items': [{'sku': 'SKU-1', 'qty': '2'}]})),
    ]
    for index, (source, output, kind, content) in enumerate(formats):
        partner = request('/partners', {'name': f'Synthetic {source} audit', 'code': f'FORMAT-{suffix}-{index}', 'type': 'Supplier',
                                        'active': True, 'protocol': 'Rest', 'inputFormat': source, 'outputFormat': output,
                                        'documentTypes': [kind]}, expected=201)['id']
        sample = {'type': kind, 'content': content, 'partnerId': partner}
        suggestion = request('/mappings/suggest', sample)['suggestion']
        assert not suggestion['missing'] and suggestion['provider'] == 'Rule-based'
        rules = [{key: item[key] for key in ('source', 'target', 'operation', 'argument') if item.get(key) is not None}
                 for item in suggestion['suggestions']]
        preview = request('/mappings/preview', dict(sample, rules=rules))
        draft = request('/mappings', dict(sample, rules=rules, format=source, assisted=True), expected=201)
        request(f"/mappings/{draft['id']}/approve", {})
        detail = wait(submit(partner, kind, content)['id'], 'Processed')
        assert detail['transaction']['outboundFormat'] == output
        raw = request(f"/transactions/{detail['transaction']['id']}/payload?kind=canonical")
        assert json.loads(raw) == preview
        outbound = request(f"/transactions/{detail['transaction']['id']}/payload?kind=outbound")
        if output == 'Csv':
            rows = list(csv.DictReader(io.StringIO(outbound.decode())))
            assert len(rows) == 1 and rows[0]['orderId'] == order_id
        elif output == 'Xml':
            assert ET.fromstring(outbound).findtext('orderId') == order_id
        else:
            assert json.loads(outbound) == preview
        record(f'{source} → {output}', detail, canonicalMatchesPreview=True, mappingId=draft['id'])

    for detail, transaction_code in [(purchase, '850'), (result, '810'), (delivered, '856')]:
        generated = request(f"/transactions/{detail['transaction']['id']}/generate-x12",
                            {'sender': 'SYNTHETIC', 'recipient': 'AUDIT', 'controlNumber': 421,
                             'timestamp': '2026-12-01T12:00:00Z', 'unit': 'EA'})
        assert generated.startswith(b'ISA*') and f'ST*{transaction_code}*'.encode() in generated
        print(json.dumps({'generated': transaction_code, 'source': detail['transaction']['id'],
                          'sha256': hashlib.sha256(generated).hexdigest()}), flush=True)


if __name__ == '__main__':
    main()
