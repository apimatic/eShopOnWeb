# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## PayPal payments and saved cards

Endpoints (JWT; `fulfil`, `cancel` and `reconciliation` need the Administrators role): `POST /api/orders`,
`POST /api/orders/{id}/pay|fulfil|cancel|refunds`, `GET /api/my-orders`, `GET /api/reconciliation?from&to`,
`POST|GET /api/payment-methods`, `DELETE /api/payment-methods/{id}`.

Configuration (section `PayPal:`; the host refuses to start if a required key is missing): `ClientId`, `ClientSecret`,
`Environment` (`sandbox`), `Currency`, optional `BaseUrl` (used verbatim for every PayPal call, token request included).
Load credentials with user-secrets, never into the repository:

```
dotnet user-secrets set "PayPal:ClientId" "<value>" --project src/PublicApi   # likewise ClientSecret, Environment, Currency
```

The PayPal SDK is referenced as a local `ProjectReference` to the paypal-server-sdk plugin's source on this machine; re-point it
(`dotnet remove reference` / `dotnet add reference`) where the plugin is installed elsewhere. The plan and contract sheet are in
`pay-pal-server-sdk-plan.md`. A migration (`AddPayPalPayments`) adds the payment tables for SQL Server.
