# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Payments (PayPal)

Orders placed through this API can be paid with a card via PayPal: the money is **held** (authorized) at
`/pay`, **taken** (captured) at `/fulfil`, **released** (voided) at `/cancel`, and **returned** at `/refunds`.
Cards can be saved in the PayPal vault and reused; this app stores only the vault token id, brand, last
digits and expiry — never card numbers.

| Method & route | Who | Notes |
| --- | --- | --- |
| `POST /api/orders` | shopper | `{"items":[{"catalogItemId":1,"quantity":2}]}` → `orderId`; prices from the catalog |
| `POST /api/orders/{orderId}/pay` | owner | `{"card":{number,expiry:"YYYY-MM",securityCode,name?,billingAddress?}}` **or** `{"paymentMethodId":n}`; 200 authorized, 402 declined, 202 outcome unknown (repeat to settle) |
| `POST /api/orders/{orderId}/fulfil` | Administrators | captures; response shows captured amount, PayPal fee and net; renews a stale hold, 409 `AUTHORIZATION_NOT_RENEWABLE` when it cannot |
| `POST /api/orders/{orderId}/cancel` | Administrators | voids the hold |
| `POST /api/orders/{orderId}/refunds` | owner | `Idempotency-Key` header (or `idempotencyKey`) required; `{"amount":5.00}` or `{}` for the rest → `refundId` |
| `GET /api/my-orders` | shopper | caller's orders with payment state |
| `POST /api/payment-methods` | shopper | `{"card":{...},"alias":"..."}` (optional `Idempotency-Key`) → `paymentMethodId` |
| `GET /api/payment-methods` · `DELETE /api/payment-methods/{id}` | owner | |
| `GET /api/reconciliation?from=…&to=…` | Administrators | ISO-8601; lines PayPal's transaction records up against eShop payments |

Configuration (section `PayPal`; the host refuses to start when a required key is missing):
`PayPal:ClientId`, `PayPal:ClientSecret`, `PayPal:Environment` (`sandbox`), `PayPal:Currency` (e.g. `USD`),
optional `PayPal:BaseUrl` (used verbatim for every PayPal call, the token request included). The
`PAYPAL_CLIENT_ID` / `PAYPAL_CLIENT_SECRET` / `PAYPAL_ENVIRONMENT` / `PAYPAL_CURRENCY` / `PAYPAL_BASE_URL`
environment variables feed the same keys. Keep secrets in user-secrets locally:

```bash
dotnet user-secrets set "PayPal:ClientId" "$PAYPAL_CLIENT_ID" --project src/PublicApi
dotnet user-secrets set "PayPal:ClientSecret" "$PAYPAL_CLIENT_SECRET" --project src/PublicApi
dotnet user-secrets set "PayPal:Environment" "$PAYPAL_ENVIRONMENT" --project src/PublicApi
dotnet user-secrets set "PayPal:Currency" "$PAYPAL_CURRENCY" --project src/PublicApi
```

The PayPal SDK is referenced as a project from the locally installed `paypal-server-sdk` plugin
(`src/Infrastructure/Infrastructure.csproj`); a machine without the plugin at that path must re-point the
reference. The SDK requires the .NET 10 SDK to build (`global.json` rolls forward).
