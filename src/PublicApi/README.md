# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Payments (PayPal) and saved cards

Card payments are processed by PayPal through the PayPal Server SDK. Money is **held** when the shopper pays,
**taken** when an operator fulfils the order, **released** if the order is cancelled before fulfilment, and
**returned** by refunds after fulfilment. Cards can be saved (vaulted at PayPal) and reused; the app stores only
PayPal's vault reference, brand, last digits and expiry — never a card number or security code.

| Method | Route | Who | What |
| --- | --- | --- | --- |
| POST | `/api/orders` | shopper | Place an order from `items: [{ catalogItemId, quantity }]` (optional `shipToAddress`). Returns `orderId`; status `AwaitingPayment`. |
| POST | `/api/orders/{orderId}/pay` | shopper (own order) | Authorize the order total. Body: `{ "card": { number, expiry: "YYYY-MM", securityCode, name, billingAddress: { line1, city, state, postalCode, countryCode } } }` **or** `{ "paymentMethodId": 1 }`. |
| POST | `/api/orders/{orderId}/fulfil` | Administrators | Capture the held money (a stale hold is renewed first). Payment shows captured amount, PayPal fee and net. |
| POST | `/api/orders/{orderId}/cancel` | Administrators | Before fulfilment: void the hold. |
| POST | `/api/orders/{orderId}/refunds` | shopper (own order) | `{ "amount": 5.00, "idempotencyKey": "..." }` (omit `amount` for the remainder; key may also be sent as the `Idempotency-Key` header). Returns `refundId`. Same key ⇒ same refund. |
| GET | `/api/my-orders` | shopper | The caller's orders with payment state. |
| POST | `/api/payment-methods` | shopper | Save a card (same card fields as above, top level). Returns `paymentMethodId`. |
| GET | `/api/payment-methods` | shopper | The caller's saved cards. |
| DELETE | `/api/payment-methods/{paymentMethodId}` | shopper | Remove a saved card (from PayPal's vault too). |
| GET | `/api/reconciliation?from=…&to=…` | Administrators | PayPal's transaction records for the range (every page, ≤31-day windows) matched against eShop payments: `matched`, `unknownToEshop`, `missingFromPayPal`, `complete`. |

Errors use the existing `{ "StatusCode", "Message" }` body: 400 invalid input, 402 declined, 404 not found / not yours,
409 state conflict or an operation already in progress (also an authorization that expired and cannot be renewed —
the message says what the operator should do), 422 PayPal refused the request (message carries PayPal's `debug_id`),
502 PayPal unavailable, 503 outcome unknown — repeat the same request; it settles without charging or refunding twice.

### Configuration

Settings bind from the `PayPal:` section. Nothing is hard-coded; in development keep them in user-secrets:

```bash
cd src/PublicApi
dotnet user-secrets set "PayPal:ClientId"     "<client id>"
dotnet user-secrets set "PayPal:ClientSecret" "<secret>"
dotnet user-secrets set "PayPal:Environment"  "sandbox"
dotnet user-secrets set "PayPal:Currency"     "USD"
# optional: dotnet user-secrets set "PayPal:BaseUrl" "https://…"   (used verbatim for every call, incl. the token request)
```

In other environments use environment variables (`PayPal__ClientId`, …) or a secret store. The host refuses to start
when a required setting is missing.

The SDK is referenced as a project from the PayPal Server SDK plugin installation
(`src/Infrastructure/Infrastructure.csproj`); re-point that `ProjectReference` if the plugin lives elsewhere on your machine.

SQL Server deployments: apply the `AddPaymentsAndSavedCards` migration (`src/Infrastructure/Data/Migrations`) to the
catalog database.
