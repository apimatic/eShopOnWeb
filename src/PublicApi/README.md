# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Payments (PayPal) and saved cards

`OrderEndpoints`, `PaymentMethodEndpoints` and `ReconciliationEndpoints` take real payments through PayPal
(PayPal Server SDK, referenced from `src/Infrastructure`). All of them use JWT auth (get a token from
`POST /api/authenticate`). Operator routes require the `Administrators` role.

| Route | Who | What |
| --- | --- | --- |
| `POST /api/orders` | shopper | Place an order: `{ "items": [{ "catalogItemId": 1, "quantity": 2 }] }` (prices come from the catalog). Returns `orderId`. |
| `POST /api/orders/{orderId}/pay` | shopper | Authorize (hold) the order total: `{ "card": { "number", "expiry": "YYYY-MM", "securityCode", "name", "billingAddress": { ..., "countryCode": "US" } } }` **or** `{ "paymentMethodId": 1 }`. |
| `POST /api/orders/{orderId}/fulfil` | operator | Capture the hold (reauthorizes a stale hold first). Shows captured amount, PayPal fee and net. |
| `POST /api/orders/{orderId}/cancel` | operator | Void the hold before fulfilment. |
| `POST /api/orders/{orderId}/refunds` | shopper | `{ "amount": 5.00, "idempotencyKey": "..." }` (or an `Idempotency-Key` header; omit `amount` for everything left). Returns `refundId`. |
| `GET /api/my-orders` | shopper | Own orders with their payment state. |
| `POST /api/payment-methods` | shopper | Save a card (vaulted at PayPal): `{ "card": { ... }, "alias": "..." }`. Returns `paymentMethodId`. |
| `GET /api/payment-methods` | shopper | Own saved cards (brand, last digits, expiry, alias). |
| `DELETE /api/payment-methods/{paymentMethodId}` | shopper | Remove a saved card (also from PayPal's vault). |
| `GET /api/reconciliation?from=&to=` | operator | PayPal's transactions for the range (all pages, 31-day windows) matched against eShop orders. |

Repeating a payment action never moves money twice: each action is claimed in the database first and sent
with a stored `PayPal-Request-Id`. A `503 OutcomeUnknown` answer means PayPal may have acted. Repeat the same
request to settle it.

### Configuration

Settings bind from the `PayPal:` section. Nothing is hard-coded, and the host refuses to start when a
required value is missing:

| Key | Required | Notes |
| --- | --- | --- |
| `PayPal:ClientId` | yes | REST app client id |
| `PayPal:ClientSecret` | yes | REST app secret |
| `PayPal:Environment` | yes | `Sandbox` (the only environment the SDK declares) |
| `PayPal:Currency` | yes | ISO-4217, e.g. `USD` |
| `PayPal:BaseUrl` | no | When set, the base address for **every** PayPal call, including the OAuth token request |

For local development, keep them in user-secrets (never in a file in this repository):

```bash
dotnet user-secrets set "PayPal:ClientId" "$PAYPAL_CLIENT_ID" --project src/PublicApi
dotnet user-secrets set "PayPal:ClientSecret" "$PAYPAL_CLIENT_SECRET" --project src/PublicApi
dotnet user-secrets set "PayPal:Environment" "$PAYPAL_ENVIRONMENT" --project src/PublicApi
dotnet user-secrets set "PayPal:Currency" "$PAYPAL_CURRENCY" --project src/PublicApi
```

The `PAYPAL_CLIENT_ID`, `PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT`, `PAYPAL_CURRENCY` and `PAYPAL_BASE_URL`
environment variables, when set, are also mapped onto those keys.

### Build note

The PayPal Server SDK is not on NuGet. It ships as source inside the `paypal-server-sdk` Claude Code plugin,
and `src/Infrastructure/Infrastructure.csproj` references it through the `PayPalServerSdkProject` MSBuild
property. Point that property at your copy (`dotnet build -p:PayPalServerSdkProject=<path>/PayPalServerSdk.csproj`)
if the plugin is installed elsewhere. The SDK project needs the .NET 10 SDK to build (`global.json` rolls
forward), and the apps keep targeting `net8.0`.
