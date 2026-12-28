# PayPal payments & saved cards (PublicApi)

All endpoints are on `src/PublicApi` (JWT). Settings bind from the `PayPal:` section
(`ClientId`, `ClientSecret`, `Environment`, `Currency`, optional `BaseUrl` override). The host refuses to start if they are missing.

## One-time setup (secrets stay out of the repo)

```bash
cd src/PublicApi
dotnet user-secrets set "PayPal:ClientId"     "$PAYPAL_CLIENT_ID"
dotnet user-secrets set "PayPal:ClientSecret" "$PAYPAL_CLIENT_SECRET"
dotnet user-secrets set "PayPal:Environment"  "$PAYPAL_ENVIRONMENT"   # Sandbox
dotnet user-secrets set "PayPal:Currency"     "$PAYPAL_CURRENCY"      # e.g. USD
```

Run (this machine: SDK 10 / runtime 8 missing → roll forward; in-memory DB needs no SQL Server):

```bash
export DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true
dotnet run --project src/PublicApi --launch-profile PublicApi    # https://localhost:59163
```

With SQL Server/LocalDB the `AddPayments` migration creates the new tables (`OrderPayments`, `PaymentRefunds`, `SavedCards`).
The SDK is referenced by a local path to the paypal-server-sdk plugin (`dotnet add reference`); re-point it on another machine.

## Verify end to end

Tokens: `POST /api/authenticate {"username":"demouser@microsoft.com","password":"Pass@word1"}` (shopper) and `admin@microsoft.com` (operator).

1. Place order: `POST /api/orders {"items":[{"catalogItemId":1,"quantity":2}]}` → `orderId`, status `AwaitingPayment`.
2. Authorize: `POST /api/orders/{id}/pay {"card":{"number":"4111111111111111","expiry":"12/2030","securityCode":"123","name":"A B"}}` → status `Authorized`, authorization id (hold only). Repeat/double-click → same response, one hold.
3. Fulfil (admin): `POST /api/orders/{id}/fulfil` → `Fulfilled`, `payment.capture` has captured amount, `payPalFee`, `netAmount`.
4. Refund (shopper): `POST /api/orders/{id}/refunds {"amount":10.00,"idempotencyKey":"k1"}` → `refundId`; same key again → same refund; another key → another partial refund; exceeding the capture → 422.
5. Saved card: `POST /api/payment-methods {"number":"4111111111111111","expiry":"2030-12","securityCode":"123"}` → `paymentMethodId`; place another order and pay with `{"paymentMethodId":"…"}`.
6. Cancel (admin) an `Authorized` order: `POST /api/orders/{id}/cancel` → `Cancelled`, authorization `VOIDED`.
7. `DELETE /api/payment-methods/{id}` → gone from `GET /api/payment-methods`, paying with it → 404. Other shoppers get 404 for your cards/orders.
8. `GET /api/my-orders`; admin `GET /api/reconciliation?from=2026-12-01T00:00:00Z&to=2026-12-31T00:00:00Z` (PayPal reporting lags: an empty/partial result right after paying is expected; `truncated` says whether the walk was cut short).
