#!/usr/bin/env bash
# End-to-end check of the PayPal flows through PublicApi alone (sandbox test card; no secrets in this file).
# Usage: BASE=https://localhost:18563 ./scripts/verify-paypal.sh
set -u
BASE="${BASE:-https://localhost:18563}"
PW='Pass@word1'   # seeded demo password from the existing repo (AuthorizationConstants.DEFAULT_PASSWORD)
C="curl -sk"
jget() { sed -n "s/.*\"$1\":\"\{0,1\}\([^\",}]*\).*/\1/p" | head -1; }
tok() { $C -X POST "$BASE/api/authenticate" -H 'Content-Type: application/json' -d "{\"username\":\"$1\",\"password\":\"$PW\"}" | jget token; }
SHOP=$(tok demouser@microsoft.com); ADMIN=$(tok admin@microsoft.com)
H1="Authorization: Bearer $SHOP"; HA="Authorization: Bearer $ADMIN"; J='Content-Type: application/json'
SHIP='"shipTo":{"street":"1 Main St","city":"Austin","state":"TX","country":"US","zipCode":"78701"}'
CARD='{"number":"4111111111111111","expiry":"2030-12","securityCode":"123","name":"Test Shopper"}'
newOrder() { $C -X POST "$BASE/api/orders" -H "$H1" -H "$J" -d "{\"items\":[{\"catalogItemId\":1,\"quantity\":2}],$SHIP}" | jget orderId; }
step() { echo; echo "== $*"; }

step "1 place + pay (one-off card) + fulfil"
O1=$(newOrder); echo "orderId=$O1"
$C -X POST "$BASE/api/orders/$O1/pay" -H "$H1" -H "$J" -d "{\"card\":$CARD}"; echo
echo "-- double-click pay:"; $C -X POST "$BASE/api/orders/$O1/pay" -H "$H1" -H "$J" -d "{\"card\":$CARD}"; echo
$C -X POST "$BASE/api/orders/$O1/fulfil" -H "$H1"; echo "  (shopper fulfil -> expect 403 / empty)"
$C -X POST "$BASE/api/orders/$O1/fulfil" -H "$HA"; echo

step "2 refunds (partial x2, same key repeated, then over-refund)"
$C -X POST "$BASE/api/orders/$O1/refunds" -H "$H1" -H "$J" -d '{"idempotencyKey":"k1","amount":1.00}'; echo
$C -X POST "$BASE/api/orders/$O1/refunds" -H "$H1" -H "$J" -d '{"idempotencyKey":"k1","amount":1.00}'; echo "  (same key: same refundId)"
$C -X POST "$BASE/api/orders/$O1/refunds" -H "$H1" -H "$J" -d '{"idempotencyKey":"k2","amount":1.00}'; echo
$C -X POST "$BASE/api/orders/$O1/refunds" -H "$H1" -H "$J" -d '{"idempotencyKey":"k3","amount":9999.00}'; echo "  (expect 422)"

step "3 save card, list, pay second order with it, delete, pay again must fail"
PM=$($C -X POST "$BASE/api/payment-methods" -H "$H1" -H "$J" -d "$CARD" | tee /dev/stderr | jget paymentMethodId); echo; echo "paymentMethodId=$PM"
$C "$BASE/api/payment-methods" -H "$H1"; echo
O2=$(newOrder); echo "orderId=$O2"
$C -X POST "$BASE/api/orders/$O2/pay" -H "$H1" -H "$J" -d "{\"paymentMethodId\":$PM}"; echo
step "4 cancel the saved-card order (void; no money moved)"
$C -X POST "$BASE/api/orders/$O2/cancel" -H "$HA"; echo
$C -X DELETE "$BASE/api/payment-methods/$PM" -H "$H1" -w "delete -> %{http_code}\n"
$C "$BASE/api/payment-methods" -H "$H1"; echo
O3=$(newOrder)
$C -X POST "$BASE/api/orders/$O3/pay" -H "$H1" -H "$J" -d "{\"paymentMethodId\":$PM}"; echo "  (deleted card: expect 404)"

step "5 my-orders + reconciliation"
$C "$BASE/api/my-orders" -H "$H1"; echo
FROM=$(date -u -d '-2 days' +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || date -u -v-2d +%Y-%m-%dT%H:%M:%SZ); TO=$(date -u -d '+1 day' +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || date -u -v+1d +%Y-%m-%dT%H:%M:%SZ)
$C "$BASE/api/reconciliation?from=$FROM&to=$TO" -H "$HA"; echo
