# PayPal payments and saved cards (PublicApi)

Additive capability on top of the catalog/basket/order flow. PayPal sandbox only (the SDK declares no live server).
Code: `src/Infrastructure/Payments` (PayPal gateway + services), `src/PublicApi/PaymentEndpoints` (HTTP surface),
`src/ApplicationCore/Entities/PaymentAggregate` (payment state), migration `OrderPayments`.
The PayPal Server SDK is referenced as a project from the plugin checkout (`..\marketplace\plugins\paypal-server-sdk\sdk\dotnet`);
re-point that `ProjectReference` in `src/Infrastructure/Infrastructure.csproj` if the plugin lives elsewhere. See `pay-pal-server-sdk-plan.md` for the contract sheet.

## Configuration (section `PayPal:`)

| Key | Source |
| --- | --- |
| `PayPal:ClientId` | user-secrets (from `PAYPAL_CLIENT_ID`) |
| `PayPal:ClientSecret` | user-secrets (from `PAYPAL_CLIENT_SECRET`) |
| `PayPal:Environment` | `sandbox` (from `PAYPAL_ENVIRONMENT`) |
| `PayPal:Currency` | ISO code, e.g. `USD` (from `PAYPAL_CURRENCY`) |
| `PayPal:BaseUrl` | optional; used verbatim as the API base for every call, token request included |

```powershell
cd src/PublicApi
dotnet user-secrets set "PayPal:ClientId"     $env:PAYPAL_CLIENT_ID
dotnet user-secrets set "PayPal:ClientSecret" $env:PAYPAL_CLIENT_SECRET
dotnet user-secrets set "PayPal:Environment"  $env:PAYPAL_ENVIRONMENT
dotnet user-secrets set "PayPal:Currency"     $env:PAYPAL_CURRENCY
```

The host refuses to start when a key is blank. Card details are held in memory for one call and never stored or logged
(the database keeps vault token ids, brand, last four, expiry, and PayPal ids/statuses/amounts only).

## Run

```powershell
$env:ASPNETCORE_ENVIRONMENT="Development"; $env:DOTNET_ROLL_FORWARD="Major"
$env:ASPNETCORE_URLS="https://localhost:<port>"      # your assigned port block
$env:UseOnlyInMemoryDatabase="true"                   # or leave unset to use SQL Server LocalDB (migration is applied at start)
dotnet run --project src/PublicApi
```

## Verify end to end (curl; `-k` for the dev certificate)

```bash
B=https://localhost:<port>
tok() { curl -sk -X POST $B/api/authenticate -H 'Content-Type: application/json' -d "{\"username\":\"$1\",\"password\":\"Pass@word1\"}" | sed -E 's/.*"token":"([^"]+)".*/\1/'; }
U="Authorization: Bearer $(tok demouser@microsoft.com)"; A="Authorization: Bearer $(tok admin@microsoft.com)"; J='Content-Type: application/json'
CARD='{"name":"Test Shopper","number":"4111111111111111","expiry":"2030-12","securityCode":"123","billingAddress":{"addressLine1":"1 Main St","adminArea2":"San Jose","adminArea1":"CA","postalCode":"95131","countryCode":"US"}}'

# 1. place an order (catalog item ids from /api/catalog-items)
curl -sk -X POST $B/api/orders -H "$U" -H "$J" -d '{"items":[{"catalogItemId":1,"quantity":2},{"catalogItemId":2,"quantity":1}]}'   # -> orderId
# 2. authorize (hold) with a one-off card; repeating this call does not authorize twice
curl -sk -X POST $B/api/orders/1/pay -H "$U" -H "$J" -d "{\"card\":$CARD}"
# 3. operator fulfils: capture; payment now shows capturedAmount, payPalFee, netAmount
curl -sk -X POST $B/api/orders/1/fulfil -H "$A"
# 4. refunds: partial then the rest; same idempotencyKey replays, different keys are separate refunds, never beyond the capture
curl -sk -X POST $B/api/orders/1/refunds -H "$U" -H "$J" -d '{"amount":10.00,"idempotencyKey":"r1"}'    # -> refundId
curl -sk -X POST $B/api/orders/1/refunds -H "$U" -H "$J" -d '{"amount":10.00,"idempotencyKey":"r1"}'    # same refund, 200
curl -sk -X POST $B/api/orders/1/refunds -H "$U" -H "$J" -d '{"idempotencyKey":"r2"}'                   # remainder
# 5. saved card: save, list, pay a second order with it, then delete
curl -sk -X POST $B/api/payment-methods -H "$U" -H "$J" -d "$CARD"                                     # -> paymentMethodId
curl -sk $B/api/payment-methods -H "$U"
curl -sk -X POST $B/api/orders -H "$U" -H "$J" -d '{"items":[{"catalogItemId":3,"quantity":1}]}'
curl -sk -X POST $B/api/orders/2/pay -H "$U" -H "$J" -d '{"paymentMethodId":"<paymentMethodId>"}'
# 6. cancel before fulfilment releases the hold
curl -sk -X POST $B/api/orders/2/cancel -H "$A"
curl -sk -X DELETE $B/api/payment-methods/<paymentMethodId> -H "$U"                                     # 204; then pay with it -> 404
# 7. my orders and reconciliation (operator; PayPal reporting lags, an empty/partial range is expected right after a payment)
curl -sk $B/api/my-orders -H "$U"
curl -sk "$B/api/reconciliation?from=2026-12-01T00:00:00Z&to=2026-12-30T00:00:00Z" -H "$A"
```

Error mapping: 400 bad input, 402 card declined, 404 not yours / unknown, 409 wrong state or unrenewable authorization,
422 refused (e.g. refund beyond the captured amount, 3-D Secure/payer action required), 502 PayPal unavailable or outcome unknown
(repeat the same request; it settles against PayPal's record).

Tests: `dotnet test tests/UnitTests --filter "FullyQualifiedName~Payments"` (PayPal stubbed at the SDK's HttpClient seam: amounts, BaseUrl, idempotency,
dropped connections, stale-authorization renewal, refunds).
