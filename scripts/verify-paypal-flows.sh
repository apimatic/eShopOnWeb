#!/usr/bin/env bash
# End-to-end check of the PayPal flows through PublicApi only. Uses PayPal's sandbox test card; no secrets in this file.
# Usage: scripts/verify-paypal-flows.sh [https://localhost:18383]
set -u
BASE="${1:-https://localhost:18383}/api"
PW='Pass@word1'   # the seeded demo password of the sample app
j() { python -c "import sys,json; d=json.load(sys.stdin); print(eval(sys.argv[1]))" "$1"; }
tok() { curl -sk -X POST "$BASE/authenticate" -H 'Content-Type: application/json' -d "{\"username\":\"$1\",\"password\":\"$PW\"}" | j "d['token']"; }
call() { # method path token [body]
  local m=$1 p=$2 t=$3 b=${4:-}
  if [ -n "$b" ]; then curl -sk -X "$m" "$BASE$p" -H "Authorization: Bearer $t" -H 'Content-Type: application/json' -d "$b" -w '\n%{http_code}'
  else curl -sk -X "$m" "$BASE$p" -H "Authorization: Bearer $t" -w '\n%{http_code}'; fi
}
body() { sed '$d'; }
code() { tail -n1; }
step() { echo; echo "== $*"; }
CARD='{"number":"4111111111111111","expiry":"2030-12","securityCode":"123","name":"Test Shopper"}'

U=$(tok demouser@microsoft.com); A=$(tok admin@microsoft.com)
ITEMS='{"items":[{"catalogItemId":5,"quantity":2},{"catalogItemId":4,"quantity":1}]}'   # 2 x 8.50 + 1 x 12.00 = 29.00

step "1. Place an order and pay with a one-off card (authorize only)"
O1=$(call POST /orders "$U" "$ITEMS" | body | j "d['orderId']"); echo "orderId=$O1"
call POST /orders/$O1/pay "$U" "{\"card\":$CARD}" | body | j "d['payment']['state'], d['payment']['authorizationId'], d['payment']['amount']"
echo "double click -> same authorization:"; call POST /orders/$O1/pay "$U" "{\"card\":$CARD}" | body | j "d['payment']['authorizationId']"

step "2. Cancel before fulfilment (admin) releases the hold"
call POST /orders/$O1/fulfil "$U" | code | sed 's/^/shopper fulfil -> HTTP /'
call POST /orders/$O1/cancel "$A" | body | j "d['payment']['state'], d['payment']['voidStatus']"

step "3. Save a card, pay a second order with it, fulfil, refund"
PM=$(call POST /payment-methods "$U" "$CARD" | tee /dev/stderr | body | j "d['paymentMethodId']"); echo; echo "paymentMethodId=$PM"
call GET /payment-methods "$U" | body
O2=$(call POST /orders "$U" "$ITEMS" | body | j "d['orderId']")
call POST /orders/$O2/pay "$U" "{\"paymentMethodId\":\"$PM\"}" | body | j "d['payment']['state'], d['payment']['authorizationId']"
call POST /orders/$O2/fulfil "$A" | body | j "(d['payment']['state'], d['payment']['capturedAmount'], 'fee', d['payment']['payPalFee'], 'net', d['payment']['netAmount'])"
echo "refund 5.00 (key a):";   call POST /orders/$O2/refunds "$U" '{"idempotencyKey":"a","amount":5.00}' | body | j "d['refundId'], d['refundableAmount']"
echo "repeat key a:";          call POST /orders/$O2/refunds "$U" '{"idempotencyKey":"a","amount":5.00}' | body | j "d['refundId'], d['refundableAmount']"
echo "second partial (key b):";call POST /orders/$O2/refunds "$U" '{"idempotencyKey":"b","amount":3.00}' | body | j "d['refundId'], d['refundableAmount']"
echo "more than captured:";    call POST /orders/$O2/refunds "$U" '{"idempotencyKey":"c","amount":100}' | code | sed 's/^/HTTP /'

step "4. Another shopper (the admin account, as a shopper) cannot see or use any of it"
call GET /payment-methods "$A" | body
call POST /orders/$O2/refunds "$A" '{"idempotencyKey":"x"}' | code | sed 's/^/refund foreign order -> HTTP /'
O3=$(call POST /orders "$A" "$ITEMS" | body | j "d['orderId']")
call POST /orders/$O3/pay "$A" "{\"paymentMethodId\":\"$PM\"}" | code | sed 's/^/pay with foreign card -> HTTP /'
call DELETE /payment-methods/$PM "$A" | code | sed 's/^/delete foreign card -> HTTP /'

step "5. Delete the saved card: gone from the list and unusable"
call DELETE /payment-methods/$PM "$U" | code | sed 's/^/delete -> HTTP /'
call GET /payment-methods "$U" | body
O4=$(call POST /orders "$U" "$ITEMS" | body | j "d['orderId']")
call POST /orders/$O4/pay "$U" "{\"paymentMethodId\":\"$PM\"}" | code | sed 's/^/pay with deleted card -> HTTP /'

step "6. My orders and reconciliation (an empty PayPal range is normal in the sandbox)"
call GET /my-orders "$U" | body | j "[(o['orderId'], o['payment']['state']) for o in d['orders']]"
FROM=$(date -u -d '-2 days' +%Y-%m-%dT%H:%M:%SZ); TO=$(date -u -d '+1 day' +%Y-%m-%dT%H:%M:%SZ)
call GET "/reconciliation?from=$FROM&to=$TO" "$A" | body | j "{k: d[k] for k in ['complete','windowsSearched','pagesFetched','payPalTransactionCount']}, [(u['orderId'],u['state']) for u in d['inEshopNotInPayPal']]"
