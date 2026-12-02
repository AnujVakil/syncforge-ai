#!/usr/bin/env python3
"""Run synthetic SyncForge integration scenarios against a seeded development stack."""
import argparse
import getpass
import http.cookiejar
import json
import pathlib
import time
import urllib.error
import urllib.request
import uuid

ROOT = pathlib.Path(__file__).resolve().parents[1] / "samples"
SCENARIOS = {
    "B": ("DEMO-SUPPLY", "PurchaseOrder", "json/supplier-purchase-order.json"),
    "C": ("DEMO-WAREHOUSE", "Shipment", "csv/warehouse-shipment.csv"),
    "D": ("DEMO-CARRIER", "Shipment", "invalid/malformed-shipment.xml"),
    "G": ("DEMO-RETAIL", "PurchaseOrder", "edi/PurchaseOrder-retail.edi"),
    "H": ("DEMO-RETAIL", "Invoice", "edi/Invoice-retail.edi"),
    "X": ("DEMO-CARRIER", "Shipment", "xml/carrier-shipment.xml"),
}
RULES = [
    ("purchaseReference", "orderId", "copy", None),
    ("createdOn", "orderDate", "date", "yyyyMMdd"),
    ("currency", "currency", "upper", None),
    ("products[].productId", "lines[].productId", "copy", None),
    ("products[].unitCount", "lines[].quantity", "decimal", None),
    ("products[].priceEach", "lines[].unitPrice", "decimal", None),
]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scenario", choices=("B", "C", "D", "E", "G", "H", "X"))
    parser.add_argument("--url", default="http://localhost:5174")
    args = parser.parse_args()
    client = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def request(path, data=None, method=None):
        body = json.dumps(data).encode() if data is not None else None
        req = urllib.request.Request(f"{args.url}/api{path}", data=body, method=method,
                                     headers={"Content-Type": "application/json"} if body else {})
        try:
            with client.open(req, timeout=30) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            raise SystemExit(f"{error.code} {error.read().decode()}") from error

    def wait(transaction_id):
        for _ in range(35):
            detail = request(f"/transactions/{transaction_id}")
            status = detail["transaction"]["status"]
            if status not in ("Received", "Queued", "Processing", "DeliveryPending"):
                print(json.dumps({"id": transaction_id, "status": status, "issues": detail["issues"],
                                  "relatedOrder": detail.get("order")}, indent=2))
                return status
            time.sleep(2)
        raise SystemExit("Transaction did not complete within the demo timeout. Check worker logs.")

    request("/auth/login", {"username": "admin", "password": getpass.getpass("SyncForge admin password: ")})
    if args.scenario == "E":
        partner = {
            "name": "New Synthetic Supplier", "code": "DEMO-NEW-" + uuid.uuid4().hex[:8],
            "type": "Supplier", "protocol": "Rest", "active": False, "documentTypes": ["PurchaseOrder"],
            "inputFormat": "Json", "outputFormat": "Json",
        }
        partner_id = request("/partners", partner)["id"]
        text = (ROOT / "json/unfamiliar-purchase-order.json").read_text()
        example = {"type": "PurchaseOrder", "content": text}
        print(json.dumps(request("/mappings/suggest", example)["suggestion"], indent=2))
        rules = [{"source": source, "target": target, "operation": op, "argument": arg}
                 for source, target, op, arg in RULES]
        print("Proposed deterministic output")
        print(json.dumps(request("/mappings/preview", dict(example, rules=rules)), indent=2))
        version = request("/mappings", {"partnerId": partner_id, "type": "PurchaseOrder",
                                        "format": "Json", "rules": rules})
        if input("Type approve to activate the displayed mapping: ").strip() != "approve":
            request(f"/mappings/{version['id']}/reject", {})
            return
        request(f"/mappings/{version['id']}/approve", {})
        partner["active"] = True
        request(f"/partners/{partner_id}", partner, "PUT")
        wait(request("/transactions/ingest", dict(example, partnerId=partner_id))["id"])
        return

    partner_code, kind, sample = SCENARIOS[args.scenario]
    partner_id = next(item["id"] for item in request("/partners") if item["code"] == partner_code)
    item = {"partnerId": partner_id, "type": kind, "content": (ROOT / sample).read_text()}
    if args.scenario == "C":
        import mimetypes
        boundary = uuid.uuid4().hex
        parts = []
        for name, value in (("partnerId", partner_id), ("type", kind)):
            parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n')
        parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="shipment.csv"\r\n'
                     f'Content-Type: {mimetypes.guess_type(sample)[0]}\r\n\r\n{item["content"]}\r\n--{boundary}--\r\n')
        upload = urllib.request.Request(f"{args.url}/api/transactions/upload", "".join(parts).encode(),
                                       headers={"Content-Type": f"multipart/form-data; boundary={boundary}"})
        with client.open(upload, timeout=30) as response:
            result = json.load(response)
    else:
        result = request("/transactions/ingest", item)
    if args.scenario == "G":
        duplicate = request("/transactions/ingest", item)
        assert duplicate["duplicate"] and duplicate["id"] == result["id"]
        print(f"Both submissions resolved to {result['id']}.")
    status = wait(result["id"])
    if args.scenario == "D" and status == "ValidationFailed":
        print(json.dumps(request(f"/transactions/{result['id']}/diagnose", {}), indent=2))


if __name__ == "__main__":
    main()
