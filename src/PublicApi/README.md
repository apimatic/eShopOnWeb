# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Endpoints (JWT; `ADMIN` = administrator role): `POST /api/orders`, `POST /api/orders/{id}/pay`, `POST /api/orders/{id}/fulfil` (ADMIN),
`POST /api/orders/{id}/cancel` (ADMIN), `POST /api/orders/{id}/refunds` (`Idempotency-Key` header or `idempotencyKey` field),
`GET /api/my-orders`, `GET /api/reconciliation?from&to` (ADMIN), `POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.

Settings come from the `PayPal:` section (`ClientId`, `ClientSecret`, `Environment`, `Currency`, optional `BaseUrl`). Keep them in user-secrets,
never in files: `dotnet user-secrets set "PayPal:ClientId" "<value>"` (same for the other keys). The host refuses to start when they are missing.
The PayPal SDK is referenced from the `paypal-server-sdk` plugin install path (see `src/Infrastructure/Infrastructure.csproj`); re-point it on another machine.
Run with `DOTNET_ROLL_FORWARD=Major` (see `global.json`) and `UseOnlyInMemoryDatabase=true` if LocalDB is unavailable.
