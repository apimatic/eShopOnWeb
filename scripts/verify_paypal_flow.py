#!/usr/bin/env python3
"""End-to-end check of the PayPal payment flows through the PublicApi (sandbox, PayPal's public test card).

usage: python scripts/verify_paypal_flow.py [base-url]      (default https://localhost:18463)
Only the public sandbox test card is used; no credentials live in this file.
"""
import json
import ssl
import sys
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone

BASE = (sys.argv[1] if len(sys.argv) > 1 else "https://localhost:18463").rstrip("/")
CTX = ssl._create_unverified_context()
CARD = {"number": "4111 1111 1111 1111", "expiryMonth": 12, "expiryYear": datetime.now().year + 3,
        "securityCode": "123", "nameOnCard": "Test Shopper",
        "billingAddress": {"addressLine1": "1 Main St", "city": "San Jose", "state": "CA", "postalCode": "95131", "countryCode": "US"}}
failures = []


def call(method, path, token=None, body=None, headers=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(BASE + path, data=data, method=method)
    req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", "Bearer " + token)
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, context=CTX, timeout=150) as r:
            raw = r.read().decode()
            return r.status, (json.loads(raw) if raw else None)
    except urllib.error.HTTPError as e:
        raw = e.read().decode()
        try:
            return e.code, json.loads(raw)
        except ValueError:
            return e.code, raw


def check(name, cond, detail=""):
    print(("PASS " if cond else "FAIL ") + name + (("  -> " + str(detail)) if not cond or detail else ""))
    if not cond:
        failures.append(name)


def login(user):
    s, b = call("POST", "/api/authenticate", body={"username": user, "password": "Pass@word1"})
    assert s == 200 and b["result"], (s, b)
    return b["token"]


shopper = login("demouser@microsoft.com")
other = login("admin@microsoft.com")  # an administrator, but NOT the owner of the shopper's data
admin = other

# ---- Flow 1: pay, fulfil, refund -------------------------------------------------
s, b = call("POST", "/api/orders", shopper, {"items": [{"catalogItemId": 1, "quantity": 2}, {"catalogItemId": 2, "quantity": 1}]})
check("create order 201", s == 201 and b.get("orderId"), (s, b))
order = b["orderId"]
check("order awaits payment", b["status"] == "AwaitingPayment", b)
total = b["total"]
check("total from catalog prices (2x19.50 + 8.50)", abs(total - 47.50) < 0.001, total)

s, b = call("POST", f"/api/orders/{order}/pay", other, {"card": CARD})
check("other shopper cannot pay my order (404)", s == 404, (s, b))

s, b = call("POST", f"/api/orders/{order}/pay", shopper, {"card": CARD})
check("pay -> authorized", s == 200 and b["status"] == "Authorized", (s, b))
auth_id = b["payment"]["authorizationId"] if s == 200 else None
check("held amount equals total", s == 200 and abs(b["payment"]["amount"] - total) < 0.001, b)
check("no capture yet", s == 200 and b["payment"]["capture"] is None, b)
s, b2 = call("POST", f"/api/orders/{order}/pay", shopper, {"card": CARD})
check("double pay is a repeat (same authorization)", s == 200 and b2["payment"]["authorizationId"] == auth_id, (s, b2))

s, b = call("POST", f"/api/orders/{order}/fulfil", shopper)
check("shopper cannot fulfil (403)", s == 403, s)
s, b = call("POST", f"/api/orders/{order}/fulfil", admin)
check("fulfil -> Fulfilled with capture/fee/net", s == 200 and b["status"] == "Fulfilled" and b["payment"]["capture"]["payPalFee"] is not None
      and b["payment"]["capture"]["netAmount"] is not None, (s, b))
if s == 200:
    cap = b["payment"]["capture"]
    print("     capture:", cap)
    check("captured == total", abs(cap["capturedAmount"] - total) < 0.001, cap)
s, b2 = call("POST", f"/api/orders/{order}/fulfil", admin)
check("double fulfil captures once", s == 200 and b2["payment"]["capture"]["captureId"] == cap["captureId"], (s, b2))
s, b = call("POST", f"/api/orders/{order}/cancel", admin)
check("cancel after fulfil refused (409)", s == 409, (s, b))

k1 = "k-" + uuid.uuid4().hex[:8]
s, r1 = call("POST", f"/api/orders/{order}/refunds", shopper, {"idempotencyKey": k1, "amount": 10.00})
check("partial refund 10.00", s == 200 and r1.get("refundId"), (s, r1))
s, r1b = call("POST", f"/api/orders/{order}/refunds", shopper, {"idempotencyKey": k1, "amount": 10.00})
check("same key -> same refund, not refunded twice", s == 200 and r1b["refundId"] == r1["refundId"] and abs(r1b["order"]["payment"]["refundedTotal"] - 10.0) < 0.001, (s, r1b))
s, r2 = call("POST", f"/api/orders/{order}/refunds", shopper, {"idempotencyKey": "k-" + uuid.uuid4().hex[:8], "amount": 7.50})
check("second distinct partial refund 7.50", s == 200 and r2["refundId"] != r1["refundId"] and abs(r2["order"]["payment"]["refundedTotal"] - 17.5) < 0.001, (s, r2))
s, r3 = call("POST", f"/api/orders/{order}/refunds", shopper, {"idempotencyKey": "k-" + uuid.uuid4().hex[:8], "amount": 40.00})
check("refund beyond captured refused (422)", s == 422, (s, r3))
s, r4 = call("POST", f"/api/orders/{order}/refunds", other, {"idempotencyKey": "x1", "amount": 1})
check("other shopper cannot refund my order (404)", s == 404, (s, r4))
s, r5 = call("POST", f"/api/orders/{order}/refunds", shopper, {"idempotencyKey": "k-" + uuid.uuid4().hex[:8]})
check("refund the remainder (30.00) -> Refunded", s == 200 and r5["order"]["status"] == "Refunded" and abs(r5["amount"] - 30.0) < 0.001, (s, r5))

# ---- Flow 2: saved cards ---------------------------------------------------------
s, pm = call("POST", "/api/payment-methods", shopper, CARD)
check("save card 201 with paymentMethodId", s == 201 and pm.get("paymentMethodId"), (s, pm))
check("saved card shows only masked data", s == 201 and pm.get("lastDigits") == "1111" and "4111" not in json.dumps(pm).replace("1111", "", 1), pm)
pmid = pm["paymentMethodId"]
s, lst = call("GET", "/api/payment-methods", shopper)
check("saved card listed", s == 200 and any(m["paymentMethodId"] == pmid for m in lst["paymentMethods"]), (s, lst))
s, lst2 = call("GET", "/api/payment-methods", other)
check("other shopper does not see it", s == 200 and all(m["paymentMethodId"] != pmid for m in lst2["paymentMethods"]), lst2)
s, _ = call("DELETE", f"/api/payment-methods/{pmid}", other)
check("other shopper cannot delete it (404)", s == 404, s)

s, o2 = call("POST", "/api/orders", shopper, {"items": [{"catalogItemId": 3, "quantity": 1}]})
o2id = o2["orderId"]
s, b = call("POST", f"/api/orders/{o2id}/pay", other, {"paymentMethodId": pmid})
check("other shopper cannot use it (404)", s == 404, (s, b))
s, b = call("POST", f"/api/orders/{o2id}/pay", shopper, {"paymentMethodId": pmid})
check("saved card pays a second order", s == 200 and b["status"] == "Authorized", (s, b))
s, b = call("POST", f"/api/orders/{o2id}/cancel", admin)
check("cancel releases the hold (Cancelled, no capture)", s == 200 and b["status"] == "Cancelled" and b["payment"]["capture"] is None and b["payment"]["authorizationStatus"] == "VOIDED", (s, b))
s, b = call("POST", f"/api/orders/{o2id}/cancel", admin)
check("double cancel is a repeat", s == 200 and b["status"] == "Cancelled", (s, b))

s, _ = call("DELETE", f"/api/payment-methods/{pmid}", shopper)
check("delete saved card 204", s == 204, s)
s, lst = call("GET", "/api/payment-methods", shopper)
check("deleted card no longer listed", all(m["paymentMethodId"] != pmid for m in lst["paymentMethods"]), lst)
s, o3 = call("POST", "/api/orders", shopper, {"items": [{"catalogItemId": 2, "quantity": 1}]})
s, b = call("POST", f"/api/orders/{o3['orderId']}/pay", shopper, {"paymentMethodId": pmid})
check("deleted card can no longer pay (404)", s == 404, (s, b))

s, mine = call("GET", "/api/my-orders", shopper)
check("my-orders lists my orders with payment state", s == 200 and {order, o2id, o3["orderId"]} <= {o["orderId"] for o in mine["orders"]}, (s, mine))
s, theirs = call("GET", "/api/my-orders", other)
check("other shopper sees none of them", all(o["orderId"] not in (order, o2id) for o in theirs["orders"]), theirs)

# ---- Reconciliation ---------------------------------------------------------------
now = datetime.now(timezone.utc)
frm = (now - timedelta(days=3)).strftime("%Y-%m-%dT%H:%M:%SZ")
to = now.strftime("%Y-%m-%dT%H:%M:%SZ")
s, rep = call("GET", f"/api/reconciliation?from={frm}&to={to}", shopper)
check("reconciliation is operator-only (403)", s == 403, s)
s, rep = call("GET", f"/api/reconciliation?from={frm}&to={to}", admin)
check("reconciliation report", s == 200 and "payPalTransactions" in rep, (s, str(rep)[:300]))
if s == 200:
    print("     report: complete=%s windows=%s/%s transactions=%d unknownToEShop=%d missingAtPayPal=%d" % (
        rep["isComplete"], rep["windowsCovered"], rep["windowsTotal"], len(rep["payPalTransactions"]), len(rep["unknownToEShop"]), len(rep["missingAtPayPal"])))
s, rep = call("GET", f"/api/reconciliation?from={frm}&to={frm}", admin)
check("bad range rejected (400)", s == 400, (s, rep))

print()
print("FAILED: " + ", ".join(failures) if failures else "ALL CHECKS PASSED")
sys.exit(1 if failures else 0)
