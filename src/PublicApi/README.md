# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Endpoints (JWT; fulfil, cancel and reconciliation need the Administrators role): `POST /api/orders`, `POST /api/orders/{id}/pay`,
`POST /api/orders/{id}/fulfil`, `POST /api/orders/{id}/cancel`, `POST /api/orders/{id}/refunds`, `GET /api/my-orders`,
`GET /api/reconciliation?from=&to=`, `POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.

Configuration (section `PayPal:`): `ClientId`, `ClientSecret`, `Environment`, `Currency`, optional `BaseUrl` (used verbatim for every
PayPal call including the token request). Load them as user-secrets, never into a file:

    dotnet user-secrets set "PayPal:ClientId" "<from PAYPAL_CLIENT_ID>" --project src/PublicApi
    (same for PayPal:ClientSecret, PayPal:Environment, PayPal:Currency)

The SDK is referenced from the PayPal plugin on this machine (`PublicApi.csproj` ProjectReference); re-point it where the plugin lives.
Run with `UseOnlyInMemoryDatabase=true` and `DOTNET_ROLL_FORWARD=Major` when LocalDB / the .NET 8 runtime are missing.
