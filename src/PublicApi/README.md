# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Endpoints (JWT; fulfil / cancel / reconciliation need the `Administrators` role): `POST /api/orders`, `POST /api/orders/{id}/pay`,
`POST /api/orders/{id}/fulfil`, `POST /api/orders/{id}/cancel`, `POST /api/orders/{id}/refunds`, `GET /api/my-orders`,
`GET /api/reconciliation?from=&to=`, `POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.

Configuration (section `PayPal:`; none of it is committed): `ClientId`, `ClientSecret`, `Environment`, `Currency`, optional `BaseUrl`
(used verbatim for every PayPal call, token request included). Load once with user-secrets, e.g.
`dotnet user-secrets set PayPal:ClientId "$PAYPAL_CLIENT_ID"` (same for `ClientSecret`, `Environment`, `Currency`); the app also reads
`PAYPAL_CLIENT_ID`, `PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT`, `PAYPAL_CURRENCY` as a lowest-priority fallback.
The host refuses to start when a credential or the currency is missing. The PayPal Server SDK is referenced as a project from the
`paypal-server-sdk` plugin (path in `PublicApi.csproj`, relative to the folder above this repo); re-point it if the plugin lives elsewhere.
Apply the `AddPayPalPayments` migration (the app does it at startup).

Quick check (sandbox test card Visa 4111 1111 1111 1111, any future expiry/CVC):
1. `POST /api/authenticate` as `demouser@microsoft.com` and as `admin@microsoft.com` (password `Pass@word1`) for two bearer tokens.
2. `POST /api/payment-methods` `{"number":"4111111111111111","expiry":"2030-12","securityCode":"123","name":"Demo"}` -> `paymentMethodId`.
3. `POST /api/orders` `{"shipToAddress":{"street":"1 Main","city":"Redmond","country":"US","zipCode":"98052"},"items":[{"catalogItemId":1,"quantity":2}]}` -> `orderId`.
4. `POST /api/orders/{orderId}/pay` with `{"card":{"number":"4111111111111111","expiry":"2030-12","securityCode":"123"}}` (or `{"paymentMethodId":"..."}`) -> state `Authorized`; repeat it: same result, one hold.
5. Admin: `POST /api/orders/{orderId}/fulfil` -> `Captured` with `capturedAmount`, `payPalFee`, `netAmount`. (Or `.../cancel` instead, before fulfilling, to void the hold.)
6. Shopper: `POST /api/orders/{orderId}/refunds` `{"amount":10.00,"idempotencyKey":"r1"}` -> `refundId`; repeat with `r1` (same refund), or `r2` for a second partial refund; asking beyond the captured amount returns 422.
7. Pay a second order with the saved `paymentMethodId`; `DELETE /api/payment-methods/{id}` and confirm it disappears from `GET /api/payment-methods` and can no longer pay.
8. Admin: `GET /api/reconciliation?from=2026-12-01T00:00:00Z&to=2026-12-31T00:00:00Z` (PayPal reporting lags up to ~3 h; fresh payments show under `inEShopNotInPayPal` with `possiblyLagging`).
