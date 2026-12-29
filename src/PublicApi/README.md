# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## PayPal payments and saved cards

Endpoints under `PaymentEndpoints/` (services in `Payments/`) add card payments through PayPal, using
`paypal-server-sdk` for every PayPal call. Orders: `POST /api/orders`, `POST /api/orders/{id}/pay` (authorize),
`/fulfil` (capture, admin), `/cancel` (void, admin), `/refunds`, `GET /api/my-orders`,
`GET /api/reconciliation?from&to` (admin). Saved cards: `POST|GET /api/payment-methods`,
`DELETE /api/payment-methods/{id}`.

Configuration (section `PayPal:`; never commit values — use user-secrets or environment variables):
`PayPal:ClientId`, `PayPal:ClientSecret`, `PayPal:Environment` (`sandbox`), `PayPal:Currency` (2-decimal currency code),
optional `PayPal:BaseUrl` (used verbatim for every PayPal call, token request included).
The host refuses to start when a required value is missing.

```
dotnet user-secrets set "PayPal:ClientId" "<client id>" --project src/PublicApi
dotnet user-secrets set "PayPal:ClientSecret" "<secret>" --project src/PublicApi
dotnet user-secrets set "PayPal:Environment" "sandbox" --project src/PublicApi
dotnet user-secrets set "PayPal:Currency" "USD" --project src/PublicApi
```

The project references the SDK source that ships with the paypal-server-sdk plugin by a local path
(`PublicApi.csproj`); re-point it with `dotnet remove reference` / `dotnet add reference` on another machine.
Apply the `AddPayments` migration (SQL Server) by running the app, or set `UseOnlyInMemoryDatabase=true`.
