# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## PayPal payments and saved cards

Configuration (section `PayPal:`; the host refuses to start when it is incomplete): `ClientId`, `ClientSecret`, `Environment` (`Sandbox`),
`Currency` (e.g. `USD`), optional `BaseUrl` (used verbatim for every PayPal call, token request included). Keep secrets out of the repo:

```
dotnet user-secrets set "PayPal:ClientId" "$PAYPAL_CLIENT_ID" --project src/PublicApi
dotnet user-secrets set "PayPal:ClientSecret" "$PAYPAL_CLIENT_SECRET" --project src/PublicApi
dotnet user-secrets set "PayPal:Environment" "$PAYPAL_ENVIRONMENT" --project src/PublicApi
dotnet user-secrets set "PayPal:Currency" "$PAYPAL_CURRENCY" --project src/PublicApi
```

Run (`global.json` rolls forward to the .NET 10 SDK; the 8.0 runtime may be missing): `DOTNET_ROLL_FORWARD=Major`, and for a throw-away database `UseOnlyInMemoryDatabase=true`.
Endpoints: `POST /api/orders`, `POST /api/orders/{id}/pay|fulfil|cancel|refunds`, `GET /api/my-orders`, `GET /api/reconciliation?from&to`,
`POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`. Fulfil, cancel and reconciliation require the Administrators role.
The SDK is referenced as a project from the PayPal plugin's `sdk/dotnet` folder; re-point that `ProjectReference` if the plugin lives elsewhere.
