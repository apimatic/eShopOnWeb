# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Card payments run through PayPal (sandbox) using the PayPal Server SDK. Flow: place order -> pay (authorize/hold) -> fulfil (capture) -> cancel (void) or refund.

### Configuration (secrets never go in the repo)

Settings bind from the `PayPal:` section: `PayPal:ClientId`, `PayPal:ClientSecret`, `PayPal:Environment` (`sandbox`), `PayPal:Currency`, optional `PayPal:BaseUrl` (when set, used verbatim for every PayPal call, token request included). The host refuses to start if the credentials or currency are missing.

```
cd src/PublicApi
dotnet user-secrets set "PayPal:ClientId"     "<sandbox client id>"
dotnet user-secrets set "PayPal:ClientSecret" "<sandbox secret>"
dotnet user-secrets set "PayPal:Environment"  "sandbox"
dotnet user-secrets set "PayPal:Currency"     "USD"
```

The SDK project is referenced by path from the PayPal plugin (`PublicApi.csproj`); re-point that `ProjectReference` on another machine. Build with the .NET 10 SDK (`global.json` rolls forward) and run with `DOTNET_ROLL_FORWARD=Major`.

### Endpoints (JWT; `fulfil`, `cancel`, `reconciliation` need the Administrators role)

| Endpoint | Purpose |
| --- | --- |
| `POST /api/orders` `{items:[{catalogItemId,quantity}]}` | place an order (`orderId`) |
| `POST /api/orders/{id}/pay` `{card:{...}}` or `{paymentMethodId}` | authorize the order total |
| `POST /api/orders/{id}/fulfil` | capture; returns captured amount, PayPal fee, net |
| `POST /api/orders/{id}/cancel` | void the hold before fulfilment |
| `POST /api/orders/{id}/refunds` `{amount?, idempotencyKey}` | refund (`refundId`), partial or full |
| `GET /api/my-orders` | caller's orders with payment state |
| `GET /api/reconciliation?from=&to=` | PayPal transactions vs eShop orders |
| `POST/GET /api/payment-methods`, `DELETE /api/payment-methods/{id}` | saved cards (`paymentMethodId`) |

### Verify it yourself

1. Start the API (`UseOnlyInMemoryDatabase=true` avoids needing SQL Server): `ASPNETCORE_URLS="https://localhost:18143;http://localhost:18144" dotnet run --no-launch-profile` from `src/PublicApi`.
2. Tokens: `POST /api/authenticate` with `demouser@microsoft.com` / `Pass@word1` (shopper) and `admin@microsoft.com` / `Pass@word1` (operator).
3. Shopper: `POST /api/orders` with `{"items":[{"catalogItemId":1,"quantity":2}]}`.
4. Shopper: `POST /api/orders/{id}/pay` with `{"card":{"name":"Test","number":"4111111111111111","expiry":"2030-12","securityCode":"123","billingAddress":{"addressLine1":"1 Main St","city":"San Jose","state":"CA","postalCode":"95131","countryCode":"US"}}}` -> `Authorized`, with `authorizationId`.
5. Operator: `POST /api/orders/{id}/fulfil` -> `Fulfilled` with `capturedAmount`, `payPalFee`, `netAmount`.
6. Shopper: `POST /api/orders/{id}/refunds` `{"amount":10,"idempotencyKey":"a"}`; repeat the same key (same refund), then a new key; an amount beyond what is left returns 422.
7. Saved card: `POST /api/payment-methods` with the card (`expiry` `YYYY-MM`, `MM/YY` or `MM/YYYY`), then `GET /api/payment-methods`; place a second order and pay with `{"paymentMethodId":"<id>"}`.
8. Cancel: pay another order, then operator `POST /api/orders/{id}/cancel` -> hold released (`VOIDED`).
9. `DELETE /api/payment-methods/{id}`; it is no longer listed and paying with it returns 404. Another shopper (or the admin) gets 404 for your cards and orders.
10. Reconciliation: `GET /api/reconciliation?from=2026-12-01T00:00:00Z&to=2026-12-29T00:00:00Z` (operator). PayPal reporting lags up to about 3 hours, so very recent payments may only show under `shopOnly`.
