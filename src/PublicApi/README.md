# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Settings come from the `PayPal:` section (`ClientId`, `ClientSecret`, `Environment`, `Currency`, optional `BaseUrl`); the host refuses to start without them. Load them with .NET user-secrets, e.g. `dotnet user-secrets set "PayPal:ClientId" "<id>" --project src/PublicApi` (same for `ClientSecret`, `Environment` = `sandbox`, `Currency`). Run with `UseOnlyInMemoryDatabase=true` when no SQL Server LocalDB is available.

Endpoints (JWT; `fulfil`, `cancel` and `reconciliation` need the Administrators role): `POST /api/orders`, `POST /api/orders/{id}/pay`, `POST /api/orders/{id}/fulfil`, `POST /api/orders/{id}/cancel`, `POST /api/orders/{id}/refunds`, `GET /api/my-orders`, `GET /api/reconciliation?from=&to=`, `POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.
