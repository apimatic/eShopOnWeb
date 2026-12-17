# PublicApi

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Payments and saved cards (PayPal)

Payment endpoints are JWT-authenticated and live under `/api/`.

### Configuration

Bind the `PayPal` section (values may come from user-secrets or environment variables):

- `PayPal:ClientId` (`PAYPAL_CLIENT_ID`)
- `PayPal:ClientSecret` (`PAYPAL_CLIENT_SECRET`)
- `PayPal:Environment` (`PAYPAL_ENVIRONMENT`, `sandbox` or `live`)
- `PayPal:Currency` (`PAYPAL_CURRENCY`)
- `PayPal:BaseUrl` (optional override used for every PayPal call, including OAuth)

Never put credential values in `appsettings*.json` or source control.

### Endpoints

Shopper endpoints (any authenticated user, scoped to the caller):

- `POST /api/orders` — body `{ "items": [ { "catalogItemId": 1, "quantity": 1 } ] }` (optional `shippingAddress`). Returns top-level `orderId`; order starts `AwaitingPayment`.
- `POST /api/orders/{orderId}/pay` — authorize the order total. Body is either `{ "card": { "number", "expiry", "securityCode", "name", "billingAddress" } }` or `{ "paymentMethodId": 123 }`. Idempotent while authorized/captured.
- `POST /api/orders/{orderId}/refunds` — refund a fulfilled order, in full (`amount` omitted) or in part (`amount`). Caller idempotency key in body `idempotencyKey` or header `Idempotency-Key`. Returns top-level `refundId`.
- `GET /api/my-orders` — caller's orders with payment state.
- `POST /api/payment-methods` — save a card. Body contains card details (flat or under `card`), optional `alias`. Returns top-level `paymentMethodId`; only brand, last4, expiry and cardholder name are stored/returned.
- `GET /api/payment-methods` — caller's saved cards.
- `DELETE /api/payment-methods/{paymentMethodId}` — remove a saved card from the caller's list and revoke it at PayPal.

Operator endpoints (JWT with `Administrators` role):

- `POST /api/orders/{orderId}/fulfil` — capture the authorized payment. Renews a stale authorization with PayPal reauthorization; returns captured amount, PayPal fee and net amount. Fails with `AUTHORIZATION_NOT_RENEWABLE` when the authorization can no longer be renewed.
- `POST /api/orders/{orderId}/cancel` — void the authorization before fulfilment.
- `GET /api/reconciliation?from={iso8601}&to={iso8601}` — PayPal transaction report for the full range (paginated and chunked into <=31-day windows), matched against eShop orders; returns `paypalTransactions`, `eshopOrders`, `matched`, `unmatchedPaypalTransactions`, `unmatchedEshopOrders` and `summary`.

### Local run

```powershell
$env:UseOnlyInMemoryDatabase = "true"
dotnet run --project src/PublicApi --no-build
```

Get a bearer token from `POST https://localhost:50163/api/authenticate` with the seeded demo/admin user, then call the endpoints above. Full payment flows are verifiable against PayPal sandbox with direct card payments; no browser approval step is required.
