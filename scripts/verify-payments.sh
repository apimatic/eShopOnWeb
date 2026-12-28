#!/usr/bin/env bash
# End-to-end check of the PayPal flows through PublicApi alone (sandbox test card only; no secrets here).
# Usage: API=https://localhost:58463 ./scripts/verify-payments.sh
set -u
API="${API:-https://localhost:58463}"
CURL="curl -sk"
CARD='{"number":"4111111111111111","expiry":"2030-12","securityCode":"123","name":"Test Shopper","billingAddress":{"addressLine1":"1 Main St","city":"San Jose","state":"CA","postalCode":"95131","countryCode":"US"}}'

jget() { sed -n "s/.*\"$1\":\"\\{0,1\\}\\([^\",}]*\\).*/\\1/p" | head -1; }
token() { $CURL -X POST "$API/api/authenticate" -H 'Content-Type: application/json' -d "{\"username\":\"$1\",\"password\":\"Pass@word1\"}" | jget token; }
call() { # method path token [body] [extra header]
  local m=$1 p=$2 t=$3 b=${4:-} h=${5:-X-Noop:1}
  if [ -n "$b" ]; then $CURL -w '\n[HTTP %{http_code}]\n' -X "$m" "$API$p" -H "Authorization: Bearer $t" -H 'Content-Type: application/json' -H "$h" -d "$b"
  else $CURL -w '\n[HTTP %{http_code}]\n' -X "$m" "$API$p" -H "Authorization: Bearer $t" -H "$h"; fi
}

SHOPPER=$(token demouser@microsoft.com); ADMIN=$(token admin@microsoft.com)
[ -n "$SHOPPER" ] && [ -n "$ADMIN" ] || { echo "could not get tokens"; exit 1; }

echo "== 1. place order A"; R=$(call POST /api/orders "$SHOPPER" '{"items":[{"catalogItemId":1,"quantity":2},{"catalogItemId":2,"quantity":1}]}'); echo "$R"; A=$(echo "$R" | jget orderId)
echo "== 2. pay A with a one-off card (authorize)"; call POST /api/orders/$A/pay "$SHOPPER" "{\"card\":$CARD}"
echo "== 2b. double-click pay A (must be the same authorization)"; call POST /api/orders/$A/pay "$SHOPPER" "{\"card\":$CARD}"
echo "== 3. fulfil A (capture) as operator"; call POST /api/orders/$A/fulfil "$ADMIN"
echo "== 3b. shopper may not fulfil"; call POST /api/orders/$A/fulfil "$SHOPPER" | tail -1
echo "== 4. partial refund 1.00 (key k1), repeated (same key), then another (key k2)"
call POST /api/orders/$A/refunds "$SHOPPER" '{"idempotencyKey":"k1","amount":1.00}'
call POST /api/orders/$A/refunds "$SHOPPER" '{"idempotencyKey":"k1","amount":1.00}'
call POST /api/orders/$A/refunds "$SHOPPER" '{"idempotencyKey":"k2","amount":1.00}'
echo "== 4b. refund beyond captured is refused"; call POST /api/orders/$A/refunds "$SHOPPER" '{"idempotencyKey":"k3","amount":100000.00}'
echo "== 5. save a card"; R=$(call POST /api/payment-methods "$SHOPPER" "{\"card\":$CARD}"); echo "$R"; PM=$(echo "$R" | jget paymentMethodId)
echo "== 5b. list saved cards"; call GET /api/payment-methods "$SHOPPER"
echo "== 6. place order B, pay with the saved card"; R=$(call POST /api/orders "$SHOPPER" '{"items":[{"catalogItemId":3,"quantity":1}]}'); B=$(echo "$R" | jget orderId)
call POST /api/orders/$B/pay "$SHOPPER" "{\"paymentMethodId\":\"$PM\"}"
echo "== 7. cancel B (void the hold)"; call POST /api/orders/$B/cancel "$ADMIN"
echo "== 8. another shopper cannot see/use the card or the order"; OTHER=$(token admin@microsoft.com)
call GET /api/payment-methods "$OTHER"; call DELETE /api/payment-methods/$PM "$OTHER" | tail -1; call POST /api/orders/$A/refunds "$OTHER" '{"idempotencyKey":"x","amount":1.00}' | tail -1
echo "== 9. delete the saved card, then it is gone and unusable"; call DELETE /api/payment-methods/$PM "$SHOPPER" | tail -1; call GET /api/payment-methods "$SHOPPER"
R=$(call POST /api/orders "$SHOPPER" '{"items":[{"catalogItemId":3,"quantity":1}]}'); C=$(echo "$R" | jget orderId); call POST /api/orders/$C/pay "$SHOPPER" "{\"paymentMethodId\":\"$PM\"}" | tail -2
echo "== 10. my orders"; call GET /api/my-orders "$SHOPPER"
echo "== 11. reconciliation (a just-created range may legitimately be empty: PayPal reporting lags)"
FROM=$(date -u -d '-2 days' +%Y-%m-%dT%H:%M:%SZ); TO=$(date -u +%Y-%m-%dT%H:%M:%SZ)
call GET "/api/reconciliation?from=$FROM&to=$TO" "$ADMIN"
